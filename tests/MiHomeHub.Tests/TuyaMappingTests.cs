// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json.Nodes;
using MiHomeHub.Models;
using MiHomeHub.Services.ThirdParty;
using MiHomeHub.Services.ThirdParty.Tuya;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 涂鸦功能点翻译：亮度 10–1000 与 1–100 的换算、枚举下标与字符串的往返，
/// 出错的表现是「滑杆拖了但灯不变」或「模式选完弹回原值」——这里先钉死。
/// </summary>
public class TuyaMappingTests
{
    private static JsonArray Json(string text) => JsonNode.Parse(text)!.AsArray();

    private static JsonArray LightFunctions() => Json("""
    [
      { "code": "switch_led", "type": "Boolean", "values": "{}" },
      { "code": "bright_value", "type": "Integer",
        "values": "{\"min\":10,\"max\":1000,\"scale\":0,\"step\":1}" },
      { "code": "temp_value", "type": "Integer",
        "values": "{\"min\":0,\"max\":1000,\"scale\":0,\"step\":1}" }
    ]
    """);

    [Fact]
    public void Light_IsProjectedAsLightSpec_WithOnAndBrightness()
    {
        var layout = TuyaSpecBuilder.Build("dj", LightFunctions(), new JsonArray());

        Assert.Equal("light", layout.Category);
        Assert.Equal(ThirdPartyProjection.TuyaLightSpecType, layout.SpecType);
        Assert.True(layout.Spec.Valid);
        Assert.NotNull(layout.Spec.FindProp(2, 1));   // 开关
        Assert.NotNull(layout.Spec.FindProp(2, 2));   // 亮度
        Assert.NotNull(layout.Spec.FindProp(2, 3));   // 色温
    }

    [Fact]
    public void Brightness_ScalesBetweenPercentAndRaw()
    {
        var layout = TuyaSpecBuilder.Build("dj", LightFunctions(), new JsonArray());
        var binding = layout.Find(2, 2);
        Assert.NotNull(binding);

        // 云端 500 → 界面 50%，写回 50% → 云端 500
        Assert.Equal(50, binding!.ToDisplay(JsonValue.Create(500)));
        Assert.Equal(500, binding.ToRaw(50)!.GetValue<int>());
    }

    [Fact]
    public void Enum_MapsIndexToTuyaString()
    {
        var functions = Json("""
        [
          { "code": "switch", "type": "Boolean", "values": "{}" },
          { "code": "mode", "type": "Enum", "values": "{\"range\":[\"cold\",\"hot\",\"auto\"]}" }
        ]
        """);
        var layout = TuyaSpecBuilder.Build("kt", functions, new JsonArray());
        var mode = layout.Find(2, 2);

        Assert.NotNull(mode);
        Assert.Equal(1, mode!.ToDisplay(JsonValue.Create("hot")));
        Assert.Equal("auto", mode.ToRaw(2)!.GetValue<string>());
        Assert.Equal(3, layout.Spec.FindProp(2, 2)!.Options.Count);
        Assert.Equal("制冷", layout.Spec.FindProp(2, 2)!.Options[0].Label);
    }

    [Fact]
    public void MultiGangSwitch_GetsOneChannelPerDp()
    {
        var functions = Json("""
        [
          { "code": "switch_1", "type": "Boolean", "values": "{}" },
          { "code": "switch_2", "type": "Boolean", "values": "{}" }
        ]
        """);
        var layout = TuyaSpecBuilder.Build("kg", functions, new JsonArray());

        Assert.Equal("switch", layout.Category);
        Assert.Equal(2, layout.Spec.Properties.Count);
        Assert.Equal(2, layout.Find(2, 1)!.Siid);
        Assert.Equal(3, layout.Find(3, 1)!.Siid);
        Assert.Equal("switch_2", layout.Find(3, 1)!.Code);
    }

    [Theory]
    [InlineData("dj", "light")]
    [InlineData("dd", "light")]
    [InlineData("cz", "outlet")]
    [InlineData("kg", "switch")]
    [InlineData("kt", "air-conditioner")]
    [InlineData("kj", "air-purifier")]
    [InlineData("fs", "fan")]
    [InlineData("cwwsq", "feeder")]
    [InlineData("cl", "smart-curtain")]
    [InlineData("rs", "water-heater")]
    [InlineData("xy", "washing-machine")]
    [InlineData("wsdcg", "thermo-hygrometer")]
    [InlineData("yb", "bathroom-heater")]
    [InlineData("sd", "robot-vacuum")]
    [InlineData("weird-category", "tuya-device")]
    public void Category_IsNormalized(string tuya, string expected) =>
        Assert.Equal(expected, TuyaSpecBuilder.NormalizeCategory(tuya));

