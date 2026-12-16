// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Security.Cryptography;
using System.Text;

namespace MiHomeHub.Services.ThirdParty.Gree;

/// <summary>格力两代加密：v1 是 AES-128-ECB，v2 是 AES-128-GCM（固定 nonce + 固定 AAD）。</summary>
internal enum GreeCipherKind
{
    V1,
    V2,
}

/// <summary>
/// 格力 <c>pack</c> 字段的编解码。
/// <para>
/// 协议事实（不是猜的）：v1 用全设备统一的固定密钥、PKCS7 填充、整段 base64；
/// v2 的 nonce 与 AAD 也是固定串，认证标签单独放在信封的 <c>tag</c> 字段里。
/// 绑定成功设备会下发一把 16 字节会话密钥，后续报文换成它——加密算法不变，只换密钥。
/// </para>
/// <para>
/// 明文都是 JSON；v1 解密时尾部填充可能带出多余字节，按最后一个 <c>}</c> 截断再解析。
/// </para>
/// </summary>
internal static class GreeCipher
{
    /// <summary>v1 的公共密钥：所有格力设备共用，仅用于扫描与绑定。</summary>
    public static readonly byte[] GenericKeyV1 = Encoding.ASCII.GetBytes("a3K8Bx%2r8Y7#xDh");

    /// <summary>v2 的公共密钥：仅用于扫描与绑定。</summary>
    public static readonly byte[] GenericKeyV2 = Encoding.ASCII.GetBytes("{yxAHAY_Lm6pbC/<");

    // v2 的 nonce / AAD 是协议里写死的常量，不同设备都一样
    private static readonly byte[] GcmNonce =
    {
        0x54, 0x40, 0x78, 0x44, 0x49, 0x67, 0x5A, 0x51, 0x6C, 0x5E, 0x63, 0x13,
    };

    private static readonly byte[] GcmAad = Encoding.ASCII.GetBytes("qualcomm-test");

    public static byte[] GenericKey(GreeCipherKind kind) => kind == GreeCipherKind.V2 ? GenericKeyV2 : GenericKeyV1;

    /// <summary>加密一段 JSON 明文；v2 额外返回认证标签（base64）。</summary>
    public static (string Pack, string? Tag) Encrypt(GreeCipherKind kind, byte[] key, string json)
    {
        var plain = Encoding.UTF8.GetBytes(json);
        if (kind == GreeCipherKind.V1)
        {
            using var aes = Aes.Create();
            aes.Key = key;
            aes.Mode = CipherMode.ECB;
            aes.Padding = PaddingMode.PKCS7;
            using var enc = aes.CreateEncryptor();
            var cipher = enc.TransformFinalBlock(plain, 0, plain.Length);
            return (Convert.ToBase64String(cipher), null);
        }

        using var gcm = new AesGcm(key, 16);
        var output = new byte[plain.Length];
        var tag = new byte[16];
        gcm.Encrypt(GcmNonce, plain, output, tag, GcmAad);
        return (Convert.ToBase64String(output), Convert.ToBase64String(tag));
    }

    /// <summary>解密 <c>pack</c>；算法 / 密钥 / 标签任一不对都返回 null，由调用方换下一组候选再试。</summary>
    public static string? Decrypt(GreeCipherKind kind, byte[] key, string pack, string? tag)
    {
        try
        {
            var data = Convert.FromBase64String(pack);
            if (kind == GreeCipherKind.V2)
            {
                if (string.IsNullOrEmpty(tag)) return null;
                var tagBytes = Convert.FromBase64String(tag);
                using var gcm = new AesGcm(key, 16);
                var plain = new byte[data.Length];
                gcm.Decrypt(GcmNonce, data, tagBytes, plain, GcmAad);
                return TrimToJson(Encoding.UTF8.GetString(plain));
            }

            using var aes = Aes.Create();
            aes.Key = key;
            aes.Mode = CipherMode.ECB;
            aes.Padding = PaddingMode.None;   // 手写去填充：部分固件的填充字节不规范
            using var dec = aes.CreateDecryptor();
            var raw = dec.TransformFinalBlock(data, 0, data.Length);
            var end = raw.Length;
            while (end > 0 && raw[end - 1] == 0) end--;   // 兼容 zero padding
            return TrimToJson(Encoding.UTF8.GetString(raw, 0, end));
        }
        catch
        {
            // 算法/密钥不匹配时解密必然抛：这本来就是「试下一组候选」的正常路径
            return null;
        }
    }

    private static string? TrimToJson(string text)
    {
        var end = text.LastIndexOf('}');
        if (end < 0) return null;
        return text[..(end + 1)];
    }
}
