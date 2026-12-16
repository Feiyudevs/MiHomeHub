// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using MiHomeHub.Services.Windows;
using MiHomeHub.Views;

namespace MiHomeHub.Services;

/// <summary>组件矩形（屏幕坐标：Windows 是物理像素，macOS 是逻辑点，与 <see cref="Window.Position"/> 同系）。</summary>
internal readonly record struct AlignRectPx(double X, double Y, double W, double H)
{
    public double Right => X + W;
    public double Bottom => Y + H;
    public double CX => X + W * 0.5;
    public double CY => Y + H * 0.5;
}

/// <summary>缩放会话里哪几条边跟着手走（只有这些边参与吸附与辅助线）。</summary>
[Flags]
internal enum AlignEdges
{
    None = 0,
    Left = 1,
    Top = 2,
    Right = 4,
    Bottom = 8,
}

/// <summary>
/// 组件对齐辅助线段。垂直线：<see cref="At"/>=X，Start/End 为 Y 范围；
/// 水平线：<see cref="At"/>=Y，Start/End 为 X 范围。
/// </summary>
internal sealed class AlignGuideLine
{
    public double At { get; init; }
    public double Start { get; set; }
    public double End { get; set; }

    public double Min => Math.Min(Start, End);
    public double Max => Math.Max(Start, End);
}

/// <summary>间距标记：沿某一轴的缺口距离，带垂直于该轴的测量位置。</summary>
internal sealed class SpacingGuide
{
    /// <summary>true=水平间距（沿 X 量）；false=垂直间距（沿 Y 量）。</summary>
    public bool Horizontal { get; init; }

    /// <summary>缺口起点（水平时为 X，垂直时为 Y）。</summary>
    public double Start { get; set; }

    /// <summary>缺口终点。</summary>
    public double End { get; set; }

    /// <summary>测量线所在的横向位置（水平间距为 Y，垂直间距为 X）。</summary>
    public double Cross { get; set; }

    /// <summary>测量线另一端（跨度），与 Cross 构成括号高度/宽度。</summary>
    public double CrossEnd { get; set; }

    /// <summary>true=对标参考（其它组件之间已有的同值间距，证明对齐来源）。</summary>
    public bool IsReference { get; init; }

    public double Length => Math.Abs(End - Start);
}

/// <summary>一帧组件对齐结果：吸附后的矩形 + 需要画的辅助线 + 间距标注。</summary>
internal sealed class AlignGuideState
{
    public double X { get; set; }
    public double Y { get; set; }
    public double W { get; set; }
    public double H { get; set; }

    /// <summary>true = 本帧没做吸附（Alt 临时关闭）。</summary>
    public bool SnapOff { get; set; }

    public List<AlignGuideLine> VerticalLines { get; } = [];
    public List<AlignGuideLine> HorizontalLines { get; } = [];
    public List<SpacingGuide> Spacings { get; } = [];

    public bool HasVisual =>
        VerticalLines.Count > 0 || HorizontalLines.Count > 0 || Spacings.Count > 0;
}

/// <summary>
/// 桌面组件（分区 / 数据卡）拖动与缩放对齐：**只看其它组件**。
/// ① 边缘对齐（左 / 右、上 / 下，不比中心线），两卡片之间画淡蓝虚线；
/// ② 间距吸附：与邻近组件的空隙吸附到 5 的整数倍或其它组件之间已有的同值间距；
/// ③ 等距吸附：夹在左右（上下）两个组件之间时，吸附到两侧间距相等；
/// ④ 邻近间距标注：显示当前空隙数值（DIP），与已有间距同值时额外用暖色标出参考间距。
/// </summary>
internal static class DesktopAlignGuideService
{
    /// <summary>吸附阈值（DIP）。</summary>
    public const double SnapThresholdDip = 6.0;

    /// <summary>线两端各往卡片里探的长度（DIP）：压住两条边才读得出「对齐」。</summary>
    public const double LineBiteDip = 18.0;

    /// <summary>就近半径（DIP）：只给这一段距离内的组件画辅助线。吸附不受此限制。</summary>
    public const double MaxPairDistanceDip = 240.0;

    /// <summary>单段线最长（DIP）：大面积重叠时线也不跟着卡片变长。</summary>
    public const double MaxLineLengthDip = 110.0;

    /// <summary>短于这个长度就不画了。</summary>
    private const double MinLineLength = 5.0;

    /// <summary>等距差阈值（DIP）。</summary>
    private const double EqualSpacingThresholdDip = 10.0;

    /// <summary>等距允许的最大平移量（DIP）。</summary>
    private const double EqualSpacingMaxShiftDip = 30.0;

    /// <summary>间距标注最大距离（DIP）：更远就不画了。</summary>
    private const double MaxSpacingShowDip = 120.0;

    /// <summary>两边有重叠才算是「邻居」（DIP）。</summary>
    private const double MinOverlapDip = 12.0;

    /// <summary>间距显示容差（DIP）：必须足够紧，避免 109 被当成 110。</summary>
    private const double GapEpsilonDip = 0.5;

    /// <summary>间距吸附步长（DIP）：空隙吸附到 5 的整数倍。</summary>
    private const double GapStepDip = 5.0;

