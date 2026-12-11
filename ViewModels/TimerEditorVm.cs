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

/// <summary>编辑弹窗里的一条已添加动作：设备名 + 这一步做什么。</summary>
public sealed partial class TimerActionRow : ObservableObject
{
    public required HomeTimerAction Model { get; init; }

    public string Title => Model.DeviceName;

    public string Caption => Model.ActionText;

    /// <summary>删除前的弱确认：第一次点 × 只标红，再点一次才真删。</summary>
    [ObservableProperty] private bool _pendingRemove;
}

/// <summary>
/// 「新建 / 编辑定时」弹窗的视图模型。只负责草稿与设备动作的组装，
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

    /// <summary>点动作行回填后，请求视图把下方编辑区滚进视野。</summary>
    public event Action? ActionEditRequested;

    public TimerEditorVm(MainViewModel host, HomeTimer? existing,
        Action<HomeTimer> onSave, Action<HomeTimer> onDelete)
    {
        _host = host;
        _existing = existing;
        _onSave = onSave;
        _onDelete = onDelete;

        ModeOptions.Add(new OptionItem { Label = "定时", Value = "clock" });
        ModeOptions.Add(new OptionItem { Label = "倒计时", Value = "countdown" });
        ModeOptions.Add(new OptionItem { Label = "循环", Value = "interval" });

        UnitOptions.Add(new OptionItem { Label = "秒", Value = "sec" });
        UnitOptions.Add(new OptionItem { Label = "分钟", Value = "min" });
        UnitOptions.Add(new OptionItem { Label = "小时", Value = "hour" });

        _filling = true;
        SelectedModeValue = "clock";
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
        }
        _filling = false;

        Actions.CollectionChanged += OnActionsChanged;
        RaiseModeFlags();
        UpdatePreview();
    }

    // ===== 基础信息 =====

    public bool IsNew => _existing == null;

    public string HeaderTitle => IsNew ? "新建定时" : "编辑定时";

    public string HeaderSubtitle => "到点由本软件直接下发设备状态";

    [ObservableProperty] private string _name = "";

    // ===== 模式 =====

    public ObservableCollection<OptionItem> ModeOptions { get; } = new();

    [ObservableProperty] private object? _selectedModeValue;

    public bool IsClockMode => ModeValue == "clock";
    public bool IsCountdownMode => ModeValue == "countdown";
    public bool IsIntervalMode => ModeValue == "interval";

    /// <summary>「② 时间 / ② 倒计时 / ② 循环」这级小标题。</summary>
    public string ModeStepLabel =>
        IsCountdownMode ? "② 倒计时" : IsIntervalMode ? "② 循环间隔" : "② 时间与重复";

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
        OnPropertyChanged(nameof(ModeStepLabel));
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

    // ===== 设备动作 =====

    public ObservableCollection<TimerActionRow> Actions { get; } = new();

    public bool HasActions => Actions.Count > 0;

    public string ActionCountText => Actions.Count == 0 ? "还没有设备动作" : $"{Actions.Count} 项设备动作";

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

    partial void OnIsEditingActionChanged(bool value) => OnPropertyChanged(nameof(ActionButtonText));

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

    public bool ShowDraftValueEditor => HasDraftValue && !DraftFixedSwitch;

    partial void OnDraftFixedSwitchChanged(bool value) => OnPropertyChanged(nameof(ShowDraftValueEditor));

    [ObservableProperty] private bool _isBusy;

    [ObservableProperty] private string _draftHint = "先选设备，再选要改的属性";

    private MijiaDevice? _device;
    private DeviceSpec? _spec;
    private SpecPropertyDef? _prop;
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

        foreach (var p in _spec.ActionWritableProperties())
        {
            // 多开开关：每一路单列「左键 开 / 左键 关」，和自动化「添加动作」同一套口径
            var keyName = DeviceActionKeys.DisplayNameOf(keyNames, p.Siid, p.Piid);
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

            // 开关量：属性本身保留「开关」，另加「开 / 关」两条固定动作，和自动化「添加动作」同一套口径
            if (p.IsBool)
            {
                CapabilityOptions.Add(new OptionItem
                {
                    Label = p.Desc,
                    Value = $"{p.Siid}.{p.Piid}",
                    Meta = p.ServiceDesc
                });
                foreach (var on in new[] { true, false })
                {
                    CapabilityOptions.Add(new OptionItem
                    {
                        Label = SwitchActionLabel(p.Desc, on),
                        Value = $"{p.Siid}.{p.Piid}#{(on ? 1 : 0)}",
                        Meta = p.ServiceDesc
                    });
                }
                continue;
            }

            CapabilityOptions.Add(new OptionItem
            {
                Label = string.IsNullOrEmpty(p.Unit) ? p.Desc : $"{p.Desc}（{p.Unit}）",
                Value = $"{p.Siid}.{p.Piid}",
                Meta = p.ServiceDesc
            });
        }

        OnPropertyChanged(nameof(HasCapabilities));
        if (CapabilityOptions.Count == 0)
        {
            DraftHint = "这台设备没有可写的属性";
            return;
        }

        // 编辑已有动作时优先回填它自己的属性；开关量按开 / 关对上拆出去的那一条
        var preferred = restore is { } a
            ? (a.Kind == "bool" ? $"{a.Siid}.{a.Piid}#{(a.BoolValue ? 1 : 0)}" : $"{a.Siid}.{a.Piid}")
            : null;
        var picked = preferred == null
            ? CapabilityOptions.FirstOrDefault()
            : CapabilityOptions.FirstOrDefault(o =>
                string.Equals(o.Value?.ToString(), preferred, StringComparison.Ordinal));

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

        var key = SelectedCapabilityKey?.ToString() ?? "";
        if (_spec == null || _device == null || key.Length == 0) return;

        // 开关量的候选带「#1 / #0」后缀：同一个属性拆成开、关两条固定动作
        bool? fixedOn = null;
        var hash = key.IndexOf('#');
        if (hash >= 0)
        {
            fixedOn = key[(hash + 1)..] == "1";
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

        DraftFixedSwitch = fixedOn.HasValue;
        var keyName = DeviceActionKeys.DisplayNameOf(DeviceActionKeys.ChannelNames(_device, _spec), siid, piid);
        DraftValue = SceneActionEditItem.Create(write, _device.Name, prop, keyName);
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

    /// <summary>点已加入的动作行：把设备 / 属性 / 值回填到编辑区，保存时原位替换。</summary>
    [RelayCommand]
    private void EditAction(TimerActionRow? row)
    {
        if (row == null) return;
        ErrorText = "";

        var action = row.Model;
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
        ErrorText = "";
        _device = device;
        SelectedDeviceLabel = device.Name;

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
        if (_device != null)
        {
            var token = ++_specLoadToken;
            _ = LoadCapabilitiesAsync(_device, token);
        }
        else
        {
            DraftHint = "先选设备，再选要改的属性";
        }
    }

    /// <summary>把 ③ 里选好的值加入动作列表；同一台设备的同一个属性只保留最后一条。</summary>
    [RelayCommand]
    private void AddAction()
    {
        ErrorText = "";
        if (DraftValue is not { } draft || _device is not { } device || _prop is not { } prop)
        {
            ErrorText = "先选设备、属性并设置值";
            return;
        }

        var action = new HomeTimerAction
        {
            Did = device.Did,
            DeviceName = device.Name,
            Siid = prop.Siid,
            Piid = prop.Piid,
            PropName = prop.Desc,
            KeyName = DeviceActionKeys.DisplayNameOf(DeviceActionKeys.ChannelNames(device, _spec), prop.Siid, prop.Piid),
            Unit = prop.Unit,
            Kind = draft.IsBool ? "bool" : draft.IsOption ? "option" : draft.IsNumber ? "number" : "text",
            BoolValue = draft.BoolValue,
            NumValue = draft.NumValue,
            TextValue = draft.TextValue,
            OptionValue = draft.OptionValue ?? 0,
            OptionLabel = draft.IsOption ? draft.Summary : ""
        };

        var row = new TimerActionRow { Model = action };
        if (_editingRow is { } editing)
        {
            // 编辑已有行：原位替换；改成和另一条重复时，先移除另一条
            var duplicate = Actions.FirstOrDefault(r =>
                !ReferenceEquals(r, editing) &&
                string.Equals(r.Model.Did, action.Did, StringComparison.Ordinal) &&
                r.Model.Siid == action.Siid && r.Model.Piid == action.Piid);
            if (duplicate != null) Actions.Remove(duplicate);

            var index = Actions.IndexOf(editing);
            if (index >= 0) Actions[index] = row;
            else Actions.Add(row);

            _editingRow = null;
            IsEditingAction = false;
            DraftHint = "已保存修改";
        }
        else
        {
            var same = Actions.FirstOrDefault(r =>
                string.Equals(r.Model.Did, action.Did, StringComparison.Ordinal) &&
                r.Model.Siid == action.Siid && r.Model.Piid == action.Piid);
            if (same != null)
            {
                Actions[Actions.IndexOf(same)] = row;
                DraftHint = "同一台设备的同一个属性只保留最后一条，已替换";
            }
            else
            {
                Actions.Add(row);
                DraftHint = "已加入，可继续给别的设备或属性添加";
            }
        }

        // 值回到默认，方便接着加同设备的下一个属性
        BuildDraft();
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
        var actions = Actions.Count == 0 ? "还没有设备动作" : $"共 {Actions.Count} 项设备动作";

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

    public string DeleteButtonText => DeleteArmed ? "确认删除" : "删除";

    [ObservableProperty] private bool _deleteArmed;

    partial void OnDeleteArmedChanged(bool value) => OnPropertyChanged(nameof(DeleteButtonText));

    [RelayCommand]
    private void Save()
    {
        ErrorText = "";

        if (Actions.Count == 0)
        {
            ErrorText = "至少添加一条设备动作，否则到点没有东西可执行";
            return;
        }

        var mode = IsCountdownMode ? HomeTimerMode.Countdown
            : IsIntervalMode ? HomeTimerMode.Interval
            : HomeTimerMode.Clock;

        if (mode == HomeTimerMode.Clock && RepeatValue == HomeTimerSchedule.RepeatCustom &&
            WeekdayList.Count == 0)
        {
            ErrorText = "自定义重复至少选一天";
            return;
        }

        var timer = new HomeTimer
        {
            Id = _existing?.Id ?? Guid.NewGuid().ToString("N"),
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
            Actions = Actions.Select(r => r.Model).ToList()
        };

        var next = HomeTimerSchedule.ComputeFromNow(timer, DateTimeOffset.Now);
        if (next <= 0)
        {
            ErrorText = "算不出下次执行时间，检查时刻与重复";
            return;
        }
        timer.NextRunUnix = next;

        _onSave(timer);
        CloseRequested?.Invoke();
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke();

    /// <summary>删除同样是二次确认：第一次点只换文案，再点才真的删。</summary>
    [RelayCommand]
    private void Delete()
    {
        if (_existing == null) return;
        if (!DeleteArmed)
        {
            DeleteArmed = true;
            return;
        }
        _onDelete(_existing);
        CloseRequested?.Invoke();
    }
}
