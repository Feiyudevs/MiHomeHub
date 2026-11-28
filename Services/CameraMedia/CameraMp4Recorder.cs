// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 实时画面录像：把流里已经拆好的采样原样封装成 MP4。
/// 采样本来就是长度前缀格式，参数集放进 avcC / hvcC，画面直接写 mdat——
/// 不重编码，画质与摄像机原流一致，录制时几乎不占 CPU。
/// 从关键帧开始写，结尾补 moov，成片用系统播放器 / 剪辑软件可直接打开。
/// </summary>
public sealed class CameraMp4Recorder : IDisposable
{
    private readonly object _lock = new();
    private readonly List<int> _sizes = new();
    private readonly List<long> _dts = new();
    private readonly List<int> _durations = new();
    private readonly List<int> _ctos = new();
    private readonly List<bool> _keys = new();

    private FileStream? _fs;
    private long _mdatStart;
    private long _dataStart;
    private long _baseDts = -1;
    private long _nextDts;
    private int _lastDuration;
    private bool _failed;
    private bool _disposed;

    private byte[] _extradata = Array.Empty<byte>();
    private int _width;
    private int _height;
    private int _timescale = 90000;
    private bool _hevc;

    public string FilePath { get; private set; } = "";
    public string LastError { get; private set; } = "";

    /// <summary>第一个采样真正落盘的时间（UTC）；还在等关键帧时为空。</summary>
    public DateTime? StartedAtUtc { get; private set; }

    public bool HasData
    {
        get { lock (_lock) return _sizes.Count > 0; }
    }

    public bool Start(string filePath, Fmp4LiveSource.VideoCodec codec, byte[]? extradata,
        int width, int height, int timescale, out string error)
    {
        error = "";
        if (extradata == null || extradata.Length < 7)
        {
            error = "这一路没有编码参数，暂时录不了";
            return false;
        }
        if (width <= 0 || height <= 0)
        {
            error = "画面尺寸还没就绪";
            return false;
        }

        try
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            _fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.Read,
                1 << 20, FileOptions.SequentialScan);
            _hevc = codec == Fmp4LiveSource.VideoCodec.Hevc;
            _extradata = extradata;
            _width = width;
            _height = height;
            _timescale = timescale > 0 ? timescale : 90000;
            FilePath = filePath;

