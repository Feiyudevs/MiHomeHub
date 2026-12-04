// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace MiHomeHub.Controls;

/// <summary>
/// 一句「标签 + 数值 + 单位」的统计小字，按层级分开上色：
/// 标签压暗、数字提亮半档并加粗、单位回到中间灰。
///
/// 数据卡右侧整行只有一个灰度时，指标名、读数和区间糊成一片，看不出哪个才是要看的数。
/// 这里仍把整句当一行排，只按「 · 」分段、每段按第一个空格拆成标签与数值，
/// 数值里的数字再单独提出来上色；日期这种带斜杠的整段当标签，不会被当成读数。
/// </summary>
public sealed class MetricText : TextBlock
{
    public static readonly StyledProperty<string?> SourceProperty =
        AvaloniaProperty.Register<MetricText, string?>(nameof(Source));

    /// <summary>指标名 / 日期这类被压暗的部分。</summary>
    public static readonly StyledProperty<IBrush?> LabelBrushProperty =
        AvaloniaProperty.Register<MetricText, IBrush?>(nameof(LabelBrush));

    /// <summary>读数本体，给主色或最亮的那档文字色。</summary>
    public static readonly StyledProperty<IBrush?> NumberBrushProperty =
        AvaloniaProperty.Register<MetricText, IBrush?>(nameof(NumberBrush));

    /// <summary>单位、连接符与整句状态词（体感舒适这类没有数字的说明）。</summary>
    public static readonly StyledProperty<IBrush?> UnitBrushProperty =
        AvaloniaProperty.Register<MetricText, IBrush?>(nameof(UnitBrush));

    public string? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public IBrush? LabelBrush
    {
        get => GetValue(LabelBrushProperty);
        set => SetValue(LabelBrushProperty, value);
    }

    public IBrush? NumberBrush
    {
        get => GetValue(NumberBrushProperty);
        set => SetValue(NumberBrushProperty, value);
    }

    public IBrush? UnitBrush
    {
        get => GetValue(UnitBrushProperty);
        set => SetValue(UnitBrushProperty, value);
    }

    private static readonly Regex NumberPattern = new(@"\d+(?:[.,]\d+)?", RegexOptions.Compiled);

    static MetricText()
    {
        SourceProperty.Changed.AddClassHandler<MetricText>((x, _) => x.Rebuild());
        LabelBrushProperty.Changed.AddClassHandler<MetricText>((x, _) => x.Rebuild());
        NumberBrushProperty.Changed.AddClassHandler<MetricText>((x, _) => x.Rebuild());
        UnitBrushProperty.Changed.AddClassHandler<MetricText>((x, _) => x.Rebuild());
        FontSizeProperty.Changed.AddClassHandler<MetricText>((x, _) => x.Rebuild());
    }

    private void Rebuild()
    {
        var inlines = Inlines;
        if (inlines is null)
            return;

        inlines.Clear();

        var text = Source;
        if (string.IsNullOrEmpty(text))
            return;

        var segments = text.Split(" · ");
        var single = segments.Length == 1;
        for (var i = 0; i < segments.Length; i++)
        {
            if (i > 0)
                AddRun(" · ", LabelBrush ?? Foreground);
            AddSegment(segments[i], single);
        }
    }

    private void AddSegment(string segment, bool single)
    {
        var text = segment.Trim();
        if (text.Length == 0)
            return;

        // 「标签 数值」：第一个空格前是指标名，后面带数字的才当数值。
        // 「8.4 L/min」这种第一个词本身就是数字的，不拆标签，整段按数值排。
        var space = text.IndexOf(' ');
        if (space > 0)
        {
            var label = text[..space];
            var rest = text[(space + 1)..].TrimStart();
            if (rest.Length > 0 && HasDigit(rest) && !IsNumber(label))
            {
                AddRun(label, LabelBrush ?? Foreground);
                AddRun(" ", LabelBrush ?? Foreground);
                AddValue(rest);
                return;
            }
        }

        if (!HasDigit(text))
        {
            // 只有一句状态词时它本身就是唯一的信息，不压到最暗
            AddRun(text, (single ? UnitBrush : LabelBrush) ?? Foreground);
            return;
        }

        AddValue(text);
    }

    private void AddValue(string value)
    {
        var last = 0;
        foreach (Match match in NumberPattern.Matches(value))
        {
            if (match.Index > last)
                AddRun(value[last..match.Index], UnitBrush ?? Foreground);
            AddRun(match.Value, NumberBrush ?? Foreground, FontWeight.SemiBold, lift: true);
            last = match.Index + match.Length;
        }

        if (last < value.Length)
            AddRun(value[last..], UnitBrush ?? Foreground);
    }

    private void AddRun(string text, IBrush? brush, FontWeight weight = FontWeight.Normal, bool lift = false)
    {
        if (text.Length == 0)
            return;

        var run = new Run(text)
        {
            Foreground = brush,
            FontWeight = weight,
        };
        if (lift && !double.IsNaN(FontSize))
            run.FontSize = FontSize + 0.5;

        Inlines!.Add(run);
    }

    private static bool HasDigit(string text)
    {
        foreach (var c in text)
            if (char.IsDigit(c))
                return true;
        return false;
    }

    private static bool IsNumber(string text)
    {
        foreach (var c in text)
            if (!char.IsDigit(c) && c != '.' && c != ',')
                return false;
        return text.Length > 0;
    }
}
