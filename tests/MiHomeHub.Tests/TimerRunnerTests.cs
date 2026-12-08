// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MiHomeHub.Models;
using MiHomeHub.Services.Timers;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 定时任务到点执行的语义：执行后怎么排下一次、错过怎么算、未登录怎么处理。
/// 这些判断错一次就是「到点不执行」或「同一分钟连发」，而且只在用户面前暴露。
/// </summary>
public class TimerRunnerTests
{
    private static readonly TimeSpan Cst = TimeSpan.FromHours(8);
    private static DateTimeOffset At(int y, int m, int d, int hh, int mm, int ss = 0) => new(y, m, d, hh, mm, ss, Cst);

    private sealed record Harness(HomeTimerRunner Runner, List<HomeTimerAction> Executed, List<string> Logs, List<TimerRunResult> Results);

    private static Harness Make(bool canRun = true)
    {
        var executed = new List<HomeTimerAction>();
        var logs = new List<string>();
        var results = new List<TimerRunResult>();
        var runner = new HomeTimerRunner(
            action =>
            {
                executed.Add(action);
                return Task.CompletedTask;
            },
            () => canRun,
            logs.Add,
            _ => { });   // 不落盘：测试不能动真实的 timers.json

        runner.Ran += results.Add;
        return new Harness(runner, executed, logs, results);
    }

    private static HomeTimer DueTimer(DateTimeOffset fireAt, bool repeat, int repeatRule = HomeTimerSchedule.RepeatDaily)
    {
        return new HomeTimer
        {
            Name = "睡前关灯",
            Mode = HomeTimerMode.Clock,
            TimeOfDay = fireAt.ToString("HH:mm"),
            Repeat = repeat ? repeatRule : HomeTimerSchedule.RepeatOnce,
            Enabled = true,
            NextRunUnix = fireAt.ToUnixTimeSeconds(),
            Actions =
            {
                new HomeTimerAction { DeviceName = "卧室灯", Kind = "bool", BoolValue = false }
            }
        };
    }

    [Fact]
    public async Task RepeatingTimer_RunsAndSchedulesNextDay()
    {
        var h = Make();
        var timer = DueTimer(At(2026, 12, 7, 8, 0), repeat: true);
        h.Runner.Upsert(timer);

        await h.Runner.RunDueAsync(new List<HomeTimer> { timer }, At(2026, 12, 7, 8, 0, 5));

        Assert.Single(h.Executed);
        Assert.True(timer.Enabled);
        Assert.Equal(At(2026, 12, 8, 8, 0).ToUnixTimeSeconds(), timer.NextRunUnix);
        Assert.Equal(At(2026, 12, 7, 8, 0, 5).ToUnixTimeSeconds(), timer.LastRunUnix);
        var result = Assert.Single(h.Results);
        Assert.Equal(TimerSkipReason.None, result.Skip);
        Assert.Equal(1, result.Ok);
        Assert.Equal(0, result.Fail);
    }

    [Fact]
    public async Task OnceTimer_DisablesItselfAfterRunning()
    {
        var h = Make();
        var timer = DueTimer(At(2026, 12, 7, 8, 0), repeat: false);
        h.Runner.Upsert(timer);

        await h.Runner.RunDueAsync(new List<HomeTimer> { timer }, At(2026, 12, 7, 8, 0, 2));

        Assert.False(timer.Enabled);
        Assert.Equal(0, timer.NextRunUnix);
        Assert.Equal(At(2026, 12, 7, 8, 0, 2).ToUnixTimeSeconds(), timer.CompletedUnix);
        Assert.Single(h.Executed);
    }

    [Fact]
    public async Task LateTimer_IsSkippedAndMarkedMissed()
    {
        var h = Make();
        var timer = DueTimer(At(2026, 12, 7, 8, 0), repeat: false);
        h.Runner.Upsert(timer);

        // 晚 5 分钟，超过 90 秒宽限
        await h.Runner.RunDueAsync(new List<HomeTimer> { timer }, At(2026, 12, 7, 8, 5));

        Assert.Empty(h.Executed);
        Assert.True(timer.Missed);
        Assert.Equal(0, timer.CompletedUnix);
        var result = Assert.Single(h.Results);
        Assert.Equal(TimerSkipReason.Late, result.Skip);
        Assert.Equal(300, result.LateSeconds);
    }

    [Fact]
    public async Task RepeatingLateTimer_StillSchedulesForward()
    {
        var h = Make();
        var timer = DueTimer(At(2026, 12, 7, 8, 0), repeat: true);
        h.Runner.Upsert(timer);

        await h.Runner.RunDueAsync(new List<HomeTimer> { timer }, At(2026, 12, 7, 8, 5));

        Assert.Empty(h.Executed);
        Assert.True(timer.Enabled);
        Assert.True(timer.NextRunUnix > At(2026, 12, 7, 8, 5).ToUnixTimeSeconds());
    }

    [Fact]
    public async Task NotLoggedIn_SkipsWithoutTouchingDevice()
    {
        var h = Make(canRun: false);
        var timer = DueTimer(At(2026, 12, 7, 8, 0), repeat: true);
        h.Runner.Upsert(timer);

        await h.Runner.RunDueAsync(new List<HomeTimer> { timer }, At(2026, 12, 7, 8, 0, 1));

        Assert.Empty(h.Executed);
        Assert.Equal(TimerSkipReason.NotLoggedIn, Assert.Single(h.Results).Skip);
        // 循环任务下次还会照常跑
        Assert.True(timer.Enabled);
    }

    [Fact]
    public void Toggle_RecoversFromBadSchedule()
    {
        var h = Make();
        var timer = new HomeTimer
        {
            Mode = HomeTimerMode.Clock,
            TimeOfDay = "bad",
            Repeat = HomeTimerSchedule.RepeatDaily,
            Enabled = false
        };
        h.Runner.Upsert(timer);

        // 时刻写法非法时按 08:00 兜底，一定算得出下一次
        Assert.True(h.Runner.Toggle(timer, At(2026, 12, 7, 9, 0)));
        Assert.True(timer.Enabled);
        Assert.True(timer.NextRunUnix > 0);
    }
}
