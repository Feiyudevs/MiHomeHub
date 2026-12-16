// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Text;
using MiHomeHub.Services.Speech;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 豆包流式识别的二进制帧：头 4 字节 + 可选序列号 + 4 字节长度 + payload。
/// 这几条是踩过坑的：首包不带序列号、音频从 2 起、尾包用负数序列号。
/// </summary>
public class VolcAsrProtocolTests
{
    [Fact]
    public void FullClientRequest_HasNoSequenceAndJsonSerialization()
    {
        var frame = VolcAsrProtocol.FullClientRequest("{\"a\":1}");

        Assert.Equal(0x11, frame[0]);
        Assert.Equal(0x10, frame[1]); // type=1（full client），flags=0
        Assert.Equal(0x10, frame[2]); // ser=JSON，不压缩
        Assert.Equal(0, frame[3]);
        Assert.Equal(8 + 7, frame.Length); // 无序列号：4 字节头 + 4 字节长度
        Assert.Equal(7, ReadInt(frame, 4));
    }

    [Fact]
    public void AudioPacket_StartsAtSequenceTwo()
    {
        var pcm = new byte[] { 1, 2, 3, 4 };
        var frame = VolcAsrProtocol.AudioPacket(VolcAsrProtocol.FirstAudioSequence, pcm, isLast: false);

        Assert.Equal(0x21, frame[1]); // type=2（audio），flags=1（带正序列号）
        Assert.Equal(0x00, frame[2]);
        Assert.Equal(2, ReadInt(frame, 4));
        Assert.Equal(pcm.Length, ReadInt(frame, 8));
        Assert.Equal(pcm, frame[12..]);
    }

    [Fact]
    public void LastAudioPacket_UsesNegativeSequenceAndEmptyPayload()
    {
        var frame = VolcAsrProtocol.AudioPacket(9, ReadOnlySpan<byte>.Empty, isLast: true);

        Assert.Equal(0x23, frame[1]); // flags=3
        Assert.Equal(-9, ReadInt(frame, 4));
        Assert.Equal(0, ReadInt(frame, 8));
        Assert.Equal(12, frame.Length);
    }

    [Fact]
    public void Parse_ServerResultFrame_ExtractsJsonAndLastFlag()
    {
        var json = Encoding.UTF8.GetBytes("{\"result\":{\"text\":\"开灯\"}}");
        var frame = BuildServerFrame(flags: 0x02, json);

        var parsed = VolcAsrProtocol.Parse(frame);

        Assert.NotNull(parsed);
        Assert.True(parsed!.IsLast);
        Assert.Equal("开灯", parsed.Json?["result"]?["text"]?.GetValue<string>());
    }

    [Fact]
    public void Parse_ErrorFrame_KeepsCodeAndMessage()
    {
        var message = Encoding.UTF8.GetBytes("bad audio");
        var frame = new byte[4 + 8 + message.Length];
        frame[0] = 0x11;
        frame[1] = 0xF0; // type=15
        frame[2] = 0x00;
        WriteInt(frame, 4, 45000002);
        WriteInt(frame, 8, message.Length);
        message.CopyTo(frame, 12);

        var parsed = VolcAsrProtocol.Parse(frame);

        Assert.NotNull(parsed);
        Assert.Equal(45000002, parsed!.ErrorCode);
        Assert.Equal("bad audio", parsed.ErrorMessage);
    }

    private static byte[] BuildServerFrame(int flags, byte[] json)
    {
        var frame = new byte[4 + 4 + json.Length];
        frame[0] = 0x11;
        frame[1] = (byte)((0b1001 << 4) | flags);
        frame[2] = 0x10; // ser=JSON
        WriteInt(frame, 4, json.Length);
        json.CopyTo(frame, 8);
        return frame;
    }

    private static void WriteInt(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static int ReadInt(byte[] buffer, int offset) =>
        (buffer[offset] << 24) | (buffer[offset + 1] << 16) | (buffer[offset + 2] << 8) | buffer[offset + 3];
}
