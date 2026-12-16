// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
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
/// 空白处按住也能拖着窗口走。监控画面本身不在这里：它只负责放大后的平移，
/// 按在画面上不会再挪窗口。
/// 按钮、滑块、滚动条、时间轴这些自己在处理鼠标的区域照旧，不抢它们的点击。
/// </summary>
internal static class WindowDragSurface
{
    /// <param name="afterDrag">拖完且窗口确实挪了位置后回调（用来记落点）；没拖动不调。</param>
    /// <param name="blockSource">追加的「这一下是控件的」判断：返回 true 就不拖窗。</param>
    public static void Attach(Window window, Action<Window>? afterDrag = null, Func<Visual, bool>? blockSource = null)
    {
        window.AddHandler(InputElement.PointerPressedEvent,
            (sender, e) => OnPressed(window, e, blockSource, afterDrag), RoutingStrategies.Bubble);
    }

    private static void OnPressed(Window window, PointerPressedEventArgs e,
        Func<Visual, bool>? blockSource, Action<Window>? afterDrag)
    {
        if (e.Handled) return;
        if (!e.GetCurrentPoint(window).Properties.IsLeftButtonPressed) return;

        var source = e.Source as Visual;
        if (IsInteractive(source)) return;
        if (blockSource?.Invoke(source!) == true) return;

        var start = window.Position;
        window.BeginMoveDrag(e);
        if (afterDrag != null && window.Position != start) afterDrag(window);
    }

    /// <summary>
    /// 从按下的元素往上找：落在按钮 / 输入控件里，或者压在弹窗、回看内容、监控画面上，
    /// 都算「这一下是控件的」，不拖窗。控件自己处理掉按下的事件时也走不到这里。
    /// </summary>
    internal static bool IsInteractive(Visual? source)
    {
        for (var v = source; v is not null and not Window; v = v.GetVisualParent())
        {
            switch (v)
            {
                case Button or ToggleButton or RepeatButton or TextBox or Slider or ScrollBar
                    or ComboBox or CheckBox or RadioButton or Calendar or CalendarDatePicker
                    or HyperlinkButton or DialogPopup:
                    return true;
                case CameraCloudView or CameraSdView:
                    return true;
            }
        }
        return false;
    }
}
