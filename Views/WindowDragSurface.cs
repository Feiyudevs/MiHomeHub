// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MiHomeHub.Controls;
using MiHomeHub.Services;

namespace MiHomeHub.Views;

/// <summary>
/// 整窗拖拽：监控大屏、摄像头独立窗这类没有系统标题栏的窗，除了顶栏，
/// 空白处按住也能拖着窗口走。监控画面本身不在这里：它只负责放大后的平移，
/// 按在画面上不会再挪窗口。
/// 按钮、滑块、滚动条、时间轴这些自己在处理鼠标的区域照旧，不抢它们的点击。
/// </summary>
internal static class WindowDragSurface
{
    /// <summary>拖动中位置停稳多久算松手（留给系统最后一两帧 WM_MOVE）。</summary>
    private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(350);

    /// <summary>按下后多久位置还没动就当这次没拖（拖动循环没起来或只是点了一下）。</summary>
    private const int NoMoveTimeoutMs = 800;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private const int VkLeftButton = 0x01;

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
        if (afterDrag != null) NotifyIfMoved(window, start, afterDrag);
    }

    /// <summary>
    /// 系统拖动（<see cref="Window.BeginMoveDrag"/>）结束后再回调最终落点。
    /// Windows 上它是投到下一拍（Send 优先级）才 SendMessage(SC_MOUSEMOVE) 进模态拖动循环，
    /// 并且 <see cref="Window.BeginMoveDrag"/> 和之后的 Dispatcher.Post 都在循环结束前就跑了：
    /// 那一刻窗口还没动或只到半路，读 Position 拿不到最终落点。
    /// 改成盯 <see cref="Window.PositionChanged"/>（拖动中每次 WM_MOVE 都会来）：位置连续静置一小会儿、
    /// 且鼠标左键已松开，才算拖完，把最后的落点交出去。同步平台（macOS）调用返回时位置就已更新。
    /// </summary>
    /// <param name="window">正在拖动的窗口。</param>
    /// <param name="start">按下时的位置：没挪过不回调。</param>
    /// <param name="afterDrag">拿到最终落点后回调。</param>
    internal static void NotifyIfMoved(Window window, PixelPoint start, Action<Window> afterDrag)
    {
        // 同步平台（macOS）返回时位置已经变了；Windows 正常不会走到这里，真走到了说明位置确实换了
        if (window.Position != start)
        {
            afterDrag(window);
            return;
        }
        if (!PlatformInfo.IsWindows)
        {
            // macOS 的 BeginMoveDrag 是同步跑完的，返回后位置没变就是没拖
            return;
        }
        ArmWatch(window, start, afterDrag);
    }

    private sealed class Watch
    {
        public Window? Window;
        public PixelPoint Start;
        public Action<Window>? Callback;
        public bool Moved;
        public readonly DispatcherTimer SettleTimer = new() { Interval = SettleDelay };
        public readonly DispatcherTimer NoMoveTimer = new() { Interval = TimeSpan.FromMilliseconds(NoMoveTimeoutMs) };

        public Watch()
        {
            SettleTimer.Tick += (_, _) => OnSettle();
            NoMoveTimer.Tick += (_, _) => Disarm();
        }

        public void OnPositionChanged(object? sender, PixelPointEventArgs e)
        {
            if (Window == null) return;
            NoMoveTimer.Stop();
            if (Window.Position != Start) Moved = true;
            SettleTimer.Stop();
            SettleTimer.Start();
        }

        private void OnSettle()
        {
            if (Window is not { } window || Callback is not { } callback) return;
            SettleTimer.Stop();
            if (!Moved || window.Position == Start)
            {
                // 位置又回到原处、或根本没动：没有可记的落点，等下一次位置变化再判断
                return;
            }
            if (IsLeftButtonDown())
            {
                // 还按着鼠标（中途停住没动）：先记住当前位置，接着拖的话松手后会再记一次
                callback(window);
                return;
            }
            var cb = callback;
            Disarm();
            cb(window);
        }

        private static bool IsLeftButtonDown()
        {
            try { return (GetAsyncKeyState(VkLeftButton) & 0x8000) != 0; }
            catch { return false; /* 拿不到按键状态就当作已松手，把当前落点记下 */ }
        }

        public void Arm(Window window, Action<Window> callback)
        {
            Disarm();
            Window = window;
            Start = window.Position;
            Callback = callback;
            Moved = false;
            window.PositionChanged += OnPositionChanged;
            NoMoveTimer.Stop();
            NoMoveTimer.Start();
        }

        public void Disarm()
        {
            SettleTimer.Stop();
            NoMoveTimer.Stop();
            if (Window != null) Window.PositionChanged -= OnPositionChanged;
            Window = null;
            Callback = null;
            Moved = false;
        }
    }

    private static readonly ConditionalWeakTable<Window, Watch> Watches = new();

    private static void ArmWatch(Window window, PixelPoint start, Action<Window> afterDrag)
    {
        var watch = Watches.GetOrCreateValue(window);
        watch.Arm(window, afterDrag);
        watch.Start = start;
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