// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 路由器详情的「接入设备」：进详情先读一次清单，读过的这台设备不再重复拉；
/// 手动刷新与展开 / 收起都走这里的命令。
/// </summary>
public partial class MainViewModel
{
    /// <summary>最后一次接入设备读取的序号：换设备或再点刷新后，旧结果直接丢掉。</summary>
    private int _routerClientsSeq;

    private async Task LoadRouterClientsAsync(MijiaDevice device, bool force = false)
    {
        if (device.RouterClients is not { } panel) return;
        if (panel.IsLoading) return;
        if (panel.Loaded && !force) return;
        if (_client is not { } client) return;

        var seq = ++_routerClientsSeq;
        panel.StartLoading();
        try
        {
            var report = await RouterGateway.LoadAsync(client, device);
            if (seq != _routerClientsSeq || !ReferenceEquals(DrawerDevice, device)) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!ReferenceEquals(DrawerDevice, device) || !ReferenceEquals(device.RouterClients, panel)) return;
                panel.Apply(report);
            });
        }
        catch (Exception ex)
        {
            if (seq != _routerClientsSeq) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!ReferenceEquals(DrawerDevice, device) || !ReferenceEquals(device.RouterClients, panel)) return;
                panel.Fail($"接入设备读取失败：{ex.Message}");
            });
        }
    }

    /// <summary>标题右侧那颗「收起 / 查看 N 台」：展开时还没读过清单就补读一次。</summary>
    [RelayCommand]
    private void ToggleRouterClients()
    {
        if (DrawerDevice is not { RouterClients: { } panel } device) return;
        panel.IsExpanded = !panel.IsExpanded;
        if (panel.IsExpanded && !panel.Loaded) _ = LoadRouterClientsAsync(device);
    }

    /// <summary>刷新接入设备清单：换台手机、连了新的电脑以后手动重拉一次。</summary>
    [RelayCommand]
    private void RefreshRouterClients()
    {
        if (DrawerDevice is not { RouterClients: not null } device) return;
        _ = LoadRouterClientsAsync(device, force: true);
    }

    /// <summary>点一台设备：展开它的 IP / MAC / 型号这些详情。</summary>
    [RelayCommand]
    private void ToggleRouterClient(RouterClientVm? client)
    {
        if (client == null) return;
        client.IsExpanded = !client.IsExpanded;
    }
}
