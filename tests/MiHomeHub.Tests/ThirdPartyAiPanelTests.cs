// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using System.Linq;
using MiHomeHub.Models;
using MiHomeHub.Services.ThirdParty;
using MiHomeHub.Services.ThirdParty.Ai;
using MiHomeHub.Services.ThirdParty.Tuya;
using System.Text.Json.Nodes;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 第三方设备 AI 面板：校验只接受真实协议字段、涂鸦功能点表 → 通用字段表 → 合成规格的绑定闭环，
/// 以及缓存签名同型号复用、字段变化自动失效。
/// </summary>
public class ThirdPartyAiPanelTests
{
    private static ThirdPartyProtocolSheet Sheet() => new()
    {
        Brand = "tuya",
        BrandLabel = "涂鸦",
        Category = "smart-curtain",
        TypeName = "窗帘",
        Model = "tuya.curtain",
        DeviceName = "客厅窗帘",
        Fields =
        [
            new ThirdPartyFieldInfo { Key = "switch_1", Kind = "bool", Writable = true },
            new ThirdPartyFieldInfo
            {
                Key = "mode", Kind = "enum", Writable = true,
                Options = ["auto", "manual", "sleep"],
            },
            new ThirdPartyFieldInfo
            {
                Key = "temp_set", Kind = "number", Writable = true,
                Min = 16, Max = 30, Step = 1, Unit = "℃",
            },
            new ThirdPartyFieldInfo
            {
                Key = "state", Kind = "enum", Readable = true,
                Options = ["idle", "running"],
            },
            new ThirdPartyFieldInfo { Key = "fault", Kind = "text", Readable = true },
            new ThirdPartyFieldInfo { Key = "blob", Kind = "raw", Writable = true },
        ],
    };

    [Fact]
    public void Validate_NormalizesWidgetsAndDropsUnknownOrRawFields()
    {
        var raw = new ThirdPartyAiPanelPlan
        {
            Title = "窗帘面板",
            Summary = "",
            Items =
            [
                new ThirdPartyAiPanelItem { Field = "SWITCH_1", Label = "  电源\n开关 ", Widget = "readout" },
                new ThirdPartyAiPanelItem
                {
                    Field = "mode", Label = "这是一个超过八个字的中文标签", Group = "常用控制", Widget = "slider",
                    Options =
                    [
                        new ThirdPartyAiPanelOption { Value = "auto", Label = "自动" },
                        new ThirdPartyAiPanelOption { Value = "sleep", Label = "睡眠" },
                        new ThirdPartyAiPanelOption { Value = "bogus", Label = "伪造" },
                    ],
                },
                new ThirdPartyAiPanelItem { Field = "switch_1", Label = "重复", Widget = "switch" },
                new ThirdPartyAiPanelItem
                {
                    Field = "temp_set", Label = "设定温度", Group = "常用控制", Widget = "slider",
                },
                new ThirdPartyAiPanelItem
                {
                    Field = "state", Label = "运行", Widget = "segmented", Group = "状态",
                },
                new ThirdPartyAiPanelItem { Field = "fault", Label = "故障", Widget = "readout" },
                new ThirdPartyAiPanelItem { Field = "blob", Label = "原始块", Widget = "slider" },
                new ThirdPartyAiPanelItem { Field = "not_in_sheet", Label = "编的", Widget = "switch" },
            ],
        };

        var plan = ThirdPartyAiPanelPlanner.Validate(raw, Sheet());

        Assert.NotNull(plan);
        Assert.Equal(5, plan!.Items.Count);

        var power = plan.Items.Single(i => i.Field == "switch_1");
        Assert.Equal("switch", power.Widget);
        Assert.Equal("控制", power.Group);
        Assert.Equal("电源 开关", power.Label);

        var mode = plan.Items.Single(i => i.Field == "mode");
        Assert.Equal("segmented", mode.Widget);
        Assert.Equal(8, mode.Label.Length);
        // 选项按协议原始顺序补齐，伪造值丢弃，未给中文名的保留原始值
        Assert.Equal(["auto", "manual", "sleep"], mode.Options.Select(o => o.Value));
        Assert.Equal(["自动", "manual", "睡眠"], mode.Options.Select(o => o.Label));

        var temp = plan.Items.Single(i => i.Field == "temp_set");
        Assert.Equal("slider", temp.Widget);
        Assert.Equal("℃", temp.Unit);

        var state = plan.Items.Single(i => i.Field == "state");
        Assert.Equal("readout", state.Widget);
        Assert.Equal(["idle", "running"], state.Options.Select(o => o.Value));

        Assert.Contains(plan.Items, i => i.Field == "fault" && i.Widget == "readout");
        Assert.DoesNotContain(plan.Items, i => i.Field is "blob" or "not_in_sheet");
    }

