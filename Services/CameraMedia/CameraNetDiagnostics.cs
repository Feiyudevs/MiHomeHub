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
        CameraNoteTone Tone = CameraNoteTone.Block)
    {
        /// <summary>只有一行字的地方（日志、终端窗口、独立播放窗）用这个。</summary>
        public string Text => Body.Length == 0 ? Title : Title + "。" + Body;
    }

    /// <summary>
    /// 把「取流失败」翻成用户能照着做的话，同时给出写进日志的体检结论。
    /// 只有在同网段时才做 ARP / ping：跨网段的地址不该往网关外发探测包。
    /// </summary>
    public static CameraDiagnosis Describe(string? cameraIp, CameraStreamFailure failure, bool batteryPowered = false)
    {
        if (string.IsNullOrEmpty(cameraIp) || !IPAddress.TryParse(cameraIp, out _))
            return new CameraDiagnosis("画面没打开", failure.Text, "", "没有可用的设备地址", false);

        var locals = LocalIPv4();
        var same = SameSubnet(cameraIp, locals, out var localSummary);
        var mac = "";
        var arpOk = same && TryArp(cameraIp, out mac);
        var pingOk = same && arpOk && Ping(cameraIp);
        var firewall = same ? CameraFirewallCheck.Probe() : CameraFirewallCheck.Result.Unknown;
        var log = $"设备地址={cameraIp} 本机={localSummary} 同网段={same} "
                  + (same ? $"arp={(arpOk ? mac : "无应答")} ping={(arpOk ? (pingOk ? "通" : "不通") : "未测")}" : "arp=未测")
                  + (firewall.Detail.Length > 0 ? " " + firewall.Detail : "")
                  + (batteryPowered ? " 电池机=是" : "");

        if (!same)
        {
            // 主地址挑一张「像是真在用的」网卡：169.254 是没拿到 DHCP 的自配地址，排到最后
            var ips = locals.Select(l => l.Ip).ToList();
            var primaryIp = ips.FirstOrDefault(ip => !ip.StartsWith("169.254.", StringComparison.Ordinal))
                            ?? (ips.Count > 0 ? ips[0] : "");
            var others = string.Join(" · ", ips.Where(ip => ip != primaryIp));
            return new CameraDiagnosis(
                "摄像机和电脑不在同一个局域网",
                "实时画面走局域网直连，不经过云端，跨网段连不上。",
                "", log, false,
                Detail: CameraNoteDetail.AddressPair,
                AddressA: cameraIp,
                AddressB: primaryIp.Length > 0 ? primaryIp : "没有可用网卡",
                Note: others.Length > 0 ? "其它网卡 " + others : "",
                Action: "把电脑连到摄像机所在的 Wi-Fi，再点一次「打开实时画面」。");
        }

        // ARP 都没人应：这个地址上根本没有设备，八成是 DHCP 换了地址
        if (!arpOk)
            return new CameraDiagnosis(
                "这个地址上没有设备应答",
                "本机网段里连 ARP 都没人回，摄像机的 IP 多半变了，或者它现在不连在这张网上。",
                "", log, false,
                Detail: CameraNoteDetail.AddressTag,
                AddressA: cameraIp,
                Tag: "无应答",
                Note: batteryPowered ? "电池供电的机型休眠时也会这样。" : "",
                Action: "回首页刷新一次设备列表，拿到新地址再试。");

        // 防火墙里有针对本程序的「阻止」规则：这条最确定，直接点名
        if (firewall.HasBlockRule)
            return new CameraDiagnosis(
                "防火墙里有规则专门拦着本程序",
                $"摄像机 {cameraIp} 在线，但 Windows 防火墙里有一条阻止规则，画面数据根本发不出去。",
                CameraGo2Rtc.ExePath, log, true, true,
                Detail: CameraNoteDetail.File,
                Note: "也可以到「安全中心 → 防火墙和网络保护 → 允许应用通过防火墙」手动放行。");

        // 地址能通、端口不回：拦在出站 UDP 上的可能最大。实测过：防火墙关掉就能连。
        if (pingOk || arpOk)
        {
            // 先按 Windows 防火墙说：它是本机唯一能一键改回来的那一层。
            // 「装了火绒 / 360」只说明它在跑，不代表就是它拦的——放在补充一句里，别抢主因。
            if (firewall.Enabled)
            {
                var extra = firewall.Suite.Length > 0
                    ? $"本机在跑「{firewall.Suite}」：放行后仍连不上，就到它的白名单里放行同一个文件。"
                    : "";
                return new CameraDiagnosis(
                    "Windows 防火墙没放行实时画面",
                    $"摄像机 {cameraIp} 能通，但取流组件不在允许列表里，画面出不去。",
                    CameraGo2Rtc.ExePath, log, true, true,
                    Detail: CameraNoteDetail.File,
                    Note: extra);
            }

            // 防火墙是关的，才轮到安全软件
            if (firewall.Suite.Length > 0)
                return new CameraDiagnosis(
                    $"「{firewall.Suite}」拦住了实时画面",
                    "Windows 防火墙是关着的，多半是它的网络防护把取流组件的 UDP 拦了。",
                    CameraGo2Rtc.ExePath, log, true, false,
                    Detail: CameraNoteDetail.File,
                    Action: "在它的白名单里放行下面这个文件；没有白名单就先退出它，再点一次「打开实时画面」。");
        }

        // 地址上有设备，但画面通道不理人：路由器隔离
        if (!pingOk)
            return new CameraDiagnosis(
                "摄像机的画面通道没有回应",
                "地址上有设备，但局域网画面通道不通。多半是路由器开了 AP 隔离 / 客户端隔离。",
                "", log, false,
                Detail: CameraNoteDetail.AddressTag,
                AddressA: cameraIp,
                Tag: mac,
                Action: "到路由器里关掉 AP 隔离 / 客户端隔离，再点一次。");

        return new CameraDiagnosis(
            "画面握手被拒",
            "地址能通、防火墙也没拦，多半是米家 App 正占着这台设备的会话。",
            "", log, false,
            Action: "把米家 App 里的实时画面退出来，再点一次「打开实时画面」。");
    }
}
