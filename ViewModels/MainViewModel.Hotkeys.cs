// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.DeviceState;
using MiHomeHub.Services.ThirdParty;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 全局快捷键：录制组合键 → 绑定一串控制卡片，由 <see cref="GlobalHotkeyService"/>
/// 的键盘钩子全局触发。绑定存在 hotkeys.json，钩子在窗口收起进托盘后依然工作。
/// 一条快捷键可以放多张控制卡片（关灯 / 开灯 / 执行场景 / 关自动化），按下后按列表顺序逐条执行。
/// </summary>
public partial class MainViewModel : ObservableObject
{
    /// <summary>录制按钮的默认文案。</summary>
    private const string RecordHintText = "点击录制，再按下组合键（可 F1 + 任意键）";
    private const string EmptyKeyText = "未设置";

    private readonly List<HotkeyBinding> _hotkeyBindings = new();

    /// <summary>
    /// 退出登录时上个账号还按在手上的设备 / 场景快捷键：界面和数据都不再显示它们，
    /// 但组合键继续占着监听，按下去只提示「没有设备」，不会静默没反应；下次登录换成新账号的绑定。
    /// </summary>
    private readonly List<HotkeyBinding> _ghostHotkeyBindings = new();
    private HotkeyCombo _hotkeyDraftCombo = default;

    /// <summary>编辑的是哪条绑定：null = 新建；非空 = 更新这条。</summary>
    private string? _editingHotkeyId;

    /// <summary>编辑弹窗自己挂上：保存成功 / 取消时由 VM 通知关窗。</summary>
    public Action? CloseHotkeyEditorRequested { get; set; }

    /// <summary>启动装载期：把持久化值写回属性时不要触发保存 / 写日志。</summary>
    private bool _hotkeyLoading;

    /// <summary>已绑定的快捷键行（顺序即绑定先后）。</summary>
    public ObservableCollection<HotkeyItemVm> HotkeyItems { get; } = new();

    /// <summary>用户自己建的快捷键（页面上「自定义」一组）。</summary>
    public ObservableCollection<HotkeyItemVm> CustomHotkeyItems { get; } = new();

    /// <summary>启动时自动补进来的系统入口卡（页面上「系统内置」一组）。</summary>
    public ObservableCollection<HotkeyItemVm> BuiltinHotkeyItems { get; } = new();

    /// <summary>编辑卡里的控制卡片：顺序即执行顺序。</summary>
    public ObservableCollection<HotkeyDraftStepVm> HotkeyDraftSteps { get; } = new();

    /// <summary>全局快捷键总开关。</summary>
    [ObservableProperty] private bool _hotkeysEnabled = true;

    /// <summary>键盘钩子/tap 是否在监听：装不上时整页给一条警示。</summary>
    [ObservableProperty] private bool _hotkeyHookAvailable = true;

    /// <summary>新增快捷键编辑卡是否展开。</summary>
    [ObservableProperty] private bool _isHotkeyEditorOpen;

    /// <summary>编辑弹窗标题：新建 / 编辑。</summary>
    [ObservableProperty] private string _hotkeyEditorTitle = "新建快捷键";

    /// <summary>弹窗头部标题输入框：保存后成为列表卡片名称；默认取第一个加入的目标名。</summary>
    [ObservableProperty] private string _hotkeyDraftTitle = "";

    /// <summary>正在编辑内置系统入口：标题只读，执行步骤整块不显示。</summary>
    [ObservableProperty] private bool _isEditingBuiltinHotkey;

    [ObservableProperty] private string _hotkeyDraftKeyText = EmptyKeyText;
    [ObservableProperty] private bool _isRecordingHotkey;

    /// <summary>编辑卡里的提示行（错误 / 成功都用同一行，靠颜色区分）。</summary>
    [ObservableProperty] private string _hotkeyHint = "";
    [ObservableProperty] private bool _hotkeyHintIsError;
    [ObservableProperty] private bool _hasHotkeyHint;

    /// <summary>最近一次触发的反馈。</summary>
    [ObservableProperty] private string _hotkeyLastText = "";
    [ObservableProperty] private bool _hasHotkeyLast;

    [ObservableProperty] private bool _hasHotkeys;

    /// <summary>列表标题 / 状态卡里的计数：只算真正录了组合键且当前可见的，内置空卡与开发功能卡不计入。</summary>
    public string HotkeyCountText => $"{_hotkeyBindings.Count(b => b.VirtualKey > 0 && IsHotkeyBindingVisible(b))} 个组合键";

    public bool HasCustomHotkeys => CustomHotkeyItems.Count > 0;

    public string CustomHotkeyCountText => $"{CustomHotkeyItems.Count} 个";

    public string BuiltinHotkeyCountText => $"{BuiltinHotkeyItems.Count} 个";

    /// <summary>录制区那行说明：修饰键按平台写法（macOS 是 Cmd / Option）。</summary>
    public string HotkeyModifierHintText => IsMacOsPlatform
        ? "支持 Ctrl / Option / Shift / Cmd + 任意键，或 F1–F24"
        : "支持 Ctrl / Alt / Shift / Win + 任意键，或 F1–F24";

    /// <summary>右栏「运行状态」里的监听状态。</summary>
    public string HotkeyHookStateText => HotkeyHookAvailable
        ? (IsMacOsPlatform ? "监听中" : "已就绪")
        : (IsMacOsPlatform ? "未监听" : "未安装");

    partial void OnHotkeyHookAvailableChanged(bool value) => OnPropertyChanged(nameof(HotkeyHookStateText));

    // ===== 编辑卡里的控制卡片 =====

    public bool HasHotkeyDraftSteps => HotkeyDraftSteps.Count > 0;

    public string HotkeyDraftStepCountText => $"{HotkeyDraftSteps.Count} 张卡片";

    /// <summary>卡片列表下方的一行说明。</summary>
    public string HotkeyDraftStepMeta => HotkeyDraftSteps.Count == 0
        ? ""
        : $"共 {HotkeyDraftSteps.Count} 步 · 从上到下依次执行";

    /// <summary>设备、场景与内置系统入口总有可绑的候选。</summary>
    public bool HasNoHotkeyTarget => false;

    /// <summary>启动时装载绑定、挂事件并安装钩子。由构造函数末尾调用。</summary>
    private void InitHotkeys()
    {
        var data = HotkeyStore.Load();
        _hotkeyBindings.AddRange(data.Items);
        EnsureBuiltinHotkeyCards();
        // 构造期还没有绑定，直接经由属性写回（装载期内不落盘、不写日志）
        _hotkeyLoading = true;
        HotkeysEnabled = data.Enabled;
        _hotkeyLoading = false;
        // 旧落盘内置卡改名后就地落盘，避免配置文件里一直留着旧名字
        HotkeyStore.Save(HotkeysEnabled, _hotkeyBindings.Where(b => b.VirtualKey > 0));

        GlobalHotkeyService.Triggered += OnHotkeyTriggered;
        GlobalHotkeyService.Released += OnHotkeyReleased;
        GlobalHotkeyService.Captured += OnHotkeyCaptured;
        GlobalHotkeyService.CaptureProgress += OnHotkeyCaptureProgress;
        GlobalHotkeyService.CaptureCancelled += OnHotkeyCaptureCancelled;
        GlobalHotkeyService.Initialize(data.Enabled, _hotkeyBindings.Where(IsHotkeyBindingVisible).ToList());

        // 键盘钩子推迟到界面空闲才装（否则启动那几秒整机按键都要先等本进程 UI 线程）。
        // 这里不改 HotkeyHookAvailable：装完由 SyncHotkeyHookState 按真实结果校准。
        DesktopLog.Write($"hotkeys loaded → {_hotkeyBindings.Count} binding(s), enabled={data.Enabled}");
        RebuildHotkeyItems();
    }

