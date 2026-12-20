// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using MiHomeHub.ViewModels;
using MiHomeHub.Views;

namespace MiHomeHub.Services;

/// <summary>
/// AI 面板的宿主：全局只留一个窗口，反复打开复用；关掉后丢弃，会话状态仍在视图模型上。
/// 窗口是独立的顶层窗（不挂 Owner），在任务栏有自己的一格。
/// </summary>
public static class AiChatHost
{
    private static AiChatWindow? _window;

    public static void Open(AiChatVm vm)
    {
        if (_window == null)
        {
            _window = new AiChatWindow(vm);
            _window.Closed += (_, _) => _window = null;
        }

        _window.ShowPanel();
    }

    /// <summary>关闭已打开的 AI 面板（关闭开发模式时收起隐藏入口的窗口）。</summary>
    public static void Close()
    {
        _window?.Close();
        _window = null;
    }
}
