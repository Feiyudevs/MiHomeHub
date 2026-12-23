// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>编辑弹窗里的一条已添加动作：设备 / 延时 / 执行场景，标题 + 这一步做什么。</summary>
public sealed partial class TimerActionRow : ObservableObject
{
    public required HomeTimerAction Model { get; init; }

    public string Title => Model.DisplayTitle;

    public string Caption => Model.ActionText;

    /// <summary>删除前的弱确认：第一次点 × 只标红，再点一次才真删。</summary>
    [ObservableProperty] private bool _pendingRemove;
}

/// <summary>
/// 「新建 / 编辑定时」弹窗的视图模型。只负责草稿与动作（设备 / 延时 / 执行场景）的组装，
/// 保存后由主视图模型接管排期、持久化与执行。
/// </summary>
public sealed partial class TimerEditorVm : ObservableObject
{
    private readonly MainViewModel _host;
    private readonly HomeTimer? _existing;
    private readonly Action<HomeTimer> _onSave;
    private readonly Action<HomeTimer> _onDelete;

    /// <summary>请求宿主关窗（保存 / 取消 / 删除完成后）。</summary>
    public event Action? CloseRequested;

    /// <summary>运行限制提醒是否显示：用户在智能页点掉过就一并隐藏。</summary>
    public bool ShowRuntimeHint => !AppSettingsStore.TimerRuntimeHintDismissed;

    /// <summary>弹窗底部那条运行限制提醒：联动与定时说法不同。</summary>
    public string RuntimeHintText => IsConditionMode
        ? "联动只在本软件运行时有效（收进托盘也算运行）：软件退出后，条件满足也不会触发"
        : "定时任务只在本软件运行时有效（收进托盘也算运行）：软件退出或电脑休眠后，到点不会执行";

    /// <summary>点动作行回填后，请求视图把下方编辑区滚进视野。</summary>
    public event Action? ActionEditRequested;

    public TimerEditorVm(MainViewModel host, HomeTimer? existing,
        Action<HomeTimer> onSave, Action<HomeTimer> onDelete, bool presetCondition = false)
    {
        _host = host;
        _existing = existing;
        _onSave = onSave;
        _onDelete = onDelete;
        TimerId = existing is { Id: { Length: > 0 } } ? existing.Id : Guid.NewGuid().ToString("N");

        ModeOptions.Add(new OptionItem { Label = "定时", Value = "clock" });
        ModeOptions.Add(new OptionItem { Label = "倒计时", Value = "countdown" });
        ModeOptions.Add(new OptionItem { Label = "循环", Value = "interval" });
        ModeOptions.Add(new OptionItem { Label = "联动", Value = "condition" });

        UnitOptions.Add(new OptionItem { Label = "秒", Value = "sec" });
        UnitOptions.Add(new OptionItem { Label = "分钟", Value = "min" });
        UnitOptions.Add(new OptionItem { Label = "小时", Value = "hour" });

        ActionTypeOptions.Add(new OptionItem { Label = "设备", Value = HomeTimerAction.TypeDevice });
        ActionTypeOptions.Add(new OptionItem { Label = "延时", Value = HomeTimerAction.TypeDelay });
        ActionTypeOptions.Add(new OptionItem { Label = "执行场景", Value = HomeTimerAction.TypeScene });
        RefreshSceneOptions();

        _filling = true;
        SelectedActionTypeValue = HomeTimerAction.TypeDevice;
        SelectedModeValue = presetCondition && existing == null ? "condition" : "clock";
        Time = new TimeSpan(22, 0, 0);
        RepeatCode = HomeTimerSchedule.RepeatDaily;
        WeekdaysCsv = "";
        CountdownAmount = 10;
        SelectedCountdownUnitValue = "min";
        IntervalAmount = 1;
        SelectedIntervalUnitValue = "hour";

        if (existing != null)
        {
            Name = existing.Name;
            SelectedModeValue = existing.Mode switch
            {
                HomeTimerMode.Countdown => "countdown",
                HomeTimerMode.Interval => "interval",
                HomeTimerMode.Condition => "condition",
                _ => "clock"
            };
            if (TimeSpan.TryParseExact(existing.TimeOfDay, @"hh\:mm", CultureInfo.InvariantCulture, out var time))
                Time = time;
            RepeatCode = existing.Repeat;
            WeekdaysCsv = string.Join(",", existing.Weekdays);
            if (RepeatCode == HomeTimerSchedule.RepeatCustom && existing.Weekdays.Count == 0)
                RepeatCode = HomeTimerSchedule.RepeatDaily;
            (CountdownAmount, SelectedCountdownUnitValue) = SplitSeconds(existing.CountdownSeconds);
            (IntervalAmount, SelectedIntervalUnitValue) = SplitSeconds(existing.IntervalSeconds);
            foreach (var action in existing.Actions)
                Actions.Add(new TimerActionRow { Model = action });

            if (existing.Trigger is { } trigger)
            {
                _filling = true;
                TriggerDeviceLabel = string.IsNullOrWhiteSpace(trigger.DeviceName) ? "选择设备" : trigger.DeviceName;
                TriggerNumValue = trigger.NumValue;
                TriggerTextValue = trigger.TextValue;
                _filling = false;
                RestoreTriggerAsync(trigger);
            }
        }
        _filling = false;

        CustomIcon = CustomIconStore.Get(CustomIconStore.TimerScope, TimerId);
        Actions.CollectionChanged += OnActionsChanged;
        RaiseModeFlags();
        UpdatePreview();
    }

    // ===== 图标 =====

    /// <summary>定时的稳定 id：新建时在这里先生成，编辑弹窗里换的图标按它落盘。</summary>
    public string TimerId { get; }

    /// <summary>弹窗里发起的换图标请求（由 TimerEditorWindow 自己弹选择窗）。</summary>
    public event Action<CustomIconTarget>? IconEditorRequested;

    [ObservableProperty] private CustomIcon? _customIcon;

    public bool HasCustomIcon => CustomIcon is not null;

    /// <summary>默认时钟图标的不透明度：有自定义图标时隐到 0。</summary>
    public double DefaultIconOpacity => HasCustomIcon ? 0 : 1;

    public string TimerIconTip => HasCustomIcon ? "点一下更换图标，右键可恢复默认" : "点一下自定义图标";

