// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MiHomeHub.Models;

/// <summary>电饭煲 / 电热水壶面板上的一个开关项（自动保温、除氯、快速降温……）。</summary>
public sealed partial class CookingToggleItem : ObservableObject
{
    public int Siid { get; init; }
    public int Piid { get; init; }
    public required string Name { get; init; }

    /// <summary>开关文字，取规格里的中文描述（如「除氯开关」）。</summary>
    public required string Label { get; init; }

    [ObservableProperty] private bool _isOn;
    [ObservableProperty] private bool _isBusy;
}

/// <summary>
/// 电饭煲 / 压力锅 / 电热水壶 / 养生壶首屏的常用控制与状态读数（按设备规格解析）：
/// 工作状态、当前温度、剩余时间、烹饪（烧水）模式、目标温度、保温温度、各类开关，
/// 以及开始 / 停止动作。这些以前要么只躺在「高级设置」里，要么因为动作带参数而完全没有入口。
/// </summary>
public sealed class CookingControlSchema
{
    public bool Valid { get; private set; }

    /// <summary>是不是电热水壶类：界面文案用「水温 / 烧水」，其余用「温度 / 烹饪」。</summary>
    public bool IsKettle { get; private set; }

    // ===== 状态与读数 =====

    /// <summary>工作状态：值表通常就是「待机中 / 烹饪中 / 保温中 / 烹饪已完成…」。</summary>
    public int StatusSiid { get; private set; }
    public int StatusPiid { get; private set; }
    public List<SpecOptionDef> StatusOptions { get; } = new();
    public bool HasStatus => StatusPiid > 0 && StatusOptions.Count > 0;

    /// <summary>故障：0 或「无故障」视为正常，不展示。</summary>
    public int FaultSiid { get; private set; }
    public int FaultPiid { get; private set; }
    public List<SpecOptionDef> FaultOptions { get; } = new();
    public bool HasFault => FaultPiid > 0;

    /// <summary>当前温度（水壶是水温）。</summary>
    public int TempSiid { get; private set; }
    public int TempPiid { get; private set; }
    public string TempLabel { get; private set; } = "当前温度";
    public bool HasTemp => TempPiid > 0;

    /// <summary>剩余工作时间（分钟 / 秒 / 小时，按规格单位折算成分钟展示）。</summary>
    public int LeftTimeSiid { get; private set; }
    public int LeftTimePiid { get; private set; }
    public string LeftTimeUnit { get; private set; } = "";
    public bool HasLeftTime => LeftTimePiid > 0;

    public double LeftTimeToMinutes(double raw) => LeftTimeUnit switch
    {
        "秒" => raw / 60,
        "小时" => raw * 60,
        _ => raw
    };

    // ===== 模式 / 温度 =====

    public int ModeSiid { get; private set; }
    public int ModePiid { get; private set; }
    public bool ModeWritable { get; private set; }
    public string ModeTitle { get; private set; } = "烹饪模式";
    public List<AcOptionItem> Modes { get; } = new();
    public List<OptionItem> PickerOptions { get; } = new();
    public bool HasModes => ModePiid > 0 && Modes.Count > 0;
    public bool ModeUsePicker => Modes.Count > 4;
    public bool ModeUseButtons => Modes.Count <= 4;

    public int TargetTempSiid { get; private set; }
    public int TargetTempPiid { get; private set; }
    public double TargetTempMin { get; private set; } = 40;
    public double TargetTempMax { get; private set; } = 100;
    public double TargetTempStep { get; private set; } = 1;
    public string TargetTempLabel { get; private set; } = "目标温度";
    public bool HasTargetTemp => TargetTempPiid > 0;

    public int KeepWarmTempSiid { get; private set; }
    public int KeepWarmTempPiid { get; private set; }
    public double KeepWarmTempMin { get; private set; } = 40;
    public double KeepWarmTempMax { get; private set; } = 90;
    public double KeepWarmTempStep { get; private set; } = 1;
    public string KeepWarmTempLabel { get; private set; } = "保温温度";
    public bool HasKeepWarmTemp => KeepWarmTempPiid > 0;

    // ===== 开关 =====

    public List<CookingToggleItem> Toggles { get; } = new();
    public bool HasToggles => Toggles.Count > 0;

    // ===== 动作 =====

    public int StartSiid { get; private set; }
    public int StartAiid { get; private set; }
    public List<int> StartInputs { get; } = new();
    public string StartLabel { get; private set; } = "开始烹饪";
    public bool HasStart => StartAiid > 0;

    public int CancelSiid { get; private set; }
    public int CancelAiid { get; private set; }
    public string CancelLabel { get; private set; } = "停止烹饪";
    public bool HasCancel => CancelAiid > 0;

