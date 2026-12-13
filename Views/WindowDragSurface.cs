// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using MiHomeHub.Controls;

namespace MiHomeHub.Views;

/// <summary>
/// 整窗拖拽：监控大屏、摄像头独立窗这类没有系统标题栏的窗，除了顶栏，
/// 画面本身和任意空白处按住也能拖着窗口走。
/// 按钮、滑块、滚动条、时间轴这些自己在处理鼠标的区域照旧，不抢它们的点击。
/// </summary>
internal static class WindowDragSurface
{
    public static void Attach(Window window)
        => window.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Bubble);

    private static void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Window window || e.Handled) return;
        if (!e.GetCurrentPoint(window).Properties.IsLeftButtonPressed) return;
        if (IsInteractive(e.Source as Visual)) return;
        window.BeginMoveDrag(e);
    }

    /// <summary>
    /// 从按下的元素往上找：落在按钮 / 输入控件里，或者压在弹窗、回看内容上，
    /// 都算「这一下是控件的」，不拖窗。控件自己处理掉按下的事件时也走不到这里。
    /// </summary>
    private static bool IsInteractive(Visual? source)
    {
        for (var v = source; v is not null and not Window; v = v.GetVisualParent())
        {
            switch (v)
            {
                case Button or ToggleButton or RepeatButton or TextBox or Slider or ScrollBar
                    or ComboBox or CheckBox or RadioButton or Calendar or CalendarDatePicker
                    or HyperlinkButton or DialogPopup
                    or CameraCloudView or CameraSdView:
                    return true;
            }
        }
        return false;
    }
}
