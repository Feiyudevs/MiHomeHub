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
/// 语音输入时的实时声波条：5 根圆角竖条，安静时轻轻呼吸，说话时跟着麦克风音量起伏。
/// 只在 Active 且已挂到可视树时跑 60fps 定时器，停止后立刻归零，不做后台空转。
/// </summary>
public class VoiceWaveform : Control
{
    private const int BarCount = 5;
    private const double BarWidth = 2.6;
    private const double BarGap = 3.2;

    public static readonly StyledProperty<double> LevelProperty =
        AvaloniaProperty.Register<VoiceWaveform, double>(nameof(Level));

    public static readonly StyledProperty<IBrush?> BarBrushProperty =
        AvaloniaProperty.Register<VoiceWaveform, IBrush?>(nameof(BarBrush));

    public static readonly StyledProperty<bool> ActiveProperty =
        AvaloniaProperty.Register<VoiceWaveform, bool>(nameof(Active));

    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = new();
    private bool _attached;
    private double _smoothed;
    private TimeSpan _lastFrame;

    public double Level
    {
        get => GetValue(LevelProperty);
        set => SetValue(LevelProperty, value);
    }

    public IBrush? BarBrush
    {
        get => GetValue(BarBrushProperty);
        set => SetValue(BarBrushProperty, value);
    }

    public bool Active
    {
        get => GetValue(ActiveProperty);
        set => SetValue(ActiveProperty, value);
    }

    static VoiceWaveform()
    {
        AffectsRender<VoiceWaveform>(BarBrushProperty);
        ActiveProperty.Changed.AddClassHandler<VoiceWaveform>((x, _) => x.UpdateTimer());
    }

    public VoiceWaveform()
    {
        IsHitTestVisible = false;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _timer.Tick += OnTick;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        UpdateTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        UpdateTimer();
    }

    private void UpdateTimer()
    {
        if (_attached && Active)
        {
            if (_timer.IsEnabled) return;
            _clock.Restart();
            _lastFrame = TimeSpan.Zero;
            _smoothed = 0;
            _timer.Start();
        }
        else
        {
            _timer.Stop();
            _clock.Reset();
            _smoothed = 0;
            InvalidateVisual();
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var now = _clock.Elapsed;
        var dt = Math.Clamp((now - _lastFrame).TotalSeconds, 0, 0.05);
        _lastFrame = now;

        // 起音跟快、落音跟慢一点，波形看起来更柔顺，不抖
        var target = Math.Clamp(Level, 0, 1);
        var rate = target > _smoothed ? 1 - Math.Exp(-18 * dt) : 1 - Math.Exp(-7 * dt);
        _smoothed += (target - _smoothed) * rate;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 0 || height <= 0) return;

        var brush = BarBrush ?? Brushes.Red;
        var t = (float)_clock.Elapsed.TotalSeconds;
        var total = BarCount * BarWidth + (BarCount - 1) * BarGap;
        var startX = (width - total) / 2;
        var center = (BarCount - 1) / 2.0;

        for (var i = 0; i < BarCount; i++)
        {
            // 两层相位错开的正弦叠加：安静时也有轻微流动，说话时叠加音量
            var wave = 0.5 + 0.5 * Math.Sin(t * 5.2 + i * 1.05);
            var wave2 = 0.5 + 0.5 * Math.Sin(t * 3.1 - i * 1.65 + 0.8);
            var idle = 0.16 + 0.12 * wave;
            var loud = Math.Pow(Math.Clamp(_smoothed, 0, 1), 0.6);
            var edge = 1.0 - Math.Abs(i - center) * 0.14;
            var strength = Math.Clamp((idle + loud * (0.45 + 0.55 * wave2)) * edge, 0.1, 1.0);

            var barHeight = Math.Max(3.0, height * strength);
            var x = startX + i * (BarWidth + BarGap);
            var y = (height - barHeight) / 2;
            var opacity = 0.55 + 0.45 * strength;
            using (context.PushOpacity(opacity))
                context.DrawRectangle(brush, null, new Rect(x, y, BarWidth, barHeight), BarWidth / 2, BarWidth / 2);
        }
    }
}