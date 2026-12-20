// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.FloorPlan;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>墙围地板识别：不能把屋外多围成地板，飘窗挑出去的地面也要算进去。</summary>
public class FloorPlanFloorRegionTests
{
    private static FloorPlanDocument.WallDto Wall(bool alongX, double at, double from, double to, params FloorPlanDocument.OpeningDto[] openings)
    {
        var w = new FloorPlanDocument.WallDto { AlongX = alongX, At = at, From = from, To = to };
        w.Openings.AddRange(openings);
        return w;
    }

    private static FloorPlanDocument.OpeningDto Bay(double from, double to) => new()
    {
        Kind = "Window",
        Category = FloorPlanDocument.OpeningDto.CategoryWindow,
        WindowStyle = FloorPlanDocument.OpeningDto.WindowStyleBay,
        From = from,
        To = to
    };

    private static FloorPlanDocument.OpeningDto Door(double from, double to) => new()
    {
        Kind = "Door",
        Category = FloorPlanDocument.OpeningDto.CategoryInnerDoor,
        From = from,
        To = to
    };

    private static bool Contains(IReadOnlyList<FloorPlanDocument.PointDto> poly, double x, double y)
    {
        var inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var a = poly[i];
            var b = poly[j];
            if ((a.Y > y) != (b.Y > y) &&
                x < (b.X - a.X) * (y - a.Y) / (b.Y - a.Y) + a.X)
                inside = !inside;
        }

        return inside;
    }

    private static bool Covered(List<FloorPlanDocument.PointDto[]> regions, double x, double y) =>
        regions.Any(r => Contains(r, x, y));

    private static double Area(IReadOnlyList<FloorPlanDocument.PointDto> poly)
    {
        double sum = 0;
        for (var i = 0; i < poly.Count; i++)
        {
            var a = poly[i];
            var b = poly[(i + 1) % poly.Count];
            sum += a.X * b.Y - b.X * a.Y;
        }

        return Math.Abs(sum) / 2;
    }

    private static List<FloorPlanDocument.WallDto> ReportedPlanWalls() => new()
    {
        Wall(true, 0, 0, 3.8),
        Wall(true, 0, 3.8, 7.2),
        Wall(true, 0, 7.2, 9.4),
        Wall(false, 0, 0, 3.8),
        Wall(false, 0, 3.8, 5),
        Wall(false, 0, 5, 7.2),
        Wall(false, 0, 7.2, 10.2),
        Wall(false, 9.4, 0, 2.8, Bay(0.965, 2.3)),
        Wall(false, 9.4, 2.8, 10.2),
        Wall(true, 10.2, 0, 2.05),
        Wall(true, 10.2, 2.05, 3.4),
        Wall(true, 10.2, 3.4, 3.8),
        Wall(true, 10.2, 6.75, 7.2),
        Wall(true, 10.2, 7.2, 8.75),
        Wall(true, 10.2, 8.75, 9.4),
        Wall(false, 3.8, 0, 3.8),
        Wall(true, 3.8, 0, 3.8, Door(1.2, 2.1)),
        Wall(true, 3.8, 3.8, 7.2, Door(4.6, 5.5)),
        Wall(true, 2.8, 7.2, 9.4, Door(7.5, 8.4)),
        Wall(false, 7.2, 0, 2.8),
        Wall(false, 7.2, 2.8, 3.8),
        Wall(true, 5, 0, 3.4, Door(1.4, 2.2)),
        Wall(false, 3.4, 5, 7.2),
        Wall(true, 7.2, 0, 3.4),
        Wall(false, 3.4, 7.2, 10.2, Door(8.2, 9.1)),
        Wall(false, 7.2, 5, 5.4),
        Wall(false, 8.75, 8.8, 10.2),
        Wall(true, 11.7, 2.05, 7.2),
        Wall(false, 2.05, 10.2, 11.7),
        Wall(false, 7.2, 10.2, 11.7)
    };

    [Fact]
    public void Balcony_sides_and_small_strip_are_not_lost_or_invented()
    {
        var regions = FloorPlanDocument.WallEnclosedRegions(ReportedPlanWalls());

        // 阳台左右两侧是屋外，不能凭空铺出地板
        Assert.False(Covered(regions, 1.0, 11.0));
        Assert.False(Covered(regions, 8.0, 11.0));
        // 阳台本身仍完整铺满
        Assert.True(Covered(regions, 2.6, 11.0));
        Assert.True(Covered(regions, 6.8, 11.0));
        // 主卧 / 卫生间之间靠客餐厅的窄条不能漏掉
        Assert.True(Covered(regions, 3.6, 4.4));
        // 厨房飘窗挑出去的那块也要算地面
        Assert.True(Covered(regions, 9.65, 1.6));
        Assert.False(Covered(regions, 9.65, 0.6));
        Assert.False(Covered(regions, 9.65, 2.6));
        // 房间各自独立：主卧、次卧、厨房、卫生间、儿童房 + 客餐厅阳台连通区
        Assert.Equal(6, regions.Count);
        Assert.True(Area(regions.OrderByDescending(Area).First()) > 50);
    }
}