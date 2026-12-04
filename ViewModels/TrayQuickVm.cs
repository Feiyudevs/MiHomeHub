// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 托盘菜单左侧「常用」卡：把几台天天要点的设备和几个常跑的场景钉在托盘菜单旁边，
/// 点一下就开关 / 执行，不用先唤出主界面。清单只存标识（顺序即显示顺序），
/// 实例按标识从主列表里认，切家庭 / 刷新后自动跟上；加内容复用桌面组件那套「添加设备」弹窗。
/// </summary>
public sealed partial class TrayQuickVm : ObservableObject, IPickerTarget
{
    private readonly MainViewModel _main;
    private readonly List<string> _keys;
    private readonly List<string> _sceneIds;

    public TrayQuickVm(MainViewModel main)
    {
        _main = main;
        var saved = TrayQuickStore.Load();
        _keys = saved.Devices;
        _sceneIds = saved.Scenes;
        Devices.CollectionChanged += OnContentChanged;
        Scenes.CollectionChanged += OnContentChanged;
        main.DevicesReloaded += Reload;
        Reload();
    }

    public MainViewModel Main => _main;

    public ObservableCollection<MijiaDevice> Devices { get; } = new();

    /// <summary>常用卡里的场景：只收手动场景（自动化没有「点一下就跑」的语义）。</summary>
    public ObservableCollection<SceneCardItem> Scenes { get; } = new();

    public bool IsEmpty => Devices.Count == 0 && Scenes.Count == 0;

    /// <summary>两块列表各自决定显不显示：只有场景的卡不该看到一排空设备格。</summary>
    public bool HasDevices => Devices.Count > 0;

    public bool HasScenes => Scenes.Count > 0;

    /// <summary>true = 双列小卡；false = 单列大卡（与主界面同一张卡）。</summary>
    [ObservableProperty] private bool _isTwoColumn = AppSettingsStore.TrayQuickTwoColumn;

    /// <summary>标题栏那枚排版按钮的悬停提示：直接说清「现在是什么、点一下变成什么」。</summary>
    public string ColumnsTip => IsTwoColumn ? "当前双列 · 点一下换成单列大卡" : "当前单列 · 点一下换成双列小卡";

    partial void OnIsTwoColumnChanged(bool value)
    {
        AppSettingsStore.SetTrayQuickTwoColumn(value);
        OnPropertyChanged(nameof(ColumnsTip));
    }

    /// <summary>单列 / 双列来回切。卡片高度跟着换，双列时用缩小的那张卡。</summary>
    [RelayCommand]
    private void ToggleColumns() => IsTwoColumn = !IsTwoColumn;

