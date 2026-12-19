// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;

namespace MiHomeHub.Controls;

/// <summary>
/// 卡片标题行：图标 / 标题靠左，动作（下拉、按钮）整体贴右；
/// 宽度不够时先收窄标了 <see cref="ShrinkProperty"/> 的动作（如设备下拉），
/// 还放不下才压缩标题的文字区，标题上的图标、角标不会被右侧控件盖住。
/// </summary>
public sealed class TitleActionRow : Panel
{
    public enum RowRole
    {
        /// <summary>右侧动作：贴右排成一串。</summary>
        Action,

        /// <summary>左侧固定项：图标、色点这类。</summary>
        Leading,

        /// <summary>标题区：占左侧剩余位置，空间不够时截断自己的文字。</summary>
        Title,
    }

    public static readonly AttachedProperty<RowRole> RoleProperty =
        AvaloniaProperty.RegisterAttached<object, Control, RowRole>("Role", RowRole.Action);

    /// <summary>宽度不够时优先收窄这个孩子（只对 Action 角色生效）。</summary>
    public static readonly AttachedProperty<bool> ShrinkProperty =
        AvaloniaProperty.RegisterAttached<object, Control, bool>("Shrink");

    /// <summary>可收窄孩子最少留多宽（含内距与箭头，默认 0）。</summary>
    public static readonly AttachedProperty<double> ShrinkMinWidthProperty =
        AvaloniaProperty.RegisterAttached<object, Control, double>("ShrinkMinWidth");

    public static RowRole GetRole(Control control) => control.GetValue(RoleProperty);
    public static void SetRole(Control control, RowRole value) => control.SetValue(RoleProperty, value);
    public static bool GetShrink(Control control) => control.GetValue(ShrinkProperty);
    public static void SetShrink(Control control, bool value) => control.SetValue(ShrinkProperty, value);
    public static double GetShrinkMinWidth(Control control) => control.GetValue(ShrinkMinWidthProperty);
    public static void SetShrinkMinWidth(Control control, double value) => control.SetValue(ShrinkMinWidthProperty, value);

    private readonly List<Slot> _slots = new();

    private readonly struct Slot
    {
        public Slot(Control child, double x, double width)
        {
            Child = child;
            X = x;
            Width = width;
        }

        public Control Child { get; }
        public double X { get; }
        public double Width { get; }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Layout(availableSize, out var height, out var naturalWidth);
        var width = double.IsFinite(availableSize.Width) ? availableSize.Width : naturalWidth;
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Layout(finalSize, out _, out _);
        foreach (var slot in _slots)
            slot.Child.Arrange(new Rect(slot.X, 0, slot.Width, finalSize.Height));
        return finalSize;
    }

    private void Layout(Size availableSize, out double height, out double naturalWidth)
    {
        _slots.Clear();
        height = 0;
        naturalWidth = 0;

        var leading = new List<Control>();
        Control? title = null;
        var actions = new List<Control>();

        foreach (var child in Children)
        {
            if (!child.IsVisible) continue;
            switch (GetRole(child))
            {
                case RowRole.Leading: leading.Add(child); break;
                case RowRole.Title: title = child; break;
                default: actions.Add(child); break;
            }
        }

        // 先按自然宽度量一遍：右侧动作的宽度（含自身 MaxWidth 限制）和标题的完整宽度都要知道
        var heights = new List<double>();
        var naturalTotal = 0.0;
        void MeasureNatural(Control c)
        {
            c.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            naturalTotal += c.DesiredSize.Width;
            heights.Add(c.DesiredSize.Height);
        }
        foreach (var c in leading) MeasureNatural(c);
        if (title is not null) MeasureNatural(title);
        foreach (var c in actions) MeasureNatural(c);
        naturalWidth = naturalTotal;

        var actionWidths = new double[actions.Count];
        for (var i = 0; i < actions.Count; i++) actionWidths[i] = actions[i].DesiredSize.Width;

        var titleWidth = title?.DesiredSize.Width ?? 0;
        var leadingWidth = 0.0;
        foreach (var c in leading) leadingWidth += c.DesiredSize.Width;

        var widthLimit = availableSize.Width;
        if (double.IsFinite(widthLimit))
        {
            var target = Math.Max(0, widthLimit);
            var total = leadingWidth + titleWidth;
            foreach (var w in actionWidths) total += w;

            var shortage = total - target;
            if (shortage > 0)
            {
                // 1) 先收窄可收缩的动作（设备下拉），收到各自的下限为止
                for (var i = 0; i < actions.Count && shortage > 0; i++)
                {
                    if (!GetShrink(actions[i])) continue;
                    var min = Math.Max(0, GetShrinkMinWidth(actions[i]));
                    var canShrink = Math.Max(0, actionWidths[i] - min);
                    var take = Math.Min(shortage, canShrink);
                    if (take <= 0) continue;
                    actionWidths[i] -= take;
                    shortage -= take;
                }

                // 2) 还放不下才压标题区（里面的文字截断，角标留在原位，不会压到右侧动作上）
                if (shortage > 0 && title is not null)
                {
                    var take = Math.Min(shortage, titleWidth);
                    titleWidth -= take;
                    shortage -= take;
                }
            }

            // 收紧后的宽度重新量（文字按新宽度截断，高度保持一致）
            for (var i = 0; i < actions.Count; i++)
            {
                if (Math.Abs(actionWidths[i] - actions[i].DesiredSize.Width) > 0.01)
                    actions[i].Measure(new Size(actionWidths[i], availableSize.Height));
            }
            if (title is not null && Math.Abs(titleWidth - title.DesiredSize.Width) > 0.01)
                title.Measure(new Size(titleWidth, availableSize.Height));

            height = 0;
            foreach (var c in leading) height = Math.Max(height, c.DesiredSize.Height);
            if (title is not null) height = Math.Max(height, title.DesiredSize.Height);
            foreach (var c in actions) height = Math.Max(height, c.DesiredSize.Height);

            var x = 0.0;
            foreach (var c in leading)
            {
                _slots.Add(new Slot(c, x, c.DesiredSize.Width));
                x += c.DesiredSize.Width;
            }
            if (title is not null)
            {
                _slots.Add(new Slot(title, x, titleWidth));
                x += titleWidth;
            }

            var actionWidth = 0.0;
            foreach (var w in actionWidths) actionWidth += w;
            var ax = target - actionWidth;
            for (var i = 0; i < actions.Count; i++)
            {
                _slots.Add(new Slot(actions[i], ax, actionWidths[i]));
                ax += actionWidths[i];
            }
            return;
        }

        // 无宽度上限：顺排即可
        var lx = 0.0;
        foreach (var c in leading)
        {
            _slots.Add(new Slot(c, lx, c.DesiredSize.Width));
            lx += c.DesiredSize.Width;
        }
        if (title is not null)
        {
            _slots.Add(new Slot(title, lx, titleWidth));
            lx += titleWidth;
        }
        foreach (var c in actions)
        {
            _slots.Add(new Slot(c, lx, c.DesiredSize.Width));
            lx += c.DesiredSize.Width;
        }
        foreach (var h in heights) height = Math.Max(height, h);
    }
}