    /// <summary>移动模式：吸附位置并给出辅助线与间距标注。</summary>
    public static AlignGuideState ComputeMove(
        AlignRectPx self, List<AlignRectPx> others, double scale, bool snapEnabled)
    {
        var state = new AlignGuideState { X = self.X, Y = self.Y, W = self.W, H = self.H };
        if (!snapEnabled)
        {
            state.SnapOff = true;
            return state;
        }
        if (others.Count == 0) return state;

        double thresholdPx = SnapThresholdDip * scale;
        double minOverlapPx = MinOverlapDip * scale;
        double maxShowPx = MaxSpacingShowDip * scale;

        // —— 边缘对齐 ——
        bool edgeSnapX = TrySnapAxis(self, others, thresholdPx, horizontalAxis: true,
            out double dx, out var vTarget, out bool vFlip);
        if (!edgeSnapX) vTarget = null;
        else state.X = self.X + dx;

        bool edgeSnapY = TrySnapAxis(self, others, thresholdPx, horizontalAxis: false,
            out double dy, out var hTarget, out bool hFlip);
        if (!edgeSnapY) hTarget = null;
        else state.Y = self.Y + dy;

        // —— 间距 / 等距吸附（该轴没有边缘对齐时介入） ——
        var existingGapsX = CollectExistingGapValues(others, horizontal: true, minOverlapPx, maxShowPx);
        var existingGapsY = CollectExistingGapValues(others, horizontal: false, minOverlapPx, maxShowPx);

        if (!edgeSnapX)
        {
            var provisional = new AlignRectPx(state.X, state.Y, self.W, self.H);
            if (TryGapOrEqualSnap(provisional, others, horizontal: true, scale, thresholdPx,
                    minOverlapPx, maxShowPx, existingGapsX) is { } shiftX)
                state.X += shiftX;
        }

        if (!edgeSnapY)
        {
            var provisional = new AlignRectPx(state.X, state.Y, self.W, self.H);
            if (TryGapOrEqualSnap(provisional, others, horizontal: false, scale, thresholdPx,
                    minOverlapPx, maxShowPx, existingGapsY) is { } shiftY)
                state.Y += shiftY;
        }

        var moved = new AlignRectPx(state.X, state.Y, self.W, self.H);

        // —— 边缘对齐辅助线 ——
        double maxPairPx = MaxPairDistanceDip * scale;
        double extendPx = LineBiteDip * scale;
        double maxLinePx = MaxLineLengthDip * scale;

        if (vTarget is { } vt && PairGap(moved, vt) <= maxPairPx)
        {
            double at = vFlip ? moved.X : moved.Right;
            if (MakeLine(at, moved, vt, vertical: true, extendPx, maxLinePx) is { } line)
                state.VerticalLines.Add(line);
        }

        if (hTarget is { } ht && PairGap(moved, ht) <= maxPairPx)
        {
            double at = hFlip ? moved.Y : moved.Bottom;
            if (MakeLine(at, moved, ht, vertical: false, extendPx, maxLinePx) is { } line)
                state.HorizontalLines.Add(line);
        }

        CollectNearbySpacing(moved, others, state, thresholdPx, minOverlapPx, maxShowPx, scale, existingGapsX, existingGapsY);
        Dedupe(state);
        return state;
    }

