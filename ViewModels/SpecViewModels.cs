// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>通用属性面板的一组（按 MIoT 服务分组），渲染成抽屉里的一张卡片。</summary>
public sealed class SpecGroupVm
{
    public required string Title { get; init; }
    public required IReadOnlyList<SpecPropVm> Items { get; init; }
}

/// <summary>规格属性的可编辑/只读行。控件形态由 <see cref="SpecPropertyDef.Kind"/> 决定。</summary>
public sealed partial class SpecPropVm : ObservableObject
{
    public required MijiaDevice Device { get; init; }
    public required SpecPropertyDef Def { get; init; }

    public ObservableCollection<SpecOptionVm> Options { get; } = new();

    [ObservableProperty] private bool _isOn;
    [ObservableProperty] private double _number;
    [ObservableProperty] private string _valueText = "";
    [ObservableProperty] private bool _isBusy;

    /// <summary>下拉选中值，双绑 OptionPicker；变更即下发，回填/失败回滚走 <see cref="SetPickedQuiet"/>。</summary>
    [ObservableProperty] private object? _pickedValue;

    partial void OnPickedValueChanged(object? value)
    {
        if (_loading) return;
        if (value is not int v) return;
        // 只有用户真正点过（Arm）才允许提交：回读原值、控件初次渲染/校准都不算操作
        if (!_armed) return;
        // 没回读到设备原值前，控件初始选中首项不视为用户改动
        if (!_serverLoaded && Equals(value, _neutralPicked)) return;
        ChoiceCommit?.Invoke(this, v);
    }

    /// <summary>滑杆拖动后的防抖提交，由 MainViewModel 注入。</summary>
    public Action<SpecPropVm>? SliderCommit { get; set; }

    /// <summary>下拉选中后的即时提交，由 MainViewModel 注入，与分段按钮同一条 SetSpecChoice 链路。</summary>
    public Action<SpecPropVm, int>? ChoiceCommit { get; set; }

    /// <summary>点色块后的取色回调，由 MainViewModel 注入：打开调色盘并下发 24 位 RGB。</summary>
    public Func<SpecPropVm, Task>? ColorPick { get; set; }

    /// <summary>打开调色盘挑颜色；只有真正的颜色属性会显示这枚按钮。</summary>
    [RelayCommand]
    private async Task PickColorAsync()
    {
        if (ColorPick is { } pick) await pick(this);
    }

    private bool _loading;

    /// <summary>已经从设备回读到一次真实值；在此之前不把界面初始默认值当成用户操作下发。</summary>
    private bool _serverLoaded;

    /// <summary>
    /// 写-only 属性（红外遥控器类）没有可读状态：控件初次渲染的校准值绝不能下发，
    /// 只有用户真正点过/拖过（<see cref="Arm"/>）或回读到原值后才允许提交。
    /// </summary>
    private bool _armed;

    /// <summary>构造时的中性默认值：滑杆取量程下限，枚举取首项。渲染期控件校准到这个值不算用户改动。</summary>
    private double _neutralNumber;
    private object? _neutralPicked;

    public string Title => Def.Desc;

    /// <summary>悬停气泡展示的完整描述：优先未截断的原始名，与界面短名区分开。</summary>
    public string FullTitle => string.IsNullOrWhiteSpace(Def.RawDesc) ? Title : Def.RawDesc;

    public string Unit => Def.Unit;

    public bool IsToggle => Def.Writable && Def.Kind == SpecControlKind.Toggle;

    /// <summary>RGB 颜色：右侧显示色块 + HEX，点击打开调色盘；不再铺 1600 万档的滑杆。</summary>
    public bool IsColor => Def.Writable && Def.IsColor;

    /// <summary>普通滑杆：颜色和大范围数值不走这里。</summary>
    public bool IsSlider => Def.Writable && Def.Kind == SpecControlKind.Slider && !IsColor && !IsStepper;

    /// <summary>
    /// 档位过宽、滑杆根本拨不准的整数（限速 1–10000 KB/s 这类）：改成可加减/手输的步进器。
    /// 色温这类连续量仍保留滑杆，拖起来比一档一档点快。
    /// </summary>
    public bool IsStepper => Def.Writable && Def.Kind == SpecControlKind.Slider && !IsColor
                             && (WideRange || Def.PreferStepper);

