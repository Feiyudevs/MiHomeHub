// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;

namespace MiHomeHub.Services.ThirdParty.Midea;

/// <summary>美的设备类型码（响应帧第 3 字节），只列会碰到的几种。</summary>
internal enum MideaDeviceType : byte
{
    AirConditioner = 0xAC,
    CommercialAc = 0xCC,
    Dehumidifier = 0xA1,
    Fan = 0xFA,
    Purifier = 0xFC,
    Humidifier = 0xFD,

    /// <summary>滚筒洗衣机。</summary>
    Washer = 0xDB,

    /// <summary>复式 / 多筒洗衣机（0xD9，如美的可爱多三筒）：桶类型 + TLV 帧，见 <see cref="MideaDuplexCommand"/>。</summary>
    DuplexWasher = 0xD9,

    /// <summary>干衣机。</summary>
    Dryer = 0xDC,

    /// <summary>嵌入式蒸烤箱。</summary>
    SteamOven = 0xBF,

    /// <summary>冰箱：查询体与空调完全不同（0x00 定长状态报文），不是空调。</summary>
    Refrigerator = 0xCA,

    /// <summary>燃气热水器（0xE3）：查询 / 调温 / 零冷水走独立命令体。</summary>
    GasWaterHeater = 0xE3,

    /// <summary>净饮设备（0xED：净水器 / 管线机 / 茶吧机）：查询体与状态段见 <see cref="MideaWaterCommand"/>。</summary>
    WaterPurifier = 0xED,
}

/// <summary>帧类型（帧头第 10 字节）。</summary>
internal enum MideaFrameType : byte
{
    Control = 0x02,
    Query = 0x03,
    Report = 0x04,
    AbnormalReport = 0x06,

    /// <summary>查询设备信息：回包帧头第 8 字节带设备自报的协议版本。</summary>
    QueryAppliance = 0xA0,
}

/// <summary>
/// 美的 10 字节帧头 + 报文 + 双重校验（调研文档 2.3）：
/// 报文尾部先是 CRC8，整帧尾部再补一个累加和；设备两种都认，读的时候任一通过即可。
/// </summary>
internal static class MideaFrame
{
    private static readonly byte[] Crc8Table =
    {
        0x00, 0x5E, 0xBC, 0xE2, 0x61, 0x3F, 0xDD, 0x83, 0xC2, 0x9C, 0x7E, 0x20, 0xA3, 0xFD, 0x1F, 0x41,
        0x9D, 0xC3, 0x21, 0x7F, 0xFC, 0xA2, 0x40, 0x1E, 0x5F, 0x01, 0xE3, 0xBD, 0x3E, 0x60, 0x82, 0xDC,
        0x23, 0x7D, 0x9F, 0xC1, 0x42, 0x1C, 0xFE, 0xA0, 0xE1, 0xBF, 0x5D, 0x03, 0x80, 0xDE, 0x3C, 0x62,
        0xBE, 0xE0, 0x02, 0x5C, 0xDF, 0x81, 0x63, 0x3D, 0x7C, 0x22, 0xC0, 0x9E, 0x1D, 0x43, 0xA1, 0xFF,
        0x46, 0x18, 0xFA, 0xA4, 0x27, 0x79, 0x9B, 0xC5, 0x84, 0xDA, 0x38, 0x66, 0xE5, 0xBB, 0x59, 0x07,
        0xDB, 0x85, 0x67, 0x39, 0xBA, 0xE4, 0x06, 0x58, 0x19, 0x47, 0xA5, 0xFB, 0x78, 0x26, 0xC4, 0x9A,
        0x65, 0x3B, 0xD9, 0x87, 0x04, 0x5A, 0xB8, 0xE6, 0xA7, 0xF9, 0x1B, 0x45, 0xC6, 0x98, 0x7A, 0x24,
        0xF8, 0xA6, 0x44, 0x1A, 0x99, 0xC7, 0x25, 0x7B, 0x3A, 0x64, 0x86, 0xD8, 0x5B, 0x05, 0xE7, 0xB9,
        0x8C, 0xD2, 0x30, 0x6E, 0xED, 0xB3, 0x51, 0x0F, 0x4E, 0x10, 0xF2, 0xAC, 0x2F, 0x71, 0x93, 0xCD,
        0x11, 0x4F, 0xAD, 0xF3, 0x70, 0x2E, 0xCC, 0x92, 0xD3, 0x8D, 0x6F, 0x31, 0xB2, 0xEC, 0x0E, 0x50,
        0xAF, 0xF1, 0x13, 0x4D, 0xCE, 0x90, 0x72, 0x2C, 0x6D, 0x33, 0xD1, 0x8F, 0x0C, 0x52, 0xB0, 0xEE,
        0x32, 0x6C, 0x8E, 0xD0, 0x53, 0x0D, 0xEF, 0xB1, 0xF0, 0xAE, 0x4C, 0x12, 0x91, 0xCF, 0x2D, 0x73,
        0xCA, 0x94, 0x76, 0x28, 0xAB, 0xF5, 0x17, 0x49, 0x08, 0x56, 0xB4, 0xEA, 0x69, 0x37, 0xD5, 0x8B,
        0x57, 0x09, 0xEB, 0xB5, 0x36, 0x68, 0x8A, 0xD4, 0x95, 0xCB, 0x29, 0x77, 0xF4, 0xAA, 0x48, 0x16,
        0xE9, 0xB7, 0x55, 0x0B, 0x88, 0xD6, 0x34, 0x6A, 0x2B, 0x75, 0x97, 0xC9, 0x4A, 0x14, 0xF6, 0xA8,
        0x74, 0x2A, 0xC8, 0x96, 0x15, 0x4B, 0xA9, 0xF7, 0xB6, 0xE8, 0x0A, 0x54, 0xD7, 0x89, 0x6B, 0x35,
    };

