// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Models;
using MiHomeHub.Services.ThirdParty;
using MiHomeHub.Services.ThirdParty.Haier;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>海尔数字模型 → 合成规格：品类识别、面板映射（复用米家热水器 / 窗帘 / 家电 / 冰箱）与写回翻译。</summary>
public class HaierSpecBuilderTests
{
    private static HaierAttributeDef Step(
        string name, string desc, bool writable, string dataType = "Double",
        double min = 0, double max = 0, double step = 1, bool readable = true, string? value = "") => new()
    {
        Name = name,
        Desc = desc,
        Readable = readable,
        Writable = writable,
        HasValue = value != null,
        Kind = HaierValueKind.Step,
        DataType = dataType,
        Min = min,
        Max = max,
        Step = step,
    };

    private static HaierAttributeDef List(
        string name, string desc, bool writable, params (string Data, string Desc, HaierDataKind Kind)[] options) => new()
    {
        Name = name,
        Desc = desc,
        Readable = true,
        Writable = writable,
        HasValue = true,
        Kind = HaierValueKind.List,
        Options = options.Select(o => new HaierAttributeOption
        {
            Data = o.Data,
            Desc = o.Desc,
            DataKind = o.Kind,
        }).ToList(),
    };

    private static HaierDeviceInfo Info(string productName = "") => new()
    {
        DeviceId = "dev-1",
        DeviceName = "",
        ProductName = productName,
    };

    private static HaierLayout Build(IReadOnlyList<HaierAttributeDef> defs, HaierDeviceInfo? info = null)
    {
        var category = HaierSpecBuilder.DetectCategory(info ?? Info(), defs.ToDictionary(d => d.Name));
        var layout = HaierSpecBuilder.Build(defs, category);
        Assert.NotNull(layout);
        return layout!;
    }

    [Fact]
    public void DetectCategory_AcCurtainWaterHeaterApplianceAndKeywordFallback()
    {
        var ac = new[]
        {
            List("onOffStatus", "开关", true, ("true", "开", HaierDataKind.Bool), ("false", "关", HaierDataKind.Bool)),
            List("operationMode", "模式", true, ("0", "自动", HaierDataKind.String), ("1", "制冷", HaierDataKind.String)),
            Step("targetTemperature", "目标温度", true, "Double", 16, 30, 0.5),
            Step("windSpeed", "风速", true, "Integer", 1, 5, 1),
        };
        Assert.Equal(HaierSpecBuilder.CategoryAc, HaierSpecBuilder.DetectCategory(Info(), ac.ToDictionary(d => d.Name)));

        // 多风口机型：只有 windSpeedL/R 没有 windSpeed 也算空调
        var multiVent = new[]
        {
            List("operationMode", "模式", true, ("0", "自动", HaierDataKind.String), ("1", "制冷", HaierDataKind.String)),
            Step("targetTemperature", "目标温度", true, "Double", 16, 30, 0.5),
            Step("windSpeedL", "左风速", true, "Integer", 1, 5, 1),
            Step("windSpeedR", "右风速", true, "Integer", 1, 5, 1),
        };
        Assert.Equal(HaierSpecBuilder.CategoryAc, HaierSpecBuilder.DetectCategory(Info(), multiVent.ToDictionary(d => d.Name)));

        var gasHeater = new[]
        {
            Step("outWaterTemp", "出水温度", false, "Double"),
            Step("targetTemp", "设定温度", true, "Integer", 35, 60, 1),
            Step("totalUseGasL", "累计用气量", false, "Double"),
        };
        Assert.Equal(HaierSpecBuilder.CategoryWaterHeater,
            HaierSpecBuilder.DetectCategory(Info(), gasHeater.ToDictionary(d => d.Name)));

        var curtain = new[] { Step("openDegree", "开合度", true, "Integer", 0, 100, 1) };
        Assert.Equal(HaierSpecBuilder.CategoryCurtain,
            HaierSpecBuilder.DetectCategory(Info(), curtain.ToDictionary(d => d.Name)));

        // 洗碗机 / 冰箱这类没有唯一特征属性的：按产品名关键词兜底
        Assert.Equal(HaierSpecBuilder.CategoryDishwasher,
            HaierSpecBuilder.DetectCategory(Info("13套嵌入式洗碗机"), new Dictionary<string, HaierAttributeDef>()));
        Assert.Equal(HaierSpecBuilder.CategoryRefrigerator,
            HaierSpecBuilder.DetectCategory(Info("十字对开门冰箱"), new Dictionary<string, HaierAttributeDef>()));
    }

