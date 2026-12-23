// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using MiHomeHub.Models;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 电暖器 / 暖风机（标准 heater 服务）首屏面板：目标温度加减与模式。
/// 米家踢脚线电暖器 E（zhimi.heater.ma3）就是这套规格：设定温度 16–28℃ + Auto / LL / HH 三档。
/// </summary>
public class HeaterPanelTests
{
    private const string BaseboardHeaterSpec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:heater:0000782E:zhimi-ma3:1",
          "description": "Heater",
          "comment": "电暖器",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:on:00000006:zhimi-ma3:1",
              "format": "bool",
              "access": ["read", "write", "notify"],
              "comment": "开关"
            },
            {
              "iid": 5,
              "type": "urn:miot-spec-v2:property:target-temperature:00000021:zhimi-ma3:1",
              "description": "Target Temperature",
              "format": "float",
              "access": ["read", "write", "notify"],
              "unit": "celsius",
              "value-range": [16, 28, 1],
              "comment": "设定温度"
            },
            {
              "iid": 6,
              "type": "urn:miot-spec-v2:property:mode:00000008:zhimi-ma3:1",
              "description": "Mode",
              "format": "uint8",
              "access": ["read", "write", "notify"],
              "value-list": [
                { "value": 0, "description": "Auto", "comment": "Auto" },
                { "value": 1, "description": "LL Mode", "comment": "LL Mode" },
                { "value": 2, "description": "HH Mode", "comment": "HH Mode" }
              ],
              "comment": "模式"
            }
          ]
        },
        {
          "iid": 4,
          "type": "urn:miot-spec-v2:service:environment:0000780A:zhimi-ma3:1",
          "description": "Environment",
          "comment": "环境参数",
          "properties": [
            {
              "iid": 7,
              "type": "urn:miot-spec-v2:property:temperature:00000020:zhimi-ma3:1",
              "format": "float",
              "access": ["read", "notify"],
              "unit": "celsius",
              "value-range": [-30, 100, 0.1],
              "comment": "温度"
            }
          ]
        }
      ]
    }
    """;

    private static MijiaDevice Parse(string json, string specType)
    {
        var spec = DeviceSpecService.ParseRoot(JsonDocument.Parse(json).RootElement);
        var d = new MijiaDevice
        {
            Did = "dev.1",
            SpecType = specType,
            IsOnline = true,
        };
        d.ApplyLegacyDefaults();
        d.ApplySpec(spec);
        return d;
    }

    [Fact]
    public void BaseboardHeater_TargetTempAndModesOnPanel()
    {
        var d = Parse(BaseboardHeaterSpec, "urn:miot-spec-v2:device:heater:0000A01A:zhimi-ma3:1");
        var schema = d.HeaterSchema;

        Assert.True(d.IsHeater);
        Assert.True(d.HasHeaterPanel);
        Assert.NotNull(schema);
        Assert.True(schema!.HasTargetTemp);
        Assert.Equal(2, schema.TempSiid);
        Assert.Equal(5, schema.TempPiid);
        Assert.Equal(16, schema.TempMin);
        Assert.Equal(28, schema.TempMax);
        Assert.Equal(1, schema.TempStep);

        Assert.True(schema.HasModes);
        Assert.Equal(2, schema.ModeSiid);
        Assert.Equal(6, schema.ModePiid);
        Assert.Equal(3, schema.Modes.Count);
        Assert.True(schema.ModeUseButtons);
        Assert.False(schema.ModeUsePicker);
        Assert.Equal(new[] { "低功率", "高功率" }, new[] { schema.Modes[1].Label, schema.Modes[2].Label });

        // 默认值落在 16–28 内，不该被挪走
        Assert.Equal(22, d.HeaterTargetTemp);
    }

    [Fact]
    public void BaseboardHeater_StatesReadBackToPanel()
    {
        var d = Parse(BaseboardHeaterSpec, "urn:miot-spec-v2:device:heater:0000A01A:zhimi-ma3:1");
        d.ApplyHeaterStates(new Dictionary<(string, int, int), object?>
        {
            [("dev.1", 2, 5)] = 26.0,
            [("dev.1", 2, 6)] = 2,
        });

        Assert.Equal(26, d.HeaterTargetTemp);
        Assert.Equal(2, d.HeaterMode);
        Assert.True(d.HeaterSchema!.Modes[2].IsSelected);
        Assert.False(d.HeaterSchema.Modes[0].IsSelected);
    }

    [Fact]
    public void BaseboardHeater_PanelCoversSpecProps()
    {
        var d = Parse(BaseboardHeaterSpec, "urn:miot-spec-v2:device:heater:0000A01A:zhimi-ma3:1");
        var schema = d.HeaterSchema!;

        var temp = d.Spec!.FindProp(2, 5)!;
        var mode = d.Spec.FindProp(2, 6)!;
        var envTemp = d.Spec.FindProp(4, 7)!;

        Assert.True(schema.Covers(temp));
        Assert.True(schema.Covers(mode));
        // 室温只读属性不归首屏面板管，仍在顶部读数里
        Assert.False(schema.Covers(envTemp));
    }
}