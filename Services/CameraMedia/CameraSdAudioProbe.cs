// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// SD 回看声音只读自检：按最新一段录像开一路带音频的回看流，
/// 同时接画面和 RTSP 音轨，数 6 秒内收到的 PCM 字节，确认「带音频」不会把画面拖死。
/// 用法：MiHomeHub.exe --camera-sd-audio-probe [did] [model]
/// </summary>
internal static class CameraSdAudioProbe
{
    public static async Task RunAsync(string? did, string? model, string? localIp)
    {
        if (string.IsNullOrWhiteSpace(did) || string.IsNullOrWhiteSpace(model))
        {
            Console.WriteLine("用法：MiHomeHub.exe --camera-sd-audio-probe <did> <model> [localIp]");
            return;
        }

        var device = new MijiaDevice { Did = did, Model = model, LocalIp = localIp ?? "" };
        var ensure = await CameraGo2Rtc.EnsureAsync(device, CancellationToken.None).ConfigureAwait(false);
        if (!ensure.ok)
        {
            Console.WriteLine("画面源没起来：" + ensure.error);
            return;
        }

        using var sd = new CameraSdClient();
        var day = await sd.GetDayAsync(ensure.baseUrl, CameraGo2Rtc.StreamName(did, false), DateTime.Today)
            .ConfigureAwait(false);
        Console.WriteLine($"files={day.Files.Count}");
        if (day.Files.Count == 0) return;

        var file = day.Files[^1];
        Console.WriteLine($"pick {file.LocalStart:yyyy-MM-dd HH:mm:ss} duration={file.Duration}s");

        var cts = new CancellationTokenSource();
        var start = await CameraGo2Rtc.StartPlaybackAsync(
            device, file.Start, 1, 0, cts.Token, withAudio: true).ConfigureAwait(false);
        Console.WriteLine($"playback ok={start.ok} name={start.streamName} err={start.error}");
        if (!start.ok) return;

        var url = $"{start.baseUrl}/api/stream.mp4?src={Uri.EscapeDataString(start.streamName)}";
        using var decoder = new CameraVideoDecoder(url, device.LocalIp, device.IsBatteryCamera);
        if (!decoder.Open(out var error))
        {
            Console.WriteLine("decoder open failed: " + error);
            return;
        }
        Console.WriteLine($"decoder open {decoder.Width}x{decoder.Height} codec={decoder.Codec}");

        var bgra = Array.Empty<byte>();
        for (var i = 0; i < 10; i++)
        {
            if (!decoder.TryReadFrame(ref bgra, cts.Token)) break;
        }
        Console.WriteLine("video frames ok");

        long pcmBytes = 0;
        using var audio = new CameraAudioSource();
        audio.Pcm += pcm =>
        {
            Interlocked.Add(ref pcmBytes, pcm.Length);
        };
        var rtsp = CameraGo2Rtc.RtspUrl;
        if (!audio.Start(rtsp, start.streamName, out var audioError))
        {
            Console.WriteLine("audio start failed: " + audioError);
            return;
        }
        Console.WriteLine("audio started, listening 6s...");
        await Task.Delay(6000).ConfigureAwait(false);
        Console.WriteLine($"pcm={pcmBytes}B ≈ {pcmBytes / 2.0 / CameraAudioSource.SampleRate:F2}s");
    }
}
