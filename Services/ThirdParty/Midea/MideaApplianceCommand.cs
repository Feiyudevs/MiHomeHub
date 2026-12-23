// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;

namespace MiHomeHub.Services.ThirdParty.Midea;

/// <summary>家电品类：协议与空调完全不同，按发现回包里的型号码分流。</summary>
internal enum MideaApplianceKind
{
    /// <summary>滚筒洗衣机（0xDB）。</summary>
    Washer,

    /// <summary>干衣机（0xDC）。</summary>
    Dryer,

    /// <summary>嵌入式蒸烤箱（0xBF）。</summary>
    SteamOven,

    /// <summary>复式 / 多筒洗衣机（0xD9）：协议是「桶类型 + TLV」，帧在 <see cref="MideaDuplexCommand"/> 里单独组。</summary>
    DuplexWasher,
}

internal static class MideaApplianceKindOf
{
    public static MideaApplianceKind? FromDeviceType(int deviceType) => deviceType switch
    {
        0xDB => MideaApplianceKind.Washer,
        0xD9 => MideaApplianceKind.DuplexWasher,
        0xDC => MideaApplianceKind.Dryer,
        0xBF => MideaApplianceKind.SteamOven,
        _ => null,
    };
}

/// <summary>
/// 家电状态（品牌原始值）：洗衣机 / 干衣机共用 power / running / progress / 剩余时间，
/// 蒸烤箱另有当前腔体温度与门状态。
/// </summary>
internal sealed class MideaApplianceState
{
    public bool Power { get; set; }

    public bool Running { get; set; }

    /// <summary>进度码：洗衣机 1..7 对应脱水 / 漂洗 / 洗涤等，0 表示空闲。</summary>
    public int Progress { get; set; }

    public int? RemainingMinutes { get; set; }

    /// <summary>洗涤参数（洗衣机 13 字节 / 干衣机 12 字节）：启动时要原样带回去，否则设备用默认程序。</summary>
    public byte[] WashData { get; set; } = Array.Empty<byte>();

    /// <summary>设备上报的附加参数（程序号 / 水温 / 脱水…），只给抽屉的「协议能力（调试）」展示。</summary>
    public Dictionary<string, object?> Extras { get; } = new(StringComparer.Ordinal);

    public double? CurrentTemp { get; set; }

    public bool? DoorOpen { get; set; }

    /// <summary>蒸烤箱状态码（0x01 节能 / 0x02 待机 / 0x03 工作中 / 0x04 完成 / 0x05 预约 / 0x06 暂停）。</summary>
    public int? StatusCode { get; set; }

    /// <summary>给界面看的一句状态。</summary>
    public string StatusText { get; set; } = "待机";

    /// <summary>开关机后同步电源位与状态文案：刚开机不能还挂着上一拍的「已关机」。</summary>
    public void ApplyPower(bool power)
    {
        Power = power;
        if (!power)
        {
            Running = false;
            StatusText = "已关机";
            return;
        }
        if (StatusText.Length == 0 || StatusText == "已关机")
            StatusText = Running ? "运行中" : "待机";
    }
}

/// <summary>
/// 家电命令体（对照 midea_ac_lan 的 db / dc / bf 实现）：
/// 查询统一是「消息类型 query + body_type 0x03（蒸烤箱是 0x01）」，正文为空；
/// 开关与启停都是 set + body_type 0x02，其余字节用 0xFF 表示「不改」。
/// </summary>
internal static class MideaApplianceCommand
{
    private static readonly string[] WasherProgress =
        { "待机", "脱水中", "漂洗中", "洗涤中", "预洗", "烘干中", "称重中", "高速脱水中" };

    public static byte[] QueryBody(MideaApplianceKind kind) =>
        kind == MideaApplianceKind.SteamOven ? new byte[] { 0x01 } : new byte[] { 0x03 };

    /// <summary>开关机。蒸烤箱没有独立控制帧，沿用上游做法：用 query 帧型带 0x02 正文。</summary>
    public static byte[] PowerBody(MideaApplianceKind kind, bool power)
    {
        switch (kind)
        {
            case MideaApplianceKind.Dryer:
            {
                // 实测 TH100QH19WZ（扩展型）走 22 字节参数体，3 字节旧式电源帧会被当成翻转开关
                var dryer = ParameterBody();
                dryer[1] = (byte)(power ? 1 : 0);
                return dryer;
            }

            case MideaApplianceKind.SteamOven:
                // notWorkModeControl：body 1 字节状态 + 16 字节「不改」。
                // 状态字节 0x11 开机 / 0x01 关机；缺尾部这些 0xFF 设备会当报文非法直接丢弃。
                var oven = new byte[18];
                oven[0] = 0x02;
                oven[1] = (byte)(power ? 0x11 : 0x01);
                for (var i = 2; i < oven.Length; i++) oven[i] = 0xFF;
                return oven;

            default:
                // 22 字节参数体：[0]=body_type，[1]=电源，后面 20 字节 0xFF 表示「不改」
                var washer = ParameterBody();
                washer[1] = (byte)(power ? 1 : 0);
                return washer;
        }
    }

