// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.Utilities;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 首页「数据看板」趋势卡的数据侧。
///
/// 曲线数据不来自米家云（接口只给当前读数），而是本地每 5 分钟采一格攒出来的：
/// 温度/湿度取环境概览同一口径，功率取所有在线计量设备（插座等 electric-power）瞬时瓦数之和。
/// 只有启动之后的数据，不伪造过去——刚装好时卡片会明说「正在采样」。
/// </summary>
public partial class MainViewModel
{
    /// <summary>采样间隔：与 <see cref="EnvHistoryStore.SampleMinutes"/> 保持一致。</summary>
    private const int TrendStepMinutes = 5;

    private static readonly TimeSpan TrendWindow = TimeSpan.FromHours(24);

    /// <summary>少于这么多格（约半小时）就先不画曲线：几个点连成一条横跨全宽的直线，比空着更误导。</summary>
    private const int WarmingPoints = 6;

    /// <summary>攒够这么长的跨度才回到「近 24 小时」的口径，之前横轴只画已有的一段。</summary>
    private static readonly TimeSpan FullCoverage = TimeSpan.FromHours(20);

    private readonly EnvHistoryStore _envHistory = EnvHistoryStore.ForAppData();

    /// <summary>云端「电量统计」：did → 今天逐小时用电。规格里没有瞬时功率的设备（空调）靠它。</summary>
    private readonly Dictionary<string, DeviceEnergy> _cloudEnergy = new(StringComparer.Ordinal);
    private DateTime _cloudEnergyAt = DateTime.MinValue;
    private bool _cloudEnergyBusy;

    /// <summary>上次写进 energy-days.log 的内容，内容没变就不重复写。</summary>
    private string _diagDaysSig = "";

    /// <summary>环境概览当前读数（由 <see cref="RecomputeEnvironment"/> 回填），采样与卡片共用同一份。</summary>
    private double? _liveTemp;
    private double? _liveHumidity;

    /// <summary>可选项的设备签名：只有设备增删或改名才重建菜单，平时只翻勾。</summary>
    private string _sourceSignature = "";

    /// <summary>建列表时正在复位失效的来源，避免「改属性 → 又重算一整轮」的递归。</summary>
    private bool _resettingSources;

    /// <summary>用水 / 用气卡的逐单记录来自米家云端：本地只留一份缓存，定时补拉。</summary>
    private DateTime _usageFetchAt = DateTime.MinValue;
    private bool _usageBusy;

    /// <summary>水 / 气的云端日统计（米家「使用记录」同源）：一次拉半年，本月、近 30 天和近半年都从这里取。</summary>
    private readonly Dictionary<string, StatSeries> _waterDayStats = new();
    private readonly Dictionary<string, StatSeries> _gasDayStats = new();
    /// <summary>净水器今天的逐小时制水量（升）：云端小时统计，本地没跑够一天也能看到今天的柱子。</summary>
    private readonly Dictionary<string, StatSeries> _waterHourStats = new();

    [ObservableProperty] private bool _showEnvTrend;
    [ObservableProperty] private bool _hasMetering;

    /// <summary>家里有没有能报温度 / 湿度的设备：没有就不铺那张卡，三类都没有时整段不出现。</summary>
    [ObservableProperty] private bool _hasTempReading;
    [ObservableProperty] private bool _hasHumReading;

    /// <summary>有没有带水表的用水设备（热水器 / 净水器）：没有就不铺「用水」卡。</summary>
    [ObservableProperty] private bool _hasWaterMeter;

    /// <summary>有没有能回读用气量的燃气热水器：没有就铺一张预览卡。</summary>
    [ObservableProperty] private bool _hasGasMeter;

    /// <summary>有没有登录电网账号（南方电网 / 国家电网）：没有就不显示真实用电，改铺示例数据。</summary>
    [ObservableProperty] private bool _hasGridAccount;

    /// <summary>有没有净水器能回读出水 TDS：没有就只铺「用水」，不铺「水质」。</summary>
    [ObservableProperty] private bool _hasWaterQuality;

    // —— 逐卡预览：没有可用设备的卡不再空着，改铺一份示例数据，并在卡上标「预览」 ——

    /// <summary>这张卡现在画的是不是演示数据：缺设备时为真，双击标题行整段演示时全部为真。</summary>
    [ObservableProperty] private bool _isTempPreview;
    [ObservableProperty] private bool _isHumPreview;
    [ObservableProperty] private bool _isPowerPreview;
    [ObservableProperty] private bool _isWaterPreview;
    [ObservableProperty] private bool _isGasPreview;
    [ObservableProperty] private bool _isQualityPreview;
    [ObservableProperty] private bool _isScalePreview;
    [ObservableProperty] private bool _isGridPreview;

    /// <summary>首页上有没有任意一张卡在铺预览数据（标题旁挂「预览 · 演示数据」标记）。</summary>
    public bool HasAnyTrendPreview =>
        IsTempPreview || IsHumPreview || IsPowerPreview || IsWaterPreview
        || IsGasPreview || IsQualityPreview || IsScalePreview || IsGridPreview;

    /// <summary>铺出来的卡里有没有预览卡（大卡与空气小卡都算）：全被关掉时，标题旁不再挂标记、也不再自动弹说明。</summary>
    public bool HasVisibleTrendPreview =>
        (IsTempPreview && TempCardShown) || (IsHumPreview && HumCardShown)
        || (IsPowerPreview && PowerCardShown) || (IsWaterPreview && WaterCardShown)
        || (IsGasPreview && GasCardShown) || (IsQualityPreview && QualityCardShown)
        || (IsScalePreview && ScaleCardShown) || (IsGridPreview && GridCardShown)
        || AirCardItems.Any(i => i.IsOn && i.IsPreview);

    // 范围下拉在预览态也要能用：换范围会把示例数据换一种口径重画，卡片的交互和真数据一致
    public bool CanPickPowerRange => HasMetering || IsPowerPreview;
    public bool CanPickWaterRange => HasWaterMeter || IsWaterPreview;
    public bool CanPickGasRange => HasGasMeter || IsGasPreview;
    public bool CanPickScaleRange => HasScale || IsScalePreview;
    public bool CanPickGridRange => HasGridAccount || IsGridPreview;

    partial void OnIsTempPreviewChanged(bool value) => RaiseTrendPreviewFlags();
    partial void OnIsHumPreviewChanged(bool value) => RaiseTrendPreviewFlags();
    partial void OnIsPowerPreviewChanged(bool value) => RaiseTrendPreviewFlags();
    partial void OnIsWaterPreviewChanged(bool value) => RaiseTrendPreviewFlags();
    partial void OnIsGasPreviewChanged(bool value) => RaiseTrendPreviewFlags();
    partial void OnIsQualityPreviewChanged(bool value) => RaiseTrendPreviewFlags();
    partial void OnIsScalePreviewChanged(bool value) => RaiseTrendPreviewFlags();
    partial void OnIsGridPreviewChanged(bool value) => RaiseTrendPreviewFlags();

    private void RaiseTrendPreviewFlags()
    {
        OnPropertyChanged(nameof(HasAnyTrendPreview));
        OnPropertyChanged(nameof(HasVisibleTrendPreview));
        OnPropertyChanged(nameof(CanPickPowerRange));
        OnPropertyChanged(nameof(CanPickWaterRange));
        OnPropertyChanged(nameof(CanPickGasRange));
        OnPropertyChanged(nameof(CanPickScaleRange));
        OnPropertyChanged(nameof(CanPickGridRange));
    }

    partial void OnHasWaterMeterChanged(bool value)
    {
        OnPropertyChanged(nameof(CanPickWaterRange));
        RaiseTrendRowFlags();
    }

    partial void OnHasWaterQualityChanged(bool value) => RaiseTrendRowFlags();

    partial void OnHasGasMeterChanged(bool value)
    {
        OnPropertyChanged(nameof(CanPickGasRange));
        RaiseTrendRowFlags();
    }

    /// <summary>整个区块去留变化时，「单卡并排」的显示条件跟着翻转。</summary>
    partial void OnShowEnvTrendChanged(bool value)
    {
        RaiseTrendRowFlags();
    }

    /// <summary>首页实际铺出来的大趋势卡数量（不含那一排空气小卡）。</summary>
    public int BigTrendCardCount =>
        (TempCardShown ? 1 : 0) + (HumCardShown ? 1 : 0) + (PowerCardShown ? 1 : 0)
        + (GridCardShown ? 1 : 0)
        + (WaterCardShown ? 1 : 0) + (GasCardShown ? 1 : 0) + (QualityCardShown ? 1 : 0)
        + (ScaleCardShown ? 1 : 0) + (WeatherCardShown ? 1 : 0);

    /// <summary>数据看板里的全部卡片：大趋势卡 + 空气小卡。决定整段去留与「全关」确认。</summary>
    public int TrendCardCount => BigTrendCardCount + AirCardCount;

    /// <summary>只剩一张温度/湿度/用电卡、又有快捷场景时，两者并排；水/气卡较宽，不挤进 300 宽的单卡位。
    /// 只要还开着空气小卡就不合并：小卡要和大卡铺在同一张看板网格里，合并行放不下。</summary>
    public bool ShowTrendQuickRow =>
        ShowEnvTrend && BigTrendCardCount == 1 && AirCardCount == 0 && ShowQuickScenes
        && (TempCardShown || HumCardShown || PowerCardShown);

    /// <summary>趋势区（标题行 + 卡片网格）独占一行：数据就绪、整块可见时才出现，开屏期间不占位。</summary>
    public bool ShowTrendSolo => ShowEnvTrend && !ShowTrendQuickRow;

    /// <summary>快捷场景正常铺在趋势区下方；并到同一行后交给合并区渲染，这里让位。</summary>
    public bool ShowQuickScenesSolo => ShowQuickScenes && !ShowTrendQuickRow;

    private void RaiseTrendRowFlags()
    {
        OnPropertyChanged(nameof(BigTrendCardCount));
        OnPropertyChanged(nameof(TrendCardCount));
        OnPropertyChanged(nameof(ShowTrendQuickRow));
        OnPropertyChanged(nameof(ShowTrendSolo));
        OnPropertyChanged(nameof(ShowQuickScenesSolo));
        OnPropertyChanged(nameof(DataBoardVisible));
        OnPropertyChanged(nameof(TempCardShown));
        OnPropertyChanged(nameof(HumCardShown));
        OnPropertyChanged(nameof(PowerCardShown));
        OnPropertyChanged(nameof(GridCardShown));
        OnPropertyChanged(nameof(WaterCardShown));
        OnPropertyChanged(nameof(GasCardShown));
        OnPropertyChanged(nameof(QualityCardShown));
        OnPropertyChanged(nameof(ScaleCardShown));
        OnPropertyChanged(nameof(WeatherCardShown));
        OnPropertyChanged(nameof(HasVisibleTrendPreview));
    }

    partial void OnHasTempReadingChanged(bool value) => RaiseTrendRowFlags();
    partial void OnHasHumReadingChanged(bool value) => RaiseTrendRowFlags();

    partial void OnHasMeteringChanged(bool value)
    {
        OnPropertyChanged(nameof(CanPickPowerRange));
        RaiseTrendRowFlags();
    }

    partial void OnIsTrendPreviewChanged(bool value) => RaiseTrendRowFlags();

    /// <summary>
    /// 每张卡在不在首页：用户选过就按选择走；没选过就全部铺出来——
    /// 没有设备的卡不再空着，改展示一份示例数据并标「预览」。
    /// </summary>
    public bool TempCardShown => CardShown("temp");
    public bool HumCardShown => CardShown("hum");
    public bool PowerCardShown => CardShown("power");
    public bool GridCardShown => CardShown("grid");
    public bool WaterCardShown => CardShown("water");
    public bool GasCardShown => CardShown("gas");
    public bool QualityCardShown => CardShown("tds");
    public bool ScaleCardShown => CardShown("scale");
    public bool WeatherCardShown => CardShown("weather");

    /// <summary>
    /// 首页是否显示「数据看板」整块：用户主动隐藏整块、或者把所有卡片全关掉时为 false。
    /// 设置页的开关直接绑这个属性；重新打开时如果卡片全关，会顺手把所有卡片恢复显示。
    /// </summary>
    public bool DataBoardVisible
    {
        get => !AppSettingsStore.DataBoardHidden && TrendCardCount > 0;
        set
        {
            if (value == DataBoardVisible) return;

            if (value)
            {
                var showAllCards = TrendCardCount == 0;
                AppSettingsStore.ShowDataBoard(showAllCards);
                if (showAllCards) SyncTrendCardOptions();
            }
            else
            {
                AppSettingsStore.SetDataBoardHidden(true);
            }

            RefreshDataBoardVisibility();
        }
    }

    /// <summary>用户是否主动把「数据看板」整块隐藏：编辑弹窗据此停用「首页」开关并说明原因。</summary>
    public bool IsDataBoardHidden => AppSettingsStore.DataBoardHidden;

    /// <summary>整块显隐或卡片数量变化后，同步首页区块和设置开关。</summary>
    private void RefreshDataBoardVisibility()
    {
        ShowEnvTrend = DataBoardVisible;
        OnPropertyChanged(nameof(DataBoardVisible));
        OnPropertyChanged(nameof(IsDataBoardHidden));
        RaiseTrendRowFlags();
    }

    /// <summary>首页上排的大趋势卡。编辑弹窗里排在左列，顺序只管左列内部。</summary>
    private static readonly string[] BigTrendCardKeys =
        { "weather", "temp", "hum", "power", "grid", "water", "gas", "tds", "scale" };

    /// <summary>首页大卡下方那一排的空气小卡。编辑弹窗里排在右列，顺序与大卡互不影响。</summary>
    private static readonly string[] SmallTrendCardKeys = { "pm25", "pm10", "hcho", "tvoc", "co2" };

    /// <summary>数据看板默认顺序：天气卡打头，后面接其余大卡，最后是五枚空气小卡。</summary>
    private static readonly string[] DefaultTrendCardOrder =
        BigTrendCardKeys.Concat(SmallTrendCardKeys).ToArray();

    private static bool IsBigTrendCardKey(string key) => Array.IndexOf(BigTrendCardKeys, key) >= 0;

    /// <summary>首页趋势卡的排列顺序，编辑弹窗里拖过之后即时更新；首页面板按它排卡片。</summary>
    [ObservableProperty] private IReadOnlyList<string> _trendCardOrder = LoadTrendCardOrder();

    private static IReadOnlyList<string> LoadTrendCardOrder()
    {
        var saved = AppSettingsStore.GetTrendCardOrder();
        var order = new List<string>(DefaultTrendCardOrder.Length);

        foreach (var key in saved)
            if (IsTrendCardKey(key) && !order.Contains(key))
                order.Add(key);

        // 设置里可能只存了部分 key（旧数据/人为改坏）：缺的按默认顺序补在后面
        foreach (var key in DefaultTrendCardOrder)
            if (!order.Contains(key))
                order.Add(key);

        return order;
    }

    private static bool IsTrendCardKey(string key) => Array.IndexOf(DefaultTrendCardOrder, key) >= 0;

    /// <summary>
    /// 弹窗里拖完排序：大卡、小卡两列各按自己的顺序落盘，首页按同一个 key 数组重排。
    /// 两列的顺序互不影响——左边拖大卡不会带动右边的小卡，反之亦然。
    /// </summary>
    public void CommitTrendCardOrder()
    {
        if (BigTrendCardOptions.Count == 0 && SmallTrendCardOptions.Count == 0) return;

        // 开发模式关闭时，开发中的新功能卡（如电网）连同排序中的位置一起保留但不展示，
    // 重新打开开发模式后按原顺序回来
        var visibleKeys = BigTrendCardOptions.Concat(SmallTrendCardOptions)
            .Select(option => option.Key)
            .ToList();
        var visibleSet = visibleKeys.ToHashSet(StringComparer.Ordinal);
        var queue = new Queue<string>(visibleKeys);
        var keys = new List<string>(visibleKeys.Count);
        foreach (var key in TrendCardOrder)
        {
            if (visibleSet.Contains(key))
            {
                if (queue.Count > 0) keys.Add(queue.Dequeue());
            }
            else if (IsTrendCardKey(key) && !DataCardCatalog.IsAvailable(key))
            {
                keys.Add(key);
            }
        }
        while (queue.Count > 0) keys.Add(queue.Dequeue());
        AppSettingsStore.SetTrendCardOrder(keys);
        TrendCardOrder = keys;
    }

    /// <summary>按给定顺序重排弹窗里的行；未列出的行保持原有相对位置。重排后按大卡 / 小卡拆回两列。</summary>
    private void ApplyTrendCardOrderToOptions(IReadOnlyList<string> order)
    {
        // 开发模式关闭时排序里可能留着被隐藏的新功能卡，跳过它们并按可见项顺次落位
        var target = 0;
        foreach (var key in order)
        {
            var item = TrendCardOptions.FirstOrDefault(option => option.Key == key);
            if (item is null) continue;

            var current = TrendCardOptions.IndexOf(item);
            if (current >= 0 && current != target) TrendCardOptions.Move(current, target);
            target++;
        }

        SplitTrendCardOptions();
    }

    /// <summary>把 12 行分成两列：左列大卡、右列空气小卡；各自保留在主列表里的相对顺序。</summary>
    private void SplitTrendCardOptions()
    {
        BigTrendCardOptions.Clear();
        SmallTrendCardOptions.Clear();

        foreach (var option in TrendCardOptions)
            (IsBigTrendCardKey(option.Key) ? BigTrendCardOptions : SmallTrendCardOptions).Add(option);
    }

    private bool CardShown(string key)
    {
        // 开发模式关闭时，新功能卡无论设置里开关如何都不展示
        if (!DataCardCatalog.IsAvailable(key)) return false;
        // 双击标题行的整段演示是「把所有卡的样子摆出来看」，不掺用户自己的显隐
        if (IsTrendPreview) return true;
        return AppSettingsStore.GetTrendCardShown(key) ?? true;
    }

    /// <summary>这张卡对应的真实设备在不在：编辑弹窗据此在卡下留一句「暂无设备 · 显示示例数据」。</summary>
    private bool CardHasDevice(string key) => key switch
    {
        "temp" => HasTempReading,
        "hum" => HasHumReading,
        "power" => HasMetering,
        "grid" => HasGridAccount,
        "water" => HasWaterMeter,
        "gas" => HasGasMeter,
        "tds" => HasWaterQuality,
        "scale" => HasScale,
        "weather" => true, // 天气走在线预报，不依赖设备
        _ when AirMetrics.ByKey(key) is { } air => HasAirMetric(air.Standard),
        _ => false
    };

    /// <summary>「数据看板」标题旁的编辑弹窗：逐张勾选首页要铺哪几张卡。</summary>
    [ObservableProperty] private bool _isTrendCardEditOpen;

    /// <summary>编辑里把所有卡关掉后点「完成」的二次确认：首页整块会消失，需要明确提醒。</summary>
    [ObservableProperty] private bool _isTrendHideConfirmOpen;

    public ObservableCollection<TrendCardOptionItem> TrendCardOptions { get; } = new();

    /// <summary>弹窗左列：七张大趋势卡，拖动只改这一列内部顺序。</summary>
    public ObservableCollection<TrendCardOptionItem> BigTrendCardOptions { get; } = new();

    /// <summary>弹窗右列：五枚空气小卡，顺序与大卡各自独立。</summary>
    public ObservableCollection<TrendCardOptionItem> SmallTrendCardOptions { get; } = new();

    private bool _trendCardOptionsBuilt;

    [RelayCommand]
    private void OpenTrendCardEdit()
    {
        BuildTrendCardOptions();
        SyncTrendCardOptions();
        IsTrendHideConfirmOpen = false;
        IsTrendCardEditOpen = true;
    }

    /// <summary>
    /// 设置页「桌面数据卡」摘要里的「管理」：收起设置，直接回到首页看板的编辑弹窗。
    /// 看板整块被隐藏时也走这里——那个弹窗里还会说明「首页」开关当前不生效。
    /// </summary>
    [RelayCommand]
    private void ManageDesktopDataCards()
    {
        IsSettingsOpen = false;
        OpenTrendCardEdit();
    }

    /// <summary>关闭编辑弹窗：如果一张卡都没开，先弹重点提示，确认后才真正收起。</summary>
    [RelayCommand]
    private void FinishTrendCardEdit()
    {
        if (TrendCardCount == 0)
        {
            IsTrendHideConfirmOpen = true;
            return;
        }

        IsTrendCardEditOpen = false;
    }

    /// <summary>确认整块隐藏：首页不再出现数据看板，之后再从设置重新打开。</summary>
    [RelayCommand]
    private void ConfirmTrendHide()
    {
        AppSettingsStore.SetDataBoardHidden(true);
        IsTrendHideConfirmOpen = false;
        IsTrendCardEditOpen = false;
        RefreshDataBoardVisibility();
    }

    /// <summary>返回编辑继续调整：不隐藏整块，留在弹窗里把某张卡打开。</summary>
    [RelayCommand]
    private void CancelTrendHide() => IsTrendHideConfirmOpen = false;

    // —— 倍率设置中心：用电 / 用水 / 用气 / 网速，四类各自按设备记倍率，只折算统计与显示，不改米家原始记录 ——

    /// <summary>「倍率设置」弹窗。</summary>
    [ObservableProperty] private bool _isScaleCenterOpen;

    /// <summary>当前分页：0 用电 / 1 用水 / 2 用气 / 3 网速。</summary>
    [ObservableProperty] private int _scaleCenterTab;

    /// <summary>弹窗里的设备行；每次打开或换页按当前设备列表重建，设备增删不用手动同步。</summary>
    public ObservableCollection<EnergyScaleItem> ScaleItems { get; } = new();

    public bool HasScaleItems => ScaleItems.Count > 0;

    /// <summary>当前这一页有没有设过非默认倍率：决定「全部恢复」要不要出现。</summary>
    [ObservableProperty] private bool _hasCustomScale;

    /// <summary>当前这一页没有可调设备时的一句说明。</summary>
    [ObservableProperty] private string _scaleEmptyHint = "";

    /// <summary>当前停在「用水」页：顶部要摆 1 吨 = 1000 L 的换算说明。</summary>
    public bool IsWaterScaleTab => ScaleCenterTab == 1;

    /// <summary>弹窗副标题固定一行：这里管的是四类读数的校准，具体说明看每页顶部的提示条。</summary>
    public string ScaleCenterSubtitle => "用电、用水、用气、网速显示不准时，在这里按设备校准";

    /// <summary>每页顶部的口径提示：默认值、单位换算和「差几倍填几倍」都写在这，不再塞进副标题。</summary>
    public string ScaleHint => ScaleCenterTab switch
    {
        1 => "默认 1×。1 吨 = 1000 L；和米家差 1000 倍就填 1000，差千分之一就填 0.001。",
        2 => "默认 1×。和米家燃气用量对不上时，差几倍就填几倍。",
        3 => "默认 1×。显示的网速偏小就填 1000，偏大就填 0.001。",
        _ => "默认和米家显示一致；对不上时，用下面的参考读数核对，差几倍就填几倍。"
    };

    partial void OnScaleCenterTabChanged(int value)
    {
        OnPropertyChanged(nameof(ScaleCenterSubtitle));
        OnPropertyChanged(nameof(ScaleHint));
        OnPropertyChanged(nameof(IsWaterScaleTab));
        if (IsScaleCenterOpen) BuildScaleItems();
    }

    /// <summary>从数据卡 / 设备详情点进来：kind 取 power / water / gas / network，直接落到对应分页。
    /// 倍率中心是盖在主界面上的弹窗，点完先把详情抽屉整套收起，别让侧边栏留在弹窗后面。</summary>
    [RelayCommand]
    private void OpenScaleCenter(string? kind)
    {
        var tab = string.IsNullOrEmpty(kind) ? DefaultScaleTab() : TabOf(kind);
        var changed = ScaleCenterTab != tab;
        if (changed) ScaleCenterTab = tab; // 弹窗已开着时这边已经重建设备行
        if (!changed || !IsScaleCenterOpen) BuildScaleItems();
        DismissDrawer();
        IsScaleCenterOpen = true;
    }

    /// <summary>从看板标题进来时落在第一类真有设备的读数上，免得点进来先看见一页空的。</summary>
    private int DefaultScaleTab()
    {
        if (TrendDevices.Any(d => EnergyStatsService.CanShowEnergy(d) || _cloudEnergy.ContainsKey(d.TargetDid))) return 0;
        if (TrendDevices.Any(d => d.HasWaterUsage)) return 1;
        if (TrendDevices.Any(d => d.HasGasUsage)) return 2;
        if (TrendDevices.Any(d => d.IsRouter)) return 3;
        return 0;
    }

    /// <summary>点分页按钮：换一页并重建设备行。</summary>
    [RelayCommand]
    private void SelectScaleTab(string? tab)
    {
        if (!int.TryParse(tab, out var index) || index is < 0 or > 3) return;
        ScaleCenterTab = index;
    }

    /// <summary>关弹窗：先把还在输入框里的半截数收干净，再按最终倍率刷新一次看板。</summary>
    [RelayCommand]
    private void CloseScaleCenter()
    {
        CommitScaleTexts();
        IsScaleCenterOpen = false;
        RefreshAfterScaleChange();
    }

    /// <summary>当前这一页全部恢复默认（用电回原始倍率，其余回 1×）。</summary>
    [RelayCommand]
    private void ResetScaleKind()
    {
        var kind = KindOfTab(ScaleCenterTab);
        EnergyScaleStore.Clear(kind);
        foreach (var item in ScaleItems)
        {
            item.Reset();
            item.ReferenceText = ReferenceTextOf(kind, item.Did);
        }
        HasCustomScale = false;
        RefreshAfterScaleChange();
    }

    /// <summary>行尾「恢复」：只把这台设备在当前这一类读数上回到默认。</summary>
    [RelayCommand]
    private void ResetOneScale(EnergyScaleItem? item)
    {
        if (item is null) return;
        item.Reset();
        item.ReferenceText = ReferenceTextOf(item.Kind, item.Did);
        HasCustomScale = ScaleItems.Any(i => i.IsCustom);
    }

    private static ScaleKind KindOfTab(int tab) => tab switch
    {
        1 => ScaleKind.Water,
        2 => ScaleKind.Gas,
        3 => ScaleKind.Network,
        _ => ScaleKind.Power
    };

    private static int TabOf(string? kind) => kind switch
    {
        "water" => 1,
        "gas" => 2,
        "network" => 3,
        _ => 0
    };

