// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MiHomeHub.Models;
using MiHomeHub.Services;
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

    // ===== 多实例共用 timers.json 的同步 =====

    /// <summary>把 TimerStore 指到临时文件，测试结束恢复，不碰真实的 timers.json。</summary>
    private sealed class TempTimerStore : IDisposable
    {
        private readonly string _dir;

        public TempTimerStore(params HomeTimer[] timers)
        {
            _dir = Path.Combine(Path.GetTempPath(), "mihomehub-timer-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            TimerStore.TestFilePath = Path.Combine(_dir, "timers.json");
            TimerStore.Save(timers);
        }

        public void Dispose()
        {
            TimerStore.TestFilePath = null;
            try
            {
                Directory.Delete(_dir, true);
            }
            catch
            {
                // 清理失败不影响测试结果
            }
        }
    }

    /// <summary>落盘后动作要能通过 IsUsable 自检（设备动作必须有 did 与属性号）。</summary>
    private static HomeTimer SharedDueTimer(DateTimeOffset fireAt)
    {
        var timer = DueTimer(fireAt, repeat: true);
        timer.Actions[0].Did = "did-1";
        timer.Actions[0].Siid = 2;
        timer.Actions[0].Piid = 1;
        return timer;
    }

    /// <summary>离现在两分钟的整分钟时刻，避免 Load 自检把它当成错过而推后。</summary>
    private static DateTimeOffset FutureDueAt()
    {
        var now = DateTimeOffset.Now;
        return new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, now.Offset).AddMinutes(2);
    }

    private static HomeTimerRunner SharedRunner(List<HomeTimerAction> executed)
    {
        return new HomeTimerRunner(
            action =>
            {
                executed.Add(action);
                return Task.CompletedTask;
            },
            () => true,
            _ => { },
            save: null); // 走共享 TimerStore（跨进程读改写）
    }

    [Fact]
    public async Task PausedInOneInstance_StaleInstanceDoesNotFireOrReenable()
    {
        var dueAt = FutureDueAt();
        var timer = SharedDueTimer(dueAt);
        using var store = new TempTimerStore(timer);

        // 两个实例各自启动：A 拿着启用态旧快照
        var executedA = new List<HomeTimerAction>();
        var executedB = new List<HomeTimerAction>();
        var runnerA = SharedRunner(executedA);
        var runnerB = SharedRunner(executedB);
        Assert.Equal(1, runnerA.Load());
        Assert.Equal(1, runnerB.Load());

        // 在 B 里暂停
        Assert.True(runnerB.Toggle(runnerB.Timers[0], dueAt.AddMinutes(-1)));
        Assert.False(TimerStore.Load()[0].Enabled);

        // A 还按旧快照到点：不能触发，也不能把 enabled 写回 true
        await runnerA.RunDueAsync(runnerA.Timers.ToList(), dueAt.AddSeconds(1));
        Assert.Empty(executedA);
        var onDisk = TimerStore.Load()[0];
        Assert.False(onDisk.Enabled);
        Assert.Equal(0, onDisk.NextRunUnix);

        // B 自己也保持暂停
        await runnerB.RunDueAsync(runnerB.Timers.ToList(), dueAt.AddSeconds(1));
        Assert.Empty(executedB);
    }

    [Fact]
    public void StaleInstanceEditingAnotherTimer_KeepsPausedState()
    {
        var dueAt = FutureDueAt();
        var paused = SharedDueTimer(dueAt);
        using var store = new TempTimerStore(paused);

        var runnerA = SharedRunner(new List<HomeTimerAction>());
        var runnerB = SharedRunner(new List<HomeTimerAction>());
        runnerA.Load();
        runnerB.Load();

        runnerB.Toggle(runnerB.Timers[0], dueAt.AddMinutes(-1));

        // A 没刷新列表就新增了另一条定时：不能拿整份旧快照把 B 的暂停覆盖回去
        runnerA.Upsert(new HomeTimer
        {
            Id = "another",
            Name = "新定时",
            Mode = HomeTimerMode.Countdown,
            CountdownSeconds = 60,
            Enabled = false
        });

        var items = TimerStore.Load();
        Assert.Equal(2, items.Count);
        Assert.False(items.First(t => t.Id == paused.Id).Enabled);
        Assert.True(items.Any(t => t.Id == "another"));
    }

    [Fact]
    public async Task TwoInstances_BothDue_OnlyOneExecutes()
    {
        var dueAt = FutureDueAt();
        var timer = SharedDueTimer(dueAt);
        using var store = new TempTimerStore(timer);

        var executedA = new List<HomeTimerAction>();
        var executedB = new List<HomeTimerAction>();
        var runnerA = SharedRunner(executedA);
        var runnerB = SharedRunner(executedB);
        runnerA.Load();
        runnerB.Load();

        await runnerA.RunDueAsync(runnerA.Timers.ToList(), dueAt.AddSeconds(1));
        await runnerB.RunDueAsync(runnerB.Timers.ToList(), dueAt.AddSeconds(1));

        Assert.Single(executedA);
        Assert.Empty(executedB);
        Assert.Equal(dueAt.AddDays(1).ToUnixTimeSeconds(), TimerStore.Load()[0].NextRunUnix);
    }

    [Fact]
    public void ExternalPause_IsPickedUpOnRefresh()
    {
        var dueAt = FutureDueAt();
        var timer = SharedDueTimer(dueAt);
        using var store = new TempTimerStore(timer);

        var runnerA = SharedRunner(new List<HomeTimerAction>());
        var runnerB = SharedRunner(new List<HomeTimerAction>());
        runnerA.Load();
        runnerB.Load();

        var changed = 0;
        runnerA.Changed += () => changed++;

        System.Threading.Thread.Sleep(20);
        runnerB.Toggle(runnerB.Timers[0], dueAt.AddMinutes(-1));

        Assert.True(runnerA.RefreshFromDiskIfChanged());
        Assert.False(runnerA.Timers[0].Enabled);
        Assert.Equal(1, changed);
    }
}
