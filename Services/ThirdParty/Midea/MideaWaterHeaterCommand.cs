// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;

namespace MiHomeHub.Services.ThirdParty.Midea;

/// <summary>
/// 燃气热水器（0xE3）状态（品牌原始值）：字段与位定义对照 midea-local 的 <c>E3GeneralMessageBody</c>，
/// 只取界面用得上的开关 / 燃烧 / 零冷水 / 水量增压 / 水温。
/// </summary>
internal sealed class MideaWaterHeaterState
{
    public bool Power { get; set; } = true;

    /// <summary>燃烧中（正在烧水）。</summary>
    public bool Burning { get; set; }

    /// <summary>零冷水（预热循环）。</summary>
    public bool ZeroColdWater { get; set; }

    /// <summary>保护位（老协议整包里要原样带回）。</summary>
    public bool Protection { get; set; }

    /// <summary>单次零冷水。</summary>
    public bool ZeroColdPulse { get; set; }

    /// <summary>水量增压。</summary>
    public bool SmartVolume { get; set; }

    /// <summary>当前水温（进水 / 出水温度，按设备上报原值）。</summary>
    public double CurrentTemp { get; set; }

    /// <summary>目标水温（℃）。</summary>
    public double TargetTemp { get; set; } = 40;

    /// <summary>给界面看的一句状态：待机中 / 燃烧中 / 已关机。</summary>
    public string StatusText { get; set; } = "";
}

/// <summary>
/// 燃气热水器（0xE3）命令体（对照 midea-local 的 <c>devices/e3/message.py</c>）：
/// 查询体是 <c>[0x01, 0x01]</c>，开关是 body_type 0x01 开 / 0x02 关，
/// 其余参数有新旧两套写法——新协议 body_type 0x14 + 参数键值，老协议 body_type 0x04 整包带全部字段。
/// </summary>
internal static class MideaWaterHeaterCommand
{
    /// <summary>目标水温可调范围（与美居面板一致）。</summary>
    public const int TempMin = 32;
    public const int TempMax = 65;

    /// <summary>「高温水」快捷档。</summary>
    public const int HighTempQuick = 55;

    // 新协议参数键
    public const byte KeyZeroColdWater = 0x03;
    public const byte KeyZeroColdPulse = 0x04;
    public const byte KeySmartVolume = 0x07;
    public const byte KeyTargetTemp = 0x08;

    /// <summary>查询正文：body_type 0x01 + 1 字节 0x01。</summary>
    public static byte[] QueryBody() => new byte[] { 0x01, 0x01 };

    /// <summary>开关正文：开 body_type 0x01 / 关 body_type 0x02，内容都是 0x01。</summary>
    public static byte[] PowerBody(bool on) => new byte[] { (byte)(on ? 0x01 : 0x02), 0x01 };

    /// <summary>新协议参数设置：body_type 0x14 + 键 + 值 + 18 个 0（共 21 字节）。</summary>
    public static byte[] NewSetBody(byte key, byte value)
    {
        var body = new byte[21];
        body[0] = 0x14;
        body[1] = key;
        body[2] = value;
        return body;
    }

    /// <summary>
    /// 老协议整包设置（body_type 0x04）：把当前状态的五项一起带上，
    /// 改哪一项由调用方先在 <paramref name="state"/> 上改好。
    /// </summary>
    public static byte[] LegacySetBody(MideaWaterHeaterState state)
    {
        var temp = (byte)(int)Math.Round(Math.Clamp(state.TargetTemp, TempMin, TempMax));
        return new byte[]
        {
            0x04,
            0x01,
            (byte)((state.ZeroColdWater ? 0x01 : 0x00) | 0x02),
            (byte)((state.Protection ? 0x08 : 0x00)
                   | (state.ZeroColdPulse ? 0x10 : 0x00)
                   | (state.SmartVolume ? 0x20 : 0x00)),
            0x00,
            temp,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        };
    }

    /// <summary>
    /// 解析状态回包：正文首字节是 body_type（查询 0x01、开关 0x01/0x02、老协议 0x04、新协议 0x14、主动上报 0x00），
    /// 至少 7 字节才能读到当前 / 目标水温，21 字节起才有单次零冷水与水量增压两位。
    /// </summary>
    public static bool TryParseState(ReadOnlySpan<byte> payload, out MideaWaterHeaterState state)
    {
        state = new MideaWaterHeaterState();
        if (payload.Length < 7) return false;
        if (payload[0] is not (0x00 or 0x01 or 0x02 or 0x04 or 0x14)) return false;

        state.Power = (payload[2] & 0x01) != 0;
        state.Burning = (payload[2] & 0x02) != 0;
        state.ZeroColdWater = (payload[2] & 0x04) != 0;
        state.CurrentTemp = payload[5];
        state.TargetTemp = payload[6];
        if (payload.Length > 8) state.Protection = (payload[8] & 0x08) != 0;
        if (payload.Length > 20)
        {
            state.ZeroColdPulse = (payload[20] & 0x01) != 0;
            state.SmartVolume = (payload[20] & 0x02) != 0;
        }
        if (state.TargetTemp < 1) state.TargetTemp = 40;
        state.StatusText = state.Power ? (state.Burning ? "燃烧中" : "待机中") : "已关机";
        return true;
    }

    /// <summary>原始字段行（「协议能力（调试）」展示）。</summary>
    public static Dictionary<string, object?> ToRaw(MideaWaterHeaterState state) => new(StringComparer.Ordinal)
    {
        ["power"] = state.Power,
        ["burning"] = state.Burning,
        ["zeroColdWater"] = state.ZeroColdWater,
        ["protection"] = state.Protection,
        ["zeroColdPulse"] = state.ZeroColdPulse,
        ["smartVolume"] = state.SmartVolume,
        ["currentTemp"] = state.CurrentTemp,
        ["targetTemp"] = state.TargetTemp,
    };
}