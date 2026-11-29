// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Media;

namespace MiHomeHub.Controls;

/// <summary>
/// 细进度条（主界面音乐浮层 / 桌面媒体卡共用），只负责画、不接指针：
/// 拖动由外层的透明命中条接管，条本身 IsHitTestVisible=false。
///
/// 为什么不用 Slider 模板：原来那条是「底轨 Border + Slider 的 PART_DecreaseButton + Thumb」
/// 三层叠出来的，底轨和已填段各自画一遍圆角，两个圆角的边缘在左端压不到一起，
/// 进度很小的时候会留下一条比轨道略高、略亮的碎块，看着就像没擦干净的 UI 残留。
/// 这里整条只画一次：底轨按 6 高的胶囊铺满，已填段用同一个左端半径裁出，
/// 圆钮压在上面，左缘只有一层轮廓，不会再有多出来的那一小块。
/// </summary>
public class SeekBar : Control
{
    public static readonly StyledProperty<double> MinimumProperty =
        AvaloniaProperty.Register<SeekBar, double>(nameof(Minimum), 0d);

    public static readonly StyledProperty<double> MaximumProperty =
        AvaloniaProperty.Register<SeekBar, double>(nameof(Maximum), 1d);

    /// <summary>当前进度（按 Minimum~Maximum 取值，超出自动夹紧）。单向绑给 VM 即可。</summary>
    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<SeekBar, double>(nameof(Value), 0d,
            defaultBindingMode: BindingMode.OneWay, coerce: CoerceValue);

    public static readonly StyledProperty<IBrush?> TrackBrushProperty =
        AvaloniaProperty.Register<SeekBar, IBrush?>(nameof(TrackBrush));

    public static readonly StyledProperty<IBrush?> FillBrushProperty =
        AvaloniaProperty.Register<SeekBar, IBrush?>(nameof(FillBrush));

    public static readonly StyledProperty<IBrush?> ThumbBrushProperty =
        AvaloniaProperty.Register<SeekBar, IBrush?>(nameof(ThumbBrush));

    public static readonly StyledProperty<IBrush?> ThumbBorderBrushProperty =
        AvaloniaProperty.Register<SeekBar, IBrush?>(nameof(ThumbBorderBrush));

    /// <summary>轨道高度（DIP）；圆角取一半，整条是胶囊形。</summary>
    public static readonly StyledProperty<double> TrackHeightProperty =
        AvaloniaProperty.Register<SeekBar, double>(nameof(TrackHeight), 6d);

    /// <summary>圆钮直径（DIP）。</summary>
    public static readonly StyledProperty<double> ThumbSizeProperty =
        AvaloniaProperty.Register<SeekBar, double>(nameof(ThumbSize), 13d);

    static SeekBar()
    {
        AffectsRender<SeekBar>(ValueProperty, MinimumProperty, MaximumProperty,
            TrackBrushProperty, FillBrushProperty, ThumbBrushProperty, ThumbBorderBrushProperty,
            TrackHeightProperty, ThumbSizeProperty);
    }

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

    public double TrackHeight
    {
        get => GetValue(TrackHeightProperty);
        set => SetValue(TrackHeightProperty, value);
    }

    public double ThumbSize
    {
        get => GetValue(ThumbSizeProperty);
        set => SetValue(ThumbSizeProperty, value);
    }

    private static double CoerceValue(AvaloniaObject target, double value)
    {
        if (target is not SeekBar bar) return value;
        var min = bar.Minimum;
        var max = bar.Maximum;
        if (min > max) (min, max) = (max, min);
        if (double.IsNaN(value)) return min;
        return Math.Clamp(value, min, max);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // 范围改了，现值要跟着重新夹紧，否则换设备 / 换曲目时圆钮会停在旧的百分比上
        if (change.Property == MinimumProperty || change.Property == MaximumProperty)
        {
            CoerceValue(ValueProperty);
            InvalidateVisual();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var height = double.IsNaN(Height) ? 24 : Height;
        return new Size(0, height);
    }

    public override void Render(DrawingContext context)
    {
        if (Bounds.Width <= 1 || Bounds.Height <= 1) return;

        // 不可拖（CanSeek=false）时整条压一档亮度，一眼看出这条现在按不动
        if (IsEffectivelyEnabled)
        {
            DrawBar(context);
            return;
        }
        using (context.PushOpacity(0.55))
            DrawBar(context);
    }

    private void DrawBar(DrawingContext context)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;

        var track = Math.Max(1, TrackHeight);
        var centerY = height / 2;
        var radius = track / 2;

        // 底轨：一根整胶囊，左右圆角只有这一处轮廓
        if (TrackBrush is { } trackBrush)
        {
            context.DrawRectangle(trackBrush, null,
                new RoundedRect(new Rect(0, centerY - radius, width, track), radius));
        }

        var min = Math.Min(Minimum, Maximum);
        var max = Math.Max(Minimum, Maximum);
        var fraction = max > min ? (Value - min) / (max - min) : 0d;
        fraction = Math.Clamp(fraction, 0d, 1d);

        var thumbSize = Math.Clamp(ThumbSize, 2, Math.Max(2, height));
        var thumbRadius = thumbSize / 2;
        var travel = Math.Max(0, width - thumbSize);
        var centerX = thumbRadius + fraction * travel;

        // 已填段：到圆钮圆心为止（后半截被圆钮盖住，看起来就是穿进圆心）
        var fillWidth = Math.Min(width, centerX);
        if (fillWidth > 0.5 && FillBrush is { } fillBrush)
        {
            // 左端沿用底轨的圆角，宽度不足一个圆角时按半宽收，绝不画出一个比轨道还高的头
            var leftRadius = Math.Min(radius, fillWidth / 2);
            context.DrawRectangle(fillBrush, null,
                new RoundedRect(new Rect(0, centerY - radius, fillWidth, track),
                    new CornerRadius(leftRadius, 0, 0, leftRadius)));
        }

        // 圆钮：先一层很淡的投影，再白圆 + 1px 描边
        var thumbRect = new Rect(centerX - thumbRadius, centerY - thumbRadius, thumbSize, thumbSize);
        var shadowRect = new Rect(
            thumbRect.X - 1.5, thumbRect.Y - 0.5,
            thumbRect.Width + 3, thumbRect.Height + 3);
        context.DrawEllipse(new SolidColorBrush(Color.FromArgb(40, 0, 0, 0)), null, shadowRect);
        var border = ThumbBorderBrush is { } b ? new Pen(b, 1) : null;
        context.DrawEllipse(ThumbBrush ?? Brushes.White, border, thumbRect);
    }
}
