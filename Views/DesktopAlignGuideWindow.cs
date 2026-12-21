// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using MiHomeHub.Services;
using MiHomeHub.Services.MacOS;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.Views;

/// <summary>
/// 桌面组件拖动 / 缩放对齐辅助线覆盖层：全虚拟屏透明点击穿透窗。
/// 视觉沿用 Zonex：细虚线 + 一层极淡光晕，不画端刺、不画刻度；线两头压在卡片边上。
/// Windows 走分层 + WS_EX_TRANSPARENT + WM_NCHITTEST→HTTRANSPARENT，
/// 平时压在桌面组件之上、普通窗口之下（不置顶，收起时一并隐去）。
/// </summary>
internal sealed class DesktopAlignGuideWindow : Window
{
    private static DesktopAlignGuideWindow? _instance;

    private AlignGuideState? _state;
    private nint _hwnd;
    /// <summary>已经打过分层/穿透样式的那只窗口句柄：样式只在首次上屏（或窗口重建）时写一次。</summary>
    private nint _styledHwnd;
    private Win32Properties.CustomWndProcHookCallback? _hitTestHook;

    private double _originX;
    private double _originY;
    private double _scale = 1.0;
    private (int X, int Y, int Width, int Height) _appliedVs;

    /// <summary>主线：1px 淡蓝虚线（40% alpha，4 on / 4 off）+ 极淡光晕。</summary>
    private static readonly Pen LinePen = new(new SolidColorBrush(Color.FromArgb(0x66, 168, 210, 255)), 1.0)
    {
        DashStyle = new DashStyle([4, 4], 0),
        LineCap = PenLineCap.Flat,
    };

    /// <summary>极淡的一层宽线：只让线边缘不那么「硬」。</summary>
    private static readonly Pen GlowPen = new(new SolidColorBrush(Color.FromArgb(0x12, 120, 180, 255)), 3.5)
    {
        LineCap = PenLineCap.Flat,
    };

    /// <summary>间距标注：当前测量用青蓝，与对齐线区分。</summary>
    private static readonly Pen SpacingPen = new(new SolidColorBrush(Color.FromArgb(0xF0, 60, 200, 255)), 1.2)
    {
        LineCap = PenLineCap.Round,
        LineJoin = PenLineJoin.Round,
    };

    /// <summary>对标参考间距（其它组件间已有的同值间距）：暖色，证明「吸到哪来的数」。</summary>
    private static readonly Pen RefSpacingPen = new(new SolidColorBrush(Color.FromArgb(0xE0, 255, 196, 0)), 1.2)
    {
        LineCap = PenLineCap.Round,
        LineJoin = PenLineJoin.Round,
    };

    private static readonly IBrush LabelBg = new SolidColorBrush(Color.FromArgb(0xE8, 16, 24, 40));
    private static readonly IBrush LabelFg = new SolidColorBrush(Color.FromArgb(0xFF, 168, 220, 255));
    private static readonly IBrush RefLabelBg = new SolidColorBrush(Color.FromArgb(0xE8, 48, 36, 8));
    private static readonly IBrush RefLabelFg = new SolidColorBrush(Color.FromArgb(0xFF, 255, 214, 102));

    /// <summary>左键一松就收线（PointerReleased 被吞时兜底）。</summary>
    private DispatcherTimer? _releaseGuard;

    private DesktopAlignGuideWindow()
    {
        Background = Brushes.Transparent;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        RenderOptions.SetTextRenderingMode(this, TextRenderingMode.Antialias);
        SystemDecorations = SystemDecorations.None;
        ShowInTaskbar = false;
        ShowActivated = false;
        CanResize = false;
        Focusable = false;
        IsHitTestVisible = false;
        Topmost = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SizeToContent = SizeToContent.Manual;
        IsVisible = false;
    }

