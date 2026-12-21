// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>第三方导航页：顶部页签切换第三方设备（格力 / 美的 / 石头等局域网直连）与电网独立页。</summary>
public partial class ThirdPartyView : UserControl
{
    public ThirdPartyView()
    {
        InitializeComponent();
    }

    /// <summary>顶部页签切换：0 第三方设备 / 1 电网。</summary>
    private void OnThirdPartyPageTabClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var idx)
            && DataContext is MainViewModel vm)
        {
            vm.ThirdPartyPageTab = idx;
        }
    }
}