    /// <summary>切号 / 退出：换成当前账号的快捷键表；未登录时只留系统内置卡，上个账号的设备绑定转为幽灵占位。</summary>
    private void ReloadHotkeysForAccount()
    {
        if (AccountScopedData.HasAccount)
        {
            // 换账号后旧账号的幽灵绑定不再保留，避免按到上一个账号的组合键
            _ghostHotkeyBindings.Clear();
        }
        else
        {
            // 退出登录：把刚清掉的设备 / 场景绑定记下来，继续占着组合键，按了提示「没有设备」
            foreach (var binding in _hotkeyBindings)
            {
                if (binding.VirtualKey <= 0 || !binding.Enabled) continue;
                if (!binding.Steps.Any(s => s.Type != HotkeyTargetType.System)) continue;
                if (_ghostHotkeyBindings.Any(g =>
                        g.VirtualKey == binding.VirtualKey && (HotkeyModifier)g.Modifiers == (HotkeyModifier)binding.Modifiers)) continue;
                _ghostHotkeyBindings.Add(binding);
            }
        }

        _hotkeyBindings.Clear();
        var data = HotkeyStore.Load();
        _hotkeyBindings.AddRange(data.Items);
        EnsureBuiltinHotkeyCards();

        _hotkeyLoading = true;
        HotkeysEnabled = data.Enabled;
        _hotkeyLoading = false;

        IsHotkeyEditorOpen = false;
        GlobalHotkeyService.SetBindings(HotkeysEnabled, LiveHotkeyBindings());
        SyncHotkeyHookState();
        RebuildHotkeyItems();
        RefreshVoiceHotkeyHint();
        HotkeyStore.Save(HotkeysEnabled, _hotkeyBindings.Where(b => b.VirtualKey > 0));
        OnPropertyChanged(nameof(HotkeyCountText));
        OnPropertyChanged(nameof(HasHotkeys));
    }

    /// <summary>交给钩子的绑定：当前账号可见的绑定 + 未登录时占位的旧设备绑定（同组合键去重）。</summary>
    private List<HotkeyBinding> LiveHotkeyBindings()
    {
        var live = _hotkeyBindings.Where(IsHotkeyBindingVisible).ToList();
        if (AccountScopedData.HasAccount) return live;
        foreach (var ghost in _ghostHotkeyBindings)
        {
            if (!IsHotkeyBindingVisible(ghost)) continue;
            if (live.Any(b => b.VirtualKey == ghost.VirtualKey && (HotkeyModifier)b.Modifiers == (HotkeyModifier)ghost.Modifiers)) continue;
            live.Add(ghost);
        }
        return live;
    }

    /// <summary>
    /// 内置系统入口直接以卡片形式进列表：主界面 / 托盘菜单 / 监控大屏 / 小爱同学 / 小爱管家各一张，
    /// 每张自带一组默认组合键并默认启用，开箱即可按；用户改键后按改过的走。
    /// 已经有绑定覆盖了这个入口（不管是内置卡还是自己建的组合）就不再补一张；
    /// 默认组合键已被别的绑定占用时这张卡先留空，由用户自己录。
    /// </summary>
    private void EnsureBuiltinHotkeyCards()
    {
        foreach (var entry in HotkeySystemEntries.Available)
        {
            var exists = _hotkeyBindings.Any(b =>
                b.Steps.Any(s => s.Type == HotkeyTargetType.System && s.Id == entry.Id));
            if (exists)
            {
                // 内置入口改过名（旧落盘卡片还带着旧标题）：同步成当前名字，免得列表里一直显示旧称
                if (entry.Id == HotkeySystemEntries.VoiceInput
                    && _hotkeyBindings.FirstOrDefault(b => b.Id == BuiltinHotkeyId(entry.Id)) is { } stale)
                {
                    if (stale.Title == "语音输入法") stale.Title = entry.Name;
                    foreach (var step in stale.Steps)
                    {
                        if (step.Type == HotkeyTargetType.System && step.Id == entry.Id && step.Name == "语音输入法")
                            step.Name = entry.Name;
                    }
                }
                continue;
            }

            var comboFree = entry.DefaultVirtualKey > 0
                && !_hotkeyBindings.Any(b => b.VirtualKey == entry.DefaultVirtualKey
                                             && (HotkeyModifier)b.Modifiers == entry.DefaultModifiers);

            _hotkeyBindings.Add(new HotkeyBinding
            {
                Id = BuiltinHotkeyId(entry.Id),
                Title = entry.Name,
                Steps =
                {
                    new HotkeyStep
                    {
                        Type = HotkeyTargetType.System,
                        Kind = HotkeyActionKind.OpenEntry,
                        Id = entry.Id,
                        Name = entry.Name,
                    },
                },
                Modifiers = comboFree ? (int)entry.DefaultModifiers : 0,
                VirtualKey = comboFree ? entry.DefaultVirtualKey : 0,
                Enabled = comboFree,
            });
        }
    }

    /// <summary>内置卡片的稳定 id：不落盘，重装 / 重启后还能认出是同一张。</summary>
    private static string BuiltinHotkeyId(string entryId) => "builtin:" + entryId;

    /// <summary>钩子安装完（或装失败）后同步界面状态；由 App 在空闲时安装完调用。</summary>
    public void SyncHotkeyHookState()
    {
        HotkeyHookAvailable = GlobalHotkeyService.Available;
        DesktopLog.Write($"hotkey hook ready={HotkeyHookAvailable} error={GlobalHotkeyService.LastRegistrationError ?? "-"}");
    }

    /// <summary>
    /// 注册失败时把原因摆到界面上（macOS 上最常见是组合已被别的程序占用）。
    /// 保存动作会清掉编辑弹窗里的提示，所以这条要放在保存之后再说。
    /// </summary>
    private void ReportHotkeyRegistrationError()
    {
        var error = GlobalHotkeyService.LastRegistrationError;
        if (string.IsNullOrEmpty(error)) return;
        ShowHint(error, true);
    }

    // ===== 页内交互 =====

    [RelayCommand]
    private void ToggleHotkeys() => HotkeysEnabled = !HotkeysEnabled;

    /// <summary>「智能」页头的快捷键入口：跳到快捷键控制区。</summary>
    [RelayCommand]
    private void OpenHotkeysPage() => SelectedNavIndex = 3;

    partial void OnHotkeysEnabledChanged(bool value)
    {
        if (_hotkeyLoading) return;
        GlobalHotkeyService.SetEnabled(value);
        PersistHotkeys();
        Log(value ? "全局快捷键已启用" : "全局快捷键已停用");
    }

    [RelayCommand]
    private void OpenHotkeyEditor() => BeginNewHotkey();

    /// <summary>打开「新建快捷键」弹窗前的状态准备（由视图在开窗前调用）。</summary>
    public void BeginNewHotkey()
    {
        _editingHotkeyId = null;
        IsEditingBuiltinHotkey = false;
        HotkeyEditorTitle = "新建快捷键";
        HotkeyDraftTitle = "";
        IsHotkeyEditorOpen = true;
        _hotkeyDraftCombo = default;
        HotkeyDraftKeyText = EmptyKeyText;
        HotkeyHint = "";
        HasHotkeyHint = false;
        IsRecordingHotkey = false;
        GlobalHotkeyService.EndCapture();
        ClearDraftSteps();
        // 场景 / 自动化清单可能还没拉过：先补一次，选择弹窗里才不会只剩设备
        if (!_scenesLoadedOnce && _client != null) _ = LoadScenesAsync();
    }

