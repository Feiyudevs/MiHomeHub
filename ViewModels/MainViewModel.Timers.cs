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

    /// <summary>智能页「定时」列表的完整集合（不含联动）。</summary>
    public ObservableCollection<TimerCardItem> TimerItems { get; } = new();

    /// <summary>套过标题栏搜索词的展示集合。</summary>
    public ObservableCollection<TimerCardItem> TimerViewItems { get; } = new();

    /// <summary>智能页「联动」列表的完整集合：条件是设备状态变化，本机直接执行。</summary>
    public ObservableCollection<TimerCardItem> LinkageItems { get; } = new();

    /// <summary>套过搜索词的联动展示集合。</summary>
    public ObservableCollection<TimerCardItem> LinkageViewItems { get; } = new();

    private bool _timersInitialized;

    /// <summary>编辑器弹窗请求：视图模型准备好草稿后由视图弹窗。</summary>
    public event EventHandler? TimerEditorOpened;

    /// <summary>弹窗宿主绑定的编辑器实例。</summary>
    [ObservableProperty] private TimerEditorVm? _timerEditor;

    public bool HasTimers => TimerItems.Count > 0;

    public bool ShowTimerEmpty => TimerItems.Count == 0;

    public bool ShowTimerNoMatch => TimerViewItems.Count == 0 && TimerItems.Count > 0;

    public string TimerCountText => TimerItems.Count == 0 ? "" : $"{TimerItems.Count} 个定时";

    public bool ShowLinkageEmpty => LinkageItems.Count == 0;

    public bool ShowLinkageNoMatch => LinkageViewItems.Count == 0 && LinkageItems.Count > 0;

    /// <summary>「定时只在本软件运行时执行」提醒：点掉一次后永久隐藏（落盘记在设置里）。</summary>
    public bool ShowTimerRuntimeHint => !AppSettingsStore.TimerRuntimeHintDismissed;

    [RelayCommand]
    private void DismissTimerRuntimeHint()
    {
        if (AppSettingsStore.TimerRuntimeHintDismissed) return;
        AppSettingsStore.SetTimerRuntimeHintDismissed(true);
        OnPropertyChanged(nameof(ShowTimerRuntimeHint));
    }

    /// <summary>「选择设备」弹窗的数据源：所有有 did 的设备。</summary>
    public IReadOnlyList<MijiaDevice> TimerDeviceCandidates =>
        _allDevices.Where(d => !string.IsNullOrEmpty(d.Did)).ToList();

    /// <summary>定时里「执行场景」可选的手动场景（自动化不能作为动作执行）。</summary>
    public IReadOnlyList<MijiaScene> TimerSceneCandidates =>
        _scenes.Where(s => !s.IsAutomation && !string.IsNullOrEmpty(s.SceneId)).ToList();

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

        var missed = runner.Timers.Count(t => t.Missed);
        Log($"定时任务：已加载 {loaded} 条{(missed > 0 ? $"，{missed} 条已错过" : "")}；只在本软件运行时生效");
    }

    /// <summary>切号 / 退出后重读当前账号的定时与联动，并把上一账号留在内存里的边沿状态清干净。</summary>
    private void ReloadTimersForAccount()
    {
        if (!_timersInitialized) return;
        _linkageLastMatch.Clear();
        _linkageFiring.Clear();
        EnsureTimerRunner().Reload();
        RebuildTimerCards();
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
            ? $"定时「{name}」已执行：{result.Ok} 项动作"
            : $"定时「{name}」执行完成：{result.Ok} 项成功、{result.Fail} 项失败");

        // 到点执行完给一条桌面提示，样式与快捷键执行结果一致
        var toastKind = result.Fail == 0
            ? HotkeyToastKind.Done
            : result.Ok > 0 ? HotkeyToastKind.Warn : HotkeyToastKind.Failed;
        var toastBody = result.Fail == 0
            ? result.Timer.ActionSummary
            : result.Ok > 0
                ? $"{result.Ok} 项成功、{result.Fail} 项失败"
                : $"{result.Fail} 项动作都没有执行成功";
        HotkeyToast.Show($"定时 · {name}", toastBody, toastKind, HotkeyToastGlyph.Clock);
    }

    /// <summary>执行一条动作：设备直接写属性，执行场景走米家手动场景下发。</summary>
    private async Task ExecuteTimerActionAsync(HomeTimerAction action)
    {
        if (action.IsScene)
        {
            var scene = _scenes.FirstOrDefault(s => string.Equals(s.SceneId, action.SceneId, StringComparison.Ordinal));
            if (scene == null) throw new InvalidOperationException($"场景「{action.SceneName}」已不在列表里");
            await _client!.RunSceneAsync(scene);
            return;
        }

        var device = _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, action.Did));
        var did = device is { } d && !string.IsNullOrEmpty(d.TargetDid) ? d.TargetDid : action.Did;
        if (action.Kind == "toggle")
        {
            // 自动切换：先读设备真实开关状态再下发取反，不能拿本地旧快照猜
            var cur = await _client!.GetPropAsync(did, action.Siid, action.Piid);
            var value = cur.ValueKind == System.Text.Json.JsonValueKind.Object &&
                        cur.TryGetProperty("value", out var inner) ? inner : cur;
            bool current;
            switch (value.ValueKind)
            {
                case System.Text.Json.JsonValueKind.True: current = true; break;
                case System.Text.Json.JsonValueKind.False: current = false; break;
                case System.Text.Json.JsonValueKind.Number:
                    if (!value.TryGetDouble(out var num)) throw new InvalidOperationException("读不到设备当前开关状态");
                    current = num != 0;
                    break;
                case System.Text.Json.JsonValueKind.String:
                    var text = value.GetString() ?? "";
                    current = text == "1" || string.Equals(text, "true", StringComparison.OrdinalIgnoreCase);
                    break;
                default:
                    throw new InvalidOperationException("读不到设备当前开关状态");
            }
            await _client.SetPropAsync(did, action.Siid, action.Piid, !current);
            return;
        }
        await _client!.SetPropAsync(did, action.Siid, action.Piid, action.ToValue());
    }

    // ===== 列表 / 筛选 =====

    private void RebuildTimerCards()
    {
        RefreshTimerActionNames();

        TimerItems.Clear();
        LinkageItems.Clear();
        var now = DateTimeOffset.Now;
        foreach (var timer in EnsureTimerRunner().Timers)
        {
            var card = TimerCardItem.Wrap(timer);
            card.Refresh(now);
            if (timer.Mode == HomeTimerMode.Condition) LinkageItems.Add(card);
            else TimerItems.Add(card);
        }

        ApplyTimerFilter();
        RaiseTimerCounters();
    }

    /// <summary>设备或场景改名后，动作列表里的名字跟着当前数据走。</summary>
    private void RefreshTimerActionNames()
    {
        foreach (var timer in EnsureTimerRunner().Timers)
        {
            if (timer.Trigger is { } trigger)
            {
                var triggerDevice = _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, trigger.Did));
                if (triggerDevice != null && !string.IsNullOrEmpty(triggerDevice.Name)) trigger.DeviceName = triggerDevice.Name;
            }
            foreach (var action in timer.Actions)
            {
                if (action.IsScene)
                {
                    var scene = _scenes.FirstOrDefault(s => string.Equals(s.SceneId, action.SceneId, StringComparison.Ordinal));
                    if (scene != null && !string.IsNullOrEmpty(scene.Name)) action.SceneName = scene.Name;
                    continue;
                }
                if (!action.IsDevice) continue;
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
        if (!SameSequence(TimerViewItems, want))
        {
            TimerViewItems.Clear();
            foreach (var card in want) TimerViewItems.Add(card);
        }

        var wantLink = q.Length == 0
            ? LinkageItems.ToList()
            : LinkageItems.Where(c => c.Matches(q)).ToList();
        if (!SameSequence(LinkageViewItems, wantLink))
        {
            LinkageViewItems.Clear();
            foreach (var card in wantLink) LinkageViewItems.Add(card);
        }
        OnPropertyChanged(nameof(ShowTimerNoMatch));
        OnPropertyChanged(nameof(ShowLinkageNoMatch));
    }

    private void RaiseTimerCounters()
    {
        OnPropertyChanged(nameof(HasTimers));
        OnPropertyChanged(nameof(ShowTimerEmpty));
        OnPropertyChanged(nameof(ShowTimerNoMatch));
        OnPropertyChanged(nameof(TimerCountText));
        OnPropertyChanged(nameof(ShowLinkageEmpty));
        OnPropertyChanged(nameof(ShowLinkageNoMatch));
    }

    // ===== 命令 =====

    [RelayCommand]
    private void NewTimer() => OpenTimerEditor(null);

    /// <summary>联动分段的新建入口：打开弹窗时直接落在「联动」方式。</summary>
    [RelayCommand]
    private void NewLinkage() => OpenTimerEditor(null, presetCondition: true);

    [RelayCommand]
    private void EditTimer(TimerCardItem? card)
    {
        if (card != null) OpenTimerEditor(card.Timer);
    }

    /// <summary>定时卡右键：换自定义图标。</summary>
    [RelayCommand]
    private void EditTimerIcon(TimerCardItem? card)
    {
        if (card == null || string.IsNullOrEmpty(card.Timer.Id)) return;
        IconEditorRequested?.Invoke(this, new CustomIconTarget(
            CustomIconStore.TimerScope, card.Timer.Id, $"定时图标 · {card.Name}"));
    }

    /// <summary>定时卡右键：回到默认时钟图标。</summary>
    [RelayCommand]
    private void ResetTimerIcon(TimerCardItem? card)
    {
        if (card == null || !card.HasCustomIcon) return;
        if (CustomIconStore.Clear(CustomIconStore.TimerScope, card.Timer.Id))
            Log($"「{card.Name}」已恢复默认图标");
    }

    /// <summary>定时卡右键「以此新建」：直接以当前这条为模板建一份暂停态副本，不打开编辑弹窗。</summary>
    [RelayCommand]
    private void DuplicateTimerFromCard(TimerCardItem? card)
    {
        if (card == null) return;

        var source = card.Timer;
        var copy = new HomeTimer
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = $"{source.DisplayName} 副本",
            Mode = source.Mode,
            TimeOfDay = source.TimeOfDay,
            Repeat = source.Repeat,
            Weekdays = new List<int>(source.Weekdays),
            CountdownSeconds = source.CountdownSeconds,
            IntervalSeconds = source.IntervalSeconds,
            // 与场景副本一致：默认暂停，免得刚复制完就多跑一份
            Enabled = false,
            Actions = source.Actions.Select(CloneTimerAction).ToList(),
            Trigger = source.Trigger is { } srcTrigger ? new HomeTimerTrigger
            {
                Did = srcTrigger.Did,
                DeviceName = srcTrigger.DeviceName,
                Siid = srcTrigger.Siid,
                Piid = srcTrigger.Piid,
                PropName = srcTrigger.PropName,
                Unit = srcTrigger.Unit,
                Kind = srcTrigger.Kind,
                Op = srcTrigger.Op,
                NumValue = srcTrigger.NumValue,
                TextValue = srcTrigger.TextValue
            } : null
        };

        var runner = EnsureTimerRunner();
        runner.Upsert(copy);
        // 副本沿用原定时的自定义图标
        CustomIconStore.Copy(CustomIconStore.TimerScope, source.Id, CustomIconStore.TimerScope, copy.Id);
        RebuildTimerCards();
        Log($"已新建定时副本「{copy.DisplayName}」（默认暂停）");
    }

    private static HomeTimerAction CloneTimerAction(HomeTimerAction a) => new()
    {
        Type = a.Type,
        DelaySeconds = a.DelaySeconds,
        SceneId = a.SceneId,
        SceneName = a.SceneName,
        Did = a.Did,
        DeviceName = a.DeviceName,
        Siid = a.Siid,
        Piid = a.Piid,
        PropName = a.PropName,
        Unit = a.Unit,
        KeyName = a.KeyName,
        Kind = a.Kind,
        BoolValue = a.BoolValue,
        NumValue = a.NumValue,
        TextValue = a.TextValue,
        OptionValue = a.OptionValue,
        OptionLabel = a.OptionLabel
    };

    /// <summary>定时卡右键「删除」：先交给主窗口弹强确认弹窗，确认后才真的删。</summary>
    [RelayCommand]
    private void DeleteTimerFromCard(TimerCardItem? card)
    {
        if (card == null) return;

        var timer = card.Timer;
        var isLinkage = timer.Mode == HomeTimerMode.Condition;
        var confirm = new ConfirmDeleteVm(isLinkage ? "删除联动" : "删除定时", card.Name,
            isLinkage ? "本机联动" : "本机定时任务", new[]
        {
            isLinkage ? "删除后条件满足也不会再执行" : "删除后这个定时不会再执行",
            "删除后无法恢复，需要重新创建"
        });
        DeleteConfirmRequested?.Invoke(this, new ConfirmDeleteRequest(confirm, () =>
        {
            DeleteTimerFromEditor(timer);
            return System.Threading.Tasks.Task.CompletedTask;
        }));
    }

    [RelayCommand]
    private void ToggleTimer(TimerCardItem? card)
    {
        if (card == null) return;

        var runner = EnsureTimerRunner();
        var timer = card.Timer;
        if (!runner.Toggle(timer, DateTimeOffset.Now)) return;

        ResetLinkageBaseline(timer.Id);
        RebuildTimerCards();
    }

    private void OpenTimerEditor(HomeTimer? existing, bool presetCondition = false)
    {
        TimerEditor = new TimerEditorVm(this, existing, SaveTimerFromEditor, DeleteTimerFromEditor, presetCondition);
        TimerEditorOpened?.Invoke(this, EventArgs.Empty);
    }

    private void SaveTimerFromEditor(HomeTimer timer)
    {
        var runner = EnsureTimerRunner();
        runner.Upsert(timer);
        ResetLinkageBaseline(timer.Id);
        RebuildTimerCards();
        Log(timer.Mode == HomeTimerMode.Condition
            ? $"已保存联动「{timer.DisplayName}」：{HomeTimerSchedule.DescribeSchedule(timer)}"
            : $"已保存定时「{timer.DisplayName}」：{HomeTimerSchedule.DescribeSchedule(timer)}，{HomeTimerSchedule.DescribeStatus(timer, DateTimeOffset.Now)}");
    }

    private void DeleteTimerFromEditor(HomeTimer timer)
    {
        var runner = EnsureTimerRunner();
        runner.Remove(timer);
        CustomIconStore.Clear(CustomIconStore.TimerScope, timer.Id);
        ResetLinkageBaseline(timer.Id);
        RebuildTimerCards();
        Log(timer.Mode == HomeTimerMode.Condition
            ? $"已删除联动「{timer.DisplayName}」"
            : $"已删除定时「{timer.DisplayName}」");
    }
}
