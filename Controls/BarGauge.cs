// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace MiHomeHub.Controls;

/// <summary>细横条进度（耗材余量等）：<see cref="Value"/> 取 0~1，宽度自适应所在容器。</summary>
public class BarGauge : Control
{
    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<BarGauge, double>(nameof(Value));

    public static readonly StyledProperty<IBrush?> TrackBrushProperty =
        AvaloniaProperty.Register<BarGauge, IBrush?>(nameof(TrackBrush));

    public static readonly StyledProperty<IBrush?> FillBrushProperty =
        AvaloniaProperty.Register<BarGauge, IBrush?>(nameof(FillBrush));

    static BarGauge()
    {
        AffectsRender<BarGauge>(ValueProperty, TrackBrushProperty, FillBrushProperty);
    }

    /// <summary>进度，0~1（超出自动夹紧）。</summary>
    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public IBrush? TrackBrush
    {
        get => GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    public IBrush? FillBrush
    {
        get => GetValue(FillBrushProperty);
        set => SetValue(FillBrushProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 1 || h <= 1) return;

        var radius = h / 2;
        var track = TrackBrush ?? new SolidColorBrush(Color.FromArgb(26, 255, 255, 255));
        context.DrawRectangle(track, null, new Rect(0, 0, w, h), radius, radius);

        var progress = Math.Clamp(Value, 0, 1);
        if (progress <= 0) return;
        var fill = FillBrush ?? Brushes.White;
        var fillWidth = Math.Max(h, w * progress);   // 极短进度也保留一个圆点，看得出还有余量
        context.DrawRectangle(fill, null, new Rect(0, 0, Math.Min(fillWidth, w), h), radius, radius);
    }
}