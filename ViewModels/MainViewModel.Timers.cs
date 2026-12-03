// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 智能页「定时」分段：本机定时任务（时刻 / 倒计时 / 循环），到点直接给多台设备下发状态。
/// 只在本软件运行时生效——调度器是进程内的 DispatcherTimer，退出即停。
/// </summary>
public partial class MainViewModel
{
    /// <summary>全部定时任务（顺序即列表顺序，新建的排最前）。</summary>
    private readonly List<HomeTimer> _timers = new();

    /// <summary>智能页「定时」列表的完整集合。</summary>
    public ObservableCollection<TimerCardItem> TimerItems { get; } = new();

    /// <summary>套过标题栏搜索词的展示集合。</summary>
    public ObservableCollection<TimerCardItem> TimerViewItems { get; } = new();

    private DispatcherTimer? _timerScheduler;
    private bool _timersInitialized;
    private bool _timersExecuting;

    /// <summary>编辑器弹窗请求：视图模型准备好草稿后由视图弹窗。</summary>
    public event EventHandler? TimerEditorOpened;

    /// <summary>弹窗宿主绑定的编辑器实例。</summary>
    [ObservableProperty] private TimerEditorVm? _timerEditor;

    public bool HasTimers => TimerItems.Count > 0;

    public bool ShowTimerEmpty => TimerItems.Count == 0;

    public bool ShowTimerNoMatch => TimerViewItems.Count == 0 && TimerItems.Count > 0;

    public string TimerCountText => TimerItems.Count == 0 ? "" : $"{TimerItems.Count} 个定时";

    /// <summary>「选择设备」弹窗的数据源：所有有 did 的设备。</summary>
    public IReadOnlyList<MijiaDevice> TimerDeviceCandidates =>
        _allDevices.Where(d => !string.IsNullOrEmpty(d.Did)).ToList();

    /// <summary>编辑时按设备拉可写属性（与场景动作同源）。</summary>
    public async Task<DeviceSpec?> GetTimerDeviceSpecAsync(MijiaDevice device) =>
        _client == null ? null : await DeviceSpecService.GetAsync(_client, device);

    /// <summary>开屏装载：读盘 → 自检排期 → 建卡 → 启动每秒调度。</summary>
    private void InitTimers()
    {
        if (_timersInitialized) return;
        _timersInitialized = true;

        var loaded = TimerStore.Load();
        var now = DateTimeOffset.Now;
        foreach (var timer in loaded)
        {
            HomeTimerSchedule.Normalize(timer, now);
            _timers.Add(timer);
        }

        RebuildTimerCards();

        _timerScheduler = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timerScheduler.Tick += (_, _) => OnTimerTick();
        _timerScheduler.Start();

        if (loaded.Count == 0) return;

        // 自检可能改过排期（跳过错过的、把循环推到未来），落一份回去
        PersistTimers();
        var missed = loaded.Count(t => t.Missed);
        Log($"定时任务：已加载 {loaded.Count} 条{(missed > 0 ? $"，{missed} 条已错过" : "")}；只在本软件运行时生效");
    }

    /// <summary>每秒一拍：刷新倒计时文案，并把到点的任务交给执行队列。</summary>
    private void OnTimerTick()
    {
        if (_timers.Count == 0) return;

        var now = DateTimeOffset.Now;
        var nowUnix = now.ToUnixTimeSeconds();

        foreach (var card in TimerItems) card.Refresh(now);
        if (_timersExecuting) return;

        List<HomeTimer>? due = null;
        foreach (var timer in _timers)
        {
            if (!timer.Enabled || timer.NextRunUnix <= 0 || timer.NextRunUnix > nowUnix) continue;
            (due ??= new List<HomeTimer>()).Add(timer);
        }

        if (due == null) return;
        _ = ExecuteDueTimersAsync(due);
    }

