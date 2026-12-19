// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 内置画面链路自检（只读）：释放内置画面源 → 起进程 → 用显卡硬解取帧 → 落一张 BMP。
/// 用法：MiHomeHub.exe --camera-live-probe [did] [帧数]
/// 不启界面、不改设备状态，输出只含帧尺寸、帧率、耗时，不含令牌。
/// </summary>
public static class CameraLiveProbe
{
    public static async Task RunAsync(string? did, int frames)
    {
        var devices = DeviceCacheStore.Load() ?? new List<MijiaDevice>();
        CameraHubRelay.Register(devices);
        var device = did != null
            ? devices.FirstOrDefault(d => d.Did == did)
            : devices.FirstOrDefault(d => d.IsCamera);

        if (device == null)
        {
            Console.WriteLine("没有找到摄像头设备：先在程序里同步一次设备列表，或直接用 --camera-live-probe <did>。");
            return;
        }

        Console.WriteLine($"设备：{device.Name} / {device.Model} / {device.LocalIp}");
        Console.WriteLine(OperatingSystem.IsMacOS()
            ? "内置解码：系统 VideoToolbox（HEVC / H.264，不依赖 ffmpeg / 外置播放器）"
            : "内置软解：HEVC + H.264（不依赖系统组件 / ffmpeg）");

        var warmUrl = AppSettingsStore.CameraLanOnly ? null : Environment.GetEnvironmentVariable("CAM_PROBE_URL");
        if (!string.IsNullOrEmpty(warmUrl))
        {
            DecodeOnMta(warmUrl, device.Did, device.LocalIp, device.IsBatteryCamera, frames);
            return;
        }

        var ensure = await CameraGo2Rtc.EnsureAsync(device).ConfigureAwait(false);
        Console.WriteLine($"内置画面源：{(ensure.ok ? "就绪" : "失败")} {ensure.baseUrl} {ensure.error}");
        if (!ensure.ok) return;

        var url = $"{ensure.baseUrl}/api/stream.mp4?src={Uri.EscapeDataString(device.Did)}";
        // Media Foundation 的阻塞调用必须在 MTA 线程上跑：主线程是 STA，会卡在消息泵上。
        // macOS 走 VideoToolbox，没有公寓模型，SetApartmentState 会抛异常，跳过即可。
        var thread = new Thread(() => DecodeOnMta(url, device.Did, device.LocalIp, device.IsBatteryCamera, frames));
        if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.MTA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join();
        CameraGo2Rtc.Stop();
    }