            WriteFtyp(_fs);
            _mdatStart = _fs.Position;
            // mdat 用 64 位长度（size=1 + largesize），长录像超过 4GB 也不会写坏
            WriteU32(_fs, 1);
            WriteAscii(_fs, "mdat");
            WriteU64(_fs, 0);
            _dataStart = _fs.Position;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            try { _fs?.Dispose(); } catch { }
            _fs = null;
            return false;
        }
    }

    /// <summary>解码线程按流顺序喂采样；不是关键帧之前的一律丢掉，成片从关键帧开始。</summary>
    public void AddSample(byte[] data, long dts, int duration, bool key, int cto)
    {
        if (data.Length == 0) return;
        lock (_lock)
        {
            if (_disposed || _failed || _fs == null) return;

            if (_baseDts < 0)
            {
                if (!key) return;
                _baseDts = dts;
                _nextDts = 0;
            }

            var nd = dts - _baseDts;
            if (nd < _nextDts) nd = _nextDts;
            var dur = duration > 0 ? duration : _lastDuration > 0 ? _lastDuration : Math.Max(1, _timescale / 15);

            try
            {
                _fs.Write(data, 0, data.Length);
            }
            catch (Exception ex)
            {
                _failed = true;
                LastError = "写文件失败：" + ex.GetBaseException().Message;
                return;
            }

            _sizes.Add(data.Length);
            _dts.Add(nd);
            _durations.Add(dur);
            _ctos.Add(cto);
            _keys.Add(key);
            StartedAtUtc ??= DateTime.UtcNow;
            _nextDts = nd + dur;
            _lastDuration = dur;
        }
    }

    /// <summary>收尾：补 moov、回填 mdat 长度。返回成片路径；没录到东西返回空。</summary>
    public string Finish()
    {
        lock (_lock)
        {
            if (_disposed) return "";
            _disposed = true;
            if (_fs == null) return "";

            var fs = _fs;
            _fs = null;
            if (_failed || _sizes.Count == 0)
            {
                CloseAndDelete(fs);
                return "";
            }

            try
            {
                // mdat 的结束位置要在写 moov 之前记下，否则长度会把 moov 也包进去
                var mdatEnd = fs.Position;
                var moov = BuildMoov();
                fs.Write(moov, 0, moov.Length);
                fs.Flush();

                var end = fs.Position;
                fs.Position = _mdatStart + 8;
                WriteU64(fs, (ulong)(mdatEnd - _mdatStart));
                fs.Position = end;
                fs.Flush();
                fs.Dispose();
                return FilePath;
            }
            catch (Exception ex)
            {
                LastError = "收尾失败：" + ex.GetBaseException().Message;
                CloseAndDelete(fs);
                return "";
            }
        }
    }

    public void Dispose()
    {
        try { Finish(); } catch { }
    }

    private void CloseAndDelete(FileStream fs)
    {
        try { fs.Dispose(); } catch { }
        try { File.Delete(FilePath); } catch { }
    }

    // ── moov ────────────────────────────────────────────────

    private byte[] BuildMoov()
    {
        var mediaDuration = _dts[^1] + _durations[^1];
        var ms = (long)Math.Round(mediaDuration * 1000.0 / _timescale);
        if (ms < 1) ms = 1;
        if (ms > uint.MaxValue) ms = uint.MaxValue;
        var media = (uint)Math.Min(mediaDuration, uint.MaxValue);

        var mvhd = Box("mvhd", Cat(
            B32(0), B32(0), B32(0), B32(1000), B32((uint)ms),
            B32(0x00010000), B16(0x0100), B16(0), B64(0),
            Matrix(), Zeros(24), B32(2)));

        var tkhd = Box("tkhd", Cat(
            B32(3), B32(0), B32(0), B32(1), B32(0), B32((uint)ms), B64(0),
            B16(0), B16(0), B16(0), B16(0),
            Matrix(),
            B32((uint)_width << 16), B32((uint)_height << 16)));

        var mdhd = Box("mdhd", Cat(
            B32(0), B32(0), B32(0), B32((uint)_timescale), B32(media), B16(0x55C4), B16(0)));

        var hdlr = Box("hdlr", Cat(
            B32(0), B32(0), Ascii("vide"), Zeros(12), Ascii("VideoHandler"), B8(0)));

        var vmhd = Box("vmhd", Cat(B32(1), B16(0), B16(0), B16(0), B16(0)));

        var dref = Box("dref", Cat(B32(0), B32(1), Box("url ", B32(1))));
        var dinf = Box("dinf", dref);

        var entry = Box(_hevc ? "hvc1" : "avc1",
            Cat(VisualEntry(), Box(_hevc ? "hvcC" : "avcC", _extradata)));
        var stsd = Box("stsd", Cat(B32(0), B32(1), entry));
        var stbl = Box("stbl", Cat(stsd, BuildStts(), BuildCtts(), BuildStsc(), BuildStsz(), BuildStco(), BuildStss()));
        var minf = Box("minf", Cat(vmhd, dinf, stbl));
        var mdia = Box("mdia", Cat(mdhd, hdlr, minf));
        var trak = Box("trak", Cat(tkhd, mdia));

        return Box("moov", Cat(mvhd, trak));
    }

    /// <summary>视觉采样条目的固定 78 字节字段，后面直接接 avcC / hvcC。</summary>
    private byte[] VisualEntry()
    {
        return Cat(
            Zeros(6), B16(1), B16(0), B16(0), Zeros(12),
            B16(_width), B16(_height),
            B32(0x00480000), B32(0x00480000), B32(0),
            B16(1), Zeros(32), B16(0x0018), B16(0xFFFF));
    }

    private byte[] BuildStts()
    {
        var entries = new List<(int count, int delta)>();
        for (var i = 0; i < _sizes.Count; i++)
        {
            var delta = i + 1 < _sizes.Count
                ? (int)(_dts[i + 1] - _dts[i])
                : _durations[i];
            if (delta <= 0) delta = 1;
            if (entries.Count > 0 && entries[^1].delta == delta)
                entries[^1] = (entries[^1].count + 1, delta);
            else
                entries.Add((1, delta));
        }

        var b = new Buf();
        b.U32(0);
        b.U32((uint)entries.Count);
        foreach (var (count, delta) in entries)
        {
            b.U32((uint)count);
            b.U32((uint)delta);
        }
        return Box("stts", b.ToArray());
    }

    private byte[] BuildStsc()
        => Box("stsc", Cat(B32(0), B32(1), B32(1), B32((uint)_sizes.Count), B32(1)));

    /// <summary>
    /// 有 B 帧的流要把显示时间和解码时间的差值写进 ctts，否则成片帧序会乱；
    /// 摄像机常见的无 B 帧流偏移全为 0，这个 box 直接省略。
    /// </summary>
    private byte[] BuildCtts()
    {
        var any = false;
        var negative = false;
        foreach (var c in _ctos)
        {
            if (c != 0) any = true;
            if (c < 0) negative = true;
        }
        if (!any) return Array.Empty<byte>();

        var entries = new List<(int count, int offset)>();
        foreach (var c in _ctos)
        {
            if (entries.Count > 0 && entries[^1].offset == c)
                entries[^1] = (entries[^1].count + 1, c);
            else
                entries.Add((1, c));
        }

        var b = new Buf();
        // 有负偏移就得用 version 1（有符号）；否则 version 0（无符号）兼容性更好
        b.U8(negative ? (byte)1 : (byte)0);
        b.U8(0);
        b.U8(0);
        b.U8(0);
        b.U32((uint)entries.Count);
        foreach (var (count, offset) in entries)
        {
            b.U32((uint)count);
            b.U32(negative ? (uint)offset : (uint)Math.Max(0, offset));
        }
        return Box("ctts", b.ToArray());
    }

    private byte[] BuildStsz()
    {
        var b = new Buf();
        b.U32(0);
        b.U32(0);
        b.U32((uint)_sizes.Count);
        foreach (var s in _sizes) b.U32((uint)s);
        return Box("stsz", b.ToArray());
    }

    private byte[] BuildStco()
        => Box("stco", Cat(B32(0), B32(1), B32((uint)_dataStart)));

    private byte[] BuildStss()
    {
        var keys = new List<int>();
        for (var i = 0; i < _keys.Count; i++)
            if (_keys[i]) keys.Add(i + 1);

        var b = new Buf();
        b.U32(0);
        b.U32((uint)keys.Count);
        foreach (var k in keys) b.U32((uint)k);
        return Box("stss", b.ToArray());
    }

    private static byte[] Matrix()
        => Cat(B32(0x00010000), B32(0), B32(0), B32(0), B32(0x00010000), B32(0), B32(0), B32(0), B32(0x40000000));

    // ── 字节工具 ─────────────────────────────────────────────

    private static void WriteFtyp(Stream s)
    {
        var box = Box("ftyp", Cat(Ascii("isom"), B32(512),
            Ascii("isom"), Ascii("iso2"), Ascii("iso6"), Ascii("mp41")));
        s.Write(box, 0, box.Length);
    }

    private static byte[] Box(string type, byte[] body)
    {
        var b = new Buf();
        b.U32((uint)(8 + body.Length));
        b.Ascii(type);
        b.Bytes(body);
        return b.ToArray();
    }

    private static byte[] Cat(params byte[][] parts)
    {
        var total = 0;
        foreach (var p in parts) total += p.Length;
        var buf = new byte[total];
        var offset = 0;
        foreach (var p in parts)
        {
            Buffer.BlockCopy(p, 0, buf, offset, p.Length);
            offset += p.Length;
        }
        return buf;
    }

    private static byte[] Zeros(int n) => new byte[n];

    private static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);

    private static byte[] B8(byte v) => new[] { v };

    private static byte[] B16(int v) => new[] { (byte)(v >> 8), (byte)v };

    private static byte[] B32(uint v) => new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v };

    private static byte[] B64(ulong v) => new[]
    {
        (byte)(v >> 56), (byte)(v >> 48), (byte)(v >> 40), (byte)(v >> 32),
        (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v,
    };

    private static void WriteU32(Stream s, uint v)
    {
        var b = B32(v);
        s.Write(b, 0, b.Length);
    }

    private static void WriteU64(Stream s, ulong v)
    {
        var b = B64(v);
        s.Write(b, 0, b.Length);
    }

    private static void WriteAscii(Stream s, string text)
    {
        var b = Ascii(text);
        s.Write(b, 0, b.Length);
    }

    private sealed class Buf
    {
        private readonly MemoryStream _ms = new();

        public void U8(byte v) => _ms.WriteByte(v);

        public void U32(uint v)
        {
            _ms.WriteByte((byte)(v >> 24));
            _ms.WriteByte((byte)(v >> 16));
            _ms.WriteByte((byte)(v >> 8));
            _ms.WriteByte((byte)v);
        }

        public void Ascii(string s) => _ms.Write(Encoding.ASCII.GetBytes(s), 0, s.Length);

        public void Bytes(byte[] b) => _ms.Write(b, 0, b.Length);

        public byte[] ToArray() => _ms.ToArray();
    }
}
