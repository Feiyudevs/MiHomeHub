// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Services.CameraMedia;
using NAudio.Wave;

namespace MiHomeHub.Services;

/// <summary>
/// 监控告警提示音：进程内合成一小段「叮咚」双音，不依赖任何外部音频文件。
/// Windows 走 NAudio 的 WaveOut，macOS 走系统 AudioToolbox 的 AudioQueue。
/// 连点试听时先停掉上一声，避免叠音；没有可用音频设备就静默跳过，不影响告警弹出。
/// </summary>
public static class AlertSound
{
    private const int SampleRate = CameraAudioSource.SampleRate;

    /// <summary>提示音播完后的收尾延迟（毫秒）：等系统把最后一点缓冲放完再释放。</summary>
    private const int MacTailMs = 1400;

    private static readonly object Gate = new();

    private static WaveOutEvent? _winOut;
    private static RawSourceWaveStream? _winStream;
    private static MacAudioOutput? _macOut;
    private static CancellationTokenSource? _macCts;

    private static readonly Lazy<byte[]> Chime = new(BuildChime);

    /// <summary>播一声告警提示音；任意线程可调，立即返回。</summary>
    public static void Play()
    {
        try
        {
            if (OperatingSystem.IsMacOS()) PlayMac();
            else if (OperatingSystem.IsWindows()) PlayWindows();
        }
        catch
        {
            /* 没有可用音频设备等：提示音失败不影响告警照常弹出 */
        }
    }

    private static void PlayWindows()
    {
        lock (Gate)
        {
            StopWindowsLocked();
            var stream = new RawSourceWaveStream(new MemoryStream(Chime.Value, writable: false),
                new WaveFormat(SampleRate, 16, 1));
            var output = new WaveOutEvent { DesiredLatency = 100, NumberOfBuffers = 2 };
            _winStream = stream;
            _winOut = output;
            output.PlaybackStopped += (_, _) =>
            {
                lock (Gate)
                {
                    if (!ReferenceEquals(_winOut, output)) return;
                    StopWindowsLocked();
                }
            };
            output.Init(stream);
            output.Play();
        }
    }

    private static void StopWindowsLocked()
    {
        var output = _winOut;
        var stream = _winStream;
        _winOut = null;
        _winStream = null;
        try { output?.Stop(); } catch { /* 已经停了或设备被拔掉 */ }
        try { output?.Dispose(); } catch { /* 释放失败不影响下一声 */ }
        try { stream?.Dispose(); } catch { /* 内存流释放失败可忽略 */ }
    }

    private static void PlayMac()
    {
        MacAudioOutput? previous;
        CancellationTokenSource? previousCts;
        lock (Gate)
        {
            previous = _macOut;
            previousCts = _macCts;
            _macOut = null;
            _macCts = null;
        }
        previousCts?.Cancel();
        try { previous?.Dispose(); } catch { /* 上一声释放失败不影响这一声 */ }

        var output = new MacAudioOutput();
        if (!output.Available)
        {
            output.Dispose();
            return;
        }
        output.Add(Chime.Value);

        var cts = new CancellationTokenSource();
        lock (Gate)
        {
            _macOut = output;
            _macCts = cts;
        }
        _ = Task.Delay(MacTailMs, cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            lock (Gate)
            {
                if (!ReferenceEquals(_macOut, output)) return;
                _macOut = null;
                _macCts = null;
            }
            try { output.Dispose(); } catch { /* 播完收尾，释放失败可忽略 */ }
        }, TaskScheduler.Default);
    }

    /// <summary>
    /// 合成一段 16k / 16bit / 单声道小端 PCM：像玻璃风铃一样的三连音上行琶音
    /// （E5 → B5 → E6），每个音带一点泛音、指数衰减，整体轻轻起、自然收尾。
    /// </summary>
    private static byte[] BuildChime()
    {
        // 起始时间（秒）、基频（Hz）、音量
        var notes = new (double Start, double Freq, double Gain)[]
        {
            (0.00, 659.25, 0.85),   // E5
            (0.115, 987.77, 0.95),  // B5
            (0.23, 1318.51, 1.0),   // E6
        };

        const double duration = 0.85;
        const double volume = 0.22;
        const double attack = 0.006;
        const double tau = 0.16;   // 基音衰减时间常数
        const double twoPi = 2 * Math.PI;

        var totalSamples = (int)(duration * SampleRate);
        var pcm = new byte[totalSamples * 2];
        var tailSamples = Math.Max(1, (int)(0.03 * SampleRate));

        for (var i = 0; i < totalSamples; i++)
        {
            var now = (double)i / SampleRate;
            double value = 0;
            foreach (var (start, freq, gain) in notes)
            {
                var t = now - start;
                if (t < 0) continue;
                var attackEnv = Math.Min(1.0, t / attack);
                var body = Math.Exp(-t / tau);
                // 基音 + 二倍 / 三倍泛音，带点钟琴的亮感，又不刺耳
                var partials = Math.Sin(twoPi * freq * t)
                    + 0.28 * Math.Sin(twoPi * freq * 2.0 * t) * Math.Exp(-t / (tau * 0.55))
                    + 0.10 * Math.Sin(twoPi * freq * 3.0 * t) * Math.Exp(-t / (tau * 0.35));
                value += gain * attackEnv * body * partials;
            }
            // 末尾轻轻收一下，避免截断「咔」声
            var tailFade = Math.Min(1.0, Math.Max(0, totalSamples - 1 - i) / (double)tailSamples);
            var sample = value * volume * tailFade * short.MaxValue;
            var s = (short)Math.Clamp(Math.Round(sample), short.MinValue, short.MaxValue);
            pcm[i * 2] = (byte)(s & 0xFF);
            pcm[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
        }
        return pcm;
    }
}