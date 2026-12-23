// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;

namespace MiHomeHub.Services.ThirdParty.Midea;

/// <summary>复式洗衣机的桶类型（帧头后第一个字节）：三个桶各发各的状态、各收各的控制。</summary>
internal enum MideaDuplexBucket : byte
{
    /// <summary>小筒（波轮迷你洗，位置 1）。</summary>
    SmallWasher = 0xDA,

    /// <summary>大筒（滚筒主洗，位置 2）。</summary>
    MainWasher = 0xDB,

    /// <summary>干衣筒（位置 1）。</summary>
    Dryer = 0xDC,
}

/// <summary>
/// 复式 / 多筒洗衣机（型号码 0xD9，如美的可爱多三筒 MD11DDEX）的帧协议。
/// <para>
/// 和单筒家电（DB / DC / BF）不一样：没有消息号与 CRC8，正文首字节直接是桶类型，后面跟
/// 「tag + 长度 + 值」的 TLV，整帧只带一个累加和。查询帧是 <c>桶类型 + TLV(0x32 位置)</c>，
/// 控制帧是 <c>桶类型 + 要改的字段 TLV</c>。依据是美居云端下发的设备协议脚本
/// T_0000_D9_13363_*.lua 的 jsonToData / dataToJson。
/// </para>
/// <para>
/// 三个桶的标签号并不通用：小筒（da）水温在 0x20、脱水在 0x08；干衣筒（dc）只有程序 /
/// 烘干档 / 定时，状态在 0x13 起。下面按桶分别取标签，不要拿大筒的标签直接套到别的桶上。
/// </para>
/// </summary>
internal static class MideaDuplexCommand
{
    public const byte TagPower = 0x01;
    public const byte TagControlStatus = 0x02;
    public const byte TagProgram = 0x04;
    public const byte TagWaterLevel = 0x05;
    public const byte TagTemperature = 0x08;
    public const byte TagDehydrationSpeed = 0x09;

    private const byte TagWashTime = 0x0A;
    private const byte TagRemainTime = 0x23;
    private const byte TagRunningStatus = 0x24;
    private const byte TagProgress = 0x25;
    private const byte TagErrorCode = 0x26;
    private const byte TagDehydrationTime = 0x27;
    private const byte TagLocation = 0x32;

    /// <summary>小筒（da）自己的标签号。</summary>
    private const byte DaTemperature = 0x20;
    private const byte DaSpin = 0x08;
    private const byte DaRemainTime = 0x1D;
    private const byte DaRunningStatus = 0x1E;
    private const byte DaErrorCode = 0x1F;
    private const byte DaProgress = 0x21;

    /// <summary>干衣筒（dc）自己的标签号。</summary>
    private const byte DcRemainTime = 0x16;
    private const byte DcRunningStatus = 0x13;
    private const byte DcErrorCode = 0x14;
    private const byte DcIntensity = 0x07;

    /// <summary>真机上报的桶位置（协议脚本查询示例 + 社区实测）：大筒在下（2），两个小筒在上（1）。</summary>
    public static byte LocationOf(MideaDuplexBucket bucket) =>
        bucket == MideaDuplexBucket.MainWasher ? (byte)2 : (byte)1;

    /// <summary>查某个桶的状态：<c>AA 0E D9 D0 00 00 00 00 00 03 桶 32 01 位置 校验和</c>。</summary>
    public static byte[] BuildQuery(MideaDuplexBucket bucket)
    {
        var frame = new byte[15];
        frame[0] = 0xAA;
        frame[1] = 0x0E;
        frame[2] = (byte)MideaDeviceType.DuplexWasher;
        frame[3] = 0xD0;
        frame[9] = (byte)MideaFrameType.Query;
        frame[10] = (byte)bucket;
        frame[11] = TagLocation;
        frame[12] = 0x01;
        frame[13] = LocationOf(bucket);
        frame[14] = MideaFrame.Checksum(frame.AsSpan(1, 13));
        return frame;
    }

