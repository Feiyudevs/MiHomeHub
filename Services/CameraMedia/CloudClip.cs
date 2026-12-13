// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 一条云端录像（若干已解密的 fMP4 分片）。
/// <para>
/// 云端的每个分片都是独立的初始化段（ftyp + moov + moof + mdat），不能直接字节拼接。
/// 这里保留第一段的 ftyp + moov 作为初始化段，后面每段只取 moof + mdat，
/// 并把 tfhd 的 base_data_offset 平移到新文件里的 moof 位置——编码数据一个字节不改。
/// </para>
/// </summary>
public sealed class CloudClip
{
    private byte[]? _file;
    private int _fileSegment = -1;
    private readonly object _lock = new();

    public CloudClip(IReadOnlyList<byte[]> segments, IReadOnlyList<double> durations, CameraCloudPlaylist playlist)
    {
        Segments = segments;
        Durations = durations;
        Playlist = playlist;
        SegmentFrames = CountVideoFrames(segments);
        FrameCount = SegmentFrames.Sum();
        Duration = durations.Sum();
        Fps = Duration > 0 && FrameCount > 0
            ? Math.Clamp(FrameCount / Duration, 8, 30)
            : 20;
    }

    public IReadOnlyList<byte[]> Segments { get; }
    public IReadOnlyList<double> Durations { get; }
    public CameraCloudPlaylist Playlist { get; }
    public int[] SegmentFrames { get; }
    public int FrameCount { get; }
    public double Duration { get; }
    public double Fps { get; }

    /// <summary>第 <paramref name="segment"/> 段第一帧的全局帧号。</summary>
    public int FrameAtSegment(int segment)
    {
        var n = 0;
        for (var i = 0; i < segment && i < SegmentFrames.Length; i++) n += SegmentFrames[i];
        return n;
    }

    /// <summary>第 <paramref name="frame"/> 帧落在哪一段。</summary>
    public int SegmentAtFrame(int frame)
    {
        var n = 0;
        for (var i = 0; i < SegmentFrames.Length; i++)
        {
            n += SegmentFrames[i];
            if (frame < n) return i;
        }
        return Math.Max(0, SegmentFrames.Length - 1);
    }

    public string DurationText => TimeSpan.FromSeconds(Math.Max(0, Duration)).ToString(Duration >= 3600 ? @"h\:mm\:ss" : @"m\:ss");

    /// <summary>按顺序拼好的单文件 fMP4；第一次调用时构建，之后复用。</summary>
    public byte[] BuildFile() => BuildFile(0);

    /// <summary>从第 <paramref name="startSegment"/> 段开始拼（续播 / 按段跳转用）。</summary>
    public byte[] BuildFile(int startSegment)
    {
        lock (_lock)
        {
            var segment = Math.Clamp(startSegment, 0, Math.Max(0, Segments.Count - 1));
            // 同一次播放里画面推流与声音共用这一份：跳一次只拼一次
            if (_file != null && _fileSegment == segment) return _file;
            var built = BuildCore(segment);
            _file = built;
            _fileSegment = segment;
            return built;
        }
    }

