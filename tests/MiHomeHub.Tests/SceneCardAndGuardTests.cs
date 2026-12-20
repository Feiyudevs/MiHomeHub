// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using MiHomeHub.Models;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 场景卡片 / 状态条件 / 生效时段 / 手动场景设置 / 写入护栏的报文形状测试。
/// 对齐公开项目 zzx-mijia-app-cli 实测过的米家写法：express 0=且 1=或、数值条件按 min/max 区间、
/// 生效时段用 cron（from 带星期、to 恒为 *）、手动场景设置带 app_version=19 + edit_from=1。
/// </summary>
public class SceneCardAndGuardTests
{
    private static MijiaDevice Device() => new()
    {
        Did = "did-1",
        Name = "卧室温湿度计",
        Model = "miaomiaoce.sensor_ht.t1",
        Uid = 1,
    };

    private static MijiaHome Home() => new()
    {
        Id = "100",
        Name = "家",
        Rooms = new List<MijiaRoom>
        {
            new() { Id = "1", Name = "卧室" },
            new() { Id = "2", Name = "客厅" },
        }
    };

    private static SceneConditionCard TempCond(string? op = ">", double? bound = null, bool sustained = true) => new()
    {
        Name = "温度高于", WireName = "temperature_high", Key = "prop.2.1",
        ScId = 1234567, Protocol = 2, Operation = 0, Version = 3,
        Operator = op, IsRange = true, ValueType = 2,
        Min = -10, Max = 50, Step = 0.5, Unit = "℃", Bound = bound, Sustained = sustained,
    };

    private static SceneTriggerCard TempTrigger(string op) => new()
    {
        Name = "温度高于", Key = "prop.2.1", ValueType = 2, ScId = 7654321,
        Protocol = 2, Operation = 0, Version = 4, OptionIds = new JsonArray(),
        Operator = op, IsRange = true, Min = -10, Max = 50, Step = 0.5, Unit = "℃",
    };

    private static double Num(JsonNode? n) =>
        n is null ? double.NaN : double.Parse(n.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);

    private static JsonObject DemoAction(string did, bool on = true)
    {
        var prop = new SpecPropertyDef
        {
            Siid = 2, Piid = 1, Name = "on", Desc = "开关", Format = "bool",
            ServiceName = "switch", ServiceDesc = "开关", Readable = true, Writable = true,
        };
        var write = new JsonObject { ["did"] = did, ["siid"] = 2, ["piid"] = 1, ["value"] = on };
        return SceneDraftFactory.BuildDevicePropAction(Device(), prop, write, 1);
    }

    [Fact]
    public void RangeCondition_Greater_BuildsMinMaxRangeOnOfficialIds()
    {
        var device = Device();
        var node = SceneTriggerCatalog.BuildRangeConditionNode(
            device, TempCond(">"), ">", 28, null, null, 60, 2, out var error);

        Assert.Null(error);
        Assert.NotNull(node);
        Assert.Equal("prop.2.1", node!["key"]?.ToString());
        Assert.Equal(1234567, node["sc_id"]?.GetValue<int>());
        Assert.Equal(2, node["order"]?.GetValue<int>());
        Assert.Equal(3, node["value_type"]?.GetValue<int>()); // 区间
        Assert.Equal(28, Num(node["value_json"]?["min"]));
        Assert.Equal(50, Num(node["value_json"]?["max"]));
        Assert.Equal(60, node["duration"]?.GetValue<int>());
        Assert.Equal(1, node["from"]?.GetValue<int>());
        Assert.Equal("did-1", node["extra_json"]?["did"]?.ToString());
    }

    [Fact]
    public void RangeCondition_OperatorMismatch_And_OutOfRange_AreRejected()
    {
        var device = Device();
        var mismatch = SceneTriggerCatalog.BuildRangeConditionNode(
            device, TempCond(">"), "<", 28, null, null, 0, 1, out var e1);
        Assert.Null(mismatch);
        Assert.Contains("高于", e1);

        var outOfRange = SceneTriggerCatalog.BuildRangeConditionNode(
            device, TempCond(">"), ">", 99, null, null, 0, 1, out var e2);
        Assert.Null(outOfRange);
        Assert.Contains("超出范围", e2);

        var durationOnUnsupported = SceneTriggerCatalog.BuildRangeConditionNode(
            device, TempCond(">", sustained: false), ">", 28, null, null, 30, 1, out var e3);
        Assert.Null(durationOnUnsupported);
        Assert.Contains("持续时长", e3);
    }

