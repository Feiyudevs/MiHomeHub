// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 云端片段播放：本地回放通道 + 现有解码器。
/// 解码仍走随包内置的 libde265 / OpenH264 / VideoToolbox，不依赖 ffmpeg 或外置播放器。
/// 解码出的帧通过 <see cref="FrameReady"/> 交给界面，回调里要立刻拷走（缓冲会复用）。
/// </summary>
public sealed class CloudClipPlayer : IDisposable
{
    private CloudClipRelay? _relay;
    private CameraVideoDecoder? _decoder;
    private CloudClip? _clip;
    private Thread? _thread;
    private CancellationTokenSource? _cts;
    private volatile int _currentFrame;
    private int _totalFrames;
    private bool _disposed;

    // ===== 声音：云端分片里的 AAC 音轨，按画面时钟匀速推给系统音频输出 =====
    private readonly object _audioLock = new();
    private CameraClipAudioSource? _audioSource;
    private CameraAudioPlayer? _audioPlayer;
    private Thread? _audioThread;
    private bool _muted;
    private readonly CameraAudioProcessor _dsp = new();

    /// <summary>这一段有没有把声音接出来；接上时界面才把声音键点亮。</summary>
    public bool AudioAvailable { get; private set; }

    /// <summary>声音没接上时的原因（片段没音轨 / 系统解不了 / 没有输出设备），接上后清空。</summary>
    public string AudioError { get; private set; } = "";

    /// <summary>声音状态变了（接上 / 停掉）：订阅方要自己切回界面线程。</summary>
    public event Action? AudioChanged;

    /// <summary>静音开关：只控制输出，音轨照常解码，随时能开回来。</summary>
    public bool Muted
    {
        get => _muted;
        set
        {
            _muted = value;
            var player = _audioPlayer;
            if (player != null) player.Muted = value;
        }
    }

    /// <summary>一帧 BGRA（复用缓冲，回调里必须马上拷走）。</summary>
    public event Action<byte[], int, int>? FrameReady;

    /// <summary>已播帧 / 总帧。</summary>
    public event Action<int, int>? Progress;

    /// <summary>播完 / 失败 / 被停掉。参数是给界面看的说明。</summary>
    public event Action<string>? Ended;

    public bool IsPlaying => _thread is { IsAlive: true };
    public int CurrentFrame => _currentFrame;

