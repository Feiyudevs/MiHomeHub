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
/// 一天的 SD 卡时间轴：滚轮缩放、拖动平移，双击复原全天；有录像的分钟画成段，事件在顶上点一颗。
/// 点哪里就回哪里；摄像机只能从文件起点播，落点会由上层换算成所属文件。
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

    private const double MarginX = 12;
    private const double TrackTop = 22;
    private const double TrackHeight = 34;
    private const double MinWindow = 1800;   // 最细看到 30 分钟
    private const double MaxWindow = 86400; // 最粗全天
    private const double PressThreshold = 4;

    // 当前视图窗口（当天 0~86400 秒）
    private double _viewStart;
    private double _viewEnd = 86400;

    private bool _pressed;
    private bool _moved;
    private double _pressX;
    private double _pressViewStart;
    private double _pressViewEnd;
    private long _lastReleaseTick;
    private const long DoubleTapMs = 300;

    private double DayEpochStart => new DateTimeOffset(Day.Date).ToUnixTimeSeconds();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // 换日期时视图窗口回到全天
        if (change.Property == DayProperty) ResetWindow();
    }

    private void ResetWindow()
    {
        _viewStart = 0;
        _viewEnd = 86400;
        InvalidateVisual();
    }

    private static double Clamp(double v, double min, double max) => Math.Max(min, Math.Min(max, v));
    private static double Clamp01(double v) => Clamp(v, 0, 1);

    private void ClampWindow()
    {
        var len = Math.Min(_viewEnd - _viewStart, MaxWindow);
        _viewStart = Clamp(_viewStart, 0, MaxWindow - len);
        _viewEnd = _viewStart + len;
    }

    private double X(double secInDay, double trackWidth) =>
        MarginX + trackWidth * Clamp01((secInDay - _viewStart) / (_viewEnd - _viewStart));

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
        var dayEnd = dayStart + 86400;

        // 网格刻度：窗口越细，格子越密
        var step = PickStep(_viewEnd - _viewStart);
        var grid = new Pen(new SolidColorBrush(Color.Parse("#18FFFFFF")), 1);
        var labelBrush = new SolidColorBrush(Color.Parse("#8A909C"));
        var first = Math.Ceiling(_viewStart / step) * step;
        for (var s = first; s <= _viewEnd; s += step)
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
                if (s2 < _viewStart || s1 > _viewEnd) continue;
                var x1 = X(Clamp(s1, _viewStart, _viewEnd), tw);
                var x2 = X(Clamp(s2, _viewStart, _viewEnd), tw);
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
                if (sec < _viewStart || sec > _viewEnd) continue;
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

        if (Playhead is { } cursor && cursor.Date == Day.Date)
        {
            var sec = (new DateTimeOffset(cursor).ToUnixTimeSeconds() - dayStart);
            if (sec >= _viewStart && sec <= _viewEnd)
            {
                var x = X(sec, tw);
                var pen = new Pen(new SolidColorBrush(Color.Parse("#C7A8FF")), 1.4);
                ctx.DrawLine(pen, new Point(x, TrackTop - 12), new Point(x, TrackTop + TrackHeight + 2));
                ctx.DrawEllipse(new SolidColorBrush(Color.Parse("#C7A8FF")), null, new Point(x, TrackTop - 12), 2.4, 2.4);
            }
        }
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
        RuntimeDiagnostics.Note("sd-timeline: 按下命中");
        _pressed = true;
        _moved = false;
        _pressX = e.GetPosition(this).X;
        _pressViewStart = _viewStart;
        _pressViewEnd = _viewEnd;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (!_pressed) return;

        var x = e.GetPosition(this).X;
        if (!_moved && Math.Abs(x - _pressX) > PressThreshold)
        {
            _moved = true;
            RuntimeDiagnostics.Note("sd-timeline: 进入平移");
        }
        if (!_moved) return;

        var tw = Bounds.Width - MarginX * 2;
        if (tw <= 0) return;

        var len = _pressViewEnd - _pressViewStart;
        var dx = x - _pressX;
        // 从按下锚点绝对平移：两端一起挪同样的距离，窗口长度固定，绝不变相缩放
        var shift = -dx / tw * len;
        _viewStart = _pressViewStart + shift;
        _viewEnd = _pressViewEnd + shift;
        ClampWindow();
        RuntimeDiagnostics.Note($"sd-timeline: 平移 {_viewStart:F0}~{_viewEnd:F0}（长度 {_viewEnd - _viewStart:F0}s）");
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
        // 没拖动过才算点击：按视图窗口换算成当天时间
        if (!_moved)
        {
            var frac = Clamp01((e.GetPosition(this).X - MarginX) / tw);
            var sec = _viewStart + frac * (_viewEnd - _viewStart);
            SeekRequested?.Invoke(this, Day.Date.AddSeconds(Clamp(sec, 0, 86399.999)));
        }
        e.Handled = true;
    }

    private void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _pressed = false;
        _moved = false;
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        var tw = Bounds.Width - MarginX * 2;
        if (tw <= 0) return;

        // 滚轮只负责缩放；左右平移由按住拖动完成，不在这里混手势
        var frac = Clamp01((e.GetPosition(this).X - MarginX) / tw);
        var len = _viewEnd - _viewStart;
        var anchor = _viewStart + frac * len;
        var factor = e.Delta.Y > 0 ? 0.8 : 1.25;
        var newLen = Clamp(len * factor, MinWindow, MaxWindow);
        var newStart = anchor - frac * newLen;
        _viewStart = Clamp(newStart, 0, MaxWindow - newLen);
        _viewEnd = _viewStart + newLen;
        RuntimeDiagnostics.Note($"sd-timeline: 滚轮缩放 dy={e.Delta.Y:F2} 窗口={_viewEnd - _viewStart:F0}s");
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
