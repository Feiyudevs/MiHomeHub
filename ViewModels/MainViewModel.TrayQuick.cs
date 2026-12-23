// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>托盘菜单左侧「常用设备」卡的对接层。</summary>
public partial class MainViewModel
{
    private TrayQuickVm? _quick;

    /// <summary>
    /// 托盘「常用设备」清单：托盘菜单窗口绑定它。首次访问才建（要挂设备列表监听，
    /// 静默启动时主界面内容树还没搭起来，没必要一开机就订阅）。
    /// </summary>
    public TrayQuickVm Quick => _quick ??= new TrayQuickVm(this);

    /// <summary>各下拉必须用各自的 OptionItem 实例：IsSelected 会写进选项对象，共用会被别的下拉覆盖勾选。</summary>
    private static ObservableCollection<OptionItem> CreateTrayClickOptions() => new()
    {
        new OptionItem { Label = "打开主界面", Value = TrayClickActions.MainKey },
        new OptionItem { Label = "常用设备 / 场景", Value = TrayClickActions.QuickKey },
        new OptionItem { Label = "托盘菜单", Value = TrayClickActions.MenuKey },
        new OptionItem { Label = "无操作", Value = TrayClickActions.NoneKey }
    };

    public ObservableCollection<OptionItem> TrayLeftClickOptions { get; } = CreateTrayClickOptions();
    public ObservableCollection<OptionItem> TrayLeftDoubleClickOptions { get; } = CreateTrayClickOptions();
    public ObservableCollection<OptionItem> TrayRightClickOptions { get; } = CreateTrayClickOptions();

    [ObservableProperty] private string _trayLeftClickKey = AppSettingsStore.TrayLeftClickActionKey;

    partial void OnTrayLeftClickKeyChanged(string value) =>
        AppSettingsStore.SetTrayLeftClickAction(value);

    [ObservableProperty] private string _trayLeftDoubleClickKey = AppSettingsStore.TrayLeftDoubleClickActionKey;

    partial void OnTrayLeftDoubleClickKeyChanged(string value) =>
        AppSettingsStore.SetTrayLeftDoubleClickAction(value);

    [ObservableProperty] private string _trayRightClickKey = AppSettingsStore.TrayRightClickActionKey;

    partial void OnTrayRightClickKeyChanged(string value) =>
        AppSettingsStore.SetTrayRightClickAction(value);
}