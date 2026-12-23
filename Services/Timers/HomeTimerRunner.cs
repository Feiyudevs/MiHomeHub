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
///
/// 多个实例（安装版 + 各 worktree 的构建）会共用同一份 timers.json：
/// 这里每秒盯一次文件变化同步暂停 / 编辑，到点执行前再在跨进程锁内按条「认领」本次触发
/// （确认仍启用且 nextRun 仍是到点那次，并立刻把下一次排期写盘），
/// 所以只有一个实例会真正执行，用户在任何窗口里暂停后其他实例也不会再触发、更不会把状态写回去。
/// </summary>
public sealed class HomeTimerRunner : IDisposable
{
    /// <summary>晚于计划超过这个秒数就认为错过了（进程被挂起 / 电脑休眠），不补执行。</summary>
    public const int LateGraceSeconds = 90;

    private readonly List<HomeTimer> _timers = new();
    private readonly Func<HomeTimerAction, Task> _execute;
    private readonly Func<bool> _canExecute;
    private readonly Action<string> _log;
    /// <summary>测试用整表落盘回调；为 null 时走 <see cref="TimerStore"/> 的跨进程读改写。</summary>
    private readonly Action<IReadOnlyList<HomeTimer>>? _save;
    private readonly bool _sharedStore;

    private DispatcherTimer? _scheduler;
    private bool _executing;
    private bool _disposed;
    /// <summary>上次同步过的 timers.json 写入时刻，用来发现别的实例改了文件。</summary>
    private DateTime _lastSeenWriteUtc;

    /// <summary>退出时取消未走完的延时等待。</summary>
    private readonly CancellationTokenSource _disposeCts = new();

    public HomeTimerRunner(Func<HomeTimerAction, Task> execute, Func<bool> canExecute, Action<string> log,
        Action<IReadOnlyList<HomeTimer>>? save = null)
    {
        _execute = execute;
        _canExecute = canExecute;
        _log = log;
        _save = save;
        _sharedStore = save is null;
    }

    /// <summary>排期或列表变了，调用方需要重建卡片。</summary>
    public event Action? Changed;

    /// <summary>某条任务到点跑完了（含被跳过的），调用方据此写提示。</summary>
    public event Action<TimerRunResult>? Ran;

    public IReadOnlyList<HomeTimer> Timers => _timers;

    /// <summary>切换 / 退出账号后重读当前账号的定时表：先丢掉上一账号留在内存里的规则再加载。</summary>
    public int Reload()
    {
        _timers.Clear();
        return Load();
    }

    /// <summary>读盘并自检排期；返回加载条数。</summary>
    public int Load()
    {
        var now = DateTimeOffset.Now;
        if (!_sharedStore)
        {
            var loaded = TimerStore.Load();
            foreach (var timer in loaded)
            {
                HomeTimerSchedule.Normalize(timer, now);
                _timers.Add(timer);
            }
            return loaded.Count;
        }

        List<HomeTimer> synced = new();
        synced = TimerStore.Mutate(items =>
        {
            var changed = false;
            foreach (var timer in items)
            {
                var before = ScheduleState(timer);
                HomeTimerSchedule.Normalize(timer, now);
                if (!before.Equals(ScheduleState(timer))) changed = true;
            }
            return changed;
        });
        ReplaceAll(synced);
        return _timers.Count;
    }

