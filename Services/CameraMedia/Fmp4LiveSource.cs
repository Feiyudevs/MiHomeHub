// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 把内置画面源吐出的实时 fMP4（HEVC / H.264）在线拆开：先拿到 hvcC / avcC 参数集，
/// 之后一帧一个采样。
/// 之所以自己拆而不是交给 Media Foundation 的 SourceReader：MF 读实时 HTTP fMP4 会卡住，
/// 字节在流、帧却迟迟不来（实测解码 0.3fps 且画面错乱）。自己拆只依赖 HTTP 流本身。
/// </summary>
public sealed class Fmp4LiveSource : IDisposable
{
    public enum VideoCodec
    {
        Hevc,
        Avc,
    }

    public readonly record struct Packet(byte[] Data, long Dts, long Duration, bool Key, int Cto = 0);

    private const int MaxBox = 32 * 1024 * 1024;

    /// <summary>参数集到手之后等第一帧的时限：会话建立了却一直不出流，就在这里掐断重来。</summary>
    public int FirstSampleTimeoutMs { get; init; } = 12_000;

    /// <summary>从连上到拿到参数集的时限：电池机要等它醒，几十秒都可能。</summary>
    public int ExtradataTimeoutMs { get; init; } = 12_000;

    /// <summary>画面跑起来之后的停滞时限：摄像机不再发数据就重连，别让画面冻在那一帧。</summary>
    private const int StallTimeoutMs = 20_000;

    private HttpClient? _http;
    private HttpResponseMessage? _response;
    private Stream? _stream;
    private byte[] _buf = new byte[1 << 16];
    private int _len;
    private long _base = 0;
    private bool _stopped;
    /// <summary>首帧参数集阶段的单次读取时限；流已经跑起来后为 0（不设限）。</summary>
    private int _readTimeoutMs;
    private long _dts;
    private static readonly bool Debug = Environment.GetEnvironmentVariable("CAM_DEBUG") == "1";
    private int _boxCount;

    private readonly List<Packet> _queue = new();
    private (long start, List<(long off, int size, bool key, long dur, int cto)> items)? _pending;

    private readonly List<int> _frameSampleSizes = new();
    /// <summary>视频轨的 track_ID：云端 fMP4 同时带视频和 AAC 音轨，拆包只取视频。</summary>
    private int _videoTrackId = 1;

    /// <summary>这一路已经给解码器送过参数集（第一帧的前置或样本自带的都算）。</summary>
    private bool _paramsSent;
    /// <summary>已经解出过至少一个采样：之后才用「停滞」口径，之前是「首帧」口径。</summary>
    private bool _firstSample;
    private int _sampleLog;

    /// <summary>最近一次打开失败的原因；成功时是 <see cref="CameraStreamFailure.None"/>。</summary>
    public CameraStreamFailure Failure { get; private set; } = CameraStreamFailure.None;

    public byte[]? Extradata { get; private set; }
    public VideoCodec Codec { get; private set; } = VideoCodec.Hevc;
    public int NalLengthSize { get; private set; } = 4;
    public byte[] ParameterSets { get; private set; } = Array.Empty<byte>();
    public int Timescale { get; private set; } = 90000;
    public int Width { get; private set; }
    public int Height { get; private set; }

    /// <summary>
    /// 每个采样在转 Annex B 之前原样抛一份（长度前缀的原始字节 + 解码时间戳 + 时长 + 是否关键帧 + 合成偏移）。
    /// 录像直接拿它封装 MP4，不用再解一遍，也不用重编码。
    /// </summary>
    public event Action<byte[], long, int, bool, int>? SampleCaptured;


    public bool Open(string url, out string error)
    {
        error = "";
        Failure = CameraStreamFailure.None;
        try
        {
            // 30 秒：云端打洞自己会等十几秒（服务器把设备叫醒 + NAT 端口漂移），
            // 这里 20 秒会把还在打洞的那次请求提前掐掉，用户看到的就是「打不开」
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var resp = _http
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead)
                .GetAwaiter().GetResult();

            if (!resp.IsSuccessStatusCode)
            {
                // 画面源把真实原因写在响应体里（握手超时 / 音轨没起来 / 设备把连接掐了）。
                // 「500 (Internal Server Error)」这种话对用户和排障都没用，必须把原文读出来。
                var body = "";
                try { body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult(); } catch { }
                Failure = CameraStreamFailure.Classify((int)resp.StatusCode, body);
                error = Failure.Raw.Length > 0 ? Failure.Raw : $"HTTP {(int)resp.StatusCode}";
                resp.Dispose();
                _http.Dispose();
                _http = null;
                return false;
            }

            _response = resp;
            _stream = resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Failure = CameraStreamFailure.FromException(ex);
            error = ex.GetBaseException().Message;
            return false;
        }

