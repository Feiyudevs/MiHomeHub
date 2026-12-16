// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;

namespace MiHomeHub.Services.ThirdParty.Midea;

/// <summary>
/// 空调状态（品牌原始值）。字段名照 msmart-ng 的解析顺序，方便对照协议文档排障。
/// </summary>
internal sealed class MideaAcState
{
    public bool Power { get; set; }

    /// <summary>模式原始码：1 自动 / 2 制冷 / 3 除湿 / 4 制热 / 5 送风。</summary>
    public int Mode { get; set; } = 2;

    public double TargetTemp { get; set; } = 25;

    /// <summary>风速原始值：102 自动，20 / 40 / 60 / 80 / 100 五档。</summary>
    public int FanRaw { get; set; } = 102;

    public int SwingMode { get; set; }
    public bool Eco { get; set; }
    public bool Turbo { get; set; }
    public bool Sleep { get; set; }
    public bool Fahrenheit { get; set; }
    public bool FollowMe { get; set; }
    public bool Purifier { get; set; }
    public bool AuxHeat { get; set; }
    public bool IndependentAuxHeat { get; set; }
    public bool FreezeProtection { get; set; }
    public bool DisplayOn { get; set; } = true;
    public int TargetHumidity { get; set; } = 40;

    public double? IndoorTemp { get; set; }
    public double? OutdoorTemp { get; set; }
    public int? ErrorCode { get; set; }
}

/// <summary>
/// 空调命令体（调研文档 2.4）：查询用 0x41 开头的定长模板，
/// 控制用 0x40 开头、把「当前全部状态」重新拼一遍——设备不做差量更新，
/// 少带一个字段就会被当成 0，所以写之前必须先读一次。
/// </summary>
internal static class MideaAcCommand
{
    /// <summary>查询基础状态：0x41 + 固定参数 + 室内温度请求 + 保留位。</summary>
    public static byte[] QueryBody()
    {
        var body = new byte[21];
        body[0] = 0x41;
        body[1] = 0x81;
        body[2] = 0x00;
        body[3] = 0xFF;
        body[4] = 0x03;
        body[5] = 0xFF;
        body[6] = 0x00;
        body[7] = 0x02; // 请求室内温度
        body[20] = 0x03;
        return body;
    }

    /// <summary>按状态拼控制报文；<paramref name="beep"/> 默认响一声，和遥控器一致。</summary>
    public static byte[] ControlBody(MideaAcState state, bool beep = true)
    {
        var integral = (int)Math.Floor(state.TargetTemp);
        int tempCode, tempAlt;
        if (integral is >= 17 and <= 30)
        {
            tempCode = (integral - 16) & 0xF;
            tempAlt = 0;
        }
        else
        {
            tempCode = 0;
            tempAlt = (integral - 12) & 0x1F;
        }
        if (state.TargetTemp - integral >= 0.5) tempCode |= 0x10;

        var body = new byte[24];
        body[0] = 0x40;
        body[1] = (byte)(0x02 | (beep ? 0x40 : 0) | (state.Power ? 0x01 : 0));
        body[2] = (byte)(tempCode | ((state.Mode & 0x7) << 5));
        body[3] = (byte)(state.FanRaw & 0x7F);
        body[4] = 0x7F;
        body[5] = 0x7F;
        body[6] = 0x00;
        body[7] = (byte)(0x30 | (state.SwingMode & 0x3F));
        body[8] = (byte)((state.FollowMe ? 0x80 : 0) | (state.Turbo ? 0x20 : 0));
        body[9] = (byte)((state.Eco ? 0x80 : 0) | (state.Purifier ? 0x20 : 0)
                         | (state.AuxHeat ? 0x08 : 0));
        body[10] = (byte)((state.Sleep ? 0x01 : 0) | (state.Turbo ? 0x02 : 0)
                          | (state.Fahrenheit ? 0x04 : 0));
        body[18] = (byte)tempAlt;
        body[19] = (byte)(state.TargetHumidity & 0x7F);
        body[21] = (byte)(state.FreezeProtection ? 0x80 : 0);
        body[22] = (byte)(state.IndependentAuxHeat ? 0x08 : 0);
        return body;
    }

    /// <summary>解析状态回包（报文 id = 0xC0）；字段不够长就只填读得到的部分，不猜。</summary>
    public static bool TryParseState(ReadOnlySpan<byte> payload, out MideaAcState state)
    {
        state = new MideaAcState();
        if (payload.Length < 20 || payload[0] != 0xC0) return false;

        state.Power = (payload[1] & 0x01) != 0;
        state.TargetTemp = (payload[2] & 0x0F) + 16.0;
        if ((payload[2] & 0x10) != 0) state.TargetTemp += 0.5;
        state.Mode = (payload[2] >> 5) & 0x7;
        state.FanRaw = payload[3] & 0x7F;
        state.SwingMode = payload[7] & 0x0F;

        state.Turbo = (payload[8] & 0x20) != 0;
        state.IndependentAuxHeat = (payload[8] & 0x40) != 0;
        state.FollowMe = (payload[8] & 0x80) != 0;

        state.Eco = (payload[9] & 0x10) != 0;
        state.Purifier = (payload[9] & 0x20) != 0;
        state.AuxHeat = (payload[9] & 0x08) != 0;

        state.Sleep = (payload[10] & 0x01) != 0;
        state.Turbo |= (payload[10] & 0x02) != 0;
        state.Fahrenheit = (payload[10] & 0x04) != 0;

        state.IndoorTemp = ParseTemperature(payload[11], (payload[15] & 0x0F) / 10.0, state.Fahrenheit);
        state.OutdoorTemp = ParseTemperature(payload[12], (payload[15] >> 4) / 10.0, state.Fahrenheit);

        var alt = payload[13] & 0x1F;
        if (alt != 0) state.TargetTemp = alt + 12 + ((payload[2] & 0x10) != 0 ? 0.5 : 0);

        state.DisplayOn = payload[14] != 0x70;
        state.ErrorCode = payload[16];

        if (payload.Length >= 20) state.TargetHumidity = payload[19] & 0x7F;
        if (payload.Length >= 22) state.FreezeProtection = (payload[21] & 0x80) != 0;
        return true;
    }

    /// <summary>设备温度字段是 (T - 50) / 2 的定标，0xFF 表示没有这个探头。</summary>
    private static double? ParseTemperature(byte data, double decimals, bool fahrenheit)
    {
        if (data == 0xFF) return null;

        var value = (data - 50) / 2.0;
        if (!fahrenheit && decimals > 0)
            return (int)value + (value >= 0 ? decimals : -decimals);
        if (decimals >= 0.5)
            return (int)value + (value >= 0 ? 0.5 : -0.5);
        return value;
    }
}