    [Fact]
    public void Validate_ReturnsNullWhenNothingSurvives()
    {
        var raw = new ThirdPartyAiPanelPlan
        {
            Items =
            [
                new ThirdPartyAiPanelItem { Field = "blob", Widget = "switch" },
                new ThirdPartyAiPanelItem { Field = "ghost", Widget = "switch" },
            ],
        };

        Assert.Null(ThirdPartyAiPanelPlanner.Validate(raw, Sheet()));
        Assert.Null(ThirdPartyAiPanelPlanner.Validate(null, Sheet()));
    }

    [Fact]
    public void ParseJson_AcceptsFencedAndPrefixedModelOutput()
    {
        var content = """
            好的，面板配置如下：
            ```json
            {"title":"窗帘","summary":"上下开合","items":[{"field":"percent_control","label":"开合度","group":"常用控制","widget":"slider"}]}
            ```
            """;

        var plan = ThirdPartyAiPanelPlanner.ParseJson(content);

        Assert.NotNull(plan);
        Assert.Equal("窗帘", plan!.Title);
        Assert.Single(plan.Items);
        Assert.Equal("percent_control", plan.Items[0].Field);
        Assert.Null(ThirdPartyAiPanelPlanner.ParseJson("不是 JSON"));
    }

    [Fact]
    public void CacheKey_IgnoresDeviceNameAndCurrentValue_ChangesWithProtocolFields()
    {
        var first = Sheet();
        first.DeviceName = "客厅窗帘";
        first.Fields[0].CurrentValue = "true";
        var second = Sheet();
        second.DeviceName = "卧室窗帘";
        second.Fields[0].CurrentValue = "false";

        Assert.Equal(ThirdPartyAiPanelKey.Of(first), ThirdPartyAiPanelKey.Of(second));

        var changed = Sheet();
        changed.Fields[2].Max = 32;
        Assert.NotEqual(ThirdPartyAiPanelKey.Of(first), ThirdPartyAiPanelKey.Of(changed));
    }

    [Fact]
    public void TuyaProtocolSheet_MergesFunctionsAndStatusesWithCurrentValues()
    {
        var functions = Json("""
        [
          { "code": "percent_control", "type": "Integer",
            "values": "{\"min\":0,\"max\":100,\"scale\":0,\"step\":1,\"unit\":\"%\"}" },
          { "code": "control", "type": "Enum", "values": "{\"range\":[\"open\",\"close\",\"stop\"]}" },
          { "code": "blob", "type": "Raw", "values": "{}" }
        ]
        """);
        var statuses = Json("""
        [
          { "code": "percent_control", "type": "Integer", "values": "{\"min\":0,\"max\":100,\"scale\":0,\"step\":1}" },
          { "code": "battery_percentage", "type": "Integer", "values": "{\"min\":0,\"max\":100}" },
          { "code": "state", "type": "Enum", "values": "{\"range\":[\"opening\",\"closing\",\"idle\"]}" },
          { "code": "fault", "type": "String", "values": "{}" }
        ]
        """);
        var layout = TuyaSpecBuilder.Build("cl", functions, statuses);
        var device = new ThirdPartyDevice
        {
            Brand = "tuya", Id = "tuya-1", Name = "客厅窗帘",
            Category = "smart-curtain", TypeName = "窗帘", Model = "tuya.curtain",
        };
        var current = new Dictionary<string, JsonNode?>
        {
            ["percent_control"] = JsonValue.Create(35),
            ["state"] = JsonValue.Create("opening"),
        };

        var sheet = TuyaSpecBuilder.BuildProtocolSheet(layout, device, current);

        Assert.NotNull(sheet);
        Assert.Equal("tuya", sheet!.Brand);
        Assert.Equal("窗帘", sheet.TypeName);
        var percent = sheet.Fields.Single(f => f.Key == "percent_control");
        Assert.Equal("number", percent.Kind);
        Assert.True(percent.Writable);
        Assert.Equal("35", percent.CurrentValue);
        Assert.Single(sheet.Fields, f => f.Key == "percent_control");

        var state = sheet.Fields.Single(f => f.Key == "state");
        Assert.Equal("enum", state.Kind);
        Assert.False(state.Writable);
        Assert.Equal("opening", state.CurrentValue);
        Assert.Equal(["opening", "closing", "idle"], state.Options);

        var battery = sheet.Fields.Single(f => f.Key == "battery_percentage");
        Assert.False(battery.Writable);
        Assert.Equal("number", battery.Kind);
        Assert.Equal("text", sheet.Fields.Single(f => f.Key == "fault").Kind);
        Assert.Equal("raw", sheet.Fields.Single(f => f.Key == "blob").Kind);
    }

