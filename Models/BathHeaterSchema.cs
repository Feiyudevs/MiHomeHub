// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MiHomeHub.Models;

/// <summary>浴霸常用功能的语义分类，用来决定前排按钮的名字、图标与排序。</summary>
public enum BathFunctionKind
{
    Light,
    NightLight,
    Heat,
    QuickHeat,
    Blow,
    Ventilation,
    Dry,
    Defog,
    QuickDefog,
    Shower,
    Disinfect,
    Swing,
    Other
}

/// <summary>
/// 浴霸顶部的一枚常用功能按钮：照明 / 夜灯 / 取暖 / 吹风 / 换气……
/// 可能落在一条 bool 属性上，也可能落在 ptc-bath-heater 的模式枚举上
/// （单电机浴霸的取暖、吹风、换气互斥，就是同一个 mode 的几个取值）。
/// </summary>
public sealed partial class BathFunctionState : ObservableObject
{
    public required BathFunctionKind Kind { get; init; }
    public required string Label { get; init; }

    public int Siid { get; init; }
    public int Piid { get; init; }

    /// <summary>true 表示写的是模式枚举；false 表示写 bool。</summary>
    public bool IsMode { get; init; }

    /// <summary>模式枚举里代表「开启这项功能」的取值（非模式属性恒为 0）。</summary>
    public int OnValue { get; init; }

    /// <summary>模式枚举里代表「关闭这项功能」的取值，一般是待机 / 空场景。</summary>
    public int OffValue { get; init; }

    /// <summary>这项功能依赖照明总开关（light.mode 里的夜灯档）：灯关着就不算开。</summary>
    public bool RequiresLight { get; init; }

    /// <summary>所属设备：状态变化时通知它刷新「当前开着什么」的摘要。</summary>
    public MijiaDevice? Device { get; init; }

    [ObservableProperty] private bool _isOn;
    [ObservableProperty] private bool _isBusy;

    partial void OnIsOnChanged(bool value)
    {
        OnPropertyChanged(nameof(StateText));
        Device?.NotifyBathStateChanged();
    }

    public string StateText => IsOn ? "开" : "关";

    public bool IsLight => Kind == BathFunctionKind.Light;

    // 每个功能一身自己的色调（暖黄 / 靛蓝 / 橙 / 天青 / 青绿 / 黄绿 / 雾蓝 / 蓝 / 紫 / 青），
    // XAML 靠这些布尔挂上对应的 t-* class，一处定义、模板不写色值。
    public bool TintAmber => Kind == BathFunctionKind.Light;
    public bool TintIndigo => Kind == BathFunctionKind.NightLight;
    public bool TintOrange => Kind is BathFunctionKind.Heat or BathFunctionKind.QuickHeat;
    public bool TintSky => Kind == BathFunctionKind.Blow;
    public bool TintTeal => Kind == BathFunctionKind.Ventilation;
    public bool TintLime => Kind is BathFunctionKind.Dry or BathFunctionKind.Defog or BathFunctionKind.QuickDefog;
    public bool TintBlue => Kind == BathFunctionKind.Shower;
    public bool TintViolet => Kind == BathFunctionKind.Disinfect;
    public bool TintCyan => Kind == BathFunctionKind.Swing;

    public Geometry IconGeometry => BathHeaterIcons.For(Kind);
}

/// <summary>
/// 从设备 MIoT 规格解析出的浴霸控制参数。不同型号差别很大：
/// 照明一定有 light.on；夜灯可能在 night-light-switch，也可能只是 light.mode 的「夜灯」档；
/// 取暖 / 吹风 / 换气多数是 ptc-bath-heater.mode 的枚举，双电机机型另有 ventilation 布尔；
/// 档位、摆风、目标温度则按型号有无决定。这里全部按规格生成，不写死 siid/piid。
/// </summary>
public sealed class BathHeaterSchema
{
    /// <summary>顶部按常用顺序排列的功能按钮。</summary>
    public List<BathFunctionState> Functions { get; } = new();

    /// <summary>顶部按钮最多三列；功能少时按实际数量铺，4 枚排成 2×2，避免末尾孤零零一枚。</summary>
    public int FunctionColumns => Functions.Count switch
    {
        <= 1 => 1,
        2 => 2,
        4 => 2,
        _ => 3
    };

    /// <summary>取暖档位（弱暖 / 强暖 / 恒温），按型号的 value-list 生成。</summary>
    public int HeatLevelSiid { get; private set; }
    public int HeatLevelPiid { get; private set; }
    public List<AcOptionItem> HeatLevels { get; } = new();

    /// <summary>吹风 / 换气档位（低风 / 高风……）。</summary>
    public int FanLevelSiid { get; private set; }
    public int FanLevelPiid { get; private set; }
    public List<AcOptionItem> FanLevels { get; } = new();

