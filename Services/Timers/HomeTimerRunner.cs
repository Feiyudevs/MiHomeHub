// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using MiHomeHub.Models;
using MiHomeHub.Services.Scenes;

namespace MiHomeHub.Services.Timers;

/// <summary>一次到点执行的结果，交给界面决定怎么写日志、弹不弹提示。</summary>
public enum TimerSkipReason
{
    None,
    /// <summary>晚于计划太久（休眠 / 卡顿），不补执行。</summary>
    Late,
    /// <summary>到点了但没登录，下发不了。</summary>
    NotLoggedIn
}

public sealed record TimerRunResult(HomeTimer Timer, int Ok, int Fail, TimerSkipReason Skip, int LateSeconds);

/// <summary>
/// 本机定时任务的调度器：只在本进程活着时计时，到点把动作交给外部下发。
///
/// 抽出来的原因：这块原本长在 MainViewModel 里，但它只有「排期 + 到点判定」这一件事，
/// 界面文案、卡片集合、设备下发都属于调用方。分开之后排期可以用固定时间做单元测试，
/// 不用起窗口。
/// </summary>
public sealed class HomeTimerRunner : IDisposable
{
    /// <summary>晚于计划超过这个秒数就认为错过了（进程被挂起 / 电脑休眠），不补执行。</summary>
    public const int LateGraceSeconds = 90;

    private readonly List<HomeTimer> _timers = new();
    private readonly Func<HomeTimerAction, Task> _execute;
    private readonly Func<bool> _canExecute;
    private readonly Action<string> _log;
    /// <summary>落盘方式可替换：测试里给空实现，避免写真实的 timers.json。</summary>
    private readonly Action<IReadOnlyList<HomeTimer>> _save;

    private DispatcherTimer? _scheduler;
    private bool _executing;

    /// <summary>退出时取消未走完的延时等待。</summary>
    private readonly CancellationTokenSource _disposeCts = new();

    public HomeTimerRunner(Func<HomeTimerAction, Task> execute, Func<bool> canExecute, Action<string> log,
        Action<IReadOnlyList<HomeTimer>>? save = null)
    {
        _execute = execute;
        _canExecute = canExecute;
        _log = log;
        _save = save ?? (timers => TimerStore.Save(timers));
    }

    /// <summary>排期或列表变了，调用方需要重建卡片。</summary>
    public event Action? Changed;

    /// <summary>某条任务到点跑完了（含被跳过的），调用方据此写提示。</summary>
    public event Action<TimerRunResult>? Ran;

    public IReadOnlyList<HomeTimer> Timers => _timers;

    /// <summary>读盘并自检排期；返回加载条数。</summary>
    public int Load()
    {
        var loaded = TimerStore.Load();
        var now = DateTimeOffset.Now;
        foreach (var timer in loaded)
        {
            HomeTimerSchedule.Normalize(timer, now);
            _timers.Add(timer);
        }
        return loaded.Count;
    }

    public void Start()
    {
        if (_scheduler != null) return;
        _scheduler = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _scheduler.Tick += (_, _) => OnTick();
        _scheduler.Start();
    }

    public void Stop()
    {
        if (_scheduler is null) return;
        _scheduler.Stop();
        _scheduler = null;
    }

    public void Save() => _save(_timers);

    /// <summary>
    /// 「替换设备」：把定时任务里指向旧设备的动作换到新设备上，属性编号按映射走。
    /// 上层已经确认每条动作都能映射（映射不了的不让替换），这里只做改写。
    /// 返回改了几条定时。
    /// </summary>
    public int ReplaceDevice(DeviceReplaceMapping map, IReadOnlyCollection<string>? onlyIds = null)
    {
        var changed = 0;
        foreach (var timer in _timers)
        {
            if (onlyIds != null && !onlyIds.Contains(timer.Id)) continue;

            var touched = false;
            foreach (var action in timer.Actions)
            {
                if (!string.Equals(action.Did, map.OldDid, StringComparison.Ordinal)) continue;
                if (!map.TryMapProp(action.Siid, action.Piid, out var siid, out var piid)) continue;

                action.Did = map.NewDid;
                action.DeviceName = map.NewName;
                action.Siid = siid;
                action.Piid = piid;
                touched = true;
            }
            if (touched) changed++;
        }

        if (changed > 0) Save();
        return changed;
    }

    /// <summary>新增或更新一条（按 id 覆盖）。</summary>
    public void Upsert(HomeTimer timer)
    {
        var index = _timers.FindIndex(t => string.Equals(t.Id, timer.Id, StringComparison.Ordinal));
        if (index >= 0) _timers[index] = timer;
        else _timers.Insert(0, timer);
    }

