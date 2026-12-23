// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;
using MiHomeHub.Services.ThirdParty;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>主页「第三方 · 接入设置」弹窗：顶部按品牌 / 水电燃气切换，内容由主页统一维护。</summary>
public partial class ThirdPartySetupDialogView : UserControl
{
    public ThirdPartySetupDialogView()
    {
        InitializeComponent();
    }

    /// <summary>顶部页签切换：0 格力 / 1 美的 / 2 石头 / 3 涂鸦 / 4 海尔 / 5 水电燃气。</summary>
    private void OnTabClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var idx)
            && DataContext is MainViewModel vm)
        {
            vm.ThirdPartySetupTab = idx;
        }
    }

    /// <summary>「发现新设备」里点「添加」：确认这台是自己的设备并接入。</summary>
    private async void OnApprovePendingClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ThirdPartyPendingInfo item } button
            || DataContext is not MainViewModel vm) return;
        button.IsEnabled = false;
        await vm.ApproveThirdPartyDeviceAsync(item);
    }

    /// <summary>「发现新设备」里点「忽略」：记住这台，之后不再列出。</summary>
    private async void OnIgnorePendingClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ThirdPartyPendingInfo item } button
            || DataContext is not MainViewModel vm) return;
        button.IsEnabled = false;
        await vm.IgnoreThirdPartyDeviceAsync(item);
    }

    /// <summary>「发现新设备」里点「全部忽略」：当前页签待确认的设备一次全忽略。</summary>
    private async void OnIgnoreAllPendingClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || DataContext is not MainViewModel vm) return;
        button.IsEnabled = false;
        await vm.IgnoreAllThirdPartyPendingAsync();
    }

    /// <summary>「已接入」里点「移除」：清掉接入选择，回到「发现新设备」可重新添加或忽略。</summary>
    private async void OnRemoveApprovedClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ThirdPartyDeviceInfo item } button
            || DataContext is not MainViewModel vm) return;
        button.IsEnabled = false;
        await vm.RemoveThirdPartyDeviceAsync(item);
    }
}