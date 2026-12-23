// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using MiHomeHub.Services.CameraMedia;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 云端录像拼接：个别门锁 / 门铃的分片把 mdat 长度写成 0（到分片末尾为止），
/// 原样拼进新文件会被当成「一直到文件末尾」，播放器读完第一段就收工——
/// 现场反馈的「只播开头一小段就跳到结尾」就是它。这里把改写后的文件结构钉住。
/// </summary>
public class CloudClipTests
{
    /// <summary>第一段带过 ftyp / moov 之后，后面的分片就不带了。</summary>
    private bool _initWritten;

    [Fact]
    public void BuildFile_RewritesZeroLengthMdat()
    {
        var clip = new CloudClip(
            new[] { Segment("ABCD"), Segment("WXYZ") },
            new[] { 1.0, 1.0 },
            new CameraCloudPlaylist());

        var file = clip.BuildFile();

        Assert.Equal(2, clip.RepairedMdats);
        var payloads = MdatPayloads(file);
        Assert.Equal(new[] { "ABCD", "WXYZ" }, payloads);
    }

    [Fact]
    public void BuildFile_KeepsExplicitMdatLength()
    {
        var clip = new CloudClip(
            new[] { Segment("ABCD", zeroLength: false), Segment("WXYZ", zeroLength: false) },
            new[] { 1.0, 1.0 },
            new CameraCloudPlaylist());

        var file = clip.BuildFile();

        Assert.Equal(0, clip.RepairedMdats);
        Assert.Equal(new[] { "ABCD", "WXYZ" }, MdatPayloads(file));
    }

    /// <summary>
    /// 门锁云端分片里会塞多个 moof + mdat 片段，以前每段只搬第一个，
    /// 后面的片段整个丢掉，表现是播开头一下、进度条直接跳结尾。这里确保一段里的片段全都保留。
    /// </summary>
    [Fact]
    public void BuildFile_KeepsAllFragmentsInSegment()
    {
        var first = new List<byte>();
        first.AddRange(Box("ftyp", Encoding.ASCII.GetBytes("isom")));
        first.AddRange(Box("moov", Array.Empty<byte>()));
        first.AddRange(Fragment(first, "AAAA", zeroLength: false));
        first.AddRange(Fragment(first, "BBBB", zeroLength: true));
        var second = new List<byte>();
        second.AddRange(Fragment(second, "CCCC", zeroLength: true));
        var clip = new CloudClip(
            new[] { first.ToArray(), second.ToArray() },
            new[] { 2.0, 1.0 },
            new CameraCloudPlaylist());

        var file = clip.BuildFile();

        Assert.Equal(new[] { "AAAA", "BBBB", "CCCC" }, MdatPayloads(file));
        // 每个 moof 的 base_data_offset 都要跟着它在新文件里的位置平移（这里原来指向 moof 起点 +64）
        var moofCount = 0;
        var t = 0;
        while (t + 8 <= file.Length)
        {
            var size = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(t, 4));
            var type = Encoding.ASCII.GetString(file, t + 4, 4);
            if (type == "moof")
            {
                moofCount++;
                var baseOffset = BinaryPrimitives.ReadUInt64BigEndian(file.AsSpan(t + 32, 8));
                Assert.Equal((ulong)(t + 64), baseOffset);
            }
            t += size;
        }
        Assert.Equal(3, moofCount);
    }

    /// <summary>追加一个 moof + mdat 片段，tfhd 的 base_data_offset 写成「片段里 moof 起点 +64」。</summary>
    private byte[] Fragment(List<byte> segment, string payload, bool zeroLength = true)
    {
        var oldMoofStart = (ulong)segment.Count;
        var tfhdPayload = new byte[16];
        // flags=0x01（带 base_data_offset）+ track_ID=1 + base_data_offset
        tfhdPayload[3] = 0x01;
        BinaryPrimitives.WriteUInt32BigEndian(tfhdPayload.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteUInt64BigEndian(tfhdPayload.AsSpan(8, 8), oldMoofStart + 64);
        var bytes = new List<byte>();
        bytes.AddRange(Box("moof", Box("traf", Box("tfhd", tfhdPayload))));
        var body = Encoding.ASCII.GetBytes(payload);
        if (zeroLength)
        {
            bytes.AddRange(new byte[] { 0, 0, 0, 0 });
        }
        else
        {
            var head = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(head, (uint)(8 + body.Length));
            bytes.AddRange(head);
        }
        bytes.AddRange(Encoding.ASCII.GetBytes("mdat"));
        bytes.AddRange(body);
        return bytes.ToArray();
    }

    /// <summary>把拼好的文件按 box 顺序走一遍，返回每条 mdat 的负载；size 写成 0 就直接判定失败。</summary>
    private static List<string> MdatPayloads(byte[] data)
    {
        var result = new List<string>();
        var p = 0;
        while (p + 8 <= data.Length)
        {
            var size = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p, 4));
            Assert.NotEqual(0u, size); // 0 = 到文件末尾：后面所有分片都会被吞掉
            Assert.InRange((long)size, 8, data.Length - p);
            var type = Encoding.ASCII.GetString(data, p + 4, 4);
            if (type == "mdat")
                result.Add(Encoding.ASCII.GetString(data, p + 8, (int)size - 8));
            p += (int)size;
        }
        Assert.Equal(data.Length, p);
        return result;
    }

    private byte[] Segment(string payload, bool zeroLength = true)
    {
        var bytes = new List<byte>();
        // 只有第一段带 ftyp / moov，和米家云端分片的排布一致
        if (!_initWritten)
        {
            bytes.AddRange(Box("ftyp", Encoding.ASCII.GetBytes("isom")));
            bytes.AddRange(Box("moov", Array.Empty<byte>()));
            _initWritten = true;
        }
        bytes.AddRange(Box("moof", Box("traf", Tfhd())));
        var mdat = new List<byte>();
        var body = Encoding.ASCII.GetBytes(payload);
        if (zeroLength)
        {
            mdat.AddRange(new byte[4]);
        }
        else
        {
            var head = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(head, (uint)(8 + body.Length));
            mdat.AddRange(head);
        }
        mdat.AddRange(Encoding.ASCII.GetBytes("mdat"));
        mdat.AddRange(body);
        bytes.AddRange(mdat);
        return bytes.ToArray();
    }

    /// <summary>tfhd：version/flags(4) + track_ID(4)，不带 base_data_offset，拼接时不需要平移。</summary>
    private static byte[] Tfhd() => new byte[] { 0, 0, 0, 0, 0, 0, 0, 1 };

    private static byte[] Box(string type, byte[] payload)
    {
        var bytes = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)bytes.Length);
        Encoding.ASCII.GetBytes(type, bytes.AsSpan(4, 4));
        payload.CopyTo(bytes, 8);
        return bytes;
    }
}
