// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 净水器云端制水统计的口径：统计值按规格单位折成升；个别固件回累计值时，
/// 按相邻两格的差值还原成每天（每小时）制了多少，别把整台机器的累计总量当成一天的量。
/// </summary>
public class PurifierStatsTests
{
    private static SpecPropertyDef Prop(string name, string unit) => new()
    {
        Siid = 8,
        Piid = 1,
        Name = name,
        Desc = name,
        ServiceName = "water-use-details",
        ServiceDesc = "用水详情",
        Format = "uint32",
        Readable = true,
        Unit = unit
    };

    private static StatSeries Raw(params (DateTime Time, double Value)[] items) =>
        new(true, items);

    [Fact]
    public void 日统计按毫升折成升()
    {
        var day = new DateTime(2026, 12, 10);
        var raw = Raw((day, 20_000), (day.AddDays(1), 15_500));
        var conv = MainViewModel.ToDailyLitres(raw, Prop("pure-water-output", "mL"));

        Assert.Equal(2, conv.Items.Count);
        Assert.Equal(20, conv.Items[0].Value);
        Assert.Equal(15.5, conv.Items[1].Value);
    }

    [Fact]
    public void 小时统计按规格单位折成升()
    {
        var at = new DateTime(2026, 12, 13, 9, 0, 0);
        var raw = Raw((at, 1.8), (at.AddHours(1), 0.6));
        var conv = MainViewModel.ToHourlyLitres(raw, Prop("accumulated-pure-water-output", "L"));

        Assert.Equal(1.8, conv.Items[0].Value);
        Assert.Equal(0.6, conv.Items[1].Value);
    }

    [Fact]
    public void 云端回累计值时按相邻差值还原每天制水量()
    {
        var day = new DateTime(2026, 12, 10);
        // 累计 12 000 L → 12 040 L → 12 100 L：前两天分别制了 0 / 40 / 60 L
        var raw = Raw((day, 12_000_000), (day.AddDays(1), 12_040_000), (day.AddDays(2), 12_100_000));
        var conv = MainViewModel.ToDailyLitres(raw, Prop("pure-water-output", "mL"));

        Assert.Equal(0, conv.Items[0].Value);
        Assert.Equal(40, conv.Items[1].Value);
        Assert.Equal(60, conv.Items[2].Value);
    }

    [Fact]
    public void 云端回累计值时小时统计同样还原()
    {
        var at = new DateTime(2026, 12, 13, 9, 0, 0);
        var raw = Raw((at, 200_000), (at.AddHours(1), 203_000), (at.AddHours(2), 203_500));
        var conv = MainViewModel.ToHourlyLitres(raw, Prop("pure-water-output", "mL"));

        Assert.Equal(0, conv.Items[0].Value);
        Assert.Equal(3, conv.Items[1].Value);
        Assert.Equal(0.5, conv.Items[2].Value);
    }
}
