// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Models;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>房间名到图标的匹配：阳台等常见空间有专属图标，常用叫法不漏到兜底房子。</summary>
public class RoomIconMappingTests
{
    [Theory]
    [InlineData("阳台", "balcony")]
    [InlineData("生活阳台", "balcony")]
    [InlineData("露台", "balcony")]
    [InlineData("阳光房", "balcony")]
    [InlineData("飘窗", "window")]
    [InlineData("会客厅", "sofa")]
    [InlineData("男孩房", "bed")]
    [InlineData("宝宝房", "bed")]
    [InlineData("家政间", "box")]
    [InlineData("电竞房", "screen")]
    [InlineData("前厅", "door")]
    [InlineData("中庭", "plant")]
    [InlineData("阁楼", "stairs")]
    public void Common_space_names_resolve_to_expected_icon(string name, string expected)
    {
        var key = RoomChip.ResolveIcon(name);
        Assert.Equal(expected, key);
        Assert.True(NavIcons.Line.ContainsKey(key), $"{key} 缺少线性图标");
        Assert.True(NavIcons.HasGlass(key), $"{key} 缺少多色图标");
    }

    [Fact]
    public void Unknown_room_falls_back_to_generic_room_icon()
    {
        var key = RoomChip.ResolveIcon("宠物房");
        Assert.Equal("room", key);
        Assert.True(NavIcons.Line.ContainsKey(key), "room 缺少线性图标");
        Assert.True(NavIcons.HasGlass(key), "room 缺少多色图标");
        Assert.Equal("house", RoomChip.ResolveIcon("全屋"));
    }
}