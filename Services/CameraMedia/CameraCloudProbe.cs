// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 云回看下载 / 拼接 / 解码只读自检：
/// 取一天里的一条事件，落一份拼接后的 MP4，再用内置解码器数帧并打印元数据。
/// 用法：MiHomeHub.exe --camera-cloud-probe [did] [model] [yyyyMMdd] [index]
/// </summary>
internal static class CameraCloudProbe
{
    public static async Task RunAsync(string? did, string? model, string? dayText, int index)
    {
        var day = DateTime.TryParse(dayText, out var parsed) ? parsed.Date : DateTime.Today;
        if (string.IsNullOrWhiteSpace(did) || string.IsNullOrWhiteSpace(model))
        {
            Console.WriteLine("用法：MiHomeHub.exe --camera-cloud-probe <did> <model> [yyyyMMdd] [index]");
            return;
        }

        var device = new MijiaDevice
        {
            Did = did,
            Model = model,
        };

        using var client = new CameraCloudClient();
        if (!client.HasLogin)
        {
            Console.WriteLine("没有米家登录态");
            return;
        }

        var events = await client.GetEventsAsync(device, day).ConfigureAwait(false);
        Console.WriteLine($"events={events.Count} day={day:yyyy-MM-dd}");
        for (var i = 0; i < events.Count; i++)
        {
            var e = events[i];
            Console.WriteLine($"  [{i}] {e.LocalTime:HH:mm:ss} {e.DurationSeconds:F1}s {e.EventType} file={e.FileId} sto={e.ImgStoreId} iv={e.SegmentIv}");
        }
        if (events.Count == 0) return;

        var pick = events[Math.Clamp(index, 0, events.Count - 1)];
        Console.WriteLine($"pick {pick.LocalTime:HH:mm:ss} {pick.DurationSeconds:F1}s {pick.EventType}");
        var thumb = await client.GetThumbnailAsync(device, pick).ConfigureAwait(false);
        Console.WriteLine(thumb == null
            ? "thumb null"
            : $"thumb {thumb.Length}B jpeg={thumb.Length >= 2 && thumb[0] == 0xFF && thumb[1] == 0xD8}");
        var clip = await client.DownloadClipAsync(device, pick).ConfigureAwait(false);
        Console.WriteLine($"clip segments={clip.Segments.Count} frames={clip.FrameCount} duration={clip.Duration:F3}s fps={clip.Fps:F2}");
        Console.WriteLine("segment frames: " + string.Join(",", clip.SegmentFrames));

        var path = Path.Combine(Path.GetTempPath(), "mihome-cloud-probe.mp4");
        clip.SaveTo(path);
        Console.WriteLine($"saved {path} {new FileInfo(path).Length}B");

        // 按播放器的分组方式解一遍：参数集一变就换一路解码器，看每组分别是什么尺寸、有没有坏帧
        var totalDecoded = 0;
        var totalDamage = 0;
        var sw = Stopwatch.StartNew();
        foreach (var (segStart, segCount) in clip.PlaybackGroups(0))
        {
            var relay = new CloudClipRelay();
            relay.Start(clip.BuildGroupFile(segStart, segCount));
            Console.WriteLine($"relay {relay.Url} group={segStart}+{segCount}");
            using var decoder = new CameraVideoDecoder(relay.Url);
            if (!decoder.Open(out var error))
            {
                Console.WriteLine($"group {segStart}+{segCount} open failed: {error}");
                relay.Dispose();
                continue;
            }

            Console.WriteLine($"group {segStart}+{segCount} open {decoder.Width}x{decoder.Height} codec={decoder.Codec}");
            var bgra = Array.Empty<byte>();
            var frames = 0;
            var groupSw = Stopwatch.StartNew();
            while (frames < 5000 && groupSw.Elapsed < TimeSpan.FromSeconds(15))
            {
                if (!decoder.TryReadFrame(ref bgra, CancellationToken.None)) break;
                frames++;
                if (frames == 1)
                    Console.WriteLine($"  first frame {decoder.Width}x{decoder.Height} after {groupSw.ElapsedMilliseconds}ms");
            }
            Console.WriteLine($"  decoded={frames} skipped={decoder.DamagedFrames}");
            totalDecoded += frames;
            totalDamage += decoder.DamagedFrames;
            decoder.Dispose();
            relay.Dispose();
        }
        Console.WriteLine($"decoded frames={totalDecoded} skipped={totalDamage} elapsed={sw.ElapsedMilliseconds}ms");

        // 声音自检：分片里的 AAC 音轨能不能被系统解码成 16k 单声道 PCM
        using (var audio = CameraClipAudioSource.Open(clip, 0, 0, out var audioError))
        {
            if (audio == null)
            {
                Console.WriteLine("audio open failed: " + audioError);
            }
            else
            {
                var pcm = new byte[3200];
                long audioBytes = 0;
                while (true)
                {
                    var read = audio.Read(pcm, 0, pcm.Length);
                    if (read <= 0) break;
                    audioBytes += read;
                }
                Console.WriteLine($"audio pcm={audioBytes}B approx {audioBytes / 2.0 / CameraAudioSource.SampleRate:F2}s");
            }
        }

        // 跳转自检：从第 3 秒开始读，剩余时长应接近总时长减 3 秒
        using (var audio = CameraClipAudioSource.Open(clip, 0, 3, out var seekError))
        {
            if (audio == null)
            {
                Console.WriteLine("audio seek open failed: " + seekError);
            }
            else
            {
                var pcm = new byte[3200];
                long audioBytes = 0;
                while (true)
                {
                    var read = audio.Read(pcm, 0, pcm.Length);
                    if (read <= 0) break;
                    audioBytes += read;
                }
                Console.WriteLine($"audio from 3s pcm={audioBytes}B approx {audioBytes / 2.0 / CameraAudioSource.SampleRate:F2}s");
            }
        }

        var playerFrames = 0;
        var ended = new ManualResetEventSlim();
        var reason = "";
        using var player = new CloudClipPlayer();
        player.FrameReady += (_, _, _) => Interlocked.Increment(ref playerFrames);
        player.Ended += r => { reason = r; ended.Set(); };
        player.Play(clip, 0);
        ended.Wait(TimeSpan.FromSeconds(20));
        Console.WriteLine($"player frames={playerFrames} reason={reason}");
    }
}
