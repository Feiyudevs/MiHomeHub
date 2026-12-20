// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Threading.Tasks;
using NAudio.Wave;

namespace MiHomeHub.Services.Speech;

/// <summary>
/// 语音输入的开始 / 结束提示音：极轻的短「滴」一声，用正弦波现场合成，
/// 不依赖任何外置音频文件。设备不可用或非 Windows 时静默跳过，不能影响录音本身。
/// </summary>
public static class VoiceBeep
{
    private const int SampleRate = 44100;

    /// <summary>开始收音：略高的一小声。</summary>
    public static void PlayStart() => Play(1175, 55, 0.055);

    /// <summary>结束收音：略低的一声，和开始音分得开。</summary>
    public static void PlayStop() => Play(880, 55, 0.05);

    private static void Play(double frequency, int milliseconds, double volume)
    {
        if (!OperatingSystem.IsWindows()) return;

        // 放到后台线程：首次打开音频设备可能有十几毫秒延迟，不能卡住界面交互
        _ = Task.Run(() =>
        {
            MemoryStream? stream = null;
            RawSourceWaveStream? raw = null;
            WaveOutEvent? output = null;
            try
            {
                var samples = SampleRate * milliseconds / 1000;
                var data = new byte[samples * 2];
                var attack = Math.Max(1, SampleRate * 4 / 1000);   // 4ms 淡入，避免爆音
                var release = Math.Max(1, SampleRate * 20 / 1000); // 20ms 淡出

                for (var i = 0; i < samples; i++)
                {
                    var envelope = 1.0;
                    if (i < attack) envelope = (double)i / attack;
                    var fromEnd = samples - i;
                    if (fromEnd < release) envelope = Math.Min(envelope, (double)fromEnd / release);

                    var sample = Math.Sin(2 * Math.PI * frequency * i / SampleRate) * volume * envelope;
                    var value = (short)Math.Clamp(sample * short.MaxValue, short.MinValue, short.MaxValue);
                    data[i * 2] = (byte)(value & 0xFF);
                    data[i * 2 + 1] = (byte)((value >> 8) & 0xFF);
                }

                stream = new MemoryStream(data);
                raw = new RawSourceWaveStream(stream, new WaveFormat(SampleRate, 16, 1));
                output = new WaveOutEvent { DesiredLatency = 60, NumberOfBuffers = 2 };
                var outRef = output;
                var rawRef = raw;
                var streamRef = stream;
                output.PlaybackStopped += (_, _) =>
                {
                    try { outRef.Dispose(); } catch { /* 已经释放 */ }
                    try { rawRef.Dispose(); } catch { /* 已经释放 */ }
                    try { streamRef.Dispose(); } catch { /* 已经释放 */ }
                };
                output.Init(raw);
                output.Play();
            }
            catch
            {
                // 没有可用音频设备 / 被独占：跳过提示音，语音输入照常进行
                try { output?.Dispose(); } catch { /* 忽略 */ }
                try { raw?.Dispose(); } catch { /* 忽略 */ }
                try { stream?.Dispose(); } catch { /* 忽略 */ }
            }
        });
    }
}