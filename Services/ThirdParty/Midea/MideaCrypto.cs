// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Security.Cryptography;
using System.Text;

namespace MiHomeHub.Services.ThirdParty.Midea;

/// <summary>
/// 美的局域网协议的密码学部分（调研文档 2.3）：
/// 固定签名密钥派生的 AES-128-ECB 用来包 5A5A 报文，V3 再用设备云密钥走 AES-CBC。
/// <para>
/// 所有常量都来自公开实现（msmart-ng，MIT），这里只按文档结论重写，
/// 不引入任何设备专属秘密——V3 的 token / key 是每台设备一次性的，不进代码。
/// </para>
/// </summary>
internal static class MideaCrypto
{
    /// <summary>5A5A 报文的签名盐；网上公开的固定值，不是账号秘密。</summary>
    private const string SignKeyText = "xhdiwjnchekd4d512chdjx5d8e4c394D2D7S";

    public static readonly byte[] SignKey = Encoding.ASCII.GetBytes(SignKeyText);

    /// <summary>5A5A 报文体加密用的固定密钥 = MD5(签名盐)。</summary>
    public static readonly byte[] FixedKey = MD5.HashData(SignKey);

    public static byte[] AesEcbEncrypt(byte[] key, byte[] data)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.PKCS7;
        using var enc = aes.CreateEncryptor();
        return enc.TransformFinalBlock(data, 0, data.Length);
    }

    public static byte[] AesEcbDecrypt(byte[] key, byte[] data)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.PKCS7;
        using var dec = aes.CreateDecryptor();
        return dec.TransformFinalBlock(data, 0, data.Length);
    }

    /// <summary>
    /// V3 的 CBC 不加填充：长度由调用方自己补齐并记在包头，
    /// 这里多补一块会被设备当成脏数据。
    /// </summary>
    public static byte[] AesCbcEncryptRaw(byte[] key, byte[] data)
    {
        if (data.Length % 16 != 0)
            throw new ArgumentException("CBC 数据长度必须是 16 的整数倍", nameof(data));

        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.CBC;
        aes.IV = new byte[16];
        aes.Padding = PaddingMode.None;
        using var enc = aes.CreateEncryptor();
        return enc.TransformFinalBlock(data, 0, data.Length);
    }

    public static byte[] AesCbcDecryptRaw(byte[] key, byte[] data)
    {
        if (data.Length % 16 != 0)
            throw new ArgumentException("CBC 数据长度必须是 16 的整数倍", nameof(data));

        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.CBC;
        aes.IV = new byte[16];
        aes.Padding = PaddingMode.None;
        using var dec = aes.CreateDecryptor();
        return dec.TransformFinalBlock(data, 0, data.Length);
    }

    /// <summary>5A5A 报文的 16 字节 MD5 签名：md5(报文 + 签名盐)。</summary>
    public static byte[] Sign(ReadOnlySpan<byte> packet)
    {
        var buffer = new byte[packet.Length + SignKey.Length];
        packet.CopyTo(buffer);
        SignKey.AsSpan().CopyTo(buffer.AsSpan(packet.Length));
        return MD5.HashData(buffer);
    }

    public static byte[] Sha256(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        using var sha = SHA256.Create();
        var buffer = new byte[a.Length + b.Length];
        a.CopyTo(buffer);
        b.CopyTo(buffer.AsSpan(a.Length));
        return sha.ComputeHash(buffer);
    }

    public static byte[] Xor(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        var length = Math.Min(a.Length, b.Length);
        var result = new byte[length];
        for (var i = 0; i < length; i++) result[i] = (byte)(a[i] ^ b[i]);
        return result;
    }

    public static byte[] FromHex(string hex)
    {
        try { return Convert.FromHexString(hex.Replace(" ", "").Trim()); }
        catch (FormatException) { return Array.Empty<byte>(); }
    }

    public static string ToHex(ReadOnlySpan<byte> data) => Convert.ToHexString(data).ToLowerInvariant();
}