    private static void DecodeOnMta(string url, string did, string cameraIp, bool batteryPowered, int frames)
    {
        using var decoder = new CameraVideoDecoder(url, cameraIp, batteryPowered);
        if (!decoder.Open(out var openError))
        {
            Console.WriteLine($"打开解码失败：{openError}");
            CameraGo2Rtc.Stop();
            return;
        }

        var w = decoder.Width;
        var h = decoder.Height;
        Console.WriteLine($"帧尺寸：{w}x{h}");

        var bgra = new byte[w * h * 4];
        var outPath = Path.Combine(AppPaths.DiagnosticsDir, "live-probe.bmp");
        Directory.CreateDirectory(AppPaths.DiagnosticsDir);
        var sw = Stopwatch.StartNew();
        var cpu0 = Process.GetCurrentProcess().TotalProcessorTime;
        var got = 0;
        string? saved = null;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(frames, 10) / 2.0 + 10));
        while (got < frames && !cts.IsCancellationRequested)
        {
            if (!decoder.TryReadFrame(ref bgra, cts.Token)) break;
            got++;
            if (got == 3 || saved == null && got >= frames / 2)
            {
                // 首帧尺寸可能和参数集不一致：落样张时按解码器最新尺寸写
                w = decoder.Width;
                h = decoder.Height;
                saved = WriteBmp(outPath, w, h, bgra);
            }
        }

        sw.Stop();
        var cpu = Process.GetCurrentProcess().TotalProcessorTime - cpu0;
        Console.WriteLine($"取帧：{got} 帧 / {sw.ElapsedMilliseconds}ms，CPU {cpu.TotalMilliseconds:F0}ms，{(got > 0 ? sw.Elapsed.TotalMilliseconds / got : 0):F2}ms/帧");
        if (saved != null) Console.WriteLine($"样张：{saved}");

        CameraGo2Rtc.Stop();
    }

    /// <summary>
    /// 多路自检：把设备表里的摄像头全部同时解一遍（桌面卡三块一起播就是这个情形），
    /// 每路统计出帧数、全黑帧占比、尺寸变化与系统解码状态码，只用于排查「某一路黑屏 / 闪黑」。
    /// 用法：MiHomeHub.exe --camera-live-multi [秒数]
    /// </summary>
    public static async Task RunMultiAsync(int seconds)
    {
        var devices = DeviceCacheStore.Load() ?? new List<MijiaDevice>();
        CameraHubRelay.Register(devices);
        var cams = devices.Where(d => d.IsCamera && !string.IsNullOrEmpty(d.Did)
            && (!AppSettingsStore.CameraLanOnly || CameraGo2Rtc.OnSameLan(d.LocalIp))).ToList();
        if (cams.Count == 0)
        {
            Console.WriteLine("没有可用摄像头。");
            return;
        }

        // 一次把所有摄像头登记进去，让它们共用同一个画面源（和界面里 Prime 的做法一致）
        CameraGo2Rtc.Prime(cams);
        Console.WriteLine($"同时解码 {cams.Count} 路，{Math.Max(1, seconds)} 秒…");
        var results = new System.Collections.Concurrent.ConcurrentBag<string>();
        var tasks = new List<Task>();
        foreach (var cam in cams)
        {
            var ensure = await CameraGo2Rtc.EnsureAsync(cam).ConfigureAwait(false);
            if (!ensure.ok)
            {
                results.Add($"{cam.Name} {ensure.error}");
                continue;
            }
            var url = $"{ensure.baseUrl}/api/stream.mp4?src={Uri.EscapeDataString(cam.Did)}";
            tasks.Add(Task.Run(() => results.Add(ProbeOne(cam.Name, url, cam.LocalIp, cam.IsBatteryCamera, seconds))));
        }
        await Task.WhenAll(tasks).ConfigureAwait(false);

        foreach (var line in results) Console.WriteLine(line);
        CameraGo2Rtc.Stop();
    }

    private static string ProbeOne(string name, string url, string cameraIp, bool batteryPowered, int seconds)
    {
        using var decoder = new CameraVideoDecoder(url, cameraIp, batteryPowered);
        if (!decoder.Open(out var openError))
            return $"{name}：打开失败 {openError}";

        var sw = Stopwatch.StartNew();
        var w = decoder.Width;
        var h = decoder.Height;
        var bgra = new byte[Math.Max(w * h * 4, 1920 * 1088 * 4)];
        var frames = 0;
        var darkFrames = 0;
        var sizeChanges = 0;
        var lastSize = $"{w}x{h}";

        while (sw.Elapsed.TotalSeconds < seconds)
        {
            if (!decoder.TryReadFrame(ref bgra, CancellationToken.None)) break;
            frames++;

            var fw = decoder.Width;
            var fh = decoder.Height;
            if (fw > 0 && fh > 0 && (fw != w || fh != h))
            {
                w = fw;
                h = fh;
                sizeChanges++;
                lastSize = $"{w}x{h}";
                if (fw * fh * 4 > bgra.Length) bgra = new byte[fw * fh * 4];
            }

            // 抽样估平均亮度：整帧是黑的时候这里会掉到个位数
            var mean = MeanLuma(bgra, w, h);
            if (mean < 12) darkFrames++;
            if (Environment.GetEnvironmentVariable("CAM_DEBUG") == "1" && frames <= 30)
                Console.WriteLine($"[multi] {name} #{frames} {w}x{h} 亮度 {mean} 包 {decoder.PacketsFed} 回调 {decoder.VideoToolboxCallbacks}");
        }

        sw.Stop();
        var fps = frames / Math.Max(sw.Elapsed.TotalSeconds, 0.001);
        return $"{name}：{frames} 帧 / {sw.Elapsed.TotalSeconds:F1}s（{fps:F1} fps），"
               + $"黑帧 {darkFrames}，尺寸 {lastSize}（变 {sizeChanges} 次），"
               + $"解码状态 {(decoder.LastDecoderStatus == 0 ? "正常" : decoder.LastDecoderStatus.ToString())}，"
               + $"包 {decoder.PacketsFed} / 回调 {decoder.VideoToolboxCallbacks}";
    }

    /// <summary>抽样平均亮度（每 16 像素取 1，只看 G 通道）。</summary>
    private static int MeanLuma(byte[] bgra, int w, int h)
    {
        long sum = 0;
        var n = 0;
        for (var y = 0; y < h; y += 16)
        {
            var row = y * w * 4;
            for (var x = 0; x < w; x += 16)
            {
                sum += bgra[row + x * 4 + 1];
                n++;
            }
        }
        return n == 0 ? 0 : (int)(sum / n);
    }

    /// <summary>声音自检：走 RTSP 收 PCMA，解成 PCM 落一段 WAV，顺带打出包数、时长和音量。</summary>
    public static async Task RunAudioAsync(string? did, int seconds, bool play = false)
    {
        var devices = DeviceCacheStore.Load() ?? new List<MijiaDevice>();
        CameraHubRelay.Register(devices);
        var device = did != null
            ? devices.FirstOrDefault(d => d.Did == did)
            : devices.FirstOrDefault(d => d.IsCamera);
        if (device == null)
        {
            Console.WriteLine("没有找到摄像头设备。");
            return;
        }

        var overrideRtsp = AppSettingsStore.CameraLanOnly ? null : Environment.GetEnvironmentVariable("CAM_RTSP_URL");
        var keepVideo = false;
        string mp4Url = "";
        if (string.IsNullOrEmpty(overrideRtsp))
        {
            var ensure = await CameraGo2Rtc.EnsureAsync(device).ConfigureAwait(false);
            Console.WriteLine($"内置画面源：{(ensure.ok ? "就绪" : "失败")} {ensure.error}");
            if (!ensure.ok) return;
            mp4Url = $"{ensure.baseUrl}/api/stream.mp4?src={Uri.EscapeDataString(device.Did)}";
            keepVideo = true;
        }

        var rtsp = string.IsNullOrEmpty(overrideRtsp) ? CameraGo2Rtc.RtspUrl : overrideRtsp.TrimEnd('/');
        Console.WriteLine($"RTSP：{rtsp}");
        Console.WriteLine($"局域网直连：{(await CameraGo2Rtc.IsLanAsync(device.Did, device.LocalIp).ConfigureAwait(false) ? "是" : "否")}");

        // 声音要先有画面消费者把流真跑起来，否则画面源会在 DESCRIBE 之后把连接掐掉
        using var videoCts = new CancellationTokenSource();
        Task? feeder = null;
        var videoReady = new System.Threading.ManualResetEventSlim(false);
        if (keepVideo)
        {
            feeder = Task.Run(() =>
            {
                using var dec = new CameraVideoDecoder(mp4Url, device.LocalIp, device.IsBatteryCamera);
                if (!dec.Open(out var err))
                {
                    Console.WriteLine($"视频没起来：{err}");
                    return;
                }
                var buf = new byte[dec.Width * dec.Height * 4];
                while (!videoCts.IsCancellationRequested)
                {
                    if (!dec.TryReadFrame(ref buf, videoCts.Token)) break;
                    // 第一帧真出来了才算「视频已出帧」：这一步只用于给音频侧确认流真的在跑
                    if (!videoReady.IsSet) videoReady.Set();
                }
            });
            videoReady.Wait(TimeSpan.FromSeconds(45));
            Console.WriteLine("视频已出帧：" + videoReady.IsSet);
        }

        CameraAudioPlayer? player = null;
        if (play)
        {
            player = new CameraAudioPlayer();
            Console.WriteLine("播放输出：" + (player.Available ? "就绪" : "不可用"));
        }

        var source = new CameraAudioSource();
        var chunks = new System.Collections.Generic.List<byte[]>();
        var packets = 0;
        source.Pcm += pcm => { packets++; chunks.Add(pcm); player?.Add(pcm); };
        var started = false;
        var error = "";
        for (var attempt = 0; attempt < 4 && !started; attempt++)
        {
            if (attempt > 0) Thread.Sleep(1500);
            var candidate = new CameraAudioSource();
            candidate.Pcm += pcm => { packets++; chunks.Add(pcm); player?.Add(pcm); };
            if (candidate.Start(rtsp, device.Did, out error))
            {
                started = true;
                source = candidate;
                break;
            }
            Console.WriteLine($"第 {attempt + 1} 次：{error}");
            candidate.Dispose();
        }
        if (!started)
        {
            Console.WriteLine("音频启动失败。");
            player?.Dispose();
            CameraGo2Rtc.Stop();
            return;
        }

        await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, seconds))).ConfigureAwait(false);
        Console.WriteLine($"音轨编码：{source.Codec}/{source.ClockRate}（解出来统一 {CameraAudioSource.SampleRate} 单声道）");
        source.Dispose();
        player?.Dispose();
        videoCts.Cancel();
        try { feeder?.Wait(2000); } catch { }

        var total = 0;
        double sumSq = 0;
        long count = 0;
        var all = new MemoryStream();
        foreach (var chunk in chunks)
        {
            all.Write(chunk, 0, chunk.Length);
            total += chunk.Length;
            for (var i = 0; i + 1 < chunk.Length; i += 2)
            {
                var sample = (short)(chunk[i] | (chunk[i + 1] << 8));
                sumSq += (double)sample * sample;
                count++;
            }
        }

        var rms = count > 0 ? Math.Sqrt(sumSq / count) : 0;
        var duration = (double)total / 2 / CameraAudioSource.SampleRate;
        Console.WriteLine($"音频：{packets} 包 / {seconds}s，PCM {total} 字节 ≈ {duration:F2}s，RMS {rms:F0}");
        if (play && player != null)
            Console.WriteLine($"播放：已交给系统输出 {player.PlayedBytes} 字节（{player.PlayedBytes / 2.0 / CameraAudioSource.SampleRate:F2}s）");

        var path = Path.Combine(AppPaths.DiagnosticsDir, "audio-probe.wav");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var pcm = all.ToArray();
        using (var fs = File.Create(path))
        using (var bw = new BinaryWriter(fs))
        {
            bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
            bw.Write(36 + pcm.Length);
            bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
            bw.Write(16);
            bw.Write((ushort)1);
            bw.Write((ushort)1);
            bw.Write(CameraAudioSource.SampleRate);
            bw.Write(CameraAudioSource.SampleRate * 2);
            bw.Write((ushort)2);
            bw.Write((ushort)16);
            bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
            bw.Write(pcm.Length);
            bw.Write(pcm);
        }
        Console.WriteLine($"样张：{path}");

        CameraGo2Rtc.Stop();
    }
    private static string WriteBmp(string path, int w, int h, byte[] bgra)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        var size = 54 + w * h * 3;
        bw.Write((ushort)0x4D42);
        bw.Write(size);
        bw.Write(0);
        bw.Write(54);
        bw.Write(40);
        bw.Write(w);
        bw.Write(h);
        bw.Write((ushort)1);
        bw.Write((ushort)24);
        bw.Write(0);
        bw.Write(w * h * 3);
        bw.Write(2835);
        bw.Write(2835);
        bw.Write(0);
        bw.Write(0);
        for (var y = h - 1; y >= 0; y--)
        {
            var row = y * w * 4;
            for (var x = 0; x < w; x++)
            {
                var o = row + x * 4;
                bw.Write(bgra[o]);
                bw.Write(bgra[o + 1]);
                bw.Write(bgra[o + 2]);
            }
        }
        return path;
    }
}


