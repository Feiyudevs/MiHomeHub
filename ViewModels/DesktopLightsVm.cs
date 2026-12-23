// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Media;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Controls;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 桌面全屋灯光分区：一张卡把全屋的灯按房间铺开 —— 顶部是房间页签（排不下自动换行），
/// 下面是灯光卡片宫格。卡片与「全屋灯光」弹窗同一张（<see cref="IDeviceCardHost"/>），
/// 点卡片弹控制窗、拨开关直接下发；灯是哪些跟着主列表实时走，不挂固定设备清单。
/// </summary>
public partial class DesktopLightsVm : DesktopZoneVm, IDeviceCardHost
{
    public const string AllRooms = "全部";

    /// <summary>顶部房间页签：「全部」固定第一，其余只列真有灯的房间。</summary>
    public ObservableCollection<StatRoomTab> Rooms { get; } = new();

    /// <summary>当前房间筛选下上屏的灯光卡片。</summary>
    public ObservableCollection<MijiaDevice> Devices { get; } = new();

    private readonly List<MijiaDevice> _all = new();
    private readonly HashSet<MijiaDevice> _watched = new();

    public DesktopLightsVm(MainViewModel main, DesktopGroupModel model)
        : base(main, model)
    {
        RefreshAppearance();
        LoadDevices();
    }

    // ===== 设备卡宿主契约 =====

    /// <summary>点卡片 → 弹窗里展示这台设备的控制内容。</summary>
    public ICommand OpenCardCommand => OpenDeviceCommand;

    /// <summary>拨开关 → 复用主视图模型的下发逻辑，状态跟着轮询回填。</summary>
    public ICommand ToggleSwitchCommand => Main.ToggleDeviceCommand;

    /// <summary>灯光分区里卡片不挂右键菜单（没有可移除的固定清单）。</summary>
    public ICommand? CardMenuCommand => null;

    public string CardMenuText => "";

    public Geometry CardMenuIcon => CardMenuIcons.Remove;

    public ICommand? HideCardCommand => null;

    public ICommand? RemoveCardCommand => null;

    public ICommand? EditCardInfoCommand => null;

    public override bool ShowCount => true;

    /// <summary>徽标「亮着 / 总盏数」，与全屋灯光弹窗同一口径（多键墙开按标了灯的键数算）。</summary>
    public override string CountText
    {
        get
        {
            var total = Devices.Sum(UnitOf);
            var lit = Devices.Where(d => d.IsOnline).Sum(d => Math.Max(0, d.LitLightUnits));
            return $"{lit}/{total}";
        }
    }

    private static int UnitOf(MijiaDevice d) => Math.Max(d.LightUnitCount, d.IsBoundLightKey ? 1 : 0);

    private static bool IsLitOn(MijiaDevice d) => d.IsOnline && d.LitLightUnits > 0;

    // ===== 标题栏全开 / 全关（按当前筛选范围：全部 = 全屋，某间房 = 只动这间） =====

    /// <summary>还能开 / 还亮着的盏数：只算在线设备，与「全屋灯光」弹窗的批量口径一致。</summary>
    private (int NeedOn, int NeedOff) BatchCounts()
    {
        var needOn = 0;
        var needOff = 0;
        foreach (var d in Devices)
        {
            if (!d.IsOnline) continue;
            var units = UnitOf(d);
            var lit = Math.Max(0, d.LitLightUnits);
            needOn += Math.Max(0, units - lit);
            needOff += lit;
        }
        return (needOn, needOff);
    }

    public override bool CanTurnAllOn => BatchCounts().NeedOn > 0;

    public override bool CanTurnAllOff => BatchCounts().NeedOff > 0;

    public override string TurnAllOnTip
    {
        get
        {
            var scope = BatchScopeName;
            var count = BatchCounts().NeedOn;
            return count > 0 ? $"把{scope}关着的 {count} 盏灯全部打开" : $"{scope}的灯已经全开";
        }
    }

    public override string TurnAllOffTip
    {
        get
        {
            var scope = BatchScopeName;
            var count = BatchCounts().NeedOff;
            return count > 0 ? $"把{scope}亮着的 {count} 盏灯全部关掉" : $"{scope}的灯已经全关";
        }
    }

    private string BatchScopeName => Model.LightsRoom == AllRooms ? "全屋" : $"「{Model.LightsRoom}」";

    [RelayCommand]
    private Task TurnAllOn() => Main.SetZoneLightsAsync(Devices.ToList(), true);

    [RelayCommand]
    private Task TurnAllOff() => Main.SetZoneLightsAsync(Devices.ToList(), false);