    [Fact]
    public void GasWaterHeater_BuildsMijiaWaterHeaterPanelAndWritesIntTarget()
    {
        var defs = new[]
        {
            List("onOffStatus", "开关", true, ("true", "开", HaierDataKind.Bool), ("false", "关", HaierDataKind.Bool)),
            Step("outWaterTemp", "出水温度", false, "Double", value: "42"),
            Step("targetTemp", "设定温度", true, "Integer", 35, 60, 1, value: "45"),
        };
        var layout = Build(defs, Info("燃气热水器"));
        Assert.Equal(HaierSpecBuilder.CategoryWaterHeater, layout.Category);

        var dev = ThirdPartyProjection.Create(new ThirdPartyDevice
        {
            Brand = "haier",
            Id = "dev-1",
            Name = "",
            TypeName = "燃气热水器",
            Category = layout.Category,
            Cipher = "云端",
        }, "home-1");
        Assert.Equal("haier:dev-1", dev.Did);
        Assert.StartsWith("urn:miot-spec-v2:device:water-heater:", dev.SpecType);
        Assert.Equal("海尔燃气热水器", dev.Name);

        dev.ApplySpec(layout.Spec);
        Assert.True(dev.IsWaterHeater);
        Assert.True(dev.HasWaterHeaterPanel);
        Assert.True(dev.HasPower);
        Assert.Equal(2, dev.PowerSiid);
        Assert.Equal(1, dev.PowerPiid);

        var schema = dev.WaterHeaterSchema!;
        Assert.True(schema.HasTargetTemp);
        Assert.Equal(35, schema.TempMin);
        Assert.Equal(60, schema.TempMax);
        Assert.False(schema.HasModes);

        var target = layout.Find(2, 2)!;
        Assert.Equal("target-temperature", target.PropName);
        Assert.Equal("targetTemp", target.Attr);
        // dataType Integer → 写回必须是整数（不是字符串也不是小数）
        var payload = target.ToPayload(45.0);
        Assert.IsType<long>(payload);
        Assert.Equal(45L, payload);
        // 当前水温在 2/3，只读数值
        var current = layout.Find(2, 3)!;
        Assert.Equal(42d, (double?)current.ToDisplay("42"));
        Assert.False(current.Writable);
    }

    [Fact]
    public void ElectricWaterHeater_FiltersZeroHeatingModeAndWritesStringSetter()
    {
        var defs = new[]
        {
            List("onOffStatus", "开关", true, ("true", "开", HaierDataKind.Bool), ("false", "关", HaierDataKind.Bool)),
            Step("targetTemperature", "设定温度", false, "Integer", 30, 80, 1, value: "50"),
            Step("currentTemperature", "当前水温", false, "Double", value: "36.5"),
            Step("scourTargetTemp", "洗浴温度", true, "Integer", 35, 75, 1, value: "50"),
            List("heatingMode", "加热模式", true,
                ("0", "未设置", HaierDataKind.String), ("1", "即时加热", HaierDataKind.String), ("2", "预约", HaierDataKind.String)),
        };
        var layout = Build(defs);
        Assert.Equal(HaierSpecBuilder.CategoryWaterHeater, layout.Category);

        var target = layout.Find(2, 2)!;
        Assert.Equal("scourTargetTemp", target.Attr);
        Assert.Equal("targetTemperature", target.ReadAttr);
        // 电热水器洗浴温度 dataType Integer 但云端要字符串
        Assert.Equal("50", target.ToPayload(50));
        Assert.Equal("52", target.ToPayload(52.4));

        var mode = layout.Find(2, 4)!;
        Assert.Equal("heatingMode", mode.Attr);
        Assert.Equal(2, mode.Options.Count);   // data == "0" 不算可选模式
        Assert.Equal("1", mode.Options[0].Data);
        Assert.Equal(0, Assert.IsType<int>(mode.ToDisplay("1"))); // 原始值 "1" → 下拉第 0 项
        Assert.Equal(1, Assert.IsType<int>(mode.ToDisplay("2")));
    }

    [Fact]
    public void Curtain_MapsMotorButtonsAndPositionRange()
    {
        var defs = new[]
        {
            List("onOffStatus", "开关", true, ("true", "开", HaierDataKind.Bool), ("false", "关", HaierDataKind.Bool)),
            List("pause", "暂停", true, ("true", "暂停", HaierDataKind.Bool)),
            Step("openDegree", "开合度", true, "Integer", 0, 100, 1, value: "30"),
        };
        var layout = Build(defs);
        Assert.Equal(HaierSpecBuilder.CategoryCurtain, layout.Category);

        var dev = ThirdPartyProjection.Create(new ThirdPartyDevice
        {
            Brand = "haier",
            Id = "dev-1",
            Name = "卧室窗帘",
            Category = layout.Category,
            Cipher = "云端",
        }, "home-1");
        dev.ApplySpec(layout.Spec);
        Assert.True(dev.IsCurtainLike);
        Assert.NotNull(dev.CurtainSchema);

        var motor = layout.Spec.Properties.First(p => p.Name == "motor-control");
        Assert.Equal(3, motor.Options.Count);
        Assert.Equal(30d, (double?)layout.Find(2, 2)!.ToDisplay("30"));
        var target = layout.Find(2, 3)!;
        Assert.True(target.Writable);
        Assert.Equal(100, target.Max);
        Assert.Equal(50L, target.ToPayload(50.4));
    }