    /// <summary>
    /// 控制某个桶：<c>AA 长度 D9 00 00 00 00 00 00 02 桶 [tag 01 值]... 校验和</c>。
    /// 整帧只有要改的字段，没带的项设备保持原样——不像 DB 那样要补 0xFF。
    /// </summary>
    public static byte[] BuildControl(MideaDuplexBucket bucket, params (byte Tag, byte Value)[] fields)
    {
        var frame = new byte[11 + fields.Length * 3 + 1];
        frame[0] = 0xAA;
        frame[1] = (byte)(frame.Length - 1);
        frame[2] = (byte)MideaDeviceType.DuplexWasher;
        frame[9] = (byte)MideaFrameType.Control;
        frame[10] = (byte)bucket;
        var index = 11;
        foreach (var (tag, value) in fields)
        {
            frame[index] = tag;
            frame[index + 1] = 0x01;
            frame[index + 2] = value;
            index += 3;
        }
        frame[^1] = MideaFrame.Checksum(frame.AsSpan(1, frame.Length - 2));
        return frame;
    }

    public static bool TryParseReply(
        byte[] frame,
        out MideaFrameType frameType,
        out MideaDuplexBucket bucket,
        out Dictionary<byte, byte[]> fields)
    {
        frameType = default;
        bucket = default;
        fields = new Dictionary<byte, byte[]>();

        if (frame.Length < 13 || frame[0] != 0xAA) return false;
        var declared = frame[1] + 1;
        if (frame.Length < declared) return false;
        frame = frame[..declared];
        if (MideaFrame.Checksum(frame[1..^1]) != frame[^1]) return false;

        frameType = (MideaFrameType)frame[9];
        if (frameType is not (MideaFrameType.Control or MideaFrameType.Query or MideaFrameType.Report))
            return false;

        bucket = (MideaDuplexBucket)frame[10];
        if (bucket is not (MideaDuplexBucket.SmallWasher or MideaDuplexBucket.MainWasher or MideaDuplexBucket.Dryer))
            return false;

        var index = 11;
        var end = declared - 1; // 不含末尾校验和
        while (index + 2 <= end)
        {
            var tag = frame[index];
            var length = frame[index + 1];
            if (index + 2 + length > end) break;
            fields[tag] = frame.AsSpan(index + 2, length).ToArray();
            index += 2 + length;
        }
        return fields.Count > 0;
    }

    /// <summary>某个桶的状态标签号：小筒 / 干衣筒各自一套，不能套用大筒的。</summary>
    public static byte RunningStatusTag(MideaDuplexBucket bucket) => bucket switch
    {
        MideaDuplexBucket.SmallWasher => DaRunningStatus,
        MideaDuplexBucket.Dryer => DcRunningStatus,
        _ => TagRunningStatus,
    };

    public static byte RemainTimeTag(MideaDuplexBucket bucket) => bucket switch
    {
        MideaDuplexBucket.SmallWasher => DaRemainTime,
        MideaDuplexBucket.Dryer => DcRemainTime,
        _ => TagRemainTime,
    };

    public static byte ErrorCodeTag(MideaDuplexBucket bucket) => bucket switch
    {
        MideaDuplexBucket.SmallWasher => DaErrorCode,
        MideaDuplexBucket.Dryer => DcErrorCode,
        _ => TagErrorCode,
    };

    public static byte ProgressTag(MideaDuplexBucket bucket) => bucket switch
    {
        MideaDuplexBucket.SmallWasher => DaProgress,
        MideaDuplexBucket.MainWasher => TagProgress,
        _ => 0,
    };

    /// <summary>水温标签：大筒 0x08、小筒 0x20；干衣筒没有水温（返回 0）。</summary>
    public static byte TemperatureTag(MideaDuplexBucket bucket) => bucket switch
    {
        MideaDuplexBucket.MainWasher => TagTemperature,
        MideaDuplexBucket.SmallWasher => DaTemperature,
        _ => 0,
    };

    /// <summary>脱水标签：大筒 0x09、小筒 0x08；干衣筒没有（返回 0）。</summary>
    public static byte SpinTag(MideaDuplexBucket bucket) => bucket switch
    {
        MideaDuplexBucket.MainWasher => TagDehydrationSpeed,
        MideaDuplexBucket.SmallWasher => DaSpin,
        _ => 0,
    };

    /// <summary>水位标签：大筒 / 小筒 0x05；干衣筒没有（返回 0）。</summary>
    public static byte WaterLevelTag(MideaDuplexBucket bucket) =>
        bucket == MideaDuplexBucket.Dryer ? (byte)0 : TagWaterLevel;

