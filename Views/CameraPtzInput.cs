// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>
/// 云台方向盘上的指针事件：三个画面宿主（详情抽屉、详情放大窗、桌面监控放大窗）共用这一套。
/// 不走 Command：Command 只有点击，没有「按住」这个状态，转向要的是按下 / 抬起这一对。
/// </summary>
internal static class CameraPtzInput
{
    public static void Press(CameraPtzPad? pad, Border? key, PointerPressedEventArgs e)
    {
        if (pad == null || key == null) return;
        // 只认主键
        if (!e.GetCurrentPoint(key).Properties.IsLeftButtonPressed) return;

        key.Classes.Add("PtzOn");
        pad.Start(key.Tag as string ?? "");
        // 抓住指针：按住时鼠标滑出键面，松开事件仍回到这一格，云台不会转个不停
        e.Pointer.Capture(key);
        e.Handled = true;
    }

    public static void Release(CameraPtzPad? pad, Border? key, PointerEventArgs e)
    {
        if (pad == null || key == null) return;
        key.Classes.Remove("PtzOn");
        pad.Stop();
        e.Handled = true;
    }

    /// <summary>捕获丢了（切窗口、弹对话框）：按「松开」处理，宁可停下。</summary>
    public static void CaptureLost(CameraPtzPad? pad, Border? key, RoutedEventArgs e)
    {
        if (pad == null || key == null) return;
        key.Classes.Remove("PtzOn");
        pad.Stop();
    }

    /// <summary>鼠标离开画面：收起方向盘，顺带停掉正在转的动作。</summary>
    public static void Leave(CameraPtzPad? pad)
    {
        if (pad == null) return;
        pad.Hover = false;
        pad.Stop();
    }
}
