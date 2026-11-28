// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 录像的音频边车：把声音链路里已经解好的 16k 单声道 PCM 直接写成 WAV。
/// 与 MP4 同名同目录，收尾时回填两个长度字段；没收到任何 PCM 就把空文件删掉。
/// </summary>
public sealed class CameraWavRecorder : IDisposable
{
    private readonly object _lock = new();
    private readonly int _sampleRate;
    private FileStream? _fs;
    private long _dataBytes;
    private bool _failed;
    private bool _disposed;

    public CameraWavRecorder(string filePath, int sampleRate = CameraAudioSource.SampleRate)
    {
        FilePath = filePath;
        _sampleRate = sampleRate > 0 ? sampleRate : CameraAudioSource.SampleRate;
    }

    public string FilePath { get; }
    public string LastError { get; private set; } = "";

    public bool IsOpen
    {
        get { lock (_lock) return _fs != null; }
    }

    public bool HasData
    {
        get { lock (_lock) return _dataBytes > 0; }
    }

    /// <summary>第一次真正有画面写进 MP4 时调用；重复调用只开一次文件。</summary>
    public bool EnsureStarted()
    {
        lock (_lock)
        {
            if (_disposed || _failed) return false;
            if (_fs != null) return true;

            try
            {
                var dir = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                _fs = new FileStream(FilePath, FileMode.Create, FileAccess.Write, FileShare.Read,
                    1 << 16, FileOptions.SequentialScan);
                WriteHeader(_fs, _sampleRate);
                return true;
            }
            catch (Exception ex)
            {
                _failed = true;
                LastError = "建音频文件失败：" + ex.GetBaseException().Message;
                try { _fs?.Dispose(); } catch { }
                _fs = null;
                return false;
            }
        }
    }

    /// <summary>音频线程按收到的顺序喂 PCM；文件还没开时直接丢，避免录进点击前的声音。</summary>
    public void AddPcm(byte[] pcm)
    {
        if (pcm.Length < 2) return;
        lock (_lock)
        {
            if (_disposed || _failed || _fs == null) return;

            // 16bit 单声道：奇数长度说明末尾缺了半个采样，丢掉那一个字节
            var count = pcm.Length & ~1;
            try
            {
                _fs.Write(pcm, 0, count);
                _dataBytes += count;
            }
            catch (Exception ex)
            {
                _failed = true;
                LastError = "写音频失败：" + ex.GetBaseException().Message;
            }
        }
    }

    /// <summary>收尾：回填 RIFF / data 长度。返回 WAV 路径；没录到声音返回空。</summary>
    public string Finish()
    {
        lock (_lock)
        {
            if (_disposed) return "";
            _disposed = true;
            if (_fs == null) { Cleanup(); return ""; }

            var fs = _fs;
            _fs = null;
            if (_failed || _dataBytes <= 0)
            {
                try { fs.Dispose(); } catch { }
                Cleanup();
                return "";
            }

            try
            {
                var end = fs.Position;
                fs.Position = 4;
                WriteU32(fs, (uint)(36 + _dataBytes));
                fs.Position = 40;
                WriteU32(fs, (uint)_dataBytes);
                fs.Position = end;
                fs.Flush();
                fs.Dispose();
                return FilePath;
            }
            catch (Exception ex)
            {
                LastError = "音频收尾失败：" + ex.GetBaseException().Message;
                try { fs.Dispose(); } catch { }
                Cleanup();
                return "";
            }
        }
    }

    public void Dispose()
    {
        try { Finish(); } catch { }
    }

    private void Cleanup()
    {
        try { File.Delete(FilePath); } catch { }
    }

    /// <summary>44 字节标准 PCM WAV 头，两个长度字段先写 0，收尾时回填。</summary>
    private static void WriteHeader(Stream s, int sampleRate)
    {
        var channels = 1;
        var bits = 16;
        var byteRate = sampleRate * channels * bits / 8;
        var blockAlign = channels * bits / 8;

        WriteAscii(s, "RIFF");
        WriteU32(s, 36);
        WriteAscii(s, "WAVE");
        WriteAscii(s, "fmt ");
        WriteU32(s, 16);
        WriteU16(s, 1);              // PCM
        WriteU16(s, channels);
        WriteU32(s, (uint)sampleRate);
        WriteU32(s, (uint)byteRate);
        WriteU16(s, blockAlign);
        WriteU16(s, bits);
        WriteAscii(s, "data");
        WriteU32(s, 0);
    }

    private static void WriteAscii(Stream s, string text)
    {
        var bytes = System.Text.Encoding.ASCII.GetBytes(text);
        s.Write(bytes, 0, bytes.Length);
    }

    private static void WriteU16(Stream s, int v)
    {
        s.WriteByte((byte)v);
        s.WriteByte((byte)(v >> 8));
    }

    private static void WriteU32(Stream s, uint v)
    {
        s.WriteByte((byte)v);
        s.WriteByte((byte)(v >> 8));
        s.WriteByte((byte)(v >> 16));
        s.WriteByte((byte)(v >> 24));
    }
}
