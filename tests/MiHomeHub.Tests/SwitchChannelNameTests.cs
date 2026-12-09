// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Linq;
using System.Text.Json;
using MiHomeHub.Models;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 多键开关每一路的名字：用户在米家里改过键名时，名字在 .sN 子设备名里（「餐厅灯」），
/// 规格里只有「左键 / 右键」。贴错的表现是按键墙、灯具归类一律显示出厂键名，只能靠这类断言钉住。
/// </summary>
public class SwitchChannelNameTests
{
    /// <summary>两键墙开：siid 2 / 3 各一个可写 on，描述分别是 Left / Right（规格站的写法）。</summary>
    private const string TwoKeySpec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:switch:0000780D:yeelink-ylsw5:1",
          "description": "Left Switch Service",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:on:00000006:yeelink-ylsw5:1",
              "description": "Switch Status",
              "format": "bool",
              "access": ["read", "write"]
            }
          ]
        },
        {
          "iid": 3,
          "type": "urn:miot-spec-v2:service:switch:0000780D:yeelink-ylsw5:1",
          "description": "Right Switch Service",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:on:00000006:yeelink-ylsw5:1",
              "description": "Switch Status",
              "format": "bool",
              "access": ["read", "write"]
            }
          ]
        }
      ]
    }
    """;

    /// <summary>同一份规格，但两路描述都写成「开关」：只能靠补路序分辨。</summary>
    private const string SameNameSpec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:switch:0000780D:test:1",
          "comment": "开关",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:on:00000006:test:1",
              "comment": "开关",
              "format": "bool",
              "access": ["read", "write"]
            }
          ]
        },
        {
          "iid": 3,
          "type": "urn:miot-spec-v2:service:switch:0000780D:test:1",
          "comment": "开关",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:on:00000006:test:1",
              "comment": "开关",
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

    private static MijiaDevice Switch(string did, string name)
    {
        var device = new MijiaDevice { Did = did, Name = name, CloudName = name };
        device.ApplyLegacyDefaults();
        return device;
    }

    private static MijiaDevice Key(string parentDid, int siid, string cloudName)
    {
        var child = Switch($"{parentDid}.s{siid}", cloudName);
        return child;
    }

    [Fact]
    public void Renamed_keys_show_mihome_names_after_spec()
    {
        var parent = Switch("1131844062", "餐厅双键");
        parent.ApplySpec(Parse(TwoKeySpec));
        parent.ApplyChildChannelNames(new[] { Key("1131844062", 2, "餐厅灯"), Key("1131844062", 3, "厨房灯") });

        Assert.Equal(new[] { "餐厅灯", "厨房灯" }, parent.Channels.Select(c => c.DisplayName));
    }

    [Fact]
    public void Renamed_keys_survive_late_spec_parsing()
    {
        var parent = Switch("1131844062", "餐厅双键");
        // 启动时先铺缓存设备：子设备名先到，规格晚一步才解析
        parent.ApplyChildChannelNames(new[] { Key("1131844062", 2, "餐厅灯"), Key("1131844062", 3, "厨房灯") });
        parent.ApplySpec(Parse(TwoKeySpec));

        Assert.Equal(new[] { "餐厅灯", "厨房灯" }, parent.Channels.Select(c => c.DisplayName));
    }

    [Fact]
    public void Default_child_names_drop_parent_suffix()
    {
        var parent = Switch("1135187199", "主卧双开");
        parent.ApplySpec(Parse(TwoKeySpec));
        parent.ApplyChildChannelNames(new[] { Key("1135187199", 2, "左键-主卧双开"), Key("1135187199", 3, "右键-主卧双开") });

        Assert.Equal(new[] { "左键", "右键" }, parent.Channels.Select(c => c.DisplayName));
    }

    [Fact]
    public void Child_name_equal_to_parent_falls_back_to_spec()
    {
        var parent = Switch("1135187199", "主卧双开");
        parent.ApplySpec(Parse(TwoKeySpec));
        parent.ApplyChildChannelNames(new[] { Key("1135187199", 2, "主卧双开") });

        // 子设备名就是父设备名：这一路没起过名，按键墙留给规格描述（两路同名 → 补路序）
        Assert.Equal("开关 1", parent.Channels[0].DisplayName);
        Assert.Equal("开关 2", parent.Channels[1].DisplayName);
    }

    [Fact]
    public void Same_spec_names_get_channel_index_suffix()
    {
        var parent = Switch("1000001", "测试双键");
        parent.ApplySpec(Parse(SameNameSpec));

        Assert.Equal(new[] { "开关 1", "开关 2" }, parent.Channels.Select(c => c.DisplayName));
    }

    [Fact]
    public void Renamed_parent_still_strips_cloud_name()
    {
        // 本机把父设备改了名，子设备名里拼的还是云端原名：仍要能截出「左键 / 右键」
        var parent = new MijiaDevice { Did = "1135187199", Name = "走廊开关", CloudName = "主卧双开" };
        parent.ApplyLegacyDefaults();
        parent.ApplySpec(Parse(TwoKeySpec));
        parent.ApplyChildChannelNames(new[]
        {
            Key("1135187199", 2, "左键-主卧双开"),
            Key("1135187199", 3, "右键-主卧双开")
        });

        Assert.Equal(new[] { "左键", "右键" }, parent.Channels.Select(c => c.DisplayName));
    }

    [Fact]
    public void Child_names_need_did_parsed_first()
    {
        var parent = Switch("1135639203", "Yeelight 智能开关（双键）");
        parent.ApplySpec(Parse(TwoKeySpec));

        // 云端清单刚反序列化出来的子设备没拆 did（ChannelSiid = 0）：这时贴不上，必须先 ApplyLegacyDefaults
        var raw = new MijiaDevice { Did = "1135639203.s2", Name = "左键吧", CloudName = "左键吧" };
        Assert.False(parent.ApplyChildChannelNames(new[] { raw }));
        Assert.Equal("开关 1", parent.Channels[0].DisplayName);

        raw.ApplyLegacyDefaults();
        Assert.True(parent.ApplyChildChannelNames(new[] { raw }));
        Assert.Equal("左键吧", parent.Channels[0].DisplayName);
    }
}
