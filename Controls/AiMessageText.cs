// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace MiHomeHub.Controls;

/// <summary>
/// AI 回复正文排版：整条回复放进同一个可选择文本块，用行内格式保留加粗、标题、列表圆点与段落空行。
/// 以前按段落 / 列表项拆成多个 SelectableTextBlock，拖拽选择只能停在单个块里；合成一个控件后
/// 可以跨段跨列表连续拖选，流式输出时也只更新同一个文本块，不会打断正在拖拽的选择。
/// </summary>
public sealed class AiMessageText : StackPanel
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<AiMessageText, string?>(nameof(Text));

    /// <summary>正文字号；行距按它的 1.65 倍算。</summary>
    public static readonly StyledProperty<double> BodyFontSizeProperty =
        AvaloniaProperty.Register<AiMessageText, double>(nameof(BodyFontSize), 13.5);

    /// <summary>文字色资源键：默认跟随主题正文色，用户紫底气泡传气泡专用色。</summary>
    public static readonly StyledProperty<string> ForegroundResourceKeyProperty =
        AvaloniaProperty.Register<AiMessageText, string>(nameof(ForegroundResourceKey), "TextBrush");

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public double BodyFontSize
    {
        get => GetValue(BodyFontSizeProperty);
        set => SetValue(BodyFontSizeProperty, value);
    }

    public string ForegroundResourceKey
    {
        get => GetValue(ForegroundResourceKeyProperty);
        set => SetValue(ForegroundResourceKeyProperty, value);
    }

    private static readonly Regex BulletPattern = new(@"^(\s*)[-•*·]\s*(.+)$", RegexOptions.Compiled);
    private static readonly Regex NumberPattern = new(@"^(\s*)(\d{1,2})[.、)）]\s*(.+)$", RegexOptions.Compiled);
    private static readonly Regex HeadingPattern = new(@"^#{1,6}\s+(.+)$", RegexOptions.Compiled);

    static AiMessageText()
    {
        TextProperty.Changed.AddClassHandler<AiMessageText>((x, _) => x.Rebuild());
        BodyFontSizeProperty.Changed.AddClassHandler<AiMessageText>((x, _) => x.Rebuild());
        ForegroundResourceKeyProperty.Changed.AddClassHandler<AiMessageText>((x, _) => x.Rebuild());
    }

    private readonly AiSelectableTextBlock _block;
    private double _bodySize = 13.5;
    private double _lineHeight = Math.Round(13.5 * 1.65, 1);
    private string _foregroundKey = "";

    public AiMessageText()
    {
        _block = new AiSelectableTextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = _bodySize,
            LineHeight = _lineHeight,
            FontWeight = FontWeight.Normal,
        };
        Children.Add(_block);
    }

    private void Rebuild()
    {
        var bodySize = double.IsFinite(BodyFontSize) && BodyFontSize > 0 ? BodyFontSize : 13.5;
        var lineHeight = Math.Round(bodySize * 1.65, 1);
        var foregroundKey = ForegroundResourceKey ?? "";

        if (_bodySize != bodySize)
        {
            _bodySize = bodySize;
            _block.FontSize = bodySize;
        }
        if (_lineHeight != lineHeight)
        {
            _lineHeight = lineHeight;
            _block.LineHeight = lineHeight;
        }
        if (_foregroundKey != foregroundKey)
        {
            _foregroundKey = foregroundKey;
            _block.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable(ForegroundResourceKey));
        }

        var raw = Text ?? "";
        var inlines = _block.Inlines;
        if (inlines is null)
        {
            _block.Text = StripMarkup(raw);
            return;
        }

        inlines.Clear();
        if (raw.Length == 0) return;

        var lines = raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var started = false;
        var afterBlank = false;

        foreach (var source in lines)
        {
            var line = source.TrimEnd();
            if (line.Trim().Length == 0)
            {
                if (started) afterBlank = true;
                continue;
            }

            // 段落 / 列表之间保留空行；连续多个空行只留一个
            if (started)
            {
                inlines.Add(new LineBreak());
                if (afterBlank) inlines.Add(new LineBreak());
            }

            if (TryHeading(line, out var heading))
            {
                AppendStyledText(inlines, heading, FontWeight.SemiBold, _bodySize + 1.2);
            }
            else if (TryListItem(line, out var marker, out var content, out var level))
            {
                // 用全角空格做层级缩进（约等于正文一个字的宽度），仍然和正文在同一个可选择文本里
                if (level > 0)
                {
                    var indent = new Run(new string('\u3000', level));
                    inlines.Add(indent);
                }
                var mark = new Run(marker + " ");
                mark.Bind(TextElement.ForegroundProperty, this.GetResourceObservable("Text2Brush"));
                inlines.Add(mark);
                AppendStyledText(inlines, content, FontWeight.Normal, _bodySize);
            }
            else
            {
                AppendStyledText(inlines, line.Trim(), FontWeight.Normal, _bodySize);
            }

            started = true;
            afterBlank = false;
        }
    }

    private static bool TryHeading(string line, out string content)
    {
        var match = HeadingPattern.Match(line);
        if (match.Success)
        {
            content = match.Groups[1].Value.Trim();
            return content.Length > 0;
        }
        content = "";
        return false;
    }

    /// <summary>短横线 / 圆点列表；中文顿号与数字编号也能认成列表项。</summary>
    private static bool TryListItem(string line, out string marker, out string content, out int level)
    {
        var match = BulletPattern.Match(line);
        if (match.Success)
        {
            level = Math.Min(3, match.Groups[1].Value.Length / 2);
            marker = level == 0 ? "•" : "◦";
            content = match.Groups[2].Value.Trim();
            return content.Length > 0;
        }

        match = NumberPattern.Match(line);
        if (match.Success)
        {
            level = Math.Min(3, match.Groups[1].Value.Length / 2);
            marker = $"{match.Groups[2].Value}.";
            content = match.Groups[3].Value.Trim();
            return content.Length > 0;
        }

        marker = "";
        content = "";
        level = 0;
        return false;
    }

    /// <summary>把一行里的 **加粗** 拆成半粗 Run，反引号直接去掉，其余按普通文字排。</summary>
    private void AppendStyledText(InlineCollection inlines, string text, FontWeight baseWeight, double fontSize)
    {
        var bold = false;
        var buffer = new StringBuilder();

        void Flush()
        {
            if (buffer.Length == 0) return;
            var run = new Run(buffer.ToString())
            {
                FontWeight = bold ? FontWeight.SemiBold : baseWeight,
            };
            if (Math.Abs(fontSize - _bodySize) > 0.01) run.FontSize = fontSize;
            inlines.Add(run);
            buffer.Clear();
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '*' && i + 1 < text.Length && text[i + 1] == '*')
            {
                Flush();
                bold = !bold;
                i++;
                continue;
            }
            if (c == '`') continue;
            buffer.Append(c);
        }
        Flush();

        // 空行或只有标记的一行也要留一个占位，避免后续空行分隔逻辑把这一行吞掉
        if (inlines.Count == 0) inlines.Add(new Run(" "));
    }

    private static string StripMarkup(string text) =>
        text.Replace("**", "", StringComparison.Ordinal).Replace("`", "", StringComparison.Ordinal);
}