    /// <summary>部分浴霸把吹风、换气各做一条独立档位（blow-level / ventilation-level）。</summary>
    public int BlowLevelSiid { get; private set; }
    public int BlowLevelPiid { get; private set; }
    public List<AcOptionItem> BlowLevels { get; } = new();

    public int VentLevelSiid { get; private set; }
    public int VentLevelPiid { get; private set; }
    public List<AcOptionItem> VentLevels { get; } = new();

    /// <summary>取暖目标温度（部分型号可调，30–45℃ 之类）。</summary>
    public int TargetTempSiid { get; private set; }
    public int TargetTempPiid { get; private set; }
    public double TargetTempMin { get; private set; } = 35;
    public double TargetTempMax { get; private set; } = 45;
    public double TargetTempStep { get; private set; } = 1;

    /// <summary>「停止 / 关闭浴霸」动作：关掉除照明外的全部功能，洗完澡一键收尾。</summary>
    public int StopSiid { get; private set; }
    public int StopAiid { get; private set; }

    /// <summary>
    /// PTC 模式枚举。即使顶部只挑常用档做成按钮，高级设置里仍保留完整模式下拉；
    /// 选了淋浴 / 工作中这类没做成按钮的档时，用 <see cref="RawModeText"/> 在标题旁说明。
    /// </summary>
    public int ModeSiid { get; private set; }
    public int ModePiid { get; private set; }
    public int ModeIdleValue { get; private set; }
    public bool HasMode => ModePiid > 0;

    private readonly Dictionary<int, string> _modeLabels = new();

    /// <summary>当前模式里没有对应顶部按钮时显示的名字（淋浴 / 工作中……）。</summary>
    public string RawModeText { get; private set; } = "";

    public bool ApplyRawMode(int value)
    {
        if (!HasMode) return false;
        var next = value == ModeIdleValue ? "" : _modeLabels.GetValueOrDefault(value, "");
        if (string.Equals(RawModeText, next, StringComparison.Ordinal)) return false;
        RawModeText = next;
        return true;
    }

    public void ClearRawMode() => RawModeText = "";

    public bool HasHeatLevels => HeatLevels.Count > 1;
    public bool HasFanLevels => FanLevels.Count > 1;
    public bool HasBlowLevels => BlowLevels.Count > 1;
    public bool HasVentLevels => VentLevels.Count > 1;
    public bool HasTargetTemp => TargetTempPiid > 0;
    public bool HasStopAction => StopAiid > 0;

    public bool Valid => Functions.Count > 0 || HasHeatLevels || HasFanLevels || HasBlowLevels ||
                         HasVentLevels || HasTargetTemp;

    /// <summary>已经在顶部按钮 / 档位行里出现过的属性，高级设置里不再重复铺一遍。</summary>
    private readonly HashSet<(int Siid, int Piid)> _covered = new();
    private void Cover(int siid, int piid) => _covered.Add((siid, piid));
    public bool Covers(SpecPropertyDef p) => _covered.Contains((p.Siid, p.Piid));

    /// <summary>当前开着哪些功能，给顶部卡片标题右侧做一句摘要。</summary>
    public string StatusText
    {
        get
        {
            var lightOn = Functions.Any(f => f.IsLight && f.IsOn);
            var active = Functions.Where(f => !f.IsLight && f.IsOn).Select(f => f.Label).ToList();
            if (active.Count > 0)
            {
                if (lightOn) active.Insert(0, "照明");
                return string.Join(" · ", active);
            }
            // 高级设置里选了淋浴 / 工作中这类没做成按钮的模式，也要在标题旁说清楚
            if (!string.IsNullOrEmpty(RawModeText))
                return lightOn ? $"照明 · {RawModeText}" : RawModeText;
            return lightOn ? "照明" : "全部关闭";
        }
    }

    public BathFunctionState? Light => Functions.FirstOrDefault(f => f.Kind == BathFunctionKind.Light);