    /// <summary>
    /// 喂食器：开关必须落在 pet-feeder 服务里。落进 switch 服务就会被当成一路墙开通道，
    /// 抽屉里铺一块白色 86 型键面，出粮、电量这些真正的功能一个都露不出来。
    /// </summary>
    [Fact]
    public void Feeder_ExposesPowerFeedAndReadings()
    {
        var functions = JsonNode.Parse("""
        [
          {"code":"switch","type":"Boolean","values":"{}"},
          {"code":"manual_feed","type":"Integer","values":"{\"min\":1,\"max\":20,\"scale\":0,\"step\":1}"},
          {"code":"meal_plan","type":"Raw","values":"{}"}
        ]
        """)!.AsArray();
        var status = JsonNode.Parse("""
        [
          {"code":"feed_state","type":"Enum","values":"{\"range\":[\"standby\",\"feeding\",\"done\"]}"},
          {"code":"battery_percentage","type":"Integer","values":"{\"min\":0,\"max\":100,\"scale\":0,\"step\":1}"},
          {"code":"charge_state","type":"Boolean","values":"{}"}
        ]
        """)!.AsArray();

        var layout = TuyaSpecBuilder.Build("cwwsq", functions, status);

        Assert.Equal("feeder", layout.Category);
        Assert.Equal(TuyaSpecBuilder.FeederSpecType, layout.SpecType);

        var on = layout.Find(2, 1)!;
        Assert.Equal("switch", on.Code);
        Assert.NotEqual("switch", layout.Spec.Properties.Single(p => p.Piid == 1 && p.Siid == 2).ServiceName);

        var feed = layout.Find(2, 2)!;
        Assert.Equal("manual_feed", feed.Code);
        Assert.True(feed.ToDisplay(JsonValue.Create(3)) is 3);
        Assert.Equal(6, feed.ToRaw(6)!.GetValue<int>());

        // 出粮份数只列成可选项：首屏「喂食」面板单选份数，点「立即喂食」才下发
        var feedProp = layout.Spec.Properties.Single(p => p.Siid == 2 && p.Piid == 2);
        Assert.Equal(SpecControlKind.Choice, feedProp.Kind);
        Assert.Equal(10, feedProp.Options.Count);   // 量程 1–20 只列到 10 份
        Assert.Equal("1 份", feedProp.Options[0].Label);
        Assert.Equal("10 份", feedProp.Options[9].Label);

        var state = layout.Find(3, 1)!;
        Assert.Equal(1, state.ToDisplay(JsonValue.Create("feeding")));
        Assert.Equal("done", state.ToRaw(2)!.GetValue<string>());

        Assert.Equal("battery_percentage", layout.Find(3, 2)!.Code);
        Assert.Equal("charge_state", layout.Find(3, 3)!.Code);
    }

    /// <summary>
    /// 协议能力摘要：功能点表的每一项都要露出来（面板没做成控件的那几条也在），
    /// 当前值取最近一拍的状态——喂食器这类厂家自定义 DP 多的设备就靠它看全能力。
    /// </summary>
    [Fact]
    public void ProtocolSummary_ListsEveryFunctionAndCurrentValue()
    {
        var functions = Json("""
        [
          { "code": "switch", "type": "Boolean", "values": "{}" },
          { "code": "manual_feed", "type": "Integer", "values": "{\"min\":1,\"max\":20,\"scale\":0,\"step\":1}" },
          { "code": "meal_plan", "type": "Raw", "values": "{}" }
        ]
        """);
        var statusDefs = Json("""
        [
          { "code": "feed_state", "type": "Enum", "values": "{\"range\":[\"standby\",\"feeding\",\"done\"]}" },
          { "code": "battery_percentage", "type": "Integer", "values": "{\"min\":0,\"max\":100,\"scale\":0,\"step\":1}" },
          { "code": "charge_state", "type": "Boolean", "values": "{}" }
        ]
        """);
        var layout = TuyaSpecBuilder.Build("cwwsq", functions, statusDefs);

        var status = new Dictionary<string, JsonNode?>
        {
            ["feed_state"] = JsonValue.Create("feeding"),
            ["battery_percentage"] = JsonValue.Create(87),
        };
        var (feature, detail) = TuyaSpecBuilder.DescribeProtocol(layout, status);

        Assert.Contains("manual_feed（1–20）", feature);
        Assert.Contains("meal_plan（原始数据）", feature);
        Assert.Contains("（3 项）", feature);
        Assert.Contains("功能表 6 项（功能 3 / 状态 3）", detail);
        Assert.Contains("feed_state=feeding", detail);
        Assert.Contains("battery_percentage=87", detail);
        // 没上报过的状态点不编一个假值出来
        Assert.DoesNotContain("charge_state=", detail);
    }

