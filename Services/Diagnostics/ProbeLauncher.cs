// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using MiHomeHub.Services.CameraMedia;

namespace MiHomeHub.Services.Diagnostics;

/// <summary>
/// 全部「跑一次、落盘、退出」的只读诊断探针集中在这里：
/// 普通启动只做一次参数匹配就返回 false，不会走到任何探针实现。
/// 新增探针必须加到本方法里，不要再往 Program.Main 里散落 if 链。
/// </summary>
internal static class ProbeLauncher
{
    /// <summary>命中任一探针就执行完返回 true（调用方直接结束进程）；没命中返回 false。</summary>
    public static bool RunIfRequested(string[] args)
    {
// 水电燃气逐日用电探针（只读）：按月回查南网逐日接口，确认最多能查到哪几个月。
        if (args.Any(a => string.Equals(a, "--utility-daily-probe", StringComparison.OrdinalIgnoreCase)))
        {
            Services.Utilities.UtilityDailyProbe.RunAsync(args).GetAwaiter().GetResult();
            return true;
        }

        // 灯控探针：打印规格里的亮度/色温/mode 与当前读数；带目标色温才试写一次，原样打出拒绝原因。
        if (args.Any(a => string.Equals(a, "--light-probe", StringComparison.OrdinalIgnoreCase)))
        {
            Services.LightProbe.RunAsync(args).GetAwaiter().GetResult();
            return true;
        }

        // 第三方平台探针：--probe gree [--host=IP] [--seconds=3]
        // 只读（扫描 / 绑定 / 读一次状态，不下发写指令），产物落 artifacts\probe\gree.json
        var probe = Array.FindIndex(args, a => a.Equals("--probe", StringComparison.OrdinalIgnoreCase));
        if (probe >= 0 && probe + 1 < args.Length)
        {
            var brand = args[probe + 1].Trim();
            if (brand.Equals("gree", StringComparison.OrdinalIgnoreCase))
            {
                var hostArg = Array.Find(args, a => a.StartsWith("--host=", StringComparison.OrdinalIgnoreCase));
                var host = hostArg?["--host=".Length..];
                var secArg = Array.Find(args, a => a.StartsWith("--seconds=", StringComparison.OrdinalIgnoreCase));
                var seconds = int.TryParse(secArg?["--seconds=".Length..], out var s) ? Math.Clamp(s, 1, 30) : 3;
                GreeProbe.RunAsync(host, seconds).GetAwaiter().GetResult();
                return true;
            }

            // --probe midea [--host=IP] [--seconds=3] [--power=on|off]：默认只读，产物 artifacts\probe\midea.json
            if (brand.Equals("midea", StringComparison.OrdinalIgnoreCase))
            {
                var hostArg = Array.Find(args, a => a.StartsWith("--host=", StringComparison.OrdinalIgnoreCase));
                var host = hostArg?["--host=".Length..];
                var secArg = Array.Find(args, a => a.StartsWith("--seconds=", StringComparison.OrdinalIgnoreCase));
                var seconds = int.TryParse(secArg?["--seconds=".Length..], out var s) ? Math.Clamp(s, 1, 30) : 3;
                var powerArg = Array.Find(args, a => a.StartsWith("--power=", StringComparison.OrdinalIgnoreCase));
                var power = powerArg?["--power=".Length..];
                MideaProbe.RunAsync(host, seconds, power).GetAwaiter().GetResult();
                return true;
            }

            // --probe roborock-cloud：用已保存的 token 拉家庭与设备原始回包，只读
            if (brand.Equals("roborock-cloud", StringComparison.OrdinalIgnoreCase))
            {
                RoborockProbe.RunCloudAsync().GetAwaiter().GetResult();
                return true;
            }

            // --probe roborock [--host=IP] [--seconds=3]：只读，产物 artifacts\probe\roborock.json
            if (brand.Equals("roborock", StringComparison.OrdinalIgnoreCase))
            {
                var hostArg = Array.Find(args, a => a.StartsWith("--host=", StringComparison.OrdinalIgnoreCase));
                var host = hostArg?["--host=".Length..];
                var secArg = Array.Find(args, a => a.StartsWith("--seconds=", StringComparison.OrdinalIgnoreCase));
                var seconds = int.TryParse(secArg?["--seconds=".Length..], out var s) ? Math.Clamp(s, 1, 30) : 3;
                RoborockProbe.RunAsync(host, seconds).GetAwaiter().GetResult();
                return true;
            }
        }

        // 多路同时解码自检（只读）：三路一起解，看哪一路黑屏 / 闪黑。
        var clm = Array.FindIndex(args, a => a.Equals("--camera-live-multi", StringComparison.OrdinalIgnoreCase));
        if (clm >= 0)
        {
            var rest = args.Skip(clm + 1).Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
            var seconds = rest.Length > 0 && int.TryParse(rest[0], out var s) ? s : 10;
            Services.CameraMedia.CameraLiveProbe.RunMultiAsync(seconds).GetAwaiter().GetResult();
            return true;
        }

        // 云端事件列表只读探针：落一份服务端原始 JSON 与类型解析结果，核对 eventType 字段。
        var cep = Array.FindIndex(args, a => a.Equals("--camera-event-probe", StringComparison.OrdinalIgnoreCase));
        if (cep >= 0)
        {
            var rest = args.Skip(cep + 1).Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
            var did = rest.Length > 0 ? rest[0] : null;
            var model = rest.Length > 1 ? rest[1] : null;
            var day = rest.Length > 2 ? rest[2] : null;
            var variants = rest.Any(a => a.Equals("variants", StringComparison.OrdinalIgnoreCase));
            Services.CameraMedia.CameraEventProbe.RunAsync(did, model, day, variants).GetAwaiter().GetResult();
            return true;
        }

        // 单台设备 MIoT 规格探针（只读）：落盘设备级 getspec 原始 JSON，逐服务打印 siid 与属性，
        // 用来核对多电机窗帘（前后双排）到底有几个 curtain 服务、服务名怎么写的。
        var ptzp = Array.FindIndex(args, a => a.Equals("--camera-ptz-probe", StringComparison.OrdinalIgnoreCase));
        if (ptzp >= 0)
        {
            var rest = args.Skip(ptzp + 1).Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
            var did = rest.Length > 0 ? rest[0] : "";
            var mode = rest.Length > 1 ? rest[1] : "scan";
            var from = rest.Length > 2 && int.TryParse(rest[2], out var f) ? f : 1;
            var to = rest.Length > 3 && int.TryParse(rest[3], out var t) ? t : 60;
            var maxPiid = rest.Length > 4 && int.TryParse(rest[4], out var ptzMaxPiid) ? ptzMaxPiid : 24;
            Services.CameraMedia.CameraPtzProbe.RunAsync(did, mode, from, to, maxPiid).GetAwaiter().GetResult();
            return true;
        }

        var csp = Array.FindIndex(args, a => a.Equals("--curtain-spec-probe", StringComparison.OrdinalIgnoreCase));
        if (csp >= 0)
        {
            var did = csp + 1 < args.Length && !args[csp + 1].StartsWith("--", StringComparison.Ordinal) ? args[csp + 1] : "";
            var model = ReadOption(args, "--model");
            Services.CurtainSpecProbe.RunAsync(did, model).GetAwaiter().GetResult();
            return true;
        }

        // 云回看下载 / 拼接 / 解码自检（只读）：取一条事件，落一份 MP4 并数帧。
        var ccp = Array.FindIndex(args, a => a.Equals("--camera-cloud-probe", StringComparison.OrdinalIgnoreCase));
        if (ccp >= 0)
        {
            var rest = args.Skip(ccp + 1).Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
            var did = rest.Length > 0 ? rest[0] : null;
            var model = rest.Length > 1 ? rest[1] : null;
            var day = rest.Length > 2 ? rest[2] : null;
            var index = rest.Length > 3 && int.TryParse(rest[3], out var n) ? n : 0;
            Services.CameraMedia.CameraCloudProbe.RunAsync(did, model, day, index).GetAwaiter().GetResult();
            return true;
        }

        // SD 回看声音自检（只读）：开一路带音频的回看流，同时接画面和音轨，数 6 秒的 PCM。
        var csa = Array.FindIndex(args, a => a.Equals("--camera-sd-audio-probe", StringComparison.OrdinalIgnoreCase));
        if (csa >= 0)
        {
            var rest = args.Skip(csa + 1).Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
            var did = rest.Length > 0 ? rest[0] : null;
            var model = rest.Length > 1 ? rest[1] : null;
            var localIp = rest.Length > 2 ? rest[2] : null;
            Services.CameraMedia.CameraSdAudioProbe.RunAsync(did, model, localIp).GetAwaiter().GetResult();
            return true;
        }

        // 中继 M2 第一步（只读）：看设备规格里有没有 p2p-stream 服务、方法号是多少。
        var crlp = Array.FindIndex(args, a => a.Equals("--camera-relay-probe", StringComparison.OrdinalIgnoreCase));
        if (crlp >= 0)
        {
            var did = PositionalAfter(args, crlp);
            var call = args.Any(a => string.Equals(a, "--call", StringComparison.OrdinalIgnoreCase));
            // --online：只读检查云端能不能触达设备（M2 的前置条件），不调任何方法。
            if (args.Any(a => string.Equals(a, "--online", StringComparison.OrdinalIgnoreCase)))
            {
                Services.CameraMedia.CameraRelayProbe.CloudCheckAsync(did).GetAwaiter().GetResult();
                return true;
            }
            Services.CameraMedia.CameraRelayProbe.RunAsync(did, call, ReadOption(args, "--mode") ?? "a",
                ReadIntOption(args, "--wait", 2000)).GetAwaiter().GetResult();
            return true;
        }

        // 外网实时观看自检（只读）：强制走云端信令 + 打洞，取一帧后退出。
        // 在家也能跑：它会先问 CS2 服务器要设备公网地址，再和设备的局域网地址打洞。
        var crp = Array.FindIndex(args, a => a.Equals("--camera-remote-probe", StringComparison.OrdinalIgnoreCase));
        if (crp >= 0)
        {
            var rest = args.Skip(crp + 1).Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
            var did = rest.Length > 0 ? rest[0] : null;
            var count = rest.Length > 1 && int.TryParse(rest[1], out var n) ? n : 30;
            if (AppSettingsStore.CameraLanOnly)
            {
                Console.WriteLine("已开启局域网限制，跳过远程画面自检。");
                return true;
            }
            CameraGo2Rtc.ProbeRoute = CameraLiveRoute.Punch;
            Console.WriteLine("连接方式：云端信令 + 打洞（强制）");
            try
            {
                Services.CameraMedia.CameraLiveProbe.RunAsync(did, count).GetAwaiter().GetResult();
            }
            finally
            {
                CameraGo2Rtc.ProbeRoute = null;
            }
            return true;
        }

        // 远端并发自检（只读）：中继与打洞同时起跑，先到先得。
        var crrp = Array.FindIndex(args, a => a.Equals("--camera-race-probe", StringComparison.OrdinalIgnoreCase));
        if (crrp >= 0)
        {
            var rest = args.Skip(crrp + 1).Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
            var did = rest.Length > 0 ? rest[0] : null;
            var count = rest.Length > 1 && int.TryParse(rest[1], out var n) ? n : 20;
            if (AppSettingsStore.CameraLanOnly)
            {
                Console.WriteLine("已开启局域网限制，跳过远程画面自检。");
                return true;
            }
            CameraGo2Rtc.ProbeRoute = CameraLiveRoute.Race;
            Console.WriteLine("连接方式：中继 + 打洞并发（强制）");
            try
            {
                Services.CameraMedia.CameraLiveProbe.RunAsync(did, count).GetAwaiter().GetResult();
            }
            finally
            {
                CameraGo2Rtc.ProbeRoute = null;
            }
            return true;
        }

        // 内置摄像头画面链路自检（只读）：释放内置画面源、硬解取帧、落一张样张后退出。
        var clp = Array.FindIndex(args, a => a.Equals("--camera-live-probe", StringComparison.OrdinalIgnoreCase));
        if (clp >= 0)
        {
            var rest = args.Skip(clp + 1).Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
            var did = rest.Length > 0 ? rest[0] : null;
            var count = rest.Length > 1 ? int.TryParse(rest[1], out var n) ? n : 60 : 60;
            Services.CameraMedia.CameraLiveProbe.RunAsync(did, count).GetAwaiter().GetResult();
            return true;
        }

        // 内置摄像头声音自检（只读）：起画面源、走 RTSP 收音频、落一段 WAV 后退出。
        var cap = Array.FindIndex(args, a => a.Equals("--camera-audio-probe", StringComparison.OrdinalIgnoreCase)
            || a.Equals("--camera-audio-play", StringComparison.OrdinalIgnoreCase));
        if (cap >= 0)
        {
            var play = args[cap].Equals("--camera-audio-play", StringComparison.OrdinalIgnoreCase);
            var rest = args.Skip(cap + 1).Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
            var did = rest.Length > 0 ? rest[0] : null;
            var seconds = rest.Length > 1 ? int.TryParse(rest[1], out var s) ? s : 4 : 4;
            Services.CameraMedia.CameraLiveProbe.RunAudioAsync(did, seconds, play).GetAwaiter().GetResult();
            return true;
        }

        // 隐藏诊断口：把场景/自动化候选接口全打一遍，原始响应落盘后退出，不启界面。
        // 见 Services/SceneProbe.cs；服务端结构确认后可连同该文件一起删掉。
        if (args.Any(a => string.Equals(a, "--scene-probe", StringComparison.OrdinalIgnoreCase)))
        {
            SceneProbe.RunAsync().GetAwaiter().GetResult();
            return true;
        }

        // 热水器「使用记录」接口探针（只读）：把设备上报历史/操作记录/统计接口逐个打一遍，落盘原始响应。
        if (args.Any(a => string.Equals(a, "--usage-probe", StringComparison.OrdinalIgnoreCase)))
        {
            UsageProbe.RunAsync().GetAwaiter().GetResult();
            return true;
        }

        // 温湿度历史探针（只读）：统计接口 / 设备数据历史逐个打一遍，确认云端到底有没有温湿度序列。
        var ep = Array.FindIndex(args, a => string.Equals(a, "--env-probe", StringComparison.OrdinalIgnoreCase));
        if (ep >= 0)
        {
            var rest = args.Skip(ep + 1).Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
            var keys = new System.Collections.Generic.List<(int Siid, int Piid)>();
            string? filter = null;
            foreach (var token in rest)
            {
                var parts = token.Split('.');
                if (parts.Length == 2 && int.TryParse(parts[0], out var siid) && int.TryParse(parts[1], out var piid))
                    keys.Add((siid, piid));
                else
                    filter ??= token;
            }
            EnvProbe.RunAsync(filter, keys).GetAwaiter().GetResult();
            return true;
        }

        // 体脂秤记录探针（只读）：成员列表 + 历史称重，确认体脂率/阻抗能不能拉到。
        var scp = Array.FindIndex(args, a => string.Equals(a, "--scale-probe", StringComparison.OrdinalIgnoreCase));
        if (scp >= 0)
        {
            var did = scp + 1 < args.Length && !args[scp + 1].StartsWith("--", StringComparison.Ordinal) ? args[scp + 1] : null;
            ScaleProbe.RunAsync(did).GetAwaiter().GetResult();
            return true;
        }

        // 单台设备属性回读探针（只读）：逐条打印 prop/get 原始回包，
        // 核对「云端说离线」与「实际能不能读到值」是否一致（蓝牙设备常见两者不符）。
        var stp = Array.FindIndex(args, a => string.Equals(a, "--state-probe", StringComparison.OrdinalIgnoreCase));
        if (stp >= 0)
        {
            var datasource = 1;
            var dsArg = args.FirstOrDefault(a => a.StartsWith("--ds=", StringComparison.OrdinalIgnoreCase));
            if (dsArg != null && int.TryParse(dsArg[5..], out var ds) && ds is >= 1 and <= 3) datasource = ds;

            var keys = new List<(string Did, int Siid, int Piid)>();
            string? current = null;
            foreach (var token in args.Skip(stp + 1).Where(a => !a.StartsWith("--", StringComparison.Ordinal)))
            {
                var parts = token.Split('.');
                if (parts.Length == 2 && int.TryParse(parts[0], out var siid) && int.TryParse(parts[1], out var piid))
                {
                    if (current != null) keys.Add((current, siid, piid));
                    continue;
                }
                if (current != null && keys.Count == 0) keys.Add((current, 2, 1));
                current = token;
            }
            if (current != null) keys.Add((current, 2, 1));
            if (keys.Count == 0) keys.Add(("", 2, 1));
            Services.StateProbe.RunAsync(keys, datasource).GetAwaiter().GetResult();
            return true;
        }

        // 蓝牙设备（蓝牙直连 / 蓝牙 Mesh）诊断（只读）：在线位、链路、是不是灯、归属与离线回读一次列全。
        if (args.Any(a => string.Equals(a, "--mesh-probe", StringComparison.OrdinalIgnoreCase)))
        {
            Services.MeshProbe.RunAsync().GetAwaiter().GetResult();
            return true;
        }

        // 账号昵称 / 头像接口探针（只读）：候选路径逐个打一遍，落盘原始响应，
        // 用来确认登录态下哪条接口能给昵称与头像。
        if (args.Any(a => string.Equals(a, "--account-probe", StringComparison.OrdinalIgnoreCase)))
        {
            Services.AccountProbe.RunAsync().GetAwaiter().GetResult();
            return true;
        }

        // 「我的设备」（device_list_page）原始清单探针（只读）：
        // 个人蓝牙设备只走这份接口，用来核对它有没有在线位、蓝牙灯在不在里面。
        if (args.Any(a => string.Equals(a, "--personal-probe", StringComparison.OrdinalIgnoreCase)))
        {
            Services.PersonalDeviceProbe.RunAsync().GetAwaiter().GetResult();
            return true;
        }

        // 设备组（group.xxx）成员信息探针：把设备列表原始响应落盘，确认组内成员从哪来。
        if (args.Any(a => string.Equals(a, "--group-probe", StringComparison.OrdinalIgnoreCase)))
        {
            GroupProbe.RunAsync().GetAwaiter().GetResult();
            return true;
        }

        // 房间归属自检（只读）：每家庭对账「设备列表条数 / 房间表 did 数 / 未分配清单」，
        // 用来分清新设备漏拉、房间没归属，还是房间表被 300 配额截断。
        if (args.Any(a => string.Equals(a, "--room-verify", StringComparison.OrdinalIgnoreCase)))
        {
            RoomVerifyProbe.RunAsync().GetAwaiter().GetResult();
            return true;
        }

        // 米家「更换图标」内置目录探针（只读）：确认 id / 名称 / 图片地址。
        if (args.Any(a => string.Equals(a, "--icon-catalog", StringComparison.OrdinalIgnoreCase)))
        {
            IconCatalogProbe.RunAsync().GetAwaiter().GetResult();
            return true;
        }

        // 设备拟物图来源探针（只读）：原始 icon 字段 + productconfig 的 icon_real。
        var ip = Array.FindIndex(args, a => string.Equals(a, "--icon-probe", StringComparison.OrdinalIgnoreCase));
        if (ip >= 0)
        {
            var extra = args.Skip(ip + 1).Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
            IconProbe.RunAsync(extra).GetAwaiter().GetResult();
            return true;
        }

        // 设备原始响应导出（只读）：把某个型号设备的完整原始字段落盘，确认图片字段的真实名字。
        var rpr = Array.FindIndex(args, a => string.Equals(a, "--icon-probe-raw", StringComparison.OrdinalIgnoreCase));
        if (rpr >= 0)
        {
            var filter = args.Skip(rpr + 1).FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal)) ?? "";
            IconProbe.RunRawAsync(filter).GetAwaiter().GetResult();
            return true;
        }

        // 产品配置原始字段探针（只读）：确认某个型号在云端到底有哪些图标字段。
        var pp = Array.FindIndex(args, a => string.Equals(a, "--product-probe", StringComparison.OrdinalIgnoreCase));
        if (pp >= 0)
        {
            var models = args.Skip(pp + 1).Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
            IconProbe.RunProductRawAsync(models).GetAwaiter().GetResult();
            return true;
        }

        // 米家插件元数据探针（只读）：确认型号的插件包下载地址/版本，用于核对列表图来源。
        var plp = Array.FindIndex(args, a => string.Equals(a, "--plugin-probe", StringComparison.OrdinalIgnoreCase));
        if (plp >= 0)
        {
            var models = args.Skip(plp + 1).Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
            IconProbe.RunPluginRawAsync(models).GetAwaiter().GetResult();
            return true;
        }

        // 启停接口探针：只做幂等写（把当前 enable 原样写回），确认接口名后再落业务代码。
        if (args.Any(a => string.Equals(a, "--scene-probe-enable", StringComparison.OrdinalIgnoreCase)))
        {
            SceneProbe.RunEnableAsync().GetAwaiter().GetResult();
            return true;
        }

        // 编辑接口探针（阶段一）：只用不存在的 scene_id / 空 body 试，不改动任何真实场景。
        if (args.Any(a => string.Equals(a, "--scene-probe-edit", StringComparison.OrdinalIgnoreCase)))
        {
            SceneProbe.RunEditAsync().GetAwaiter().GetResult();
            return true;
        }

        // 克隆探针：用真实自动化当模板，scene_id=0 + enable=false 新建一条测试副本，成功后立即删除。
        // 顺序探针：克隆多动作场景、颠倒顺序后新建，读回校验 order 是否生效，随后删除。
        if (args.Any(a => string.Equals(a, "--scene-probe-order", StringComparison.OrdinalIgnoreCase)))
        {
            SceneProbe.RunOrderAsync().GetAwaiter().GetResult();
            return true;
        }

        if (args.Any(a => string.Equals(a, "--scene-probe-clone", StringComparison.OrdinalIgnoreCase)))
        {
            SceneProbe.RunCloneAsync().GetAwaiter().GetResult();
            return true;
        }

        // 设备触发条件能力探针（只读）：确认按设备取自动化能力列表的云端接口。
        var tp = Array.FindIndex(args, a => string.Equals(a, "--trigger-probe", StringComparison.OrdinalIgnoreCase));
        if (tp >= 0)
        {
            var did = tp + 1 < args.Length && !args[tp + 1].StartsWith("--", StringComparison.Ordinal) ? args[tp + 1] : null;
            TriggerProbe.RunAsync(did).GetAwaiter().GetResult();
            return true;
        }

        // 触发条件可写性实验（新建禁用副本 → 读回 → 删除）。
        var tt = Array.FindIndex(args, a => string.Equals(a, "--trigger-test", StringComparison.OrdinalIgnoreCase));
        if (tt >= 0)
        {
            var did = tt + 1 < args.Length && !args[tt + 1].StartsWith("--", StringComparison.Ordinal) ? args[tt + 1] : null;
            TriggerProbe.RunTriggerTestAsync(did).GetAwaiter().GetResult();
            return true;
        }

        // 触发条件端到端验证：用正式代码生成触发源，建禁用副本 → 读回 → 删除。
        var te = Array.FindIndex(args, a => string.Equals(a, "--trigger-e2e", StringComparison.OrdinalIgnoreCase));
        if (te >= 0)
        {
            var did = te + 1 < args.Length && !args[te + 1].StartsWith("--", StringComparison.Ordinal) ? args[te + 1] : null;
            TriggerProbe.RunCatalogTestAsync(did).GetAwaiter().GetResult();
            return true;
        }

        // 换设备探针：克隆一条自动化 → 把设备换成同型号的另一台 → 提交 → 读回核对 → 删除。
        if (args.Any(a => string.Equals(a, "--replace-probe", StringComparison.OrdinalIgnoreCase)))
        {
            DeviceReplaceProbe.RunAsync().GetAwaiter().GetResult();
            return true;
        }

        // 弹窗 XAML 自检：直接实例化触发条件 / 添加动作弹窗，InitializeComponent 抛异常就落盘。
        if (args.Any(a => string.Equals(a, "--dialog-probe", StringComparison.OrdinalIgnoreCase)))
        {
            DialogProbe.Run();
            return true;
        }

        // 创建链路探针：复刻 UI 新建场景 / 自动化的云端提交，看真实报错。
        if (args.Any(a => string.Equals(a, "--create-probe", StringComparison.OrdinalIgnoreCase)))
        {
            CreateProbe.RunAsync().GetAwaiter().GetResult();
            return true;
        }

        // 播放状态真伪实验：读 → pause → 再读，确认这台设备的 playing-state 是否恒为 1。
        var sp = Array.FindIndex(args, a => string.Equals(a, "--speaker-probe-pause", StringComparison.OrdinalIgnoreCase));
        if (sp >= 0)
        {
            var did = sp + 1 < args.Length ? args[sp + 1] : "";
            SpeakerProbe.RunPauseTestAsync(did).GetAwaiter().GetResult();
            return true;
        }

        // 单次读 playing-state：核对下发后云端多久落定。
        var st = Array.FindIndex(args, a => string.Equals(a, "--speaker-state", StringComparison.OrdinalIgnoreCase));
        if (st >= 0)
        {
            var did = st + 1 < args.Length ? args[st + 1] : "";
            SpeakerProbe.RunReadStateAsync(did).GetAwaiter().GetResult();
            return true;
        }

        // 设备级规格接口原始回包诊断：看 getspec 到底回了什么，导致 base64 解不开。
        var ss = Array.FindIndex(args, a => string.Equals(a, "--speaker-probe-spec", StringComparison.OrdinalIgnoreCase));
        if (ss >= 0)
        {
            var did = ss + 1 < args.Length ? args[ss + 1] : "";
            SpeakerProbe.RunSpecRawAsync(did).GetAwaiter().GetResult();
            return true;
        }

        // 文本指令探针：下发 execute-text-directive 并把云端原始回包（含 code）打印出来。
        var sd = Array.FindIndex(args, a => string.Equals(a, "--speaker-directive-probe", StringComparison.OrdinalIgnoreCase));
        if (sd >= 0)
        {
            var did = sd + 1 < args.Length && !args[sd + 1].StartsWith("--", StringComparison.Ordinal) ? args[sd + 1] : "";
            var text = sd + 2 < args.Length ? args[sd + 2] : "";
            SpeakerProbe.RunDirectiveProbeAsync(did, text).GetAwaiter().GetResult();
            return true;
        }

        // 音箱播放状态只读探针：连读 playing-state / volume，落盘后退出。
        if (args.Any(a => string.Equals(a, "--speaker-probe", StringComparison.OrdinalIgnoreCase)))
        {
            SpeakerProbe.RunAsync().GetAwaiter().GetResult();
            return true;
        }


        // 曲目信息只读探针：换小爱服务令牌，打印正在播放的歌名 / 歌手 / 专辑 / 封面 / 进度。
        var mp = Array.FindIndex(args, a => string.Equals(a, "--media-probe", StringComparison.OrdinalIgnoreCase));
        if (mp >= 0)
        {
            var did = mp + 1 < args.Length && !args[mp + 1].StartsWith("--", StringComparison.Ordinal) ? args[mp + 1] : null;
            var seekArg = Array.Find(args, a => a.StartsWith("--seek=", StringComparison.OrdinalIgnoreCase));
            long? seekMs = long.TryParse(seekArg?["--seek=".Length..], out var parsedSeek) ? parsedSeek : null;
            var seekMediaArg = Array.Find(args, a => a.StartsWith("--seek-media=", StringComparison.OrdinalIgnoreCase));
            var seekMedia = seekMediaArg?["--seek-media=".Length..];
            var playFirst = args.Any(a => string.Equals(a, "--play", StringComparison.OrdinalIgnoreCase));
            var playlist = args.Any(a => string.Equals(a, "--playlist", StringComparison.OrdinalIgnoreCase));
            var playIndexArg = Array.Find(args, a => a.StartsWith("--play-index=", StringComparison.OrdinalIgnoreCase));
            int? playIndex = int.TryParse(playIndexArg?["--play-index=".Length..], out var parsedIndex) ? parsedIndex : null;
            var actArg = Array.Find(args, a => a.StartsWith("--media-act=", StringComparison.OrdinalIgnoreCase));
            var act = actArg?["--media-act=".Length..];
            MediaProbe.RunAsync(did, seekMs, seekMedia, playFirst, playlist, playIndex, act).GetAwaiter().GetResult();
            return true;
        }

        return false;
    }

    /// <summary>取 --name value / --name=value 这两种写法的值；都没写返回 null。</summary>
    private static string? ReadOption(string[] args, string name)
    {
        var inline = Array.Find(args, a => a.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase));
        if (inline != null) return inline[(name.Length + 1)..];

        var at = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (at >= 0 && at + 1 < args.Length && !args[at + 1].StartsWith("--", StringComparison.Ordinal))
            return args[at + 1];
        return null;
    }

    private static int ReadIntOption(string[] args, string name, int fallback)
        => int.TryParse(ReadOption(args, name), out var value) ? value : fallback;

    /// <summary>取开关后面的第一个位置参数，跳过开关本身和它吃掉的值（如 --mode b 里的 b）。</summary>
    private static string? PositionalAfter(string[] args, int flagIndex)
    {
        for (var i = flagIndex + 1; i < args.Length; i++)
        {
            var a = args[i];
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                if (string.Equals(a, "--mode", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(a, "--wait", StringComparison.OrdinalIgnoreCase))
                    i++; // 这个开关后面跟的是值，不是位置参数
                continue;
            }
            return a;
        }
        return null;
    }
}
