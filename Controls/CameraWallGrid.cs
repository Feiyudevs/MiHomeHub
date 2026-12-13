// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;

namespace MiHomeHub.Controls;

/// <summary>
/// 监控大屏的自适应宫格：按台数挑一种列 × 行，让每一格都保持 16:9 并尽量大，
/// 整片宫格在可用区域里居中。
/// <para>
/// 和 <c>UniformGrid</c> 的区别：UniformGrid 会把格子拉满整块区域，
/// 两路画面时会被拉成竖长条，16:9 的画面上下留一大截黑边；
/// 这里先算「按 16:9 能放多大」，再按这个尺寸摆，格子不变形、空白留在四周。
/// </para>
/// 同一套尺寸同时服务测量与排布，窗口缩放时格子和画面一起等比变大变小。
/// </summary>
public sealed class CameraWallGrid : Panel
{
    private const double TileRatio = 16.0 / 9.0;

    /// <summary>列数接近时优先多列（监控墙铺得开一点，两路默认左右并排）。</summary>
    private const double ColumnPreference = 0.03;

    protected override Size MeasureOverride(Size availableSize)
    {
        var count = Children.Count;
        if (count == 0) return new Size(0, 0);

        var (cellWidth, cellHeight, columns, rows) = Compute(availableSize, count);
        var cell = new Size(cellWidth, cellHeight);
        foreach (var child in Children) child.Measure(cell);
        return new Size(cellWidth * columns, cellHeight * rows);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var count = Children.Count;
        if (count == 0) return finalSize;

        var (cellWidth, cellHeight, columns, rows) = Compute(finalSize, count);
        var gridWidth = cellWidth * columns;
        var gridHeight = cellHeight * rows;
        var originX = Math.Max(0, (finalSize.Width - gridWidth) / 2);
        var originY = Math.Max(0, (finalSize.Height - gridHeight) / 2);

        for (var i = 0; i < count; i++)
        {
            var column = i % columns;
            var row = i / columns;
            Children[i].Arrange(new Rect(
                originX + column * cellWidth,
                originY + row * cellHeight,
                cellWidth,
                cellHeight));
        }

        return finalSize;
    }

    /// <summary>
    /// 枚举 1..N 列的排法，取「单格 16:9 宽度最大」的那一种；
    /// 宽度差在 <see cref="ColumnPreference"/> 以内时优先列数多的，别为了几个像素竖着排。
    /// </summary>
    private static (double Width, double Height, int Columns, int Rows) Compute(Size available, int count)
    {
        var maxWidth = double.IsInfinity(available.Width) || available.Width <= 0 ? 1280 : available.Width;
        var maxHeight = double.IsInfinity(available.Height) || available.Height <= 0 ? 720 : available.Height;

        var bestWidth = 0.0;
        var bestColumns = 1;
        var bestRows = count;

        for (var columns = 1; columns <= count; columns++)
        {
            var rows = (count + columns - 1) / columns;
            var width = Math.Min(maxWidth / columns, maxHeight / rows * TileRatio);
            if (width <= 0) continue;

            if (width > bestWidth * (1 + ColumnPreference) ||
                (width >= bestWidth * (1 - ColumnPreference) && columns > bestColumns))
            {
                bestWidth = width;
                bestColumns = columns;
                bestRows = rows;
            }
        }

        if (bestWidth <= 0) bestWidth = Math.Min(maxWidth, maxHeight * TileRatio);
        return (bestWidth, bestWidth / TileRatio, bestColumns, bestRows);
    }
}
