// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.DeviceCommands;
using MiHomeHub.Services.ThirdParty;
using MiHomeHub.Services.ThirdParty.Tuya;
using Midea = MiHomeHub.Services.ThirdParty.Midea;
using QRCoder;

namespace MiHomeHub.ViewModels;

public partial class MainViewModel : ObservableObject
{
    /// <summary>详情抽屉里灯亮度/色温的防抖提交定时器（拖动过程中不连发请求）。</summary>
    private IDisposable? _lightCommitTimer;

    /// <summary>风扇连续档位滑杆的防抖提交定时器。</summary>
    private IDisposable? _fanCommitTimer;

    /// <summary>风扇无级调速滑杆的防抖提交定时器。</summary>
    private IDisposable? _fanSpeedCommitTimer;

    /// <summary>窗帘开合度滑杆的防抖提交定时器：拖动过程中不连发请求。</summary>
    private IDisposable? _curtainTargetTimer;

    /// <summary>多电机窗帘每条分控滑杆各自的防抖提交定时器（左帘、右帘互不等待）。</summary>
    private readonly Dictionary<CurtainChannel, IDisposable> _curtainChannelTimers = new();

    /// <summary>分控滑杆被拖动时的回调；换设备时解绑，避免旧设备继续提交。</summary>
    private Action<CurtainChannel>? _curtainChannelHandler;

    /// <summary>窗帘动画时长滑杆的防抖保存定时器：本地偏好，只写盘不连设备。</summary>
    private IDisposable? _curtainTravelTimer;

    /// <summary>晾衣架高度滑杆的防抖提交定时器。</summary>
    private IDisposable? _airerTargetTimer;

    /// <summary>正在程序化回填滑杆（抽屉打开、开关指令、停稳回填），期间不把变化当成用户拖动。</summary>
    private bool _curtainTargetSyncing;

    /// <summary>当前详情设备及其属性订阅，用于把亮度/色温变化提交回设备。</summary>
    private MijiaDevice? _detailDevice;
    private PropertyChangedEventHandler? _detailHandler;

    /// <summary>正在回填详情值，期间忽略属性变化，避免把刚读到的值又当成用户改动提交一次。</summary>
    private bool _loadingDetail;

    /// <summary>这次防抖提交里亮度 / 色温各自有没有被拖过：只下发真的变了的那个，不拿本地缓存的另一项去覆盖设备。</summary>
    private bool _lightCommitBrightness;
    private bool _lightCommitColorTemp;

    /// <summary>
    /// 色温量程的可见提示：自定义端点超出设备实际能力、被真机退回时，
    /// 在滑杆下面说明这盏灯真正支持的范围，不再只把原因写进日志。
    /// </summary>
    [ObservableProperty] private string _lightRangeHint = "";
    public bool HasLightRangeHint => !string.IsNullOrEmpty(LightRangeHint);
    partial void OnLightRangeHintChanged(string value) => OnPropertyChanged(nameof(HasLightRangeHint));

    /// <summary>下发失败后回读设备真实值，期间同样忽略属性变化。</summary>
    private bool _resyncingLight;

    /// <summary>高级设置：抽屉侧边栏只留常用控制卡，其余规格属性（按 MIoT 服务分组）与无入参动作全部收进这里。</summary>
    public ObservableCollection<SpecGroupVm> DrawerSpecAdvancedGroups { get; } = new();
    public ObservableCollection<SpecActionVm> DrawerSpecAdvancedActions { get; } = new();

    /// <summary>快捷操作新布局：一枚主色大按钮 + 最多两枚常用方钮 + 语义分组后的其余动作。</summary>
    [ObservableProperty] private SpecActionVm? _drawerFeaturedAction;
    [ObservableProperty] private SpecActionVm? _drawerPrimarySlot1;
    [ObservableProperty] private SpecActionVm? _drawerPrimarySlot2;
    public ObservableCollection<SpecActionGroupVm> DrawerActionGroups { get; } = new();

    public bool HasDrawerFeaturedAction => DrawerFeaturedAction != null;
    public bool HasDrawerPrimarySlot1 => DrawerPrimarySlot1 != null;
    public bool HasDrawerPrimarySlot2 => DrawerPrimarySlot2 != null;
    public bool HasDrawerTwoPrimarySlots => DrawerFeaturedAction != null && DrawerPrimarySlot2 != null;
    public bool HasDrawerOnePrimarySlot => DrawerFeaturedAction != null && DrawerPrimarySlot1 != null && DrawerPrimarySlot2 == null;
    public bool HasDrawerFeaturedOnly => DrawerFeaturedAction != null && DrawerPrimarySlot1 == null;

    private void RaiseDrawerPrimaryLayout()
    {
        OnPropertyChanged(nameof(HasDrawerFeaturedAction));
        OnPropertyChanged(nameof(HasDrawerPrimarySlot1));
        OnPropertyChanged(nameof(HasDrawerPrimarySlot2));
        OnPropertyChanged(nameof(HasDrawerTwoPrimarySlots));
        OnPropertyChanged(nameof(HasDrawerOnePrimarySlot));
        OnPropertyChanged(nameof(HasDrawerFeaturedOnly));
    }

    partial void OnDrawerFeaturedActionChanged(SpecActionVm? value) => RaiseDrawerPrimaryLayout();
    partial void OnDrawerPrimarySlot1Changed(SpecActionVm? value) => RaiseDrawerPrimaryLayout();
    partial void OnDrawerPrimarySlot2Changed(SpecActionVm? value) => RaiseDrawerPrimaryLayout();

    /// <summary>耗材卡拆成「电量环」与「其余耗材格」两段，电量单独画成圆环。</summary>
    [ObservableProperty] private ConsumableState? _drawerBatteryConsumable;
    public ObservableCollection<ConsumableState> DrawerOtherConsumables { get; } = new();
    public bool HasDrawerBatteryConsumable => DrawerBatteryConsumable != null;
    public bool HasDrawerOtherConsumables => DrawerOtherConsumables.Count > 0;
    partial void OnDrawerBatteryConsumableChanged(ConsumableState? value) => OnPropertyChanged(nameof(HasDrawerBatteryConsumable));

    /// <summary>喂食器的首屏状态行（喂食状态 / 充电中 / 电量）：常用信息提到上面，不再占高级设置。</summary>
    public ObservableCollection<SpecPropVm> DrawerFeederStatusProps { get; } = new();

    /// <summary>详情顶部的实时读数卡（功率/电压/电流/温度/湿度/PM2.5/照度等）；
    /// 点一下即切换「是否显示在主页设备卡」，原「卡片外显」配置区已并进这一排。</summary>
    public ObservableCollection<MetricTileVm> DrawerMetricTiles { get; } = new();

    /// <summary>详情页要不要摆「倍率」入口：这台设备有哪类读数，就只出现哪一颗按钮。</summary>
    public bool DrawerHasPowerScale => DrawerDevice is { } d &&
        (EnergyStatsService.CanShowEnergy(d) || _cloudEnergy.ContainsKey(d.TargetDid));

    public bool DrawerHasWaterScale => DrawerDevice?.HasWaterUsage == true;

    public bool DrawerHasGasScale => DrawerDevice?.HasGasUsage == true;

    public bool DrawerHasNetworkScale => DrawerDevice?.IsRouter == true;

    public bool DrawerHasAnyScale =>
        DrawerHasPowerScale || DrawerHasWaterScale || DrawerHasGasScale || DrawerHasNetworkScale;

    [ObservableProperty] private bool _hasAdvancedPanel;
    [ObservableProperty] private bool _hasAdvancedActions;
    [ObservableProperty] private bool _isAdvancedExpanded;
    [ObservableProperty] private bool _hasDrawerMetricTiles;

    /// <summary>顶部「快捷操作」按钮格的列数：最多三列，2 / 4 枚按两列铺，避免末尾孤零零一枚。</summary>
    [ObservableProperty] private int _drawerSpecActionColumns = 3;

    // ===== 旋钮 / 无线遥控：云端没有可写属性，按键只能本地模拟一次 =====

    /// <summary>抽屉里的按键，一个键一颗，顺序照规格。</summary>
    public ObservableCollection<RemoteKeyItem> DrawerRemoteKeys { get; } = new();

    /// <summary>当前要模拟的手势：0 单击、1 双击、2 长按（规格 event-type 的前三项）。</summary>
    [ObservableProperty] private int _remoteGesture;

    /// <summary>用户自己挑过手势后，就不再跟着绑定情况自动改。</summary>
    private bool _remoteGesturePicked;

    public bool IsRemoteGestureClick => RemoteGesture == 0;
    public bool IsRemoteGestureDouble => RemoteGesture == 1;
    public bool IsRemoteGestureLong => RemoteGesture == 2;

    /// <summary>这台设备的规格支不支持这三种手势：不支持的置灰，别让人点了没反应。</summary>
    public bool CanRemoteGestureClick => DrawerDevice?.SupportsRemoteGesture(0) == true;
    public bool CanRemoteGestureDouble => DrawerDevice?.SupportsRemoteGesture(1) == true;
    public bool CanRemoteGestureLong => DrawerDevice?.SupportsRemoteGesture(2) == true;

    /// <summary>
    /// 只有一种手势时整条选择器不出现：像领普推窗器这类设备规格里只有 click，
    /// 摆一排点不动的灰块在用户眼里就是「按钮坏了」，不如干脆不给。
    /// </summary>
    public bool ShowRemoteGestureTabs => new[] { 0, 1, 2 }.Count(CanSupportRemoteGesture) > 1;

    private bool CanSupportRemoteGesture(int gesture) => DrawerDevice?.SupportsRemoteGesture(gesture) == true;

    /// <summary>规格到手、或从云端自动化补认到手势后重算手势条的可见性与置灰。</summary>
    private void RaiseRemoteGestureStates()
    {
        OnPropertyChanged(nameof(CanRemoteGestureClick));
        OnPropertyChanged(nameof(CanRemoteGestureDouble));
        OnPropertyChanged(nameof(CanRemoteGestureLong));
        OnPropertyChanged(nameof(ShowRemoteGestureTabs));

        // 当前挑中的手势在这台设备上不存在（只有单击那类）：收回到有的那一档，别让状态悬在半空
        if (DrawerDevice == null || CanSupportRemoteGesture(RemoteGesture)) return;
        for (var gesture = 0; gesture <= 2; gesture++)
        {
            if (!CanSupportRemoteGesture(gesture)) continue;
            RemoteGesture = gesture;
            return;
        }
    }

    /// <summary>按键网格列数：1–2 键一行一颗，3–4 键一行两颗，更多键一行三颗。</summary>
    public int RemoteKeyColumns => DrawerRemoteKeys.Count switch
    {
        <= 2 => 1,
        <= 4 => 2,
        _ => 3
    };

    partial void OnRemoteGestureChanged(int value)
    {
        OnPropertyChanged(nameof(IsRemoteGestureClick));
        OnPropertyChanged(nameof(IsRemoteGestureDouble));
        OnPropertyChanged(nameof(IsRemoteGestureLong));
        RefreshRemoteKeys();
    }

    /// <summary>只读提示的唯一出口：既没有开关指令、也不是能模拟按键的遥控，也没有扫地机专属面板，才说「仅列出状态」。</summary>
    public bool ShowReadOnlyHint =>
        DrawerDevice is { } device && !device.IsControllable && !device.HasRemoteKeys

        && !device.HasVacuumPanel;

    public static string RemoteGestureLabel(int gesture) => gesture switch
    {
        1 => "双击",
        2 => "长按",
        _ => "单击"
    };

    [RelayCommand]
    private void SetRemoteGesture(string? gesture)
    {
        if (!int.TryParse(gesture, out var value)) return;
        if (DrawerDevice is { } device && !device.SupportsRemoteGesture(value)) return;
        _remoteGesturePicked = true;
        RemoteGesture = value;
    }

    /// <summary>按键条数与键名随规格 / 手势刷新；场景还没拉到时先显示未绑定。</summary>
    private void RefreshRemoteKeys()
    {
        if (DrawerDevice is not { HasRemoteKeys: true } device)
        {
            DrawerRemoteKeys.Clear();
            OnPropertyChanged(nameof(RemoteKeyColumns));
            OnPropertyChanged(nameof(ShowRemoteGeekHint));
            return;
        }

        var defs = device.RemoteKeys;
        if (DrawerRemoteKeys.Count != defs.Count ||
            !DrawerRemoteKeys.Select(k => k.Index).SequenceEqual(Enumerable.Range(0, defs.Count)))
        {
            DrawerRemoteKeys.Clear();
            for (var i = 0; i < defs.Count; i++)
                DrawerRemoteKeys.Add(new RemoteKeyItem { Index = i, Name = defs[i].Name });
            OnPropertyChanged(nameof(RemoteKeyColumns));
        }

        var label = RemoteGestureLabel(RemoteGesture);
        var mayBeGatewayLocal = HomeHasHub;
        foreach (var key in DrawerRemoteKeys)
        {
            if (key.Index < 0 || key.Index >= defs.Count) continue;
            var def = defs[key.Index];
            var count = SwitchKeyRunner.FindRemoteAutomations(_scenes, device, def, RemoteGesture).Count;
            var others = new List<string>();
            for (var gesture = 0; gesture <= 2; gesture++)
            {
                if (gesture == RemoteGesture || !device.SupportsRemoteGesture(gesture)) continue;
                if (SwitchKeyRunner.FindRemoteAutomations(_scenes, device, def, gesture).Count > 0)
                    others.Add(RemoteGestureLabel(gesture));
            }
            key.SetBinding(label, count, others, mayBeGatewayLocal);
        }

        OnPropertyChanged(nameof(ShowRemoteGeekHint));
    }

    /// <summary>当前家里有没有中枢（独立中枢网关，或内置中枢的路由器）：
    /// 有它才可能存在「自动化极客版」里绑的本地自动化。</summary>
    private bool HomeHasHub => _allDevices.Any(d => d.CanOpenGeek);

    /// <summary>上次记过账的遥控设备 + 场景数，避免同一条缺口反复刷日志。</summary>
    private string _remoteGapLogged = "";

    /// <summary>上次记过手势缺口的遥控设备 + 手势位，避免同一台反复刷日志。</summary>
    private string _remoteGestureGapLogged = "";

    /// <summary>
    /// 手势缺口留一条日志：把这台设备在规格里声明的按键事件原样列出来。
    /// 用户说「双击长按点不了」时，凭这条就能判断是规格真没有，还是我们没认出来。
    /// </summary>
    private void LogRemoteGestureGap(MijiaDevice device)
    {
        if (device.RemoteGestureMask == 0b111) return;

        var signature = $"{device.Did}/{device.RemoteGestureMask:X}";
        if (signature == _remoteGestureGapLogged) return;
        _remoteGestureGapLogged = signature;

        var events = device.Spec?.Events is { Count: > 0 } list
            ? string.Join(" ", list.Select(e => $"event.{e.Siid}.{e.Eiid}({e.Name})"))
            : "没解析到事件";
        var supported = new[] { 0, 1, 2 }.Count(device.SupportsRemoteGesture);
        Log($"{device.Name}（{device.Model}）只认到 {supported} 种按键手势，规格事件：{events}");
    }

    /// <summary>
    /// 遥控类设备对一次账：云端自动化里触发源是这台设备、却没认到任何「键 × 手势」上的，逐条记进日志。
    /// 正常情况下一条都没有；有就说明要么这条是网关「自动化极客版」里的本地自动化（云端根本没有），
    /// 要么是它的触发写法我们没认出来——日志里能直接看到 key 与出参筛选。
    /// </summary>
    private void LogUnmatchedRemoteTriggers(MijiaDevice device)
    {
        if (_scenes.Count == 0 || !device.HasRemoteKeys) return;

        var did = device.TargetDid ?? device.Did;
        var matched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in device.RemoteKeys)
        {
            for (var gesture = 0; gesture <= 2; gesture++)
            {
                if (!device.SupportsRemoteGesture(gesture)) continue;
                foreach (var scene in SwitchKeyRunner.FindRemoteAutomations(_scenes, device, key, gesture))
                    matched.Add(scene.SceneId);
            }
        }

        var gaps = _scenes
            .Where(s => s.IsAutomation && !matched.Contains(s.SceneId))
            .Where(s => s.Triggers.Any(t =>
                string.Equals(t.Src, "device", StringComparison.Ordinal) &&
                MijiaScene.SameDid(t.DeviceDid, did)))
            .ToList();
        if (gaps.Count == 0) return;

        var signature = $"{did}/{_scenes.Count}/{gaps.Count}";
        if (signature == _remoteGapLogged) return;
        _remoteGapLogged = signature;