    public bool HasActions => HasStart || HasCancel;

    /// <summary>部分水壶的启动动作要带一个 mode-id 字符串：读到什么就原样带回什么。</summary>
    public int ModeIdSiid { get; private set; }
    public int ModeIdPiid { get; private set; }

    /// <summary>烹饪服务短名（cooker / kettle / health-pot / pressure-cooker…）判定。</summary>
    public static bool IsCookService(string name) =>
        name.Contains("cooker", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("kettle", StringComparison.OrdinalIgnoreCase) ||
        name is "health-pot" or "pressure-cooker" or "multifunction-cooking-pot"
            or "electric-cooker" or "rice-cooker" or "electric-kettle" or "cooker-pot";

    /// <summary>按设备规格构建面板；规格里没有烹饪类服务或没有任何可用项时返回 null。</summary>
    public static CookingControlSchema? Build(DeviceSpec spec, bool isKettle)
    {
        if (spec.Properties.Count == 0) return null;
        var cookProps = spec.Properties.Where(p => IsCookService(p.ServiceName)).ToList();
        if (cookProps.Count == 0) return null;

        // 主服务：属性最多的那个烹饪服务（通常就是 cooker / kettle）
        var mainSiid = cookProps.GroupBy(p => p.Siid)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key)
            .First().Key;
        var props = cookProps.Where(p => p.Siid == mainSiid).ToList();

        var s = new CookingControlSchema { IsKettle = isKettle };

        // 工作状态：优先叫 status 的枚举，其次按选项文案认（待机 / 烹饪 / 加热 / 保温…）
        var status = props.FirstOrDefault(p =>
                         p.Readable && p.IsNumeric && p.Options.Count > 0 && p.Name == "status")
                     ?? props.FirstOrDefault(p =>
                         p.Readable && p.IsNumeric && p.Options.Count > 0 && LooksLikeStatusOptions(p));
        if (status != null)
        {
            s.StatusSiid = status.Siid;
            s.StatusPiid = status.Piid;
            s.StatusOptions.AddRange(status.Options);
        }

        var fault = props.FirstOrDefault(p =>
            p.Readable && p.IsNumeric && p.Name is "fault" or "device-fault" or "fault-code" or "error-code" or "error");
        if (fault != null)
        {
            s.FaultSiid = fault.Siid;
            s.FaultPiid = fault.Piid;
            s.FaultOptions.AddRange(fault.Options);
        }

        var temp = props.FirstOrDefault(p => p.Readable && p.Name == "temperature")
                   ?? cookProps.FirstOrDefault(p => p.Readable && p.Name == "temperature");
        if (temp != null)
        {
            s.TempSiid = temp.Siid;
            s.TempPiid = temp.Piid;
            s.TempLabel = isKettle ? "当前水温" : "当前温度";
        }

        var left = props.FirstOrDefault(p => p.Readable && p.IsNumeric && IsLeftTimeName(p.Name))
                   ?? cookProps.FirstOrDefault(p => p.Readable && p.IsNumeric && IsLeftTimeName(p.Name));
        if (left != null)
        {
            s.LeftTimeSiid = left.Siid;
            s.LeftTimePiid = left.Piid;
            s.LeftTimeUnit = left.Unit ?? "";
        }

        // 模式：cook-mode 优先（多数电饭煲的烹饪模式），其次 mode（水壶的水质 / 烧水模式）
        var modes = props.Concat(cookProps).Distinct()
            .Where(p => p.Readable && p.IsNumeric && p.Options.Count > 0 &&
                        p.Name is "cook-mode" or "mode" or "cook-type" or "cooking-mode" or "rice-cook-mode" or "menu")
            .OrderBy(p => p.Name == "cook-mode" ? 0 : p.Name == "mode" ? 1 : 2)
            .ToList();
        var mode = modes.FirstOrDefault();
        if (mode != null)
        {
            s.ModeSiid = mode.Siid;
            s.ModePiid = mode.Piid;
            s.ModeWritable = mode.Writable;
            s.ModeTitle = isKettle ? "模式" : "烹饪模式";
            foreach (var o in mode.Options)
            {
                s.Modes.Add(new AcOptionItem { Value = o.Value, Label = o.Label });
                s.PickerOptions.Add(new OptionItem { Value = o.Value, Label = o.Label });
            }
        }

        var modeId = props.FirstOrDefault(p => p.Readable && p.Name == "mode-id");
        if (modeId != null)
        {
            s.ModeIdSiid = modeId.Siid;
            s.ModeIdPiid = modeId.Piid;
        }

        // 目标温度：可写的 target-temperature（水壶的加热温度 / 电饭煲的烹饪温度）
        var target = props.FirstOrDefault(p => p.Writable && p.IsNumeric && p.Name == "target-temperature")
                     ?? cookProps.FirstOrDefault(p => p.Writable && p.IsNumeric && p.Name == "target-temperature");
        if (target != null)
        {
            s.TargetTempSiid = target.Siid;
            s.TargetTempPiid = target.Piid;
            s.TargetTempLabel = isKettle ? "目标水温" : "目标温度";
            if (target.HasRange)
            {
                s.TargetTempMin = target.Min;
                s.TargetTempMax = target.Max;
                s.TargetTempStep = target.Step <= 0 ? 1 : target.Step;
            }
        }

        var keepWarmTemp = props
                               .Where(p => p.Writable && p.IsNumeric && IsKeepWarmTempName(p.Name))
                               .OrderBy(p => p.Name == "keep-warm-temperature" ? 0 : 1)
                               .ThenBy(p => p.Name.Length)
                               .FirstOrDefault()
                           ?? cookProps.Where(p => p.Writable && p.IsNumeric && IsKeepWarmTempName(p.Name))
                               .OrderBy(p => p.Name.Length)
                               .FirstOrDefault();
        if (keepWarmTemp != null)
        {
            s.KeepWarmTempSiid = keepWarmTemp.Siid;
            s.KeepWarmTempPiid = keepWarmTemp.Piid;
            if (keepWarmTemp.HasRange)
            {
                s.KeepWarmTempMin = keepWarmTemp.Min;
                s.KeepWarmTempMax = keepWarmTemp.Max;
                s.KeepWarmTempStep = keepWarmTemp.Step <= 0 ? 1 : keepWarmTemp.Step;
            }
        }

        // 可写 bool 开关（自动保温、除氯、速冷、纯净水保温……）；整机 on 归电源卡，不在这里重复
        foreach (var p in props.Where(p => p.Writable && p.IsBool && !p.IsOn).Take(6))
        {
            var label = !string.IsNullOrWhiteSpace(p.Desc) && p.Desc != p.Name
                ? p.Desc
                : ToggleLabelFallback(p.Name);
            s.Toggles.Add(new CookingToggleItem { Siid = p.Siid, Piid = p.Piid, Name = p.Name, Label = label });
        }

        // 动作：先找主服务的开始 / 停止
        var mainActions = spec.Actions.Where(a => a.Siid == mainSiid).ToList();
        var start = mainActions.FirstOrDefault(IsStartAction);
        if (start != null &&
            start.Inputs.All(piid => spec.FindProp(start.Siid, piid) is { } p && s.CanFillStartInput(p)))
        {
            s.StartSiid = start.Siid;
            s.StartAiid = start.Aiid;
            s.StartInputs.AddRange(start.Inputs);
            var desc = start.Desc?.Trim() ?? "";
            s.StartLabel = string.IsNullOrEmpty(desc) || desc == start.Name
                ? (isKettle ? "开始烧水" : "开始烹饪")
                : isKettle && desc is "开始烹饪" or "开始工作" ? "开始烧水" : desc;
        }

        var cancel = mainActions.FirstOrDefault(IsCancelAction);
        if (cancel != null && cancel.InputCount == 0)
        {
            s.CancelSiid = cancel.Siid;
            s.CancelAiid = cancel.Aiid;
            var desc = cancel.Desc?.Trim() ?? "";
            s.CancelLabel = string.IsNullOrEmpty(desc) || desc == cancel.Name
                ? (isKettle ? "停止加热" : "停止烹饪")
                : desc;
        }

        s.Valid = s.HasStatus || s.HasFault || s.HasTemp || s.HasLeftTime || s.HasModes ||
                  s.HasTargetTemp || s.HasKeepWarmTemp || s.HasToggles || s.HasStart || s.HasCancel;
        return s.Valid ? s : null;
    }

