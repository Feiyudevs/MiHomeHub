// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;

namespace MiHomeHub.Controls;

/// <summary>
/// 首页「数据看板」的大卡 / 小卡混排网格。
///
/// 每一列是一张「大卡宽」，列数按可用宽度自适应：窗口拉宽就多排一列，把下面的卡片提上来，
/// 单格宽度另有上限（<see cref="AdaptiveGridPanel.MaxItemWidth"/>），几张卡时也不会被拉成一块长板。
/// 每行高度统一按大卡定：大卡占满一列；小卡缩成半宽半高，两张叠起来正好是一张大卡的高度，
/// 三张以上先铺满上面一行、换行后从左边接着排。行内按「列宽」为单位紧密排，大小卡可以混在同一行里。
///
/// 小卡在 XAML 里用 <see cref="SmallCardProperty"/> 标记；顺序沿用 <see cref="TrendCardPanel.Order"/>。
/// </summary>
public sealed class TrendBoardPanel : TrendCardPanel
{
    /// <summary>这张卡是小卡：半宽半高，同一格最多四枚（2×2）。</summary>
    public static readonly AttachedProperty<bool> SmallCardProperty =
        AvaloniaProperty.RegisterAttached<TrendBoardPanel, Control, bool>("SmallCard");

    public static bool GetSmallCard(Control element) => element.GetValue(SmallCardProperty);

    public static void SetSmallCard(Control element, bool value) => element.SetValue(SmallCardProperty, value);

    static TrendBoardPanel()
    {
        AffectsMeasure<TrendBoardPanel>(SmallCardProperty);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var items = VisibleChildren();
        if (items.Count == 0) return default;

        var cells = BuildCells(items);
        var layout = BuildLayout(availableSize.Width, cells);
        var cellHeight = MeasureCellHeight(items, cells, layout.SlotWidth);

        foreach (var cell in cells)
        {
            var cellSize = cell.Small
                ? new Size(layout.SlotWidth / 2, cellHeight / 2)
                : new Size(layout.SlotWidth, cellHeight);
            foreach (var index in cell.Items)
                items[index].Measure(cellSize);
        }

        var height = cellHeight * layout.Rows.Count + Spacing * Math.Max(0, layout.Rows.Count - 1);
        var width = double.IsInfinity(availableSize.Width) ? layout.UsedWidth : availableSize.Width;
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var items = VisibleChildren();
        if (items.Count == 0) return finalSize;

        var cells = BuildCells(items);
        var layout = BuildLayout(finalSize.Width, cells);
        var cellHeight = MeasureCellHeight(items, cells, layout.SlotWidth);
        var half = cellHeight / 2;
        var halfWidth = layout.SlotWidth / 2;

        var y = 0d;
        foreach (var row in layout.Rows)
        {
            var x = 0d;
            var c = 0;
            while (c < row.Count)
            {
                var cell = row[c];
                if (!cell.Small)
                {
                    items[cell.Items[0]].Arrange(new Rect(x, y, layout.SlotWidth, cellHeight));
                    x += layout.SlotWidth + Spacing;
                    c++;
                    continue;
                }

                // 同一行连续的几张半高小卡共用一块区域：先把上面一行从左铺满，再落到下面一行
                var startX = x;
                var cards = new List<int>(8);
                while (c < row.Count && row[c].Small)
                {
                    cards.AddRange(row[c].Items);
                    x += row[c].Units * (layout.SlotWidth + Spacing);
                    c++;
                }

                // 两张以内直接上下叠（正好一张大卡高）；更多就先铺满上面一行、换行后从左边接着排。
                // 这一组就是本行最后一段时，能一直铺到行尾，不留半截空位。
                var limitX = c >= row.Count ? layout.RowWidth : x;
                var slots = (int)Math.Floor((limitX - startX) / halfWidth + 1e-6);
                var perLine = cards.Count <= 2 ? 1 : Math.Clamp(slots, 1, cards.Count);
                for (var k = 0; k < cards.Count; k++)
                {
                    var line = k / perLine;
                    var col = k % perLine;
                    items[cards[k]].Arrange(new Rect(
                        startX + col * halfWidth, y + line * half, halfWidth, half));
                }
            }

            y += cellHeight + Spacing;
        }

        return finalSize;
    }

