// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.ViewModels;
using MiHomeHub.Views;

namespace MiHomeHub.Services;

/// <summary>
/// 桌面监控卡「放大」的独立窗宿主：全局只留一个，关掉就丢掉。
/// 和卡片共用同一个 DesktopCameraVm —— 画面就是卡片上那一帧，不会再解一路；
/// 开着窗时卡片被折叠也不停流（AttachLive 是引用计数，窗本身也算一个持有者）。
/// </summary>
public static class DesktopCameraPlayerHost
{
    private static DesktopCameraPlayerWindow? _window;

    public static void Open(DesktopCameraVm vm)
    {
        if (_window != null && _window.DataContext == vm)
        {
            _window.ShowCentered();
            return;
        }

        if (_window != null)
        {
            _window.Close();
            _window = null;
        }

        var window = new DesktopCameraPlayerWindow { DataContext = vm };
        _window = window;
        vm.AttachLive();
        window.Closed += (_, _) =>
        {
            if (_window == window) _window = null;
            vm.StopLive();
        };
        window.ShowCentered();
    }
}