    /// <summary>打开抽屉 / 轮询时需要读的属性（同一属性只读一次）。</summary>
    public IEnumerable<(int Siid, int Piid)> PollKeys()
    {
        var seen = new HashSet<(int, int)>();
        foreach (var f in Functions)
        {
            if (seen.Add((f.Siid, f.Piid))) yield return (f.Siid, f.Piid);
        }
        if (HeatLevelPiid > 0 && seen.Add((HeatLevelSiid, HeatLevelPiid)))
            yield return (HeatLevelSiid, HeatLevelPiid);        if (FanLevelPiid > 0 && seen.Add((FanLevelSiid, FanLevelPiid)))
            yield return (FanLevelSiid, FanLevelPiid);
        if (BlowLevelPiid > 0 && seen.Add((BlowLevelSiid, BlowLevelPiid)))
            yield return (BlowLevelSiid, BlowLevelPiid);
        if (VentLevelPiid > 0 && seen.Add((VentLevelSiid, VentLevelPiid)))
            yield return (VentLevelSiid, VentLevelPiid);
        if (TargetTempPiid > 0 && seen.Add((TargetTempSiid, TargetTempPiid)))
            yield return (TargetTempSiid, TargetTempPiid);
        // 完整模式下拉 / 淋浴这类没做成按钮的档，也要读回来更新标题摘要
        if (ModePiid > 0 && seen.Add((ModeSiid, ModePiid)))
            yield return (ModeSiid, ModePiid);
    }

