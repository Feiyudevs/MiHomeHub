// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Runtime.InteropServices;

namespace MiHomeHub.Services;

/// <summary>
/// 当前构建的身份：运行平台 / 发行线（内核）/ 架构。
/// 后台的版本记录按「平台 + 内核 + 架构」分成一条条发行线，客户端只报自己的那条线，
/// 免得 Windows、macOS 或者同平台的另一套界面内核（如 WinUI3）互相拿到对方的安装包。
/// </summary>
internal static class PlatformInfo
{
    /// <summary>
    /// 运行平台，与后台版本记录的平台字段同一套写法（后台下拉里的 <c>Windows</c> / <c>macOS</c>）。
    /// 同一份源码两个平台各编一次，所以按运行平台算，不能写死。
    /// </summary>
    public static string Platform => OperatingSystem.IsMacOS() ? "macOS" : "Windows";

    /// <summary>是不是 Windows。界面层判平台一律走这里，不直接调 OperatingSystem。</summary>
    public static bool IsWindows => OperatingSystem.IsWindows();

    /// <summary>是不是 macOS。同上，界面层只认这个入口。</summary>
    public static bool IsMacOS => OperatingSystem.IsMacOS();

    /// <summary>
    /// 发行线（内核）标识，编译期固定，一个构建只能是一个值。
    /// 本项目目前只有一套 Avalonia 构建，用平台默认线 <c>default</c>；
    /// 将来另起一套界面（例如 WinUI3）时，新构建改成自己的名字，老的仍是 default。
    /// </summary>
    public const string Kernel = "default";

    /// <summary>进程实际架构（x64 构建在 ARM64 上跑模拟也是 x64，正好对上它自己需要的包）。</summary>
    public static string Arch => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.Arm64 => "arm64",
        Architecture.X64 => "x64",
        Architecture.X86 => "x86",
        Architecture.Arm => "arm",
        _ => "universal",
    };

    /// <summary>
    /// 后台回传的内核是否就是本机这条线。留空视为后台没标（老清单），放行。
    /// 内核不符说明后台根本没有本构建的版本，调用方应回落 GitHub 清单，而不是装一个别的内核。
    /// </summary>
    public static bool MatchesKernel(string? kernel)
        => string.IsNullOrWhiteSpace(kernel)
           || kernel.Trim().Equals(Kernel, StringComparison.OrdinalIgnoreCase);

    /// <summary>架构只认本机架构或 universal；arm64 不会被喂一个 x64 包。</summary>
    public static bool MatchesArch(string? arch)
    {
        if (string.IsNullOrWhiteSpace(arch)) return true;
        var a = arch.Trim();
        return a.Equals(Arch, StringComparison.OrdinalIgnoreCase)
               || a.Equals("universal", StringComparison.OrdinalIgnoreCase);
    }
}