    private static bool LooksLikeStatusOptions(SpecPropertyDef p)
    {
        foreach (var o in p.Options)
        {
            var label = o.Label ?? "";
            var raw = o.RawLabel ?? "";
            if (label.Contains("待机") || label.Contains("烹饪") || label.Contains("加热") ||
                label.Contains("保温") || label.Contains("烧水") || label.Contains("沸腾") ||
                label.Contains("预约") || label.Contains("完成") || label.Contains("工作") ||
                label.Contains("除氯") || label.Contains("降温") || label.Contains("定温") ||
                raw.Contains("idle", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("cook", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("heat", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("boil", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("warm", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("standby", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsLeftTimeName(string name) =>
        name is "left-time" or "remain-time" or "remaining-time" or "cook-left-time"
            or "cook-remain-time" or "left-time-minute"
        || (name.EndsWith("left-time", StringComparison.Ordinal) &&
            !name.Contains("keep-warm", StringComparison.Ordinal) &&
            !name.Contains("reservation", StringComparison.Ordinal) &&
            !name.Contains("appoint", StringComparison.Ordinal));

    private static bool IsKeepWarmTempName(string name) =>
        name.Contains("keep-warm", StringComparison.Ordinal) &&
        name.Contains("temp", StringComparison.Ordinal);

    private static bool IsStartAction(SpecActionDef a)
    {
        if (a.Name.Contains("recipe", StringComparison.OrdinalIgnoreCase) ||
            a.Name.Contains("check", StringComparison.OrdinalIgnoreCase))
            return false;
        return a.Name is "start-cook" or "start-heating" or "start-heat" or "start-boil"
                   or "cook-start" or "start-work"
               || a.Desc is "开始烹饪" or "开始加热" or "开始烧水" or "开始煮沸" or "开始煮饭";
    }

    private static bool IsCancelAction(SpecActionDef a) =>
        a.Name is "cancel-cooking" or "cancel-cook" or "cooking-cancel" or "stop-cook"
            or "stop-work" or "stop-heating" or "stop-boil" or "stop"
        || a.Desc is "停止烹饪" or "取消烹饪" or "停止加热" or "停止工作";

    private static string ToggleLabelFallback(string name) => name switch
    {
        "auto-keep-warm" => "自动保温",
        "keep-warm" => "保温",
        "dechlorination" => "除氯",
        "rapid-cooling" => "快速降温",
        "pure-water-keep-warm" => "纯净水保温",
        _ => name
    };

    /// <summary>这条属性能否作为启动动作的入参：模式 / mode-id / 目标温度 / 保温温度 / 已知开关。</summary>
    internal bool CanFillStartInput(SpecPropertyDef p)
    {
        if (p.Name == "mode-id") return true;
        if (p.IsBool) return Toggles.Any(t => t.Siid == p.Siid && t.Piid == p.Piid);
        if (!p.IsNumeric) return false;
        if (HasModes && p.Siid == ModeSiid && p.Piid == ModePiid) return true;
        if (p.Options.Count > 0 && p.Name is "cook-mode" or "mode" or "cook-type") return true;
        if (p.Name == "target-temperature") return true;
        if (IsKeepWarmTempName(p.Name)) return true;
        return false;
    }

    /// <summary>这条属性已经被首屏面板覆盖，高级设置里不再重复铺一行。</summary>
    public bool Covers(SpecPropertyDef p)
    {
        if (HasStatus && p.Siid == StatusSiid && p.Piid == StatusPiid) return true;
        if (HasFault && p.Siid == FaultSiid && p.Piid == FaultPiid) return true;
        if (HasTemp && p.Siid == TempSiid && p.Piid == TempPiid) return true;
        if (HasLeftTime && p.Siid == LeftTimeSiid && p.Piid == LeftTimePiid) return true;
        if (HasModes && p.Siid == ModeSiid && p.Piid == ModePiid) return true;
        if (HasTargetTemp && p.Siid == TargetTempSiid && p.Piid == TargetTempPiid) return true;
        if (HasKeepWarmTemp && p.Siid == KeepWarmTempSiid && p.Piid == KeepWarmTempPiid) return true;
        return Toggles.Any(t => t.Siid == p.Siid && t.Piid == p.Piid);
    }

    /// <summary>该动作已经作为面板按钮铺过，动作格不再重复一枚。</summary>
    public bool CoversAction(SpecActionDef a) =>
        (HasStart && a.Siid == StartSiid && a.Aiid == StartAiid) ||
        (HasCancel && a.Siid == CancelSiid && a.Aiid == CancelAiid);

    /// <summary>抽屉打开时要读的键：状态 / 故障 / 温度 / 剩余时间 / 模式 / 温度参数 / 开关。</summary>
    public IEnumerable<(int Siid, int Piid)> PollKeys()
    {
        var seen = new HashSet<(int, int)>();
        foreach (var key in KeyList())
            if (seen.Add(key))
                yield return key;
    }

    private IEnumerable<(int Siid, int Piid)> KeyList()
    {
        if (HasStatus) yield return (StatusSiid, StatusPiid);
        if (HasFault) yield return (FaultSiid, FaultPiid);
        if (HasTemp) yield return (TempSiid, TempPiid);
        if (HasLeftTime) yield return (LeftTimeSiid, LeftTimePiid);
        if (HasModes) yield return (ModeSiid, ModePiid);
        if (HasTargetTemp) yield return (TargetTempSiid, TargetTempPiid);
        if (HasKeepWarmTemp) yield return (KeepWarmTempSiid, KeepWarmTempPiid);
        foreach (var t in Toggles) yield return (t.Siid, t.Piid);
        if (ModeIdPiid > 0) yield return (ModeIdSiid, ModeIdPiid);
    }
}