    [Fact]
    public void RangeCondition_In_UsesLowHigh_And_EqualUsesScalar()
    {
        var device = Device();
        var range = SceneTriggerCatalog.BuildRangeConditionNode(
            device, TempCond("in"), "in", null, 20, 28, 0, 1, out var e1);
        Assert.Null(e1);
        Assert.Equal(3, range!["value_type"]?.GetValue<int>());
        Assert.Equal(20, Num(range["value_json"]?["min"]));
        Assert.Equal(28, Num(range["value_json"]?["max"]));

        var equal = SceneTriggerCatalog.BuildRangeConditionNode(
            device, TempCond("="), "=", 25, null, null, 0, 1, out var e2);
        Assert.Null(e2);
        Assert.Equal(25, Num(equal!["value_json"]));
    }

    [Fact]
    public void RangeTrigger_UsesCardScId_AndShiftsBound()
    {
        var node = SceneTriggerCatalog.BuildRangeTriggerNode(Device(), TempTrigger(">"), ">", 30, 1, out var error);
        Assert.Null(error);
        Assert.Equal(7654321, node!["sc_id"]?.GetValue<int>());
        Assert.Equal(4, node["data_ver"]?.GetValue<int>());
        Assert.Equal(30, Num(node["value_json"]?["min"]));
        Assert.Equal(50, Num(node["value_json"]?["max"]));

        var wrongOp = SceneTriggerCatalog.BuildRangeTriggerNode(Device(), TempTrigger(">"), "=", 30, 1, out var e2);
        Assert.Null(wrongOp);
        Assert.Contains("高于", e2);
    }

    [Fact]
    public void FixedCondition_BoolUsesValueType4_AndFixedCardIds()
    {
        var prop = new SpecPropertyDef
        {
            Siid = 2, Piid = 1, Name = "on", Desc = "开关", Format = "bool",
            ServiceName = "switch", ServiceDesc = "开关",
            Readable = true, Writable = true,
        };
        var card = new SceneConditionCard
        {
            Name = "开关打开", Key = "prop.2.1", ScId = 111, Protocol = 2, Version = 2,
            ValueType = 4, Sustained = false,
        };
        var node = SceneTriggerCatalog.BuildFixedConditionNode(Device(), prop, true, 1, card, 0);

        Assert.Equal(4, node["value_type"]?.GetValue<int>());
        Assert.True(node["value_json"]?.GetValue<bool>());
        Assert.Equal(111, node["sc_id"]?.GetValue<int>());
        Assert.Equal("开关打开", node["name"]?.ToString());
        Assert.Equal(1, node["from"]?.GetValue<int>());
    }

    [Fact]
    public void WeekDays_And_TimeWindow_UseCronFormat()
    {
        var workday = SceneTriggerCatalog.ParseWeekDays(JsonValue.Create("工作日"));
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, workday);
        Assert.Equal("1,2,3,4,5", SceneTriggerCatalog.WeekDaysToCron(workday));
        Assert.Equal("*", SceneTriggerCatalog.WeekDaysToCron(new[] { 1, 2, 3, 4, 5, 6, 7 }));

        var list = SceneTriggerCatalog.ParseWeekDays(new JsonArray("周一", "周三"));
        Assert.Equal(new[] { 1, 3 }, list);

        var tw = SceneTriggerCatalog.BuildTimeWindow(22, 0, 7, 0, workday, out var error);
        Assert.Null(error);
        Assert.Equal("0 0 22 * * 1,2,3,4,5 *", tw!["from"]?.ToString());
        Assert.Equal("0 0 7 * * * *", tw["to"]?.ToString());
        Assert.Contains("工作日 22:00 至 07:00", SceneTriggerCatalog.DescribeTimeWindow(tw));