    public void Start()
    {
        if (_disposed || _scheduler != null) return;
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

    /// <summary>
    /// 「替换设备」：把定时任务里指向旧设备的动作换到新设备上，属性编号按映射走。
    /// 上层已经确认每条动作都能映射（映射不了的不让替换），这里只做改写。
    /// 返回改了几条定时。
    /// </summary>
    public int ReplaceDevice(DeviceReplaceMapping map, IReadOnlyCollection<string>? onlyIds = null)
    {
        var changed = 0;
        if (_sharedStore)
        {
            var updated = TimerStore.Mutate(items =>
            {
                changed = ApplyReplaceDevice(items, map, onlyIds);
                return changed > 0;
            });
            ReplaceAll(updated);
            return changed;
        }

        changed = ApplyReplaceDevice(_timers, map, onlyIds);
        if (changed > 0) SaveLocal();
        return changed;
    }

    private static int ApplyReplaceDevice(IEnumerable<HomeTimer> timers, DeviceReplaceMapping map,
        IReadOnlyCollection<string>? onlyIds)
    {
        var changed = 0;
        foreach (var timer in timers)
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
        return changed;
    }

    /// <summary>新增或更新一条（按 id 覆盖）。</summary>
    public void Upsert(HomeTimer timer)
    {
        if (!_sharedStore)
        {
            var index = _timers.FindIndex(t => string.Equals(t.Id, timer.Id, StringComparison.Ordinal));
            if (index >= 0) _timers[index] = timer;
            else _timers.Insert(0, timer);
            return;
        }

        var updated = TimerStore.Mutate(items =>
        {
            var index = items.FindIndex(t => string.Equals(t.Id, timer.Id, StringComparison.Ordinal));
            if (index >= 0) items[index] = timer;
            else items.Insert(0, timer);
            return true;
        });
        ReplaceAll(updated);
    }

    public void Remove(HomeTimer timer)
    {
        if (!_sharedStore)
        {
            _timers.RemoveAll(t => string.Equals(t.Id, timer.Id, StringComparison.Ordinal));
            return;
        }

        var updated = TimerStore.Mutate(items =>
            items.RemoveAll(t => string.Equals(t.Id, timer.Id, StringComparison.Ordinal)) > 0);
        ReplaceAll(updated);
    }

    /// <summary>
    /// 启用 / 暂停。返回 false 表示「想启用但排期算不出来」，调用方据此提示并保持暂停。
    /// </summary>
    public bool Toggle(HomeTimer timer, DateTimeOffset now)
    {
        if (!_sharedStore) return ToggleLocal(timer, now);

        var success = false;
        var message = "";
        var updated = TimerStore.Mutate(items =>
        {
            var fresh = items.FirstOrDefault(t => string.Equals(t.Id, timer.Id, StringComparison.Ordinal));
            if (fresh == null)
            {
                success = false;
                message = $"定时「{timer.DisplayName}」已不存在";
                return false;
            }

            if (fresh.Enabled)
            {
                fresh.Enabled = false;
                fresh.NextRunUnix = 0;
                success = true;
                message = $"已暂停定时「{fresh.DisplayName}」";
                return true;
            }

            fresh.Enabled = true;
            fresh.Missed = false;
            fresh.CompletedUnix = 0;
            var isLinkage = fresh.Mode == HomeTimerMode.Condition;
            fresh.NextRunUnix = isLinkage ? 0 : HomeTimerSchedule.ComputeFromNow(fresh, now);
            if (!isLinkage && fresh.NextRunUnix <= 0)
            {
                fresh.Enabled = false;
                success = false;
                message = $"定时「{fresh.DisplayName}」排期算不出来，先保持暂停";
                return false;
            }

            success = true;
            message = isLinkage
                ? $"已启用联动「{fresh.DisplayName}」"
                : $"已启用定时「{fresh.DisplayName}」：{HomeTimerSchedule.DescribeStatus(fresh, now)}";
            return true;
        });
        ReplaceAll(updated);
        if (message.Length > 0) _log(message);
        return success;
    }

    private bool ToggleLocal(HomeTimer timer, DateTimeOffset now)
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
        var isLinkage = timer.Mode == HomeTimerMode.Condition;
        timer.NextRunUnix = isLinkage ? 0 : HomeTimerSchedule.ComputeFromNow(timer, now);
        if (!isLinkage && timer.NextRunUnix <= 0)
        {
            timer.Enabled = false;
            _log($"定时「{timer.DisplayName}」排期算不出来，先保持暂停");
            return false;
        }

        _log(isLinkage
            ? $"已启用联动「{timer.DisplayName}」"
            : $"已启用定时「{timer.DisplayName}」：{HomeTimerSchedule.DescribeStatus(timer, now)}");
        return true;
    }

