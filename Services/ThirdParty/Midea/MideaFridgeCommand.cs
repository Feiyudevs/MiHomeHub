// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;

namespace MiHomeHub.Services.ThirdParty.Midea;

/// <summary>
/// 冰箱（0xCA）状态（品牌原始值）：字段与位定义照 midea-local 的 <c>CAGeneralMessageBody</c>，
/// 温度 / 门 / 能耗 / 运行模式 / 保鲜净化开关 / 速冷速冻剩余分钟都在同一条定长报文里。
/// </summary>
internal sealed class MideaFridgeState
{
    /// <summary>冷藏室通电（协议里 0x00 是开、非 0 是关）。</summary>
    public bool FridgePower { get; set; } = true;

    public bool FreezerPower { get; set; } = true;

    public int FridgeSetTemp { get; set; }

    public int FreezerSetTemp { get; set; }

    /// <summary>变温区设定温度（0 表示该型号没有变温区）。</summary>
    public int FlexSetTemp { get; set; }

    public int RightFlexSetTemp { get; set; }

    public double? FridgeTemp { get; set; }

    public double? FreezerTemp { get; set; }

    public double? FlexTemp { get; set; }

    public double? RightFlexTemp { get; set; }

    public bool FridgeDoorOpen { get; set; }

    public bool FreezerDoorOpen { get; set; }

    public bool BarDoorOpen { get; set; }

    public bool FlexDoorOpen { get; set; }

    /// <summary>最近 24 小时耗电量（Wh，整点刷新）。</summary>
    public int EnergyWh { get; set; }

    public bool HasError { get; set; }

    // ===== 运行模式（body[1] 八个位）=====

    /// <summary>速冷。</summary>
    public bool CodeMode { get; set; }

    /// <summary>速冻。</summary>
    public bool FreezingMode { get; set; }

    /// <summary>智能模式。</summary>
    public bool SmartMode { get; set; }

    /// <summary>节能模式。</summary>
    public bool EnergySavingMode { get; set; }

    /// <summary>假日 / 长假模式。</summary>
    public bool HolidayMode { get; set; }

    /// <summary>保湿（恒温恒湿）。</summary>
    public bool MoisturizeMode { get; set; }

    /// <summary>保鲜模式。</summary>
    public bool PreservationMode { get; set; }

    /// <summary>深冻 / 极冻（锁鲜）。</summary>
    public bool AcmeFreezingMode { get; set; }

    // ===== 速冷 / 速冻倒计时 =====

    public int FastColdMinute { get; set; }

    public int FastFreezeMinute { get; set; }

    // ===== 保鲜 / 净化 / 湿度（长报文才有）=====

    public bool MicrocrystalFresh { get; set; }

    public bool DryZone { get; set; }

    public bool ElectronicSmell { get; set; }

    /// <summary>湿度档位原始值（body[27] 高 3 位）。</summary>
    public int HumidityLevel { get; set; }

    public int HumiditySetting { get; set; }

    public bool SmartHumidity { get; set; }

    /// <summary>给界面看的一句状态：冷藏 / 冷冻实测温度 + 门未关提示。</summary>
    public string StatusText { get; set; } = "";
}

/// <summary>
/// 冰箱（0xCA）命令体（对照 midea-local 的 <c>devices/ca/message.py</c>）：
/// 查询是「消息类型 query + body_type 0x00」，正文为空；回包是同一 body_type 的定长状态报文。
/// 0xCA 不是空调：以前拿空调 0x41 查询帧去问必然收不到回包，设备就被一直判离线。
/// </summary>
internal static class MideaFridgeCommand
{
    /// <summary>查询正文：只有 body_type 0x00。</summary>
    public static byte[] QueryBody() => new byte[] { 0x00 };