        var same = SceneTriggerCatalog.BuildTimeWindow(8, 0, 8, 0, null, out var e2);
        Assert.Null(same);
        Assert.NotNull(e2);
    }

    [Fact]
    public void ActionBuilders_PreferOfficialCardSaId_WhenPositive()
    {
        var device = Device();
        var write = new JsonObject { ["did"] = device.Did, ["siid"] = 2, ["piid"] = 1, ["value"] = true };
        var prop = new SpecPropertyDef { Siid = 2, Piid = 1, Name = "on", Desc = "开关", Format = "bool", ServiceName = "switch", ServiceDesc = "开关", Readable = true, Writable = true };
        var propAction = SceneDraftFactory.BuildDevicePropAction(device, prop, write, 1, 777);
        Assert.Equal(777, propAction["sa_id"]?.GetValue<int>());

        var toggle = new SpecActionDef { Siid = 2, Aiid = 1, Name = "toggle", Desc = "切换", ServiceDesc = "灯光", InputCount = 0 };
        var cmdAction = SceneDraftFactory.BuildDeviceAction(device, toggle, 1, 888);
        Assert.Equal(888, cmdAction["sa_id"]?.GetValue<int>());
    }

    [Fact]
    public void ManualSettings_ApplyAndReadBack_RoundTrip()
    {
        var home = Home();
        var scene = SceneDraftFactory.CreateBlank(home, false, "回家");
        var raw = scene.Raw!;

        var settings = new SceneDraftFactory.ManualSceneSettings(
            Aliases: new[] { "小爱同学，回家", "睡觉", "回家" },
            WholeHome: true,
            RoomIds: new[] { "1" },
            EnablePush: false,
            IconKey: "月亮");

        var error = SceneDraftFactory.ApplyManualSettings(raw, home, settings);
        Assert.Null(error);

        Assert.True(raw["common_use"]?.GetValue<bool>());
        Assert.Equal("1", raw["common_used_roomIds"]?.AsArray().Single()?.ToString());
        Assert.False(raw["enable_push"]?.GetValue<bool>());
        Assert.EndsWith("p_moon.png", raw["icon_url"]?.ToString());
        Assert.Equal(19, raw["app_version"]?.GetValue<int>());
        Assert.Equal(1, raw["edit_from"]?.GetValue<int>());
        Assert.Equal(1, raw["value_format"]?.GetValue<int>());

        var trigger = raw["scene_trigger"]?["triggers"]?.AsArray().Single()?.AsObject();
        var aliases = trigger?["extra_json"]?["voice_alias"]?["alias"]?.AsArray().Select(x => x?.ToString()).ToList();
        Assert.Equal(new[] { "回家", "睡觉" }, aliases);

        var read = SceneDraftFactory.ReadManualSettings(raw);
        Assert.Equal(new[] { "回家", "睡觉" }, read.Aliases);
        Assert.True(read.WholeHome);
        Assert.False(read.EnablePush);
        Assert.Equal(new[] { "1" }, read.RoomIds);
        Assert.Equal("moon", read.IconKey);
    }

    [Fact]
    public void ManualSettings_RejectAutomation_UnknownRoom_And_UnknownIcon()
    {
        var home = Home();
        var automation = SceneDraftFactory.CreateBlank(home, true, "温度提醒");
        var error = SceneDraftFactory.ApplyManualSettings(automation.Raw!, home,
            new SceneDraftFactory.ManualSceneSettings(Aliases: new[] { "提醒" }));
        Assert.NotNull(error);

        var manual = SceneDraftFactory.CreateBlank(home, false, "回家");
        var badRoom = SceneDraftFactory.ApplyManualSettings(manual.Raw!, home,
            new SceneDraftFactory.ManualSceneSettings(RoomIds: new[] { "99" }));
        Assert.Contains("房间", badRoom);

        var badIcon = SceneDraftFactory.ApplyManualSettings(manual.Raw!, home,
            new SceneDraftFactory.ManualSceneSettings(IconKey: "no_such_icon"));
        Assert.Contains("图标", badIcon);

        Assert.Equal("moon", SceneDraftFactory.NormalizeIconKey("月亮"));
        Assert.Null(SceneDraftFactory.NormalizeIconKey("乱写的"));
        Assert.Equal("home", SceneDraftFactory.IconKeyOfUrl(SceneDraftFactory.IconUrlOf("home")));
    }

    [Fact]
    public void BehaviorFingerprint_IgnoresNoise_ButDetectsValueChange()
    {
        var home = Home();
        var scene = SceneDraftFactory.CreateBlank(home, false, "回家");
        scene.Raw!["scene_action"]!["actions"] = new JsonArray(DemoAction(Device().Did).DeepClone());
        var a = (JsonObject)scene.Raw!.DeepClone();
        var b = (JsonObject)scene.Raw.DeepClone();

        // 噪声：名称、时间戳、卡片编号、设备显示名、顺序
        b["name"] = "另一个名字";
        b["update_time"] = "9999999";
        b["app_version"] = 19;
        var topAction = b["scene_action"]!["actions"]!.AsArray()[0]!.AsObject();
        topAction["sa_id"] = 424242;
        var payload = topAction["payload_json"]!.AsObject();
        payload["device_name"] = "改名后的设备";

        Assert.Equal(SceneWriteGuard.BehaviorFingerprint(a), SceneWriteGuard.BehaviorFingerprint(b));

        // 行为变了：写入值不同
        payload["value"]![0]!["value"] = false;
        Assert.NotEqual(SceneWriteGuard.BehaviorFingerprint(a), SceneWriteGuard.BehaviorFingerprint(b));
    }

    [Fact]
    public void BehaviorDuplicate_IsDetectedAcrossDifferentNames()
    {
        var home = Home();
        var original = SceneDraftFactory.CreateBlank(home, false, "回家");
        original.Raw!["scene_action"]!["actions"] = new JsonArray(DemoAction(Device().Did).DeepClone());
        original.Raw!["name"] = "回家";
        var existing = new MijiaScene { SceneId = "123", Name = "回家", Raw = original.Raw, IsAutomation = false };

        var candidate = (JsonObject)original.Raw.DeepClone();
        candidate["name"] = "到家模式";
        candidate["scene_action"]!["actions"]![0]!["sa_id"] = 987654;

        var dup = SceneWriteGuard.FindBehaviorDuplicate(new[] { existing }, candidate, automation: false);
        Assert.NotNull(dup);
        Assert.Equal("回家", dup!.Name);

        // 排除自身（修改同一条时不跟自己冲突）
        var self = SceneWriteGuard.FindBehaviorDuplicate(new[] { existing }, candidate, automation: false, excludeSceneId: "123");
        Assert.Null(self);
    }

    [Fact]
    public void StrictFingerprint_IgnoresServerEchoFields()
    {
        var home = Home();
        var raw = SceneDraftFactory.CreateBlank(home, true, "温度提醒").Raw!;
        var copy = (JsonObject)raw.DeepClone();
        copy["update_time"] = "123";
        copy["app_version"] = 99;
        copy["edit_from"] = 1;
        Assert.Equal(SceneWriteGuard.StrictFingerprint(raw), SceneWriteGuard.StrictFingerprint(copy));

        copy["name"] = "被别处改了";
        Assert.NotEqual(SceneWriteGuard.StrictFingerprint(raw), SceneWriteGuard.StrictFingerprint(copy));
    }

    [Fact]
    public void DescribeDiff_MapsSectionsToChinese()
    {
        var text = SceneWriteGuard.DescribeDiff(new[] { "scene_trigger", "timewindow", "common_used_roomIds" });
        Assert.Contains("触发条件", text);
        Assert.Contains("生效时段", text);
        Assert.Contains("房间页显示", text);
        Assert.Equal("回读一致", SceneWriteGuard.DescribeDiff(System.Array.Empty<string>()));
    }

    [Fact]
    public void NumericCardName_ResolvesToSpecProperty()
    {
        // get_device_triggers 的 numbers 给的是米家卡片名「高于指定温度」，AI 会原样把它当 property 传回来；
        // 必须能反查回规格属性 4.7 温度，否则会报「没有这个状态」
        var cards = new SceneCardSet
        {
            DeviceModel = "xiaomi.airc.rr1r00",
            Triggers = new List<SceneTriggerCard>
            {
                new() { Name = "低于指定温度", Key = "prop.4.7", Operator = "<", IsRange = true, Min = -20, Max = 80 },
                new() { Name = "高于指定温度", Key = "prop.4.7", Operator = ">", IsRange = true, Min = -20, Max = 80 },
            }
        };
        var spec = new DeviceSpec();
        spec.Properties.Add(new SpecPropertyDef
        {
            Siid = 4, Piid = 7, Name = "temperature", Desc = "温度", Format = "float",
            ServiceName = "environment", ServiceDesc = "环境", Readable = true,
        });

        var key = AiHomeTools.ResolveNumericCardKey(cards, "高于指定温度", ">");
        Assert.Equal("prop.4.7", key);
        // 名字写「低于」但 op 给了 >：按明确的比较符走，落到同一属性
        Assert.Equal("prop.4.7", AiHomeTools.ResolveNumericCardKey(cards, "低于指定温度", ">"));
        Assert.Equal("prop.4.7", AiHomeTools.ResolveNumericCardKey(cards, "温度", "<"));
        Assert.Null(AiHomeTools.ResolveNumericCardKey(cards, "门磁", ">"));

        var prop = AiHomeTools.FindPropByCardKey(spec, key!);
        Assert.NotNull(prop);
        Assert.Equal("温度", prop!.Desc);
        Assert.Null(AiHomeTools.FindPropByCardKey(spec, "prop.9.9"));
    }
}