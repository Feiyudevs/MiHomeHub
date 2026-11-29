// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using NAudio.Wave;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 把解好的 PCM 推给系统音频输出：
/// Windows 走 NAudio 的 WaveOut，macOS 走系统 AudioToolbox 的 AudioQueue，
/// 两边都不装任何东西。缓冲只留 2 秒并且满了就丢旧数据，声音永远贴着画面走。
/// </summary>
public sealed class CameraAudioPlayer : IDisposable
{
    private readonly BufferedWaveProvider? _buffer;
    private readonly WaveOutEvent? _output;
    private readonly MacAudioOutput? _mac;
    private bool _muted;

    public CameraAudioPlayer()
    {
        if (OperatingSystem.IsMacOS())
        {
            _mac = new MacAudioOutput();
            return;
        }

        _buffer = new BufferedWaveProvider(new WaveFormat(CameraAudioSource.SampleRate, 16, 1))
        {
            BufferDuration = TimeSpan.FromSeconds(2),
            DiscardOnBufferOverflow = true,
        };
        try
        {
            _output = new WaveOutEvent { DesiredLatency = 180, NumberOfBuffers = 3 };
            _output.Init(_buffer);
            _output.Play();
        }
        catch
        {
            // 没有可用的输出设备时先不出声，画面照常
            _output = null;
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
            if (_muted == value) return;
            _muted = value;

            if (_mac != null)
            {
                _mac.Muted = value;
                return;
            }

            if (_output == null) return;
            try
            {
                if (_muted) _output.Pause();
                else _output.Play();
            }
            catch
            {
                // 设备中途被拔掉，忽略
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

        if (_output == null || _buffer == null || pcm.Length == 0) return;

        // 堆得太多说明这条链慢了半拍，先清空把延迟压回去
        if (_buffer.BufferedDuration > TimeSpan.FromSeconds(1)) _buffer.ClearBuffer();
        _buffer.AddSamples(pcm, 0, pcm.Length);
    }

    public void Dispose()
    {
        _mac?.Dispose();
        try { _output?.Stop(); } catch { }
        try { _output?.Dispose(); } catch { }
    }
}
