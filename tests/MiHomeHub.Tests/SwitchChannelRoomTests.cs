// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Linq;
using System.Text.Json;
using MiHomeHub.Models;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 多键开关每一路归哪间房：米家把 .sN 子设备分到了厨房，这一路的按键卡就要落在厨房；
/// 以前通道房间只认「本机改过」和「父设备」，整台开关在客厅时厨房会连入口都没有。
/// </summary>
public class SwitchChannelRoomTests
{
    private const string TwoKeySpec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:switch:0000780D:test:1",
          "description": "Left Switch Service",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:on:00000006:test:1",
              "description": "Switch Status",
              "format": "bool",
              "access": ["read", "write"]
            }
          ]
        },
        {
          "iid": 3,
          "type": "urn:miot-spec-v2:service:switch:0000780D:test:1",
          "description": "Right Switch Service",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:on:00000006:test:1",
              "description": "Switch Status",
              "format": "bool",
              "access": ["read", "write"]
            }
          ]
        }
      ]
    }
    """;

    private static DeviceSpec Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return DeviceSpecService.Parse(doc.RootElement.GetProperty("services"));
    }

    private static MijiaDevice Parent() 
    {
        var parent = new MijiaDevice { Did = "9000000001", Name = "走廊双键", CloudName = "走廊双键", RoomName = "客厅" };
        parent.ApplyLegacyDefaults();
        return parent;
    }

    private static MijiaDevice Key(int siid, string cloudName, string room)
    {
        var child = new MijiaDevice
        {
            Did = $"9000000001.s{siid}",
            Name = cloudName,
            CloudName = cloudName,
            RoomName = room
        };
        child.ApplyLegacyDefaults();
        return child;
    }

    [Fact]
    public void Child_room_reaches_its_channel()
    {
        var parent = Parent();
        parent.ApplySpec(Parse(TwoKeySpec));
        parent.ApplyChildChannelNames(new[]
        {
            Key(2, "客厅灯", "客厅"),
            Key(3, "厨房灯", "厨房")
        });

        Assert.Equal(new[] { "客厅", "厨房" }, parent.Channels.Select(c => c.RoomName));
    }

    [Fact]
    public void Channel_without_own_room_follows_parent()
    {
        var parent = Parent();
        parent.ApplySpec(Parse(TwoKeySpec));
        parent.ApplyChildChannelNames(new[]
        {
            Key(2, "左键-走廊双键", "未分配房间"),
            Key(3, "厨房灯", "厨房")
        });

        Assert.Equal(new[] { "客厅", "厨房" }, parent.Channels.Select(c => c.RoomName));
    }

    [Fact]
    public void Child_room_survives_late_spec_parsing()
    {
        // 启动先铺缓存：子设备房间先到，规格晚一步才解析，通道重建后仍要落回厨房
        var parent = Parent();
        parent.ApplyChildChannelNames(new[] { Key(3, "厨房灯", "厨房") });
        parent.ApplySpec(Parse(TwoKeySpec));

        Assert.Equal("厨房", parent.Channels.Single(c => c.Siid == 3).RoomName);
        Assert.Equal("客厅", parent.Channels.Single(c => c.Siid == 2).RoomName);
    }
}