    private void BuildScaleItems()
    {
        CommitScaleTexts();
        ScaleItems.Clear();

        var kind = KindOfTab(ScaleCenterTab);
        IEnumerable<MijiaDevice> candidates = kind switch
        {
            ScaleKind.Water => TrendDevices.Where(d => d.HasWaterUsage),
            ScaleKind.Gas => TrendDevices.Where(d => d.HasGasUsage),
            ScaleKind.Network => TrendDevices.Where(d => d.IsRouter),
            _ => TrendDevices.Where(d => EnergyStatsService.CanShowEnergy(d) || _cloudEnergy.ContainsKey(d.TargetDid))
        };
        var devices = candidates
            .OrderBy(d => d.RoomName, StringComparer.CurrentCulture)
            .ThenBy(d => d.Name, StringComparer.CurrentCulture)
            .ToList();

        foreach (var d in devices)
        {
            var original = kind == ScaleKind.Power ? EnergyStatsService.AppliedScaleOf(d) : 1;
            var scale = EnergyScaleStore.TryGet(kind, d.TargetDid, out var stored) ? stored : original;
            var item = new EnergyScaleItem(kind, d.TargetDid, d.Name, SourceMeta(d), original, scale,
                kind == ScaleKind.Power && EnergyStatsService.HasOfficialScale(d), OnScaleChanged);
            item.ReferenceText = ReferenceTextOf(kind, d);
            ScaleItems.Add(item);
        }

        HasCustomScale = ScaleItems.Any(i => i.IsCustom);
        ScaleEmptyHint = kind switch
        {
            ScaleKind.Water => "还没有能回读用水量的设备（燃气热水器、净水器才会报）",
            ScaleKind.Gas => "还没有能回读用气量的燃气热水器",
            ScaleKind.Network => "还没有能回读网速的路由器",
            _ => "还没有能回读用电的设备（插座报功率、空调报累计电量的才会有）"
        };
        OnPropertyChanged(nameof(HasScaleItems));
    }

    private void CommitScaleTexts()
    {
        foreach (var item in ScaleItems) item.CommitText();
    }

    private string ReferenceTextOf(ScaleKind kind, string did)
    {
        if (TrendDevices.FirstOrDefault(d => d.TargetDid == did) is { } device)
            return ReferenceTextOf(kind, device);

        // 设备不在当前列表里（刚被删掉之类）：只有用电还能从云端说明，其余直说没读数
        if (kind == ScaleKind.Power && _cloudEnergy.TryGetValue(did, out var cloud) && cloud.HasData)
            return $"今日 {cloud.TodayKwh * EnergyRatioOf(did):0.##} 度";
        return "近期暂无读数";
    }

    private string ReferenceTextOf(ScaleKind kind, MijiaDevice d) => kind switch
    {
        ScaleKind.Water => WaterReferenceTextOf(d),
        ScaleKind.Gas => GasReferenceTextOf(d),
        ScaleKind.Network => NetworkReferenceTextOf(d),
        _ => PowerReferenceTextOf(d)
    };

    /// <summary>
    /// 弹窗行内的参考度数：取最近一天真有读数的那天（今天就是 0 度就往前找，历史里全是零才照实写今天的 0），
    /// 「今日 0 度」当参照没有任何意义，倍率调得对不对根本看不出来。
    /// </summary>
    private string PowerReferenceTextOf(MijiaDevice d)
    {
        var now = DateTime.Now;
        var today = now.Date;

        // 云端历史只留有记录的日子（最多一年），本地采样只留最近 7 天，两边合起来按日期倒着扫
        var days = new SortedSet<DateTime>();
        if (_cloudEnergy.TryGetValue(d.TargetDid, out var cloud))
            foreach (var (date, _) in cloud.Days)
                if (date <= today) days.Add(date);
        for (var day = today; day >= today.AddDays(-(EnvHistoryStore.KeepDays - 1)); day = day.AddDays(-1))
            days.Add(day);

        double? todayKwh = null;
        foreach (var day in days.Reverse())
        {
            if (DayKwhOf(d, day, day == today ? now : day.AddDays(1)) is not { } kwh) continue;
            if (day == today) todayKwh = kwh;
            // 零点几毫度的日子显示出来也是 0 度，不算参考
            if (kwh > 0.005) return day == today ? $"今日 {kwh:0.##} 度" : $"{day:M-dd} {kwh:0.##} 度";
        }

        return todayKwh is { } zero ? $"今日 {zero:0.##} 度" : "近期暂无读数";
    }

    /// <summary>用水行内的参考：最近一天真有记录的用水量，升为主、吨放括号，已按这台设备的倍率折算。</summary>
    private string WaterReferenceTextOf(MijiaDevice d)
    {
        var now = DateTime.Now;
        var did = d.TargetDid;
        double? liters = null;
        DateTime? day = null;

        if (_waterDayStats.TryGetValue(did, out var stat) && stat.Ok)
        {
            // 和用电一样，今天 0 升不能当参照：往前找最近一天真用过水的
            var days = stat.Items.Where(x => x.Time.Date <= now.Date)
                .OrderByDescending(x => x.Time).ToList();
            var hit = days.FirstOrDefault(x => x.Value > 0.0005);
            if (hit.Time != default)
            {
                day = hit.Time;
                liters = hit.Value;
            }
            else if (days.Count > 0)
            {
                day = days[0].Time;
                liters = days[0].Value;
            }
        }

        if (liters is null)
        {
            var todayLitres = UsageRecordStore.Cached(did)
                .Where(r => r.Time.Date == now.Date)
                .Sum(r => (double)r.WaterL);
            if (todayLitres > 0)
            {
                day = now.Date;
                liters = todayLitres;
            }
        }

        if (liters is null && _envHistory.Water(now.Date, now, did) is var local && local.Coverage > 0)
        {
            day = now.Date;
            liters = local.Liters;
        }

        if (liters is not { } total) return "近期暂无读数";
        // 水的两个口径一起给：主显示升，吨放括号里，米家按吨报数时能直接对上
        var litres = total * EnergyScaleStore.RatioOf(ScaleKind.Water, did);
        var value = $"{litres:0.###} 升（{litres / 1000.0:0.###} 吨）";
        return day == now.Date ? $"今日 {value}" : $"{day:M-dd} {value}";
    }

    /// <summary>用气行内的参考：最近一天真有记录的用气量（m³），已按这台设备的倍率折算。</summary>
    private string GasReferenceTextOf(MijiaDevice d)
    {
        var now = DateTime.Now;
        var did = d.TargetDid;
        double? m3 = null;
        DateTime? day = null;

        if (_gasDayStats.TryGetValue(did, out var stat) && stat.Ok)
        {
            var statScale = GasStatToM3(d);
            // 今天 0 m³ 不当参照，往前找最近一天真用过气的
            var days = stat.Items.Where(x => x.Time.Date <= now.Date)
                .OrderByDescending(x => x.Time).ToList();
            var hit = days.FirstOrDefault(x => x.Value * statScale > 0.0005);
            if (hit.Time != default)
            {
                day = hit.Time;
                m3 = hit.Value * statScale;
            }
            else if (days.Count > 0)
            {
                day = days[0].Time;
                m3 = days[0].Value * statScale;
            }
        }

        if (m3 is null)
        {
            var todayGas = UsageRecordStore.Cached(did)
                .Where(r => r.Time.Date == now.Date)
                .Sum(r => r.GasL / 1000.0);
            if (todayGas > 0)
            {
                day = now.Date;
                m3 = todayGas;
            }
        }

        if (m3 is null && _envHistory.Gas(now.Date, now, did) is var local && local.Coverage > 0)
        {
            day = now.Date;
            m3 = local.M3;
        }

        if (m3 is not { } total) return "近期暂无读数";
        var scaled = total * EnergyScaleStore.RatioOf(ScaleKind.Gas, did);
        return day == now.Date ? $"今日 {scaled:0.###} m³" : $"{day:M-dd} {scaled:0.###} m³";
    }

    /// <summary>网速行内的参考：当前下载 / 上传速度，已按这台路由器的倍率折算。</summary>
    private string NetworkReferenceTextOf(MijiaDevice d)
    {
        var ratio = EnergyScaleStore.RatioOf(ScaleKind.Network, d.TargetDid);
        var parts = new List<string>();
        if (d.DownloadKbps is { } down) parts.Add($"↓ {CardMetricsCatalog.FormatSpeed(down * ratio)}");
        if (d.UploadKbps is { } up) parts.Add($"↑ {CardMetricsCatalog.FormatSpeed(up * ratio)}");
        return parts.Count > 0 ? $"当前 {string.Join(" · ", parts)}" : "近期暂无读数";
    }

    private void OnScaleChanged(EnergyScaleItem item)
    {
        if (item.Kind == ScaleKind.Power)
            EnergyScaleStore.Set(item.Did, item.Scale, item.OriginalScale);
        else
            EnergyScaleStore.Set(item.Kind, item.Did, item.Scale);

        item.ReferenceText = ReferenceTextOf(item.Kind, item.Did);
        HasCustomScale = ScaleItems.Any(i => i.IsCustom);
    }

    /// <summary>倍率变了：用电看板与首页日耗电量、水电气的统计曲线、路由器上的网速文字都要按新系数换数。</summary>
    private void RefreshAfterScaleChange()
    {
        RefreshDailyEnergyTexts();
        RefreshTrendCards();
        RefreshNetworkSpeedTexts();
    }

    /// <summary>路由器卡片与详情里已经铺着的下载 / 上传速度，按新倍率重写一遍，不等下一拍轮询。</summary>
    private void RefreshNetworkSpeedTexts()
    {
        foreach (var d in TrendDevices.Where(x => x.IsRouter))
        {
            var ratio = EnergyScaleStore.RatioOf(ScaleKind.Network, d.TargetDid);
            var changed = false;
            if (d.DownloadKbps is { } down)
                changed |= SetSpeedText(d, "download-speed", down * ratio);
            if (d.UploadKbps is { } up)
                changed |= SetSpeedText(d, "upload-speed", up * ratio);
            if (changed) RebuildCardSubtitle(d);
        }

        if (DrawerDevice is { IsRouter: true } open)
        {
            var ratio = EnergyScaleStore.RatioOf(ScaleKind.Network, open.TargetDid);
            foreach (var tile in DrawerMetricTiles)
            {
                var name = CardMetricsCatalog.StandardMetricName(tile.Def.Name);
                if (name == "download-speed" && open.DownloadKbps is { } down)
                    tile.ValueText = CardMetricsCatalog.FormatSpeed(down * ratio);
                else if (name == "upload-speed" && open.UploadKbps is { } up)
                    tile.ValueText = CardMetricsCatalog.FormatSpeed(up * ratio);
            }
        }
    }

    private static bool SetSpeedText(MijiaDevice d, string key, double kbps)
    {
        var text = CardMetricsCatalog.TagText(key, CardMetricsCatalog.FormatSpeed(kbps));
        if (d.CardMetricTexts.TryGetValue(key, out var old) && old == text) return false;
        d.CardMetricTexts[key] = text;
        return true;
    }

    /// <summary>首页设备卡上已经铺着「日耗电量」的，按新倍率重写一遍文字，不等下一拍轮询。</summary>
    private void RefreshDailyEnergyTexts()
    {
        foreach (var d in TrendDevices)
        {
            if (!d.CardMetricTexts.ContainsKey("power-consumption")) continue;
            if (!UseDailyEnergy(d)) continue;
            if (CloudTodayOf(d.TargetDid) is not { } kwh) continue;
            d.CardMetricTexts["power-consumption"] = FormatDailyKwh(kwh);
            RebuildCardSubtitle(d);
        }

        // 详情抽屉开着的这一台：只换「日耗电量」那一枚读数，其他读数保持原样
        if (DrawerDevice is { } open && UseDailyEnergy(open)
            && CloudTodayOf(open.TargetDid) is { } drawerKwh)
        {
            foreach (var tile in DrawerMetricTiles)
                if (tile.IsDailyEnergy) tile.ValueText = FormatDailyKwh(drawerKwh);
        }
    }

    /// <summary>弹窗里「恢复默认」：清掉手动显隐、拖动排序和整块隐藏，回到全部卡片 + 默认顺序。</summary>
    [RelayCommand]
    private void ResetTrendCardChoices()
    {
        AppSettingsStore.ClearTrendCardLayout();
        TrendCardOrder = DefaultTrendCardOrder;
        ApplyTrendCardOrderToOptions(DefaultTrendCardOrder);
        SyncTrendCardOptions();
        ReapplyTrendCardChoices();
        RefreshDataBoardVisibility();
    }

    private void BuildTrendCardOptions()
    {
        if (_trendCardOptionsBuilt) return;
        _trendCardOptionsBuilt = true;
        TrendCardOptions.Add(new TrendCardOptionItem("temp", "温度", "室内温度的曲线与舒适度", OnTrendCardToggled, OnTrendCardDesktopToggled));
        TrendCardOptions.Add(new TrendCardOptionItem("hum", "湿度", "室内湿度的曲线", OnTrendCardToggled, OnTrendCardDesktopToggled));
        TrendCardOptions.Add(new TrendCardOptionItem("power", "用电", "用电量与用电趋势", OnTrendCardToggled, OnTrendCardDesktopToggled));
        TrendCardOptions.Add(new TrendCardOptionItem("grid", "电网", "电网户号的逐日用电量（需在「水电燃气」页登录）",
            OnTrendCardToggled, OnTrendCardDesktopToggled, "未登录水电燃气 · 显示示例数据"));
        TrendCardOptions.Add(new TrendCardOptionItem("water", "用水", "热水器、净水器的用水量", OnTrendCardToggled, OnTrendCardDesktopToggled));
        TrendCardOptions.Add(new TrendCardOptionItem("gas", "用气", "燃气热水器的用气量", OnTrendCardToggled, OnTrendCardDesktopToggled));
        TrendCardOptions.Add(new TrendCardOptionItem("tds", "水质", "净水器出水 TDS 与滤芯余量", OnTrendCardToggled, OnTrendCardDesktopToggled));
        TrendCardOptions.Add(new TrendCardOptionItem("scale", "体重", "体重、体脂率与体重曲线", OnTrendCardToggled, OnTrendCardDesktopToggled));
        TrendCardOptions.Add(new TrendCardOptionItem("weather", "天气", "一周天气与逐时温度（在线数据，无需设备）", OnTrendCardToggled, OnTrendCardDesktopToggled));
        // 空气小卡：一项一枚，只报当前数值与一句档位，没有对应设备的卡铺示例数据
        TrendCardOptions.Add(new TrendCardOptionItem("pm25", "PM2.5", "PM2.5 细颗粒物浓度", OnTrendCardToggled, OnTrendCardDesktopToggled));
        TrendCardOptions.Add(new TrendCardOptionItem("pm10", "PM10", "PM10 可吸入颗粒物浓度", OnTrendCardToggled, OnTrendCardDesktopToggled));
        TrendCardOptions.Add(new TrendCardOptionItem("hcho", "甲醛", "室内甲醛浓度（mg/m³）", OnTrendCardToggled, OnTrendCardDesktopToggled));
        TrendCardOptions.Add(new TrendCardOptionItem("tvoc", "TVOC", "挥发性有机物浓度（mg/m³）", OnTrendCardToggled, OnTrendCardDesktopToggled));
        TrendCardOptions.Add(new TrendCardOptionItem("co2", "CO₂", "室内二氧化碳浓度（ppm）", OnTrendCardToggled, OnTrendCardDesktopToggled));

        // 数据卡目录里标了 DeveloperOnly 的开发功能卡在当前模式下自动剔除，后续新增同类卡不用再逐处判断
        for (var i = TrendCardOptions.Count - 1; i >= 0; i--)
            if (!DataCardCatalog.IsAvailable(TrendCardOptions[i].Key)) TrendCardOptions.RemoveAt(i);

        // 上次拖过的顺序优先：弹窗每次打开看到的行序就是首页实际的卡片顺序
        ApplyTrendCardOrderToOptions(TrendCardOrder);
    }

    /// <summary>
    /// 开发模式切换后刷新「数据看板」：清掉缓存的编辑选项并重算首页显隐，
    /// 电网卡等新功能卡随之整张消失 / 恢复，不留任何入口。
    /// </summary>
    private void RefreshDeveloperTrendCards()
    {
        _trendCardOptionsBuilt = false;
        TrendCardOptions.Clear();
        BigTrendCardOptions.Clear();
        SmallTrendCardOptions.Clear();
        IsTrendCardEditOpen = false;
        IsTrendHideConfirmOpen = false;
        ReapplyTrendCardChoices();
    }

    /// <summary>把弹窗里的每一行对齐到当前状态：首页上现在显不显示、桌面上有没有。</summary>
    private void SyncTrendCardOptions()
    {
        foreach (var item in TrendCardOptions)
        {
            item.HasDevice = CardHasDevice(item.Key);
            // 看板整块隐藏时「首页」开关先停用：打开了首页也看不见，留一句提示比让人白点强
            item.HomeEnabled = !IsDataBoardHidden;
            item.SyncOn(CardShown(item.Key));
            item.SyncDesktop(DesktopHost.IsDataCardShown(item.Key));
        }
    }

    private void OnTrendCardToggled(TrendCardOptionItem item)
    {
        AppSettingsStore.SetTrendCardShown(item.Key, item.IsOn);
        ReapplyTrendCardChoices();
    }

    /// <summary>弹窗里的「桌面」开关：直接投/收这张数据卡；位置尺寸由 DesktopHost 保留，下次原样回来。</summary>
    private void OnTrendCardDesktopToggled(TrendCardOptionItem item)
        => DesktopHost.SetDataCardShown(item.Key, item.IsOnDesktop);

    /// <summary>桌面卡片被别处增删（卡窗右键关闭）时，把弹窗里的开关跟着回写。</summary>
    private void OnDesktopDataCardStateChanged()
    {
        if (!IsTrendCardEditOpen) return;
        foreach (var item in TrendCardOptions)
            item.SyncDesktop(DesktopHost.IsDataCardShown(item.Key));
    }

    /// <summary>编辑弹窗开着才订阅桌面数据卡的增删事件，关掉就摘掉，别让静态事件一直攥着视图模型。</summary>
    partial void OnIsTrendCardEditOpenChanged(bool value)
    {
        if (value) DesktopHost.DataCardStateChanged += OnDesktopDataCardStateChanged;
        else DesktopHost.DataCardStateChanged -= OnDesktopDataCardStateChanged;
    }

    /// <summary>显隐一改：重算整段与逐卡去留，并让读数跟着刷一遍（新铺出来的卡不该是空的）。</summary>
    private void ReapplyTrendCardChoices()
    {
        RefreshTrendCards();
        RaiseTrendRowFlags();
    }

    /// <summary>默认展示真实采样；双击标题行切到演示数据（供预览样式），再双击还原。</summary>
    [ObservableProperty] private bool _isTrendPreview;

    /// <summary>预览数据说明弹窗：首次出现缺设备的预览卡时自动弹一次，之后点卡上的「预览」标识也能再看。</summary>
    [ObservableProperty] private bool _isTrendPreviewNoticeOpen;
    [ObservableProperty] private string _trendPreviewNoticeSubtitle = "";
    /// <summary>弹窗顶部那排标签：当前铺着示例数据、又没有对应可用设备的卡片名。</summary>
    [ObservableProperty] private IReadOnlyList<string> _trendPreviewNoticeCards = Array.Empty<string>();

    /// <summary>点卡片上的「预览」标识 / 首次自动提示：直接点名哪些卡没有对应设备。</summary>
    [RelayCommand]
    private void OpenTrendPreviewNotice(string? key)
    {
        TrendPreviewNoticeSubtitle = key switch
        {
            "temp" => "「温度」卡片",
            "hum" => "「湿度」卡片",
            "power" => "「用电」卡片",
            "grid" => "「电网」卡片",
            "water" => "「用水」卡片",
            "gas" => "「用气」卡片",
            "tds" => "「水质」卡片",
            "scale" => "「体重」卡片",
            _ when AirMetrics.ByKey(key) is { } air => $"「{air.Title}」卡片",
            _ => "数据看板"
        };
        TrendPreviewNoticeCards = CollectTrendPreviewCards();
        IsTrendPreviewNoticeOpen = true;
    }

    /// <summary>当前铺出来、又没有对应设备的卡片名：按首页顺序排，弹窗里一枚一枚列出来。</summary>
    private IReadOnlyList<string> CollectTrendPreviewCards()
    {
        var names = new List<string>();
        if (IsTempPreview && TempCardShown) names.Add("温度");
        if (IsHumPreview && HumCardShown) names.Add("湿度");
        if (IsPowerPreview && PowerCardShown) names.Add("用电");
        if (IsGridPreview && GridCardShown) names.Add("电网");
        if (IsWaterPreview && WaterCardShown) names.Add("用水");
        if (IsGasPreview && GasCardShown) names.Add("用气");
        if (IsQualityPreview && QualityCardShown) names.Add("水质");
        if (IsScalePreview && ScaleCardShown) names.Add("体重");
        foreach (var item in AirCardItems)
        {
            if (item.IsOn && item.IsPreview) names.Add(item.Title);
        }
        return names;
    }

    [RelayCommand]
    private void CloseTrendPreviewNotice() => IsTrendPreviewNoticeOpen = false;

    /// <summary>首次遇到预览卡时自动说明一次，之后只在用户点「预览」标识时再出现。
    /// 要等开屏首拉（含规格解析与第一轮温湿度读数）收尾后再判断：那之前读数还没回来，
    /// 会把「还没读到」误当成「没有设备」，弹出来的标签就不准了。</summary>
    private void OfferTrendPreviewNoticeOnce()
    {
        if (IsTrendPreview || IsTrendPreviewNoticeOpen) return;
        if (IsInitialSync || !IsLoggedIn) return;
        if (!HasVisibleTrendPreview) return;
        if (AppSettingsStore.TrendPreviewNoticeSeen) return;
        AppSettingsStore.SetTrendPreviewNoticeSeen();
        OpenTrendPreviewNotice(null);
    }

    [ObservableProperty] private IReadOnlyList<double> _tempTrendSeries = Array.Empty<double>();
    [ObservableProperty] private IReadOnlyList<double> _humTrendSeries = Array.Empty<double>();
    /// <summary>温湿度卡的多设备曲线：两条及以上叠加显示，一条时退回单线主色样式。</summary>
    [ObservableProperty] private IReadOnlyList<TrendSeries> _tempTrendLines = Array.Empty<TrendSeries>();
    [ObservableProperty] private IReadOnlyList<TrendSeries> _humTrendLines = Array.Empty<TrendSeries>();
    /// <summary>大数字旁边的口径标签：多台设备叠加时为「N 台平均」，单台为空。</summary>
    [ObservableProperty] private string _tempTrendSourceTag = "";
    [ObservableProperty] private string _humTrendSourceTag = "";
    /// <summary>大数字的悬停说明：逐台列出参与平均的设备当前读数。</summary>
    [ObservableProperty] private string _tempTrendSourceTip = "";
    [ObservableProperty] private string _humTrendSourceTip = "";
    [ObservableProperty] private IReadOnlyList<double> _powerTrendSeries = Array.Empty<double>();

    [ObservableProperty] private string _tempTrendValue = "—";
    [ObservableProperty] private string _tempTrendNote = "";
    [ObservableProperty] private string _tempTrendDelta = "";
    [ObservableProperty] private string _tempTrendLow = "—";
    [ObservableProperty] private string _tempTrendHigh = "—";
    [ObservableProperty] private bool _hasTempDelta;

    [ObservableProperty] private string _humTrendValue = "—";
    [ObservableProperty] private string _humTrendNote = "";
    [ObservableProperty] private string _humTrendDelta = "";
    [ObservableProperty] private string _humTrendLow = "—";
    [ObservableProperty] private string _humTrendHigh = "—";
    [ObservableProperty] private bool _hasHumDelta;

    [ObservableProperty] private string _powerTrendValue = "—";
    [ObservableProperty] private string _powerTrendNow = "";
    [ObservableProperty] private string _powerTrendDelta = "";
    [ObservableProperty] private string _powerTrendLow = "—";
    [ObservableProperty] private string _powerTrendHigh = "—";
    [ObservableProperty] private bool _hasPowerDelta;
    [ObservableProperty] private int _powerTrendFocus = -1;

    // —— 电网卡：登录南方电网 / 国家电网后的户号逐日用电，柱状图按用电程度 5 档上色（和「电网」页逐日用电月历同一套） ——

    [ObservableProperty] private string _gridTitle = "电网";
    [ObservableProperty] private string _gridChartUnit = "度";
    [ObservableProperty] private IReadOnlyList<OptionItem> _gridRangeOptions = new List<OptionItem>
    {
        new() { Label = "7 天", Value = "7" },
        new() { Label = "30 天", Value = "30" },
        new() { Label = "本月", Value = "month" },
        new() { Label = "半年", Value = "180" },
        new() { Label = "全年", Value = "365" }
    };
    [ObservableProperty] private string _selectedGridRange = AppSettingsStore.GetGridRange();
    [ObservableProperty] private IReadOnlyList<double> _gridTrendSeries = Array.Empty<double>();
    [ObservableProperty] private IReadOnlyList<string> _gridXLabels = Array.Empty<string>();
    [ObservableProperty] private IReadOnlyList<IBrush?> _gridBarBrushes = Array.Empty<IBrush?>();
    [ObservableProperty] private string _gridTrendValue = "—";
    [ObservableProperty] private string _gridTrendNow = "";
    [ObservableProperty] private string _gridTrendLow = "—";
    [ObservableProperty] private string _gridTrendHigh = "—";
    [ObservableProperty] private bool _showGridChart;
    [ObservableProperty] private string _gridTrendPlaceholder = "";
    [ObservableProperty] private int _gridTrendFocus = -1;
    [ObservableProperty] private string _gridChartTip = "";
    /// <summary>电网卡悬停时显示的账户余额 / 欠费（未登录时为空）。</summary>
    [ObservableProperty] private string _gridBalanceText = "";

    private static string GridBalanceLine(UtilityAccountRuntime runtime)
    {
        var snapshot = runtime.Snapshot;
        if (snapshot is null) return "";
        if (snapshot.Arrears is > 0) return $"欠费 {Money(snapshot.Arrears.Value)}";
        if (snapshot.Balance is { } balance)
            return balance < 0 ? $"欠费 {Money(-balance)}" : $"余额 {Money(balance)}";
        if (snapshot.Arrears is { } arrears) return $"欠费 {Money(arrears)}";
        return "";
    }

    /// <summary>电网卡右侧小字：最少 / 最多多少度。</summary>
    public string GridTrendRange => $"{GridTrendLow} · {GridTrendHigh}";

    partial void OnGridTrendLowChanged(string value) => OnPropertyChanged(nameof(GridTrendRange));
    partial void OnGridTrendHighChanged(string value) => OnPropertyChanged(nameof(GridTrendRange));

    // —— 用水卡：和用电卡同构（今日逐小时 / 近 7 天逐日），数据来自热水器水表或净水器累计制水 ——