        // 读到 moov 为止，此前的 styp/sidx/ftyp 直接跳过。
        // 给一个总时限：遇到不认识的编码（没有 hvcC / avcC）时不会在直播流上无限读下去。
        // 单次读取也设时限：画面源可能已经把 HTTP 响应头回过来了，但 P2P 一直没接上、
        // 一个字节都不往下发，不设限就会永远卡在「正在连接」。
        _readTimeoutMs = 10_000;
        var deadline = Environment.TickCount64 + ExtradataTimeoutMs;
        while (Extradata == null)
        {
            if (Environment.TickCount64 > deadline)
            {
                error = $"{ExtradataTimeoutMs / 1000} 秒内没拿到视频参数集，可能是暂不支持的编码";
                Failure = new CameraStreamFailure(CameraStreamFailureKind.Unsupported,
                    "这台摄像机的画面格式还不在支持范围内。", error);
                return false;
            }

            if (!NextBox(out var type, out _, out var size, out var payload, out var payloadSize))
            {
                error = "画面源没有出画面：摄像机可能离线，或上一次连接还没放掉";
                Failure = new CameraStreamFailure(CameraStreamFailureKind.Transient,
                    CameraStreamFailure.TransientText, error);
                return false;
            }

            if (type == "moov") ParseMoov(payload, payloadSize);
            Drop(size);
        }

