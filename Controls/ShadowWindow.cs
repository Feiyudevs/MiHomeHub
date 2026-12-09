// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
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
            // 和 MainWindow.axaml 里 SurfaceShadow 的那圈投影保持一致
            BoxShadow = BoxShadows.Parse("0 8 24 0 #4D11182B"),
        };
        Content = _shadow;
    }

    /// <summary>外扩留白与圆角都用 DIP；窗口尺寸由 <see cref="CustomWindow"/> 按物理像素写。</summary>
    public void SetChrome(double marginDip, double radiusDip)
    {
        if (Math.Abs(_shadow.Margin.Left - marginDip) > 0.01
            || Math.Abs(_shadow.Margin.Top - marginDip) > 0.01)
            _shadow.Margin = new Thickness(marginDip);
        if (Math.Abs(_shadow.CornerRadius.TopLeft - radiusDip) > 0.01)
            _shadow.CornerRadius = new CornerRadius(radiusDip);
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