    /// <summary>按规格生成浴霸控制模型；不是浴霸或规格里没有可用控制项时返回 null。</summary>
    public static BathHeaterSchema? Build(MijiaDevice device, DeviceSpec spec)
    {
        if (!device.IsBathHeater) return null;

        var schema = new BathHeaterSchema();
        var functions = new List<BathFunctionState>();

        // ===== 照明：整机开关实际控的就是这盏灯 =====
        var lightOn = spec.Properties.FirstOrDefault(p =>
            p.Writable && p.IsBool && p.IsOn && IsLightService(p.ServiceName));
        if (lightOn != null)
        {
            functions.Add(NewFunction(device, BathFunctionKind.Light, "照明", lightOn));
            schema.Cover(lightOn.Siid, lightOn.Piid);
        }

        // ===== 夜灯：优先独立开关，其次 light.mode 里的「夜灯」档 =====
        var lightMode = spec.Properties.FirstOrDefault(p =>
            p.Writable && p.IsNumeric && p.Options.Count > 0 && p.Name == "mode" &&
            IsLightService(p.ServiceName));
        var nightBool = spec.Properties.FirstOrDefault(p =>
            p.Writable && p.IsBool &&
            (p.Name is "night-light-switch" or "night-light" or "night-light-on"
             || (p.IsOn && p.ServiceName.Contains("night", StringComparison.Ordinal))));
        if (nightBool != null)
        {
            functions.Add(NewFunction(device, BathFunctionKind.NightLight, "夜灯", nightBool));
            schema.Cover(nightBool.Siid, nightBool.Piid);
        }
        else if (lightMode != null && lightMode.Options.Count > 1)
        {
            var night = FindOption(lightMode, "夜灯", "夜晚", "夜间", "月光", "night");
            if (night != null)
            {
                // 关夜灯回到日光 / 明亮；都没有就退回第一个别的档，别把灯整个关掉
                var day = FindOption(lightMode, "日光", "明亮", "lighting", "day", "normal")
                          ?? lightMode.Options.FirstOrDefault(o => o.Value != night.Value);
                functions.Add(NewModeFunction(device, BathFunctionKind.NightLight, "夜灯",
                    lightMode, night.Value, day?.Value ?? 0, requiresLight: true));
                // light.mode 还有日光 / 明亮等其他档，不整条藏掉，高级设置里保留完整模式选择
            }
        }

        // ===== 取暖 / 吹风 / 换气：优先 ptc-bath-heater 的模式枚举 =====
        var ptcProps = spec.Properties
            .Where(p => IsPtcService(p.ServiceName))
            .ToList();
        var ptcMode = ptcProps.FirstOrDefault(p =>
            p.Writable && p.IsNumeric && p.Options.Count > 0 && p.Name == "mode");
        var heatBool = ptcProps.FirstOrDefault(p =>
            p.Writable && p.IsBool && IsHeatName(p.Name));
        var ventBool = ptcProps.FirstOrDefault(p =>
            p.Writable && p.IsBool && IsVentName(p.Name));
        var blowBool = ptcProps.FirstOrDefault(p =>
            p.Writable && p.IsBool &&
            (p.Name is "blow" or "blowing" or "blow-on" or "breeze" or "fan"));
        var dryBool = ptcProps.FirstOrDefault(p =>
            p.Writable && p.IsBool &&
            (p.Name is "dryer" or "dry" or "drying" or "dry-on"));
        var heaterOn = ptcProps.FirstOrDefault(p =>
            p.Writable && p.IsBool && p.IsOn);

        var modeFunctions = new List<BathFunctionState>();
        if (ptcMode != null)
        {
            var idle = FindIdleOption(ptcMode);
            var idleValue = idle?.Value ?? 0;
            schema.ModeSiid = ptcMode.Siid;
            schema.ModePiid = ptcMode.Piid;
            schema.ModeIdleValue = idleValue;
            foreach (var opt in ptcMode.Options)
            {
                if (IsIdleOption(opt)) continue;
                var kind = ClassifyMode(opt);
                schema._modeLabels[opt.Value] = kind == BathFunctionKind.Other
                    ? (string.IsNullOrWhiteSpace(opt.Label) ? "模式" : opt.Label)
                    : LabelFor(kind, opt);
            }

            // 只把常用档位做成顶部按钮；同类只留一个（优先非「快速 / 速热」版本），
            // 淋浴、杀菌这类冷门档留在高级设置的模式下拉里，不把顶部铺成按钮墙
            var selected = new Dictionary<BathFunctionKind, (SpecOptionDef Opt, BathFunctionKind Original)>();
            var anyUntiled = false;
            foreach (var opt in ptcMode.Options)
            {
                if (IsIdleOption(opt)) continue;
                var kind = ClassifyMode(opt);
                if (kind is BathFunctionKind.Shower or BathFunctionKind.Disinfect or BathFunctionKind.Other)
                {
                    anyUntiled = true;
                    continue;
                }

                var canonical = kind switch
                {
                    BathFunctionKind.QuickHeat => BathFunctionKind.Heat,
                    BathFunctionKind.QuickDefog => BathFunctionKind.Defog,
                    _ => kind
                };

                // 已有独立的布尔开关时，模式里同名的那一档不再重复出按钮，也不算漏档
                if (canonical == BathFunctionKind.Ventilation && ventBool != null) continue;
                if (canonical == BathFunctionKind.Heat && heatBool != null) continue;
                if (canonical == BathFunctionKind.Blow && blowBool != null) continue;
                if (canonical == BathFunctionKind.Dry && dryBool != null) continue;

                if (selected.TryGetValue(canonical, out var existing))
                {
                    // 同类第二档（例如「除雾」与「快速除雾」）只保留一个，另一个留在高级设置
                    if (IsQuickVariant(existing.Original) && !IsQuickVariant(kind))
                        selected[canonical] = (opt, kind);
                    anyUntiled = true;
                    continue;
                }
                selected[canonical] = (opt, kind);
            }

            foreach (var (canonical, entry) in selected)
            {
                var label = canonical switch
                {
                    BathFunctionKind.Heat when entry.Original == BathFunctionKind.QuickHeat => "速热",
                    BathFunctionKind.Defog when entry.Original == BathFunctionKind.QuickDefog => "快速除雾",
                    _ => LabelFor(canonical, entry.Opt)
                };
                modeFunctions.Add(NewModeFunction(device, canonical, label, ptcMode,
                    entry.Opt.Value, idleValue));
            }

            // 每个非待机档都做成了按钮，高级设置才藏掉「模式」下拉；
            // 还有没上顶部的档位就保留整条下拉，冷门功能不至于丢
            if (!anyUntiled)
                schema.Cover(ptcMode.Siid, ptcMode.Piid);
        }

        if (heatBool != null)
        {
            if (!HasKind(modeFunctions, BathFunctionKind.Heat) &&
                !HasKind(modeFunctions, BathFunctionKind.QuickHeat))
                modeFunctions.Add(NewFunction(device, BathFunctionKind.Heat, "取暖", heatBool));
            schema.Cover(heatBool.Siid, heatBool.Piid);
        }
        else if (heaterOn != null &&
                 !HasKind(modeFunctions, BathFunctionKind.Heat) &&
                 !HasKind(modeFunctions, BathFunctionKind.QuickHeat) &&
                 !HasKind(modeFunctions, BathFunctionKind.Blow))
        {
            // 没有模式枚举的老机型：ptc 服务的整机 on 就代表取暖
            modeFunctions.Add(NewFunction(device, BathFunctionKind.Heat, "取暖", heaterOn));
            schema.Cover(heaterOn.Siid, heaterOn.Piid);
        }

        if (ventBool != null)
        {
            if (!HasKind(modeFunctions, BathFunctionKind.Ventilation))
                modeFunctions.Add(NewFunction(device, BathFunctionKind.Ventilation, "换气", ventBool));
            schema.Cover(ventBool.Siid, ventBool.Piid);
        }

        // 吹风：很多浴霸（TCL / 雷士）是 ptc 服务里一条独立的 blow 布尔，
        // 不是模式枚举里的 Fan 档
        if (blowBool != null)
        {
            if (!HasKind(modeFunctions, BathFunctionKind.Blow))
                modeFunctions.Add(NewFunction(device, BathFunctionKind.Blow, "吹风", blowBool));
            schema.Cover(blowBool.Siid, blowBool.Piid);
        }

        // 干燥：雷士这类机型另有 dryer 布尔，比模式里的 Dry 档更直接
        if (dryBool != null)
        {
            if (!HasKind(modeFunctions, BathFunctionKind.Dry))
                modeFunctions.Add(NewFunction(device, BathFunctionKind.Dry, "干燥", dryBool));
            schema.Cover(dryBool.Siid, dryBool.Piid);
        }

        // 独立换气服务（ventilation / exhaust-fan）的 on
        var ventOn = spec.Properties.FirstOrDefault(p =>
            p.Writable && p.IsBool && p.IsOn &&
            p.ServiceName.Contains("vent", StringComparison.OrdinalIgnoreCase));
        if (ventOn != null && !HasKind(modeFunctions, BathFunctionKind.Ventilation))
        {
            modeFunctions.Add(NewFunction(device, BathFunctionKind.Ventilation, "换气", ventOn));
            schema.Cover(ventOn.Siid, ventOn.Piid);
        }

        // 吹风：模式枚举里没有 Fan 档时，才用 fan-control / fan 服务的独立 on
        var fanOn = spec.Properties.FirstOrDefault(p =>
            p.Writable && p.IsBool && p.IsOn &&
            (p.ServiceName.Contains("fan", StringComparison.OrdinalIgnoreCase) ||
             p.ServiceName.Contains("wind", StringComparison.OrdinalIgnoreCase)));
        if (fanOn != null && !HasKind(modeFunctions, BathFunctionKind.Blow))
        {
            modeFunctions.Add(NewFunction(device, BathFunctionKind.Blow, "吹风", fanOn));
            schema.Cover(fanOn.Siid, fanOn.Piid);
        }

        // 摆风：浴霸的扫风开关，和吹风分开控制；雷士这类写成 baiyie（摆页设置）
        var swing = spec.Properties.FirstOrDefault(p =>
            p.Writable && p.IsBool &&
            (p.Name is "horizontal-swing" or "swing" or "swing-horizontal" or "vertical-swing"
                       or "baiyie" or "page-swing" or "swing-page"));
        if (swing != null)
        {
            modeFunctions.Add(NewFunction(device, BathFunctionKind.Swing, "摆风", swing));
            schema.Cover(swing.Siid, swing.Piid);
        }

        functions.AddRange(modeFunctions);

        // 同一功能只留一枚按钮；按常用顺序排（照明、夜灯、取暖、速热、吹风、换气、干燥、除雾……）
        var ordered = functions
            .Select((f, i) => (f, i))
            .GroupBy(x => x.f.Kind)
            .Select(g => g.First())
            .OrderBy(x => Rank(x.f.Kind))
            .ThenBy(x => x.i)
            .Select(x => x.f);
        schema.Functions.AddRange(ordered);

        // ===== 取暖档位 / 风速档位 =====
        var heatLevel = ptcProps.FirstOrDefault(p =>
            p.Writable && p.IsNumeric && p.Options.Count > 1 &&
            (p.Name is "heat-level" or "heating-level" or "warm-level" or "heat-gear"));
        if (heatLevel != null)
        {
            schema.HeatLevelSiid = heatLevel.Siid;
            schema.HeatLevelPiid = heatLevel.Piid;
            foreach (var o in heatLevel.Options)
                schema.HeatLevels.Add(new AcOptionItem { Value = o.Value, Label = o.Label });
            schema.Cover(heatLevel.Siid, heatLevel.Piid);
        }

        var fanLevel = spec.Properties.FirstOrDefault(p =>
            p.Writable && p.IsNumeric && p.Options.Count > 1 &&
            (p.Name is "fan-level" or "wind-level" or "fan-speed") &&
            (p.ServiceName.Contains("fan", StringComparison.OrdinalIgnoreCase) ||
             p.ServiceName.Contains("wind", StringComparison.OrdinalIgnoreCase)));
        if (fanLevel != null)
        {
            schema.FanLevelSiid = fanLevel.Siid;
            schema.FanLevelPiid = fanLevel.Piid;
            foreach (var o in fanLevel.Options)
                schema.FanLevels.Add(new AcOptionItem { Value = o.Value, Label = o.Label });
            schema.Cover(fanLevel.Siid, fanLevel.Piid);
        }

        // 雷士这类机型把吹风、换气档位放在产品设置服务里，名字是 blow-level / ventilation-level
        var blowLevel = spec.Properties.FirstOrDefault(p =>
            p.Writable && p.IsNumeric && p.Options.Count > 1 &&
            (p.Name is "blow-level" or "blow-speed" or "blow-gear"));
        if (blowLevel != null)
        {
            schema.BlowLevelSiid = blowLevel.Siid;
            schema.BlowLevelPiid = blowLevel.Piid;
            foreach (var o in blowLevel.Options)
                schema.BlowLevels.Add(new AcOptionItem { Value = o.Value, Label = o.Label });
            schema.Cover(blowLevel.Siid, blowLevel.Piid);
        }

        var ventLevel = spec.Properties.FirstOrDefault(p =>
            p.Writable && p.IsNumeric && p.Options.Count > 1 &&
            (p.Name is "ventilation-level" or "vent-level" or "exhaust-level"));
        if (ventLevel != null)
        {
            schema.VentLevelSiid = ventLevel.Siid;
            schema.VentLevelPiid = ventLevel.Piid;
            foreach (var o in ventLevel.Options)
                schema.VentLevels.Add(new AcOptionItem { Value = o.Value, Label = o.Label });
            schema.Cover(ventLevel.Siid, ventLevel.Piid);
        }

        // ===== 目标温度 =====
        var target = ptcProps.FirstOrDefault(p =>
            p.Writable && p.IsNumeric && p.HasRange &&
            (p.Name is "target-temperature" or "target-temp"));
        if (target != null)
        {
            schema.TargetTempSiid = target.Siid;
            schema.TargetTempPiid = target.Piid;
            schema.TargetTempMin = target.Min > 0 ? target.Min : 35;
            schema.TargetTempMax = target.Max > schema.TargetTempMin ? target.Max : schema.TargetTempMin + 10;
            schema.TargetTempStep = target.Step > 0 ? target.Step : 1;
            schema.Cover(target.Siid, target.Piid);
        }

        // ===== 一键关掉除照明外的功能 =====
        var ptcSiid = ptcProps.FirstOrDefault()?.Siid ?? 0;
        var stop = spec.Actions.FirstOrDefault(a =>
            (a.Name is "stop-working" or "stop") &&
            (ptcSiid == 0 || a.Siid == ptcSiid));
        if (stop != null)
        {
            schema.StopSiid = stop.Siid;
            schema.StopAiid = stop.Aiid;
        }

        return schema.Valid ? schema : null;
    }