    /// <summary>
    /// 缩放模式：只吸附跟着手走的那几条边，贴到其它组件最近的同向边；
    /// 未对齐到边时，空隙吸附到 5 的整数倍或已有间距。
    /// 位置与宽高一起返回（拖左边 / 上边时窗口原点随之变化）。
    /// </summary>
    public static AlignGuideState ComputeResize(
        AlignRectPx self, List<AlignRectPx> others, AlignEdges edges, double scale, bool snapEnabled)
    {
        var state = new AlignGuideState { X = self.X, Y = self.Y, W = self.W, H = self.H };
        if (!snapEnabled)
        {
            state.SnapOff = true;
            return state;
        }
        if (others.Count == 0 || edges == AlignEdges.None) return state;

        double thresholdPx = SnapThresholdDip * scale;
        double minOverlapPx = MinOverlapDip * scale;
        double maxShowPx = MaxSpacingShowDip * scale;
        var existingGapsX = CollectExistingGapValues(others, horizontal: true, minOverlapPx, maxShowPx);
        var existingGapsY = CollectExistingGapValues(others, horizontal: false, minOverlapPx, maxShowPx);

        double x = self.X, y = self.Y, w = self.W, h = self.H;

        AlignRectPx? leftTarget = null, rightTarget = null, topTarget = null, bottomTarget = null;
        double leftDx = 0, rightDx = 0, topDy = 0, bottomDy = 0;
        bool leftApplied = false, rightApplied = false, topApplied = false, bottomApplied = false;

        if ((edges & AlignEdges.Left) != 0
            && TrySnapEdge(self.X, self, others, vertical: true, thresholdPx, out leftDx) is { } lt)
            leftTarget = lt;
        if ((edges & AlignEdges.Right) != 0
            && TrySnapEdge(self.Right, self, others, vertical: true, thresholdPx, out rightDx) is { } rt)
            rightTarget = rt;
        if ((edges & AlignEdges.Top) != 0
            && TrySnapEdge(self.Y, self, others, vertical: false, thresholdPx, out topDy) is { } tt)
            topTarget = tt;
        if ((edges & AlignEdges.Bottom) != 0
            && TrySnapEdge(self.Bottom, self, others, vertical: false, thresholdPx, out bottomDy) is { } bt)
            bottomTarget = bt;

        if (leftTarget is not null && w - leftDx >= 1)
        {
            x += leftDx;
            w -= leftDx;
            leftApplied = true;
        }
        if (rightTarget is not null && w + rightDx >= 1)
        {
            w += rightDx;
            rightApplied = true;
        }
        if (topTarget is not null && h - topDy >= 1)
        {
            y += topDy;
            h -= topDy;
            topApplied = true;
        }
        if (bottomTarget is not null && h + bottomDy >= 1)
        {
            h += bottomDy;
            bottomApplied = true;
        }

        // —— 间距吸附（该侧没有对齐到边时，把空隙吸到 5 的整数倍 / 已有间距） ——
        var provisional = new AlignRectPx(x, y, w, h);

        if ((edges & AlignEdges.Left) != 0 && !leftApplied)
        {
            if (TryGapSnapEdge(provisional, others, AlignEdges.Left, horizontal: true, scale,
                    thresholdPx, minOverlapPx, maxShowPx, existingGapsX) is { } gx && w - gx >= 1)
            {
                x += gx;
                w -= gx;
            }
        }
        else if ((edges & AlignEdges.Right) != 0 && !rightApplied)
        {
            if (TryGapSnapEdge(provisional, others, AlignEdges.Right, horizontal: true, scale,
                    thresholdPx, minOverlapPx, maxShowPx, existingGapsX) is { } gx && w + gx >= 1)
                w += gx;
        }

        provisional = new AlignRectPx(x, y, w, h);

        if ((edges & AlignEdges.Top) != 0 && !topApplied)
        {
            if (TryGapSnapEdge(provisional, others, AlignEdges.Top, horizontal: false, scale,
                    thresholdPx, minOverlapPx, maxShowPx, existingGapsY) is { } gy && h - gy >= 1)
            {
                y += gy;
                h -= gy;
            }
        }
        else if ((edges & AlignEdges.Bottom) != 0 && !bottomApplied)
        {
            if (TryGapSnapEdge(provisional, others, AlignEdges.Bottom, horizontal: false, scale,
                    thresholdPx, minOverlapPx, maxShowPx, existingGapsY) is { } gy && h + gy >= 1)
                h += gy;
        }

        state.X = x;
        state.Y = y;
        state.W = w;
        state.H = h;
        var moved = new AlignRectPx(x, y, w, h);

        double maxPairPx = MaxPairDistanceDip * scale;
        double extendPx = LineBiteDip * scale;
        double maxLinePx = MaxLineLengthDip * scale;

        if (leftApplied && leftTarget is { } lt2 && PairGap(moved, lt2) <= maxPairPx
            && MakeLine(moved.X, moved, lt2, vertical: true, extendPx, maxLinePx) is { } l1)
            state.VerticalLines.Add(l1);

        if (rightApplied && rightTarget is { } rt2 && PairGap(moved, rt2) <= maxPairPx
            && MakeLine(moved.Right, moved, rt2, vertical: true, extendPx, maxLinePx) is { } l2)
            state.VerticalLines.Add(l2);

        if (topApplied && topTarget is { } tt2 && PairGap(moved, tt2) <= maxPairPx
            && MakeLine(moved.Y, moved, tt2, vertical: false, extendPx, maxLinePx) is { } l3)
            state.HorizontalLines.Add(l3);

        if (bottomApplied && bottomTarget is { } bt2 && PairGap(moved, bt2) <= maxPairPx
            && MakeLine(moved.Bottom, moved, bt2, vertical: false, extendPx, maxLinePx) is { } l4)
            state.HorizontalLines.Add(l4);

        CollectNearbySpacing(moved, others, state, thresholdPx, minOverlapPx, maxShowPx, scale, existingGapsX, existingGapsY);
        Dedupe(state);
        return state;
    }

    #region 边缘对齐

    /// <summary>单条边吸附：自身这条边 × 其它组件同轴的两条边，取最近的一个（距离 ≤ 阈值）。</summary>
    private static AlignRectPx? TrySnapEdge(
        double selfEdge, AlignRectPx self, List<AlignRectPx> others, bool vertical, double thresholdPx,
        out double delta)
    {
        delta = 0;
        AlignRectPx? best = null;
        double bestScore = double.MaxValue;

        foreach (var o in others)
        {
            double lo = vertical ? o.X : o.Y;
            double hi = vertical ? o.Right : o.Bottom;

            for (int i = 0; i < 2; i++)
            {
                double d = (i == 0 ? lo : hi) - selfEdge;
                double ad = Math.Abs(d);
                if (ad > thresholdPx) continue;

                // 同距离时优先另一轴更近的组件
                double tie = vertical
                    ? Math.Abs((self.Y + self.H * 0.5) - (o.Y + o.H * 0.5))
                    : Math.Abs((self.X + self.W * 0.5) - (o.X + o.W * 0.5));
                double score = ad * 10000.0 + tie;
                if (score >= bestScore) continue;

                bestScore = score;
                delta = d;
                best = o;
            }
        }

        return best;
    }

    /// <summary>两个组件之间的空隙距离（相交时为 0）：就近判据用。</summary>
    private static double PairGap(AlignRectPx a, AlignRectPx b)
    {
        double gx = Math.Max(0, Math.Max(a.X, b.X) - Math.Min(a.Right, b.Right));
        double gy = Math.Max(0, Math.Max(a.Y, b.Y) - Math.Min(a.Bottom, b.Bottom));
        return Math.Sqrt(gx * gx + gy * gy);
    }