    public void Remove(HomeTimer timer)
    {
        _timers.RemoveAll(t => string.Equals(t.Id, timer.Id, StringComparison.Ordinal));
    }

    /// <summary>
    /// 启用 / 暂停。返回 false 表示「想启用但排期算不出来」，调用方据此提示并保持暂停。
    /// </summary>
    public bool Toggle(HomeTimer timer, DateTimeOffset now)
    {
        if (timer.Enabled)
        {
            timer.Enabled = false;
            timer.NextRunUnix = 0;
            _log($"已暂停定时「{timer.DisplayName}」");
            return true;
        }

        timer.Enabled = true;
        timer.Missed = false;
        timer.CompletedUnix = 0;
        timer.NextRunUnix = HomeTimerSchedule.ComputeFromNow(timer, now);
        if (timer.NextRunUnix <= 0)
        {
            timer.Enabled = false;
            _log($"定时「{timer.DisplayName}」排期算不出来，先保持暂停");
            return false;
        }

        _log($"已启用定时「{timer.DisplayName}」：{HomeTimerSchedule.DescribeStatus(timer, now)}");
        return true;
    }

    private void OnTick()
    {
        if (_timers.Count == 0 || _executing) return;

        var now = DateTimeOffset.Now;
        var nowUnix = now.ToUnixTimeSeconds();

        List<HomeTimer>? due = null;
        foreach (var timer in _timers)
        {
            if (!timer.Enabled || timer.NextRunUnix <= 0 || timer.NextRunUnix > nowUnix) continue;
            (due ??= new List<HomeTimer>()).Add(timer);
        }

        if (due == null) return;
        _ = RunDueAsync(due, now);
    }

    /// <summary>
    /// 顺序执行到点的任务：先把下一次排好再下发，网络慢 / 失败也不会在同一秒反复触发。
    /// internal 是为了用固定时间做测试，正常运行只由 <see cref="OnTick"/> 调。
    /// </summary>
    internal async Task RunDueAsync(List<HomeTimer> due, DateTimeOffset now)
    {
        _executing = true;
        try
        {
            var nowUnix = now.ToUnixTimeSeconds();

            foreach (var timer in due)
            {
                var fireUnix = timer.NextRunUnix;
                var late = nowUnix - fireUnix;
                var repeating = timer.IsRepeating;

                if (repeating)
                {
                    timer.NextRunUnix = HomeTimerSchedule.NextAfterRun(timer, now);
                    if (timer.NextRunUnix <= nowUnix) timer.Enabled = false;
                }
                else
                {
                    timer.Enabled = false;
                    timer.NextRunUnix = 0;
                }

                if (late > LateGraceSeconds)
                {
                    if (!repeating)
                    {
                        timer.Missed = true;
                        timer.CompletedUnix = 0;
                    }
                    Ran?.Invoke(new TimerRunResult(timer, 0, 0, TimerSkipReason.Late, (int)late));
                    continue;
                }

                timer.LastRunUnix = nowUnix;

                if (!_canExecute())
                {
                    if (!repeating) timer.Missed = true;
                    Ran?.Invoke(new TimerRunResult(timer, 0, 0, TimerSkipReason.NotLoggedIn, (int)late));
                    continue;
                }

                var ok = 0;
                var fail = 0;
                var cancelled = false;
                foreach (var action in timer.Actions)
                {
                    // 延时：等够秒数再执行后面的动作；退出软件时取消等待
                    if (action.IsDelay)
                    {
                        var seconds = Math.Clamp(action.DelaySeconds, 1, 86_400);
                        try
                        {
                            await Task.Delay(TimeSpan.FromSeconds(seconds), _disposeCts.Token);
                            ok++;
                        }
                        catch (OperationCanceledException)
                        {
                            cancelled = true;
                            break;
                        }
                        continue;
                    }

                    try
                    {
                        await _execute(action);
                        ok++;
                    }
                    catch (Exception ex)
                    {
                        fail++;
                        _log($"定时「{timer.DisplayName}」：{action.SummaryText} 执行失败：{ex.Message}");
                    }

                    // 多设备逐条下发，留一点间隔避免云端限流
                    await Task.Delay(80);
                }

                if (cancelled) break;

                if (!repeating) timer.CompletedUnix = nowUnix;
                Ran?.Invoke(new TimerRunResult(timer, ok, fail, TimerSkipReason.None, (int)late));
            }

            Save();
            Changed?.Invoke();
        }
        finally
        {
            _executing = false;
        }
    }

    public void Dispose()
    {
        Stop();
        _disposeCts.Cancel();
        _disposeCts.Dispose();
    }
}
