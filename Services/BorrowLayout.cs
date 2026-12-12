// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using Avalonia;

namespace MiHomeHub.Services;

/// <summary>一块要借屏落位的分区：Id + 它在家屏上的原矩形（物理像素）+ 落位尺寸（物理像素）。</summary>
internal readonly record struct BorrowItem(string Id, PixelRect Saved, PixelSize Size);

/// <summary>
/// 家屏不在时的借屏落位：把「原本摆在同一块屏上」的几块卡整体搬进还在的那块屏。
/// <para>
/// 以前每块卡各自把坐标夹进借屏工作区 —— 同一列上的十几块卡全被夹到同一条边缘，叠成一堆。
/// 这里按它们原来的相对排布等比映射进工作区（保持上下左右的次序与大致间距），
/// 映射出来压到别的卡或彼此压上，就在整屏里找离它最近的空位。
/// </para>
/// <para>
/// 纯几何：只算临时落点，不碰模型坐标 —— 家屏回来时各窗照原坐标落回去。
/// </para>
/// </summary>
internal static class BorrowLayout
{
    /// <summary>离工作区边缘的留白（DIP）：与「一键智能排序」的起排留白同一档。</summary>
    private const double MarginDip = 24;

    /// <summary>卡与卡之间的最小间距（DIP）：与卡间距同一档。</summary>
    private const double GapDip = 12;

    /// <summary>整屏找空位时的搜索步长（物理像素）。</summary>
    private const int StepPx = 20;

    /// <summary>
    /// 算出每块卡的借屏落点。
    /// <paramref name="items"/> 待借位的卡（家屏不在的那些）；<paramref name="occupied"/> 借屏上已经占着的位置；
    /// <paramref name="workArea"/> / <paramref name="scaling"/> 来自借用的那块屏。
    /// </summary>
    public static Dictionary<string, PixelPoint> Plan(
        IReadOnlyList<BorrowItem> items,
        IReadOnlyList<PixelRect> occupied,
        PixelRect workArea,
        double scaling)
    {
        var spots = new Dictionary<string, PixelPoint>(items.Count, StringComparer.Ordinal);
        if (items.Count == 0) return spots;

        var scale = scaling > 0 ? scaling : 1;
        var margin = (int)Math.Round(MarginDip * scale);
        var gap = (int)Math.Round(GapDip * scale);

        // 原排布的外框：这些卡原本拼成的那一整块，等比映射就靠它
        int left = int.MaxValue, top = int.MaxValue, right = int.MinValue, bottom = int.MinValue;
        foreach (var item in items)
        {
            left = Math.Min(left, item.Saved.X);
            top = Math.Min(top, item.Saved.Y);
            right = Math.Max(right, item.Saved.Right);
            bottom = Math.Max(bottom, item.Saved.Bottom);
        }

        var boxW = Math.Max(1, right - left);
        var boxH = Math.Max(1, bottom - top);

        // 已经占了的地方：借屏上原本就在的卡 + 前面几块刚落下的卡
        var taken = new List<PixelRect>(occupied.Count + items.Count);
        foreach (var rect in occupied) taken.Add(rect);

        // 按原来的阅读顺序（先上后下、同行先左后右）落位，映射结果才和原排布一致
        var ordered = new List<BorrowItem>(items);
        ordered.Sort(static (a, b) =>
        {
            var byY = a.Saved.Y.CompareTo(b.Saved.Y);
            return byY != 0 ? byY : a.Saved.X.CompareTo(b.Saved.X);
        });

        foreach (var item in ordered)
        {
            var w = Math.Max(1, item.Size.Width);
            var h = Math.Max(1, item.Size.Height);

            var freeW = Math.Max(0, workArea.Width - margin * 2 - w);
            var freeH = Math.Max(0, workArea.Height - margin * 2 - h);
            var wantX = workArea.X + margin + Fraction(item.Saved.X - left, boxW - w) * freeW;
            var wantY = workArea.Y + margin + Fraction(item.Saved.Y - top, boxH - h) * freeH;

            var spot = NearestFree(wantX, wantY, w, h, workArea, margin, gap, taken);
            spots[item.Id] = spot;
            taken.Add(new PixelRect(spot.X, spot.Y, w, h));
        }

        return spots;
    }

    /// <summary>在家屏可用空间里的占比，夹进 0~1；卡比外框还大（没有等比余地）时按 0 处理。</summary>
    private static double Fraction(int offset, int free)
        => free <= 0 ? 0 : Math.Clamp((double)offset / free, 0, 1);

    /// <summary>
    /// 离理想落点最近的空位：理想位置本身不压别人就用它（保持原排布的间距，哪怕比标准间距略窄）；
    /// 压上了才整屏找，先按标准间距找，找不到再允许贴边（只要求不重叠）。
    /// </summary>
    private static PixelPoint NearestFree(
        double wantX, double wantY, int w, int h,
        PixelRect area, int margin, int gap, List<PixelRect> taken)
    {
        var minX = area.X + margin;
        var minY = area.Y + margin;
        var maxX = Math.Max(minX, area.Right - margin - w);
        var maxY = Math.Max(minY, area.Bottom - margin - h);

        var x0 = Math.Clamp((int)Math.Round(wantX), minX, maxX);
        var y0 = Math.Clamp((int)Math.Round(wantY), minY, maxY);
        if (Fits(x0, y0, w, h, 0, taken)) return new PixelPoint(x0, y0);

        // 先按标准间距找，不行再贴着别人的边找：映射过来差一两像素就判成「放不下」会把整块排布打散
        if (ScanNearest(w, h, minX, minY, maxX, maxY, gap, taken, wantX, wantY) is { } spaced)
            return spaced;
        if (ScanNearest(w, h, minX, minY, maxX, maxY, 0, taken, wantX, wantY) is { } tight)
            return tight;

        // 整块屏都被占满时退回理想位置（夹在工作区内）：至少还看得见，能自己拖
        return new PixelPoint(x0, y0);
    }

    private static PixelPoint? ScanNearest(
        int w, int h, int minX, int minY, int maxX, int maxY,
        int gap, List<PixelRect> taken, double wantX, double wantY)
    {
        double bestD = double.MaxValue;
        PixelPoint? best = null;

        for (var y = minY; y <= maxY; y += StepPx)
        {
            for (var x = minX; x <= maxX; x += StepPx)
            {
                if (!Fits(x, y, w, h, gap, taken)) continue;

                var d = Math.Abs(x - wantX) + Math.Abs(y - wantY);
                if (d >= bestD) continue;

                bestD = d;
                best = new PixelPoint(x, y);
            }
        }

        return best;
    }

    /// <summary>矩形 (x, y, w, h) 与已占的位置都不相交（四周再留 gap）。</summary>
    private static bool Fits(int x, int y, int w, int h, int gap, List<PixelRect> taken)
    {
        foreach (var rect in taken)
        {
            if (x < rect.Right + gap && rect.X < x + w + gap &&
                y < rect.Bottom + gap && rect.Y < y + h + gap)
                return false;
        }
        return true;
    }
}
