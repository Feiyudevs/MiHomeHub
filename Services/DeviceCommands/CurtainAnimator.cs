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
///
/// 多电机窗帘每个通道各有自己的动画（键是 did#通道），点左帘不会打断右帘。
/// </summary>
public sealed class CurtainAnimator
{
    /// <summary>满程开合时间（秒）的默认值。每台窗帘可以按自己的轨道长度在 2–20 秒里单独调，
    /// 实际时长取 <see cref="MijiaDevice.CurtainTravelSeconds"/>；从半开继续时按剩余距离等比例缩短。</summary>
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

    /// <summary>这台窗帘（或这条通道）此刻是否正在跑动画：轮询回读时要跳过它，别把动画打断。</summary>
    public bool IsRunning(string? motorKey) => !string.IsNullOrEmpty(motorKey) && _running.ContainsKey(motorKey);

    /// <summary>兼容单机调用：传设备 did。</summary>
    public bool IsRunning(MijiaDevice device) => IsRunning(device.TargetDid);

    /// <summary>
    /// 开始一次开合：从画面当前位置走到目标，满程时长按这台窗帘自己的设置（默认 6 秒），
    /// 距离短按比例缩短。
    /// <paramref name="holdMotion"/> 为 true 时走完动画不把状态改成已开 / 已关——
    /// 电机可能还在走，等云端停稳上报后由 <see cref="CurtainSettle"/> 收口。
    /// </summary>
    public void Start(ICurtainMotorState motor, int target, bool holdMotion = false)
    {
        var key = motor.MotorKey;
        if (_running.TryGetValue(key, out var old))
        {
            _running.Remove(key);
            old.Cancel();
        }

        target = Math.Clamp(target, 0, 100);
        motor.CurtainPositionInitialized = true;

        var start = motor.CurtainPosition;
        if (start == target)
        {
            motor.CurtainMotion = 0;
            motor.IsOn = target > MijiaDevice.CurtainClosedMaxPosition;
            return;
        }

        motor.CurtainMotion = target > start ? 1 : 2;
        motor.IsOn = true;

        var cts = new CancellationTokenSource();
        _running[key] = cts;
        _ = RunAsync(motor, start, target, cts, holdMotion);
    }

    /// <summary>暂停：画面立刻停在当前位置，状态改成「已暂停」（已经在两端就保持已开 / 已关）。</summary>
    public void Pause(ICurtainMotorState motor)
    {
        if (_running.TryGetValue(motor.MotorKey, out var cts))
        {
            _running.Remove(motor.MotorKey);
            cts.Cancel();
        }
        motor.CurtainMotion = motor.CurtainPosition is <= 1 or >= 99 ? 0 : 3;
    }

    /// <summary>指令发失败时把画面退回点击前的位置，别停在一个没落地的开合度上。</summary>
    public void Restore(ICurtainMotorState motor, double position)
    {
        if (_running.TryGetValue(motor.MotorKey, out var cts))
        {
            _running.Remove(motor.MotorKey);
            cts.Cancel();
        }
        motor.CurtainPosition = Math.Clamp(position, 0.0, 100.0);
        motor.CurtainMotion = 0;
        motor.IsOn = motor.CurtainPosition > MijiaDevice.CurtainClosedMaxPosition;
    }

    private async Task RunAsync(ICurtainMotorState motor, double start, int target, CancellationTokenSource cts,
        bool holdMotion)
    {
        var ct = cts.Token;
        var distance = Math.Abs(target - start);
        var fullTravel = Math.Clamp(motor.CurtainTravelSeconds, 2.0, 20.0);
        var durationMs = Math.Max(350.0, fullTravel * 1000.0 * distance / 100.0);
        var startedAt = _now();
        var finished = false;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var progress = Math.Min(1.0, (_now() - startedAt) / durationMs);
                var value = start + (target - start) * progress;
                if (motor.CurtainPosition != value) motor.CurtainPosition = value;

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
            if (finished && _running.TryGetValue(motor.MotorKey, out var current) &&
                ReferenceEquals(current, cts))
            {
                _running.Remove(motor.MotorKey);
                if (motor.CurtainPosition != target) motor.CurtainPosition = target;
                // 有位置回读的型号：画面走到目标只代表「本地动画结束」，电机可能还在走，
                // 状态保持打开中 / 关闭中，等停稳上报再收口
                if (!holdMotion) motor.CurtainMotion = 0;
                motor.IsOn = target > 0;
            }
            cts.Dispose();
        }
    }
}