    private static byte _messageId;

    public static byte Crc8(ReadOnlySpan<byte> data)
    {
        byte crc = 0;
        foreach (var b in data) crc = Crc8Table[(crc ^ b) & 0xFF];
        return crc;
    }

    public static byte Checksum(ReadOnlySpan<byte> data)
    {
        var sum = 0;
        foreach (var b in data) sum += b;
        return (byte)((~sum + 1) & 0xFF);
    }

    /// <summary>
    /// 组一帧：<paramref name="body"/> 是不含消息号与 CRC8 的报文，
    /// 这里补消息号、CRC8 与整帧校验。
    /// <paramref name="protocolVersion"/> 是设备自报的协议版本（由 query-appliance 学到），空调沿用 0。
    /// <para>
    /// 空调 / 除湿机这类老协议帧正文末尾带「消息号 + CRC8」；洗衣机、干衣机、蒸烤箱等现代家电
    /// 的帧正文后面直接是整帧校验，不能再垫这两个字节（否则短正文的电源指令会被设备读错位）。
    /// </para>
    /// </summary>
    public static byte[] Build(
        MideaDeviceType deviceType, MideaFrameType frameType, ReadOnlySpan<byte> body,
        byte protocolVersion = 0, bool appendMessageIdCrc = true)
    {
        var extra = appendMessageIdCrc ? 2 : 0;
        var data = new byte[body.Length + extra];
        body.CopyTo(data);
        if (appendMessageIdCrc)
        {
            data[^2] = _messageId = (byte)((_messageId + 1) & 0xFF);
            data[^1] = Crc8(data.AsSpan(0, data.Length - 1));
        }

        var frame = new byte[10 + data.Length + 1];
        frame[0] = 0xAA;
        frame[1] = (byte)(frame.Length - 1);
        frame[2] = (byte)deviceType;
        // [3..7] 固定为 0；[8] 协议版本
        frame[8] = protocolVersion;
        frame[9] = (byte)frameType;
        data.CopyTo(frame, 10);
        frame[^1] = Checksum(frame.AsSpan(1, frame.Length - 2));
        return frame;
    }

    /// <summary>
    /// 解一帧：返回帧类型与报文（去掉尾部 CRC8 与整帧校验）。
    /// 只强制校验整帧累加和：TCP 本身不会丢字节，而部分固件（洗衣机 DB、蒸烤箱 BF）
    /// 的报文尾部 CRC8 根本不对，卡它等于把整台设备判死。
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> frame, out MideaFrameType frameType, out byte[] payload)
    {
        frameType = default;
        payload = Array.Empty<byte>();

        if (!TryVerifyFrame(frame, out frame)) return false;

        // 报文 = [10 .. 倒数第二]，最后一个字节是 CRC8（不校验，只当占位跳过）
        var data = frame[10..^1].ToArray();
        if (data.Length < 2) return false;

        frameType = (MideaFrameType)frame[9];
        payload = data[..^1];
        return true;
    }

    /// <summary>
    /// 解一帧现代家电（洗衣机 / 干衣机 / 蒸烤箱）的回包：正文末尾没有 CRC8 / 消息号，
    /// 只去掉整帧累加和。<see cref="TryParse"/> 会多切掉一个正文字节（例如干衣机最后一字节季号），
    /// 家电解析必须走这个。
    /// </summary>
    public static bool TryParseAppliance(ReadOnlySpan<byte> frame, out MideaFrameType frameType, out byte[] payload)
    {
        frameType = default;
        payload = Array.Empty<byte>();

        if (!TryVerifyFrame(frame, out frame)) return false;

        var data = frame[10..^1].ToArray();
        if (data.Length < 2) return false;

        frameType = (MideaFrameType)frame[9];
        payload = data;
        return true;
    }

    /// <summary>
    /// 校验并裁出完整一帧：优先按帧头长度字节截断；个别固件的长度字节写得比实际大 / 小，
    /// 这时退回按整段已收齐的帧校验（外层 5A5A / 8370 已经定界），别把能解析的状态包判成坏包。
    /// </summary>
    private static bool TryVerifyFrame(ReadOnlySpan<byte> frame, out ReadOnlySpan<byte> verified)
    {
        verified = frame;
        if (frame.Length < 12 || frame[0] != 0xAA) return false;

        var declared = frame[1] + 1;
        if (declared <= frame.Length
            && Checksum(frame[1..(declared - 1)]) == frame[declared - 1])
        {
            verified = frame[..declared];
            return true;
        }
        if (Checksum(frame[1..^1]) == frame[^1])
        {
            verified = frame;
            return true;
        }
        return false;
    }

    /// <summary>
    /// 取回包帧头里的协议版本：家电（洗衣机 / 干衣机 / 蒸烤箱）必须用设备自报的版本组帧，
    /// 写死 0 会被设备忽略。
    /// </summary>
    public static bool TryReadProtocolVersion(ReadOnlySpan<byte> frame, out byte protocolVersion)
    {
        protocolVersion = 0;
        if (frame.Length < 10 || frame[0] != 0xAA) return false;
        protocolVersion = frame[8];
        return true;
    }
}