    /// <summary>写到磁盘（导出 MP4）。</summary>
    public string SaveTo(string path)
    {
        var bytes = BuildFile();
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private byte[] BuildCore(int startSegment)
    {
        if (Segments.Count == 0) throw new InvalidOperationException("没有可拼接的片段");

        var first = Segments[0];
        var firstBoxes = ReadBoxes(first, 0, first.Length);
        var ftyp = firstBoxes.FirstOrDefault(b => b.Type == "ftyp");
        var moov = firstBoxes.FirstOrDefault(b => b.Type == "moov");
        if (ftyp.Type == null || moov.Type == null)
            throw new InvalidOperationException("云端分片缺少 ftyp / moov，无法拼接");

        var init = Concat(first, ftyp.Start, ftyp.Size, moov.Start, moov.Size);
        var timescales = ReadTrackTimescales(first, moov);
        var output = new MemoryStream((int)Math.Min(int.MaxValue - 1024, Segments.Sum(s => (long)s.Length)));
        output.Write(init);

        var timeline = 0.0;
        for (var i = startSegment; i < Segments.Count; i++)
        {
            var seg = Segments[i];
            var boxes = ReadBoxes(seg, 0, seg.Length);
            var segMoof = boxes.FirstOrDefault(b => b.Type == "moof");
            var segMdat = boxes.FirstOrDefault(b => b.Type == "mdat");
            if (segMoof.Type == null || segMdat.Type == null)
                throw new InvalidOperationException($"第 {i + 1} 个分片缺少 moof / mdat");

            var newMoofStart = output.Position;
            var moofBytes = PatchMoof(seg, segMoof, newMoofStart, timeline, timescales);
            output.Write(moofBytes);
            output.Write(seg, segMdat.Start, segMdat.Size);
            timeline += i < Durations.Count ? Durations[i] : 0;
        }

        return output.ToArray();
    }

    /// <summary>
    /// 把 moof 里每个 traf 的 tfhd.base_data_offset 平移到新文件中的 moof 位置，
    /// 并把每段都从 0 开始的 tfdt 改成累计时间，否则播放器只认第一段。
    /// </summary>
    private static byte[] PatchMoof(byte[] seg, Box moof, long newMoofStart, double timelineSeconds,
        IReadOnlyDictionary<int, uint> timescales)
    {
        var buf = new byte[moof.Size];
        Buffer.BlockCopy(seg, moof.Start, buf, 0, moof.Size);
        var moofStart = moof.Start;

        foreach (var traf in ReadBoxes(buf, moof.Header, buf.Length))
        {
            if (traf.Type != "traf") continue;

            var trackId = -1;
            foreach (var tfhd in ReadBoxes(buf, traf.PayloadStart, traf.PayloadStart + traf.PayloadSize))
            {
                if (tfhd.Type != "tfhd" || tfhd.PayloadSize < 8) continue;
                var p = tfhd.PayloadStart;
                var track = (int)BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(p + 4, 4));
                trackId = track;
                var flags = (uint)((buf[p + 1] << 16) | (buf[p + 2] << 8) | buf[p + 3]);
                if ((flags & 0x01) == 0) continue;

                var baseOffset = p + 8; // fullbox(4) + track_ID(4)
                if (baseOffset + 8 > p + tfhd.PayloadSize) continue;
                var oldBase = (long)BinaryPrimitives.ReadUInt64BigEndian(buf.AsSpan(baseOffset, 8));
                var delta = oldBase - moofStart;
                var neu = newMoofStart + delta;
                if (neu < 0) neu = 0;
                BinaryPrimitives.WriteUInt64BigEndian(buf.AsSpan(baseOffset, 8), (ulong)neu);
            }

            if (trackId <= 0 || !timescales.TryGetValue(trackId, out var timescale) || timescale == 0)
                continue;

            foreach (var tfdt in ReadBoxes(buf, traf.PayloadStart, traf.PayloadStart + traf.PayloadSize))
            {
                if (tfdt.Type != "tfdt" || tfdt.PayloadSize < 8) continue;
                var p = tfdt.PayloadStart;
                var value = (ulong)Math.Round(Math.Max(0, timelineSeconds) * timescale);
                if (buf[p] == 1 && tfdt.PayloadSize >= 12)
                    BinaryPrimitives.WriteUInt64BigEndian(buf.AsSpan(p + 4, 8), value);
                else
                    BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(p + 4, 4), (uint)Math.Min(value, uint.MaxValue));
            }
        }