    /// <summary>盏数与批量按钮状态一起刷新：灯数变了，全开 / 全关的可用态和悬停提示跟着变。</summary>
    private void NotifyLightCounts()
    {
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(CanTurnAllOn));
        OnPropertyChanged(nameof(CanTurnAllOff));
        OnPropertyChanged(nameof(TurnAllOnTip));
        OnPropertyChanged(nameof(TurnAllOffTip));
    }

    protected override string DangerText => "关闭灯光分区";

    protected override string DangerConfirmText => "确认关闭？";

    public override string EmptyHint => "还没有识别到灯";

    public override bool IsEmpty => Devices.Count == 0;

    public bool HasDevices => Devices.Count > 0;

    public bool HasRooms => Rooms.Count > 0;

    /// <summary>按主列表重建灯光清单与房间页签；设备换代 / 标为灯变化时由 DesktopHost 统一广播。</summary>
    public override void LoadDevices()
    {
        var next = Main.BuildLightZoneDevices();
        SyncWatch(next);
        _all.Clear();
        _all.AddRange(next);
        RebuildRooms();
        ApplyFilter();
    }

    private void SyncWatch(List<MijiaDevice> next)
    {
        foreach (var d in next)
            if (_watched.Add(d)) d.PropertyChanged += OnDevicePropChanged;

        if (_watched.Count > next.Count)
        {
            var live = new HashSet<MijiaDevice>(next);
            foreach (var d in _watched)
                if (!live.Contains(d)) d.PropertyChanged -= OnDevicePropChanged;
            _watched.IntersectWith(live);
        }
    }

    private void OnDevicePropChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MijiaDevice.RoomName) or nameof(MijiaDevice.IsLightLike))
        {
            LoadDevices();
            return;
        }

        if (e.PropertyName is nameof(MijiaDevice.LitLightUnits) or nameof(MijiaDevice.IsOnline)
            or nameof(MijiaDevice.IsOn))
        {
            NotifyLightCounts();
            RefreshRoomLights();
        }
    }

    /// <summary>分区收掉时摘掉设备监听，设备实例归主列表管，VM 才能被正常回收。</summary>
    public void Detach()
    {
        foreach (var d in _watched) d.PropertyChanged -= OnDevicePropChanged;
        _watched.Clear();
    }

    /// <summary>
    /// 房间页签跟着灯走：「全部」固定第一，其余按侧栏房间顺序挑出真有灯的房间，
    /// 侧栏还没收录的房间按名称补在后面；名字与顺序没变时只刷新选中态与灯标。
    /// </summary>
    private void RebuildRooms()
    {
        var present = new HashSet<string>(
            _all.Select(d => d.RoomName).Where(n => !string.IsNullOrEmpty(n)), StringComparer.Ordinal);
        var names = new List<string> { AllRooms };
        foreach (var chip in Main.Rooms)
            if (!chip.IsLocked && present.Contains(chip.Name) && !names.Contains(chip.Name))
                names.Add(chip.Name);
        foreach (var name in present.Except(names, StringComparer.Ordinal)
                     .OrderBy(n => n, StringComparer.CurrentCulture))
            names.Add(name);

        // 选中的房间没有灯了（灯被删 / 标为灯取消 / 换家庭）就退回「全部」
        if (Model.LightsRoom != AllRooms && !names.Contains(Model.LightsRoom))
            Model.LightsRoom = AllRooms;

        var same = Rooms.Count == names.Count;
        if (same)
        {
            for (var i = 0; i < names.Count; i++)
            {
                if (string.Equals(Rooms[i].Name, names[i], StringComparison.Ordinal)) continue;
                same = false;
                break;
            }
        }

        if (!same)
        {
            Rooms.Clear();
            foreach (var name in names) Rooms.Add(new StatRoomTab(name));
        }

        foreach (var tab in Rooms)
            tab.IsSelected = string.Equals(tab.Name, Model.LightsRoom, StringComparison.Ordinal);
        RefreshRoomLights();
        OnPropertyChanged(nameof(HasRooms));
    }

    /// <summary>页签灯标：这间房还开着灯就亮一横黄线；「全部」在任意房间有灯亮着时一起点亮。</summary>
    private void RefreshRoomLights()
    {
        foreach (var tab in Rooms)
            tab.HasLightOn = string.Equals(tab.Name, AllRooms, StringComparison.Ordinal)
                ? _all.Any(IsLitOn)
                : _all.Any(d => IsLitOn(d) && string.Equals(d.RoomName, tab.Name, StringComparison.Ordinal));
    }

    private void ApplyFilter()
    {
        var next = Model.LightsRoom == AllRooms
            ? _all
            : _all.Where(d => string.Equals(d.RoomName, Model.LightsRoom, StringComparison.Ordinal)).ToList();

        if (!Devices.SequenceEqual(next))
        {
            Devices.Clear();
            foreach (var d in next) Devices.Add(d);
        }

        NotifyLightCounts();
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasDevices));
    }

    /// <summary>点顶部房间页签：切换筛选并记住，重开分区还停在这间房。</summary>
    [RelayCommand]
    private void SelectRoom(StatRoomTab? tab)
    {
        if (tab == null) return;
        if (string.Equals(tab.Name, Model.LightsRoom, StringComparison.Ordinal)) return;

        Model.LightsRoom = tab.Name;
        foreach (var t in Rooms)
            t.IsSelected = string.Equals(t.Name, tab.Name, StringComparison.Ordinal);

        ApplyFilter();
        DesktopHost.Save();
    }

    [RelayCommand]
    private void OpenDevice(MijiaDevice? device)
    {
        if (device == null) return;
        // 带上自己：控制弹窗要落在点它的那块屏幕上
        DesktopHost.OpenDevicePanel(Main, device, this);
    }

    protected override void RemoveZone() => DesktopHost.HideLights();
}