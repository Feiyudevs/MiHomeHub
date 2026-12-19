// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using System.Text.Json.Nodes;
using MiHomeHub.Models;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 多开开关在「添加动作 / 触发条件」里的键名：几路在规格里都叫「开关」，
/// 不带键名时场景里分不清动的是哪一键。
/// </summary>
public class DeviceActionKeyTests
{
    /// <summary>三开墙开：三路描述都写成「开关」，只能靠补路序分辨。</summary>
    private const string ThreeKeySpec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:switch:0000780D:test:1",
          "comment": "开关",
          "properties": [
            { "iid": 1, "type": "urn:miot-spec-v2:property:on:00000006:test:1",
              "comment": "开关", "format": "bool", "access": ["read", "write"] }
          ]
        },
        {
          "iid": 3,
          "type": "urn:miot-spec-v2:service:switch:0000780D:test:1",
          "comment": "开关",
          "properties": [
            { "iid": 1, "type": "urn:miot-spec-v2:property:on:00000006:test:1",
              "comment": "开关", "format": "bool", "access": ["read", "write"] }
          ]
        },
        {
          "iid": 4,
          "type": "urn:miot-spec-v2:service:switch:0000780D:test:1",
          "comment": "开关",
          "properties": [
            { "iid": 1, "type": "urn:miot-spec-v2:property:on:00000006:test:1",
              "comment": "开关", "format": "bool", "access": ["read", "write"] }
          ]
        }
      ]
    }
    """;

    /// <summary>双键墙开：两路各有出厂键名「左键 / 右键」。</summary>
    private const string LeftRightSpec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:switch:0000780D:test:1",
          "comment": "左键",
          "properties": [
            { "iid": 1, "type": "urn:miot-spec-v2:property:on:00000006:test:1",
              "comment": "左键开关", "format": "bool", "access": ["read", "write"] }
          ]
        },
        {
          "iid": 3,
          "type": "urn:miot-spec-v2:service:switch:0000780D:test:1",
          "comment": "右键",
          "properties": [
            { "iid": 1, "type": "urn:miot-spec-v2:property:on:00000006:test:1",
              "comment": "右键开关", "format": "bool", "access": ["read", "write"] }
          ]
        }
      ]
    }
    """;

    /// <summary>单键开关：只有一路 on，不存在「哪一键」的问题。</summary>
    private const string SingleKeySpec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:switch:0000780D:test:1",
          "comment": "开关",
          "properties": [
            { "iid": 1, "type": "urn:miot-spec-v2:property:on:00000006:test:1",
              "comment": "开关", "format": "bool", "access": ["read", "write"] }
          ]
        }
      ]
    }
    """;

    /// <summary>第三方插座：主开关、充电保护、指示灯、循环几个服务的可写布尔属性都译成「开关」。</summary>
    private const string PlugMultiSwitchSpec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:switch:0000780D:test:1",
          "comment": "Switch",
          "properties": [
            { "iid": 1, "type": "urn:miot-spec-v2:property:on:00000006:test:1",
              "comment": "开关", "format": "bool", "access": ["read", "write"] }
          ]
        },
        {
          "iid": 4,
          "type": "urn:miot-spec-v2:service:charging-protection:0000780D:test:1",
          "comment": "Charging Protection",
          "properties": [
            { "iid": 1, "type": "urn:miot-spec-v2:property:on:00000006:test:1",
              "comment": "开关", "format": "bool", "access": ["read", "write"] }
          ]
        },
        {
          "iid": 13,
          "type": "urn:miot-spec-v2:service:indicator-light:0000780D:test:1",
          "comment": "Indicator Light",
          "properties": [
            { "iid": 1, "type": "urn:miot-spec-v2:property:on:00000006:test:1",
              "comment": "开关", "format": "bool", "access": ["read", "write"] }
          ]
        },
        {
          "iid": 5,
          "type": "urn:miot-spec-v2:service:cycle:0000780D:test:1",
          "comment": "Cycle",
          "properties": [
            { "iid": 1, "type": "urn:miot-spec-v2:property:on:00000006:test:1",
              "comment": "开关", "format": "bool", "access": ["read", "write"] }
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

    private static MijiaDevice Switch(string did, string name)
    {
        var device = new MijiaDevice { Did = did, Name = name, CloudName = name };
        device.ApplyLegacyDefaults();
        return device;
    }

    [Fact]
    public void Same_named_channels_get_route_index()
    {
        var device = Switch("1000101", "三开开关");
        var spec = Parse(ThreeKeySpec);
        device.ApplySpec(spec);

        var names = DeviceActionKeys.ChannelNames(device, spec);

        Assert.Equal("开关 1", DeviceActionKeys.DisplayNameOf(names, 2, 1));
        Assert.Equal("开关 2", DeviceActionKeys.DisplayNameOf(names, 3, 1));
        Assert.Equal("开关 3", DeviceActionKeys.DisplayNameOf(names, 4, 1));
    }

    [Fact]
    public void Spec_channel_names_are_used_when_distinct()
    {
        var device = Switch("1000102", "双键开关");
        var spec = Parse(LeftRightSpec);
        device.ApplySpec(spec);

        var names = DeviceActionKeys.ChannelNames(device, spec);

        Assert.Equal("左键", DeviceActionKeys.DisplayNameOf(names, 2, 1));
        Assert.Equal("右键", DeviceActionKeys.DisplayNameOf(names, 3, 1));
    }

    [Fact]
    public void Mihome_renamed_key_wins_over_spec_name()
    {
        var device = Switch("1000103", "双键开关");
        var spec = Parse(LeftRightSpec);
        device.ApplySpec(spec);
        device.ApplyChildChannelNames(new[]
        {
            Switch("1000103.s2", "餐厅灯"),
            Switch("1000103.s3", "厨房灯")
        });

        var names = DeviceActionKeys.ChannelNames(device, spec);

        Assert.Equal("餐厅灯", DeviceActionKeys.DisplayNameOf(names, 2, 1));
        Assert.Equal("厨房灯", DeviceActionKeys.DisplayNameOf(names, 3, 1));
    }

    [Fact]
    public void Spec_names_are_still_available_before_channels_are_built()
    {
        // 规格刚取到、设备通道还没建（启动时规格解析失败，添加动作弹窗自己拉了一份）
        var device = Switch("1000104", "三开开关");
        var spec = Parse(ThreeKeySpec);

        var names = DeviceActionKeys.ChannelNames(device, spec);

        Assert.Equal("开关 2", DeviceActionKeys.DisplayNameOf(names, 3, 1));
    }

    [Fact]
    public void Single_channel_has_no_key_name()
    {
        var device = Switch("1000105", "单键开关");
        var spec = Parse(SingleKeySpec);
        device.ApplySpec(spec);

        Assert.Empty(DeviceActionKeys.ChannelNames(device, spec));
    }

    [Fact]
    public void Key_word_drops_only_the_channel_switch_suffix()
    {
        Assert.Equal("左键", DeviceActionKeys.KeyWord("左键开关"));
        Assert.Equal("总开关", DeviceActionKeys.KeyWord("总开关"));
        Assert.Equal("开关 2", DeviceActionKeys.KeyWord("开关 2"));
    }

    [Fact]
    public void Scene_action_text_names_the_key()
    {
        var prop = new SpecPropertyDef
        {
            Siid = 3,
            Piid = 1,
            Name = "on",
            Desc = "开关",
            ServiceName = "switch",
            ServiceDesc = "开关",
            Format = "bool",
            Readable = true,
            Writable = true
        };
        var node = new JsonObject { ["siid"] = 3, ["piid"] = 1, ["value"] = true };

        var item = SceneActionEditItem.Create(node, "三开开关", prop, "左键");

        Assert.Equal("左键 打开", item.ActionText);
        Assert.Equal("左键 开关", item.Title);
    }

    [Fact]
    public void Duplicate_switch_properties_are_prefixed_with_service_name()
    {
        var spec = Parse(PlugMultiSwitchSpec);

        var displays = DeviceActionKeys.WritablePropertyDisplays(spec);

        Assert.Equal("电源 开关", displays.Single(d => d.Prop.Siid == 2).Name);
        Assert.Equal("充电保护 开关", displays.Single(d => d.Prop.Siid == 4).Name);
        Assert.Equal("指示灯 开关", displays.Single(d => d.Prop.Siid == 13).Name);
        Assert.Equal("循环 开关", displays.Single(d => d.Prop.Siid == 5).Name);
        Assert.All(displays, d => Assert.True(d.Qualified));
        Assert.Equal(displays.Count, displays.Select(d => d.Name).Distinct().Count());
    }

    [Fact]
    public void Unique_property_names_are_left_alone()
    {
        var spec = Parse(SingleKeySpec);

        var displays = DeviceActionKeys.WritablePropertyDisplays(spec);

        var only = Assert.Single(displays);
        Assert.Equal("开关", only.Name);
        Assert.False(only.Qualified);
    }

    [Fact]
    public void Qualified_bool_property_keeps_its_context_in_action_text()
    {
        var prop = new SpecPropertyDef
        {
            Siid = 4,
            Piid = 1,
            Name = "on",
            Desc = "开关",
            ServiceName = "charging-protection",
            ServiceDesc = "充电保护",
            Format = "bool",
            Readable = true,
            Writable = true
        };
        var node = new JsonObject { ["siid"] = 4, ["piid"] = 1, ["value"] = true };

        var item = SceneActionEditItem.Create(node, "暖脚插座", prop, propDisplayName: "充电保护 开关");

        Assert.Equal("充电保护 打开", item.ActionText);
        Assert.Equal("充电保护 开关", item.Title);

        var timer = new HomeTimerAction
        {
            Did = "1000107",
            DeviceName = "暖脚插座",
            Siid = 4,
            Piid = 1,
            PropName = "充电保护 开关",
            Kind = "bool",
            BoolValue = false
        };
        Assert.Equal("充电保护 关闭", timer.ActionText);
    }

    [Fact]
    public void Timer_action_text_names_the_key()
    {
        var action = new HomeTimerAction
        {
            Did = "1000106",
            DeviceName = "三开开关",
            Siid = 3,
            Piid = 1,
            PropName = "开关",
            KeyName = "左键",
            Kind = "bool",
            BoolValue = true
        };

        Assert.Equal("左键 打开", action.ActionText);
        Assert.Equal("三开开关 左键 打开", action.SummaryText);
    }
}