    [Fact]
    public void TuyaApplyAiPanel_BuildsBoundControlsAndReadouts()
    {
        var functions = Json("""
        [
          { "code": "percent_control", "type": "Integer",
            "values": "{\"min\":0,\"max\":100,\"scale\":0,\"step\":1,\"unit\":\"%\"}" },
          { "code": "control", "type": "Enum", "values": "{\"range\":[\"open\",\"close\",\"stop\"]}" },
          { "code": "manual_enable", "type": "Boolean", "values": "{}" }
        ]
        """);
        var statuses = Json("""
        [
          { "code": "percent_control", "type": "Integer", "values": "{\"min\":0,\"max\":100,\"scale\":0,\"step\":1}" },
          { "code": "battery_percentage", "type": "Integer", "values": "{\"min\":0,\"max\":100}" },
          { "code": "state", "type": "Enum", "values": "{\"range\":[\"opening\",\"closing\",\"idle\"]}" },
          { "code": "fault", "type": "String", "values": "{}" }
        ]
        """);
        var layout = TuyaSpecBuilder.Build("cl", functions, statuses);
        var plan = new ThirdPartyAiPanelPlan
        {
            Title = "窗帘面板",
            Items =
            [
                new ThirdPartyAiPanelItem { Field = "manual_enable", Label = "手动模式", Group = "常用控制", Widget = "switch" },
                new ThirdPartyAiPanelItem { Field = "percent_control", Label = "开合度", Group = "常用控制", Widget = "slider", Unit = "%" },
                new ThirdPartyAiPanelItem
                {
                    Field = "control", Label = "控制", Group = "常用控制", Widget = "segmented",
                    Options =
                    [
                        new ThirdPartyAiPanelOption { Value = "open", Label = "打开" },
                        new ThirdPartyAiPanelOption { Value = "close", Label = "关闭" },
                        new ThirdPartyAiPanelOption { Value = "stop", Label = "暂停" },
                    ],
                },
                new ThirdPartyAiPanelItem { Field = "battery_percentage", Label = "电量", Group = "运行状态", Widget = "readout", Unit = "%" },
                new ThirdPartyAiPanelItem
                {
                    Field = "state", Label = "运行状态", Group = "运行状态", Widget = "readout",
                    Options =
                    [
                        new ThirdPartyAiPanelOption { Value = "opening", Label = "打开中" },
                        new ThirdPartyAiPanelOption { Value = "closing", Label = "关闭中" },
                        new ThirdPartyAiPanelOption { Value = "idle", Label = "空闲" },
                    ],
                },
                new ThirdPartyAiPanelItem { Field = "fault", Label = "故障", Group = "运行状态", Widget = "readout" },
                new ThirdPartyAiPanelItem { Field = "ghost", Label = "编的", Group = "常用控制", Widget = "switch" },
            ],
        };

        var next = TuyaSpecBuilder.ApplyAiPanel(layout, plan);

        Assert.True(next.AiGenerated);
        Assert.Equal(6, next.Spec.Properties.Count);
        Assert.Equal(new[] { "常用控制", "运行状态" }, next.Spec.Properties.Select(p => p.ServiceDesc).Distinct());
        Assert.All(next.Spec.Properties, p => Assert.NotNull(next.Find(p.Siid, p.Piid)));
        Assert.DoesNotContain(next.Spec.Properties, p => p.Desc == "编的");

        var power = next.Spec.Properties.Single(p => p.Desc == "开关" || p.Desc == "手动模式");
        Assert.True(power.Writable);
        Assert.Equal(TuyaValueShape.Bool, next.Find(power.Siid, power.Piid)!.Shape);

        var percent = next.Spec.Properties.Single(p => p.Desc == "开合度");
        Assert.True(percent.Writable);
        Assert.True(percent.HasRange);
        Assert.Equal(0, percent.Min);
        Assert.Equal(100, percent.Max);
        var percentBinding = next.Find(percent.Siid, percent.Piid)!;
        Assert.Equal("percent_control", percentBinding.Code);
        Assert.Equal((int?)65, percentBinding.ToRaw(65)?.GetValue<int>());

        var control = next.Spec.Properties.Single(p => p.Desc == "控制");
        Assert.True(control.Writable);
        Assert.Equal(["打开", "关闭", "暂停"], control.Options.Select(o => o.Label));
        var controlBinding = next.Find(control.Siid, control.Piid)!;
        Assert.Equal("open", controlBinding.ToRaw(0)?.GetValue<string>());

        var battery = next.Spec.Properties.Single(p => p.Desc == "电量");
        Assert.False(battery.Writable);
        Assert.False(next.Find(battery.Siid, battery.Piid)!.Writable);

        var state = next.Spec.Properties.Single(p => p.Desc == "运行状态");
        Assert.False(state.Writable);
        Assert.Equal(["打开中", "关闭中", "空闲"], state.Options.Select(o => o.Label));

        var fault = next.Spec.Properties.Single(p => p.Desc == "故障");
        Assert.False(fault.Writable);
        var faultBinding = next.Find(fault.Siid, fault.Piid)!;
        Assert.Equal(TuyaValueShape.Text, faultBinding.Shape);
        Assert.Equal("传感器异常", faultBinding.ToDisplay(JsonValue.Create("传感器异常")));

        var (_, detail) = TuyaSpecBuilder.DescribeProtocol(next, new Dictionary<string, JsonNode?>());
        Assert.StartsWith("AI 面板 · ", detail);
    }

