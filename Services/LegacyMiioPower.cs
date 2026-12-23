// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services;

/// <summary>
/// 老米家 Wi-Fi 插座（chuangmi.plug.v3，米家智能插座增强版）的实时功率。
///
/// 这台设备的 MIoT 规格里只有主开关、USB 开关、指示灯和机身温度，没有功率属性；
/// 米家 App 里的「当前功率」走的是旧 miIO 局域网协议（命令 get_power，回值 × 0.01 = 瓦）。
/// 这里按旧协议直接向设备要一次功率，局域网读不到就返回 null，不影响云端轮询。
///
/// 协议：UDP 54321；先发 32 字节 hello（21 31 00 20 + 28 个 FF）拿设备 id 与设备时间戳，
/// 再把 JSON 请求用 token 派生的 AES-128-CBC 密钥加密发出：
/// key = MD5(token)，iv = MD5(key + token)，包头 16 字节 + MD5(包头 + token + 密文) 16 字节 + 密文。
/// </summary>
public static class LegacyMiioPower
{
    private const int Port = 54321;
    private const int HeaderLength = 16;
    private const int ChecksumLength = 16;
    private const int PacketHeaderLength = HeaderLength + ChecksumLength;

    /// <summary>会走旧 miIO 协议报实时功率的型号（只有增强版这一代）。</summary>
    public static bool Supports(string? model)
    {
        var m = (model ?? "").Trim();
        return string.Equals(m, "chuangmi.plug.v3", StringComparison.OrdinalIgnoreCase)
            || string.Equals(m, "chuangmi.plug.v3old", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>云端设备列表里的 token 是否可用：32 位十六进制，且不是全 0 / 全 F 的占位值。</summary>
    public static bool IsUsableToken(string? tokenHex)
    {
        if (tokenHex is not { Length: 32 }) return false;
        if (tokenHex is "00000000000000000000000000000000" or "ffffffffffffffffffffffffffffffff") return false;
        return TryParseHex(tokenHex, out var bytes) && bytes.Length == 16;
    }

    /// <summary>
    /// 向设备要一次当前功率（瓦）。超时、离线、token 不匹配或设备拒绝都返回 null。
    /// </summary>
    public static async Task<double?> ReadPowerWattsAsync(string ip, string tokenHex, TimeSpan timeout,
        CancellationToken ct = default)
    {
        if (!IPAddress.TryParse(ip, out var address) || address.AddressFamily != AddressFamily.InterNetwork) return null;
        if (!IsUsableToken(tokenHex) || !TryParseHex(tokenHex, out var token) || token.Length != 16) return null;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            using var udp = new UdpClient(address.AddressFamily);
            udp.Connect(new IPEndPoint(address, Port));

            // 先握手：拿设备 id 与设备时间戳，后面请求包的包头和校验都依赖它们
            await udp.SendAsync(BuildHelloPacket(), cts.Token).ConfigureAwait(false);
            var hello = await ReceiveAsync(udp, cts.Token).ConfigureAwait(false);
            if (hello == null || !TryReadHeader(hello, out _, out var deviceId, out var deviceTs)) return null;

            var request = BuildRequestPacket(token, deviceId, deviceTs, 1, "get_power", Array.Empty<object>());
            await udp.SendAsync(request, cts.Token).ConfigureAwait(false);
            var reply = await ReceiveAsync(udp, cts.Token).ConfigureAwait(false);
            if (reply == null) return null;

            return ParsePowerReply(reply, token);
        }
        catch (OperationCanceledException)
        {
            // 超时按读不到处理
            return null;
        }
        catch (SocketException)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    private static async Task<byte[]?> ReceiveAsync(UdpClient udp, CancellationToken ct)
    {
        var result = await udp.ReceiveAsync(ct).ConfigureAwait(false);
        return result.Buffer.Length > 0 ? result.Buffer : null;
    }

    /// <summary>握手包：魔数 + 长度 32 + 28 个 FF。</summary>
    internal static byte[] BuildHelloPacket()
    {
        var packet = new byte[32];
        packet[0] = 0x21;
        packet[1] = 0x31;
        packet[2] = 0x00;
        packet[3] = 0x20;
        for (var i = 4; i < packet.Length; i++) packet[i] = 0xFF;
        return packet;
    }

    /// <summary>按旧 miIO 协议组一个加密请求包。</summary>
    internal static byte[] BuildRequestPacket(byte[] token, uint deviceId, uint deviceTs, int id,
        string method, object[] parameters)
    {
        var payload = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters
        };
        var json = JsonSerializer.Serialize(payload);
        var jsonBytes = Encoding.UTF8.GetBytes(json);
        // 旧协议明文末尾带一个 0 字节（和 json 字符串一起加密）
        var plain = new byte[jsonBytes.Length + 1];
        jsonBytes.CopyTo(plain, 0);
        var encrypted = Encrypt(token, plain);

        var packet = new byte[PacketHeaderLength + encrypted.Length];
        var header = packet.AsSpan(0, HeaderLength);
        header[0] = 0x21;
        header[1] = 0x31;
        BinaryPrimitives.WriteUInt16BigEndian(header[2..], (ushort)packet.Length);
        BinaryPrimitives.WriteUInt32BigEndian(header[4..], 0);
        BinaryPrimitives.WriteUInt32BigEndian(header[8..], deviceId);
        BinaryPrimitives.WriteUInt32BigEndian(header[12..], unchecked(deviceTs + 1));

        var checksum = ComputeChecksum(packet.AsSpan(0, HeaderLength), token, encrypted);
        checksum.CopyTo(packet.AsSpan(HeaderLength, ChecksumLength));
        encrypted.CopyTo(packet.AsSpan(PacketHeaderLength));
        return packet;
    }

    /// <summary>解析 get_power 回包：校验头与校验和 → 解密 → 取 result[0] × 0.01 瓦。</summary>
    internal static double? ParsePowerReply(byte[] reply, byte[] token)
    {
        if (token.Length != 16 || !TryReadHeader(reply, out var totalLength, out _, out _)) return null;
        if (totalLength < PacketHeaderLength || totalLength > reply.Length) return null;

        var dataLength = totalLength - PacketHeaderLength;
        if (dataLength <= 0) return null;

        var data = reply.AsSpan(PacketHeaderLength, dataLength).ToArray();
        var expected = ComputeChecksum(reply.AsSpan(0, HeaderLength), token, data);
        if (!CryptographicOperations.FixedTimeEquals(expected, reply.AsSpan(HeaderLength, ChecksumLength)))
            return null;

        try
        {
            var plain = Decrypt(token, data);
            var end = plain.Length;
            while (end > 0 && plain[end - 1] == 0) end--;
            if (end == 0) return null;

            using var doc = JsonDocument.Parse(plain.AsSpan(0, end).ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("error", out _)) return null;
            if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Array) return null;
            if (result.GetArrayLength() == 0) return null;

            var first = result[0];
            double raw;
            if (first.ValueKind == JsonValueKind.Number) raw = first.GetDouble();
            else if (first.ValueKind == JsonValueKind.String &&
                     double.TryParse(first.GetString(), System.Globalization.NumberStyles.Float,
                         System.Globalization.CultureInfo.InvariantCulture, out var parsed)) raw = parsed;
            else return null;

            return raw * 0.01;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static bool TryReadHeader(byte[] packet, out int totalLength, out uint deviceId, out uint deviceTs)
    {
        totalLength = 0;
        deviceId = 0;
        deviceTs = 0;
        if (packet.Length < PacketHeaderLength) return false;
        if (packet[0] != 0x21 || packet[1] != 0x31) return false;
        totalLength = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2, 2));
        deviceId = BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(8, 4));
        deviceTs = BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(12, 4));
        return totalLength >= 32;
    }

    private static byte[] ComputeChecksum(ReadOnlySpan<byte> header, byte[] token, byte[] data)
    {
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        md5.AppendData(header);
        md5.AppendData(token);
        md5.AppendData(data);
        return md5.GetHashAndReset();
    }

    private static (byte[] Key, byte[] Iv) KeyIv(byte[] token)
    {
        var key = MD5.HashData(token);
        var ivInput = new byte[key.Length + token.Length];
        key.CopyTo(ivInput, 0);
        token.CopyTo(ivInput, key.Length);
        return (key, MD5.HashData(ivInput));
    }

    internal static byte[] Encrypt(byte[] token, byte[] plain)
    {
        var (key, iv) = KeyIv(token);
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.EncryptCbc(plain, iv, PaddingMode.PKCS7);
    }

    internal static byte[] Decrypt(byte[] token, byte[] cipher)
    {
        var (key, iv) = KeyIv(token);
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.DecryptCbc(cipher, iv, PaddingMode.PKCS7);
    }

    internal static bool TryParseHex(string hex, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (string.IsNullOrEmpty(hex) || hex.Length % 2 != 0) return false;
        var buffer = new byte[hex.Length / 2];
        for (var i = 0; i < buffer.Length; i++)
        {
            var hi = HexValue(hex[i * 2]);
            var lo = HexValue(hex[i * 2 + 1]);
            if (hi < 0 || lo < 0) return false;
            buffer[i] = (byte)((hi << 4) | lo);
        }
        bytes = buffer;
        return true;
    }

    private static int HexValue(char c) =>
        c is >= '0' and <= '9' ? c - '0'
        : c is >= 'a' and <= 'f' ? c - 'a' + 10
        : c is >= 'A' and <= 'F' ? c - 'A' + 10
        : -1;
}