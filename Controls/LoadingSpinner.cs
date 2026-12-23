// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace MiHomeHub.Controls;

/// <summary>
/// 统一的加载转圈：半环始终按控件中心自绘并绕中心旋转。
/// 以前各处直接拿 24×24 的 GeoSpinner 塞进不同尺寸的 Path，漏写 Stretch 时渲染框和几何中心对不上，
/// 转起来会被甩偏；这里只用 <see cref="Size"/> 决定大小，不再暴露 Path/几何/原点，避免再写错。
/// </summary>
public sealed class LoadingSpinner : Control
{
    /// <summary>转一圈的时长（秒）。</summary>
    private const double CycleSeconds = 0.9;

    public static readonly StyledProperty<double> SizeProperty =
        AvaloniaProperty.Register<LoadingSpinner, double>(nameof(Size), 16d);

    public static readonly StyledProperty<IBrush?> StrokeProperty =
        AvaloniaProperty.Register<LoadingSpinner, IBrush?>(nameof(Stroke));

    public static readonly StyledProperty<double> StrokeThicknessProperty =
        AvaloniaProperty.Register<LoadingSpinner, double>(nameof(StrokeThickness), 2d);

    public static readonly StyledProperty<bool> IsRunningProperty =
        AvaloniaProperty.Register<LoadingSpinner, bool>(nameof(IsRunning), true);

    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = new();
    private bool _attached;

    static LoadingSpinner()
    {
        AffectsMeasure<LoadingSpinner>(SizeProperty);
        AffectsRender<LoadingSpinner>(SizeProperty, StrokeProperty, StrokeThicknessProperty, IsRunningProperty);
    }

    public LoadingSpinner()
    {
        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(15),
        };
        _timer.Tick += OnTick;
        IsHitTestVisible = false;
    }

    /// <summary>边长（px），控件按这个尺寸正方形占用布局。</summary>
    public double Size
    {
        get => GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    /// <summary>半环描边色，不填则用白色。</summary>
    public IBrush? Stroke
    {
        get => GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    /// <summary>半环线宽（px）。</summary>
    public double StrokeThickness
    {
        get => GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    /// <summary>为 false 时停在 0° 不转，用于跟随加载状态省电。</summary>
    public bool IsRunning
    {
        get => GetValue(IsRunningProperty);
        set => SetValue(IsRunningProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var side = double.IsFinite(Size) ? Math.Max(0, Size) : 0;
        return new Size(side, side);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _timer.Tick -= OnTick;
        _timer.Tick += OnTick;
        _attached = true;
        UpdateTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _timer.Stop();
        _timer.Tick -= OnTick;
        _clock.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsRunningProperty || change.Property == IsVisibleProperty)
            UpdateTimer();
    }

    private void UpdateTimer()
    {
        // IsEffectivelyVisible 在 Avalonia 11 里只是普通属性、没有变更通知，挂在隐藏父容器里的转圈
        // 露出来时收不到回调：这里保持计时器按自身状态运行，父级不可见时由 OnTick 跳过重绘，露出来下一拍就转
        var shouldRun = _attached && IsRunning && IsVisible;
        if (shouldRun)
        {
            if (!_timer.IsEnabled)
            {
                _clock.Restart();
                _timer.Start();
            }
        }
        else
        {
            _timer.Stop();
            _clock.Reset();
        }
        InvalidateVisual();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!IsEffectivelyVisible) return;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var side = Math.Min(Bounds.Width, Bounds.Height);
        if (side <= 0) return;

        var thickness = Math.Clamp(StrokeThickness, 1, side / 2);
        var radius = Math.Max(0.5, (side - thickness) / 2);
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var brush = Stroke ?? Brushes.White;

        var angle = IsRunning && _clock.IsRunning
            ? _clock.Elapsed.TotalSeconds / CycleSeconds % 1 * 360
            : 0;

        // 从 12 点方向画 270° 弧，再整体绕控件中心旋转 —— 渲染框中心就是几何中心，不会再甩偏
        var startAngle = -Math.PI / 2;
        var endAngle = startAngle + Math.PI * 1.5;
        Point OnCircle(double a) => new(center.X + radius * Math.Cos(a), center.Y + radius * Math.Sin(a));

        var geometry = new StreamGeometry();
        using (var geo = geometry.Open())
        {
            geo.BeginFigure(OnCircle(startAngle), false);
            geo.ArcTo(OnCircle(endAngle), new Size(radius, radius), 0, true, SweepDirection.Clockwise);
            geo.EndFigure(false);
        }

        using (context.PushTransform(Matrix.CreateRotation(angle * Math.PI / 180, center)))
        {
            context.DrawGeometry(null, new Pen(brush, thickness, lineCap: PenLineCap.Round), geometry);
        }
    }
}