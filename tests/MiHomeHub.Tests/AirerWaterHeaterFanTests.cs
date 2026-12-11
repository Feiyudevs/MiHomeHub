// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using MiHomeHub.Models;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 晾衣架升降、热水器目标水温、风扇灯风速三块首屏面板的规格解析。
/// 这三块的坑都在「大类认不出」和「取值顺序各型号不同」上，解析错了界面上就是一个都没有。
/// </summary>
public class AirerWaterHeaterFanTests
{
    /// <summary>常见晾衣架写法：0 暂停 / 1 上升 / 2 下降，位置只有上 / 中 / 下三档。</summary>
    private const string HydAirerSpec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:airer:00007817:hyd-znlyj4:1",
          "properties": [
            {
              "iid": 2,
              "type": "urn:miot-spec-v2:property:motor-control:00000038:hyd-znlyj4:1",
              "format": "uint8",
              "access": ["write"],
              "value-list": [
                { "value": 0, "description": "Pause", "comment": "暂停" },
                { "value": 1, "description": "Up", "comment": "上升" },
                { "value": 2, "description": "Down", "comment": "下降" }
              ]
            },
            {
              "iid": 3,
              "type": "urn:miot-spec-v2:property:current-position:00000039:hyd-znlyj4:1",
              "format": "uint8",
              "access": ["read", "notify"],
              "value-range": [0, 2, 1]
            }
          ]
        },
        {
          "iid": 3,
          "type": "urn:miot-spec-v2:service:light:00007802:hyd-znlyj4:1",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:on:00000006:hyd-znlyj4:1",
              "format": "bool",
              "access": ["read", "write", "notify"]
            }
          ]
        }
      ]
    }
    """;

    /// <summary>另一批晾衣架：0 上升 / 1 下降 / 2 暂停，还带 0–100 的设定高度。</summary>
    private const string DooyaAirerSpec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:airer:00007817:dooya-mjlyj:1",
          "properties": [
            {
              "iid": 2,
              "type": "urn:miot-spec-v2:property:motor-control:00000038:dooya-mjlyj:1",
              "format": "uint8",
              "access": ["write"],
              "value-list": [
                { "value": 0, "description": "Up", "comment": "升高" },
                { "value": 1, "description": "Down", "comment": "降低" },
                { "value": 2, "description": "Pause", "comment": "暂停" }
              ]
            },
            {
              "iid": 6,
              "type": "urn:miot-spec-v2:property:target-position:0000003A:dooya-mjlyj:1",
              "format": "uint8",
              "access": ["read", "write", "notify"],
              "value-range": [0, 100, 1]
            },
            {
              "iid": 7,
              "type": "urn:miot-spec-v2:property:current-position:0000003B:dooya-mjlyj:1",
              "format": "uint8",
              "access": ["read", "notify"],
              "value-range": [0, 100, 1]
            }
          ]
        }
      ]
    }
    """;

    /// <summary>米家燃气热水器：目标水温 35–65、洗浴模式六档、当前水温。</summary>
    private const string WaterHeaterSpec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:water-heater:0000783E:zimi-h01:1",
          "properties": [
            {
              "iid": 2,
              "type": "urn:miot-spec-v2:property:target-temperature:00000021:zimi-h01:1",
              "format": "uint8",
              "access": ["read", "write", "notify"],
              "value-range": [35, 65, 1]
            },
            {
              "iid": 3,
              "type": "urn:miot-spec-v2:property:temperature:00000020:zimi-h01:1",
              "format": "int8",
              "access": ["read", "notify"],
              "value-range": [-30, 100, 1]
            },
            {
              "iid": 4,
              "type": "urn:miot-spec-v2:property:mode:00000008:zimi-h01:1",
              "format": "uint8",
              "access": ["read", "write", "notify"],
              "value-list": [
                { "value": 0, "description": "Custom", "comment": "自定义" },
                { "value": 1, "description": "AI", "comment": "AI控温" },
                { "value": 2, "description": "Comfort", "comment": "舒适洗" }
              ]
            },
            {
              "iid": 6,
              "type": "urn:miot-spec-v2:property:on:00000006:zimi-h01:1",
              "format": "bool",
              "access": ["read", "write", "notify"]
            }
          ]
        }
      ]
    }
    """;

    /// <summary>风扇灯：大类是 light，风扇在这块独立服务里（风速 / 开关 / 模式）。</summary>
    private const string FanLightSpec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:light:00007802:opple-fanlight:2",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:on:00000006:opple-fanlight:2",
              "format": "bool",
              "access": ["read", "write"]
            },
            {
              "iid": 3,
              "type": "urn:miot-spec-v2:property:brightness:0000000C:opple-fanlight:2",
              "format": "uint8",
              "access": ["read", "write"],
              "value-range": [1, 100, 1]
            },
            {
              "iid": 4,
              "type": "urn:miot-spec-v2:property:color-temperature:0000000D:opple-fanlight:2",
              "format": "uint32",
              "access": ["read", "write"],
              "value-range": [2700, 6500, 1]
            }
          ]
        },
        {
          "iid": 3,
          "type": "urn:miot-spec-v2:service:fan:0000780B:opple-fanlight:2",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:on:00000006:opple-fanlight:2",
              "format": "bool",
              "access": ["read", "write", "notify"]
            },
            {
              "iid": 2,
              "type": "urn:miot-spec-v2:property:fan-level:00000010:opple-fanlight:2",
              "format": "uint8",
              "access": ["read", "write", "notify"],
              "value-list": [
                { "value": 1, "description": "Level 1", "comment": "1档" },
                { "value": 2, "description": "Level 2", "comment": "2档" },
                { "value": 3, "description": "Level 3", "comment": "3档" }
              ]
            }
          ]
        }
      ]
    }
    """;

    private static MijiaDevice Parse(string json, string specType, int extraModes = 0)
    {
        if (extraModes > 0)
        {
            // 往值表末尾补几档，模拟燃气热水器六档那种一行放不下的情况
            static string Entry(int v) =>
                $"{{ \"value\": {v}, \"description\": \"Mode{v}\", \"comment\": \"模式{v}\" }}";
            var extra = string.Join(",", System.Linq.Enumerable.Range(3, extraModes).Select(Entry));
            json = json.Replace(
                """{ "value": 2, "description": "Comfort", "comment": "舒适洗" }""",
                """{ "value": 2, "description": "Comfort", "comment": "舒适洗" },""" + extra);
        }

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
    public void Airer_PauseUpDownResolvedByLabel()
    {
        var d = Parse(HydAirerSpec, "urn:miot-spec-v2:device:airer:0000A00D:hyd-znlyj4:1");
        var schema = d.AirerSchema;

        Assert.True(d.IsAirer);
        Assert.True(d.HasAirerPanel);
        Assert.NotNull(schema);
        Assert.Equal(2, schema!.MotorSiid);
        Assert.Equal(1, schema.UpValue);
        Assert.Equal(2, schema.DownValue);
        Assert.Equal(0, schema.PauseValue);

        // 只报「上 / 中 / 下」三档的型号不铺高度滑杆
        Assert.False(schema.HasPosition);
        Assert.False(d.CanSetAirerPosition);
    }

    [Fact]
    public void Airer_ValueOrderFollowsLabelsNotDefaults()
    {
        var d = Parse(DooyaAirerSpec, "urn:miot-spec-v2:device:airer:0000A00D:dooya-mjlyj:1");
        var schema = d.AirerSchema;

        Assert.NotNull(schema);
        Assert.Equal(0, schema!.UpValue);
        Assert.Equal(1, schema.DownValue);
        Assert.Equal(2, schema.PauseValue);

        Assert.True(schema.HasPosition);
        Assert.True(schema.HasTarget);
        Assert.True(d.CanSetAirerPosition);
    }

    [Fact]
    public void WaterHeater_TargetTempAndModesOnPanel()
    {
        var d = Parse(WaterHeaterSpec, "urn:miot-spec-v2:device:water-heater:0000A02A:zimi-h01:1");
        var schema = d.WaterHeaterSchema;

        Assert.True(d.IsWaterHeater);
        Assert.True(d.HasWaterHeaterPanel);
        Assert.NotNull(schema);
        Assert.True(schema!.HasTargetTemp);
        Assert.Equal(2, schema.TempSiid);
        Assert.Equal(2, schema.TempPiid);
        Assert.Equal(35, schema.TempMin);
        Assert.Equal(65, schema.TempMax);
        Assert.True(schema.HasModes);
        Assert.Equal(3, schema.Modes.Count);
        // 3 档一行放得下：仍是分段按钮
        Assert.True(schema.ModeUseButtons);
        Assert.False(schema.ModeUsePicker);

        // 默认 40℃ 落在量程内，不该被挪走
        Assert.Equal(40, d.WaterHeaterTargetTemp);
    }

    [Fact]
    public void WaterHeater_SixModesFallBackToPicker()
    {
        // 燃气热水器常见六档：一行排不下，界面上改成下拉，不再铺出参差的第二行
        var d = Parse(WaterHeaterSpec, "urn:miot-spec-v2:device:water-heater:0000A02A:zimi-h01:2",
            extraModes: 3);
        var schema = d.WaterHeaterSchema;

        Assert.NotNull(schema);
        Assert.Equal(6, schema!.Modes.Count);
        Assert.True(schema.ModeUsePicker);
        Assert.False(schema.ModeUseButtons);
        Assert.Equal(6, schema.PickerOptions.Count);
        Assert.Equal(schema.Modes[0].Value, schema.PickerOptions[0].Value);
        Assert.Equal(schema.Modes[0].Label, schema.PickerOptions[0].Label);
    }

    [Fact]
    public void FanLight_FanPanelShownAndPowerStaysLight()
    {
        var d = Parse(FanLightSpec, "urn:miot-spec-v2:device:light:0000A001:opple-fanlight:2");

        Assert.True(d.IsLight);
        Assert.True(d.HasFanPanel);
        Assert.Equal(3, d.FanSchema!.LevelSiid);
        Assert.Equal(2, d.FanSchema.LevelPiid);
        Assert.True(d.FanSchema.HasOn);
        Assert.Equal(3, d.FanSchema.OnSiid);

        // 风扇灯的整机开关要落在主灯上，风扇的开归风扇面板
        Assert.True(d.HasPower);
        Assert.Equal(2, d.PowerSiid);
        Assert.Equal(1, d.PowerPiid);

        // 灯自己的亮度 / 色温照常出面板
        Assert.True(d.ShowLightPanel);
        Assert.True(d.LightSchema!.HasBrightness);
        Assert.True(d.LightSchema.HasColorTemp);
    }

    [Fact]
    public void PlainLight_HasNoFanPanel()
    {
        var spec = DeviceSpecService.ParseRoot(JsonDocument.Parse("""
        {
          "services": [
            {
              "iid": 2,
              "type": "urn:miot-spec-v2:service:light:00007802:lemesh-wy0c15:1",
              "properties": [
                {
                  "iid": 1,
                  "type": "urn:miot-spec-v2:property:on:00000006:lemesh-wy0c15:1",
                  "format": "bool",
                  "access": ["read", "write", "notify"]
                }
              ]
            }
          ]
        }
        """).RootElement);
        var d = new MijiaDevice
        {
            Did = "light.1",
            SpecType = "urn:miot-spec-v2:device:light:0000A001:lemesh-wy0c15:1",
            IsOnline = true,
        };
        d.ApplyLegacyDefaults();
        d.ApplySpec(spec);

        Assert.False(d.HasFanPanel);
        Assert.False(d.ShowFanSchemaHint);
        Assert.Null(d.AirerSchema);
        Assert.Null(d.WaterHeaterSchema);
    }

    [Fact]
    public void LightEffects_SixChoicesFallBackToPicker()
    {
        // 灯的光效常常七八档：一行放不下就收成下拉
        var d = Parse("""
        {
          "services": [
            {
              "iid": 2,
              "type": "urn:miot-spec-v2:service:light:00007802:yeelink-mbulb:1",
              "properties": [
                {
                  "iid": 1,
                  "type": "urn:miot-spec-v2:property:on:00000006:yeelink-mbulb:1",
                  "format": "bool",
                  "access": ["read", "write", "notify"]
                },
                {
                  "iid": 2,
                  "type": "urn:miot-spec-v2:property:brightness:0000000C:yeelink-mbulb:1",
                  "format": "uint8",
                  "access": ["read", "write", "notify"],
                  "value-range": [1, 100, 1]
                },
                {
                  "iid": 5,
                  "type": "urn:miot-spec-v2:property:mode:00000008:yeelink-mbulb:1",
                  "format": "uint8",
                  "access": ["read", "write", "notify"],
                  "value-list": [
                    { "value": 0, "description": "Reading", "comment": "阅读" },
                    { "value": 1, "description": "Movie", "comment": "影院" },
                    { "value": 2, "description": "Night", "comment": "夜灯" },
                    { "value": 3, "description": "Breathe", "comment": "呼吸" },
                    { "value": 4, "description": "Flow", "comment": "流光" },
                    { "value": 5, "description": "Sunset", "comment": "日落" }
                  ]
                }
              ]
            }
          ]
        }
        """, "urn:miot-spec-v2:device:light:0000A001:yeelink-mbulb:1");

        var group = Assert.Single(d.LightSchema!.Choices);
        Assert.Equal(6, group.Options.Count);
        Assert.True(group.UsePicker);
        Assert.Equal(6, group.PickerOptions.Count);
        // 下拉项的值就是选项本身，选中后与分段按钮走同一条命令
        Assert.Same(group.Options[0], group.PickerOptions[0].Value);
        Assert.Equal("阅读", group.PickerOptions[0].Label);
    }

    [Fact]
    public void FanFiveLevels_FallBackToPicker()
    {
        var d = Parse("""
        {
          "services": [
            {
              "iid": 2,
              "type": "urn:miot-spec-v2:service:fan:0000780B:dmaker-p9:1",
              "properties": [
                {
                  "iid": 1,
                  "type": "urn:miot-spec-v2:property:on:00000006:dmaker-p9:1",
                  "format": "bool",
                  "access": ["read", "write", "notify"]
                },
                {
                  "iid": 2,
                  "type": "urn:miot-spec-v2:property:fan-level:00000010:dmaker-p9:1",
                  "format": "uint8",
                  "access": ["read", "write", "notify"],
                  "value-list": [
                    { "value": 1, "description": "Level 1", "comment": "1档" },
                    { "value": 2, "description": "Level 2", "comment": "2档" },
                    { "value": 3, "description": "Level 3", "comment": "3档" },
                    { "value": 4, "description": "Level 4", "comment": "4档" },
                    { "value": 5, "description": "Level 5", "comment": "5档" }
                  ]
                }
              ]
            }
          ]
        }
        """, "urn:miot-spec-v2:device:fan:0000A005:dmaker-p9:1");

        Assert.True(d.HasFanPanel);
        Assert.True(d.FanSchema!.LevelUsePicker);
        Assert.False(d.FanSchema.LevelUseButtons);
        Assert.Equal(5, d.FanSchema.LevelPickerOptions.Count);
    }
}