    /// <summary>
    /// 专用面板没覆盖到的可写功能点也要变成能操作的控件：
    /// 布尔→开关、枚举→分段按钮、带量程的整数→滑杆；原始数据（如喂食计划）没有安全编辑方式，不进面板。
    /// </summary>
    [Fact]
    public void UnmappedWritableFunctions_GetGenericControls()
    {
        var functions = Json("""
        [
          { "code": "switch_1", "type": "Boolean", "values": "{}" },
          { "code": "pour_size", "type": "Integer",
            "values": "{\"min\":1,\"max\":10,\"scale\":0,\"step\":1,\"unit\":\"份\"}" },
          { "code": "work_mode", "type": "Enum", "values": "{\"range\":[\"auto\",\"manual\"]}" },
          { "code": "factory_reset", "type": "Boolean", "values": "{}" },
          { "code": "meal_plan", "type": "Raw", "values": "{}" }
        ]
        """);
        var layout = TuyaSpecBuilder.Build("kg", functions, new JsonArray());

        var props = layout.Spec.Properties.Where(p => p.ServiceName == "extra-control").ToList();
        // 开关已由通道面板覆盖，不再重复铺一条；原始数据不生成控件
        Assert.Equal(3, props.Count);
        Assert.All(props, p => Assert.True(p.Writable));

        var pour = props.Single(p => p.Desc == "pour_size");
        Assert.True(pour.HasRange);
        Assert.Equal(1, pour.Min);
        Assert.Equal(10, pour.Max);
        Assert.Equal(TuyaValueShape.Int, layout.Find(pour.Siid, pour.Piid)!.Shape);

        var mode = props.Single(p => p.Desc == "work_mode");
        Assert.Equal(2, mode.Options.Count);
        Assert.Equal("auto", layout.Find(mode.Siid, mode.Piid)!.Range[0]);

        Assert.Contains(props, p => p.Desc == "factory_reset");
        Assert.DoesNotContain(props, p => p.Desc == "meal_plan");
    }

    /// <summary>
    /// 喂食计划解码：5 字节一条 [启用][时][分][份数][星期掩码]。
    /// blob 取自真机（meal_plan DP），思路是「09:00 2 份 + 12:00 / 18:00 / 21:00 各 2 份」。
    /// </summary>
    [Fact]
    public void MealPlan_DecodesRealDeviceBlob()
    {
        var lines = TuyaFeederPlan.Parse("fwkAAgf/DAACAX8SAAIBfxUAAgE=");

        Assert.Equal(4, lines.Count);
        Assert.Equal("周一 周二 周三 09:00 · 2 份", lines[0]);
        Assert.Equal("周一 12:00 · 2 份", lines[1]);
        Assert.Equal("周一 18:00 · 2 份", lines[2]);
        Assert.Equal("周一 21:00 · 2 份", lines[3]);
    }

    /// <summary>读不懂的计划（非 base64 / 字段越界）宁可当没有，也不能把错时间喂出去。</summary>
    [Fact]
    public void MealPlan_IgnoresGarbage()
    {
        Assert.Empty(TuyaFeederPlan.Parse(""));
        Assert.Empty(TuyaFeederPlan.Parse("not base64!!"));
        // 小时 25 越界：整条丢掉
        Assert.Empty(TuyaFeederPlan.Parse(Convert.ToBase64String(new byte[] { 1, 25, 0, 2, 0x01 })));
    }