    /// <summary>干衣筒的烘干档标签；其余桶返回 0。</summary>
    public static byte IntensityTag(MideaDuplexBucket bucket) =>
        bucket == MideaDuplexBucket.Dryer ? DcIntensity : (byte)0;

    /// <summary>按桶组一帧参数字段：程序必带，其余按桶支持的范围带。</summary>
    public static (byte Tag, byte Value)[] ParamFields(
        MideaDuplexBucket bucket, int program, int? param1, int? param2, int? waterLevel)
    {
        var fields = new List<(byte Tag, byte Value)> { (TagProgram, Clamp(program)) };
        var tempTag = TemperatureTag(bucket);
        if (tempTag != 0 && param1 is { } temp) fields.Add((tempTag, Clamp(temp)));
        if (bucket == MideaDuplexBucket.Dryer)
        {
            if (param1 is { } intensity) fields.Add((DcIntensity, Clamp(intensity)));
            return fields.ToArray();
        }
        var spinTag = SpinTag(bucket);
        if (spinTag != 0 && param2 is { } spin) fields.Add((spinTag, Clamp(spin)));
        if (waterLevel is { } level) fields.Add((TagWaterLevel, Clamp(level)));
        return fields.ToArray();
    }

    private static byte Clamp(int value) => (byte)Math.Clamp(value, 0, 255);

    /// <summary>大筒（0xDB）的 TLV → 界面用的家电状态；其余两个桶只取摘要塞进原始字段。</summary>
    public static MideaApplianceState ParseMainState(IReadOnlyDictionary<byte, byte[]> fields)
    {
        var bucket = ParseBucketState(MideaDuplexBucket.MainWasher, fields);
        var state = new MideaApplianceState
        {
            Power = bucket.Power,
            Running = bucket.Running,
            Progress = bucket.Progress,
            RemainingMinutes = bucket.RemainMinutes,
            StatusText = bucket.StatusText,
        };
        if (bucket.Program >= 0) state.Extras["program"] = bucket.Program;
        if (bucket.WaterLevel >= 0) state.Extras["waterLevel"] = bucket.WaterLevel;
        if (bucket.WaterTemp >= 0) state.Extras["waterTemp"] = bucket.WaterTemp;
        if (bucket.Spin >= 0) state.Extras["spin"] = bucket.Spin;
        if (ReadInt(fields, TagWashTime) is { } washTime) state.Extras["washTime"] = washTime;
        if (ReadInt(fields, TagDehydrationTime) is { } dehydrationTime)
            state.Extras["dehydrationTime"] = dehydrationTime;
        state.Extras["error"] = bucket.Error;
        if (ReadInt(fields, TagLocation) is { } location) state.Extras["location"] = location;
        state.Extras["runningStatus"] = bucket.RunningStatus;
        return state;
    }

