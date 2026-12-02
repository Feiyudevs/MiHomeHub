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
    public readonly record struct Result(bool Enabled, bool HasBlockRule, string Suite, string Detail)
    {
        public static readonly Result Unknown = new(false, false, "", "");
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

    public static Result Probe()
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

            var blocked = false;
            var seen = 0;

            foreach (dynamic rule in policy.Rules)
            {
                // 规则表可以上千条，出站 + 阻止 + 命中本程序才值得看，扫不完就算了
                if (++seen > 4000) break;
                try
                {
                    if ((int)rule.Direction != 2) continue;   // NET_FW_RULE_DIR_OUT
                    if ((int)rule.Action != 0) continue;      // NET_FW_RULE_ACTION_BLOCK

                    if (rule.ApplicationName is not string app || app.Length == 0) continue;
                    if (app.Contains("go2rtc", StringComparison.OrdinalIgnoreCase)
                        || app.Contains("MiHomeHub", StringComparison.OrdinalIgnoreCase))
                    {
                        blocked = true;
                        break;
                    }
                }
                catch
                {
                    // 个别规则取不到属性，跳过继续
                }
            }

            var suite = DetectSecuritySuite();
            var detail = $"防火墙={(enabled ? "开" : "关")} 阻止规则={(blocked ? "有" : "无")}"
                         + (suite.Length > 0 ? $" 安全软件={suite}" : "");
            return new Result(enabled, blocked, suite, detail);
        }
        catch
        {
            // 防火墙服务没开 / COM 被策略禁用：当作查不到，不影响上面的话术
            return Result.Unknown;
        }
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
