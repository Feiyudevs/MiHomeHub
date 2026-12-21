// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.DeviceState;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 电饭煲 / 电热水壶首屏面板：状态、温度、剩余时间这些读数，
/// 以及模式、温度参数、开关与开始 / 停止动作的规格解析。
/// 这几类设备的规格各家命名和取值顺序都不一样，解析错了界面上就少一块控制。
/// </summary>
public class CookingPanelTests
{
    /// <summary>小米电饭煲：cook-mode 可写且 6 档、start-cook 要带模式入参、带剩余时间与故障值表。</summary>
    private const string CookerSpec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:cooker:00007815:test-cooker:1",
          "description": "Cooker",
          "comment": "电饭煲",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:status:00000007:test-cooker:1",
              "format": "uint8",
              "access": ["read", "notify"],
              "value-list": [
                { "value": 1, "description": "Idle", "comment": "待机中" },
                { "value": 2, "description": "Cooking", "comment": "烹饪中" },
                { "value": 3, "description": "Scheduled Cooking", "comment": "预约烹饪中" },
                { "value": 4, "description": "Keeping Warm", "comment": "保温中" },
                { "value": 5, "description": "Device Error", "comment": "设备故障" },
                { "value": 7, "description": "Cooking Completed", "comment": "烹饪已完成" }
              ],
              "comment": "工作状态"
            },
            {
              "iid": 2,
              "type": "urn:miot-spec-v2:property:fault:00000009:test-cooker:1",
              "format": "uint8",
              "access": ["read", "notify"],
              "value-list": [
                { "value": 0, "description": "No Faults", "comment": "无故障" },
                { "value": 2, "description": "No Pan", "comment": "无内胆" }
              ],
              "comment": "设备故障"
            },
            {
              "iid": 7,
              "type": "urn:miot-spec-v2:property:left-time:0000003C:test-cooker:1",
              "format": "uint16",
              "access": ["read", "notify"],
              "unit": "minutes",
              "value-range": [0, 1440, 1],
              "comment": "剩余时间"
            },
            {
              "iid": 21,
              "type": "urn:miot-spec-v2:property:cook-mode:00000037:test-cooker:1",
              "format": "uint8",
              "access": ["read", "notify", "write"],
              "value-list": [
                { "value": 0, "description": "Fine Cook", "comment": "精华饭" },
                { "value": 1, "description": "Quick Cook", "comment": "快煮饭" },
                { "value": 2, "description": "Multigrain Rice", "comment": "杂粮饭" },
                { "value": 3, "description": "Cook Congee", "comment": "白米粥" },
                { "value": 4, "description": "Delicious Soup", "comment": "美味汤" },
                { "value": 8, "description": "Soup", "comment": "炖汤" }
              ],
              "comment": "烹饪模式"
            },
            {
              "iid": 22,
              "type": "urn:miot-spec-v2:property:texture:00000214:test-cooker:1",
              "format": "uint8",
              "access": ["read", "write", "notify"],
              "value-list": [
                { "value": 0, "description": "Soft", "comment": "软" },
                { "value": 1, "description": "Middle", "comment": "中" },
                { "value": 2, "description": "Hard", "comment": "硬" }
              ],
              "comment": "口感"
            }
          ],
          "actions": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:action:start-cook:00002806:test-cooker:1",
              "in": [21],
              "out": [],
              "description": "Start Cook",
              "comment": "开始烹饪"
            },
            {
              "iid": 2,
              "type": "urn:miot-spec-v2:action:cancel-cooking:00002807:test-cooker:1",
              "in": [],
              "out": [],
              "description": "Cancel Cooking",
              "comment": "停止烹饪"
            }
          ]
        }
      ]
    }
    """;

    /// <summary>标准电热水壶模板：mode 枚举三档、start-cook 带五个入参、除氯与速冷是 bool 开关。</summary>
    private const string KettleSpec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:kettle:00007813:test-kettle:1",
          "description": "Kettle",
          "comment": "电热水壶",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:on:00000006:test-kettle:1",
              "format": "bool",
              "access": ["read", "write", "notify"],
              "comment": "开关"
            },
            {
              "iid": 2,
              "type": "urn:miot-spec-v2:property:status:00000007:test-kettle:1",
              "format": "uint8",
              "access": ["read", "notify"],
              "value-list": [
                { "value": 0, "description": "Idle", "comment": "待机中" },
                { "value": 1, "description": "Heating", "comment": "加热中" },
                { "value": 2, "description": "Boiling", "comment": "沸腾中" },
                { "value": 3, "description": "Cooling Down", "comment": "降温中" },
                { "value": 4, "description": "Keep Warm", "comment": "定温中" }
              ],
              "comment": "工作状态"
            },
            {
              "iid": 3,
              "type": "urn:miot-spec-v2:property:temperature:00000020:test-kettle:1",
              "format": "float",
              "access": ["read", "notify"],
              "unit": "celsius",
              "value-range": [-30, 100, 1],
              "comment": "当前水温"
            },
            {
              "iid": 4,
              "type": "urn:miot-spec-v2:property:target-temperature:00000021:test-kettle:1",
              "format": "uint8",
              "access": ["read", "write", "notify"],
              "unit": "celsius",
              "value-range": [40, 99, 1],
              "comment": "加热温度"
            },
            {
              "iid": 5,
              "type": "urn:miot-spec-v2:property:keep-warm-temperature:0000002E:test-kettle:1",
              "format": "uint8",
              "access": ["read", "write", "notify"],
              "unit": "celsius",
              "value-range": [40, 90, 1],
              "comment": "保温温度"
            },
            {
              "iid": 6,
              "type": "urn:miot-spec-v2:property:auto-keep-warm:0000002B:test-kettle:1",
              "format": "bool",
              "access": ["read", "write", "notify"],
              "comment": "自动保温"
            },
            {
              "iid": 7,
              "type": "urn:miot-spec-v2:property:dechlorination:0000002C:test-kettle:1",
              "format": "bool",
              "access": ["read", "write", "notify"],
              "comment": "除氯开关"
            },
            {
              "iid": 8,
              "type": "urn:miot-spec-v2:property:rapid-cooling:0000002D:test-kettle:1",
              "format": "bool",
              "access": ["read", "write", "notify"],
              "comment": "快速降温"
            },
            {
              "iid": 9,
              "type": "urn:miot-spec-v2:property:mode:00000008:test-kettle:1",
              "format": "uint8",
              "access": ["read", "write", "notify"],
              "value-list": [
                { "value": 0, "description": "Tap Water", "comment": "自来水" },
                { "value": 1, "description": "Purified Water", "comment": "纯净水" },
                { "value": 2, "description": "Cooled Boiled Water", "comment": "凉白开" }
              ],
              "comment": "水质模式"
            }
          ],
          "actions": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:action:start-cook:00002806:test-kettle:1",
              "in": [4, 6, 5, 7, 8],
              "out": [],
              "description": "Start Cook",
              "comment": "开始烹饪"
            },
            {
              "iid": 2,
              "type": "urn:miot-spec-v2:action:cancel-cooking:00002807:test-kettle:1",
              "in": [],
              "out": [],
              "description": "Cancel Cooking",
              "comment": "停止加热"
            }
          ]
        }
      ]
    }
    """;

    /// <summary>水壶机型：启动动作要带一个字符串 mode-id，模式字段只读；水质模式在 mode。</summary>
    private const string ModeIdKettleSpec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:kettle:00007813:test-mek:2",
          "description": "Kettle",
          "comment": "电热水壶",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:status:00000007:test-mek:2",
              "format": "uint8",
              "access": ["read", "notify"],
              "value-list": [
                { "value": 0, "description": "Idle", "comment": "待机中" },
                { "value": 1, "description": "Heating", "comment": "加热中" }
              ],
              "comment": "工作状态"
            },
            {
              "iid": 4,
              "type": "urn:miot-spec-v2:property:target-temperature:00000021:test-mek:2",
              "format": "uint8",
              "access": ["read", "write", "notify"],
              "unit": "celsius",
              "value-range": [40, 100, 1],
              "comment": "加热温度"
            },
            {
              "iid": 7,
              "type": "urn:miot-spec-v2:property:auto-keep-warm:0000002B:test-mek:2",
              "format": "bool",
              "access": ["read", "write", "notify"],
              "comment": "自动保温"
            },
            {
              "iid": 8,
              "type": "urn:miot-spec-v2:property:keep-warm-temperature:0000002E:test-mek:2",
              "format": "uint8",
              "access": ["read", "write", "notify"],
              "unit": "celsius",
              "value-range": [40, 90, 1],
              "comment": "保温温度"
            },
            {
              "iid": 17,
              "type": "urn:miot-spec-v2:property:mode-id:00000008:test-mek:2",
              "format": "string",
              "access": ["read", "write", "notify"],
              "comment": "模式id"
            }
          ],
          "actions": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:action:start-cook:00002806:test-mek:2",
              "in": [17, 4, 7, 8],
              "out": [],
              "description": "Start Cook",
              "comment": "开始烹饪"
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

    private static Dictionary<(string Did, int Siid, int Piid), object?> Map(params (int Siid, int Piid, object? Value)[] items)
    {
        var map = new Dictionary<(string, int, int), object?>();
        foreach (var (s, p, v) in items) map[("dev.1", s, p)] = v;
        return map;
    }

    [Fact]
    public void Cooker_StatusModeAndActionsOnPanel()
    {
        var d = Parse(CookerSpec, "urn:miot-spec-v2:device:cooker:0000A00B:test-cooker:1");
        var schema = d.CookingSchema;

        Assert.True(d.HasCookingPanel);
        Assert.NotNull(schema);
        Assert.False(schema!.IsKettle);

        // 状态 / 故障 / 剩余时间
        Assert.True(schema.HasStatus);
        Assert.Equal(6, schema.StatusOptions.Count);
        Assert.True(schema.HasFault);
        Assert.True(schema.HasLeftTime);
        Assert.Equal("分钟", schema.LeftTimeUnit);

        // 烹饪模式 6 档：一行放不下，收成下拉
        Assert.True(schema.HasModes);
        Assert.Equal(6, schema.Modes.Count);
        Assert.True(schema.ModeWritable);
        Assert.True(schema.ModeUsePicker);
        Assert.False(schema.ModeUseButtons);
        Assert.Equal("烹饪模式", schema.ModeTitle);
        // 默认选中第一档
        Assert.Equal(0, d.CookingMode);
        Assert.True(schema.Modes[0].IsSelected);

        // 开始 / 停止：start-cook 带 cook-mode 入参也要能出来
        Assert.True(schema.HasStart);
        Assert.Equal(1, schema.StartAiid);
        Assert.Equal(new[] { 21 }, schema.StartInputs);
        Assert.Equal("开始烹饪", schema.StartLabel);
        Assert.True(schema.HasCancel);
        Assert.Equal(2, schema.CancelAiid);
        Assert.Equal("停止烹饪", schema.CancelLabel);

        // 已覆盖的属性与动作不再进高级设置 / 动作格
        var spec = d.Spec!;
        Assert.True(schema.Covers(spec.FindProp(2, 1)!));
        Assert.True(schema.Covers(spec.FindProp(2, 21)!));
        Assert.False(schema.Covers(spec.FindProp(2, 22)!)); // 口感留在高级设置
        Assert.True(schema.CoversAction(spec.Actions.First(a => a.Aiid == 1)));
        Assert.True(schema.CoversAction(spec.Actions.First(a => a.Aiid == 2)));
    }

    [Fact]
    public void Cooker_StatesAppliedToPanel()
    {
        var d = Parse(CookerSpec, "urn:miot-spec-v2:device:cooker:0000A00B:test-cooker:1");

        d.ApplyCookingStates(Map((2, 1, 2), (2, 2, 0), (2, 7, 45), (2, 21, 3)));
        Assert.Equal("烹饪中", d.CookingStatusText);
        Assert.True(d.HasCookingStatusText);
        Assert.True(d.CookingIsActive);
        Assert.Equal("", d.CookingFaultText);
        Assert.False(d.HasCookingFault);
        Assert.Equal("剩余 45 分钟", d.CookingLeftTimeText);
        Assert.True(d.HasCookingLeftTime);
        Assert.Equal(3, d.CookingMode);
        Assert.True(d.CookingSchema!.Modes.First(o => o.Value == 3).IsSelected);

        // 故障 / 保温 / 完成状态
        d.ApplyCookingStates(Map((2, 1, 4), (2, 2, 2), (2, 7, 90)));
        Assert.Equal("保温中", d.CookingStatusText);
        Assert.True(d.CookingIsActive);
        Assert.Equal("故障：无内胆", d.CookingFaultText);
        Assert.True(d.HasCookingFault);
        Assert.Equal("剩余 1 小时 30 分钟", d.CookingLeftTimeText);

        d.ApplyCookingStates(Map((2, 1, 7), (2, 2, 0), (2, 7, 0)));
        Assert.Equal("烹饪已完成", d.CookingStatusText);
        Assert.False(d.CookingIsActive);
        Assert.False(d.HasCookingLeftTime);
        Assert.Equal("", d.CookingFaultText);
    }

    [Fact]
    public void Kettle_TempTogglesAndStartInputs()
    {
        var d = Parse(KettleSpec, "urn:miot-spec-v2:device:kettle:0000A009:test-kettle:1");
        var schema = d.CookingSchema;

        Assert.True(d.HasCookingPanel);
        Assert.NotNull(schema);
        Assert.True(schema!.IsKettle);

        Assert.True(schema.HasStatus);
        Assert.True(schema.HasTemp);
        Assert.Equal("当前水温", schema.TempLabel);

        // 目标水温 / 保温温度按规格量程走
        Assert.True(schema.HasTargetTemp);
        Assert.Equal(40, schema.TargetTempMin);
        Assert.Equal(99, schema.TargetTempMax);
        Assert.Equal("目标水温", schema.TargetTempLabel);
        Assert.Equal(99, d.CookingTargetTemp); // 默认 100 超出上限被夹回 99

        Assert.True(schema.HasKeepWarmTemp);
        Assert.Equal(40, schema.KeepWarmTempMin);
        Assert.Equal(90, schema.KeepWarmTempMax);
        Assert.Equal(55, d.CookingKeepWarmTemp);

        // 开关：自动保温 / 除氯 / 快速降温；整机 on 不重复
        Assert.Equal(new[] { "auto-keep-warm", "dechlorination", "rapid-cooling" },
            schema.Toggles.Select(t => t.Name).ToArray());
        Assert.Equal("除氯开关", schema.Toggles[1].Label);

        // 水质模式三档：分段按钮
        Assert.True(schema.HasModes);
        Assert.Equal(3, schema.Modes.Count);
        Assert.True(schema.ModeUseButtons);
        Assert.Equal("模式", schema.ModeTitle);
        Assert.True(schema.ModeWritable);

        // 启动动作五个入参全都能填上；水壶的「开始烹饪」文案改成「开始烧水」
        Assert.True(schema.HasStart);
        Assert.Equal(new[] { 4, 6, 5, 7, 8 }, schema.StartInputs);
        Assert.Equal("开始烧水", schema.StartLabel);
        Assert.True(schema.HasCancel);
        Assert.Equal("停止加热", schema.CancelLabel);

        d.ApplyCookingStates(Map((2, 2, 4), (2, 3, 48.5), (2, 4, 85), (2, 5, 60),
            (2, 6, true), (2, 7, false), (2, 8, true)));
        Assert.Equal("定温中", d.CookingStatusText);
        Assert.True(d.CookingIsActive);
        Assert.Equal("48.5℃", d.CookingTempText);
        Assert.True(d.HasCookingTemp);
        Assert.Equal(85, d.CookingTargetTemp);
        Assert.Equal(60, d.CookingKeepWarmTemp);
        Assert.True(schema.Toggles[0].IsOn);
        Assert.False(schema.Toggles[1].IsOn);
        Assert.True(schema.Toggles[2].IsOn);
    }

    [Fact]
    public void Kettle_ModeIdInputCanBeFilled()
    {
        var d = Parse(ModeIdKettleSpec, "urn:miot-spec-v2:device:kettle:0000A009:test-mek:2");
        var schema = d.CookingSchema;

        Assert.NotNull(schema);
        Assert.True(schema!.HasStart);
        Assert.Equal(new[] { 17, 4, 7, 8 }, schema.StartInputs);

        d.ApplyCookingStates(Map((2, 17, "1"), (2, 4, 70), (2, 7, true), (2, 8, 55)));
        Assert.Equal("1", d.CookingModeId);
        Assert.Equal(70, d.CookingTargetTemp);
        Assert.Equal(55, d.CookingKeepWarmTemp);
        Assert.True(schema.Toggles.Single(t => t.Name == "auto-keep-warm").IsOn);

        // mode-id 也要轮询，否则启动时带不回原值
        Assert.Contains((2, 17), schema.PollKeys());
    }

    [Fact]
    public void Cooking_StatusAndLeftTimeAlwaysPolled_ModeOnlyWhenDrawerOpen()
    {
        var d = Parse(CookerSpec, "urn:miot-spec-v2:device:cooker:0000A00B:test-cooker:1");

        // 工作完成提醒要靠状态与剩余时间：抽屉关着也要每拍读这两项
        var closed = DeviceStateReader.BuildQuery(new[] { d }, null, includeMetrics: false, now: 1000);
        Assert.Contains(("dev.1", 2, 1), closed); // 状态
        Assert.Contains(("dev.1", 2, 7), closed); // 剩余时间
        Assert.DoesNotContain(("dev.1", 2, 21), closed); // 烹饪模式仍只在抽屉打开时读

        var open = DeviceStateReader.BuildQuery(new[] { d }, d, includeMetrics: false, now: 1000);
        Assert.Contains(("dev.1", 2, 1), open);  // 状态
        Assert.Contains(("dev.1", 2, 7), open);  // 剩余时间
        Assert.Contains(("dev.1", 2, 21), open); // 烹饪模式
    }

    [Fact]
    public void PlainDevice_HasNoCookingPanel()
    {
        var spec = DeviceSpecService.ParseRoot(JsonDocument.Parse("""
        {
          "services": [
            {
              "iid": 2,
              "type": "urn:miot-spec-v2:service:light:00007802:test-light:1",
              "properties": [
                {
                  "iid": 1,
                  "type": "urn:miot-spec-v2:property:on:00000006:test-light:1",
                  "format": "bool",
                  "access": ["read", "write"]
                }
              ]
            }
          ]
        }
        """).RootElement);
        var d = new MijiaDevice { Did = "light.1", SpecType = "urn:miot-spec-v2:device:light:0000A001:test-light:1", IsOnline = true };
        d.ApplyLegacyDefaults();
        d.ApplySpec(spec);

        Assert.False(d.HasCookingPanel);
        Assert.Null(d.CookingSchema);
    }
}