    private static BathFunctionState NewFunction(MijiaDevice device, BathFunctionKind kind,
        string label, SpecPropertyDef prop) => new()
    {
        Kind = kind,
        Label = label,
        Siid = prop.Siid,
        Piid = prop.Piid,
        Device = device
    };

    private static BathFunctionState NewModeFunction(MijiaDevice device, BathFunctionKind kind,
        string label, SpecPropertyDef mode, int onValue, int offValue, bool requiresLight = false) => new()
    {
        Kind = kind,
        Label = label,
        Siid = mode.Siid,
        Piid = mode.Piid,
        IsMode = true,
        OnValue = onValue,
        OffValue = offValue,
        RequiresLight = requiresLight,
        Device = device
    };

    private static bool HasKind(List<BathFunctionState> list, BathFunctionKind kind) =>
        list.Any(f => f.Kind == kind);

    /// <summary>同类里的「快速 / 速热」变体：只留一个时优先普通档。</summary>
    private static bool IsQuickVariant(BathFunctionKind kind) =>
        kind is BathFunctionKind.QuickHeat or BathFunctionKind.QuickDefog;

    /// <summary>灯服务：标准叫 light，部分浴霸写成 light-bath-heater / bath-heater-light。</summary>
    public static bool IsLightService(string name) =>
        name is "light" or "lamp" ||
        ((name.StartsWith("light-", StringComparison.Ordinal) ||
          name.EndsWith("-light", StringComparison.Ordinal)) &&
         !name.Contains("night", StringComparison.Ordinal));

