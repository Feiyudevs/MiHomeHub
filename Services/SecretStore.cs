// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using MiHomeHub.Services.MacOS;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.Services;

/// <summary>
/// 登录凭证的落盘保护：Windows 用 DPAPI（当前用户作用域），macOS 用本机密钥派生的
/// AES-256-GCM 加密串。解不开时调用方按「未登录」处理。
/// <para>
/// <b>macOS 曾经用登录钥匙串，现已废弃</b>。原因是项目按 ad-hoc 签名分发，
/// 每重新编译一次签名就变，系统就会把新程序当成「另一个应用」，
/// 每出一版新构建都弹一次「想使用登录钥匙串，请输入钥匙串密码」——
/// 用户只会当成可疑软件，而且没人点的时候调用线程会挂在 securityd 上。
/// 现在整条链路都不碰钥匙串 API，系统永远不会再弹这个框。
/// 旧版留在钥匙串里的条目不再读取；文件里只剩 <c>keychain:</c> 标记的按未登录处理。
/// </para>
/// <para>
/// 为什么还要这层分派：两边的密文形态不同（DPAPI 是本地加密 blob，macOS 是自包含密文串），
/// 调用方不该关心平台差异。
/// </para>
/// </summary>
internal static class SecretStore
{
    /// <summary>macOS 旧版（≤1.0.x）的钥匙串标记，文件里只剩这一行；已经不读。</summary>
    private const string LegacyKeychainPrefix = "keychain:";

    /// <summary>内容是不是本工具保护过的（带对应平台的标记前缀）。</summary>
    public static bool IsProtected(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (OperatingSystem.IsWindows()) return DpapiStore.IsProtected(text);
        if (OperatingSystem.IsMacOS())
            return MacSecretFile.IsEncrypted(text) || IsLegacyKeychain(text);
        return false;
    }

    /// <summary>
    /// 文件里是不是旧版留下的「钥匙串里放着凭证」标记。
    /// 命中时调用方应直接按未登录处理，不要尝试读钥匙串——一读就会弹系统授权框。
    /// </summary>
    public static bool IsLegacyKeychain(string text)
        => OperatingSystem.IsMacOS() && text.StartsWith(LegacyKeychainPrefix, StringComparison.Ordinal);

    /// <summary>
    /// 返回要落盘的密文串；本机保护不可用时返回 null。
    /// <para>
    /// 返回 null 表示「这次保护没成功」：调用方必须放弃落盘（本进程内照样是登录状态），
    /// 不能退回明文——auth.json 里全是等价的账号权限，明文落盘等于把登录态白送。
    /// </para>
    /// </summary>
    public static string? Protect(string plain)
    {
        if (OperatingSystem.IsWindows()) return DpapiStore.Protect(plain);
        if (!OperatingSystem.IsMacOS()) return null;
        if (plain is null) return null;
        try
        {
            return MacSecretFile.TryProtect(plain);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>解密；前缀不符 / 换机 / 解密失败都返回 null。旧版钥匙串标记直接返回 null。</summary>
    public static string? Unprotect(string text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        if (OperatingSystem.IsWindows()) return DpapiStore.Unprotect(text);
        if (!OperatingSystem.IsMacOS()) return null;
        if (IsLegacyKeychain(text)) return null;   // 不再访问钥匙串
        try
        {
            return MacSecretFile.TryUnprotect(text);
        }
        catch
        {
            return null;
        }
    }
}
