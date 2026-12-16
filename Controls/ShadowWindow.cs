// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.Controls;

/// <summary>
/// 主窗的独立影子窗：只画一圈投影，卡片本体仍由主窗画。
///
/// 为什么不画在主窗里：窗口矩形就是绘制裁剪边界，阴影只要由主窗自己画就必然计入窗口尺寸；
/// 放到另一个顶层窗里，主窗才能做到客户区 == 卡片，系统看到的窗口大小也就是卡片大小。
///
/// 这个窗口不激活、不接收鼠标、不进任务栏 / Alt+Tab / Aero Peek；
/// 位置与 Z 序全部由 <see cref="CustomWindow"/> 在主窗的 WndProc 里同步。
/// </summary>
internal sealed class ShadowWindow : Window
{
    private readonly Border _shadow;

    /// <summary>
    /// 命中测试穿透钩子。WS_EX_TRANSPARENT 只管绘制顺序，不参与鼠标命中 ——
    /// WindowFromPoint 照样会落到这层窗上，点击就被阴影吃掉。真正穿透靠 WM_NCHITTEST 回 HTTRANSPARENT。
    /// 挂在 Avalonia 自己的 WndProc 链上（不用子类化），Avalonia 重置 GWL_WNDPROC 也不会丢。
    /// </summary>
    private Win32Properties.CustomWndProcHookCallback? _hitTestHook;

    public ShadowWindow()
    {
        SystemDecorations = SystemDecorations.None;
        Background = Brushes.Transparent;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        ShowInTaskbar = false;
        ShowActivated = false;
        CanResize = false;
        Focusable = false;
        IsHitTestVisible = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SizeToContent = SizeToContent.Manual;

        _shadow = new Border
        {
            IsHitTestVisible = false,
            // 和 SurfaceWindow 里 SurfaceShadow 的那圈投影保持一致
            BoxShadow = BoxShadows.Parse("0 8 24 0 #4D11182B"),
        };
        Content = _shadow;
    }

    private double _effectScale = 1;

    /// <summary>留白与圆角按影子窗的 DIP 设置，模糊和下移量同时补偿两窗的缩放差。</summary>
    public void SetChrome(double marginDip, double radiusDip, double effectScale = 1)
    {
        if (Math.Abs(_effectScale - effectScale) > 0.0001)
        {
            _effectScale = effectScale;
            _shadow.BoxShadow = new BoxShadows(new BoxShadow
            {
                OffsetY = 8 * effectScale,
                Blur = 24 * effectScale,
                Color = Color.FromArgb(0x4D, 0x11, 0x18, 0x2B),
            });
        }
        if (Math.Abs(_shadow.Margin.Left - marginDip) > 0.01
            || Math.Abs(_shadow.Margin.Top - marginDip) > 0.01)
            _shadow.Margin = new Thickness(marginDip);
        if (Math.Abs(_shadow.CornerRadius.TopLeft - radiusDip) > 0.01)
            _shadow.CornerRadius = new CornerRadius(radiusDip);
    }

    // ---------------- 入场 / 收起 ----------------
    // 主窗卡片会从小放大、收起时缩小淡出；影子窗是另一扇顶层窗，只能自己管自己这一半，
    // 让投影跟着卡片一起缩放、一起淡，不然卡片还没亮、桌面上先浮出一圈投影。
    // 三个数与 SurfaceWindow 的卡片动画对齐（起止缩放 / 时长）。

    private const int EntranceMs = 190;
    private const double EntranceScaleFrom = 0.88;
    private const double ExitScaleTo = 0.86;

    private ScaleTransform? _entranceScale;

    /// <summary>摆到「入场前」：透明 + 缩小一圈（无过渡，不能播成一次收起）。</summary>
    internal void SnapToEnter() => WriteEntrance(0d, EntranceScaleFrom, animate: false);

    /// <summary>摆回正常显示：不透明、原尺寸（无过渡）。</summary>
    internal void SnapToShown() => WriteEntrance(1d, 1d, animate: false);

    /// <summary>跟主窗卡片同节奏放大淡入。</summary>
    internal void PlayEntrance() => WriteEntrance(1d, 1d, animate: true);

    /// <summary>跟主窗卡片同节奏缩小淡出（窗口随后才真正隐藏）。</summary>
    internal void PlayExit() => WriteEntrance(0d, ExitScaleTo, animate: true);