    /// <summary>
    /// 单轴吸附：自身两条边 × 其它组件两条边，取最近的一对，只返回那一个目标。
    /// <paramref name="flip"/> = 命中的是自身的「近端边」（左 / 上），否则是远端边（右 / 下）。
    /// </summary>
    private static bool TrySnapAxis(
        AlignRectPx self, List<AlignRectPx> others, double thresholdPx,
        bool horizontalAxis, out double delta, out AlignRectPx? target, out bool flip)
    {
        delta = 0;
        target = null;
        flip = false;

        double bestScore = double.MaxValue;

        foreach (var o in others)
        {
            Span<(double selfEdge, double otherEdge, bool isNear)> pairs = horizontalAxis
                ?
                [
                    (self.X, o.X, true),
                    (self.X, o.Right, true),
                    (self.Right, o.Right, false),
                    (self.Right, o.X, false),
                ]
                :
                [
                    (self.Y, o.Y, true),
                    (self.Y, o.Bottom, true),
                    (self.Bottom, o.Bottom, false),
                    (self.Bottom, o.Y, false),
                ];

            foreach (var (se, oe, isNear) in pairs)
            {
                double d = oe - se;
                double ad = Math.Abs(d);
                if (ad > thresholdPx) continue;

                double tie = horizontalAxis
                    ? Math.Abs((self.Y + self.H * 0.5) - (o.Y + o.H * 0.5))
                    : Math.Abs((self.X + self.W * 0.5) - (o.X + o.W * 0.5));
                double score = ad * 10000.0 + tie;
                if (score >= bestScore) continue;

                bestScore = score;
                delta = d;
                target = o;
                flip = isNear;
            }
        }

        return target is not null;
    }

    /// <summary>
    /// 画「两个组件之间」的那一段：沿轴向先取重叠带，没有重叠就取两者之间那道缝；
    /// 再两头各往卡片里探 <paramref name="extendPx"/>（夹在两卡片自身的跨度内），
    /// 整段仍夹到 <paramref name="maxLinePx"/> 内并居中截取。
    /// </summary>
    private static AlignGuideLine? MakeLine(
        double at, AlignRectPx self, AlignRectPx other, bool vertical, double extendPx, double maxLinePx)
    {
        double aLo, aHi, bLo, bHi;
        if (vertical)
        {
            aLo = self.Y; aHi = self.Bottom;
            bLo = other.Y; bHi = other.Bottom;
        }
        else
        {
            aLo = self.X; aHi = self.Right;
            bLo = other.X; bHi = other.Right;
        }

        double lo, hi;
        double overlapLo = Math.Max(aLo, bLo);
        double overlapHi = Math.Min(aHi, bHi);
        if (overlapHi > overlapLo)
        {
            lo = overlapLo;
            hi = overlapHi;
        }
        else if (aHi <= bLo)
        {
            lo = aHi;
            hi = bLo;
        }
        else
        {
            lo = bHi;
            hi = aLo;
        }

        double unionLo = Math.Min(aLo, bLo);
        double unionHi = Math.Max(aHi, bHi);
        lo = Math.Max(lo - extendPx, unionLo);
        hi = Math.Min(hi + extendPx, unionHi);

        if (hi - lo < MinLineLength) return null;

        double span = hi - lo;
        if (span > maxLinePx)
        {
            double mid = (lo + hi) * 0.5;
            lo = mid - maxLinePx * 0.5;
            hi = mid + maxLinePx * 0.5;
        }

        return new AlignGuideLine { At = Math.Round(at, 1), Start = lo, End = hi };
    }

    #endregion

    #region 间距吸附 / 等距吸附

    /// <summary>收集其它组件两两之间的具体间距数值（供吸附目标与对标参考用）。</summary>
    private static List<double> CollectExistingGapValues(
        List<AlignRectPx> rects, bool horizontal, double minOverlapPx, double maxShowPx)
    {
        var list = new List<double>();
        for (int i = 0; i < rects.Count; i++)
        {
            for (int j = i + 1; j < rects.Count; j++)
            {
                var a = rects[i];
                var b = rects[j];
                if (horizontal)
                {
                    if (!YOverlap(a, b, minOverlapPx)) continue;
                    double gap = 0;
                    if (a.Right <= b.X) gap = b.X - a.Right;
                    else if (b.Right <= a.X) gap = a.X - b.Right;
                    else continue;
                    if (gap > GapEpsilonDip * 0 && gap <= maxShowPx) list.Add(gap);
                }
                else
                {
                    if (!XOverlap(a, b, minOverlapPx)) continue;
                    double gap = 0;
                    if (a.Bottom <= b.Y) gap = b.Y - a.Bottom;
                    else if (b.Bottom <= a.Y) gap = a.Y - b.Bottom;
                    else continue;
                    if (gap > 0 && gap <= maxShowPx) list.Add(gap);
                }
            }
        }
        return list;
    }