        return buf;
    }

    /// <summary>从 moov 里读每个 trak 的 track_ID → mdhd timescale，用来重写 tfdt。</summary>
    private static Dictionary<int, uint> ReadTrackTimescales(byte[] data, Box moov)
    {
        var map = new Dictionary<int, uint>();
        foreach (var trak in ReadBoxes(data, moov.PayloadStart, moov.PayloadStart + moov.PayloadSize))
        {
            if (trak.Type != "trak") continue;

            var trackId = 0;
            uint timescale = 0;
            foreach (var child in ReadBoxes(data, trak.PayloadStart, trak.PayloadStart + trak.PayloadSize))
            {
                if (child.Type == "tkhd" && child.PayloadSize >= 16)
                {
                    var p = child.PayloadStart;
                    var version = data[p];
                    var at = p + 4 + (version == 1 ? 16 : 8);
                    if (at + 4 <= p + child.PayloadSize)
                        trackId = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at, 4));
                }
                else if (child.Type == "mdia")
                {
                    foreach (var mdia in ReadBoxes(data, child.PayloadStart, child.PayloadStart + child.PayloadSize))
                    {
                        if (mdia.Type != "mdhd" || mdia.PayloadSize < 16) continue;
                        var p = mdia.PayloadStart;
                        var version = data[p];
                        var at = p + 4 + (version == 1 ? 16 : 8);
                        if (at + 4 <= p + mdia.PayloadSize)
                            timescale = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at, 4));
                    }
                }
            }

            if (trackId > 0 && timescale > 0) map[trackId] = timescale;
        }
        return map;
    }

    /// <summary>每段视频轨的采样数：优先 track_ID=1，找不到就用第一个 traf。</summary>
    private static int[] CountVideoFrames(IReadOnlyList<byte[]> segments)
    {
        var result = new int[segments.Count];
        for (var s = 0; s < segments.Count; s++)
        {
            var seg = segments[s];
            var total = 0;
            foreach (var box in ReadBoxes(seg, 0, seg.Length))
            {
                if (box.Type != "moof") continue;
                var firstTrackCount = -1;
                foreach (var traf in ReadBoxes(seg, box.PayloadStart, box.PayloadStart + box.PayloadSize))
                {
                    if (traf.Type != "traf") continue;
                    var trackId = -1;
                    var count = 0;
                    foreach (var child in ReadBoxes(seg, traf.PayloadStart, traf.PayloadStart + traf.PayloadSize))
                    {
                        if (child.Type == "tfhd" && child.PayloadSize >= 8)
                            trackId = (int)BinaryPrimitives.ReadUInt32BigEndian(
                                seg.AsSpan(child.PayloadStart + 4, 4));
                        else if (child.Type == "trun" && child.PayloadSize >= 8)
                            count += (int)BinaryPrimitives.ReadUInt32BigEndian(
                                seg.AsSpan(child.PayloadStart + 4, 4));
                    }
                    if (firstTrackCount < 0) firstTrackCount = count;
                    if (trackId == 1) { total += count; firstTrackCount = -2; break; }
                }
                if (firstTrackCount >= 0) total += firstTrackCount;
            }
            result[s] = total;
        }
        return result;
    }

    private static byte[] Concat(byte[] src, int start1, int size1, int start2, int size2)
    {
        var b = new byte[size1 + size2];
        Buffer.BlockCopy(src, start1, b, 0, size1);
        Buffer.BlockCopy(src, start2, b, size1, size2);
        return b;
    }

    // ── MP4 box 读取 ──────────────────────────────────────────

    private readonly record struct Box(string Type, int Start, int Size, int Header, int PayloadStart, int PayloadSize);

    private static List<Box> ReadBoxes(byte[] data, int start, int end)
    {
        var list = new List<Box>();
        var p = start;
        while (p + 8 <= end)
        {
            var size = (long)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p, 4));
            var type = System.Text.Encoding.ASCII.GetString(data, p + 4, 4);
            var header = 8;
            if (size == 1)
            {
                if (p + 16 > end) break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(p + 8, 8));
                header = 16;
            }
            else if (size == 0)
            {
                size = end - p;
            }

            if (size < header || p + size > end) break;
            list.Add(new Box(type, p, (int)size, header, p + header, (int)size - header));
            p += (int)size;
        }
        return list;
    }
}