    [Fact]
    public void TuyaApplyAiPanel_InvalidOnlyPlanLeavesNoControlsSoCallerCanFallBack()
    {
        var functions = Json("""
        [{ "code": "switch_1", "type": "Boolean", "values": "{}" }]
        """);
        var layout = TuyaSpecBuilder.Build("cl", functions, Json("[]"));

        var next = TuyaSpecBuilder.ApplyAiPanel(layout, new ThirdPartyAiPanelPlan
        {
            Items = [new ThirdPartyAiPanelItem { Field = "not_real", Widget = "switch" }],
        });

        Assert.Empty(next.Spec.Properties);
    }

    [Fact]
    public void StandardAcSheet_ExposesMideaExtrasAndBuildsBoundAiSpec()
    {
        var device = new ThirdPartyDevice
        {
            Brand = "midea", Id = "123", Name = "客厅空调",
            Category = "air-conditioner", TypeName = "空调", Model = "KFR-35GW",
        };
        var snapshot = new DeviceSnapshot
        {
            Power = true, Mode = 2, TargetTemp = 26, FanLevel = 3, CurrentTemp = 25.5,
            Raw = new Dictionary<string, object?> { ["eco"] = true, ["outdoor"] = 32.5 },
        };
        var sheet = ThirdPartyStandardAiPanels.Ac(device, "midea", "美的",
            ThirdPartyProjection.BuildAcSchema("midea"), includeIndoorTemp: true, includeMideaExtras: true, snapshot);

        Assert.Equal("midea", sheet.Brand);
        Assert.Contains(sheet.Fields, f => f.Key == "eco" && f.Writable && f.Kind == "bool" && f.Siid == ThirdPartyAiFields.AcExtraSiid);
        Assert.Contains(sheet.Fields, f => f.Key == "outdoor-temperature" && !f.Writable && f.CurrentValue == "32.5");
        Assert.Equal("26", sheet.Fields.Single(f => f.Key == "target-temperature").CurrentValue);

        var plan = new ThirdPartyAiPanelPlan
        {
            Summary = "常用开关和温度",
            Items =
            [
                new ThirdPartyAiPanelItem { Field = "power", Label = "电源", Group = "常用控制", Widget = "switch" },
                new ThirdPartyAiPanelItem { Field = "target-temperature", Label = "设定温度", Group = "常用控制", Widget = "slider", Unit = "°C" },
                new ThirdPartyAiPanelItem { Field = "eco", Label = "节能模式", Group = "常用控制", Widget = "switch" },
                new ThirdPartyAiPanelItem { Field = "outdoor-temperature", Label = "室外温度", Group = "运行状态", Widget = "readout", Unit = "°C" },
            ],
        };
        var spec = ThirdPartyAiSpecBuilder.Build(sheet, plan);

        Assert.NotNull(spec);
        Assert.True(spec!.AiGenerated);
        Assert.Equal(4, spec.Properties.Count);
        Assert.All(spec.Properties, p => Assert.StartsWith("ai-", p.Name));
        var temp = spec.Properties.Single(p => p.Name == "ai-target-temperature");
        Assert.True(temp.HasRange);
        Assert.Equal(16, temp.Min);
        Assert.Equal(30, temp.Max);
        Assert.Equal(0.5, temp.Step);
        Assert.Equal(ThirdPartyAiFields.AcExtraSiid, spec.Properties.Single(p => p.Name == "ai-eco").Siid);
        Assert.False(spec.Properties.Single(p => p.Name == "ai-outdoor-temperature").Writable);
    }