    private bool WideRange
    {
        get
        {
            if (!Def.HasRange || Def.Step <= 0) return false;
            if (Def.Name.Contains("temperature", StringComparison.OrdinalIgnoreCase)) return false;
            return (Def.Max - Def.Min) / Def.Step >= 1000;
        }
    }

    public bool IsChoice => Def.Writable && Def.Kind == SpecControlKind.Choice;

    /// <summary>只有一档的枚举（指示灯模式「自动」这类）：显示成只读文字，不再摆一枚点了也没反应的胶囊。</summary>
    public bool IsStaticChoice => IsChoice && Options.Count <= 1;

    /// <summary>真正需要交互的枚举（至少两档）。</summary>
    public bool HasChoiceControl => IsChoice && Options.Count > 1;

    public bool IsValue => !IsToggle && !IsSlider && !IsStepper && !IsColor && !HasChoiceControl;

    /// <summary>选项超过 4 个时改用下拉菜单，避免分段按钮过多。</summary>
    public bool IsLargeChoice => HasChoiceControl && Options.Count > 4;

    public bool IsCompactChoice => HasChoiceControl && Options.Count <= 4;

    /// <summary>
    /// 选项少、字也短的枚举：分成按钮直接跟在标题右侧，不再另起一行。
    /// 一行放得下才收上来，放不下还是铺满整行——按中文 13、西文 7 的粗估宽度算，
    /// 轨道连内距一起不超过 210，给左边的标题留出能看清一截的位置。
    /// </summary>
    public bool IsInlineChoice => IsCompactChoice && ChoiceTrackWidth <= 210;

    /// <summary>选项多到收不上来的枚举：仍按老样子在标题下面铺满一整行。</summary>
    public bool IsOwnRowChoice => IsCompactChoice && !IsInlineChoice;

    private double ChoiceTrackWidth
    {
        get
        {
            var width = 6.0;                       // 轨道左右内距（Padding 3）
            foreach (var o in Options)
                width += Math.Max(52, EstimateTextWidth(o.Label) + 20) + 4;   // 段最小宽 52、段内距、段间隙
            return width;
        }
    }

    private static double EstimateTextWidth(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var width = 0.0;
        foreach (var ch in text) width += ch > 0x2E80 ? 13 : 7;
        return width;
    }

    public double Min => Def.Min;
    public double Max => Def.Max;
    public double Step => Def.Step;

    /// <summary>颜色原值 → #RRGGBB；色块和 HEX 文字都用它。</summary>
    public string ColorHex => "#" + ((uint)Math.Clamp(Math.Round(Number), 0, 0xFFFFFF))
        .ToString("X6", CultureInfo.InvariantCulture);

    public IBrush ColorBrush
    {
        get
        {
            try { return new SolidColorBrush(Color.Parse(ColorHex)); }
            catch { /* 坏值用透明兜底 */ return Brushes.Transparent; }
        }
    }

    public string SliderText
    {
        get
        {
            var formatted = Format(Number);
            // 对于过大的数值（可能是编码值或 bit field），不显示具体数字
            if (Number > 1000000 && string.IsNullOrEmpty(Def.Unit))
                return "已设置";
            return formatted + Def.Unit;
        }
    }

    partial void OnNumberChanged(double value)
    {
        OnPropertyChanged(nameof(SliderText));
        OnPropertyChanged(nameof(ColorHex));
        OnPropertyChanged(nameof(ColorBrush));
        if (_loading) return;
        // 只有用户真正拖过（Arm）才允许提交：回读原值、控件初次渲染/校准都不算操作
        if (!_armed) return;
        // 没回读到设备原值前，滑杆停在初始默认值不视为用户拖动（校准到量程下限也不下发）
        if (!_serverLoaded && HasRangeNumber(value)) return;
        SliderCommit?.Invoke(this);
    }

    /// <summary>用户是否已与该控件交互过；未解锁前任何值变化都只显示、不下发。</summary>
    public bool IsArmed => _armed;