        var detail = string.Join("；", gaps.Take(5).Select(s =>
        {
            var keys = s.Triggers
                .Where(t => string.Equals(t.Src, "device", StringComparison.Ordinal))
                .Select(t =>
                {
                    var props = t.SubProps.Count == 0
                        ? ""
                        : "(" + string.Join(" ", t.SubProps.Select(p => $"{p.Siid}.{p.Piid}={p.Value}")) + ")";
                    return t.Key + props;
                });
            return $"{s.Name}[{string.Join(",", keys)}]";
        }));
        Log($"{device.Name}：云端有 {gaps.Count} 条自动化的触发源是这台设备，但没认到任何按键上：{detail}");
    }

    /// <summary>
    /// 按键区下面那句提醒：家里有中枢网关、且这一台有键在云端一条都没绑时显示。
    /// 极客版的自动化只在网关本地跑，云端列表里查不到，这里既看不到也执行不了。
    /// </summary>
    public bool ShowRemoteGeekHint =>
        DrawerDevice is { HasRemoteKeys: true } && HomeHasHub && DrawerRemoteKeys.Any(k => k.IsCloudUnbound);

    /// <summary>默认手势挑「绑得最多」的那个：用户只为双击建过自动化时，一打开就是双击。</summary>
    private int PickRemoteGesture(MijiaDevice device)
    {
        if (_scenes.Count == 0 || !device.HasRemoteKeys) return 0;

        var best = 0;
        var bestCount = 0;
        for (var gesture = 0; gesture <= 2; gesture++)
        {
            if (!device.SupportsRemoteGesture(gesture)) continue;
            var total = device.RemoteKeys.Sum(key =>
                SwitchKeyRunner.FindRemoteAutomations(_scenes, device, key, gesture).Count);
            if (total > bestCount)
            {
                bestCount = total;
                best = gesture;
            }
        }
        return best;
    }

    /// <summary>
    /// 点一颗虚拟键：按当前手势找出米家绑在这一键上的自动化，
    /// 本地判定状态条件后执行「执行」或「否则」分支（与无线按键同一条路）。
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task PressRemoteKeyAsync(RemoteKeyItem? key)
    {
        if (_client == null || key == null || DrawerDevice is not { } device || !device.HasRemoteKeys) return;
        if (key.Index < 0 || key.Index >= device.RemoteKeys.Count) return;
        if (key.IsBusy) return;
        if (!device.IsOnline)
        {
            Log($"{device.Name} 离线，按键不执行");
            key.Flash("设备离线");
            return;
        }

        key.IsBusy = true;
        key.Flash("执行中…", 0);
        try
        {
            var label = RemoteGestureLabel(RemoteGesture);
            var automations = SwitchKeyRunner.FindRemoteAutomations(
                _scenes, device, device.RemoteKeys[key.Index], RemoteGesture);
            if (automations.Count == 0)
            {
                // 家里有中枢网关时，这一键可能只是绑在网关「自动化极客版」里：别把话说死
                if (HomeHasHub)
                {
                    Log($"{device.Name} · {key.Name}：云端的自动化里没有绑「{label}」的" +
                        "（若绑在网关「自动化极客版」里，这里读不到也执行不了）");
                    key.Flash($"云端没绑「{label}」");
                }
                else
                {
                    Log($"{device.Name} · {key.Name}：米家里没有绑「{label}」的自动化");
                    key.Flash($"米家里没绑「{label}」");
                }
                return;
            }

            var result = await RunAutomationsAsync(device, $"{key.Name} · {label}", automations);
            key.Flash(result.Describe());
        }
        catch (Exception ex)
        {
            Log($"{device.Name} · {key.Name} 按键失败：{ex.Message}");
            key.Flash("执行失败，看日志");
        }
        finally
        {
            key.IsBusy = false;
            UpdateStats();
        }
    }

    // ===== 运行功率「查一下」：只报累计电量的设备（空调、浴霸），点一次算一次，不常驻刷新 =====

    /// <summary>查询出来的主读数（如「≈ 780 W」），没查过是空串。</summary>
    [ObservableProperty] private string _powerQueryText = "";

    /// <summary>读数后面那句说明：按哪一段算的、用了多少度。</summary>
    [ObservableProperty] private string _powerQueryDetail = "";

    /// <summary>查过之后才显示结果。</summary>
    [ObservableProperty] private bool _hasPowerQueryResult;

    [RelayCommand]
    private void QueryDevicePower()
    {
        var d = DrawerDevice;
        if (d == null || !d.HasEnergyCounter) return;

        var now = DateTime.Now;
        var ratio = EnergyScaleStore.RatioOf(d.TargetDid, EnergyStatsService.AppliedScaleOf(d));
        double? watts = null;
        var how = "";

        // 1) 正在运行且开得够久：本次开机的电量差 ÷ 开机时长，待机时间不参与
        if (d.IsOn && d.RunStartedAt is { } started && d.RunStartKwh is { } startKwh
            && d.EnergyKwh is { } nowKwh)
        {
            var hours = (now - started).TotalHours;
            if (hours >= MinPowerSpanHours && nowKwh > startKwh)
            {
                watts = (nowKwh - startKwh) / hours * 1000 * ratio;
                how = $"本次开 {SpanText(started, now)}，用电 {(nowKwh - startKwh) * ratio:0.00} 度";
            }
        }

        // 2) 已经关机：拿上一次完整运行段结算出来的值（还在运行但刚开机时不能拿旧值顶）
        if (watts == null && !d.IsOn && d.LastRunWatts is { } last && d.LastRunEnd is { } end
            && (now - end).TotalHours <= 12)
        {
            watts = last * ratio;
            how = $"上次运行 {SpanText(d.LastRunStart, end)}";
        }

        // 3) 兜底：本地历史里只取「整小时有用电增量」的时段折算，空转的小时整段丢掉
        if (watts == null && ActiveHourPower(d.TargetDid, now) is { } active)
        {
            watts = active.Watts * ratio;
            how = $"最近 24 小时的开机时段（{active.Hours} 个小时），用电 {active.Kwh * ratio:0.00} 度";
        }

        if (watts is not { } value)
        {
            PowerQueryText = "没有运行记录";
            PowerQueryDetail = "最近 24 小时没读到用电增量，可能是关机，或者云端还没回数据";
            HasPowerQueryResult = true;
            return;
        }

        PowerQueryText = $"≈ {WattsText(value)}";
        PowerQueryDetail = $"{how}；只算开机时段，不含待机与关机";
        HasPowerQueryResult = true;
    }

    /// <summary>
    /// 本地历史里最近 24 小时「整小时有用电增量」的时段折算：整小时都没用电的直接跳过，
    /// 关机与待机时间因此不进分母。计数器是批量上报的，逐小时取差值比 5 分钟窗口稳得多。
    /// </summary>
    private (double Watts, double Kwh, int Hours)? ActiveHourPower(string did, DateTime now)
    {
        var from = now.AddHours(-24);
        var buckets = new Dictionary<DateTime, (DateTime First, DateTime Last, double FirstKwh, double LastKwh)>();

        foreach (var p in _envHistory.Points)
        {
            if (p.Time < from || p.Time > now) continue;
            if (p.ByDevice is not { } map || !map.TryGetValue(did, out var reading)
                || reading.EnergyKwh is not { } kwh) continue;

            var hour = p.Time.Date.AddHours(p.Time.Hour);
            if (buckets.TryGetValue(hour, out var b))
                buckets[hour] = (b.First, p.Time, b.FirstKwh, kwh);
            else
                buckets[hour] = (p.Time, p.Time, kwh, kwh);
        }

        double totalKwh = 0, totalHours = 0;
        var runHours = 0;
        foreach (var b in buckets.Values)
        {
            var span = (b.Last - b.First).TotalHours;
            var delta = b.LastKwh - b.FirstKwh;
            if (span < 0.08 || delta <= 0) continue; // 采样太少或整小时没用电：这一段不算运行
            totalKwh += delta;
            totalHours += span;
            runHours++;
        }

        if (totalHours <= 0) return null;
        return (totalKwh / totalHours * 1000, totalKwh, runHours);
    }

    private static string WattsText(double watts) =>
        watts >= 1000 ? $"{watts / 1000:0.00} kW" : $"{watts:0} W";

    /// <summary>运行时长的短文案：不足 1 小时写分钟，超过写「X 小时 Y 分」。</summary>
    private static string SpanText(DateTime? from, DateTime? to)
    {
        if (from is not { } start || to is not { } end || end <= start) return "—";
        var span = end - start;
        if (span.TotalHours < 1) return $"{Math.Max(1, (int)span.TotalMinutes)} 分钟";
        return span.Minutes == 0 ? $"{span.Hours} 小时" : $"{span.Hours} 小时 {span.Minutes} 分";
    }

    /// <summary>自绘 OptionPicker 的房间项：Label / Value 都是房间名，选中值直接回写 DrawerRoom。</summary>
    public ObservableCollection<OptionItem> DrawerRoomOptions { get; } = new();

    /// <summary>编辑中的房间名（保存后才落盘）；和设备的当前房间可能暂时不同。</summary>
    [ObservableProperty] private string _drawerRoom = "未分配房间";

    /// <summary>编辑中的设备名（保存后才落盘）。</summary>
    [ObservableProperty] private string _drawerDeviceName = "";

    /// <summary>名称保存失败时的提示（为空表示没有错误）。</summary>
    [ObservableProperty] private string _drawerNameError = "";

    // 一改输入就把上次的错误提示收掉，别让红字一直挂在下面
    partial void OnDrawerDeviceNameChanged(string value) => ClearDrawerNameError();
    partial void OnDrawerRoomChanged(string value) => ClearDrawerNameError();

    private void ClearDrawerNameError()
    {
        if (DrawerNameError.Length > 0) DrawerNameError = "";
    }

    /// <summary>名称 / 房间编辑弹窗是否打开；抽屉和桌面分区共用同一份草稿。</summary>
    [ObservableProperty] private bool _isDrawerInfoPopupOpen;

    /// <summary>当前设备有没有本机改过名：决定「恢复默认名」是否露出。</summary>
    public bool HasCustomDrawerName
    {
        get
        {
            if (InfoDevice is not { } device) return false;
            // 拆出去的按键卡只看这一路自己有没有起过名，别把整台开关的改名算到按键头上
            if (device.IsChannelCard && device.ChannelCardChannel is { } channel)
                return AppSettingsStore.GetChannelName(device.TargetDid, channel.Siid).Length > 0;
            var key = string.IsNullOrEmpty(device.TargetDid) ? device.Did : device.TargetDid;
            return AppSettingsStore.TryGetDeviceName(key, out _);
        }
    }

    /// <summary>按键名上限：和灯具归类里那个按键编辑窗一致，比设备名短一点。</summary>
    private const int ChannelNameMaxLength = 16;

    /// <summary>编辑弹窗正在改的是不是拆出去的按键卡：标题、字数上限都按「这一个键」来。</summary>
    public bool InfoTargetIsChannelKey => InfoDevice?.IsChannelCard == true;

    public string InfoIconLabel => InfoTargetIsChannelKey ? "按键图标" : "设备图标";

    public string InfoNameLabel => InfoTargetIsChannelKey ? "按键名称" : "设备名称";

    public int InfoNameMaxLength => InfoTargetIsChannelKey ? ChannelNameMaxLength : 20;

    public string InfoNameWatermark => $"最多 {InfoNameMaxLength} 个字";

    /// <summary>弹窗正在编辑的设备：从抽屉打开时指向抽屉设备，从卡片右键打开时直接指向那张卡，不牵动抽屉。</summary>
    [ObservableProperty] private MijiaDevice? _infoDevice;

    partial void OnInfoDeviceChanged(MijiaDevice? value)
    {
        OnPropertyChanged(nameof(HasCustomDrawerName));
        OnPropertyChanged(nameof(InfoTargetIsChannelKey));
        OnPropertyChanged(nameof(InfoIconLabel));
        OnPropertyChanged(nameof(InfoNameLabel));
        OnPropertyChanged(nameof(InfoNameMaxLength));
        OnPropertyChanged(nameof(InfoNameWatermark));
    }

    /// <summary>弹窗里要显示的名字：拆出去的按键卡显示这一路的名字（本机命名或规格默认名），不是父设备名。</summary>
    private static string EditableNameOf(MijiaDevice device) =>
        device.IsChannelCard && device.ChannelCardChannel is { } channel
            ? channel.DisplayName
            : device.Name;

    /// <summary>底部「编辑」：打开名称 / 房间编辑弹窗。</summary>
    [RelayCommand]
    private void OpenDrawerInfoPopup()
    {
        if (DrawerDevice == null) return;
        InfoDevice = DrawerDevice;
        ResetDrawerNameEdit();
        IsDrawerInfoPopupOpen = true;
    }

    /// <summary>弹窗右上角关闭：丢掉草稿并收起。</summary>
    [RelayCommand]
    private void CloseDrawerInfoPopup()
    {
        ResetDrawerNameEdit();
        IsDrawerInfoPopupOpen = false;
    }

    /// <summary>把编辑框回填成设备当前的名字与房间（打开编辑 / 换设备 / 保存完都走这里）。</summary>
    private void ResetDrawerNameEdit()
    {
        DrawerDeviceName = InfoDevice is { } dev ? EditableNameOf(dev) : "";
        DrawerRoom = string.IsNullOrWhiteSpace(InfoDevice?.RoomName) ? "未分配房间" : InfoDevice.RoomName;
        DrawerNameError = "";
        OnPropertyChanged(nameof(HasCustomDrawerName));
    }

    /// <summary>保存设备名与房间：先按米家的规则校验，再一起落本机。</summary>
    [RelayCommand]
    private void SaveDrawerNames()
    {
        if (InfoDevice is not { } device) return;

        var name = (DrawerDeviceName ?? "").Trim();
        var nameError = ValidateDeviceDisplayName(device, name);
        if (nameError != null)
        {
            DrawerNameError = nameError;
            return;
        }

        var room = NormalizeRoomName(device, (DrawerRoom ?? "").Trim(), out var roomError);
        if (roomError != null)
        {
            DrawerNameError = roomError;
            return;
        }

        DrawerNameError = "";
        var key = DeviceKeyOf(device);
        var oldName = EditableNameOf(device);

        // 拆出去的按键卡：名字和房间都只写这一路（channelNames / channelRooms），
        // 整台开关和其他键的名字、房间一概不动
        if (device.IsChannelCard && device.ChannelCardChannel is { } cardChannel)
        {
            SaveChannelInfo(cardChannel, name, room);
            IsDrawerInfoPopupOpen = false;
            RefreshDrawerRoomOptions(device);
            return;
        }

        var renamed = false;
        if (!string.Equals(name, device.Name, StringComparison.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(device.CloudName)) device.CloudName = device.Name;
            AppSettingsStore.SetDeviceName(key, name);
            foreach (var d in _allDevices)
                if (SameDeviceKey(d, key)) d.SetDisplayName(name);
            renamed = true;
            // 单键开关 / 接通灯的单路设备：名字同步写回米家
            if (!device.IsGroup && !device.IsLight && device.IconKey != "light" && device.CanMarkAsLight && device.Channels.Count <= 1)
                QueueDeviceRenameToMijia(device, name, key);
        }

        var currentRoom = string.IsNullOrWhiteSpace(device.RoomName) ? "未分配房间" : device.RoomName;
        // 第三方设备默认落在「第三方」伪房间：选择里不出现「第三方」，按未分配房间显示；没改就不算换房间
        if (string.Equals(currentRoom, ThirdPartyProjection.ThirdPartyRoomName, StringComparison.Ordinal) &&
            string.Equals(room, "未分配房间", StringComparison.Ordinal))
            room = currentRoom;
        var roomChanged = !string.Equals(room, currentRoom, StringComparison.Ordinal);
        if (roomChanged)
        {
            AppSettingsStore.SetRoomOverride(key, room);
            foreach (var d in _allDevices)
                if (SameDeviceKey(d, key)) d.SetRoomName(room);
        }

        if (renamed || roomChanged)
        {
            RebuildVisibleDevices();
            ApplyFilter();
            RebuildRooms();
            RebuildHomeGroups();
            UpdateStats();
            SyncSceneGroups();
            RebuildAutomationMeta();
            RebuildAutomationGroups();
            _ = Task.Run(() => DeviceCacheStore.Save(_allDevices.ToList()));
            Log(renamed && roomChanged
                ? $"「{oldName}」已改名为「{name}」，房间改为「{room}」"
                : renamed
                    ? $"「{oldName}」已改名为「{name}」"
                    : $"「{device.Name}」的房间改为「{room}」");
        }

        // 保存后回填成新值（新房间也要立刻进候选），再收起编辑弹窗
        IsDrawerInfoPopupOpen = false;
        RefreshDrawerRoomOptions(device);
    }

    /// <summary>放弃这次改动：编辑框回到设备当前值，并收起编辑弹窗。</summary>
    [RelayCommand]
    private void CancelDrawerNames()
    {
        ResetDrawerNameEdit();
        IsDrawerInfoPopupOpen = false;
    }

    /// <summary>恢复米家下发的原始设备名（只清本机改名，不动米家）。</summary>
    [RelayCommand]
    private void RestoreDrawerDeviceName()
    {
        if (InfoDevice is not { } device) return;

        // 拆出去的按键卡：只清这一路的本机命名，整台开关的改名不受影响
        if (device.IsChannelCard && device.ChannelCardChannel is { } cardChannel)
        {
            AppSettingsStore.SetChannelName(device.TargetDid, cardChannel.Siid, "");
            foreach (var d in _allDevices)
            {
                if (!string.Equals(d.TargetDid, device.TargetDid, StringComparison.Ordinal)) continue;
                foreach (var ch in d.Channels)
                    if (ch.Siid == cardChannel.Siid && !string.IsNullOrEmpty(ch.CustomName))
                        ch.CustomName = "";
            }

            var fallbackKeyName = cardChannel.DisplayName;
            DrawerDeviceName = fallbackKeyName;
            DrawerNameError = "";
            OnPropertyChanged(nameof(HasCustomDrawerName));

            RebuildVisibleDevices();
            ApplyFilter();
            RebuildRooms();
            RebuildHomeGroups();
            UpdateStats();
            SyncSceneGroups();
            RebuildAutomationMeta();
            RebuildAutomationGroups();
            _ = Task.Run(() => DeviceCacheStore.Save(_allDevices.ToList()));
            Log($"「{fallbackKeyName}」已恢复默认按键名");
            return;
        }

        var key = DeviceKeyOf(device);
        AppSettingsStore.ClearDeviceName(key);

        var fallback = string.IsNullOrWhiteSpace(device.CloudName) ? device.Name : device.CloudName;
        foreach (var d in _allDevices)
            if (SameDeviceKey(d, key)) d.SetDisplayName(fallback);

        DrawerDeviceName = fallback;
        DrawerNameError = "";
        OnPropertyChanged(nameof(HasCustomDrawerName));

        RebuildVisibleDevices();
        ApplyFilter();
        RebuildRooms();
        RebuildHomeGroups();
        UpdateStats();
        SyncSceneGroups();
        RebuildAutomationMeta();
        RebuildAutomationGroups();
        _ = Task.Run(() => DeviceCacheStore.Save(_allDevices.ToList()));
        Log($"「{fallback}」已恢复米家原名");
    }

    /// <summary>设备归属键：多键子设备 / 影子卡都按父设备算，落地一次整组同步。</summary>
    private static string DeviceKeyOf(MijiaDevice device) =>
        string.IsNullOrEmpty(device.TargetDid) ? device.Did : device.TargetDid;

    private static bool SameDeviceKey(MijiaDevice device, string key) =>
        string.Equals(DeviceKeyOf(device), key, StringComparison.Ordinal);

    /// <summary>设备名规则按米家习惯：1–20 个字、不能换行、同家庭内不能与别的设备重名。</summary>
    private string? ValidateDeviceDisplayName(MijiaDevice device, string name)
    {
        // 拆出去的按键卡改的是「这一个键」：上限和按键编辑窗一致，也不跟别的设备比同名
        if (device.IsChannelCard && device.ChannelCardChannel is { } channel)
        {
            if (name.Length == 0) return "按键名称不能为空";
            if (name.Any(char.IsControl)) return "按键名称不能包含换行或控制字符";
            // 没改名就只改房间：米家默认键名可能本来就长，别卡住保存
            if (string.Equals(name, EditableNameOf(device).Trim(), StringComparison.Ordinal)) return null;
            if (TextLength(name) > ChannelNameMaxLength)
                return $"按键名称最多 {ChannelNameMaxLength} 个字";
            var siblings = device.ChannelCardParent is { } parent ? parent.Channels : device.Channels;
            foreach (var sibling in siblings)
            {
                if (sibling.Siid == channel.Siid) continue;
                if (string.Equals(sibling.DisplayName.Trim(), name, StringComparison.CurrentCultureIgnoreCase))
                    return $"这台开关里已经有叫「{sibling.DisplayName.Trim()}」的按键";
            }
            return null;
        }

        if (name.Length == 0) return "设备名称不能为空";
        if (name.Any(char.IsControl)) return "设备名称不能包含换行或控制字符";
        // 米家下发的原名可能本来就超过 20 字：只改房间、没动名字时要能直接保存
        var nameChanged = !string.Equals(name, device.Name.Trim(), StringComparison.Ordinal);
        if (nameChanged && TextLength(name) > 20)
            return "设备名称最多 20 个字";
        // 没改名就不查重：米家里本来就可能有多台同名设备，别因此连房间都改不了
        if (!nameChanged) return null;

        var key = DeviceKeyOf(device);
        foreach (var other in _allDevices)
        {
            // 影子卡、拆出去的按键卡和本机是同一台；不同家庭允许重名
            if (other.IsChannelCard || other.IsSplitChild) continue;
            if (SameDeviceKey(other, key)) continue;
            if (!SameHome(other, device)) continue;
            if (string.Equals(other.Name.Trim(), name, StringComparison.CurrentCultureIgnoreCase))
                return $"米家里已有同名设备「{other.Name.Trim()}」";
        }
        return null;
    }

    /// <summary>房间名规则：1–15 个字、不能重名；和已有房间同名时沿用已有写法，避免出现两个「书房」。</summary>
    private string NormalizeRoomName(MijiaDevice device, string input, out string? error)
    {
        error = null;
        var name = input.Trim();
        if (name.Length == 0) name = "未分配房间";
        if (name.Any(char.IsControl))
        {
            error = "房间名称不能包含换行或控制字符";
            return "";
        }
        if (TextLength(name) > 15 &&
            !string.Equals(name, device.RoomName.Trim(), StringComparison.Ordinal))
        {
            error = "房间名称最多 15 个字";
            return "";
        }
        if (string.Equals(name, "全部", StringComparison.CurrentCulture) ||
            string.Equals(name, "已隐藏", StringComparison.CurrentCulture) ||
            string.Equals(name, "全屋", StringComparison.CurrentCulture) ||
            string.Equals(name, ThirdPartyProjection.ThirdPartyRoomName, StringComparison.CurrentCulture))
        {
            error = $"「{name}」是内置视图名，换一个吧";
            return "";
        }

        foreach (var existing in CollectRoomNames(device))
            if (string.Equals(existing, name, StringComparison.CurrentCultureIgnoreCase))
                return existing;
        return name;
    }

    /// <summary>当前家庭已有的房间名：云端房间表 + 设备当前房间 + 本机归位出来过的房间。</summary>
    private List<string> CollectRoomNames(MijiaDevice device)
    {
        var names = new List<string>();
        if (SelectedHome != null && _client?.FindHome(SelectedHome.Id) is { } home)
            names.AddRange(home.Rooms.Select(r => r.Name));
        names.AddRange(_allDevices.Select(d => d.RoomName));
        names.AddRange(_cardDevices.Select(d => d.RoomName));
        names.AddRange(DrawerRoomOptions.Select(o => o.Label));
        names.Add("未分配房间");

        return names
            .Where(n => !string.IsNullOrWhiteSpace(n)
                && !string.Equals(n.Trim(), ThirdPartyProjection.ThirdPartyRoomName, StringComparison.Ordinal))
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>同家庭判断：缺 HomeId 的旧缓存不拦，避免升级后突然不能改名。</summary>
    private static bool SameHome(MijiaDevice a, MijiaDevice b) =>
        string.IsNullOrEmpty(a.HomeId) || string.IsNullOrEmpty(b.HomeId) ||
        string.Equals(a.HomeId, b.HomeId, StringComparison.Ordinal);

    /// <summary>按用户看到的字数算（emoji 之类不按两个 UTF-16 单元重复计数）。</summary>
    private static int TextLength(string text)
    {
        var count = 0;
        foreach (var _ in text.EnumerateRunes()) count++;
        return count;
    }

    // ===== 灯具归类：插座 / 通断器 / 智能开关接的是灯时，由用户自己标成灯具 =====

    /// <summary>灯具归类卡默认折叠（不进来看不到说明也占版面），点标题行才展开。</summary>
    [ObservableProperty] private bool _isDrawerLightMarkPanelOpen;

    [RelayCommand]
    private void ToggleDrawerLightMarkPanel() => IsDrawerLightMarkPanelOpen = !IsDrawerLightMarkPanelOpen;

    /// <summary>整台设备标成 / 取消一盏灯（没有通道、只有整机电源的插座、通断器）。</summary>
    [RelayCommand]
    private void ToggleDrawerLightMark()
    {
        var device = DrawerDevice;
        if (device == null || device.IsLight) return;
        SaveLightMarks(device);
    }

    /// <summary>多键墙开：把某一键标成 / 取消一盏灯。</summary>
    [RelayCommand]
    private void ToggleChannelLightMark(SwitchChannelState? channel)
    {
        if (channel?.Device is not { } device) return;
        // 无线 / 凌动按键的灯标跟随绑定关系：没绑设备统计不出亮没亮，绑了设备由绑定时的规则决定
        if (channel.IsWirelessKey)
        {
            Log(channel.IsBound
                ? $"{device.Name} · {channel.DisplayName} 的灯光统计跟随绑定设备"
                : $"{device.Name} · {channel.DisplayName} 还没有绑定真实设备");
            return;
        }
        SaveLightMarks(device);
    }

    /// <summary>多键墙开：一键全部标为灯具；已经全标过就一键全取消。</summary>
    [RelayCommand]
    private void ToggleAllChannelLightMarks()
    {
        var device = DrawerDevice;
        if (device == null || device.Channels.Count == 0) return;
        var markable = device.Channels.Where(c => !c.IsWirelessKey).ToList();
        if (markable.Count == 0) return;
        var mark = !markable.All(c => c.IsMarkedLight);
        foreach (var channel in markable)
            channel.IsMarkedLight = mark;
        SaveLightMarks(device);
    }

    /// <summary>落盘并刷新统计：全屋灯光、房间灯数、侧栏与首页横幅都按新标注重算。</summary>
    private void SaveLightMarks(MijiaDevice device)
    {
        // 多键子设备单独放到桌面 / 场景时也能打开详情：标注仍写回父设备这一路，拆合两种状态共用
        if (device.IsSplitChild &&
            _allDevices.FirstOrDefault(x => string.Equals(x.Did, device.TargetDid, StringComparison.Ordinal)) is { } parent)
        {
            var channel = parent.Channels.FirstOrDefault(c => c.Siid == device.ChannelSiid);
            if (channel != null)
            {
                var marked = device.Channels.Count > 0
                    ? device.Channels.Any(c => c.IsMarkedLight)
                    : device.IsMarkedLight;
                if (channel.IsMarkedLight != marked) channel.IsMarkedLight = marked;
                var beforeMarks = AppSettingsStore.GetLightMarks(parent.Did);
                AppSettingsStore.SetLightMarks(parent.Did, parent.CurrentLightMarks());
                parent.NotifyLightMarkChanged();
                device.NotifyLightMarkChanged();
                UpdateStats();
                QueueLightMarksPush(parent, beforeMarks);
                LightMarksChanged?.Invoke();
                return;
            }
        }

        var previous = AppSettingsStore.GetLightMarks(device.Did);
        AppSettingsStore.SetLightMarks(device.Did, device.CurrentLightMarks());
        device.NotifyLightMarkChanged();
        UpdateStats();
        QueueLightMarksPush(device, previous);
        LightMarksChanged?.Invoke();
    }

    /// <summary>
    /// 无线按键可以绑定一台能报开关状态的真实设备：灯、智能插座、单键通断器都行。
    /// 列表里只要「有可读的开关态」的设备，窗帘 / 摄像头 / 音箱 / 网关这些不参与。
    /// </summary>
    public IReadOnlyList<MijiaDevice> ChannelBindCandidates(SwitchChannelState? channel)
    {
        if (channel?.Device is not { } host) return Array.Empty<MijiaDevice>();
        var parentDid = host.TargetDid;
        if (string.IsNullOrEmpty(parentDid)) return Array.Empty<MijiaDevice>();

        return _allDevices
            .Where(d => !d.IsSplitChild)
            .Where(d => d.Channels.Count <= 1)
            .Where(d => d.IsLightLike || d.CanStandInForLight)
            .Where(d => !string.Equals(d.Did, parentDid, StringComparison.Ordinal))
            .Where(d => !string.Equals(d.TargetDid, parentDid, StringComparison.Ordinal))
            .OrderByDescending(d => d.IsLightLike)
            .ThenByDescending(d => d.IsGroup)
            .ThenBy(d => d.RoomName, StringComparer.CurrentCulture)
            .ThenBy(d => d.Name, StringComparer.CurrentCulture)
            .ToList();
    }

    /// <summary>
    /// 从这一路「单击」绑定的自动化里，推断它实际控制的那台灯 / 插座。
    /// 只认能报状态、能当灯算的设备；自动化里有多个目标或执行别的场景时，把能解析到的都带回来，
    /// 由界面决定「只有一个就直接绑定，多个就让用户挑」。
    /// </summary>
    public IReadOnlyList<MijiaDevice> FindKeyClickBindTargets(SwitchChannelState? channel)
    {
        if (channel?.Device is not { } host) return Array.Empty<MijiaDevice>();
        var parentDid = host.TargetDid;
        if (string.IsNullOrEmpty(parentDid)) return Array.Empty<MijiaDevice>();

        var parent = _allDevices.FirstOrDefault(d => string.Equals(d.Did, parentDid, StringComparison.Ordinal)) ?? host;
        var parentChannel = parent.Channels.FirstOrDefault(c => c.Siid == channel.Siid) ?? channel;
        var clickKey = SwitchKeyRunner.ClickKey(parent, parentChannel);
        if (clickKey is null) return Array.Empty<MijiaDevice>();

        var automations = SwitchKeyRunner.FindAutomations(_scenes, parent, clickKey);
        if (automations.Count == 0) return Array.Empty<MijiaDevice>();

        var dids = new HashSet<string>(StringComparer.Ordinal);
        CollectSceneTargets(automations, dids, new HashSet<string>(StringComparer.Ordinal), 0);

        var result = new List<MijiaDevice>();
        foreach (var did in dids)
        {
            var device = ResolveDevice(did);
            if (device is null || !IsBindableTarget(device, parentDid)) continue;
            if (result.Any(d => string.Equals(d.Did, device.Did, StringComparison.Ordinal))) continue;
            result.Add(device);
        }

        return result
            .OrderByDescending(d => d.IsLightLike)
            .ThenBy(d => d.Name, StringComparer.CurrentCulture)
            .ToList();
    }

    /// <summary>把自动化的「执行 / 否则」两支里的设备目标收成 did；遇到「执行场景」再往里钻一层。</summary>
    private void CollectSceneTargets(IEnumerable<MijiaScene> scenes, HashSet<string> dids,
        HashSet<string> visited, int depth)
    {
        if (depth > 3) return;
        foreach (var scene in scenes)
        {
            if (!scene.Enable) continue;
            if (!string.IsNullOrEmpty(scene.SceneId) && !visited.Add(scene.SceneId)) continue;
            CollectBranchTargets(scene.Action, dids, visited, depth);
            CollectBranchTargets(scene.ElseAction, dids, visited, depth);
        }
    }

    private void CollectBranchTargets(SceneActionGroup? group, HashSet<string> dids,
        HashSet<string> visited, int depth)
    {
        if (group is null) return;
        foreach (var action in group.Actions)
        {
            var nestedId = action.Payload?.SceneId;
            if (action.Type == 2 || !string.IsNullOrEmpty(nestedId))
            {
                if (!string.IsNullOrEmpty(nestedId) &&
                    _scenes.FirstOrDefault(s => string.Equals(s.SceneId, nestedId, StringComparison.Ordinal)) is { } nested)
                    CollectSceneTargets(new[] { nested }, dids, visited, depth + 1);
                continue;
            }

            // 设备组命令（全屋照明一类）把参与设备写在 filter_dids 里
            foreach (var did in action.FilterDids)
                if (!string.IsNullOrWhiteSpace(did)) dids.Add(did);

            // 有的自动化不写具体属性，只发一条 toggle；目标 did 同样能定位到设备
            if (string.Equals(action.Payload?.Command, "toggle", StringComparison.Ordinal) &&
                action.TargetDid is { } toggleDid)
                dids.Add(toggleDid);

            // 灯组动作：米家里「开一盏灯」常常就是一整组，载荷形态不固定，直接认目标设备
            if (action.TargetDid is { } groupDid &&
                ResolveDevice(groupDid) is { IsGroup: true } groupDevice &&
                groupDevice.IsLightLike)
                dids.Add(groupDid);

            foreach (var write in action.Writes)
            {
                var did = write.Did ?? action.TargetDid;
                if (string.IsNullOrWhiteSpace(did)) continue;
                var device = ResolveDevice(did);
                if (device is null) continue;

                // 整机开 / 关，灯的亮度 / 色温这类一定落到这盏灯上的写入；
                // 灯组不管写的是哪个属性都算——它就是这一键控的那盏（组）灯
                var isPower = write.Siid == device.PowerSiid && write.Piid == device.PowerPiid;
                var isLightProp = device.IsLightLike && write.Siid == 2 && write.Piid is 1 or 2 or 3;
                var isGroupLight = device.IsGroup && device.IsLightLike;
                if (isPower || isLightProp || isGroupLight) dids.Add(did);
            }
        }
    }

    /// <summary>
    /// did 对设备：灯组在部分自动化里只写数字 id，没带 group. 前缀，两种写法都认。
    /// </summary>
    private MijiaDevice? ResolveDevice(string did) =>
        _allDevices.FirstOrDefault(d => string.Equals(d.Did, did, StringComparison.Ordinal))
        ?? (did.StartsWith("group.", StringComparison.OrdinalIgnoreCase)
            ? null
            : _allDevices.FirstOrDefault(d =>
                d.IsGroup && string.Equals(d.Did, "group." + did, StringComparison.Ordinal)));

    private static bool IsBindableTarget(MijiaDevice device, string parentDid) =>
        !device.IsSplitChild
        && device.Channels.Count <= 1
        && (device.IsLightLike || device.CanStandInForLight)
        && !string.Equals(device.Did, parentDid, StringComparison.Ordinal)
        && !string.Equals(device.TargetDid, parentDid, StringComparison.Ordinal);

    /// <summary>
    /// 把某一路无线按键标注到一台真实设备（传 null = 取消标注）。
    /// 标注后卡片和全屋灯光都按被标注设备的亮灭走；被标设备本身已经是灯时不再重复计数。
    /// </summary>
    public void BindChannelLight(SwitchChannelState? channel, MijiaDevice? bound)
    {
        if (channel?.Device is not { } host || !channel.IsWirelessKey) return;
        var parentDid = host.TargetDid;
        if (string.IsNullOrEmpty(parentDid)) return;
        if (bound is not null &&
            string.Equals(bound.TargetDid, parentDid, StringComparison.Ordinal)) return;

        var parent = _allDevices.FirstOrDefault(d => string.Equals(d.Did, parentDid, StringComparison.Ordinal)) ?? host;
        AppSettingsStore.SetChannelBind(parentDid, channel.Siid, bound?.Did);

        // 按键绑了真实设备就是「这一键标注为灯」：卡片和全屋灯光都按那盏灯的状态走，
        // 灯数、房间灯数、一键全关里这一键也按一盏灯算，和首页看到的口径保持一致
        var mark = bound is not null;
        foreach (var d in _allDevices.Where(x => string.Equals(x.TargetDid, parentDid, StringComparison.Ordinal)))
        {
            foreach (var ch in d.Channels.Where(c => c.Siid == channel.Siid))
            {
                ch.RestoreBind(bound?.Did, bound);
                ch.IsMarkedLight = mark;
                ch.IsOn = bound?.IsOn == true;
                ch.NotifyBindChanged();
            }
        }

        AppSettingsStore.SetLightMarks(parent.Did, parent.CurrentLightMarks());
        parent.SyncOnFromChannels();
        parent.NotifyLightMarkChanged();

        foreach (var card in _cardDevices.Where(c => c.IsChannelCard &&
                     string.Equals(c.ChannelCardParent?.Did, parent.Did, StringComparison.Ordinal) &&
                     c.ChannelCardChannel?.Siid == channel.Siid))
            card.SyncChannelCard();

        UpdateStats();
        RebuildHomeGroups();
        ApplyFilter();
        Log(bound is null
            ? $"{parent.Name} · {channel.DisplayName} 已取消标注"
            : $"{parent.Name} · {channel.DisplayName} 标注为灯「{bound.Name}」");
    }

    /// <summary>
    /// 保存多键开关某一路的名字和房间。名字 / 房间都只写 app.json，不动米家；
    /// 父设备详情里的按键行、按键墙和拆出去的独立卡片都读同一份，改一处到处同步。
    /// </summary>
    public void SaveChannelInfo(SwitchChannelState? channel, string? name, string? room)
    {
        if (channel?.Device is not { } device) return;
        if (channel.Siid <= 0) return;
        var did = device.TargetDid;
        if (string.IsNullOrEmpty(did)) return;

        var oldName = channel.DisplayName;
        var oldRoom = GetChannelRoomName(channel);

        var trimmed = (name ?? "").Trim();
        if (trimmed.Length > 16) trimmed = trimmed[..16];
        AppSettingsStore.SetChannelName(did, channel.Siid, trimmed);

        // 同一个键在父卡和子卡上各有一个通道实例，两边的展示名一起换
        foreach (var d in _allDevices)
        {
            if (!string.Equals(d.TargetDid, did, StringComparison.Ordinal)) continue;
            foreach (var ch in d.Channels)
                if (ch.Siid == channel.Siid && !string.Equals(ch.CustomName, trimmed, StringComparison.Ordinal))
                    ch.CustomName = trimmed;
        }

        ApplyChannelRoom(channel, room);

        // 卡片标题、排序、房间分组与搜索都跟着名字 / 房间走
        RebuildVisibleDevices();
        ApplyFilter();
        RebuildRooms();
        RebuildHomeGroups();
        UpdateStats();
        SyncSceneGroups();
        RebuildAutomationMeta();
        RebuildAutomationGroups();

        var newName = channel.DisplayName;
        var newRoom = GetChannelRoomName(channel);
        var renamed = !string.Equals(oldName, newName, StringComparison.Ordinal);
        var moved = !string.Equals(oldRoom, newRoom, StringComparison.Ordinal);
        if (renamed && trimmed.Length > 0)
            QueueChannelRenameToMijia(did, channel.Siid, device.Name, trimmed);
        if (renamed && moved)
            Log($"{device.Name} · 按键已改名为「{newName}」，房间改为「{newRoom}」");
        else if (renamed)
            Log(string.IsNullOrEmpty(trimmed)
                ? $"{device.Name} · {channel.Label} 已恢复默认名"
                : $"{device.Name} · 按键已命名为「{newName}」");
        else if (moved)
            Log($"{device.Name} · {newName} 的房间改为「{newRoom}」");
    }

    /// <summary>按键编辑窗的房间候选：当前家庭所有房间 + 未分配房间，交给同一个自绘下拉。</summary>
    public List<OptionItem> GetChannelRoomOptions(SwitchChannelState? channel)
    {
        if (channel?.Device is not { } device)
            return new List<OptionItem> { new() { Label = "未分配房间", Value = "未分配房间" } };

        var names = CollectRoomNames(device)
            .OrderBy(n => n == "未分配房间" ? 1 : 0)
            .ThenBy(n => n, StringComparer.CurrentCulture)
            .ToList();
        var current = GetChannelRoomName(channel);
        if (string.Equals(current, ThirdPartyProjection.ThirdPartyRoomName, StringComparison.Ordinal))
            current = "未分配房间";
        if (!string.IsNullOrWhiteSpace(current) &&
            !names.Contains(current, StringComparer.CurrentCultureIgnoreCase))
            names.Insert(0, current);

        return names.Select(n => new OptionItem { Label = n, Value = n }).ToList();
    }

    /// <summary>这一路当前实际归到的房间：本机单独设过优先，其次米家给这一路分的房间，再跟随父设备。</summary>
    public string GetChannelRoomName(SwitchChannelState? channel)
    {
        if (channel is null) return "";
        var room = channel.RoomName;
        return string.IsNullOrWhiteSpace(room) ? "未分配房间" : room;
    }

    /// <summary>
    /// 只改一路的房间：选回这一路的默认房间（米家分配 / 父设备）就清掉本机覆盖，
    /// 以后继续跟着米家走；不同才写入 channelRooms。父卡按键行、拆出去的卡片都同步刷新。
    /// </summary>
    private void ApplyChannelRoom(SwitchChannelState channel, string? room)
    {
        var parent = channel.Device?.ChannelCardParent ?? channel.Device;
        if (parent is null) return;

        var value = (room ?? "").Trim();
        if (value.Length > 15) value = value[..15];
        // 选回这一路的默认房间（米家分配 / 父设备）就清掉本机覆盖，以后继续跟着米家走
        var followDefault = value.Length == 0 ||
                            string.Equals(value, channel.DefaultRoom, StringComparison.Ordinal);
        var effective = followDefault ? channel.DefaultRoom : value;

        AppSettingsStore.SetChannelRoom(parent.TargetDid, channel.Siid, followDefault ? null : value);

        foreach (var d in _allDevices)
        {
            if (!string.Equals(d.TargetDid, parent.TargetDid, StringComparison.Ordinal)) continue;
            foreach (var ch in d.Channels)
                if (ch.Siid == channel.Siid) ch.NotifyRoomChanged();
        }

        foreach (var d in _cardDevices)
            if (d.IsChannelCard &&
                ReferenceEquals(d.ChannelCardParent, parent) &&
                d.ChannelCardChannel?.Siid == channel.Siid)
                d.SetRoomName(effective);

        RebuildAutomationMeta();
        RebuildAutomationGroups();
    }

    /// <summary>刷新房间候选：当前家庭的房间全列出来（哪怕还没设备），再加未分配房间。
    /// 同时把编辑框回填成设备当前值，打开详情 / 换设备时不会残留上一台的内容。</summary>
    private void RefreshDrawerRoomOptions(MijiaDevice device)
    {
        var ordered = CollectRoomNames(device)
            .OrderBy(n => n == "未分配房间" ? 1 : 0)
            .ThenBy(n => n, StringComparer.CurrentCulture)
            .ToList();
        // 设备当前房间不在列表里（例如共享设备 / 别的家庭的房间名）也要能显示
        var current = string.IsNullOrWhiteSpace(device.RoomName) ? "未分配房间" : device.RoomName;
        // 「第三方」伪房间不出现在房间选择里：第三方设备未归位时按未分配房间显示
        if (string.Equals(current, ThirdPartyProjection.ThirdPartyRoomName, StringComparison.Ordinal))
            current = "未分配房间";
        if (!string.IsNullOrWhiteSpace(current) &&
            !ordered.Contains(current, StringComparer.CurrentCultureIgnoreCase))
            ordered.Insert(0, current);

        DrawerRoomOptions.Clear();
        foreach (var n in ordered)
        {
            DrawerRoomOptions.Add(new OptionItem { Label = n, Value = n });
        }
        DrawerDeviceName = EditableNameOf(device);
        DrawerRoom = current;
        DrawerNameError = "";
        OnPropertyChanged(nameof(HasCustomDrawerName));
    }

    /// <summary>读数卡下方的说明，带上类型名，提示改动对同类设备一起生效。</summary>
    [ObservableProperty] private string _metricTilesHint = "";

    /// <summary>说明文字的悬停提示：改动对哪一类设备一起生效。</summary>
    [ObservableProperty] private string _metricTilesHintTip = "";

    /// <summary>抽屉「智能场景」：默认折叠，点标题展开（与高级设置同一套开合交互）。</summary>
    [ObservableProperty] private bool _isSmartSceneExpanded;

/// <summary>「协议能力（调试）」：默认折叠。扫地机看能力位、涂鸦看功能点表，换型号时对照用。</summary>
    [ObservableProperty] private bool _isProtocolDebugExpanded;

    /// <summary>
    /// 「正在下发…」提示的显示开关。直接跟着 IsBusy 走会一闪而过（快回包几百毫秒就没了），
    /// 所以按耗时决定露不露：见 <see cref="SendWithSendingHintAsync"/>。
    /// </summary>
    [ObservableProperty] private bool _isVacuumSendingShown;

    /// <summary>命令超过这个时长还没回包，才把「正在下发」露出来：快操作根本不该闪一下。</summary>
    private const int VacuumSendingShowDelayMs = 400;

    /// <summary>提示一旦露面，至少停留这么久再收：刚看清就消失同样难受。</summary>
    private const int VacuumSendingMinShowMs = 500;

    /// <summary>下发序号：只让最新一次下发决定提示的收放，避免两次连点互相踩。</summary>
    private int _vacuumSendingSeq;

    /// <summary>滑杆防抖提交定时器（每个属性一份）。</summary>
    private readonly Dictionary<SpecPropVm, IDisposable> _specCommitTimers = new();

    /// <summary>
    /// 详情从哪一层点进来的：灯组里点开组内单灯会把组压一层，返回时原样退回组详情。
    /// 只记设备本身，打开时整套状态照常重算，不缓存任何界面。
    /// </summary>
    private readonly List<MijiaDevice> _drawerBackStack = new();

    /// <summary>详情里有上一层可退（目前只有「灯组 → 组内单灯」这一种）。</summary>
    public bool CanDrawerGoBack => _drawerBackStack.Count > 0;

    /// <summary>返回胶囊的悬停提示：上一层那台设备的名称。</summary>
    public string DrawerBackTip =>
        _drawerBackStack.Count > 0 ? $"返回「{_drawerBackStack[^1].Name}」" : "返回上一台设备";

    private void RaiseDrawerBackState()
    {
        OnPropertyChanged(nameof(CanDrawerGoBack));
        OnPropertyChanged(nameof(DrawerBackTip));
    }

    [RelayCommand]
    private void OpenDrawer(MijiaDevice? device)
    {
        // 按键卡点开的是父设备的详情：整台键位、命名、房间都在同一页里
        if (device?.ChannelCardParent is { } cardParent) device = cardParent;
        if (device == null) return;
        // 直接点开永远是新的一层：之前压着的来路全部作废
        _drawerBackStack.Clear();
        // 从「全屋灯光」这类清单里点进来：关详情只退回清单，清单本身要留着
        _drawerFromStatList = IsStatListOpen;
        OpenDrawerCore(device);
        RaiseDrawerBackState();
    }

    /// <summary>
    /// 灯组详情里点开组内一台灯：先把灯组压进返回栈，再按正常流程打开这台灯的详情；
    /// 关闭 / 遮罩 / Esc 都先退回灯组，而不是把整套详情一起关掉。
    /// </summary>
    [RelayCommand]
    private void OpenGroupMember(MijiaDevice? member)
    {
        if (member == null || DrawerDevice is not { IsGroup: true } group) return;
        if (ReferenceEquals(member, group)) return;
        _drawerBackStack.Add(group);
        OpenDrawerCore(member);
        RaiseDrawerBackState();
    }

    [RelayCommand]
    private void DrawerBack()
    {
        if (_drawerBackStack.Count == 0) return;
        var previous = _drawerBackStack[^1];
        _drawerBackStack.RemoveAt(_drawerBackStack.Count - 1);
        OpenDrawerCore(previous);
        RaiseDrawerBackState();
    }

    /// <summary>详情页的公共打开流程：返回栈由调用方维护，这里只管把这一台完整铺开。</summary>
    private void OpenDrawerCore(MijiaDevice device)
    {
        // 换设备时先把上一台的画面停掉：解码线程和画面源都只服务一台摄像机
        if (IsCameraLive) StopCameraLiveCore("已停止内置画面");
        DrawerDevice = device;
        InfoDevice = device;
        IsDrawerOpen = true;
        // 旋钮 / 遥控：手势回到这台设备的默认（绑得最多的那种）；用户这次再自己挑
        _remoteGesturePicked = false;
        RemoteGesture = device.HasRemoteKeys ? PickRemoteGesture(device) : 0;
        // 摄像头抽屉：先读一次电源状态，「这台电脑在用电池」的提示不必等点了播放才出现
        if (device.IsCamera) RefreshHostPower();
        // 方向键的按键行按这一台自己的选择来：没选过就按型号默认（不认识的型号默认关，用户可自己开）
        Ptz.Configure(device);
        // 换设备后先清掉上一台的功率查询结果，免得张冠李戴
        HasPowerQueryResult = false;
        PowerQueryText = "";
        PowerQueryDetail = "";
        RefreshDrawerRoomOptions(device);
        // 换设备后名称 / 房间弹窗回到收起态，不继承上一台展开的样子
        IsDrawerInfoPopupOpen = false;
        // 灯具归类：这台已经按每一路拆成独立卡片时默认展开，少点一次；其他设备仍回到折叠
        IsDrawerLightMarkPanelOpen = CanSplitIntoChannelCards(device) && IsSplitOnScreen(device);
        // 每次打开都回到默认折叠，不继承上一台设备的展开态
        IsSmartSceneExpanded = false;
        BuildSpecPanel(device);

        // 自动化极客版：独立网关立刻露出，内置中枢的路由器要先探 8086 端口
        PrepareHubGeek(device);

        AttachDrawerDetail(device);
        UpdateDrawerScenes();
        // 灯组：把组内每一台灯摊在详情底部，能单独点进去看
        RefreshDrawerGroupMembers();
        // 米家里的按键名可能刚改过：每次打开都按最新清单对一次，不用等下一轮设备刷新
        RefreshChannelNamesFromCloud(device);
        // 顺手和米家「标为灯」对一次（有节流），米家 App 里刚改的标注能直接跟上
        QueueLightSyncFromCloud();
    }

    /// <summary>灯组详情底部的组内设备：组卡只反映整组，拆开列出每台灯才能单独点进去。</summary>
    public ObservableCollection<MijiaDevice> DrawerGroupMembers { get; } = new();

    [ObservableProperty] private bool _hasDrawerGroupMembers;

    /// <summary>标题右侧的台数，和清单同一个口径；组里有掉线的顺手点名几台。</summary>
    public string DrawerGroupMembersSummary
    {
        get
        {
            if (DrawerGroupMembers.Count == 0) return "";
            var offline = DrawerGroupMembers.Count(m => !m.IsOnline);
            return offline > 0 ? $"{DrawerGroupMembers.Count} 台 · {offline} 台离线" : $"{DrawerGroupMembers.Count} 台";
        }
    }

    /// <summary>
    /// 按当前详情设备重建组内清单：只留真在设备表里的成员（云端成员表常带已解绑的旧 did），
    /// 多键开关拆出来的按键行不算一台独立设备，跳过。
    /// 实例与顺序都没变时不重建，避免每轮打开 / 刷新都让行重新绑定。
    /// </summary>
    private void RefreshDrawerGroupMembers()
    {
        var members = new List<MijiaDevice>();
        if (DrawerDevice is { IsGroup: true } group && group.GroupMembers.Count > 0)
        {
            var byDid = new Dictionary<string, MijiaDevice>(_allDevices.Count, StringComparer.Ordinal);
            foreach (var d in _allDevices)
                if (!string.IsNullOrEmpty(d.Did)) byDid[d.Did] = d;

            foreach (var did in group.GroupMembers)
            {
                if (string.IsNullOrEmpty(did)) continue;
                if (!byDid.TryGetValue(did, out var member)) continue;
                if (member.IsSplitChild || member.IsGroup || IsDeletedDevice(member)) continue;
                // 只在本轮清单里去重；不能拿上一次的 DrawerGroupMembers 判重——
                // 同一个组连开两次时会把成员全跳过、清空成「没有组内设备」，下次又出来
                if (members.Contains(member)) continue;
                members.Add(member);
            }
        }

        if (!DrawerGroupMembers.SequenceEqual(members))
        {
            DrawerGroupMembers.Clear();
            foreach (var m in members) DrawerGroupMembers.Add(m);
        }

        HasDrawerGroupMembers = DrawerGroupMembers.Count > 0;
        OnPropertyChanged(nameof(DrawerGroupMembersSummary));
    }

    /// <summary>本次运行里「按名称」拉清单的那条请求：连开几台开关时共用一趟，不重复打接口。</summary>
    private Task<List<MijiaDevice>>? _channelNameRefreshTask;
    private string _channelNameRefreshHomeId = "";

    /// <summary>
    /// 打开详情时按云端最新的设备清单对一次键名：米家把改过的键名存在 .sN 子设备名里，
    /// 只在设备列表刷新时取会慢一拍。切到别的家庭 / 没有登录时直接跳过，失败保持原样。
    /// </summary>
    private void RefreshChannelNamesFromCloud(MijiaDevice device)
    {
        if (_client is not { } client) return;
        // 只有带按键的设备需要这份名字：普通灯 / 插座没有子设备键名
        if (!device.IsSwitchDevice && device.CategoryName != "switch" && device.Channels.Count == 0 &&
            !device.IsSplitChild) return;
        if (SelectedHome is not { } home) return;

        if (_channelNameRefreshTask is { IsCompleted: false } running && _channelNameRefreshHomeId == home.Id)
        {
            _ = ApplyChannelRefreshAsync(running);
            return;
        }

        // 云端家庭列表里已经没有这个家庭（切家 / 强刷还没回来）就跳过，下一次打开详情再对
        if (client.FindHome(home.Id) is not { } homeModel) return;

        var task = client.GetDevicesAsync(homeModel);
        _channelNameRefreshTask = task;
        _channelNameRefreshHomeId = home.Id;
        _ = ApplyChannelRefreshAsync(task);
    }

    /// <summary>清单回来后只对名字：云端原名、每路键名一起对齐，不动在线位、开关态和别的字段。</summary>
    private async Task ApplyChannelRefreshAsync(Task<List<MijiaDevice>> task)
    {
        List<MijiaDevice> fresh;
        try
        {
            fresh = await task;
        }
        catch (Exception ex)
        {
            Log($"刷新按键名失败：{ex.Message}");
            return;
        }

        // 子设备的 did 还没拆过：ChannelSiid / TargetDid 只在 ParseDid 里填，
        // 不先走一遍这一步，按父设备归组会得到空表，名字永远贴不上去
        foreach (var d in fresh) d.ApplyLegacyDefaults();

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var byDid = new Dictionary<string, MijiaDevice>(StringComparer.Ordinal);
            foreach (var d in _allDevices)
                if (!string.IsNullOrEmpty(d.Did)) byDid[d.Did] = d;

            // 云端原名先对齐：拆出来的按键卡和父卡标题都按它显示，本机改过名的仍用本机名
            foreach (var next in fresh)
            {
                if (string.IsNullOrEmpty(next.Did)) continue;
                if (!byDid.TryGetValue(next.Did, out var current)) continue;
                if (!string.IsNullOrWhiteSpace(next.Name) &&
                    !string.Equals(current.CloudName, next.Name, StringComparison.Ordinal))
                    current.CloudName = next.Name;
            }
            ApplyNameOverrides(_allDevices);

            // 每台开关的每一路键名（.sN 子设备名）贴回去
            var childrenByParent = fresh
                .Where(d => d.ChannelSiid > 0)
                .GroupBy(d => d.TargetDid, StringComparer.Ordinal)
                .ToList();
            var renamed = 0;
            foreach (var group in childrenByParent)
            {
                if (!byDid.TryGetValue(group.Key, out var parent)) continue;
                if (parent.ApplyChildChannelNames(group.ToList())) renamed++;
            }
            if (renamed > 0) Log($"已按米家最新名称刷新 {renamed} 台开关的按键名");
        });
    }

    /// <summary>
    /// 设备卡右键「更改设备信息」：只把这张卡设为弹窗编辑目标，直接开名称 / 房间 / 图标弹窗；
    /// 不再顺手打开右侧详情栏。按键独立卡保留自身，房间只改这一路。
    /// </summary>
    [RelayCommand]
    private void EditCardDeviceInfo(MijiaDevice? device)
    {
        if (device == null) return;
        InfoDevice = device;
        RefreshDrawerRoomOptions(device);
        IsDrawerInfoPopupOpen = true;
    }

    /// <summary>抽屉关闭时释放面板 VM 与拖拽/确认定时器，避免后台轮询继续写隐藏控件。</summary>
    private void ClearSpecPanel()
    {
        // 取消对详情设备的 PropertyChanged 订阅，避免抽屉反复打开/关闭时累积事件处理器
        if (_detailDevice is { } detailDev && _detailHandler is { } handler)
        {
            // 动画时长是本地偏好：抽屉关得快时，别把还在防抖里的最后一次改动丢掉
            if (_curtainTravelTimer is not null && detailDev.IsCurtainLike)
                AppSettingsStore.SetCurtainTravelSeconds(detailDev.Did, detailDev.CurtainTravelSeconds);
            detailDev.PropertyChanged -= handler;
            detailDev.AcTargetTempSink = null;
            detailDev.BathTargetTempSink = null;
            _detailDevice = null;
            _detailHandler = null;
        }
        foreach (var timer in _specCommitTimers.Values) timer.Dispose();
        _specCommitTimers.Clear();
        _fanCommitTimer?.Dispose();
        _fanCommitTimer = null;
        _fanSpeedCommitTimer?.Dispose();
        _fanSpeedCommitTimer = null;
        _curtainTargetTimer?.Dispose();
        _curtainTargetTimer = null;
        _curtainTravelTimer?.Dispose();
        _curtainTravelTimer = null;
        DrawerSpecAdvancedGroups.Clear();
        DrawerSpecAdvancedActions.Clear();
        DrawerActionGroups.Clear();
        DrawerFeaturedAction = null;
        DrawerPrimarySlot1 = null;
        DrawerPrimarySlot2 = null;
        DrawerOtherConsumables.Clear();
        DrawerBatteryConsumable = null;
        DrawerMetricTiles.Clear();
        DrawerRemoteKeys.Clear();
        HasAdvancedPanel = false;
        AdvancedPanelTitle = "高级设置";
        DrawerAiPanelActive = false;
        ShowDrawerAiPrompt = false;
        HasAdvancedActions = false;
        HasDrawerMetricTiles = false;
        // 详情收起时气泡一定也跟着没了：状态留在「开着」会挡住下一次点外面
        if (IsDrawerPopoverOpen) SetDrawerPopoverOpen(false);
        DrawerSpecActionColumns = 3;
        IsAdvancedExpanded = false;
        IsSmartSceneExpanded = false;
        // 调试区收起：下次点开别的设备时不该继承上一台的展开状态
        IsProtocolDebugExpanded = false;
        // 下发提示也一并收掉：抽屉都关了，转圈还挂着就成了幽灵提示
        IsVacuumSendingShown = false;
    }

    /// <summary>
    /// 开关命令在卡片和抽屉里共用同一个实例。Avalonia 的 Button 会按 Command.CanExecute
    /// 决定自身可用性，异步命令执行期间默认 CanExecute 为 false，会让所有绑定该命令的
    /// 开关一起变灰闪一下；所以这里允许并发。
    /// 卡片 ToggleButton 的 TwoWay 绑定会先把 IsOn 翻好：连点时后一次点击不丢弃，
    /// 正在跑的循环会按最新 IsOn 再补发一次，最终状态以最后一次点击为准。
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleDeviceAsync(MijiaDevice? device)
    {
        if (_client == null || device == null) return;

        // 按键独立卡：翻的就是父设备的这一路，走和详情抽屉里同一套逐路下发
        if (device.ChannelCardChannel is { } cardChannel)
        {
            cardChannel.IsOn = device.IsOn;
            if (cardChannel.IsBusy) return;
            await ToggleChannelAsync(cardChannel);
            return;
        }

        if (!device.IsOnline && !(device.Channels.Count == 1 && device.Channels[0].IsBound))
        {
            Log($"{device.Name} 离线，指令未下发");
            device.IsOn = !device.IsOn;
            return;
        }
        device.PendingUntilMs = Environment.TickCount64 + SuppressMs;

        // 多键面板上有按键标成了灯：卡片那颗灯泡开关只切标为灯的几路，普通键不动
        if (device.Channels.Count > 1 && device.HasMarkedChannels)
        {
            var target = device.CardPowerChecked;
            device.IsBusy = true;
            try
            {
                foreach (var channel in device.Channels
                             .Where(c => c.IsMarkedLight && (!c.IsWirelessKey || c.IsBound)).ToList())
                {
                    // 先把最新目标态写上：正在下发的那一路跑完会按最新目标态补发
                    channel.IsOn = target;
                    if (channel.IsBusy) continue;
                    await ToggleChannelAsync(channel);
                }
            }
            finally
            {
                device.SyncOnFromChannels();
                device.IsBusy = false;
                device.SyncCardPowerChecked();
                UpdateStats();
            }
            return;
        }
        // 一键设备也走逐路下发：无线 / 凌动按键不能直接写 on，要按「点一下」处理
        if (device.Channels.Count == 1)
        {
            var channel = device.Channels[0];
            channel.IsOn = device.IsOn;
            if (channel.IsBusy) return;
            device.IsBusy = true;
            try
            {
                await ToggleChannelAsync(channel);
            }
            finally
            {
                device.IsBusy = false;
            }
            return;
        }
        // 整机电源：点击后开关先保持原状态并转圈（加载态），设备回读确认后再落到真实状态。
        // 确认期间的再点按防抖忽略：不排队、不补发，开关拨回正在显示的状态。
        var want = device.IsOn; // 卡片 / 开关的 TwoWay 绑定已先把开关翻到目标态
        if (device.PowerSending)
        {
            if (device.IsOn != device.PowerDisplayOn)
            {
                device.IsOn = device.PowerDisplayOn;
                device.SyncCardPowerChecked();
            }
            return;
        }
        var shown = !want;
        device.PowerDisplayOn = shown;
        device.IsOn = shown;
        device.SyncCardPowerChecked();
        device.PowerSending = true;
        device.IsBusy = true;
        device.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            var confirmed = await SendPowerAndConfirmAsync(device, want);
            device.IsOn = confirmed;
            device.SyncCardPowerChecked();
        }
        finally
        {
            device.PowerSending = false;
            device.IsBusy = false;
            UpdateStats();
        }

        // 第三方家电开关走局域网异步回包：状态卡与列表跟着这一拍刷新
        if (device.IsThirdParty && (device.HasAppliancePanel || device.IsMideaWaterHeater))
            await RefreshStatesAsync(includeMetrics: false);

        // 在抽屉里把另一台空调打开了：桌面空调卡若正盯着一台没开的，就跟着切到这台
        if (device.IsAc) FollowRunningAc(device);
    }

    /// <summary>
    /// 按目标态下发整机电源并回读确认，返回设备最终的真实状态（一直读不到时按已送达的目标态）。
    /// 第三方云端品牌（涂鸦等）读回还是旧值会按目标态再补发几次；美的走局域网，控制回包到了就算送达，只等设备状态跟上。
    /// </summary>
    private async Task<bool> SendPowerAndConfirmAsync(MijiaDevice device, bool target)
    {
        try
        {
            await SendDevicePowerAsync(device, target);
            Log($"{device.Name} → {(target ? "开" : "关")}");
        }
        catch (Exception ex)
        {
            Log($"控制失败：{ex.Message}");
            // 没等到回包不等于设备没执行（刚通电时回包可能超时）：回读一次真实状态再落定
            var after = device.IsThirdParty && device.HasPower
                ? await ReadPowerStateAsync(device, device.PowerSiid, device.PowerPiid)
                : null;
            return after ?? device.PowerDisplayOn;
        }

        if (!device.IsThirdParty || !device.HasPower || device.IsCurtainLike || device.HasActionPower)
            return target;

        var resendAllowed = device.ThirdPartyBrand != "美的";
        var resends = 0;
        var deadline = Environment.TickCount64 + ThirdPartyConfirmMs;
        bool? reported = null;
        while (true)
        {
            await Task.Delay(ThirdPartyConfirmPollMs);
            device.PendingUntilMs = Environment.TickCount64 + SuppressMs;
            reported = await ReadPowerStateAsync(device, device.PowerSiid, device.PowerPiid);
            if (reported == target) break;
            if (Environment.TickCount64 >= deadline) break;
            if (reported == null) continue;
            if (!resendAllowed || resends >= ThirdPartySettleMaxResends) continue;
            resends++;
            try
            {
                await SendDevicePowerAsync(device, target);
            }
            catch (Exception ex)
            {
                // 补发失败不打断确认：继续回读，最终以设备报回来的状态为准
                Log($"补发失败：{ex.Message}");
            }
        }
        // 以设备实际报回来的为准；一直读不到就按已送达的目标态
        return reported ?? target;
    }

    /// <summary>按目标状态下发一台设备的整机电源（窗帘 / 红外动作 / 普通属性三种写法）。</summary>
    private async Task SendDevicePowerAsync(MijiaDevice device, bool target)
    {
        if (_client == null) return;

        if (device.IsCurtainLike)
        {
            if (device.CurtainSchema is { IsMultiMotor: true } multi)
            {
                // 有总控时总控自己会带动两条；没有总控就逐条下发，卡片开关才是「整台」
                var motor = target ? MijiaClient.CurtainOpen : MijiaClient.CurtainClose;
                var targets = multi.HasPrimary
                    ? multi.Channels.Where(c => c.IsPrimary).ToList()
                    : multi.Channels.ToList();
                foreach (var ch in targets)
                    await _client.SetCurtainMotorAsync(device.TargetDid, motor, ch);
            }
            else
            {
                await _client.SetCurtainAsync(device.TargetDid, target, device.CurtainSchema);
            }
        }
        else if (device.HasActionPower)
        {
            // 红外遥控器类：没有可写 on，按目标状态跑开机 / 关机动作
            var (siid, aiid) = target
                ? (device.PowerOnSiid, device.PowerOnAiid)
                : (device.PowerOffSiid, device.PowerOffAiid);
            await _client.RunActionAsync(device.TargetDid, siid, aiid);
        }
        else
        {
            await _client.SetPowerAsync(device, target);
        }
    }

    /// <summary>
    /// 扫地机动作：开始 / 暂停 / 回充 / 找机。四个按钮共用一条下发路径，
    /// 动作类命令成功后立刻回读一次，按钮与状态文字跟着设备真实状态走。
    /// </summary>
    [RelayCommand]
    private Task VacuumStartAsync(MijiaDevice? device) =>
        VacuumActionAsync(device, ThirdPartyCommandKind.Start, "开始清扫");

    [RelayCommand]
    private Task VacuumPauseAsync(MijiaDevice? device) =>
        VacuumActionAsync(device, ThirdPartyCommandKind.Pause, "暂停");

    [RelayCommand]
    private Task VacuumChargeAsync(MijiaDevice? device) =>
        VacuumActionAsync(device, ThirdPartyCommandKind.Charge, "回充");

    [RelayCommand]
    private Task VacuumFindAsync(MijiaDevice? device) =>
        VacuumActionAsync(device, ThirdPartyCommandKind.FindMe, "找机");

    private async Task VacuumActionAsync(MijiaDevice? device, ThirdPartyCommandKind kind, string label)
    {
        if (device == null || !device.HasVacuumPanel || device.IsBusy) return;
        if (!device.IsOnline)
        {
            Log($"{device.Name} 离线，指令未下发");
            return;
        }

        device.IsBusy = true;
        try
        {
            await SendWithSendingHintAsync(() =>
                ThirdPartyHub.Instance.SetVacuumActionAsync(device.TargetDid, kind, CancellationToken.None));
            Log($"{device.Name} → {label}");
        }
        catch (Exception ex)
        {
            Log($"控制失败：{ex.Message}");
        }
        finally
        {
            device.IsBusy = false;
        }

        // 找机不改状态，不用为它多读一次
        if (kind != ThirdPartyCommandKind.FindMe) await RefreshStatesAsync(includeMetrics: false);
    }

    /// <summary>
    /// 下发命令，并按实际耗时决定露不露「正在下发」：
    /// <list type="bullet">
    /// <item>400ms 内回包 → 一次都不露——快操作闪一下提示反而像故障；</item>
    /// <item>超过 400ms 才露，且露面后至少停留 500ms 再收——慢操作也读得清，不会一闪而过。</item>
    /// </list>
    /// 提示的收放期间调用方保持 <c>IsBusy</c>，卡片禁用与提示同生共死，不会出现「提示还在、却能连点」。
    /// </summary>
    private async Task SendWithSendingHintAsync(Func<Task> send)
    {
        var seq = ++_vacuumSendingSeq;
        var shownAt = 0L;
        try
        {
            var task = send();
            // 等一小段再决定露不露：命令先跑着，别为了提示去拖慢它
            var first = await Task.WhenAny(task, Task.Delay(VacuumSendingShowDelayMs));
            if (first != task)
            {
                IsVacuumSendingShown = true;
                shownAt = Environment.TickCount64;
            }
            await task;
        }
        finally
        {
            if (shownAt != 0)
            {
                var remain = VacuumSendingMinShowMs - (int)(Environment.TickCount64 - shownAt);
                if (remain > 0) await Task.Delay(remain);
            }
            // 只有最新一次下发有权收提示：连点时把收放交给后来那次
            if (seq == _vacuumSendingSeq) IsVacuumSendingShown = false;
        }
    }

    /// <summary>扫地机吸力档：值就是石头原始档位码，选完立即下发并回读真值。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task SetVacuumFanAsync(int value) => SetVacuumOptionAsync(ThirdPartyCommandKind.VacuumFan, value);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task SetVacuumWaterAsync(int value) => SetVacuumOptionAsync(ThirdPartyCommandKind.VacuumWater, value);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task SetVacuumMopAsync(int value) => SetVacuumOptionAsync(ThirdPartyCommandKind.VacuumMop, value);

    /// <summary>清洁模式切换：边扫边拖 / 拖地 / 扫地，由客户端翻译成吸力与水量两条原始档位。</summary>
    [RelayCommand]
    private Task SetVacuumCleanModeAsync(string? mode)
    {
        var code = mode switch
        {
            "mop" => VacuumCleanModes.Mop,
            "sweep" => VacuumCleanModes.Sweep,
            _ => VacuumCleanModes.SweepMop,
        };
        return SetVacuumOptionAsync(ThirdPartyCommandKind.VacuumCleanMode, code);
    }

    /// <summary>
    /// 扫地机档位下发：点下去先把选择落到界面上（乐观更新），设备回包只做校正，
    /// 失败再按原值回滚；加载提示由 <see cref="SendWithSendingHintAsync"/> 按耗时决定露不露。
    /// </summary>
    private async Task SetVacuumOptionAsync(ThirdPartyCommandKind kind, int value)
    {
        if (DrawerDevice is not { HasVacuumPanel: true } device || device.IsBusy) return;
        if (!device.IsOnline)
        {
            Log($"{device.Name} 离线，指令未下发");
            return;
        }

        var label = VacuumOptionLabel(device, kind, value);
        //点下去先本地落位：选中态立刻翻过去，设备回包只用来校正。
        // 之前是「下发 → 全量回读 → 才重算选中态」，一次回读要过完第三方与米家云端，
        // 卡片就会静止一两秒——界面毫无反馈，看起来跟卡死一样
        var previous = VacuumSelection(device, kind);
        ApplyVacuumSelection(device, kind, value);
        device.IsBusy = true;
        try
        {
            await SendWithSendingHintAsync(() =>
                ThirdPartyHub.Instance.SetVacuumOptionAsync(device.TargetDid, kind, value, CancellationToken.None));
            Log($"{device.Name} → {label}");
        }
        catch (Exception ex)
        {
            // 设备拒绝或超时：把刚才的乐观选择撤回去，界面不显示设备上并不存在的档位
            ApplyVacuumSelection(device, kind, previous);
            Log($"控制失败：{ex.Message}");
        }
        finally
        {
            device.IsBusy = false;
        }
        // 档位写完不再整表回读：Provider 的快照已按本地意图更新，而 15 秒内的状态读取
        // 本来也只返回这份缓存，再刷一遍既等不到新值、又多一次全设备的网络往返；
        // 设备真实值交给下一次周期轮询校正
    }

    /// <summary>档位类指令当前落在界面上的值：乐观更新要能按原值回滚，四类各存一个字段。</summary>
    private static int VacuumSelection(MijiaDevice device, ThirdPartyCommandKind kind) => kind switch
    {
        ThirdPartyCommandKind.VacuumCleanMode => device.VacuumCleanMode,
        ThirdPartyCommandKind.VacuumFan => device.VacuumFanValue,
        ThirdPartyCommandKind.VacuumWater => device.VacuumWaterValue,
        ThirdPartyCommandKind.VacuumMop => device.VacuumMopValue,
        _ => 0,
    };

    /// <summary>把档位选择写到对应字段；档位值变化会顺带点亮分段按钮的选中态（见 MijiaDevice）。</summary>
    private static void ApplyVacuumSelection(MijiaDevice device, ThirdPartyCommandKind kind, int value)
    {
        switch (kind)
        {
            case ThirdPartyCommandKind.VacuumCleanMode: device.VacuumCleanMode = value; break;
            case ThirdPartyCommandKind.VacuumFan: device.VacuumFanValue = value; break;
            case ThirdPartyCommandKind.VacuumWater: device.VacuumWaterValue = value; break;
            case ThirdPartyCommandKind.VacuumMop: device.VacuumMopValue = value; break;
        }
    }

    /// <summary>
    /// 勿扰：开关的双绑已把目标状态写进设备，这里按它下发；
    /// 下发失败就把开关翻回去，不让界面显示一个设备上并不存在的状态。
    /// </summary>
    [RelayCommand]
    private async Task ToggleVacuumDndAsync(MijiaDevice? device)
    {
        if (device == null || !device.HasVacuumDnd || device.IsBusy) return;
        if (!device.IsOnline)
        {
            Log($"{device.Name} 离线，指令未下发");
            device.VacuumDndEnabled = !device.VacuumDndEnabled;
            return;
        }

        var on = device.VacuumDndEnabled;
        device.IsBusy = true;
        try
        {
            await ThirdPartyHub.Instance.SetVacuumOptionAsync(device.TargetDid,
                ThirdPartyCommandKind.VacuumDnd, on ? 1 : 0, CancellationToken.None);
            Log($"{device.Name} → 勿扰{(on ? "开启" : "关闭")}");
        }
        catch (Exception ex)
        {
            Log($"控制失败：{ex.Message}");
            device.VacuumDndEnabled = !on;
        }
        finally
        {
            device.IsBusy = false;
        }
        // 开关的双绑已经把状态翻过去了，Provider 里也同步了能力表；
        // 时段文案等下一次能力补读（10 分钟一拍）自然带出来，不必为它等一次全量回读
    }

    /// <summary>档位原始码 → 日志里的中文名；认不出的码原样记下来，方便对着固件核对。</summary>
    private static string VacuumOptionLabel(MijiaDevice device, ThirdPartyCommandKind kind, int value)
    {
        if (kind == ThirdPartyCommandKind.VacuumCleanMode)
        {
            var mode = value switch
            {
                VacuumCleanModes.Mop => "拖地",
                VacuumCleanModes.Sweep => "扫地",
                _ => "边扫边拖",
            };
            return $"清洁模式 · {mode}";
        }

        var options = kind switch
        {
            ThirdPartyCommandKind.VacuumFan => device.VacuumSchema?.FanOptions,
            ThirdPartyCommandKind.VacuumWater => device.VacuumSchema?.WaterOptions,
            ThirdPartyCommandKind.VacuumMop => device.VacuumSchema?.MopOptions,
            _ => null,
        };
        return options is { Count: > 0 } list
            ? VacuumControlSchema.LabelOf(list, value)
            : value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 家电（洗衣机 / 干衣机）启动、暂停：下发后立刻回读一次，
    /// 按钮文案与剩余时间跟着设备真实状态走，不做本地乐观切换。
    /// </summary>
    [RelayCommand]
    private async Task StartPauseDeviceAsync(MijiaDevice? device)
    {
        if (device == null || !device.CanStartPause) return;
        if (!device.IsOnline)
        {
            Log($"{device.Name} 离线，指令未下发");
            return;
        }
        if (device.IsBusy) return;
        if (!device.IsOn)
        {
            Log($"{device.Name} 已关机，先打开电源");
            return;
        }

        var start = !device.ApplianceRunning;
        var actionLabel = device.ApplianceStartPauseLabel;
        device.IsBusy = true;
        try
        {
            // 洗衣机 / 干衣机待机启动：把面板上选好的程序 / 档位和启动一起发下去（选的时候只改本地、不发指令）；
            // 暂停后继续只是恢复运行，不重发参数。
            if (device.CanStartWithParams && start && !device.AppliancePaused)
            {
                await ThirdPartyHub.Instance.SetApplianceStartWithParamsAsync(device.TargetDid,
                    device.WasherProgramInput,
                    device.WasherParam1Input,
                    device.WasherParam2Input,
                    device.IsWasherWaterLevelVisible ? device.WasherWaterLevelInput : null,
                    CancellationToken.None);
                device.MarkWasherParamsSent();
            }
            else
            {
                await ThirdPartyHub.Instance.SetApplianceStartAsync(device.TargetDid, start, CancellationToken.None);
            }
            Log($"{device.Name} → {actionLabel}");
        }
        catch (Exception ex)
        {
            Log($"控制失败：{ex.Message}");
        }
        finally
        {
            device.IsBusy = false;
        }

        await RefreshStatesAsync(includeMetrics: false);
    }

    /// <summary>洗衣机 / 干衣机按自定义洗涤参数启动（试验）：改参数块里的程序与两个档位再下发。</summary>
    [RelayCommand]
    private async Task WasherStartWithParamsAsync(MijiaDevice? device)
    {
        if (device == null || !device.CanStartWithParams || device.IsBusy) return;
        if (!device.IsOnline)
        {
            Log($"{device.Name} 离线，指令未下发");
            return;
        }

        device.IsBusy = true;
        try
        {
            await ThirdPartyHub.Instance.SetApplianceStartWithParamsAsync(device.TargetDid,
                device.WasherProgramInput,
                device.WasherParam1Input,
                device.WasherParam2Input,
                device.IsWasherWaterLevelVisible ? device.WasherWaterLevelInput : null,
                CancellationToken.None);
            Log($"{device.Name} → 按参数启动（程序 {OptionLabel(device.WasherProgramPickerOptions, device.WasherProgramInput)}）");
        }
        catch (Exception ex)
        {
            Log($"控制失败：{ex.Message}");
        }
        finally
        {
            device.IsBusy = false;
        }

        await RefreshStatesAsync(includeMetrics: false);
    }

    private static string OptionLabel(IReadOnlyList<OptionItem> options, int value) =>
        options.FirstOrDefault(o => o.Value is int code && code == value)?.Label
        ?? value.ToString(CultureInfo.InvariantCulture);

    /// <summary>蒸烤箱开火：模式 + 温度 + 时长一次下发，下发后立刻回读确认。</summary>
    [RelayCommand]
    private async Task OvenCookAsync(MijiaDevice? device)
    {
        if (device == null || !device.IsOven || device.IsBusy) return;
        if (!device.IsOnline)
        {
            Log($"{device.Name} 离线，指令未下发");
            return;
        }

        device.IsBusy = true;
        try
        {
            await ThirdPartyHub.Instance.SetOvenCookAsync(device.TargetDid, device.OvenModeRaw,
                (int)Math.Round(device.OvenTempInput), (int)Math.Round(device.OvenMinutesInput),
                CancellationToken.None);
            Log($"{device.Name} → 开始烹饪（{device.OvenTempInput:0}℃ / {device.OvenMinutesInput:0} 分钟）");
        }
        catch (Exception ex)
        {
            Log($"控制失败：{ex.Message}");
        }
        finally
        {
            device.IsBusy = false;
        }

        await RefreshStatesAsync(includeMetrics: false);
    }

    /// <summary>
    /// 多路开关逐路下发：先翻本地态（按钮 TwoWay 绑定），失败再翻回来。
    /// 连点不丢：正在下发时再点只更新目标态，等回包的循环结束后会按最新目标态再补发一次。
    /// 这一路如果设成了「无线开关 / 无线遥控」（继电器不接灯），点它不会通断，
    /// 而是当成按了一次「单击」：把它绑定的自动化按本地判定跑一遍（见 <see cref="RunKeyClickAutomationAsync"/>）。
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleChannelAsync(SwitchChannelState? channel)
    {
        if (_client == null || channel?.Device is not { } device) return;
        if (!device.IsOnline && !channel.IsBound)
        {
            channel.IsOn = !channel.IsOn;
            device.SyncOnFromChannels();
            Log($"{device.Name} 离线，指令未下发");
            return;
        }
        device.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        if (channel.IsBusy) return;
        channel.IsBusy = true;

        try
        {
            // 按键这一路是不是纯无线：问一次云端（结果缓存在通道上），只影响点按行为
            await EnsureRelayModeAsync(channel);

            // 绑了真实设备的按键：卡片直接控制那台设备，状态也跟它走；不再发一次单击
            if (channel.IsWirelessKey && channel.IsBound && channel.BoundDevice is { } bound)
            {
                if (!bound.IsOnline || bound.IsBusy)
                {
                    channel.IsOn = bound.IsOn;
                    device.SyncOnFromChannels();
                    Log($"{bound.Name} 离线或正忙，指令未下发");
                    return;
                }
                // 按钮 / 「一键全关」已经把目标态写在 channel.IsOn 上，按目标态下发，避免反向再翻一次
                var desired = channel.IsOn;
                if (bound.IsOn == desired)
                {
                    device.SyncOnFromChannels();
                    return;
                }
                bound.IsOn = desired;
                channel.IsOn = desired;
                device.SyncOnFromChannels();
                try
                {
                    await ToggleDeviceAsync(bound);
                    Log($"{device.Name} · {channel.DisplayName} → {(bound.IsOn ? "开" : "关")}「{bound.Name}」");
                }
                finally
                {
                    channel.IsOn = bound.IsOn;
                    device.SyncOnFromChannels();
                }
                return;
            }

            if (channel.IsWirelessKey)
            {
                // 无线 / 凌动按键没有「开 / 关」态：没绑设备时按钮刚被点着的那一下要翻回去，只发一次单击。
                // 绑了真实设备的这一路保留点按后的目标态：被绑设备真被切了，下一拍轮询会回填成实际状态。
                if (!channel.IsBound) channel.IsOn = !channel.IsOn;
                device.SyncOnFromChannels();
                // 凌动模式有继电器的翻转动作：按一次键＝脉冲一次；没有这个动作才退回本地跑单击自动化
                var toggled = false;
                if (channel.RelayMode == 2)
                {
                    try
                    {
                        toggled = await TryToggleRelayAsync(channel);
                    }
                    catch (Exception ex)
                    {
                        Log($"凌动按键下发失败：{ex.Message}");
                    }
                }
                if (!toggled) await RunKeyClickAutomationAsync(channel);
                return;
            }

            // 第三方设备状态同步慢：下发后回读核对，还是旧值就按目标态再补发一次
            var settle = device.IsThirdParty;
            var resends = 0;
            while (true)
            {
                var target = channel.IsOn;
                device.PendingUntilMs = Environment.TickCount64 + SuppressMs;
                try
                {
                    await _client.SetChannelAsync(channel, target);
                    device.SyncOnFromChannels();
                    Log($"{device.Name} · {channel.DisplayName} → {(target ? "开" : "关")}");
                }
                catch (Exception ex)
                {
                    Log($"控制失败：{ex.Message}");
                    // 失败期间没有再点别的目标态才翻回原状态，免得把刚点的新目标顶掉
                    if (channel.IsOn == target)
                    {
                        channel.IsOn = !target;
                        device.SyncOnFromChannels();
                        break;
                    }
                    resends = 0;
                    continue;
                }
                // 等回包期间又被点了一下就按最新目标态再发一次
                if (channel.IsOn != target)
                {
                    resends = 0;
                    continue;
                }

                if (!settle || resends >= ThirdPartySettleMaxResends) break;

                await Task.Delay(ThirdPartySettleReadMs);
                device.PendingUntilMs = Environment.TickCount64 + SuppressMs;
                if (channel.IsOn != target)
                {
                    resends = 0;
                    continue;
                }
                var reported = await ReadPowerStateAsync(device, channel.Siid, channel.Piid);
                if (channel.IsOn != target)
                {
                    // 回读期间又被点了一下：按最新目标态继续下发
                    resends = 0;
                    continue;
                }
                if (reported == null || reported.Value == target) break;
                resends++;
            }
        }
        finally
        {
            channel.IsBusy = false;
            UpdateStats();
        }
    }

    /// <summary>回读一台设备的一个布尔属性（第三方回读确认用）；读不到或不是布尔值时返回 null。</summary>
    private async Task<bool?> ReadPowerStateAsync(MijiaDevice device, int siid, int piid)
    {
        if (_client == null) return null;
        var key = (device.TargetDid, siid, piid);
        try
        {
            var map = await _client.ReadPropsAsync(new List<(string, int, int)> { key });
            if (map.TryGetValue(key, out var v) && v is bool b) return b;
        }
        catch (Exception ex)
        {
            Log($"回读 {device.Name} 状态失败：{ex.Message}");
        }
        return null;
    }

    /// <summary>读一次这一路的继电器模式（规格里 switch.mode），结果留在通道上，不重复请求。</summary>
    private async Task EnsureRelayModeAsync(SwitchChannelState channel)
    {
        if (_client == null || channel.RelayModeKnown) return;

        var modeProp = channel.Device?.Spec?.FindSwitchMode(channel.Siid);
        if (modeProp == null) return;

        // 记住 piid：之后轮询会一直带着它，用户在米家里改了模式也能同步过来
        channel.ModePiid = modeProp.Piid;
        try
        {
            var el = await _client.GetPropAsync(channel.Device!.TargetDid ?? channel.Device.Did,
                modeProp.Siid, modeProp.Piid);
            var value = el.ValueKind == System.Text.Json.JsonValueKind.Object
                && el.TryGetProperty("value", out var inner) ? inner : el;
            if (value.ValueKind == System.Text.Json.JsonValueKind.Number)
                channel.RelayMode = value.GetInt32();
        }
        catch (Exception ex)
        {
            Log($"读取 {channel.Device?.Name} · {channel.DisplayName} 的工作模式失败：{ex.Message}");
        }
    }

    /// <summary>凌动按键：调用规格里的 toggle 动作，让继电器脉冲一次。没有这个动作返回 false。</summary>
    private async Task<bool> TryToggleRelayAsync(SwitchChannelState channel)
    {
        if (_client == null || channel.Device is not { } device) return false;
        var action = device.Spec?.FindToggleAction(channel.Siid);
        if (action == null) return false;

        await _client.RunActionAsync(device.TargetDid, action.Siid, action.Aiid);
        Log($"{device.Name} · {channel.DisplayName} → 按键");
        return true;
    }

    /// <summary>
    /// 把「点一下无线按键」当成一次单击：找出绑在这个键单击上的自动化，
    /// 本地判定状态条件，再执行「执行」或「否则」分支。完全不动云端场景定义。
    /// </summary>
    private async Task RunKeyClickAutomationAsync(SwitchChannelState channel)
    {
        if (_client == null || channel.Device is not { } device) return;

        var key = SwitchKeyRunner.ClickKey(device, channel);
        if (key == null)
        {
            Log($"{device.Name} · {channel.DisplayName}：规格里没有按键事件，无法当单击使用");
            return;
        }

        var automations = SwitchKeyRunner.FindAutomations(_scenes, device, key);
        if (automations.Count == 0)
        {
            Log($"{device.Name} · {channel.DisplayName}：这一路是无线按键，米家里没有绑「单击」的自动化");
            return;
        }

        await RunAutomationsAsync(device, channel.DisplayName, automations);
    }

    /// <summary>
    /// 跑一组已经挑好的自动化：先判状态条件，再执行「执行」或「否则」那一支。
    /// 无线按键与旋钮 / 遥控按键共用这一份，日志前缀只差一个动作名。
    /// </summary>
    private async Task<KeyRunResult> RunAutomationsAsync(MijiaDevice device, string action, List<MijiaScene> automations)
    {
        var result = new KeyRunResult();
        if (_client is not { } client) return result;

        foreach (var scene in automations)
        {
            if (!scene.Enable)
            {
                result.Disabled++;
                Log($"「{scene.Name}」已停用，跳过");
                continue;
            }

            bool met;
            try
            {
                met = await SwitchKeyRunner.ConditionsMetAsync(client, scene);
            }
            catch (Exception ex)
            {
                // 读状态失败就当条件成立，至少把主分支跑掉，别整条卡住
                met = true;
                Log($"「{scene.Name}」条件读取失败（{ex.Message}），按成立处理");
            }

            var branch = met ? scene.Action : scene.ElseAction;
            if (branch == null)
            {
                // 条件不成立、又没写否则分支：米家真按下去也是什么都不会发生
                result.NoBranch++;
                Log($"「{scene.Name}」条件不成立，且没有否则分支");
                continue;
            }

            try
            {
                var (applied, skipped, errors) = await SwitchKeyRunner.ApplyAsync(client, branch, RunSceneByIdAsync);
                result.Applied += applied;
                result.Skipped += skipped;
                result.Errors += errors.Count;
                var tail = skipped > 0 ? $"（跳过 {skipped} 项播报 / 跳转类动作）" : "";
                var err = errors.Count > 0 ? $"；失败：{string.Join("、", errors)}" : "";
                Log($"{device.Name} · {action} →「{scene.Name}」{(met ? "执行" : "否则")} {applied} 项{tail}{err}");
            }
            catch (Exception ex)
            {
                result.Errors++;
                Log($"「{scene.Name}」执行失败：{ex.Message}");
            }
        }

        if (result.Applied == 0)
            Log($"{device.Name} · {action}：绑定的自动化没有可下发动作");

        return result;
    }

    /// <summary>自动化里「执行另一条场景」的动作：按 scene_id 在本机场景表里找出来跑。</summary>
    private async Task RunSceneByIdAsync(string sceneId)
    {
        if (_client is not { } client) return;
        var scene = _scenes.FirstOrDefault(s => string.Equals(s.SceneId, sceneId, StringComparison.Ordinal));
        if (scene == null) throw new Exception("本机场景表里没有这条场景，刷新后再试");
        await client.RunSceneAsync(scene);
    }

    /// <summary>一次按键的结果：按键面用它说清「动了几项 / 为什么没动」。</summary>
    private sealed class KeyRunResult
    {
        public int Applied;
        public int Skipped;
        public int Errors;
        public int Disabled;
        public int NoBranch;

        public string Describe()
        {
            if (Applied > 0) return $"已执行 {Applied} 项";
            if (Errors > 0) return "下发失败，看日志";
            if (NoBranch > 0) return "条件不满足，这次没动";
            if (Disabled > 0) return "米家里这条自动化已停用";
            if (Skipped > 0) return "只有播报 / 跳转，代按不了";
            return "没有可执行的动作";
        }
    }

    /// <summary>
    /// 关掉一台设备：走卡片电源键、抽屉逐路那两条命令同一条下发路径，不另写一份协议细节。
    /// 多路设备（卡面只有「N 路」角标、没有整机开关）逐路关，其余按整机开关关。
    /// </summary>
    private async Task TurnOffDeviceAsync(MijiaDevice device)
    {
        if (device.Channels.Count > 1)
        {
            foreach (var channel in device.Channels.Where(c => c.IsOn).ToList())
            {
                channel.IsOn = false;
                await ToggleChannelAsync(channel);
            }
            return;
        }

        device.IsOn = false;
        await ToggleDeviceAsync(device);
    }

    /// <summary>
    /// 打开一台设备：与 <see cref="TurnOffDeviceAsync"/> 同一条下发路径，只把目标态换成「开」。
    /// 多路设备逐路开，其余按整机开关开。
    /// </summary>
    private async Task TurnOnDeviceAsync(MijiaDevice device)
    {
        if (device.Channels.Count > 1)
        {
            foreach (var channel in device.Channels.Where(c => !c.IsOn).ToList())
            {
                channel.IsOn = true;
                await ToggleChannelAsync(channel);
            }
            return;
        }

        device.IsOn = true;
        await ToggleDeviceAsync(device);
    }

    /// <summary>
    /// 抽屉打开时订阅当前设备的亮度/色温变化（滑动防抖后提交），并异步回填设备可控属性。
    /// 用同一实例反复打开也会重新订阅，避免 ObservableProperty 相同值不触发而漏刷新。
    /// </summary>
    private void AttachDrawerDetail(MijiaDevice device)
    {
        if (_detailDevice != null && _detailHandler != null)
        {
            _detailDevice.PropertyChanged -= _detailHandler;
            _detailDevice.AcTargetTempSink = null;
            _detailDevice.BathTargetTempSink = null;
            _detailDevice.WaterHeaterTargetTempSink = null;
            _detailDevice.HeaterTargetTempSink = null;
            _detailDevice.MideaHeaterTargetTempSink = null;
            _detailDevice.CookingTargetTempSink = null;
            _detailDevice.CookingKeepWarmTempSink = null;
            if (_curtainChannelHandler != null)
                _detailDevice.CurtainChannelTargetEdited -= _curtainChannelHandler;
            _duplexParamCommitCts?.Cancel();
        }
        foreach (var timer in _curtainChannelTimers.Values) timer.Dispose();
        _curtainChannelTimers.Clear();
        _detailDevice = device;
        // 换了设备，上一台灯的「范围被退回」提示不能跟着带过来
        LightRangeHint = "";
        // 目标温度步进器写进来的绝对值交给这里校准并下发（设备自己不知道网络那层）
        device.AcTargetTempSink = temp => _ = ApplyAcTargetTempAsync(device, temp);
        device.BathTargetTempSink = temp => _ = ApplyBathTargetTempAsync(device, temp);
        device.WaterHeaterTargetTempSink = temp => _ = ApplyWaterHeaterTargetTempAsync(device, temp);
        device.HeaterTargetTempSink = temp => _ = ApplyHeaterTargetTempAsync(device, temp);
        device.MideaHeaterTargetTempSink = temp => _ = ApplyMideaHeaterTargetTempAsync(device, temp);
        device.CookingTargetTempSink = temp => _ = ApplyCookingTempAsync(device, false, temp);
        device.CookingKeepWarmTempSink = temp => _ = ApplyCookingTempAsync(device, true, temp);
        _detailHandler = (_, e) =>
        {
            // 只读提示 / 虚拟按键都取决于规格解析结果：HasRemoteKeys 变了就要重算
            if (e.PropertyName is nameof(MijiaDevice.HasRemoteKeys) or nameof(MijiaDevice.IsControllable))
            {
                OnPropertyChanged(nameof(ShowReadOnlyHint));
                RaiseRemoteGestureStates();
                if (ReferenceEquals(DrawerDevice, device) && e.PropertyName == nameof(MijiaDevice.HasRemoteKeys))
                {
                    if (!_remoteGesturePicked) RemoteGesture = PickRemoteGesture(device);
                    RefreshRemoteKeys();
                }
            }
            // 门锁猫眼 / 可视门铃的摄像头能力写在规格里：抽屉已打开时规格才到，入口和画面设置要当场补出来
            if (e.PropertyName is nameof(MijiaDevice.IsCamera))
            {
                OnPropertyChanged(nameof(ShowCameraPanel));
                OnPropertyChanged(nameof(CameraTalkSupported));
                OnPropertyChanged(nameof(ShowCameraFirewallAllow));
                OnPropertyChanged(nameof(ShowCameraLensSwitch));
                OnPropertyChanged(nameof(ShowPowerWarn));
                OnPropertyChanged(nameof(PowerWarnText));
                RefreshCameraTalkState();
                if (ReferenceEquals(DrawerDevice, device))
                {
                    ConfigureCameraLens();
                    if (device.IsCamera) RefreshCameraFirewallAllow();
                }
            }
            // 规格到手、电量回填：监控上的耗电提示得跟着换，这段不受下面「正在回填」的拦截
            if (e.PropertyName is nameof(MijiaDevice.IsBatteryCamera) or nameof(MijiaDevice.BatteryCameraTip))
            {
                OnPropertyChanged(nameof(ShowPowerWarn));
                OnPropertyChanged(nameof(PowerWarnText));
            }
            // 规格到手 / 耗材回填：耗材卡的电量环与进度格跟着更新，不受下面「正在回填」的拦截
            if (e.PropertyName is nameof(MijiaDevice.HasConsumables) && ReferenceEquals(DrawerDevice, device))
                RefreshDrawerConsumables(device);
            if (_loadingDetail || _resyncingLight || _applyingStates || _curtainTargetSyncing) return;
            if (e.PropertyName is nameof(MijiaDevice.Brightness) or nameof(MijiaDevice.ColorTemp))
                ScheduleLightCommit(device, e.PropertyName);
            else if (e.PropertyName is nameof(MijiaDevice.SpeakerVolume))
                ScheduleSpeakerVolumeCommit(device);
            else if (e.PropertyName is nameof(MijiaDevice.FanLevel))
                ScheduleFanLevelCommit(device);
            else if (e.PropertyName is nameof(MijiaDevice.FanSpeed))
                ScheduleFanSpeedCommit(device);
            else if (e.PropertyName is nameof(MijiaDevice.CurtainTarget))
                ScheduleCurtainTargetCommit(device);
            else if (e.PropertyName is nameof(MijiaDevice.AirerTarget))
                ScheduleAirerTargetCommit(device);
            else if (e.PropertyName is nameof(MijiaDevice.CurtainTravelSeconds))
                ScheduleCurtainTravelSave(device);
            else if (e.PropertyName is nameof(MijiaDevice.WasherProgramInput)
                     or nameof(MijiaDevice.WasherParam1Input)
                     or nameof(MijiaDevice.WasherParam2Input)
                     or nameof(MijiaDevice.WasherWaterLevelInput))
                ScheduleDuplexParamCommit(device);
        };
        device.PropertyChanged += _detailHandler;
        _curtainChannelHandler = channel =>
        {
            if (_loadingDetail || _applyingStates || _curtainTargetSyncing) return;
            ScheduleCurtainChannelTargetCommit(device, channel);
        };
        device.CurtainChannelTargetEdited += _curtainChannelHandler;
        _ = LoadDetailAsync(device);
    }

    /// <summary>读取灯/空调的可控属性回填抽屉，让滑杆与按钮反映设备当前真实值。</summary>
    private async Task LoadDetailAsync(MijiaDevice device)
    {
        if (_client is not { } client) return;
        try
        {
            _loadingDetail = true;

            // 第三方设备没有米家规格：控制模型由本地品牌客户端注入，不能拿去问云端规格服务
            var thirdParty = ThirdPartyHub.Instance.Handles(device.Did);
            // 规格可能还在后台解析：打开抽屉时就地补一次，面板立刻可用
            if (device.Spec == null && !thirdParty)
            {
                var spec = await DeviceSpecService.GetAsync(client, device);
                if (spec != null)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        device.ApplySpec(spec);
                        NormalizeLightRange(device);
                        if (ReferenceEquals(DrawerDevice, device)) BuildSpecPanel(device);
                        // 抽屉里补到规格后才知道这台开关有几路：列表里的按键卡要跟着摊开
                        if (CanSplitIntoChannelCards(device) && IsSplitOnScreen(device))
                        {
                            RebuildVisibleDevices();
                            ApplyFilter();
                            RebuildHomeGroups();
                        }
                    });
                }
            }
            else if (ReferenceEquals(DrawerDevice, device))
            {
                BuildSpecPanel(device);
            }

            await LoadSpecPanelValuesAsync(device);
            // 路由器云端属性常常读不回来：本地 Web 接口能补 WiFi 名称与局域网地址，单独跑，不挡抽屉
            if (device.IsRouter) _ = LoadRouterLocalAsync(device);
            // 接入设备清单（当前连了哪几台手机 / 电脑）要现拉云端 device_list，同样不挡抽屉
            if (device.RouterClients != null) _ = LoadRouterClientsAsync(device);
            if (!device.IsOnline) return;

            if (device.ShowLightPanel)
            {
                var st = await client.GetLightStateAsync(device.TargetDid, device.LightSchema);
                if (st != null)
                {
                    if (st.Brightness is { } b && device.LightSchema?.HasBrightness != false) device.Brightness = b;
                    if (st.ColorTemp is { } ct && device.LightSchema?.HasColorTemp != false) device.ColorTemp = ct;
                    device.LightMode = st.Mode;
                    if (st.Mode is { } mode && device.LightSchema is { ModePiid: > 0 } ls)
                        device.ApplyLightChoiceValue(ls.ModeSiid, ls.ModePiid, mode);
                }
            }
            else if (device.IsCurtainLike)
            {
                // 只在本次会话第一次打开时读一次初值；之后画面只认点击后的本地动画，
                // 不再让云端的开合度回填（设备往往要到停稳才上报，读数会落后一大截）。
                if (device.CurtainSchema is { IsMultiMotor: true } multi)
                {
                    // 多电机：总控与每条分控各读一次，哪条没读过就补哪条
                    foreach (var ch in multi.Channels)
                    {
                        if (!ch.PositionInitialized && ch.HasPosition)
                        {
                            var pos = await client.GetCurtainPositionAsync(device.TargetDid, ch);
                            if (!ch.PositionInitialized && pos is { } p)
                            {
                                ch.CurtainPosition = p;
                                ch.PositionInitialized = true;
                            }
                        }
                        if (ch.HasTarget) SetCurtainChannelTargetSilently(ch, ch.CurtainPosition);
                    }
                }
                else if (!device.CurtainPositionInitialized)
                {
                    var pos = await client.GetCurtainPositionAsync(device.TargetDid, device.CurtainSchema);
                    // 读的时候用户可能已经点了开 / 关：动画已经接手，别再拿旧读数覆盖
                    if (!device.CurtainPositionInitialized && pos is { } p)
                    {
                        device.CurtainPosition = p;
                        device.CurtainPositionInitialized = true;
                    }
                }
                // 滑杆从当前位置起步；规格里没有可写设定位置时这张滑杆根本不显示
                device.CurtainTarget = device.CurtainPosition;
            }
            else if (device.IsAc && !thirdParty)
            {
                var schema = await MijiaSpecService.GetAcSchemaAsync(device.SpecType);
                device.AcSchema = schema;
                if (schema is { Valid: true })
                {
                    var st = await client.GetAcStateAsync(device.TargetDid, schema);
                    if (st != null)
                    {
                        device.AcMode = st.Mode;
                        device.AcTargetTemp = st.TargetTemp;
                        device.AcFanLevel = st.FanLevel;
                    }
                }
                else
                {
                    Log($"未获取到 {device.Name} 的空调控制参数，暂时无法下发");
                }
            }

            // 风扇灯（大类常是 light）的风速服务与灯光面板并存，不能塞进上面的 else 链
            if (device.HasFanPanel) await LoadFanStateAsync(client, device);
        }
        catch (Exception ex)
        {
            Log($"读取 {device.Name} 详情失败：{ex.Message}");
        }
        finally
        {
            _loadingDetail = false;
        }
    }

    /// <summary>
    /// 风扇回读：档位、模式、摆风一次读完。规格里没有的可写项就跳过，
    /// 界面按 FanSchema 决定显示哪几张卡，读不到的项保持本地值不动。
    /// </summary>
    private async Task LoadFanStateAsync(MijiaClient client, MijiaDevice device)
    {
        if (device.FanSchema is not { Valid: true } schema) return;
        var query = new List<(string Did, int Siid, int Piid)>();
        if (schema.LevelPiid > 0) query.Add((device.TargetDid, schema.LevelSiid, schema.LevelPiid));
        if (schema.HasSpeed) query.Add((device.TargetDid, schema.SpeedSiid, schema.SpeedPiid));
        if (schema.ModePiid > 0) query.Add((device.TargetDid, schema.ModeSiid, schema.ModePiid));
        if (schema.HasSwingH) query.Add((device.TargetDid, schema.SwingHSiid, schema.SwingHPiid));
        if (schema.HasSwingV) query.Add((device.TargetDid, schema.SwingVSiid, schema.SwingVPiid));
        if (schema.HasOn) query.Add((device.TargetDid, schema.OnSiid, schema.OnPiid));
        if (query.Count == 0) return;

        var map = await client.ReadPropsAsync(query);
        if (_client == null) return;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!ReferenceEquals(DrawerDevice, device)) return;
            if (schema.LevelPiid > 0 && map.TryGetValue((device.TargetDid, schema.LevelSiid, schema.LevelPiid), out var lv) && lv != null)
                device.FanLevel = (int)Math.Round(ToDouble(lv));
            if (schema.HasSpeed && map.TryGetValue((device.TargetDid, schema.SpeedSiid, schema.SpeedPiid), out var sp) && sp != null)
                device.FanSpeed = (int)Math.Round(ToDouble(sp));
            if (schema.ModePiid > 0 && map.TryGetValue((device.TargetDid, schema.ModeSiid, schema.ModePiid), out var mv) && mv != null)
                device.FanMode = ToInt(mv);
            if (schema.HasSwingH && map.TryGetValue((device.TargetDid, schema.SwingHSiid, schema.SwingHPiid), out var sv))
                device.SwingHOn = sv is true;
            if (schema.HasSwingV && map.TryGetValue((device.TargetDid, schema.SwingVSiid, schema.SwingVPiid), out var tv))
                device.SwingVOn = tv is true;
            if (schema.HasOn && map.TryGetValue((device.TargetDid, schema.OnSiid, schema.OnPiid), out var ov))
                device.FanOn = ov is true;
            UpdateStats();
        });
    }

    /// <summary>按规格把抽屉里的通用属性/通道/电源读一遍，填进对应的行。</summary>
    private async Task LoadSpecPanelValuesAsync(MijiaDevice device)
    {
        if (_client is not { } client || !device.IsOnline) return;
        var query = new List<(string Did, int Siid, int Piid)>();
        foreach (var vm in DrawerSpecAdvancedGroups.SelectMany(g => g.Items))
            query.Add((device.TargetDid, vm.Def.Siid, vm.Def.Piid));
        // 喂食器首屏状态行：打开抽屉就把喂食状态 / 充电中读回来
        foreach (var vm in DrawerFeederStatusProps)
            query.Add((device.TargetDid, vm.Def.Siid, vm.Def.Piid));
        // 耗材卡（电量 / 滤芯）：这些行已从高级设置里拿掉，查询列表得单独补上，否则开抽屉先显示「—」
        if (device.Spec is { } consumableSpec)
            foreach (var c in consumableSpec.ConsumableProps)
                query.Add((device.TargetDid, c.Siid, c.Piid));
        // 顶部读数卡：把能读的指标一起取了，打开抽屉立刻有值
        foreach (var tile in DrawerMetricTiles)
            query.Add((device.TargetDid, tile.Def.Siid, tile.Def.Piid));
        // 传感器状态卡：有人状态 / 无人时长 / 照度（照度可能没勾在卡片外显里，这里单独补读）
        if (device.IsBodySensor && device.Spec is { } sensorSpec)        {
            if (sensorSpec.FindPresenceState() is { } presenceProp)
                query.Add((device.TargetDid, presenceProp.Siid, presenceProp.Piid));
            if (sensorSpec.FindMotionState() is { } motionProp)
                query.Add((device.TargetDid, motionProp.Siid, motionProp.Piid));
            if (sensorSpec.FindNoMotionDuration() is { } idleProp)
                query.Add((device.TargetDid, idleProp.Siid, idleProp.Piid));
            if (sensorSpec.FindSomeoneDuration() is { } activeProp)
                query.Add((device.TargetDid, activeProp.Siid, activeProp.Piid));
            if (sensorSpec.FindIllumination() is { } luxProp)
                query.Add((device.TargetDid, luxProp.Siid, luxProp.Piid));
        }
        // 门窗传感器状态卡：接触状态 + 光照（光照可能没勾在卡片外显里，这里单独补读）
        if (device.IsContactSensor && device.Spec is { } contactSpec)
        {
            if (contactSpec.FindContactState() is { } contactProp)
                query.Add((device.TargetDid, contactProp.Siid, contactProp.Piid));
            if (contactSpec.FindIllumination() is { } lightProp)
                query.Add((device.TargetDid, lightProp.Siid, lightProp.Piid));
        }
        // 浴霸顶部功能按钮：照明 / 夜灯 / 取暖 / 吹风 / 换气与档位、目标温度一次读齐
        if (device.IsBathHeater && device.BathSchema is { } bath)
            foreach (var (siid, piid) in bath.PollKeys())
                query.Add((device.TargetDid, siid, piid));
        // 晾衣架：当前高度与设定高度（打开抽屉就有读数，不用等电机先动一次）
        if (device.AirerSchema is { } airer)
        {
            if (airer.HasPosition) query.Add((device.TargetDid, airer.PositionSiid, airer.PositionPiid));
            if (airer.HasTarget) query.Add((device.TargetDid, airer.TargetSiid, airer.TargetPiid));
        }
        // 热水器：目标水温、洗浴模式与当前水温
        if (device.WaterHeaterSchema is { } heater)
        {
            if (heater.HasTargetTemp) query.Add((device.TargetDid, heater.TempSiid, heater.TempPiid));
            if (heater.HasModes) query.Add((device.TargetDid, heater.ModeSiid, heater.ModePiid));
            if (device.Spec is { } heaterSpec)
            {
                var waterTemp = heaterSpec.Properties.FirstOrDefault(p =>
                    p.Readable && p.Name == "temperature" && p.ServiceName == "water-heater");
                if (waterTemp != null) query.Add((device.TargetDid, waterTemp.Siid, waterTemp.Piid));
            }
        }
        // 电暖器 / 暖风机：目标温度与模式
        if (device.HeaterSchema is { } spaceHeater)
        {
            if (spaceHeater.HasTargetTemp) query.Add((device.TargetDid, spaceHeater.TempSiid, spaceHeater.TempPiid));
            if (spaceHeater.HasModes) query.Add((device.TargetDid, spaceHeater.ModeSiid, spaceHeater.ModePiid));
        }
        // 电饭煲 / 电热水壶：工作状态、温度、剩余时间与控制参数一次读齐
        if (device.CookingSchema is { Valid: true } cooking)
            foreach (var (siid, piid) in cooking.PollKeys())
                query.Add((device.TargetDid, siid, piid));
        // 路由器常用开关与连接状态：打开抽屉就立刻读一轮
        if (device.RouterSchema is { } router)
            foreach (var (siid, piid) in router.PollKeys())
                query.Add((device.TargetDid, siid, piid));
        // 电子围栏：设备群与成员设备的在线状态 / 时长 / 上线方式 / 进群 / 绑定信息一次读齐
        if (device.FenceSchema is { Valid: true } fence)
            foreach (var (siid, piid) in fence.ReadKeys())
                query.Add((device.TargetDid, siid, piid));
        foreach (var ch in device.Channels)
        {
            query.Add((device.TargetDid, ch.Siid, ch.Piid));
            // 工作模式一起读：无线 / 凌动按键没有持久通断态，不能把云端 on 当灯的状态
            if (ch.ModePiid > 0) query.Add((device.TargetDid, ch.Siid, ch.ModePiid));
        }
        if (device.HasPower) query.Add((device.TargetDid, device.PowerSiid, device.PowerPiid));
        // 设备自带的照明开关：打开抽屉就回读一次，顶部开关才是真实状态
        foreach (var auxLight in device.AuxLights)
            query.Add((device.TargetDid, auxLight.Siid, auxLight.Piid));
        // 灯光面板的模式 / 光效不再走高级设置，值要单独补读一组
        if (device.LightSchema is { HasChoices: true } lightSchema)
            foreach (var group in lightSchema.Choices)
                query.Add((device.TargetDid, group.Siid, group.Piid));
        if (query.Count == 0) return;

        var map = await client.ReadPropsAsync(query.Distinct().ToList());
        if (_client == null) return;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!ReferenceEquals(DrawerDevice, device)) return;
            ApplySpecValues(device, map);
            // 刚点过开关还在等目标态落定：这批读数可能还是旧值，别把开关翻回去
            var powerPending = device.PendingUntilMs > Environment.TickCount64;
            foreach (var ch in device.Channels)
            {
                if (ch.ModePiid > 0 &&
                    map.TryGetValue((device.TargetDid, ch.Siid, ch.ModePiid), out var mv) && mv != null)
                    ch.RelayMode = ToInt(mv);
                if (powerPending) continue;
                if (!map.TryGetValue((device.TargetDid, ch.Siid, ch.Piid), out var v)) continue;
                if (ch.IsWirelessKey)
                {
                    // 无线 / 凌动按键：云端 on 只是翻动痕迹，抽屉打开也不能把它当开
                    if (ch.IsOn) ch.IsOn = false;
                    continue;
                }
                ch.IsOn = v is true;
            }
            if (!powerPending) device.SyncOnFromChannels();
            if (!powerPending && device.HasPower &&
                map.TryGetValue((device.TargetDid, device.PowerSiid, device.PowerPiid), out var pv))
                device.IsOn = pv is true;
            device.ApplyAuxLightStates(map);
            // 浴霸的夜灯档依赖照明：先把上面的 IsOn 回填好，再判夜灯亮没亮
            device.ApplyBathStates(map);
            // 晾衣架高度 / 热水器目标水温与洗浴模式：同一批读数里一起回填
            device.ApplyAirerStates(map);
            device.ApplyWaterHeaterStates(map);
            device.ApplyHeaterStates(map);
            device.ApplyCookingStates(map);
            // 电子围栏的设备群与各成员设备状态（与通用属性里的可写配置一并回填）
            device.ApplyFenceStates(map);
            UpdateDrawerMetricTiles(device, map);
            // 打开抽屉这一批值里就带着有人状态与照度，先回填一次，不等下一拍轮询
            ApplySensorState(device, map);
            UpdateStats();
        });
    }

    /// <summary>路由器本地 Web 接口兜底：云端读不到时补 WiFi 名称与局域网地址，不阻塞抽屉。</summary>
    private async Task LoadRouterLocalAsync(MijiaDevice device)
    {
        if (device.RouterSchema is not { Valid: true } schema) return;
        try
        {
            var info = await RouterLocalProbe.ProbeAsync(device.TargetDid);
            if (info == null) return;
            var names = new[] { info.Wifi24, info.Wifi5 }
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!ReferenceEquals(DrawerDevice, device) || !ReferenceEquals(device.RouterSchema, schema)) return;
                schema.ApplyLocal(info.Ip, names.Length > 0 ? string.Join(" / ", names) : null, true);
            });
        }
        catch
        {
            // 本地接口不通就算了，云端链路照常
        }
    }

    /// <summary>
    /// 喂食器首屏面板：份数（只选不下发）、立即喂食、状态行（喂食状态 / 充电中）都提到上面。
    /// 喂食是这类设备唯一的常用操作，埋在折叠的高级设置里等于没有按钮；条目少了，
    /// 高级设置自然就空了，整块不显示。
    /// </summary>
    private void BuildFeederPanel(MijiaDevice device)
    {
        DrawerFeederStatusProps.Clear();
        device.FeederPortions.Clear();
        device.HasFeederPanel = false;
        device.FeederFeedSiid = 0;
        device.FeederFeedPiid = 0;
        var spec = device.Spec;
        if (spec == null) return;

        var feed = spec.Properties.FirstOrDefault(p => p.Writable && p.Name == "manual-feed");
        if (feed is { Options.Count: > 0 })
        {
            foreach (var option in feed.Options)
                device.FeederPortions.Add(new FeederPortionVm { Value = option.Value, Label = option.Label });
            device.FeederFeedSiid = feed.Siid;
            device.FeederFeedPiid = feed.Piid;
            var first = device.FeederPortions[0];
            device.FeederPortion = first.Value;
            first.IsSelected = true;
        }

        // 状态行复用规格行模板（只读），值随轮询回读；电量已在「耗材」卡里，这里不重复
        foreach (var name in new[] { "feed-state", "charging" })
        {
            var prop = spec.Properties.FirstOrDefault(p => !p.Writable && p.Name == name);
            if (prop == null) continue;
            var vm = new SpecPropVm { Device = device, Def = prop };
            foreach (var option in prop.Options)
                vm.Options.Add(new SpecOptionVm { Prop = vm, Def = option });
            vm.InitDefaults();
            DrawerFeederStatusProps.Add(vm);
        }

        // 喂食计划：meal_plan 原始 DP 解出来的时间表；解不出就空着，原始值在「协议能力（调试）」
        var (planItems, rawPlan) = ThirdPartyHub.Instance.TuyaFeederPlanFor(device.TargetDid);
        ApplyFeederPlan(device, planItems);
        device.CanEditFeederPlan = ThirdPartyHub.Instance.TuyaCanEditFeederPlan(device.TargetDid);
        device.FeederPlanPlaceholder = planItems.Count > 0
            ? ""
            : rawPlan.Length > 0 ? "计划格式未识别，原始值见「协议能力（调试）」" : "还没有喂食计划";
        device.IsEditingFeederPlan = false;
        device.FeederPlanDraft.Clear();
        device.FeederPlanMessage = "";

        // 喂食记录不自动拉取：每次打开抽屉都回到「点击查看」，点了才读云端并刷新
        device.FeederLogMonths.Clear();
        device.HasFeederLogs = false;
        device.FeederLogCount = 0;
        device.FeederLogsMessage = "";

        device.HasFeederPortions = device.FeederPortions.Count > 0;
        device.HasFeederPanel = device.FeederPortions.Count > 0 || DrawerFeederStatusProps.Count > 0;
    }

    /// <summary>把计划条目填回只读时间表（保存成功 / 打开抽屉时用）。</summary>
    private static void ApplyFeederPlan(MijiaDevice device, IReadOnlyList<TuyaFeederPlanItem> items)
    {
        device.FeederPlanItems.Clear();
        device.FeederPlanItems.AddRange(items);
        device.HasFeederPlan = items.Count > 0;
        if (device.HasFeederPlan) device.FeederPlanPlaceholder = "";
    }

    /// <summary>选份数只改选中态：必须再点「立即喂食」才下发，点错一次不会多喂一份。</summary>
    [RelayCommand]
    private void SelectFeederPortion(FeederPortionVm? portion)
    {
        if (portion == null || DrawerDevice is not { } device) return;
        device.FeederPortion = portion.Value;
        foreach (var item in device.FeederPortions)
            item.IsSelected = ReferenceEquals(item, portion);
    }

    /// <summary>立即喂食：按当前选中的份数写一次出粮 DP，写完让轮询把状态刷新回来。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task FeedNowAsync()
    {
        if (_client == null || DrawerDevice is not { } device) return;
        if (device.FeederBusy || device.FeederFeedSiid == 0) return;
        if (!device.IsOnline)
        {
            Log($"{device.Name} 离线，指令未下发");
            return;
        }
        device.FeederBusy = true;
        device.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetPropAsync(device.TargetDid, device.FeederFeedSiid, device.FeederFeedPiid,
                device.FeederPortion);
            Log($"{device.Name} · 立即喂食 {device.FeederPortion} 份");
        }
        catch (Exception ex)
        {
            Log($"{device.Name} · 立即喂食失败：{ex.Message}");
        }
        finally
        {
            device.FeederBusy = false;
        }
    }

    /// <summary>
    /// 喂食记录：涂鸦云设备日志只保留近 7 天，这里用 start_row_key 翻页把 7 天内的记录取全，
    /// 并进本机存档（data\feeder.db）；界面展示「本机存档 + 本次云端」去重后的全部记录，
    /// 超过 7 天的旧记录也能继续看到。项目没开「设备日志」权限时把原因原样显示出来。
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task LoadFeederHistoryAsync()
    {
        if (DrawerDevice is not { } device || device.FeederHistoryBusy) return;
        device.FeederHistoryBusy = true;
        device.FeederLogsMessage = "";
        try
        {
            var result = await ThirdPartyHub.Instance
                .ReadTuyaFeederHistoryAsync(device.TargetDid, CancellationToken.None);
            if (result.Ok && result.Items.Count > 0)
                FeederHistoryStore.Merge(device.TargetDid,
                    result.Items.Select(i => new FeederHistoryRecord(i.Time, i.Portion, i.Manual)));

            // 本机存档 + 本次云端（按 时间 + 类型 + 份数 去重）；存档读不出来时至少把云端这批显示出来
            var merged = new Dictionary<(long, bool, int), FeederHistoryRecord>();
            foreach (var record in FeederHistoryStore.ReadAll(device.TargetDid)) merged[FeedLogKey(record)] = record;
            foreach (var (time, _, portion, manual) in result.Items)
            {
                var record = new FeederHistoryRecord(time, portion, manual);
                merged[FeedLogKey(record)] = record;
            }
            var entries = merged.Values
                .OrderByDescending(r => r.Time)
                .Select(r => new FeederLogEntry
                {
                    Time = r.Time,
                    Portion = r.Portion,
                    IsManual = r.Manual,
                    Text = r.Manual ? $"手动出粮 {r.Portion} 份" : $"喂食 {r.Portion} 份",
                })
                .ToList();

            HashSet<DateTime>? expandedDays = device.FeederLogMonths.Count > 0
                ? CollectExpandedFeederDays(device)
                : null;
            RebuildFeederLogGroups(device, entries, expandedDays);
            device.FeederLogsMessage = result.Ok && entries.Count > 0 ? "" : result.Message;
        }
        catch (Exception ex)
        {
            device.FeederLogsMessage = $"读不到喂食记录：{ex.Message}";
        }
        finally
        {
            device.HasFeederLogs = device.FeederLogMonths.Count > 0;
            device.FeederHistoryBusy = false;
        }
    }

    private static (long, bool, int) FeedLogKey(FeederHistoryRecord record) =>
        (new DateTimeOffset(DateTime.SpecifyKind(record.Time, DateTimeKind.Local)).ToUnixTimeMilliseconds(),
            record.Manual, record.Portion);

    private static HashSet<DateTime> CollectExpandedFeederDays(MijiaDevice device) =>
        device.FeederLogMonths
            .SelectMany(m => m.Days)
            .Where(d => d.IsExpanded)
            .Select(d => d.Date)
            .ToHashSet();

    /// <summary>
    /// 把记录按「年-月 → 天」重新分组：新月份 / 新的一天排前面；默认只展开「今天」，
    /// 刷新时保持用户已经展开过的那几天不变。
    /// </summary>
    private static void RebuildFeederLogGroups(
        MijiaDevice device, List<FeederLogEntry> entries, HashSet<DateTime>? expandedDays)
    {
        device.FeederLogMonths.Clear();
        var sorted = entries.OrderByDescending(e => e.Time).ToList();
        device.FeederLogCount = sorted.Count;
        if (sorted.Count == 0) return;

        var today = DateTime.Today;
        var weekNames = new[] { "周日", "周一", "周二", "周三", "周四", "周五", "周六" };
        foreach (var monthGroup in sorted.GroupBy(e => new DateTime(e.Time.Year, e.Time.Month, 1)))
        {
            var month = new FeederLogMonthVm { Title = $"{monthGroup.Key.Year}年{monthGroup.Key.Month}月" };
            foreach (var dayGroup in monthGroup.GroupBy(e => e.Time.Date))
            {
                var day = dayGroup.Key;
                var dayEntries = dayGroup.OrderByDescending(e => e.Time).ToList();
                string title;
                if (day == today) title = $"今天 · {day.Month}月{day.Day}日 {weekNames[(int)day.DayOfWeek]}";
                else if (day == today.AddDays(-1)) title = $"昨天 · {day.Month}月{day.Day}日 {weekNames[(int)day.DayOfWeek]}";
                else if (day.Year == today.Year) title = $"{day.Month}月{day.Day}日 {weekNames[(int)day.DayOfWeek]}";
                else title = $"{day.Year}年{day.Month}月{day.Day}日 {weekNames[(int)day.DayOfWeek]}";
                var vm = new FeederLogDayVm
                {
                    Date = day,
                    DayTitle = title,
                    Summary = $"{dayEntries.Count} 次 · {dayEntries.Sum(e => e.Portion)} 份",
                    IsExpanded = expandedDays != null ? expandedDays.Contains(day) : day == today,
                };
                foreach (var entry in dayEntries) vm.Entries.Add(entry);
                month.Days.Add(vm);
            }
            device.FeederLogMonths.Add(month);
        }
    }

    [RelayCommand]
    private void ToggleFeederLogDay(FeederLogDayVm? day)
    {
        if (day != null) day.IsExpanded = !day.IsExpanded;
    }

    // ---- 喂食计划编辑：抽屉里直接改时间 / 份数 / 星期，保存后编码成 meal_plan 原始 DP 下发 ----

    [RelayCommand]
    private void StartEditFeederPlan()
    {
        if (DrawerDevice is not { } device || !device.CanEditFeederPlan) return;
        device.FeederPlanDraft.Clear();
        var (items, _) = ThirdPartyHub.Instance.TuyaFeederPlanFor(device.TargetDid);
        foreach (var item in items)
            device.FeederPlanDraft.Add(new FeederPlanEntryVm(item.Hour, item.Minute, item.Portion, item.DaysMask));
        device.FeederPlanMessage = items.Count == 0 ? "点「添加一条」新建喂食时间" : "";
        device.IsEditingFeederPlan = true;
    }

    [RelayCommand]
    private void CancelEditFeederPlan()
    {
        if (DrawerDevice is not { } device) return;
        device.IsEditingFeederPlan = false;
        device.FeederPlanDraft.Clear();
        device.FeederPlanMessage = "";
    }

    [RelayCommand]
    private void AddFeederPlanEntry()
    {
        if (DrawerDevice is not { } device) return;
        if (device.FeederPlanDraft.Count >= TuyaFeederPlan.MaxEntries)
        {
            device.FeederPlanMessage = $"喂食计划最多 {TuyaFeederPlan.MaxEntries} 条";
            return;
        }
        // 默认每天 08:00 1 份，用户改完时间 / 份数 / 星期再保存
        device.FeederPlanDraft.Add(new FeederPlanEntryVm(8, 0, 1, 0x7F));
        device.FeederPlanMessage = "";
    }

    [RelayCommand]
    private void RemoveFeederPlanEntry(FeederPlanEntryVm? entry)
    {
        if (DrawerDevice is not { } device || entry == null) return;
        device.FeederPlanDraft.Remove(entry);
        device.FeederPlanMessage = device.FeederPlanDraft.Count == 0 ? "至少保留一条喂食计划" : "";
    }

    [RelayCommand]
    private void ToggleFeederDay(FeederDayVm? day)
    {
        if (DrawerDevice is not { } device) return;
        day?.Entry.ToggleDay(day);
        if (device.FeederPlanMessage.Length > 0)
            device.FeederPlanMessage = device.FeederPlanDraft.Count == 0 ? "至少保留一条喂食计划" : "";
    }

    /// <summary>
    /// 保存喂食计划：校验 → 编码下发 meal_plan → 短轮询云端状态等设备回报，
    /// 3 秒内没等到就直接按刚下发的计划更新界面；失败留在编辑态并显示原因。
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SaveFeederPlanAsync()
    {
        if (DrawerDevice is not { } device || device.FeederPlanBusy) return;
        if (device.FeederPlanDraft.Count == 0)
        {
            device.FeederPlanMessage = "至少保留一条喂食计划";
            return;
        }
        if (device.FeederPlanDraft.Any(e => !e.HasDay))
        {
            device.FeederPlanMessage = "每条计划至少选一天";
            return;
        }
        if (!device.IsOnline)
        {
            device.FeederPlanMessage = "设备离线，喂食计划未下发";
            return;
        }

        device.FeederPlanBusy = true;
        device.FeederPlanMessage = "";
        try
        {
            var items = device.FeederPlanDraft.Select(e => e.ToItem())
                .OrderBy(i => i.Hour).ThenBy(i => i.Minute).ThenBy(i => i.DaysMask).ToList();
            var raw = await ThirdPartyHub.Instance.WriteTuyaFeederPlanAsync(device.TargetDid, items, CancellationToken.None);

            var confirmed = false;
            for (var attempt = 0; attempt < 5 && !confirmed; attempt++)
            {
                await Task.Delay(600);
                try
                {
                    var reported = await ThirdPartyHub.Instance.RefreshTuyaFeederPlanAsync(device.TargetDid, CancellationToken.None);
                    var parsed = TuyaFeederPlan.ParseItems(reported);
                    if (parsed.Count > 0 && TuyaFeederPlan.Encode(parsed) == raw)
                    {
                        ApplyFeederPlan(device, parsed);
                        confirmed = true;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // 单次回读失败不打断保存：下一拍再试，最后用刚下发的计划兜底
                }
            }
            if (!confirmed) ApplyFeederPlan(device, items);

            device.IsEditingFeederPlan = false;
            device.FeederPlanDraft.Clear();
            device.FeederPlanMessage = "喂食计划已保存";
            Log($"{device.Name} · 喂食计划已更新（{items.Count} 条）");
        }
        catch (Exception ex)
        {
            device.FeederPlanMessage = $"保存失败：{ex.Message}";
            Log($"{device.Name} · 保存喂食计划失败：{ex.Message}");
        }
        finally
        {
            device.FeederPlanBusy = false;
        }
    }

    /// <summary>
    /// 把「写一次即触发」的写-only 属性收成一条确认按钮，挂进顶部快捷操作格：
    /// 出粮份数（manual_feed）按滑杆当前选的份数下发，复位开关（factory_reset）确认后写 true。
    /// 这些属性没有可读状态，留在高级设置里只会显示成一行静态文本，用户无法直接操作。
    /// </summary>
    private void BuildTriggerActions(MijiaDevice device, DeviceSpec spec, Dictionary<int, string> groupTitles)
    {
        var existing = DrawerSpecAdvancedActions
            .Where(a => a.Prop is not null)
            .Select(a => a.Prop!.Def)
            .ToHashSet();

        foreach (var prop in spec.Properties)
        {
            if (!prop.Writable || existing.Contains(prop)) continue;
            if (!IsTriggerProp(prop, out var actionName, out var actionDesc)) continue;

            var vm = new SpecPropVm
            {
                Device = device,
                Def = prop,
                SliderCommit = ScheduleSpecCommit,
                ChoiceCommit = (p, v) =>
                {
                    p.Arm();
                    var opt = p.Options.FirstOrDefault(o => o.Value == v);
                    if (opt is not null) _ = SetSpecChoiceAsync(opt);
                }
            };
            foreach (var opt in prop.Options)
                vm.Options.Add(new SpecOptionVm { Prop = vm, Def = opt });
            vm.InitDefaults();

            var serviceTitle = groupTitles.TryGetValue(prop.Siid, out var title) ? title : prop.ServiceDesc;
            DrawerSpecAdvancedActions.Add(new SpecActionVm
            {
                Device = device,
                Def = new SpecActionDef
                {
                    Siid = prop.Siid,
                    Aiid = 0,
                    Name = actionName,
                    Desc = actionDesc,
                    ServiceDesc = serviceTitle
                },
                Prop = vm,
                GroupTitle = SpecActionPresentation.GroupOf(actionDesc)
            });
        }
    }

    /// <summary>把当前动作列表排成新快捷操作布局：主操作大按钮、两枚常用方钮、其余按语义分组。</summary>
    private void RebuildQuickActionLayout()
    {
        DrawerActionGroups.Clear();
        DrawerFeaturedAction = null;
        DrawerPrimarySlot1 = null;
        DrawerPrimarySlot2 = null;

        var remaining = DrawerSpecAdvancedActions.ToList();
        if (remaining.Count == 0) return;

        var featured = remaining
            .Where(a => SpecActionPresentation.FeaturedScore(a.Def.Desc) > 0)
            .OrderByDescending(a => SpecActionPresentation.FeaturedScore(a.Def.Desc))
            .ThenBy(a => a.Def.Desc.Length)
            .FirstOrDefault();
        // 没有明显的「开始 / 启动」主操作（如路由器只有重启）时整排都收进分组列表，不强推大按钮
        if (featured == null)
        {
            AddActionGroups(remaining);
            return;
        }

        DrawerFeaturedAction = featured;
        remaining.Remove(featured);

        SpecActionVm? PickPrimary()
        {
            var pick = remaining
                .Where(a => SpecActionPresentation.PrimaryTileScore(a.Def.Desc) > 0)
                .OrderByDescending(a => SpecActionPresentation.PrimaryTileScore(a.Def.Desc))
                .FirstOrDefault();
            if (pick != null) remaining.Remove(pick);
            return pick;
        }

        DrawerPrimarySlot1 = PickPrimary();
        DrawerPrimarySlot2 = PickPrimary();
        AddActionGroups(remaining);
    }

    private void AddActionGroups(List<SpecActionVm> actions)
    {
        DrawerActionGroups.Clear();
        if (actions.Count == 0) return;
        var indexed = actions.Select((a, i) => (Action: a, Index: i));
        var groups = indexed
            .GroupBy(x => x.Action.GroupTitle)
            .OrderBy(g => SpecActionPresentation.GroupOrder(g.Key))
            .ThenBy(g => g.Min(x => x.Index))
            .ToList();
        var hideOtherTitle = groups.Count == 1 && groups[0].Key == SpecActionPresentation.GroupOther;
        foreach (var group in groups)
        {
            DrawerActionGroups.Add(new SpecActionGroupVm
            {
                Title = group.Key,
                ShowTitle = !hideOtherTitle,
                Items = group.OrderBy(x => x.Index).Select(x => x.Action).ToList()
            });
        }
    }

    /// <summary>刷新耗材卡数据：电量项单独拿出来画圆环，其余耗材铺两列进度格。</summary>
    private void RefreshDrawerConsumables(MijiaDevice device)
    {
        DrawerOtherConsumables.Clear();
        DrawerBatteryConsumable = null;
        if (device.Consumables.Count == 0)
        {
            OnPropertyChanged(nameof(HasDrawerOtherConsumables));
            return;
        }
        var battery = device.Consumables.FirstOrDefault(c => c.IsBattery);
        if (battery != null) DrawerBatteryConsumable = battery;
        foreach (var c in device.Consumables)
            if (!ReferenceEquals(c, battery)) DrawerOtherConsumables.Add(c);
        OnPropertyChanged(nameof(HasDrawerOtherConsumables));
    }

    /// <summary>
    /// 识别「写一次即触发」的属性：出粮份数按滑杆数值下发，复位类布尔确认后写 true。
    /// 返回动作短名与按钮文案；不是触发项时返回 false。
    /// </summary>
    private static bool IsTriggerProp(SpecPropertyDef p, out string actionName, out string actionDesc)
    {
        actionName = "";
        actionDesc = "";

        // 已经铺成快选按钮的属性（出粮份数这类）本身就是直接操作，不再收成顶部动作格
        if (!p.IsBool && p.Options.Count > 0) return false;

        // 出粮 / 投喂份数：写几份就出几份，滑杆选完点按钮下发
        if (p.Name is "manual-feed" or "manual_feed" or "feed-num" or "feed_num" or "portion" or "pour-size")
        {
            actionName = "manual-feed";
            actionDesc = "立即出粮";
            return true;
        }

        // 恢复出厂 / 复位：布尔写-only，确认后下发 true，属于危险动作
        if (p.IsBool && p.Name is "factory-reset" or "factory_reset" or "reset" or "restore-factory")
        {
            actionName = "factory-reset";
            actionDesc = "恢复出厂设置";
            return true;
        }

        return false;
    }

    /// <summary>只读属性只有在有信息量时才列出：布尔/枚举状态、温湿度等读数、电源类指标。</summary>
    private static readonly HashSet<string> MetricPropNames = new(StringComparer.Ordinal)
    {
        "temperature", "relative-humidity", "humidity", "pm2.5", "pm2.5-density", "pm10",
        "pm10-density", "pm1", "pm1-density", "illuminance",
        "co2", "co2-density", "tvoc", "tvoc-density", "voc-density", "hcho", "hcho-density",
        "noise", "noise-decibel", "dust", "dust-density", "tds-in", "tds-out", "air-quality", "water-level",
        "electric-power", "power", "surge-power", "power-consumption", "energy-consumption",
        "voltage", "electric-voltage", "electric-current", "current", "motion-detected",
        "contact-state", "occupancy", "smoke-state", "leak", "door-state", "submersion-state"
    };

    /// <summary>
    /// 按规格重建抽屉的「高级设置」：侧边栏主体只放常用控制卡，
    /// 其余规格属性收进折叠区；无入参动作另外提到顶部的快捷操作格，
    /// 专门卡片已覆盖的属性不再重复列出。
    /// </summary>
    private void BuildSpecPanel(MijiaDevice device)
    {
        DrawerSpecAdvancedGroups.Clear();
        DrawerSpecAdvancedActions.Clear();
        DrawerActionGroups.Clear();
        DrawerFeaturedAction = null;
        DrawerPrimarySlot1 = null;
        DrawerPrimarySlot2 = null;
        DrawerMetricTiles.Clear();
        RefreshDrawerConsumables(device);
        var spec = device.Spec;
        var aiGenerated = spec?.AiGenerated == true;
        DrawerAiPanelActive = aiGenerated;
        ShowDrawerAiPrompt = device.IsThirdParty && !aiGenerated
                             && ThirdPartyHub.Instance.CanOptimizeDevice(device.TargetDid);
        if (spec == null)
        {
            AdvancedPanelTitle = "高级设置";
            HasAdvancedPanel = false;
            HasAdvancedActions = false;
            HasDrawerMetricTiles = false;
            DrawerSpecActionColumns = 3;
            return;
        }

        BuildMetricTiles(device);
        // 喂食器：份数选择、立即喂食与状态行提到首屏，高级设置里不再重复铺
        BuildFeederPanel(device);
        // 传感器状态文案带「已持续 / 已无人 X 分钟」，每次打开按当前时刻重算一遍
        if (device.IsBodySensor) device.RefreshSensorText(DateTime.Now);

        // 按 siid 分组：多路面板的规格里会有多个同名服务（Light 1/2/3、Curtain 1/2），
        // 按描述分组会把它们并成一张卡，出现多行同名的滑杆。
        // 耗材卡（滤芯/电量）已经单独列出，高级设置里不再重复铺这些只读行
        var consumableKeys = spec.ConsumableProps.Select(c => (c.Siid, c.Piid)).ToHashSet();
        var props = spec.Properties
            .Where(p => !consumableKeys.Contains((p.Siid, p.Piid)) && ShouldShowProp(device, p, spec.AiGenerated))
            .ToList();
        var groupTitles = new Dictionary<int, string>();
        if (spec.AiGenerated)
        {
            // AI 面板按模型给的分组归并：同一组可能跨多个服务（开关在 2、档位在 32），
            // 不能再按 siid 切，否则会出现「常用控制 1 / 常用控制 2」把一组拆散。
            foreach (var group in props.GroupBy(p =>
                         string.IsNullOrWhiteSpace(p.ServiceDesc) ? "AI 优化" : p.ServiceDesc.Trim()))
            {
                DrawerSpecAdvancedGroups.Add(new SpecGroupVm
                {
                    Title = group.Key,
                    Items = BuildPropVms(device, group.ToList(), ScheduleSpecCommit)
                });
            }
        }
        else
        {
            var groups = props.GroupBy(p => p.Siid).ToList();
            var descCounts = groups
                .GroupBy(g => g.First().ServiceDesc)
                .ToDictionary(g => g.Key, g => g.Count());
            var descSeq = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var group in groups)
            {
                var desc = group.First().ServiceDesc;
                var title = desc;
                if (descCounts.TryGetValue(desc, out var total) && total > 1)
                {
                    descSeq[desc] = descSeq.GetValueOrDefault(desc) + 1;
                    title = $"{desc} {descSeq[desc]}";
                }

                var groupTitle = string.IsNullOrWhiteSpace(title) ? "属性" : title;
                groupTitles[group.Key] = groupTitle;
                DrawerSpecAdvancedGroups.Add(new SpecGroupVm
                {
                    Title = groupTitle,
                    Items = BuildPropVms(device, group.ToList(), ScheduleSpecCommit)
                });
            }
        }

        var actions = spec.Actions
            .Where(a => a.InputCount == 0 && ShouldShowAction(device, spec, a))
            .ToList();

        // 路由器：不同型号的云端规格有的带 reboot 动作、有的没带，同一排路由一台有「重启」一台没有。
        // 标准路由服务的重启固定是 2/1，缺了就给这台补一枚；动作本身的确认、下发走同一套。
        if (device.IsRouter && !actions.Any(IsRebootAction))
        {
            actions.Add(new SpecActionDef
            {
                Siid = 2,
                Aiid = 1,
                Name = "reboot",
                Desc = "重启",
                ServiceDesc = "路由器"
            });
        }

        // 写-only 的触发项：出粮份数 / 复位开关这类属性没有持久状态，滑杆翻一下就触发一次，
        // 界面上必须给一条「执行」按钮，而不是让用户对着只读状态干瞪眼。
        // 它们先占动作格，下面真正的米家无入参动作再按同名服务区分标题。
        BuildTriggerActions(device, spec, groupTitles);

        var actionCounts = actions.GroupBy(a => a.Desc).ToDictionary(g => g.Key, g => g.Count());
        foreach (var action in actions)
        {
            // 同名动作出现在多个服务里才加「服务 · 」前缀；新布局里标签用短名，分组标题负责区分来源
            var duplicated = actionCounts[action.Desc] > 1 && groupTitles.TryGetValue(action.Siid, out var serviceTitle);
            var title = duplicated ? $"{groupTitles[action.Siid]} · {action.Desc}" : action.Desc;

            DrawerSpecAdvancedActions.Add(new SpecActionVm
            {
                Device = device,
                Def = action,
                TitleOverride = duplicated ? title : null,
                GroupTitle = duplicated ? groupTitles[action.Siid] : SpecActionPresentation.GroupOf(action.Desc)
            });
        }

        RebuildQuickActionLayout();
        AdvancedPanelTitle = spec.AiGenerated
            ? "AI 优化面板"
            : device.Did.StartsWith("haier:", StringComparison.OrdinalIgnoreCase)
              || (device.Did.StartsWith("midea:", StringComparison.OrdinalIgnoreCase) && device.IsWaterPurifier)
                ? "高级设置"
                : device.IsThirdParty ? "AI 优化" : "高级设置";
        HasAdvancedPanel = DrawerSpecAdvancedGroups.Count > 0;
        HasAdvancedActions = DrawerSpecAdvancedActions.Count > 0;
        // AI 优化面板生成后直接摊开，让用户一眼看到这次重排了哪些字段；
        // 涂鸦 / 海尔这类本地合成的规格属性也不多，保留原来的自动展开规则
        if (spec.AiGenerated && DrawerSpecAdvancedGroups.Count > 0)
            IsAdvancedExpanded = true;
        else if ((device.Did.StartsWith("tuya:", StringComparison.OrdinalIgnoreCase)
                  || device.Did.StartsWith("haier:", StringComparison.OrdinalIgnoreCase)
                  || (device.Did.StartsWith("midea:", StringComparison.OrdinalIgnoreCase) && device.IsWaterPurifier))
                 && DrawerSpecAdvancedGroups.Count is > 0 and <= 3)
            IsAdvancedExpanded = true;
        // 顶部动作格的列数：最多三列；2 枚并一排、4 枚排成 2×2，末尾不留半行空格
        DrawerSpecActionColumns = DrawerSpecAdvancedActions.Count switch
        {
            <= 1 => 1,
            2 or 4 => 2,
            _ => 3
        };
    }

    /// <summary>详情顶部的读数卡：把这台设备规格里能读的指标各铺一枚，值随轮询刷新；
    /// 卡片自己就是开关，点一下决定它显不显示在主页设备卡上。</summary>
    private void BuildMetricTiles(MijiaDevice device)
    {
        DrawerMetricTiles.Clear();
        var selected = CardMetricsCatalog.EffectiveNames(device);
        foreach (var p in CardMetricsCatalog.Candidates(device))
        {
            // 点亮状态必须拿归一后的标准键去比（selected 里存的是 pm2.5 / relative-humidity 这类键），
            // 拿规格原始短名（pm2.5-density、co2-density……）比会永远对不上：
            // 读数早就在卡片上了，这里却一直显示没点亮
            var tile = new MetricTileVm
            {
                Def = p,
                NameOverride = CardMetricsCatalog.MetricKeyFor(device, p)
            };
            // 有人 / 无人是状态量：标题统一写「有人/无人」，值直接是「有人」「无人」；
            // 状态卡已经读到过就先用它铺上，别让读数卡先挂一会儿「—」
            if (CardMetricsCatalog.IsPresenceProp(p))
            {
                tile.TitleOverride = "有人/无人";
                if (device.SensorStateKnown)
                    tile.ValueText = device.SensorActive ? "有人" : "无人";
            }
            // 水浸 / 烟雾 / 燃气：规格里的 desc 常只写「Status」，标题按指标改成人话
            else if (CardMetricsCatalog.IsSafetyStateMetric(tile.Name))
            {
                tile.TitleOverride = CardMetricsCatalog.StateMetricTitle(tile.Name);
            }
            // 电水壶的温度是水温：标题写「水温」，别和室温混在一起
            else if (CardMetricsCatalog.IsKettleWaterTemp(device, p))
            {
                tile.TitleOverride = "水温";
            }
            // 鱼缸的水温同理：标题统一写「水温」
            else if (CardMetricsCatalog.IsFishTankWaterTemp(device, p))
            {
                tile.TitleOverride = "水温";
            }
            // 计数器不可信的设备（第三方插座会归零），一打开就按云端今天的电量铺，别先闪一下假底数；
            // 计数器可信时写明「累计」，别让人把这台设备的总电量当成今天用了多少
            if (IsCounterMetric(p))
            {
                var daily = UseDailyEnergy(device);
                tile.IsDailyEnergy = daily;
                tile.TitleOverride = daily ? "日耗电量" : "累计耗电量";
                if (daily) tile.ValueText = FormatDailyKwh(CloudTodayOf(device.TargetDid) ?? 0);
            }
            tile.IsShown = selected.Contains(tile.Name);
            // 路由器云端读数常常回不来：先别铺三张「—」，等首轮读到再露出来
            tile.IsVisible = !device.IsRouter;
            DrawerMetricTiles.Add(tile);
        }
        HasDrawerMetricTiles = DrawerMetricTiles.Any(t => t.IsVisible);
        // 只有事件的人体传感器：打开详情就查一次事件记录，读数卡不用先挂一会儿「—」
        if (device.IsEventOnlySensor) _ = PollSensorEventsAsync(force: true);
        var label = CardMetricsCatalog.TypeLabel(device);
        // 说明只留最短的一句，改动影响哪些设备收进悬停提示，不在正文里堆两行
        MetricTilesHint = "点亮房子即在主页显示";
        MetricTilesHintTip = $"改动对{label}类设备一起生效。";
    }

    /// <summary>「耗电量」这类累计电量读数的标准键（energy-consumption 等别名也归到这一个）。</summary>
    private static bool IsCounterMetric(SpecPropertyDef p) =>
        CardMetricsCatalog.StandardMetricName(p.Name) == "power-consumption";

    /// <summary>
    /// 设备自称的累计电量已经小于云端今天的用电量：这个计数器不可能是真的（被清零，或者根本不累加）。
    /// 这时读数卡改成云端今天的用电，不给用户一个「0.01 度」的假电表底数。
    /// </summary>
    private bool UseDailyEnergy(MijiaDevice device) =>
        _cloudEnergy.TryGetValue(device.TargetDid, out var energy)
        && energy.HasData
        && (device.EnergyKwh is not { } counter || (CloudTodayOf(device.TargetDid) ?? 0) > counter + 0.005);

    /// <summary>今日电量文案：超过 100 度不显示小数，小于 100 保留到两位。</summary>
    private static string FormatDailyKwh(double kwh) =>
        kwh >= 100 ? $"{kwh:0}度" : $"{kwh:0.##}度";

    /// <summary>用本轮读到的原始值刷新读数卡；没读到的保持上一次的值。</summary>
    private void UpdateDrawerMetricTiles(MijiaDevice device,
        Dictionary<(string Did, int Siid, int Piid), object?> map)
    {
        if (!ReferenceEquals(DrawerDevice, device)) return;
        var networkRatio = EnergyScaleStore.RatioOf(ScaleKind.Network, device.TargetDid);
        foreach (var tile in DrawerMetricTiles)
        {
            // 累计计数器不可信时改走云端今日电量：显示口径和标题一起换，别让「0.01 度」继续挂着
            if (IsCounterMetric(tile.Def))
            {
                var daily = UseDailyEnergy(device);
                if (tile.IsDailyEnergy != daily)
                {
                    tile.IsDailyEnergy = daily;
                    tile.TitleOverride = daily ? "日耗电量" : "累计耗电量";
                }
                if (daily)
                {
                    tile.ValueText = FormatDailyKwh(CloudTodayOf(device.TargetDid) ?? 0);
                    continue;
                }
            }
            // 有人 / 无人是 bool 或枚举状态，按状态文案铺，不走数值格式化
            if (CardMetricsCatalog.IsPresenceProp(tile.Def))
            {
                if (map.TryGetValue((device.TargetDid, tile.Def.Siid, tile.Def.Piid), out var pr) && pr != null)
                    tile.ValueText = CardMetricsCatalog.FormatPresence(tile.Def, pr);
                continue;
            }
            // 水浸 / 烟雾 / 燃气：状态量按「漏水 / 正常」「报警 / 正常」「漏气报警」铺
            if (CardMetricsCatalog.IsSafetyStateMetric(tile.Name))
            {
                if (map.TryGetValue((device.TargetDid, tile.Def.Siid, tile.Def.Piid), out var sr) && sr != null)
                    tile.ValueText = CardMetricsCatalog.FormatStateText(tile.Name, tile.Def, sr);
                continue;
            }
            if (!map.TryGetValue((device.TargetDid, tile.Def.Siid, tile.Def.Piid), out var raw) || raw == null)
                continue;
            tile.ValueText = CardMetricsCatalog.FormatRaw(tile.Def, raw, networkRatio);
            // 路由器卡片先收起；第一项真读数到了再露出来
            if (tile.ValueText != "—") tile.IsVisible = true;
        }
        HasDrawerMetricTiles = DrawerMetricTiles.Any(t => t.IsVisible);
    }

    /// <summary>切换一张读数卡的「主页可见」状态；写回按类型保存，并让同类设备立刻按新配置刷新。</summary>
    [RelayCommand]
    private void ToggleMetricTile(MetricTileVm? item)
    {
        if (item == null || DrawerDevice == null) return;
        var typeKey = CardMetricsCatalog.TypeKey(DrawerDevice);
        var current = CardMetricsCatalog.EffectiveNames(typeKey).ToList();
        if (!current.Remove(item.Name)) current.Add(item.Name);
        AppSettingsStore.SetCardMetrics(typeKey, current);
        AfterCardMetricsChanged(typeKey);
    }

    /// <summary>恢复该类型的默认外显（插座=功率，其余=温度+湿度）。</summary>
    [RelayCommand]
    private void ResetCardMetrics()
    {
        if (DrawerDevice == null) return;
        var typeKey = CardMetricsCatalog.TypeKey(DrawerDevice);
        AppSettingsStore.ClearCardMetrics(typeKey);
        AfterCardMetricsChanged(typeKey);
    }

    private void AfterCardMetricsChanged(string typeKey)
    {
        var selected = CardMetricsCatalog.EffectiveNames(typeKey);
        // 卡片副标题当场按新配置重拼，不等下一拍轮询：否则刚关掉的读数会继续挂在卡片上，
        // 看上去就是「详情里没点亮，主页/桌面照样显示」。重拼只动副标题，
        // 温湿度读数本身（TemperatureC / Humidity）不动，环境概览不会闪空
        foreach (var d in _allDevices) RebuildCardSubtitle(d);
        foreach (var vm in DrawerMetricTiles) vm.IsShown = selected.Contains(vm.Name);
        RecomputeEnvironment();
        // 刚点亮「有人/无人」时立刻补一次事件推算，卡片上不用等下一拍
        if (DrawerDevice?.IsEventOnlySensor == true) _ = PollSensorEventsAsync(force: true);
        if (_client != null && IsLoggedIn) _ = RefreshStatesAsync(includeMetrics: true);
    }

    private List<SpecPropVm> BuildPropVms(MijiaDevice device, List<SpecPropertyDef> defs, Action<SpecPropVm> commit)
    {
        var items = new List<SpecPropVm>(defs.Count);
        foreach (var def in defs)
        {
            var vm = new SpecPropVm
            {
                Device = device,
                Def = def,
                SliderCommit = commit,
                ChoiceCommit = (p, v) =>
                {
                    p.Arm();
                    var opt = p.Options.FirstOrDefault(o => o.Value == v);
                    if (opt is not null) _ = SetSpecChoiceAsync(opt);
                },
                ColorPick = PickSpecColorAsync
            };
            foreach (var opt in def.Options)
                vm.Options.Add(new SpecOptionVm { Prop = vm, Def = opt });
            vm.InitDefaults();
            items.Add(vm);
        }
        return items;
    }

    private static bool ShouldShowProp(MijiaDevice device, SpecPropertyDef p, bool aiGenerated = false)
    {
// 规格里读不出可用档位（路由器加密强度这类只有一档空名字的枚举）：
        // 画出来也选不出别的，直接收起；属性本身仍留给场景/自动化按数值下发
        if (p.HideFromPanel) return false;

        // 写-only 触发项（出粮份数 / 复位开关）已收成顶部快捷操作按钮，高级设置里不再重复铺一行
        if (p.Writable && IsTriggerProp(p, out _, out _)) return false;

        // AI 优化面板是单独贴在详情里的规格，不和专用卡去重：否则空调 / 扫地机的同名属性会被收掉
        if (aiGenerated)
        {
            if (p.Writable && p.Kind == SpecControlKind.Value) return false;
            return p.Desc != p.Name;
        }

        // 喂食器的份数与状态已经在首屏「喂食」面板里：条目少时整块高级设置自然不出现
        if (device.HasFeederPanel && p.Name is "manual-feed" or "feed-state" or "charging") return false;

        // 虚拟子设备只是父设备的一路通道，别把父设备的灯/窗帘服务也铺到它身上
        if (device.IsVirtual && p.Siid != device.ChannelSiid) return false;

        // 浴霸顶部功能按钮 / 档位 / 目标温度已经覆盖的属性，高级设置不再重复铺一条
        if (device.IsBathHeater && device.BathSchema is { } bath && bath.Covers(p)) return false;

        // 路由器的连接信息与常用开关已在专用卡片里，高级设置不再重复铺一遍
        if (device.IsRouter && device.RouterSchema is { } router && router.Covers(p)) return false;

        // 电子围栏：设备群与成员设备的在线状态 / 时长 / 绑定信息已在「设备群」卡里，高级设置不再重复
        if (device.FenceSchema is { Valid: true } fence && fence.Covers(p)) return false;

        // 整机电源/多路通道已在专门卡片里展示
        if (device.HasPower && p.Siid == device.PowerSiid && p.Piid == device.PowerPiid) return false;
        // 设备自带的照明开关已提到详情顶部的开关卡
        if (device.AuxLights.Any(l => l.Siid == p.Siid && l.Piid == p.Piid)) return false;
        if (p.InSwitchService) return false;

        // 灯/空调/窗帘的专门滑杆与按钮已覆盖这些属性（浴霸的照明滑杆也走同一块灯光面板）
        if (device.ShowLightPanel && BathHeaterSchema.IsLightService(p.ServiceName) &&
            (p.Name is "brightness" or "color-temperature")) return false;
        // 模式 / 光效已经在灯光面板铺成按钮，高级设置里不再重复一条下拉
        if (device.ShowLightPanel && device.LightSchema is { HasChoices: true } lightChoices &&
            lightChoices.Choices.Any(g => g.Siid == p.Siid && g.Piid == p.Piid)) return false;
        if (device.IsAc && p.Name is "mode" or "target-temperature" or "fan-level") return false;
        // 风扇（含风扇灯）的档位/摆风/模式/风扇开关已由专门面板展示，高级设置里不再重复
        if (device.HasFanPanel && p.Name is "fan-level" or "speed-level" or "wind-level" or "mode"
            or "fan-mode" or "horizontal-swing" or "vertical-swing" or "swing") return false;
        if (device.HasFanPanel && device.FanSchema is { HasOn: true } fanOn &&
            p.Siid == fanOn.OnSiid && p.Piid == fanOn.OnPiid) return false;
        if (device.IsCurtainLike && p.Name is "motor-control" or "current-position" or "target-position")
            return false;
        // 晾衣架的升降三键与高度滑杆已在首屏面板里
        if (device.HasAirerPanel && p.Name is "motor-control" or "current-position" or "target-position")
            return false;
        // 热水器的目标水温与洗浴模式已提到首屏，高级设置里不再重复一条下拉
        if (device.HasWaterHeaterPanel && device.WaterHeaterSchema is { } heater &&
            ((heater.HasTargetTemp && p.Siid == heater.TempSiid && p.Piid == heater.TempPiid) ||
             (heater.HasModes && p.Siid == heater.ModeSiid && p.Piid == heater.ModePiid)))
            return false;
        // 电暖器 / 暖风机的目标温度与模式已提到首屏，高级设置里不再重复一条滑杆 / 下拉
        if (device.HasHeaterPanel && device.HeaterSchema is { } spaceHeater && spaceHeater.Covers(p))
            return false;
        // 电饭煲 / 电热水壶的状态读数与常用控制已在首屏面板里，高级设置不再重复
        if (device.HasCookingPanel && device.CookingSchema is { } cooking && cooking.Covers(p))
            return false;

        // 规格没给描述（Desc 退化成短名）的多是厂商内部参数（lock-state、light-mode-one），不铺面板
        if (p.Desc == p.Name) return false;

        // 人体 / 人在传感器：有人状态与移动状态已经在顶部「传感器状态」卡里看，
        // 不再在高级设置里铺一行 256 项的下拉
        if (device.IsBodySensor &&
            p.Name is "occupancy-status" or "occupancy" or "presence" or "presence-status"
                or "human-presence" or "person-presence" or "has-person"
                or "motion-detected" or "motion-state" or "motion")
            return false;

        // 门窗传感器同理：接触状态与光照已在顶部「门窗状态」卡里，不再铺一行下拉
        if (device.IsContactSensor &&
            (CardMetricsCatalog.IsContactMetric(p.Name) || CardMetricsCatalog.IsIlluminance(p.Name)))
            return false;

        // 家电状态卡已展示工作状态与剩余时间，高级设置里不再重复
        if (device.HasAppliancePanel && device.ApplianceWorkSchema is { Valid: true }
            && p.ServiceName is "washer" or "dryer" or "dishwasher" or "oven"
            && p.Name is "status" or "left-time")
            return false;

        // 可写但没有范围/选项的可写项（配置字符串等）P0 没有合适的控件，不铺只读行
        if (p.Writable && p.Kind == SpecControlKind.Value) return false;
        if (p.Writable) return true;
        // 第三方按数字模型 / 功能点合成的规格：只读数值读数（Desc 已是云端中文名）也铺出来
        if (device.IsThirdParty && p.IsNumeric && p.Desc != p.Name) return true;
        return p.IsBool || p.Options.Count > 0 || MetricPropNames.Contains(p.Name);
    }

    /// <summary>存储卡 / 磁盘格式化：不可逆，客户端详情页一律不给入口，交给米家 App 操作。</summary>
    internal static bool IsFormatAction(SpecActionDef a)
    {
        if (a.Desc.Contains("格式化", StringComparison.Ordinal)) return true;
        if (string.Equals(a.Name, "format", StringComparison.OrdinalIgnoreCase)) return true;
        return a.Name.Contains("format", StringComparison.OrdinalIgnoreCase) &&
               (a.Name.Contains("card", StringComparison.OrdinalIgnoreCase) ||
                a.Name.Contains("storage", StringComparison.OrdinalIgnoreCase) ||
                a.Name.Contains("disk", StringComparison.OrdinalIgnoreCase) ||
                a.Name.Contains("memory", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>路由器的重启动作（不同机型的短名可能写 reboot / restart，描述也可能只写英文）。</summary>
    private static bool IsRebootAction(SpecActionDef a) =>
        a.Name.Contains("reboot", StringComparison.OrdinalIgnoreCase) ||
        a.Name.Contains("restart", StringComparison.OrdinalIgnoreCase) ||
        a.Desc.Contains("重启", StringComparison.Ordinal) ||
        a.Desc.Contains("reboot", StringComparison.OrdinalIgnoreCase) ||
        a.Desc.Contains("restart", StringComparison.OrdinalIgnoreCase);

    /// <summary>同一服务里已有开关/滑杆的动作不重复铺按钮（toggle、亮度增减）。</summary>
    private static bool ShouldShowAction(MijiaDevice device, DeviceSpec spec, SpecActionDef a)
    {
        // 格式化存储卡 / 磁盘不可逆，任何设备都不在详情里摆这枚键，交给米家 App
        if (IsFormatAction(a)) return false;
        // 摄像头详情顶部已有内置实时画面，规格里的「开始实时视频流」（start-p2p-stream）不再重复摆一枚按钮
        if (device.IsCamera && a.Name.Equals("start-p2p-stream", StringComparison.OrdinalIgnoreCase)) return false;
        if (device.IsVirtual && a.Siid != device.ChannelSiid) return false;
        if (a.Desc == a.Name) return false;
        if (device.IsCurtain && a.Name == "motion-state-toggle") return false;

        // 音箱的播放 / 暂停、上一曲、下一曲已经是卡片里的图形按钮，动作格不再摆同名文字按钮
        if (device.IsSpeaker &&
            a.Name is "play" or "pause" or "toggle-play" or "previous" or "next") return false;

        // 浴霸的「停止 / 关闭浴霸」已经提升成顶部一键收尾按钮，高级设置里不再重复
        if (device.IsBathHeater && device.BathSchema is { HasStopAction: true } bath &&
            a.Siid == bath.StopSiid && a.Aiid == bath.StopAiid) return false;

        // 电饭煲 / 电热水壶的开始 / 停止按钮已经在首屏面板里，动作格不再重复
        if (device.HasCookingPanel && device.CookingSchema is { } cooking && cooking.CoversAction(a))
            return false;

        // 开机/关机动作已提升成主电源卡（红外遥控器类），高级设置里不再重复列两枚按钮
        if (device.HasActionPower && a.Name is "turn-on" or "turn-off" or "power-on" or "power-off")
            return false;

        var coveredBy = a.Name switch
        {
            "toggle" => "on",
            "brightness-up" or "brightness-down" => "brightness",
            _ => null
        };
        return coveredBy == null ||
               !spec.Properties.Any(p => p.Siid == a.Siid && p.Writable && p.Name == coveredBy);
    }

    [RelayCommand]
    private void ToggleAdvanced() => IsAdvancedExpanded = !IsAdvancedExpanded;

    [RelayCommand]
    private void ToggleSmartScenes() => IsSmartSceneExpanded = !IsSmartSceneExpanded;

    [RelayCommand]
    private void ToggleProtocolDebug() => IsProtocolDebugExpanded = !IsProtocolDebugExpanded;

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleSpecAsync(SpecPropVm? prop)
    {
        if (_client == null || prop == null) return;
        prop.Arm();
        var d = prop.Device;
        if (!d.IsOnline)
        {
            prop.IsOn = !prop.IsOn;
            Log($"{d.Name} 离线，指令未下发");
            return;
        }
        if (prop.IsBusy) return;
        prop.IsBusy = true;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetPropAsync(d.TargetDid, prop.Def.Siid, prop.Def.Piid, prop.IsOn);
            prop.ValueText = prop.IsOn ? "是" : "否";
            Log($"{d.Name} · {prop.Title} → {(prop.IsOn ? "开" : "关")}");
        }
        catch (Exception ex)
        {
            prop.IsOn = !prop.IsOn;
            Log($"设置 {d.Name} · {prop.Title} 失败：{ex.Message}");
        }
        finally
        {
            prop.IsBusy = false;
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SetSpecChoiceAsync(SpecOptionVm? option)
    {
        if (option == null) return;
        var prop = option.Prop;
        prop.Arm();
        var d = prop.Device;
        // 下拉已先改了显示值、SyncSelection 也挪走了 IsSelected，回滚基准取设备侧已生效的 Number
        var previous = (object?)(int)Math.Round(prop.Number);
        if (_client == null)
        {
            prop.SetPickedQuiet(previous);
            return;
        }
        if (!d.IsOnline)
        {
            prop.SetPickedQuiet(previous);
            Log($"{d.Name} 离线，指令未下发");
            return;
        }
        if (prop.IsBusy)
        {
            prop.SetPickedQuiet(previous);
            return;
        }
        prop.IsBusy = true;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetPropAsync(d.TargetDid, prop.Def.Siid, prop.Def.Piid, option.Value);
            foreach (var o in prop.Options) o.IsSelected = o == option;
            prop.SetNumberQuiet(option.Value);
            prop.SetPickedQuiet(option.Value);
            // 高级设置里改了浴霸 PTC 模式（例如淋浴），顶部摘要立即跟上
            if (d.IsBathHeater && d.BathSchema is { HasMode: true } bath &&
                prop.Def.Siid == bath.ModeSiid && prop.Def.Piid == bath.ModePiid)
            {
                bath.ApplyRawMode(option.Value);
                foreach (var f in bath.Functions)
                    if (f.IsMode && f.Siid == prop.Def.Siid && f.Piid == prop.Def.Piid)
                        f.IsOn = f.OnValue == option.Value;
                d.NotifyBathStateChanged();
            }
            // 高级设置里改了灯光模式（例如把夜灯调回明亮），夜灯按钮同步，不等下一拍
            if (d.IsBathHeater && d.BathSchema is { } bathSchema &&
                bathSchema.Functions.FirstOrDefault(f => f.Kind == BathFunctionKind.NightLight &&
                                                         f.IsMode && f.Siid == prop.Def.Siid &&
                                                         f.Piid == prop.Def.Piid) is { } night)
            {
                d.LightMode = option.Value;
                var nightOn = d.IsOn && option.Value == night.OnValue;
                if (night.IsOn != nightOn) night.IsOn = nightOn;
            }
            Log($"{d.Name} · {prop.Title} → {option.Label}");
        }
        catch (Exception ex)
        {
            prop.SetPickedQuiet(previous);
            Log($"设置 {d.Name} · {prop.Title} 失败：{ex.Message}");
        }
        finally
        {
            prop.IsBusy = false;
        }
    }

    /// <summary>灯光面板里的模式 / 光效：点一下立刻选中，失败再退回上一档。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SetLightChoiceAsync(LightChoiceOption? option)
    {
        if (option?.Group is not { } group) return;
        if (DrawerDevice is not { } d) return;
        if (_client == null) return;
        if (!d.IsOnline)
        {
            Log($"{d.Name} 离线，指令未下发");
            return;
        }

        var previous = group.Options.FirstOrDefault(o => o.IsSelected)?.Value;
        d.SelectLightChoice(group, option.Value);
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetPropAsync(d.TargetDid, group.Siid, group.Piid, option.Value);
            if (d.LightSchema is { ModePiid: > 0 } schema &&
                group.Siid == schema.ModeSiid && group.Piid == schema.ModePiid)
            {
                d.LightMode = option.Value;
                // 浴霸的照明模式同时驱动顶部「夜灯」按钮
                if (d.IsBathHeater && d.BathSchema is { } bath &&
                    bath.Functions.FirstOrDefault(f => f.Kind == BathFunctionKind.NightLight &&
                                                       f.IsMode && f.Siid == group.Siid &&
                                                       f.Piid == group.Piid) is { } night)
                {
                    var nightOn = d.IsOn && option.Value == night.OnValue;
                    if (night.IsOn != nightOn) night.IsOn = nightOn;
                }
            }
            Log($"{d.Name} · {group.Title} → {option.Label}");
        }
        catch (Exception ex)
        {
            if (previous is { } value) d.SelectLightChoice(group, value);
            Log($"设置 {d.Name} · {group.Title} 失败：{ex.Message}");
        }
    }

    /// <summary>拖动结束后 500ms 再提交一次，避免滑杆每帧发请求。</summary>
    private void ScheduleSpecCommit(SpecPropVm prop)
    {
        if (_specCommitTimers.Remove(prop, out var old)) old.Dispose();
        _specCommitTimers[prop] = DispatcherTimer.RunOnce(() =>
        {
            _specCommitTimers.Remove(prop);
            _ = CommitSpecNumberAsync(prop);
        }, TimeSpan.FromMilliseconds(500));
    }

    private async Task CommitSpecNumberAsync(SpecPropVm prop)
    {
        if (_client == null) return;
        // 提交兜底：未被用户触碰过的属性（回读/校准值）一律不下发
        if (!prop.IsArmed) return;
        var d = prop.Device;
        if (!d.IsOnline)
        {
            Log($"{d.Name} 离线，指令未下发");
            return;
        }
        object value = prop.Def.Format is "float" or "double"
            ? Math.Round(prop.Number, 1)
            : (int)Math.Round(prop.Number);
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetPropAsync(d.TargetDid, prop.Def.Siid, prop.Def.Piid, value);
            Log($"{d.Name} · {prop.Title} → {prop.SliderText}");
        }
        catch (Exception ex)
        {
            Log($"设置 {d.Name} · {prop.Title} 失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 颜色属性点色块：先打开调色盘，确认后把 #RRGGBB 转成 24 位整数下发；
    /// 失败只记日志，色块保持在设备回读的原色，不先假装成功。
    /// </summary>
    private async Task PickSpecColorAsync(SpecPropVm prop)
    {
        if (_client == null) return;
        var d = prop.Device;
        if (!d.IsOnline)
        {
            Log($"{d.Name} 离线，指令未下发");
            return;
        }
        if (prop.IsBusy) return;

        var picked = await SpecColorHost.PickAsync(prop.ColorHex);
        if (string.IsNullOrWhiteSpace(picked) || picked.Length != 7 ||
            !uint.TryParse(picked.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
        {
            return;
        }

        prop.Arm();
        prop.IsBusy = true;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetPropAsync(d.TargetDid, prop.Def.Siid, prop.Def.Piid, (int)rgb);
            prop.SetNumberQuiet(rgb);
            prop.ValueText = prop.ColorHex;
            Log($"{d.Name} · {prop.Title} → {picked}");
        }
        catch (Exception ex)
        {
            Log($"设置 {d.Name} · {prop.Title} 失败：{ex.Message}");
        }
        finally
        {
            prop.IsBusy = false;
        }
    }

    /// <summary>无入参动作点一次就直接下发。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RunSpecActionAsync(SpecActionVm? action)
    {
        if (_client == null || action == null) return;
        var d = action.Device;
        if (!d.IsOnline)
        {
            Log($"{d.Name} 离线，指令未下发");
            return;
        }

        if (action.IsBusy) return;
        action.IsBusy = true;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            if (action.Prop is { } prop)
            {
                // 写-only 触发项：按滑杆 / 开关当前值下发，出粮份数随所选份数、复位开关确认后写 true
                await RunTriggerPropAsync(prop, action.Def.Name);
            }
            else
            {
                await _client.RunActionAsync(d.TargetDid, action.Def.Siid, action.Def.Aiid);
                Log($"{d.Name} · {action.Title} 已执行");
            }
            await RefreshStatesAsync(includeMetrics: false);
        }
        catch (Exception ex)
        {
            Log($"{d.Name} · {action.Title} 执行失败：{ex.Message}");
        }
        finally
        {
            action.IsBusy = false;
        }
    }

    /// <summary>下发一条写-only 触发属性：布尔复位写 true，数值按滑杆当前值下发。</summary>
    private async Task RunTriggerPropAsync(SpecPropVm prop, string actionName)
    {
        var d = prop.Device;
        if (prop.IsBusy) return;
        prop.IsBusy = true;
        try
        {
            object value;
            if (prop.Def.IsBool)
            {
                // 复位 / 恢复出厂这类开关：确认动作本身就代表「打开复位」，固定写 true，不回填开关态
                value = true;
            }
            else
            {
                value = prop.Def.Format is "float" or "double"
                    ? Math.Round(prop.Number, 1)
                    : (int)Math.Round(prop.Number);
            }
            await _client.SetPropAsync(d.TargetDid, prop.Def.Siid, prop.Def.Piid, value);
            Log($"{d.Name} · {prop.Title} → {prop.SliderText}");
        }
        finally
        {
            prop.IsBusy = false;
        }
    }

    /// <summary>拖动结束后停 600ms 再提交一次亮度/色温，避免连发请求。</summary>
    private void ScheduleLightCommit(MijiaDevice device, string? changed)
    {
        if (changed == nameof(MijiaDevice.Brightness)) _lightCommitBrightness = true;
        else _lightCommitColorTemp = true;

        _lightCommitTimer?.Dispose();
        _lightCommitTimer = DispatcherTimer.RunOnce(
            () => _ = CommitLightAsync(device), TimeSpan.FromMilliseconds(600));
    }

    /// <summary>
    /// 把拖过的亮度/色温下发给设备。
    /// 量程与 siid/piid 都按设备规格走：写死 2700–6500 时，量程更窄的灯（3000–6500、3000–6400）
    /// 收到端点值会被云端按越界拒收，灯一动不动；量程更宽的灯组（1700–7000）又摸不到真正的端点。
    /// 色温还多一步：灯停在预设场景（阅读/影院等）里时写色温不生效，先把 mode 拨回可调色温档。
    /// </summary>
    private async Task CommitLightAsync(MijiaDevice device)
    {
        var brightness = _lightCommitBrightness;
        var colorTemp = _lightCommitColorTemp;
        _lightCommitBrightness = _lightCommitColorTemp = false;

        if (_client is not { } client || !device.IsOnline) return;

        var schema = device.LightSchema;
        var ctSupported = schema?.HasColorTemp ?? true;
        var failures = new List<string>();

        if (colorTemp && ctSupported && schema is { ResetModeValue: >= 0, ModePiid: > 0 } &&
            device.LightMode != schema.ResetModeValue)
        {
            try
            {
                await client.SetPropAsync(device.TargetDid, schema.ModeSiid, schema.ModePiid, schema.ResetModeValue);
                device.LightMode = schema.ResetModeValue;
            }
            catch (Exception ex)
            {
                failures.Add($"预设模式 {ex.Message}");
            }
        }

        if (brightness)
        {
            try
            {
                await client.SetLightBrightnessAsync(device.TargetDid, device.Brightness, schema);
            }
            catch (Exception ex)
            {
                failures.Add($"亮度 {ex.Message}");
            }
        }

        if (colorTemp && ctSupported)
        {
            try
            {
                // 量程用生效中的区间（可能包含用户自定义的超出规格的端点），不拿规格硬夹
                await client.SetLightColorTempAsync(device.TargetDid, device.ColorTemp, schema,
                    device.ColorTempMin, device.ColorTempMax);
                LightRangeHint = "";
            }
            catch (Exception ex)
            {
                // 自定义量程是拿来「试」的：真机不认时不能整根弹回去。
                // 先按设备规格夹一次重试，让滑杆落在它真正的端点上（比如拖到 2500 落在 3000），
                // 并在面板里说清楚这盏灯实际支持多少 K。
                if (!await TryClampColorTempAsync(client, device, schema, ex, failures))
                {
                    failures.Add($"色温 {ex.Message}");
                }
            }
        }

        if (failures.Count == 0)
            Log($"{device.Name} 亮度 {device.Brightness}% · 色温 {device.ColorTemp}K");
        else
        {
            Log($"灯光设置失败（{device.Name}）：{string.Join("；", failures)}");
            // 被拒收时滑杆停在设备从未采纳的值上，再拖到同一处就不再生效；回读一次真实值把它拉回来
            await ResyncLightAsync(device);
        }
    }

    /// <summary>
    /// 自定义色温区间只用来「比规格更窄」。规格里明确给了上下限而自定义超出时，
    /// 按这盏灯自己的规格收窄并记住，滑杆两端不留永远拖不到的死区。
    /// </summary>
    private void NormalizeLightRange(MijiaDevice d)
    {
        if (!AppSettingsStore.TryGetLightRange(d.Did, out var ctMin, out var ctMax)) return;
        if (d.LightSchema is not { HasColorTemp: true, HasColorTempRange: true } s) return;
        if (ctMin >= s.CtMin && ctMax <= s.CtMax) return;

        var specMin = (int)Math.Round(s.CtMin);
        var specMax = (int)Math.Round(s.CtMax);
        var newMin = Math.Max(ctMin, specMin);
        var newMax = Math.Min(ctMax, specMax);
        if (newMax - newMin < 1)
        {
            newMin = specMin;
            newMax = specMax;
        }

        if (newMin == specMin && newMax == specMax)
        {
            AppSettingsStore.ClearLightRange(d.Did);
            d.ApplyLightRangeOverride(null, null);
        }
        else
        {
            AppSettingsStore.SetLightRange(d.Did, newMin, newMax);
            d.ApplyLightRangeOverride(newMin, newMax);
        }

        Log($"{d.Name} 色温范围 {ctMin}–{ctMax}K 超出设备规格，已收窄到 {newMin}–{newMax}K");
    }

    /// <summary>
    /// 色温被真机退回后的兜底：把值夹进设备规格再试一次。
    /// 返回 true 表示这次已经处理完（成功落到端点，或本来就在规格内、重试也没意义）。
    /// </summary>
    private async Task<bool> TryClampColorTempAsync(
        MijiaClient client, MijiaDevice device, LightControlSchema? schema, Exception cause, List<string> failures)
    {
        if (schema is not { HasColorTemp: true } s)
        {
            return false;
        }

        var clamped = (int)Math.Round(Math.Clamp(device.ColorTemp, s.CtMin, s.CtMax));
        if (clamped == device.ColorTemp)
        {
            return false;
        }

        try
        {
            await client.SetLightColorTempAsync(device.TargetDid, clamped, schema, clamped, clamped);
            // 回写夹过的值，滑杆停在设备真能落色的位置。这里不能再触发一次提交。
            _resyncingLight = true;
            try
            {
                device.ColorTemp = clamped;
            }
            finally
            {
                _resyncingLight = false;
            }

            // 真机已经用「拒绝」证明了这一侧的端点不成立：把越界的那侧收窄到规格并记住，
            // 下次滑杆两端就是它真正能到的位置，不用每次都先失败一轮。
            var specMin = (int)Math.Round(s.CtMin);
            var specMax = (int)Math.Round(s.CtMax);
            var storedMin = (int)Math.Round(device.ColorTempMin);
            var storedMax = (int)Math.Round(device.ColorTempMax);
            var newMin = Math.Max(storedMin, specMin);
            var newMax = Math.Min(storedMax, specMax);
            if (newMax - newMin < 1)
            {
                newMin = specMin;
                newMax = specMax;
            }

            if (newMin != storedMin || newMax != storedMax)
            {
                if (newMin == specMin && newMax == specMax)
                {
                    AppSettingsStore.ClearLightRange(device.Did);
                    device.ApplyLightRangeOverride(null, null);
                }
                else
                {
                    AppSettingsStore.SetLightRange(device.Did, newMin, newMax);
                    device.ApplyLightRangeOverride(newMin, newMax);
                }
            }

            LightRangeHint =
                $"这盏灯实际只支持 {s.CtMin:0}–{s.CtMax:0}K，色温范围已按设备收窄并落在 {clamped}K。";
            Log($"{device.Name} 色温被拒绝（{cause.Message}），已按设备规格收窄到 {newMin}–{newMax}K，落在 {clamped}K");
            return true;
        }
        catch (Exception ex)
        {
            failures.Add($"色温 {ex.Message}");
            return true;
        }
    }

    /// <summary>下发失败后回读设备的真实亮度/色温，避免滑杆停在设备从未采纳的位置。</summary>
    private async Task ResyncLightAsync(MijiaDevice device)
    {
        if (_client is not { } client || !device.IsOnline) return;
        try
        {
            _resyncingLight = true;
            var st = await client.GetLightStateAsync(device.TargetDid, device.LightSchema);
            if (st == null) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!ReferenceEquals(DrawerDevice, device)) return;
                if (st.Brightness is { } b) device.Brightness = b;
                if (st.ColorTemp is { } ct) device.ColorTemp = ct;
                device.LightMode = st.Mode;
            });
        }
        catch (Exception ex)
        {
            Log($"回读 {device.Name} 灯光状态失败：{ex.Message}");
        }
        finally
        {
            _resyncingLight = false;
        }
    }

    // ===== 灯：色温量程自定义（按设备 did 记在 app.json，端点可超出设备规格标注） =====

    /// <summary>展开 / 收起色温量程编辑区；展开时以当前生效的区间为起点。</summary>
    [RelayCommand]
    private void ToggleLightRange()
    {
        if (DrawerDevice is not { HasColorTemp: true } d) return;
        if (d.IsEditingLightRange)
        {
            d.IsEditingLightRange = false;
            return;
        }
        d.LightRangeEditMin = Math.Round(d.ColorTempMin);
        d.LightRangeEditMax = Math.Round(d.ColorTempMax);
        d.IsEditingLightRange = true;
    }

    /// <summary>保存自定义量程：写进配置并立刻改写滑杆端点；和规格完全一致时按「没自定义」处理。</summary>
    [RelayCommand]
    private void SaveLightRange()
    {
        if (DrawerDevice is not { HasColorTemp: true } d || string.IsNullOrEmpty(d.Did)) return;

        var lo = MijiaDevice.ColorTempFloor;
        var hi = MijiaDevice.ColorTempCeiling;
        var min = (int)Math.Round(Math.Clamp(d.LightRangeEditMin, lo, hi));
        var max = (int)Math.Round(Math.Clamp(d.LightRangeEditMax, lo, hi));
        if (max - min < MijiaDevice.LightRangeGap) max = Math.Min(hi, min + MijiaDevice.LightRangeGap);
        if (max - min < 1)
        {
            Log($"{d.Name} 的色温量程太小，未保存");
            return;
        }

        var specMin = (int)Math.Round(d.SpecColorTempMin);
        var specMax = (int)Math.Round(d.SpecColorTempMax);
        if (min == specMin && max == specMax)
        {
            AppSettingsStore.ClearLightRange(d.Did);
            d.ApplyLightRangeOverride(null, null);
        }
        else
        {
            AppSettingsStore.SetLightRange(d.Did, min, max);
            d.ApplyLightRangeOverride(min, max);
        }

        d.IsEditingLightRange = false;
        LightRangeHint = "";
        Log($"{d.Name} 色温量程 {min}–{max}K");
    }

    /// <summary>删掉这盏灯的自定义量程，回到设备规格的上下限。</summary>
    [RelayCommand]
    private void ResetLightRange()
    {
        if (DrawerDevice is not { HasColorTemp: true } d) return;
        AppSettingsStore.ClearLightRange(d.Did);
        d.ApplyLightRangeOverride(null, null);
        d.LightRangeEditMin = Math.Round(d.SpecColorTempMin);
        d.LightRangeEditMax = Math.Round(d.SpecColorTempMax);
        d.IsEditingLightRange = false;
        LightRangeHint = "";
        Log($"{d.Name} 色温量程恢复为设备默认");
    }

    /// <summary>风扇连续档位滑杆：停 600ms 再提交一次，拖动过程不连发。</summary>
    private void ScheduleFanLevelCommit(MijiaDevice device)
    {
        _fanCommitTimer?.Dispose();
        _fanCommitTimer = DispatcherTimer.RunOnce(
            () => _ = CommitFanLevelAsync(device), TimeSpan.FromMilliseconds(600));
    }

    /// <summary>只有「量程式」档位走滑杆提交；有 value-list 的离散档由分段按钮直接下发。</summary>
    private async Task CommitFanLevelAsync(MijiaDevice device)
    {
        if (_client == null || !device.IsOnline) return;
        if (device.FanSchema is not { Valid: true } s || s.LevelPiid <= 0 || s.HasLevels) return;
        try
        {
            await _client.SetPropAsync(device.TargetDid, s.LevelSiid, s.LevelPiid, device.FanLevel);
            Log($"{device.Name} 风速 → {device.FanLevel}");
        }
        catch (Exception ex)
        {
            Log($"设置风扇风速失败：{ex.Message}");
        }
    }

    /// <summary>无级调速滑杆：同样 600ms 防抖，停手再下发。</summary>
    private void ScheduleFanSpeedCommit(MijiaDevice device)
    {
        _fanSpeedCommitTimer?.Dispose();
        _fanSpeedCommitTimer = DispatcherTimer.RunOnce(
            () => _ = CommitFanSpeedAsync(device), TimeSpan.FromMilliseconds(600));
    }

    private async Task CommitFanSpeedAsync(MijiaDevice device)
    {
        if (_client == null || !device.IsOnline) return;
        if (device.FanSchema is not { Valid: true } s || !s.HasSpeed) return;
        try
        {
            await _client.SetPropAsync(device.TargetDid, s.SpeedSiid, s.SpeedPiid, device.FanSpeed);
            Log($"{device.Name} 无级调速 → {device.FanSpeed}");
        }
        catch (Exception ex)
        {
            Log($"设置无级调速失败：{ex.Message}");
        }
    }

    // ===== 浴霸：照明 / 夜灯 / 取暖 / 吹风 / 换气等常用功能 =====

    /// <summary>
    /// 浴霸顶部的一枚功能按钮。照明走整机开关（浴霸的开关控的就是灯），
    /// 其余功能按规格写 bool 或 ptc-bath-heater.mode 的对应档位。
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleBathFunctionAsync(BathFunctionState? function)
    {
        if (function == null || _client == null || DrawerDevice is not { IsBathHeater: true } d) return;
        await ToggleBathFunctionCoreAsync(d, function);
    }

    /// <summary>浴霸单个功能键的开关实现：抽屉与户型快捷面板共用，不依赖 DrawerDevice。</summary>
    private async Task ToggleBathFunctionCoreAsync(MijiaDevice d, BathFunctionState function)
    {
        if (_client == null) return;
        if (function.IsBusy || d.IsBusy) return;

        if (function.IsLight)
        {
            function.IsBusy = true;
            try
            {
                d.IsOn = !d.IsOn;
                await ToggleDeviceAsync(d);
                function.IsOn = d.IsOn;
            }
            finally
            {
                function.IsBusy = false;
            }
            return;
        }

        if (!d.IsOnline)
        {
            Log($"{d.Name} 离线，指令未下发");
            return;
        }

        var targetOn = !function.IsOn;
        function.IsBusy = true;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            // light.mode 里的夜灯档依赖主灯：灯关着时先点亮，再把模式切到夜灯，
            // 否则写进去也看不见（下一次轮询还会按「灯关着」把按钮熄回去）
            if (targetOn && function.IsMode && function.RequiresLight && !d.IsOn && d.HasPower)
            {
                d.IsOn = true;
                try
                {
                    await _client.SetPropAsync(d.TargetDid, d.PowerSiid, d.PowerPiid, true);
                }
                catch
                {
                    d.IsOn = false;
                    throw;
                }
                if (d.BathSchema?.Light is { } light) light.IsOn = true;
            }

            object value = function.IsMode
                ? (targetOn ? function.OnValue : function.OffValue)
                : targetOn;
            await _client.SetPropAsync(d.TargetDid, function.Siid, function.Piid, value);
            d.ApplyBathFunctionState(function, targetOn);
            Log($"{d.Name} · {function.Label} → {(targetOn ? "开" : "关")}");
        }
        catch (Exception ex)
        {
            Log($"设置 {d.Name} · {function.Label} 失败：{ex.Message}");
        }
        finally
        {
            function.IsBusy = false;
            UpdateStats();
        }
    }

    /// <summary>浴霸取暖档位（弱暖 / 强暖 / 恒温）。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SetBathHeatLevelAsync(int level)
    {
        if (_client == null || DrawerDevice is not { IsBathHeater: true, IsOnline: true } d ||
            d.BathSchema is not { HasHeatLevels: true } schema)
        {
            Log("浴霸离线或缺少取暖档位，指令未下发");
            return;
        }
        if (d.IsBusy) return;
        d.IsBusy = true;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetPropAsync(d.TargetDid, schema.HeatLevelSiid, schema.HeatLevelPiid, level);
            foreach (var o in schema.HeatLevels) o.IsSelected = o.Value == level;
            var label = schema.HeatLevels.FirstOrDefault(o => o.Value == level)?.Label ?? level.ToString();
            Log($"{d.Name} 取暖档位 → {label}");
        }
        catch (Exception ex)
        {
            Log($"设置 {d.Name} 取暖档位失败：{ex.Message}");
        }
        finally
        {
            d.IsBusy = false;
            UpdateStats();
        }
    }

    /// <summary>浴霸吹风 / 换气档位（低风 / 高风……）。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SetBathFanLevelAsync(int level)
    {
        if (_client == null || DrawerDevice is not { IsBathHeater: true, IsOnline: true } d ||
            d.BathSchema is not { HasFanLevels: true } schema)
        {
            Log("浴霸离线或缺少风速档位，指令未下发");
            return;
        }
        if (d.IsBusy) return;
        d.IsBusy = true;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetPropAsync(d.TargetDid, schema.FanLevelSiid, schema.FanLevelPiid, level);
            foreach (var o in schema.FanLevels) o.IsSelected = o.Value == level;
            var label = schema.FanLevels.FirstOrDefault(o => o.Value == level)?.Label ?? level.ToString();
            Log($"{d.Name} 风速 → {label}");
        }
        catch (Exception ex)
        {
            Log($"设置 {d.Name} 风速失败：{ex.Message}");
        }
        finally
        {
            d.IsBusy = false;
            UpdateStats();
        }
    }

    /// <summary>浴霸吹风档位（雷士这类吹风 / 换气各有一条独立档位）。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SetBathBlowLevelAsync(int level)
    {
        if (_client == null || DrawerDevice is not { IsBathHeater: true, IsOnline: true } d ||
            d.BathSchema is not { HasBlowLevels: true } schema)
        {
            Log("浴霸离线或缺少吹风档位，指令未下发");
            return;
        }
        if (d.IsBusy) return;
        d.IsBusy = true;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetPropAsync(d.TargetDid, schema.BlowLevelSiid, schema.BlowLevelPiid, level);
            foreach (var o in schema.BlowLevels) o.IsSelected = o.Value == level;
            var label = schema.BlowLevels.FirstOrDefault(o => o.Value == level)?.Label ?? level.ToString();
            Log($"{d.Name} 吹风档位 → {label}");
        }
        catch (Exception ex)
        {
            Log($"设置 {d.Name} 吹风档位失败：{ex.Message}");
        }
        finally
        {
            d.IsBusy = false;
            UpdateStats();
        }
    }

    /// <summary>浴霸换气档位。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SetBathVentLevelAsync(int level)
    {
        if (_client == null || DrawerDevice is not { IsBathHeater: true, IsOnline: true } d ||
            d.BathSchema is not { HasVentLevels: true } schema)
        {
            Log("浴霸离线或缺少换气档位，指令未下发");
            return;
        }
        if (d.IsBusy) return;
        d.IsBusy = true;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetPropAsync(d.TargetDid, schema.VentLevelSiid, schema.VentLevelPiid, level);
            foreach (var o in schema.VentLevels) o.IsSelected = o.Value == level;
            var label = schema.VentLevels.FirstOrDefault(o => o.Value == level)?.Label ?? level.ToString();
            Log($"{d.Name} 换气档位 → {label}");
        }
        catch (Exception ex)
        {
            Log($"设置 {d.Name} 换气档位失败：{ex.Message}");
        }
        finally
        {
            d.IsBusy = false;
            UpdateStats();
        }
    }

    /// <summary>洗完澡一键收尾：关掉除照明外的取暖 / 吹风 / 换气。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task StopBathFunctionsAsync()
    {
        if (_client == null || DrawerDevice is not { IsBathHeater: true, IsOnline: true } d ||
            d.BathSchema is not { HasStopAction: true } schema)
        {
            Log("浴霸离线或没有停止动作，指令未下发");
            return;
        }
        if (d.IsBusy) return;
        d.IsBusy = true;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.RunActionAsync(d.TargetDid, schema.StopSiid, schema.StopAiid);
            d.ClearBathFunctionStates();
            Log($"{d.Name} · 取暖 / 吹风 / 换气已关闭，照明保留");
        }
        catch (Exception ex)
        {
            Log($"停止 {d.Name} 浴霸功能失败：{ex.Message}");
        }
        finally
        {
            d.IsBusy = false;
            UpdateStats();
        }
    }

    /// <summary>浴霸取暖目标温度：步进器写进来的绝对值在这里校准（步长与范围取设备规格）并立即下发。</summary>
    private async Task ApplyBathTargetTempAsync(MijiaDevice d, double target)
    {
        if (double.IsNaN(target) || double.IsInfinity(target))
        {
            d.RefreshBathTargetTempInput();
            return;
        }
        if (_client == null || !d.IsBathHeater || !d.IsOnline)
        {
            Log("浴霸离线或未选中，温度未下发");
            d.RefreshBathTargetTempInput();
            return;
        }
        if (d.BathSchema is not { HasTargetTemp: true } s)
        {
            Log($"{d.Name} 缺少控制参数，温度未下发");
            d.RefreshBathTargetTempInput();
            return;
        }

        var step = s.TargetTempStep > 0 ? s.TargetTempStep : 1;
        var next = Math.Round(target / step) * step;
        next = Math.Clamp(next, s.TargetTempMin, s.TargetTempMax);
        if (Math.Abs(next - d.BathTargetTemp) < 0.001) return;

        var prev = d.BathTargetTemp;
        d.BathTargetTemp = next;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetPropAsync(d.TargetDid, s.TargetTempSiid, s.TargetTempPiid, next);
            Log($"{d.Name} 取暖温度 → {next:0.#}℃");
        }
        catch (Exception ex)
        {
            d.BathTargetTemp = prev;
            d.RefreshBathTargetTempInput();
            Log($"设置浴霸温度失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private async Task SetAcMode(int mode)
    {
        if (_client == null || DrawerDevice is not { IsAc: true } d || !d.IsOnline)
        {
            Log("空调离线或未选中，指令未下发");
            return;
        }
        if (d.AcSchema is not { Valid: true } s)
        {
            Log($"{d.Name} 缺少控制参数，模式未下发");
            return;
        }
        d.AcMode = mode;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetAcModeAsync(d.TargetDid, s.ModeSiid, s.ModePiid, mode);
            Log($"{d.Name} 模式 → {AcOptionLabel(s.Modes, mode, "模式")}");
        }
        catch (Exception ex)
        {
            Log($"设置空调模式失败：{ex.Message}");
        }
    }

    /// <summary>空调目标温度：步进器写进来的绝对值在这里校准（步长与范围取设备规格）并立即下发。</summary>
    private async Task ApplyAcTargetTempAsync(MijiaDevice d, double target)
    {
        if (_client == null || !d.IsAc || !d.IsOnline)
        {
            Log("空调离线或未选中，指令未下发");
            d.RefreshAcTargetTempInput();
            return;
        }
        if (d.AcSchema is not { Valid: true } s)
        {
            Log($"{d.Name} 缺少控制参数，温度未下发");
            d.RefreshAcTargetTempInput();
            return;
        }

        var step = s.TempStep > 0 ? s.TempStep : 1;
        var next = Math.Round(target / step) * step;
        next = Math.Clamp(next, s.TempMin, s.TempMax);
        if (Math.Abs(next - d.AcTargetTemp) < 0.001) return;

        var prev = d.AcTargetTemp;
        d.AcTargetTemp = next;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetAcTargetTempAsync(d.TargetDid, s.TempSiid, s.TempPiid, next, s);
            Log($"{d.Name} 温度 → {next:0.#}℃");
        }
        catch (Exception ex)
        {
            // 云端拒收就把显示拨回上一次的值，别停在设备从未采纳的位置
            d.AcTargetTemp = prev;
            d.RefreshAcTargetTempInput();
            Log($"设置空调温度失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private async Task SetAcFan(int level)
    {
        if (_client == null || DrawerDevice is not { IsAc: true } d || !d.IsOnline)
        {
            Log("空调离线或未选中，指令未下发");
            return;
        }
        if (d.AcSchema is not { Valid: true } s)
        {
            Log($"{d.Name} 缺少控制参数，风速未下发");
            return;
        }
        d.AcFanLevel = level;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetAcFanLevelAsync(d.TargetDid, s.FanSiid, s.FanPiid, level);
            Log($"{d.Name} 风速 → {AcOptionLabel(s.Fans, level, "档")}");
        }
        catch (Exception ex)
        {
            Log($"设置空调风速失败：{ex.Message}");
        }
    }

    /// <summary>红外遥控器类空调：风速只有升/降动作，没有档位属性，两枚按钮分别跑 fan-speed-up / down。</summary>
    [RelayCommand]
    private async Task SetAcFanUp() => await RunAcFanActionAsync(true);

    [RelayCommand]
    private async Task SetAcFanDown() => await RunAcFanActionAsync(false);

    private async Task RunAcFanActionAsync(bool up)
    {
        if (_client == null || DrawerDevice is not { IsAc: true } d || !d.IsOnline)
        {
            Log("空调离线或未选中，指令未下发");
            return;
        }
        if (d.AcSchema is not { HasFanActions: true } s)
        {
            Log($"{d.Name} 缺少风速动作，指令未下发");
            return;
        }
        var (siid, aiid) = up ? (s.FanUpSiid, s.FanUpAiid) : (s.FanDownSiid, s.FanDownAiid);
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.RunActionAsync(d.TargetDid, siid, aiid);
            Log($"{d.Name} 风速 {(up ? "升一档" : "降一档")}");
        }
        catch (Exception ex)
        {
            Log($"设置空调风速失败：{ex.Message}");
        }
    }

    // ===== 摄像头：画面走本地 go2rtc 桥接（云端只有属性，没有视频数据） =====

    private void ApplyCameraProbe(CameraProbeResult probe)
    {
        CameraBridgeHint = probe.Hint;
        CameraSecurityHint = probe.SecurityHint;
    }

    /// <summary>写剪贴板；返回是否写成功，界面按这个决定要不要闪「已复制」。</summary>
    private async Task<bool> CopyTextAsync(string text)
    {
        try
        {
            var window = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
            if (window?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(text);
                return true;
            }

            Log("写剪贴板失败：找不到主窗口");
            return false;
        }
        catch (Exception ex)
        {
            Log($"写剪贴板失败：{ex.Message}");
            return false;
        }
    }

    // ===== 设备信息：型号 / 设备 ID 点一下复制（报问题时直接贴给维护者） =====

    /// <summary>型号那一行刚复制过，行上闪一会儿「已复制」。</summary>
    [ObservableProperty] private bool _copiedModel;

    /// <summary>设备 ID 那一行刚复制过。</summary>
    [ObservableProperty] private bool _copiedDid;

    [RelayCommand]
    private Task CopyDeviceModel() => CopyDeviceInfoAsync(DrawerDevice?.Model, v => CopiedModel = v);

    [RelayCommand]
    private Task CopyDeviceDid() => CopyDeviceInfoAsync(DrawerDevice?.Did, v => CopiedDid = v);

    private async Task CopyDeviceInfoAsync(string? text, Action<bool> setFlash)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (!await CopyTextAsync(text)) return;

        setFlash(true);
        try
        {
            await Task.Delay(1500);
        }
        finally
        {
            setFlash(false);
        }
    }

    /// <summary>打开摄像头抽屉时探一次桥接状态，把结论和下一步显示在卡片里，用户不用点按钮才知道没配上。</summary>
    private async Task RefreshCameraBridgeAsync(MijiaDevice device)
    {
        var probe = await CameraBridge.ProbeAsync(device);
        ApplyCameraProbe(probe);
        Log($"{device.Name} 画面源自检：{probe.CodeText} · 流 {(probe.StreamName == null ? "未匹配" : "已匹配")}");
    }

    [RelayCommand]
    private async Task OpenCameraLive()
    {
        if (DrawerDevice is not { IsCamera: true } d) return;
        var probe = await CameraBridge.ProbeAsync(d);
        ApplyCameraProbe(probe);

        if (!probe.Ready)
        {
            // 配置/网关问题才把三步准备展开；只是没认到摄像头就别吓用户。
            IsCameraSetupExpanded = probe.Stage is CameraProbeStage.Config or CameraProbeStage.Gateway;
            Log($"{d.Name} 实时画面未打开：{probe.CodeText} {probe.Hint}");
            if (probe.Code == CameraProbeCode.StreamMissing)
            {
                CameraBridge.Open(CameraBridge.ConsoleUrl);
                CameraBridgeHint = "已打开画面源控制台：找到这台摄像机、添加一次后回来重试。";
            }
            return;
        }

        var name = probe.StreamName!;
        if (CameraBridge.Open(CameraBridge.PlayUrl(name)))
        {
            CameraBridgeHint = $"已打开 {name} 的实时画面（浏览器窗口）。一直黑屏的话多是 H.265 浏览器解不了，改用「播放器打开」。";
            Log($"{d.Name} 实时画面 → {name}");
        }
        else
        {
            CameraBridgeHint = $"调用浏览器失败，手动打开：{CameraBridge.PlayUrl(name)}";
            Log($"打开画面失败：{CameraBridge.PlayUrl(name)}");
        }
    }

    /// <summary>H.265 兜底：把 go2rtc 的 RTSP 交给本机 mpv / VLC / PotPlayer，不额外下载组件。</summary>
    [RelayCommand]
    private async Task OpenCameraWithPlayer()
    {
        if (DrawerDevice is not { IsCamera: true } d) return;
        var probe = await CameraBridge.ProbeAsync(d);
        ApplyCameraProbe(probe);
        if (!probe.Ready)
        {
            IsCameraSetupExpanded = probe.Stage is CameraProbeStage.Config or CameraProbeStage.Gateway;
            Log($"{d.Name} 播放器打开失败：{probe.CodeText} {probe.Hint}");
            return;
        }

        var name = probe.StreamName!;
        var url = CameraBridge.RtspUrl(name);
        if (CameraBridge.TryOpenPlayer(url, out var player, out var error))
        {
            CameraBridgeHint = $"已用 {player} 打开 {name} 的画面（H.265 也能放）。";
            Log($"{d.Name} 实时画面 → {player}（RTSP）");
            return;
        }

        CameraBridgeHint = error == null
            ? $"没找到本机播放器（mpv / VLC / PotPlayer），已复制 RTSP 地址：{url}。装上任意一个后，这个按钮会直接用它打开。"
            : $"调用播放器失败：{error}。已复制 RTSP 地址：{url}。";
        Log($"{d.Name} 播放器打开失败：{error ?? "未找到本机播放器"}");
        await CopyTextAsync(url);
    }

    /// <summary>把「只绑本机」的 go2rtc 配置片段放进剪贴板，避免整个局域网都能打开控制台。</summary>
    [RelayCommand]
    private async Task CopyCameraConfig()
    {
        await CopyTextAsync(CameraBridge.RecommendedConfig);
        CameraBridgeHint = "已复制推荐配置：粘贴到 go2rtc.yaml 顶层并重启，api 和 rtsp 就只对本机开放（控制台不再对整个局域网可见）。";
        CameraSecurityHint = "";
        Log("已复制 go2rtc 推荐配置");
    }

    /// <summary>自检结果只含阶段、错误码和是否匹配，不带账号、令牌、视频地址和设备 did。</summary>
    [RelayCommand]
    private async Task CopyCameraDiagnostic()
    {
        if (DrawerDevice is not { IsCamera: true } d) return;
        var probe = await CameraBridge.ProbeAsync(d);
        ApplyCameraProbe(probe);

        var lines = new[]
        {
            "MiHomeHub 画面源自检",
            $"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}",
            $"阶段：{probe.Stage} / {probe.Code}",
            $"画面源：{probe.BaseUrl}",
            $"仅本机：{(probe.LoopbackHost ? "是" : "否")}",
            $"设备型号：{d.Model}",
            $"匹配流：{(probe.StreamName == null ? "未匹配" : "已匹配")}",
            $"流数量：{probe.Streams.Count}",
            $"自动结论：{probe.Hint}"
        };
        await CopyTextAsync(string.Join(Environment.NewLine, lines));
        CameraBridgeHint = "已复制自检结果（不含账号、令牌、视频地址和设备 did），可直接贴给维护者排查。";
    }

    [RelayCommand]
    private void OpenGo2rtcConsole()
    {
        if (CameraBridge.Open(CameraBridge.ConsoleUrl))
        {
            CameraBridgeHint = "已打开画面源控制台（浏览器窗口）。";
            Log("打开画面源控制台");
        }
        else
        {
            CameraBridgeHint = $"调用浏览器失败，手动打开：{CameraBridge.ConsoleUrl}";
        }
    }

    [RelayCommand]
    private void ToggleCameraSetup() => IsCameraSetupExpanded = !IsCameraSetupExpanded;

    // ===== 自动化极客版（设备自托管的网页：独立网关 80，内置中枢的路由器 8086） =====

    /// <summary>正在局域网扫描极客版网页，防止连点重复扫。</summary>
    private bool _findingHub;

    /// <summary>本次抽屉的探测序号：换设备后旧探测的结果直接丢掉，免得张冠李戴。</summary>
    private int _hubGeekProbeSeq;

    /// <summary>
    /// 设备列表到手后先探一次：家里的路由器要是内置中枢，遥控按键那句提醒才说得准
    /// （「云端没绑」而不是「米家里没绑」）。认到就记在设备上，本次运行不再重复探。
    /// </summary>
    private static async Task WarmUpHomeHubsAsync(IReadOnlyList<MijiaDevice> devices)
    {
        var routers = devices.Where(d => d.IsRouter && !d.HasRouterHub).ToList();
        if (routers.Count == 0) return;

        var gateway = "";
        var probed = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var router in routers)
        {
            var host = HubGeek.HostOf(router.LocalIp);
            if (host.Length == 0)
            {
                // 云端没带 localip 时探本机默认网关：内置中枢的路由器就是它。
                // 网卡枚举放后台：USB 网卡上这一下能到几百毫秒，别压界面线程
                if (gateway.Length == 0) gateway = await Task.Run(() => HubGeek.LocalGatewayIp());
                host = gateway;
            }
            if (host.Length == 0) continue;

            if (!probed.TryGetValue(host, out var hit))
            {
                hit = await HubGeek.DetectAsync(host) > 0;
                probed[host] = hit;
            }
            if (!hit) continue;

            var target = router;
            await Dispatcher.UIThread.InvokeAsync(() => target.HasRouterHub = true);
        }
    }

    /// <summary>
    /// 打开抽屉时准备极客版卡片：独立中枢网关立刻露出；
    /// 路由器等探测结果回来再定——认到极客版就预填地址，同网络确认没有中枢就不露，
    /// 连不上（多半不同一个网络）则露出来让用户自己填。
    /// </summary>
    private void PrepareHubGeek(MijiaDevice device)
    {
        var seq = ++_hubGeekProbeSeq;
        var saved = AppSettingsStore.GetHubIp(device.Did);
        _hubGeekLoading = true;
        try
        {
            HubGeekHint = "";
            IsHubGeekHelpExpanded = false;
            IsHubGeekAvailable = false;
            HubGeekOnRouter = false;
            HubGeekIp = "";

            if (device.IsHub)
            {
                // 云端设备列表带 localip 时直接用它，没带就回落上次手填 / 扫描到的地址
                HubGeekIp = !string.IsNullOrWhiteSpace(device.LocalIp)
                    ? HubGeek.NormalizeAddress(device.LocalIp)
                    : saved;
                IsHubGeekAvailable = true;
                return;
            }
        }
        finally
        {
            _hubGeekLoading = false;
        }

        if (!device.IsRouter) return;
        // 路由器：先记下上次的地址，再依次探云端 localip 与本机默认网关
        // （内置中枢的路由器本身就是家里那个网关，云端没给 localip 时靠它兜底）
        _ = DetectRouterHubAsync(device, saved, seq);
    }

    /// <summary>
    /// 探这台路由器有没有内置中枢，按三种结论分别处理：
    /// 认到极客版页面 → 按实际端口预填地址；同网络里 8086 应答但不是极客版 → 普通路由器，不露卡片；
    /// 一个端口都不应答 → 判不出来，露出来并提示可能不在同一个网络，让用户自己填。
    /// </summary>
    private async Task DetectRouterHubAsync(MijiaDevice device, string saved, int seq)
    {
        var candidates = new List<string>();
        if (HubGeek.HostOf(device.LocalIp) is { Length: > 0 } cloudHost) candidates.Add(cloudHost);
        if (HubGeek.HostOf(saved) is { Length: > 0 } savedHost && !candidates.Contains(savedHost))
            candidates.Add(savedHost);
        // 云端地址过期 / 没带时用本机默认网关兜底：内置中枢的路由器就是家里那个网关
        // （网卡枚举走后台，见 WarmUpHomeHubsAsync 的同一处说明）
        var gatewayHost = await Task.Run(() => HubGeek.LocalGatewayIp());
        if (gatewayHost.Length > 0 && !candidates.Contains(gatewayHost))
            candidates.Add(gatewayHost);

        foreach (var host in candidates)
        {
            var probe = await HubGeek.ProbeAsync(host);
            if (seq != _hubGeekProbeSeq) return;   // 已经换到别的设备，结果作废

            if (probe.IsHub)
            {
                device.HasRouterHub = true;
                HubGeekOnRouter = true;
                IsHubGeekAvailable = true;
                HubGeekIp = HubGeek.Qualify(host, probe.Port);
                Log($"{device.Name}：路由器内置中枢，极客版在 {HubGeekIp}");
                return;
            }

            if (probe.Status == HubGeek.GeekProbeStatus.NoHub)
            {
                // 这台在同一个网络里应答了，但页面上没有极客版：确确实实是台普通路由器，不必多露一块
                Log($"{device.Name}：路由器没有内置中枢（8086 上没有极客版页面）");
                return;
            }
            // 连不上：判不出来，换下一个地址再试
        }

        if (seq != _hubGeekProbeSeq) return;

        // 一个都连不上：电脑多半不在这台路由器的网络上，只能让用户自己填，
        // 地址先按上次记下的 / 云端 localip / 本机网关预填成 8086。预填不写盘（_hubGeekLoading），
        // 别把猜的地址当成用户填过的记下来。
        _hubGeekLoading = true;
        try
        {
            HubGeekOnRouter = true;
            IsHubGeekAvailable = true;
            HubGeekIp = saved.Length > 0
                ? saved
                : candidates.Count > 0 ? HubGeek.Qualify(candidates[0], HubGeek.RouterWebPort) : "";
        }
        finally
        {
            _hubGeekLoading = false;
        }

        HubGeekHint = "没连到这台路由器：电脑和它可能不在同一个网络。地址可以照米家 App「中枢功能」里显示的 IP:8086 自己填，填完点「打开极客版」再试。";
    }

    [RelayCommand]
    private void OpenHubGeek()
    {
        if (DrawerDevice is not { } d || !IsHubGeekAvailable) return;
        var url = HubGeek.BuildUrl(HubGeekIp);
        if (url.Length == 0)
        {
            HubGeekHint = HubGeekOnRouter
                ? "还不知道路由器地址：点「自动查找」，或按米家 App 中枢功能页里显示的 IP:8086 手动填一次。"
                : "还不知道网关 IP：点「自动查找」，或在上面手动填一次（米家 App 中枢功能页里能看到）。";
            Log($"{d.Name} 极客版未打开：缺少地址");
            return;
        }

        if (HubGeek.Open(url))
        {
            HubGeekHint = $"已打开 {url}。登录码在米家 App 里现取（一次性、几分钟有效），同一个浏览器登录过就不用再输。";
            Log($"{d.Name} 极客版 → {url}");
        }
        else
        {
            HubGeekHint = $"调用浏览器失败，手动打开：{url}";
        }
    }

    [RelayCommand]
    private async Task FindHubGateway()
    {
        if (DrawerDevice is not { } d || _findingHub || !IsHubGeekAvailable) return;

        _findingHub = true;
        HubGeekHint = "正在局域网里找极客版网页（约十几秒）…";
        try
        {
            var found = await HubGeek.FindAsync();
            if (found == null)
            {
                HubGeekHint = HubGeekOnRouter
                    ? "这个网段里没扫到极客版网页。内置中枢的路由器在 8086 端口，可以按米家 App 里显示的 IP:8086 手动填一次，或确认电脑和路由器在同一网络。"
                    : "这个网段里没扫到极客版网页。可以按米家 App 里显示的 IP 手动填一次，或确认电脑和网关在同一网络。";
                Log($"{d.Name} 极客版：局域网未找到");
                return;
            }

            // 扫到 8086 说明是路由器内置的中枢：这台就认下来，家里也算「有中枢」
            if (HubGeek.PortOf(found) == HubGeek.RouterWebPort)
            {
                HubGeekOnRouter = true;
                d.HasRouterHub = true;
            }

            IsHubGeekAvailable = true;
            HubGeekIp = found;
            HubGeekHint = $"已找到：{found}。点「打开极客版」即可，登录码去米家 App 里取。";
            Log($"{d.Name} 极客版：局域网找到 {found}");
        }
        finally
        {
            _findingHub = false;
        }
    }

    [RelayCommand]
    private void ToggleHubGeekHelp() => IsHubGeekHelpExpanded = !IsHubGeekHelpExpanded;

    [RelayCommand]
    private async Task RefreshCameraBridge()
    {
        if (DrawerDevice is not { IsCamera: true } d) return;
        await RefreshCameraBridgeAsync(d);
    }

    private static string AcOptionLabel(List<AcOptionItem> opts, int value, string fallback) =>
        opts.FirstOrDefault(o => o.Value == value)?.Label ?? $"{fallback}{value}";

    // ===== 风扇：档位 / 模式 / 摆风 =====

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SetFanLevel(int level)
    {
        if (_client == null || DrawerDevice is not { HasFanPanel: true } d || !d.IsOnline)
        {
            Log("风扇离线或未选中，指令未下发");
            return;
        }
        if (d.FanSchema is not { Valid: true } s || s.LevelPiid <= 0)
        {
            Log($"{d.Name} 缺少档位参数，风速未下发");
            return;
        }
        d.FanLevel = level;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetPropAsync(d.TargetDid, s.LevelSiid, s.LevelPiid, level);
            Log($"{d.Name} 风速 → {AcOptionLabel(s.Levels, level, "档")}");
        }
        catch (Exception ex)
        {
            Log($"设置风扇风速失败：{ex.Message}");
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SetFanMode(int mode)
    {
        if (_client == null || DrawerDevice is not { HasFanPanel: true } d || !d.IsOnline) return;
        if (d.FanSchema is not { Valid: true } s || s.ModePiid <= 0) return;
        d.FanMode = mode;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetPropAsync(d.TargetDid, s.ModeSiid, s.ModePiid, mode);
            Log($"{d.Name} 模式 → {AcOptionLabel(s.Modes, mode, "模式")}");
        }
        catch (Exception ex)
        {
            Log($"设置风扇模式失败：{ex.Message}");
        }
    }

    /// <summary>摆风开关：按钮先翻本地态（TwoWay 绑定），失败再翻回来。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleFanSwing(string? axis)
    {
        if (_client == null || DrawerDevice is not { HasFanPanel: true } d || !d.IsOnline)
        {
            Log("风扇离线或未选中，指令未下发");
            return;
        }
        if (d.FanSchema is not { Valid: true } s) return;

        var vertical = string.Equals(axis, "v", StringComparison.OrdinalIgnoreCase);
        if (vertical ? !s.HasSwingV : !s.HasSwingH) return;
        var siid = vertical ? s.SwingVSiid : s.SwingHSiid;
        var piid = vertical ? s.SwingVPiid : s.SwingHPiid;
        var value = vertical ? d.SwingVOn : d.SwingHOn;

        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetPropAsync(d.TargetDid, siid, piid, value);
            Log($"{d.Name} {(vertical ? "上下" : "左右")}摆风 → {(value ? "开" : "关")}");
        }
        catch (Exception ex)
        {
            if (vertical) d.SwingVOn = !value;
            else d.SwingHOn = !value;
            Log($"设置摆风失败：{ex.Message}");
        }
    }

    /// <summary>路由器常用开关：按钮先翻本地态（TwoWay 绑定），下发失败再翻回来。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleRouterSwitch(RouterSwitchState? sw)
    {
        if (sw?.Device is not { } d) return;
        if (_client is not { } client || !d.IsOnline)
        {
            sw.IsOn = !sw.IsOn;
            Log($"{d.Name} 离线，指令未下发");
            return;
        }
        if (sw.IsBusy) return;

        var value = sw.IsOn;
        sw.IsBusy = true;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await client.SetPropAsync(d.TargetDid, sw.Siid, sw.Piid, value);
            sw.IsKnown = true;
            d.RouterSchema?.RefreshSwitchKnowledge();
            Log($"{d.Name} {sw.Label} → {(value ? "开" : "关")}");
        }
        catch (Exception ex)
        {
            sw.IsOn = !value;
            Log($"设置 {d.Name} · {sw.Label} 失败：{ex.Message}");
        }
        finally
        {
            sw.IsBusy = false;
        }
    }

    // ===== 设备自带的照明开关（净烟机等） =====

