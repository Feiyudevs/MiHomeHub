// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.ViewModels;
using MiHomeHub.Views;

namespace MiHomeHub.Services;

/// <summary>
/// 摄像头放大窗的宿主：全局只留一个，关掉就丢掉；和详情抽屉共用同一个视图模型，
/// 所以放大窗里看到的就是抽屉里那一帧，不会重复去连摄像头。
/// </summary>
public static class CameraPlayerHost
{
    private static CameraPlayerWindow? _window;

    /// <summary>放大窗开着：这时候收起抽屉也不再单独停一路，画面交给窗。</summary>
    public static bool IsOpen => _window is { IsVisible: true };

    public static void Open(MainViewModel vm)
    {
        if (_window == null)
        {
            _window = new CameraPlayerWindow { DataContext = vm };
            _window.Closed += (_, _) =>
            {
                _window = null;
                // 放大窗关掉：这一路直接停，抽屉里的小画面不接着播
                vm.IsCameraTheater = false;
                vm.StopCameraFromPlayerWindow();
            };
        }

        // 放大窗接管：小画面停住，只留一句「在独立窗口播放」
        vm.IsCameraTheater = true;
        _window.ShowCentered();
    }

    public static void Close()
    {
        var window = _window;
        _window = null;
        window?.Close();
    }
}