    partial void OnCustomIconChanged(CustomIcon? value)
    {
        OnPropertyChanged(nameof(HasCustomIcon));
        OnPropertyChanged(nameof(DefaultIconOpacity));
        OnPropertyChanged(nameof(TimerIconTip));
    }

    public void ReloadCustomIcon() =>
        CustomIcon = CustomIconStore.Get(CustomIconStore.TimerScope, TimerId);

    [RelayCommand]
    private void EditIcon()
    {
        var name = (Name ?? "").Trim();
        if (name.Length == 0) name = _existing?.DisplayName ?? "新建定时";
        IconEditorRequested?.Invoke(new CustomIconTarget(
            CustomIconStore.TimerScope, TimerId, $"定时图标 · {name}", FromEditor: true));
    }

    [RelayCommand]
    private void ResetIcon()
    {
        if (!HasCustomIcon) return;
        CustomIconStore.Clear(CustomIconStore.TimerScope, TimerId);
    }

    // ===== 基础信息 =====

    public bool IsNew => _existing == null;

    public string HeaderTitle => IsNew
        ? (IsConditionMode ? "新建联动" : "新建定时")
        : (IsConditionMode ? "编辑联动" : "编辑定时");

    public string HeaderSubtitle => IsConditionMode ? "条件满足时由本软件直接执行" : "到点由本软件直接执行";

    [ObservableProperty] private string _name = "";

    // ===== 模式 =====

    public ObservableCollection<OptionItem> ModeOptions { get; } = new();

    [ObservableProperty] private object? _selectedModeValue;

    public bool IsClockMode => ModeValue == "clock";
    public bool IsCountdownMode => ModeValue == "countdown";
    public bool IsIntervalMode => ModeValue == "interval";
    public bool IsConditionMode => ModeValue == "condition";

    /// <summary>「② 时间 / ② 倒计时 / ② 循环 / ② 触发条件」这级小标题。</summary>
    public string ModeStepLabel =>
        IsCountdownMode ? "② 倒计时"
        : IsIntervalMode ? "② 循环间隔"
        : IsConditionMode ? "② 触发条件"
        : "② 时间与重复";

    private string ModeValue => SelectedModeValue?.ToString() ?? "clock";

    partial void OnSelectedModeValueChanged(object? value)
    {
        RaiseModeFlags();
        if (!_filling) UpdatePreview();
    }

    /// <summary>三段式切换按钮：点哪段就把方式切成哪段。</summary>
    [RelayCommand]
    private void SetMode(string? mode)
    {
        if (string.IsNullOrEmpty(mode)) return;
        SelectedModeValue = mode;
    }

    private void RaiseModeFlags()
    {
        OnPropertyChanged(nameof(IsClockMode));
        OnPropertyChanged(nameof(IsCountdownMode));
        OnPropertyChanged(nameof(IsIntervalMode));
        OnPropertyChanged(nameof(IsConditionMode));
        OnPropertyChanged(nameof(ModeStepLabel));
        OnPropertyChanged(nameof(HeaderTitle));
        OnPropertyChanged(nameof(HeaderSubtitle));
        OnPropertyChanged(nameof(RuntimeHintText));
    }

    // ===== 联动触发条件 =====

    [ObservableProperty] private string _triggerDeviceLabel = "选择设备";

    public System.Collections.Generic.IReadOnlyList<MijiaDevice> TriggerDeviceCandidates => _host.TimerDeviceCandidates;

    public ObservableCollection<OptionItem> TriggerCapabilityOptions { get; } = new();

    [ObservableProperty] private object? _selectedTriggerCapabilityKey;

    public bool HasTriggerCapabilities => TriggerCapabilityOptions.Count > 0;

    public ObservableCollection<OptionItem> TriggerOpOptions { get; } = new();

    [ObservableProperty] private object? _selectedTriggerOp;

    [ObservableProperty] private double _triggerNumValue;

    [ObservableProperty] private string _triggerTextValue = "";

    [ObservableProperty] private string _triggerHint = "先选设备，再选要监听的属性";

    [ObservableProperty] private bool _triggerIsBool;

    [ObservableProperty] private bool _triggerIsNumber;

    [ObservableProperty] private bool _triggerIsText;

    public bool ShowTriggerNumEditor => TriggerIsNumber;

    public bool ShowTriggerTextEditor => TriggerIsText;

    private MijiaDevice? _triggerDevice;
    private DeviceSpec? _triggerSpec;
    private SpecPropertyDef? _triggerProp;
    private int _triggerLoadToken;

    partial void OnTriggerIsBoolChanged(bool value) => RaiseTriggerKindFlags();
    partial void OnTriggerIsNumberChanged(bool value)
    {
        RaiseTriggerKindFlags();
        OnPropertyChanged(nameof(ShowTriggerNumEditor));
    }
    partial void OnTriggerIsTextChanged(bool value)
    {
        RaiseTriggerKindFlags();
        OnPropertyChanged(nameof(ShowTriggerTextEditor));
    }

    private void RaiseTriggerKindFlags()
    {
        OnPropertyChanged(nameof(ShowTriggerNumEditor));
        OnPropertyChanged(nameof(ShowTriggerTextEditor));
    }

    partial void OnSelectedTriggerCapabilityKeyChanged(object? value)
    {
        if (_filling) return;
        BuildTriggerOps();
        UpdatePreview();
    }

    partial void OnSelectedTriggerOpChanged(object? value)
    {
        if (!_filling) UpdatePreview();
    }

    partial void OnTriggerNumValueChanged(double value)
    {
        if (!_filling) UpdatePreview();
    }

    partial void OnTriggerTextValueChanged(string value)
    {
        if (!_filling) UpdatePreview();
    }

    /// <summary>设备选择窗确认后回填：清掉旧属性，按新设备拉可读属性。</summary>
    public void SelectTriggerDevice(MijiaDevice? device)
    {
        _triggerDevice = device;
        TriggerDeviceLabel = device?.Name ?? "选择设备";
        var token = ++_triggerLoadToken;
        _ = LoadTriggerPropsAsync(device, token, null);
    }

