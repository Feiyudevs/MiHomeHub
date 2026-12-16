// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 取流失败之后的一次网络侧体检：这台电脑到底能不能「看见」摄像机的局域网地址。
/// 只做判断和措辞，不改任何网络状态。
///
/// 用户反馈里最常见的一句就是「监控打不开」，而后台日志往往只有一个 UDP 超时：
/// 摄像机一个包都没回。分不清是地址变了、不在同一个网络，还是被会话占用，
/// 就只能来回猜。这里把三种情况分开说清楚。
/// </summary>
internal static class CameraNetDiagnostics
{
    public readonly record struct LocalAddress(string Ip, IPAddress Mask);

    /// <summary>本机所有已启用的 IPv4 地址与掩码（不含回环 / 隧道）。</summary>
    public static IReadOnlyList<LocalAddress> LocalIPv4()
    {
        var list = new List<LocalAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (ua.IPv4Mask is null) continue;
                    list.Add(new LocalAddress(ua.Address.ToString(), ua.IPv4Mask));
                }
            }
        }
        catch
        {
            // 网卡信息拿不到就按「没有本机地址」处理，不影响取流
        }
        return list;
    }

    /// <summary>摄像机地址和本机某个网卡是否同一网段（按各自的子网掩码算）。</summary>
    public static bool SameSubnet(string cameraIp, IReadOnlyList<LocalAddress> locals, out string localSummary)
    {
        localSummary = locals.Count == 0 ? "没有可用网卡" : string.Join("、", locals.Select(l => l.Ip));
        if (!IPAddress.TryParse(cameraIp, out var camera)) return false;

        foreach (var entry in locals)
        {
            if (!IPAddress.TryParse(entry.Ip, out var local)) continue;
            if (InSameSubnet(camera, local, entry.Mask)) return true;
        }
        return false;
    }

    private static bool InSameSubnet(IPAddress a, IPAddress b, IPAddress mask)
    {
        var ab = a.GetAddressBytes();
        var bb = b.GetAddressBytes();
        var mb = mask.GetAddressBytes();
        if (ab.Length != 4 || bb.Length != 4 || mb.Length != 4) return false;

        for (var i = 0; i < 4; i++)
            if ((ab[i] & mb[i]) != (bb[i] & mb[i])) return false;
        return true;
    }

    /// <summary>
    /// ICMP 探一下。摄像头不一定回 ping（有的固件直接关掉），
    /// 所以「不通」只能当弱信号：用来提示方向，不下结论。
    /// </summary>
    public static bool Ping(string ip, int timeoutMs = 800)
    {
        try
        {
            using var ping = new Ping();
            var reply = ping.Send(ip, timeoutMs);
            return reply.Status == IPStatus.Success;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 只检测本机当前链路上的地址响应。网段重叠、网络隔离和设备休眠都可能收不到回应，
    /// 无法据此判断摄像机的真实地址或远程线路能否接通。
    /// </summary>
    public static bool TryArp(string ip, out string mac)
    {
        mac = "";
        if (!OperatingSystem.IsWindows()) return false;

        try
        {
            if (!IPAddress.TryParse(ip, out var address)) return false;
            var bytes = address.GetAddressBytes();
            if (bytes.Length != 4) return false;

            // iphlpapi 要的是 in_addr 的内存布局，小端机器上直接按 DWORD 读这四个字节就对
            var dest = BitConverter.ToUInt32(bytes, 0);
            var buffer = new byte[6];
            var length = buffer.Length;
            var ret = SendARP(dest, 0, buffer, ref length);
            if (ret != 0 || length == 0) return false;

            mac = string.Join(":", buffer.Take(length).Select(b => b.ToString("X2")));
            return true;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int SendARP(uint destIp, uint srcIp, byte[] macAddr, ref int phyAddrLen);

    /// <summary>
    /// 一次体检的结论。标题 / 说明之外，再按情况带上「明细」和「下一步」：
    /// 明细是地址对照、地址加状态标、或者要放行的文件，界面各有一段现成的排法。
    /// </summary>
    public readonly record struct CameraDiagnosis(
        string Title,
        string Body,
        string File,
        string Log,
        bool FirewallSuspect,
        bool CanAutoFix = false,
        CameraNoteDetail Detail = CameraNoteDetail.None,
        string AddressA = "",
        string AddressB = "",
        string Tag = "",
        string Note = "",
        string Action = "",
        CameraNoteTone Tone = CameraNoteTone.Block,
        bool CanOpenCameraSettings = false,
        bool CanTrustRouter = false)
    {
        // 大屏据此决定是否随网络变化恢复，以及是否需要检查本机放行规则。
        internal bool LocalConnectionFailed { get; init; }
        internal bool TransportFailed { get; init; }

        internal CameraDiagnosis WithConnectionInfo(CameraOpenHistory history, CameraStreamFailure failure)
            => this with
            {
                LocalConnectionFailed = history.TriedLan && !history.TriedRemote && failure.CanSwitchFromLan
                    && failure.Fault is CameraStreamFaultKind.None or CameraStreamFaultKind.NoPort or CameraStreamFaultKind.NoReply,
                TransportFailed = failure.CanRecoverOnNetworkChange,
            };

        /// <summary>只有一行字的地方（日志、终端窗口、独立播放窗）用这个。</summary>
        public string Text => Body.Length == 0 ? Title : Title + "。" + Body;
    }

    /// <summary>
    /// 失败阶段码：用户来报「打不开」时，日志里这一行就够把问题归类，
    /// 不用再靠猜是网络、账号还是设备。
    /// </summary>
    public static string StageCode(CameraStreamFaultKind kind) => kind switch
    {
        CameraStreamFaultKind.Auth => "CAM-01",
        CameraStreamFaultKind.NoPort => "CAM-02",
        CameraStreamFaultKind.NoReply => "CAM-03",
        CameraStreamFaultKind.Remote => "CAM-04",
        CameraStreamFaultKind.CloudOffline => "CAM-05",
        CameraStreamFaultKind.CloudBlocked => "CAM-06",
        CameraStreamFaultKind.PunchTimeout => "CAM-07",
        CameraStreamFaultKind.CloudNoServers => "CAM-08",
        CameraStreamFaultKind.SessionTaken => "CAM-09",
        CameraStreamFaultKind.ControlSilent => "CAM-16",
        CameraStreamFaultKind.NoMedia => "CAM-17",
        CameraStreamFaultKind.LocalOnly => "CAM-18",
        CameraStreamFaultKind.RpcRejected => "CAM-19",
        _ => "CAM-00"
    };

    /// <summary>取流那一侧的阶段码：很多时候画面源的日志没有可用行，只能靠它分档。</summary>
    public static string StageCode(CameraStreamFailureKind kind) => kind switch
    {
        CameraStreamFailureKind.FirstFrame => "CAM-10",
        CameraStreamFailureKind.Stalled => "CAM-11",
        CameraStreamFailureKind.Transient => "CAM-12",
        CameraStreamFailureKind.AudioProbe => "CAM-13",
        CameraStreamFailureKind.Unsupported => "CAM-14",
        CameraStreamFailureKind.StreamMissing => "CAM-15",
        _ => "CAM-00"
    };

    // 同一份画面源日志里混有其他摄像机的错误。仅用本次请求的响应归因。
    internal static CameraStreamFaultKind IdentifyFault(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return CameraStreamFaultKind.None;
        var kind = CameraStreamFailure.GuessFault(raw);
        if (kind != CameraStreamFaultKind.None) return kind;
        var text = raw.ToLowerInvariant();
        if (text.Contains("cs2: cloud")) return CameraStreamFaultKind.Remote;
        if (text.Contains("read raw") || text.Contains("read tcp"))
            return CameraStreamFaultKind.NoReply;
        return CameraStreamFaultKind.None;
    }

    internal static CameraDiagnosis? DescribeRoute(CameraOpenHistory history, CameraStreamFaultKind fault,
        bool localUnanswered, bool lanOnly, string log)
    {
        // RPC、鉴权、会话等明确错误继续交给专门的提示。局域网探测不能解释云端响应。
        if (fault is not (CameraStreamFaultKind.None or CameraStreamFaultKind.NoReply
            or CameraStreamFaultKind.NoPort or CameraStreamFaultKind.Remote)) return null;
        if (history.TriedRemote)
        {
            var title = history.TriedLan ? "局域网和远程连接都未成功" : "远程连接未成功";
            return new CameraDiagnosis(title, "请在米家 App 确认能否观看，再点重试。", "", log, false,
                Action: "如果手机能看，可让电脑换个网络再试。");
        }
        if (!localUnanswered) return null;
        return lanOnly
            ? new CameraDiagnosis("局域网连接未成功", "已限制为局域网，请确认电脑和摄像机连接同一网络。",
                "", log, false, CanOpenCameraSettings: true,
                Action: "如需远程观看，可在摄像头高级设置中关闭局域网限制。")
            : new CameraDiagnosis("局域网连接未成功", "摄像机没有回应，请确认设备在线后重试。",
                "", log, false,
                Note: AppSettingsStore.CameraRouterTrusted ? "" : "请检查路由器安全设置：关掉「安全防火墙」的摄像头防护 /「摄像头安全防护」/ AP 隔离。",
                Action: AppSettingsStore.CameraRouterTrusted
                    ? "可在米家 App 中核对摄像机的网络状态。"
                    : "关掉路由器安全防护后，点「已关闭路由器安全，信任并重试」直接连接。",
                CanTrustRouter: !AppSettingsStore.CameraRouterTrusted);
    }

    /// <summary>
    /// 把「取流失败」翻成用户能照着做的话，同时给出写进日志的体检结论。
    /// 只有在同网段时才做 ARP / ping：跨网段的地址不该往网关外发探测包。
    /// </summary>
    public static CameraDiagnosis Describe(string? cameraIp, CameraStreamFailure failure, bool batteryPowered = false,
        CameraOpenHistory history = default)
    {
        // 机型、音轨和配置错误已有明确结论，不等 ARP、ping 和 DNS，也不受其他设备日志影响。
        if (failure.Kind is CameraStreamFailureKind.Unsupported or CameraStreamFailureKind.StreamMissing
            or CameraStreamFailureKind.AudioProbe)
        {
            var action = failure.Kind switch
            {
                CameraStreamFailureKind.Unsupported => "请先用米家 App 查看这台摄像机。",
                CameraStreamFailureKind.AudioProbe => "请重新打开实时画面。",
                _ => "退出设备详情再进来重试。",
            };
            return new CameraDiagnosis(failure.Text.TrimEnd('。'), "", "", $"阶段={StageCode(failure.Kind)}", false, Action: action);
        }

        if (failure.IsV6Legacy)
            return new CameraDiagnosis(failure.Text.TrimEnd('。'), "", "",
                $"阶段={StageCode(CameraStreamFaultKind.LocalOnly)} 型号=chuangmi.camera.v6", false);
        if (failure.Fault == CameraStreamFaultKind.Auth)
            return new CameraDiagnosis("摄像机验证未通过", "请检查米家账号和观看权限，再点重试。", "",
                $"阶段={StageCode(CameraStreamFaultKind.Auth)}", false);
        if (failure.CanRetryBatteryRpc)
        {
            var message = batteryPowered
                ? "请在米家 App 中唤醒设备，确认能看画面后重试。"
                : "请在米家 App 中确认设备在线且有观看权限。";
            return new CameraDiagnosis("米家开流请求未成功", message, "",
                $"阶段={StageCode(CameraStreamFaultKind.RpcRejected)} 电池机={batteryPowered}", false);
        }
        if (!history.TriedRemote && (string.IsNullOrEmpty(cameraIp) || !IPAddress.TryParse(cameraIp, out _)))
            return new CameraDiagnosis("画面没打开", failure.Text, "", "没有可用的设备地址", false,
                Note: "没拿到这台摄像机的地址：回首页刷新一次设备列表，再点「打开实时画面」。");

        if (string.IsNullOrEmpty(cameraIp)) cameraIp = "地址未上报";
        var locals = LocalIPv4();
        var same = SameSubnet(cameraIp, locals, out var localSummary);
        var mac = "";
        var arpChecked = !history.TriedRemote && same && OperatingSystem.IsWindows();
        var arpOk = arpChecked && TryArp(cameraIp, out mac);
        var pingOk = same && arpOk && Ping(cameraIp);
        var firewall = same ? CameraFirewallCheck.Probe() : CameraFirewallCheck.Result.Unknown;
        // 云端信令那个域名（api.io.mi.com）和本程序自己的接口不是同一个：被路由器劫持时
        // 界面一切正常、只有画面打不开，所以这次体检必须把它算进来
        var cloud = CameraCloudDns.Probe();
        var fault = IdentifyFault(failure.Raw);
        var stage = fault != CameraStreamFaultKind.None
            ? StageCode(fault)
            : StageCode(failure.Kind);
        var log = $"阶段={stage} 设备地址={cameraIp} 本机={localSummary} 同网段={same} "
                  + (arpChecked ? $"arp={(arpOk ? mac : "无应答")} ping={(arpOk ? (pingOk ? "通" : "不通") : "未测")}" : "arp=未测")
                  + (cloud.Log.Length > 0 ? " " + cloud.Log : "")
                  + (firewall.Detail.Length > 0 ? " " + firewall.Detail : "")
                  + (batteryPowered ? " 电池机=是" : "");

        if (!same)
        {
            // 主地址挑一张「像是真在用的」网卡：169.254 是没拿到 DHCP 的自配地址，排到最后
            var ips = locals.Select(l => l.Ip).ToList();
            var primaryIp = ips.FirstOrDefault(ip => !ip.StartsWith("169.254.", StringComparison.Ordinal))
                            ?? (ips.Count > 0 ? ips[0] : "");
            var others = string.Join(" · ", ips.Where(ip => ip != primaryIp));

            if (!history.TriedRemote && AppSettingsStore.CameraLanOnly)
                return new CameraDiagnosis(
                    "仅限局域网",
                    CameraGo2Rtc.LocalNetworkRequired,
                    "", log, false,
                    Detail: CameraNoteDetail.AddressPair,
                    AddressA: cameraIp,
                    AddressB: primaryIp.Length > 0 ? primaryIp : "没有可用网卡",
                    Note: others.Length > 0 ? "其它网卡 " + others : "",
                    Action: "如需远程观看，请在摄像头高级设置中关闭局域网限制。",
                    CanOpenCameraSettings: true);

            // 云端接口被路由器劫持：人在外面，云端是唯一的路，这条路又断了
            if (!cloud.CloudUsable)
                return new CameraDiagnosis(
                    "云端通道被路由器拦了",
                    $"{cloud.Text}，画面源连不上小米云；这台电脑又不在摄像机的局域网里，两条路一起断了。",
                    "", log, false,
                    Detail: CameraNoteDetail.AddressPair,
                    AddressA: cameraIp,
                    AddressB: primaryIp.Length > 0 ? primaryIp : "没有可用网卡",
                    Action: "在小米路由器里关掉「安全防火墙」的摄像头防护，或把 DNS 改成 223.5.5.5 再试。");

            // 云端通道已经开了、本次请求没有返回明确原因：按「网络侧连不过去」说，不再拿局域网说事
            if (!history.TriedRemote && fault == CameraStreamFaultKind.None)
                return new CameraDiagnosis(
                    "当前网络连不到摄像机",
                    $"这台电脑不在摄像机 {cameraIp} 所在的局域网，云端中继也没接上。公司网络、代理或 VPN 常常会这样。",
                    "", log, false,
                    Detail: CameraNoteDetail.AddressPair,
                    AddressA: cameraIp,
                    AddressB: primaryIp.Length > 0 ? primaryIp : "没有可用网卡",
                    Note: others.Length > 0 ? "其它网卡 " + others : "",
                    Action: "换一个网络（例如手机热点）再点一次；在家里连同一个 Wi-Fi 会直接走局域网。");
        }

        // 局域网没人应答，云端接口又被指到 127.8.0.1：两条路一起断，再怎么点重试都没用。
        // 这种局面得让用户看见是路由器在拦，而不是让他一遍遍刷新设备列表。
        if (arpChecked && !arpOk && !cloud.CloudUsable)
            return new CameraDiagnosis(
                "路由器把画面挡在外面",
                $"{cloud.Text}；本机网段里也没人应 {cameraIp} 的 ARP。局域网和云端两条路一起断了。",
                "", log, false,
                Detail: CameraNoteDetail.AddressTag,
                AddressA: cameraIp,
                Tag: "无应答",
                Action: "在小米路由器里关掉「摄像头安全防护」与「智能设备保险箱」，再把 DNS 改成 223.5.5.5。",
                CanTrustRouter: !AppSettingsStore.CameraRouterTrusted);

        // 画面源自己的日志比 ping / 防火墙都更接近真相，先按它分三档说。
        // 这一条必须先认，否则「地址能通 + 防火墙开着」会把用户引到放行规则上白折腾。
        // 本机上真会掐这条连接的两件事：跑着的安全软件、被改成「阻止」的出站默认动作。
        // 他们只进「补充」那一行，不抢主因——装了不等于就是它拦的。
        var blockers = new List<string>();
        if (firewall.Suite.Length > 0)
            blockers.Add($"本机在跑「{firewall.Suite}」，它的网络防护也可能掐这条连接。");
        if (firewall.OutboundBlocked && !firewall.HasAllowRule)
            blockers.Add("本机把出站默认动作改成了「阻止」，取流组件也没有放行规则。");
        var blockerNote = string.Join(" ", blockers);

        // 局域网直连失败时一定要给出路：要么一键放行防火墙，要么提示检查路由器安全，
        // 用户关掉后点「信任并重试」记成可信网络，之后不再反复提示。
        var routerUntrusted = !AppSettingsStore.CameraRouterTrusted;
        var firewallOffer = same && (firewall.HasBlockRule || (firewall.Enabled && !firewall.HasAllowRule));
        var routerSecurityHint = routerUntrusted
            ? "请检查路由器安全设置：关掉「安全防火墙」的摄像头防护 /「摄像头安全防护」/ AP 隔离。"
            : "";
        var localAction = firewallOffer
            ? "点「一键放行防火墙」放行取流组件；还不行就检查路由器安全设置。"
            : routerUntrusted
                ? "关掉路由器安全防护后，点「已关闭路由器安全，信任并重试」直接连接。"
                : "先彻底退出手机米家 App 再点一次；还不行就断电重启摄像机，等它连回 Wi-Fi 再试。";
        var localBodyTail = firewallOffer
            ? "请先点「一键放行防火墙」放行取流组件；还不行再检查路由器安全设置里的摄像头防护 / AP 隔离。"
            : routerUntrusted
                ? routerSecurityHint
                : "";

        // 防火墙里有针对本程序的「阻止」规则：这条最确定，直接点名
        if (firewall.HasBlockRule && !history.TriedRemote)
            return new CameraDiagnosis(
                "防火墙里有规则专门拦着本程序",
                $"摄像机 {cameraIp} 在线，但 Windows 防火墙里有一条阻止规则，画面数据根本发不出去。",
                CameraGo2Rtc.ExePath, log, true, true,
                Detail: CameraNoteDetail.File,
                Note: "也可以到「安全中心 → 防火墙和网络保护 → 允许应用通过防火墙」手动放行。");

        if (DescribeRoute(history, fault, arpChecked && !arpOk, AppSettingsStore.CameraLanOnly, log)
            is { } routeFailure) return routeFailure;

        if (cloud.Status == CameraCloudDns.Status.Proxy
            && fault is CameraStreamFaultKind.PunchTimeout or CameraStreamFaultKind.CloudBlocked
                or CameraStreamFaultKind.Remote or CameraStreamFaultKind.None)
        {
            return new CameraDiagnosis(
                "本机开着代理 / VPN",
                $"{cloud.Text}。云端这一步能过，画面还要走 UDP 打洞，代理一般接不住这种流量。",
                "", log, false,
                Detail: same ? CameraNoteDetail.None : CameraNoteDetail.AddressPair,
                AddressA: same ? "" : cameraIp,
                AddressB: same ? "" : (locals.Count > 0 ? locals[0].Ip : ""),
                Note: blockerNote,
                Action: "把代理切到「规则 / 直连」，或让 mi.com、mijia 相关的域名直连；连着 VPN 时先关掉再点一次。");
        }

        switch (fault)
        {
            // 老固件只支持局域网直连。
            case CameraStreamFaultKind.LocalOnly:
                if (!same)
                    return new CameraDiagnosis(
                        "这台机型只支持局域网画面",
                        "它用的是老固件的画面通道（TUTK / legacy）：第三方客户端拿不到它的外网授权，只会在同一个局域网里应答。",
                        "", log, false,
                        Note: "米家 App 走的是系统级 P2P 通道，不受这条限制。",
                        Action: "回到家里、连上和摄像机同一个 Wi-Fi 就能看；在外面只能先用米家 App。");
                return new CameraDiagnosis(
                    "摄像机的画面通道没回话",
                    $"这台电脑已经连到摄像机 {cameraIp} 上了，但画面通道没回应。{localBodyTail}",
                    "", log, firewallOffer, firewallOffer,
                    Note: blockerNote,
                    Action: localAction,
                    CanTrustRouter: routerUntrusted && !firewallOffer);

            // 会话接上了、摄像机却不推流：多半是它睡着 / 被别的客户端占着，跟本机网络无关
            case CameraStreamFaultKind.NoMedia:
                return new CameraDiagnosis(
                    "摄像机连着，但没出画面",
                    batteryPowered
                        ? $"会话已经建到摄像机 {cameraIp}，它没有往里推流。电池机休眠时最常见，叫醒要十几二十秒。"
                        : $"会话已经建到摄像机 {cameraIp}，它没有往里推流。多半是米家 App 或别的客户端正占着这一路。",
                    "", log, false,
                    Note: batteryPowered ? "看完先停画面：电池机一轮轮叫醒很耗电。" : blockerNote,
                    Action: batteryPowered
                        ? "再点一次「打开实时画面」，让程序重新叫醒它；还不行就在米家 App 里打开这台设备的画面再退出来。"
                        : "先把手机米家 App 里这台画面退出来，等十几秒再点一次；还不行就断电重启摄像机。");

            // 端口都没连上：地址变了，或者路上有东西把非常规端口吞了
            case CameraStreamFaultKind.NoPort when same:
                return new CameraDiagnosis(
                    "摄像机的画面端口连不上",
                    $"摄像机 {cameraIp} 在线，但它那个画面端口连不上，这一路根本发不出去。{localBodyTail}",
                    "", log, firewallOffer, firewallOffer,
                    Note: blockerNote,
                    Action: localAction + " 还不行就回首页刷新一次设备列表，地址可能变了。",
                    CanTrustRouter: routerUntrusted && !firewallOffer);

            // 连上了、摄像机不回包：这是设备侧的事，防火墙不背这个锅
            case CameraStreamFaultKind.NoReply when same:
                return new CameraDiagnosis(
                    "摄像机的画面通道没回话",
                    $"这台电脑已经连到摄像机 {cameraIp} 上了，但画面通道没回应。{localBodyTail}",
                    "", log, firewallOffer, firewallOffer,
                    Note: blockerNote,
                    Action: localAction,
                    CanTrustRouter: routerUntrusted && !firewallOffer);

            // 云端根本没认出这台摄像机：它自己没挂在设备云上，打洞无从谈起
            case CameraStreamFaultKind.CloudOffline:
                return new CameraDiagnosis(
                    "没有可用的远程连接",
                    "这次没找到可用的连接节点，请先在米家 App 确认能否观看。",
                    "", log, false,
                    Note: blockerNote,
                    Action: "如果手机能看，可让电脑换个网络再试。");

            // 本机出不去：代理、VPN、公司网，跟摄像机本身没关系
            case CameraStreamFaultKind.CloudBlocked:
                return new CameraDiagnosis(
                    "连不上小米的云端服务器",
                    "这台电脑到小米云的信令服务器没连上，所以问不到摄像机的地址。代理、VPN 或公司网络常挡这一路。",
                    "", log, false,
                    Note: blockerNote,
                    Action: "先关掉代理 / VPN 再点一次；还不行就换个网络（手机热点）试试。");

            // 信令通了、包也发了，打洞和中继都没接通：对称 NAT 的典型样子
            case CameraStreamFaultKind.PunchTimeout:
                return new CameraDiagnosis(
                    "云端和摄像机接不上",
                    $"小米云能查到摄像机 {cameraIp}，打洞和中继都没接通。运营商级 NAT、对称 NAT 或公司网络常常这样。",
                    "", log, false,
                    Note: blockerNote,
                    Action: "回到家里连同一个 Wi-Fi 会直接走局域网；在外面就换个网络（换一张手机卡的热点）再点一次。");

            // 云端没给节点：接口侧的事，重试几次通常自己会好
            case CameraStreamFaultKind.CloudNoServers:
                return new CameraDiagnosis(
                    "云端没给出可用的中转节点",
                    "小米云这次没有返回能用的信令 / 中转服务器，所以这一路没法协商。",
                    "", log, false,
                    Note: blockerNote,
                    Action: "等几分钟再点一次；一直这样就把这条日志发给作者。");

            // 建起来又被放掉：多客户端抢同一路，或设备进休眠
            case CameraStreamFaultKind.SessionTaken:
                return new CameraDiagnosis(
                    "摄像机把连接放掉了",
                    $"会话已经建起来，摄像机又主动断开了。多半是米家 App 或别的客户端正在看同一台 {cameraIp}。",
                    "", log, false,
                    Note: blockerNote,
                    Action: "把手机米家 App 里这台画面退出来，等十几秒再点一次。");

            // 会话建起来，摄像机却不理控制指令：少数固件在会话被占时就是这样
            case CameraStreamFaultKind.ControlSilent:
                return new CameraDiagnosis(
                    "摄像机接了会话，但没回应",
                    $"连接已经建起来，{cameraIp} 那边却不理会控制指令。米家 App 占着这一路时常见。",
                    "", log, false,
                    Note: blockerNote,
                    Action: "先退出手机米家 App 里的这台画面，等十几秒再点一次；反复这样就把这条日志发给作者。");

            // 人不在摄像机的局域网里，云端打洞也没成：网络环境的事
            case CameraStreamFaultKind.Remote:
                return new CameraDiagnosis(
                    "当前网络连不到摄像机",
                    $"这台电脑不在摄像机 {cameraIp} 的那个局域网里，云端打洞也没打通。对称 NAT、公司网络或开着代理 / VPN 时常见。",
                    "", log, false,
                    Note: blockerNote,
                    Action: "换一个网络（例如手机热点）再点一次；回到家里连同一个 Wi-Fi 时会直接走局域网，不用打洞。");
        }

        // 人不在那个网络里，日志里也没说清是哪一段断的：按「网络侧连不过去」说，别再提局域网直连
        if (!same)
            return new CameraDiagnosis(
                "当前网络连不到摄像机",
                $"这台电脑不在摄像机 {cameraIp} 所在的局域网，云端中继也没接上。公司网络、代理或 VPN 常常会这样。",
                "", log, false,
                Note: blockerNote,
                Action: "换一个网络（例如手机热点）再点一次；回到家里连同一个 Wi-Fi 会直接走局域网。");

        // 地址上有设备，但画面通道不理人：路由器隔离
        if (arpOk && !pingOk)
            return new CameraDiagnosis(
                "摄像机的画面通道没有回应",
                $"地址上有设备，但局域网画面通道不通。多半是路由器开了 AP 隔离 / 客户端隔离。{localBodyTail}",
                "", log, firewallOffer, firewallOffer,
                Detail: CameraNoteDetail.AddressTag,
                AddressA: cameraIp,
                Tag: mac,
                Note: blockerNote,
                Action: localAction,
                CanTrustRouter: routerUntrusted && !firewallOffer);

        // 地址通、日志里也没留下可读的原因：不再把锅甩给防火墙，本机因素只留在补充里
        return new CameraDiagnosis(
            "画面没打开",
            $"摄像机的地址是通的，这一路画面就是没取上来。{localBodyTail}",
            "", log, firewallOffer, firewallOffer,
            Note: blockerNote,
            Action: localAction + " 还这样就把日志发给作者。",
            CanTrustRouter: routerUntrusted && !firewallOffer);
    }
}
