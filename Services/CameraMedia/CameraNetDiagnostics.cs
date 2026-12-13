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
    /// 直接发一次 ARP，问「这个 IP 上到底有没有设备」。
    /// 比 ping 更底层：摄像头可以关掉 ICMP，但只要在同一张二层网络上，ARP 一定有人应。
    /// 反过来，ARP 都没人应，就说明这个地址上根本没有设备（IP 变了 / 设备不在这一网）。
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
        bool CanOpenCameraSettings = false)
    {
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

    /// <summary>
    /// 把「取流失败」翻成用户能照着做的话，同时给出写进日志的体检结论。
    /// 只有在同网段时才做 ARP / ping：跨网段的地址不该往网关外发探测包。
    /// </summary>
    public static CameraDiagnosis Describe(string? cameraIp, CameraStreamFailure failure, bool batteryPowered = false)
    {
        if (string.IsNullOrEmpty(cameraIp) || !IPAddress.TryParse(cameraIp, out _))
            return new CameraDiagnosis("画面没打开", failure.Text, "", "没有可用的设备地址", false,
                Note: "没拿到这台摄像机的地址：回首页刷新一次设备列表，再点「打开实时画面」。");

        var locals = LocalIPv4();
        var same = SameSubnet(cameraIp, locals, out var localSummary);
        var mac = "";
        var arpOk = same && TryArp(cameraIp, out mac);
        var pingOk = same && arpOk && Ping(cameraIp);
        var firewall = same ? CameraFirewallCheck.Probe() : CameraFirewallCheck.Result.Unknown;
        // 云端信令那个域名（api.io.mi.com）和本程序自己的接口不是同一个：被路由器劫持时
        // 界面一切正常、只有画面打不开，所以这次体检必须把它算进来
        var cloud = CameraCloudDns.Probe();
        var (fault, faultLine) = CameraGo2Rtc.RecentStreamFault(TimeSpan.FromMinutes(5));
        // 本次失败的原文优先：日志文件不区分设备，一分钟内连开两台就会把上一台的报错算到这一台头上
        var ownFault = CameraStreamFailure.GuessFault(failure.Raw);
        if (ownFault != CameraStreamFaultKind.None) fault = ownFault;
        // 两条线各有一套阶段码：画面源日志说得出就按它算，说不出再看取流那一侧的归类
        var stage = fault != CameraStreamFaultKind.None
            ? StageCode(fault)
            : StageCode(failure.Kind);
        var log = $"阶段={stage} 设备地址={cameraIp} 本机={localSummary} 同网段={same} "
                  + (same ? $"arp={(arpOk ? mac : "无应答")} ping={(arpOk ? (pingOk ? "通" : "不通") : "未测")}" : "arp=未测")
                  + (cloud.Log.Length > 0 ? " " + cloud.Log : "")
                  + (firewall.Detail.Length > 0 ? " " + firewall.Detail : "")
                  + (batteryPowered ? " 电池机=是" : "");
        var streamLog = faultLine.Length > 0 ? log + " stream=" + faultLine : log;

        if (!same)
        {
            // 主地址挑一张「像是真在用的」网卡：169.254 是没拿到 DHCP 的自配地址，排到最后
            var ips = locals.Select(l => l.Ip).ToList();
            var primaryIp = ips.FirstOrDefault(ip => !ip.StartsWith("169.254.", StringComparison.Ordinal))
                            ?? (ips.Count > 0 ? ips[0] : "");
            var others = string.Join(" · ", ips.Where(ip => ip != primaryIp));

            // 观看方式只开了局域网：不是网络坏了，是设置挡着，直接把「去哪儿改」摆出来
            if (!CameraGo2Rtc.ForceCloud
                && AppSettingsStore.CameraViewScope == AppSettingsStore.CameraViewLan)
                return new CameraDiagnosis(
                    "观看方式只允许局域网",
                    "这台电脑不在摄像机所在的网络，画面又只允许局域网直连，连不过去。",
                    "", streamLog, false,
                    Detail: CameraNoteDetail.AddressPair,
                    AddressA: cameraIp,
                    AddressB: primaryIp.Length > 0 ? primaryIp : "没有可用网卡",
                    Note: others.Length > 0 ? "其它网卡 " + others : "",
                    Action: "到设置 → 设备 → 摄像头 → 观看方式 改成「局域网 + 云端」，在外面也能看。",
                    CanOpenCameraSettings: true);

            // 云端接口被路由器劫持：人在外面，云端是唯一的路，这条路又断了
            if (!cloud.CloudUsable)
                return new CameraDiagnosis(
                    "云端通道被路由器拦了",
                    $"{cloud.Text}，画面源连不上小米云；这台电脑又不在摄像机的局域网里，两条路一起断了。",
                    "", streamLog, false,
                    Detail: CameraNoteDetail.AddressPair,
                    AddressA: cameraIp,
                    AddressB: primaryIp.Length > 0 ? primaryIp : "没有可用网卡",
                    Action: "在小米路由器里关掉「安全防火墙」的摄像头防护，或把 DNS 改成 223.5.5.5 再试。");

            // 云端通道已经开了、日志里也没留下可读的原因：按「网络侧连不过去」说，不再拿局域网说事
            if (fault == CameraStreamFaultKind.None)
                return new CameraDiagnosis(
                    "当前网络连不到摄像机",
                    $"这台电脑不在摄像机 {cameraIp} 所在的局域网，云端中继也没接上。公司网络、代理或 VPN 常常会这样。",
                    "", streamLog, false,
                    Detail: CameraNoteDetail.AddressPair,
                    AddressA: cameraIp,
                    AddressB: primaryIp.Length > 0 ? primaryIp : "没有可用网卡",
                    Note: others.Length > 0 ? "其它网卡 " + others : "",
                    Action: "换一个网络（例如手机热点）再点一次；在家里连同一个 Wi-Fi 会直接走局域网。");
        }

        // 局域网没人应答，云端接口又被指到 127.8.0.1：两条路一起断，再怎么点重试都没用。
        // 这种局面得让用户看见是路由器在拦，而不是让他一遍遍刷新设备列表。
        if (same && !arpOk && !cloud.CloudUsable)
            return new CameraDiagnosis(
                "路由器把画面挡在外面",
                $"{cloud.Text}；本机网段里也没人应 {cameraIp} 的 ARP。局域网和云端两条路一起断了。",
                "", log, false,
                Detail: CameraNoteDetail.AddressTag,
                AddressA: cameraIp,
                Tag: "无应答",
                Action: "在小米路由器里关掉「摄像头安全防护」与「智能设备保险箱」，再把 DNS 改成 223.5.5.5。");

        // ARP 都没人应：这个地址上根本没有设备，八成是 DHCP 换了地址
        if (same && !arpOk)
            return new CameraDiagnosis(
                "这个地址上没有设备应答",
                "本机网段里连 ARP 都没人回，云端重新给的还是这个地址——摄像机的 IP 变了，或者它不在这张网上。",
                "", log, false,
                Detail: CameraNoteDetail.AddressTag,
                AddressA: cameraIp,
                Tag: "无应答",
                Note: batteryPowered ? "电池供电的机型休眠时也会这样。" : "",
                Action: "在路由器后台看一下这台摄像机现在分到的地址；开着「智能设备保险箱」的话先关掉。");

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

        // 防火墙里有针对本程序的「阻止」规则：这条最确定，直接点名
        if (firewall.HasBlockRule)
            return new CameraDiagnosis(
                "防火墙里有规则专门拦着本程序",
                $"摄像机 {cameraIp} 在线，但 Windows 防火墙里有一条阻止规则，画面数据根本发不出去。",
                CameraGo2Rtc.ExePath, streamLog, true, true,
                Detail: CameraNoteDetail.File,
                Note: "也可以到「安全中心 → 防火墙和网络保护 → 允许应用通过防火墙」手动放行。");

        // 代理 / VPN 把小米云的域名接走了：TCP 请求能出去，但画面走的是 UDP 打洞，
        // 这类 TUN 代理十有八九接不住，用户看到的就是「云端认得设备，画面打不通」。
        if (cloud.Status == CameraCloudDns.Status.Proxy
            && fault is CameraStreamFaultKind.PunchTimeout or CameraStreamFaultKind.CloudBlocked
                or CameraStreamFaultKind.Remote or CameraStreamFaultKind.None)
        {
            return new CameraDiagnosis(
                "本机开着代理 / VPN",
                $"{cloud.Text}。云端这一步能过，画面还要走 UDP 打洞，代理一般接不住这种流量。",
                "", streamLog, false,
                Detail: same ? CameraNoteDetail.None : CameraNoteDetail.AddressPair,
                AddressA: same ? "" : cameraIp,
                AddressB: same ? "" : (locals.Count > 0 ? locals[0].Ip : ""),
                Note: blockerNote,
                Action: "把代理切到「规则 / 直连」，或让 mi.com、mijia 相关的域名直连；连着 VPN 时先关掉再点一次。");
        }

        switch (fault)
        {
            // 云端 / 鉴权那一步就被拒了：跟本机网络无关
            case CameraStreamFaultKind.Auth:
                return new CameraDiagnosis(
                    "取流组件和摄像机没握上手",
                    "卡在鉴权那一步：多半是登录态过期了，或者取流组件落后于摄像机的新协议。",
                    "", streamLog, false,
                    Note: blockerNote,
                    Action: "先在设置里退出登录、重新扫码，再点一次「打开实时画面」；还不行就把这条日志发给作者。");

            // 端口都没连上：地址变了，或者路上有东西把非常规端口吞了
            case CameraStreamFaultKind.NoPort when same:
                return new CameraDiagnosis(
                    "摄像机的画面端口连不上",
                    $"摄像机 {cameraIp} 在线，但它那个画面端口连不上，这一路根本发不出去。",
                    "", streamLog, false,
                    Note: blockerNote,
                    Action: "先退出安全软件的网络防护再试；还这样就回首页刷新一次设备列表，地址可能变了。");

            // 连上了、摄像机不回包：这是设备侧的事，防火墙不背这个锅
            case CameraStreamFaultKind.NoReply when same:
                return new CameraDiagnosis(
                    "摄像机的画面通道没回话",
                    $"这台电脑已经连到摄像机 {cameraIp} 上了，是摄像机那边没应握手——不是防火墙拦的。",
                    "", streamLog, false,
                    Note: blockerNote,
                    Action: "先彻底退出手机米家 App 再点一次；还不行就断电重启一次摄像机，等它连回 Wi-Fi 再试。");

            // 云端根本没认出这台摄像机：它自己没挂在设备云上，打洞无从谈起
            case CameraStreamFaultKind.CloudOffline:
                return new CameraDiagnosis(
                    "摄像机没连上小米云",
                    "这台摄像机现在只有局域网这一条路：小米云那边查不到它，不在同一个网络时就没有别的路可走。",
                    "", streamLog, false,
                    Note: blockerNote,
                    Action: "在米家 App 里看这台是不是显示离线；是就断电重启一次摄像机，等它连回 Wi-Fi。路由器拦了它对小米云的出站也会这样。");

            // 本机出不去：代理、VPN、公司网，跟摄像机本身没关系
            case CameraStreamFaultKind.CloudBlocked:
                return new CameraDiagnosis(
                    "连不上小米的云端服务器",
                    "这台电脑到小米云的信令服务器没连上，所以问不到摄像机的地址。代理、VPN 或公司网络常挡这一路。",
                    "", streamLog, false,
                    Note: blockerNote,
                    Action: "先关掉代理 / VPN 再点一次；还不行就换个网络（手机热点）试试。");

            // 信令通了、包也发了，打洞和中继都没接通：对称 NAT 的典型样子
            case CameraStreamFaultKind.PunchTimeout:
                return new CameraDiagnosis(
                    "云端和摄像机接不上",
                    $"小米云能查到摄像机 {cameraIp}，打洞和中继都没接通。运营商级 NAT、对称 NAT 或公司网络常常这样。",
                    "", streamLog, false,
                    Note: blockerNote,
                    Action: "回到家里连同一个 Wi-Fi 会直接走局域网；在外面就换个网络（换一张手机卡的热点）再点一次。");

            // 云端没给节点：接口侧的事，重试几次通常自己会好
            case CameraStreamFaultKind.CloudNoServers:
                return new CameraDiagnosis(
                    "云端没给出可用的中转节点",
                    "小米云这次没有返回能用的信令 / 中转服务器，所以这一路没法协商。",
                    "", streamLog, false,
                    Note: blockerNote,
                    Action: "等几分钟再点一次；一直这样就把这条日志发给作者。");

            // 建起来又被放掉：多客户端抢同一路，或设备进休眠
            case CameraStreamFaultKind.SessionTaken:
                return new CameraDiagnosis(
                    "摄像机把连接放掉了",
                    $"会话已经建起来，摄像机又主动断开了。多半是米家 App 或别的客户端正在看同一台 {cameraIp}。",
                    "", streamLog, false,
                    Note: blockerNote,
                    Action: "把手机米家 App 里这台画面退出来，等十几秒再点一次。");

            // 会话建起来，摄像机却不理控制指令：少数固件在会话被占时就是这样
            case CameraStreamFaultKind.ControlSilent:
                return new CameraDiagnosis(
                    "摄像机接了会话，但没回应",
                    $"连接已经建起来，{cameraIp} 那边却不理会控制指令。米家 App 占着这一路时常见。",
                    "", streamLog, false,
                    Note: blockerNote,
                    Action: "先退出手机米家 App 里的这台画面，等十几秒再点一次；反复这样就把这条日志发给作者。");

            // 人不在摄像机的局域网里，云端打洞也没成：网络环境的事
            case CameraStreamFaultKind.Remote:
                return new CameraDiagnosis(
                    "当前网络连不到摄像机",
                    $"这台电脑不在摄像机 {cameraIp} 的那个局域网里，云端打洞也没打通。对称 NAT、公司网络或开着代理 / VPN 时常见。",
                    "", streamLog, false,
                    Note: blockerNote,
                    Action: "换一个网络（例如手机热点）再点一次；回到家里连同一个 Wi-Fi 时会直接走局域网，不用打洞。");
        }

        // 人不在那个网络里，日志里也没说清是哪一段断的：按「网络侧连不过去」说，别再提局域网直连
        if (!same)
            return new CameraDiagnosis(
                "当前网络连不到摄像机",
                $"这台电脑不在摄像机 {cameraIp} 所在的局域网，云端中继也没接上。公司网络、代理或 VPN 常常会这样。",
                "", streamLog, false,
                Note: blockerNote,
                Action: "换一个网络（例如手机热点）再点一次；回到家里连同一个 Wi-Fi 会直接走局域网。");

        // 地址上有设备，但画面通道不理人：路由器隔离
        if (!pingOk)
            return new CameraDiagnosis(
                "摄像机的画面通道没有回应",
                "地址上有设备，但局域网画面通道不通。多半是路由器开了 AP 隔离 / 客户端隔离。",
                "", streamLog, false,
                Detail: CameraNoteDetail.AddressTag,
                AddressA: cameraIp,
                Tag: mac,
                Action: "到路由器里关掉 AP 隔离 / 客户端隔离，再点一次。");

        // 地址通、日志里也没留下可读的原因：不再把锅甩给防火墙，本机因素只留在补充里
        return new CameraDiagnosis(
            "画面没打开",
            "摄像机的地址是通的，这一路画面就是没取上来。",
            "", streamLog, false,
            Note: blockerNote,
            Action: "先把手机米家 App 里的这台画面退出来再点一次；还这样就把日志发给作者。");
    }
}