    /// <summary>
    /// 每个格子装什么：大卡一格一张；连续的小卡按最多四枚一格均分（5 枚 → 3+2），
    /// 两张及以内占半列、三到四张占整列。
    /// </summary>
    private static List<Cell> BuildCells(IReadOnlyList<Control> items)
    {
        var cells = new List<Cell>(items.Count);
        var i = 0;
        while (i < items.Count)
        {
            if (!GetSmallCard(items[i]))
            {
                var single = new Cell(false);
                single.Items.Add(i);
                cells.Add(single);
                i++;
                continue;
            }

            var start = i;
            while (i < items.Count && GetSmallCard(items[i])) i++;

            var run = i - start;
            var cellCount = Math.Max(1, (int)Math.Ceiling(run / 4d));
            var perCell = (int)Math.Ceiling(run / (double)cellCount);
            for (var offset = 0; offset < run; offset += perCell)
            {
                var group = new Cell(true);
                for (var k = offset; k < Math.Min(run, offset + perCell); k++)
                    group.Items.Add(start + k);
                cells.Add(group);
            }
        }

        return cells;
    }

    /// <summary>行高按大卡量出来；整块只有小卡时按「两枚叠起来」的高度兜底。</summary>
    private double MeasureCellHeight(IReadOnlyList<Control> items, List<Cell> cells, double slotWidth)
    {
        var height = 0d;
        foreach (var cell in cells)
        {
            if (cell.Small) continue;
            var child = items[cell.Items[0]];
            child.Measure(new Size(slotWidth, double.PositiveInfinity));
            height = Math.Max(height, child.DesiredSize.Height);
        }

        if (height > 0) return height;

        foreach (var cell in cells)
        {
            var child = items[cell.Items[0]];
            child.Measure(new Size(slotWidth / 2, double.PositiveInfinity));
            height = Math.Max(height, child.DesiredSize.Height * 2);
        }

        return height > 0 ? height : 1;
    }

    private LayoutInfo BuildLayout(double availableWidth, List<Cell> cells)
    {
        var spacing = Math.Max(0, Spacing);
        var minWidth = Math.Max(1, MinItemWidth);

        int columns;
        double slotWidth;
        if (double.IsInfinity(availableWidth))
        {
            var units = 0d;
            foreach (var cell in cells) units += cell.Units;
            columns = Math.Max(1, (int)Math.Ceiling(units));
            slotWidth = minWidth;
        }
        else
        {
            columns = Math.Max(1, (int)Math.Floor((availableWidth + spacing) / (minWidth + spacing)));
            if (MaxColumns > 0) columns = Math.Min(columns, MaxColumns);

            slotWidth = (availableWidth - spacing * (columns - 1)) / columns;
            if (MaxItemWidth > 0 && slotWidth > MaxItemWidth) slotWidth = MaxItemWidth;
            slotWidth = Math.Max(1, slotWidth);
        }

        // 行内按列宽为单位紧密排：大卡算 1 列，两张以内的小卡算半列；装不下就换行。
        var rows = new List<List<Cell>>();
        var current = new List<Cell>();
        var used = 0d;
        foreach (var cell in cells)
        {
            if (current.Count > 0 && used + cell.Units > columns + 1e-6)
            {
                rows.Add(current);
                current = new List<Cell>();
                used = 0;
            }

            current.Add(cell);
            used += cell.Units;
        }

        if (current.Count > 0) rows.Add(current);

        var usedWidth = slotWidth * columns + spacing * Math.Max(0, columns - 1);
        return new LayoutInfo(slotWidth, rows, usedWidth);    }

    private sealed class Cell
    {
        public Cell(bool small) => Small = small;

        public bool Small { get; }

        public List<int> Items { get; } = new(4);

        /// <summary>占几列宽：大卡 1 列；两张及以内的小卡 0.5 列，三到四张 1 列。</summary>
        public double Units => !Small ? 1 : Items.Count <= 2 ? 0.5 : 1;
    }

    private readonly record struct LayoutInfo(double SlotWidth, List<List<Cell>> Rows, double UsedWidth)
    {
        /// <summary>一整行铺满时的右边界，小卡可以铺到这里。</summary>
        public double RowWidth => UsedWidth;
    }
}
