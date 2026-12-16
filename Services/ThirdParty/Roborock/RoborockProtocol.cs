// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace MiHomeHub.Services.ThirdParty.Roborock;

/// <summary>
/// 一帧石头本地报文（已解密）。
/// <para>
/// 字段顺序照抄设备侧：version / seq / random / timestamp / protocol / payload。
/// <c>Seq</c> 在握手与 ping 里是请求号，在普通 RPC 里只是帧序号，
/// 业务请求的关联键是载荷里的 <c>id</c>（见 <see cref="RoborockLocalClient"/>）。
/// </para>
/// </summary>
internal sealed class RoborockMessage
{
    public string Version { get; init; } = RoborockProtocol.VersionV1;

    public int Seq { get; init; }

    /// <summary>握手时是客户端随机数，握手应答里是设备的 ack nonce（L01 加密要用）。</summary>
    public int Random { get; init; }

    public int Timestamp { get; init; }

    /// <summary>0 握手请求 / 1 握手应答 / 2 ping / 3 ping 应答 / 4 普通请求 / 5 普通应答。</summary>
    public int Protocol { get; init; }

    /// <summary>明文载荷；空载荷（握手 / ping）就是空数组。</summary>
    public byte[] Payload { get; init; } = Array.Empty<byte>();

    public bool ChecksumOk { get; init; } = true;
}

/// <summary>
/// 石头本地协议（58867）的帧编解码与两代加密。
/// <para>
/// 与 python-roborock 的 <c>roborock/protocol.py</c> 逐字节对齐：4 字节大端长度
/// （等于「报文 + CRC」的字节数）、3 字节版本、消息体、4 字节 CRC32；握手帧没有载荷但要带 CRC。
/// 长度前缀读回来不信：解析时按版本串扫描定位，长度只用于校验边界，设备偶尔多塞尾部字节也能消化。
/// </para>
/// <para>
/// 1.0 用 AES-128-ECB，密钥 = MD5(乱序时间戳 + localKey + 固定盐)；
/// L01 用 AES-256-GCM，密钥/IV/AAD 都由同一串派生，握手拿到 ack nonce 后才能解。
/// 时间戳乱序不是加密，只是把 <c>ts.ToString("x8")</c> 按 <c>[5,6,3,7,1,2,0,4]</c> 重排。
/// </para>
/// </summary>
internal static class RoborockProtocol
{
    public const string VersionV1 = "1.0";
    public const string VersionL01 = "L01";

    /// <summary>本地帧固定盐（设备固件里写死的字符串，不是密钥）。</summary>
    public const string Salt = "TXdfu$jyZ#TZHsg4";

    /// <summary>UDP 58866 广播的固定密钥（广播载荷只求「像石头报文」，不算隐私）。</summary>
    public const string BroadcastToken = "qWKYcdQWrbm9hPqe";

    public const int Port = 58867;
    public const int BroadcastPort = 58866;

    /// <summary>3 + 4 + 4 + 4 + 2 + 2 = 19 字节：载荷紧跟在头部之后，中间没有填充。</summary>
    private const int HeaderSize = 19;

    /// <summary>空载荷帧（握手应答 / RPC 确认）设备只发 17 字节头：省略了长度字段，也没有 CRC。</summary>
    private const int EmptyHeaderSize = 17;

    private const int ChecksumSize = 4;

    /// <summary>协议里的请求号：python 侧取 10000–32767，这里保持一致，避免和推送 id 撞。</summary>
    public static int NewRequestId() => Random.Shared.Next(10000, 32768);

