// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using Avalonia;
using MiHomeHub.Services;
using Xunit;

/// <summary>
/// 借屏落位：家屏不在时把整块排布搬进还在的那块屏，别叠成一堆。
/// 用例的坐标取自真实存档（一块 2560×1440 的家屏 + 另一块屏上的 17 张卡）。
/// </summary>
public class BorrowLayoutTests
{
    private const int Margin = 24;

    private static readonly PixelRect Work = new(0, 0, 2560, 1392);

    /// <summary>真实场景里借屏上原本就有的三块监控卡（它们不用搬）。</summary>
    private static List<PixelRect> Resident() =>
    [
        new PixelRect(2124, 404, 400, 277),
        new PixelRect(2124, 684, 400, 277),
        new PixelRect(2124, 984, 400, 277),
    ];

    /// <summary>另一块屏上的 17 张卡：大卡一列列排开，空气小卡两两并排，最上面一排媒体 / 空调。</summary>
    private static List<BorrowItem> Exiled() =>
    [
        new("gas", new PixelRect(3460, 24, 400, 200), new PixelSize(400, 200)),
        new("water", new PixelRect(3460, 236, 400, 200), new PixelSize(400, 200)),
        new("co2", new PixelRect(3460, 448, 194, 100), new PixelSize(194, 100)),
        new("pm10", new PixelRect(3460, 560, 194, 100), new PixelSize(194, 100)),
        new("hcho", new PixelRect(3666, 448, 194, 100), new PixelSize(194, 100)),
        new("pm25", new PixelRect(3666, 560, 194, 100), new PixelSize(194, 100)),
        new("tvoc", new PixelRect(3666, 672, 194, 100), new PixelSize(194, 100)),
        new("hum", new PixelRect(3872, 266, 400, 200), new PixelSize(400, 200)),
        new("scale", new PixelRect(3872, 478, 400, 200), new PixelSize(400, 200)),
        new("temp", new PixelRect(3872, 895, 400, 207), new PixelSize(400, 207)),
        new("power", new PixelRect(3872, 1114, 400, 200), new PixelSize(400, 200)),
        new("media", new PixelRect(3872, 24, 400, 240), new PixelSize(400, 240)),
        new("ac", new PixelRect(4284, 24, 400, 240), new PixelSize(400, 240)),
        new("study", new PixelRect(4696, 1142, 400, 240), new PixelSize(400, 240)),
        new("zoneA", new PixelRect(4696, 24, 400, 240), new PixelSize(400, 240)),
        new("zoneB", new PixelRect(4696, 982, 400, 240), new PixelSize(400, 240)),
        new("weather", new PixelRect(2700, 528, 564, 216), new PixelSize(564, 216)),
    ];

    [Fact]
    public void ExiledCardsKeepClearOfEachOtherAndOfResidentCards()
    {
        var spots = BorrowLayout.Plan(Exiled(), Resident(), Work, 1);

        Assert.Equal(Exiled().Count, spots.Count);

        var placed = new Dictionary<string, PixelRect>();
        foreach (var item in Exiled())
        {
            var spot = spots[item.Id];
            var rect = new PixelRect(spot.X, spot.Y, item.Size.Width, item.Size.Height);

            // 整块都在工作区里（留白可以由后续挪位放宽，但不能出屏）
            Assert.True(rect.X >= Work.X + Margin, $"{item.Id} 左缘出屏：{rect}");
            Assert.True(rect.Y >= Work.Y + Margin, $"{item.Id} 上缘出屏：{rect}");
            Assert.True(rect.Right <= Work.Right - Margin, $"{item.Id} 右缘出屏：{rect}");
            Assert.True(rect.Bottom <= Work.Bottom - Margin, $"{item.Id} 下缘出屏：{rect}");

            foreach (var other in placed)
                Assert.False(Overlaps(rect, other.Value), $"{item.Id} 和 {other.Key} 叠在一起");
            foreach (var resident in Resident())
                Assert.False(Overlaps(rect, resident), $"{item.Id} 压住了借屏上原有的卡");

            placed[item.Id] = rect;
        }
    }

    [Fact]
    public void RelativeOrderIsPreserved()
    {
        var spots = BorrowLayout.Plan(Exiled(), Resident(), Work, 1);

        // 原来一上一下的两张大卡，搬过去以后仍然是一上一下
        Assert.True(spots["gas"].Y < spots["water"].Y);
        Assert.True(spots["water"].Y < spots["hum"].Y);
        Assert.True(spots["hum"].Y < spots["scale"].Y);

        // 原来并排的两张空气小卡（二氧化碳 / 甲醛），搬过去仍然并排、同一行
        Assert.Equal(spots["co2"].Y, spots["hcho"].Y);
        Assert.True(spots["co2"].X < spots["hcho"].X);

        // 原来上下叠的两张（二氧化碳 / PM10）仍然同一列
        Assert.Equal(spots["co2"].X, spots["pm10"].X);
        Assert.True(spots["pm10"].Y > spots["co2"].Y);
    }