    /// <summary>打开「编辑快捷键」弹窗：把已有绑定的组合键与卡片灌进草稿。</summary>
    public void BeginEditHotkey(HotkeyItemVm item)
    {
        _editingHotkeyId = item.Binding.Id;
        IsEditingBuiltinHotkey = item.IsBuiltIn;
        HotkeyEditorTitle = "编辑快捷键";
        HotkeyDraftTitle = item.Binding.Title;
        IsHotkeyEditorOpen = true;
        HotkeyHint = "";
        HasHotkeyHint = false;
        IsRecordingHotkey = false;
        GlobalHotkeyService.EndCapture();

        _hotkeyDraftCombo = new HotkeyCombo((HotkeyModifier)item.Binding.Modifiers, item.Binding.VirtualKey);
        HotkeyDraftKeyText = _hotkeyDraftCombo.IsEmpty ? EmptyKeyText : HotkeyKeyMap.Describe(_hotkeyDraftCombo);

        ClearDraftSteps();
        foreach (var step in item.Binding.Steps)
        {
            var row = HotkeyDraftStepVm.Create(step.Type, step.Id, step.Name, step.Kind);
            AttachDraftStep(row);
            HotkeyDraftSteps.Add(row);
        }

        ReindexDraftSteps();
        RefreshDraftStepDetails();
        if (!_scenesLoadedOnce && _client != null) _ = LoadScenesAsync();
    }

    /// <summary>保存 / 取消后把编辑态清干净（弹窗由 <see cref="CloseHotkeyEditorRequested"/> 关掉）。</summary>
    private void ResetHotkeyEditor()
    {
        _editingHotkeyId = null;
        IsEditingBuiltinHotkey = false;
        IsHotkeyEditorOpen = false;
        IsRecordingHotkey = false;
        HotkeyDraftTitle = "";
        GlobalHotkeyService.EndCapture();
        _hotkeyDraftCombo = default;
        HotkeyDraftKeyText = EmptyKeyText;
        HotkeyHint = "";
        HasHotkeyHint = false;
        ClearDraftSteps();
    }

    [RelayCommand]
    private void CancelHotkeyEditor()
    {
        ResetHotkeyEditor();
        // 注册失败的原因要在 ResetHotkeyEditor 清掉提示之后再说，否则会被清掉
        ReportHotkeyRegistrationError();
        CloseHotkeyEditorRequested?.Invoke();
    }

    [RelayCommand]
    private void ClearHotkeyDraftSteps() => ClearDraftSteps();

    private void ClearDraftSteps()
    {
        HotkeyDraftSteps.Clear();
        ReindexDraftSteps();
    }

    /// <summary>给弹窗备候选：可控设备（按房间序）+ 手动场景，并带上已选的 id 顺序。</summary>
    public HotkeyTargetPickerRequest BuildHotkeyTargetPickerRequest() => new()
    {
        Devices = HotkeyPickerDevices(),
        SceneCandidates = SceneItems.ToList(),
        SelectedIds = HotkeyDraftSteps.Select(s => s.Id).ToList(),
    };

    /// <summary>
    /// 快捷键的可选设备：按卡片列 —— 按键独立后多键开关的每一路都能单独挂到快捷键上；
    /// 不在卡片清单里的设备（并组让位的灯、被隐藏的开关、多键拆出来的虚拟子键除外）也补进来，
    /// 不因为主列表的合并规则凭空少一批可挂目标。
    /// </summary>
    private List<MijiaDevice> HotkeyPickerDevices()
    {
        var seen = new HashSet<string>(_cardDevices.Select(d => d.CardKey), StringComparer.Ordinal);
        var devices = new List<MijiaDevice>(_cardDevices);
        foreach (var d in _allDevices)
        {
            if (d.IsSplitChild || string.IsNullOrEmpty(d.Did)) continue;
            if (seen.Add(d.CardKey)) devices.Add(d);
        }

        return OrderDevices(devices.Where(d => d.IsControllable)).ToList();
    }

    /// <summary>
    /// 弹窗确认后把选中的目标并回卡片列表：已在列表里的保留原来选的动作与对象，
    /// 新勾进来的按默认动作追加，取消勾选的移除；顺序按弹窗里的勾选顺序。
    /// 弹窗不再提供自动化，草稿里已有的自动化卡片原样保留（按原位置插回）。
    /// </summary>
    public void ApplyHotkeyTargetPickerResult(IReadOnlyList<HotkeyStep> picked)
    {
        var existing = new Dictionary<string, HotkeyDraftStepVm>();
        foreach (var s in HotkeyDraftSteps) existing[StepKey(s.Type, s.Id)] = s;

        var pickedKeys = new HashSet<string>();
        foreach (var p in picked) pickedKeys.Add(StepKey(p.Type, p.Id));

        // 自动化不在候选里；按键独立后旧绑定里按整机 did 存的开关也不在候选里 ——
        // 这一轮收不到它们的勾选项，但直接丢掉用户已有的卡片是不行的，原样保留
        var candidateKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in HotkeyPickerDevices())
            candidateKeys.Add(StepKey(HotkeyTargetType.Device, d.CardKey));
        foreach (var s in SceneItems)
            candidateKeys.Add(StepKey(HotkeyTargetType.Scene, s.Scene.SceneId));
        foreach (var e in HotkeySystemEntries.Available)
            candidateKeys.Add(StepKey(HotkeyTargetType.System, e.Id));

        var carried = HotkeyDraftSteps
            .Where(s => !pickedKeys.Contains(StepKey(s.Type, s.Id))
                        && !candidateKeys.Contains(StepKey(s.Type, s.Id)))
            .ToList();

        var ordered = new List<HotkeyDraftStepVm>();
        foreach (var p in picked)
        {
            var key = StepKey(p.Type, p.Id);
            if (existing.TryGetValue(key, out var keep))
            {
                keep.Name = p.Name;
                ordered.Add(keep);
            }
            else
            {
                var created = HotkeyDraftStepVm.Create(p.Type, p.Id, p.Name, p.Kind);
                AttachDraftStep(created);
                ordered.Add(created);
            }
        }

        // 按原草稿位置插回，尽量不打乱用户排好的顺序
        foreach (var c in carried)
            ordered.Insert(Math.Min(HotkeyDraftSteps.IndexOf(c), ordered.Count), c);

        HotkeyDraftSteps.Clear();
        foreach (var s in ordered) HotkeyDraftSteps.Add(s);