    /// <summary>PTC / 浴霸主服务：标准叫 ptc-bath-heater，部分厂商写法不同；灯与夜灯服务不算。</summary>
    private static bool IsPtcService(string name) =>
        !IsLightService(name) &&
        (name.Contains("ptc", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("bath-heater", StringComparison.OrdinalIgnoreCase) ||
         name is "heater" or "bath-heater" or "warm-air-blower");

    private static bool IsHeatName(string name) =>
        name is "heating" or "heat" or "warm" or "heating-on";

    private static bool IsVentName(string name) =>
        name is "ventilation" or "ventilate" or "exhaust" or "ventilation-on" or "vent";

    /// <summary>一个模式选项属于哪种常用功能。中英文标签都认，英文规格机不会漏。</summary>
    private static BathFunctionKind ClassifyMode(SpecOptionDef opt)
    {
        if (HasAny(opt, "快速除雾", "quick defog", "quick-defog")) return BathFunctionKind.QuickDefog;
        if (HasAny(opt, "除雾", "防雾", "defog", "anti-fog")) return BathFunctionKind.Defog;
        if (HasAny(opt, "速热", "快速制热", "quick heat", "quick-heat", "boost heat"))
            return BathFunctionKind.QuickHeat;
        if (HasAny(opt, "制热", "取暖", "暖风", "heat", "heating", "warm")) return BathFunctionKind.Heat;
        if (HasAny(opt, "吹风", "送风", "风扇", "fan", "blow", "breeze")) return BathFunctionKind.Blow;
        if (HasAny(opt, "换气", "排气", "排风", "ventilat", "exhaust")) return BathFunctionKind.Ventilation;
        if (HasAny(opt, "干燥", "烘干", "dry", "drying")) return BathFunctionKind.Dry;
        if (HasAny(opt, "淋浴", "shower")) return BathFunctionKind.Shower;
        if (HasAny(opt, "杀菌", "消毒", "disinfect", "steriliz")) return BathFunctionKind.Disinfect;
        return BathFunctionKind.Other;
    }

    private static bool IsIdleOption(SpecOptionDef opt) =>
        HasAny(opt, "待机", "关闭", "停止", "空场景", "无模式", "idle", "none", "off", "standby");

    private static SpecOptionDef? FindIdleOption(SpecPropertyDef mode) =>
        mode.Options.FirstOrDefault(IsIdleOption) ??
        mode.Options.FirstOrDefault(o => o.Value == 0);

    private static SpecOptionDef? FindOption(SpecPropertyDef prop, params string[] keys) =>
        prop.Options.FirstOrDefault(o => HasAny(o, keys));

    private static bool HasAny(SpecOptionDef opt, params string[] keys) =>
        keys.Any(k =>
            opt.Label.Contains(k, StringComparison.OrdinalIgnoreCase) ||
            opt.RawLabel.Contains(k, StringComparison.OrdinalIgnoreCase));

    /// <summary>常用功能的排序：越常用的越靠前。</summary>
    private static int Rank(BathFunctionKind kind) => kind switch
    {
        BathFunctionKind.Light => 0,
        BathFunctionKind.NightLight => 1,
        BathFunctionKind.Heat => 2,
        BathFunctionKind.QuickHeat => 3,
        BathFunctionKind.Blow => 4,
        BathFunctionKind.Ventilation => 5,
        BathFunctionKind.Dry => 6,
        BathFunctionKind.Defog => 7,
        BathFunctionKind.QuickDefog => 8,
        BathFunctionKind.Shower => 9,
        BathFunctionKind.Disinfect => 10,
        BathFunctionKind.Swing => 11,
        _ => 12
    };

    /// <summary>固定功能用固定中文名；未知模式沿用规格里的标签。</summary>
    private static string LabelFor(BathFunctionKind kind, SpecOptionDef opt) => kind switch
    {
        BathFunctionKind.Heat => "取暖",
        BathFunctionKind.QuickHeat => "速热",
        BathFunctionKind.Blow => "吹风",
        BathFunctionKind.Ventilation => "换气",
        BathFunctionKind.Dry => "干燥",
        BathFunctionKind.Defog => "除雾",
        BathFunctionKind.QuickDefog => "快速除雾",
        BathFunctionKind.Shower => "淋浴",
        BathFunctionKind.Disinfect => "杀菌",
        _ => string.IsNullOrWhiteSpace(opt.Label) ? "模式" : opt.Label
    };
}

/// <summary>浴霸功能按钮的线稿图标（24 网格、圆头描边），与设备卡图标同一套画法。</summary>
public static class BathHeaterIcons
{
    // 统一 24×24 视觉网格、图形围绕 (12,12) 排布；XAML 里不再拉伸，避免每个图标缩放比例不同导致偏心。
    private const string Light =
        "M15,14 C15.2,13 15.7,12.3 16.5,11.5 C17.5,10.6 18,9.3 18,8 A6,6 0 0 0 6,8 " +
        "C6,9 6.2,10.2 7.5,11.5 C8.2,12.2 8.8,13 9,14 M9,18 H15 M10,22 H14";
    private const string Moon = "M12,3 A6,6 0 0 0 21,12 A9,9 0 1 1 12,3 Z";
    private const string Heat =
        "M8.5 14.5A2.5 2.5 0 0 0 11 12c0-1.38-.5-2-1-3-1.072-2.143-.224-4.054 2-6 " +
        ".5 2.5 2 4.9 4 6.5 2 1.6 3 3.5 3 5.5a7 7 0 1 1-14 0c0-1.153.433-2.294 1-3a2.5 2.5 0 0 0 2.5 2.5z";
    private const string Fan =
        "M17.7 7.7a2.5 2.5 0 1 1 1.8 4.3H2 M9.6 4.6A2 2 0 1 1 11 8H2 M12.6 19.4A2 2 0 1 0 14 16H2";
    private const string Vent =
        "M8 3 4 7l4 4 M4 7h16 M16 21l4-4-4-4 M20 17H4";
    private const string Dry =
        "M16,12 A4,4 0 1 1 8,12 A4,4 0 1 1 16,12 Z " +
        "M12 2v2 M12 20v2 M4.93 4.93l1.41 1.41 M17.66 17.66l1.41 1.41 " +
        "M2 12h2 M20 12h2 M6.34 17.66l-1.41 1.41 M19.07 4.93l-1.41 1.41";
    private const string Defog =
        "M4 14.899A7 7 0 1 1 15.71 8h1.79a4.5 4.5 0 0 1 2.5 8.242 M16 17H7 M17 21H9";
    private const string Shower =
        "M4 4l2.5 2.5 M13.5 6.5a4.95 4.95 0 0 0-7 7 M15 5L5 15 " +
        "M14 17v.01 M10 16v.01 M13 13v.01 M16 10v.01 M11 20v.01 M17 14v.01 M20 11v.01";
    private const string Disinfect =
        "M12 3l-1.9 5.8a2 2 0 0 1-1.3 1.3L3 12l5.8 1.9a2 2 0 0 1 1.3 1.3L12 21l1.9-5.8a2 2 0 0 1 1.3-1.3L21 12l-5.8-1.9a2 2 0 0 1-1.3-1.3Z " +
        "M5 3v4 M19 17v4 M3 5h4 M17 19h4";
    private const string Swing =
        "M2 6c.6.5 1.2 1 2.5 1C7 7 7 5 9.5 5c2.6 0 2.4 2 5 2 2.5 0 2.5-2 5-2 1.3 0 1.9.5 2.5 1 " +
        "M2 12c.6.5 1.2 1 2.5 1 2.5 0 2.5-2 5-2 2.6 0 2.4 2 5 2 2.5 0 2.5-2 5-2 1.3 0 1.9.5 2.5 1 " +
        "M2 18c.6.5 1.2 1 2.5 1 2.5 0 2.5-2 5-2 2.6 0 2.4 2 5 2 2.5 0 2.5-2 5-2 1.3 0 1.9.5 2.5 1";
    private const string Other = "M6,6 H18 V18 H6 Z M10,12 H14";