    public void Play(CloudClip clip, int startSegment = 0, int targetFrame = -1)
    {
        Stop();
        if (_disposed || clip.FrameCount <= 0) return;

        _clip = clip;
        _totalFrames = clip.FrameCount;
        var startFrame = clip.FrameAtSegment(startSegment);
        _currentFrame = startFrame;

        _cts = new CancellationTokenSource();
        var cts = _cts;
        var frames = clip.FrameCount;
        var fps = clip.Fps;

        _thread = new Thread(() => DecodeLoop(cts, clip, startSegment, startFrame, frames, fps, targetFrame))
        {
            IsBackground = true,
            Name = "CloudClipDecode",
        };
        // Media Foundation / COM 解码必须在 MTA；macOS 没有公寓模型
        if (PlatformInfo.IsWindows) _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    /// <summary>跳转到指定全局帧号：落到对应段起点再顺序喂到目标帧，段内参考帧不丢。</summary>
    public void SeekToFrame(int targetFrame)
    {
        if (_disposed || _clip == null) return;
        targetFrame = Math.Clamp(targetFrame, 0, _clip.FrameCount - 1);
        var seg = _clip.SegmentAtFrame(targetFrame);
        Play(_clip, seg, targetFrame);
    }

    /// <summary>停止当前播放（暂停 / 关窗）。先等解码线程退出，再释放原生解码器。</summary>
    public void Stop()
    {
        var cts = _cts;
        var thread = _thread;
        var decoder = _decoder;
        var relay = _relay;

        _cts = null;
        _thread = null;
        _decoder = null;
        _relay = null;

        try { cts?.Cancel(); } catch { /* 已经停过：重复取消没有副作用 */ }

        // 解码线程还在用 libde265 句柄时不能立刻 free：并发释放会在原生层触发访问冲突闪退。
        // 先等它自己退出；原生卡住时最多等一小段，超时再兜底释放。
        try { thread?.Join(1500); } catch { /* 线程已结束或禁止等待都无所谓，后面照常释放 */ }
        StopAudio();
        try { decoder?.Dispose(); } catch { /* 解码线程已退出，重复释放抛异常可忽略 */ }
        try { relay?.Stop(); } catch { /* 本地转发已断开，停止失败不影响收尾 */ }
        cts?.Dispose();
    }

    private void DecodeLoop(CancellationTokenSource cts, CloudClip clip, int startSegment,
        int startFrame, int totalFrames, double fps, int targetFrame)
    {
        var token = cts.Token;
        var frame = startFrame;
        var clock = Stopwatch.StartNew();
        var waitingSeek = targetFrame >= 0;
        var interval = 1.0 / Math.Clamp(fps, 8, 30);
        string? failure = null;

        // 声音从这里起步：BuildFile 已把这一段重排到 0，只需再跳过段内已过去的帧
        var audioStart =
            targetFrame >= 0 ? Math.Max(0, targetFrame - startFrame) / Math.Clamp(fps, 8, 30) : 0;
        var audioStarted = false;

        void EnsureAudio()
        {
            if (audioStarted) return;
            audioStarted = true;
            StartAudio(clip, startSegment, audioStart, clock, token);
        }

        try
        {
            // 一条事件里可能中途换码流（例如前几秒低清子码流、之后转高清）：
            // 按视频参数集分组，每组用自己那段的 moov 单独解，别拿第一段的 SPS/PPS 硬解后面的分片。
            foreach (var (segStart, segCount) in clip.PlaybackGroups(startSegment))
            {
                if (token.IsCancellationRequested) break;

                // 解码器可能少吐几帧（受损帧被跳过），到这里按真实段起点对齐一次，别让后面越播越慢
                frame = Math.Max(frame, clip.FrameAtSegment(segStart));

                var relay = new CloudClipRelay();
                _relay = relay;
                var decoder = new CameraVideoDecoder(relay.Start(clip.BuildGroupFile(segStart, segCount)));
                try
                {
                    if (!decoder.Open(out var error))
                    {
                        failure = "打开云端片段失败：" + error;
                        break;
                    }

                    _decoder = decoder;
                    var w = decoder.Width;
                    var h = decoder.Height;
                    var bgra = new byte[Math.Max(1, w) * Math.Max(1, h) * 4];

                    while (!token.IsCancellationRequested)
                    {
                        if (!decoder.TryReadFrame(ref bgra, token)) break;

                        var fw = decoder.Width;
                        var fh = decoder.Height;
                        if (fw <= 0 || fh <= 0) continue;
                        if (fw != w || fh != h)
                        {
                            w = fw;
                            h = fh;
                            bgra = new byte[w * h * 4];
                        }

                        // 跳转后先把目标帧之前的参考帧喂给解码器，画面先不上屏
                        if (waitingSeek)
                        {
                            if (frame < targetFrame) { frame++; continue; }
                            waitingSeek = false;
                            clock.Restart();
                        }

                        // 画面开始走了，声音才跟着起（跳转时两者都从目标位置开始）
                        EnsureAudio();

                        // 按帧率节流：解码比实时快，不节流会几秒放完一分钟
                        var due = (frame - startFrame) * interval;
                        while (!token.IsCancellationRequested)
                        {
                            var left = due - clock.Elapsed.TotalSeconds;
                            if (left <= 0.002) break;
                            Thread.Sleep((int)Math.Clamp(left * 1000, 1, 200));
                        }
                        if (token.IsCancellationRequested) break;

                        _currentFrame = frame;
                        FrameReady?.Invoke(bgra, w, h);
                        frame++;
                        Progress?.Invoke(Math.Min(frame, totalFrames), totalFrames);
                    }
                }
                finally
                {
                    if (ReferenceEquals(_decoder, decoder)) _decoder = null;
                    decoder.Dispose();
                    if (ReferenceEquals(_relay, relay)) _relay = null;
                    relay.Stop();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            failure = "云端片段播放失败：" + ex.GetBaseException().Message;
        }
        finally
        {
            StopAudio();
            if (!token.IsCancellationRequested)
                Ended?.Invoke(failure ?? "播放结束");
        }
    }

    // ===== 声音 =====

    /// <summary>起一条音频线程：按画面同一个秒表往前推，画面暂停 / 跳转时整体重建。</summary>
    private void StartAudio(CloudClip clip, int startSegment, double startSeconds, Stopwatch clock,
        CancellationToken token)
    {
        var thread = new Thread(() => AudioLoop(clip, startSegment, startSeconds, clock, token))
        {
            IsBackground = true,
            Name = "CloudClipAudio",
        };
        lock (_audioLock) _audioThread = thread;
        thread.Start();
    }

    private void AudioLoop(CloudClip clip, int startSegment, double startSeconds, Stopwatch clock,
        CancellationToken token)
    {
        CameraClipAudioSource? source = null;
        CameraAudioPlayer? player = null;
        try
        {
            source = CameraClipAudioSource.Open(clip, startSegment, startSeconds, out var openError);
            if (source == null)
            {
                AudioError = openError.Length > 0 ? openError : "片段里没有音轨或解码失败";
                AudioChanged?.Invoke();
                return;
            }

            player = new CameraAudioPlayer();
            if (!player.Available)
            {
                AudioError = "没有可用的声音输出设备";
                AudioChanged?.Invoke();
                return;
            }
            AudioError = "";
            player.Muted = _muted;

            lock (_audioLock)
            {
                if (token.IsCancellationRequested) return;
                _audioSource = source;
                _audioPlayer = player;
            }

            AudioAvailable = true;
            AudioChanged?.Invoke();

            var pcm = new byte[CameraAudioSource.SampleRate * 2 / 10]; // 100ms
            long fed = 0;
            while (!token.IsCancellationRequested)
            {
                var due = (long)(clock.Elapsed.TotalSeconds * CameraAudioSource.SampleRate);
                var pushed = false;
                // 只推到画面所在位置（提前 50ms 垫缓冲），音频不会跑在画面前头
                while (fed + pcm.Length / 2 <= due + CameraAudioSource.SampleRate / 20)
                {
                    var n = source.Read(pcm, 0, pcm.Length);
                    if (n <= 0) return;
                    // 云端片段的音轨也是这台摄像机麦克风录的：走和实时音轨同一套清洗与增益，听起来一样响、一样清楚
                    _dsp.Process(pcm, n);
                    player.Add(n == pcm.Length ? pcm : pcm[..n]);
                    fed += n / 2;
                    pushed = true;
                }
                if (!pushed) Thread.Sleep(20);
            }
        }
        catch
        {
            // 声音出问题不影响画面：这条线程自己退掉
        }
        finally
        {
            lock (_audioLock)
            {
                if (ReferenceEquals(_audioThread, Thread.CurrentThread)) _audioThread = null;
            }
        }
    }

    /// <summary>收掉声音：音频线程、输出设备、临时文件一起放掉。</summary>
    private void StopAudio()
    {
        Thread? thread;
        CameraClipAudioSource? source;
        CameraAudioPlayer? player;
        lock (_audioLock)
        {
            thread = _audioThread;
            source = _audioSource;
            player = _audioPlayer;
            _audioThread = null;
            _audioSource = null;
            _audioPlayer = null;
        }

        try { thread?.Join(400); } catch { /* 音频线程卡住也不能阻塞播放收尾 */ }
        try { player?.Dispose(); } catch { /* 音频输出已随线程停止，重复释放忽略 */ }
        try { source?.Dispose(); } catch { /* 音频源已随线程停止，重复释放忽略 */ }

        if (AudioAvailable)
        {
            AudioAvailable = false;
            AudioChanged?.Invoke();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}
