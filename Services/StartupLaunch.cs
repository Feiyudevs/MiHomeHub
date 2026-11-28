// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;

namespace MiHomeHub.Services;

/// <summary>
/// 判断当前进程是怎么起来的：手动打开（点图标 / 开始菜单）还是系统开机自启拉起。
/// <para>
/// 开机自启只该在后台跑，把主界面弹给用户会很突兀；手动打开则一定要看到界面。
/// </para>
/// </summary>
public static class StartupLaunch
{
    private const string AutostartArg = "--autostart";

    /// <summary>true = 本次进程是开机自启拉起的（Run 键里带了 --autostart）。</summary>
    public static bool IsAutostart { get; } = Detect();

    /// <summary>本次进程要静默驻留托盘、不显示主界面：开机自启且没勾「开机启动后显示主界面」。</summary>
    public static bool Silent => IsAutostart && !AppSettingsStore.ShowOnAutostart;

    private static bool Detect()
    {
        foreach (var argument in Environment.GetCommandLineArgs())
        {
            if (string.Equals(argument, AutostartArg, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
