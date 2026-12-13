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
/// 和大卡同一行时，行高按大卡定：大卡占满一列；小卡缩成半宽半高，两张叠起来正好是一张大卡的高度，
/// 三张以上先铺满上面一行、换行后从左边接着排，按「顶部优先、其次左优先」填满各自的格。
///
/// 一整行只有小卡时行高收到半格：窗口拉宽把大卡挤到上面几行后，小卡不会再独自撑出一整行、
/// 卡下面留出一整块空白，而是一条半高小卡从左往右铺过去。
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

        foreach (var row in layout.Rows)
        {
            foreach (var cell in row.Cells)
            {
                var size = cell.Small
                    ? new Size(layout.SlotWidth / 2, cellHeight / 2)
                    : new Size(layout.SlotWidth, cellHeight);
                foreach (var index in cell.Items)
                    items[index].Measure(size);
            }
        }

        var height = TotalHeight(layout.Rows, cellHeight, Math.Max(0, Spacing));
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
        var spacing = Math.Max(0, Spacing);
        var half = cellHeight / 2;
        var halfWidth = layout.SlotWidth / 2;

        var y = 0d;
        foreach (var row in layout.Rows)
        {
            // 只有小卡的一行：半高行，从左往右铺满整行再换行，行高按实际用到的行数收
            if (!row.HasBig)
            {
                var perLine = Math.Max(1, layout.Columns * 2);
                for (var k = 0; k < row.Cards.Count; k++)
                {
                    var line = k / perLine;
                    var col = k % perLine;
                    items[row.Cards[k]].Arrange(new Rect(
                        col * halfWidth, y + line * half, halfWidth, half));
                }

                y += row.Height(cellHeight) + spacing;
                continue;
            }

            // 和大卡同行：每格按自己的宽度铺，半列上下两枚，先上后下、先左后右
            var x = 0d;
            foreach (var cell in row.Cells)
            {
                if (!cell.Small)
                {
                    items[cell.Items[0]].Arrange(new Rect(x, y, layout.SlotWidth, cellHeight));
                    x += layout.SlotWidth + spacing;
                    continue;
                }

                var perLine = Math.Max(1, cell.CardColumns);
                for (var k = 0; k < cell.Items.Count; k++)
                {
                    var line = k / perLine;
                    var col = k % perLine;
                    items[cell.Items[k]].Arrange(new Rect(
                        x + col * halfWidth, y + line * half, halfWidth, half));
                }

                x += cell.Units * layout.SlotWidth + spacing;
            }

            y += cellHeight + spacing;
        }

        return finalSize;
    }

    /// <summary>
    /// 每个格子装什么：大卡一格一张；连续的小卡按最多四枚一格，先装满上一格再开下一格
    /// （5 枚 → 4+1），空位只留在整块末尾，不会在两块中间各挖一个洞。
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

            for (var offset = start; offset < i; offset += 4)
            {
                var group = new Cell(true);
                for (var k = offset; k < Math.Min(i, offset + 4); k++)
                    group.Items.Add(k);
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
        var rows = new List<Row>();
        var current = new List<Cell>();
        var used = 0d;
        foreach (var cell in cells)
        {
            if (current.Count > 0 && used + cell.Units > columns + 1e-6)
            {
                rows.Add(BuildRow(current, columns));
                current = new List<Cell>();
                used = 0;
            }

            current.Add(cell);
            used += cell.Units;
        }

        if (current.Count > 0) rows.Add(BuildRow(current, columns));

        var usedWidth = slotWidth * columns + spacing * Math.Max(0, columns - 1);
        return new LayoutInfo(slotWidth, columns, rows, usedWidth);
    }

    /// <summary>一行里没有大卡时，把小卡拼成一条半高带：按行宽算每行能放几枚，行数决定这一行收多高。</summary>
    private static Row BuildRow(List<Cell> cells, int columns)
    {
        var row = new Row(cells);
        if (row.HasBig) return row;

        foreach (var cell in cells) row.Cards.AddRange(cell.Items);
        var perLine = Math.Max(1, columns * 2);
        row.Lines = Math.Max(1, (int)Math.Ceiling(row.Cards.Count / (double)perLine));
        return row;
    }

    private static double TotalHeight(List<Row> rows, double cellHeight, double spacing)
    {
        var height = 0d;
        for (var i = 0; i < rows.Count; i++)
        {
            height += rows[i].Height(cellHeight);
            if (i < rows.Count - 1) height += spacing;
        }

        return height;
    }

    private sealed class Cell
    {
        public Cell(bool small) => Small = small;

        public bool Small { get; }

        public List<int> Items { get; } = new(4);

        /// <summary>占几列宽：大卡 1 列；两张及以内的小卡 0.5 列，三到四张 1 列。</summary>
        public double Units => !Small ? 1 : Items.Count <= 2 ? 0.5 : 1;

        /// <summary>这一格里横向能并排几枚小卡：半个列宽一枚，一整列两枚。</summary>
        public int CardColumns => Math.Max(1, (int)Math.Round(Units * 2));
    }

    /// <summary>一行格子，外加「只有小卡」时的半高带排法。</summary>
    private sealed class Row
    {
        public Row(List<Cell> cells) => Cells = cells;

        public List<Cell> Cells { get; }

        /// <summary>这一行里所有小卡的顺序（只在小卡行里用）。</summary>
        public List<int> Cards { get; } = new();

        public bool HasBig
        {
            get
            {
                foreach (var cell in Cells)
                    if (!cell.Small) return true;
                return false;
            }
        }

        /// <summary>只有小卡的一行里，半高带铺了几行。</summary>
        public int Lines { get; set; } = 1;

        public double Height(double cellHeight) => HasBig ? cellHeight : Lines * (cellHeight / 2);
    }

    private sealed record LayoutInfo(double SlotWidth, int Columns, List<Row> Rows, double UsedWidth);
}
