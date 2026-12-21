// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>主页「第三方 · 接入设置」弹窗：顶部按品牌 / 水电燃气切换，内容由主页统一维护。</summary>
public partial class ThirdPartySetupDialogView : UserControl
{
    public ThirdPartySetupDialogView()
    {
        InitializeComponent();
    }

    /// <summary>顶部页签切换：0 格力 / 1 美的 / 2 石头 / 3 涂鸦 / 4 水电燃气。</summary>
    private void OnTabClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var idx)
            && DataContext is MainViewModel vm)
        {
            vm.ThirdPartySetupTab = idx;
        }
    }
}