        ReindexDraftSteps();
        // 还没手填标题时，默认拿第一个加入的目标当标题（通常就是第一盏灯）
        if (string.IsNullOrWhiteSpace(HotkeyDraftTitle) && ordered.Count > 0)
            HotkeyDraftTitle = ordered[0].Name;
        RefreshDraftStepDetails();
        HotkeyHint = "";
        HasHotkeyHint = false;
    }

    private static string StepKey(HotkeyTargetType type, string id) => $"{type}:{id}";

    private void AttachDraftStep(HotkeyDraftStepVm step)
    {
        step.RemoveRequested = RemoveDraftStep;
        step.MoveUpRequested = MoveDraftStepUp;
        step.MoveDownRequested = MoveDraftStepDown;
    }

    private void RemoveDraftStep(HotkeyDraftStepVm step)
    {
        HotkeyDraftSteps.Remove(step);
        ReindexDraftSteps();
    }

    private void MoveDraftStepUp(HotkeyDraftStepVm step)
    {
        var index = HotkeyDraftSteps.IndexOf(step);
        if (index <= 0) return;
        HotkeyDraftSteps.Move(index, index - 1);
        ReindexDraftSteps();
    }

    private void MoveDraftStepDown(HotkeyDraftStepVm step)
    {
        var index = HotkeyDraftSteps.IndexOf(step);
        if (index < 0 || index >= HotkeyDraftSteps.Count - 1) return;
        HotkeyDraftSteps.Move(index, index + 1);
        ReindexDraftSteps();
    }

    /// <summary>拖拽排序落点：把第 from 张卡插到第 to 位（视图按落点算好目标下标后调用）。</summary>
    public void MoveHotkeyDraftStep(int from, int to)
    {
        if (from < 0 || from >= HotkeyDraftSteps.Count) return;
        if (to < 0) to = 0;
        if (to >= HotkeyDraftSteps.Count) to = HotkeyDraftSteps.Count - 1;
        if (from == to) return;
        HotkeyDraftSteps.Move(from, to);
        ReindexDraftSteps();
    }

    private void ReindexDraftSteps()
    {
        for (var i = 0; i < HotkeyDraftSteps.Count; i++)
        {
            HotkeyDraftSteps[i].CanMoveUp = i > 0;
            HotkeyDraftSteps[i].CanMoveDown = i < HotkeyDraftSteps.Count - 1;
        }

        OnPropertyChanged(nameof(HasHotkeyDraftSteps));
        OnPropertyChanged(nameof(HotkeyDraftStepCountText));
        OnPropertyChanged(nameof(HotkeyDraftStepMeta));
    }

    /// <summary>卡片副标题跟着设备开关态 / 自动化启停态刷新。</summary>
    private void RefreshDraftStepDetails()
    {
        foreach (var step in HotkeyDraftSteps)
        {
            switch (step.Type)
            {
                case HotkeyTargetType.Device:
                {
                    var device = FindHotkeyDevice(step.Id);
                    step.DeviceIcon = device?.Icon;
                    step.Detail = device == null
                        ? "当前家庭里找不到这台设备"
                        : !device.IsOnline
                            ? $"{device.RoomName} · 离线"
                            : $"{device.RoomName} · 现在{device.IsOn switch { true => "开着", false => "关着" }}";
                    break;
                }
                case HotkeyTargetType.Scene:
                    step.Detail = "手动场景";
                    break;
                case HotkeyTargetType.System:
                    step.Detail = HotkeySystemEntries.Find(step.Id)?.Detail ?? "内置系统入口";
                    break;
                default:
                {
                    var scene = _scenes.FirstOrDefault(s => s.SceneId == step.Id);
                    step.Detail = scene == null
                        ? "自动化未加载"
                        : $"自动化 · 现在{(scene.Enable ? "开启" : "关闭")}";
                    break;
                }
            }
        }
    }

    [RelayCommand]
    private void BeginRecordHotkey()
    {
        // 录制并不强依赖全局监听：全局收不到时（macOS 缺辅助功能权限）还能在本窗口里录。
        // 所以这里不是硬拦，而是尽力把全局监听装上，装不上就退成窗口内录制并说清楚。
        var globalReady = GlobalHotkeyService.EnsureCaptureReady();

        IsRecordingHotkey = true;
        HotkeyDraftKeyText = "请按下组合键…（Esc 取消）";
        HotkeyHint = "";
        HasHotkeyHint = false;
        // 录制期间整段键盘事件都不会传到前台程序
        GlobalHotkeyService.BeginCapture();

        if (globalReady)
        {
            HotkeyHookAvailable = GlobalHotkeyService.Available;
            return;
        }

        ShowHint(IsMacOsPlatform
            ? "全局按键监听不可用（需要「系统设置 → 隐私与安全性 → 辅助功能」授权），已改为在窗口内录制：直接在本窗口按下组合键即可"
            : "键盘钩子未安装，已改为在窗口内录制：直接在本窗口按下组合键即可", true);
    }

    [RelayCommand]
    private void CancelRecordHotkey()
    {
        GlobalHotkeyService.EndCapture();
        IsRecordingHotkey = false;
        HotkeyHookAvailable = GlobalHotkeyService.Available;
        HotkeyDraftKeyText = _hotkeyDraftCombo.IsEmpty
            ? EmptyKeyText
            : HotkeyKeyMap.Describe(_hotkeyDraftCombo);
    }

    /// <summary>
    /// 窗口内兜底录制：全局钩子被安全软件挡掉时，前台窗口仍能收到按键，
    /// 由 HotkeysView 的预览 KeyDown 转成组合键后走这里（与钩子回调同一套校验）。
    /// </summary>
    public void ApplyCapturedHotkey(HotkeyCombo combo)
    {
        if (!IsRecordingHotkey) return;
        OnHotkeyCaptured(combo);
    }

    private void OnHotkeyCaptureProgress(HotkeyModifier modifiers) => PreviewCaptureModifiers(modifiers);

    /// <summary>录制进行中刷新「已按下的键」文案（钩子事件与窗口兜底共用）。</summary>
    public void PreviewCaptureModifiers(HotkeyModifier modifiers)
    {
        if (!IsRecordingHotkey) return;
        HotkeyDraftKeyText = HotkeyKeyMap.DescribePending(modifiers);
    }

    private void OnHotkeyCaptured(HotkeyCombo combo)
    {
        IsRecordingHotkey = false;
        // 录制期间可能临时装上监听，录完没有绑定时又会释放：状态跟着实际走。
        HotkeyHookAvailable = GlobalHotkeyService.Available;
        if (combo.IsEmpty) return;

        var text = HotkeyKeyMap.Describe(combo);

        // 单键只放行 F1–F24：字母/数字单键会吞掉正常输入
        if (combo.Modifiers == HotkeyModifier.None && !HotkeyKeyMap.IsFunctionKey(combo.VirtualKey))
        {
            _hotkeyDraftCombo = default;
            HotkeyDraftKeyText = EmptyKeyText;
            ShowHint($"{text} 是单键，会拦截正常输入：请加 {HotkeyKeyMap.ModifierName(HotkeyModifier.Ctrl)} / {HotkeyKeyMap.ModifierName(HotkeyModifier.Alt)} / {HotkeyKeyMap.ModifierName(HotkeyModifier.Shift)} / {HotkeyKeyMap.ModifierName(HotkeyModifier.Win)}，或改用 F1–F24 / Fn", true);
            return;
        }

        if (FindConflict(combo, _editingHotkeyId) is { } conflict)
        {
            _hotkeyDraftCombo = default;
            HotkeyDraftKeyText = EmptyKeyText;
            ShowHint($"{text} 已被「{StepsLabel(conflict.Steps)}」占用，换一个组合键", true);
            return;
        }

        _hotkeyDraftCombo = combo;
        HotkeyDraftKeyText = text;
        ShowHint($"已录制 {text}，点「保存」完成绑定", false);
    }

    private void OnHotkeyCaptureCancelled()
    {
        IsRecordingHotkey = false;
        HotkeyHookAvailable = GlobalHotkeyService.Available;
        HotkeyDraftKeyText = _hotkeyDraftCombo.IsEmpty
            ? EmptyKeyText
            : HotkeyKeyMap.Describe(_hotkeyDraftCombo);
    }

    [RelayCommand]
    private void SaveHotkey()
    {
        if (_hotkeyDraftCombo.IsEmpty)
        {
            ShowHint("先录制一个组合键", true);
            return;
        }

        if (HotkeyDraftSteps.Count == 0)
        {
            ShowHint("先点「选择目标」加几张控制卡片", true);
            return;
        }

        if (FindConflict(_hotkeyDraftCombo, _editingHotkeyId) is { } conflict)
        {
            ShowHint($"该组合键已被「{StepsLabel(conflict.Steps)}」占用", true);
            return;
        }

        var steps = HotkeyDraftSteps
            .Select(s => new HotkeyStep { Type = s.Type, Kind = s.Kind, Id = s.Id, Name = s.Name })
            .ToList();

        var comboText = HotkeyKeyMap.Describe(_hotkeyDraftCombo);
        var label = StepsLabel(steps);
        var title = string.IsNullOrWhiteSpace(HotkeyDraftTitle)
            ? (steps.Count > 0 ? steps[0].Name : "快捷键")
            : HotkeyDraftTitle.Trim();

        if (_editingHotkeyId is { } editId
            && _hotkeyBindings.FirstOrDefault(b => b.Id == editId) is { } existing)
        {
            // 内置空卡第一次录上组合键：自动打开，否则保存完还要再手动拨一次开关
            var wasUnbound = existing.VirtualKey <= 0;

            // 编辑已绑定：只换组合键与卡片，启用 / 停用状态保持不变
            existing.Steps = steps;
            existing.Title = title;
            existing.Modifiers = (int)_hotkeyDraftCombo.Modifiers;
            existing.VirtualKey = _hotkeyDraftCombo.VirtualKey;
            if (wasUnbound) existing.Enabled = true;
            PersistHotkeys();
            RebuildHotkeyItems();
            Log($"更新全局快捷键 {comboText} → {steps.Count} 步「{label}」");
            SetLast($"已更新 {comboText}：{steps.Count} 步「{label}」");
        }
        else
        {
            var binding = new HotkeyBinding
            {
                Id = Guid.NewGuid().ToString("N"),
                Title = title,
                Steps = steps,
                Modifiers = (int)_hotkeyDraftCombo.Modifiers,
                VirtualKey = _hotkeyDraftCombo.VirtualKey,
                Enabled = true,
            };

            _hotkeyBindings.Add(binding);
            PersistHotkeys();
            RebuildHotkeyItems();
            Log($"新增全局快捷键 {comboText} → {steps.Count} 步「{label}」");
            SetLast($"已绑定 {comboText}：{steps.Count} 步「{label}」");
        }

        ResetHotkeyEditor();
        CloseHotkeyEditorRequested?.Invoke();

        // 注册失败的原因要在 ResetHotkeyEditor 清掉提示之后再说，否则会被清掉
        ReportHotkeyRegistrationError();
    }

    /// <summary>用户已在强确认弹窗里确认：真正删除这条快捷键（内置卡片常驻列表，不提供删除）。</summary>
    public void RemoveHotkey(HotkeyItemVm item)
    {
        if (item.IsBuiltIn) return;
        var b = item.Binding;
        _hotkeyBindings.RemoveAll(x => x.Id == b.Id);
        PersistHotkeys();
        RebuildHotkeyItems();
        Log($"已删除全局快捷键 {item.ComboText}（{StepsLabel(b.Steps)}）");
        ReportHotkeyRegistrationError();
    }

    [RelayCommand]
    private void ToggleHotkeyEnabled(HotkeyItemVm? item)
    {
        if (item == null) return;
        // 没录组合键的内置卡片不能「启用」：先编辑录制，保存时自动打开
        if (item.Binding.VirtualKey <= 0) return;
        item.IsEnabled = !item.IsEnabled;
        item.Binding.Enabled = item.IsEnabled;
        PersistHotkeys();
        Log($"快捷键 {item.ComboText} 已{(item.IsEnabled ? "启用" : "停用")}");
        ReportHotkeyRegistrationError();
    }

    /// <summary>同组合键只允许一条；编辑时排除自己。</summary>
    private HotkeyBinding? FindConflict(HotkeyCombo combo, string? exceptId = null) =>
        _hotkeyBindings.FirstOrDefault(b => b.Id != exceptId
                                            && b.VirtualKey == combo.VirtualKey
                                            && (HotkeyModifier)b.Modifiers == combo.Modifiers);

    /// <summary>改完绑定要同步给钩子：它在启动时拷了一份快照，不重新下发的话新增/删除不会生效。</summary>
    private void PersistHotkeys()
    {
        GlobalHotkeyService.SetBindings(HotkeysEnabled, LiveHotkeyBindings());
        // 还没录组合键的内置卡片不落盘：它们每次启动自动补回，避免把空键写成脏数据
        HotkeyStore.Save(HotkeysEnabled, _hotkeyBindings.Where(b => b.VirtualKey > 0));

        // 下发完立刻按真实状态刷新界面：否则「保存成功」之后状态点还停在旧值，
        // 看起来就是「配好了却显示未监听」。
        SyncHotkeyHookState();
        RefreshVoiceHotkeyHint();
    }

    /// <summary>把「语音输入法」当前的组合键同步给小爱管家：输入框气泡与麦克风悬停提示据此标出快捷键。</summary>
    private void RefreshVoiceHotkeyHint()
    {
        var hint = "";
        if (DeveloperFeatures.Visible && HotkeysEnabled)
        {
            var binding = _hotkeyBindings.FirstOrDefault(b =>
                b.Enabled && b.VirtualKey > 0 && IsHotkeyBindingVisible(b) && IsVoiceInputBinding(b));
            if (binding is not null)
                hint = HotkeyKeyMap.Describe((HotkeyModifier)binding.Modifiers, binding.VirtualKey);
        }
        AiChat.SetVoiceHotkeyHint(hint);
        SetVoiceDictationHotkeyHint(hint);
    }

    /// <summary>只有「语音输入法」这一步的绑定：按下即开始收音，松开按按住时长 / 原先是否在听决定收尾。</summary>
    private static bool IsVoiceInputBinding(HotkeyBinding binding)
        => binding.Steps.Count == 1
           && binding.Steps[0].Type == HotkeyTargetType.System
           && binding.Steps[0].Id == HotkeySystemEntries.VoiceInput;

    private void ShowHint(string message, bool isError)
    {
        HotkeyHint = message;
        HotkeyHintIsError = isError;
        HasHotkeyHint = !string.IsNullOrEmpty(message);
    }

    private void SetLast(string message)
    {
        HotkeyLastText = message;
        HasHotkeyLast = !string.IsNullOrEmpty(message);
    }

    /// <summary>步骤名摘要：1 步直接用名字，多步「前两个 等 N 步」。</summary>
    private static string StepsLabel(IReadOnlyList<HotkeyStep> steps)
    {
        if (steps.Count == 0) return "（没有控制卡片）";
        if (steps.Count == 1) return steps[0].Name;

        var names = string.Join("、", steps.Take(2).Select(s => s.Name));
        return steps.Count > 2 ? $"{names} 等 {steps.Count} 步" : names;
    }

    // ===== 列表刷新 =====

    private void RebuildHotkeyItems()
    {
        HotkeyItems.Clear();
        CustomHotkeyItems.Clear();
        BuiltinHotkeyItems.Clear();
        foreach (var b in _hotkeyBindings)
        {
            // 开发模式关闭时，带小爱管家 / 第三方设备的绑定连同列表卡片一起藏掉，不占计数也不响应
            if (!IsHotkeyBindingVisible(b)) continue;
            var item = new HotkeyItemVm { Binding = b };
            ApplyHotkeyItem(item);
            HotkeyItems.Add(item);
            if (item.IsBuiltIn) BuiltinHotkeyItems.Add(item);
            else CustomHotkeyItems.Add(item);
        }

        SignalHotkeyCountChanged();
        RefreshVoiceHotkeyHint();
    }

    /// <summary>
    /// 设备 / 场景换代后只更新行内文本，不重建集合：常驻轮询每拍都会走到这里，
    /// Clear+Add 会让整页行控件反复创建。
    /// </summary>
    private void RefreshHotkeyViews()
    {
        foreach (var item in HotkeyItems) ApplyHotkeyItem(item);
        RefreshDraftStepDetails();
        OnPropertyChanged(nameof(HasNoHotkeyTarget));
    }

    private void ApplyHotkeyItem(HotkeyItemVm item)
    {
        var b = item.Binding;
        var resolved = ResolveHotkeyBinding(b);
        item.TargetText = resolved.Title;
        item.SubText = resolved.Meta;
        item.IsMissing = resolved.Missing > 0;
        item.MissingText = resolved.Missing == 0
            ? ""
            : resolved.Missing >= resolved.Total ? "不可用" : "部分不可用";
        item.ComboText = b.VirtualKey <= 0
            ? EmptyKeyText
            : HotkeyKeyMap.Describe((HotkeyModifier)b.Modifiers, b.VirtualKey);
        item.IsEnabled = b.Enabled;
    }

    private void SignalHotkeyCountChanged()
    {
        HasHotkeys = HotkeyItems.Count > 0;
        OnPropertyChanged(nameof(HotkeyCountText));
        OnPropertyChanged(nameof(HasCustomHotkeys));
        OnPropertyChanged(nameof(CustomHotkeyCountText));
        OnPropertyChanged(nameof(BuiltinHotkeyCountText));
    }

    private readonly struct HotkeyBindingInfo
    {
        public HotkeyBindingInfo(string title, string meta, int total, int missing)
        {
            Title = title;
            Meta = meta;
            Total = total;
            Missing = missing;
        }

        public string Title { get; }
        public string Meta { get; }
        public int Total { get; }
        public int Missing { get; }
    }

    private HotkeyBindingInfo ResolveHotkeyBinding(HotkeyBinding b)
    {
        var total = b.Steps.Count;
        var title = string.IsNullOrWhiteSpace(b.Title) ? StepsLabel(b.Steps) : b.Title;
        var missing = b.Steps.Count(IsStepTargetMissing);

        if (total == 1)
        {
            var step = b.Steps[0];
            return new HotkeyBindingInfo(title, SingleStepMeta(step), total, missing);
        }

        // 多步：按动作归类，给出「3 步 · 关闭 2 · 打开 1 · 执行 1」
        var summary = b.Steps
            .GroupBy(s => HotkeyKeyMap.ShortLabel(s.Kind))
            .Select(g => $"{g.Key} {g.Count()}");
        return new HotkeyBindingInfo(title, $"{total} 步 · {string.Join(" · ", summary)}", total, missing);
    }

    private bool IsStepTargetMissing(HotkeyStep step) => step.Type switch
    {
        HotkeyTargetType.System => false,
        HotkeyTargetType.Scene or HotkeyTargetType.Automation
            => _scenes.FirstOrDefault(s => s.SceneId == step.Id) == null,
        _ => FindHotkeyDevice(step.Id) == null,
    };

    private string SingleStepMeta(HotkeyStep step)
    {
        switch (step.Type)
        {
            case HotkeyTargetType.Device:
            {
                var device = FindHotkeyDevice(step.Id);
                if (device == null) return "当前家庭里没有这台设备";
                var state = !device.IsOnline ? "离线" : device.IsOn ? "开" : "关";
                return $"{HotkeyKeyMap.ShortLabel(step.Kind)}设备 · {device.RoomName} · {state}";
            }
            case HotkeyTargetType.Scene:
                return "执行 · 手动场景";
            case HotkeyTargetType.System:
                return step.Id == HotkeySystemEntries.VoiceInput ? "短按开关，长按说话" : "内置系统入口";
            default:
            {
                var scene = _scenes.FirstOrDefault(s => s.SceneId == step.Id);
                if (scene == null) return "自动化未加载，进入「智能」页后自动恢复";
                return $"{(scene.Enable ? "开启" : "关闭")}自动化 · 现在{(scene.Enable ? "已开启" : "已关闭")}";
            }
        }
    }

    /// <summary>一步控制是不是属于开发模式专属功能：关闭时小爱管家入口与第三方设备都不能留入口。</summary>
    private static bool IsDeveloperHiddenHotkeyStep(HotkeyStep step)
    {
        if (DeveloperFeatures.Visible) return false;
        if (step.Type == HotkeyTargetType.System) return !HotkeySystemEntries.IsAvailable(step.Id);
        if (step.Type == HotkeyTargetType.Device)
        {
            var did = MijiaDevice.TryParseChannelKey(step.Id, out var parentDid, out _) ? parentDid : step.Id;
            return ThirdPartyHub.Instance.Handles(did);
        }
        return false;
    }

    /// <summary>含有开发模式专属步骤的绑定：开发模式关闭时整条隐藏、不注册、不响应。</summary>
    private static bool IsHotkeyBindingVisible(HotkeyBinding binding)
        => !binding.Steps.Any(IsDeveloperHiddenHotkeyStep);

    /// <summary>
    /// 按卡片标识找设备实例：「did#siid」先认按键卡缓存，按键独立关着时退回父设备；
    /// 普通 did / 虚拟子设备 did（形如 parent.sN，TargetDid 也能命中）按原规则找。
    /// </summary>
    private MijiaDevice? FindHotkeyDevice(string key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        if (_channelCards.TryGetValue(key, out var channelCard)) return channelCard;

        var did = MijiaDevice.TryParseChannelKey(key, out var parentDid, out _) ? parentDid : key;
        return _allDevices.FirstOrDefault(d => d.Did == did || d.TargetDid == did);
    }

    // ===== 全局触发 =====

    private void OnHotkeyTriggered(HotkeyBinding binding) => _ = ExecuteHotkeyAsync(binding);

    // 长按判定的分界：松手时按住时长不到这个数算短按，语音输入法按「切换开关」处理
    private const int VoiceHotkeyHoldMs = 350;
    private long _voiceHotkeyDownAt;
    private bool _voiceHotkeyWasDictating;
    private bool _voiceHotkeyTargetPanel;

    private void OnHotkeyReleased(HotkeyBinding binding)
    {
        if (PrivacyLock.IsLocked || !IsHotkeyBindingVisible(binding)) return;
        if (!IsVoiceInputBinding(binding) || _voiceHotkeyDownAt == 0) return;

        var held = Environment.TickCount64 - _voiceHotkeyDownAt;
        _voiceHotkeyDownAt = 0;
        var wasDictating = _voiceHotkeyWasDictating;
        _voiceHotkeyWasDictating = false;
        var panel = _voiceHotkeyTargetPanel;

        // 短按 = 切换开关（按下时已开听，松手接着听，下一次短按才关）；
        // 长按 = 按住说话，到阈值后松手就结束；按下前本来就在听的，一松手就关掉
        var stop = wasDictating || held >= VoiceHotkeyHoldMs;
        DesktopLog.Write($"voice hotkey up held={held}ms wasDictating={wasDictating} panel={panel} stop={stop}");
        if (!stop) return;
        if (panel) _ = StopVoiceDictationAsync();
        else AiChat.EndHotkeyDictation();
    }

    /// <summary>语音输入法快捷键按下：小爱同学面板开着时开它的语音输入，别处一律拉起小爱管家；按下前已在听时只等松手收尾。</summary>
    private void HandleVoiceInputKeyDown()
    {
        if (!DeveloperEntriesVisible) return;
        var panelOpen = IsVoiceOpen || IsVoicePopupOpen;
        _voiceHotkeyDownAt = Environment.TickCount64;
        _voiceHotkeyTargetPanel = panelOpen;
        _voiceHotkeyWasDictating = panelOpen ? _voiceDictation is not null : AiChat.IsDictating;
        DesktopLog.Write($"voice hotkey down wasDictating={_voiceHotkeyWasDictating} panel={panelOpen}");
        if (_voiceHotkeyWasDictating) return;

        if (panelOpen)
        {
            _ = StartVoiceDictationAsync();
            return;
        }

        OpenAiChat();
        AiChat.BeginHotkeyDictation();
    }

    /// <summary>
    /// 按绑定里的步骤顺序逐条下发：设备立刻改本地态再走 <see cref="ToggleDeviceAsync"/>，
    /// 场景走 RunSceneAsync，自动化走 SetSceneEnabledAsync；结束时汇总成一行动作反馈。
    /// </summary>
    private async Task ExecuteHotkeyAsync(HotkeyBinding binding)
    {
        // 隐私锁定着：快捷键既能开界面也能直接控设备，一律不执行（连提示气泡都不弹），只弹密码窗
        if (PrivacyLock.IsLocked)
        {
            PrivacyLock.ShowPrompt();
            return;
        }
        if (!IsHotkeyBindingVisible(binding)) return;

        // 语音输入法要区分按下 / 松开：不走后面逐条下发的流程，也不弹快捷键提示气泡
        if (IsVoiceInputBinding(binding))
        {
            HandleVoiceInputKeyDown();
            return;
        }

        var combo = HotkeyKeyMap.Describe((HotkeyModifier)binding.Modifiers, binding.VirtualKey);
        var hotkeyName = string.IsNullOrWhiteSpace(binding.Title) ? StepsLabel(binding.Steps) : binding.Title;
        DesktopLog.Write($"hotkey triggered → {combo} steps={binding.Steps.Count}");

        if (_client == null || !IsLoggedIn)
        {
            // 内置系统入口（主界面 / 托盘 / 大屏 / 小爱同学 / 小爱管家）不依赖米家登录态：
            // 整条绑定全是系统入口时照样执行；带设备 / 场景 / 自动化的绑定统一提示没有设备。
            if (binding.Steps.Any(s => s.Type != HotkeyTargetType.System))
            {
                Log($"快捷键 {combo} 没有设备（未登录米家）");
                SetLast($"{combo} · 没有设备");
                HotkeyToast.Show($"{combo} · {hotkeyName}", "没有设备", HotkeyToastKind.Failed);
                return;
            }
        }

        if (binding.Steps.Count == 0)
        {
            SetLast($"{combo}：这条绑定没有控制卡片");
            HotkeyToast.Show($"{combo} · {hotkeyName}", "这条快捷键还没有控制卡片", HotkeyToastKind.Failed);
            return;
        }

        var total = binding.Steps.Count;
        var done = 0;
        var missing = 0;
        var offline = 0;
        var busy = 0;
        var failed = 0;
        var needReload = false;
        var deviceOrAutomationChanged = false;
        var sceneRan = false;
        string? singleDetail = null;
        string? singleToast = null;
        var singleKind = HotkeyToastKind.Done;

        foreach (var step in binding.Steps)
        {
            // 系统入口先执行、不要求登录；设备 / 场景 / 自动化在未登录时跳过这一步
            if (step.Type != HotkeyTargetType.System && (_client == null || !IsLoggedIn))
            {
                failed++;
                DesktopLog.Write($"快捷键 {combo}：尚未登录，跳过「{step.Name}」");
                continue;
            }

            switch (step.Type)
            {
                case HotkeyTargetType.Device:
                {
                    var device = FindHotkeyDevice(step.Id);
                    if (device == null)
                    {
                        missing++;
                        DesktopLog.Write($"快捷键 {combo}：当前家庭里找不到「{step.Name}」，跳过");
                        break;
                    }

                    if (!device.IsOnline)
                    {
                        offline++;
                        DesktopLog.Write($"快捷键 {combo}：{device.Name} 离线，跳过");
                        break;
                    }

                    // 正在下发时先不动本地态：ToggleDeviceAsync 会在 IsBusy 时直接返回
                    if (device.IsBusy)
                    {
                        busy++;
                        break;
                    }

                    // 「切换」必须按设备的真实状态取反：本地 IsOn 只是上一拍轮询 / 上次操作的快照，
                    // 中间在米家 App、语音或物理按键上被改过的话，拿旧值取反会发出一条和现状相同的指令，
                    // 看起来就是「按了快捷键，设备却没反应」。开 / 关是明确目标态，不需要先读。
                    if (step.Kind is HotkeyActionKind.ToggleDevice)
                    {
                        await RefreshHotkeyDeviceStateAsync(_client!, device);
                        // 回读要花一两百毫秒，期间别处可能又点了一下：别把没下发的算成已完成
                        if (device.IsBusy || device.Channels.Any(c => c.IsBusy))
                        {
                            busy++;
                            break;
                        }
                    }

                    var wantOn = step.Kind switch
                    {
                        HotkeyActionKind.DeviceOn => true,
                        HotkeyActionKind.DeviceOff => false,
                        _ => !device.IsOn,
                    };
                    device.IsOn = wantOn;
                    await ToggleDeviceAsync(device);
                    done++;
                    deviceOrAutomationChanged = true;
                    singleDetail = $"{device.CardName} · {(device.IsOn ? "开" : "关")}";
                    singleToast = device.CardName;
                    singleKind = device.IsOn ? HotkeyToastKind.On : HotkeyToastKind.Off;
                    DesktopLog.Write($"快捷键 {combo}：{device.Name} 已{(wantOn ? "开" : "关")}");
                    break;
                }

                case HotkeyTargetType.Scene:
                {
                    var scene = _scenes.FirstOrDefault(s => s.SceneId == step.Id);
                    if (scene == null)
                    {
                        missing++;
                        needReload = true;
                        DesktopLog.Write($"快捷键 {combo}：场景「{step.Name}」尚未加载，跳过");
                        break;
                    }

                    try
                    {
                        await _client!.RunSceneAsync(scene);
                        done++;
                        sceneRan = true;
                        singleDetail = $"场景「{scene.Name}」已执行";
                        singleToast = singleDetail;
                        singleKind = HotkeyToastKind.Done;
                        DesktopLog.Write($"快捷键 {combo}：场景「{scene.Name}」已执行");
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        DesktopLog.Write($"快捷键执行场景「{scene.Name}」失败：{ex.Message}");
                    }
                    break;
                }

                case HotkeyTargetType.System:
                {
                    var entry = HotkeySystemEntries.Find(step.Id);
                    if (entry == null)
                    {
                        missing++;
                        DesktopLog.Write($"快捷键 {combo}：系统入口「{step.Name}」不存在，跳过");
                        break;
                    }

                    SystemEntryHost.Open(entry.Id);
                    done++;
                    singleDetail = $"已打开{entry.Name}";
                    singleToast = singleDetail;
                    singleKind = HotkeyToastKind.Done;
                    DesktopLog.Write($"快捷键 {combo}：已打开系统入口「{entry.Name}」");
                    break;
                }

                default:
                {
                    var scene = _scenes.FirstOrDefault(s => s.SceneId == step.Id);
                    if (scene == null)
                    {
                        missing++;
                        needReload = true;
                        DesktopLog.Write($"快捷键 {combo}：自动化「{step.Name}」尚未加载，跳过");
                        break;
                    }

                    var want = step.Kind switch
                    {
                        HotkeyActionKind.AutomationOn => true,
                        HotkeyActionKind.AutomationOff => false,
                        _ => !scene.Enable,
                    };

                    _togglingScenes.Add(scene.SceneId);
                    try
                    {
                        await _client!.SetSceneEnabledAsync(scene, want);
                        scene.Enable = want;
                        foreach (var card in AutomationItems.Where(c => c.Scene.SceneId == scene.SceneId))
                            card.IsEnabled = want;
                        foreach (var card in DrawerAutomations.Where(c => c.Scene.SceneId == scene.SceneId))
                            card.IsEnabled = want;
                        done++;
                        deviceOrAutomationChanged = true;
                        singleDetail = $"自动化「{scene.Name}」已{(want ? "开启" : "关闭")}";
                        singleToast = $"自动化「{scene.Name}」";
                        singleKind = want ? HotkeyToastKind.On : HotkeyToastKind.Off;
                        DesktopLog.Write($"快捷键 {combo}：自动化「{scene.Name}」已{(want ? "开启" : "关闭")}");
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        DesktopLog.Write($"快捷键启停自动化「{scene.Name}」失败：{ex.Message}");
                    }
                    finally
                    {
                        _togglingScenes.Remove(scene.SceneId);
                    }
                    break;
                }
            }
        }

        if (deviceOrAutomationChanged)
        {
            RaiseSceneCounters();
            RefreshHotkeyViews();
        }
        if (sceneRan) await RefreshStatesQuietAsync();
        if (needReload && !_scenesLoadedOnce) _ = LoadScenesAsync();

        var tail = BuildStepTail(missing, offline, busy, failed);
        if (total == 1 && done == 1 && singleDetail != null && tail.Length == 0)
        {
            SetLast(singleDetail);
            Log($"快捷键 {combo} → {singleDetail}");
            HotkeyToast.Show($"{combo} · {hotkeyName}", singleToast ?? singleDetail, singleKind);
            return;
        }

        var summary = done == total
            ? $"{combo} · 已完成 {total} 步"
            : $"{combo} · 已完成 {done}/{total} 步{tail}";
        SetLast(summary);
        Log($"快捷键 {combo} → 完成 {done}/{total} 步{tail}");
        var multiKind = done == total
            ? HotkeyToastKind.Done
            : done == 0 ? HotkeyToastKind.Failed : HotkeyToastKind.Warn;
        HotkeyToast.Show($"{combo} · {hotkeyName}", done == total
            ? $"已按顺序执行 {total} 张控制卡片"
            : $"已完成 {done}/{total} 步{tail}", multiKind);
    }

    /// <summary>「（1 台离线 · 1 个目标不可用 · 1 步失败）」这种跳过说明。</summary>
    private static string BuildStepTail(int missing, int offline, int busy, int failed)
    {
        var parts = new List<string>();
        if (offline > 0) parts.Add($"{offline} 台离线");
        if (busy > 0) parts.Add($"{busy} 台正在操作");
        if (missing > 0) parts.Add($"{missing} 个目标不可用");
        if (failed > 0) parts.Add($"{failed} 步失败");
        return parts.Count == 0 ? "" : $"（{string.Join(" · ", parts)}）";
    }

    /// <summary>
    /// 「切换」前把设备当前的开关态读回来：本地 <see cref="MijiaDevice.IsOn"/> 只是上一拍轮询 /
    /// 上次操作的快照，期间在米家 App、语音或物理按键上被改过时，用旧值取反会下发一条与现状
    /// 相同的指令，表现就是按了快捷键却没反应。只读这一步要用的那几路，读不到就退回本地态，
    /// 不让一次回读失败把整条快捷键卡住。
    /// </summary>
    private async Task RefreshHotkeyDeviceStateAsync(MijiaClient client, MijiaDevice device)
    {
        // 刚下发过（抑制窗口内）：本地态就是刚写下的目标态，云端还没跟上，读了反而会把状态读回去
        if (device.PendingUntilMs > Environment.TickCount64) return;

        var keys = new List<(string Did, int Siid, int Piid)>();
        CollectHotkeyPowerKeys(device, keys, 0);
        if (keys.Count == 0) return;

        Dictionary<(string Did, int Siid, int Piid), object?> map;
        try
        {
            // 云端单请求最多等 20s，快捷键不能陪着等：1.2s 没回来就按本地态执行（与改动前一致）
            var read = client.ReadPropsAsync(keys.Distinct().ToList());
            if (await Task.WhenAny(read, Task.Delay(1200)) != read)
            {
                _ = read.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                DesktopLog.Write($"快捷键回读 {device.Name} 状态超时，按本地态执行");
                return;
            }
            map = await read;
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"快捷键回读 {device.Name} 状态失败：{ex.Message}");
            return;
        }
        if (_client == null) return;

        ApplyHotkeyPowerState(device, map, 0);
    }

    /// <summary>
    /// 收集这台设备「当前开关态」要读的属性：多路开关读每一路、整机设备读电源；
    /// 无线 / 凌动按键自己没有持久态，绑了真实设备时读被绑设备。
    /// </summary>
    private static void CollectHotkeyPowerKeys(MijiaDevice device,
        List<(string Did, int Siid, int Piid)> keys, int depth)
    {
        if (depth > 2) return;
        if (device.Channels.Count > 0)
        {
            foreach (var ch in device.Channels)
            {
                if (ch.IsWirelessKey)
                {
                    if (ch.BoundDevice is { } bound) CollectHotkeyPowerKeys(bound, keys, depth + 1);
                    continue;
                }
                keys.Add((device.TargetDid, ch.Siid, ch.Piid));
            }
            return;
        }
        var curtainKeys = DeviceStateReader.CurtainPositionKeys(device).ToList();
        if (curtainKeys.Count > 0)
        {
            foreach (var key in curtainKeys) keys.Add((device.TargetDid, key.Siid, key.Piid));
            return;
        }
        if (device.HasPower) keys.Add((device.TargetDid, device.PowerSiid, device.PowerPiid));
    }

    /// <summary>把回读到的开关态写回设备；绑定按键这一路的状态跟着被绑设备走（云端按键位只是翻动痕迹）。</summary>
    private static void ApplyHotkeyPowerState(MijiaDevice device,
        Dictionary<(string Did, int Siid, int Piid), object?> map, int depth)
    {
        if (depth > 2) return;
        if (device.Channels.Count > 0)
        {
            foreach (var ch in device.Channels)
            {
                if (ch.IsWirelessKey)
                {
                    if (ch.BoundDevice is not { } bound) continue;
                    ApplyHotkeyPowerState(bound, map, depth + 1);
                    ch.IsOn = bound.IsOn;
                    continue;
                }
                if (!map.TryGetValue((device.TargetDid, ch.Siid, ch.Piid), out var v) || v == null) continue;
                ch.IsOn = v is true;
            }
            device.SyncOnFromChannels();
            return;
        }
        if (device.CurtainSchema is { IsMultiMotor: true } multi)
        {
            // 多电机：总控与分控的位置都读回来了，逐条写回；没有总控时整机态由通道聚合
            foreach (var ch in multi.Channels)
            {
                if (!ch.HasPosition) continue;
                if (!map.TryGetValue((device.TargetDid, ch.PositionSiid, ch.PositionPiid), out var channelValue) || channelValue == null)
                    continue;
                try { ch.CurtainPosition = Math.Clamp(Convert.ToInt32(channelValue), 0, 100); }
                catch { /* 读数格式不认识就保持本地态，别让一次回读失败卡住快捷键 */ }
            }
            return;
        }
        if (DeviceStateReader.CurtainPositionKey(device) is { } curtainKey &&
            map.TryGetValue((device.TargetDid, curtainKey.Siid, curtainKey.Piid), out var cv) && cv != null)
        {
            try
            {
                device.CurtainPosition = Math.Clamp(Convert.ToInt32(cv), 0, 100);
            }
            catch
            {
                // 读数格式不认识就保持本地态，别让一次回读失败卡住快捷键
            }
            return;
        }
        if (device.HasPower &&
            map.TryGetValue((device.TargetDid, device.PowerSiid, device.PowerPiid), out var pv) && pv != null)
            device.IsOn = pv is true;
    }
}