    private static readonly Geometry LightGeometry = Center(Geometry.Parse(Light));
    private static readonly Geometry MoonGeometry = Center(Geometry.Parse(Moon));
    private static readonly Geometry HeatGeometry = Center(Geometry.Parse(Heat));
    private static readonly Geometry FanGeometry = Center(Geometry.Parse(Fan));
    private static readonly Geometry VentGeometry = Center(Geometry.Parse(Vent));
    private static readonly Geometry DryGeometry = Center(Geometry.Parse(Dry));
    private static readonly Geometry DefogGeometry = Center(Geometry.Parse(Defog));
    private static readonly Geometry ShowerGeometry = Center(Geometry.Parse(Shower));
    private static readonly Geometry DisinfectGeometry = Center(Geometry.Parse(Disinfect));
    private static readonly Geometry SwingGeometry = Center(Geometry.Parse(Swing));
    private static readonly Geometry OtherGeometry = Center(Geometry.Parse(Other));

    /// <summary>
    /// 把每个图标的实际外接框平移到 24×24 网格的正中心。
    /// 各枚图标线条长短不一，只靠 Path 居中会因空余边距不同而看起来偏左/偏上；
    /// 这里按几何包围盒做一次平移，视觉重心就真正落在底托中心。
    /// </summary>
    private static Geometry Center(Geometry geometry)
    {
        var b = geometry.Bounds;
        var dx = 12 - (b.X + b.Width / 2);
        var dy = 12 - (b.Y + b.Height / 2);
        if (Math.Abs(dx) > 0.001 || Math.Abs(dy) > 0.001)
            geometry.Transform = new TranslateTransform(dx, dy);
        return geometry;
    }

    public static Geometry For(BathFunctionKind kind) => kind switch
    {
        BathFunctionKind.Light => LightGeometry,
        BathFunctionKind.NightLight => MoonGeometry,
        BathFunctionKind.Heat or BathFunctionKind.QuickHeat => HeatGeometry,
        BathFunctionKind.Blow => FanGeometry,
        BathFunctionKind.Ventilation => VentGeometry,
        BathFunctionKind.Dry => DryGeometry,
        BathFunctionKind.Defog or BathFunctionKind.QuickDefog => DefogGeometry,
        BathFunctionKind.Shower => ShowerGeometry,
        BathFunctionKind.Disinfect => DisinfectGeometry,
        BathFunctionKind.Swing => SwingGeometry,
        _ => OtherGeometry
    };
}