    /// <summary>22 字节参数体（0x02 + 21 字节参数位），未指定字段保持 0xFF「不改」。</summary>
    public static byte[] ParameterBody()
    {
        var body = new byte[22];
        body[0] = 0x02;
        for (var i = 1; i < body.Length; i++) body[i] = 0xFF;
        return body;
    }

    /// <summary>
    /// 洗衣机 / 干衣机参数写入：只带要改的字段，其余 0xFF 保持设备当前值。
    /// 洗衣机：程序 [4]、水位 [5]、水温 [7]、脱水 [8]；干衣机：程序 [4]、干燥度 [9]（2 即穿 / 3 储藏）。
    /// </summary>
    public static byte[] ParamBody(
        MideaApplianceKind kind, int? program, int? param1, int? param2, int? waterLevel = null)
    {
        var body = ParameterBody();
        if (kind == MideaApplianceKind.Washer)
        {
            if (program is { } p) body[4] = ClampByte(p);
            if (waterLevel is { } level) body[5] = ClampByte(level);
            if (param1 is { } waterTemp) body[7] = ClampByte(waterTemp);
            if (param2 is { } spin) body[8] = ClampByte(spin);
        }
        else if (kind == MideaApplianceKind.Dryer)
        {
            if (program is { } p) body[4] = ClampByte(p);
            if (param1 is { } dryness) body[9] = ClampByte(dryness);
        }
        return body;
    }

    /// <summary>
    /// 干衣机（扩展型 TH100QH19WZ）启动 / 暂停：同样走 22 字节参数体，
    /// [2] 是运行状态，同帧带回当前程序与干燥度，设备才不会把面板参数打回默认。
    /// </summary>
    public static byte[] DryerStartBody(bool start, int program, int dryness)
    {
        var body = ParameterBody();
        body[2] = (byte)(start ? 1 : 0);
        if (program is >= 0 and <= 254) body[4] = (byte)program;
        if (dryness is 2 or 3) body[9] = (byte)dryness;
        return body;
    }

    /// <summary>
    /// 洗衣机（DB v33）启动 / 暂停：参数体只改运行状态并带回当前功能标志位（byte 13），
    /// 设备才会保留已经确认过的程序与档位；旧式「重放 13 字节状态快照」会把参数打回程序默认值。
    /// </summary>
    public static byte[] WasherStartBody(bool start, byte functionFlags)
    {
        var body = ParameterBody();
        body[2] = (byte)(start ? 0x01 : 0x00);
        body[13] = functionFlags;
        return body;
    }

    private static byte ClampByte(int value) => (byte)Math.Clamp(value, 0, 254);

    /// <summary>开关一律走 set 帧（0x02）；蒸烤箱的正文是 notWorkModeControl，也在 set 里。</summary>
    public static MideaFrameType PowerFrameType(MideaApplianceKind kind) => MideaFrameType.Control;

    /// <summary>
    /// 蒸烤箱单段烹饪（workModeControl）：模式 + 上下管同温 + 时长，下发即开始加热。
    /// 字段顺序照上游 bf 的 bodyBytes[1..21]；0xFF 表示「这项不改」。
    /// </summary>
    public static byte[] OvenCookBody(int modeRaw, int temperature, int minutes)
    {
        var body = new byte[22];
        body[0] = 0x01;                 // body_type = workModeControl
        // [1..4] 保留 0，[5] 是预热/转盘/热风标志位（单段烹饪都不开）
        body[6] = (byte)(modeRaw >> 8);
        body[7] = (byte)modeRaw;
        body[8] = (byte)(minutes / 60);
        body[9] = (byte)(minutes % 60);
        body[11] = 0xFF;                // 火候不改
        body[12] = (byte)(temperature >> 8);
        body[13] = (byte)temperature;
        body[14] = (byte)(temperature >> 8);
        body[15] = (byte)temperature;
        body[18] = 0xFF;                // 蒸汽量不改
        body[19] = 0xFF;                // 重量不改
        body[20] = 0xFF;
        return body;
    }

    /// <summary>
    /// 蒸烤箱结束烹饪（notWorkModeControl，18 字节）：工作 / 暂停时只发关机（save_power 0x01）
    /// 设备不会停火，要先发待机（0x02），等它回到待机再发常规关机。
    /// </summary>
    public static byte[] OvenStopBody()
    {
        var body = Enumerable.Repeat((byte)0xFF, 18).ToArray();
        body[0] = 0x02;
        body[1] = 0x02;
        return body;
    }