    private void OnContentChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasDevices));
        OnPropertyChanged(nameof(HasScenes));
    }

    /// <summary>
    /// 按存下来的标识顺序重建实例；主列表里已经找不到的（换了家庭 / 被并组藏起来）暂时不上屏。
    /// 场景每次刷新都是新实例，只有 scene_id 能用来认人。
    /// </summary>
    public void Reload()
    {
        var next = _keys
            .Select(key => _main.FindZoneDevice(key))
            .Where(d => d != null)
            .Select(d => d!)
            .ToList();

        if (next.Count != Devices.Count || !next.SequenceEqual(Devices))
        {
            Devices.Clear();
            foreach (var d in next) Devices.Add(d);
        }

        var pool = _main.SceneItems;
        var nextScenes = _sceneIds
            .Select(id => pool.FirstOrDefault(s => string.Equals(s.Scene.SceneId, id, StringComparison.Ordinal)))
            .Where(s => s != null)
            .Select(s => s!)
            .ToList();

        if (nextScenes.Count == Scenes.Count && nextScenes.SequenceEqual(Scenes)) return;

        Scenes.Clear();
        foreach (var s in nextScenes) Scenes.Add(s);
    }

    private void Save() => TrayQuickStore.Save(_keys, _sceneIds);

    // ===== IPickerTarget：与桌面分区同一套语义，勾选即时生效 =====

    public bool Contains(string cardKey) => _keys.Contains(cardKey);

    public bool ContainsScene(string sceneId) => _sceneIds.Contains(sceneId);

    public void AddDevice(MijiaDevice device)
    {
        if (device == null || string.IsNullOrEmpty(device.CardKey)) return;
        if (_keys.Contains(device.CardKey)) return;
        _keys.Add(device.CardKey);
        if (!Devices.Contains(device)) Devices.Add(device);
        Save();
    }

    public void RemoveDevice(MijiaDevice device)
    {
        if (device == null) return;
        _keys.Remove(device.CardKey);
        Devices.Remove(device);
        Save();
    }

    public void AddScene(SceneCardItem scene)
    {
        if (scene == null || string.IsNullOrEmpty(scene.Scene.SceneId)) return;
        var id = scene.Scene.SceneId;
        if (_sceneIds.Contains(id)) return;
        _sceneIds.Add(id);
        if (!Scenes.Contains(scene)) Scenes.Add(scene);
        Save();
    }

    public void RemoveScene(SceneCardItem scene)
    {
        if (scene == null) return;
        _sceneIds.Remove(scene.Scene.SceneId);
        Scenes.Remove(scene);
        Save();
    }

    // ===== 交互 =====

    /// <summary>右上角「＋」：复用桌面组件的添加设备弹窗，勾选即时加进常用卡。</summary>
    [RelayCommand]
    private void Add() => DesktopHost.OpenPickerFor(this, "添加常用设备 / 场景", includeScenes: true,
        emptySubtitle: "勾选设备或场景加入托盘常用");

    /// <summary>
    /// 点整张卡片：先把本机状态翻过来再下发 —— 与主界面一致，那边是电源键的 TwoWay 绑定先翻好
    /// <see cref="MijiaDevice.IsOn"/>、命令再按当前值下发；这里没有那层绑定，不翻就等于把现在的状态
    /// 又发了一遍，点了看不出任何变化。
    /// 没有开关可拨的（阀门、传感器这类）改成弹控制面板，免得点了没反应。
    /// </summary>
    [RelayCommand]
    private void Tap(MijiaDevice? device)
    {
        if (device == null) return;
        if (!device.ShowCardPower)
        {
            OpenPanel(device);
            return;
        }
        if (device.IsBusy) return;
        device.IsOn = !device.IsOn;
        _main.ToggleDeviceCommand.Execute(device);
    }

    /// <summary>
    /// 卡片右侧的电源键：与主界面同一套语义 —— 键本身是 TwoWay 绑到 IsOn，
    /// 点下去绑定先把状态翻好，这里直接按当前值下发，**不要再翻一次**。
    /// </summary>
    [RelayCommand]
    private void Toggle(MijiaDevice? device)
    {
        if (device == null) return;
        if (!device.ShowCardPower)
        {
            OpenPanel(device);
            return;
        }
        _main.ToggleDeviceCommand.Execute(device);
    }

    /// <summary>右键「打开控制面板」：与桌面分区点卡片同一个弹窗。</summary>
    [RelayCommand]
    private void OpenPanel(MijiaDevice? device)
    {
        if (device == null) return;
        DesktopHost.OpenDevicePanel(_main, device, null);
    }

    /// <summary>右键「从常用移除」：只把设备从这张卡上拿掉，设备本身与主列表都不动。</summary>
    [RelayCommand]
    private void Remove(MijiaDevice? device)
    {
        if (device == null || !Contains(device.CardKey)) return;
        RemoveDevice(device);
        _main.AppendLog($"「{device.CardName}」已从托盘常用移除");
    }

    /// <summary>点场景卡：直接执行，与场景页那颗播放按钮同一个命令。</summary>
    [RelayCommand]
    private void RunScene(SceneCardItem? scene)
    {
        if (scene == null) return;
        _main.RunSceneCommand.Execute(scene);
    }

    /// <summary>场景卡右键「从常用移除」：与设备同一套语义，只断开关联。</summary>
    [RelayCommand]
    private void RemoveSceneCard(SceneCardItem? scene)
    {
        if (scene == null || !ContainsScene(scene.Scene.SceneId)) return;
        var name = scene.Name;
        RemoveScene(scene);
        _main.AppendLog($"场景「{name}」已从托盘常用移除");
    }
}
