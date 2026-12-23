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
/// 彩虹律动加载动画（参考 Web 版「流光 · 彩虹律动」）：28 根细竖条以中线为轴上下呼吸，
/// 中间高两边矮，相邻竖条错开 50ms 形成一道左右扫过的波；整组竖条共用一条竖向彩虹渐变，
/// 3 秒一个来回缓慢流动。每帧只画 28 个圆角矩形，比 28 套关键帧动画便宜得多，
/// 也能画出连续的呼吸曲线。
/// </summary>
public class AiFlowLoader : Control
{
    private const int BarCount = 28;

    /// <summary>彩虹渐变来回流动一趟的时长（秒）。</summary>
    private const double FlowCycle = 5.5;

    /// <summary>以下尺寸都以 100 高 / 220 宽的参考稿为基准，渲染时等比缩放。</summary>
    private const double MinBarHeight = 4.5;
    private const double BaseBarWidth = 4.0;
    private const double BaseGap = 3.6;

    private const double MinAlpha = 0.16;
    private const double MaxAlpha = 0.78;

    /// <summary>彩虹顺序（自下而上，取自参考稿的竖条渐变）。</summary>
    private static readonly Color[] Rainbow =
    [
        Color.Parse("#FF6B6B"), Color.Parse("#FFA07A"), Color.Parse("#FFD700"),
        Color.Parse("#4ECDC4"), Color.Parse("#45B7D1"), Color.Parse("#A18CD1"), Color.Parse("#F093FB"),
    ];

    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = new();
    private readonly double[] _maxHeight = new double[BarCount];
    private readonly double[] _duration = new double[BarCount];
    private readonly double[] _delay = new double[BarCount];

    public AiFlowLoader()
    {
        // 只配置不启动：三参数构造会顺手 Start()，被模板构造还没挂树的实例就停不下来了
        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(40),
        };
        for (var i = 0; i < BarCount; i++)
        {
            // 波峰压低一档、呼吸周期拉长近一倍、相邻竖条错开更多：整体更缓更柔，不再急促跳动
            _maxHeight[i] = 7 + 44 * Math.Sin(i / (double)(BarCount - 1) * Math.PI);
            _duration[i] = 1.7 + Math.Sin(i * 0.22) * 0.45;
            _delay[i] = i * 0.07;
        }
        ClipToBounds = false;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!IsEffectivelyVisible) return;
        InvalidateVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _timer.Tick -= OnTick;
        _timer.Tick += OnTick;
        _clock.Start();
        _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer.Stop();
        // 一起退订：timer 会强引用本控件，断开后旧树才是一整块可回收的孤岛
        _timer.Tick -= OnTick;
        _clock.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 0 || h <= 0 || !_clock.IsRunning) return;

        var scale = Math.Min(h / 100.0, w / 220.0);
        if (scale <= 0) return;
        var barW = BaseBarWidth * scale;
        var gap = BaseGap * scale;
        var totalW = BarCount * barW + (BarCount - 1) * gap;
        var left = (w - totalW) / 2;
        var centerY = h / 2;
        var t = _clock.Elapsed.TotalSeconds;
        var brush = BuildFlowBrush(0.5 - 0.5 * Math.Cos(2 * Math.PI * t / FlowCycle));

        for (var i = 0; i < BarCount; i++)
        {
            var phase = (t - _delay[i]) / _duration[i];
            phase -= Math.Floor(phase);                    // 归一到 0~1，负值也兜住
            var wave = 0.5 - 0.5 * Math.Cos(2 * Math.PI * phase);   // 0 → 1 → 0，圆滑呼吸
            var height = (MinBarHeight + (_maxHeight[i] - MinBarHeight) * wave) * scale;
            var alpha = MinAlpha + (MaxAlpha - MinAlpha) * wave;
            var x = left + i * (barW + gap);
            var rect = new Rect(x, centerY - height / 2, barW, height);
            using (context.PushOpacity(alpha))
                context.DrawRectangle(brush, null, rect, barW / 2, barW / 2);
        }
    }

    /// <summary>每帧重建一条竖向彩虹渐变：<paramref name="flow"/> 0→1→0 让色带在竖条里来回流动。</summary>
    private static LinearGradientBrush BuildFlowBrush(double flow)
    {
        const int steps = 12;
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0.5, 1, RelativeUnit.Relative),   // 0 = 底部（红）
            EndPoint = new RelativePoint(0.5, 0, RelativeUnit.Relative),     // 1 = 顶部（紫）
        };
        for (var k = 0; k <= steps; k++)
        {
            var offset = k / (double)steps;
            brush.GradientStops.Add(new GradientStop(SampleRainbow(offset * 1.5 + flow), offset));
        }
        return brush;
    }

    private static Color SampleRainbow(double u)
    {
        u -= Math.Floor(u);
        var pos = u * Rainbow.Length;
        var i = (int)pos % Rainbow.Length;
        var j = (i + 1) % Rainbow.Length;
        var f = pos - Math.Floor(pos);
        var a = Rainbow[i];
        var b = Rainbow[j];
        return Color.FromRgb(Lerp(a.R, b.R, f), Lerp(a.G, b.G, f), Lerp(a.B, b.B, f));
    }

    private static byte Lerp(byte a, byte b, double f) =>
        (byte)Math.Round(a + (b - a) * f);
}