    /// <summary>不管哪个桶都按它自己的标签表解析成统一状态。</summary>
    public static MideaDuplexBucketState ParseBucketState(
        MideaDuplexBucket bucket, IReadOnlyDictionary<byte, byte[]> fields)
    {
        var power = ReadInt(fields, TagPower) is > 0;
        var runningStatus = ReadInt(fields, RunningStatusTag(bucket)) ?? 0;
        var error = ReadInt(fields, ErrorCodeTag(bucket)) ?? 0;
        // 协议脚本同款：暂停态带故障码时按故障算
        if (bucket != MideaDuplexBucket.Dryer && runningStatus == 3 && error != 0) runningStatus = 5;

        var progress = ProgressOf(ReadInt(fields, ProgressTag(bucket)) ?? 0);
        var running = power && (bucket == MideaDuplexBucket.Dryer ? runningStatus == 2 : runningStatus is 2 or 6);
        var status = !power
            ? "已关机"
            : bucket == MideaDuplexBucket.Dryer
                ? runningStatus switch
                {
                    2 => progress > 0 ? MideaApplianceCommand.ProgressText(progress) : "烘干中",
                    3 => "已暂停",
                    4 or 10 => "已完成",
                    5 => "故障",
                    6 or 8 or 9 => "预约中",
                    _ => "待机",
                }
                : runningStatus switch
                {
                    2 => progress > 0 ? MideaApplianceCommand.ProgressText(progress) : "运行中",
                    3 => "已暂停",
                    4 => "已完成",
                    5 => "故障",
                    6 => "预约中",
                    _ => "待机",
                };

        return new MideaDuplexBucketState
        {
            Bucket = bucket,
            Power = power,
            Running = running,
            Paused = power && runningStatus == 3 && error == 0,
            StatusText = status,
            RemainMinutes = power ? ReadInt(fields, RemainTimeTag(bucket)) : null,
            Progress = progress,
            Program = ReadInt(fields, TagProgram) ?? -1,
            WaterTemp = bucket == MideaDuplexBucket.Dryer ? -1 : ReadInt(fields, TemperatureTag(bucket)) ?? -1,
            Spin = bucket == MideaDuplexBucket.Dryer ? -1 : ReadInt(fields, SpinTag(bucket)) ?? -1,
            WaterLevel = bucket == MideaDuplexBucket.Dryer ? -1 : ReadInt(fields, TagWaterLevel) ?? -1,
            Intensity = bucket == MideaDuplexBucket.Dryer ? ReadInt(fields, DcIntensity) ?? -1 : -1,
            WashTime = ReadInt(fields, TagWashTime) ?? -1,
            DryTime = bucket == MideaDuplexBucket.Dryer ? ReadInt(fields, TagWaterLevel) ?? -1 : -1,
            Error = error,
            RunningStatus = runningStatus,
            Location = ReadInt(fields, TagLocation) ?? LocationOf(bucket),
        };
    }

    /// <summary>把小筒 / 干衣筒的状态摘要写进原始字段（抽屉「协议能力（调试）」里看），不影响主状态。</summary>
    public static void AppendBucketExtras(
        MideaDuplexBucket bucket, IReadOnlyDictionary<byte, byte[]> fields, MideaApplianceState state)
    {
        var prefix = bucket switch
        {
            MideaDuplexBucket.SmallWasher => "da",
            MideaDuplexBucket.Dryer => "dc",
            _ => "db",
        };
        var statusTag = RunningStatusTag(bucket);
        var remainTag = RemainTimeTag(bucket);
        var progressTag = ProgressTag(bucket);
        if (ReadInt(fields, TagPower) is { } power) state.Extras[$"{prefix}_power"] = power;
        if (ReadInt(fields, TagProgram) is { } program) state.Extras[$"{prefix}_program"] = program;
        if (ReadInt(fields, statusTag) is { } status) state.Extras[$"{prefix}_running_status"] = status;
        if (ReadInt(fields, remainTag) is { } remain) state.Extras[$"{prefix}_remain_time"] = remain;
        if (progressTag != 0 && ReadInt(fields, progressTag) is { } progress)
            state.Extras[$"{prefix}_progress"] = progress;
    }

    private static int ProgressOf(int mask)
    {
        for (var i = 0; i < 7; i++)
            if ((mask & (1 << i)) != 0)
                return i + 1;
        return 0;
    }

    /// <summary>TLV 单值按小端读（和协议脚本 length==2 时的拼法一致），1~3 字节都支持。</summary>
    private static int? ReadInt(IReadOnlyDictionary<byte, byte[]> fields, byte tag)
    {
        if (!fields.TryGetValue(tag, out var bytes) || bytes.Length is 0 or > 3) return null;
        var value = 0;
        for (var i = 0; i < bytes.Length; i++) value |= bytes[i] << (8 * i);
        return value;
    }
}

/// <summary>单个桶解析出来的完整状态（大筒 / 小筒 / 干衣筒各自一份）。</summary>
internal sealed class MideaDuplexBucketState
{
    public MideaDuplexBucket Bucket { get; set; }
    public bool Power { get; set; }
    public bool Running { get; set; }
    public bool Paused { get; set; }
    public string StatusText { get; set; } = "待机";
    public int? RemainMinutes { get; set; }
    public int Progress { get; set; }
    public int Program { get; set; } = -1;
    public int WaterTemp { get; set; } = -1;
    public int Spin { get; set; } = -1;
    public int WaterLevel { get; set; } = -1;
    public int Intensity { get; set; } = -1;
    public int WashTime { get; set; } = -1;
    public int DryTime { get; set; } = -1;
    public int Error { get; set; }
    public int RunningStatus { get; set; }
    public int Location { get; set; }
}