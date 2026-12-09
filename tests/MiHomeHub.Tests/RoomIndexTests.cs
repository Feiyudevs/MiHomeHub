// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using System.Linq;
using MiHomeHub.Models;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 侧栏房间清单：米家房间表里有、但整间只靠一台被并进别处的设备撑着时（厨房只有一路按键），
/// 以前会整行消失。这里钉住「云端房间表优先保留 + 卡片房间补漏 + 拖过的顺序不乱」。
/// </summary>
public class RoomIndexTests
{
    private static List<string> Build(
        string[] cloud, string[] cards, string[]? saved = null)
        => RoomIndex.Build(cloud, cards, saved);

    [Fact]
    public void Cloud_room_without_cards_still_listed()
    {
        // 米家房间表有厨房，但厨房唯一那台设备被并进别的卡片：房间行不能消失
        var names = Build(
            new[] { "客厅", "主卧", "厨房" },
            new[] { "客厅", "主卧" });

        Assert.Contains("厨房", names);
        Assert.Equal(new[] { "客厅", "主卧", "厨房" }, names);
    }

    [Fact]
    public void Card_only_room_is_appended()
    {
        // 本机手动归位 / 共享设备的房间不在米家房间表里，也要能出现在侧栏
        var names = Build(new[] { "客厅" }, new[] { "客厅", "未分配房间" });

        Assert.Equal(new[] { "客厅", "未分配房间" }, names);
    }

    [Fact]
    public void Rooms_with_more_devices_come_first_but_cloud_rooms_keep_order_on_ties()
    {
        var names = Build(
            new[] { "客厅", "主卧", "儿童房", "老人房", "厨房" },
            new[] { "客厅", "客厅", "主卧", "儿童房", "老人房" });

        // 客厅 2 台最多；其余（含 0 台的厨房）保持米家房间表的先后
        Assert.Equal(new[] { "客厅", "主卧", "儿童房", "老人房", "厨房" }, names);
    }

    [Fact]
    public void Saved_order_wins_for_existing_rooms_only()
    {
        var names = Build(
            new[] { "客厅", "主卧", "厨房" },
            new[] { "客厅", "主卧" },
            new[] { "厨房", "客厅", "已经不存在的房间" });

        Assert.Equal(new[] { "厨房", "客厅", "主卧" }, names);
    }

    [Fact]
    public void Reserved_all_room_is_not_duplicated()
    {
        var names = Build(new[] { "全部", "客厅" }, new[] { "客厅", "全部" });

        Assert.Equal(new[] { "客厅" }, names);
    }
}