        // 参数集到手不等于出画面：摄像机可能握完手就不给流了。
        // 从这里开始每次读取都带时限，超时按「首帧没来」收尾，交给上层重连。
        _readTimeoutMs = FirstSampleTimeoutMs;
        return Extradata is { Length: > 0 };
    }

    /// <summary>取下一个采样，流断了返回 false。</summary>
    public bool TryReadPacket(out Packet packet)
    {
        while (true)
        {
            if (_queue.Count > 0)
            {
                packet = _queue[0];
                _queue.RemoveAt(0);
                MarkSample();
                return true;
            }

            if (_stopped) { packet = default; return false; }

            if (!NextBox(out var type, out var start, out var size, out var payload, out var payloadSize))
            {
                packet = default;
                return false;
            }

            if (type == "moof") ParseMoof(start, payload, payloadSize);
            else if (type == "mdat") ExtractSamples(payload, payloadSize);

            Drop(size);
        }
    }

    // ── 字节窗口 ─────────────────────────────────────────────

    /// <summary>读满一个完整 box，返回类型、起始绝对偏移、总长、负载偏移与长度。</summary>
    private bool NextBox(out string type, out long start, out long size, out int payload, out int payloadSize)
    {
        type = "";
        start = _base;
        size = 0;
        payload = 0;
        payloadSize = 0;

        if (!Ensure(8)) return false;

        start = _base;
        var rawSize = ReadU32(0);
        type = Ascii(4, 4);

        var header = 8;
        long boxSize = rawSize;
        if (rawSize == 1)
        {
            if (!Ensure(16)) return false;
            boxSize = (long)ReadU64(8);
            header = 16;
        }
        else if (rawSize == 0)
        {
            // 到流末尾为止，实时流不该出现，按错误处理
            return false;
        }

        if (boxSize < header || boxSize > MaxBox) return false;
        if (!Ensure((int)boxSize)) return false;

        if (Debug && _boxCount < 20) Console.WriteLine($"[src] box {type} size={boxSize} @{start}");
        _boxCount++;

        size = boxSize;
        payload = header;
        payloadSize = (int)boxSize - header;
        return true;
    }

    private bool Ensure(int count)
    {
        while (_len < count)
        {
            Compact(count);
            var chunk = (_buf.Length - _len) >= 4096 ? _buf.Length - _len : Math.Max(4096, count - _len + 4096);
            if (chunk > _buf.Length - _len) Array.Resize(ref _buf, _len + chunk);

            int read;
            try
            {
                if (_readTimeoutMs > 0)
                {
                    using var cts = new CancellationTokenSource(_readTimeoutMs);
                    read = _stream!.ReadAsync(_buf, _len, _buf.Length - _len, cts.Token).GetAwaiter().GetResult();
                }
                else
                {
                    read = _stream!.Read(_buf, _len, _buf.Length - _len);
                }
            }
            catch
            {
                MarkReadFailure();
                return false;
            }

            if (read <= 0)
            {
                // 对端把流关了：这不算正常结束，按断流处理，上层据此重连
                MarkReadFailure();
                return false;
            }

            _len += read;
        }
        return true;
    }

    /// <summary>第一个采样出来了：之后按「停滞」而不是「首帧」来判断断流。</summary>
    private void MarkSample()
    {
        if (_firstSample) return;
        _firstSample = true;
        _readTimeoutMs = StallTimeoutMs;
    }

    /// <summary>
    /// 读取中断时记下这次属于哪一类，给界面一句能照着做的话。
    /// 只有第一次有效：后面的收尾读取不该把已经判定的原因覆盖掉。
    /// </summary>
    private void MarkReadFailure()
    {
        _stopped = true;
        if (Failure.Kind != CameraStreamFailureKind.None) return;

        Failure = _firstSample
            ? new CameraStreamFailure(CameraStreamFailureKind.Stalled,
                CameraStreamFailure.StalledText, "读取中断：画面停滞后连接断开")
            : new CameraStreamFailure(CameraStreamFailureKind.FirstFrame,
                CameraStreamFailure.FirstFrameText, "读取中断：没等到首帧");
    }

    /// <summary>丢掉已处理的前 n 个字节。</summary>
    private void Drop(long n)
    {
        if (n >= _len) { _len = 0; }
        else
        {
            Buffer.BlockCopy(_buf, (int)n, _buf, 0, _len - (int)n);
            _len -= (int)n;
        }
        _base += n;
    }

    private void Compact(int keep)
    {
        // 窗口太大时先腾出空间，避免无谓扩容
        if (_len + 65536 < _buf.Length) return;
        var cap = Math.Max(keep + 65536, _len + 65536);
        if (cap > _buf.Length) Array.Resize(ref _buf, cap);
    }

    // ── box 解析 ─────────────────────────────────────────────

    private void ParseMoov(int payload, int size)
    {
        if (Debug) Console.WriteLine("[src] moov children");
        DumpChildren(payload, payload + size);
        var end = payload + size;
        var trackId = 1;
        foreach (var (type, ps, psize) in Children(payload, end))
        {
            if (type != "trak") continue;
            trackId = ParseTrackId(ps, psize) ?? trackId;
            var sub = Children(ps, ps + psize);
            int? mdia = null;
            foreach (var (t2, p2, s2) in sub)
            {
                if (t2 == "mdia") { mdia = p2; ParseMdia(p2, p2 + s2); }
            }
            if (Extradata != null)
            {
                _videoTrackId = trackId;
                if (Debug) Console.WriteLine($"[src] video track={_videoTrackId}");
                return;
            }
            trackId++;
        }
    }

    /// <summary>读 trak/tkhd 里的 track_ID，失败时返回 null 由调用方按顺序编号。</summary>
    private int? ParseTrackId(int start, int end)
    {
        foreach (var (type, ps, _) in Children(start, end))
        {
            if (type != "tkhd") continue;
            var version = _buf[ps];
            var p = ps + 4 + (version == 1 ? 16 : 8);
            if (p + 4 > _buf.Length) return null;
            return (int)ReadU32(p);
        }
        return null;
    }

    private void ParseMdia(int start, int end)
    {
        foreach (var (type, ps, psize) in Children(start, end))
        {
            if (type == "mdhd")
            {
                var version = _buf[ps];
                var t = version == 1 ? ReadU32(ps + 20) : ReadU32(ps + 12);
                if (t > 0) Timescale = (int)t;
            }
            else if (type == "minf")
            {
                foreach (var (t2, p2, s2) in Children(ps, ps + psize))
                {
                    if (t2 != "stbl") continue;
                    foreach (var (t3, p3, s3) in Children(p2, p2 + s2))
                    {
                        if (t3 == "stsd") ParseStsd(p3, p3 + s3);
                    }
                }
            }
        }
    }

    private void ParseStsd(int start, int end)
    {
        if (Debug) Console.WriteLine($"[src] stsd {end - start}B");
        // version/flags(4) + entry_count(4)
        var p = start + 8;
        while (p + 8 <= end)
        {
            var entrySize = (int)ReadU32(p);
            if (entrySize < 8 || p + entrySize > end) return;

            // 视觉采样条目固定字段有 78 字节，子 box 位置不固定，直接在条目里扫参数集
            // HEVC -> hvcC；H.264 -> avcC（智能家庭屏这类摄像头就是 AVC）
            for (var q = p + 8; q + 8 <= p + entrySize; q++)
            {
                var box = Ascii(q + 4, 4);
                if (box != "hvcC" && box != "avcC") continue;
                var cfgSize = (int)ReadU32(q);
                if (cfgSize < 8 || q + cfgSize > p + entrySize) continue;

                Extradata = new byte[cfgSize - 8];
                Buffer.BlockCopy(_buf, q + 8, Extradata, 0, cfgSize - 8);
                if (box == "hvcC")
                {
                    Codec = VideoCodec.Hevc;
                    ParseHvcC(Extradata);
                }
                else
                {
                    Codec = VideoCodec.Avc;
                    ParseAvcC(Extradata);
                }
                if (Debug)
                    Console.WriteLine($"[src] extradata {box} {Extradata.Length}B nal={NalLengthSize} 参数集={ParameterSets.Length}B");
                return;
            }

            p += entrySize;
        }
    }

    private void ParseMoof(long moofStart, int payload, int size)
    {
        var items = new List<(long off, int size, bool key, long dur, int cto)>();
        long baseData = moofStart;
        var defaultDur = 0;
        var defaultSize = 0;
        var defaultFlags = 0;

        foreach (var (type, ps, psize) in Children(payload, payload + size))
        {
            if (type != "traf") continue;

            long trafBase = baseData;
            var samples = new List<(int size, bool key, long dur, int cto)>();
            int? dataOffset = null;
            var videoTrack = true;

            foreach (var (t2, p2, s2) in Children(ps, ps + psize))
            {
                if (!videoTrack) continue;
                switch (t2)
                {
                    case "tfhd":
                    {
                        var flags = ReadFlags(p2);
                        var track = (int)ReadU32(p2 + 4);
                        if (Debug) Console.WriteLine($"[src] traf track={track} video={_videoTrackId}");
                        if (_videoTrackId > 0 && track != _videoTrackId)
                        {
                            videoTrack = false;
                            break;
                        }
                        var q = p2 + 8;
                        if ((flags & 0x01) != 0) { trafBase = (long)ReadU64(q); q += 8; }
                        if ((flags & 0x02) != 0) q += 4;
                        if ((flags & 0x08) != 0) { defaultDur = (int)ReadU32(q); q += 4; }
                        if ((flags & 0x10) != 0) { defaultSize = (int)ReadU32(q); q += 4; }
                        if ((flags & 0x20) != 0) { defaultFlags = (int)ReadU32(q); q += 4; }
                        break;
                    }
                    case "trun":
                    {
                        var version = _buf[p2];
                        var flags = ReadFlags(p2);
                        var count = (int)ReadU32(p2 + 4);
                        var q = p2 + 8;
                        if ((flags & 0x01) != 0) { dataOffset = (int)ReadU32(q); q += 4; }
                        if ((flags & 0x04) != 0) { defaultFlags = (int)ReadU32(q); q += 4; }

                        for (var i = 0; i < count; i++)
                        {
                            var dur = defaultDur;
                            var sz = defaultSize;
                            var fl = defaultFlags;
                            var cto = 0;
                            if ((flags & 0x100) != 0) { dur = (int)ReadU32(q); q += 4; }
                            if ((flags & 0x200) != 0) { sz = (int)ReadU32(q); q += 4; }
                            if ((flags & 0x400) != 0) { fl = (int)ReadU32(q); q += 4; }
                            if ((flags & 0x800) != 0)
                            {
                                // version 1 是有符号偏移，转成 int 后负值也成立
                                cto = version == 1 ? unchecked((int)ReadU32(q)) : (int)ReadU32(q);
                                q += 4;
                            }
                            samples.Add((sz, (fl & 0x00010000) == 0, dur, cto));
                        }
                        break;
                    }
                    case "tfdt":
                    {
                        var version = _buf[p2];
                        var t = version == 1 && p2 + 12 <= _buf.Length ? (long)ReadU64(p2 + 4) : (long)ReadU32(p2 + 4);
                        if (t > 0 && _dts == 0) _dts = t;
                        break;
                    }
                }
            }

            if (samples.Count == 0) continue;
            var dataStart = trafBase + (dataOffset ?? 0);
            var cursor = dataStart;
            foreach (var (sz, key, dur, cto) in samples)
            {
                items.Add((cursor, sz, key, dur, cto));
                cursor += sz;
            }
        }

        if (items.Count > 0) _pending = (moofStart, items);
    }

    private void ExtractSamples(int payload, int size)
    {
        if (_pending == null) return;
        var (_, items) = _pending.Value;
        _pending = null;

        foreach (var (off, sz, key, dur, cto) in items)
        {
            var index = off - _base;
            if (index < 0 || index + sz > _len) continue;
            if (sz <= 0) continue;

            var data = new byte[sz];
            Buffer.BlockCopy(_buf, (int)index, data, 0, sz);
            SampleCaptured?.Invoke(data, _dts, dur > 0 ? (int)Math.Min(dur, int.MaxValue) : 0, key, cto);
            var annexB = ToAnnexB(data, key);
            _queue.Add(new Packet(annexB, _dts, dur > 0 ? dur : 0, key, cto));
            _dts += dur > 0 ? dur : 0;
            if (_dts == 0) _dts = 1;
        }
    }

    /// <summary>把 fMP4 的长度前缀 NAL 改成 Annex B（起始码），关键帧前面补参数集。</summary>
    private byte[] ToAnnexB(byte[] sample, bool key)
    {
        using var ms = new MemoryStream(sample.Length + 256);
        if (key && !_paramsSent && ParameterSets.Length > 0)
        {
            // hvcC 里的参数集不一定和样本一致：小米 3K 的 hvcC 是 1920×1088 的子码流 SPS，
            // 样本里带的才是 2960×1666 的主码流 SPS。两份都喂，解码器会在每个关键帧判一次
            // “尺寸变了”，开着「坏帧不输出」时整路都会被丢掉，表现为一直正在连接。
            // 所以只在这一路的第一帧补一次（解码器还没拿到参数集的时候），之后一律以样本自带的为准：
            // 4K 机型的 hvcC 和样本尺寸差得更多，每个关键帧都重新前置会让底部留出绿边。
            var extra = MissingParameterSets(sample);
            if (Debug && _sampleLog < 3)
                Console.WriteLine($"[src] prepend params {extra.Length}B");
            ms.Write(extra, 0, extra.Length);
            _paramsSent = true;
        }
        else if (key)
        {
            _paramsSent = true;
        }

        var p = 0;
        var nalLog = 0;
        if (Debug && _sampleLog < 3)
            Console.WriteLine($"[src] sample#{_sampleLog} key={key} bytes={sample.Length} head={sample[0]:X2}{sample[1]:X2}{sample[2]:X2}{sample[3]:X2}{sample[4]:X2}{sample[5]:X2}");
        while (p + NalLengthSize <= sample.Length)
        {
            var len = 0;
            for (var i = 0; i < NalLengthSize; i++) len = (len << 8) | sample[p + i];
            p += NalLengthSize;
            if (len <= 0 || p + len > sample.Length) break;
            if (Debug && _sampleLog < 3 && nalLog < 4)
                Console.WriteLine($"[src] sample#{_sampleLog} key={key} len={sample.Length} nal={len}");
            nalLog++;
            ms.Write(StartCode, 0, StartCode.Length);
            ms.Write(sample, p, len);
            p += len;
        }
        _sampleLog++;

        return ms.ToArray();
    }

    private static readonly byte[] StartCode = { 0, 0, 0, 1 };

    /// <summary>样本里已经带了的参数集类型不再补，只返回 hvcC/avcC 里缺的那几个。</summary>
    private byte[] MissingParameterSets(byte[] sample)
    {
        var present = new HashSet<int>();
        var p = 0;
        while (p + NalLengthSize <= sample.Length)
        {
            var len = 0;
            for (var i = 0; i < NalLengthSize; i++) len = (len << 8) | sample[p + i];
            p += NalLengthSize;
            if (len <= 0 || p + len > sample.Length) break;
            present.Add(NalType(sample[p]));
            p += len;
        }

        using var ms = new MemoryStream(ParameterSets.Length);
        var search = 0;
        while (true)
        {
            var code = CameraVideoDecoder.FindStartCode(ParameterSets, search, out _, out var nalStart);
            if (code < 0) break;

            var next = CameraVideoDecoder.FindStartCode(ParameterSets, nalStart, out var nextCodeStart, out _);
            var end = next >= 0 ? nextCodeStart : ParameterSets.Length;
            while (end > nalStart && ParameterSets[end - 1] == 0) end--;

            if (end > nalStart && !present.Contains(NalType(ParameterSets[nalStart])))
            {
                ms.Write(StartCode, 0, StartCode.Length);
                ms.Write(ParameterSets, nalStart, end - nalStart);
            }

            if (next < 0) break;
            search = next;
        }

        return ms.ToArray();
    }

    private int NalType(byte b) => Codec == VideoCodec.Hevc ? (b >> 1) & 0x3F : b & 0x1F;

    /// <summary>从 hvcC 里取 NAL 长度字节数与 VPS/SPS/PPS，拼成可前置的 Annex B 段。</summary>
    private void ParseHvcC(byte[] hvcC)
    {
        try
        {
            if (hvcC.Length < 23) return;
            NalLengthSize = (hvcC[21] & 0x03) + 1;

            var p = 22;
            var arrays = hvcC[p++];
            var sets = new List<byte>();
            for (var i = 0; i < arrays; i++)
            {
                var nalType = hvcC[p++] & 0x3F;
                var count = (hvcC[p] << 8) | hvcC[p + 1]; p += 2;
                for (var j = 0; j < count; j++)
                {
                    var len = (hvcC[p] << 8) | hvcC[p + 1]; p += 2;
                    if (p + len > hvcC.Length) return;
                    if (nalType is 32 or 33 or 34)
                    {
                        sets.AddRange(StartCode);
                        for (var k = 0; k < len; k++) sets.Add(hvcC[p + k]);
                    }
                    p += len;
                }
            }
            ParameterSets = sets.ToArray();
            if (Debug)
                Console.WriteLine($"[src] params={Convert.ToHexString(ParameterSets)}");
        }
        catch
        {
            // 参数集不规范就当没有，关键帧前面不补
        }
    }

    /// <summary>从 avcC 里取 NAL 长度字节数与 SPS/PPS，拼成可前置的 Annex B 段。</summary>
    private void ParseAvcC(byte[] avcC)
    {
        try
        {
            if (avcC.Length < 7) return;
            NalLengthSize = (avcC[4] & 0x03) + 1;

            var p = 6;
            var sets = new List<byte>();

            // SPS
            var spsCount = avcC[5] & 0x1F;
            for (var i = 0; i < spsCount; i++)
            {
                if (p + 2 > avcC.Length) return;
                var len = (avcC[p] << 8) | avcC[p + 1]; p += 2;
                if (len <= 0 || p + len > avcC.Length) return;
                sets.AddRange(StartCode);
                for (var k = 0; k < len; k++) sets.Add(avcC[p + k]);
                p += len;
            }

            // PPS
            if (p >= avcC.Length) return;
            var ppsCount = avcC[p++];
            for (var i = 0; i < ppsCount; i++)
            {
                if (p + 2 > avcC.Length) return;
                var len = (avcC[p] << 8) | avcC[p + 1]; p += 2;
                if (len <= 0 || p + len > avcC.Length) return;
                sets.AddRange(StartCode);
                for (var k = 0; k < len; k++) sets.Add(avcC[p + k]);
                p += len;
            }

            ParameterSets = sets.ToArray();
        }
        catch
        {
            // 参数集不规范就当没有，关键帧前面不补
        }
    }

    // ── 工具 ────────────────────────────────────────────────

    private IEnumerable<(string type, int start, int size)> Children(int start, int end)
    {
        var p = start;
        while (p + 8 <= end)
        {
            var sz = (int)ReadU32(p);
            if (sz < 8 || p + sz > end) yield break;
            yield return (Ascii(p + 4, 4), p + 8, sz - 8);
            p += sz;
        }
    }

    private void DumpChildren(int start, int end)
    {
        foreach (var (type, ps, psize) in Children(start, end))
            if (Debug) Console.WriteLine($"[src]   child {type} {psize}B");
    }

    private uint ReadFlags(int p) => (uint)(_buf[p + 1] << 16 | _buf[p + 2] << 8 | _buf[p + 3]);

    private uint ReadU32(int p) =>
        (uint)(_buf[p] << 24 | _buf[p + 1] << 16 | _buf[p + 2] << 8 | _buf[p + 3]);

    private ulong ReadU64(int p) => ((ulong)ReadU32(p) << 32) | ReadU32(p + 4);

    private string Ascii(int p, int n) => System.Text.Encoding.ASCII.GetString(_buf, p, n);

    public void Dispose()
    {
        _stopped = true;
        try { _stream?.Dispose(); } catch { }
        try { _response?.Dispose(); } catch { }
        try { _http?.Dispose(); } catch { }
        _stream = null;
        _http = null;
    }
}
