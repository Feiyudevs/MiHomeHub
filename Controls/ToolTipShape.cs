// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace MiHomeHub.Controls;

/// <summary>
/// 全局 ToolTip 策略：
/// 1) 文字颜色不交给主题 / 继承：所有字符串提示在挂上去的那一刻就换成自带深色 Foreground 的
///    TextBlock。气泡挂在独立 Popup 里，正文有时会从宿主窗口继承文字色（深色窗 → 浅色字），
///    落在纯白气泡上就是「整条全白、看不见字」。把颜色直接钉在内容控件上，任何窗口都稳定。
/// 2) 单行收成胶囊（全圆角），换行 / 多行退回小圆角矩形，避免多行气泡被 999 圆角削成两头半圆。
///
/// 用法：App.OnFrameworkInitializationCompleted 里调用一次 <see cref="Install"/>。
/// </summary>
public static class ToolTipShape
{
    /// 单行：全圆，两头半圆。
    public const double PillRadius = 999;

    /// 多行：小圆角矩形。
    public const double RectRadius = 10;

    private static readonly IBrush BubbleFill = new SolidColorBrush(Color.Parse("#FFFFFF"));
    private static readonly IBrush BubbleInk = new SolidColorBrush(Color.Parse("#1A1F2C"));
    private static readonly IBrush BubbleEdge = new SolidColorBrush(Color.Parse("#140F172A"));

    private const double TextMaxWidth = 236;

    private static bool _installed;

    public static void Install()
    {
        if (_installed) return;
        _installed = true;

        // 提示文字一挂上就换成自带深色字的 TextBlock（下面再用到就直接跳过，不会循环）。
        ToolTip.TipProperty.Changed.AddClassHandler<Control>((c, e) =>
        {
            if (e.NewValue is string text && text.Length > 0)
                c.SetValue(ToolTip.TipProperty, BuildContent(text));
        });

        ToolTip.BoundsProperty.Changed.AddClassHandler<ToolTip>((tip, _) => Apply(tip));
        ToolTip.ContentProperty.Changed.AddClassHandler<ToolTip>((tip, _) => Apply(tip));
        ToolTip.FontSizeProperty.Changed.AddClassHandler<ToolTip>((tip, _) => Apply(tip));
    }

    /// <summary>提示内容：固定 11.5px、深色、自动换行，不吃宿主窗口的前景色。</summary>
    private static TextBlock BuildContent(string text) => new()
    {
        Text = text,
        Foreground = BubbleInk,
        TextWrapping = TextWrapping.Wrap,
        MaxWidth = TextMaxWidth
    };

    private static void Apply(ToolTip tip)
    {
        var radius = IsSingleLine(tip) ? PillRadius : RectRadius;
        if (Math.Abs(tip.CornerRadius.TopLeft - radius) >= 0.01)
            tip.CornerRadius = new CornerRadius(radius);

        // 兜底：气泡本身的底色 / 边框也钉成固定浅色，不依赖资源在 Popup 里能否解析到。
        if (!ReferenceEquals(tip.Background, BubbleFill)) tip.Background = BubbleFill;
        if (!ReferenceEquals(tip.BorderBrush, BubbleEdge)) tip.BorderBrush = BubbleEdge;
    }

    private static bool IsSingleLine(ToolTip tip)
    {
        var text = tip.Content switch
        {
            string s => s,
            TextBlock tb => tb.Text,
            _ => null
        };
        if (string.IsNullOrEmpty(text)) return false;
        if (text.Contains('\n') || text.Contains('\r')) return false;

        var typeface = new Typeface(tip.FontFamily, tip.FontStyle, tip.FontWeight);
        var layout = new FormattedText(text, System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, typeface, tip.FontSize, Brushes.Black);
        return layout.Width <= TextMaxWidth + 0.5;
    }
}