    /// <summary>
    /// 喂食计划编辑：编码必须按约定 5 字节 [0x7F][时][分][份数][星期掩码] 输出，
    /// 真机这份「周一 09/12/18/21 点各 2 份」编出来要和设备当前的 blob 一模一样；
    /// 改完再解回来也要一致。
    /// </summary>
    [Fact]
    public void MealPlan_EncodesRealDeviceScheduleRoundTrip()
    {
        var items = new List<TuyaFeederPlanItem>
        {
            new(21, 0, 2, 0x01),
            new(9, 0, 2, 0x01),
            new(12, 0, 2, 0x01),
            new(18, 0, 2, 0x01),
        };
        var encoded = TuyaFeederPlan.Encode(items);
        Assert.Equal("fwkAAgF/DAACAX8SAAIBfxUAAgE=", encoded);

        var parsed = TuyaFeederPlan.ParseItems(encoded);
        Assert.Equal(4, parsed.Count);
        Assert.Equal("周一 09:00 · 2 份", parsed[0].Describe());
        Assert.Equal("周一 12:00 · 2 份", parsed[1].Describe());
        Assert.Equal("周一 18:00 · 2 份", parsed[2].Describe());
        Assert.Equal("周一 21:00 · 2 份", parsed[3].Describe());

        // 多天 + 不同份数：每天 08:00 3 份
        var daily = TuyaFeederPlan.Encode([new TuyaFeederPlanItem(8, 0, 3, 0x7F)]);
        var back = TuyaFeederPlan.ParseItems(daily).Single();
        Assert.Equal("每天 08:00 · 3 份", back.Describe());
    }

    /// <summary>空计划 / 没选星期 / 份数超限都不让编码，避免把错计划下发到设备。</summary>
    [Fact]
    public void MealPlan_EncodeRejectsInvalid()
    {
        Assert.Throws<ArgumentException>(() => TuyaFeederPlan.Encode([]));
        Assert.Throws<ArgumentException>(() => TuyaFeederPlan.Encode([new TuyaFeederPlanItem(8, 0, 1, 0)]));
        Assert.Throws<ArgumentException>(() => TuyaFeederPlan.Encode([new TuyaFeederPlanItem(8, 0, 11, 0x7F)]));
        Assert.Throws<ArgumentException>(() => TuyaFeederPlan.Encode([new TuyaFeederPlanItem(24, 0, 1, 0x7F)]));
    }

    /// <summary>
    /// 端到端：Provider 归一化一次、Build 再归一化一次，喂食器仍要落到 feeder。
    /// 面板最终由 <c>MijiaDevice.ApplySpec</c> 决定：开关要变成「电源卡」，
    /// 不能变成一路墙开通道（否则抽屉里就是那块白色 86 型键面）。
    /// </summary>
    [Fact]
    public void Feeder_ProjectsToPowerCardInsteadOfRocker()
    {
        var functions = JsonNode.Parse("""
        [{"code":"switch","type":"Boolean","values":"{}"},
         {"code":"manual_feed","type":"Integer","values":"{\"min\":1,\"max\":20,\"scale\":0,\"step\":1}"}]
        """)!.AsArray();
        var status = JsonNode.Parse("""
        [{"code":"battery_percentage","type":"Integer","values":"{\"min\":0,\"max\":100,\"scale\":0,\"step\":1}"}]
        """)!.AsArray();

        var normalized = TuyaSpecBuilder.NormalizeCategory("cwwsq");
        Assert.Equal("feeder", normalized);
        Assert.Equal("feeder", TuyaSpecBuilder.NormalizeCategory(normalized));   // 幂等

        var layout = TuyaSpecBuilder.Build(normalized, functions, status);
        var dev = ThirdPartyProjection.Create(new MiHomeHub.Services.ThirdParty.ThirdPartyDevice
        {
            Brand = "tuya",
            Id = "6cf14f92e0e6819f3fedia",
            Category = normalized,
            Model = "tuya.DUW22-WBR3",
        }, "home-1");

        dev.ApplySpec(layout.Spec);

        Assert.False(dev.HasChannels);
        Assert.True(dev.HasPower);
        Assert.True(dev.ShowPowerCard);
        Assert.Equal(2, dev.PowerSiid);
        Assert.Equal(1, dev.PowerPiid);
    }

