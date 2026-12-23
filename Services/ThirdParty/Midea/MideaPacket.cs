// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace MiHomeHub.Services.ThirdParty.Midea;

/// <summary>
/// V2 的 5A5A 封包：40 字节头 + AES-128-ECB(固定密钥) 报文 + 16 字节 MD5 签名。
/// 头里的时间戳只是给设备看的新鲜度，不参与校验，抄本地时间即可。
/// </summary>
internal static class MideaPacket
{
    public const int HeaderLength = 40;

    public static byte[] Encode(long deviceId, ReadOnlySpan<byte> frame)
    {
        var encrypted = MideaCrypto.AesEcbEncrypt(MideaCrypto.FixedKey, frame.ToArray());
        var packet = new byte[HeaderLength + encrypted.Length + 16];

        packet[0] = 0x5A;
        packet[1] = 0x5A;
        packet[2] = 0x01;
        packet[3] = 0x11;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4), (ushort)packet.Length);
        packet[6] = 0x20;
        packet[7] = 0x00;
        // [8..11] 消息号，留 0
        WriteTimestamp(packet.AsSpan(12, 8));
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(20, 8), deviceId);
        // [28..39] 保留
        encrypted.CopyTo(packet, HeaderLength);

        var hash = MideaCrypto.Sign(packet.AsSpan(0, packet.Length - 16));
        hash.CopyTo(packet, packet.Length - 16);
        return packet;
    }

    /// <summary>解包：校验签名并返回内层 AA 帧。签名不对说明不是这台设备的包。</summary>
    public static bool TryDecode(ReadOnlySpan<byte> packet, out byte[] frame)
    {
        frame = Array.Empty<byte>();
        if (packet.Length < HeaderLength + 32 || packet[0] != 0x5A || packet[1] != 0x5A) return false;

        var length = BinaryPrimitives.ReadUInt16LittleEndian(packet[4..6]);
        if (length < HeaderLength + 32 || packet.Length < length) return false;
        packet = packet[..length];

        var rxHash = packet[^16..];
        if (!CryptographicOperations.FixedTimeEquals(MideaCrypto.Sign(packet[..^16]), rxHash)) return false;

        try
        {
            frame = MideaCrypto.AesEcbDecrypt(MideaCrypto.FixedKey, packet[HeaderLength..^16].ToArray());
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>从 5A5A 包头里取设备号（发现回包不解密也能先认设备）。</summary>
    public static long DeviceIdOf(ReadOnlySpan<byte> packet) =>
        packet.Length >= 26 ? BinaryPrimitives.ReadInt64LittleEndian(packet[20..28]) : 0;

    private static void WriteTimestamp(Span<byte> target)
    {
        var now = DateTime.UtcNow;
        target[0] = (byte)(now.Millisecond / 10);
        target[1] = (byte)now.Second;
        target[2] = (byte)now.Minute;
        target[3] = (byte)now.Hour;
        target[4] = (byte)now.Day;
        target[5] = (byte)now.Month;
        target[6] = (byte)(now.Year % 100);
        target[7] = (byte)(now.Year / 100);
    }
}

/// <summary>
/// V3 的 8370 封包（调研文档 2.3）：
/// 头 6 字节 + 2 字节包号 + AES-256-CBC(本地密钥，iv=0) 载荷 + 32 字节 SHA256。
/// <para>
/// 本地密钥不是密码：用云端下发的 key 和握手回包做一次 CBC 解密再异或得到，
/// 握手请求的载荷就是云端 token。没有 token 连不上 V3 设备，这是硬约束。
/// </para>
/// </summary>
internal static class MideaV3Packet
{
    public const byte TypeHandshakeRequest = 0x0;
    public const byte TypeHandshakeResponse = 0x1;
    public const byte TypeEncryptedResponse = 0x3;
    public const byte TypeEncryptedRequest = 0x6;
    public const byte TypeError = 0xF;

    /// <summary>握手请求：6 字节头（类型 0）+ 2 字节包号 + token 原文。</summary>
    public static byte[] EncodeHandshake(int packetId, byte[] token)
    {
        var packet = new byte[8 + token.Length];
        packet[0] = 0x83;
        packet[1] = 0x70;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), (ushort)token.Length);
        packet[4] = 0x20;
        packet[5] = TypeHandshakeRequest;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6, 2), (ushort)(packetId & 0xFFF));
        token.CopyTo(packet, 8);
        return packet;
    }

    /// <summary>取握手回包的 64 字节（32 密文 + 32 校验）。</summary>
    public static bool TryDecodeHandshake(ReadOnlySpan<byte> packet, out byte[] payload)
    {
        payload = Array.Empty<byte>();
        if (packet.Length < 8 + 64 || packet[0] != 0x83 || packet[1] != 0x70) return false;
        if ((packet[5] & 0xF) != TypeHandshakeResponse) return false;
        payload = packet[8..(8 + 64)].ToArray();
        return true;
    }

    /// <summary>
    /// 由握手回包算本地密钥：CBC 解出 32 字节 → 校验 SHA256 → 与云密钥异或。
    /// </summary>
    public static bool TryDeriveLocalKey(byte[] cloudKey, byte[] handshakePayload, out byte[] localKey)
    {
        localKey = Array.Empty<byte>();
        if (cloudKey.Length is not (16 or 32) || handshakePayload.Length != 64) return false;

        var decrypted = MideaCrypto.AesCbcDecryptRaw(cloudKey, handshakePayload[..32]);
        var expected = SHA256.HashData(decrypted);
        if (!CryptographicOperations.FixedTimeEquals(expected, handshakePayload[32..])) return false;

        localKey = MideaCrypto.Xor(decrypted, cloudKey);
        return true;
    }

    /// <summary>加密请求：载荷 = 2 字节包号 + 数据 + 随机补齐，补齐字节数记在包头高 4 位。</summary>
    public static byte[] EncodeEncrypted(byte[] localKey, int packetId, ReadOnlySpan<byte> data)
    {
        var remainder = (data.Length + 2) % 16;
        var pad = remainder == 0 ? 0 : 16 - remainder;

        var plain = new byte[2 + data.Length + pad];
        BinaryPrimitives.WriteUInt16BigEndian(plain.AsSpan(0, 2), (ushort)(packetId & 0xFFF));
        data.CopyTo(plain.AsSpan(2));
        if (pad > 0) RandomNumberGenerator.Fill(plain.AsSpan(2 + data.Length, pad));

        var packet = new byte[6 + plain.Length + 32];
        packet[0] = 0x83;
        packet[1] = 0x70;
        // 长度字段不含 2 字节包号（设备按「包号 + 长度 + 8」算总包长）
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), (ushort)(plain.Length - 2 + 32));
        packet[4] = 0x20;
        packet[5] = (byte)((pad << 4) | TypeEncryptedRequest);
        MideaCrypto.AesCbcEncryptRaw(localKey, plain).CopyTo(packet, 6);

        var hash = MideaCrypto.Sha256(packet.AsSpan(0, 6), plain);
        hash.CopyTo(packet, packet.Length - 32);
        return packet;
    }

    /// <summary>解加密回包：校验 SHA256 后去掉包号与补齐，得到内层 5A5A 报文。</summary>
    public static bool TryDecodeEncrypted(ReadOnlySpan<byte> packet, byte[] localKey, out byte[] payload)
    {
        payload = Array.Empty<byte>();
        if (packet.Length < 6 + 2 + 32 || packet[0] != 0x83 || packet[1] != 0x70) return false;
        var type = packet[5] & 0xF;
        // 上游接收侧同时接受 0x3（加密响应）与 0x6（加密消息），个别固件回包类型标成 0x6
        if (type != TypeEncryptedResponse && type != TypeEncryptedRequest) return false;

        var length = BinaryPrimitives.ReadUInt16BigEndian(packet[2..4]);
        if (packet.Length < length + 8) return false;

        var header = packet[..6];
        var encrypted = packet[6..(length + 8 - 32)];
        var rxHash = packet[(length + 8 - 32)..(length + 8)];
        if (encrypted.Length == 0 || encrypted.Length % 16 != 0) return false;

        var decrypted = MideaCrypto.AesCbcDecryptRaw(localKey, encrypted.ToArray());
        if (!CryptographicOperations.FixedTimeEquals(MideaCrypto.Sha256(header, decrypted), rxHash)) return false;

        var pad = packet[5] >> 4;
        var end = decrypted.Length - pad;
        if (end < 2) return false;
        payload = decrypted[2..end];
        return true;
    }
}
