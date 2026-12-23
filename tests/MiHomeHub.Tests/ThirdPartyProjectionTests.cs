// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Services;
using MiHomeHub.Services.ThirdParty;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 第三方设备投影：did 前缀、电源键位与本地 AcSchema 是写路径翻译的依据。
/// 一旦有人改了常量而没改翻译，表现是「卡片点开关没反应」——这里先钉死。
/// </summary>
public class ThirdPartyProjectionTests
{
    private static ThirdPartyDevice Gree() => new()
    {
        Brand = "gree",
        Id = "502cc6aabbcc",
        Name = "客厅空调",
        Model = "KFR-35GW",
    };

    [Fact]
    public void Projection_UsesBrandPrefixedDidAndAcSemantics()
    {
        var dev = ThirdPartyProjection.Create(Gree(), "home-1");

        Assert.Equal("gree:502cc6aabbcc", dev.Did);
        Assert.Equal("客厅空调", dev.Name);
        Assert.Equal("home-1", dev.HomeId);
        Assert.True(dev.IsOnline);
        Assert.True(dev.IsAc);
        Assert.Equal("ac", dev.IconKey);
        Assert.True(dev.HasPower);
        Assert.Equal(ThirdPartyProjection.PowerSiid, dev.PowerSiid);
        Assert.Equal(ThirdPartyProjection.PowerPiid, dev.PowerPiid);
        Assert.Null(dev.Spec);   // 不挂云端规格：控制模型全部本地注入
    }

    [Fact]
    public void Projection_LandsInThirdPartySectionWithBrandBadge()
    {
        var dev = ThirdPartyProjection.Create(Gree(), "home-1");

        // 第三方设备不再混进「未分配房间」：首页单独一段「第三方」，卡片上带品牌角标
        Assert.Equal(ThirdPartyProjection.ThirdPartyRoomName, dev.RoomName);
        Assert.True(dev.IsThirdParty);
        Assert.Equal("格力", dev.ThirdPartyBrand);
        Assert.Equal("第三方设备 · 格力", dev.ThirdPartyTip);
    }

    [Theory]
    [InlineData("gree", "格力")]
    [InlineData("midea", "美的")]
    [InlineData("roborock", "石头")]
    [InlineData("tuya", "涂鸦")]
    [InlineData("haier", "海尔")]
    public void BrandLabel_MapsToChineseName(string brand, string expected)
    {
        Assert.Equal(expected, ThirdPartyProjection.BrandLabel(brand));
    }

    [Fact]
    public void Projection_AcSchemaMatchesWriteMapping()
    {
        var schema = ThirdPartyProjection.BuildAcSchema();

        Assert.True(schema.Valid);
        Assert.Equal(ThirdPartyProjection.ModeSiid, schema.ModeSiid);
        Assert.Equal(ThirdPartyProjection.ModePiid, schema.ModePiid);
        Assert.Equal(ThirdPartyProjection.TempSiid, schema.TempSiid);
        Assert.Equal(ThirdPartyProjection.TempPiid, schema.TempPiid);
        Assert.Equal(ThirdPartyProjection.FanSiid, schema.FanSiid);
        Assert.Equal(ThirdPartyProjection.FanPiid, schema.FanPiid);

        // 格力：0 自动 / 1 制冷 / 2 除湿 / 3 送风 / 4 制热；温度 16–30、0.5 档
        Assert.Equal(16, schema.TempMin);
        Assert.Equal(30, schema.TempMax);
        Assert.Equal(0.5, schema.TempStep, 3);
        Assert.Contains(schema.Modes, m => m.Value == 0);
        Assert.Contains(schema.Modes, m => m.Value == 1);
        Assert.Contains(schema.Modes, m => m.Value == 2);
        Assert.Contains(schema.Modes, m => m.Value == 3);
        Assert.Contains(schema.Modes, m => m.Value == 4);
        Assert.Contains(schema.Fans, f => f.Value == 0);
        Assert.Contains(schema.Fans, f => f.Value == 5);
    }

    /// <summary>
    /// 所有第三方品牌的协议能力统一进抽屉「协议能力（调试）」：空调与家电各给一行「支持：…」，
    /// 扫地机（有自己的能力表）与未知品类不给，免得两块内容重复打架。
    /// </summary>
    [Theory]
    [InlineData("air-conditioner", "支持：开关 · 模式 · 目标温度 · 风速")]
    [InlineData("washer", "支持：开关 · 调程序 / 水温 / 脱水 / 水位 · 启动 / 暂停 · 状态回读")]
    [InlineData("dryer", "支持：开关 · 调程序 / 干燥度 · 启动 / 暂停 · 状态回读")]
    [InlineData("oven", "支持：开关 · 模式 / 温度 / 时长开火 · 状态与腔温回读")]
    [InlineData("refrigerator", "支持：冷藏 / 冷冻温度 · 门状态 · 运行模式 · 能耗回读（只读）")]
    [InlineData("water-heater", "支持：开关 · 目标水温 · 零冷水 / 单次零冷水 / 水量增压 · 状态回读")]
    [InlineData("range-hood", "支持：仅识别品类（暂未接入状态读取）")]
    [InlineData("robot-vacuum", "支持：仅识别品类（暂未接入状态读取）")]
    [InlineData("midea-device", "支持：仅识别品类（暂未接入状态读取）")]
    [InlineData("washing-machine", "支持：仅识别品类（暂未接入状态读取）")]
    [InlineData("mower", "支持：仅识别品类（暂未接入状态读取）")]
    [InlineData("roborock-device", "支持：仅识别品类（暂未接入状态读取）")]
    [InlineData("vacuum", "")]
    [InlineData("mopping-machine", "支持：状态 · 电量回读（云端）")]
    [InlineData("", "")]
    public void ProtocolCapabilityText_CoversEveryThirdPartyCategory(string category, string expected)
    {
        Assert.Equal(expected, ThirdPartyHub.CapabilityTextOf(category));
    }

    /// <summary>调试区两行的优先级：扫地机能力位 &gt; 通用协议能力，谁有值谁显示，互不覆盖。</summary>
    [Fact]
    public void DebugInfo_PrefersVacuumCapabilityOverProtocolInfo()
    {
        var projected = ThirdPartyProjection.Create(Gree(), "home-1");
        Assert.False(projected.HasDebugInfo);

        projected.ApplyProtocolInfo("支持：开关 · 模式 · 目标温度 · 风速", "power=1  mode=1");
        Assert.True(projected.HasDebugInfo);
        Assert.Equal("支持：开关 · 模式 · 目标温度 · 风速", projected.DebugFeatureText);
        Assert.Equal("power=1  mode=1", projected.DebugDetailText);

        projected.ApplyVacuumInfo("支持：开始 / 暂停 · 吸力档", "固件 02.28.16");
        Assert.Equal("支持：开始 / 暂停 · 吸力档", projected.DebugFeatureText);
        Assert.Equal("固件 02.28.16", projected.DebugDetailText);
    }
}
