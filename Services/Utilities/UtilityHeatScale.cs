// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using Avalonia.Media;

namespace MiHomeHub.Services.Utilities;

/// <summary>
/// 逐日用电 5 档配色：和「电网」页的用电月历同一套——
/// 按范围峰值向上取到 5 的倍数作为图例上限，再五等分落桶：
/// 0 绿、0.2 黄绿、0.4 黄、0.6 橙、0.8 橙红、1 红。
/// 颜色值取自参考截图实测像素，首页看板「电网」卡的柱子也走这一套。
/// </summary>
public static class UtilityHeatScale
{
    public static readonly (double T, uint R, uint G, uint B)[] Stops =
    {
        (0.0, 0x05, 0xE7, 0x5F),
        (0.2, 0xCE, 0xEB, 0x5D),
        (0.4, 0xFF, 0xE4, 0x21),
        (0.6, 0xFF, 0xB6, 0x00),
        (0.8, 0xFE, 0x46, 0x00),
        (1.0, 0xE1, 0x01, 0x35),
    };

    /// <summary>图例上限：至少 5 度，再按峰值向上取整到 5 的倍数。</summary>
    public static double LegendMax(double maxKwh)
        => Math.Max(5, Math.Ceiling(maxKwh / 5.0) * 5.0);

    /// <summary>按 5 等分落桶（floor），像图三一样 9.55 与 9.79 同色、10.06 起跳到黄色。</summary>
    public static Color ColorAt(double kwh, double legendMax)
    {
        var bucket = legendMax <= 0
            ? 0
            : Math.Clamp((int)Math.Floor(kwh / legendMax * 5.0), 0, Stops.Length - 1);
        var stop = Stops[bucket];
        return Color.FromRgb((byte)stop.R, (byte)stop.G, (byte)stop.B);
    }

    public static IBrush BrushAt(double kwh, double legendMax) => new SolidColorBrush(ColorAt(kwh, legendMax));

    /// <summary>给一串逐日值配柱子颜色：NaN（没记录的日子）留 null，由图表退回主色 / 不画。</summary>
    public static IReadOnlyList<IBrush?> BuildBrushes(IReadOnlyList<double> values, double legendMax)
    {
        var brushes = new IBrush?[values.Count];
        for (var i = 0; i < values.Count; i++)
            brushes[i] = double.IsNaN(values[i]) ? null : BrushAt(values[i], legendMax);
        return brushes;
    }

    /// <summary>看板卡用的柔和版：同一套 5 档色相，混入少量白再整体压暗一档，保持实色不透明，比明细页柔和又不发飘。</summary>
    public static IReadOnlyList<IBrush?> BuildSoftBrushes(IReadOnlyList<double> values, double legendMax)
    {
        var brushes = new IBrush?[values.Count];
        for (var i = 0; i < values.Count; i++)
        {
            if (double.IsNaN(values[i])) continue;
            var c = ColorAt(values[i], legendMax);
            static byte Mute(byte v) => (byte)Math.Round(Math.Clamp((v + (255 - v) * 0.15) * 0.86, 0, 255));
            brushes[i] = new SolidColorBrush(Color.FromRgb(Mute(c.R), Mute(c.G), Mute(c.B)));
        }
        return brushes;
    }
}