    /// <summary>
    /// 移动时单轴间距吸附：
    /// ① 与左 / 右（上 / 下）邻居的空隙吸到 5 的整数倍或已有间距；
    /// ② 夹在两个邻居之间时吸到两侧等距。
    /// 取移动量最小的候选。
    /// </summary>
    private static double? TryGapOrEqualSnap(
        AlignRectPx self, List<AlignRectPx> others, bool horizontal, double scale,
        double thresholdPx, double minOverlapPx, double maxShowPx, List<double> existingGaps)
    {
        double? bestShift = null;
        void Consider(double shift, double limit)
        {
            if (Math.Abs(shift) > limit) return;
            if (bestShift is null || Math.Abs(shift) < Math.Abs(bestShift.Value)) bestShift = shift;
        }

        if (horizontal)
        {
            var left = FindLeftNeighbor(self, others, thresholdPx, minOverlapPx);
            var right = FindRightNeighbor(self, others, thresholdPx, minOverlapPx);

            if (left is { } l)
            {
                double gap = self.X - l.Right;
                if (gap >= 0 && TryNearestGapTarget(gap, existingGaps, scale, thresholdPx) is { } t)
                    Consider(t - gap, thresholdPx);
            }
            if (right is { } r)
            {
                double gap = r.X - self.Right;
                if (gap >= 0 && TryNearestGapTarget(gap, existingGaps, scale, thresholdPx) is { } t)
                    Consider(t - gap, thresholdPx);
            }

            // 等距：左右两侧间距相近时吸到平均
            if (left is { } lv && right is { } rv)
            {
                double gapL = self.X - lv.Right;
                double gapR = rv.X - self.Right;
                if (gapL >= 0 && gapR >= 0
                    && Math.Abs(gapL - gapR) <= EqualSpacingThresholdDip * 3 * scale)
                {
                    double target = (gapL + gapR) * 0.5;
                    // 等距后的间距要能标出来（5 的整数倍），否则吸过去也没有可见反馈
                    if (IsStepAligned(target, scale))
                    {
                        double newX = lv.Right + target;
                        double shift = newX - self.X;
                        Consider(shift, EqualSpacingMaxShiftDip * scale);
                    }
                }
            }
        }
        else
        {
            var top = FindTopNeighbor(self, others, thresholdPx, minOverlapPx);
            var bottom = FindBottomNeighbor(self, others, thresholdPx, minOverlapPx);

            if (top is { } t)
            {
                double gap = self.Y - t.Bottom;
                if (gap >= 0 && TryNearestGapTarget(gap, existingGaps, scale, thresholdPx) is { } target)
                    Consider(target - gap, thresholdPx);
            }
            if (bottom is { } b)
            {
                double gap = b.Y - self.Bottom;
                if (gap >= 0 && TryNearestGapTarget(gap, existingGaps, scale, thresholdPx) is { } target)
                    Consider(target - gap, thresholdPx);
            }

            if (top is { } tv && bottom is { } bv)
            {
                double gapT = self.Y - tv.Bottom;
                double gapB = bv.Y - self.Bottom;
                if (gapT >= 0 && gapB >= 0
                    && Math.Abs(gapT - gapB) <= EqualSpacingThresholdDip * 3 * scale)
                {
                    double target = (gapT + gapB) * 0.5;
                    if (IsStepAligned(target, scale))
                    {
                        double newY = tv.Bottom + target;
                        double shift = newY - self.Y;
                        Consider(shift, EqualSpacingMaxShiftDip * scale);
                    }
                }
            }
        }

        return bestShift;
    }