    [ObservableProperty] private string _waterTitle = "用水";
    [ObservableProperty] private string _waterChartUnit = "吨";
    /// <summary>大数字后面的单位：用水统一按吨（m³），和米家用水页一致。</summary>
    [ObservableProperty] private string _waterValueUnit = "m³（吨）";
    [ObservableProperty] private bool _waterIsDailyBars;
    /// <summary>用水卡是柱状（净水器累计流量）还是曲线（热水器的逐单记录）。</summary>
    [ObservableProperty] private bool _waterIsBars = true;
    [ObservableProperty] private IReadOnlyList<double> _waterTrendSeries = Array.Empty<double>();
    [ObservableProperty] private string _waterTrendValue = "—";
    [ObservableProperty] private string _waterTrendNow = "";
    [ObservableProperty] private string _waterTrendDelta = "";
    [ObservableProperty] private string _waterTrendLow = "—";
    [ObservableProperty] private string _waterTrendHigh = "—";
    [ObservableProperty] private bool _hasWaterDelta;
    [ObservableProperty] private int _waterTrendFocus = -1;
    [ObservableProperty] private bool _showWaterChart;
    [ObservableProperty] private string _waterTrendPlaceholder = "";

    /// <summary>用水卡右侧小字：最少 / 最多多少（热水器吨、净水器升）。</summary>
    public string WaterTrendRange => $"{WaterTrendLow} · {WaterTrendHigh}";

    partial void OnWaterTrendLowChanged(string value) => OnPropertyChanged(nameof(WaterTrendRange));
    partial void OnWaterTrendHighChanged(string value) => OnPropertyChanged(nameof(WaterTrendRange));

    [ObservableProperty] private IReadOnlyList<OptionItem> _waterRangeOptions = new List<OptionItem>
    {
        new() { Label = "今日", Value = "0" },
        new() { Label = "7 天", Value = "7" },
        new() { Label = "30 天", Value = "30" },
        new() { Label = "本月", Value = "month" },
        new() { Label = "半年", Value = "180" }
    };

    [ObservableProperty] private string _selectedWaterRange = AppSettingsStore.GetWaterRange();

    // —— 用气卡：燃气热水器每次洗完一单的用气量累加成气表，今日逐小时 / 近 7 天逐日 ——

    [ObservableProperty] private string _gasTitle = "用气";
    [ObservableProperty] private string _gasChartUnit = "m³";
    [ObservableProperty] private bool _gasIsDailyBars;
    /// <summary>用气卡画每日柱状：一天的用气量本来就是一个台阶，柱高比曲线好比较；半年那种上百格仍退回曲线。</summary>
    [ObservableProperty] private bool _gasIsBars;
    /// <summary>柱后那条参照虚线：上一等长窗口的日均用气；NaN 表示这期没有可比数据。</summary>
    [ObservableProperty] private double _gasTrendBaseline = double.NaN;
    [ObservableProperty] private IReadOnlyList<double> _gasTrendSeries = Array.Empty<double>();
    [ObservableProperty] private string _gasTrendValue = "—";
    [ObservableProperty] private string _gasTrendNow = "";
    [ObservableProperty] private string _gasTrendDelta = "";
    [ObservableProperty] private string _gasTrendLow = "—";
    [ObservableProperty] private string _gasTrendHigh = "—";
    [ObservableProperty] private bool _hasGasDelta;
    [ObservableProperty] private int _gasTrendFocus = -1;
    [ObservableProperty] private bool _showGasChart;
    [ObservableProperty] private string _gasTrendPlaceholder = "";

    /// <summary>用气卡右侧小字：最少 / 最多多少 m³。</summary>
    public string GasTrendRange => $"{GasTrendLow} · {GasTrendHigh}";

    partial void OnGasTrendLowChanged(string value) => OnPropertyChanged(nameof(GasTrendRange));
    partial void OnGasTrendHighChanged(string value) => OnPropertyChanged(nameof(GasTrendRange));

    [ObservableProperty] private IReadOnlyList<OptionItem> _gasRangeOptions = new List<OptionItem>
    {
        new() { Label = "今日", Value = "0" },
        new() { Label = "7 天", Value = "7" },
        new() { Label = "30 天", Value = "30" },
        new() { Label = "本月", Value = "month" },
        new() { Label = "半年", Value = "180" }
    };

    [ObservableProperty] private string _selectedGasRange = AppSettingsStore.GetGasRange();

    [ObservableProperty] private IReadOnlyList<OptionItem> _gasSources = Array.Empty<OptionItem>();
    [ObservableProperty] private string _selectedGasSource = AppSettingsStore.GetTrendSource("gas");
    [ObservableProperty] private bool _canPickGasSource;

    // —— 水质卡：只在家里有净水器时报 TDS，出水越低越纯净；曲线靠本地采样攒 ——

    [ObservableProperty] private string _waterQualityValue = "—";
    [ObservableProperty] private string _waterQualityNote = "";
    [ObservableProperty] private string _waterQualityFoot = "";
    [ObservableProperty] private string _waterQualityLow = "—";
    [ObservableProperty] private string _waterQualityHigh = "—";
    [ObservableProperty] private IReadOnlyList<double> _waterQualitySeries = Array.Empty<double>();
    [ObservableProperty] private bool _showWaterQualityChart;
    [ObservableProperty] private string _waterQualityPlaceholder = "";

    /// <summary>水质卡右侧小字：最低 / 最高 TDS，单位只写一次。</summary>
    public string WaterQualityRange => $"最低 {WaterQualityLow} · 最高 {WaterQualityHigh} ppm";

    partial void OnWaterQualityLowChanged(string value) => OnPropertyChanged(nameof(WaterQualityRange));
    partial void OnWaterQualityHighChanged(string value) => OnPropertyChanged(nameof(WaterQualityRange));

    // —— 卡片最底下那行「最低 … 最高 …」搬到了大数字右侧：两段合成一句，卡片底部整块留给曲线 ——

    /// <summary>温度卡右侧小字：最低 12.9℃ · 最高 26℃。</summary>
    public string TempTrendRange => $"最低 {TempTrendLow} · 最高 {TempTrendHigh}";

    /// <summary>湿度卡右侧小字：最低 31% · 最高 55%。</summary>
    public string HumTrendRange => $"最低 {HumTrendLow} · 最高 {HumTrendHigh}";

    /// <summary>用电卡右侧小字：Low/High 本身已带「待机 / 峰值」「最少 / 最多」，直接拼。</summary>
    public string PowerTrendRange => $"{PowerTrendLow} · {PowerTrendHigh}";

    // 高低值随时会重算，合成句跟着刷新（否则右侧那行会停在旧数字上）
    partial void OnTempTrendLowChanged(string value) => OnPropertyChanged(nameof(TempTrendRange));
    partial void OnTempTrendHighChanged(string value) => OnPropertyChanged(nameof(TempTrendRange));
    partial void OnHumTrendLowChanged(string value) => OnPropertyChanged(nameof(HumTrendRange));
    partial void OnHumTrendHighChanged(string value) => OnPropertyChanged(nameof(HumTrendRange));
    partial void OnPowerTrendLowChanged(string value) => OnPropertyChanged(nameof(PowerTrendRange));
    partial void OnPowerTrendHighChanged(string value) => OnPropertyChanged(nameof(PowerTrendRange));

    // —— 用电卡的范围：今日逐小时，或近 7 / 30 天逐日（历史靠云端电量统计 + 本地采样拼） ——

    /// <summary>卡片大标题固定是「用电」：看今天还是看近 30 天由右上角的范围下拉表示，标题不重复带时间口径。</summary>
    [ObservableProperty] private string _powerTitle = "用电";

    /// <summary>柱子单位：逐小时是 W，逐日是度。</summary>
    [ObservableProperty] private string _powerChartUnit = "W";

    /// <summary>柱子的横轴是一天还是一小时。</summary>
    [ObservableProperty] private bool _powerIsDailyBars;

    /// <summary>用电卡画柱还是画线：7 / 30 天用柱，半年 / 1 年用线（点数太多，柱子会挤成一片）。</summary>
    [ObservableProperty] private bool _powerIsBars = true;

    [ObservableProperty] private IReadOnlyList<OptionItem> _powerRangeOptions = new List<OptionItem>
    {
        new() { Label = "今日", Value = "0" },
        new() { Label = "7 天", Value = "7" },
        new() { Label = "30 天", Value = "30" },
        new() { Label = "半年", Value = "180" },
        new() { Label = "1 年", Value = "365" }
    };

    [ObservableProperty] private string _selectedPowerRange = AppSettingsStore.GetPowerRange().ToString();

    // —— 看板刷新节奏：编辑弹窗里可以设「更新频率」，只节流这块看板 ——

    /// <summary>
    /// 看板多久重算一次读数与曲线。0 = 跟随刷新（设备读数约 40 秒到一次，跟着它走最省）；
    /// 1 / 5 / 15 分钟则是隔这么久才重算，数字不会一直跳。设备卡与首页统计不受影响。
    /// </summary>
    [ObservableProperty] private IReadOnlyList<OptionItem> _boardRefreshOptions = new List<OptionItem>
    {
        new() { Label = "随设备刷新", Value = "0" },
        new() { Label = "1 分钟", Value = "1" },
        new() { Label = "5 分钟", Value = "5" },
        new() { Label = "15 分钟", Value = "15" }
    };

    [ObservableProperty] private string _selectedBoardRefresh = AppSettingsStore.GetDataBoardRefreshMinutes().ToString();

    /// <summary>上次重算看板的时刻；「跟随刷新」时不参与节流判断。</summary>
    private DateTime _lastTrendRefreshAt = DateTime.MinValue;

    /// <summary>到点没有：0 分钟（跟随刷新）永远算到点，还没算过也先算一次，别让看板空着。</summary>
    private bool BoardRefreshDue(DateTime now) =>
        AppSettingsStore.DataBoardRefreshMinutes <= 0
        || _lastTrendRefreshAt == DateTime.MinValue
        || now - _lastTrendRefreshAt >= TimeSpan.FromMinutes(AppSettingsStore.DataBoardRefreshMinutes);

    partial void OnSelectedBoardRefreshChanged(string value)
    {
        var minutes = int.TryParse(value, out var m) ? m : 0;
        AppSettingsStore.SetDataBoardRefreshMinutes(minutes);
        // 改完立刻按新节奏重算一次，不用等下一拍
        _lastTrendRefreshAt = DateTime.MinValue;
        RefreshTrendCards();
    }

    // —— 数据成熟度：刚装好时先不硬画 24 小时，曲线区改放一句说明 ——

    [ObservableProperty] private bool _showTempChart;
    [ObservableProperty] private bool _showHumChart;
    [ObservableProperty] private bool _showPowerChart;
    [ObservableProperty] private string _tempTrendPlaceholder = "";
    [ObservableProperty] private string _humTrendPlaceholder = "";
    [ObservableProperty] private string _powerTrendPlaceholder = "";

    /// <summary>标题右侧的口径说明：攒满一天写「近 24 小时」，早期写实际跨度。</summary>
    [ObservableProperty] private string _envTrendCaption = "每 5 分钟采样";

    /// <summary>按勾选的设备各拉一条自己的历史曲线：颜色按设备在候选列表里的序号固定取色，
    /// 只有一条时交回卡片主色样式（PaletteIndex = -1）。没有任何有效点的设备先不占图例。
    /// </summary>
    private IReadOnlyList<TrendSeries> BuildEnvLines(
        List<MijiaDevice> candidates,
        List<MijiaDevice> selected,
        Func<EnvReading, double?> field,
        DateTime now, TimeSpan window, TimeSpan step)
    {
        if (selected.Count == 0) return Array.Empty<TrendSeries>();

        var roomCounts = RoomCountsOf(selected);

        var lines = new List<TrendSeries>(selected.Count);
        foreach (var d in selected)
        {
            var did = d.TargetDid;
            var series = _envHistory.Resample(
                p => p.ByDevice is { } by && by.TryGetValue(did, out var reading) ? field(reading) : null,
                now, window, step);
            if (!HasAnyValue(series)) continue;

            var index = candidates.IndexOf(d);
            if (index < 0) index = 0;
            lines.Add(new TrendSeries(DeviceSeriesLabel(d, roomCounts), series,
                TrendSeriesPalette.Brush(index, ThemeStore.IsLight), index));
        }

        if (lines.Count == 1) lines[0] = lines[0] with { PaletteIndex = -1 };
        return lines;
    }