    private void WriteEntrance(double opacity, double scaleValue, bool animate)
    {
        var scale = EnsureEntrance();
        // 投影跟着主窗一起朝任务栏方向缩放。影子比卡片外扩一圈留白，
        // 锚点按自身边界算会差几个像素，投影本身就是模糊的，看不出来。
        _shadow.RenderTransformOrigin = SurfaceWindow.TaskbarAnchorFor(this);
        var shadeTransitions = _shadow.Transitions;
        var scaleTransitions = scale.Transitions;
        if (!animate)
        {
            _shadow.Transitions = null;
            scale.Transitions = null;
        }
        _shadow.Opacity = opacity;
        scale.ScaleX = scale.ScaleY = scaleValue;
        if (!animate)
        {
            _shadow.Transitions = shadeTransitions;
            scale.Transitions = scaleTransitions;
        }
    }

    private ScaleTransform EnsureEntrance()
    {
        if (_entranceScale is { } ready) return ready;

        var ease = new CubicEaseOut();
        var scale = new ScaleTransform(1, 1);
        _entranceScale = scale;
        _shadow.RenderTransform = scale;
        _shadow.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
        _shadow.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(EntranceMs),
                Easing = ease,
            },
        };
        scale.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = ScaleTransform.ScaleXProperty,
                Duration = TimeSpan.FromMilliseconds(EntranceMs),
                Easing = ease,
            },
            new DoubleTransition
            {
                Property = ScaleTransform.ScaleYProperty,
                Duration = TimeSpan.FromMilliseconds(EntranceMs),
                Easing = ease,
            },
        };
        return scale;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        var hwnd = TryGetPlatformHandle()?.Handle ?? nint.Zero;
        if (hwnd == nint.Zero) return;
        if (!OperatingSystem.IsWindows()) return; // macOS 走系统原生投影，不存在影子窗

        // 不要系统外框 / 圆角 / DWM 投影：这个窗口只负责画我们自己那圈影子。
        WindowChrome.EnsureClean(hwnd, resizable: false);

        var ex = DesktopNative.GetWindowLongPtr(hwnd, DesktopNative.GWL_EXSTYLE);
        var exValue = (nuint)ex;
        exValue &= ~(nuint)DesktopNative.WS_EX_APPWINDOW;
        exValue |= DesktopNative.WS_EX_TOOLWINDOW
            | DesktopNative.WS_EX_NOACTIVATE
            | DesktopNative.WS_EX_LAYERED
            | DesktopNative.WS_EX_TRANSPARENT;
        DesktopNative.SetWindowLongPtr(hwnd, DesktopNative.GWL_EXSTYLE, (nint)exValue);

        // LAYERED 是穿透的前提：分层窗口的命中测试才会按 WS_EX_TRANSPARENT 跳过整窗；
        // 非分层窗口上这个样式只影响绘制顺序（实测点击照样落在窗上）。
        // alpha 写 255 = 内容原样显示，只是借「分层」这个身份。
        DesktopNative.SetLayeredWindowAttributes(hwnd, 0, 255, DesktopNative.LWA_ALPHA);
        // 样式位改完要让系统重算一次非客户区/命中缓存，否则新样式要等下一次几何变化才生效
        DesktopNative.SetWindowPos(hwnd, nint.Zero, 0, 0, 0, 0,
            DesktopNative.SWP_NOMOVE | DesktopNative.SWP_NOSIZE | DesktopNative.SWP_NOZORDER
            | DesktopNative.SWP_NOOWNERZORDER | DesktopNative.SWP_NOACTIVATE
            | DesktopNative.SWP_FRAMECHANGED);

        var peek = 1;
        DesktopNative.DwmSetWindowAttribute(hwnd, DesktopNative.DWMWA_EXCLUDED_FROM_PEEK,
            ref peek, sizeof(int));

        // 双保险：命中测试再直接回 HTTRANSPARENT（分层 + TRANSPARENT 生效时系统根本不会问到这里）
        if (_hitTestHook is null)
        {
            _hitTestHook = OnHitTest;
            try { Win32Properties.AddWndProcHookCallback(this, _hitTestHook); }
            catch { _hitTestHook = null; }
        }
    }

    private nint OnHitTest(nint hWnd, uint msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == DesktopNative.WM_NCHITTEST)
        {
            handled = true;
            return new nint(DesktopNative.HTTRANSPARENT);
        }
        return nint.Zero;
    }
}