    private void RestoreTriggerAsync(HomeTimerTrigger trigger)
    {
        var device = _host.TimerDeviceCandidates
            .FirstOrDefault(d => MijiaScene.SameDid(d.Did, trigger.Did));
        if (device == null)
        {
            TriggerHint = "触发设备已不在设备列表里，重新选一台";
            return;
        }
        _triggerDevice = device;
        var token = ++_triggerLoadToken;
        _ = LoadTriggerPropsAsync(device, token, trigger);
    }

    private async Task LoadTriggerPropsAsync(MijiaDevice? device, int token, HomeTimerTrigger? restore)
    {
        _triggerProp = null;
        _triggerSpec = null;
        TriggerCapabilityOptions.Clear();
        TriggerOpOptions.Clear();
        TriggerIsBool = TriggerIsNumber = TriggerIsText = false;
        OnPropertyChanged(nameof(HasTriggerCapabilities));

        if (device == null)
        {
            TriggerHint = "先选设备，再选要监听的属性";
            return;
        }

        TriggerHint = "正在读取设备能力…";
        DeviceSpec? spec = null;
        try
        {
            spec = await _host.GetTimerDeviceSpecAsync(device);
        }
        catch (Exception ex)
        {
            if (token == _triggerLoadToken) TriggerHint = $"读取设备能力失败：{ex.Message}";
        }

        if (token != _triggerLoadToken) return;

        _triggerSpec = spec;
        if (spec == null)
        {
            TriggerHint = "这台设备的能力暂时取不到，换一台试试";
            return;
        }

        foreach (var p in spec.Properties)
        {
            if (!p.Readable) continue;
            var name = string.IsNullOrWhiteSpace(p.Desc) ? p.Name : p.Desc;
            var label = string.IsNullOrEmpty(p.Unit) ? name : $"{name}（{p.Unit}）";
            TriggerCapabilityOptions.Add(new OptionItem { Label = label, Value = $"{p.Siid}.{p.Piid}", Meta = p.ServiceDesc });
        }

        OnPropertyChanged(nameof(HasTriggerCapabilities));
        if (TriggerCapabilityOptions.Count == 0)
        {
            TriggerHint = "这台设备没有可监听的属性";
            return;
        }

        OptionItem? picked = null;
        if (restore != null)
        {
            var key = $"{restore.Siid}.{restore.Piid}";
            picked = TriggerCapabilityOptions.FirstOrDefault(o => string.Equals(o.Value?.ToString(), key, StringComparison.Ordinal));
        }
        picked ??= TriggerCapabilityOptions.FirstOrDefault();

        _filling = true;
        SelectedTriggerCapabilityKey = picked?.Value;
        _filling = false;
        BuildTriggerOps();

        if (restore != null)
        {
            _filling = true;
            var op = TriggerOpOptions.FirstOrDefault(o => string.Equals(o.Value?.ToString(), restore.Op, StringComparison.Ordinal));
            SelectedTriggerOp = op?.Value ?? TriggerOpOptions.FirstOrDefault()?.Value;
            TriggerNumValue = restore.NumValue;
            TriggerTextValue = restore.TextValue;
            _filling = false;
            TriggerHint = picked == null ? "原来的属性已经不可读，重新选一个" : "选好条件和值，点「保存」";
            UpdatePreview();
            return;
        }

        TriggerHint = "选好属性和条件，条件满足时执行下面动作";
        UpdatePreview();
    }

    private void BuildTriggerOps()
    {
        TriggerOpOptions.Clear();
        TriggerIsBool = TriggerIsNumber = TriggerIsText = false;
        _triggerProp = null;
        _filling = true;
        SelectedTriggerOp = null;
        _filling = false;

        var key = SelectedTriggerCapabilityKey?.ToString() ?? "";
        var seg = key.Split('.');
        if (_triggerSpec == null || seg.Length != 2 ||
            !int.TryParse(seg[0], out var siid) || !int.TryParse(seg[1], out var piid)) return;

        var prop = _triggerSpec.FindProp(siid, piid);
        if (prop == null) return;
        _triggerProp = prop;

        _filling = true;
        if (prop.IsBool)
        {
            TriggerIsBool = true;
            TriggerOpOptions.Add(new OptionItem { Label = "变为开", Value = HomeTimerTrigger.OpOn });
            TriggerOpOptions.Add(new OptionItem { Label = "变为关", Value = HomeTimerTrigger.OpOff });
        }
        else if (prop.IsNumeric)
        {
            TriggerIsNumber = true;
            TriggerOpOptions.Add(new OptionItem { Label = "高于", Value = HomeTimerTrigger.OpGt });
            TriggerOpOptions.Add(new OptionItem { Label = "低于", Value = HomeTimerTrigger.OpLt });
            TriggerOpOptions.Add(new OptionItem { Label = "等于", Value = HomeTimerTrigger.OpEq });
            TriggerNumValue = prop.HasRange ? Math.Round(prop.Min) : 0;
        }
        else
        {
            TriggerIsText = true;
            TriggerOpOptions.Add(new OptionItem { Label = "等于", Value = HomeTimerTrigger.OpEq });
        }
        SelectedTriggerOp = TriggerOpOptions.FirstOrDefault()?.Value;
        _filling = false;
    }

    /// <summary>把编辑区里的触发条件整理成模型；还没选好返回 null。</summary>
    private HomeTimerTrigger? BuildTrigger()
    {
        if (_triggerDevice == null || _triggerProp == null) return null;
        var kind = TriggerIsBool ? "bool" : TriggerIsNumber ? "number" : "text";
        return new HomeTimerTrigger
        {
            Did = _triggerDevice.Did,
            DeviceName = _triggerDevice.Name,
            Siid = _triggerProp.Siid,
            Piid = _triggerProp.Piid,
            PropName = string.IsNullOrWhiteSpace(_triggerProp.Desc) ? _triggerProp.Name : _triggerProp.Desc,
            Unit = _triggerProp.Unit,
            Kind = kind,
            Op = SelectedTriggerOp?.ToString() ?? (kind == "bool" ? HomeTimerTrigger.OpOn : HomeTimerTrigger.OpEq),
            NumValue = TriggerNumValue,
            TextValue = (TriggerTextValue ?? "").Trim()
        };
    }

    // ===== 定时：时刻 + 重复 =====

    [ObservableProperty] private TimeSpan? _time = new TimeSpan(22, 0, 0);

    [ObservableProperty] private int _repeatCode = HomeTimerSchedule.RepeatDaily;