    /// <summary>晚于计划超过这个秒数就认为错过了（进程被挂起 / 电脑休眠），不补执行。</summary>
    private const int TimerLateGraceSeconds = 90;

    /// <summary>
    /// 顺序执行到点的任务：先把下一次排好再下发，网络慢 / 失败也不会在同一秒反复触发；
    /// 睡过头太久（休眠、卡顿）的任务按错过处理，不补执行。
    /// </summary>
    private async Task ExecuteDueTimersAsync(List<HomeTimer> due)
    {
        _timersExecuting = true;
        try
        {
            foreach (var timer in due)
            {
                var now = DateTimeOffset.Now;
                var nowUnix = now.ToUnixTimeSeconds();
                var name = timer.DisplayName;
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

                if (late > TimerLateGraceSeconds)
                {
                    if (!repeating)
                    {
                        timer.Missed = true;
                        timer.CompletedUnix = 0;
                    }
                    Log($"定时「{name}」已错过（计划 {HomeTimerSchedule.FormatAmount((int)late)}前），本次跳过");
                    HotkeyToast.Show($"定时 · {name}", "已错过，本次没有执行",
                        HotkeyToastKind.Failed, HotkeyToastGlyph.Clock);
                    continue;
                }

                timer.LastRunUnix = nowUnix;

                if (_client == null || !IsLoggedIn)
                {
                    if (!repeating) timer.Missed = true;
                    Log($"定时「{name}」到点，但当前未登录米家，本次已跳过");
                    HotkeyToast.Show($"定时 · {name}", "未执行：尚未登录米家",
                        HotkeyToastKind.Failed, HotkeyToastGlyph.Clock);
                    continue;
                }

                var ok = 0;
                var fail = 0;
                foreach (var action in timer.Actions)
                {
                    try
                    {
                        await ExecuteTimerActionAsync(action);
                        ok++;
                    }
                    catch (Exception ex)
                    {
                        fail++;
                        Log($"定时「{name}」：{action.DeviceName} {action.ActionText} 下发失败：{ex.Message}");
                    }

                    // 多设备逐条下发，留一点间隔避免云端限流
                    await Task.Delay(80);
                }

                if (!repeating) timer.CompletedUnix = nowUnix;

                Log(fail == 0
                    ? $"定时「{name}」已执行：{ok} 项设备动作"
                    : $"定时「{name}」执行完成：{ok} 项成功、{fail} 项失败");

                // 到点执行完给一条桌面提示，样式与快捷键执行结果一致
                var toastKind = fail == 0
                    ? HotkeyToastKind.Done
                    : ok > 0 ? HotkeyToastKind.Warn : HotkeyToastKind.Failed;
                var toastBody = fail == 0
                    ? timer.ActionSummary
                    : ok > 0
                        ? $"{ok} 项成功、{fail} 项失败"
                        : $"{fail} 项设备动作都没有下发成功";
                HotkeyToast.Show($"定时 · {name}", toastBody, toastKind, HotkeyToastGlyph.Clock);
            }

            PersistTimers();
            RebuildTimerCards();
            // 下发完让状态轮询尽快对齐卡片
            RequestZoneRefresh(includeMetrics: false);
        }
        finally
        {
            _timersExecuting = false;
        }
    }