    /// <summary>
    /// 缩放松手走的那条边时，把它与外侧邻居的空隙吸到 5 的整数倍或已有间距。
    /// 返回沿轴的位置修正量（改 X/W 或 Y/H）。
    /// </summary>
    private static double? TryGapSnapEdge(
        AlignRectPx self, List<AlignRectPx> others, AlignEdges edge, bool horizontal, double scale,
        double thresholdPx, double minOverlapPx, double maxShowPx, List<double> existingGaps)
    {
        if (horizontal)
        {
            if (edge == AlignEdges.Left)
            {
                var left = FindLeftNeighbor(self, others, thresholdPx, minOverlapPx);
                if (left is { } l)
                {
                    double gap = self.X - l.Right;
                    if (gap >= 0 && TryNearestGapTarget(gap, existingGaps, scale, thresholdPx) is { } t)
                        return t - gap;
                }
            }
            else if (edge == AlignEdges.Right)
            {
                var right = FindRightNeighbor(self, others, thresholdPx, minOverlapPx);
                if (right is { } r)
                {
                    double gap = r.X - self.Right;
                    if (gap >= 0 && TryNearestGapTarget(gap, existingGaps, scale, thresholdPx) is { } t)
                        return t - gap;
                }
            }
        }
        else
        {
            if (edge == AlignEdges.Top)
            {
                var top = FindTopNeighbor(self, others, thresholdPx, minOverlapPx);
                if (top is { } t0)
                {
                    double gap = self.Y - t0.Bottom;
                    if (gap >= 0 && TryNearestGapTarget(gap, existingGaps, scale, thresholdPx) is { } t)
                        return t - gap;
                }
            }
            else if (edge == AlignEdges.Bottom)
            {
                var bottom = FindBottomNeighbor(self, others, thresholdPx, minOverlapPx);
                if (bottom is { } b)
                {
                    double gap = b.Y - self.Bottom;
                    if (gap >= 0 && TryNearestGapTarget(gap, existingGaps, scale, thresholdPx) is { } t)
                        return t - gap;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// 空隙要吸到哪个值：优先已有间距，其次 5 的整数倍；距离超过阈值则返回 null。
    /// </summary>
    private static double? TryNearestGapTarget(
        double gap, List<double> existingGaps, double scale, double thresholdPx)
    {
        double? bestTarget = null;
        double bestDist = thresholdPx + 0.001;

        foreach (double g in existingGaps)
        {
            double ad = Math.Abs(g - gap);
            if (ad <= thresholdPx && ad < bestDist)
            {
                bestDist = ad;
                bestTarget = g;
            }
        }

        double step = GapStepDip * scale;
        if (step > 0)
        {
            double rounded = Math.Round(gap / step) * step;
            if (rounded > 0)
            {
                double ad = Math.Abs(rounded - gap);
                if (ad <= thresholdPx && ad < bestDist)
                {
                    bestDist = ad;
                    bestTarget = rounded;
                }
            }
        }

        return bestTarget;
    }

    #endregion

    #region 邻近间距标注

    private static void CollectNearbySpacing(
        AlignRectPx self, List<AlignRectPx> others, AlignGuideState state,
        double tol, double minOverlapPx, double maxShowPx, double scale,
        List<double> existingGapsX, List<double> existingGapsY)
    {
        var refs = CollectExistingGapGuides(others, minOverlapPx, maxShowPx);

        // 只有空隙真的落在「5 的整数倍 / 其它组件已有的间距」上（也就意味着已吸附）才标注，
        // 自由拖动时任意距离不画标距。
        if (FindLeftNeighbor(self, others, tol, minOverlapPx) is { } L
            && self.X - L.Right is > 0 and var gapL && gapL <= maxShowPx
            && ShouldShowSpacing(gapL, scale, existingGapsX))
        {
            AddSpacingWithReference(state, MakeHGap(L.Right, self.X, self.CY), refs);
        }

        if (FindRightNeighbor(self, others, tol, minOverlapPx) is { } R
            && R.X - self.Right is > 0 and var gapR && gapR <= maxShowPx
            && ShouldShowSpacing(gapR, scale, existingGapsX))
        {
            AddSpacingWithReference(state, MakeHGap(self.Right, R.X, self.CY), refs);
        }

        if (FindTopNeighbor(self, others, tol, minOverlapPx) is { } T
            && self.Y - T.Bottom is > 0 and var gapT && gapT <= maxShowPx
            && ShouldShowSpacing(gapT, scale, existingGapsY))
        {
            AddSpacingWithReference(state, MakeVGap(T.Bottom, self.Y, self.CX), refs);
        }

        if (FindBottomNeighbor(self, others, tol, minOverlapPx) is { } B
            && B.Y - self.Bottom is > 0 and var gapB && gapB <= maxShowPx
            && ShouldShowSpacing(gapB, scale, existingGapsY))
        {
            AddSpacingWithReference(state, MakeVGap(self.Bottom, B.Y, self.CX), refs);
        }
    }

    /// <summary>空隙是否可标注：5 的整数倍，或与其它组件间已有间距相同（容差 0.5 DIP）。</summary>
    private static bool ShouldShowSpacing(double gapPx, double scale, List<double> existingGapsPx)
    {
        double gapDip = gapPx / scale;
        if (gapDip < -GapEpsilonDip) return false;
        double g = Math.Max(0, gapDip);
        double rounded = Math.Round(g / GapStepDip) * GapStepDip;
        if (Math.Abs(g - rounded) <= GapEpsilonDip) return true;

        foreach (double eg in existingGapsPx)
        {
            if (Math.Abs(eg / scale - g) <= GapEpsilonDip) return true;
        }
        return false;
    }

    /// <summary>空隙是否是 5 的整数倍（等距吸附后的间距要能标出来才有意义）。</summary>
    private static bool IsStepAligned(double gapPx, double scale)
    {
        double gapDip = gapPx / scale;
        if (gapDip < 0) return false;
        double rounded = Math.Round(gapDip / GapStepDip) * GapStepDip;
        return Math.Abs(gapDip - rounded) <= GapEpsilonDip;
    }

    /// <summary>添加主间距；数值与其它组件间已有间距相同时，顺带画出最近的那段暖色参考间距。</summary>
    private static void AddSpacingWithReference(
        AlignGuideState state, SpacingGuide primary, List<SpacingGuide> existingBetweenOthers)
    {
        state.Spacings.Add(primary);

        double len = primary.Length;
        if (len < GapEpsilonDip) return;

        double pMid = (primary.Start + primary.End) * 0.5;
        SpacingGuide? best = null;
        double bestDist = double.MaxValue;

        foreach (var r in existingBetweenOthers)
        {
            if (r.Horizontal != primary.Horizontal) continue;
            if (Math.Abs(r.Length - len) > GapEpsilonDip) continue;

            // 排除与主间距重叠的同一段
            double a0 = Math.Min(primary.Start, primary.End);
            double a1 = Math.Max(primary.Start, primary.End);
            double b0 = Math.Min(r.Start, r.End);
            double b1 = Math.Max(r.Start, r.End);
            if (Math.Min(a1, b1) - Math.Max(a0, b0) > len * 0.5) continue;

            double rMid = (r.Start + r.End) * 0.5;
            double dist = Math.Abs(pMid - rMid) + Math.Abs(r.Cross - primary.Cross);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = r;
            }
        }

        if (best is null) return;
        state.Spacings.Add(new SpacingGuide
        {
            Horizontal = best.Horizontal,
            Start = best.Start,
            End = best.End,
            Cross = best.Cross,
            CrossEnd = best.CrossEnd,
            IsReference = true,
        });
    }

    /// <summary>收集其它组件两两之间的具体间距线段（供对标参考展示）。</summary>
    private static List<SpacingGuide> CollectExistingGapGuides(
        List<AlignRectPx> rects, double minOverlapPx, double maxShowPx)
    {
        var list = new List<SpacingGuide>();
        for (int i = 0; i < rects.Count; i++)
        {
            for (int j = i + 1; j < rects.Count; j++)
            {
                var a = rects[i];
                var b = rects[j];
                if (YOverlap(a, b, minOverlapPx))
                {
                    if (a.Right <= b.X)
                        TryAddGapGuide(list, true, a.Right, b.X, (a.CY + b.CY) * 0.5, maxShowPx);
                    else if (b.Right <= a.X)
                        TryAddGapGuide(list, true, b.Right, a.X, (a.CY + b.CY) * 0.5, maxShowPx);
                }
                if (XOverlap(a, b, minOverlapPx))
                {
                    if (a.Bottom <= b.Y)
                        TryAddGapGuide(list, false, a.Bottom, b.Y, (a.CX + b.CX) * 0.5, maxShowPx);
                    else if (b.Bottom <= a.Y)
                        TryAddGapGuide(list, false, b.Bottom, a.Y, (a.CX + b.CX) * 0.5, maxShowPx);
                }
            }
        }
        return list;
    }

    private static void TryAddGapGuide(
        List<SpacingGuide> list, bool horizontal, double start, double end, double cross, double maxShowPx)
    {
        double len = end - start;
        if (len <= 0 || len > maxShowPx) return;
        list.Add(new SpacingGuide
        {
            Horizontal = horizontal,
            Start = start,
            End = end,
            Cross = cross,
            CrossEnd = cross,
            IsReference = true,
        });
    }

    private static SpacingGuide MakeHGap(double a, double b, double cross) => new()
    {
        Horizontal = true,
        Start = Math.Min(a, b),
        End = Math.Max(a, b),
        Cross = cross,
        CrossEnd = cross,
    };

    private static SpacingGuide MakeVGap(double a, double b, double cross) => new()
    {
        Horizontal = false,
        Start = Math.Min(a, b),
        End = Math.Max(a, b),
        Cross = cross,
        CrossEnd = cross,
    };

    #endregion

    #region 邻居查找

    private static AlignRectPx? FindLeftNeighbor(
        AlignRectPx self, List<AlignRectPx> others, double thresholdPx, double minOverlapPx)
    {
        AlignRectPx? best = null;
        double bestRight = double.NegativeInfinity;
        foreach (var o in others)
        {
            if (!YOverlap(self, o, minOverlapPx)) continue;
            if (o.Right > self.X + thresholdPx) continue;
            if (o.Right > bestRight)
            {
                bestRight = o.Right;
                best = o;
            }
        }
        return best;
    }

    private static AlignRectPx? FindRightNeighbor(
        AlignRectPx self, List<AlignRectPx> others, double thresholdPx, double minOverlapPx)
    {
        AlignRectPx? best = null;
        double bestLeft = double.PositiveInfinity;
        foreach (var o in others)
        {
            if (!YOverlap(self, o, minOverlapPx)) continue;
            if (o.X < self.Right - thresholdPx) continue;
            if (o.X < bestLeft)
            {
                bestLeft = o.X;
                best = o;
            }
        }
        return best;
    }

    private static AlignRectPx? FindTopNeighbor(
        AlignRectPx self, List<AlignRectPx> others, double thresholdPx, double minOverlapPx)
    {
        AlignRectPx? best = null;
        double bestBottom = double.NegativeInfinity;
        foreach (var o in others)
        {
            if (!XOverlap(self, o, minOverlapPx)) continue;
            if (o.Bottom > self.Y + thresholdPx) continue;
            if (o.Bottom > bestBottom)
            {
                bestBottom = o.Bottom;
                best = o;
            }
        }
        return best;
    }

    private static AlignRectPx? FindBottomNeighbor(
        AlignRectPx self, List<AlignRectPx> others, double thresholdPx, double minOverlapPx)
    {
        AlignRectPx? best = null;
        double bestTop = double.PositiveInfinity;
        foreach (var o in others)
        {
            if (!XOverlap(self, o, minOverlapPx)) continue;
            if (o.Y < self.Bottom - thresholdPx) continue;
            if (o.Y < bestTop)
            {
                bestTop = o.Y;
                best = o;
            }
        }
        return best;
    }

    private static bool YOverlap(AlignRectPx a, AlignRectPx b, double min = 12.0)
        => Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y) >= min;

    private static bool XOverlap(AlignRectPx a, AlignRectPx b, double min = 12.0)
        => Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X) >= min;

    #endregion

    private static void Dedupe(AlignGuideState state)
    {
        static List<AlignGuideLine> Uniq(List<AlignGuideLine> lines)
        {
            lines.Sort((a, b) => a.At.CompareTo(b.At));
            var r = new List<AlignGuideLine>();
            foreach (var line in lines)
            {
                if (line.Max - line.Min < 4) continue;
                if (r.Count > 0 && Math.Abs(r[^1].At - line.At) <= 0.5)
                {
                    var prev = r[^1];
                    if (line.Min < prev.Min) prev.Start = line.Min;
                    if (line.Max > prev.Max) prev.End = line.Max;
                }
                else
                {
                    r.Add(line);
                }
            }
            return r;
        }

        var v = Uniq(state.VerticalLines);
        var h = Uniq(state.HorizontalLines);
        state.VerticalLines.Clear();
        state.VerticalLines.AddRange(v);
        state.HorizontalLines.Clear();
        state.HorizontalLines.AddRange(h);

        var seen = new HashSet<(bool, double, double, bool)>();
        var kept = new List<SpacingGuide>();
        foreach (var s in state.Spacings)
        {
            double a = Math.Min(s.Start, s.End);
            double b = Math.Max(s.Start, s.End);
            if (b - a < 0.5) continue;
            var key = (s.Horizontal, Math.Round(a, 1), Math.Round(b, 1), s.IsReference);
            if (seen.Add(key)) kept.Add(s);
        }
        state.Spacings.Clear();
        state.Spacings.AddRange(kept);
    }
}

/// <summary>
/// 拖动 / 缩放对齐的会话门面：按下 Begin 收集其它组件矩形，移动时 Apply 返回吸附后的位置并刷新辅助线，
/// 松手 End。所有窗口的坐标单位与 <see cref="Window.Position"/> 一致（Windows 物理像素，macOS 逻辑点）。
/// 按住 Alt 临时不吸附；Windows 上靠左键物理状态兜底收尾，避免辅助线卡在屏上。
/// </summary>
internal static class DesktopAlignGuide
{
    private static IDesktopWindow? _owner;
    private static double _selfW;
    private static double _selfH;
    private static double _scale = 1.0;
    private static readonly List<AlignRectPx> Others = [];

