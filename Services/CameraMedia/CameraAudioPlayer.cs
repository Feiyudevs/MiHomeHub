// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using NAudio.Wave;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 把解好的 PCM 推给系统音频输出：
/// Windows 走 NAudio 的 WaveOut，macOS 走系统 AudioToolbox 的 AudioQueue，
/// 两边都不装任何东西。
///
/// 缓冲自己管：声音按包陆续到，系统那边却是匀速要的，中间用一小段环形缓冲顶着。
/// 堆得太多就把最旧的一段丢掉（接缝处做 10ms 渐入，不会「咔」一声），
/// 一时没数据就补静音，绝不整段清空——那一下就是最典型的爆音。
/// </summary>
public sealed class CameraAudioPlayer : IDisposable
{
    private readonly object _gate = new();
    private readonly CameraWaveProvider? _buffer;
    private WaveOutEvent? _output;
    private readonly MacAudioOutput? _mac;
    private bool _muted;
    private bool _disposed;

    public CameraAudioPlayer()
    {
        if (OperatingSystem.IsMacOS())
        {
            _mac = new MacAudioOutput();
            return;
        }

        _buffer = new CameraWaveProvider(capacityMs: 700, maxBufferedMs: 220);
        _output = OpenOutput();
    }

    /// <summary>
    /// 建一个波形输出并开播。输出设备被拔掉 / 切换时系统会把播放停掉，
    /// 这时重建一个接着播，不然声音会一直断着，只能手动关了再开。
    /// </summary>
    private WaveOutEvent? OpenOutput()
    {
        try
        {
            // 延迟压低一点：监控声音和音箱在同一个房间时，延迟越大「回声感」越重
            var output = new WaveOutEvent { DesiredLatency = 100, NumberOfBuffers = 2 };
            output.PlaybackStopped += OnPlaybackStopped;
            output.Init(_buffer!);
            output.Play();
            return output;
        }
        catch
        {
            // 没有可用的输出设备时先不出声，画面照常
            return null;
        }
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        WaveOutEvent? dead;
        lock (_gate)
        {
            if (_disposed || _muted || !ReferenceEquals(sender, _output)) return;
            dead = _output;
            _output = null;
        }
        // 不能在这条播放线程上释放自己：交给后台收掉旧输出，再重建一个继续播
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try { dead?.Dispose(); } catch { /* 已停 */ }
            try { System.Threading.Tasks.Task.Delay(300).GetAwaiter().GetResult(); } catch { /* 忽略 */ }
            RecoverOutput();
        });
    }

    private void RecoverOutput()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (attempt > 0)
            {
                try { System.Threading.Tasks.Task.Delay(500 * attempt).GetAwaiter().GetResult(); } catch { /* 等不到也接着试 */ }
            }
            lock (_gate)
            {
                if (_disposed || _muted || _output != null) return;
                _output = OpenOutput();
                if (_output != null) return;
            }
        }
    }

    public bool Available => _mac != null ? _mac.Available : _output != null;

    /// <summary>macOS 上已经交给系统音频的字节数（自检用）。</summary>
    public int PlayedBytes => _mac?.PlayedBytes ?? 0;

    public bool Muted
    {
        get => _muted;
        set
        {
            if (_mac != null)
            {
                if (_muted == value) return;
                _muted = value;
                _mac.Muted = value;
                return;
            }

            lock (_gate)
            {
                if (_muted == value) return;
                _muted = value;
                if (_disposed) return;
                try
                {
                    if (_muted) _output?.Pause();
                    else if (_output != null) _output.Play();
                    else _output = OpenOutput();
                }
                catch
                {
                    // 设备中途被拔掉：旧输出已经不可用，下一次出声或恢复时重建
                    try { _output?.Dispose(); } catch { /* 已停 */ }
                    _output = null;
                }
            }
        }
    }

    public void Add(byte[] pcm)
    {
        if (_mac != null)
        {
            _mac.Add(pcm);
            return;
        }

        _buffer?.Add(pcm);
    }

    public void Dispose()
    {
        _mac?.Dispose();
        WaveOutEvent? output;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            output = _output;
            _output = null;
        }
        try { output?.Stop(); } catch { /* 已停 */ }
        try { output?.Dispose(); } catch { /* 已释放 */ }
    }
}

/// <summary>
/// 16k / 16bit / 单声道的小环形缓冲：永远按系统要的量返回（不够就补静音），
/// 堆积超过上限只丢最旧那段，并在接缝后做一个短渐入。
/// </summary>
internal sealed class CameraWaveProvider : IWaveProvider
{
    private readonly object _gate = new();
    private readonly byte[] _ring;
    private readonly int _maxBytes;
    private int _readPos;
    private int _writePos;
    private int _count;
    private int _fadeSamples;

    public WaveFormat WaveFormat { get; } = new(CameraAudioSource.SampleRate, 16, 1);

    public CameraWaveProvider(int capacityMs, int maxBufferedMs)
    {
        var bytesPerMs = CameraAudioSource.SampleRate * 2 / 1000;
        _ring = new byte[Math.Max(4096, bytesPerMs * capacityMs)];
        _maxBytes = bytesPerMs * maxBufferedMs;
    }

    public int BufferedBytes
    {
        get { lock (_gate) return _count; }
    }

    public void Add(byte[] pcm)
    {
        if (pcm.Length <= 0) return;
        lock (_gate)
        {
            // 堆积超过上限：丢掉最旧的一段，接缝处做一个 10ms 的渐入
            if (_count + pcm.Length > _maxBytes && _count > 0)
            {
                var drop = _count + pcm.Length - _maxBytes;
                if (drop > _count) drop = _count;
                drop -= drop % 2;
                if (drop > 0)
                {
                    _readPos = (_readPos + drop) % _ring.Length;
                    _count -= drop;
                    _fadeSamples = CameraAudioSource.SampleRate / 100;
                }
            }

            foreach (var b in pcm)
            {
                _ring[_writePos] = b;
                _writePos = (_writePos + 1) % _ring.Length;
            }
            _count += pcm.Length;
            if (_count > _ring.Length)
            {
                _count = _ring.Length;
                _readPos = _writePos;
            }
        }
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        lock (_gate)
        {
            var take = Math.Min(count, _count);
            take -= take % 2;
            for (var i = 0; i < take; i++)
            {
                buffer[offset + i] = _ring[_readPos];
                _readPos = (_readPos + 1) % _ring.Length;
            }
            _count -= take;

            if (_fadeSamples > 0 && take >= 2)
            {
                var done = Math.Min(_fadeSamples, take / 2);
                for (var i = 0; i < done; i++)
                {
                    var o = offset + i * 2;
                    var v = (short)(buffer[o] | (buffer[o + 1] << 8));
                    var g = (i + 1) / (double)_fadeSamples;
                    var s = (int)Math.Round(v * g);
                    buffer[o] = (byte)(s & 0xFF);
                    buffer[o + 1] = (byte)((s >> 8) & 0xFF);
                }
                _fadeSamples = Math.Max(0, _fadeSamples - done);
            }

            for (var i = take; i < count; i++) buffer[offset + i] = 0;
            return count;
        }
    }
}