    /// <summary>联动触发过一次：只更新这一条的上次触发时刻，不碰其它字段。</summary>
    public void MarkLinkageRan(HomeTimer rule, long unix)
    {
        rule.LastRunUnix = unix;
        if (!_sharedStore) return;

        var updated = TimerStore.Mutate(items =>
        {
            var fresh = items.FirstOrDefault(t => string.Equals(t.Id, rule.Id, StringComparison.Ordinal));
            if (fresh == null) return false;
            fresh.LastRunUnix = unix;
            return true;
        });
        ReplaceAll(updated);
    }

    private void OnTick()
    {
        if (_disposed) return;

        // 别的实例刚暂停 / 新增 / 改了排期：立刻同步成盘上的最新状态，旧排期作废
        if (_sharedStore) RefreshFromDiskIfChanged();

        if (_timers.Count == 0 || _executing) return;

        var now = DateTimeOffset.Now;
        var nowUnix = now.ToUnixTimeSeconds();

        List<HomeTimer>? due = null;
        foreach (var timer in _timers)
        {
            // 联动没有排期，由状态轮询按条件边沿触发
            if (timer.Mode == HomeTimerMode.Condition) continue;
            if (!timer.Enabled || timer.NextRunUnix <= 0 || timer.NextRunUnix > nowUnix) continue;
            (due ??= new List<HomeTimer>()).Add(timer);
        }

        if (due == null) return;
        _ = RunDueAsync(due, now);
    }

    /// <summary>发现 timers.json 被别的实例改过就重新装载；返回是否发生了同步。</summary>
    internal bool RefreshFromDiskIfChanged()
    {
        var stamp = TimerStore.GetLastWriteTimeUtc();
        if (stamp == _lastSeenWriteUtc) return false;

        var fresh = TimerStore.Load();
        _lastSeenWriteUtc = stamp;
        _timers.Clear();
        _timers.AddRange(fresh);
        Changed?.Invoke();
        return true;
    }

    /// <summary>用锁内读出的最新列表替换内存列表，并记下这次写入时刻避免把自己写的当外部变化。</summary>
    private void ReplaceAll(IReadOnlyList<HomeTimer> items)
    {
        _timers.Clear();
        _timers.AddRange(items);
        if (_sharedStore) _lastSeenWriteUtc = TimerStore.GetLastWriteTimeUtc();
    }

    private static (bool Enabled, long NextRun, long Completed, bool Missed, int Repeat, string Weekdays) ScheduleState(HomeTimer t) =>
        (t.Enabled, t.NextRunUnix, t.CompletedUnix, t.Missed, t.Repeat, string.Join(",", t.Weekdays));

    /// <summary>测试模式（自定义 save）：把整表交给测试回调；共享模式不走这里。</summary>
    private void SaveLocal() => _save?.Invoke(_timers);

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

