// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using MiHomeHub.Services;
using MiHomeHub.Services.CameraMedia;

namespace MiHomeHub.Controls;

/// <summary>
/// 一天的 SD 卡时间轴：指针钉在中间不动，下方滑块代表当前看的这一段，拖动时是滑块跟着手走、内容跟着滚。
/// 划到哪儿就回哪儿；滚轮缩放、双击复原全天。有录像的分钟画成段，事件在顶上点一颗。
/// 摄像机只能从文件起点播，落点会由上层换算成所属文件。
/// </summary>
public sealed class SdTimeline : ContentControl
{
    public static readonly StyledProperty<IReadOnlyList<CameraSdFile>?> FilesProperty =
        AvaloniaProperty.Register<SdTimeline, IReadOnlyList<CameraSdFile>?>(nameof(Files));

    public static readonly StyledProperty<IReadOnlyList<CameraSdEvent>?> EventsProperty =
        AvaloniaProperty.Register<SdTimeline, IReadOnlyList<CameraSdEvent>?>(nameof(Events));

    public static readonly StyledProperty<DateTime> DayProperty =
        AvaloniaProperty.Register<SdTimeline, DateTime>(nameof(Day), DateTime.Today);

    public static readonly StyledProperty<DateTime?> PlayheadProperty =
        AvaloniaProperty.Register<SdTimeline, DateTime?>(nameof(Playhead));

    static SdTimeline()
    {
        AffectsRender<SdTimeline>(FilesProperty, EventsProperty, DayProperty, PlayheadProperty);
    }

    public SdTimeline()
    {
        // 空 Control 自身不一定命中：Content 铺一块透明面板，整块矩形都能收到指针
        Content = new Border { Background = Brushes.Transparent };
        Cursor = new Cursor(StandardCursorType.SizeWestEast);
        AddHandler(PointerPressedEvent, OnPressed, RoutingStrategies.Bubble);
        AddHandler(PointerMovedEvent, OnMoved, RoutingStrategies.Bubble);
        AddHandler(PointerReleasedEvent, OnReleased, RoutingStrategies.Bubble);
        AddHandler(PointerCaptureLostEvent, OnCaptureLost, RoutingStrategies.Bubble);
        AddHandler(PointerWheelChangedEvent, OnWheel, RoutingStrategies.Bubble);
    }

    public IReadOnlyList<CameraSdFile>? Files
    {
        get => GetValue(FilesProperty);
        set => SetValue(FilesProperty, value);
    }

    public IReadOnlyList<CameraSdEvent>? Events
    {
        get => GetValue(EventsProperty);
        set => SetValue(EventsProperty, value);
    }

    public DateTime Day
    {
        get => GetValue(DayProperty);
        set => SetValue(DayProperty, value);
    }

    public DateTime? Playhead
    {
        get => GetValue(PlayheadProperty);
        set => SetValue(PlayheadProperty, value);
    }

    public event EventHandler<DateTime>? SeekRequested;

    /// <summary>手指刚拖动起来：上层先停住画面，等松手再跳到落点。</summary>
    public event EventHandler? ScrubStarted;

    private const double MarginX = 12;
    private const double TrackTop = 32;
    private const double TrackHeight = 32;
    private const double SliderCenterY = 94;
    private const double SliderTrackH = 4;
    private const double SliderThumbH = 12;
    private const double MinWindow = 1800;   // 最细看到 30 分钟
    private const double MaxWindow = 86400;  // 最粗全天
    private const double DaySeconds = 86400;
    private const double PressThreshold = 4;

    // 视图只记两件事：指针下的时间、窗口有多长；窗口起点由它们算出来
    private double _viewLen = DaySeconds;
    private double _focus = DaySeconds / 2;

    private bool _pressed;
    private bool _moved;
    private bool _onSlider;
    private double _pressX;
    private double _pressFocus;
    private long _lastReleaseTick;
    private const long DoubleTapMs = 300;

    // 一天只自动框一次：等录像列表到了，把窗口对准当天有画面的那一段
    private DateTime? _framedDay;