    /// <summary>
    /// 解析状态回包：首字节（body_type）0x00 且正文至少 24 字节。
    /// <see cref="MideaFrame.TryParse"/> 返回的 payload 末尾还留着一个消息号字节，所以按 25 字节起步、解析时去掉尾字节。
    /// </summary>
    public static bool TryParseState(ReadOnlySpan<byte> payload, out MideaFridgeState state)
    {
        state = new MideaFridgeState();
        if (payload.Length < 25 || payload[0] != 0x00) return false;
        var body = payload[..^1];

        // body[1]：八个模式位，同时亮几个由固件决定
        var modes = body[1];
        state.CodeMode = (modes & 0x01) != 0;
        state.FreezingMode = (modes & 0x02) != 0;
        state.SmartMode = (modes & 0x04) != 0;
        state.EnergySavingMode = (modes & 0x08) != 0;
        state.HolidayMode = (modes & 0x10) != 0;
        state.MoisturizeMode = (modes & 0x20) != 0;
        state.PreservationMode = (modes & 0x40) != 0;
        state.AcmeFreezingMode = (modes & 0x80) != 0;

        state.FridgePower = (body[6] & 0x01) == 0;
        state.FreezerPower = (body[6] & 0x10) == 0;
        state.FridgeSetTemp = body[2] & 0x0F;
        state.FreezerSetTemp = -12 - ((body[2] & 0xF0) >> 4);
        state.FlexSetTemp = FlexSetTempOf(body[3]);
        state.RightFlexSetTemp = FlexSetTempOf(body[4]);

        state.FridgeTemp = ActualTemp(body[17]);
        state.FreezerTemp = ActualTemp(body[18]);
        state.FlexTemp = ActualTemp(body[19]);
        state.RightFlexTemp = ActualTemp(body[20]);

        state.FridgeDoorOpen = (body[15] & 0x01) != 0;
        state.FreezerDoorOpen = (body[15] & 0x02) != 0;
        state.BarDoorOpen = (body[15] & 0x04) != 0;
        state.FlexDoorOpen = (body[15] & 0x10) != 0;

        state.EnergyWh = body[12] | (body[13] << 8);
        state.HasError = (body[16] & 0x01) != 0;
        state.FastColdMinute = body[21] | (body[22] << 8);
        state.FastFreezeMinute = body[23] | (body[24] << 8);

        // 29 字节起才带保鲜 / 净味 / 湿度，30 字节起才有湿度设定
        if (body.Length > 27)
        {
            state.MicrocrystalFresh = (body[27] & 0x01) != 0;
            state.DryZone = (body[27] & 0x02) != 0;
            state.ElectronicSmell = (body[27] & 0x04) != 0;
            state.HumidityLevel = (body[27] & 0x70) >> 4;
        }
        if (body.Length > 30)
        {
            state.HumiditySetting = body[30] & 0x7F;
            state.SmartHumidity = (body[30] & 0x80) != 0;
        }
        state.StatusText = Describe(state);
        return true;
    }

    /// <summary>实际温度定标：(byte - 100) / 2；0xFF 表示这个探头不存在。</summary>
    private static double? ActualTemp(byte data) => data == 0xFF ? null : (data - 100) / 2.0;

    /// <summary>变温区设定温度：1~29 是正温（值 - 19），49~54 是负温（30 - 值），其余为没有变温区。</summary>
    private static int FlexSetTempOf(byte data)
    {
        if (data is >= 1 and <= 29) return data - 19;
        if (data is >= 49 and <= 54) return 30 - data;
        return 0;
    }

    private static string Describe(MideaFridgeState state)
    {
        var parts = new List<string>(4);
        if (state.FridgeTemp is { } fridge) parts.Add($"冷藏 {Fmt(fridge)}°C");
        if (state.FreezerTemp is { } freezer) parts.Add($"冷冻 {Fmt(freezer)}°C");
        if (state.FridgeDoorOpen) parts.Add("冷藏门未关");
        if (state.FreezerDoorOpen) parts.Add("冷冻门未关");
        if (state.FlexDoorOpen) parts.Add("变温门未关");
        if (state.HasError) parts.Insert(0, "故障");
        if (parts.Count == 0) parts.Add("在线");
        return string.Join(" · ", parts);
    }

    private static string Fmt(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);

    /// <summary>原始字段行（「协议能力（调试）」展示）：同一条报文里其余能读的位一起列出来。</summary>
    public static Dictionary<string, object?> ToRaw(MideaFridgeState state) => new(StringComparer.Ordinal)
    {
        ["fridge"] = state.FridgeTemp,
        ["freezer"] = state.FreezerTemp,
        ["flex"] = state.FlexTemp,
        ["rightFlex"] = state.RightFlexTemp,
        ["fridgeSet"] = state.FridgeSetTemp,
        ["freezerSet"] = state.FreezerSetTemp,
        ["flexSet"] = state.FlexSetTemp,
        ["rightFlexSet"] = state.RightFlexSetTemp,
        ["fridgePower"] = state.FridgePower,
        ["freezerPower"] = state.FreezerPower,
        ["fridgeDoor"] = state.FridgeDoorOpen,
        ["freezerDoor"] = state.FreezerDoorOpen,
        ["flexDoor"] = state.FlexDoorOpen,
        ["energyWh"] = state.EnergyWh,
        ["error"] = state.HasError,
        ["codeMode"] = state.CodeMode,
        ["freezingMode"] = state.FreezingMode,
        ["smartMode"] = state.SmartMode,
        ["energySavingMode"] = state.EnergySavingMode,
        ["holidayMode"] = state.HolidayMode,
        ["moisturizeMode"] = state.MoisturizeMode,
        ["preservationMode"] = state.PreservationMode,
        ["acmeFreezingMode"] = state.AcmeFreezingMode,
        ["fastColdMinute"] = state.FastColdMinute,
        ["fastFreezeMinute"] = state.FastFreezeMinute,
        ["microcrystalFresh"] = state.MicrocrystalFresh,
        ["dryZone"] = state.DryZone,
        ["electronicSmell"] = state.ElectronicSmell,
        ["humidityLevel"] = state.HumidityLevel,
        ["humiditySetting"] = state.HumiditySetting,
        ["smartHumidity"] = state.SmartHumidity,
    };
}