    /// <summary>涂鸦官方品类码表：见过的品类都认成品类 + 中文名，7 个已接专用面板的记 Implemented。</summary>
    [Theory]
    [InlineData("cl", "smart-curtain", "窗帘", false)]
    [InlineData("rs", "water-heater", "热水器", false)]
    [InlineData("xy", "washing-machine", "洗衣机", false)]
    [InlineData("wsdcg", "thermo-hygrometer", "温湿度传感器", false)]
    [InlineData("yb", "bathroom-heater", "浴霸", false)]
    [InlineData("sd", "robot-vacuum", "扫地机器人", false)]
    [InlineData("ms", "smart-lock", "家用门锁", false)]
    [InlineData("sp", "ip-camera", "智能摄像机", false)]
    [InlineData("kt", "air-conditioner", "空调", true)]
    [InlineData("cwwsq", "feeder", "宠物喂食器", true)]
    public void Catalog_RecognizesTuyaCategories(string code, string category, string typeName, bool implemented)
    {
        var info = TuyaDeviceCatalog.Of(code);

        Assert.Equal(category, info.Category);
        Assert.Equal(typeName, info.TypeName);
        Assert.Equal(implemented, info.Support == TuyaSupport.Implemented);
        // 幂等：归一化后的品类名再查还是一样的结果
        Assert.Equal(category, TuyaDeviceCatalog.Of(category).Category);
    }

    [Fact]
    public void Catalog_UnknownCodeStaysGenericInsteadOfSwitch()
    {
        Assert.Equal(TuyaDeviceCatalog.GenericCategory, TuyaDeviceCatalog.Normalize("weird-category"));
        Assert.Equal(TuyaDeviceCatalog.GenericCategory, TuyaDeviceCatalog.Normalize(TuyaDeviceCatalog.GenericCategory));
        Assert.Equal("设备", TuyaDeviceCatalog.TypeNameOf("weird-category"));
        Assert.False(TuyaDeviceCatalog.IsImplemented("weird-category"));
    }

    /// <summary>
    /// 认出来但没做专用面板的品类（如窗帘）：不套「开关」绑定、不落回空调，凭自己的功能点表生成通用控件。
    /// </summary>
    [Fact]
    public void UnimplementedCategory_DoesNotPretendSwitchOrAc()
    {
        var functions = JsonNode.Parse("""
        [{"code":"switch","type":"Boolean","values":"{}"},
         {"code":"percent_control","type":"Integer","values":"{\"min\":0,\"max\":100,\"scale\":0,\"step\":1}"}]
        """)!.AsArray();

        var layout = TuyaSpecBuilder.Build("cl", functions, new JsonArray());

        Assert.Equal("smart-curtain", layout.Category);
        Assert.Equal("urn:miot-spec-v2:device:smart-curtain:0000A000:tuya:1", layout.SpecType);
        Assert.Null(layout.Find(2, 1));   // 没有假开关绑定
        Assert.NotEmpty(layout.Spec.Properties);
        Assert.All(layout.Spec.Properties, p => Assert.Equal("extra-control", p.ServiceName));

        var dev = ThirdPartyProjection.Create(new MiHomeHub.Services.ThirdParty.ThirdPartyDevice
        {
            Brand = "tuya",
            Id = "6cf14f92e0e6819f3fedia",
            Category = layout.Category,
            Model = "tuya.CURTAIN-1",
        }, "home-1");

        Assert.Equal("涂鸦窗帘", dev.Name);
        Assert.False(dev.IsAc);
        Assert.Null(dev.AcSchema);
        Assert.False(dev.HasPower);
        Assert.Equal("device", dev.IconKey);
        Assert.Equal(layout.SpecType, dev.SpecType);

        // 通用控件也要进轮询清单，云端状态才会回填到滑杆 / 按钮上
        dev.ApplySpec(layout.Spec);
        var query = MiHomeHub.Services.DeviceState.DeviceStateReader.BuildQuery(
            new[] { dev }, drawerDevice: null, includeMetrics: false, now: 1000);
        Assert.Contains(query, k => k.Did == dev.TargetDid && k.Siid == 9 && k.Piid == 1);
    }

    [Fact]
    public void Region_KeyRoundTrip()
    {
        foreach (var region in new[]
                 {
                     TuyaRegion.China, TuyaRegion.UsWest, TuyaRegion.UsEast,
                     TuyaRegion.EuCentral, TuyaRegion.EuWest, TuyaRegion.India, TuyaRegion.Singapore,
                 })
        {
            Assert.Equal(region, TuyaCloudClient.ParseRegion(TuyaCloudClient.RegionKey(region)));
        }
    }
}
