// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace MiHomeHub.Services.ThirdParty.Midea;

/// <summary>扫描到的一台美的设备：发现回包里能拿到的全部静态信息。</summary>
internal sealed record MideaScanResult(
    string Ip,
    int Port,
    long DeviceId,
    string Name,
    string SerialNumber,
    int DeviceType,
    int Version);

/// <summary>
/// 美的局域网发现（调研文档 2.2）：向 6445 与 20086 各发一次广播，
/// 回包按首字节分三代——<c>&lt;?xml</c> 是 V1、<c>5A5A</c> 是 V2、<c>8370</c> 是 V3。
/// <para>
/// V2 / V3 的设备名、型号、序列号和端口都藏在回包里：V3 先剥掉 8 字节 8370 头与 16 字节尾哈希，
/// 再用固定密钥解 5A5A 报文即可，<b>发现阶段不需要账号</b>。
/// </para>
/// </summary>
internal static class MideaDiscovery
{
    /// <summary>72 字节固定探测包，末 32 字节是固定盐，改一个字节设备就不回。</summary>
    public static readonly byte[] DiscoveryMessage =
    {
        0x5A, 0x5A, 0x01, 0x11, 0x48, 0x00, 0x92, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x7F, 0x75, 0xBD, 0x6B, 0x3E, 0x4F, 0x8B, 0x76,
        0x2E, 0x84, 0x9C, 0x6E, 0x57, 0x8D, 0x65, 0x90,
        0x03, 0x6E, 0x9D, 0x43, 0x42, 0xA5, 0x0F, 0x1F,
        0x56, 0x9E, 0xB8, 0xEC, 0x91, 0x8E, 0x92, 0xE5,
    };

    private static readonly int[] Ports = { 6445, 20086 };