    [Fact]
    public void StandardVacuumSheet_OnlyListsSupportedCapabilities()
    {
        var device = new ThirdPartyDevice
        {
            Brand = "roborock", Id = "duid-1", Name = "扫地机",
            Category = "vacuum", TypeName = "扫地机", Model = "roborock.vacuum.a306",
        };
        var capability = new VacuumCapability { HasFan = true, HasWater = true, HasMop = false, HasDnd = true };
        var snapshot = new DeviceSnapshot { BatteryPercent = 80, FanLevel = 102, WaterLevel = 202, Vacuum = capability };

        var sheet = ThirdPartyStandardAiPanels.Vacuum(device, "石头", capability, snapshot);

        Assert.Equal("roborock", sheet.Brand);
        Assert.Equal("80", sheet.Fields.Single(f => f.Key == "battery").CurrentValue);
        Assert.Contains(sheet.Fields, f => f.Key == "fan-level" && f.Writable && f.Options.Contains("102"));
        Assert.Contains(sheet.Fields, f => f.Key == "water-level" && f.Siid == ThirdPartyAiFields.VacuumExtraSiid);
        Assert.Contains(sheet.Fields, f => f.Key == "dnd" && f.Kind == "bool" && f.CurrentValue == "false");
        Assert.DoesNotContain(sheet.Fields, f => f.Key == "mop-mode");
    }