    public static void Update(AlignGuideState state)
    {
        try
        {
            var inst = _instance ??= new DesktopAlignGuideWindow();
            inst.ShowState(state);
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"[align] 覆盖层刷新失败：{ex.Message}");
        }
    }

    public static void End()
    {
        try
        {
            _instance?.HideGuide();
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"[align] 覆盖层收起失败：{ex.Message}");
        }
    }

    private void ShowState(AlignGuideState state)
    {
        _state = state;

        var vs = DesktopEmbed.VirtualScreen();
        double scale = RenderScaling > 0 ? RenderScaling : 1.0;
        var rect = ComputeDirtyRect(state, vs);
        if (rect.W <= 0 || rect.H <= 0)
        {
            // 这一帧没有线 / 间距标注要画：拖动途中只把窗口缩成 1×1 清空画面，绝不 Hide + 再 Show。
            // Hide/Show 来回切会让分层窗反复重建合成表面（还伴随样式重写），
            // 叠在卡片底板后面的窗口一闪，被拖卡片就在透明和模糊之间跟着闪。
            _state = null;
            if (!IsVisible) return;
            ApplyBoundsIfChanged((vs.X, vs.Y, 1, 1), vs, scale);
            StartReleaseGuard();
            InvalidateVisual();
            return;
        }

        if (!IsVisible)
        {
            _appliedVs = rect;
            _scale = scale;
            _originX = rect.X;
            _originY = rect.Y;
            Position = new PixelPoint(rect.X, rect.Y);
            Width = rect.W / scale;
            Height = rect.H / scale;
            Show();
        }

        _hwnd = TryGetPlatformHandle()?.Handle ?? nint.Zero;
        // 每次鼠标移动都会走到这里：样式 / 分层属性只在首次上屏写一次。
        // 以前每帧重写 GWL_EXSTYLE + SetLayeredWindowAttributes，一块分层窗会被反复重建合成表面，
        // 整个桌面连同任务栏托盘一起闪。
        if (_hwnd != nint.Zero && _styledHwnd != _hwnd)
        {
            ApplyPlatformWindow();
            _styledHwnd = _hwnd;
        }
        ApplyBoundsIfChanged(rect, vs, scale);
        RaiseAboveCards();
        StartReleaseGuard();
        InvalidateVisual();
    }

    /// <summary>
    /// 只把覆盖层铺到「这一帧真正要画的线 / 间距标注」的外接矩形上（加一点标签与光晕的余量），
    /// 不再铺满整个虚拟屏：透明分层窗每帧整屏合成是拖动时整屏闪、连任务栏一起闪的根源。
    /// </summary>
    private static (int X, int Y, int W, int H) ComputeDirtyRect(AlignGuideState s, (int X, int Y, int W, int H) vs)
    {
        if (!s.HasVisual) return default;
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        void Add(double x, double y)
        {
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }

        foreach (var g in s.VerticalLines)
        {
            Add(g.At, Math.Min(g.Min, g.Max));
            Add(g.At, Math.Max(g.Min, g.Max));
        }
        foreach (var g in s.HorizontalLines)
        {
            Add(Math.Min(g.Min, g.Max), g.At);
            Add(Math.Max(g.Min, g.Max), g.At);
        }
        foreach (var g in s.Spacings)
        {
            double a1 = Math.Min(g.Start, g.End), a2 = Math.Max(g.Start, g.End);
            if (g.Horizontal) { Add(a1, g.Cross); Add(a2, g.Cross); }
            else { Add(g.Cross, a1); Add(g.Cross, a2); }
        }
        if (minX > maxX || minY > maxY) return default;

        const int pad = 40; // 数字标签 / 箭头 / 光晕的余量
        int l = Math.Max(vs.X, (int)Math.Floor(minX) - pad);
        int t = Math.Max(vs.Y, (int)Math.Floor(minY) - pad);
        int r = Math.Min(vs.X + vs.W, (int)Math.Ceiling(maxX) + pad);
        int b = Math.Min(vs.Y + vs.H, (int)Math.Ceiling(maxY) + pad);
        return r <= l || b <= t ? default : (l, t, r - l, b - t);
    }

    /// <summary>窗口身份：不激活、不进任务栏 / Alt+Tab、点击穿透。</summary>
    private void ApplyPlatformWindow()
    {
        if (_hwnd == nint.Zero) return;

        if (OperatingSystem.IsWindows())
        {
            DesktopEmbed.MarkDesktopLayerWindow(_hwnd);
            var ex = (uint)DesktopNative.GetWindowLongPtr(_hwnd, DesktopNative.GWL_EXSTYLE);
            ex &= ~DesktopNative.WS_EX_APPWINDOW;
            ex |= DesktopNative.WS_EX_TOOLWINDOW
                | DesktopNative.WS_EX_NOACTIVATE
                | DesktopNative.WS_EX_LAYERED
                | DesktopNative.WS_EX_TRANSPARENT;
            DesktopNative.SetWindowLongPtr(_hwnd, DesktopNative.GWL_EXSTYLE, (nint)ex);
            // LAYERED 是穿透的前提：分层窗口的命中测试才会按 WS_EX_TRANSPARENT 跳过整窗
            DesktopNative.SetLayeredWindowAttributes(_hwnd, 0, 255, DesktopNative.LWA_ALPHA);

            var peek = 1;
            try { DesktopNative.DwmSetWindowAttribute(_hwnd, DesktopNative.DWMWA_EXCLUDED_FROM_PEEK, ref peek, sizeof(int)); }
            catch { /* 个别系统不支持该属性：最多在任务栏预览里露一下，不影响使用 */ }

            if (_hitTestHook is null)
            {
                _hitTestHook = OnHitTest;
                try { Win32Properties.AddWndProcHookCallback(this, _hitTestHook); }
                catch { _hitTestHook = null; }
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            MacOsWindowInterop.SetCollectionBehavior(this);
            MacOsWindowInterop.MakeTransparent(this);
            MacOsWindowInterop.MakeNonActivating(this);
            MacOsWindowInterop.SetIgnoresMouseEvents(this, true);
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

    /// <summary>把覆盖层窗口收到这一帧要画的区域（多屏虚拟屏坐标，单位物理像素）。</summary>
    private void ApplyBoundsIfChanged((int X, int Y, int W, int H) rect, (int X, int Y, int W, int H) vs, double scale)
    {
        if (OperatingSystem.IsWindows())
        {
            if (rect == _appliedVs && Math.Abs(scale - _scale) < 0.001) return;

            _appliedVs = rect;
            _scale = scale;
            _originX = rect.X;
            _originY = rect.Y;
            Width = rect.W / scale;
            Height = rect.H / scale;
            Position = new PixelPoint(rect.X, rect.Y);
            if (_hwnd != nint.Zero)
                DesktopNative.SetWindowPos(_hwnd, nint.Zero, rect.X, rect.Y, rect.W, rect.H,
                    DesktopNative.SWP_NOZORDER | DesktopNative.SWP_NOACTIVATE | DesktopNative.SWP_NOOWNERZORDER);
            return;
        }

        if (rect == _appliedVs) return;
        _appliedVs = rect;
        _scale = 1.0;
        _originX = rect.X;
        _originY = rect.Y;
        Width = rect.W;
        Height = rect.H;
        Position = new PixelPoint(rect.X, rect.Y);
    }

    private long _lastRaiseMs;

    /// <summary>
    /// 抬到所有桌面组件之上再画：覆盖层若压在卡片下面，线两头会被卡片切掉，只剩缝里一截短线。
    /// 只抬到最上面那扇组件窗之上（仍在桌面层内，不进 topmost），收起后不再管它。
    /// </summary>
    private void RaiseAboveCards()
    {
        long now = Environment.TickCount64;
        if (now - _lastRaiseMs < 100) return;
        _lastRaiseMs = now;

        if (OperatingSystem.IsWindows())
        {
            if (_hwnd == nint.Zero) return;
            var cards = new System.Collections.Generic.HashSet<nint>();
            foreach (var w in DesktopHost.WindowSnapshot())
            {
                var h = w.Handle;
                if (h != nint.Zero && h != _hwnd) cards.Add(h);
            }
            if (cards.Count == 0) return;

            // 从上往下找第一扇组件窗 = Z 序最靠上的组件
            nint topCard = nint.Zero;
            for (var w = DesktopNative.GetTopWindow(nint.Zero); w != nint.Zero;
                 w = DesktopNative.GetWindow(w, DesktopNative.GW_HWNDNEXT))
            {
                if (!cards.Contains(w)) continue;
                topCard = w;
                break;
            }
            if (topCard == nint.Zero) return;

            // 卡片正下方紧贴着它自己的磨砂底板：辅助线要排到那扇底板下面，绝不能插进卡片和底板之间。
            // 插进去会让底板判定脱离落位 → 每 100ms 重钉一次、DWM 反复重采背景，拖动时卡片在透明和模糊之间闪。
            nint anchor = topCard;
            foreach (var w in DesktopHost.WindowSnapshot())
            {
                if (w.Handle != topCard) continue;
                var host = w.HostHandle;
                if (host != nint.Zero && DesktopNative.GetWindow(topCard, DesktopNative.GW_HWNDNEXT) == host)
                    anchor = host;
                break;
            }
            if (DesktopNative.GetWindow(_hwnd, DesktopNative.GW_HWNDPREV) == anchor) return;
            DesktopEmbed.PlaceAbove(_hwnd, anchor);
        }
        else if (OperatingSystem.IsMacOS())
        {
            // 桌面卡片层之上再高一层；有置顶卡片时跟着抬高一层
            long level = MacOsWindowInterop.DesktopCardWindowLevel + 1;
            foreach (var w in DesktopHost.WindowSnapshot())
            {
                long lv = MacOsWindowInterop.GetLevel(w.Window);
                if (lv != long.MinValue && lv >= level) level = lv + 1;
            }
            MacOsWindowInterop.RaiseToLevel(this, level);
        }
    }

    private void StartReleaseGuard()
    {
        if (!OperatingSystem.IsWindows() || _releaseGuard != null) return;
        _releaseGuard = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _releaseGuard.Tick += (_, _) =>
        {
            if ((Win32.GetAsyncKeyState(0x01) & 0x8000) != 0) return;
            StopReleaseGuard();
            DesktopAlignGuide.End();
        };
        _releaseGuard.Start();
    }

    private void StopReleaseGuard()
    {
        _releaseGuard?.Stop();
        _releaseGuard = null;
    }

    private void HideGuide()
    {
        StopReleaseGuard();
        _state = null;
        _lastRaiseMs = 0;
        // 下次再显示重新贴一遍虚拟屏，防止期间分辨率或屏数变了
        // （_styledHwnd 不清：同一只 HWND 的分层样式一直有效，清掉会让下次 Show 重写样式再闪一次）
        _appliedVs = default;
        if (IsVisible)
        {
            InvalidateVisual();
            Hide();
        }
    }

    public override void Render(DrawingContext ctx)
    {
        base.Render(ctx);
        var s = _state;
        if (s is null) return;

        double scale = _scale > 0 ? _scale : 1.0;

        foreach (var g in s.VerticalLines)
        {
            double x = (g.At - _originX) / scale;
            double y1 = (g.Min - _originY) / scale;
            double y2 = (g.Max - _originY) / scale;
            if (y2 - y1 < 3) continue;

            var p1 = new Point(x, y1);
            var p2 = new Point(x, y2);
            ctx.DrawLine(GlowPen, p1, p2);
            ctx.DrawLine(LinePen, p1, p2);
        }

        foreach (var g in s.HorizontalLines)
        {
            double y = (g.At - _originY) / scale;
            double x1 = (g.Min - _originX) / scale;
            double x2 = (g.Max - _originX) / scale;
            if (x2 - x1 < 3) continue;

            var p1 = new Point(x1, y);
            var p2 = new Point(x2, y);
            ctx.DrawLine(GlowPen, p1, p2);
            ctx.DrawLine(LinePen, p1, p2);
        }

        // 间距标注：组件之间空隙的测量线 + 数值
        foreach (var g in s.Spacings)
            DrawSpacing(ctx, g, scale);
    }

    private void DrawSpacing(DrawingContext ctx, SpacingGuide g, double scale)
    {
        double lenDip = g.Length / scale;
        if (lenDip < 1) return;

        var pen = g.IsReference ? RefSpacingPen : SpacingPen;
        var bg = g.IsReference ? RefLabelBg : LabelBg;
        var fg = g.IsReference ? RefLabelFg : LabelFg;

        double ToX(double v) => (v - _originX) / scale;
        double ToY(double v) => (v - _originY) / scale;

        if (g.Horizontal)
        {
            double y = ToY(g.Cross);
            double x1 = ToX(g.Start);
            double x2 = ToX(g.End);

            ctx.DrawLine(pen, new Point(x1, y), new Point(x2, y));
            const double tick = 7;
            ctx.DrawLine(pen, new Point(x1, y - tick), new Point(x1, y + tick));
            ctx.DrawLine(pen, new Point(x2, y - tick), new Point(x2, y + tick));
            DrawArrow(ctx, pen, new Point(x1, y), 1, 0);
            DrawArrow(ctx, pen, new Point(x2, y), -1, 0);

            DrawDistanceLabel(ctx, lenDip, new Point((x1 + x2) * 0.5, y), bg, fg);
        }
        else
        {
            double x = ToX(g.Cross);
            double y1 = ToY(g.Start);
            double y2 = ToY(g.End);

            ctx.DrawLine(pen, new Point(x, y1), new Point(x, y2));
            const double tick = 7;
            ctx.DrawLine(pen, new Point(x - tick, y1), new Point(x + tick, y1));
            ctx.DrawLine(pen, new Point(x - tick, y2), new Point(x + tick, y2));
            DrawArrow(ctx, pen, new Point(x, y1), 0, 1);
            DrawArrow(ctx, pen, new Point(x, y2), 0, -1);

            DrawDistanceLabel(ctx, lenDip, new Point(x, (y1 + y2) * 0.5), bg, fg);
        }
    }

    private static void DrawArrow(DrawingContext ctx, Pen pen, Point tip, double dirX, double dirY)
    {
        const double size = 5;
        double nx = -dirY;
        double ny = dirX;
        var a = new Point(tip.X + dirX * size + nx * size * 0.45, tip.Y + dirY * size + ny * size * 0.45);
        var b = new Point(tip.X + dirX * size - nx * size * 0.45, tip.Y + dirY * size - ny * size * 0.45);
        ctx.DrawLine(pen, tip, a);
        ctx.DrawLine(pen, tip, b);
    }

    private static void DrawDistanceLabel(
        DrawingContext ctx, double valueDip, Point center, IBrush bg, IBrush fg)
    {
        int text = (int)Math.Round(valueDip);
        var ft = new FormattedText(
            text.ToString(CultureInfo.InvariantCulture),
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface("Segoe UI", weight: FontWeight.SemiBold),
            11,
            fg);

        const double padX = 6, padY = 3;
        double w = ft.Width + padX * 2;
        double h = ft.Height + padY * 2;
        var rect = new Rect(center.X - w * 0.5, center.Y - h * 0.5, w, h);

        ctx.DrawRectangle(bg, null, rect, 4, 4);
        ctx.DrawText(ft, new Point(rect.X + padX, rect.Y + padY));
    }
}