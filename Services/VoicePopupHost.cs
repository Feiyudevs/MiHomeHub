// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Threading;
using MiHomeHub.ViewModels;
using MiHomeHub.Views;

namespace MiHomeHub.Services;

/// <summary>
/// 小爱语音独立弹窗的宿主：整台电脑只开一扇，重复触发只把它叫到前面。
/// 与标题栏浮层共用 <see cref="MainViewModel"/> 的指令状态，两种形态互斥。
/// </summary>
public static class VoicePopupHost
{
    private static VoicePopupWindow? _window;

    public static bool IsOpen => _window != null;

    public static void Open(MainViewModel main)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => Open(main));
            return;
        }

        if (_window is { } existing)
        {
            existing.Activate();
            return;
        }

        // 弹窗和标题栏浮层不叠在一起：先收掉浮层，再亮起「在听」状态
        main.IsVoiceOpen = false;
        main.IsVoicePopupOpen = true;

        var window = new VoicePopupWindow { DataContext = main };
        _window = window;

        // 用户点标题栏胶囊时把弹窗收掉
        main.CloseVoicePopupRequested = () => window.Close();

        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_window, window)) _window = null;
            main.IsVoicePopupOpen = false;
            main.CloseVoicePopupRequested = null;
        };

        window.Show();
        window.Activate();
        DesktopLog.Write("voice popup opened");
    }

    /// <summary>退出程序前收尾。</summary>
    public static void CloseForShutdown()
    {
        if (_window is not { } window) return;
        window.Close();
        _window = null;
    }
}
