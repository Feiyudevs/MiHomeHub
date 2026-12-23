// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;

namespace MiHomeHub.Services.ThirdParty.Midea;

/// <summary>
/// 美的净饮设备（型号码 0xED：净水器 / 管线机 / 茶吧机）的协议状态。
/// 一帧只回其中几项，各字段留 null 表示「这条回包没说」，跨多帧按字段合并。
/// </summary>
internal sealed class MideaWaterState
{
    public int Subtype { get; set; }

    public bool? Power { get; set; }
    public bool? ChildLock { get; set; }

    // 净水器（FF 记录）
    public bool? Wash { get; set; }
    public bool? Filtering { get; set; }
    public bool? Standby { get; set; }
    public bool? Sleep { get; set; }
    public bool? Heat { get; set; }
    public bool? OutWater { get; set; }
    public bool? OutHotWater { get; set; }
    public bool? Backflow { get; set; }

    // 茶吧机 / 管线机（0x06，子类型 395）
    public int? CurrentTemp { get; set; }
    public int? TargetTemp { get; set; }
    public bool? Heating { get; set; }
    public bool? Dispensing { get; set; }
    public bool? KeepWarm { get; set; }
    public bool? Cooling { get; set; }
    public bool? LackWater { get; set; }
    public bool? HotWaterDispensing { get; set; }
    public int? FaultCode { get; set; }
    public double? KeepWarmTime { get; set; }
    public int? KeepWarmRemaining { get; set; }

    // 水质与耗材
    public int? InTds { get; set; }
    public int? OutTds { get; set; }
    public double? WaterConsumption { get; set; }
    public int? Life1 { get; set; }
    public int? Life2 { get; set; }
    public int? Life3 { get; set; }
    public int? Life4 { get; set; }
    public int? Life5 { get; set; }
    public int? MaxLife1 { get; set; }
    public int? MaxLife2 { get; set; }
    public int? MaxLife3 { get; set; }
    public int? ErrorCode { get; set; }

    // 其余只做排障展示的字段
    public int? HotPotTemperature { get; set; }
    public int? InputTemperature { get; set; }
    public bool? Antifreeze { get; set; }
    public bool? NoObsoleteWater { get; set; }
    public bool? SmartNoObsoleteWater { get; set; }
    public int? WaterKind { get; set; }
    public int? HeatStart { get; set; }
    public int? IceGallStatus { get; set; }

    public bool IsRunning =>
        Wash == true || Filtering == true || Heating == true || Dispensing == true
        || HotWaterDispensing == true || OutWater == true || OutHotWater == true || Heat == true;

    public string StatusText
    {
        get
        {
            if (ErrorCode is > 0 || FaultCode is > 0) return "故障";
            if (LackWater == true) return "缺水";
            if (Power == false) return "已关机";
            if (Heating == true) return "加热中";
            if (Dispensing == true || HotWaterDispensing == true) return "出水中";
            if (OutWater == true || OutHotWater == true) return "制水中";
            if (Wash == true) return "冲洗中";
            if (Filtering == true) return "制水中";
            if (Heat == true) return "加热中";
            if (KeepWarm == true) return "保温中";
            if (Cooling == true) return "制冷中";
            if (Standby == true) return "待机";
            if (Power == true) return "运行中";
            return "待机";
        }
    }
}

/// <summary>
/// 美的 ED（0xED 净饮设备）报文读写。查询按子类型发单条或三条，回包 body_type 决定走哪套字段；
/// 控制一律走 X15（NewSet）：[0x15, 0x01, 条数, (param_lo, param_hi, value, add_lo, add_hi)...]。
/// </summary>
internal static class MideaWaterCommand
{
    public const int TeaBarSubtype = 395;

