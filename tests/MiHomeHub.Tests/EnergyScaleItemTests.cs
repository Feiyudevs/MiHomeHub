// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Models;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 「电量统计」弹窗里那行倍率：默认必须就是设备原始倍率（和米家同口径），
/// 半截数不能中途落盘（输「0.02」时先出现「0」），认得出的数夹进量程，恢复要回原始倍率而不是 1。
/// </summary>
public class EnergyScaleItemTests
{
    private const double Original = 0.01;

    private static EnergyScaleItem Item(double original = Original, double? scale = null,
        bool official = true, List<double>? applied = null) =>
        new("did-1", "客厅插座", "客厅", original, scale, official,
            applied is null ? null : item => applied.Add(item.Scale));

    [Fact]
    public void Default_shows_original_scale_not_one()
    {
        var item = Item();

        Assert.Equal("0.01", item.ScaleText);
        Assert.Equal(Original, item.Scale);
        Assert.False(item.IsCustom);
        Assert.Contains("原始 0.01×", item.OriginalText);
        Assert.Contains("官方", item.OriginalText);
    }

    [Fact]
    public void Stored_scale_is_prefilled()
    {
        var item = Item(scale: 0.02);

        Assert.Equal("0.02", item.ScaleText);
        Assert.True(item.IsCustom);
    }

    [Fact]
    public void Typing_a_value_applies_immediately()
    {
        var applied = new List<double>();
        var item = Item(applied: applied);

        item.ScaleText = "0.02";

        Assert.Equal(0.02, item.Scale);
        Assert.True(item.IsCustom);
        Assert.Equal(new[] { 0.02 }, applied);
    }

    /// <summary>输「0.02」会先经过「0」：这时不能把倍率夹成 1e-6 存下去。</summary>
    [Fact]
    public void Incomplete_number_waits_for_commit()
    {
        var applied = new List<double>();
        var item = Item(applied: applied);

        item.ScaleText = "0";

        Assert.Equal(Original, item.Scale);
        Assert.Empty(applied);
    }

    [Fact]
    public void Commit_clamps_to_range_and_formats()
    {
        var item = Item();

        item.ScaleText = "0.0000001"; // 比 1e-6 还细，夹到下限
        item.CommitText();

        Assert.Equal("0.000001", item.ScaleText);
        Assert.Equal(EnergyScaleStore.MinScale, item.Scale);
        Assert.True(item.IsCustom);
    }

    [Fact]
    public void Commit_rejects_garbage_and_restores_text()
    {
        var item = Item(scale: 0.02);

        item.ScaleText = "两倍";
        item.CommitText();

        Assert.Equal("0.02", item.ScaleText);
        Assert.Equal(0.02, item.Scale);
    }

    [Fact]
    public void Reset_returns_to_original_scale()
    {
        var item = Item(scale: 0.02);
        Assert.True(item.IsCustom);

        item.Reset();

        Assert.Equal("0.01", item.ScaleText);
        Assert.Equal(Original, item.Scale);
        Assert.False(item.IsCustom);
    }

    [Fact]
    public void Tiny_original_scale_keeps_full_precision()
    {
        var item = Item(original: 0.000001, scale: 0.000001, official: false);

        Assert.Equal("0.000001", item.ScaleText);
        Assert.Contains("按规格", item.OriginalText);
        Assert.False(item.IsCustom);
    }

    [Fact]
    public void Ratio_is_one_without_a_saved_scale()
    {
        Assert.Equal(1, EnergyScaleStore.RatioOf("did-未配置", Original));
    }
}
