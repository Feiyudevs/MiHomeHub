// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace MiHomeHub.Services.MacOS;

/// <summary>
/// 本机密钥根：优先取 IOPlatformUUID（整机标识，重装系统不变，换主板才变），
/// 取不到时退回一份 0600 的随机密钥文件。
/// <para>
/// 它只用来给 auth.json 派生 AES 密钥。挡的是「文件被拷到别的机器」；
/// 同一台机器上的其他账户靠 0600 文件权限挡住，拿得到文件的仍解得开。
/// 也挡不住同一用户下能读本进程内存的恶意程序——那种程序本来也拿得到明文 token。
/// 这是本机加密文件的固有上限，别把它当成钥匙串等价的安全级别。
/// </para>
/// <para>
/// 为什么不走 Process 调 <c>ioreg</c>：GUI 应用每次启动都 fork 一次进程没必要，
/// 而且 ioreg 的输出格式在不同系统版本上略有差别。这里直接问 IOKit 要属性，
/// 失败也只是走兜底，不会抛。
/// </para>
/// </summary>
internal static class MacPlatformIdentity
{
    private const string IOKit = "/System/Library/Frameworks/IOKit.framework/IOKit";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    /// <summary>kCFStringEncodingUTF8。</summary>
    private const uint Utf8 = 0x08000100;

    /// <summary>没有 IOPlatformUUID 时落盘的随机密钥文件名（与 auth.json 同目录）。</summary>
    private const string DeviceKeyFile = "device.key";

    private static readonly object Gate = new();
    private static byte[]? _material;

    /// <summary>取派生密钥用的原始材料（字节串）。首次调用算一次，之后复用。</summary>
    public static byte[] GetKeyMaterial()
    {
        lock (Gate)
        {
            if (_material is not null) return _material;

            var uuid = TryReadPlatformUuid();
            if (!string.IsNullOrEmpty(uuid))
            {
                _material = Encoding.UTF8.GetBytes("mihomehub-uuid:" + uuid);
                return _material;
            }

            _material = ReadOrCreateDeviceKey();
            return _material;
        }
    }

    /// <summary>问 IOKit 要 IOPlatformUUID；任何一步失败都返回 null，交给密钥文件兜底。</summary>
    private static string? TryReadPlatformUuid()
    {
        if (!OperatingSystem.IsMacOS()) return null;

        uint service = 0;
        IntPtr key = IntPtr.Zero;
        IntPtr value = IntPtr.Zero;
        try
        {
            // IOServiceMatching 返回的字典由 IOServiceGetMatchingService 接管，不需要我们释放。
            var matching = IOServiceMatching("IOPlatformExpertDevice");
            if (matching == IntPtr.Zero) return null;

            service = IOServiceGetMatchingService(IntPtr.Zero, matching);
            if (service == 0) return null;

            key = CFStringCreateWithCString(IntPtr.Zero, Encoding.UTF8.GetBytes("IOPlatformUUID\0"), Utf8);
            if (key == IntPtr.Zero) return null;

            value = IORegistryEntryCreateCFProperty(service, key, IntPtr.Zero, 0);
            if (value == IntPtr.Zero) return null;

            var buffer = new StringBuilder(64);
            if (!CFStringGetCString(value, buffer, buffer.Capacity, Utf8)) return null;

            var text = buffer.ToString().Trim();
            return text.Length == 0 ? null : text;
        }
        catch (Exception)
        {
            // 老系统没有这组符号 / IOKit 返回了意外类型：都当「取不到」处理。
            return null;
        }
        finally
        {
            if (key != IntPtr.Zero) CFRelease(key);
            if (value != IntPtr.Zero) CFRelease(value);
            if (service != 0) IOObjectRelease(service);
        }
    }

    /// <summary>退回方案：<c>~/Library/Application Support/Feiyu/MiHomeHub/device.key</c>，权限 0600。</summary>
    private static byte[] ReadOrCreateDeviceKey()
    {
        var path = Path.Combine(AppPaths.DataDir, DeviceKeyFile);
        try
        {
            if (File.Exists(path))
            {
                var existing = File.ReadAllBytes(path);
                if (existing.Length >= 32) return existing;
            }

            Directory.CreateDirectory(AppPaths.DataDir);
            var fresh = RandomNumberGenerator.GetBytes(32);
            var temp = path + ".tmp";
            File.WriteAllBytes(temp, fresh);
            if (OperatingSystem.IsMacOS())
                File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temp, path, overwrite: true);
            DesktopLog.Write("[auth] IOPlatformUUID 取不到，改用本机密钥文件");
            return fresh;
        }
        catch (Exception ex)
        {
            // 连密钥文件都写不进去：用进程内临时密钥。重启后读不回来（按未登录处理），
            // 但绝不因此退回明文落盘。
            DesktopLog.Write($"[auth] 无法写本机密钥文件：{ex.Message}");
            return RandomNumberGenerator.GetBytes(32);
        }
    }

    [DllImport(IOKit, EntryPoint = "IOServiceMatching")]
    private static extern IntPtr IOServiceMatching([MarshalAs(UnmanagedType.LPStr)] string name);

    [DllImport(IOKit, EntryPoint = "IOServiceGetMatchingService")]
    private static extern uint IOServiceGetMatchingService(IntPtr mainPort, IntPtr matching);

    [DllImport(IOKit, EntryPoint = "IORegistryEntryCreateCFProperty")]
    private static extern IntPtr IORegistryEntryCreateCFProperty(uint entry, IntPtr key, IntPtr allocator, uint options);

    [DllImport(IOKit, EntryPoint = "IOObjectRelease")]
    private static extern int IOObjectRelease(uint obj);

    [DllImport(CoreFoundation, EntryPoint = "CFStringCreateWithCString")]
    private static extern IntPtr CFStringCreateWithCString(IntPtr allocator, byte[] cString, uint encoding);

    /// <summary>CFIndex 在 64 位上就是 long；返回的 Boolean 是 1 字节。</summary>
    [DllImport(CoreFoundation, EntryPoint = "CFStringGetCString")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CFStringGetCString(IntPtr theString, StringBuilder buffer, long bufferSize, uint encoding);

    [DllImport(CoreFoundation, EntryPoint = "CFRelease")]
    private static extern void CFRelease(IntPtr handle);
}