    [Fact]
    public void Dishwasher_SynthesizesApplianceSpecAcceptedByApplianceWorkSchema()
    {
        var defs = new[]
        {
            List("onOffStatus", "开关", true, ("true", "开", HaierDataKind.Bool), ("false", "关", HaierDataKind.Bool)),
            List("status", "工作状态", false,
                ("0", "待机", HaierDataKind.String), ("1", "洗涤", HaierDataKind.String), ("2", "完成", HaierDataKind.String)),
            Step("left-time", "剩余时间", false, "Integer", value: "75"),
            List("washprog", "洗涤程序", false, ("0", "标准洗", HaierDataKind.String), ("1", "强力洗", HaierDataKind.String)),
        };
        // 没给产品名也能按可控的 status 属性认出洗碗机品类（用产品名关键词确认）
        var layout = Build(defs, Info("洗碗机"));
        Assert.Equal(HaierSpecBuilder.CategoryDishwasher, layout.Category);

        var dev = ThirdPartyProjection.Create(new ThirdPartyDevice
        {
            Brand = "haier",
            Id = "dev-1",
            Name = "",
            TypeName = "洗碗机",
            Category = layout.Category,
            Cipher = "云端",
        }, "home-1");
        // 海尔的洗碗机不能套美的规格
        Assert.DoesNotContain("midea", dev.SpecType);
        dev.ApplySpec(layout.Spec);
        Assert.True(dev.IsAppliance);
        Assert.True(dev.HasAppliancePanel);

        var schema = dev.ApplianceWorkSchema;
        Assert.NotNull(schema);
        Assert.True(schema!.Valid);
        Assert.True(schema.HasStatus);
        Assert.Equal(3, schema.StatusOptions.Count);
        Assert.Equal("分钟", schema.LeftTimeUnit);
        Assert.Equal(75, schema.LeftTimeToMinutes(75));

        // status 原始值 "1" → 下标 1（洗涤）；washprog 强制可写
        Assert.Equal(1, Assert.IsType<int>(layout.Find(2, 2)!.ToDisplay("1")));
        Assert.True(layout.Find(9, 1)?.Writable ?? false);

        var map = new Dictionary<(string Did, int Siid, int Piid), object?>
        {
            [(dev.TargetDid, 2, 2)] = layout.Find(2, 2)!.ToDisplay("1"),
            [(dev.TargetDid, 2, 3)] = layout.Find(2, 3)!.ToDisplay("75"),
        };
        dev.ApplyApplianceWorkStates(map);
        Assert.Equal("洗涤", dev.ApplianceStatusText);
        Assert.Equal(75, dev.ApplianceRemainMinutes);
    }

    [Fact]
    public void Refrigerator_UsesOwnSpecTypeAndReadsTemperatures()
    {
        var defs = new[]
        {
            List("onOffStatus", "开关", true, ("true", "开", HaierDataKind.Bool), ("false", "关", HaierDataKind.Bool)),
            Step("fridgeTemp", "冷藏室温度", false, "Double", value: "4"),
            Step("freezerTemp", "冷冻室温度", false, "Double", value: "-18"),
            Step("targetFridgeTemp", "冷藏设定温度", true, "Integer", 2, 8, 1, value: "4"),
        };
        var layout = Build(defs, Info("对开门冰箱"));
        Assert.Equal(HaierSpecBuilder.CategoryRefrigerator, layout.Category);

        var dev = ThirdPartyProjection.Create(new ThirdPartyDevice
        {
            Brand = "haier",
            Id = "dev-1",
            Name = "",
            TypeName = "对开门冰箱",
            Category = layout.Category,
            Cipher = "云端",
        }, "home-1");
        Assert.StartsWith("urn:miot-spec-v2:device:refrigerator:", dev.SpecType);
        Assert.True(dev.IsRefrigerator);
        dev.ApplySpec(layout.Spec);
        Assert.True(dev.HasAppliancePanel);
        // 只读温度读数进「更多控制」区
        Assert.Contains(layout.Spec.Properties, p => p.Name == "haier-fridgetemp" && !p.Writable && p.IsNumeric);
        Assert.True(layout.Find(9, 3)?.Writable ?? false);
    }

    [Fact]
    public void GenericDevice_KeepsUnknownWritableAttributesAsControls()
    {
        var defs = new[]
        {
            List("onOffStatus", "开关", true, ("true", "开", HaierDataKind.Bool), ("false", "关", HaierDataKind.Bool)),
            Step("humidity", "湿度", false, "Integer", value: "45"),
            List("lightMode", "氛围灯", true, ("0", "关", HaierDataKind.Number), ("1", "开", HaierDataKind.Number)),
        };
        var layout = Build(defs, Info("智家小夜灯"));
        Assert.Equal(HaierSpecBuilder.CategoryGeneric, layout.Category);
        Assert.False(string.IsNullOrEmpty(HaierSpecBuilder.TypeNameOf(layout.Category)));
        // 可写列表选项写回保持原始 JSON 类型（数字 0/1）
        var prop = layout.Find(9, 2)!;
        Assert.IsType<long>(prop.ToPayload(1d));
    }
}