    [Fact]
    public void StandardApplianceSheet_DryerUsesRealProtocolFieldsAndBuildsBoundSpec()
    {
        var device = new ThirdPartyDevice
        {
            Brand = "midea", Id = "201", Name = "干衣机", Category = "dryer", TypeName = "干衣机", Model = "MH70VZ30",
        };
        var snapshot = new DeviceSnapshot
        {
            Power = true, Running = false, Status = "待机", RemainingMinutes = 45,
            Raw = new Dictionary<string, object?>
            {
                ["program"] = 2, ["intensity"] = 3, ["dryness"] = 4, ["washData"] = "030201",
            },
        };
        var sheet = ThirdPartyStandardAiPanels.Appliance(device, "美的", snapshot);

        Assert.Equal("midea", sheet.Brand);
        Assert.Equal("dryer", sheet.Category);
        Assert.Contains(sheet.Fields, f => f.Key == "power" && f.Writable && f.Siid == ThirdPartyProjection.PowerSiid);
        Assert.Contains(sheet.Fields, f => f.Key == "run" && f.Writable && f.Siid == ThirdPartyAiFields.ApplianceExtraSiid
            && f.Piid == ThirdPartyAiFields.ApplianceRunPiid && f.CurrentValue == "false");
        Assert.Contains(sheet.Fields, f => f.Key == "status" && f.Kind == "text" && !f.Writable && f.CurrentValue == "待机");
        Assert.Contains(sheet.Fields, f => f.Key == "remaining" && f.CurrentValue == "45" && f.Unit == "分钟");
        Assert.Contains(sheet.Fields, f => f.Key == "program" && f.CurrentValue == "2" && f.Writable && f.Min == 0 && f.Max == 31);
        Assert.Contains(sheet.Fields, f => f.Key == "intensity" && f.CurrentValue == "3" && f.Writable);
        Assert.Contains(sheet.Fields, f => f.Key == "dryness" && f.CurrentValue == "4" && f.Writable);
        Assert.DoesNotContain(sheet.Fields, f => f.Key == "water-temp");

        var plan = new ThirdPartyAiPanelPlan
        {
            Summary = "开关、运行与状态",
            Items =
            [
                new ThirdPartyAiPanelItem { Field = "power", Label = "电源", Group = "常用控制", Widget = "switch" },
                new ThirdPartyAiPanelItem { Field = "run", Label = "启动 / 暂停", Group = "常用控制", Widget = "switch" },
                new ThirdPartyAiPanelItem { Field = "status", Label = "当前状态", Group = "运行状态", Widget = "readout" },
                new ThirdPartyAiPanelItem { Field = "remaining", Label = "剩余时间", Group = "运行状态", Widget = "readout" },
                new ThirdPartyAiPanelItem { Field = "program", Label = "程序", Group = "常用控制", Widget = "slider" },
                new ThirdPartyAiPanelItem { Field = "ghost", Label = "编的", Group = "常用控制", Widget = "switch" },
            ],
        };
        var spec = ThirdPartyAiSpecBuilder.Build(sheet, plan);

        Assert.NotNull(spec);
        Assert.True(spec!.AiGenerated);
        Assert.Equal(5, spec.Properties.Count);
        Assert.True(spec.Properties.Single(p => p.Name == "ai-power").Writable);
        var run = spec.Properties.Single(p => p.Name == "ai-run");
        Assert.True(run.Writable);
        Assert.Equal(ThirdPartyAiFields.ApplianceExtraSiid, run.Siid);
        Assert.Equal(ThirdPartyAiFields.ApplianceRunPiid, run.Piid);
        Assert.False(spec.Properties.Single(p => p.Name == "ai-status").Writable);
        Assert.False(spec.Properties.Single(p => p.Name == "ai-remaining").Writable);
        Assert.Equal("分钟", spec.Properties.Single(p => p.Name == "ai-remaining").Unit);
        var program = spec.Properties.Single(p => p.Name == "ai-program");
        Assert.True(program.Writable);
        Assert.True(program.HasRange);
        Assert.True(program.PreferStepper);
        Assert.Equal(0, program.Min);
        Assert.Equal(31, program.Max);
    }

    [Fact]
    public void StandardApplianceSheet_WasherAndOvenOnlyExposeTheirOwnProtocolFields()
    {
        var washer = new ThirdPartyDevice
        {
            Brand = "midea", Id = "202", Name = "洗衣机", Category = "washer", TypeName = "洗衣机",
        };
        var washerSheet = ThirdPartyStandardAiPanels.Appliance(washer, "美的", new DeviceSnapshot
        {
            Power = false, Status = "已关机", RemainingMinutes = 0,
            Raw = new Dictionary<string, object?>
            {
                ["program"] = 5, ["waterTemp"] = 6, ["spin"] = 7, ["waterLevel"] = 8,
            },
        });
        Assert.Contains(washerSheet.Fields, f => f.Key == "water-temp" && f.CurrentValue == "6" && f.Writable);
        Assert.Contains(washerSheet.Fields, f => f.Key == "spin" && f.CurrentValue == "7" && f.Writable);
        Assert.Contains(washerSheet.Fields, f => f.Key == "water-level" && f.CurrentValue == "8" && f.Writable);
        Assert.DoesNotContain(washerSheet.Fields, f => f.Key == "dryness");

        var oven = new ThirdPartyDevice
        {
            Brand = "midea", Id = "203", Name = "蒸烤箱", Category = "oven", TypeName = "蒸烤箱",
        };
        var ovenSheet = ThirdPartyStandardAiPanels.Appliance(oven, "美的", new DeviceSnapshot
        {
            Power = true, Running = true, Status = "工作中", RemainingMinutes = 18, CurrentTemp = 180,
            Raw = new Dictionary<string, object?> { ["door"] = false },
        });
        Assert.Contains(ovenSheet.Fields, f => f.Key == "current-temp" && f.CurrentValue == "180" && f.Unit == "°C");
        Assert.Contains(ovenSheet.Fields, f => f.Key == "door" && f.Kind == "bool" && !f.Writable && f.CurrentValue == "false");
        Assert.DoesNotContain(ovenSheet.Fields, f => f.Key == "run");
    }

    private static JsonArray Json(string text) => JsonNode.Parse(text)!.AsArray();
}