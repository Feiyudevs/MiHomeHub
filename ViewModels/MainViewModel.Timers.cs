// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.Timers;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 智能页「定时」分段：本机定时任务（时刻 / 倒计时 / 循环），到点直接给多台设备下发状态。
/// 排期与到点判定在 <see cref="HomeTimerRunner"/> 里，这里只管卡片、筛选、编辑与提示文案。
/// </summary>
public partial class MainViewModel
{
    /// <summary>排期执行器：惰性创建，首次进入定时页或启动装载时接上。</summary>
    private HomeTimerRunner? _timerRunner;

    /// <summary>智能页「定时」列表的完整集合。</summary>
    public ObservableCollection<TimerCardItem> TimerItems { get; } = new();

    /// <summary>套过标题栏搜索词的展示集合。</summary>
    public ObservableCollection<TimerCardItem> TimerViewItems { get; } = new();

    private bool _timersInitialized;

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

        var runner = EnsureTimerRunner();
        var loaded = runner.Load();

        RebuildTimerCards();
        runner.Start();

        if (loaded == 0) return;

        // 自检可能改过排期（跳过错过的、把循环推到未来），落一份回去
        runner.Save();
        var missed = runner.Timers.Count(t => t.Missed);
        Log($"定时任务：已加载 {loaded} 条{(missed > 0 ? $"，{missed} 条已错过" : "")}；只在本软件运行时生效");
    }

    private HomeTimerRunner EnsureTimerRunner()
    {
        if (_timerRunner != null) return _timerRunner;

        _timerRunner = new HomeTimerRunner(
            ExecuteTimerActionAsync,
            () => _client != null && IsLoggedIn,
            Log);
        _timerRunner.Changed += OnTimerRunnerChanged;
        _timerRunner.Ran += OnTimerRan;
        return _timerRunner;
    }

    /// <summary>排期改完：卡片重排一遍，并让状态轮询尽快对齐卡片。</summary>
    private void OnTimerRunnerChanged()
    {
        RebuildTimerCards();
        RequestZoneRefresh(includeMetrics: false);
    }

    /// <summary>到点执行完的提示与日志：文案留在界面层，调度器不需要知道 toast 长什么样。</summary>
    private void OnTimerRan(TimerRunResult result)
    {
        var name = result.Timer.DisplayName;

        if (result.Skip == TimerSkipReason.Late)
        {
            Log($"定时「{name}」已错过（计划 {HomeTimerSchedule.FormatAmount(result.LateSeconds)}前），本次跳过");
            HotkeyToast.Show($"定时 · {name}", "已错过，本次没有执行",
                HotkeyToastKind.Failed, HotkeyToastGlyph.Clock);
            return;
        }

        if (result.Skip == TimerSkipReason.NotLoggedIn)
        {
            Log($"定时「{name}」到点，但当前未登录米家，本次已跳过");
            HotkeyToast.Show($"定时 · {name}", "未执行：尚未登录米家",
                HotkeyToastKind.Failed, HotkeyToastGlyph.Clock);
            return;
        }

        Log(result.Fail == 0
            ? $"定时「{name}」已执行：{result.Ok} 项设备动作"
            : $"定时「{name}」执行完成：{result.Ok} 项成功、{result.Fail} 项失败");

        // 到点执行完给一条桌面提示，样式与快捷键执行结果一致
        var toastKind = result.Fail == 0
            ? HotkeyToastKind.Done
            : result.Ok > 0 ? HotkeyToastKind.Warn : HotkeyToastKind.Failed;
        var toastBody = result.Fail == 0
            ? result.Timer.ActionSummary
            : result.Ok > 0
                ? $"{result.Ok} 项成功、{result.Fail} 项失败"
                : $"{result.Fail} 项设备动作都没有下发成功";
        HotkeyToast.Show($"定时 · {name}", toastBody, toastKind, HotkeyToastGlyph.Clock);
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
        foreach (var timer in EnsureTimerRunner().Timers)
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
        foreach (var timer in EnsureTimerRunner().Timers)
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

        var runner = EnsureTimerRunner();
        var timer = card.Timer;
        if (!runner.Toggle(timer, DateTimeOffset.Now)) return;

        runner.Save();
        RebuildTimerCards();
    }

    private void OpenTimerEditor(HomeTimer? existing)
    {
        TimerEditor = new TimerEditorVm(this, existing, SaveTimerFromEditor, DeleteTimerFromEditor);
        TimerEditorOpened?.Invoke(this, EventArgs.Empty);
    }

    private void SaveTimerFromEditor(HomeTimer timer)
    {
        var runner = EnsureTimerRunner();
        runner.Upsert(timer);
        runner.Save();
        RebuildTimerCards();
        Log($"已保存定时「{timer.DisplayName}」：{HomeTimerSchedule.DescribeSchedule(timer)}，{HomeTimerSchedule.DescribeStatus(timer, DateTimeOffset.Now)}");
    }

    private void DeleteTimerFromEditor(HomeTimer timer)
    {
        var runner = EnsureTimerRunner();
        runner.Remove(timer);
        runner.Save();
        RebuildTimerCards();
        Log($"已删除定时「{timer.DisplayName}」");
    }
}