    private double DayEpochStart => new DateTimeOffset(Day.Date).ToUnixTimeSeconds();

    private double ViewStart => Clamp(_focus - _viewLen / 2, 0, Math.Max(0, DaySeconds - _viewLen));
    private double ViewEnd => ViewStart + _viewLen;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // 换日期：先回到全天，等录像列表到了再框到有画面的那一段
        if (change.Property == DayProperty)
        {
            _framedDay = null;
            _viewLen = DaySeconds;
            _focus = Playhead is { } p && p.Date == Day.Date
                ? Clamp(new DateTimeOffset(p).ToUnixTimeSeconds() - DayEpochStart, 0, DaySeconds)
                : DaySeconds / 2;
            FrameToFiles();
            InvalidateVisual();
            return;
        }

        if (change.Property == FilesProperty)
        {
            FrameToFiles();
            InvalidateVisual();
            return;
        }

        // 播放推进：内容从指针下滑过，指针自己不动
        if (change.Property == PlayheadProperty && !_pressed && Playhead is { } playhead && playhead.Date == Day.Date)
        {
            _focus = Clamp(new DateTimeOffset(playhead).ToUnixTimeSeconds() - DayEpochStart, 0, DaySeconds);
            InvalidateVisual();
        }
    }

    /// <summary>把窗口框到当天有录像的时段，太长就只框开头一段——滑块得看得出在什么位置。</summary>
    private void FrameToFiles()
    {
        if (_framedDay == Day.Date) return;
        if (Files is not { Count: > 0 } files) return;

        var dayStart = DayEpochStart;
        double first = double.MaxValue, last = double.MinValue;
        foreach (var f in files)
        {
            var a = f.Start - dayStart;
            var b = a + f.Duration;
            if (b <= 0 || a >= DaySeconds) continue;
            first = Math.Min(first, Math.Max(0, a));
            last = Math.Max(last, Math.Min(DaySeconds, b));
        }
        if (first > last) return;

        var span = last - first;
        if (span <= 21600)
        {
            _viewLen = Clamp(span + 1200, MinWindow, 21600);
            _focus = Clamp((first + last) / 2, 0, DaySeconds);
        }
        else
        {
            // 一段接一段录满整天：只框六小时，围着正在播的位置，没在播就贴到最近有画面的一段
            _viewLen = 21600;
            _focus = Playhead is { } p && p.Date == Day.Date
                ? Clamp(new DateTimeOffset(p).ToUnixTimeSeconds() - dayStart, 0, DaySeconds)
                : Clamp(last - 1800, 0, DaySeconds);
        }
        _framedDay = Day.Date;
    }

    /// <summary>
    /// 摄像机只肯从文件（约一分钟一段）的开头起播，段中间给不出画面：
    /// 落点直接吸到所在段的开头，松手后指针不会又跳一下。
    /// </summary>
    private double SnapToFileStart(double sec)
    {
        if (Files is not { Count: > 0 } files) return sec;
        var dayStart = DayEpochStart;
        foreach (var f in files)
        {
            var start = f.Start - dayStart;
            if (sec >= start && sec < start + f.Duration) return Clamp(start, 0, DaySeconds);
        }
        return sec;
    }

    private void ResetWindow()
    {
        _viewLen = DaySeconds;
        InvalidateVisual();
    }

    private static double Clamp(double v, double min, double max) => Math.Max(min, Math.Min(max, v));
    private static double Clamp01(double v) => Clamp(v, 0, 1);

    private double X(double secInDay, double trackWidth) =>
        MarginX + trackWidth * Clamp01((secInDay - ViewStart) / _viewLen);

    public override void Render(DrawingContext ctx)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 24 || h <= 20) return;

        var bg = new SolidColorBrush(Color.Parse("#12151C"));
        var line = new Pen(new SolidColorBrush(Color.Parse("#22FFFFFF")), 1);
        ctx.DrawRectangle(bg, line, new Rect(0.5, 0.5, w - 1, h - 1), 12, 12);

        var tw = w - MarginX * 2;
        var dayStart = DayEpochStart;
        var dayEnd = dayStart + DaySeconds;
        var viewStart = ViewStart;
        var viewEnd = ViewEnd;

        // 网格刻度：窗口越细，格子越密
        var step = PickStep(_viewLen);
        var grid = new Pen(new SolidColorBrush(Color.Parse("#18FFFFFF")), 1);
        var labelBrush = new SolidColorBrush(Color.Parse("#8A909C"));
        var first = Math.Ceiling(viewStart / step) * step;
        for (var s = first; s <= viewEnd; s += step)
        {
            var x = X(s, tw);
            ctx.DrawLine(grid, new Point(x, TrackTop - 4), new Point(x, TrackTop + TrackHeight + 2));
            var t = TimeSpan.FromSeconds(s);
            var label = $"{t.Hours:00}:{t.Minutes:00}";
            DrawLabel(ctx, x, label, TrackTop + TrackHeight + 4, labelBrush);
        }

        var files = Files;
        if (files != null)
        {
            foreach (var f in files)
            {
                if (f.Start >= dayEnd || f.Start + f.Duration <= dayStart) continue;
                var s1 = f.Start - dayStart;
                var s2 = f.Start + f.Duration - dayStart;
                if (s2 < viewStart || s1 > viewEnd) continue;
                var x1 = X(Clamp(s1, viewStart, viewEnd), tw);
                var x2 = X(Clamp(s2, viewStart, viewEnd), tw);
                var rect = new Rect(x1, TrackTop, Math.Max(1.5, x2 - x1 - 0.6), TrackHeight);
                var color = ColorFor(f, Events);
                ctx.DrawRectangle(new SolidColorBrush(color), null, rect, 2.5, 2.5);
            }
        }

        if (Events != null)
        {
            foreach (var e in Events)
            {
                if (e.Start < dayStart || e.Start >= dayEnd) continue;
                var sec = e.Start - dayStart;
                if (sec < viewStart || sec > viewEnd) continue;
                var x = X(sec, tw);
                var color = ColorForEvent(e.Type);
                var geo = new StreamGeometry();
                using (var g = geo.Open())
                {
                    g.BeginFigure(new Point(x, TrackTop - 8), true);
                    g.LineTo(new Point(x - 3.2, TrackTop - 2.5));
                    g.LineTo(new Point(x + 3.2, TrackTop - 2.5));
                    g.EndFigure(true);
                }
                ctx.DrawGeometry(new SolidColorBrush(color), null, geo);
            }
        }

        DrawSlider(ctx, tw, dayStart, files);

        // 指针：钉在落点上，内容从它下面走
        var nx = X(_focus, tw);
        DrawNeedle(ctx, nx, w);

        // 拖动时给个读数，划到哪一秒一目了然
        if (_pressed && _moved) DrawTimePill(ctx, nx, w);
    }

    private void DrawSlider(DrawingContext ctx, double tw, double dayStart, IReadOnlyList<CameraSdFile>? files)
    {
        // 底轨 = 一整天：有录像的地方垫几笔浅色，缩得很小时也知道货在哪
        ctx.DrawRectangle(new SolidColorBrush(Color.Parse("#1AFFFFFF")), null,
            new Rect(MarginX, SliderCenterY - SliderTrackH / 2, tw, SliderTrackH), 2, 2);

        if (files != null)
        {
            foreach (var f in files)
            {
                var s1 = Clamp(f.Start - dayStart, 0, DaySeconds);
                var s2 = Clamp(f.Start + f.Duration - dayStart, 0, DaySeconds);
                if (s2 <= s1) continue;
                var x1 = MarginX + tw * (s1 / DaySeconds);
                var x2 = MarginX + tw * (s2 / DaySeconds);
                var c = ColorFor(f, null);
                ctx.DrawRectangle(new SolidColorBrush(c, 0.45), null,
                    new Rect(x1, SliderCenterY - SliderTrackH / 2, Math.Max(1, x2 - x1), SliderTrackH), 2, 2);
            }
        }

        // 滑块 = 当前看着的这一段，拖动时它跟着手走
        var viewStart = ViewStart;
        var sx1 = MarginX + tw * (viewStart / DaySeconds);
        var sx2 = MarginX + tw * ((viewStart + _viewLen) / DaySeconds);
        var thumbW = Math.Max(24, sx2 - sx1);
        var thumbX = Clamp(sx1, MarginX, MarginX + Math.Max(0, tw - thumbW));
        var fill = _pressed && _moved ? Color.Parse("#66C7A8FF") : Color.Parse("#3DC7A8FF");
        var pen = new Pen(new SolidColorBrush(Color.Parse("#BFC7A8FF")), 1);
        ctx.DrawRectangle(new SolidColorBrush(fill), pen,
            new Rect(thumbX, SliderCenterY - SliderThumbH / 2, thumbW, SliderThumbH), 6, 6);
    }

    private void DrawNeedle(DrawingContext ctx, double x, double w)
    {
        var accent = Color.Parse("#C7A8FF");
        var top = TrackTop - 9;
        var bottom = TrackTop + TrackHeight + 2;

        // 底下垫一层淡光，细线在深色底上不显脏
        ctx.DrawLine(new Pen(new SolidColorBrush(Color.Parse("#2AC7A8FF")), 5),
            new Point(x, top + 4), new Point(x, bottom));
        ctx.DrawLine(new Pen(new SolidColorBrush(accent), 1.6), new Point(x, top + 4), new Point(x, bottom));

        var head = new StreamGeometry();
        using (var g = head.Open())
        {
            g.BeginFigure(new Point(x, TrackTop + 2.5), true);
            g.LineTo(new Point(Clamp(x - 5, 1, w - 1), top));
            g.LineTo(new Point(Clamp(x + 5, 1, w - 1), top));
            g.EndFigure(true);
        }
        ctx.DrawGeometry(new SolidColorBrush(accent), null, head);
    }

    private void DrawTimePill(DrawingContext ctx, double x, double w)
    {
        var text = TimeSpan.FromSeconds(_focus).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default), 10.5, new SolidColorBrush(Color.Parse("#F2EDFF")));
        const double padX = 7;
        const double pillH = 19;
        var pillW = ft.Width + padX * 2;
        var left = Clamp(x - pillW / 2, 2, Math.Max(2, w - pillW - 2));
        var rect = new Rect(left, 2, pillW, pillH);
        ctx.DrawRectangle(new SolidColorBrush(Color.Parse("#F2181B24")),
            new Pen(new SolidColorBrush(Color.Parse("#80C7A8FF")), 1), rect, pillH / 2, pillH / 2);
        ctx.DrawText(ft, new Point(left + padX, 2 + (pillH - ft.Height) / 2));
    }

    private static double PickStep(double len) =>
        len > 28800 ? 10800 : len > 14400 ? 7200 : len > 7200 ? 3600 :
        len > 3600 ? 1800 : len > 1800 ? 900 : 300;

    private static void DrawLabel(DrawingContext ctx, double x, string text, double y, IBrush brush)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default), 9.5, brush);
        ctx.DrawText(ft, new Point(x - ft.Width / 2, y));
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var pos = e.GetPosition(this);
        RuntimeDiagnostics.Note("sd-timeline: 按下命中");
        _pressed = true;
        _moved = false;
        // 按在底部滑块上 = 直接抓着滑块走；按在上面的标尺上 = 让内容跟着手走
        _onSlider = pos.Y >= SliderCenterY - SliderThumbH;
        _pressX = pos.X;
        _pressFocus = _focus;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (!_pressed) return;

        var x = e.GetPosition(this).X;
        var tw = Bounds.Width - MarginX * 2;
        if (tw <= 0) return;

        if (!_moved)
        {
            if (Math.Abs(x - _pressX) <= PressThreshold) return;
            _moved = true;
            RuntimeDiagnostics.Note("sd-timeline: 进入拖动定位");
            ScrubStarted?.Invoke(this, EventArgs.Empty);
        }

        var dx = x - _pressX;
        // 抓滑块：滑块跟着手走（往右 = 看更晚的时间）；拖标尺：内容跟着手走（往右 = 看更早的时间）
        var shift = _onSlider ? dx / tw * DaySeconds : -dx / tw * _viewLen;
        _focus = SnapToFileStart(Clamp(_pressFocus + shift, 0, DaySeconds));
        RuntimeDiagnostics.Note($"sd-timeline: 拖到 {_focus:F0}s");
        InvalidateVisual();
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_pressed) return;
        _pressed = false;
        e.Pointer.Capture(null);

        // 双击复原全天：两次松开间隔很短且没拖动过，按复原处理
        var now = Environment.TickCount64;
        var doubleTap = !_moved && now - _lastReleaseTick <= DoubleTapMs;
        _lastReleaseTick = now;

        var tw = Bounds.Width - MarginX * 2;
        if (tw <= 0) return;
        if (doubleTap)
        {
            ResetWindow();
            return;
        }

        if (_moved)
        {
            // 松手就跳：指针下的段头就是播放入口
            SeekRequested?.Invoke(this, Day.Date.AddSeconds(Clamp(_focus, 0, DaySeconds - 0.001)));
        }
        else if (!_onSlider)
        {
            // 点标尺：把那一点挪到指针下，再回看
            var frac = Clamp01((e.GetPosition(this).X - MarginX) / tw);
            _focus = SnapToFileStart(Clamp(ViewStart + frac * _viewLen, 0, DaySeconds));
            InvalidateVisual();
            SeekRequested?.Invoke(this, Day.Date.AddSeconds(Clamp(_focus, 0, DaySeconds - 0.001)));
        }
        else
        {
            // 点滑块空处：把这一段挪到那一点，指针时间不变，也不跳播放
            var frac = Clamp01((e.GetPosition(this).X - MarginX) / tw);
            _focus = Clamp(frac * DaySeconds, 0, DaySeconds);
            InvalidateVisual();
        }
        e.Handled = true;
    }

    private void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _pressed = false;
        _moved = false;
        InvalidateVisual();
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        var tw = Bounds.Width - MarginX * 2;
        if (tw <= 0) return;

        // 滚轮只缩放，锚点就是指针：放大缩小都还看着同一秒
        var newLen = Clamp(_viewLen * (e.Delta.Y > 0 ? 0.8 : 1.25), MinWindow, MaxWindow);
        if (Math.Abs(newLen - _viewLen) < 0.5)
        {
            e.Handled = true;
            return;
        }
        _viewLen = newLen;
        RuntimeDiagnostics.Note($"sd-timeline: 滚轮缩放 dy={e.Delta.Y:F2} 窗口={_viewLen:F0}s");
        InvalidateVisual();
        e.Handled = true;
    }

    private static Color ColorFor(CameraSdFile f, IReadOnlyList<CameraSdEvent>? events)
    {
        if (events != null)
        {
            var best = -1;
            foreach (var e in events)
            {
                if (e.Start < f.Start || e.Start >= f.Start + f.Duration) continue;
                if (e.Type > best) best = e.Type;
            }
            if (best >= 0) return ColorForEvent(best);
        }
        return f.Motion ? Color.Parse("#B78A4A") : Color.Parse("#3E5D7A");
    }

    private static Color ColorForEvent(int type) => type switch
    {
        1 or 4 or 5 or 17 => Color.Parse("#C2575B"), // 人 / 人脸 / 熟人 / 靠近
        19 => Color.Parse("#B07A3C"),                // 车
        7 => Color.Parse("#9B6BC4"),                 // 哭声
        20 or 21 or 22 => Color.Parse("#8A6A3E"),    // 区域 / 徘徊
        _ => Color.Parse("#6F8F5A"),                 // 画面变化
    };
}
