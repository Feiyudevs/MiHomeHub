// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services.DeviceCommands;

/// <summary>
/// 窗帘开合的本地动画：点击后按固定满程时长把画面开合度从当前位置推到目标，
/// 途中再点就取消旧的从头算，暂停则停在当前位置。
///
/// 抽出来的原因：这是纯「画面状态机」，不碰网络也不需要界面；以前埋在抽屉分部类里，
/// 时长换算、暂停口径、失败回退只能靠肉眼点窗帘验证。现在可以注入时钟与延时直接断言。
/// 真正的指令下发仍在 MainViewModel（先乐观动画、失败再回退）。
/// </summary>
public sealed class CurtainAnimator
{
    /// <summary>满程开合时间（秒）。画面只按这个固定时长走，不跟设备的实时开合度；
    /// 从半开继续时按剩余距离等比例缩短。</summary>
    public const double FullTravelSeconds = 6.0;

    private readonly Dictionary<string, CancellationTokenSource> _running = new(StringComparer.Ordinal);
    private readonly Func<long> _now;
    private readonly Func<int, CancellationToken, Task> _delay;

    /// <param name="now">单调时钟（毫秒），默认 Environment.TickCount64；测试注入假时钟。</param>
    /// <param name="delay">帧间隔延时，默认 Task.Delay；测试注入可控延时。</param>
    public CurtainAnimator(Func<long>? now = null, Func<int, CancellationToken, Task>? delay = null)
    {
        _now = now ?? (() => Environment.TickCount64);
        _delay = delay ?? ((ms, ct) => Task.Delay(ms, ct));
    }

    /// <summary>这台窗帘此刻是否正在跑动画（轮询回读时要跳过它的位置键，别把动画打断）。</summary>
    public bool IsRunning(string? did) => !string.IsNullOrEmpty(did) && _running.ContainsKey(did);

    /// <summary>开始一次开合：从画面当前位置走到目标，满程 6 秒，距离短按比例缩短。</summary>
    public void Start(MijiaDevice device, int target)
    {
        var did = device.TargetDid;
        if (_running.TryGetValue(did, out var old))
        {
            _running.Remove(did);
            old.Cancel();
        }

        target = Math.Clamp(target, 0, 100);
        device.CurtainPositionInitialized = true;

        var start = device.CurtainPosition;
        if (start == target)
        {
            device.CurtainMotion = 0;
            device.IsOn = target > 0;
            return;
        }

        device.CurtainMotion = target > start ? 1 : 2;
        device.IsOn = true;

        var cts = new CancellationTokenSource();
        _running[did] = cts;
        _ = RunAsync(device, start, target, cts);
    }

    /// <summary>暂停：画面立刻停在当前位置，状态改成「已暂停」（已经在两端就保持已开 / 已关）。</summary>
    public void Pause(MijiaDevice device)
    {
        if (_running.TryGetValue(device.TargetDid, out var cts))
        {
            _running.Remove(device.TargetDid);
            cts.Cancel();
        }
        device.CurtainMotion = device.CurtainPosition is <= 1 or >= 99 ? 0 : 3;
    }

    /// <summary>指令发失败时把画面退回点击前的位置，别停在一个没落地的开合度上。</summary>
    public void Restore(MijiaDevice device, double position)
    {
        if (_running.TryGetValue(device.TargetDid, out var cts))
        {
            _running.Remove(device.TargetDid);
            cts.Cancel();
        }
        device.CurtainPosition = Math.Clamp(position, 0.0, 100.0);
        device.CurtainMotion = 0;
        device.IsOn = device.CurtainPosition > 0;
    }

    private async Task RunAsync(MijiaDevice device, double start, int target, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        var distance = Math.Abs(target - start);
        var durationMs = Math.Max(350.0, FullTravelSeconds * 1000.0 * distance / 100.0);
        var startedAt = _now();
        var finished = false;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var progress = Math.Min(1.0, (_now() - startedAt) / durationMs);
                var value = start + (target - start) * progress;
                if (device.CurtainPosition != value) device.CurtainPosition = value;

                if (progress >= 1.0)
                {
                    finished = true;
                    break;
                }
                await _delay(16, ct);
            }
        }
        catch (OperationCanceledException) { /* 用户点暂停或换指令，取消不是错误 */ }
        finally
        {
            // 只有自然走完才收口；暂停或被新指令顶掉时，画面停在当前位置
            if (finished && _running.TryGetValue(device.TargetDid, out var current) &&
                ReferenceEquals(current, cts))
            {
                _running.Remove(device.TargetDid);
                if (device.CurtainPosition != target) device.CurtainPosition = target;
                device.CurtainMotion = 0;
                device.IsOn = target > 0;
            }
            cts.Dispose();
        }
    }
}