    public static void BeginDrag(IDesktopWindow win) => Begin(win);

    public static void BeginResize(IDesktopWindow win) => Begin(win);

    private static void Begin(IDesktopWindow win)
    {
        try
        {
            _owner = win;
            Others.Clear();
            DesktopAlignGuideWindow.End();

            if (TryRectOf(win, out var self))
            {
                _selfW = self.W;
                _selfH = self.H;
            }
            else
            {
                _selfW = 0;
                _selfH = 0;
            }

            _scale = ScaleOf(win);

            foreach (var other in DesktopHost.WindowSnapshot())
            {
                if (ReferenceEquals(other, win)) continue;
                if (TryRectOf(other, out var r)) Others.Add(r);
            }
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"[align] Begin 失败：{ex.Message}");
            Reset();
        }
    }

    /// <summary>拖动中：返回吸附后的窗口位置（与 Position 同单位），并刷新辅助线覆盖层。</summary>
    public static PixelPoint ApplyMove(IDesktopWindow win, PixelPoint candidate)
    {
        try
        {
            if (_owner is null || !ReferenceEquals(_owner, win))
            {
                BeginDrag(win);
                if (_owner is null) return candidate;
            }

            // Windows：左键已松（Release 被吞）：立刻收尾，别等下一次事件
            if (OperatingSystem.IsWindows() && (Win32.GetAsyncKeyState(0x01) & 0x8000) == 0)
            {
                End();
                return candidate;
            }

            if (_selfW <= 1 || _selfH <= 1 || Others.Count == 0 || _scale <= 0)
            {
                DesktopAlignGuideWindow.End();
                return candidate;
            }

            bool snapOn = !IsAltDown();
            var self = new AlignRectPx(candidate.X, candidate.Y, _selfW, _selfH);
            var state = DesktopAlignGuideService.ComputeMove(self, Others, _scale, snapOn);

            if (!snapOn || !state.HasVisual)
            {
                DesktopAlignGuideWindow.End();
                return candidate;
            }

            DesktopAlignGuideWindow.Update(state);
            return new PixelPoint((int)Math.Round(state.X), (int)Math.Round(state.Y));
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"[align] ApplyMove 失败：{ex.Message}");
            DesktopAlignGuideWindow.End();
            return candidate;
        }
    }

    /// <summary>
    /// 缩放中：把候选矩形跟着手走的边吸附到其它组件的边上（或把空隙吸到整齐间距），
    /// 返回吸附后的矩形并刷新辅助线。候选与返回值的单位与 Position 一致，宽高同系（Windows 物理像素，macOS 点）。
    /// </summary>
    public static AlignRectPx ApplyResize(IDesktopWindow win, AlignRectPx candidate, AlignEdges edges)
    {
        try
        {
            if (_owner is null || !ReferenceEquals(_owner, win))
            {
                BeginResize(win);
                if (_owner is null) return candidate;
            }

            if (OperatingSystem.IsWindows() && (Win32.GetAsyncKeyState(0x01) & 0x8000) == 0)
            {
                End();
                return candidate;
            }

            if (Others.Count == 0 || _scale <= 0)
            {
                DesktopAlignGuideWindow.End();
                return candidate;
            }

            bool snapOn = !IsAltDown();
            var state = DesktopAlignGuideService.ComputeResize(candidate, Others, edges, _scale, snapOn);

            if (!snapOn || !state.HasVisual)
            {
                DesktopAlignGuideWindow.End();
                return candidate;
            }

            DesktopAlignGuideWindow.Update(state);
            return new AlignRectPx(
                Math.Round(state.X), Math.Round(state.Y),
                Math.Round(state.W), Math.Round(state.H));
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"[align] ApplyResize 失败：{ex.Message}");
            DesktopAlignGuideWindow.End();
            return candidate;
        }
    }

    /// <summary>拖动 / 缩放结束：清状态、藏覆盖层。</summary>
    public static void End()
    {
        try
        {
            DesktopAlignGuideWindow.End();
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"[align] End 失败：{ex.Message}");
        }
        Reset();
    }

    private static void Reset()
    {
        _owner = null;
        _selfW = 0;
        _selfH = 0;
        _scale = 1.0;
        Others.Clear();
    }

    private static bool IsAltDown()
        => OperatingSystem.IsWindows() && (Win32.GetAsyncKeyState(0x12) & 0x8000) != 0;

    /// <summary>单位换算：Windows 的位置是物理像素、宽高是 DIP，要乘缩放；macOS 全是逻辑点。</summary>
    private static double ScaleOf(IDesktopWindow win)
    {
        if (!OperatingSystem.IsWindows()) return 1.0;
        double scaling = win.RenderScaling;
        return scaling > 0 ? scaling : 1.0;
    }

    /// <summary>取窗口的屏幕矩形（与 Position 同单位）；取不到返回 false。</summary>
    private static bool TryRectOf(IDesktopWindow win, out AlignRectPx rect)
    {
        rect = default;

        if (OperatingSystem.IsWindows())
        {
            var h = win.Handle;
            if (h != nint.Zero && DesktopNative.GetWindowRect(h, out var r))
            {
                double w = r.Right - r.Left;
                double hh = r.Bottom - r.Top;
                if (w > 1 && hh > 1)
                {
                    rect = new AlignRectPx(r.Left, r.Top, w, hh);
                    return true;
                }
            }
            return false;
        }

        // macOS：Position / Bounds 全是逻辑点，与窗口位置同系，不能再乘 RenderScaling
        var wnd = win.Window;
        double ww = wnd.Bounds.Width > 1 ? wnd.Bounds.Width : wnd.Width;
        double wh = wnd.Bounds.Height > 1 ? wnd.Bounds.Height : wnd.Height;
        if (ww <= 1 || wh <= 1) return false;
        var pos = wnd.Position;
        rect = new AlignRectPx(pos.X, pos.Y, ww, wh);
        return true;
    }
}