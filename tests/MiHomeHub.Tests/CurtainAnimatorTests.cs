// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;
using MiHomeHub.Services.DeviceCommands;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 窗帘开合动画：时长换算、暂停口径、失败回退。这些错了只会「点完窗帘不动 / 停在不该停的位置」，
/// 不会抛异常，需要靠断言钉住。
/// </summary>
public class CurtainAnimatorTests
{
    private static MijiaDevice Curtain(double position = 0)
    {
        var d = new MijiaDevice
        {
            Did = "curtain.1",
            SpecType = "urn:miot-spec-v2:device:curtain:0000A00C:test:1",
            IsOnline = true,
        };
        d.ApplyLegacyDefaults();
        d.CurtainPosition = position;
        return d;
    }

    /// <summary>假时钟：每次延时推进 16ms，整段动画在 Start 内同步跑完。</summary>
    private static (CurtainAnimator Animator, Func<int> DelayCount) Instant(double perStepSeconds = 0.016)
    {
        long clock = 0;
        var count = 0;
        var animator = new CurtainAnimator(
            () => clock,
            (_, _) =>
            {
                count++;
                clock += (long)(perStepSeconds * 1000);
                return Task.CompletedTask;
            });
        return (animator, () => count);
    }

    [Fact]
    public void SamePosition_StopsImmediately()
    {
        var d = Curtain(40);
        var (animator, delays) = Instant();

        animator.Start(d, 40);

        Assert.Equal(0, delays());
        Assert.False(animator.IsRunning(d.TargetDid));
        Assert.Equal(0, d.CurtainMotion);
        Assert.True(d.CurtainPositionInitialized);
        Assert.True(d.IsOn);
    }

    [Fact]
    public void FullTravel_TakesAboutSixSeconds()
    {
        var d = Curtain(0);
        var (animator, delays) = Instant();

        animator.Start(d, 100);

        Assert.Equal(100, d.CurtainPosition, 3);
        Assert.Equal(0, d.CurtainMotion);
        Assert.True(d.IsOn);
        Assert.False(animator.IsRunning(d.TargetDid));
        // 6 秒 / 16ms ≈ 375 帧
        Assert.InRange(delays(), 370, 380);
    }

    [Fact]
    public void CustomTravelSeconds_ScalesDuration()
    {
        var d = Curtain(0);
        d.CurtainTravelSeconds = 12;     // 长轨道：满程 12 秒
        var (animator, delays) = Instant();

        animator.Start(d, 100);

        Assert.Equal(100, d.CurtainPosition, 3);
        // 12 秒 / 16ms = 750 帧
        Assert.InRange(delays(), 745, 755);
    }

    [Fact]
    public void TravelSeconds_IsClampedToRange()
    {
        var d = Curtain(0);
        d.CurtainTravelSeconds = 0.5;    // 低于下限，按 2 秒走
        var (animator, delays) = Instant();

        animator.Start(d, 100);

        Assert.Equal(100, d.CurtainPosition, 3);
        Assert.InRange(delays(), 120, 130);
    }

    [Fact]
    public void HalfTravel_IsAboutHalfTheFrames()
    {
        var d = Curtain(25);
        var (animator, delays) = Instant();

        animator.Start(d, 75);

        Assert.Equal(75, d.CurtainPosition, 3);
        Assert.InRange(delays(), 180, 195);
    }

    [Fact]
    public void Pause_StopsWhereItIs()
    {
        var d = Curtain(40);
        var animator = new CurtainAnimator(() => 0, (_, _) => Task.CompletedTask);

        animator.Pause(d);

        Assert.Equal(40, d.CurtainPosition, 3);
        Assert.Equal(3, d.CurtainMotion);   // 已暂停
        Assert.True(d.IsOn);
    }

    [Fact]
    public void Pause_AtEnds_StaysStopped()
    {
        var open = Curtain(100);
        var closed = Curtain(0);
        var animator = new CurtainAnimator(() => 0, (_, _) => Task.CompletedTask);

        animator.Pause(open);
        animator.Pause(closed);

        Assert.Equal(0, open.CurtainMotion);
        Assert.Equal(0, closed.CurtainMotion);
        Assert.False(closed.IsOn);
    }

    [Fact]
    public void Restore_ClampsAndStops()
    {
        var d = Curtain(80);
        var animator = new CurtainAnimator(() => 0, (_, _) => Task.CompletedTask);

        animator.Restore(d, 150);

        Assert.Equal(100, d.CurtainPosition, 3);
        Assert.Equal(0, d.CurtainMotion);
        Assert.True(d.IsOn);

        animator.Restore(d, -20);
        Assert.Equal(0, d.CurtainPosition, 3);
        Assert.False(d.IsOn);
    }

    [Fact]
    public async Task NewCommand_CancelsPreviousAnimation()
    {
        var d = Curtain(40);
        var pending = new Func<int, CancellationToken, Task>((_, ct) =>
        {
            var tcs = new TaskCompletionSource();
            ct.Register(() => tcs.TrySetCanceled());
            return tcs.Task;
        });
        var animator = new CurtainAnimator(() => 0, pending);

        animator.Start(d, 100);          // 停在第一帧的等待上
        Assert.True(animator.IsRunning(d.TargetDid));
        Assert.Equal(1, d.CurtainMotion);   // 打开中

        animator.Start(d, 0);            // 换指令：旧动画取消，新动画接管
        Assert.True(animator.IsRunning(d.TargetDid));
        Assert.Equal(2, d.CurtainMotion);   // 关闭中
        Assert.Equal(40, d.CurtainPosition, 3);

        animator.Pause(d);
        await Task.Delay(50);            // 让取消的旧任务收尾
        Assert.False(animator.IsRunning(d.TargetDid));
        Assert.Equal(3, d.CurtainMotion);
    }
}
