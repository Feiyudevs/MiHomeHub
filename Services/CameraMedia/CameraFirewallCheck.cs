// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Diagnostics;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 只读检查本机防火墙：开着没开、有没有一条专门针对本程序的「阻止」规则。
///
/// 用户那边实测过：防火墙一开就连不上，关掉立刻好。
/// 但「没有阻止规则」不等于没拦——第三方安全软件根本不进 Windows 防火墙的规则表，
/// 所以这里还要把正在跑的常见安全软件一起认出来。
/// 不改任何防火墙状态；真要加规则由用户点一下、走管理员确认（见 TryAddAllowRules）。
/// </summary>
internal static class CameraFirewallCheck
{
    public readonly record struct Result(bool Enabled, bool HasBlockRule, bool HasAllowRule, string Suite, string Detail,
        bool OutboundBlocked = false)
    {
        public static readonly Result Unknown = new(false, false, false, "", "");
    }

    /// <summary>常见国产 / 国外安全软件的主进程名（小写）：规则不在 Windows 防火墙里，但一样会拦 UDP。</summary>
    private static readonly (string Process, string Name)[] SecurityProcesses =
    {
        ("360tray", "360 安全卫士"), ("360sd", "360 杀毒"), ("zhudongfangyu", "360 安全卫士"),
        ("qhsafe", "360 安全卫士"), ("qhsafetray", "360 安全卫士"),
        ("hipstray", "火绒安全"), ("hipsdaemon", "火绒安全"), ("wsctrl", "火绒安全"),
        ("qqpcmgr", "腾讯电脑管家"), ("qqpctray", "腾讯电脑管家"), ("qmdl", "腾讯电脑管家"),
        ("kxetray", "金山毒霸"), ("kxescore", "金山毒霸"),
        ("egui", "ESET"), ("ekrn", "ESET"),
        ("avp", "卡巴斯基"), ("avpui", "卡巴斯基"),
        ("mcshield", "McAfee"), ("mcuicnt", "McAfee"),
        ("sophos", "Sophos"),
        ("bdagent", "BitDefender"), ("vsserv", "BitDefender"),
    };

    /// <summary>
    /// 认出正在跑的安全软件，返回产品名（不是 HipsTray 这种进程名——用户在自己的托盘里认的是「火绒」）；
    /// 没有就返回空串。
    /// </summary>
    public static string DetectSecuritySuite()
    {
        if (!OperatingSystem.IsWindows()) return "";

        try
        {
            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    var name = process.ProcessName.ToLowerInvariant();
                    foreach (var (exe, product) in SecurityProcesses)
                    {
                        if (name == exe || name.StartsWith(exe, StringComparison.Ordinal))
                            return product;
                    }
                }
                catch
                {
                    // 有的进程取不到名字，跳过
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
        catch
        {
            // 枚举失败就当没装
        }
        return "";
    }

    public static Result Probe(bool detectSuite = true)
    {
        if (!OperatingSystem.IsWindows()) return Result.Unknown;

        try
        {
            var type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
            if (type == null) return Result.Unknown;

            dynamic policy = Activator.CreateInstance(type)!;

            // CurrentProfileTypes 是位掩码：1 域 / 2 专用 / 4 公用，取当前生效的那一档
            var profiles = (int)policy.CurrentProfileTypes;
            var profile = (profiles & 4) != 0 ? 4 : (profiles & 2) != 0 ? 2 : 1;
            var enabled = (bool)policy.FirewallEnabled[profile];

            // 少数机器把出站默认动作改成了「阻止」：那种电脑上，没有放行规则就等于被拦。
            // 这是 COM 的参数化属性，取不到就按「没改」处理，别让整个探测失败。
            var outboundBlocked = false;
            try { outboundBlocked = (int)policy.DefaultOutboundAction[profile] == 0; }
            catch { /* 这条策略取不到就按「没改」处理，不让整个探测失败 */ }

            var blocked = false;
            var allowed = false;
            var seen = 0;

            foreach (dynamic rule in policy.Rules)
            {
                // 规则表可以上千条，命中本程序的才值得看，扫不完就算了
                if (++seen > 4000) break;
                try
                {
                    if (rule.ApplicationName is not string app || app.Length == 0) continue;
                    if (!app.Contains("go2rtc", StringComparison.OrdinalIgnoreCase)
                        && !app.Contains("MiHomeHub", StringComparison.OrdinalIgnoreCase)) continue;

                    var dir = (int)rule.Direction;
                    var action = (int)rule.Action;
                    if (dir == 2 && action == 0) blocked = true;   // NET_FW_RULE_DIR_OUT + ACTION_BLOCK

                    // 放行只认「出站 + 允许 + 启用」且路径就是当前这份取流组件：
                    // 旧版本 / 别的目录留下的同名规则对现在这个 exe 不生效，不能算已放行
                    if (dir == 2 && action == 1 && (bool)rule.Enabled
                        && string.Equals(app, CameraGo2Rtc.ExePath, StringComparison.OrdinalIgnoreCase))
                        allowed = true;

                    if (blocked && allowed) break;
                }
                catch
                {
                    // 个别规则取不到属性，跳过继续
                }
            }

            var suite = detectSuite ? DetectSecuritySuite() : "";
            var detail = $"防火墙={(enabled ? "开" : "关")} 阻止规则={(blocked ? "有" : "无")} 放行规则={(allowed ? "有" : "无")}"
                         + (outboundBlocked ? " 出站默认=阻止" : "")
                         + (suite.Length > 0 ? $" 安全软件={suite}" : "");
            return new Result(enabled, blocked, allowed, suite, detail, outboundBlocked);
        }
        catch
        {
            // 防火墙服务没开 / COM 被策略禁用：当作查不到，不影响上面的话术
            return Result.Unknown;
        }
    }

    /// <summary>
    /// 取流组件现在是不是真被拦着：只有一条对当前 exe 生效的「阻止」规则
    /// （或本机把出站默认动作改成了阻止、又没有放行规则）才算。
    /// 普通电脑默认出站全放行，没有专门给本 exe 的放行规则是正常状态——
    /// 拿这个当「被拦」会让几乎每台机器都亮起「一键放行」，把人引去关防火墙白折腾。
    /// 查不到防火墙状态时按「不需要」处理，不拿猜测去打扰用户。
    /// </summary>
    public static bool NeedsAllow()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var r = Probe(detectSuite: false);
        if (r.HasBlockRule) return true;
        return r.Enabled && r.OutboundBlocked && !r.HasAllowRule;
    }