    /// <summary>按设备自报子类型选查询 body_type（对照 midealan devices/ed）。</summary>
    public static IReadOnlyList<byte> QueryBodyTypes(int subtype) => subtype switch
    {
        309 or 310 or 311 or 313 or 314 or 315 or 317 or 330 => new byte[] { 0x04 },
        316 or 318 or 319 or 320 => new byte[] { 0x05 },
        290 or 331 or 332 or 340 or TeaBarSubtype => new byte[] { 0x06 },
        288 or 307 or 329 or 349 => new byte[] { 0x07 },
        775 => new byte[] { 0x01 },
        // 子类型未知 / 其它净水器：三条都问一遍，哪条有回包用哪条
        _ => new byte[] { 0x00, 0x01, 0xFF },
    };

    public static byte[] QueryBody(byte bodyType) => new byte[] { bodyType, 0x01 };

    public static byte[] PowerBody(bool on) => NewSetBody((0x0100, on ? 1 : 0, 0));

    public static byte[] LockBody(bool on) => NewSetBody((0x0201, on ? 1 : 0, 0));

    /// <summary>冲洗：开的时候带 60 秒，和官方 App 一致。</summary>
    public static byte[] WashBody(bool on) => NewSetBody((0x0300, on ? 1 : 0, on ? 60 : 0));

    /// <summary>茶吧机加热：开按官方脚本先写 100℃ 目标再开加热，关只关加热。</summary>
    public static byte[] HeatBody(bool on) => on
        ? NewSetBody((0x0401, 100, 0x0A), (0x0405, 1, 0))
        : NewSetBody((0x0405, 0, 0));

    public static byte[] KeepWarmBody(bool on) => NewSetBody((0x0408, on ? 1 : 0, 0));

    public static byte[] TargetTempBody(double value)
    {
        var temp = (int)Math.Round(Math.Clamp(value, 40, 100));
        return NewSetBody((0x0401, temp, 0x0A), (0x0405, 1, 0));
    }

    public static byte[] NewSetBody(params (int Tag, int Value, int Addition)[] packs)
    {
        var body = new byte[3 + packs.Length * 5];
        body[0] = 0x15;
        body[1] = 0x01;
        body[2] = (byte)packs.Length;
        for (var i = 0; i < packs.Length; i++)
        {
            var at = 3 + i * 5;
            body[at] = (byte)(packs[i].Tag & 0xFF);
            body[at + 1] = (byte)(packs[i].Tag >> 8);
            body[at + 2] = (byte)packs[i].Value;
            body[at + 3] = (byte)(packs[i].Addition & 0xFF);
            body[at + 4] = (byte)(packs[i].Addition >> 8);
        }
        return body;
    }

    /// <summary>
    /// 解析一帧 ED 回包正文（<c>frame[10..^1]</c>，首字节是 body_type）。
    /// 认出并解析成功返回 true；短 ACK / 未知 body_type 返回 false（调用方继续读下一帧）。
    /// </summary>
    public static bool TryApplyResponse(byte[] payload, MideaWaterState state)
    {
        if (payload.Length < 6) return false;
        var bodyType = payload[0];
        // 茶吧机可能把完整状态塞在 X15 帧里回（长度够时按 0x06 解）
        if (bodyType == 0x15 && state.Subtype == TeaBarSubtype && payload.Length > 52)
            bodyType = 0x06;
        switch (bodyType)
        {
            case 0x00:
            case 0xFF:
                ParseFf(payload, state);
                return true;
            case 0x01:
                if (payload.Length < 40) return false;
                state.Power = (payload[2] & 0x01) > 0;
                state.WaterConsumption = U16(payload, 7);
                state.ChildLock = payload[15] > 0;
                state.Life1 = payload[16];
                state.Life2 = payload[17];
                state.Life3 = payload[18];
                state.InTds = U16(payload, 36);
                state.OutTds = U16(payload, 38);
                return true;
            case 0x03:
            case 0x04:
                if (payload.Length < 52) return false;
                state.Power = (payload[51] & 0x01) > 0;
                state.ChildLock = (payload[51] & 0x08) > 0;
                state.WaterConsumption = U16(payload, 20);
                state.Life1 = payload[22];
                state.Life2 = payload[23];
                state.Life3 = payload[24];
                state.InTds = U16(payload, 27);
                state.OutTds = U16(payload, 29);
                return true;
            case 0x05:
                if (payload.Length < 52) return false;
                ApplyPowerLockConsumption(payload, state, 20);
                return true;
            case 0x06:
                if (payload.Length < 52) return false;
                ApplyPowerLockConsumption(payload, state, 25);
                if (state.Subtype == TeaBarSubtype && payload.Length > 52)
                    ApplyTeaBar(payload, state);
                return true;
            case 0x07:
                if (payload.Length < 52) return false;
                ApplyPowerLockConsumption(payload, state, 20);
                return true;
            default:
                return false;
        }
    }

