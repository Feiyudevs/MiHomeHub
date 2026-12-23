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

    /// <summary>顶部页签切换：0 格力 / 1 美的 / 2 石头 / 3 涂鸦 / 4 海尔 / 5 水电燃气 / 6 插件。</summary>
    private void OnTabClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var idx)
            && DataContext is MainViewModel vm)
        {
            vm.ThirdPartySetupTab = idx;
        }
    }

    /// <summary>插件市场：安装 / 更新插件。</summary>
    private async void OnInstallPluginClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: PluginMarketItem item } button
            && DataContext is MainViewModel vm)
        {
            button.IsEnabled = false;
            try { await vm.InstallOrUpdatePluginAsync(item); }
            finally { button.IsEnabled = true; }
        }
    }

    /// <summary>插件市场：卸载插件。</summary>
    private async void OnUninstallPluginClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: PluginMarketItem item } button
            && DataContext is MainViewModel vm)
        {
            button.IsEnabled = false;
            try { await vm.UninstallPluginAsync(item); }
            finally { button.IsEnabled = true; }
        }
    }

    /// <summary>插件市场：提交登录表单，调用插件自己的登录流程。</summary>
    private async void OnAuthorizePluginClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: PluginMarketItem item } button
            && DataContext is MainViewModel vm)
        {
            button.IsEnabled = false;
            try { await vm.AuthorizePluginAsync(item); }
            finally { button.IsEnabled = true; }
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