// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 一次点播一份。固定本轮的设备和镜头，重连时按当前网络重新选路并获取端口。
/// 解码和事件回调在后台执行，界面只接收新帧和状态变化。
/// </summary>
internal sealed class CameraReconnect(MijiaDevice device, string initialBaseUrl, CancellationToken token,
    bool secondLens = false, bool pinnedFirst = false, bool pinnedSecond = false)
{
    private readonly CameraRetryBudget _budget = new();
    private CameraOpenHistory _missedFrames;
    private volatile CameraVideoDecoder? _decoder;
    private CancellationTokenSource? _audio;
    public CameraVideoDecoder? Decoder => _decoder;
    public CancellationToken ActiveToken { get; private set; } = new(canceled: true);

    /// <summary>交出一帧 BGRA，返回一块给解码线程下一帧继续写的缓冲（界面直接拿走这帧，不再另拷一遍）。</summary>
    public required Func<byte[], int, int, CancellationToken, byte[]> FrameReady { get; init; }
    public required Action<bool, CancellationToken> LinkChanged { get; init; }
    public Action<string, CancellationToken>? BadgeChanged { get; init; }
    public Action<CancellationToken>? StartAudio { get; init; }
    /// <summary>小画面降帧：传给解码器，跳过中间帧的 YUV→BGRA 转换（见 <see cref="CameraVideoDecoder.MinFrameIntervalMs"/>）。</summary>
    public int MinFrameIntervalMs { get; init; }
    internal Action<CancellationToken>? BeforeRemoteOpen { get; init; }
    public required Action<string, CameraNetDiagnostics.CameraDiagnosis?> OpenFailed { get; init; }
    public required Action<CameraStreamFailure> Broken { get; init; }
    public required Action<int> Reconnecting { get; init; }
    public required Action<CameraStreamFailure> GaveUp { get; init; }

    /// <summary>电池机 / 门锁猫眼正在唤醒：true 进入唤醒等待，false 结束（握手或失败）。</summary>
    public Action<bool>? WakingChanged { get; init; }

    public void Start(string threadName)
    {
        var thread = new Thread(Run) { IsBackground = true, Name = threadName };
        if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    private void Run()
    {
        var name = CameraGo2Rtc.StreamName(device.Did, secondLens, pinnedFirst, pinnedSecond);
        CameraQualitySession? quality = null;
        try
        {
            var baseUrl = initialBaseUrl;
            while (!token.IsCancellationRequested)
            {
                // 第一轮已经由界面登记。断流后不能直接请求旧地址，画面源可能连端口都换了。
                if (_budget.NeedsRegistration)
                {
                    var ensure = CameraGo2Rtc.EnsureLiveReconnectAsync(device, token, secondLens, _missedFrames, WakingChanged,
                        pinnedFirst, pinnedSecond).GetAwaiter().GetResult();
                    if (token.IsCancellationRequested) return;
                    if (!ensure.ok)
                    {
                        // 只有已知画面源地址的临时登记失败值得重试，权限 / 配置错误直接提示。
                        if (_budget.Attempts > 0 && !string.IsNullOrEmpty(ensure.baseUrl) && WaitForRetry()) continue;
                        if (!token.IsCancellationRequested) OpenFailed(ensure.error, null);
                        return;
                    }
                    baseUrl = ensure.baseUrl;
                }

                // 自动重连仍是同一次点播，不能反复重置高清重试次数。
                quality = CameraGo2Rtc.BeginQuality(name, quality);
                var url = $"{baseUrl}/api/stream.mp4?src={Uri.EscapeDataString(name)}";
                var openingIp = device.LocalIp;
                var (opened, failure, error, diagnosis) = PlayOnce(url, openingIp, quality);
                if (token.IsCancellationRequested) return;

                if (!opened)
                {
                    // 开流期间可能刚收到新的设备地址，此时格子仍在连接，不会另起一条流。
                    var addressChanged = !string.IsNullOrEmpty(device.LocalIp) && openingIp != device.LocalIp;
                    if (_budget.TryRefreshInitialSource(failure, baseUrl != CameraGo2Rtc.BaseUrl, addressChanged)) continue;
                    if (_budget.Attempts > 0 && (failure.Retryable || failure.Kind == CameraStreamFailureKind.StreamMissing)
                        && WaitForRetry()) continue;
                    if (!token.IsCancellationRequested) OpenFailed(error, diagnosis);
                    return;
                }

                Broken(failure);
                if (!WaitForRetry())
                {
                    if (!token.IsCancellationRequested && _missedFrames.LastWasRemote)
                        CameraGo2Rtc.ForgetFailedRoute(name);
                    if (!token.IsCancellationRequested) GaveUp(failure);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // 用户停播时，界面已同步收尾。旧线程不能再发一个停止事件打断下一台摄像机。
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                Broken(CameraStreamFailure.FromException(ex));
                OpenFailed(ex.GetBaseException().Message, null);
            }
        }
        finally
        {
            if (quality != null) CameraGo2Rtc.EndQuality(name, quality);
        }
    }

    private (bool opened, CameraStreamFailure failure, string error, CameraNetDiagnostics.CameraDiagnosis? diagnosis)
        PlayOnce(string url, string openingIp, CameraQualitySession? quality)
    {
        using var decoder = new CameraVideoDecoder(url, openingIp, device.IsBatteryCamera)
        {
            WakeBatteryCamera = device.IsBatteryCamera
                ? ct => CameraWake.EnsureAwakeAsync(device, ct, null, WakingChanged) : null,
            BeforeRemoteOpen = BeforeRemoteOpen,
            BeforeQualityReopen = EndAudio,
            SharedQuality = quality,
            MinFrameIntervalMs = MinFrameIntervalMs,
        };
        // 先挂中断再开流，用户关窗时无需等完 HTTP 超时。
        using var abort = token.Register(decoder.Abort);
        var openStarted = Environment.TickCount64;
        if (!decoder.Open(out var error))
            return (false, decoder.LastFailure, error, decoder.Diagnosis);

        // 每次重连都是新的一路声音和局域网探测，旧连接迟到的结果随这一轮失效。
        using var playing = CancellationTokenSource.CreateLinkedTokenSource(token);
        _decoder = decoder;
        try
        {
            DecodeFrames(decoder, playing.Token, openStarted);
            if (decoder.LastFailure.Kind == CameraStreamFailureKind.FirstFrame)
                _missedFrames.Include(decoder.OpenHistory);
            else
                _missedFrames = default;
            return (true, decoder.LastFailure, "", null);
        }
        finally
        {
            _decoder = null;
            playing.Cancel();
            EndAudio();
        }
    }

    // RTSP 音轨也持有旧档位的取流会话。先释放它，等新档真正出帧时再接声音。
    private void EndAudio()
    {
        _audio?.Cancel();
        _audio?.Dispose();
        _audio = null;
    }

    private void DecodeFrames(CameraVideoDecoder decoder, CancellationToken active, long openStarted)
    {
        var lan = new CameraLanProbe(value => LinkChanged(value, active));
        var scratch = new byte[Math.Max(1, decoder.Width * decoder.Height * 4)];
        var frames = 0;
        var window = Environment.TickCount64;

        while (!active.IsCancellationRequested && decoder.TryReadFrame(ref scratch, active))
        {
            var w = decoder.Width;
            var h = decoder.Height;
            if (active.IsCancellationRequested) break;
            if (w <= 0 || h <= 0 || (long)w * h * 4 > scratch.Length) continue;

            var now = Environment.TickCount64;
            _budget.OnFrame(now);
            // 这一帧连同缓冲交给界面，换回上一帧腾出来的那块继续写：省掉一次整帧拷贝（双缓冲交接）。
            scratch = FrameReady(scratch, w, h, active);
            if (_audio == null)
            {
                _audio = CancellationTokenSource.CreateLinkedTokenSource(active);
                var audioToken = ActiveToken = _audio.Token;
                _missedFrames = default;
                frames = 0;
                window = now;
                BadgeChanged?.Invoke($"{w}×{h}", active);
                RememberRoute(now - openStarted);
                // 视频已经出帧，不能在解码线程上等 RTSP 音轨握手和数轮重试。
                if (StartAudio is { } audio) _ = Task.Run(() => audio(audioToken), audioToken);
            }
            lan.Tick(device.Did, device.LocalIp, secondLens, pinnedFirst, pinnedSecond);

            frames++;
            var elapsed = now - window;
            if (elapsed < 2_000) continue;
            BadgeChanged?.Invoke($"{w}×{h} · {frames * 1000d / elapsed:F1} fps", active);
            window = now;
            frames = 0;
        }
    }

    /// <summary>
    /// 第一帧出来后在后台问画面源这一路实际走的是哪条线路（局域网 / 打洞 / 中继），
    /// 按设备记住；只影响下次开播的选路，查不到或失败都不影响当前播放。
    /// </summary>
    private void RememberRoute(long elapsedMs)
    {
        var did = device.Did;
        var ip = device.LocalIp;
        _ = Task.Run(() =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var route = CameraGo2Rtc.ObservedRouteAsync(did, ip, secondLens, cts.Token, pinnedFirst, pinnedSecond)
                    .GetAwaiter().GetResult();
                if (route is { } actual) CameraRouteMemory.Remember(did, ip, actual, elapsedMs);
            }
            catch
            {
                // 记线路只是为了让下次更快，失败不影响当前播放
            }
        });
    }

    private bool WaitForRetry()
    {
        if (token.IsCancellationRequested || !_budget.TryNext(out var waitMs)) return false;
        Reconnecting(_budget.Attempts);
        return Wait(waitMs, token);
    }

    public static string Notice(int attempt) => attempt <= 1
        ? "画面中断，正在重连…"
        : $"画面中断，正在重连（第 {attempt} 次）…";

    public static bool Wait(int waitMs, CancellationToken token)
    {
        try
        {
            // UI 停播会立即释放 CancellationTokenSource，不能在后台访问它的 WaitHandle。
            Task.Delay(waitMs, token).GetAwaiter().GetResult();
            return !token.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
    }
}

/// <summary>只限制连续失败。刚连上就掉线不能把次数清零，稳定出帧后再给完整的恢复机会。</summary>
internal sealed class CameraRetryBudget
{
    private static readonly int[] StepsMs = { 1_000, 2_000, 4_000, 8_000, 15_000, 15_000 };
    private long? _firstFrame;
    private long _lastFrame;
    private bool _refreshingInitialSource;
    public int Attempts { get; private set; }
    public bool NeedsRegistration => _refreshingInitialSource || Attempts > 0;

    public bool TryRefreshInitialSource(CameraStreamFailure failure, bool endpointChanged, bool addressChanged = false)
    {
        if (NeedsRegistration) return false;
        if (!failure.CanRefreshSource(endpointChanged) && !(addressChanged && failure.CanRecoverOnNetworkChange)) return false;
        _refreshingInitialSource = true;
        return true;
    }

    public bool TryNext(out int waitMs)
    {
        waitMs = 0;
        // 补登记后只拿到视频参数、仍然没有画面，不能接着进入整套断流重试。
        if (_refreshingInitialSource || Attempts >= StepsMs.Length) return false;
        _firstFrame = null;
        var step = StepsMs[Attempts++];
        waitMs = step + Random.Shared.Next(0, step / 4 + 1);
        return true;
    }

    public void OnFrame(long now)
    {
        _refreshingInitialSource = false;
        if (Attempts == 0) return;
        if (!_firstFrame.HasValue || now - _lastFrame > 3_000) _firstFrame = now;
        _lastFrame = now;
        if (now - _firstFrame.Value >= 10_000) Attempts = 0;
    }
}