    /// <summary>自定义重复的星期，逗号分隔（1=周一 … 7=周日），与 RepeatPicker 双向绑定。</summary>
    [ObservableProperty] private string _weekdaysCsv = "";

    private int RepeatValue => RepeatCode;

    private List<int> WeekdayList => HomeTimerSchedule.CleanWeekdays(
        (WeekdaysCsv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => int.TryParse(s, out var d) ? d : 0));

    partial void OnTimeChanged(TimeSpan? value)
    {
        if (!_filling) UpdatePreview();
    }

    partial void OnRepeatCodeChanged(int value)
    {
        if (!_filling) UpdatePreview();
    }

    partial void OnWeekdaysCsvChanged(string value)
    {
        if (!_filling) UpdatePreview();
    }

    // ===== 倒计时 / 循环：数值 + 单位 =====

    public ObservableCollection<OptionItem> UnitOptions { get; } = new();

    [ObservableProperty] private double _countdownAmount = 10;
    [ObservableProperty] private object? _selectedCountdownUnitValue = "min";

    [ObservableProperty] private double _intervalAmount = 1;
    [ObservableProperty] private object? _selectedIntervalUnitValue = "hour";

    partial void OnCountdownAmountChanged(double value)
    {
        if (!_filling) UpdatePreview();
    }

    partial void OnSelectedCountdownUnitValueChanged(object? value)
    {
        if (!_filling) UpdatePreview();
    }

    partial void OnIntervalAmountChanged(double value)
    {
        if (!_filling) UpdatePreview();
    }

    partial void OnSelectedIntervalUnitValueChanged(object? value)
    {
        if (!_filling) UpdatePreview();
    }

    private static int UnitSecondsOf(object? value) => value?.ToString() switch
    {
        "hour" => 3600,
        "min" => 60,
        _ => 1
    };

    private int CountdownSeconds =>
        (int)Math.Clamp(Math.Round(CountdownAmount * UnitSecondsOf(SelectedCountdownUnitValue)), 1, 30 * 24 * 3600);

    private int IntervalSeconds =>
        (int)Math.Clamp(Math.Round(IntervalAmount * UnitSecondsOf(SelectedIntervalUnitValue)), 1, 30 * 24 * 3600);

    /// <summary>把秒数拆成最适合显示的数值 + 单位（整除优先，越大越省读数）。</summary>
    private static (double Amount, object Unit) SplitSeconds(int seconds)
    {
        seconds = Math.Max(1, seconds);
        if (seconds % 3600 == 0) return (seconds / 3600, "hour");
        if (seconds % 60 == 0) return (seconds / 60, "min");
        return (seconds, "sec");
    }

    // ===== 动作列表 =====

    public ObservableCollection<TimerActionRow> Actions { get; } = new();

    public bool HasActions => Actions.Count > 0;

    public string ActionCountText => Actions.Count == 0 ? "还没有动作" : $"{Actions.Count} 项动作";