    /// <summary>标记用户已与该控件交互过：此后才允许提交下发。</summary>
    public void Arm() => _armed = true;

    private bool HasRangeNumber(double value) =>
        Options.Count == 0 && Math.Abs(value - _neutralNumber) < (Step <= 0 ? 1 : Step) / 2;

    /// <summary>选中下拉项后同步数值，但不触发滑杆提交。</summary>
    public void SetNumberQuiet(double value)
    {
        _loading = true;
        try
        {
            Number = value;
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>
    /// 控件绑定前把默认值压进量程内：滑杆取量程下限、枚举取首项，
    /// 避免控件初次渲染把越界默认值校准回来时被当成一次用户改动。
    /// </summary>
    public void InitDefaults()
    {
        _loading = true;
        try
        {
            if (Options.Count > 0)
            {
                _neutralPicked = Options[0].Value;
                _neutralNumber = Options[0].Value;
                PickedValue = _neutralPicked;
                Number = _neutralNumber;
                // 只有一档的枚举只剩展示意义（模式「自动」），先把它铺成文字，别等第一拍回读
                if (Options.Count == 1) ValueText = Options[0].Label;
            }
            else if (Def.HasRange)
            {
                _neutralNumber = Def.Min;
                Number = _neutralNumber;
            }
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>回填/回滚下拉选中值，不触发下发。</summary>
    public void SetPickedQuiet(object? value)
    {
        _loading = true;
        try
        {
            PickedValue = value;
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>把轮询/回填的原始值映射到对应控件状态。</summary>
    public void Load(object? raw)
    {
        _loading = true;
        _serverLoaded = true;
        try
        {
            switch (Def.Kind)
            {
                case SpecControlKind.Toggle:
                    IsOn = raw is true;
                    break;
                case SpecControlKind.Slider:
                case SpecControlKind.Choice:
                    Number = ToDouble(raw);
                    foreach (var o in Options) o.IsSelected = (int)Math.Round(Number) == o.Value;
                    if (Def.Kind == SpecControlKind.Choice) PickedValue = (int)Math.Round(Number);
                    break;
            }
            ValueText = FormatRaw(raw);
        }
        finally
        {
            _loading = false;
        }
    }

    public string FormatRaw(object? raw)
    {
        if (raw == null) return "—";
        if (raw is bool b) return b ? "是" : "否";
        if (Def.Options.Count > 0)
        {
            var v = (int)Math.Round(ToDouble(raw));
            var hit = Def.Options.FirstOrDefault(o => o.Value == v);
            return hit?.Label ?? v.ToString(CultureInfo.InvariantCulture);
        }
        if (raw is string s) return s;
        var value = Def.Decode(ToDouble(raw)) * Def.ValueScale;
        // 规格单位写 V、固件却按 mV 上报（227691）：折回市电范围再排版
        if (Def.Name is "voltage" or "electric-voltage")
            value = CardMetricsCatalog.NormalizeVoltage(value);
        // 路由器实时网速：过 1 兆折算成 MB/s，口径与卡片一致；倍率设置中心改过就乘上
        if (Def.Name is "download-speed" or "upload-speed")
            return CardMetricsCatalog.FormatSpeed(value *
                EnergyScaleStore.RatioOf(ScaleKind.Network, Device.TargetDid));
        return Format(value) + Def.Unit;
    }

    private static double ToDouble(object? raw) => raw switch
    {
        double d => d,
        int i => i,
        long l => l,
        string s when double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) => d,
        _ => 0
    };

    private static string Format(double v)
    {
        // 小于 1 的读数（电流 0.023A、甲醛 0.003mg/m³）保留三位有效小数，否则会被四舍五入成 0
        var decimals = Math.Abs(v) < 1 ? 3 : 1;
        var rounded = Math.Round(v, decimals);
        return rounded == Math.Truncate(rounded)
            ? ((long)rounded).ToString(CultureInfo.InvariantCulture)
            : rounded.ToString("0.###", CultureInfo.InvariantCulture);
    }
}

/// <summary>通用下拉里的一个选项（数值型 value-list）。</summary>
public sealed partial class SpecOptionVm : ObservableObject, IPickOption
{
    public required SpecPropVm Prop { get; init; }
    public required SpecOptionDef Def { get; init; }

    [ObservableProperty] private bool _isSelected;

    /// <summary>规格下拉从来不进多选模式，这枚多选框不会出现。</summary>
    public bool ShowCheck { get; set; }

    public bool IsPrimary { get; set; }

    public string Label => Def.Label;
    public int Value => Def.Value;
    public string? Meta => null;

    // IPickOption 要求 object；保持对外仍是 int，避免既有调用点被装箱语义带偏
    object IPickOption.Value => Value;
}

/// <summary>
/// 详情顶部的实时读数卡：温度/湿度/功率/电压/电流/PM2.5/照度等规格读数。
/// 它同时就是「卡片外显」的开关——点亮即为显示在主页设备卡上，不再单独占一块配置区。
/// </summary>
public sealed partial class MetricTileVm : ObservableObject
{
    public required SpecPropertyDef Def { get; init; }

    public string Title => TitleOverride ?? Def.Desc;

    /// <summary>标题按口径换说法：设备累计计数器写「累计耗电量」，计数器不可信时改成「日耗电量」。</summary>
    [ObservableProperty] private string? _titleOverride;

    partial void OnTitleOverrideChanged(string? value) => OnPropertyChanged(nameof(Title));

    /// <summary>
    /// 这张卡显示的是云端今天用了多少度，而不是设备自带的累计计数器。
    /// 第三方插座会把计数器清零或干脆不累加，拿它当电表底数会误导。
    /// </summary>
    [ObservableProperty] private bool _isDailyEnergy;

    /// <summary>归一后的指标标准键，写进 app.json 的 cardMetrics；同一指标的厂商别名共用一项配置。</summary>
    /// <remarks>燃气报警器的状态属性在规格里叫 status，标准键由外显目录按设备归到 gas-status。</remarks>
    public string Name => NameOverride ?? CardMetricsCatalog.StandardMetricName(Def.Name) ?? Def.Name;

    /// <summary>标准键的显式覆盖：属性名本身看不出属于哪个指标时（如 status）由调用方给出。</summary>
    public string? NameOverride { get; init; }

    /// <summary>格式化后的读数（含单位），没读到前显示占位。</summary>
    [ObservableProperty] private string _valueText = "—";

    /// <summary>路由器先不铺空读数卡：读到第一项再显示，避免三张空卡排在最上面。</summary>
    [ObservableProperty] private bool _isVisible = true;

    /// <summary>已显示在主页设备卡上：点亮房子图标，卡片顶部出一条强调线。</summary>
    [ObservableProperty] private bool _isShown;
}

/// <summary>规格里无入参的动作；点一次直接下发，不再走二次确认。</summary>
public sealed partial class SpecActionVm : ObservableObject
{
    public required MijiaDevice Device { get; init; }
    public required SpecActionDef Def { get; init; }

    /// <summary>同名动作（多路面板每个服务各有一个）用服务名区分。</summary>
    public string? TitleOverride { get; init; }

    /// <summary>
    /// 动作背后挂的可写属性（出粮份数 / 复位开关这类「写一次即触发」的写-only 项）。
    /// 为 null 表示这是一条无入参米家动作（run_action）。
    /// </summary>
    public SpecPropVm? Prop { get; init; }

    [ObservableProperty] private bool _isBusy;

    /// <summary>顶部动作格里的按钮文案，就是动作名。</summary>
    public string Title => TitleOverride ?? Def.Desc;

    /// <summary>新快捷操作卡上的短标签：去掉「服务 · 」前缀，分组标题已经能区分来源。</summary>
    public string Label => Def.Desc;

    /// <summary>在快捷操作卡里归属的小节标题（语义分组或服务名）。</summary>
    public string GroupTitle { get; init; } = SpecActionPresentation.GroupOther;

    /// <summary>语义图标键（Play / Pause / 回充 / 集尘 …）。</summary>
    public string IconKey => SpecActionPresentation.IconOf(Def.Desc);

    public bool IsBlueAction => IconKey is "home" or "drop" or "map";
    public bool IsAmberAction => IconKey is "heat" or "stop" or "wind";
}