/// <summary>照明开关：按钮先翻本地态（TwoWay 绑定），下发失败再翻回来。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleAuxLight(AuxLightState? light)
    {
        if (_client == null || DrawerDevice is not { HasAuxLights: true } d || light == null)
        {
            Log("照明离线或未选中，指令未下发");
            return;
        }
        if (!d.AuxLights.Contains(light)) return;
        var value = light.IsOn;
        if (!d.IsOnline)
        {
            light.IsOn = !value;
            Log($"{d.Name} 离线，指令未下发");
            return;
        }

        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        light.IsBusy = true;
        try
        {
            await _client.SetPropAsync(d.TargetDid, light.Siid, light.Piid, value);
            Log($"{d.Name} {light.Label} → {(value ? "开" : "关")}");
        }
        catch (Exception ex)
        {
            light.IsOn = !value;
            Log($"{light.Label}开关失败：{ex.Message}");
        }
        finally
        {
            light.IsBusy = false;
        }
    }

    // ===== 风扇灯：风扇服务自己的开关（整机电源留给主灯） =====

    /// <summary>风扇开关：按钮先翻本地态（TwoWay 绑定），下发失败再翻回来。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleFanPower()
    {
        if (_client == null || DrawerDevice is not { HasFanPanel: true } d)
        {
            Log("风扇离线或未选中，指令未下发");
            return;
        }
        if (d.FanSchema is not { HasOn: true } s) return;
        var value = d.FanOn;
        if (!d.IsOnline)
        {
            d.FanOn = !value;
            Log($"{d.Name} 离线，指令未下发");
            return;
        }

        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetPropAsync(d.TargetDid, s.OnSiid, s.OnPiid, value);
            Log($"{d.Name} 风扇 → {(value ? "开" : "关")}");
        }
        catch (Exception ex)
        {
            d.FanOn = !value;
            Log($"风扇开关失败：{ex.Message}");
        }
    }

    // ===== 晾衣架：升 / 停 / 降与设定高度 =====

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task AirerUpAsync() => SendAirerMotorAsync(1, "上升");

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task AirerPauseAsync() => SendAirerMotorAsync(0, "暂停");

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task AirerDownAsync() => SendAirerMotorAsync(2, "下降");

    /// <summary>升降三键共用：取值按规格枚举换算（各型号 0/1/2 的顺序不同）。</summary>
    private async Task SendAirerMotorAsync(int direction, string label)
    {
        if (DrawerDevice is not { IsAirer: true } d)
        {
            Log("晾衣架离线或未选中，指令未下发");
            return;
        }
        await SendAirerMotorCoreAsync(d, direction, label);
    }

    /// <summary>晾衣架升降实现：抽屉与户型快捷面板共用，不依赖 DrawerDevice。</summary>
    private async Task SendAirerMotorCoreAsync(MijiaDevice d, int direction, string label)
    {
        if (_client == null || !d.IsAirer || !d.IsOnline)
        {
            Log("晾衣架离线或未选中，指令未下发");
            return;
        }
        if (d.AirerSchema is not { Valid: true } s)
        {
            Log($"{d.Name} 缺少升降参数，指令未下发");
            return;
        }

        var value = direction switch
        {
            1 => s.UpValue,
            2 => s.DownValue,
            _ => s.PauseValue
        };
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetPropAsync(d.TargetDid, s.MotorSiid, s.MotorPiid, value);
            Log($"{d.Name} → {label}");
        }
        catch (Exception ex)
        {
            Log($"晾衣架控制失败：{ex.Message}");
        }
    }

    /// <summary>滑杆停 500ms 再提交一次设定高度，拖动过程中不连发请求。</summary>
    private void ScheduleAirerTargetCommit(MijiaDevice device)
    {
        if (!device.CanSetAirerPosition) return;
        _airerTargetTimer?.Dispose();
        _airerTargetTimer = DispatcherTimer.RunOnce(() =>
        {
            _airerTargetTimer = null;
            _ = CommitAirerTargetAsync(device, device.AirerTarget);
        }, TimeSpan.FromMilliseconds(500));
    }

    /// <summary>把滑杆上的高度写进 target-position；本地读数先跟手，失败再拨回。</summary>
    private async Task CommitAirerTargetAsync(MijiaDevice device, double value)
    {
        if (_client is not { } client || !device.CanSetAirerPosition || device.AirerSchema is not { } s) return;
        if (!device.IsOnline)
        {
            Log($"{device.Name} 离线，高度未下发");
            return;
        }

        var target = (int)Math.Round(Math.Clamp(value, s.TargetMin, s.TargetMax));
        if (Math.Abs(target - device.AirerPosition) < 1 && device.AirerSchema is { HasPosition: true }) return;

        var before = device.AirerPosition;
        device.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await client.SetPropAsync(device.TargetDid, s.TargetSiid, s.TargetPiid, target);
            if (s.HasPosition) device.AirerPosition = target;
            Log($"{device.Name} 高度 → {target}%");
        }
        catch (Exception ex)
        {
            if (s.HasPosition) device.AirerPosition = before;
            Log($"晾衣架高度设置失败：{ex.Message}");
        }
    }

    // ===== 热水器：目标水温与洗浴模式 =====

    /// <summary>热水器目标水温：步进器写进来的绝对值在这里校准（步长与范围取设备规格）并立即下发。</summary>
    private async Task ApplyWaterHeaterTargetTempAsync(MijiaDevice d, double target)
    {
        if (_client == null || !d.IsWaterHeater || !d.IsOnline)
        {
            Log("热水器离线或未选中，指令未下发");
            d.RefreshWaterHeaterTargetTempInput();
            return;
        }
        if (d.WaterHeaterSchema is not { HasTargetTemp: true } s)
        {
            Log($"{d.Name} 缺少目标水温参数，温度未下发");
            d.RefreshWaterHeaterTargetTempInput();
            return;
        }

        var step = s.TempStep > 0 ? s.TempStep : 1;
        var next = Math.Round(target / step) * step;
        next = Math.Clamp(next, s.TempMin, s.TempMax);
        if (Math.Abs(next - d.WaterHeaterTargetTemp) < 0.001) return;

        var prev = d.WaterHeaterTargetTemp;
        d.WaterHeaterTargetTemp = next;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetPropAsync(d.TargetDid, s.TempSiid, s.TempPiid, (int)Math.Round(next));
            Log($"{d.Name} 水温 → {next:0.#}℃");
        }
        catch (Exception ex)
        {
            // 云端拒收就把显示拨回上一次的值，别停在设备从未采纳的位置
            d.WaterHeaterTargetTemp = prev;
            d.RefreshWaterHeaterTargetTempInput();
            Log($"设置热水器水温失败：{ex.Message}");
        }
    }

    // ===== 电暖器 / 暖风机：目标温度与模式 =====

    /// <summary>电暖器目标温度：步进器写进来的绝对值在这里校准（步长与范围取设备规格）并立即下发。</summary>
    private async Task ApplyHeaterTargetTempAsync(MijiaDevice d, double target)
    {
        if (_client == null || !d.IsHeater || !d.IsOnline)
        {
            Log("电暖器离线或未选中，指令未下发");
            d.RefreshHeaterTargetTempInput();
            return;
        }
        if (d.HeaterSchema is not { HasTargetTemp: true } s)
        {
            Log($"{d.Name} 缺少目标温度参数，温度未下发");
            d.RefreshHeaterTargetTempInput();
            return;
        }

        var step = s.TempStep > 0 ? s.TempStep : 1;
        var next = Math.Round(target / step) * step;
        next = Math.Clamp(next, s.TempMin, s.TempMax);
        if (Math.Abs(next - d.HeaterTargetTemp) < 0.001) return;

        var prev = d.HeaterTargetTemp;
        d.HeaterTargetTemp = next;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetPropAsync(d.TargetDid, s.TempSiid, s.TempPiid, (int)Math.Round(next));
            Log($"{d.Name} 目标温度 → {next:0.#}℃");
        }
        catch (Exception ex)
        {
            // 云端拒收就把显示拨回上一次的值，别停在设备从未采纳的位置
            d.HeaterTargetTemp = prev;
            d.RefreshHeaterTargetTempInput();
            Log($"设置电暖器温度失败：{ex.Message}");
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SetHeaterMode(int mode)
    {
        if (_client == null || DrawerDevice is not { IsHeater: true } d || !d.IsOnline) return;
        if (d.HeaterSchema is not { HasModes: true } s) return;

        var prev = d.HeaterMode;
        d.HeaterMode = mode;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetPropAsync(d.TargetDid, s.ModeSiid, s.ModePiid, mode);
            Log($"{d.Name} 模式 → {AcOptionLabel(s.Modes, mode, "模式")}");
        }
        catch (Exception ex)
        {
            d.HeaterMode = prev;
            Log($"设置电暖器模式失败：{ex.Message}");
        }
    }

    // ===== 美的燃气热水器（0xE3，局域网直连）：目标水温与三项特色功能，值直接走第三方通道 =====

    private async Task ApplyMideaHeaterTargetTempAsync(MijiaDevice d, double target)
    {
        if (!d.IsMideaWaterHeater || !d.IsOnline || d.IsBusy)
        {
            Log($"{d.Name} 离线或正忙，水温指令未下发");
            d.RefreshMideaHeaterTargetTempInput();
            return;
        }

        var next = Math.Clamp(Math.Round(target),
            Midea.MideaWaterHeaterCommand.TempMin, Midea.MideaWaterHeaterCommand.TempMax);
        if (Math.Abs(next - d.MideaHeaterTargetTemp) < 0.001)
        {
            d.RefreshMideaHeaterTargetTempInput();
            return;
        }

        var prev = d.MideaHeaterTargetTemp;
        d.MideaHeaterTargetTemp = next; // 先按目标铺上，下发期间数字不来回闪
        d.IsBusy = true;
        try
        {
            await ThirdPartyHub.Instance.SetWaterHeaterOptionAsync(d.TargetDid,
                ThirdPartyCommandKind.TargetTemp, next, CancellationToken.None);
            Log($"{d.Name} 目标水温 → {next:0.#}℃");
        }
        catch (Exception ex)
        {
            d.MideaHeaterTargetTemp = prev;
            Log($"设置热水器水温失败：{ex.Message}");
        }
        finally
        {
            d.IsBusy = false;
            d.RefreshMideaHeaterTargetTempInput();
        }
    }

    /// <summary>快捷模式「高温水 55℃」：把目标水温一步设到 55℃。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task MideaHeaterHighTempAsync() =>
        DrawerDevice is { IsMideaWaterHeater: true } d
            ? ApplyMideaHeaterTargetTempAsync(d, Midea.MideaWaterHeaterCommand.HighTempQuick)
            : Task.CompletedTask;

    /// <summary>零冷水 / 单次零冷水 / 水量增压：开关的双绑已把目标状态写进设备，这里按它下发；
    /// 下发失败就把开关翻回去，不让界面显示一个设备上并不存在的状态。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleMideaHeaterOptionAsync(string? option)
    {
        if (DrawerDevice is not { IsMideaWaterHeater: true } d) return;
        var (on, kind, label) = option switch
        {
            "zeroCold" => (d.MideaHeaterZeroCold, ThirdPartyCommandKind.HeaterZeroColdWater, "零冷水"),
            "zeroColdPulse" => (d.MideaHeaterZeroColdPulse, ThirdPartyCommandKind.HeaterZeroColdPulse, "单次零冷水"),
            "smartVolume" => (d.MideaHeaterSmartVolume, ThirdPartyCommandKind.HeaterSmartVolume, "水量增压"),
            _ => (false, ThirdPartyCommandKind.Power, ""),
        };
        if (label.Length == 0) return;
        if (!d.IsOnline)
        {
            Log($"{d.Name} 离线，指令未下发");
            RevertMideaHeaterOption(d, option, !on);
            return;
        }

        d.IsBusy = true;
        try
        {
            await ThirdPartyHub.Instance.SetWaterHeaterOptionAsync(d.TargetDid, kind, on ? 1 : 0, CancellationToken.None);
            Log($"{d.Name} → {label}{(on ? "开启" : "关闭")}");
        }
        catch (Exception ex)
        {
            RevertMideaHeaterOption(d, option, !on);
            Log($"控制失败：{ex.Message}");
        }
        finally
        {
            d.IsBusy = false;
        }
    }

    private static void RevertMideaHeaterOption(MijiaDevice d, string? option, bool value)
    {
        switch (option)
        {
            case "zeroCold": d.MideaHeaterZeroCold = value; break;
            case "zeroColdPulse": d.MideaHeaterZeroColdPulse = value; break;
            case "smartVolume": d.MideaHeaterSmartVolume = value; break;
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SetWaterHeaterMode(int mode)
    {
        if (_client == null || DrawerDevice is not { IsWaterHeater: true } d || !d.IsOnline) return;
        if (d.WaterHeaterSchema is not { HasModes: true } s) return;

        d.WaterHeaterMode = mode;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetPropAsync(d.TargetDid, s.ModeSiid, s.ModePiid, mode);
            Log($"{d.Name} 洗浴模式 → {AcOptionLabel(s.Modes, mode, "模式")}");
        }
        catch (Exception ex)
        {
            Log($"设置洗浴模式失败：{ex.Message}");
        }
    }

    /// <summary>阀门：直接按设备自身的开关状态控制，文案只说打开 / 关闭。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task ValveOpenAsync() => SetValveAsync(true);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task ValveCloseAsync() => SetValveAsync(false);

    /// <summary>
    /// 按目标状态开关阀门：单路走通道（和单路开关同一套下发），没有通道时回落到整机电源。
    /// 已经是目标状态就直接返回，按钮高亮着，不重复发一遍指令。
    /// </summary>
    private async Task SetValveAsync(bool open)
    {
        if (_client == null || DrawerDevice is not { } d) return;
        if (!d.IsOnline)
        {
            Log($"{d.Name} 离线，指令未下发");
            return;
        }
        if (d.IsBusy || d.IsOn == open) return;

        d.IsBusy = true;
        d.IsOn = open; // 先按目标铺上，下发期间状态文字不来回闪
        try
        {
            if (d.Channels.Count == 1)
            {
                var channel = d.Channels[0];
                channel.IsOn = open;
                await ToggleChannelAsync(channel);
            }
            else
            {
                await _client.SetPowerAsync(d, open);
            }
            Log($"{d.Name} → {d.ValveStateText}");
        }
        catch (Exception ex)
        {
            Log($"控制失败：{ex.Message}");
            d.IsOn = !open;
            d.SyncOnFromChannels();
        }
        finally
        {
            d.IsBusy = false;
            UpdateStats();
        }
    }

    // ===== 窗帘：点击驱动的固定时长开合动画 =====
    /// <summary>每台窗帘各自跑的动画：同一台换指令就取消旧的，不同窗帘之间互不影响（逻辑见 CurtainAnimator）。</summary>
    private readonly CurtainAnimator _curtainAnimator = new();

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task CurtainOpenAsync() => SendCurtainMotorAsync(MijiaClient.CurtainOpen, "打开");

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task CurtainPauseAsync() => SendCurtainMotorAsync(MijiaClient.CurtainPause, "暂停");

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task CurtainCloseAsync() => SendCurtainMotorAsync(MijiaClient.CurtainClose, "关闭");

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task CurtainChannelOpenAsync(CurtainChannel? channel) =>
        SendCurtainMotorAsync(MijiaClient.CurtainOpen, "打开", channel);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task CurtainChannelPauseAsync(CurtainChannel? channel) =>
        SendCurtainMotorAsync(MijiaClient.CurtainPause, "暂停", channel);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task CurtainChannelCloseAsync(CurtainChannel? channel) =>
        SendCurtainMotorAsync(MijiaClient.CurtainClose, "关闭", channel);

    /// <summary>
    /// 窗帘 / 开窗器电机三键共用：0 停 / 1 开 / 2 关，同一设备由 IsBusy 拦连点。
    /// <paramref name="channel"/> 为空时走整体控制：单机就是整台，多电机有总控发总控、
    /// 没总控就逐条分控一起发；每条电机各跑各的本地动画与停稳等待，互不打断。
    /// </summary>
    private async Task SendCurtainMotorAsync(int motor, string label, CurtainChannel? channel = null)
    {
        if (_client is not { } client || DrawerDevice is not { IsCurtainLike: true } d || !d.IsOnline)
        {
            Log("窗帘 / 开窗器离线或未选中，指令未下发");
            return;
        }
        if (channel != null && (!ReferenceEquals(channel.Owner, d) || !d.CurtainChannels.Contains(channel))) return;
        if (d.IsBusy) return;

        var targets = new List<(ICurtainMotorState State, CurtainChannel? Channel)>();
        if (channel != null) targets.Add((channel, channel));
        else if (d.CurtainSchema is { IsMultiMotor: true } multi)
        {
            // 有总控：总控会同时带动两条分控；没有总控：两条分别下发
            var list = multi.HasPrimary ? multi.Channels.Where(c => c.IsPrimary) : multi.Channels;
            foreach (var c in list) targets.Add((c, c));
        }
        else targets.Add((d, null));

        d.IsBusy = true;
        try
        {
            foreach (var (state, ch) in targets)
            {
                var before = state.CurtainPosition;
                // 有当前位置回读的电机才等停稳；没有的只能按本地动画收口
                var canTrack = ch?.HasPosition ?? (d.CurtainSchema is { HasPosition: true });
                // 先把画面动起来，不等云端回包：点击的手感是即时的
                if (motor == MijiaClient.CurtainPause)
                {
                    var wasMoving = _curtainAnimator.IsRunning(state.MotorKey);
                    _curtainAnimator.Pause(state);
                    // 运动中按暂停：等电机停稳上报真实位置，别让出发前的旧读数把画面拽回去
                    if (wasMoving && canTrack)
                        CurtainSettle.Arm(state, (int)Math.Round(state.CurtainPosition), paused: true,
                            Environment.TickCount64);
                }
                else
                {
                    var target = motor == MijiaClient.CurtainOpen ? 100 : 0;
                    if (ch != null) SetCurtainChannelTargetSilently(ch, target);
                    else SetCurtainTargetSilently(d, target);
                    _curtainAnimator.Start(state, target, holdMotion: canTrack);
                    if (canTrack) CurtainSettle.Arm(state, target, paused: false, Environment.TickCount64);
                    AccelerateCurtainStateSync(d);
                }

                try
                {
                    if (ch != null) await client.SetCurtainMotorAsync(d.TargetDid, motor, ch);
                    else await client.SetCurtainMotorAsync(d.TargetDid, motor, d.CurtainSchema);
                    Log($"{d.Name} {ch?.Label ?? d.CurtainPanelTitle} → {label}");
                }
                catch (Exception ex)
                {
                    if (motor != MijiaClient.CurtainPause)
                    {
                        _curtainAnimator.Restore(state, before);
                        if (ch != null) SetCurtainChannelTargetSilently(ch, before);
                        else SetCurtainTargetSilently(d, before);
                    }
                    CurtainSettle.Clear(state);
                    Log($"{ch?.Label ?? d.CurtainPanelTitle}控制失败：{ex.Message}");
                }
            }
        }
        finally
        {
            d.IsBusy = false;
            UpdateStats();
        }
    }

    /// <summary>动画时长只存本机：停 400ms 写一次偏好，拖动过程中不连续落盘。</summary>
    private void ScheduleCurtainTravelSave(MijiaDevice device)
    {
        if (!device.IsCurtainLike || string.IsNullOrEmpty(device.Did)) return;
        _curtainTravelTimer?.Dispose();
        _curtainTravelTimer = DispatcherTimer.RunOnce(() =>
        {
            _curtainTravelTimer = null;
            AppSettingsStore.SetCurtainTravelSeconds(device.Did, device.CurtainTravelSeconds);
        }, TimeSpan.FromMilliseconds(400));
    }

    /// <summary>滑杆停 500ms 再提交一次目标开合度，拖动过程中不连发请求。</summary>
    private void ScheduleCurtainTargetCommit(MijiaDevice device)
    {
        if (!device.CanSetCurtainPosition) return;
        _curtainTargetTimer?.Dispose();
        _curtainTargetTimer = DispatcherTimer.RunOnce(() =>
        {
            _curtainTargetTimer = null;
            _ = CommitCurtainTargetAsync(device);
        }, TimeSpan.FromMilliseconds(500));
    }

    /// <summary>
    /// 把滑杆上的开合度写进 target-position：先按目标铺动画，写成功后由轮询在停稳时回填真实位置
    /// （等待期内旧读数不覆盖画面，口径见 <see cref="CurtainSettle"/>）。
    /// </summary>
    private async Task CommitCurtainTargetAsync(MijiaDevice device)
    {
        if (_client is not { } client || !device.IsCurtainLike || !device.CanSetCurtainPosition) return;
        if (!device.IsOnline)
        {
            Log($"{device.Name} 离线，开合度未下发");
            return;
        }

        var target = (int)Math.Round(Math.Clamp(device.CurtainTarget, 0, 100));
        SetCurtainTargetSilently(device, target);
        var before = device.CurtainPosition;
        if (Math.Abs(target - before) < 1 && !_curtainAnimator.IsRunning(device.TargetDid)) return;

        if (device.IsBusy) return;
        device.IsBusy = true;
        var canTrack = device.CurtainSchema is { HasPosition: true };
        _curtainAnimator.Start(device, target, holdMotion: canTrack);
        if (canTrack) CurtainSettle.Arm(device, target, paused: false, Environment.TickCount64);
        AccelerateCurtainStateSync(device);

        try
        {
            await client.SetCurtainPositionAsync(device.TargetDid, target, device.CurtainSchema);
            Log($"{device.Name} 开合度 → {target}%");
        }
        catch (Exception ex)
        {
            _curtainAnimator.Restore(device, before);
            CurtainSettle.Clear(device);
            SetCurtainTargetSilently(device, before);
            Log($"开合度设置失败：{ex.Message}");
        }
        finally
        {
            device.IsBusy = false;
            UpdateStats();
        }
    }

    /// <summary>程序化改滑杆值：抽屉回填、跟随开关指令与停稳位置，不触发一次反向下发。</summary>
    private void SetCurtainTargetSilently(MijiaDevice device, double value)
    {
        _curtainTargetSyncing = true;
        try { device.CurtainTarget = Math.Clamp(value, 0.0, 100.0); }
        finally { _curtainTargetSyncing = false; }
    }

    /// <summary>分控滑杆停 500ms 再提交一次目标开合度，拖动过程中不连发请求。</summary>
    private void ScheduleCurtainChannelTargetCommit(MijiaDevice device, CurtainChannel channel)
    {
        if (!channel.CanSetPosition) return;
        if (_curtainChannelTimers.TryGetValue(channel, out var old)) old.Dispose();
        _curtainChannelTimers[channel] = DispatcherTimer.RunOnce(() =>
        {
            _curtainChannelTimers.Remove(channel);
            _ = CommitCurtainChannelTargetAsync(device, channel);
        }, TimeSpan.FromMilliseconds(500));
    }

    /// <summary>把某条分控滑杆的开合度写进它自己的 target-position，停稳回填口径与单机一致。</summary>
    private async Task CommitCurtainChannelTargetAsync(MijiaDevice device, CurtainChannel channel)
    {
        if (_client is not { } client || !channel.CanSetPosition || !device.IsOnline) return;
        if (!ReferenceEquals(device, DrawerDevice) || device.IsBusy) return;
        // 规格重建过就换成了新通道对象：旧滑杆的防抖提交不能再发出去
        if (!device.CurtainChannels.Contains(channel)) return;

        var target = (int)Math.Round(Math.Clamp(channel.CurtainTarget, 0, 100));
        SetCurtainChannelTargetSilently(channel, target);
        var before = channel.CurtainPosition;
        if (Math.Abs(target - before) < 1 && !_curtainAnimator.IsRunning(channel.MotorKey)) return;

        device.IsBusy = true;
        var canTrack = channel.HasPosition;
        _curtainAnimator.Start(channel, target, holdMotion: canTrack);
        if (canTrack) CurtainSettle.Arm(channel, target, paused: false, Environment.TickCount64);
        AccelerateCurtainStateSync(device);

        try
        {
            await client.SetCurtainPositionAsync(device.TargetDid, target, channel);
            Log($"{device.Name} {channel.Label} → {target}%");
        }
        catch (Exception ex)
        {
            _curtainAnimator.Restore(channel, before);
            CurtainSettle.Clear(channel);
            SetCurtainChannelTargetSilently(channel, before);
            Log($"{channel.Label}开合度设置失败：{ex.Message}");
        }
        finally
        {
            device.IsBusy = false;
            UpdateStats();
        }
    }

    /// <summary>程序化改分控滑杆：打开 / 关闭、停稳回填、初值回填都不触发反向下发。</summary>
    private void SetCurtainChannelTargetSilently(CurtainChannel channel, double value)
    {
        _curtainTargetSyncing = true;
        try { channel.CurtainTarget = Math.Clamp(value, 0.0, 100.0); }
        finally { _curtainTargetSyncing = false; }
    }
}

