// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.ViewModels;
using MiHomeHub.Views;

namespace MiHomeHub.Services;

/// <summary>
/// 监控大屏的宿主：整台电脑只开一扇窗，重复点首页「监控」卡只把它叫到前面。
/// <para>
/// 窗关掉时由这里把 <see cref="CameraWallVm"/> 一并收掉——每一格自己的解码、声音、录像
/// 都跟着停（录到一半的先落盘），不会留下后台线程。
/// 和单路独立窗（<see cref="CameraPlayerHost"/>）互斥：同一台摄像头在窗里播时，大屏那格会先停下让位。
/// </para>
/// </summary>
public static class CameraWallHost
{
    private static CameraWallWindow? _window;

    public static bool IsOpen => _window != null;

    /// <summary>当前打开的大屏视图模型（AI 抓帧时从格子里取正在播的画面用）。</summary>
    internal static CameraWallVm? Current => _window?.DataContext as CameraWallVm;

    /// <summary>打开（或唤起）监控大屏。调用方负责保证当前家庭至少有一台摄像头。</summary>
    public static void Open(MainViewModel main)
    {
        if (_window is { } existing)
        {
            existing.ShowCentered();
            return;
        }

        var vm = new CameraWallVm(main);
        var window = new CameraWallWindow { DataContext = vm };
        _window = window;

        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_window, window)) _window = null;
            vm.Dispose();
        };

        window.ShowCentered();
    }

    /// <summary>退出程序前收尾：先把每一格里正录着的那段补完 moov，再关窗。</summary>
    public static void StopAllForShutdown()
    {
        if (_window is not { } window) return;
        if (window.DataContext is CameraWallVm vm) vm.Dispose();
        window.Close();
        _window = null;
    }
}
