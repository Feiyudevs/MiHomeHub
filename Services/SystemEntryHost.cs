// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia.Threading;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 快捷键内置系统入口的落地执行：主界面 / 托盘菜单 / 监控大屏 / 小爱同学 / 小爱管家。
/// <para>
/// 入口要碰窗口与托盘（App 的私有方法），所以由 App 在托盘初始化时把动作注册进来；
/// 这里只负责按 id 分派，并保证在 UI 线程上执行。
/// </para>
/// </summary>
public static class SystemEntryHost
{
    private static Action? _openMainWindow;
    private static Action? _openTrayMenu;
    private static Action? _openCameraWall;
    private static Action? _openVoicePopup;
    private static Action? _openAiChat;
    private static Action? _openVoiceInput;

    public static void Register(Action openMainWindow, Action openTrayMenu,
        Action openCameraWall, Action openVoicePopup, Action openAiChat, Action? openVoiceInput = null)
    {
        _openMainWindow = openMainWindow;
        _openTrayMenu = openTrayMenu;
        _openCameraWall = openCameraWall;
        _openVoicePopup = openVoicePopup;
        _openAiChat = openAiChat;
        _openVoiceInput = openVoiceInput;
    }

    /// <summary>按入口 id 打开对应窗口；未知 / 尚未注册时只记一条日志，不抛异常。</summary>
    public static void Open(string id)
    {
        // 隐私锁定着：主界面 / 托盘 / 大屏 / 小爱 / 管家全是内容入口，统一只弹密码窗
        if (PrivacyLock.IsLocked)
        {
            PrivacyLock.ShowPrompt();
            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => Open(id));
            return;
        }

        // 开发模式专属入口（小爱管家）关闭时即使旧快捷键还在也不响应
        if (!HotkeySystemEntries.IsAvailable(id))
        {
            DesktopLog.Write($"system entry hidden → {id}");
            return;
        }

        switch (id)
        {
            case HotkeySystemEntries.MainWindow:
                Invoke(_openMainWindow, id);
                break;
            case HotkeySystemEntries.TrayMenu:
                Invoke(_openTrayMenu, id);
                break;
            case HotkeySystemEntries.CameraWall:
                Invoke(_openCameraWall, id);
                break;
            case HotkeySystemEntries.XiaoAi:
                Invoke(_openVoicePopup, id);
                break;
            case HotkeySystemEntries.AiChat:
                Invoke(_openAiChat, id);
                break;
            case HotkeySystemEntries.VoiceInput:
                Invoke(_openVoiceInput, id);
                break;
            default:
                DesktopLog.Write($"system entry unknown → {id}");
                break;
        }
    }

    private static void Invoke(Action? action, string id)
    {
        if (action == null)
        {
            DesktopLog.Write($"system entry not ready → {id}");
            return;
        }

        action();
        DesktopLog.Write($"system entry opened → {id}");
    }
}
