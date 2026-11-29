// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.ViewModels;
using MiHomeHub.Views;

namespace MiHomeHub.Services;

/// <summary>
/// 桌面监控卡「放大」的独立窗宿主：全局只留一个，关掉就丢掉。
/// 和卡片共用同一个 DesktopCameraVm —— 画面就是卡片上那一帧，不会再解一路。
/// 放大窗开着时卡片那块小画面停住（IsTheater），只留一句提示；
/// 卡片被折叠时窗里照常播（AttachLive 是引用计数，窗本身也算一个持有者）。
/// </summary>
public static class DesktopCameraPlayerHost
{
    private static DesktopCameraPlayerWindow? _window;

    public static void Open(DesktopCameraVm vm)
    {
        if (_window != null && _window.DataContext == vm)
        {
            vm.IsTheater = true;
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
        // 卡片当前是停的就别让窗里空着：先记「要播」，再由 AttachLive 拉起来
        vm.PrepareForWindow();
        vm.AttachLive();
        // 放大窗接管：卡片上的小画面停住，窗里看这一路
        vm.IsTheater = true;
        window.Closed += (_, _) =>
        {
            if (_window == window) _window = null;
            vm.IsTheater = false;
            // 窗关掉就停：卡片上不接着播，也不在后台留着这一路解码
            vm.StopFromPlayerWindow();
        };
        window.ShowCentered();
    }
}