    /// <summary>
    /// 广播并收集 <paramref name="window"/> 内的回包。手工 IP 也发同一份探测包（单播），
    /// 用于路由器挡住广播的现场。
    /// <paramref name="stopOnDeviceId"/> 指定时只等这一台的回包：收到就立刻返回，不白等满整个窗口
    /// （缓存里恢复的设备补扫要的就是这一台，等满 1.2 秒会把每次点击都拖慢）。
    /// </summary>
    public static async Task<IReadOnlyList<MideaScanResult>> ScanAsync(
        TimeSpan window, IReadOnlyList<string> extraHosts, CancellationToken ct, long? stopOnDeviceId = null)
    {
        var hits = new ConcurrentDictionary<long, MideaScanResult>();
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)) { EnableBroadcast = true };
        try { udp.Client.ReceiveBufferSize = 64 * 1024; }
        catch (SocketException) { /* 缓冲区调不大不影响收包 */ }
        try
        {
            // 单播探测碰到没开端口的主机会触发 ICMP 端口不可达，Windows 默认把下一次 Receive 变成
            // ConnectionReset 异常，扫描循环会直接退出、一台都扫不到；关掉这个行为即可当普通丢包处理
            udp.Client.IOControl(unchecked((IOControlCode)(-1744830452)), new byte[] { 0, 0, 0, 0 }, null);
        }
        catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException)
        {
            // 非 Windows 或系统不支持时忽略，按原逻辑收包
        }

        var targets = new List<IPEndPoint>();
        foreach (var port in Ports) targets.Add(new IPEndPoint(IPAddress.Broadcast, port));
        // 全局广播在装了 TUN 虚拟网卡（Clash 等）的机器上可能被路由吞掉，
        // 表现为「设备明明在线却一台都扫不到」：再按每块真实网卡的子网广播各发一份。
        foreach (var subnet in LocalSubnetBroadcasts())
        {
            foreach (var port in Ports)
            {
                if (targets.Any(t => t.Port == port && t.Address.Equals(subnet))) continue;
                targets.Add(new IPEndPoint(subnet, port));
            }
        }
        foreach (var host in extraHosts)
        {
            if (!IPAddress.TryParse(host.Trim(), out var address)) continue;
            foreach (var port in Ports) targets.Add(new IPEndPoint(address, port));
        }

        using var scanCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        scanCts.CancelAfter(window);

        // 每个目标发两遍：UDP 丢包在 2.4G 上是常态，重扫一次比等 5 分钟便宜
        for (var round = 0; round < 2; round++)
        {
            foreach (var target in targets)
            {
                try { await udp.SendAsync(DiscoveryMessage, target, scanCts.Token); }
                catch (Exception ex) when (ex is SocketException or OperationCanceledException) { /* 单个目标失败不影响其他 */ }
            }
            if (round == 0)
            {
                try { await Task.Delay(150, scanCts.Token); }
                catch (OperationCanceledException) { break; }
            }
        }

        var socketErrors = 0;
        while (!scanCts.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try { received = await udp.ReceiveAsync(scanCts.Token); }
            catch (OperationCanceledException) { break; }
            catch (SocketException)
            {
                // 偶发的端口不可达 / 重置不打断整轮扫描；连续异常才认为套接字已经不可用
                if (++socketErrors > 8) break;
                continue;
            }
            socketErrors = 0;

            if (!TryParse(received.Buffer, received.RemoteEndPoint.Address.ToString(), out var hit, out _))
                continue;
            hits[hit!.DeviceId] = hit;
            if (stopOnDeviceId is { } want && hit.DeviceId == want) break;
        }

        return hits.Values.OrderBy(h => h.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// 每块已启用网卡的子网广播地址（如 192.168.31.255）：
    /// 只发 255.255.255.255 时，TUN 虚拟网卡会把包截走，设备收不到也回不来。
    /// </summary>
    private static IReadOnlyList<IPAddress> LocalSubnetBroadcasts()
    {
        var result = new List<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var mask = unicast.IPv4Mask;
                    if (mask is null) continue;
                    var address = unicast.Address.GetAddressBytes();
                    var maskBytes = mask.GetAddressBytes();
                    if (maskBytes.Length != 4) continue;
                    // 169.254.x.x 是自动私有地址，发出去也没有设备会回
                    if (address[0] == 169 && address[1] == 254) continue;
                    var broadcast = new byte[4];
                    for (var i = 0; i < 4; i++) broadcast[i] = (byte)(address[i] | ~maskBytes[i]);
                    var ip = new IPAddress(broadcast);
                    if (!result.Contains(ip)) result.Add(ip);
                }
            }
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
        {
            // 枚举网卡失败时保留全局广播这一条路
        }
        return result;
    }

    /// <summary>解析一条发现回包；失败时 <paramref name="error"/> 给一句原因，探针原样落盘。</summary>
    public static bool TryParse(byte[] data, string remoteIp, out MideaScanResult? result, out string error)
    {
        result = null;
        error = "";
        if (data.Length < 20) { error = "回包太短"; return false; }

        // V1：XML，只认设备号与端口（msmart-ng 也没实现 V1 的状态读取）
        if (data[0] == (byte)'<')
        {
            try
            {
                var doc = XDocument.Parse(Encoding.UTF8.GetString(data));
                var device = doc.Descendants("device").FirstOrDefault();
                if (device == null) { error = "XML 里没有 device 节点"; return false; }
                var idText = (string?)device.Attribute("deviceId") ?? "0";
                _ = long.TryParse(idText, out var deviceId);
                var v1Port = int.TryParse((string?)device.Attribute("port"), out var p) ? p : 6444;
                result = new MideaScanResult(remoteIp, v1Port, deviceId, "美的设备", "", 0, 1);
                return true;
            }
            catch (Exception ex) when (ex is System.Xml.XmlException or InvalidOperationException)
            {
                error = $"V1 XML 解析失败：{ex.Message}";
                return false;
            }
        }

        int version;
        ReadOnlySpan<byte> packet;
        if (data[0] == 0x5A && data[1] == 0x5A)
        {
            version = 2;
            packet = data;
        }
        else if (data[0] == 0x83 && data[1] == 0x70)
        {
            version = 3;
            if (data.Length < 8 + 56 + 16) { error = "V3 回包太短"; return false; }
            packet = data.AsSpan(8, data.Length - 8 - 16);
        }
        else
        {
            error = $"未知回包：{MideaCrypto.ToHex(data.AsSpan(0, Math.Min(4, data.Length)))}";
            return false;
        }

        if (packet.Length < 56) { error = "5A5A 报文太短"; return false; }
        var length = BinaryPrimitives.ReadUInt16LittleEndian(packet[4..6]);
        if (length < 56 || packet.Length < length) { error = $"5A5A 长度不符：{length}"; return false; }
        packet = packet[..length];

        var deviceIdValue = ReadDeviceId(packet[20..28]);

        byte[] decrypted;
        try { decrypted = MideaCrypto.AesEcbDecrypt(MideaCrypto.FixedKey, packet[40..^16].ToArray()); }
        catch (CryptographicException ex) { error = $"解密失败：{ex.Message}"; return false; }

        if (decrypted.Length < 41) { error = "解密内容太短"; return false; }

        var ip = $"{decrypted[3]}.{decrypted[2]}.{decrypted[1]}.{decrypted[0]}";
        var port = BinaryPrimitives.ReadUInt16LittleEndian(decrypted.AsSpan(4, 2));
        var sn = Encoding.ASCII.GetString(decrypted, 8, 32).TrimEnd('\0');
        var nameLength = decrypted[40];
        if (41 + nameLength > decrypted.Length) nameLength = (byte)(decrypted.Length - 41);
        var name = Encoding.ASCII.GetString(decrypted, 41, nameLength).TrimEnd('\0');

        // 设备名形如 net_ac_F7B4，第二段是型号码的十六进制；个别设备名字不合这个格式时按「未知型号」处理，
        // 不能抛异常——扫描循环里一台设备的怪名字会把整轮美的发现都打断，网里所有设备都扫不到
        var deviceType = 0;
        var parts = name.Split('_');
        if (parts.Length > 1
            && !int.TryParse(parts[1], System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out deviceType))
            deviceType = 0;

        // 回包自报 IP 与来源不一致时以来源为准（NAT / 多网卡都会出现）
        if (ip != remoteIp && IPAddress.TryParse(ip, out _)) ip = remoteIp;

        result = new MideaScanResult(ip, port == 0 ? 6444 : port, deviceIdValue,
            string.IsNullOrWhiteSpace(name) ? "美的设备" : name, sn, deviceType, version);
        return true;
    }

    /// <summary>设备号在头里只占 6 字节，按无符号小端读。</summary>
    private static long ReadDeviceId(ReadOnlySpan<byte> bytes)
    {
        long value = 0;
        for (var i = 5; i >= 0; i--) value = (value << 8) | bytes[i];
        return value;
    }
}
