// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// AI 自动化的触发条件要按设备自身能力挑：
/// 没有事件的设备（电脑开机卡、插座、灯）用开关状态触发，事件触发可带出参筛选，
/// 设备确实没有条件时说清原因、别把「没事件」当成「建不了」。
/// </summary>
public class AiAutomationTriggerTests
{
    /// <summary>电脑开机卡：只有一路可写开关，没有任何事件。</summary>
    private const string SwitchOnlySpec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:switch:0000780D:giot-v6oodm:1",
          "description": "Switch",
          "comment": "开关",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:on:00000006:giot-v6oodm:1",
              "description": "Switch Status",
              "comment": "开关",
              "format": "bool",
              "access": ["read", "write", "notify"]
            }
          ]
        }
      ]
    }
    """;

    /// <summary>带出参筛选的事件设备（门锁开锁：操作位置 / 锁动作）。</summary>
    private const string EventWithArgsSpec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:lock:00007820:test-lock:1",
          "description": "Lock",
          "comment": "门锁",
          "properties": [
            {
              "iid": 3,
              "type": "urn:miot-spec-v2:property:position:00000025:test-lock:1",
              "description": "Operation Position",
              "comment": "操作位置",
              "format": "uint8",
              "access": ["notify"],
              "value-list": [
                {"value": 0, "description": "Indoor", "comment": "门内"},
                {"value": 1, "description": "Outdoor", "comment": "门外"}
              ]
            }
          ],
          "events": [
            {
              "iid": 2,
              "type": "urn:miot-spec-v2:event:lock-event:0000500B:test-lock:1",
              "description": "Unlock",
              "comment": "门外开锁",
              "arguments": [3]
            }
          ]
        }
      ]
    }
    """;

    /// <summary>两键墙开：每路都叫「开关」，状态触发必须分清是哪一路。</summary>
    private const string TwoChannelSpec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:switch:0000780D:test-sw2:1",
          "comment": "左键",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:on:00000006:test-sw2:1",
              "comment": "开关",
              "format": "bool",
              "access": ["read", "write"]
            }
          ]
        },
        {
          "iid": 3,
          "type": "urn:miot-spec-v2:service:switch:0000780D:test-sw2:1",
          "comment": "右键",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:on:00000006:test-sw2:1",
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

    private static MijiaDevice Device(string name, string model) => new()
    {
        Did = "did-" + name,
        Name = name,
        RoomName = "书房",
        Model = model,
        IsOnline = true,
    };

    private static JsonValue Str(string text) => JsonValue.Create(text);

    [Fact]
    public void SwitchOnlyDevice_OffersStateTrigger_NoEvents()
    {
        var device = Device("电脑", "giot.switch.v6oodm");
        var options = SceneTriggerCatalog.BuildOptions(device, Parse(SwitchOnlySpec));

        Assert.DoesNotContain(options, o => o.Axis == TriggerAxis.Event);
        var state = Assert.Single(options, o => o.Axis == TriggerAxis.Property);
        Assert.Equal("开关", state.Title);
        Assert.Equal("prop.2.1", state.Key);
    }

    [Fact]
    public void StateTrigger_BoolSwitch_OnBuildsPropNode()
    {
        var device = Device("电脑", "giot.switch.v6oodm");
        var states = SceneTriggerCatalog.BuildOptions(device, Parse(SwitchOnlySpec))
            .Where(o => o.Axis == TriggerAxis.Property).ToList();

        var (node, text, error) = AiHomeTools.BuildStateTriggerNode(device, states, "开关", Str("开"));

        Assert.Null(error);
        Assert.NotNull(node);
        Assert.Equal("device", node!["src"]?.ToString());
        Assert.Equal("prop.2.1", node["key"]?.ToString());
        Assert.Equal(4, node["value_type"]?.GetValue<int>());
        Assert.True(node["value_json"]?.GetValue<bool>());
        Assert.Equal("开关打开", node["name"]?.ToString());
        Assert.Equal("电脑", node["extra_json"]?["device_name"]?.ToString());
        Assert.Equal("电脑 · 开关变为开", text);
    }

    [Theory]
    [InlineData("关", false)]
    [InlineData("false", false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void StateTrigger_BoolSwitch_OffAndBoolValues(object raw, bool expected)
    {
        var device = Device("电脑", "giot.switch.v6oodm");
        var states = SceneTriggerCatalog.BuildOptions(device, Parse(SwitchOnlySpec))
            .Where(o => o.Axis == TriggerAxis.Property).ToList();
        var rawNode = raw is bool b ? JsonValue.Create(b) : Str((string)raw);

        var (node, _, error) = AiHomeTools.BuildStateTriggerNode(device, states, "开关", rawNode);

        Assert.Null(error);
        Assert.Equal(expected, node!["value_json"]?.GetValue<bool>());
    }

    [Fact]
    public void StateTrigger_BoolSwitch_MissingOrAnyValue_IsRejectedClearly()
    {
        var device = Device("电脑", "giot.switch.v6oodm");
        var states = SceneTriggerCatalog.BuildOptions(device, Parse(SwitchOnlySpec))
            .Where(o => o.Axis == TriggerAxis.Property).ToList();

        var (node, _, error) = AiHomeTools.BuildStateTriggerNode(device, states, "开关", Str("任意"));

        Assert.Null(node);
        Assert.Contains("开 或 关", error);
    }

    [Fact]
    public void StateTrigger_MultiChannelSwitch_AmbiguousNameListsCandidates()
    {
        var device = Device("洗手区开关", "lemesh.switch.sw2");
        var states = SceneTriggerCatalog.BuildOptions(device, Parse(TwoChannelSpec))
            .Where(o => o.Axis == TriggerAxis.Property).ToList();

        var (node, _, error) = AiHomeTools.BuildStateTriggerNode(device, states, "开关", Str("开"));

        Assert.Null(node);
        Assert.Equal(2, states.Count);
        foreach (var s in states) Assert.Contains(s.Title, error);

        var (okNode, _, okError) = AiHomeTools.BuildStateTriggerNode(device, states, states[0].Title, Str("开"));
        Assert.Null(okError);
        Assert.Equal("prop.2.1", okNode!["key"]?.ToString());
    }

    [Fact]
    public void EventTrigger_WithFilter_BuildsSubPropsNode()
    {
        var device = new MijiaDevice
        {
            Did = "did-lock",
            Name = "门锁",
            Model = "lumi.lock.test",
            SpecType = "urn:miot-spec-v2:device:lock:0000A038:test:1",
        };
        var options = SceneTriggerCatalog.BuildOptions(device, Parse(EventWithArgsSpec));
        var events = options.Where(o => o.Axis == TriggerAxis.Event).ToList();
        Assert.Single(events);

        var trigger = new JsonObject
        {
            ["filters"] = new JsonObject { ["操作位置"] = "门外" },
        };
        var (node, text, error) = AiHomeTools.BuildEventTriggerNode(device, options, events, events[0].Title, trigger);

        Assert.Null(error);
        Assert.Equal("event.2.2", node!["key"]?.ToString());
        Assert.Equal(6, node["value_type"]?.GetValue<int>());
        var attr = node["value_json"]?["sub_props"]?["attr"]?.AsArray();
        Assert.NotNull(attr);
        var one = Assert.Single(attr!);
        Assert.Equal("prop.lumi.lock.test.2.3", one!["key"]?.ToString());
        Assert.Equal(1, one["value"]?.GetValue<int>());
        Assert.Contains("门外", text);
    }

    [Fact]
    public void EventTrigger_WithoutFilter_IsPlainEventNode()
    {
        var device = new MijiaDevice { Did = "did-lock", Name = "门锁", Model = "lumi.lock.test" };
        var options = SceneTriggerCatalog.BuildOptions(device, Parse(EventWithArgsSpec));
        var events = options.Where(o => o.Axis == TriggerAxis.Event).ToList();

        var (node, text, error) = AiHomeTools.BuildEventTriggerNode(device, options, events, events[0].Title, new JsonObject());

        Assert.Null(error);
        Assert.Equal(5, node!["value_type"]?.GetValue<int>());
        Assert.Equal("", node["value_json"]?.ToString());
        Assert.Equal($"门锁 · {events[0].Title}", text);
    }

    [Fact]
    public void DeviceTrigger_ToolAndPrompt_TeachStateTriggers()
    {
        Assert.Contains(AiHomeTools.Specs, s => s.Name == "get_device_triggers");
        var write = AiHomeTools.WriteSpecs.Single(s => s.Name == "create_automation");
        Assert.Contains("property", write.Description);
        Assert.Contains("get_device_triggers", write.Description);

        var prompt = AiChatVm.BuildSystemPrompt(new AiHomeSnapshot("测试之家", [], []) { HomeId = "home-1" });
        Assert.Contains("get_device_triggers", prompt);
        Assert.Contains("设备状态", prompt);
        Assert.Contains("别因为没事件就回「建不了」", prompt);
    }

    [Fact]
    public void DeviceTrigger_Capabilities_ListStatesAndEvents()
    {
        var switchDevice = Device("电脑", "giot.switch.v6oodm");
        var options = SceneTriggerCatalog.BuildOptions(switchDevice, Parse(SwitchOnlySpec));

        var text = AiHomeTools.DescribeTriggerCapabilities(options);

        Assert.Contains("状态 开关（开/关）", text);
        Assert.DoesNotContain("事件", text);
    }
}