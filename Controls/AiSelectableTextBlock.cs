// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace MiHomeHub.Controls;

/// <summary>
/// 聊天里用的可选择文字块：拖到短行右侧空白、气泡底部等文字之外的区域时，
/// 选区始终落在鼠标正下方那一行离鼠标最近的字上（点在行右侧就是行末），
/// 不会因为坐标超出该行宽度而跳回行首。
/// </summary>
public sealed class AiSelectableTextBlock : SelectableTextBlock
{
    // 继承 SelectableTextBlock 的默认主题（选区高亮、IBeam 光标、复制菜单），
    // 否则子类拿不到 SelectionBrush，选区逻辑正常但画不出来。
    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    private int TextLength => Inlines is { Count: > 0 }
        ? Inlines.Text?.Length ?? 0
        : Text?.Length ?? 0;

    /// <summary>把控件内任意位置（含文字外的空白区）映射成最接近的文字字符位置。</summary>
    public int HitTextPosition(Point point)
    {
        var layout = TextLayout;
        var lines = layout.TextLines;
        if (lines.Count == 0) return 0;

        var padding = Padding;
        var x = point.X - padding.Left;
        var y = point.Y - padding.Top;

        var lineIndex = lines.Count - 1;
        var lineTop = 0.0;
        var top = 0.0;
        for (var i = 0; i < lines.Count; i++)
        {
            var height = double.IsFinite(lines[i].Height) ? Math.Max(0, lines[i].Height) : 0;
            if (y < top + height || i == lines.Count - 1)
            {
                lineIndex = i;
                lineTop = top;
                break;
            }
            top += height;
        }

        var line = lines[lineIndex];
        var width = double.IsFinite(line.Width) ? Math.Max(0, line.Width) : 0;
        var height2 = double.IsFinite(line.Height) ? Math.Max(0, line.Height) : 0;

        // 横向钳到该行文字宽度内：点在行右侧空白就是行末，不会落到别的行逻辑里
        var clampedX = Math.Clamp(x, 0, width);
        var clampedY = lineTop + Math.Clamp(y - lineTop, 0, Math.Max(0, height2 - 0.01));
        var hit = layout.HitTestPoint(new Point(clampedX, clampedY));
        return Math.Clamp(hit.TextPosition, 0, Math.Max(0, TextLength));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        var properties = e.GetCurrentPoint(this).Properties;
        if (!properties.IsLeftButtonPressed)
        {
            base.OnPointerPressed(e);
            return;
        }

        var local = e.GetPosition(this);
        if (IsPointOnText(local))
        {
            base.OnPointerPressed(e);
            return;
        }

        // 点在空白处：锚点落在鼠标下方最近的文字上，之后拖拽由 OnPointerMoved 继续延伸
        var pos = HitTextPosition(local);
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            SetCurrentValue(SelectionEndProperty, pos);
        }
        else
        {
            SetCurrentValue(SelectionStartProperty, pos);
            SetCurrentValue(SelectionEndProperty, pos);
        }
        Focus();
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (e.Pointer.Captured != this || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            base.OnPointerMoved(e);
            return;
        }

        if (TextLength <= 0) return;
        var pos = HitTextPosition(e.GetPosition(this));
        SetCurrentValue(SelectionEndProperty, pos);
    }

    private bool IsPointOnText(Point point)
    {
        var layout = TextLayout;
        var lines = layout.TextLines;
        if (lines.Count == 0) return false;

        var padding = Padding;
        var x = point.X - padding.Left;
        var y = point.Y - padding.Top;
        if (x < 0 || y < 0) return false;

        var top = 0.0;
        foreach (var line in lines)
        {
            var height = double.IsFinite(line.Height) ? Math.Max(0, line.Height) : 0;
            if (y >= top && y <= top + height)
            {
                var width = double.IsFinite(line.Width) ? Math.Max(0, line.Width) : 0;
                return width > 0 && x <= width + 0.5;
            }
            top += height;
        }
        return false;
    }
}