    public static int Now() => (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>把时间戳转成协议里的 8 字符乱序十六进制串（ASCII 字节）。</summary>
    public static string EncodeTimestamp(int timestamp)
    {
        var hex = timestamp.ToString("x8");
        Span<char> chars = stackalloc char[8];
        int[] order = { 5, 6, 3, 7, 1, 2, 0, 4 };
        for (var i = 0; i < 8; i++) chars[i] = hex[order[i]];
        return new string(chars);
    }

    /// <summary>1.0 的 AES-128 密钥：MD5(乱序时间戳 + localKey + 盐)。</summary>
    public static byte[] DeriveV1Key(string localKey, int timestamp)
    {
        var input = Encoding.ASCII.GetBytes(EncodeTimestamp(timestamp) + localKey + Salt);
        return MD5.HashData(input);
    }

    /// <summary>L01 的 AES-256 密钥：SHA256(乱序时间戳 + localKey + 盐)。</summary>
    public static byte[] DeriveL01Key(string localKey, int timestamp)
    {
        var input = Encoding.ASCII.GetBytes(EncodeTimestamp(timestamp) + localKey + Salt);
        return SHA256.HashData(input);
    }

    /// <summary>L01 的 IV：SHA256(seq‖nonce‖timestamp)[0..12]。</summary>
    private static byte[] DeriveL01Iv(int timestamp, int nonce, int seq)
    {
        Span<byte> input = stackalloc byte[12];
        WriteBigEndian(input[..4], seq);
        WriteBigEndian(input[4..8], nonce);
        WriteBigEndian(input[8..], timestamp);
        return SHA256.HashData(input)[..12];
    }

    /// <summary>L01 的 AAD：seq‖connectNonce‖ackNonce‖nonce‖timestamp。</summary>
    private static byte[] DeriveL01Aad(int timestamp, int nonce, int seq, int connectNonce, int ackNonce)
    {
        var aad = new byte[20];
        WriteBigEndian(aad.AsSpan(0, 4), seq);
        WriteBigEndian(aad.AsSpan(4, 4), connectNonce);
        WriteBigEndian(aad.AsSpan(8, 4), ackNonce);
        WriteBigEndian(aad.AsSpan(12, 4), nonce);
        WriteBigEndian(aad.AsSpan(16, 4), timestamp);
        return aad;
    }

    /// <summary>
    /// 组一条完整帧。序列化顺序必须与设备一致：长度前缀 → 报文 → CRC32(报文)。
    /// 空载荷（握手 / ping）仍然带 CRC，因为对面按长度前缀收满整条报文。
    /// </summary>
    public static byte[] BuildFrame(
        RoborockMessage message, string localKey,
        int connectNonce = 0, int ackNonce = 0, bool prefixed = true)
    {
        var encrypted = Encrypt(message, localKey, connectNonce, ackNonce);
        var body = new byte[HeaderSize + encrypted.Length];
        WriteVersion(body, message.Version);
        WriteBigEndian(body.AsSpan(3, 4), message.Seq);
        WriteBigEndian(body.AsSpan(7, 4), message.Random);
        WriteBigEndian(body.AsSpan(11, 4), message.Timestamp);
        WriteBigEndian16(body.AsSpan(15, 2), message.Protocol);
        WriteBigEndian16(body.AsSpan(17, 2), encrypted.Length);
        encrypted.CopyTo(body.AsSpan(HeaderSize));

        var crc = Crc32(body);
        if (!prefixed)
        {
            var raw = new byte[body.Length + ChecksumSize];
            body.CopyTo(raw, 0);
            WriteBigEndian(raw.AsSpan(body.Length, 4), (int)crc);
            return raw;
        }

        var frame = new byte[4 + body.Length + ChecksumSize];
        // 长度 = 报文 + CRC，不含自身
        WriteBigEndian(frame.AsSpan(0, 4), body.Length + ChecksumSize);
        body.CopyTo(frame, 4);
        WriteBigEndian(frame.AsSpan(4 + body.Length, 4), (int)crc);
        return frame;
    }

    /// <summary>
    /// 从字节流里解析出尽可能多的完整帧。<paramref name="consumed"/> 指示调用方应从哪继续
    /// （半帧会原样留着，下一次拼上再解）。
    /// </summary>
    public static List<RoborockMessage> Parse(
        byte[] buffer, string localKey, int connectNonce, int ackNonce, out int consumed)
    {
        var messages = new List<RoborockMessage>();
        var offset = 0;
        consumed = 0;

        while (true)
        {
            var start = FindVersion(buffer, offset);
            if (start < 0)
            {
                // 没有版本串：整段都是噪声，直接丢掉
                consumed = buffer.Length;
                return messages;
            }
            if (buffer.Length - start < HeaderSize)
            {
                // 设备对握手应答 / 请求确认只发 17 字节的空帧（长度前缀也是 17）。
                // 不在这里收下，这 17 个字节就会一直卡在缓冲里，把下一条帧的头咬掉两字节
                if (buffer.Length - start >= EmptyHeaderSize && start >= 4
                    && ReadBigEndian(buffer.AsSpan(start - 4, 4)) == EmptyHeaderSize)
                {
                    messages.Add(new RoborockMessage
                    {
                        Version = Encoding.ASCII.GetString(buffer, start, 3),
                        Seq = ReadBigEndian(buffer.AsSpan(start + 3, 4)),
                        Random = ReadBigEndian(buffer.AsSpan(start + 7, 4)),
                        Timestamp = ReadBigEndian(buffer.AsSpan(start + 11, 4)),
                        Protocol = ReadBigEndian16(buffer.AsSpan(start + 15, 2)),
                    });
                    offset = start + EmptyHeaderSize;
                    consumed = offset;
                    continue;
                }
                consumed = start;
                return messages;
            }

            var version = Encoding.ASCII.GetString(buffer, start, 3);
            var seq = ReadBigEndian(buffer.AsSpan(start + 3, 4));
            var random = ReadBigEndian(buffer.AsSpan(start + 7, 4));
            var timestamp = ReadBigEndian(buffer.AsSpan(start + 11, 4));
            var protocol = ReadBigEndian16(buffer.AsSpan(start + 15, 2));
            var payloadLen = ReadBigEndian16(buffer.AsSpan(start + 17, 2));
            var end = start + HeaderSize + payloadLen;
            if (end > buffer.Length)
            {
                consumed = start;
                return messages;
            }

            byte[] encrypted = buffer.AsSpan(start + HeaderSize, payloadLen).ToArray();
            byte[] plain;
            try
            {
                plain = Decrypt(version, encrypted, localKey, timestamp, seq, random, connectNonce, ackNonce);
            }
            catch (CryptographicException)
            {
                // 密钥不对 / GCM 校验失败：这一帧不可用，跳过它的头继续找下一帧
                offset = start + 3;
                continue;
            }

            var checksumOk = true;
            var next = end;
            if (payloadLen > 0 && buffer.Length - end >= ChecksumSize)
            {
                checksumOk = ReadBigEndian(buffer.AsSpan(end, 4)) == unchecked((int)Crc32(buffer.AsSpan(start, end - start)));
                next = end + ChecksumSize;
            }

            messages.Add(new RoborockMessage
            {
                Version = version,
                Seq = seq,
                Random = random,
                Timestamp = timestamp,
                Protocol = protocol,
                Payload = plain,
                ChecksumOk = checksumOk,
            });
            offset = next;
            consumed = next;
        }
    }

    /// <summary>
    /// 普通 RPC 的载荷：<c>{"dps":{"101":"{...}"},"t":时间戳}</c>。
    /// 内层必须是<b>压缩后的 JSON 字符串</b>（带转义），设备按这个形状取命令。
    /// </summary>
    public static byte[] BuildRequestPayload(int requestId, string method, JsonArray? parameters, int timestamp)
    {
        var inner = new JsonObject
        {
            ["id"] = requestId,
            ["method"] = method,
            ["params"] = parameters ?? new JsonArray(),
        };
        var payload = new JsonObject
        {
            ["dps"] = new JsonObject { ["101"] = inner.ToJsonString() },
            ["t"] = timestamp,
        };
        return Encoding.UTF8.GetBytes(payload.ToJsonString());
    }

    /// <summary>把一帧本地报文解成明文载荷。</summary>
    private static byte[] Encrypt(RoborockMessage message, string localKey, int connectNonce, int ackNonce)
    {
        if (message.Payload.Length == 0) return Array.Empty<byte>();

        if (message.Version == VersionL01)
        {
            var key = DeriveL01Key(localKey, message.Timestamp);
            var iv = DeriveL01Iv(message.Timestamp, message.Random, message.Seq);
            var aad = DeriveL01Aad(message.Timestamp, message.Random, message.Seq, connectNonce, ackNonce);
            var cipher = new byte[message.Payload.Length];
            var tag = new byte[16];
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(iv, message.Payload, cipher, tag, aad);
            var result = new byte[cipher.Length + tag.Length];
            cipher.CopyTo(result, 0);
            tag.CopyTo(result, cipher.Length);
            return result;
        }

        using var ecb = Aes.Create();
        ecb.Key = DeriveV1Key(localKey, message.Timestamp);
        ecb.Mode = CipherMode.ECB;
        ecb.Padding = PaddingMode.PKCS7;
        using var encryptor = ecb.CreateEncryptor();
        return encryptor.TransformFinalBlock(message.Payload, 0, message.Payload.Length);
    }

    private static byte[] Decrypt(
        string version, byte[] encrypted, string localKey,
        int timestamp, int seq, int nonce, int connectNonce, int ackNonce)
    {
        if (encrypted.Length == 0) return Array.Empty<byte>();

        if (version == VersionL01)
        {
            if (encrypted.Length < 17) throw new CryptographicException("L01 载荷过短");
            var key = DeriveL01Key(localKey, timestamp);
            var iv = DeriveL01Iv(timestamp, nonce, seq);
            var aad = DeriveL01Aad(timestamp, nonce, seq, connectNonce, ackNonce);
            var cipher = encrypted.AsSpan(0, encrypted.Length - 16);
            var tag = encrypted.AsSpan(encrypted.Length - 16, 16);
            var plain = new byte[cipher.Length];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(iv, cipher, tag, plain, aad);
            return plain;
        }

        using var ecb = Aes.Create();
        ecb.Key = DeriveV1Key(localKey, timestamp);
        ecb.Mode = CipherMode.ECB;
        ecb.Padding = PaddingMode.PKCS7;
        using var decryptor = ecb.CreateDecryptor();
        return decryptor.TransformFinalBlock(encrypted, 0, encrypted.Length);
    }

    /// <summary>
    /// 用广播固定密钥解 UDP 58866 的报文；失败返回 null（不是石头，或格式不认识）。
    /// <para>
    /// 广播帧头和本地帧不是一套：版本(3) + 序号(4) + 协议/未知(2) + 2 字节长度 + 载荷 + CRC(4)，
    /// 载荷从第 11 字节开始。1.0 与 L01 的头部长度相同，只是加密方式不同。
    /// </para>
    /// </summary>
    public static byte[]? TryDecryptBroadcast(byte[] datagram)
    {
        try
        {
            if (datagram.Length < 11 + 1) return null;
            var version = Encoding.ASCII.GetString(datagram, 0, 3);
            if (version != VersionV1 && version != VersionL01) return null;

            var length = ReadBigEndian16(datagram.AsSpan(9, 2));
            if (length == 0 || datagram.Length < 11 + length) return null;

            if (version == VersionL01)
            {
                // L01 广播：明文 JSON + 16 字节 GCM tag，IV 取整帧前 9 字节的 SHA256
                if (length < 17) return null;
                var key = SHA256.HashData(Encoding.ASCII.GetBytes(BroadcastToken));
                var iv = SHA256.HashData(datagram.AsSpan(0, 9))[..12];
                var cipher = datagram.AsSpan(11, length - 16);
                var tag = datagram.AsSpan(11 + length - 16, 16);
                var plain = new byte[cipher.Length];
                using var aes = new AesGcm(key, 16);
                aes.Decrypt(iv, cipher, tag, plain);
                return plain;
            }

            using var ecb = Aes.Create();
            ecb.Key = Encoding.ASCII.GetBytes(BroadcastToken);
            ecb.Mode = CipherMode.ECB;
            ecb.Padding = PaddingMode.PKCS7;
            using var decryptor = ecb.CreateDecryptor();
            return decryptor.TransformFinalBlock(datagram, 11, length);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            return null;
        }
    }

    private static int FindVersion(byte[] buffer, int offset)
    {
        for (var i = offset; i <= buffer.Length - 3; i++)
        {
            if (buffer[i] != (byte)'1' && buffer[i] != (byte)'L') continue;
            if (buffer[i + 1] == (byte)'0' && buffer[i + 2] == (byte)'1' ) return i; // L01
            if (buffer[i] == (byte)'1' && buffer[i + 1] == (byte)'.' && buffer[i + 2] == (byte)'0') return i;
        }
        return -1;
    }

    private static void WriteVersion(byte[] buffer, string version)
    {
        buffer[0] = (byte)version[0];
        buffer[1] = (byte)version[1];
        buffer[2] = (byte)version[2];
    }

    private static void WriteBigEndian(Span<byte> target, int value)
    {
        target[0] = (byte)(value >> 24);
        target[1] = (byte)(value >> 16);
        target[2] = (byte)(value >> 8);
        target[3] = (byte)value;
    }

    private static void WriteBigEndian16(Span<byte> target, int value)
    {
        target[0] = (byte)(value >> 8);
        target[1] = (byte)value;
    }

    private static int ReadBigEndian(ReadOnlySpan<byte> source) =>
        (source[0] << 24) | (source[1] << 16) | (source[2] << 8) | source[3];

    private static int ReadBigEndian16(ReadOnlySpan<byte> source) => (source[0] << 8) | source[1];

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var crc = i;
            for (var j = 0; j < 8; j++)
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            table[i] = crc;
        }
        return table;
    }

    /// <summary>标准 CRC32（与 zlib / binascii.crc32 同参数），设备用它校验整条报文。</summary>
    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }
}