    private static void ApplyPowerLockConsumption(byte[] payload, MideaWaterState state, int consumptionOffset)
    {
        state.Power = (payload[51] & 0x01) > 0;
        state.ChildLock = (payload[51] & 0x08) > 0;
        state.WaterConsumption = U16(payload, consumptionOffset);
    }

    private static void ApplyTeaBar(byte[] payload, MideaWaterState state)
    {
        state.CurrentTemp = payload[3];
        state.TargetTemp = payload[10] == 0 ? null : payload[10];
        state.KeepWarmTime = payload[33] == 0 ? null : payload[33] / 2.0;
        state.KeepWarmRemaining = U16(payload, 34);
        state.KeepWarm = (payload[48] & 0x01) > 0;
        state.Sleep = (payload[48] & 0x80) > 0;
        state.Heating = payload[49] == 0x01 && (payload[51] & 0x04) > 0;
        state.Cooling = payload[50] != 0;
        state.LackWater = (payload[51] & 0x02) > 0;
        state.HotWaterDispensing = (payload[51] & 0x40) > 0;
        state.Dispensing = (payload[51] & 0x50) == 0x50;
        state.Standby = (payload[51] & 0x80) > 0;
        state.FaultCode = payload[52];
    }

    /// <summary>
    /// 净水器 FF 记录流：[category, (record_header_2, payload...)...]，
    /// 记录头 = attr_lo, attr_hi_and_length（高 4 位是长度 - 2，低 4 位是 attr 高位）。
    /// 最后一条完整记录后面还有一个结束字节，所以 <c>offset + length</c> 必须严格小于正文长度。
    /// </summary>
    private static void ParseFf(byte[] body, MideaWaterState state)
    {
        var offset = 2;
        while (offset + 2 < body.Length)
        {
            var length = (body[offset + 2] >> 4) + 2;
            var attr = ((body[offset + 2] % 16) << 8) + body[offset + 1];
            if (offset + length >= body.Length) break;

            switch (attr)
            {
                case 0x000 when length >= 6:
                    state.Filtering = (body[offset + 3] & 0x01) > 0;
                    state.Wash = (body[offset + 3] & 0x04) > 0;
                    state.Standby = (body[offset + 3] & 0x08) > 0;
                    state.Heat = (body[offset + 4] & 0x02) > 0;
                    state.OutWater = (body[offset + 5] & 0x02) > 0;
                    state.OutHotWater = (body[offset + 5] & 0x40) > 0;
                    state.ChildLock = (body[offset + 5] & 0x01) > 0;
                    state.Power = (body[offset + 6] & 0x01) > 0;
                    state.Sleep = (body[offset + 6] & 0x02) > 0;
                    state.Backflow = (body[offset + 6] & 0x20) > 0;
                    break;
                case 0x011 when length >= 6:
                    state.WaterConsumption = U32(body, offset + 3) / 1000.0;
                    break;
                case 0x013 when length >= 6:
                    state.InTds = U16(body, offset + 3);
                    state.OutTds = U16(body, offset + 5);
                    break;
                case 0x010 when length >= 5:
                    state.Life1 = body[offset + 3];
                    state.Life2 = body[offset + 4];
                    state.Life3 = body[offset + 5];
                    if (length >= 7 && offset + 7 < body.Length)
                    {
                        state.Life4 = body[offset + 6];
                        state.Life5 = body[offset + 7];
                    }
                    break;
                default:
                    ParseFfWaterPurifierRecord(attr, offset, length, body, state);
                    break;
            }
            offset += length;
        }
    }