    /// <summary>
    /// 启动 / 暂停：首个字节 0xFF 表示「不动开关」，第二个字节 0x01 启动、0x00 暂停；
    /// 启动时把上次读到的洗涤参数原样带回，设备才沿用面板上选好的程序。
    /// </summary>
    public static byte[] StartBody(bool start, ReadOnlySpan<byte> washData)
    {
        var body = new byte[3 + (start ? washData.Length : 0)];
        body[0] = 0x02;
        body[1] = 0xFF;
        body[2] = (byte)(start ? 0x01 : 0x00);
        if (start) washData.CopyTo(body.AsSpan(3));
        return body;
    }

    public static bool TryParseState(
        MideaApplianceKind kind, ReadOnlySpan<byte> payload, out MideaApplianceState state)
    {
        state = new MideaApplianceState();
        if (payload.Length < 3) return false;

        return kind switch
        {
            MideaApplianceKind.SteamOven => TryParseOven(payload, state),
            MideaApplianceKind.Dryer => TryParseDryer(payload, state),
            _ => TryParseWasher(payload, state),
        };
    }

    private static bool TryParseWasher(ReadOnlySpan<byte> payload, MideaApplianceState state)
    {
        if (payload.Length < 31 || payload[0] is not (0x03 or 0x04)) return false;

        state.Power = payload[1] > 0;
        var status = payload[2];
        state.Running = status is 2 or 6;
        state.WashData = payload[3..16].ToArray();
        state.Extras["status"] = (int)status;
        state.Extras["program"] = (int)payload[4];
        state.Extras["waterLevel"] = (int)payload[5];
        state.Extras["waterTemp"] = (int)payload[7];
        state.Extras["spin"] = (int)payload[8];
        state.Extras["washTime"] = (int)payload[9];
        state.Extras["dehydrationTime"] = (int)payload[10];
        state.Progress = 0;
        for (var i = 0; i < 7; i++)
        {
            if ((payload[16] & (1 << i)) == 0) continue;
            state.Progress = i + 1;
            break;
        }
        state.RemainingMinutes = state.Power ? payload[17] + (payload[18] << 8) : null;
        state.StatusText = !state.Power
            ? "已关机"
            : state.Running
                ? ProgressText(state.Progress)
                : status switch
                {
                    3 => "已暂停",
                    4 => "已完成",
                    5 => "故障",
                    _ => "待机",
                };
        return true;
    }

    private static bool TryParseDryer(ReadOnlySpan<byte> payload, MideaApplianceState state)
    {
        if (payload.Length < 30 || payload[0] is not (0x03 or 0x04)) return false;

        state.Power = payload[1] > 0;
        var status = payload[2];
        state.Running = status is 2 or 6;
        state.WashData = payload[3..15].ToArray();
        state.Extras["status"] = (int)status;
        state.Extras["program"] = (int)payload[4];
        state.Extras["intensity"] = (int)payload[9];
        state.Extras["dryness"] = (int)payload[10];
        state.Progress = 0;
        for (var i = 0; i < 7; i++)
        {
            if ((payload[16] & (1 << i)) == 0) continue;
            state.Progress = i + 1;
            break;
        }
        state.RemainingMinutes = state.Power ? payload[17] + payload[18] * 60 : null;
        state.StatusText = !state.Power
            ? "已关机"
            : state.Running
                ? "运行中"
                : status switch
                {
                    3 => "已暂停",
                    4 => "已完成",
                    5 => "防皱结束",
                    7 => "故障",
                    8 or 9 => "预约中",
                    _ => "待机",
                };
        return true;
    }

    private static bool TryParseOven(ReadOnlySpan<byte> payload, MideaApplianceState state)
    {
        if (payload[0] != 0x01 || payload.Length < 33) return false;

        state.StatusCode = payload[31];
        state.StatusText = payload[31] switch
        {
            0x01 => "节能",
            0x02 => "待机",
            0x03 => "工作中",
            0x04 => "已完成",
            0x05 => "预约中",
            0x06 => "已暂停",
            _ => "未知状态",
        };
        // 0x01 节能就是关机态；0x00 未知不可信也按关机。其余状态（待机 / 工作 / 预约…）说明面板已开机
        state.Power = payload[31] is not (0x00 or 0x01);
        state.Running = payload[31] == 0x03;

        var hours = payload[22] == 0xFF ? 0 : payload[22];
        var minutes = payload[23] == 0xFF ? 0 : payload[23];
        var seconds = payload[24] == 0xFF ? 0 : payload[24];
        var total = hours * 3600 + minutes * 60 + seconds;
        state.RemainingMinutes = total > 0 ? Math.Max(1, (int)Math.Ceiling(total / 60.0)) : null;

        var temperature = payload[25] * 256 + payload[26];
        if (temperature == 0) temperature = payload[27] * 256 + payload[28];
        if (temperature > 0 && temperature < 400) state.CurrentTemp = temperature;

        state.DoorOpen = (payload[32] & 0x02) != 0;
        return true;
    }

    internal static string ProgressText(int progress) =>
        progress >= 0 && progress < WasherProgress.Length ? WasherProgress[progress] : "运行中";
}