    /// <summary>
    /// 实机量到的高度：十台设备的分区 946、空调卡 361、媒体卡 230、折叠的分区 46……
    /// 借屏落位以前只按 240 估，估矮了别人就摆到它脚下；这一版按实测尺寸排，仍然互不遮挡。
    /// </summary>
    [Fact]
    public void RealMeasuredHeightsStillFit()
    {
        var items = new List<BorrowItem>
        {
            new("study-tall", new PixelRect(4696, 24, 400, 946), new PixelSize(400, 946)),
            new("gas", new PixelRect(3460, 24, 400, 200), new PixelSize(400, 200)),
            new("ac", new PixelRect(4284, 24, 400, 361), new PixelSize(400, 361)),
            new("media", new PixelRect(3872, 24, 400, 230), new PixelSize(400, 230)),
            new("water", new PixelRect(3460, 236, 400, 200), new PixelSize(400, 200)),
            new("hum", new PixelRect(3872, 266, 400, 200), new PixelSize(400, 200)),
            new("co2", new PixelRect(3460, 448, 194, 100), new PixelSize(194, 100)),
            new("hcho", new PixelRect(3666, 448, 194, 100), new PixelSize(194, 100)),
            new("scale", new PixelRect(3872, 478, 400, 200), new PixelSize(400, 200)),
            new("weather", new PixelRect(2700, 528, 564, 216), new PixelSize(564, 216)),
            new("pm10", new PixelRect(3460, 560, 194, 100), new PixelSize(194, 100)),
            new("pm25", new PixelRect(3666, 560, 194, 100), new PixelSize(194, 100)),
            new("tvoc", new PixelRect(3666, 672, 194, 100), new PixelSize(194, 100)),
            new("temp", new PixelRect(3872, 895, 400, 207), new PixelSize(400, 207)),
            new("zone", new PixelRect(4696, 982, 400, 148), new PixelSize(400, 148)),
            new("power", new PixelRect(3872, 1114, 400, 200), new PixelSize(400, 200)),
            new("study", new PixelRect(4696, 1142, 400, 46), new PixelSize(400, 46)),
        };

        var spots = BorrowLayout.Plan(items, Resident(), Work, 1);
        Assert.Equal(items.Count, spots.Count);

        var placed = new List<PixelRect>();
        foreach (var item in items)
        {
            var spot = spots[item.Id];
            var rect = new PixelRect(spot.X, spot.Y, item.Size.Width, item.Size.Height);

            Assert.True(rect.X >= Work.X + Margin && rect.Right <= Work.Right - Margin + 0.5,
                $"{item.Id} 横向出屏：{rect}");
            Assert.True(rect.Y >= Work.Y + Margin && rect.Bottom <= Work.Bottom - Margin + 0.5,
                $"{item.Id} 纵向出屏：{rect}");
            foreach (var other in placed)
                Assert.False(Overlaps(rect, other), $"{item.Id} 和别的高卡叠在一起：{rect}");
            foreach (var resident in Resident())
                Assert.False(Overlaps(rect, resident), $"{item.Id} 压住了借屏上原有的卡");
            placed.Add(rect);
        }
    }

    [Fact]
    public void SingleCardStartsFromTheCorner()
    {
        var spots = BorrowLayout.Plan(
            [new BorrowItem("only", new PixelRect(4800, 900, 400, 200), new PixelSize(400, 200))],
            [],
            Work,
            1);

        Assert.Equal(Work.X + Margin, spots["only"].X);
        Assert.Equal(Work.Y + Margin, spots["only"].Y);
    }

    [Fact]
    public void ScalingMultipliesMargins()
    {
        var spot = BorrowLayout.Plan(
            [new BorrowItem("only", new PixelRect(4800, 900, 600, 300), new PixelSize(600, 300))],
            [],
            Work,
            1.5)["only"];

        Assert.Equal(Work.X + 36, spot.X);
        Assert.Equal(Work.Y + 36, spot.Y);
    }

    private static bool Overlaps(PixelRect a, PixelRect b)
        => a.X < b.Right && b.X < a.Right && a.Y < b.Bottom && b.Y < a.Bottom;
}