    private static void ParseFfWaterPurifierRecord(
        int attr, int offset, int length, byte[] body, MideaWaterState state)
    {
        switch (attr)
        {
            case 0x001 when length >= 3:
                state.ErrorCode = body[offset + 3];
                break;
            case 0x016 when length >= 7:
                state.MaxLife1 = body[offset + 3];
                state.MaxLife2 = body[offset + 4];
                state.MaxLife3 = body[offset + 5];
                break;
            case 0x020 when length >= 5:
                state.WaterKind = body[offset + 3];
                state.HeatStart = body[offset + 4];
                state.IceGallStatus = body[offset + 5];
                break;
            case 0x03B when length >= 3:
                state.HotPotTemperature = body[offset + 3];
                break;
            case 0x03C when length >= 3:
                state.Antifreeze = (body[offset + 3] & 0x01) > 0;
                state.NoObsoleteWater = (body[offset + 3] & 0x40) > 0;
                if (length >= 4)
                    state.SmartNoObsoleteWater = (body[offset + 4] & 0x08) > 0;
                break;
            case 0x207 when length >= 3:
                var raw = body[offset + 3];
                state.InputTemperature = raw > 127 ? raw - 256 : raw;
                break;
        }
    }

    public static Dictionary<string, object?> ToRaw(MideaWaterState state)
    {
        var raw = new Dictionary<string, object?>(StringComparer.Ordinal) { ["subtype"] = state.Subtype };
        void Add(string key, object? value)
        {
            if (value != null) raw[key] = value;
        }
        Add("power", state.Power);
        Add("childLock", state.ChildLock);
        Add("wash", state.Wash);
        Add("filtering", state.Filtering);
        Add("standby", state.Standby);
        Add("sleep", state.Sleep);
        Add("heat", state.Heat);
        Add("outWater", state.OutWater);
        Add("outHotWater", state.OutHotWater);
        Add("backflow", state.Backflow);
        Add("currentTemp", state.CurrentTemp);
        Add("targetTemp", state.TargetTemp);
        Add("heating", state.Heating);
        Add("dispensing", state.Dispensing);
        Add("keepWarm", state.KeepWarm);
        Add("cooling", state.Cooling);
        Add("lackWater", state.LackWater);
        Add("hotWaterDispensing", state.HotWaterDispensing);
        Add("faultCode", state.FaultCode);
        Add("keepWarmTime", state.KeepWarmTime);
        Add("keepWarmRemaining", state.KeepWarmRemaining);
        Add("inTds", state.InTds);
        Add("outTds", state.OutTds);
        Add("waterConsumption", state.WaterConsumption);
        Add("life1", state.Life1);
        Add("life2", state.Life2);
        Add("life3", state.Life3);
        Add("life4", state.Life4);
        Add("life5", state.Life5);
        Add("maxLife1", state.MaxLife1);
        Add("maxLife2", state.MaxLife2);
        Add("maxLife3", state.MaxLife3);
        Add("errorCode", state.ErrorCode);
        Add("hotPotTemperature", state.HotPotTemperature);
        Add("inputTemperature", state.InputTemperature);
        Add("antifreeze", state.Antifreeze);
        Add("noObsoleteWater", state.NoObsoleteWater);
        Add("smartNoObsoleteWater", state.SmartNoObsoleteWater);
        Add("waterKind", state.WaterKind);
        Add("heatStart", state.HeatStart);
        Add("iceGallStatus", state.IceGallStatus);
        Add("status", state.StatusText);
        return raw;
    }

    private static int U16(byte[] data, int offset) => data[offset] | (data[offset + 1] << 8);

    private static int U32(byte[] data, int offset) =>
        data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24);
}