            foreach (var candidate in due)
            {
                HomeTimer timer;
                bool repeating;
                int late;
                bool lateSkip;
                bool notLoggedIn;

                if (_sharedStore)
                {
                    // 认领本次触发：锁内核对盘上仍是启用且到点，并立刻推进下一次排期。
                    // 别的实例已处理过或用户刚暂停时这里拿不到，直接跳过。
                    var claim = TryClaimDue(candidate, now);
                    if (claim == null) continue;
                    timer = claim.Timer;
                    repeating = claim.Repeating;
                    late = claim.Late;
                    lateSkip = claim.Late > LateGraceSeconds;
                    notLoggedIn = !lateSkip && !claim.CanExecute;
                }
                else
                {
                    timer = candidate;
                    var fireUnix = timer.NextRunUnix;
                    late = (int)(nowUnix - fireUnix);
                    repeating = timer.IsRepeating;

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

                    lateSkip = late > LateGraceSeconds;
                    if (lateSkip)
                    {
                        if (!repeating)
                        {
                            timer.Missed = true;
                            timer.CompletedUnix = 0;
                        }
                    }
                    else
                    {
                        timer.LastRunUnix = nowUnix;
                    }

                    notLoggedIn = !lateSkip && !_canExecute();
                    if (notLoggedIn && !repeating) timer.Missed = true;
                }

                if (lateSkip)
                {
                    Ran?.Invoke(new TimerRunResult(timer, 0, 0, TimerSkipReason.Late, late));
                    continue;
                }

                if (notLoggedIn)
                {
                    Ran?.Invoke(new TimerRunResult(timer, 0, 0, TimerSkipReason.NotLoggedIn, late));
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

                if (!repeating) MarkCompleted(timer, nowUnix);
                Ran?.Invoke(new TimerRunResult(timer, ok, fail, TimerSkipReason.None, late));
            }

            if (!_sharedStore) SaveLocal();
            Changed?.Invoke();
        }
        finally
        {
            _executing = false;
        }
    }

    private sealed record DueClaim(HomeTimer Timer, bool Repeating, int Late, bool CanExecute);

    /// <summary>
    /// 跨进程锁内认领一条到点的定时：核对盘上仍启用、仍是这次到点，并把下一次排期写回。
    /// 两个实例同时到点也只有一个能认领成功（后到的看到 nextRun 已被推后）。
    /// </summary>
    private DueClaim? TryClaimDue(HomeTimer candidate, DateTimeOffset now)
    {
        var nowUnix = now.ToUnixTimeSeconds();
        DueClaim? claim = null;
        var updated = TimerStore.Mutate(items =>
        {
            var fresh = items.FirstOrDefault(t => string.Equals(t.Id, candidate.Id, StringComparison.Ordinal));
            if (fresh == null || !fresh.Enabled || fresh.NextRunUnix <= 0 || fresh.NextRunUnix > nowUnix)
                return false;

            var fireUnix = fresh.NextRunUnix;
            var late = (int)(nowUnix - fireUnix);
            var repeating = fresh.IsRepeating;

            if (repeating)
            {
                fresh.NextRunUnix = HomeTimerSchedule.NextAfterRun(fresh, now);
                if (fresh.NextRunUnix <= nowUnix) fresh.Enabled = false;
            }
            else
            {
                fresh.Enabled = false;
                fresh.NextRunUnix = 0;
            }

            if (late > LateGraceSeconds)
            {
                if (!repeating)
                {
                    fresh.Missed = true;
                    fresh.CompletedUnix = 0;
                }
                claim = new DueClaim(fresh, repeating, late, CanExecute: false);
                return true;
            }

            fresh.LastRunUnix = nowUnix;
            var canExecute = _canExecute();
            if (!canExecute && !repeating) fresh.Missed = true;
            claim = new DueClaim(fresh, repeating, late, canExecute);
            return true;
        });

        if (claim != null) ReplaceAll(updated);
        return claim;
    }

    /// <summary>一次性任务执行成功后记完成时刻；只改这一条，不覆盖别的实例刚做的改动。</summary>
    private void MarkCompleted(HomeTimer timer, long completedUnix)
    {
        if (!_sharedStore)
        {
            timer.CompletedUnix = completedUnix;
            return;
        }

        var updated = TimerStore.Mutate(items =>
        {
            var fresh = items.FirstOrDefault(t => string.Equals(t.Id, timer.Id, StringComparison.Ordinal));
            if (fresh == null || fresh.CompletedUnix == completedUnix) return false;
            fresh.CompletedUnix = completedUnix;
            return true;
        });
        ReplaceAll(updated);
        timer.CompletedUnix = completedUnix;
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
        _disposeCts.Cancel();
        _disposeCts.Dispose();
    }
}