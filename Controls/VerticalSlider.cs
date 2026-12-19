// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;

namespace MiHomeHub.Controls;

/// <summary>
/// 自绘竖向滑杆：底部是最小值、顶部是最大值，外观沿用主题里的滑杆（细圆角轨 + 已填段 + 圆钮）。
/// 需求很简单，独立自绘比套用只有横向模板的 Slider 更稳，也不依赖 Track 的竖向排布细节。
/// </summary>
public sealed class VerticalSlider : Control
{
    public static readonly StyledProperty<double> MinimumProperty =
        AvaloniaProperty.Register<VerticalSlider, double>(nameof(Minimum));

    public static readonly StyledProperty<double> MaximumProperty =
        AvaloniaProperty.Register<VerticalSlider, double>(nameof(Maximum), 1d);

    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<VerticalSlider, double>(nameof(Value),
            defaultBindingMode: BindingMode.TwoWay,
            coerce: (o, v) => o is VerticalSlider s
                ? double.IsFinite(v) ? Math.Clamp(v, s.Minimum, s.Maximum) : s.Minimum
                : v);

    public static readonly StyledProperty<IBrush?> TrackBrushProperty =
        AvaloniaProperty.Register<VerticalSlider, IBrush?>(nameof(TrackBrush));

    public static readonly StyledProperty<IBrush?> FillBrushProperty =
        AvaloniaProperty.Register<VerticalSlider, IBrush?>(nameof(FillBrush));

    public static readonly StyledProperty<IBrush?> ThumbBrushProperty =
        AvaloniaProperty.Register<VerticalSlider, IBrush?>(nameof(ThumbBrush));

    public static readonly StyledProperty<IBrush?> ThumbBorderBrushProperty =
        AvaloniaProperty.Register<VerticalSlider, IBrush?>(nameof(ThumbBorderBrush));

    public static readonly StyledProperty<double> ThumbBorderThicknessProperty =
        AvaloniaProperty.Register<VerticalSlider, double>(nameof(ThumbBorderThickness), 1d);

    private const double TrackWidth = 10;
    private const double ThumbSize = 18;

    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    private bool _dragging;

    static VerticalSlider()
    {
        AffectsRender<VerticalSlider>(ValueProperty, MinimumProperty, MaximumProperty,
            TrackBrushProperty, FillBrushProperty, ThumbBrushProperty, ThumbBorderBrushProperty,
            ThumbBorderThicknessProperty);
    }

    public VerticalSlider()
    {
        Cursor = HandCursor;
    }

    public event EventHandler? ValueChanged;

    public double Minimum
    {
        get => GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    public double Maximum
    {
        get => GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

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

    public IBrush? ThumbBrush
    {
        get => GetValue(ThumbBrushProperty);
        set => SetValue(ThumbBrushProperty, value);
    }

    public IBrush? ThumbBorderBrush
    {
        get => GetValue(ThumbBorderBrushProperty);
        set => SetValue(ThumbBorderBrushProperty, value);
    }

    public double ThumbBorderThickness
    {
        get => GetValue(ThumbBorderThicknessProperty);
        set => SetValue(ThumbBorderThicknessProperty, value);
    }

    private double Range => Maximum - Minimum;

    private double TrackTop => ThumbSize / 2;

    private double TrackBottom => Bounds.Height - ThumbSize / 2;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty)
            ValueChanged?.Invoke(this, EventArgs.Empty);
    }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 0 || height <= 0) return;

        var top = TrackTop;
        var bottom = TrackBottom;
        var trackHeight = bottom - top;
        if (trackHeight <= 0) return;

        var centerX = width / 2;
        var radius = TrackWidth / 2;
        var trackRect = new Rect(centerX - radius, top, TrackWidth, trackHeight);
        context.DrawRectangle(TrackBrush ?? Brushes.Gray, null, new RoundedRect(trackRect, radius));

        var ratio = Range <= 0 ? 0 : Math.Clamp((Value - Minimum) / Range, 0, 1);
        var thumbCenterY = bottom - ratio * trackHeight;

        var fillHeight = bottom - thumbCenterY;
        if (fillHeight > 0.5)
        {
            var fillRect = new Rect(centerX - radius, thumbCenterY, TrackWidth, fillHeight);
            var fillRadius = Math.Min(radius, fillHeight / 2);
            context.DrawRectangle(FillBrush ?? Brushes.White, null, new RoundedRect(fillRect, fillRadius));
        }

        // 圆钮带一层很淡的投影，压在深色底上也看得出层次
        context.DrawEllipse(new SolidColorBrush(Color.FromArgb(0x28, 0, 0, 0)), null,
            new Point(centerX, thumbCenterY + 1), ThumbSize / 2 + 0.5, ThumbSize / 2 + 0.5);
        var thumbRect = new Rect(centerX - ThumbSize / 2, thumbCenterY - ThumbSize / 2, ThumbSize, ThumbSize);
        context.DrawEllipse(ThumbBrush ?? Brushes.White,
            new Pen(ThumbBorderBrush ?? Brushes.Transparent, Math.Max(0, ThumbBorderThickness)),
            thumbRect.Center, ThumbSize / 2, ThumbSize / 2);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed) return;
        _dragging = true;
        e.Pointer.Capture(this);
        SetValueFromY(point.Position.Y);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_dragging) return;
        SetValueFromY(e.GetPosition(this).Y);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragging) return;
        _dragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragging = false;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (Range <= 0) return;
        e.Handled = true;
        var step = Math.Max(Range / 20, 0.001);
        SetCurrentValue(ValueProperty, Math.Clamp(Value + Math.Sign(e.Delta.Y) * step, Minimum, Maximum));
    }

    /// <summary>按指针的 Y 坐标换算取值：底部最小、顶部最大。</summary>
    private void SetValueFromY(double y)
    {
        var top = TrackTop;
        var bottom = TrackBottom;
        var trackHeight = bottom - top;
        if (trackHeight <= 0 || Range <= 0) return;
        var ratio = Math.Clamp(1 - (y - top) / trackHeight, 0, 1);
        SetCurrentValue(ValueProperty, Minimum + ratio * Range);
    }
}