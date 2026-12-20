// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json.Nodes;
using MiHomeHub.Models;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 场景动作报文的形状：云端按 type / payload_json 解析，字段写错不会抛异常，
/// 只会在米家 App 里显示成一条空白动作。这里把四种动作的骨架钉住。
/// </summary>
public class SceneDraftActionTests
{
    private static MijiaDevice Device(string did = "123", string name = "客厅音箱") => new()
    {
        Did = did,
        Name = name,
        Model = "xiaomi.speaker.test",
        Uid = 42,
    };

    private static SpecPropertyDef OnProp() => new()
    {
        Siid = 2,
        Piid = 1,
        Name = "on",
        Desc = "开关",
        ServiceName = "switch",
        ServiceDesc = "开关",
        Format = "bool",
        Readable = true,
        Writable = true,
    };

    [Fact]
    public void DevicePropAction_IsSetPropertiesWithNonZeroSaId()
    {
        var device = Device();
        var write = new JsonObject { ["did"] = device.Did, ["siid"] = 2, ["piid"] = 1, ["value"] = true };
        var node = SceneDraftFactory.BuildDevicePropAction(device, OnProp(), write, 3);

        Assert.Equal(0, node["type"]?.GetValue<int>());
        Assert.Equal(3, node["order"]?.GetValue<int>());
        Assert.Equal("set_properties", node["payload_json"]?["command"]?.ToString());
        Assert.Equal(2, node["payload_json"]?["value"]?.AsArray()[0]?["siid"]?.GetValue<int>());
        Assert.True(node["sa_id"]?.GetValue<int>() > 0);
    }

    [Fact]
    public void DeviceAction_IsCommandActionWithSiidAndAiid()
    {
        var device = Device();
        var toggle = new SpecActionDef
        {
            Siid = 2,
            Aiid = 1,
            Name = "toggle",
            Desc = "切换",
            ServiceDesc = "灯光",
            InputCount = 0,
        };
        var node = SceneDraftFactory.BuildDeviceAction(device, toggle, 2);

        Assert.Equal(0, node["type"]?.GetValue<int>());
        Assert.Equal("切换", node["name"]?.ToString());
        Assert.Equal("action", node["payload_json"]?["command"]?.ToString());
        var value = node["payload_json"]?["value"]?.AsObject();
        Assert.NotNull(value);
        Assert.Equal(device.Did, value!["did"]?.ToString());
        Assert.Equal(2, value["siid"]?.GetValue<int>());
        Assert.Equal(1, value["aiid"]?.GetValue<int>());
        Assert.Empty(value["in"]?.AsArray() ?? new JsonArray());
        Assert.True(node["sa_id"]?.GetValue<int>() > 0);
    }

    [Fact]
    public void TtsAction_PutsTextInValueArray()
    {
        var node = SceneDraftFactory.BuildTtsAction(Device(), "水烧好了", 1);

        Assert.Equal(0, node["type"]?.GetValue<int>());
        Assert.Equal("tts", node["payload_json"]?["command"]?.ToString());
        var value = node["payload_json"]?["value"]?.AsArray();
        Assert.NotNull(value);
        Assert.Equal("水烧好了", value![0]?.GetValue<string>());
    }

    [Fact]
    public void NotifyAction_IsTypeOneWithTitleAndDesc()
    {
        var node = SceneDraftFactory.BuildNotifyAction("门开了", "玄关有人", 2);

        Assert.Equal(1, node["type"]?.GetValue<int>());
        Assert.Equal("门开了", node["payload_json"]?["title"]?.ToString());
        Assert.Equal("玄关有人", node["payload_json"]?["desc"]?.ToString());
    }

    [Fact]
    public void RunSceneAction_IsTypeTwoWithSceneId()
    {
        var target = new MijiaScene { SceneId = "987", Name = "回家" };
        var node = SceneDraftFactory.BuildRunSceneAction(target, 4);

        Assert.Equal(2, node["type"]?.GetValue<int>());
        Assert.Equal("987", node["payload_json"]?["scene_id"]?.ToString());
        Assert.Equal("回家", node["nested_scene_info"]?["scene_name"]?.ToString());
    }

    [Fact]
    public void BlankScene_HasManualTriggerAndEmptyActions()
    {
        var home = new MijiaHome { Id = "h1", Uid = 42, Name = "家" };
        var scene = SceneDraftFactory.CreateBlank(home, automation: false, "测试");

        Assert.NotNull(scene.Raw);
        Assert.Equal("0", scene.Raw!["scene_id"]?.ToString());
        Assert.Equal("h1", scene.Raw["home_id"]?.ToString());
        Assert.Single(scene.Raw["scene_trigger"]?["triggers"]?.AsArray() ?? new JsonArray());
        Assert.Empty(scene.Raw["scene_action"]?["actions"]?.AsArray() ?? new JsonArray());
    }
}