    /// <summary>
    /// 取流失败之后要不要把「一键放行」挂出来：
    /// 只认「防火墙开着 + 当前这份取流组件没有生效的放行规则」，或者有一条专门拦它的规则。
    /// 普通电脑默认出站全放行，没有放行规则是正常状态，所以这个方法只能在画面真打不开时用，
    /// 不能拿它当进页面时的常驻判断，否则几乎每台机器都会顶着一条放行提示。
    /// </summary>
    public static bool ShouldOfferOnFailure()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var r = Probe(detectSuite: false);
        if (r.HasBlockRule) return true;
        return r.Enabled && !r.HasAllowRule;
    }

    /// <summary>
    /// 画面打开失败时要不要直接自动走一次放行（不等用户点按钮）：
    /// 防火墙里真压着一条拦取流组件的规则 / 出站默认被改成阻止，
    /// 或者用户开着「仅允许局域网传输画面」而防火墙还没放行当前这份取流组件。
    /// 仅限局域网时画面一律走本机直连，缺了放行规则就足以把画面掐掉。
    /// </summary>
    public static bool ShouldAutoAllowOnFailure()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var r = Probe(detectSuite: false);
        if (r.HasBlockRule) return true;
        if (r.Enabled && r.OutboundBlocked && !r.HasAllowRule) return true;
        return AppSettingsStore.CameraLanOnly && r.Enabled && !r.HasAllowRule;
    }

    /// <summary>
    /// 让用户点一下、由管理员确认后放行取流组件：
    /// 先删掉这个程序名下的所有规则（包括拦它的那条），再加出站 / 入站放行。
    /// 返回 false 表示用户取消了 UAC 或系统不允许。
    /// </summary>
    public static bool TryAddAllowRules(string go2rtcPath, string appPath, out string error)
    {
        error = "";
        if (!OperatingSystem.IsWindows()) { error = "只有 Windows 需要这一步"; return false; }
        if (!System.IO.File.Exists(go2rtcPath)) { error = "取流组件还没释放出来，先点一次「打开实时画面」再试"; return false; }

        static string Q(string s) => "\"" + s + "\"";
        var lines = new[]
        {
            $"netsh advfirewall firewall delete rule name=all program={Q(go2rtcPath)}",
            $"netsh advfirewall firewall add rule name=\"MiHomeHub 实时画面\" dir=out action=allow program={Q(go2rtcPath)} profile=any enable=yes",
            $"netsh advfirewall firewall add rule name=\"MiHomeHub 实时画面\" dir=in action=allow program={Q(go2rtcPath)} profile=any enable=yes",
        };

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c " + string.Join(" & ", lines),
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = true,
            };

            using var process = Process.Start(psi);
            if (process == null) { error = "没能启动管理员进程"; return false; }
            process.WaitForExit(30_000);
            return process.HasExited && process.ExitCode == 0;
        }
        catch (Exception ex)
        {
            // 用户点了「否」也会走到这里
            error = ex.GetBaseException().Message;
            return false;
        }
    }
}
