// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 场景「执行结果通知」：场景设置里开着这一项时，在本软件执行完给一条桌面提示，
/// 和快捷键 / 定时执行完的提示同一套样式；关掉就只写日志、不打扰。
/// </summary>
public static class SceneRunNotification
{
    public static void Done(MijiaScene scene, string? detail = null)
    {
        if (!SceneDraftFactory.WantsRunPush(scene)) return;
        HotkeyToast.Show($"场景 · {scene.Name}", detail ?? "已执行", HotkeyToastKind.Done);
    }

    public static void Failed(MijiaScene scene, string reason)
    {
        if (!SceneDraftFactory.WantsRunPush(scene)) return;
        HotkeyToast.Show($"场景 · {scene.Name}", $"未执行：{reason}", HotkeyToastKind.Failed);
    }
}