// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Security.Cryptography;
using System.Text;

namespace MiHomeHub.Services.MacOS;

/// <summary>
/// macOS 侧凭证保护：AES-256-GCM 自包含加密串，密钥由 <see cref="MacPlatformIdentity"/> 的本机材料派生。
/// <para>
/// 为什么不用登录钥匙串：项目是 ad-hoc 签名，每重新编译一次签名（cdhash）就变一次，
/// 系统会把新程序当成「另一个应用」，于是每出一版新构建就弹一次
/// 「MiHomeHub 想使用登录钥匙串，请输入钥匙串密码」的系统授权框。
/// 用户看到这个只会当成可疑软件；更糟的是没人点的时候
/// <c>SecKeychainFindGenericPassword</c> 会挂在 securityd 上不返回，把调用线程卡住。
/// 现在整条路径都不碰钥匙串，系统永远不会再弹框。
/// </para>
/// <para>
/// 代价说清楚：这层是「本机绑定加密」，不是系统托管的密钥库。
/// 密钥跟着 IOPlatformUUID 走，文件被拷到别的机器就解不开；同一台机器上的其他账户
/// 靠 0600 文件权限挡住（拿得到文件就解得开，这一点不如钥匙串）。
/// 也防不住同一用户下能读本进程内存的恶意程序。开源 + 自签分发场景下这是合理取舍。
/// </para>
/// <para>
/// 格式：<c>mhhenc1:</c> + base64( salt[16] | nonce[12] | ciphertext | tag[16] )。
/// 版本号写在前缀里，将来换算法改前缀即可，读的时候只认这一个。
/// </para>
/// </summary>
internal static class MacSecretFile
{
    /// <summary>密文标记前缀（只认这一个；旧版的 <c>keychain:</c> 已经不读）。</summary>
    public const string Prefix = "mhhenc1:";

    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;

    /// <summary>HKDF 的 info：把密钥绑定到「这个应用的这份 auth.json」，换用途就是另一把钥匙。</summary>
    private static readonly byte[] Info = Encoding.UTF8.GetBytes("MiHomeHub/auth.json/v1");

    /// <summary>内容是不是本格式的密文。</summary>
    public static bool IsEncrypted(string text)
        => !string.IsNullOrEmpty(text) && text.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>加密；失败返回 null（调用方按「不落盘」处理，绝不回退明文）。</summary>
    public static string? TryProtect(string plain)
    {
        if (plain is null) return null;
        try
        {
            var salt = RandomNumberGenerator.GetBytes(SaltSize);
            var nonce = RandomNumberGenerator.GetBytes(NonceSize);
            var key = DeriveKey(salt);
            var body = Encoding.UTF8.GetBytes(plain);
            var cipher = new byte[body.Length];
            var tag = new byte[TagSize];

            using (var aes = new AesGcm(key, TagSize))
                aes.Encrypt(nonce, body, cipher, tag);

            var blob = new byte[SaltSize + NonceSize + cipher.Length + TagSize];
            Buffer.BlockCopy(salt, 0, blob, 0, SaltSize);
            Buffer.BlockCopy(nonce, 0, blob, SaltSize, NonceSize);
            Buffer.BlockCopy(cipher, 0, blob, SaltSize + NonceSize, cipher.Length);
            Buffer.BlockCopy(tag, 0, blob, SaltSize + NonceSize + cipher.Length, TagSize);

            return Prefix + Convert.ToBase64String(blob);
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"[auth] 本机加密失败：{ex.Message}");
            return null;
        }
    }

    /// <summary>解密；换机 / 换主板 / 文件损坏一律返回 null，由调用方按「未登录」处理。</summary>
    public static string? TryUnprotect(string text)
    {
        if (!IsEncrypted(text)) return null;
        try
        {
            var blob = Convert.FromBase64String(text[Prefix.Length..]);
            if (blob.Length < SaltSize + NonceSize + TagSize) return null;

            var salt = blob[..SaltSize];
            var nonce = blob[SaltSize..(SaltSize + NonceSize)];
            var cipherLength = blob.Length - SaltSize - NonceSize - TagSize;
            var cipher = blob[(SaltSize + NonceSize)..(SaltSize + NonceSize + cipherLength)];
            var tag = blob[(SaltSize + NonceSize + cipherLength)..];

            var key = DeriveKey(salt);
            var plain = new byte[cipher.Length];
            using (var aes = new AesGcm(key, TagSize))
                aes.Decrypt(nonce, cipher, tag, plain);

            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex)
        {
            // GCM 校验失败 / 换了本机：都属于「解不开」，日志留一条，界面按未登录走。
            DesktopLog.Write($"[auth] 本机密文解密失败：{ex.Message}");
            return null;
        }
    }

    private static byte[] DeriveKey(byte[] salt)
        => HKDF.DeriveKey(HashAlgorithmName.SHA256, MacPlatformIdentity.GetKeyMaterial(), KeySize, salt, Info);
}