    /// <summary>把一条动作写到设备：按 did 找当前设备，虚拟子设备改走父设备 did。</summary>
    private async Task ExecuteTimerActionAsync(HomeTimerAction action)
    {
        var device = _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, action.Did));
        var did = device is { } d && !string.IsNullOrEmpty(d.TargetDid) ? d.TargetDid : action.Did;
        await _client!.SetPropAsync(did, action.Siid, action.Piid, action.ToValue());
    }

    // ===== 列表 / 筛选 =====

    private void RebuildTimerCards()
    {
        RefreshTimerActionNames();

        TimerItems.Clear();
        var now = DateTimeOffset.Now;
        foreach (var timer in _timers)
        {
            var card = new TimerCardItem { Timer = timer };
            card.Refresh(now);
            TimerItems.Add(card);
        }

        ApplyTimerFilter();
        RaiseTimerCounters();
    }

    /// <summary>设备改名后，动作列表里的设备名跟着当前设备走。</summary>
    private void RefreshTimerActionNames()
    {
        foreach (var timer in _timers)
        {
            foreach (var action in timer.Actions)
            {
                var device = _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, action.Did));
                if (device != null && !string.IsNullOrEmpty(device.Name)) action.DeviceName = device.Name;
            }
        }
    }

    /// <summary>标题栏搜索同样筛定时列表（名称 / 排期 / 动作 / 状态）。</summary>
    private void ApplyTimerFilter()
    {
        var q = SearchText.Trim();
        var want = q.Length == 0
            ? TimerItems.ToList()
            : TimerItems.Where(c => c.Matches(q)).ToList();
        if (SameSequence(TimerViewItems, want)) return;

        TimerViewItems.Clear();
        foreach (var card in want) TimerViewItems.Add(card);
        OnPropertyChanged(nameof(ShowTimerNoMatch));
    }

    private void RaiseTimerCounters()
    {
        OnPropertyChanged(nameof(HasTimers));
        OnPropertyChanged(nameof(ShowTimerEmpty));
        OnPropertyChanged(nameof(ShowTimerNoMatch));
        OnPropertyChanged(nameof(TimerCountText));
    }

    private void PersistTimers() => TimerStore.Save(_timers);

    // ===== 命令 =====

    [RelayCommand]
    private void NewTimer() => OpenTimerEditor(null);

    [RelayCommand]
    private void EditTimer(TimerCardItem? card)
    {
        if (card != null) OpenTimerEditor(card.Timer);
    }

    [RelayCommand]
    private void ToggleTimer(TimerCardItem? card)
    {
        if (card == null) return;

        var timer = card.Timer;
        var now = DateTimeOffset.Now;
        if (timer.Enabled)
        {
            timer.Enabled = false;
            timer.NextRunUnix = 0;
            Log($"已暂停定时「{timer.DisplayName}」");
        }
        else
        {
            timer.Enabled = true;
            timer.Missed = false;
            timer.CompletedUnix = 0;
            timer.NextRunUnix = HomeTimerSchedule.ComputeFromNow(timer, now);
            if (timer.NextRunUnix <= 0)
            {
                timer.Enabled = false;
                Log($"定时「{timer.DisplayName}」排期算不出来，先保持暂停");
                return;
            }
            Log($"已启用定时「{timer.DisplayName}」：{HomeTimerSchedule.DescribeStatus(timer, now)}");
        }

        PersistTimers();
        RebuildTimerCards();
    }

    private void OpenTimerEditor(HomeTimer? existing)
    {
        TimerEditor = new TimerEditorVm(this, existing, SaveTimerFromEditor, DeleteTimerFromEditor);
        TimerEditorOpened?.Invoke(this, EventArgs.Empty);
    }

    private void SaveTimerFromEditor(HomeTimer timer)
    {
        var index = _timers.FindIndex(t => string.Equals(t.Id, timer.Id, StringComparison.Ordinal));
        if (index >= 0) _timers[index] = timer;
        else _timers.Insert(0, timer);

        PersistTimers();
        RebuildTimerCards();
        Log($"已保存定时「{timer.DisplayName}」：{HomeTimerSchedule.DescribeSchedule(timer)}，{HomeTimerSchedule.DescribeStatus(timer, DateTimeOffset.Now)}");
    }

    private void DeleteTimerFromEditor(HomeTimer timer)
    {
        _timers.RemoveAll(t => string.Equals(t.Id, timer.Id, StringComparison.Ordinal));
        PersistTimers();
        RebuildTimerCards();
        Log($"已删除定时「{timer.DisplayName}」");
    }
}