    /// <summary>同房间里的设备数：图例和提示里房间名唯一时才用房间名，否则退回设备名。</summary>
    private static Dictionary<string, int> RoomCountsOf(IEnumerable<MijiaDevice> devices)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var d in devices)
        {
            if (string.IsNullOrWhiteSpace(d.RoomName)) continue;
            counts[d.RoomName] = counts.TryGetValue(d.RoomName, out var n) ? n + 1 : 1;
        }
        return counts;
    }

    private static string DeviceSeriesLabel(MijiaDevice d, IReadOnlyDictionary<string, int> roomCounts) =>
        !string.IsNullOrWhiteSpace(d.RoomName) && roomCounts.TryGetValue(d.RoomName, out var n) && n == 1
            ? d.RoomName
            : d.Name;

    /// <summary>
    /// 大数字的口径汇总：点行身单选了某台设备且它当前有读数，就用它自己的值并标出它的图例名；
    /// 否则取这批设备当前有读数的几台求平均，多台时标「N 台平均」。悬停说明逐台列出读数，
    /// 和底部图例用同一套命名，一眼对得上。
    /// </summary>
    private static (double? Value, string Tag, string Tip) NowSummary(
        IReadOnlyList<MijiaDevice> selected, Func<MijiaDevice, double?> read, Func<double, string> display,
        MijiaDevice? primary = null)
    {
        var rooms = RoomCountsOf(selected);
        if (primary is not null && read(primary) is { } pv)
        {
            var label = DeviceSeriesLabel(primary, rooms);
            var full = string.IsNullOrWhiteSpace(primary.RoomName)
                ? primary.Name
                : $"{primary.RoomName} · {primary.Name}";
            return (pv, label, $"当前值来自 {full}：{display(pv)}");
        }

        var sum = 0.0;
        var n = 0;
        var parts = new List<string>();
        foreach (var d in selected)
        {
            if (read(d) is not { } v) continue;
            sum += v;
            n++;
            parts.Add($"{DeviceSeriesLabel(d, rooms)} {display(v)}");
        }

        if (n == 0) return (null, "", "暂无读数");
        var avg = sum / n;
        return n > 1
            ? (avg, $"{n} 台平均", $"{n} 台平均 · {string.Join(" · ", parts)}")
            : (avg, "", parts[0]);
    }

    private static bool HasAnyValue(IReadOnlyList<double> values)
    {
        foreach (var v in values)
            if (!double.IsNaN(v)) return true;
        return false;
    }

    /// <summary>所有曲线在同一格上的平均值；那一格都没采样时返回 null。</summary>
    private static double? ColumnAverage(IReadOnlyList<TrendSeries> lines, int index)
    {
        var sum = 0.0;
        var n = 0;
        foreach (var line in lines)
        {
            if (index < 0 || index >= line.Values.Count) continue;
            var v = line.Values[index];
            if (double.IsNaN(v)) continue;
            sum += v;
            n++;
        }
        return n == 0 ? null : sum / n;
    }

    // —— 卡片右上角的数据来源下拉：走程序内自绘的 OptionPicker，选一台设备看它自己的那条曲线 ——

    [ObservableProperty] private IReadOnlyList<OptionItem> _tempSources = Array.Empty<OptionItem>();
    [ObservableProperty] private IReadOnlyList<OptionItem> _humSources = Array.Empty<OptionItem>();
    [ObservableProperty] private IReadOnlyList<OptionItem> _powerSources = Array.Empty<OptionItem>();
    [ObservableProperty] private IReadOnlyList<OptionItem> _waterSources = Array.Empty<OptionItem>();
    [ObservableProperty] private IReadOnlyList<OptionItem> _waterQualitySources = Array.Empty<OptionItem>();

    /// <summary>每张卡各自选中的数据来源 did；空串 = 全屋口径（温湿度跟随环境概览、用电/用水取叠加）。</summary>
    [ObservableProperty] private string _selectedTempSource = AppSettingsStore.GetTrendSource("temp");
    [ObservableProperty] private string _selectedHumSource = AppSettingsStore.GetTrendSource("hum");

    /// <summary>温湿度卡「单选」出来的当前值来源 did：点下拉里某一行选它，只决定上面大数字用哪台的值；
    /// 右侧多选框勾哪几台仍各自决定曲线叠加。空串 = 没单选，大数字按叠加曲线取平均。</summary>
    [ObservableProperty] private string _selectedTempPrimary = AppSettingsStore.GetTrendSource("tempPrimary");
    [ObservableProperty] private string _selectedHumPrimary = AppSettingsStore.GetTrendSource("humPrimary");
    [ObservableProperty] private string _selectedPowerSource = AppSettingsStore.GetTrendSource("power");
    [ObservableProperty] private string _selectedWaterSource = AppSettingsStore.GetTrendSource("water");
    [ObservableProperty] private string _selectedWaterQualitySource = AppSettingsStore.GetTrendSource("tds");

    /// <summary>只有一台能选时才值得挂下拉，否则「全屋」和那台设备是同一个数。</summary>
    [ObservableProperty] private bool _canPickTempSource;
    [ObservableProperty] private bool _canPickHumSource;
    [ObservableProperty] private bool _canPickPowerSource;
    [ObservableProperty] private bool _canPickWaterSource;
    [ObservableProperty] private bool _canPickWaterQualitySource;

    /// <summary>
    /// 轮询拿到温湿度后调一次：写进本地历史并按最新数据刷新三张卡。
    /// 间隔不足 5 分钟的重复调用只会更新最后一格，不会把曲线灌出锯齿。
    /// </summary>
    private void SampleTrendNow()
    {
        var metered = _allDevices.Where(d => !IsDeletedDevice(d) && EnergyStatsService.CanShowEnergy(d)).ToList();
        HasMetering = metered.Count > 0;

        // 离线设备的功率是云的陈旧值，宁可不采也不要把「关机了还在耗电」画进曲线
        // 只有 electric-power（瞬时瓦数）能进全屋叠加；空调那种只报累计电量的按差值另算
        var onlineMetered = metered.Where(d => d.IsOnline && d.PowerWatts.HasValue).ToList();
        double? power = onlineMetered.Count > 0
            ? onlineMetered.Sum(d => d.PowerWatts!.Value)
            : null;

        // 每台设备再单独记一份：卡上切到某台设备时，画的就是它自己的历史
        var byDevice = new Dictionary<string, EnvReading>(StringComparer.Ordinal);
        foreach (var d in TrendDevices)
        {
            if (!d.IsOnline) continue; // 离线读数同样是陈旧值
            var t = d.TemperatureC;
            var h = d.Humidity;
            var w = d.PowerWatts;
            var e = d.EnergyKwh;
            var water = d.WaterLiters;
            var tds = d.TdsOut;
            var gas = d.GasM3;
            if (t is null && h is null && w is null && e is null && water is null && tds is null && gas is null) continue;
            byDevice[d.TargetDid] = new EnvReading(t, h, w, e, water, tds, gas);
        }

        _envHistory.Sample(DateTime.Now, _liveTemp, _liveHumidity, power, byDevice);
        // 采样照旧落盘，只有卡片重算跟着「更新频率」走：调慢后数字不会每拍都动
        if (BoardRefreshDue(DateTime.Now)) RefreshTrendCards();
    }

    /// <summary>
    /// 重启后合成水表/气表别从 0 重来：用历史里这台设备最后一次累计值接上，
    /// 否则新采样的 0 会把旧曲线的正向增量全部卡住。
    /// </summary>
    private void RestoreMeterBaselines()
    {
        foreach (var d in TrendDevices.Where(x => x.IsWaterDevice))
        {
            if (!d.WaterMeterInit && d.WaterLiters is null &&
                _envHistory.LatestDevice(d.TargetDid, r => r.WaterLiters) is { } water)
            {
                d.WaterMeterInit = true;
                d.WaterLiters = water;
            }

            if (!d.GasMeterInit && d.GasM3 is null &&
                _envHistory.LatestDevice(d.TargetDid, r => r.GasM3) is { } gas)
            {
                d.GasMeterInit = true;
                d.GasM3 = gas;
            }
        }
    }

    /// <summary>
    /// 拉云端「电量统计」（米家 App 里那张用电统计表）：规格解析完成后先来一次，之后每 10 分钟跟着轮询刷新。
    /// 只对规格里有 electric-power / power-consumption 的设备试，别的设备本来就没有统计表。
    /// </summary>
    private async Task RefreshEnergyStatsAsync(bool force = false)
    {
        if (_client is not { } client || _cloudEnergyBusy) return;
        if (!force && (DateTime.Now - _cloudEnergyAt).TotalMinutes < 10) return;

        _cloudEnergyBusy = true;
        try
        {
            var targets = TrendDevices
                .Where(d => d.IsOnline && EnergyStatsService.MightHaveStats(d))
                .ToList();

            foreach (var d in targets)
            {
                DeviceEnergy? energy;
                try { energy = await EnergyStatsService.FetchTodayAsync(client, d, 365, _envHistory.LatestDevice(d.TargetDid, r => r.EnergyKwh)); }
                catch { energy = null; }

                if (energy is not null) _cloudEnergy[d.TargetDid] = energy;
                else _cloudEnergy.Remove(d.TargetDid);
            }

            _cloudEnergyAt = DateTime.Now;
            RefreshTrendCards();
        }
        finally
        {
            _cloudEnergyBusy = false;
        }
    }

    /// <summary>
    /// 重算数据看板每张卡的文字与序列：有设备就用真实采样，没有设备的卡改铺一份示例数据并标「预览」。
    /// 没有历史时真实卡的序列为空、数值退回当前读数。
    /// </summary>
    /// <summary>
    /// 数据看板整拍重算完成。桌面数据卡、其他独立窗口都挂在这一拍上同步，
    /// 不再靠猜属性名去拼刷新时机。
    /// </summary>
    public event Action? TrendCardsUpdated;

    public void RefreshTrendCards()
    {
        try
        {
            RefreshTrendCardsCore();
        }
        finally
        {
            TrendCardsUpdated?.Invoke();
        }
    }

    private void RefreshTrendCardsCore()
    {
        var now = DateTime.Now;
        // 记下这一拍：开了「更新频率」后，轮询里的定时重算按这一刻起算
        _lastTrendRefreshAt = now;
        // 每类卡片有没有真实设备：显隐由「用户选择 / 默认全铺」决定，数据由「真实 / 演示」决定
        // 打开了「所有家庭的数据源」时，其他家庭的设备也算「有」——卡片不该退成预览
        var pool = TrendDevices.ToList();
        HasTempReading = pool.Any(d => !d.IsWaterDevice && d.TemperatureC.HasValue);
        HasHumReading = pool.Any(d => !d.IsWaterDevice && d.Humidity.HasValue);
        HasWaterMeter = pool.Any(d => d.HasWaterUsage);
        HasWaterQuality = pool.Any(d => d.TdsOut.HasValue);
        HasGasMeter = pool.Any(d => d.HasGasUsage);
        HasScale = pool.Any(IsScaleDevice);
        // 云端电量统计可能补出「只报累计电量」的设备（空调这类），用电卡到这一步才算真正定下来
        HasMetering = pool.Any(d => EnergyStatsService.CanShowEnergy(d)
            || _cloudEnergy.ContainsKey(d.TargetDid));
        // 电网卡不认米家设备，只认有没有在「电网」页登录过南网 / 国网账号；没登录就铺示例数据并标「预览」
        HasGridAccount = DeveloperEntriesVisible
            && _utilitySync?.Runtimes.Any(r => IsGridProvider(r.Account.ProviderId)) == true;

        // 逐卡预览标记：整段演示，或缺这类设备时，用示例数据把卡片铺满
        IsTempPreview = IsTrendPreview || !HasTempReading;
        IsHumPreview = IsTrendPreview || !HasHumReading;
        IsPowerPreview = IsTrendPreview || !HasMetering;
        IsWaterPreview = IsTrendPreview || !HasWaterMeter;
        IsGasPreview = IsTrendPreview || !HasGasMeter;
        IsQualityPreview = IsTrendPreview || !HasWaterQuality;
        IsScalePreview = IsTrendPreview || !HasScale;
        IsGridPreview = IsTrendPreview || !HasGridAccount;

        // 空气小卡与上面这些大卡同一拍刷新：整段演示时也铺示例数据，卡片样式和真实态一致
        RefreshAirCards();

        // 说明弹窗开着时，顶部标签跟着每一拍重算：读数到货的卡自动从列表里消失，
        // 全部读到真数据就收起弹窗，不把「启动那会儿的空读数」留在屏幕上误导人。
        if (IsTrendPreviewNoticeOpen)
        {
            var previewCards = CollectTrendPreviewCards();
            TrendPreviewNoticeCards = previewCards;
            if (previewCards.Count == 0) IsTrendPreviewNoticeOpen = false;
        }

        ShowEnvTrend = DataBoardVisible;

        if (IsTrendPreview)
        {
            // 整段演示：没有设备可选，来源下拉全部收起；范围下拉保留，切范围会把示例数据换一种口径重画
            CanPickTempSource = false;
            CanPickHumSource = false;
            CanPickPowerSource = false;
            CanPickWaterSource = false;
            CanPickWaterQualitySource = false;
            ApplyPreviewData();
            EnvTrendCaption = "近 24 小时 · 每 5 分钟采样";
            return;
        }

        RebuildTrendSources();
        // 首次打开：用户还没选过时间范围的用电 / 用水 / 用气卡，按家里现有的历史挑一个不空的默认跨度
        SeedFirstRunRanges(now);
        // 体脂秤记录走云端 eco 接口，半小时补拉一次；拉到后由 ApplyScaleData 回填卡片
        if (!IsScalePreview) _ = EnsureScaleHistoryAsync();

        // 温湿度按多选口径叠加：每台勾选的设备各画自己那条历史曲线，共用一个值域。
        // 一个都没勾就是本家庭全部带该项读数的设备；空串 / 显式勾选都走同一份逻辑。
        var tempPick = SourcePick.Parse(SelectedTempSource);
        var humPick = SourcePick.Parse(SelectedHumSource);
        var tempCandidates = SortedSourceDevices(d =>
            !d.IsWaterDevice && (DeviceHasTemp(d) || ExplicitInPick(tempPick, d)));
        var humCandidates = SortedSourceDevices(d =>
            !d.IsWaterDevice && (DeviceHasHum(d) || ExplicitInPick(humPick, d)));
        var tempSelected = tempCandidates.Where(d => InPick(tempPick, d)).ToList();
        var humSelected = humCandidates.Where(d => InPick(humPick, d)).ToList();

        // 大数字：点行身单选了某台设备就用它自己的当前读数；没单选时取图上这批设备当前读数的平均。
        // 多台叠加时旁边标出设备/口径，悬停列出逐台读数
        var tempPrimary = SelectedTempPrimary.Length == 0
            ? null
            : tempSelected.FirstOrDefault(d => string.Equals(d.TargetDid, SelectedTempPrimary, StringComparison.Ordinal));
        var humPrimary = SelectedHumPrimary.Length == 0
            ? null
            : humSelected.FirstOrDefault(d => string.Equals(d.TargetDid, SelectedHumPrimary, StringComparison.Ordinal));
        var tempSummary = NowSummary(tempSelected, d => d.IsWaterDevice ? null : d.TemperatureC,
            v => $"{v:0.#}℃", tempPrimary);
        var humSummary = NowSummary(humSelected, d => d.IsWaterDevice ? null : d.Humidity,
            v => $"{v:0}%", humPrimary);
        double? tempNow = tempSummary.Value;
        double? humNow = humSummary.Value;

        var tempCoverage = _envHistory.CoverageDevices(r => r.Temp,
            tempSelected.Select(d => d.TargetDid).ToList(), now, TrendWindow);
        var humCoverage = _envHistory.CoverageDevices(r => r.Humidity,
            humSelected.Select(d => d.TargetDid).ToList(), now, TrendWindow);
        var tempWindow = PickWindow(tempCoverage);
        var humWindow = PickWindow(humCoverage);

        // 温度
        if (IsTempPreview)
        {
            ApplyTempPreview(now);
        }
        else
        {
            var tempPlaceholder = EnvPlaceholder(tempPick, tempNow, tempCoverage,
                "所选设备暂无温度读数", "正在采样 · 攒到半小时后出曲线");
            ShowTempChart = tempPlaceholder.Length == 0;
            TempTrendPlaceholder = tempPlaceholder;

            var tempLines = ShowTempChart
                ? BuildEnvLines(tempCandidates, tempSelected, r => r.Temp, now, tempWindow.Window,
                    TimeSpan.FromMinutes(TrendStepMinutes))
                : Array.Empty<TrendSeries>();
            TempTrendLines = tempLines;
            TempTrendSeries = tempLines.Count > 0 ? tempLines[0].Values : Array.Empty<double>();
            TempTrendSourceTag = tempSummary.Tag;
            TempTrendSourceTip = tempSummary.Tip;
            TempTrendValue = tempNow is { } tn ? $"{tn:0.#}" : "—";
            TempTrendNote = TempComfortOf(tempNow);
            TempTrendLow = MinText(tempLines, "℃");
            TempTrendHigh = MaxText(tempLines, "℃");

            // 「较昨日」只在真攒满一天时才有意义；早期窗口里第一格不是昨天同一时刻
            double? tempDelta = tempWindow.Full && tempNow is { } t && ColumnAverage(tempLines, 0) is { } t0
                ? t - t0
                : null;
            TempTrendDelta = tempDelta is { } dt ? $"较昨日 {dt:+0.0;-0.0;0.0}℃" : "";
            HasTempDelta = tempDelta.HasValue;
        }

        // 湿度
        if (IsHumPreview)
        {
            ApplyHumPreview(now);
        }
        else
        {
            var humPlaceholder = EnvPlaceholder(humPick, humNow, humCoverage,
                "所选设备暂无湿度读数", "正在采样 · 攒到半小时后出曲线");
            ShowHumChart = humPlaceholder.Length == 0;
            HumTrendPlaceholder = humPlaceholder;

            var humLines = ShowHumChart
                ? BuildEnvLines(humCandidates, humSelected, r => r.Humidity, now, humWindow.Window,
                    TimeSpan.FromMinutes(TrendStepMinutes))
                : Array.Empty<TrendSeries>();
            HumTrendLines = humLines;
            HumTrendSeries = humLines.Count > 0 ? humLines[0].Values : Array.Empty<double>();
            HumTrendSourceTag = humSummary.Tag;
            HumTrendSourceTip = humSummary.Tip;
            HumTrendValue = humNow is { } hn ? $"{hn:0}" : "—";
            HumTrendNote = HumComfortOf(humNow);
            HumTrendLow = MinText(humLines, "%");
            HumTrendHigh = MaxText(humLines, "%");

            double? humDelta = humWindow.Full && humNow is { } h && ColumnAverage(humLines, 0) is { } h0
                ? h - h0
                : null;
            HumTrendDelta = humDelta is { } dh ? $"较昨日 {dh:+0;-0;0}%" : "";
            HasHumDelta = humDelta.HasValue;
        }

        // 标题口径：只拿真实曲线判断——预览卡里的曲线不是采样来的，别拿它当「近 24 小时」的证据
        var tempChartReal = ShowTempChart && !IsTempPreview;
        var humChartReal = ShowHumChart && !IsHumPreview;
        if ((!IsTempPreview && tempWindow.Full) || (!IsHumPreview && humWindow.Full))
            EnvTrendCaption = "近 24 小时 · 每 5 分钟采样";
        else if (tempChartReal || humChartReal)
            EnvTrendCaption = $"近 {SpanText(tempChartReal ? tempWindow.Window : humWindow.Window)} · 每 5 分钟采样";
        else if (HasTempReading || HasHumReading)
            EnvTrendCaption = "正在积累 · 每 5 分钟采样";
        else if (HasWaterMeter || HasWaterQuality || HasGasMeter)
            EnvTrendCaption = "每 5 分钟采样";
        else
            EnvTrendCaption = ""; // 全是预览卡时，口径由各卡自己的范围和单位说明

        if (IsPowerPreview) ApplyPowerPreview(now); else RefreshPower(now);
        if (IsWaterPreview) ApplyWaterPreview(now); else RefreshWater(now);
        if (IsQualityPreview) ApplyQualityPreview(now); else RefreshWaterQuality(now);
        if (IsGasPreview) ApplyGasPreview(now); else RefreshGas(now);
        RefreshUsageRecords(now);
        if (IsScalePreview) ApplyScalePreview();
        if (IsGridPreview) ApplyGridPreview(now); else RefreshGrid(now);

        ShowEnvTrend = DataBoardVisible;

        // 首次看到预览卡时说明一次，之后只在用户点「预览」标识时再出现
        OfferTrendPreviewNoticeOnce();
    }

    /// <summary>
    /// 横轴窗口：攒满一天就用 24 小时；早期贴合实测跨度（至少铺 30 分钟），
    /// 免得几个点被拉成一条横跨全天的假长线、缩在右端成一个钩子。
    /// </summary>
    private static (TimeSpan Window, bool Full) PickWindow((int Count, TimeSpan Span) coverage)
    {
        if (coverage.Span >= FullCoverage) return (TrendWindow, true);

        var minutes = Math.Max(30, Math.Ceiling(coverage.Span.TotalMinutes / TrendStepMinutes) * TrendStepMinutes);
        return (TimeSpan.FromMinutes(minutes), false);
    }

    /// <summary>温湿度曲线区的空态：没勾设备 / 没读数 / 还在攒，分别说实话。</summary>
    private static string EnvPlaceholder(SourcePick pick, double? live, (int Count, TimeSpan Span) coverage,
        string missingText, string warmingText)
    {
        if (pick.Empty) return "没勾设备 · 展开下拉勾一台";
        if (live is null && coverage.Count == 0) return missingText;
        if (coverage.Count < WarmingPoints) return warmingText;
        return "";
    }

    /// <summary>曲线区该画图还是该说一句话：没传感器说明没传感器，格子不够就说明还在攒。</summary>
    private static string PlaceholderFor(double? live, (int Count, TimeSpan Span) coverage,
        string missingText, string warmingText)
    {
        if (live is null) return missingText;
        if (coverage.Count < WarmingPoints) return warmingText;
        return "";
    }

    /// <summary>窗口长度的人话：「30 分钟」「1 小时」「3 小时」。</summary>
    private static string SpanText(TimeSpan window)
    {
        if (window < TimeSpan.FromHours(1))
            return $"{Math.Max(5, (int)Math.Round(window.TotalMinutes))} 分钟";
        if (window < TimeSpan.FromHours(2)) return "1 小时";
        return $"{Math.Round(window.TotalHours):0} 小时";
    }

    /// <summary>
    /// 刷新三张卡的来源下拉：温度、湿度各列出有该读数的设备；用电 / 用水 / 用气逐台列出，多选决定叠哪几台。
    /// 设备没变就不重建列表——每拍重建会让正开着的下拉重新播一遍展开动画。
    /// </summary>
    private void RebuildTrendSources()
    {
        // 候选里除了「这一拍有读数的设备」，还要留住用户已经勾选的设备：
        // 各台设备的读数是一拍一拍陆续回来的，先到货的几台会立刻把列表填满，
        // 这时用户勾的那台若还没回包，就会被当成「已经被撤掉」而从列表里消失。
        var tempPick = SourcePick.Parse(SelectedTempSource);
        var humPick = SourcePick.Parse(SelectedHumSource);
        var powerPick = SourcePick.Parse(SelectedPowerSource);
        var waterPick = SourcePick.Parse(SelectedWaterSource);
        var gasPick = SourcePick.Parse(SelectedGasSource);

        var tempDevices = SortedSourceDevices(d =>
            !d.IsWaterDevice && (DeviceHasTemp(d) || ExplicitInPick(tempPick, d)));
        var humDevices = SortedSourceDevices(d =>
            !d.IsWaterDevice && (DeviceHasHum(d) || ExplicitInPick(humPick, d)));
        var powerDevices = SortedSourceDevices(d =>
            EnergyStatsService.CanShowEnergy(d) || ExplicitInPick(powerPick, d));
        var waterDevices = SortedSourceDevices(d => d.HasWaterUsage || ExplicitInPick(waterPick, d));
        var gasDevices = SortedSourceDevices(d => d.HasGasUsage || ExplicitInPick(gasPick, d));
        var tdsDevices = SortedSourceDevices(d => d.TdsOut.HasValue || d.TargetDid == SelectedWaterQualitySource);

        var signature = string.Join("|",
            string.Join(",", tempDevices.Select(SignatureOf)),
            string.Join(",", humDevices.Select(SignatureOf)),
            string.Join(",", powerDevices.Select(SignatureOf)),
            string.Join(",", waterDevices.Select(SignatureOf)),
            string.Join(",", gasDevices.Select(SignatureOf)),
            string.Join(",", tdsDevices.Select(SignatureOf)));

        if (signature == _sourceSignature) return;
        _sourceSignature = signature;

        // 温湿度也走多选叠加：空串 = 本家庭所有带该项读数的设备各自一条曲线，勾哪几台就只叠哪几台；
        // 老配置里的单个 did 仍是只显示那一台，只有设备真的从家庭里撤掉后才回落成全部叠加
        _resettingSources = true;
        try
        {
            // 打开了「所有家庭的数据源」但额外设备还没到货时，候选只有本家庭这几台：
            // 这时候别判定「选中的设备没了」，不然每次启动都会把指向其他家庭的选择清掉
            var sourcesIncomplete = DataBoardAllHomes && _extraSourceDevices.Count == 0;
            if (!sourcesIncomplete)
            {
                SelectedTempSource = PrunePick(SelectedTempSource, tempDevices);
                SelectedHumSource = PrunePick(SelectedHumSource, humDevices);
                if (!PrimaryAvailable(SelectedTempSource, SelectedTempPrimary, tempDevices))
                    SelectedTempPrimary = "";
                if (!PrimaryAvailable(SelectedHumSource, SelectedHumPrimary, humDevices))
                    SelectedHumPrimary = "";
                // 叠加类来源：多选里被撤掉的设备从勾选里剔掉，一台不剩就回到「全部叠加」
                SelectedPowerSource = PrunePick(SelectedPowerSource, powerDevices);
                SelectedWaterSource = PrunePick(SelectedWaterSource, waterDevices);
                SelectedGasSource = PrunePick(SelectedGasSource, gasDevices);
                // 水质没有「全部设备平均」这种口径：没有有效选择时落到第一台净水器；
                // 一台净水器都还没读数时先留着用户的选择，等读数到货再判定
                if (tdsDevices.Count > 0)
                    SelectedWaterQualitySource = SelectedWaterQualitySource.Length > 0 &&
                        tdsDevices.Any(d => d.TargetDid == SelectedWaterQualitySource)
                        ? SelectedWaterQualitySource
                        : tdsDevices.FirstOrDefault()?.TargetDid ?? "";
            }
        }
        finally
        {
            _resettingSources = false;
        }

        TempSources = BuildStackSources(tempDevices);
        HumSources = BuildStackSources(humDevices);
        // 用电 / 用水 / 用气可以多台叠加：下拉逐台勾选，勾上哪几台就只叠哪几台；
        // 一个都不勾（全部默认）就是本家庭全部叠加，和其他家庭的设备无关
        PowerSources = BuildStackSources(powerDevices);
        WaterSources = BuildStackSources(waterDevices);
        GasSources = BuildStackSources(gasDevices);
        WaterQualitySources = BuildSources(tdsDevices);

        // 热水器才有逐单记录，净水器只累计制水：范围选项跟着数据源走
        var waterLongRanges = waterDevices.Any(d => d.CategoryName == "water-heater");
        WaterRangeOptions = BuildRangeOptions(waterLongRanges);
        GasRangeOptions = BuildRangeOptions(true);
        if (!WaterRangeOptions.Any(o => o.Value.ToString() == SelectedWaterRange)) SelectedWaterRange = "0";
        if (!GasRangeOptions.Any(o => o.Value.ToString() == SelectedGasRange)) SelectedGasRange = "0";

        // 有可选设备就挂下拉：一张卡至少要能说清「这个数是哪来的」，只一台设备时也能点开看一眼
        CanPickTempSource = tempDevices.Count > 0;
        CanPickHumSource = humDevices.Count > 0;
        CanPickPowerSource = powerDevices.Count > 0;
        CanPickWaterSource = waterDevices.Count > 0;
        CanPickGasSource = gasDevices.Count > 0;
        CanPickWaterQualitySource = tdsDevices.Count > 0;
    }

    /// <summary>范围下拉：今日 / 7 天，热水器再补 30 天、本月与半年。</summary>
    private static IReadOnlyList<OptionItem> BuildRangeOptions(bool allowLong)
    {
        var list = new List<OptionItem>
        {
            new() { Label = "今日", Value = "0" },
            new() { Label = "7 天", Value = "7" }
        };
        if (allowLong)
        {
            list.Add(new OptionItem { Label = "30 天", Value = "30" });
            list.Add(new OptionItem { Label = "本月", Value = "month" });
            list.Add(new OptionItem { Label = "半年", Value = "180" });
        }
        return list;
    }

    private List<MijiaDevice> SortedSourceDevices(Func<MijiaDevice, bool> has) =>
        TrendDevices.Where(has)
            .OrderBy(d => d.RoomName, StringComparer.CurrentCulture)
            .ThenBy(d => d.Name, StringComparer.CurrentCulture)
            .ToList();

    /// <summary>能出现在温度曲线里的设备：不是水类设备（水温不算室温），当前有读数或历史里采到过。</summary>
    private bool DeviceHasTemp(MijiaDevice d) =>
        !d.IsWaterDevice && (d.TemperatureC.HasValue
            || _envHistory.FirstAt(d.TargetDid, r => r.Temp) is not null);

    /// <summary>能出现在湿度曲线里的设备，口径同 <see cref="DeviceHasTemp"/>。</summary>
    private bool DeviceHasHum(MijiaDevice d) =>
        !d.IsWaterDevice && (d.Humidity.HasValue
            || _envHistory.FirstAt(d.TargetDid, r => r.Humidity) is not null);

    private static string SignatureOf(MijiaDevice d) => $"{d.TargetDid}:{d.HomeId}:{d.RoomName}:{d.Name}";

    /// <summary>
    /// 叠加卡的设备口径：空串 = 本家庭全部叠加（默认，新设备会自动跟进来）；
    /// 否则是逗号分隔的 did 列表——老配置里的单台设备本身就是只有一项的列表。
    /// </summary>
    private readonly record struct SourcePick(bool AllHome, string[] Dids)
    {
        /// <summary>
        /// 「一台都不勾」的口径（多选下拉全取消）。空串在这套卡里是「全部设备叠加」，
        /// 两者必须是两个值，否则全取消会立刻被理解成全选。字符串与
        /// <see cref="Controls.OptionPicker.MultiNoneValue"/> 的默认值一致。
        /// </summary>
        public const string None = "none";

        public static SourcePick Parse(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return new SourcePick(true, Array.Empty<string>());
            // 全取消：不叠加任何设备
            if (value.Trim() == None) return new SourcePick(false, Array.Empty<string>());
            var list = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return list.Length == 0 ? new SourcePick(true, Array.Empty<string>()) : new SourcePick(false, list);
        }

        public bool IsSingle => !AllHome && Dids.Length == 1;

        /// <summary>一台都不勾（全取消）：卡片上要说「没勾设备」，不能报成「全部设备」。</summary>
        public bool Empty => !AllHome && Dids.Length == 0;

        /// <summary>只勾了一台时是它的 did；全选或多选是空串（实时说明按叠加口径写）。</summary>
        public string SingleDid => IsSingle ? Dids[0] : "";
    }

    /// <summary>这台设备在这张卡的口径里要不要叠加：全选只算本家庭，多选只看勾了哪几台。</summary>
    private bool InPick(SourcePick pick, MijiaDevice d) =>
        pick.AllHome ? IsHomeDevice(d) : pick.Dids.Contains(d.TargetDid, StringComparer.Ordinal);

    /// <summary>用户明确勾了这一台（不含「全部」默认）：候选列表要把它留住，哪怕读数还没回来。</summary>
    private static bool ExplicitInPick(SourcePick pick, MijiaDevice d) =>
        !pick.AllHome && pick.Dids.Contains(d.TargetDid, StringComparer.Ordinal);

    /// <summary>剔除已经被撤掉的设备；一台都不剩就回到「全部叠加」，不让卡片卡在空口径上。</summary>
    private static string PrunePick(string value, IReadOnlyList<MijiaDevice> devices)
    {
        // 刚启动时候选还没到货：先别判定「设备没了」，否则每次启动都会丢一遍多选
        if (devices.Count == 0) return value;

        // 全取消是用户自己选的空口径：设备列表刷新后要留着，别回落成「全部叠加」
        if (value.Trim() == SourcePick.None) return value;

        var pick = SourcePick.Parse(value);
        if (pick.AllHome) return "";
        var alive = pick.Dids
            .Where(did => devices.Any(d => d.TargetDid == did))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return alive.Length == 0 ? "" : string.Join(",", alive);
    }

    /// <summary>
    /// 温湿度卡的来源：选中那台还在候选里就保留，设备真的从当前家庭里没了才回落到一台正在供数的。
    ///
    /// 以前这里会直接挑「同时有温湿度」的那台设备：启动瞬间设备列表里还没读数、候选是空的，
    /// 于是 temp / hum 两个选择都被清成空串写回配置；等读数补齐后两张卡又一起落到同一台
    /// 同温同湿的设备上，用户选的两个房间就这么并成了一个。
    /// 现在候选列表会把用户选中的那台一起留住（见 <see cref="RebuildTrendSources"/>），
    /// 候选为空时也一律原样保留，不再动用户的选择。
    ///
    /// 回落也按指标各自挑（温度挑一台会报温度的、湿度挑一台会报湿度的），
    /// 不再让两张卡共用同一台「温湿度都有」的设备，房间选择才相对独立。
    /// </summary>
    private static string ValidOrDefault(string did, IReadOnlyList<MijiaDevice> devices)
    {
        if (did.Length > 0 && devices.Any(d => d.TargetDid == did)) return did;
        // 这一项现在一台设备都没有：先别动用户的选择，等读数到货再判定
        if (devices.Count == 0) return did;

        return (devices.FirstOrDefault(d => d.IsOnline) ?? devices[0]).TargetDid;
    }

    /// <summary>下拉逐台列出设备：房间做行尾弱色（其他家庭的再带上家庭名），名称做行主文字。</summary>
    private IReadOnlyList<OptionItem> BuildSources(IReadOnlyList<MijiaDevice> devices)
    {
        var list = new List<OptionItem>(devices.Count);

        foreach (var d in devices)
            list.Add(new OptionItem
            {
                Label = d.Name,
                Value = d.TargetDid,
                Meta = SourceMeta(d),
                Device = d
            });

        return list;
    }

    /// <summary>用电/用水/用气的叠加多选：没有「全部」这一行，默认勾上本家庭的设备，取消勾选即不叠加。</summary>
    private IReadOnlyList<OptionItem> BuildStackSources(IReadOnlyList<MijiaDevice> devices)
    {
        var list = new List<OptionItem>(devices.Count);
        foreach (var d in devices)
            list.Add(new OptionItem
            {
                Label = d.Name,
                Value = d.TargetDid,
                Meta = SourceMeta(d),
                Device = d,
                IsDefaultOn = IsHomeDevice(d)
            });

        return list;
    }

    partial void OnSelectedTempSourceChanged(string value) => OnSourceChanged("temp", value);
    partial void OnSelectedHumSourceChanged(string value) => OnSourceChanged("hum", value);
    partial void OnSelectedTempPrimaryChanged(string value) => OnPrimaryChanged("temp", value);
    partial void OnSelectedHumPrimaryChanged(string value) => OnPrimaryChanged("hum", value);

    /// <summary>下拉里点行身单选了当前值来源：记下来并重画大数字与概览。</summary>
    private void OnPrimaryChanged(string key, string did)
    {
        AppSettingsStore.SetTrendSource(key == "temp" ? "tempPrimary" : "humPrimary", did);
        if (_resettingSources) return;
        if (key is "temp" or "hum") RecomputeEnvironment();
        RefreshTrendCards();
    }

    /// <summary>当前值来源是否仍在这张卡的候选与勾选里；设备被取消勾选或撤掉就清掉，回到叠加平均口径。</summary>
    private static bool PrimaryAvailable(string source, string primary, IReadOnlyList<MijiaDevice> devices)
    {
        if (primary.Length == 0) return true;
        if (!devices.Any(d => string.Equals(d.TargetDid, primary, StringComparison.Ordinal))) return false;
        var pick = SourcePick.Parse(source);
        if (pick.AllHome) return true;
        return !pick.Empty && pick.Dids.Contains(primary, StringComparer.Ordinal);
    }
    partial void OnSelectedPowerSourceChanged(string value) => OnSourceChanged("power", value);
    partial void OnSelectedWaterSourceChanged(string value) => OnSourceChanged("water", value);
    partial void OnSelectedGasSourceChanged(string value) => OnSourceChanged("gas", value);
    partial void OnSelectedWaterQualitySourceChanged(string value) => OnSourceChanged("tds", value);

    /// <summary>下拉里选了一台：写回配置并按新口径重画；建列表期间的复位不重算。</summary>
    private void OnSourceChanged(string key, string did)
    {
        AppSettingsStore.SetTrendSource(key, did);
        if (_resettingSources) return;
        // 单选出来的当前值来源被取消勾选 / 清空时一并清掉，大数字回到叠加平均
        if (key == "temp" && !PrimaryAvailable(did, SelectedTempPrimary, SourceDevicesForTemp()))
            SelectedTempPrimary = "";
        else if (key == "hum" && !PrimaryAvailable(did, SelectedHumPrimary, SourceDevicesForHum()))
            SelectedHumPrimary = "";
        // 温湿度换设备时，顶部概览胶囊跟着换
        if (key is "temp" or "hum") RecomputeEnvironment();
        RefreshTrendCards();
    }

    private List<MijiaDevice> SourceDevicesForTemp() =>
        SortedSourceDevices(d => !d.IsWaterDevice && DeviceHasTemp(d));

    private List<MijiaDevice> SourceDevicesForHum() =>
        SortedSourceDevices(d => !d.IsWaterDevice && DeviceHasHum(d));

    /// <summary>
    /// 取数函数：没选设备时读全屋那一项；选了就读这台设备自己的那一项，
    /// 但这台设备被采到之前的那一段沿用全屋口径——换房间不会让已经画出来的曲线整条消失，
    /// 它开始上报以后才完全按它自己的读数走。
    /// </summary>
    private static Func<EnvPoint, double?> PickFor(
        Func<EnvPoint, double?> all, Func<EnvReading, double?> field, string did, DateTime? firstAt)
    {
        if (did.Length == 0) return all;

        return p =>
        {
            // 这台设备还没开始上报（或本来就没这一项）：接着画切换前那整条全屋曲线
            if (firstAt is not { } start || p.Time < start) return all(p);

            if (p.ByDevice is { } by && by.TryGetValue(did, out var reading) && field(reading) is { } value)
                return value;

            // 已经在报它自己了，这一格它没数就是没数，不拿全屋值凑
            return null;
        };
    }

    /// <summary>卡片主读数的当前值：没选设备就用全屋口径的值，选了就取那台设备的实时读数。</summary>
    private double? SourceNowValue(string did, Func<MijiaDevice, double?> read, double? fallback)
    {
        if (did.Length == 0) return fallback;
        var device = TrendDevices.FirstOrDefault(d => d.TargetDid == did);
        return device is null ? fallback : read(device);
    }

    /// <summary>标题行双击：真实 ⇄ 演示数据。演示只填界面，不进 <see cref="EnvHistoryStore"/>。</summary>
    public void ToggleTrendPreview()
    {
        IsTrendPreview = !IsTrendPreview;
        RefreshTrendCards();
    }

    /// <summary>
    /// 整段演示：把所有卡都铺成示例数据（双击标题行时用）。
    /// 只填 UI，绝不写进 <see cref="EnvHistoryStore"/>，也不会被当成真实读数。
    /// </summary>
    private void ApplyPreviewData()
    {
        var now = DateTime.Now;
        ApplyTempPreview(now);
        ApplyHumPreview(now);
        ApplyPowerPreview(now);
        ApplyWaterPreview(now);
        ApplyGasPreview(now);
        ApplyQualityPreview(now);
        ApplyScalePreview();
        ApplyGridPreview(now);
        EnvTrendCaption = "近 24 小时 · 每 5 分钟采样";
    }

    /// <summary>演示数据的示例房间：每间一个固定的温湿度偏置与起伏幅度，叠起来像多台温湿度计。</summary>
    private static readonly (string Name, double TempOffset, double TempAmp, double HumOffset, double HumAmp)[] DemoEnvRooms =
    {
        ("客厅", 0.0, 3.2, 0.0, 8.0),
        ("主卧", 0.6, 2.7, 3.0, 7.0),
        ("次卧", 0.2, 2.4, 1.0, 6.5),
        ("书房", 1.1, 3.0, -4.0, 7.5),
        ("餐厅", -0.3, 3.3, 2.0, 8.5),
        ("厨房", 1.7, 3.8, -6.0, 9.0),
        ("卫生间", 1.2, 2.2, 12.0, 6.0),
        ("阳台", -2.3, 4.6, 6.0, 10.0),
    };

    /// <summary>温度演示：每间房一条自己的曲线（按一天里真实的冷暖节奏走），本机设备不够时也能看到多台叠加的样子。</summary>
    private void ApplyTempPreview(DateTime now)
    {
        var count = (int)(TrendWindow.TotalMinutes / TrendStepMinutes) + 1;
        var lines = new List<TrendSeries>(DemoEnvRooms.Length);
        for (var i = 0; i < DemoEnvRooms.Length; i++)
        {
            var room = DemoEnvRooms[i];
            var values = DemoCurve(now, count, 21.4 + room.TempOffset, room.TempAmp, 15, 0.35 + i * 0.05);
            lines.Add(new TrendSeries(room.Name, values, TrendSeriesPalette.Brush(i, ThemeStore.IsLight), i));
        }
        var temps = lines[0].Values;
        TempTrendSeries = temps;
        TempTrendLines = lines;
        TempTrendPlaceholder = "";
        ShowTempChart = true;

        TempTrendSourceTag = "";
        TempTrendSourceTip = "示例数据";
        var tNow = temps[^1];
        TempTrendValue = $"{tNow:0.#}";
        TempTrendNote = TempComfortOf(tNow);
        TempTrendLow = MinText(lines, "℃");
        TempTrendHigh = MaxText(lines, "℃");
        TempTrendDelta = $"较昨日 {tNow - temps[0]:+0.0;-0.0;0.0}℃";
        HasTempDelta = true;
    }

    /// <summary>湿度演示：和温度反过来，凌晨最潮、午后最干；同样每间房一条曲线。</summary>
    private void ApplyHumPreview(DateTime now)
    {
        var count = (int)(TrendWindow.TotalMinutes / TrendStepMinutes) + 1;
        var lines = new List<TrendSeries>(DemoEnvRooms.Length);
        for (var i = 0; i < DemoEnvRooms.Length; i++)
        {
            var room = DemoEnvRooms[i];
            var values = DemoCurve(now, count, 52 + room.HumOffset, room.HumAmp, 3, 2.2 + i * 0.15);
            lines.Add(new TrendSeries(room.Name, values, TrendSeriesPalette.Brush(i, ThemeStore.IsLight), i));
        }
        var hums = lines[0].Values;
        HumTrendSeries = hums;
        HumTrendLines = lines;
        HumTrendPlaceholder = "";
        ShowHumChart = true;

        HumTrendSourceTag = "";
        HumTrendSourceTip = "示例数据";
        var hNow = hums[^1];
        HumTrendValue = $"{hNow:0}";
        HumTrendNote = HumComfortOf(hNow);
        HumTrendLow = MinText(lines, "%");
        HumTrendHigh = MaxText(lines, "%");
        HumTrendDelta = $"较昨日 {hNow - hums[0]:+0;-0;0}%";
        HasHumDelta = true;
    }

    /// <summary>用电演示：今日按典型家庭作息给逐小时平均功率，多天给每天几度。</summary>
    private void ApplyPowerPreview(DateTime now)
    {
        var rangeDays = PowerRangeDays;
        if (rangeDays > 0)
        {
            var daily = DemoPowerDays(now, rangeDays);
            PowerChartUnit = "度";
            PowerIsDailyBars = true;
            PowerIsBars = rangeDays <= 30;
            PowerTrendSeries = daily;
            PowerTrendPlaceholder = "";
            ShowPowerChart = true;
            PowerTrendFocus = daily.Length - 1;

            var total = daily.Sum();
            PowerTrendValue = $"{total:0.##}";
            PowerTrendNow = $"日均 {total / daily.Length:0.##} 度";
            PowerTrendDelta = "";
            HasPowerDelta = false;
            PowerTrendLow = $"最少 {daily.Min():0.##} 度";
            PowerTrendHigh = $"最多 {daily.Max():0.##} 度";
            return;
        }

        var bars = DemoPowerBars(now);
        PowerChartUnit = "W";
        PowerIsDailyBars = false;
        PowerIsBars = true;
        PowerTrendSeries = bars;
        PowerTrendPlaceholder = "";
        ShowPowerChart = true;

        var focus = -1;
        var kwh = 0.0;
        var low = double.MaxValue;
        var high = double.MinValue;
        for (var i = 0; i < bars.Length; i++)
        {
            var v = bars[i];
            if (double.IsNaN(v)) continue;
            focus = i;
            kwh += v / 1000.0;
            if (v < low) low = v;
            if (v > high) high = v;
        }
        PowerTrendFocus = focus;
        PowerTrendValue = $"{kwh:0.##}";
        PowerTrendNow = focus >= 0 ? $"当前 {FormatWatts(bars[focus])}" : "";
        PowerTrendDelta = "较昨日 -6%";
        HasPowerDelta = true;
        PowerTrendLow = low == double.MaxValue ? "—" : $"待机 {FormatWatts(low)}";
        PowerTrendHigh = high == double.MinValue ? "—" : $"峰值 {FormatWatts(high)}";
    }

    /// <summary>电网卡的范围窗口：7 / 30 / 180 / 365 = 含今天在内的近 N 天，month = 本月 1 号到今天。</summary>
    private (DateTime Start, int Days) GridWindow(DateTime now)
    {
        var today = now.Date;
        return SelectedGridRange switch
        {
            "7" => (today.AddDays(-6), 7),
            "180" => (today.AddDays(-179), 180),
            "365" => (today.AddDays(-364), 365),
            "month" => (new DateTime(now.Year, now.Month, 1), now.Day),
            _ => (today.AddDays(-29), 30),
        };
    }

    /// <summary>电网演示数据：按天带起伏 + 固定噪声，保证 7 天窗口里也能看到绿→红的 5 档差别。</summary>
    private static double[] DemoGridKwh(DateTime start, int days)
    {
        var values = new double[days];
        for (var i = 0; i < days; i++)
        {
            var date = start.AddDays(i);
            var seed = date.Year * 367 + date.DayOfYear;
            var noise = ((seed * 9301 + 49297) % 233280) / 233280.0;
            var wave = Math.Sin((date.DayOfYear + date.Month * 17) * 0.55);
            values[i] = Math.Round(Math.Max(1.4, 7.6 + 3.3 * wave + (noise - 0.5) * 3.0), 1);
        }
        return values;
    }

    /// <summary>把一串逐日值连同日期标签、5 档配色一起写进电网卡（预览与真实共用同一套上色）。</summary>
    private void ApplyGridChart(DateTime start, double[] values, string tip, bool monthly = false)
    {
        // 真实数据里没记录的日子是 NaN：前后裁掉空白段，只画有数据的那几天
        // （半年范围刚登录只有两个月数据时尤其需要，不然柱子全挤在最右边）；
        // 按月汇总的全年视图保留完整 12 个月，没记录的月份留空，方便看出是整年
        var first = -1;
        var last = -1;
        for (var i = 0; i < values.Length; i++)
        {
            if (double.IsNaN(values[i])) continue;
            if (first < 0) first = i;
            last = i;
        }
        if (monthly && first >= 0)
        {
            first = 0;
            last = values.Length - 1;
        }

        if (first < 0 || (!monthly && last - first + 1 < 2))
        {
            ShowGridChart = false;
            GridTrendSeries = Array.Empty<double>();
            GridXLabels = Array.Empty<string>();
            GridBarBrushes = Array.Empty<IBrush?>();
            GridTrendFocus = -1;
            GridTrendValue = "—";
            GridTrendNow = "";
            GridTrendLow = "—";
            GridTrendHigh = "—";
            GridChartTip = "";
            GridTrendPlaceholder = first >= 0
                ? "再攒一天记录就能出柱状图"
                : values.Length < 2
                    ? "本月才开始 · 攒到 2 天记录后出柱状图"
                    : "这段时间还没有电网用电记录";
            return;
        }

        var span = last - first + 1;
        var series = new double[span];
        var labels = new string[span];
        var total = 0.0;
        var counted = 0;
        var max = 0.0;
        var min = double.MaxValue;
        var focus = -1;
        for (var i = 0; i < span; i++)
        {
            var v = values[first + i];
            series[i] = v;
            var labelDate = monthly ? start.AddMonths(first + i) : start.AddDays(first + i);
            // 悬停详情里带年份：跨年时可以明确看出是哪一年哪一月
            labels[i] = monthly
                ? $"{labelDate.Year}年{labelDate.Month}月"
                : $"{labelDate.Year}年{labelDate.Month}月{labelDate.Day}日";
            if (double.IsNaN(v)) continue;
            total += v;
            counted++;
            if (v > max) max = v;
            if (v < min) min = v;
            focus = i;
        }

        var legendMax = UtilityHeatScale.LegendMax(max);
        GridTrendSeries = series;
        GridXLabels = labels;
        GridBarBrushes = UtilityHeatScale.BuildSoftBrushes(series, legendMax);
        GridTrendFocus = focus;
        GridTrendValue = $"{total:0.00}";
        var unitName = monthly ? "个月" : "天";
        var avgName = monthly ? "月均" : "日均";
        GridTrendNow = counted < span
            ? $"{counted} {unitName}有记录 · {avgName} {total / counted:0.00} 度"
            : $"{avgName} {total / counted:0.00} 度";
        GridTrendLow = $"最少 {min:0.00} 度";
        GridTrendHigh = $"最多 {max:0.00} 度";
        GridTrendPlaceholder = "";
        GridChartTip = tip;
        ShowGridChart = true;
    }

    /// <summary>全年演示数据：12 个月的用电量，按季节起伏，保证能看到绿→红的 5 档。</summary>
    private static double[] DemoGridMonthly()
    {
        var values = new double[12];
        for (var i = 0; i < 12; i++)
        {
            var wave = Math.Sin((i - 1) * 0.55);
            var noise = ((i * 9301 + 49297) % 233280) / 233280.0;
            values[i] = Math.Round(Math.Max(80, 340 + 190 * wave + (noise - 0.5) * 90), 0);
        }
        return values;
    }

    private void ApplyGridPreview(DateTime now)
    {
        GridBalanceText = "";
        // 全年按 12 个月的月度用电画柱，跟半年的逐日视图区分开
        if (SelectedGridRange == "365")
        {
            var startMonth = new DateTime(now.Year, now.Month, 1).AddMonths(-11);
            ApplyGridChart(startMonth, DemoGridMonthly(), "示例数据 · 按月合计 · 颜色越红表示当月用电越多", monthly: true);
            return;
        }
        var (start, days) = GridWindow(now);
        // 月初 1 号只有一天：预览也补成两天，免得示例卡上只剩一块空白
        if (days < 2)
        {
            start = start.AddDays(1 - days);
            days = 2;
        }
        ApplyGridChart(start, DemoGridKwh(start, days), "示例数据 · 颜色越红表示当天用电越多");
    }

    /// <summary>电网卡真实数据：取电网卡下拉选中的南网 / 国网户号，没选到就挑第一个有逐日数据的。</summary>
    private void RefreshGrid(DateTime now)
    {
        var runtimes = _utilitySync?.Runtimes
            .Where(r => IsGridProvider(r.Account.ProviderId))
            .ToList() ?? new List<UtilityAccountRuntime>();
        var picked = PickGridRuntime(runtimes);
        if (picked is null)
        {
            ApplyGridPreview(now);
            return;
        }

        // 全年：一年 365 根逐日柱子太密，改成按 12 个月汇总的月度柱，跟半年的逐日视图区分开
        GridBalanceText = GridBalanceLine(picked);
        if (SelectedGridRange == "365")
        {
            RefreshGridMonthly(now, picked);
            return;
        }

        var points = BuildDailyPoints(picked.Snapshot);
        var byDate = new Dictionary<DateOnly, double>();
        foreach (var point in points)
        {
            byDate[point.Date] = byDate.TryGetValue(point.Date, out var existing)
                ? existing + point.Kwh
                : point.Kwh;
        }

        var (start, days) = GridWindow(now);
        var startDate = DateOnly.FromDateTime(start);
        var values = new double[days];
        Array.Fill(values, double.NaN);
        for (var i = 0; i < days; i++)
        {
            if (byDate.TryGetValue(startDate.AddDays(i), out var kwh)) values[i] = kwh;
        }

        var caption = GridAccountCaption(picked.Account);
        ApplyGridChart(start, values, $"{caption} · 颜色越红表示当天用电越多");
    }

    /// <summary>
    /// 电网卡全年视图：近 12 个月按自然月汇总。
    /// 已出账的月份优先用官方月度用电量（和账单一致），当月与没出账的月份用逐日用电合计补上。
    /// </summary>
    private void RefreshGridMonthly(DateTime now, UtilityAccountRuntime picked)
    {
        var snapshot = picked.Snapshot;
        var monthly = new Dictionary<(int Year, int Month), double>();
        if (snapshot is not null)
        {
            foreach (var reading in snapshot.Readings.Where(r =>
                         r.Kind == ReadingKind.Energy && r.MeterId.EndsWith(":month", StringComparison.Ordinal)))
            {
                var at = reading.At.LocalDateTime;
                var key = (at.Year, at.Month);
                monthly[key] = monthly.TryGetValue(key, out var prev)
                    ? Math.Max(prev, reading.Value)
                    : reading.Value;
            }
        }

        var dailyByMonth = new Dictionary<(int Year, int Month), double>();
        foreach (var point in BuildDailyPoints(snapshot))
        {
            var key = (point.Date.Year, point.Date.Month);
            dailyByMonth[key] = dailyByMonth.TryGetValue(key, out var prev) ? prev + point.Kwh : point.Kwh;
        }

        var startMonth = new DateTime(now.Year, now.Month, 1).AddMonths(-11);
        var values = new double[12];
        Array.Fill(values, double.NaN);
        for (var i = 0; i < 12; i++)
        {
            var month = startMonth.AddMonths(i);
            var key = (month.Year, month.Month);
            var isCurrent = month.Year == now.Year && month.Month == now.Month;
            if (isCurrent)
            {
                // 当月账单还没出，按已出的逐日用电累加
                if (dailyByMonth.TryGetValue(key, out var cur)) values[i] = cur;
                else if (monthly.TryGetValue(key, out var mv)) values[i] = mv;
            }
            else if (monthly.TryGetValue(key, out var mv))
            {
                values[i] = mv;
            }
            else if (dailyByMonth.TryGetValue(key, out var dv))
            {
                values[i] = dv;
            }
        }

        var caption = GridAccountCaption(picked.Account);
        ApplyGridChart(startMonth, values, $"{caption} · 按月合计 · 颜色越红表示当月用电越多", monthly: true);
    }

    /// <summary>电网卡顶部「查看详情」：跳到第三方 · 电网页，落在这张卡正在显示的户号与逐日用电明细上。</summary>
    [RelayCommand]
    private void OpenGridDetail()
    {
        if (!DeveloperEntriesVisible) return;
        UtilityAccountRuntime? picked = null;
        if (_utilitySync is not null)
        {
            var runtimes = _utilitySync.Runtimes.Where(r => IsGridProvider(r.Account.ProviderId)).ToList();
            picked = PickGridRuntime(runtimes);
        }

        if (picked is not null)
        {
            SelectUtilityAccount(picked.Account.Id);
            UtilityDetailTab = 0; // 逐日用电
        }
        ThirdPartyPageTab = 1; // 电网
        DismissDrawer();
        SelectedNavIndex = 4; // 第三方
    }

    /// <summary>用水演示：热水器一天两段洗澡高峰；用水一律按吨（m³），和真机卡同一口径。</summary>
    private void ApplyWaterPreview(DateTime now)
    {
        WaterTrendPlaceholder = "";
        WaterTrendDelta = "";
        HasWaterDelta = false;

        var rangeDays = WaterRangeDays;
        var isMonth = WaterIsMonthRange;
        var length = isMonth ? now.Day : rangeDays;

        if (length > 0)
        {
            var daily = DemoDailyUsage(now, length, 196, 38);
            var series = daily.Select(v => v / 1000.0).ToArray();
            WaterIsDailyBars = true;
            // 和用气卡一致：30 天内一天一根柱，只有半年这种上百格的长跨度才走曲线
            WaterIsBars = isMonth || rangeDays != 180;
            WaterChartUnit = "吨";
            WaterValueUnit = "m³（吨）";
            WaterTrendSeries = series;
            ShowWaterChart = true;
            WaterTrendFocus = WaterIsBars ? series.Length - 1 : -1;

            var dailyTotal = series.Sum();
            var format = isMonth ? "0.##" : "0.###";
            WaterTrendValue = dailyTotal.ToString(format);
            WaterTrendNow = $"日均 {(series.Sum() / series.Length).ToString(format)} 吨";
            WaterTrendLow = $"最少 {series.Min().ToString(format)} {WaterChartUnit}";
            WaterTrendHigh = $"最多 {series.Max().ToString(format)} {WaterChartUnit}";
            return;
        }

        var bars = DemoWaterBars(now).Select(v => double.IsNaN(v) ? v : v / 1000.0).ToArray();
        WaterIsBars = true;
        WaterIsDailyBars = false;
        WaterChartUnit = "吨";
        WaterValueUnit = "m³（吨）";
        WaterTrendSeries = bars;
        ShowWaterChart = true;

        var focusHour = -1;
        var total = 0.0;
        var lo = double.MaxValue;
        var hi = double.MinValue;
        for (var i = 0; i < bars.Length; i++)
        {
            var v = bars[i];
            if (double.IsNaN(v)) continue;
            focusHour = i;
            total += v;
            if (v < lo) lo = v;
            if (v > hi) hi = v;
        }
        WaterTrendFocus = focusHour;
        WaterTrendValue = total.ToString("0.###");
        WaterTrendNow = "本次 6.4 L · 8.4 L/min";
        WaterTrendDelta = "较昨日 +9%";
        HasWaterDelta = true;
        WaterTrendLow = lo == double.MaxValue ? "—" : $"最少 {lo:0.###} 吨";
        WaterTrendHigh = hi == double.MinValue ? "—" : $"最多 {hi:0.###} 吨";
    }

    /// <summary>用气演示：和用水高峰同步，晚上洗澡那一单气量最大；多天 / 本月按每天几 m³。</summary>
    private void ApplyGasPreview(DateTime now)
    {
        GasChartUnit = "m³";
        GasTrendPlaceholder = "";
        GasTrendDelta = "";
        HasGasDelta = false;

        var rangeDays = GasRangeDays;
        var isMonth = GasIsMonthRange;
        var length = isMonth ? now.Day : rangeDays;

        if (length > 0)
        {
            var daily = DemoDailyUsage(now, length, 2.1, 0.34);
            // 一天一根柱子：用量是台阶，柱高才好比；半年上百格仍走曲线，和真实卡一致
            GasIsBars = rangeDays != 180;
            GasIsDailyBars = true;
            GasTrendBaseline = double.NaN;
            GasTrendSeries = daily;
            ShowGasChart = true;
            GasTrendFocus = GasIsBars ? daily.Length - 1 : -1;

            var dailyTotal = daily.Sum();
            GasTrendValue = $"{dailyTotal:0.###}";
            GasTrendNow = $"日均 {dailyTotal / daily.Length:0.###} m³";
            GasTrendLow = $"最少 {daily.Min():0.###} m³";
            GasTrendHigh = $"最多 {daily.Max():0.###} m³";
            return;
        }

        var bars = DemoGasBars(now);
        GasIsBars = true;
        GasIsDailyBars = false;
        GasTrendBaseline = double.NaN;
        GasTrendSeries = bars;
        ShowGasChart = true;

        var focusHour = -1;
        var total = 0.0;
        var lo = double.MaxValue;
        var hi = double.MinValue;
        for (var i = 0; i < bars.Length; i++)
        {
            var v = bars[i];
            if (double.IsNaN(v)) continue;
            focusHour = i;
            total += v;
            if (v < lo) lo = v;
            if (v > hi) hi = v;
        }
        GasTrendFocus = focusHour;
        GasTrendValue = $"{total:0.###}";
        GasTrendNow = "本次 0.42 m³";
        GasTrendDelta = "较昨日 +7%";
        HasGasDelta = true;
        GasTrendLow = lo == double.MaxValue ? "—" : $"最少 {lo:0.###} m³";
        GasTrendHigh = hi == double.MinValue ? "—" : $"最多 {hi:0.###} m³";
    }

    /// <summary>水质演示：出水 TDS 在 12 上下小幅波动，右侧小字带进水与滤芯。</summary>
    private void ApplyQualityPreview(DateTime now)
    {
        var count = (int)(TrendWindow.TotalMinutes / TrendStepMinutes) + 1;
        var tdsSeries = DemoCurve(now, count, 12.4, 1.6, 13, 0.22);
        WaterQualitySeries = tdsSeries;
        ShowWaterQualityChart = true;
        WaterQualityPlaceholder = "";
        WaterQualityValue = $"{tdsSeries[^1]:0}";
        WaterQualityNote = WaterQualityNoteOf(tdsSeries[^1]);
        WaterQualityFoot = "进水 118 ppm · 滤芯 78%";
        WaterQualityLow = MinText(tdsSeries, "");
        WaterQualityHigh = MaxText(tdsSeries, "");
    }

    /// <summary>
    /// 体重演示：真人不会每天上秤，按范围只给 9~14 次称重，点与点之间留出间隔；
    /// 体重整体缓慢下降，但每次称重允许上下浮动，不是一条笔直的下坡线。
    /// </summary>
    private void ApplyScalePreview()
    {
        CanPickScaleMember = false;
        // 示例数据没有身体成分：把真实记录留下的「成分 N 项」小标、圈点和详情一起收掉
        HasScaleComposition = false;
        ScaleCompositionChip = "";
        HasScaleData = false;
        ScaleMarkedIndices = Array.Empty<int>();
        IsScaleDetailOpen = false;
        ScaleDetailRecords = Array.Empty<ScaleDetailRecordItem>();
        _scaleDetailAll = new List<ScaleDetailRecordItem>();
        HasScaleCompositionRecords = false;
        var rangeDays = Math.Max(30, ScaleRangeDays);
        var count = rangeDays switch
        {
            <= 30 => 9,
            <= 90 => 11,
            <= 180 => 12,
            _ => 14
        };

        var today = DateTime.Today;
        var step = (rangeDays - 1.0) / (count - 1);
        var startWeight = 68.9;
        var drop = rangeDays <= 30 ? 0.9 : rangeDays <= 90 ? 1.3 : rangeDays <= 180 ? 1.7 : 2.3;

        var weights = new double[count];
        var dates = new List<DateTime>(count);
        for (var i = 0; i < count; i++)
        {
            dates.Add(today.AddDays(-(int)Math.Round((count - 1 - i) * step)));
            var wobble = Math.Sin(i * 1.35) * 0.38
                + Math.Sin(i * 0.55 + 1.7) * 0.24
                + Math.Sin(i * 2.6) * 0.08;
            weights[i] = startWeight - i * (drop / (count - 1)) + wobble;
        }

        ScaleTrendSeries = weights;
        ScaleTrendLows = Array.Empty<double>();
        ScaleTrendHighs = Array.Empty<double>();
        ScaleTrendLabels = dates
            .Select(d => d.Year == today.Year ? d.ToString("M/d") : d.ToString("yyyy/M/d"))
            .ToList();
        ShowScaleChart = true;
        ScaleTrendPlaceholder = "";
        ScaleTrendValue = $"{weights[^1]:0.0}";
        ScaleTrendNote = "今天 07:20 称重";
        ScaleTrendMeta = "体脂 19.4% · BMI 23.6";
        ScaleTrendRange = $"{ScaleWindowText(rangeDays)} {weights.Min():0.0}–{weights.Max():0.0}kg";
        var dw = weights[^1] - weights[^2];
        ScaleTrendDelta = $"较上次 {dw:+0.0;-0.0;0.0}kg";
        HasScaleDelta = Math.Abs(dw) >= 0.05;
    }

    /// <summary>每天几度的示例值：冬天略高、夏天偏低，日与日之间有起伏；今天还没过完，给个偏低的数。</summary>
    private static double[] DemoPowerDays(DateTime now, int days)
    {
        var pts = new double[days];
        var start = now.Date.AddDays(-(days - 1));
        for (var i = 0; i < days; i++)
        {
            var date = start.AddDays(i);
            var seasonal = Math.Cos((date.DayOfYear - 200) / 365.0 * Math.PI * 2) * 1.3;
            var wobble = Math.Sin(i * 1.7) * 0.32 + Math.Sin(i * 0.42 + 0.8) * 0.24;
            pts[i] = 6.4 + seasonal + wobble;
            if (date == now.Date) pts[i] *= 0.72;
        }
        return pts;
    }

    /// <summary>每天用量的示例值（水按升、气按 m³ 量级）：周末略高，日与日之间有起伏，今天还没过完。</summary>
    private static double[] DemoDailyUsage(DateTime now, int days, double mean, double amp)
    {
        var pts = new double[days];
        var start = now.Date.AddDays(-(days - 1));
        for (var i = 0; i < days; i++)
        {
            var date = start.AddDays(i);
            var weekend = date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? 1.06 : 1.0;
            var value = mean + Math.Sin(i * 0.9) * amp * 0.55 + Math.Sin(i * 0.23 + 1.4) * amp * 0.35;
            pts[i] = Math.Max(0, value * weekend);
        }
        if (days > 1) pts[^1] *= 0.85; // 今天还没过完
        return pts;
    }

    /// <summary>
    /// 一天的温湿度演示曲线：慢的昼夜起伏 + 三层不同周期的抖动，读起来像真实探头而不是一根光滑正弦。
    /// </summary>
    private static double[] DemoCurve(DateTime now, int count, double mean, double amp, double peakHour, double jitter)
    {
        var pts = new double[count];
        var start = now.AddMinutes(-(count - 1) * TrendStepMinutes);
        for (var i = 0; i < count; i++)
        {
            var hour = start.AddMinutes(i * TrendStepMinutes).TimeOfDay.TotalHours;
            var phase = (hour - peakHour) / 24.0 * Math.PI * 2;
            var wobble = Math.Sin(i * 0.22) * jitter
                + Math.Sin(i * 0.55 + 1.1) * jitter * 0.45
                + Math.Sin(i * 2.4 + 0.6) * jitter * 0.22;
            pts[i] = mean + amp * Math.Cos(phase) + wobble;
        }
        return pts;
    }

    private static double[] DemoPowerBars(DateTime now)
    {
        // 每小时平均功率（W）：夜间待机、早晚两个高峰，午后有小峰值
        int[] profile =
        [
            45, 42, 40, 39, 41, 58, 175, 330, 255, 120, 96, 112,
            205, 148, 104, 92, 98, 142, 368, 515, 468, 318, 158, 72
        ];
        var bars = new double[24];
        for (var i = 0; i < 24; i++)
            bars[i] = i <= now.Hour ? profile[i] : double.NaN;
        return bars;
    }

    private static double[] DemoWaterBars(DateTime now)
    {
        // 每小时用水（L）：早起洗漱、晚上洗澡两段高峰，夜里为零
        double[] profile =
        [
            1, 0, 0, 0, 0, 1, 16, 38, 9, 3, 1, 2,
            5, 2, 1, 1, 2, 6, 22, 48, 28, 9, 3, 1
        ];
        var bars = new double[24];
        for (var i = 0; i < 24; i++)
            bars[i] = i <= now.Hour ? profile[i] : double.NaN;
        return bars;
    }

    private static double[] DemoGasBars(DateTime now)
    {
        // 每小时用气（m³）：早上洗漱、晚上洗澡两段高峰，夜里只有点火待机
        double[] profile =
        [
            0.001, 0, 0, 0, 0, 0.001, 0.03, 0.12, 0.04, 0.01, 0.002, 0.003,
            0.02, 0.01, 0.004, 0.003, 0.005, 0.02, 0.08, 0.35, 0.18, 0.05, 0.012, 0.002
        ];
        var bars = new double[24];
        for (var i = 0; i < 24; i++)
            bars[i] = i <= now.Hour ? profile[i] : double.NaN;
        return bars;
    }

    private void RefreshPower(DateTime now)
    {
        var pick = SourcePick.Parse(SelectedPowerSource);
        var metered = TrendDevices
            .Where(d => EnergyStatsService.CanShowEnergy(d) || _cloudEnergy.ContainsKey(d.TargetDid)
                || ExplicitInPick(pick, d))
            .ToList();
        HasMetering = metered.Count > 0;

        // 勾了哪几台就只看哪几台（可能在别的家庭）；一台没勾就是本家庭在线计量设备的叠加，
        // 「全部设备」始终是全屋口径，不把别的家庭的插座混进来
        var sources = metered.Where(d => InPick(pick, d)).ToList();
        var single = sources.Count == 1 ? sources[0] : null;

        // 逐台设备算每小时的平均功率再叠加：云端有「电量统计」就用云端（更准，空调这类只有它），
        // 没有就用本地采样；换房间 / 换设备后照旧按各自的历史重算，不删任何一段
        var rangeDays = PowerRangeDays;
        if (rangeDays > 0)
        {
            RefreshPowerDays(now, rangeDays, sources, single, pick);
            return;
        }

        PowerChartUnit = "W";
        PowerIsDailyBars = false;
        PowerIsBars = true;

        var bars = new double[24];
        Array.Fill(bars, double.NaN);
        var todayKwh = 0.0;
        var hasTodayKwh = false;
        var anyCloud = false;

        foreach (var d in sources)
        {
            if (_cloudEnergy.TryGetValue(d.TargetDid, out var cloud) && cloud.HasData) anyCloud = true;

            foreach (var (hour, watts) in DeviceHourly(d, now))
                bars[hour] = double.IsNaN(bars[hour]) ? watts : bars[hour] + watts;

            if (TodayKwhOf(d, now) is { } kwh)
            {
                todayKwh += kwh;
                hasTodayKwh = true;
            }
        }

        var filled = 0;
        foreach (var v in bars)
            if (!double.IsNaN(v)) filled++;

        // 有一格采到就成形：切到单台设备时它自己的历史本来就短，再等「攒够几小时」就整块空了
        ShowPowerChart = HasMetering && filled >= 1;
        PowerTrendPlaceholder = !HasMetering
            ? "未发现能回读用电的设备（插座报功率、空调报累计电量的才会有）"
            : ShowPowerChart
                ? ""
                : pick.Empty
                    ? "没勾设备 · 展开下拉勾一台"
                    : pick.AllHome
                        ? "今天刚开始记 · 采到读数就出柱状图"
                        : pick.IsSingle
                            ? "这台设备今天还没采到用电读数"
                            : "所选设备今天还没采到用电读数";

        PowerTrendSeries = ShowPowerChart ? bars : Array.Empty<double>();

        if (!HasMetering)
            PowerTrendNow = "";
        else if (single is { } device)
            PowerTrendNow = !device.IsOnline
                ? "设备离线"
                : device.PowerWatts is { } watts
                    ? $"当前 {FormatWatts(watts * EnergyRatioOf(device))}"
                    : CloudTodayOf(device.TargetDid) is { } today
                        ? $"今日 {today:0.##} 度"
                        : device.EnergyKwh is { } kwhNow
                            ? $"累计 {kwhNow:0.##} 度"
                            : "";
        else if (pick.Empty)
            PowerTrendNow = "";
        else
        {
            var liveWatts = sources.Where(d => d.IsOnline && d.PowerWatts.HasValue)
                .Sum(d => d.PowerWatts!.Value * EnergyRatioOf(d));
            PowerTrendNow = sources.Any(d => d.IsOnline) ? $"当前 {FormatWatts(liveWatts)}" : "设备离线";
        }

        // 高亮当前小时；这一小时还没采到数就往前找最近一个有数的小时
        var focus = -1;
        if (ShowPowerChart)
        {
            for (var i = Math.Min(now.Hour, bars.Length - 1); i >= 0; i--)
            {
                if (!double.IsNaN(bars[i])) { focus = i; break; }
            }
        }
        PowerTrendFocus = focus;

        var (_, localCoverage) = LocalEnergy(now.Date, now, pick, sources);
        var (yesterdayKwh, yesterdayCoverage) = LocalEnergy(now.Date.AddDays(-1), now.Date, pick, sources);

        var hasToday = hasTodayKwh && (anyCloud || localCoverage >= 0.5);
        PowerTrendValue = hasToday ? $"{todayKwh:0.##}" : "—";

        var canCompare = hasToday && yesterdayCoverage >= 0.5 && yesterdayKwh >= 0.05;
        if (canCompare)
        {
            var percent = (todayKwh - yesterdayKwh) / yesterdayKwh * 100;
            PowerTrendDelta = $"较昨日 {percent:+0;-0;0}%";
            HasPowerDelta = true;
        }
        else
        {
            PowerTrendDelta = "";
            HasPowerDelta = false;
        }

        if (!ShowPowerChart)
        {
            PowerTrendLow = "—";
            PowerTrendHigh = "—";
            return;
        }

        var low = double.MaxValue;
        var high = double.MinValue;
        foreach (var v in bars)
        {
            if (double.IsNaN(v)) continue;
            if (v < low) low = v;
            if (v > high) high = v;
        }
        PowerTrendLow = low == double.MaxValue ? "—" : $"待机 {FormatWatts(low)}";
        PowerTrendHigh = high == double.MinValue ? "—" : $"峰值 {FormatWatts(high)}";
    }

    /// <summary>用电卡当前看几天：0 = 今日逐小时，7 / 30 = 近 N 天逐日。</summary>
    private int PowerRangeDays => int.TryParse(SelectedPowerRange, out var n) && n > 0 ? n : 0;

    // ===== 用水卡 =====

    /// <summary>用水卡当前范围：今日逐小时，或近 7 / 30 天逐日、本月逐日。</summary>
    private int WaterRangeDays => ParseRangeDays(SelectedWaterRange);
    private bool WaterIsMonthRange => SelectedWaterRange == "month";

    private static int ParseRangeDays(string raw) =>
        int.TryParse(raw, out var n) && n is 30 or 180 ? n : n == 7 ? 7 : 0;

    // ===== 范围的智能取窗 =====

    /// <summary>「这几天有数据」的最低标准：不足 3 天就当这段是空的，该后推 / 放大范围。</summary>
    private const int DayWindowMinPoints = 3;

    /// <summary>
    /// 数据没铺满窗口时，空出超过一周的那一头才收口到第一 / 最后一天；
    /// 只差几天就保持原窗口，免得为了两天空缺改掉「近半年」的口径。
    /// </summary>
    private const int TrimGapDays = 7;

    /// <summary>放大范围时按这串档位往上走，和下拉里的选项对齐。</summary>
    private static readonly int[] UsageSpanLadder = { 7, 30, 180 };

    /// <summary>
    /// 把「用户选的天数」落到真有数据的日期上：先以今天为终点，够 3 天就原样用；
    /// 不够就把窗口整体后推到最后一笔记录（跨度不变）；再不够就沿档位放大跨度。
    /// 返回实际窗口，卡片标题、累计值和「日均」都按这个口径算。
    /// </summary>
    private static (DateTime End, int Span) FitDayWindow(int preferred, DateTime today, DateTime? lastDataDay,
        Func<DateTime, int, int> count, IReadOnlyList<int> ladder)
    {
        var end = today;
        var span = preferred;
        if (lastDataDay is null) return (end, span);

        if (count(end, span) < DayWindowMinPoints && lastDataDay.Value.Date < today)
            end = lastDataDay.Value.Date;

        if (count(end, span) >= DayWindowMinPoints) return (end, span);

        // 放大只在「真的能多出点东西」时生效：新装的设备只有一天数据，
        // 别把 7 天硬撑成一年，那样图上还是一根柱子，只是横轴拉得更空
        foreach (var bigger in ladder)
        {
            if (bigger <= preferred) continue;
            if (count(end, bigger) >= DayWindowMinPoints) return (end, bigger);
        }
        return (end, span);
    }

    /// <summary>
    /// 数据没铺满窗口时把空边收口到第一 / 最后一天：两头空得都不足一周就保持原窗口。
    /// 只裁两头，中间的空档照旧留着——那是真的没记录，不该被抹平。
    /// </summary>
    private static (DateTime Start, int Length) TrimToData(DateTime start, int length, Func<int, bool> hasData)
    {
        var first = -1;
        var last = -1;
        for (var i = 0; i < length; i++)
        {
            if (!hasData(i)) continue;
            if (first < 0) first = i;
            last = i;
        }
        if (first < 0) return (start, length);

        if (first < TrimGapDays && length - 1 - last < TrimGapDays) return (start, length);
        return (start.AddDays(first), last - first + 1);
    }

    /// <summary>水 / 气真正用过的日子：云端日统计和逐单记录里任一有大干零的那天。</summary>
    private static HashSet<DateTime> UsageDataDays(IReadOnlyList<MijiaDevice> devices,
        IReadOnlyDictionary<string, StatSeries> stats, IReadOnlyList<UsageRecord> records, bool water)
    {
        var days = new HashSet<DateTime>();
        foreach (var d in devices)
        {
            if (!stats.TryGetValue(d.TargetDid, out var stat) || !stat.Ok) continue;
            foreach (var (time, value) in stat.Items)
                if (value > 0) days.Add(time.Date);
        }
        foreach (var r in records)
            if ((water ? r.WaterL : r.GasL) > 0) days.Add(r.Time.Date);
        return days;
    }

    private static int CountUsageDays(IReadOnlyCollection<DateTime> dataDays, DateTime end, int span)
    {
        var start = end.Date.AddDays(-(span - 1));
        var count = 0;
        foreach (var day in dataDays)
            if (day >= start && day <= end.Date) count++;
        return count;
    }

    /// <summary>
    /// 「本月」没记录时往前翻：从本月开始一个月一个月往回找，哪个月有 3 天以上用过水 / 气就用哪个月。
    /// 本月的长度按已过天数算，往月的长度按整月算；返回的起点也决定标题上的月份。
    /// </summary>
    private static (DateTime Start, int Length) FitUsageMonth(IReadOnlyCollection<DateTime> dataDays, DateTime now)
    {
        for (var back = 0; back < 12; back++)
        {
            var start = new DateTime(now.Year, now.Month, 1).AddMonths(-back);
            var length = back == 0 ? now.Day : DateTime.DaysInMonth(start.Year, start.Month);
            if (CountUsageDays(dataDays, start.AddDays(length - 1), length) >= DayWindowMinPoints)
                return (start, length);
        }
        return (new DateTime(now.Year, now.Month, 1), now.Day);
    }

    // ===== 首次打开时的默认跨度 =====

    /// <summary>正在按数据挑默认跨度：这时改 SelectedXxxRange 只换本次启动的显示口径，不写盘。</summary>
    private bool _seedingRange;

    /// <summary>这张卡这次启动已经按数据挑过没有；挑出「今日」不算，等真有历史再来。</summary>
    private bool _powerRangeSeeded, _waterRangeSeeded, _gasRangeSeeded;

    /// <summary>
    /// 第一次打开数据卡（用户还没自己点过时间范围）时，别让它停在空空的「今日」：
    /// 按家里已经攒下的历史挑一个默认跨度——30 天里够十来天有数就直接铺 30 天，
    /// 只有最近几天有数就先看 7 天，哪天都没记录才留在今日逐小时、等有了再挑。
    /// 挑到 30 天就记进设置（以后一直按 30 天看）；只挑到 7 天的先当本次启动的默认，
    /// 没选过的下次启动还会按那时的数据重新挑，攒够一个月后自动升到 30 天。
    /// 用户一旦自己点过下拉，就永远以他的选择为准。
    /// </summary>
    private void SeedFirstRunRanges(DateTime now)
    {
        var today = now.Date;

        if (!_powerRangeSeeded)
        {
            if (AppSettingsStore.HasTrendRange("powerRange"))
            {
                _powerRangeSeeded = true;
            }
            else
            {
                // 和 RefreshPower 同一套「谁能报电」的口径：插座报功率、空调报云端累计电量
                var metered = TrendDevices
                    .Where(d => EnergyStatsService.CanShowEnergy(d)
                        || _cloudEnergy.ContainsKey(d.TargetDid))
                    .ToList();
                if (metered.Count > 0)
                {
                    var span = PickFirstRunSpan(s => CountPowerDays(metered, now, today, s));
                    if (span > 0)
                    {
                        _powerRangeSeeded = true;
                        ApplySeededRange(span.ToString(), SelectedPowerRange, v => SelectedPowerRange = v);
                        if (span == 30) AppSettingsStore.SetPowerRange(30);
                    }
                }
            }
        }

        if (!_waterRangeSeeded)
        {
            if (AppSettingsStore.HasTrendRange("waterRange"))
            {
                _waterRangeSeeded = true;
            }
            else
            {
                // 热水器按逐单记录挑，净水器按云端制水统计挑：两类都能给出多天历史
                var waterDevices = UsageHeaters();
                waterDevices.AddRange(TrendDevices.Where(d => PurifierStatsProp(d) is not null));
                var waterPick = SourcePick.Parse(SelectedWaterSource);
                var picked = waterDevices.Where(d => InPick(waterPick, d)).ToList();
                if (picked.Count > 0)
                {
                    var days = UsageDataDays(picked, _waterDayStats,
                        picked.SelectMany(d => UsageRecordStore.Cached(d.TargetDid)).ToList(), water: true);
                    var span = PickFirstRunSpan(s => CountUsageDays(days, today, s));
                    if (span > 0)
                    {
                        _waterRangeSeeded = true;
                        ApplySeededRange(span.ToString(), SelectedWaterRange, v => SelectedWaterRange = v);
                        if (span == 30) AppSettingsStore.SetWaterRange("30");
                    }
                }
            }
        }

        if (!_gasRangeSeeded)
        {
            if (AppSettingsStore.HasTrendRange("gasRange"))
            {
                _gasRangeSeeded = true;
            }
            else
            {
                var meters = TrendDevices.Where(d => d.HasGasUsage).ToList();
                var gasPick = SourcePick.Parse(SelectedGasSource);
                var picked = meters.Where(d => InPick(gasPick, d)).ToList();
                if (picked.Count > 0)
                {
                    var days = UsageDataDays(picked, _gasDayStats,
                        picked.SelectMany(d => UsageRecordStore.Cached(d.TargetDid)).ToList(), water: false);
                    var span = PickFirstRunSpan(s => CountUsageDays(days, today, s));
                    if (span > 0)
                    {
                        _gasRangeSeeded = true;
                        ApplySeededRange(span.ToString(), SelectedGasRange, v => SelectedGasRange = v);
                        if (span == 30) AppSettingsStore.SetGasRange("30");
                    }
                }
            }
        }
    }

    /// <summary>
    /// 默认跨度：30 天里攒够 12 天有数就用 30 天；只有最近几天有数就退到 7 天；
    /// 最近没怎么用、但 30 天里还有几笔的仍走 30 天（窗口会整体后推到最后一笔）。
    /// 一个都没有就返回 0：留在今日逐小时，等有了记录再挑。
    /// </summary>
    private static int PickFirstRunSpan(Func<int, int> countDays)
    {
        if (countDays(30) >= 12) return 30;
        if (countDays(7) >= 4) return 7;
        if (countDays(30) >= 4) return 30;
        return 0;
    }

    /// <summary>写自动挑的跨度；走一遍正常的属性赋值，卡片和桌面数据卡才会跟着换口径。
    /// 赋值期间打上 <see cref="_seedingRange"/>，下拉的变更处理不会把它当用户选择写盘。</summary>
    private void ApplySeededRange(string value, string current, Action<string> set)
    {
        if (current == value) return;
        _seedingRange = true;
        try
        {
            set(value);
        }
        finally
        {
            _seedingRange = false;
        }
    }

    partial void OnSelectedWaterRangeChanged(string value)
    {
        // 自动挑的默认不写盘：没选过的下次启动还会按那时的数据重新挑
        if (!_seedingRange) AppSettingsStore.SetWaterRange(SelectedWaterRange);
        if (_seedingRange || _resettingSources) return;
        // 换到 30 天 / 本月时缓存可能还没覆盖那么早，别等十分钟的刷新窗口
        _usageFetchAt = DateTime.MinValue;
        RefreshTrendCards();
    }

    /// <summary>
    /// 用水卡：今天按小时看用了多少，或近 7 天每天用了多少（热水器按吨、净水器按升）。
    /// 水表是累计计数器，取相邻采样的正向差值；没有水表的设备不进这张卡。
    /// </summary>
    private void RefreshWater(DateTime now)
    {
        var pick = SourcePick.Parse(SelectedWaterSource);
        var devices = TrendDevices.Where(d => d.HasWaterUsage || ExplicitInPick(pick, d)).ToList();
        HasWaterMeter = devices.Count > 0;

        // 勾了哪几台就只叠哪几台；一台没勾就是本家庭全部，不跨家庭叠加
        var sources = devices.Where(d => InPick(pick, d)).ToList();
        var single = sources.Count == 1 ? sources[0] : null;

        var noun = single is not null
            ? (single.CategoryName == "water-purifier" ? "制水" : "用水")
            : sources.Count > 0 && sources.All(d => d.CategoryName == "water-purifier")
                ? "制水"
                : "用水";
        var rangeDays = WaterRangeDays;
        var isMonth = WaterIsMonthRange;
        var heaters = devices.Where(d => d.CategoryName == "water-heater").ToList();
        var pickedHeaters = heaters.Where(d => InPick(pick, d)).ToList();

        // 燃气热水器能拿到米家云端的逐单记录：整张卡就用这份数据，和温度/湿度卡一样只有一张图。
        // 只报「本次用水」的电热水器没有这类记录，仍走下面的本地采样，不给它摆一张空卡。
        var recordHeaters = pickedHeaters
            .Where(d => CanReadUsageRecords(d) || UsageRecordStore.Cached(d.TargetDid).Count > 0)
            .ToList();
        if (recordHeaters.Count > 0)
        {
            RefreshWaterFromRecords(now, sources, recordHeaters, rangeDays, isMonth, noun, pick);
            return;
        }

        // 净水器没有逐单事件，但云端有制水量的日 / 小时统计：拉到了就用它画（重启后也有记录），
        // 一条都没拉到才退回本地 5 分钟采样的差值
        var purifierStats = sources
            .Where(d => d.CategoryName == "water-purifier"
                        && _waterDayStats.TryGetValue(d.TargetDid, out var stat)
                        && stat.Ok && stat.Items.Count > 0)
            .ToList();
        if (purifierStats.Count > 0 && purifierStats.Count == sources.Count)
        {
            RefreshWaterFromPurifierStats(now, sources, rangeDays, isMonth, noun, pick);
            return;
        }

        // 只有净水器（累计制水）时仍按本地采样，历史只留 7 天
        if (rangeDays > 7 || isMonth) rangeDays = 0;
        // 热水器的用水按吨（m³）显示，净水器的制水量仍用升——米家两页也是这么标的
        var useM3 = noun != "制水";
        WaterTitle = noun;
        WaterChartUnit = useM3 ? "吨" : "L";
        WaterValueUnit = useM3 ? "m³（吨）" : "L（升）";
        WaterIsBars = true;
        WaterIsDailyBars = rangeDays > 0;

        if (rangeDays > 0)
        {
            RefreshWaterDays(now, pick, sources, noun, useM3);
            return;
        }

        // 历史库里的水表是升，按吨显示时整条曲线先折一次
        var scale = useM3 ? 0.001 : 1.0;
        var floor = useM3 ? 0.0005 : 0.01;
        var valueFormat = useM3 ? "0.###" : "0.#";
        var bars = HourlyWaterFor(now, pick, sources);
        for (var i = 0; i < bars.Length; i++)
            if (!double.IsNaN(bars[i])) bars[i] *= scale;
        var hasUse = false;
        foreach (var v in bars)
            if (!double.IsNaN(v) && v > floor) { hasUse = true; break; }

        ShowWaterChart = HasWaterMeter && hasUse;
        WaterTrendPlaceholder = !HasWaterMeter
            ? "未发现能回读用水量的设备（燃气热水器、净水器才会报）"
            : ShowWaterChart
                ? ""
                : pick.AllHome
                    ? $"今天还没有{noun}记录"
                    : pick.IsSingle
                        ? $"这台设备今天还没有{noun}记录"
                        : $"所选设备今天还没有{noun}记录";
        WaterTrendSeries = ShowWaterChart ? bars : Array.Empty<double>();

        var usage = WaterUsageFor(now.Date, now, pick, sources);
        var fullDay = usage.Coverage >= 0.75;
        var usedSoFar = usage.Liters * scale;
        WaterTrendValue = usage.Coverage > 0 ? usedSoFar.ToString(valueFormat) : "—";

        // 大数字只装「从开始记录到现在」的已用量，右侧小字把起点交代清楚；
        // 正在用水时优先报当前流量，避免把「这一单还没记完」误读成总用量
        if (!fullDay && usage.Coverage > 0)
        {
            var since = now - usage.Span;
            var flowText = WaterFlowText(sources);
            var live = flowText.Length > 0 ? flowText : WaterBriefNote(sources, pick.SingleDid);
            WaterTrendNow = $"自 {since:HH:mm} 起" +
                (live.Length > 0 ? $" · {live}" : $" · 已用 {usedSoFar.ToString(valueFormat)} {WaterChartUnit}");
        }
        else
        {
            WaterTrendNow = WaterLiveNote(sources, pick.SingleDid);
        }

        var yesterday = WaterUsageFor(now.Date.AddDays(-1), now.Date, pick, sources);
        var canCompare = fullDay && yesterday.Coverage >= 0.75 && yesterday.Liters >= (useM3 ? 0.5 : 1);
        if (canCompare)
        {
            var percent = (usage.Liters - yesterday.Liters) / yesterday.Liters * 100;
            WaterTrendDelta = $"较昨日 {percent:+0;-0;0}%";
            HasWaterDelta = true;
        }
        else
        {
            WaterTrendDelta = "";
            HasWaterDelta = false;
        }

        var focus = -1;
        if (ShowWaterChart)
        {
            for (var i = Math.Min(now.Hour, bars.Length - 1); i >= 0; i--)
                if (!double.IsNaN(bars[i])) { focus = i; break; }
        }
        WaterTrendFocus = focus;

        if (!ShowWaterChart)
        {
            WaterTrendLow = "—";
            WaterTrendHigh = "—";
            return;
        }

        var low = double.MaxValue;
        var high = double.MinValue;
        foreach (var v in bars)
        {
            if (double.IsNaN(v) || v <= floor) continue;
            if (v < low) low = v;
            if (v > high) high = v;
        }
        WaterTrendLow = low == double.MaxValue ? "—" : $"最少 {low.ToString(valueFormat)} {WaterChartUnit}";
        WaterTrendHigh = high == double.MinValue ? "—" : $"最多 {high.ToString(valueFormat)} {WaterChartUnit}";
    }

    /// <summary>
    /// 用水卡（有燃气热水器时）：优先用米家云端日统计（和「使用记录」页同一份），
    /// 还没拉到统计时退回逐单事件缓存。今日按小时（事件），7 / 30 天、本月、半年按天（统计）；
    /// 大数字一律按「吨（m³）」，规格里的单次用水是升，除 1000。
    /// 选中的跨度里没有记录时，窗口会整体后推到最后一笔用水，再不够就放大跨度——
    /// 热水器关了一个月，这张卡也不该只剩空坐标轴。
    /// </summary>
    private void RefreshWaterFromRecords(DateTime now, IReadOnlyList<MijiaDevice> sources,
        List<MijiaDevice> heaters, int rangeDays, bool isMonth, string noun, SourcePick pick)
    {
        var records = heaters.SelectMany(d => UsageRecordStore.Cached(d.TargetDid)).ToList();
        var dataDays = UsageDataDays(heaters, _waterDayStats, records, water: true);

        DateTime start;
        var length = 0;
        if (isMonth)
        {
            (start, length) = FitUsageMonth(dataDays, now);
        }
        else if (rangeDays > 0)
        {
            var (end, span) = FitDayWindow(rangeDays, now.Date,
                dataDays.Count > 0 ? dataDays.Max() : (DateTime?)null,
                (windowEnd, windowSpan) => CountUsageDays(dataDays, windowEnd, windowSpan),
                UsageSpanLadder);
            start = end.AddDays(-(span - 1));
            length = span;
            rangeDays = span;
        }
        else
        {
            start = now.Date;
        }

        // 半年里只有最近几天用过水时，横轴收口到首尾有记录的那天，
        // 否则柱子全挤在右端，左边一大截空着
        if (rangeDays > 0 && length > 0)
        {
            var trimmed = TrimToData(start, length, i => dataDays.Contains(start.AddDays(i)));
            if (trimmed.Length != length)
            {
                start = trimmed.Start;
                length = trimmed.Length;
            }
        }

        var stats = rangeDays > 0 || isMonth
            ? StatsDailySeries(heaters, _waterDayStats, start, length, water: true)
            : null;
        var seriesLiters = stats ?? UsageSeries(heaters, now, start, length, water: true);
        // 用水一律按「吨（m³）」口径：规格里的单次用水是升，除以 1000；米家用水页也是这个数
        var series = seriesLiters.Select(v => v / 1000.0).ToArray();
        var total = series.Sum();
        const double floor = 0.0005;   // 0.5 升，再小就当没有记录
        var hasUse = total > floor;
        var format = isMonth ? "0.##" : "0.###";

        WaterTitle = noun;
        // 一天一根柱子：和用气卡同一套口径，画出来的格数在 30 以内就用柱，
        // 上百格（半年）塞不下柱子才退回曲线
        WaterIsBars = isMonth || length <= 30;
        WaterIsDailyBars = isMonth || rangeDays > 0;
        WaterChartUnit = "吨";
        WaterValueUnit = "m³（吨）";
        ShowWaterChart = hasUse;
        WaterTrendSeries = hasUse ? series : Array.Empty<double>();
        WaterTrendPlaceholder = hasUse
            ? ""
            : isMonth || rangeDays > 0
                ? pick.AllHome
                    ? $"这段时间还没有{noun}记录"
                    : pick.IsSingle
                        ? $"这台设备这段时间还没有{noun}记录"
                        : $"所选设备这段时间还没有{noun}记录"
                : pick.AllHome
                    ? $"今天还没有{noun}记录"
                    : pick.IsSingle
                        ? $"这台设备今天还没有{noun}记录"
                        : $"所选设备今天还没有{noun}记录";
        WaterTrendValue = hasUse ? total.ToString(format) : "—";
        WaterTrendNow = WaterLiveNote(sources, pick.SingleDid);

        var yesterday = rangeDays == 0 && !isMonth && hasUse
            ? RecordDayTotal(heaters, now.Date.AddDays(-1), water: true) / 1000.0
            : 0;
        if (yesterday > 0.0005)
        {
            var percent = (total - yesterday) / yesterday * 100;
            WaterTrendDelta = $"较昨日 {percent:+0;-0;0}%";
            HasWaterDelta = true;
        }
        else
        {
            WaterTrendDelta = "";
            HasWaterDelta = false;
        }

        // 柱状模式高亮最后一格（今天 / 这个小时）；曲线模式不标
        WaterTrendFocus = hasUse && WaterIsBars ? series.Length - 1 : -1;
        var range = BucketRangeText(series, "吨", format, floor);
        WaterTrendLow = hasUse ? range.Low : "—";
        WaterTrendHigh = hasUse ? range.High : "—";
    }

    /// <summary>
    /// 制水卡（净水器）：数据取米家云端的制水量统计，和 App 的用水记录同一份，
    /// 不要求本机一直开着——重启后照样能看到今天逐小时和近半年的每天制水量。
    /// 今日按小时（云端小时统计，缺了退本地采样），7 / 30 天、本月、半年按天；单位一律升。
    /// </summary>
    private void RefreshWaterFromPurifierStats(DateTime now, IReadOnlyList<MijiaDevice> sources,
        int rangeDays, bool isMonth, string noun, SourcePick pick)
    {
        var dataDays = UsageDataDays(sources, _waterDayStats, Array.Empty<UsageRecord>(), water: true);

        DateTime start;
        var length = 0;
        if (isMonth)
        {
            (start, length) = FitUsageMonth(dataDays, now);
        }
        else if (rangeDays > 0)
        {
            var (end, span) = FitDayWindow(rangeDays, now.Date,
                dataDays.Count > 0 ? dataDays.Max() : (DateTime?)null,
                (windowEnd, windowSpan) => CountUsageDays(dataDays, windowEnd, windowSpan),
                UsageSpanLadder);
            start = end.AddDays(-(span - 1));
            length = span;
            rangeDays = span;

            // 半年里只有最近几天制过水时，横轴收口到首尾有记录的那天
            var trimmed = TrimToData(start, length, i => dataDays.Contains(start.AddDays(i)));
            if (trimmed.Length != length)
            {
                start = trimmed.Start;
                length = trimmed.Length;
            }
        }
        else
        {
            start = now.Date;
        }

        double[] series;
        double total;
        double yesterday;
        const double floor = 0.1;   // 0.1 升以下当没有记录

        if (rangeDays > 0 || isMonth)
        {
            series = StatsDailySeries(sources, _waterDayStats, start, length, water: true) ?? new double[length];
            total = series.Sum();
        }
        else
        {
            series = HourlyWaterSeries(now, sources);
            // 今天云端已经给了整天（含当前进度）就按它算，没有再用本地采样的差值
            total = DayStatOf(sources, now.Date) ?? WaterUsageFor(now.Date, now, pick, sources).Liters;
        }
        yesterday = rangeDays == 0 && !isMonth ? DayStatOf(sources, now.Date.AddDays(-1)) ?? 0 : 0;

        var hasUse = total > floor;
        var format = isMonth ? "0.##" : "0.#";

        WaterTitle = noun;
        WaterIsBars = isMonth || rangeDays <= 0 || length <= 30;
        WaterIsDailyBars = rangeDays > 0 || isMonth;
        WaterChartUnit = "L";
        WaterValueUnit = "L（升）";
        ShowWaterChart = hasUse;
        WaterTrendSeries = hasUse ? series : Array.Empty<double>();
        WaterTrendPlaceholder = hasUse
            ? ""
            : rangeDays == 0 && !isMonth
                ? pick.AllHome
                    ? $"今天还没有{noun}记录"
                    : pick.IsSingle
                        ? $"这台设备今天还没有{noun}记录"
                        : $"所选设备今天还没有{noun}记录"
                : pick.AllHome
                    ? $"这段时间还没有{noun}记录"
                    : pick.IsSingle
                        ? $"这台设备这段时间还没有{noun}记录"
                        : $"所选设备这段时间还没有{noun}记录";
        WaterTrendValue = hasUse ? total.ToString(format) : "—";
        WaterTrendNow = WaterLiveNote(sources, pick.SingleDid);

        if (yesterday >= 1)
        {
            var percent = (total - yesterday) / yesterday * 100;
            WaterTrendDelta = $"较昨日 {percent:+0;-0;0}%";
            HasWaterDelta = true;
        }
        else
        {
            WaterTrendDelta = "";
            HasWaterDelta = false;
        }

        WaterTrendFocus = hasUse && WaterIsBars ? LastFinite(series) : -1;
        var range = BucketRangeText(series, "L", format, floor);
        WaterTrendLow = hasUse ? range.Low : "—";
        WaterTrendHigh = hasUse ? range.High : "—";
    }

    /// <summary>几台设备云端日统计里某一天的合计（升），已按各自的用水倍率折算；这天没有统计返回 null。</summary>
    private double? DayStatOf(IReadOnlyList<MijiaDevice> devices, DateTime day)
    {
        double? sum = null;
        foreach (var d in devices)
        {
            if (!_waterDayStats.TryGetValue(d.TargetDid, out var stat) || !stat.Ok) continue;
            var ratio = EnergyScaleStore.RatioOf(ScaleKind.Water, d.TargetDid);
            foreach (var (time, value) in stat.Items)
            {
                if (time.Date != day.Date) continue;
                sum = (sum ?? 0) + value * ratio;
                break;
            }
        }
        return sum;
    }

    /// <summary>今天逐小时制水量（升）：优先进云端的按小时统计，这台没有小时统计再退本地采样。</summary>
    private double[] HourlyWaterSeries(DateTime now, IReadOnlyList<MijiaDevice> sources)
    {
        var hours = Math.Clamp(now.Hour + 1, 1, 24);
        var bars = new double[hours];
        Array.Fill(bars, double.NaN);

        foreach (var d in sources)
        {
            var ratio = EnergyScaleStore.RatioOf(ScaleKind.Water, d.TargetDid);
            var one = new double[hours];
            var seen = new bool[hours];

            if (_waterHourStats.TryGetValue(d.TargetDid, out var stat) && stat.Ok && stat.Items.Count > 0)
            {
                foreach (var (time, value) in stat.Items)
                {
                    if (time.Date != now.Date || time.Hour < 0 || time.Hour >= hours) continue;
                    seen[time.Hour] = true;
                    one[time.Hour] += value * ratio;
                }
                for (var h = 0; h < hours; h++)
                    if (!seen[h]) one[h] = double.NaN;
            }
            else
            {
                var local = _envHistory.HourlyWater(now, d.TargetDid);
                for (var h = 0; h < hours; h++)
                    one[h] = h < local.Length ? local[h] * ratio : double.NaN;
            }

            for (var h = 0; h < hours; h++)
            {
                if (double.IsNaN(one[h])) continue;
                bars[h] = double.IsNaN(bars[h]) ? one[h] : bars[h] + one[h];
            }
        }

        return bars;
    }

    /// <summary>最后一格有数的下标；整条都是空的返回 -1。</summary>
    private static int LastFinite(double[] series)
    {
        for (var i = series.Length - 1; i >= 0; i--)
            if (!double.IsNaN(series[i])) return i;
        return -1;
    }

    /// <summary>把几台设备的逐单记录按范围聚合成曲线：今日每小时一个点，多天每天一个点；每台按自己的倍率折算。</summary>
    private static double[] UsageSeries(IReadOnlyList<MijiaDevice> devices, DateTime now,
        DateTime start, int length, bool water)
    {
        if (length <= 0)
        {
            var hours = Math.Clamp(now.Hour + 1, 1, 24);
            var hourly = new double[hours];
            foreach (var d in devices)
            {
                var ratio = EnergyScaleStore.RatioOf(water ? ScaleKind.Water : ScaleKind.Gas, d.TargetDid);
                foreach (var r in UsageRecordStore.Cached(d.TargetDid))
                {
                    if (r.Time.Date != now.Date) continue;
                    var idx = r.Time.Hour;
                    if (idx < 0 || idx >= hours) continue;
                    hourly[idx] += (water ? r.WaterL : r.GasL / 1000.0) * ratio;
                }
            }
            return hourly;
        }

        var series = new double[length];
        var startDay = start.Date;
        foreach (var d in devices)
        {
            var ratio = EnergyScaleStore.RatioOf(water ? ScaleKind.Water : ScaleKind.Gas, d.TargetDid);
            foreach (var r in UsageRecordStore.Cached(d.TargetDid))
            {
                var idx = (r.Time.Date - startDay).Days;
                if (idx < 0 || idx >= length) continue;
                series[idx] += (water ? r.WaterL : r.GasL / 1000.0) * ratio;
            }
        }
        return series;
    }

    /// <summary>
    /// 米家云端日统计（stat_day_v3，prop.7.1 / prop.7.2）按范围聚成每天一格：
    /// 值本身就是当天总量（水是升、气也是升），不需要再按事件逐单累加。
    /// 返回 null 表示这几台设备还没拉到统计，交给事件记录兜底。
    /// </summary>
    private static double[]? StatsDailySeries(IReadOnlyList<MijiaDevice> heaters,
        IReadOnlyDictionary<string, StatSeries> stats, DateTime start, int length, bool water)
    {
        if (length <= 0) return null;
        var series = new double[length];
        var any = false;

        foreach (var d in heaters)
        {
            if (!stats.TryGetValue(d.TargetDid, out var stat) || !stat.Ok) continue;
            // 统计值跟属性同口径：老机型的气量按 0.001 m³ 计，标准模板直接是 m³；水一律是升
            var scale = water ? 1 : GasStatToM3(d);
            var ratio = EnergyScaleStore.RatioOf(water ? ScaleKind.Water : ScaleKind.Gas, d.TargetDid);
            foreach (var (time, value) in stat.Items)
            {
                var idx = (time.Date - start.Date).Days;
                if (idx < 0 || idx >= length) continue;
                series[idx] += value * scale * ratio;
                any = true;
            }
        }

        return any ? series : null;
    }

    /// <summary>云端日统计里一台设备的用气值折成 m³ 的倍率（气表口径以规格为准）。</summary>
    private static double GasStatToM3(MijiaDevice d) => d.Spec?.UsageGasToM3 ?? 0.001;

    /// <summary>
    /// 上一等长窗口的日均（柱后那条参照虚线）。窗口里记录的天数不到一半，就当没有可比数据。
    /// </summary>
    private static double PreviousWindowDailyAverage(IReadOnlyList<MijiaDevice> heaters,
        IReadOnlyDictionary<string, StatSeries> stats, DateTime start, int length, bool water)
    {
        if (length <= 0) return double.NaN;
        var from = start.AddDays(-length);
        var to = start.AddDays(-1);
        var sum = 0.0;
        var days = new HashSet<DateTime>();
        foreach (var d in heaters)
        {
            if (!stats.TryGetValue(d.TargetDid, out var stat) || !stat.Ok) continue;
            var scale = water ? 1 : GasStatToM3(d);
            var ratio = EnergyScaleStore.RatioOf(water ? ScaleKind.Water : ScaleKind.Gas, d.TargetDid);
            foreach (var (time, value) in stat.Items)
            {
                if (time.Date < from || time.Date > to) continue;
                sum += value * scale * ratio;
                days.Add(time.Date);
            }
        }
        return days.Count * 2 >= length ? sum / length : double.NaN;
    }

    private static double RecordDayTotal(IReadOnlyList<MijiaDevice> devices, DateTime day, bool water) =>
        devices.Sum(d => UsageRecordStore.Cached(d.TargetDid)
            .Where(r => r.Time.Date == day.Date)
            .Sum(r => (water ? r.WaterL : r.GasL / 1000.0) *
                      EnergyScaleStore.RatioOf(water ? ScaleKind.Water : ScaleKind.Gas, d.TargetDid)));

    /// <summary>曲线里单点最少 / 最多：跳过没用水（没点火）的那些天。</summary>
    private static (string Low, string High) BucketRangeText(double[] series, string unit, string format,
        double floor)
    {
        var low = double.MaxValue;
        var high = double.MinValue;
        foreach (var v in series)
        {
            if (v <= floor) continue;
            if (v < low) low = v;
            if (v > high) high = v;
        }
        if (low == double.MaxValue) return ("—", "—");
        return ($"最少 {low.ToString(format)} {unit}", $"最多 {high.ToString(format)} {unit}");
    }

    /// <summary>
    /// 今日逐小时用水（升）：逐台取再按小时相加，NaN（没采样）保持不参与；
    /// 每台乘自己的用水倍率，多台各调各的也能叠对。
    /// </summary>
    private double[] HourlyWaterFor(DateTime now, SourcePick pick, IReadOnlyList<MijiaDevice> sources)
    {
        var bars = new double[24];
        Array.Fill(bars, double.NaN);
        foreach (var d in sources)
        {
            var one = _envHistory.HourlyWater(now, d.TargetDid);
            var ratio = EnergyScaleStore.RatioOf(ScaleKind.Water, d.TargetDid);
            for (var i = 0; i < bars.Length && i < one.Length; i++)
            {
                if (double.IsNaN(one[i])) continue;
                var value = one[i] * ratio;
                bars[i] = double.IsNaN(bars[i]) ? value : bars[i] + value;
            }
        }
        return bars;
    }

    /// <summary>区间用水：逐台累加升数（各乘自己的倍率），覆盖率与跨度取最完整的那一台。</summary>
    private (double Liters, double Coverage, TimeSpan Span) WaterUsageFor(DateTime from, DateTime to,
        SourcePick pick, IReadOnlyList<MijiaDevice> sources)
    {
        double liters = 0, coverage = 0;
        var span = TimeSpan.Zero;
        foreach (var d in sources)
        {
            var one = _envHistory.Water(from, to, d.TargetDid);
            if (one.Coverage <= 0) continue;
            liters += one.Liters * EnergyScaleStore.RatioOf(ScaleKind.Water, d.TargetDid);
            coverage = Math.Max(coverage, one.Coverage);
            if (one.Span > span) span = one.Span;
        }
        return (liters, coverage, span);
    }

    /// <summary>近 7 天逐日用水：每根柱子是那一天一共用了多少（热水器按吨、净水器按升）。</summary>
    private void RefreshWaterDays(DateTime now, SourcePick pick, IReadOnlyList<MijiaDevice> sources,
        string noun, bool useM3)
    {
        const int days = 7;
        var scale = useM3 ? 0.001 : 1.0;
        var floor = useM3 ? 0.0005 : 0.01;
        var format = useM3 ? "0.###" : "0.#";
        var bars = new double[days];
        Array.Fill(bars, double.NaN);
        var hasData = false;
        var hasUse = false;

        for (var i = 0; i < days; i++)
        {
            var day = now.Date.AddDays(i - (days - 1));
            var end = day >= now.Date ? now : day.AddDays(1);
            var usage = WaterUsageFor(day, end, pick, sources);
            if (usage.Coverage <= 0) continue;
            bars[i] = usage.Liters * scale;
            hasData = true;
            if (bars[i] > floor) hasUse = true;
        }

        ShowWaterChart = HasWaterMeter && hasUse;
        WaterTrendPlaceholder = !HasWaterMeter
            ? "未发现能回读用水量的设备（燃气热水器、净水器才会报）"
            : hasUse
                ? ""
                : pick.AllHome
                    ? $"这段时间还没有{noun}记录"
                    : pick.IsSingle
                        ? $"这台设备这段时间还没有{noun}记录"
                        : $"所选设备这段时间还没有{noun}记录";
        WaterTrendSeries = ShowWaterChart ? bars : Array.Empty<double>();

        var focus = -1;
        for (var i = 0; i < bars.Length; i++)
            if (!double.IsNaN(bars[i])) focus = i;
        WaterTrendFocus = focus;

        var total = 0.0;
        var counted = 0;
        for (var i = 0; i < bars.Length; i++)
        {
            if (double.IsNaN(bars[i])) continue;
            total += bars[i];
            counted++;
        }

        WaterTrendValue = hasData ? total.ToString(format) : "—";
        WaterTrendNow = !hasUse
            ? ""
            : counted < days
                ? $"{counted} 天有记录 · 日均 {(total / counted).ToString(format)} {WaterChartUnit}"
                : $"日均 {(total / days).ToString(format)} {WaterChartUnit}";

        // 逐日范围和「较昨日」不是一个口径，切换期间先不挂这枚对比胶囊
        WaterTrendDelta = "";
        HasWaterDelta = false;

        var low = double.MaxValue;
        var high = double.MinValue;
        for (var i = 0; i < bars.Length; i++)
        {
            if (double.IsNaN(bars[i]) || bars[i] <= floor) continue;
            if (bars[i] < low) low = bars[i];
            if (bars[i] > high) high = bars[i];
        }
        WaterTrendLow = low == double.MaxValue ? "—" : $"最少 {low.ToString(format)} {WaterChartUnit}";
        WaterTrendHigh = high == double.MinValue ? "—" : $"最多 {high.ToString(format)} {WaterChartUnit}";
    }

    /// <summary>当前水流量汇总：几台设备同时放热水就把流量加起来，没有就空串。</summary>
    private static string WaterFlowText(IReadOnlyList<MijiaDevice> sources)
    {
        var flow = sources.Where(d => d.IsOnline && d.WaterFlowLpm.HasValue).Sum(d => d.WaterFlowLpm!.Value);
        return flow > 0.05 ? $"当前 {flow:0.#} L/min" : "";
    }

    /// <summary>用水卡右侧那句实时说明：优先当前水流量，其次水温 / 工作状态，净水器报 TDS。</summary>
    private static string WaterLiveNote(IReadOnlyList<MijiaDevice> sources, string did)
    {
        if (sources.Count == 0) return "";

        var online = sources.Where(d => d.IsOnline).ToList();
        if (online.Count == 0) return "设备离线";

        if (did.Length > 0 && online.Count == 1)
        {
            var d = online[0];
            if (d.WaterFlowLpm is { } flow && flow > 0.05)
            {
                // 这次洗到一半时：本次已放多少 + 当前流量（水温单独留给下一句，别挤在一行）
                var prefix = d.SessionWaterLiters is { } session && session >= 0.1
                    ? $"本次 {session:0.#} L · "
                    : "当前 ";
                return $"{prefix}{flow:0.#} L/min";
            }
            if (d.IsUsingWater) return "正在用水";
            if (d.WaterStatus == 2) return "预热中";
            if (d.TdsOut is { } tds) return $"出水 TDS {tds:0}";
            if (d.WaterTempC is { } wt && d.InputWaterTempC is { } it) return $"水温 {wt:0.#}℃ · 进水 {it:0.#}℃";
            if (d.WaterTempC is { } justTemp) return $"水温 {justTemp:0.#}℃";
            if (d.InputWaterTempC is { } justInput) return $"进水 {justInput:0.#}℃";
            return "";
        }

        var totalFlow = online.Where(d => d.WaterFlowLpm.HasValue).Sum(d => d.WaterFlowLpm!.Value);
        if (totalFlow > 0.05) return $"当前 {totalFlow:0.#} L/min";

        var heater = online.FirstOrDefault(d => d.WaterTempC.HasValue);
        if (heater?.WaterTempC is { } temp) return $"水温 {temp:0.#}℃";

        var purifier = online.FirstOrDefault(d => d.TdsOut.HasValue);
        if (purifier?.TdsOut is { } purifierTds) return $"出水 TDS {purifierTds:0}";
        return "";
    }

    /// <summary>
    /// 用水卡刚启动、覆盖率还不够时右侧那句实时说明：只留一个最有信息量的词，
    /// 前面还要拼「自 HH:mm 起」，不能像覆盖率满了以后那样把水温/进水都塞进来。
    /// </summary>
    private static string WaterBriefNote(IReadOnlyList<MijiaDevice> sources, string did)
    {
        if (sources.Count == 0) return "";

        var online = sources.Where(d => d.IsOnline).ToList();
        if (online.Count == 0) return "设备离线";

        var device = did.Length > 0 && online.Count == 1 ? online[0] : null;
        if (device is null)
        {
            var heater = online.FirstOrDefault(d => d.WaterTempC.HasValue);
            if (heater?.WaterTempC is { } temp) return $"水温 {temp:0.#}℃";
            var purifier = online.FirstOrDefault(d => d.TdsOut.HasValue);
            return purifier?.TdsOut is { } outTds ? $"出水 TDS {outTds:0}" : "";
        }

        if (device.IsUsingWater) return "正在用水";
        if (device.WaterStatus == 2) return "预热中";
        if (device.WaterTempC is { } wt) return $"水温 {wt:0.#}℃";
        if (device.TdsOut is { } tds) return $"出水 TDS {tds:0}";
        return "";
    }

    // ===== 用气卡 =====

    /// <summary>用气卡当前范围：今日逐小时，或近 7 / 30 天逐日、本月逐日。</summary>
    private int GasRangeDays => ParseRangeDays(SelectedGasRange);
    private bool GasIsMonthRange => SelectedGasRange == "month";

    partial void OnSelectedGasRangeChanged(string value)
    {
        if (!_seedingRange) AppSettingsStore.SetGasRange(SelectedGasRange);
        if (_seedingRange || _resettingSources) return;
        // 换到 30 天 / 本月时缓存可能还没覆盖那么早，别等十分钟的刷新窗口
        _usageFetchAt = DateTime.MinValue;
        RefreshTrendCards();
    }

    /// <summary>
    /// 用气卡：直接聚合米家云端的逐单记录（每单的用气量）。
    /// 今日按小时、7 / 30 天和本月按天，大数字是当前范围的累计用气，和用水卡同构。
    /// </summary>
    private void RefreshGas(DateTime now)
    {
        var pick = SourcePick.Parse(SelectedGasSource);
        var devices = TrendDevices.Where(d => d.HasGasUsage || ExplicitInPick(pick, d)).ToList();
        HasGasMeter = devices.Count > 0;

        // 勾了哪几台就只叠哪几台；一台没勾就是本家庭全部
        var sources = devices.Where(d => InPick(pick, d)).ToList();

        var rangeDays = GasRangeDays;
        var isMonth = GasIsMonthRange;

        var picked = sources;
        var records = picked.SelectMany(d => UsageRecordStore.Cached(d.TargetDid)).ToList();
        var dataDays = UsageDataDays(picked, _gasDayStats, records, water: false);

        DateTime start;
        var length = 0;
        if (isMonth)
        {
            (start, length) = FitUsageMonth(dataDays, now);
        }
        else if (rangeDays > 0)
        {
            // 选中的跨度先按今天取；这段时间没记录就整体后推到最后一笔用气，再不足 3 天就放大跨度
            var (end, span) = FitDayWindow(rangeDays, now.Date,
                dataDays.Count > 0 ? dataDays.Max() : (DateTime?)null,
                (windowEnd, windowSpan) => CountUsageDays(dataDays, windowEnd, windowSpan),
                UsageSpanLadder);
            start = end.AddDays(-(span - 1));
            length = span;
            rangeDays = span;

            // 半年里只有最近几天用过气时，横轴收口到首尾有记录的那天，
            // 否则柱子全挤在右端，左边一大截空着
            var trimmed = TrimToData(start, length, i => dataDays.Contains(start.AddDays(i)));
            if (trimmed.Length != length)
            {
                start = trimmed.Start;
                length = trimmed.Length;
            }
        }
        else
        {
            start = now.Date;
        }

        var stats = rangeDays > 0 || isMonth
            ? StatsDailySeries(picked, _gasDayStats, start, length, water: false)
            : null;
        var series = stats ?? UsageSeries(picked, now, start, length, water: false);
        var total = series.Sum();
        var hasUse = total > 0.0005;
        var format = isMonth ? "0.##" : "0.###";

        GasTitle = "用气";
        GasChartUnit = "m³";
        // 一天一根柱子：用量是台阶，柱高才好比；上百格塞不下柱子仍走曲线。
        // 长范围收口到几十天后也照样能用柱子，按真正画出来的格数判断
        GasIsBars = isMonth || length <= 30;
        GasIsDailyBars = isMonth || rangeDays > 0;

        ShowGasChart = HasGasMeter && hasUse;
        GasTrendPlaceholder = !HasGasMeter
            ? "未发现能回读用气量的燃气热水器"
            : hasUse
                ? ""
                : isMonth || rangeDays > 0
                    ? "这段时间还没有用气记录"
                    : "今天还没有用气记录";
        GasTrendSeries = hasUse ? series : Array.Empty<double>();
        GasTrendValue = hasUse ? total.ToString(format) : "—";
        GasTrendNow = GasLiveNote(sources, pick.SingleDid);
        // 当前那一格（今天或这个小时）高亮；半年没有柱子就不标
        GasTrendFocus = hasUse && GasIsBars ? series.Length - 1 : -1;

        // 柱后参照线：上一等长窗口的日均，看这期比上期多还是少
        GasTrendBaseline = double.NaN;
        if (hasUse && GasIsBars && (isMonth || rangeDays > 0))
            GasTrendBaseline = PreviousWindowDailyAverage(picked, _gasDayStats, start, length, water: false);

        var yesterday = rangeDays == 0 && !isMonth && hasUse
            ? RecordDayTotal(picked, now.Date.AddDays(-1), water: false)
            : 0;
        if (yesterday >= 0.01)
        {
            var percent = (total - yesterday) / yesterday * 100;
            GasTrendDelta = $"较昨日 {percent:+0;-0;0}%";
            HasGasDelta = true;
        }
        else
        {
            GasTrendDelta = "";
            HasGasDelta = false;
        }

        var range = BucketRangeText(series, "m³", format, 0.0005);
        GasTrendLow = hasUse ? range.Low : "—";
        GasTrendHigh = hasUse ? range.High : "—";
    }

    /// <summary>
    /// 用水 / 用气卡的记录：先贴本地缓存，超过十分钟再从米家云端拉一次。
    /// 记录本身就是米家「使用记录」页看的那份（usage-report 的 usage-record 事件）。
    /// </summary>
    private void RefreshUsageRecords(DateTime now)
    {
        // 规格还没到就先等一拍：事件键和每条记录的字段都按规格取，拿老键硬打只会白等十分钟
        var heaters = UsageHeaters()
            .Where(d => d.Spec is not null || d.HasWaterMeter || d.HasGasMeter)
            .ToList();
        // 净水器没有逐单记录，但云端同样有制水量的日 / 小时统计：识别到净水器就一起拉
        var purifiers = TrendDevices
            .Where(d => PurifierStatsProp(d) is not null)
            .ToList();
        if ((heaters.Count == 0 && purifiers.Count == 0) || _client is null || _usageBusy) return;
        if (now - _usageFetchAt < TimeSpan.FromMinutes(10)) return;

        // 水 / 气统一拉满半年：日统计一条就够画本月、近 30 天和近半年，不用随范围反复补历史
        const int statsDays = 186;
        _usageBusy = true;
        _ = FetchUsageRecordsAsync(heaters, purifiers, now.Date.AddDays(-(statsDays - 1)), statsDays);
    }

    /// <summary>净水器累计制水量的云端统计属性：没有这条属性就不去打不相干的统计。</summary>
    private static SpecPropertyDef? PurifierStatsProp(MijiaDevice d) =>
        d.CategoryName == "water-purifier" ? d.Spec?.CumuOutProp : null;

    /// <summary>能报「每次用水」的热水器：净水器只有累计流量，没有这类逐单记录。</summary>
    private List<MijiaDevice> UsageHeaters() =>
        TrendDevices.Where(d => d.CategoryName == "water-heater" && CanReadUsageRecords(d)).ToList();

    /// <summary>这台热水器有没有云端逐单记录可查：规格给了 usage-report 事件才去拉，老机型没有规格时按有没有表判断。</summary>
    private static bool CanReadUsageRecords(MijiaDevice d) =>
        d.Spec is { } spec ? spec.HasUsageRecords : d.HasWaterMeter || d.HasGasMeter;

    private async Task FetchUsageRecordsAsync(List<MijiaDevice> heaters, List<MijiaDevice> purifiers,
        DateTime from, int days)
    {
        var changed = false;
        try
        {
            var to = DateTime.Now;
            if (_client is null) return;
            foreach (var d in heaters)
            {
                var did = d.TargetDid;
                // 米家「使用记录」的日统计：键按规格取（标准模板是 usage-report 的耗水量/耗气量，
                // 老机型恰好落在 prop.7.1 / prop.7.2），返回值都是升
                var waterKey = d.Spec?.UsageWaterProp is { } wp ? $"prop.{wp.Siid}.{wp.Piid}" : "prop.7.1";
                var gasKey = d.Spec?.UsageGasProp is { } gp ? $"prop.{gp.Siid}.{gp.Piid}" : "prop.7.2";
                var water = await _client.GetStatisticsAsync(did, waterKey, "stat_day_v3", from, to, days);
                var gas = await _client.GetStatisticsAsync(did, gasKey, "stat_day_v3", from, to, days);
                if (water.Ok && water.Items.Count > 0)
                {
                    _waterDayStats[did] = water;
                    changed = true;
                }
                if (gas.Ok && gas.Items.Count > 0)
                {
                    _gasDayStats[did] = gas;
                    changed = true;
                }
                if (!water.Ok && water.Code != -999)
                    Log($"用水统计不可用：{d.Name} code={water.Code} {water.Message}");
                if (!gas.Ok && gas.Code != -999)
                    Log($"用气统计不可用：{d.Name} code={gas.Code} {gas.Message}");

                // 今天的逐小时仍按逐单事件画，只补今天这一页，不再往前翻半年
                if (UsageRecordStore.IsFresh(did, TimeSpan.FromMinutes(10))
                    && UsageRecordStore.Covers(did, to.Date)) continue;
                await UsageRecordStore.EnsureAsync(_client, did, d.Uid, to.Date, to, d.Spec);
                changed = true;
            }

            // 净水器：米家 App 的「用水记录」也是这份云端统计，按天给「这一天制了多少」、
            // 按小时给「这一小时制了多少」，和本机开着没开着无关
            foreach (var d in purifiers)
            {
                if (PurifierStatsProp(d) is not { } prop) continue;
                var did = d.TargetDid;

                var day = await PurifierStatsAsync(d, prop, "stat_day_v3", from, to, days);
                if (day is { Ok: true, Items.Count: > 0 })
                {
                    _waterDayStats[did] = ToDailyLitres(day, prop);
                    changed = true;
                }
                else if (day is { Ok: false, Code: not -999 })
                {
                    Log($"制水统计不可用：{d.Name} key=prop.{prop.Siid}.{prop.Piid} code={day.Code} {day.Message}");
                }

                var hour = await PurifierStatsAsync(d, prop, "stat_hour_v3", to.Date, to);
                if (hour is { Ok: true, Items.Count: > 0 })
                {
                    _waterHourStats[did] = ToHourlyLitres(hour, prop);
                    changed = true;
                }
            }
        }
        catch (Exception ex)
        {
            Log($"拉取使用记录失败：{ex.Message}");
        }
        finally
        {
            _usageBusy = false;
            _usageFetchAt = DateTime.Now;
        }

        // 缓存有更新就把两张卡重画一遍；这次调用会被十分钟节流挡住，不会递归打接口
        if (changed) RefreshTrendCards();
    }

    /// <summary>
    /// 净水器统计的 key 两种写法都试：新机型认 prop.8.1，个别老固件只认 8.1；
    /// 第一家没申请统计配置时（回非 0 code）再换第二种写法问一次。
    /// </summary>
    private async Task<StatSeries?> PurifierStatsAsync(MijiaDevice d, SpecPropertyDef prop, string dataType,
        DateTime from, DateTime to, int limit = 0)
    {
        if (_client is not { } client) return null;

        StatSeries? last = null;
        foreach (var key in new[] { $"prop.{prop.Siid}.{prop.Piid}", $"{prop.Siid}.{prop.Piid}" })
        {
            var stat = await client.GetStatisticsAsync(d.TargetDid, key, dataType, from, to, limit);
            if (stat.Ok) return stat;
            last = stat;
        }
        return last;
    }

    /// <summary>一天制出这么多升已经不可能（家用 1200G 满负荷也就四吨多）：单格超过它只能是累计值。</summary>
    private const double ImpossiblePurifierDayLitres = 20_000;

    /// <summary>一小时制出这么多升不可能：单格超过它只能是累计值。</summary>
    private const double ImpossiblePurifierHourLitres = 2_000;

    /// <summary>
    /// 净水器的日统计折成升：统计接口对累计计数器一般已经给「当天制了多少」，
    /// 个别固件回的是累计值，这时按相邻两天的差值还原成每天的量。
    /// </summary>
    internal static StatSeries ToDailyLitres(StatSeries raw, SpecPropertyDef prop) =>
        ToLitres(raw, prop, ImpossiblePurifierDayLitres);

    /// <summary>净水器的按小时统计折成升，累计值同样退回相邻两格的差值。</summary>
    internal static StatSeries ToHourlyLitres(StatSeries raw, SpecPropertyDef prop) =>
        ToLitres(raw, prop, ImpossiblePurifierHourLitres);

    /// <summary>
    /// 统计值按规格单位折成升；像是累计曲线（全程只增、且窗口开始前就攒下了一大截，
    /// 或单格大得不可能）就转成相邻两格的增量，返回的仍然是「这一格制了多少」。
    /// </summary>
    private static StatSeries ToLitres(StatSeries raw, SpecPropertyDef prop, double impossibleMax)
    {
        var items = raw.Items
            .Select(i => (Time: i.Time, Litres: CumuOutLiters(prop, i.Value)))
            .OrderBy(i => i.Time)
            .ToList();
        if (items.Count == 0) return raw;

        if (!LooksLikeCumulative(items, impossibleMax))
            return new StatSeries(raw.Ok, items, raw.Code, raw.Message);

        var diff = new List<(DateTime, double)>(items.Count);
        for (var i = 0; i < items.Count; i++)
            diff.Add((items[i].Time, i == 0 ? 0 : Math.Max(0, items[i].Litres - items[i - 1].Litres)));
        return new StatSeries(raw.Ok, diff, raw.Code, raw.Message);
    }

    /// <summary>
    /// 这一串值是不是累计量：每天 / 每小时的量会有回落，累计量只会往上走；
    /// 而且累计量在窗口开始前就已经攒下不少，第一格远大于相邻两格的最大增量。
    /// </summary>
    private static bool LooksLikeCumulative(List<(DateTime Time, double Litres)> items, double impossibleMax)
    {
        if (items.Max(i => i.Litres) > impossibleMax) return true;
        if (items.Count < 3) return false;

        var maxStep = 0.0;
        for (var i = 1; i < items.Count; i++)
        {
            var step = items[i].Litres - items[i - 1].Litres;
            if (step < -0.01) return false;
            if (step > maxStep) maxStep = step;
        }

        return maxStep > 0 && items[0].Litres > maxStep * 5;
    }

    /// <summary>用气卡右侧实时说明：正在洗 / 预热 / 上一单用了多少气。</summary>
    private static string GasLiveNote(IReadOnlyList<MijiaDevice> sources, string did)
    {
        if (sources.Count == 0) return "";

        var online = sources.Where(d => d.IsOnline).ToList();
        if (online.Count == 0) return "设备离线";

        var device = did.Length > 0 && online.Count == 1 ? online[0] : null;
        if (device is null)
        {
            var heater = online.FirstOrDefault(d => d.IsUsingWater);
            if (heater is not null) return "正在用气";
            var session = online.OrderByDescending(d => d.SessionGasM3 ?? 0).FirstOrDefault();
            return session?.SessionGasM3 is { } gas && gas > 0.001 ? $"本次 {gas:0.###} m³" : "";
        }

        if (device.IsUsingWater) return "正在用气";
        if (device.WaterStatus == 2) return "预热中";
        if (device.SessionGasM3 is { } one && one > 0.001) return $"本次 {one:0.###} m³";
        return "";
    }

    // ===== 水质卡 =====

    /// <summary>
    /// 水质卡：净水器的出水 TDS 曲线。只列真有 TDS 的净水器，不做「全屋平均」这种没有意义的口径。
    /// 同时把进水 TDS 与滤芯余量写进右侧小字，免得为了看滤芯再点进设备详情。
    /// </summary>
    private void RefreshWaterQuality(DateTime now)
    {
        var devices = TrendDevices.Where(d => d.TdsOut.HasValue).ToList();
        HasWaterQuality = devices.Count > 0;

        if (!HasWaterQuality)
        {
            WaterQualityValue = "—";
            WaterQualityNote = "";
            WaterQualityFoot = "";
            WaterQualityLow = "—";
            WaterQualityHigh = "—";
            WaterQualitySeries = Array.Empty<double>();
            ShowWaterQualityChart = false;
            WaterQualityPlaceholder = "";
            return;
        }

        var selected = SelectedWaterQualitySource;
        var device = devices.FirstOrDefault(d => d.TargetDid == selected) ?? devices[0];

        WaterQualityValue = device.TdsOut is { } tds ? $"{tds:0}" : "—";
        WaterQualityNote = WaterQualityNoteOf(device.TdsOut);

        if (!device.IsOnline)
        {
            WaterQualityFoot = "设备离线 · 显示上次读数";
        }
        else
        {
            var parts = new List<string>(2);
            if (device.TdsIn is { } tdsIn) parts.Add($"进水 {tdsIn:0} ppm");
            var life = device.Consumables.Where(c => c.HasValue).OrderBy(c => c.Percent).FirstOrDefault();
            if (life != null) parts.Add($"滤芯 {life.Percent}%");
            WaterQualityFoot = string.Join(" · ", parts);
        }

        var pick = (Func<EnvPoint, double?>)(p => _envHistory.TdsOf(p, device.TargetDid));
        var coverage = _envHistory.Coverage(pick, now, TrendWindow);
        var window = PickWindow(coverage);
        var series = coverage.Count >= WarmingPoints
            ? _envHistory.Resample(pick, now, window.Window, TimeSpan.FromMinutes(TrendStepMinutes))
            : Array.Empty<double>();

        ShowWaterQualityChart = series.Length > 0;
        WaterQualityPlaceholder = series.Length > 0 ? "" : "正在采样 · 攒到半小时后出曲线";
        WaterQualitySeries = series;
        WaterQualityLow = MinText(series, "");
        WaterQualityHigh = MaxText(series, "");
    }

    private static string WaterQualityNoteOf(double? tds)
    {
        if (tds is not { } t) return "";
        if (t <= 50) return "纯净";
        if (t <= 150) return "尚可";
        return "偏高";
    }

    partial void OnSelectedPowerRangeChanged(string value)
    {
        if (!_seedingRange) AppSettingsStore.SetPowerRange(PowerRangeDays);
        if (_seedingRange || _resettingSources) return;
        RefreshTrendCards();
        _ = RefreshEnergyStatsAsync(); // 换范围时顺手补一次云端历史（有节流，不会每次切换都打请求）
    }

    partial void OnSelectedGridRangeChanged(string value)
    {
        if (!_seedingRange) AppSettingsStore.SetGridRange(SelectedGridRange);
        if (_seedingRange || _resettingSources) return;
        RefreshTrendCards();
    }

    /// <summary>
    /// 逐日柱状：每根柱子是那天一共用了多少度。云端日统计（空调这类只有累计电量的）优先，
    /// 没有就用本地采样积分；两边都没有的那天留空，不画假柱子。
    /// 选中的跨度里没有读数时，窗口整体后推到最后一笔记录；仍不足 3 天就放大跨度。
    /// </summary>
    private void RefreshPowerDays(DateTime now, int days, IReadOnlyList<MijiaDevice> sources,
        MijiaDevice? single, SourcePick pick)
    {
        // 严格按用户选中的跨度出图：以前这里是「最近几天没记录就把窗口后推到最后一笔、再沿档位放大到 365 天」，
        // 于是卡上写着「7 天」，数字却是一个夏天 66 天的累计（客厅风管机 1406 度），和米家 App 的 7 天完全对不上。
        // 没记录就照实空着、写「这段时间还没有用电记录」；要看更早的记录，让用户自己把范围调大。
        var end = now.Date;
        var span = days;

        var filterStart = end.AddDays(-(span - 1));
        var bars = BuildPowerDays(sources, now, end, span);

        // 数据没铺满这段窗口时（例如一年里只装了两个月），把横轴收口到首尾有读数的那天，
        // 否则柱子全挤在右边一小块，卡片看着像空的
        var trimmed = TrimToData(filterStart, span, i => !double.IsNaN(bars[i]));
        var trimmedView = trimmed.Length != span;
        if (trimmedView)
        {
            var skip = (trimmed.Start - filterStart).Days;
            bars = bars[skip..(skip + trimmed.Length)];
            end = trimmed.Start.AddDays(trimmed.Length - 1);
            span = trimmed.Length;
        }

        var any = false;
        foreach (var v in bars)
            if (!double.IsNaN(v)) { any = true; break; }

        if (span <= 30) DiagDays(sources, now, end, span);

        PowerTitle = "用电";
        PowerChartUnit = "度";
        PowerIsDailyBars = true;
        PowerIsBars = span <= 30;

        ShowPowerChart = HasMetering && any;
        PowerTrendPlaceholder = !HasMetering
            ? "未发现能回读用电的设备（插座报功率、空调报累计电量的才会有）"
            : any
                ? ""
                : pick.Empty
                    ? "没勾设备 · 展开下拉勾一台"
                    : pick.AllHome
                        ? "这段时间还没有用电记录"
                        : pick.IsSingle
                            ? "这台设备这段时间还没有用电记录"
                            : "所选设备这段时间还没有用电记录";
        PowerTrendSeries = ShowPowerChart ? bars : Array.Empty<double>();

        var focus = -1;
        for (var i = 0; i < bars.Length; i++)
            if (!double.IsNaN(bars[i])) focus = i;
        PowerTrendFocus = focus;

        var total = 0.0;
        var counted = 0;
        for (var i = 0; i < bars.Length; i++)
        {
            if (double.IsNaN(bars[i])) continue;
            total += bars[i];
            counted++;
        }

        PowerTrendValue = any ? $"{total:0.##}" : "—";
        PowerTrendNow = !any
            ? ""
            : counted < span
                ? $"{counted} 天有记录 · 日均 {total / counted:0.##} 度"
                : $"日均 {total / span:0.##} 度";

        // 逐日范围和「较昨日」不是一个口径，切换期间先不挂这枚对比胶囊
        PowerTrendDelta = "";
        HasPowerDelta = false;

        var low = double.MaxValue;
        var high = double.MinValue;
        for (var i = 0; i < bars.Length; i++)
        {
            if (double.IsNaN(bars[i])) continue;
            if (bars[i] < low) low = bars[i];
            if (bars[i] > high) high = bars[i];
        }

        PowerTrendLow = low == double.MaxValue ? "—" : $"最少 {low:0.##} 度";
        PowerTrendHigh = high == double.MinValue ? "—" : $"最多 {high:0.##} 度";
    }

    /// <summary>排查用：逐日柱子里每台设备各贡献多少、取自云端还是本地，写进 energy-days.log（内容变了才写）。</summary>
    private void DiagDays(IReadOnlyList<MijiaDevice> sources, DateTime now, DateTime end, int days)
    {
        try
        {
            var sb = new System.Text.StringBuilder();
            for (var i = 0; i < days; i++)
            {
                var day = end.Date.AddDays(i - (days - 1));
                var dayEnd = day >= now.Date ? now : day.AddDays(1);
                var parts = new List<string>();
                foreach (var d in sources)
                {
                    if (DayKwhOf(d, day, dayEnd) is not { } kwh || kwh <= 0.005) continue;
                    var fromCloud = CloudDayKwh(d.TargetDid, day) is not null;
                    parts.Add($"{d.Name}={kwh:0.###}{(fromCloud ? "(云)" : "(本地)")}");
                }
                if (parts.Count == 0) continue;
                sb.Append($"{day:yyyy-MM-dd} {string.Join(" ", parts)}{Environment.NewLine}");
            }

            var body = sb.ToString();
            if (body.Length == 0 || body == _diagDaysSig) return;
            _diagDaysSig = body;

            System.IO.File.WriteAllText(
                System.IO.Path.Combine(AppPaths.LogsDir, "energy-days.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} 范围 {days} 天（至 {end:M/d}）设备 {sources.Count}{Environment.NewLine}{body}");
        }
        catch
        {
            // 排查日志失败不影响界面
        }
    }

    /// <summary>逐日用电：给一段窗口（终点 + 天数），每天所有设备叠加。</summary>
    private double[] BuildPowerDays(IReadOnlyList<MijiaDevice> sources, DateTime now, DateTime end, int days)
    {
        var bars = new double[days];
        Array.Fill(bars, double.NaN);

        for (var i = 0; i < days; i++)
        {
            var day = end.Date.AddDays(i - (days - 1));
            var dayEnd = day >= now.Date ? now : day.AddDays(1);
            var sum = 0.0;
            var hit = false;
            foreach (var d in sources)
            {
                if (DayKwhOf(d, day, dayEnd) is not { } kwh) continue;
                sum += kwh;
                hit = true;
            }
            if (hit) bars[i] = sum;
        }

        return bars;
    }

    /// <summary>窗口里有几天真的读到用电：首次打开时按它挑默认跨度。</summary>
    private int CountPowerDays(IReadOnlyList<MijiaDevice> sources, DateTime now, DateTime end, int span)
    {
        var count = 0;
        for (var i = 0; i < span; i++)
        {
            var day = end.Date.AddDays(i - (span - 1));
            var dayEnd = day >= now.Date ? now : day.AddDays(1);
            foreach (var d in sources)
            {
                if (DayKwhOf(d, day, dayEnd) is not null) { count++; break; }
            }
        }
        return count;
    }

    /// <summary>某台设备某一天用了多少度：云端官方日统计优先（含今天，米家 App 那张表就是这个数），本地采样只兜底。</summary>
    private double? DayKwhOf(MijiaDevice d, DateTime day, DateTime end)
    {
        // 以前是「今天一律用本地」：只报累计电量的设备本地差分给 0，云端明明有 0.1 度也被盖掉
        if (CloudDayKwh(d.TargetDid, day) is { } official) return official;

        // 本地只留最近 7 天，再早的日子扫一遍点也只会得到 0 覆盖率
        if (day.Date < DateTime.Today.AddDays(-(EnvHistoryStore.KeepDays - 1))) return null;

        var (kwh, coverage) = _envHistory.Energy(day, end, d.TargetDid);
        return coverage > 0 ? kwh * EnergyRatioOf(d) : null;
    }

    /// <summary>
    /// 本地采样折出来的区间用电：逐台设备按它自己的倍率折算后再相加。
    /// 全屋口径不能先加总再乘——每台设备的倍率可以不同。
    /// </summary>
    private (double Kwh, double Coverage) LocalEnergy(DateTime from, DateTime to, SourcePick pick,
        IReadOnlyList<MijiaDevice> sources)
    {
        if (!pick.AllHome && sources.Count == 1)
        {
            var (kwh, coverage) = _envHistory.Energy(from, to, sources[0].TargetDid);
            return (kwh * EnergyRatioOf(sources[0]), coverage);
        }

        double sum = 0, best = 0;
        // 全屋口径沿用原来的范围（TrendDevices），勾选口径只算勾上的那几台
        foreach (var d in pick.AllHome ? TrendDevices : sources)
        {
            var (kwh, coverage) = _envHistory.Energy(from, to, d.TargetDid);
            if (coverage <= 0) continue;
            sum += kwh * EnergyRatioOf(d);
            best = Math.Max(best, coverage);
        }
        return (sum, best);
    }

    private double? CloudDayKwh(string did, DateTime day) =>
        _cloudEnergy.TryGetValue(did, out var cloud) && cloud.DayKwh(day) is { } kwh
            ? kwh * EnergyRatioOf(did)
            : null;

    /// <summary>一台设备今天逐小时的平均功率（W）：能自己报瞬时功率的用本地采样，空调这类只有云端电量统计的用云端。</summary>
    private IEnumerable<(int Hour, double Watts)> DeviceHourly(MijiaDevice d, DateTime now)
    {
        var ratio = EnergyRatioOf(d);
        var local = _envHistory.HourlyPower(now, d.TargetDid);
        var localHas = local.Any(v => !double.IsNaN(v));

        // 插座这类本机能读到瞬时功率，本地采样比云端日统计更细也更贴当前
        if (d.PowerWatts.HasValue && localHas)
        {
            for (var h = 0; h < 24; h++)
                if (!double.IsNaN(local[h])) yield return (h, local[h] * ratio);
            yield break;
        }

        if (_cloudEnergy.TryGetValue(d.TargetDid, out var cloud) && cloud.HasHourly)
        {
            for (var h = 0; h < 24; h++)
                if (!double.IsNaN(cloud.HourlyKwh[h]))
                    yield return (h, cloud.HourlyKwh[h] * 1000 * ratio); // 一小时用了几度 = 那一小时的平均功率（kW）
            yield break;
        }

        for (var h = 0; h < 24; h++)
            if (!double.IsNaN(local[h])) yield return (h, local[h] * ratio);
    }

    /// <summary>这台设备今天的用电量（度）：云端官方日统计优先，本地采样兜底；都按用户填的倍率折算。</summary>
    private double? TodayKwhOf(MijiaDevice d, DateTime now)
    {
        if (CloudTodayOf(d.TargetDid) is { } official) return official;
        var (kwh, coverage) = _envHistory.Energy(now.Date, now, d.TargetDid);
        return coverage > 0 ? kwh * EnergyRatioOf(d) : null;
    }

    private double? CloudTodayOf(string did) =>
        _cloudEnergy.TryGetValue(did, out var cloud) && cloud.HasData
            ? cloud.TodayKwh * EnergyRatioOf(did)
            : null;

    /// <summary>这台设备「用户倍率 ÷ 原始倍率」的折算系数：缓存里的电量已经乘过原始倍率，这里只补差额。</summary>
    private static double EnergyRatioOf(MijiaDevice d) =>
        EnergyScaleStore.RatioOf(d.TargetDid, EnergyStatsService.AppliedScaleOf(d));

    private double EnergyRatioOf(string did) =>
        TrendDevices.FirstOrDefault(d => d.TargetDid == did) is { } d ? EnergyRatioOf(d) : 1;


    private static string MinText(IReadOnlyList<double> series, string unit)
    {
        var min = double.MaxValue;
        foreach (var v in series)
            if (!double.IsNaN(v) && v < min) min = v;
        return min == double.MaxValue ? "—" : $"{min:0.#}{unit}";
    }

    private static string MaxText(IReadOnlyList<double> series, string unit)
    {
        var max = double.MinValue;
        foreach (var v in series)
            if (!double.IsNaN(v) && v > max) max = v;
        return max == double.MinValue ? "—" : $"{max:0.#}{unit}";
    }

    /// <summary>多台设备叠加时的最低值：跨所有曲线一起取，和共用值域口径一致。</summary>
    private static string MinText(IReadOnlyList<TrendSeries> lines, string unit)
    {
        var min = double.MaxValue;
        foreach (var line in lines)
            foreach (var v in line.Values)
                if (!double.IsNaN(v) && v < min) min = v;
        return min == double.MaxValue ? "—" : $"{min:0.#}{unit}";
    }

    /// <summary>多台设备叠加时的最高值。</summary>
    private static string MaxText(IReadOnlyList<TrendSeries> lines, string unit)
    {
        var max = double.MinValue;
        foreach (var line in lines)
            foreach (var v in line.Values)
                if (!double.IsNaN(v) && v > max) max = v;
        return max == double.MinValue ? "—" : $"{max:0.#}{unit}";
    }

    private static string TempComfortOf(double? temp)
    {
        if (temp is not { } t) return "";
        if (t < 18) return "体感偏冷";
        if (t > 27) return "体感偏热";
        return "体感舒适";
    }

    private static string HumComfortOf(double? humidity)
    {
        if (humidity is not { } h) return "";
        if (h < 35) return "空气偏干";
        if (h > 70) return "空气偏湿";
        return "湿度舒适";
    }

    private static string FormatWatts(double watts) =>
        watts >= 1000 ? $"{watts / 1000:0.##} kW" : $"{watts:0} W";
}

