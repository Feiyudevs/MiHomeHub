// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using MiHomeHub.Models;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 「按键独立成卡片」的适用范围：多键开关，以及屏幕下带实体按键的家庭面板 / 中控屏。
/// 家庭面板以前被判成中控屏不参与拆键，屏下三路按键只能进详情操作；
/// 多路插座、窗帘电机这类带通道的整台设备仍不拆。
/// </summary>
public class PanelKeyCardTests
{
    private static string KeySpec(int keys)
    {
        var services = new List<string>();
        for (var i = 0; i < keys; i++)
        {
            services.Add($$"""
            {
              "iid": {{i + 2}},
              "type": "urn:miot-spec-v2:service:switch:0000780D:test:1",
              "description": "Switch {{i + 1}} Service",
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
            """);
        }
        return $$"""{ "services": [{{string.Join(",", services)}}] }""";
    }

    private static DeviceSpec Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return DeviceSpecService.Parse(doc.RootElement.GetProperty("services"));
    }

    private static MijiaDevice Panel(string specType, int keys)
    {
        var device = new MijiaDevice
        {
            Did = "9000000002",
            Name = "小米智能家庭面板",
            CloudName = "小米智能家庭面板",
            RoomName = "客厅",
            Model = "xiaomi.controller.agl4",
            SpecType = specType
        };
        device.ApplyLegacyDefaults();
        device.ApplySpec(Parse(KeySpec(keys)));
        return device;
    }

    [Fact]
    public void Control_panel_with_keys_splits_into_key_cards()
    {
        var panel = Panel("urn:miot-spec-v2:device:control-panel:0000A0B1:xiaomi-agl4:1", 3);

        Assert.Equal(3, panel.Channels.Count);
        Assert.True(panel.CanSplitIntoKeyCards);
        Assert.True(panel.ShowSplitSwitchAction);
    }

    [Fact]
    public void Control_panel_without_multiple_keys_does_not_split()
    {
        var panel = Panel("urn:miot-spec-v2:device:control-panel:0000A0B1:xiaomi-agl4:1", 1);

        Assert.Single(panel.Channels);
        Assert.False(panel.CanSplitIntoKeyCards);
    }

    [Fact]
    public void Multi_key_wall_switch_still_splits()
    {
        var wallSwitch = Panel("urn:miot-spec-v2:device:switch:0000A003:yeelink:1", 2);

        Assert.True(wallSwitch.CanSplitIntoKeyCards);
    }

    [Fact]
    public void Multi_channel_outlet_does_not_split()
    {
        var strip = new MijiaDevice
        {
            Did = "9000000003",
            Name = "插排",
            CloudName = "插排",
            RoomName = "书房",
            Model = "test.plug.strip",
            SpecType = "urn:miot-spec-v2:device:outlet:0000A00A:test:1"
        };
        strip.ApplyLegacyDefaults();
        strip.ApplySpec(Parse(KeySpec(3)));

        Assert.Equal(3, strip.Channels.Count);
        Assert.False(strip.CanSplitIntoKeyCards);
    }
}
