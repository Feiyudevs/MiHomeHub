// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace MiHomeHub.Controls;

/// <summary>
/// 按目录分隔符拆段、放不下就整段折到下一行的路径文本。
/// TextBlock 自带折行把整条路径当成一个超长单词（分隔符不是断点），再从中间硬拆成几截；
/// 这里把每段「目录\」当独立小词，折行永远落在分隔符后面，第一行就能顺着排满。
/// </summary>
public sealed class PathText : WrapPanel
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<PathText, string?>(nameof(Text));

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        AvaloniaProperty.Register<PathText, IBrush?>(nameof(Foreground));

    public static readonly StyledProperty<double> FontSizeProperty =
        AvaloniaProperty.Register<PathText, double>(nameof(FontSize), 12d);

    public static readonly StyledProperty<double> LineHeightProperty =
        AvaloniaProperty.Register<PathText, double>(nameof(LineHeight), 16d);

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public double FontSize
    {
        get => GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    public double LineHeight
    {
        get => GetValue(LineHeightProperty);
        set => SetValue(LineHeightProperty, value);
    }

    static PathText()
    {
        TextProperty.Changed.AddClassHandler<PathText>((x, _) => x.Rebuild());
        ForegroundProperty.Changed.AddClassHandler<PathText>((x, _) => x.Rebuild());
        FontSizeProperty.Changed.AddClassHandler<PathText>((x, _) => x.Rebuild());
        LineHeightProperty.Changed.AddClassHandler<PathText>((x, _) => x.Rebuild());
    }

    private void Rebuild()
    {
        Children.Clear();

        var text = Text;
        if (string.IsNullOrEmpty(text))
            return;

        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('\\' or '/'))
                continue;
            AddToken(text[start..(i + 1)]);
            start = i + 1;
        }
        if (start < text.Length)
            AddToken(text[start..]);
    }

    private void AddToken(string token)
    {
        Children.Add(new TextBlock
        {
            Text = token,
            FontSize = FontSize,
            LineHeight = LineHeight,
            Foreground = Foreground,
            IsHitTestVisible = false,
        });
    }
}