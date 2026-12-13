// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

namespace MiHomeHub.Controls;

/// <summary>
/// 星点阵列加载动画（参考 Web 版「流光 · 星点阵列」）：每列一个色相，
/// 按「行 + 列」拉开时间差，形成一道从左上斜着扫到右下的光波。
///
/// 为什么自己画而不是用 XAML 里 60 个带动画的 Ellipse：每帧点的半径和透明度都在连续变化，
/// 画一次只要 60 个圆；而 60 套关键帧动画会各自计时、各自触发属性通知，代价大得多，
/// 而且脉动要按 sin 连续取，关键帧的线性插值做不出那种「呼吸」的圆滑曲线。
/// </summary>
public class CameraLoadingDots : Control
{
    private const int Cols = 10;
    private const int Rows = 6;

    /// <summary>单颗点脉动一轮的时长（秒）。</summary>
    private const double Cycle = 1.45;

    /// <summary>从左上角到右下角，光波走完的时间差（秒）。</summary>
    private const double Spread = 1.7;

    /// <summary>脉动最小时 / 最大时的半径（像素）。</summary>
    private const double MinRadius = 1.0;
    private const double MaxRadius = 3.4;

    private const double Inset = 4;      // 边缘留一点，最大半径时不贴边
    private const double MinAlpha = 0.22;
    private const double MaxAlpha = 1.0;

    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = new();
    private readonly IBrush?[] _columnBrushes = new IBrush?[Cols];
    private bool? _paletteLight;

    public CameraLoadingDots()
    {
        // 30fps 足够：脉动本身是慢曲线，60fps 只是白白多画一倍圆。
        // 这里只配置、不启动：三参数构造重载会顺手 Start()，而被模板构造、
        // 还没挂上可视树的实例收不到 OnDetachedFromVisualTree，33ms 的定时器
        // 会一直通过 OnTick 强引用整棵旧控件树，主界面收起后也回收不掉。
        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33),
        };
        SyncPalette();

        ClipToBounds = false;
    }

    /// <summary>
    /// 十列的色相：冷青 → 蓝 → 靛 → 紫 → 品红，收在软件主色这一流域里，
    /// 不像原版那样整圈彩虹，放在画面上更稳，也不会和实时画面的颜色打架。
    /// 浅色主题的加载卡是白底，同色相再压深一档、饱和度提一点，
    /// 否则浅色点阵铺在白底上会发灰发糊。
    /// </summary>
    private static Color ColumnColor(int column, bool light)
    {
        var hue = 188 + column / (double)(Cols - 1) * 134;   // 188° ~ 322°
        return Hsl(hue, light ? 0.66 : 0.60, light ? 0.52 : 0.65);
    }

    /// <summary>
    /// 按当前主题重算点阵画笔；主题没变就直接返回，避免每帧白白重建画笔。
    /// </summary>
    private void SyncPalette()
    {
        var light = ActualThemeVariant == ThemeVariant.Light;
        if (_paletteLight == light) return;
        _paletteLight = light;
        for (var c = 0; c < Cols; c++)
            _columnBrushes[c] = new SolidColorBrush(ColumnColor(c, light));
        InvalidateVisual();
    }

    private void OnThemeVariantChanged(object? sender, EventArgs e) => SyncPalette();

    private static Color Hsl(double h, double s, double l)
    {
        h = (h % 360 + 360) % 360;
        var c = (1 - Math.Abs(2 * l - 1)) * s;
        var x = c * (1 - Math.Abs(h / 60 % 2 - 1));
        var m = l - c / 2;
        double r, g, b;
        if (h < 60) { r = c; g = x; b = 0; }
        else if (h < 120) { r = x; g = c; b = 0; }
        else if (h < 180) { r = 0; g = c; b = x; }
        else if (h < 240) { r = 0; g = x; b = c; }
        else if (h < 300) { r = x; g = 0; b = c; }
        else { r = c; g = 0; b = x; }
        return Color.FromRgb(
            (byte)Math.Round((r + m) * 255),
            (byte)Math.Round((g + m) * 255),
            (byte)Math.Round((b + m) * 255));
    }

    private void OnTick(object? sender, EventArgs e)
    {
        // 隐藏时只留一个空 tick，不重绘：桌面组件折叠后不该还在画点
        if (!IsEffectivelyVisible) return;
        InvalidateVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // 主题可能在挂上来之前就换过（例如桌面卡先建后切主题），挂上时重算一次
        ActualThemeVariantChanged -= OnThemeVariantChanged;
        ActualThemeVariantChanged += OnThemeVariantChanged;
        SyncPalette();
        // 每次挂回来都重新订阅一次（Detach 时已经退订），避免重复或漏挂
        _timer.Tick -= OnTick;
        _timer.Tick += OnTick;
        _clock.Start();
        _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer.Stop();
        // 一起退订：timer 的事件处理器会强引用本控件，断开后旧树才是一整块可回收的孤岛
        _timer.Tick -= OnTick;
        ActualThemeVariantChanged -= OnThemeVariantChanged;
        _clock.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= Inset * 2 || h <= Inset * 2 || !_clock.IsRunning) return;

        var stepX = (w - Inset * 2) / (Cols - 1);
        var stepY = (h - Inset * 2) / (Rows - 1);
        var t = _clock.Elapsed.TotalSeconds;

        for (var r = 0; r < Rows; r++)
        {
            for (var c = 0; c < Cols; c++)
            {
                // 延迟只跟「行 + 列」有关：同一条对角线上的点同时亮，
                // 合起来就是一道斜着走的光波，和原版 CSS 的 (r+c) 排序一致
                var delay = (r + c) / (double)(Rows + Cols - 2) * Spread;
                var phase = (t - delay) / Cycle;
                phase -= Math.Floor(phase);                 // 归一到 0~1，负值也兜住

                var pulse = Math.Sin(Math.PI * phase);      // 0 → 1 → 0，天然圆滑，不用缓动
                var radius = MinRadius + (MaxRadius - MinRadius) * pulse;
                var alpha = MinAlpha + (MaxAlpha - MinAlpha) * pulse;

                var center = new Point(Inset + c * stepX, Inset + r * stepY);
                using (context.PushOpacity(alpha))
                    context.DrawEllipse(_columnBrushes[c], null, center, radius, radius);
            }
        }
    }
}