    private void OnActionsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasActions));
        OnPropertyChanged(nameof(ActionCountText));
        UpdatePreview();
    }

    /// <summary>正在编辑的那一行；为 null 时「加入动作」按新增处理。</summary>
    private TimerActionRow? _editingRow;

    [ObservableProperty] private bool _isEditingAction;

    public string ActionButtonText => IsEditingAction ? "保存修改" : "加入动作";

    public string ComposerTitle => IsEditingAction ? "编辑动作" : "添加动作";

    partial void OnIsEditingActionChanged(bool value)
    {
        OnPropertyChanged(nameof(ActionButtonText));
        OnPropertyChanged(nameof(ComposerTitle));
    }

    // ===== 添加动作面板：可折叠 =====

    [ObservableProperty] private bool _isComposerCollapsed;

    [RelayCommand]
    private void ToggleComposer() => IsComposerCollapsed = !IsComposerCollapsed;

    // ===== 动作类型：设备 / 延时 / 执行场景 =====

    public ObservableCollection<OptionItem> ActionTypeOptions { get; } = new();

    [ObservableProperty] private object? _selectedActionTypeValue = HomeTimerAction.TypeDevice;

    private string ActionTypeValue => SelectedActionTypeValue?.ToString() ?? HomeTimerAction.TypeDevice;

    public bool IsActionTypeDevice => ActionTypeValue == HomeTimerAction.TypeDevice;
    public bool IsActionTypeDelay => ActionTypeValue == HomeTimerAction.TypeDelay;
    public bool IsActionTypeScene => ActionTypeValue == HomeTimerAction.TypeScene;

    partial void OnSelectedActionTypeValueChanged(object? value)
    {
        RaiseActionTypeFlags();
        if (!_filling) UpdateTypeHint();
        OnPropertyChanged(nameof(CanAddAction));
    }

    private void RaiseActionTypeFlags()
    {
        OnPropertyChanged(nameof(IsActionTypeDevice));
        OnPropertyChanged(nameof(IsActionTypeDelay));
        OnPropertyChanged(nameof(IsActionTypeScene));
        OnPropertyChanged(nameof(ShowDraftValueEditor));
        OnPropertyChanged(nameof(CanAddAction));
    }

    // ===== 延时 =====

    [ObservableProperty] private double _delaySeconds = 60;

    partial void OnDelaySecondsChanged(double value)
    {
        OnPropertyChanged(nameof(CanAddAction));
        if (!_filling && IsActionTypeDelay) UpdateTypeHint();
    }

    // ===== 执行场景 =====

    public ObservableCollection<OptionItem> SceneOptions { get; } = new();

    [ObservableProperty] private object? _selectedSceneId;

    partial void OnSelectedSceneIdChanged(object? value)
    {
        OnPropertyChanged(nameof(CanAddAction));
        if (!_filling && IsActionTypeScene) UpdateTypeHint();
    }

    private void RefreshSceneOptions()
    {
        var keep = SelectedSceneId?.ToString() ?? "";
        SceneOptions.Clear();
        foreach (var s in _host.TimerSceneCandidates)
            SceneOptions.Add(new OptionItem { Label = s.Name, Value = s.SceneId });
        if (keep.Length > 0 && SceneOptions.Any(o => string.Equals(o.Value?.ToString(), keep, StringComparison.Ordinal)))
            SelectedSceneId = keep;
    }

    private void UpdateTypeHint()
    {
        if (IsActionTypeDelay)
        {
            DraftHint = "等待一段时间后，再执行后面的动作";
            return;
        }
        if (IsActionTypeScene)
        {
            DraftHint = SceneOptions.Count == 0
                ? "还没有可执行的手动场景，先在米家或本应用里建一个"
                : "选一条手动场景，到点后直接执行它";
            return;
        }
        DraftHint = _device == null ? "先选设备，再选要改的属性"
            : HasDraftValue ? "选好要做的动作，点「加入动作」"
            : "选好要改的属性";
    }

    // ===== 设备动作草稿 =====

    /// <summary>已选设备行上显示的名字。</summary>
    [ObservableProperty] private string _selectedDeviceLabel = "选择设备";

    /// <summary>「选择设备」弹窗的数据源。</summary>
    public System.Collections.Generic.IReadOnlyList<MijiaDevice> DeviceCandidates => _host.TimerDeviceCandidates;

    public ObservableCollection<OptionItem> CapabilityOptions { get; } = new();

    [ObservableProperty] private object? _selectedCapabilityKey;

    public bool HasCapabilities => CapabilityOptions.Count > 0;

    /// <summary>③ 值：复用场景动作卡那套控件（开 / 数值 / 选项 / 文本），直接绑一个临时写入节点。</summary>
    [ObservableProperty] private SceneActionEditItem? _draftValue;

    public bool HasDraftValue => DraftValue != null;
    public bool DraftIsBool => DraftValue?.IsBool == true;
    public bool DraftIsNumber => DraftValue?.IsNumber == true;
    public bool DraftIsOption => DraftValue?.IsOption == true;
    public bool DraftIsText => DraftValue?.IsText == true;

    /// <summary>选中的是开关量拆出来的「开 / 关」固定动作：值已在属性那一步定好，不再摆值控件。</summary>
    [ObservableProperty] private bool _draftFixedSwitch;

    public bool ShowDraftValueEditor => IsActionTypeDevice && HasDraftValue && !DraftFixedSwitch;

    /// <summary>「加入动作 / 保存修改」能不能点：按当前动作类型各自判一份。</summary>
    public bool CanAddAction => ActionTypeValue switch
    {
        HomeTimerAction.TypeDelay => DelaySeconds >= 1,
        HomeTimerAction.TypeScene => !string.IsNullOrEmpty(SelectedSceneId?.ToString()),
        _ => HasDraftValue
    };

    partial void OnDraftFixedSwitchChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowDraftValueEditor));
        OnPropertyChanged(nameof(CanAddAction));
    }

    [ObservableProperty] private bool _isBusy;

    [ObservableProperty] private string _draftHint = "先选设备，再选要改的属性";

    private MijiaDevice? _device;
    private DeviceSpec? _spec;
    private SpecPropertyDef? _prop;
    /// <summary>当前草稿是「自动切换」：到点按设备实时状态取反，不需要选值。</summary>
    private bool _draftIsToggle;
    private bool _filling;

    /// <summary>设备能力的装载序号：连点两台设备时，只认最后一次的结果。</summary>
    private int _specLoadToken;

    partial void OnSelectedCapabilityKeyChanged(object? value)
    {
        if (_filling) return;
        BuildDraft();
    }

    partial void OnDraftValueChanged(SceneActionEditItem? value)
    {
        OnPropertyChanged(nameof(HasDraftValue));
        OnPropertyChanged(nameof(ShowDraftValueEditor));
        OnPropertyChanged(nameof(CanAddAction));
        OnPropertyChanged(nameof(DraftIsBool));
        OnPropertyChanged(nameof(DraftIsNumber));
        OnPropertyChanged(nameof(DraftIsOption));
        OnPropertyChanged(nameof(DraftIsText));
    }

    /// <summary>设备选择窗确认后回填：清掉旧的属性与值，再按新设备拉能力。</summary>
    public void SelectDevice(MijiaDevice? device)
    {
        _device = device;
        SelectedDeviceLabel = device?.Name ?? "选择设备";
        var token = ++_specLoadToken;
        _ = LoadCapabilitiesAsync(device, token);
    }

    private async Task LoadCapabilitiesAsync(MijiaDevice? device, int token, HomeTimerAction? restore = null)
    {
        _prop = null;
        _spec = null;
        _draftIsToggle = false;
        CapabilityOptions.Clear();
        DraftValue = null;
        DraftFixedSwitch = false;
        OnPropertyChanged(nameof(HasCapabilities));

        if (device == null)
        {
            DraftHint = "先选设备，再选要改的属性";
            return;
        }

        IsBusy = true;
        DraftHint = "正在读取设备能力…";
        DeviceSpec? spec = null;
        try
        {
            spec = await _host.GetTimerDeviceSpecAsync(device);
        }
        catch (Exception ex)
        {
            if (token == _specLoadToken) DraftHint = $"读取设备能力失败：{ex.Message}";
        }
        finally
        {
            if (token == _specLoadToken) IsBusy = false;
        }

        // 装载期间又换了设备：这份结果已经过期，别再覆盖新设备的下拉
        if (token != _specLoadToken) return;

        _spec = spec;
        if (_spec == null)
        {
            DraftHint = "这台设备的能力暂时取不到，换一台试试";
            return;
        }

        // 多开开关每一路的键名：几路都叫「开关」，不带键名时属性下拉一模一样
        var keyNames = DeviceActionKeys.ChannelNames(_device, _spec);

        foreach (var display in DeviceActionKeys.WritablePropertyDisplays(_spec, keyNames))
        {
            var p = display.Prop;
            var meta = display.Qualified ? null : p.ServiceDesc;
            // 多开开关：每一路单列「左键 开 / 左键 关」，和自动化「添加动作」同一套口径
            var keyName = display.Qualified
                ? ""
                : DeviceActionKeys.DisplayNameOf(keyNames, p.Siid, p.Piid);
            if (p.IsBool && p.IsOn && keyName.Length > 0)
            {
                foreach (var on in new[] { true, false })
                {
                    CapabilityOptions.Add(new OptionItem
                    {
                        Label = $"{keyName} {(on ? "开" : "关")}",
                        Value = $"{p.Siid}.{p.Piid}#{(on ? 1 : 0)}",
                        Meta = "开关"
                    });
                }
                continue;
            }

            // 开关量：选属性本身＝到点自动切换（当前开就关、当前关就开），
            // 另列「开 / 关」两条固定动作；自动切换不需要再选值
            if (p.IsBool)
            {
                CapabilityOptions.Add(new OptionItem
                {
                    Label = display.Name,
                    Value = $"{p.Siid}.{p.Piid}#t",
                    Meta = meta
                });
                foreach (var on in new[] { true, false })
                {
                    CapabilityOptions.Add(new OptionItem
                    {
                        Label = SwitchActionLabel(display.Name, on),
                        Value = $"{p.Siid}.{p.Piid}#{(on ? 1 : 0)}",
                        Meta = meta
                    });
                }
                continue;
            }

            CapabilityOptions.Add(new OptionItem
            {
                Label = string.IsNullOrEmpty(p.Unit) ? display.Name : $"{display.Name}（{p.Unit}）",
                Value = $"{p.Siid}.{p.Piid}",
                Meta = meta
            });
        }

        OnPropertyChanged(nameof(HasCapabilities));
        if (CapabilityOptions.Count == 0)
        {
            DraftHint = "这台设备没有可写的属性";
            return;
        }

        // 编辑已有动作时按原语义回填：自动切换回到属性本身，固定开关回到对应的开 / 关那条
        OptionItem? picked = null;
        if (restore is { } a)
        {
            var baseKey = $"{a.Siid}.{a.Piid}";
            var preferred = a.Kind == "toggle" ? $"{baseKey}#t"
                : a.Kind == "bool" ? $"{baseKey}#{(a.BoolValue ? 1 : 0)}"
                : baseKey;
            picked = CapabilityOptions.FirstOrDefault(o =>
                string.Equals(o.Value?.ToString(), preferred, StringComparison.Ordinal));
            if (picked == null)
            {
                picked = CapabilityOptions.FirstOrDefault(o =>
                    string.Equals(o.Value?.ToString(), baseKey, StringComparison.Ordinal));
            }
        }
        picked ??= CapabilityOptions.FirstOrDefault();

        _filling = true;
        SelectedCapabilityKey = picked?.Value;
        _filling = false;
        BuildDraft();

        if (restore != null)
        {
            if (picked == null)
            {
                DraftHint = "这条动作的属性已经不可写，重新选一个";
                return;
            }

            ApplyActionValues(restore);
            DraftHint = "改完点「保存修改」，原位替换这一条";
            return;
        }

        DraftHint = "选好要做的动作，点「加入动作」";
    }

    private void BuildDraft()
    {
        DraftValue = null;
        _prop = null;
        DraftFixedSwitch = false;
        _draftIsToggle = false;

        var key = SelectedCapabilityKey?.ToString() ?? "";
        if (_spec == null || _device == null || key.Length == 0) return;

        // 开关量的候选带后缀：「#t」＝自动切换，「#1 / #0」＝固定开 / 固定关
        bool? fixedOn = null;
        var hash = key.IndexOf('#');
        if (hash >= 0)
        {
            var suffix = key[(hash + 1)..];
            if (suffix == "t") _draftIsToggle = true;
            else fixedOn = suffix == "1";
            key = key[..hash];
        }

        var seg = key.Split('.');
        if (seg.Length != 2 || !int.TryParse(seg[0], out var siid) || !int.TryParse(seg[1], out var piid))
            return;

        var prop = _spec.FindProp(siid, piid);
        if (prop == null) return;
        _prop = prop;

        JsonNode? value;
        if (prop.IsBool) value = JsonValue.Create(fixedOn ?? true);
        else if (prop.Options.Count > 0) value = JsonValue.Create((long)prop.Options[0].Value);
        else if (prop.IsNumeric) value = JsonValue.Create(prop.HasRange ? Math.Round(prop.Min) : 0);
        else value = JsonValue.Create("");

        var write = new JsonObject
        {
            ["did"] = _device.Did,
            ["siid"] = siid,
            ["piid"] = piid,
            ["value"] = value
        };

        DraftFixedSwitch = fixedOn.HasValue || _draftIsToggle;
        var keyNames = DeviceActionKeys.ChannelNames(_device, _spec);
        var keyName = DeviceActionKeys.DisplayNameOf(keyNames, siid, piid);
        var display = DeviceActionKeys.WritablePropertyDisplays(_spec, keyNames)
            .FirstOrDefault(x => x.Prop.Siid == siid && x.Prop.Piid == piid);
        DraftValue = SceneActionEditItem.Create(
            write, _device.Name, prop, keyName, display.Qualified ? display.Name : "");
    }

    /// <summary>开关量在属性下拉里的写法：「开关」只留开 / 关，「夜灯开关」写成「夜灯 开 / 夜灯 关」。</summary>
    private static string SwitchActionLabel(string desc, bool on)
    {
        var name = (desc ?? "").Trim();
        if (name.EndsWith("开关", StringComparison.Ordinal)) name = name[..^2].Trim();
        if (name is "开/关" or "开 / 关") name = "";
        var word = on ? "开" : "关";
        return name.Length == 0 ? word : $"{name} {word}";
    }

    /// <summary>把已有动作的值回填到当前草稿（类型按规格走，不按旧 kind 硬套）。</summary>
    private void ApplyActionValues(HomeTimerAction action)
    {
        if (DraftValue is not { } draft) return;

        if (draft.IsBool) draft.BoolValue = action.BoolValue;
        else if (draft.IsOption) draft.OptionValue = action.OptionValue;
        else if (draft.IsNumber) draft.NumValue = action.NumValue;
        else draft.TextValue = action.TextValue;
    }

    /// <summary>点已加入的动作行：按类型回填到编辑区，保存时原位替换。</summary>
    [RelayCommand]
    private void EditAction(TimerActionRow? row)
    {
        if (row == null) return;
        ErrorText = "";

        var action = row.Model;

        if (action.IsDelay)
        {
            _editingRow = row;
            IsEditingAction = true;
            row.PendingRemove = false;
            IsComposerCollapsed = false;
            ResetDeviceDraft();
            _filling = true;
            SelectedActionTypeValue = HomeTimerAction.TypeDelay;
            DelaySeconds = Math.Clamp(action.DelaySeconds, 1, 86_400);
            _filling = false;
            DraftHint = "改完点「保存修改」，原位替换这一条";
            ActionEditRequested?.Invoke();
            return;
        }

        if (action.IsScene)
        {
            _editingRow = row;
            IsEditingAction = true;
            row.PendingRemove = false;
            IsComposerCollapsed = false;
            ResetDeviceDraft();
            _filling = true;
            SelectedActionTypeValue = HomeTimerAction.TypeScene;
            var picked = SceneOptions.FirstOrDefault(o =>
                string.Equals(o.Value?.ToString(), action.SceneId, StringComparison.Ordinal));
            SelectedSceneId = picked?.Value;
            _filling = false;
            DraftHint = picked != null
                ? "改完点「保存修改」，原位替换这一条"
                : "原来的场景已不在列表里，重新选一个";
            ActionEditRequested?.Invoke();
            return;
        }

        var device = _host.TimerDeviceCandidates
            .FirstOrDefault(d => MijiaScene.SameDid(d.Did, action.Did));
        if (device == null)
        {
            ErrorText = "这台设备已不在设备列表里，先移除再重新添加";
            return;
        }

        _editingRow = row;
        IsEditingAction = true;
        row.PendingRemove = false;
        IsComposerCollapsed = false;
        ErrorText = "";
        _device = device;
        SelectedDeviceLabel = device.Name;

        _filling = true;
        SelectedActionTypeValue = HomeTimerAction.TypeDevice;
        _filling = false;
        RaiseActionTypeFlags();

        var token = ++_specLoadToken;
        _ = LoadCapabilitiesAsync(device, token, action);
        ActionEditRequested?.Invoke();
    }

    /// <summary>放弃本次回填，回到新增动作。</summary>
    [RelayCommand]
    private void CancelActionEdit()
    {
        _editingRow = null;
        IsEditingAction = false;
        ErrorText = "";
        _filling = true;
        SelectedActionTypeValue = HomeTimerAction.TypeDevice;
        _filling = false;
        RaiseActionTypeFlags();

        if (_device != null)
        {
            var token = ++_specLoadToken;
            _ = LoadCapabilitiesAsync(_device, token);
        }
        else
        {
            ResetDeviceDraft();
            DraftHint = "先选设备，再选要改的属性";
        }
    }

    /// <summary>清掉设备草稿（切到延时 / 场景类型或取消编辑时用）。</summary>
    private void ResetDeviceDraft()
    {
        _specLoadToken++;
        _device = null;
        _spec = null;
        _prop = null;
        _draftIsToggle = false;
        CapabilityOptions.Clear();
        DraftValue = null;
        DraftFixedSwitch = false;
        SelectedDeviceLabel = "选择设备";
        OnPropertyChanged(nameof(HasCapabilities));
    }

    /// <summary>把当前类型下填好的动作加入列表；同一台设备的同一个属性可以加多条（如开 → 关 → 开），按顺序执行。</summary>
    [RelayCommand]
    private void AddAction()
    {
        ErrorText = "";

        HomeTimerAction action;
        if (IsActionTypeDelay)
        {
            action = new HomeTimerAction
            {
                Type = HomeTimerAction.TypeDelay,
                DelaySeconds = (int)Math.Clamp(Math.Round(DelaySeconds), 1, 86_400)
            };
        }
        else if (IsActionTypeScene)
        {
            var sid = SelectedSceneId?.ToString() ?? "";
            var scene = SceneOptions.FirstOrDefault(o =>
                string.Equals(o.Value?.ToString(), sid, StringComparison.Ordinal));
            if (scene == null)
            {
                ErrorText = "先选一条要执行的场景";
                return;
            }
            action = new HomeTimerAction
            {
                Type = HomeTimerAction.TypeScene,
                SceneId = sid,
                SceneName = scene.Label ?? ""
            };
        }
        else
        {
            if (DraftValue is not { } draft || _device is not { } device || _prop is not { } prop)
            {
                ErrorText = "先选设备、属性并设置值";
                return;
            }

            var keyNames = DeviceActionKeys.ChannelNames(device, _spec);
            var display = DeviceActionKeys.WritablePropertyDisplays(_spec, keyNames)
                .FirstOrDefault(x => x.Prop.Siid == prop.Siid && x.Prop.Piid == prop.Piid);

            action = new HomeTimerAction
            {
                Type = HomeTimerAction.TypeDevice,
                Did = device.Did,
                DeviceName = device.Name,
                Siid = prop.Siid,
                Piid = prop.Piid,
                PropName = display.Qualified ? display.Name : prop.Desc,
                KeyName = display.Qualified ? "" : DeviceActionKeys.DisplayNameOf(keyNames, prop.Siid, prop.Piid),
                Unit = prop.Unit,
                Kind = _draftIsToggle ? "toggle" : draft.IsBool ? "bool" : draft.IsOption ? "option" : draft.IsNumber ? "number" : "text",
                BoolValue = draft.BoolValue,
                NumValue = draft.NumValue,
                TextValue = draft.TextValue,
                OptionValue = draft.OptionValue ?? 0,
                OptionLabel = draft.IsOption ? draft.Summary : ""
            };
        }

        var row = new TimerActionRow { Model = action };
        if (_editingRow is { } editing)
        {
            // 编辑已有行：原位替换，不影响其它行（同设备同属性也允许并存）
            var index = Actions.IndexOf(editing);
            if (index >= 0) Actions[index] = row;
            else Actions.Add(row);

            _editingRow = null;
            IsEditingAction = false;
            DraftHint = "已保存修改";
        }
        else
        {
            Actions.Add(row);
            DraftHint = action.IsDelay ? "已加入延时，可继续添加动作"
                : action.IsScene ? "已加入场景动作，可继续添加"
                : "已加入，可继续添加动作";
        }

        // 值回到默认，方便接着加同设备的下一个属性
        if (action.IsDevice) BuildDraft();
        else if (action.IsDelay)
        {
            _filling = true;
            DelaySeconds = 60;
            _filling = false;
        }
    }

    [RelayCommand]
    private void RemoveAction(TimerActionRow? row)
    {
        if (row == null) return;
        if (!row.PendingRemove)
        {
            row.PendingRemove = true;
            ErrorText = "再点一次 × 移除这一项";
            return;
        }
        Actions.Remove(row);
        if (ReferenceEquals(_editingRow, row))
        {
            _editingRow = null;
            IsEditingAction = false;
        }
        ErrorText = "";
    }

    // ===== 预览 / 校验 =====

    [ObservableProperty] private string _previewText = "";

    [ObservableProperty] private string _errorText = "";

    private void UpdatePreview()
    {
        var actions = Actions.Count == 0 ? "还没有动作" : $"共 {Actions.Count} 项动作";

        if (IsConditionMode)
        {
            var trig = BuildTrigger();
            var trigText = trig == null ? "还没有设置触发条件" : $"当 {trig.SummaryText}";
            PreviewText = $"{trigText} → 执行动作（本机执行，需保持软件运行） · {actions}";
            return;
        }

        if (IsCountdownMode)
        {
            PreviewText = $"保存后开始倒计时，{HomeTimerSchedule.FormatAmount(CountdownSeconds)}后执行一次 · {actions}";
            return;
        }

        if (IsIntervalMode)
        {
            PreviewText = $"保存后开始循环，每 {HomeTimerSchedule.FormatAmount(IntervalSeconds)}执行一次 · {actions}";
            return;
        }

        var time = (Time ?? new TimeSpan(22, 0, 0)).ToString(@"hh\:mm");
        if (RepeatValue == HomeTimerSchedule.RepeatCustom && WeekdayList.Count == 0)
        {
            PreviewText = $"自定义重复还没选周几 · {actions}";
            return;
        }

        var probe = new HomeTimer
        {
            Mode = HomeTimerMode.Clock,
            TimeOfDay = time,
            Repeat = RepeatValue,
            Weekdays = WeekdayList
        };
        var next = HomeTimerSchedule.NextClockOccurrence(time, RepeatValue, WeekdayList, DateTimeOffset.Now);
        if (next == null)
        {
            PreviewText = $"排期算不出来，检查时刻与重复 · {actions}";
            return;
        }

        var nextText = next.Value.ToString("M月d日 HH:mm");
        var repeatText = probe.Repeat switch
        {
            HomeTimerSchedule.RepeatOnce => $"执行一次，预计 {nextText}",
            HomeTimerSchedule.RepeatDaily => $"每天 {time} 执行，下一次 {nextText}",
            HomeTimerSchedule.RepeatWorkdays => $"工作日 {time} 执行，下一次 {nextText}",
            HomeTimerSchedule.RepeatWeekend => $"周末 {time} 执行，下一次 {nextText}",
            HomeTimerSchedule.RepeatCustom =>
                $"{HomeTimerSchedule.DescribeWeekdays(WeekdayList)} {time} 执行，下一次 {nextText}",
            _ => $"每{HomeTimerSchedule.WeekName(probe.Repeat)} {time} 执行，下一次 {nextText}"
        };
        PreviewText = $"保存后启用，{repeatText} · {actions}";
    }

    // ===== 保存 / 取消 / 删除 =====

    public bool IsEditingExisting => _existing != null;

    /// <summary>已有定时的显示名称：删除强确认弹窗里展示。</summary>
    public string DeleteTargetName
    {
        get
        {
            var name = (Name ?? "").Trim();
            if (name.Length > 0) return name;
            return _existing?.DisplayName ?? "这个定时";
        }
    }

    [RelayCommand]
    private void Save()
    {
        ErrorText = "";

        if (Actions.Count == 0)
        {
            ErrorText = "至少添加一条动作，否则到点没有东西可执行";
            return;
        }

        var mode = IsCountdownMode ? HomeTimerMode.Countdown
            : IsIntervalMode ? HomeTimerMode.Interval
            : IsConditionMode ? HomeTimerMode.Condition
            : HomeTimerMode.Clock;

        if (mode == HomeTimerMode.Condition && Actions.Count == 0)
        {
            ErrorText = "至少添加一条动作，否则条件满足时没有东西可执行";
            return;
        }

        if (mode == HomeTimerMode.Clock && RepeatValue == HomeTimerSchedule.RepeatCustom &&
            WeekdayList.Count == 0)
        {
            ErrorText = "自定义重复至少选一天";
            return;
        }

        HomeTimerTrigger? trigger = null;
        if (mode == HomeTimerMode.Condition)
        {
            trigger = BuildTrigger();
            if (trigger == null || !trigger.IsUsable)
            {
                ErrorText = "先选触发设备和要监听的属性";
                return;
            }
        }

        var timer = new HomeTimer
        {
            Id = TimerId,
            Name = (Name ?? "").Trim(),
            Mode = mode,
            TimeOfDay = (Time ?? new TimeSpan(22, 0, 0)).ToString(@"hh\:mm"),
            Repeat = mode == HomeTimerMode.Clock ? RepeatValue : HomeTimerSchedule.RepeatOnce,
            Weekdays = mode == HomeTimerMode.Clock && RepeatValue == HomeTimerSchedule.RepeatCustom
                ? WeekdayList
                : new List<int>(),
            CountdownSeconds = CountdownSeconds,
            IntervalSeconds = IntervalSeconds,
            Enabled = true,
            LastRunUnix = _existing?.LastRunUnix ?? 0,
            Trigger = trigger,
            Actions = Actions.Select(r => r.Model).ToList()
        };

        if (timer.Mode == HomeTimerMode.Condition)
        {
            timer.NextRunUnix = 0;
        }
        else
        {
            var next = HomeTimerSchedule.ComputeFromNow(timer, DateTimeOffset.Now);
            if (next <= 0)
            {
                ErrorText = "算不出下次执行时间，检查时刻与重复";
                return;
            }
            timer.NextRunUnix = next;
        }

        _onSave(timer);
        CloseRequested?.Invoke();
    }

    [RelayCommand]
    private void Cancel()
    {
        // 新建时在弹窗里试换的图标还没保存：取消就一起清掉，别在图标库里留垃圾
        if (IsNew) CustomIconStore.Clear(CustomIconStore.TimerScope, TimerId);
        CloseRequested?.Invoke();
    }

    /// <summary>用户已在强确认弹窗里确认：真正删除这条定时并请求关窗。</summary>
    public void DeleteConfirmed()
    {
        if (_existing == null) return;
        _onDelete(_existing);
        CloseRequested?.Invoke();
    }
}
