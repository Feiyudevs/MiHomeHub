// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;

namespace MiHomeHub.Controls;

/// <summary>
/// 「可折行的名称 + 紧随其后的角标」：名称按可用宽度折行（最多两行），
/// 角标从名称最后一行的行尾接着排；最后一行放不下时另起一行，同样从左往右逐个贴着排。
///
/// 普通 Grid 做不到这件事：文字列写 * 会把整行占满，角标被推到最右边、名字短时中间空一大截；
/// 写成 Auto 又不会折行，长名字会把角标顶出卡片。WrapPanel 也不行：它先量整块名称，
/// 名称一旦折行就占满整行宽，角标只能掉到下一行，第二行行尾那截空白白白浪费。
/// 这里直接从名称的 TextLayout 里读出每一行的实际宽度，角标才能贴着最后一行行尾排下去 ——
/// 名称折成两行、角标仍留在第二行，卡片不用为了一个角标再长高一行。
///
/// 名称宽度会先给角标让位（角标占不到半行时），这样两行名称的末尾一定塞得下角标，
/// 不会出现「名称占满一行、角标被挤成孤零零一行」的样子；角标多到超过半行时才不再让位。
/// </summary>
public sealed class TextBadgeRow : Panel
{
    // 本次测量算出的角标位置，与 Children[1..] 一一对应（隐藏项也占一格）
    private readonly List<Rect> _badgeRects = new();

    // 名称在测量时拿到的宽度：排布时按同一个宽度给它，折行位置才和量出来的一致
    private double _textWidth;

    protected override Size MeasureOverride(Size availableSize)
    {
        _badgeRects.Clear();
        _textWidth = double.PositiveInfinity;
        if (Children.Count == 0)
            return default;

        var available = double.IsFinite(availableSize.Width) ? availableSize.Width : double.PositiveInfinity;
        var text = Children[0];

        double trailing = 0;
        double badgeHeight = 0;
        for (var i = 1; i < Children.Count; i++)
        {
            var badge = Children[i];
            if (!badge.IsVisible)
                continue;
            badge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            trailing += badge.DesiredSize.Width;
            badgeHeight = Math.Max(badgeHeight, badge.DesiredSize.Height);
        }

        // 角标占不到半行时，名称按「扣掉角标」的宽度折行：第二行行尾一定放得下角标。
        // 角标多到超过半行就不再让位，否则名称只剩几个字的宽度、折得更碎。
        var nameWidth = available;
        if (double.IsFinite(available) && trailing > 0 && trailing <= available * 0.5)
            nameWidth = Math.Max(1, available - trailing);
        _textWidth = nameWidth;

        double textHeight = 0;
        double lastLineWidth = 0;
        double lastLineTop = 0;
        double lastLineHeight = 0;

        if (text.IsVisible)
        {
            text.Measure(new Size(nameWidth, double.PositiveInfinity));
            textHeight = text.DesiredSize.Height;
            lastLineWidth = text.DesiredSize.Width;
            lastLineHeight = textHeight;

            // 名称折成几行、最后一行实际多宽，只有 TextBlock 自己的 TextLayout 知道；
            // 拿不到（未挂载 / 空文本）时退回「整块宽度」，角标一律另起一行。
            if (text is TextBlock { TextLayout: { } layout } && layout.TextLines.Count > 0)
            {
                var lines = layout.TextLines;
                lastLineWidth = lines[^1].Width;
                lastLineHeight = lines[^1].Height;
                for (var i = 0; i < lines.Count - 1; i++)
                    lastLineTop += lines[i].Height;
            }
            else
            {
                lastLineWidth = text.DesiredSize.Width;
                lastLineHeight = textHeight;
                lastLineTop = 0;
            }
        }

        // 角标从最后一行行尾接着排；这一行放不下就另起一行（新行同样从左往右挨着排）
        double x = lastLineWidth;
        double y = lastLineTop;
        var lineHeight = Math.Max(lastLineHeight, badgeHeight);
        var bottom = Math.Max(textHeight, y + lineHeight);

        for (var i = 1; i < Children.Count; i++)
        {
            var badge = Children[i];
            if (!badge.IsVisible)
            {
                _badgeRects.Add(default);
                continue;
            }

            var width = badge.DesiredSize.Width;
            if (double.IsFinite(available) && x > 0 && x + width > available + 0.5)
            {
                // 另起一行：角标自带左间距，往左抵消掉，胶囊才和名称左边缘对齐
                y = bottom;
                x = -badge.Margin.Left;
                lineHeight = badgeHeight;
                bottom = y + lineHeight;
            }

            _badgeRects.Add(new Rect(x, y, width, lineHeight));
            x += width;
        }

        var measuredWidth = double.IsFinite(available)
            ? available
            : Math.Max(text.IsVisible ? text.DesiredSize.Width : 0, trailing);
        return new Size(measuredWidth, Math.Max(bottom, textHeight));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count == 0)
            return finalSize;

        var text = Children[0];
        if (text.IsVisible)
        {
            // 用测量时的同一宽度排布（不是 DesiredSize）：TextBlock 若按排布宽度再排一次，
            // 折行位置仍和前面量出来的一致，角标才不会和名称末行错位
            var width = double.IsFinite(_textWidth) ? _textWidth : text.DesiredSize.Width;
            text.Arrange(new Rect(0, 0, width, text.DesiredSize.Height));
        }

        for (var i = 1; i < Children.Count; i++)
        {
            var badge = Children[i];
            if (!badge.IsVisible)
            {
                badge.Arrange(default);
                continue;
            }

            // 角标按自身 VerticalAlignment 在算好的行内垂直居中，行高由这一行里最高的那个决定
            var index = i - 1;
            badge.Arrange(index < _badgeRects.Count ? _badgeRects[index] : default);
        }

        return finalSize;
    }
}
