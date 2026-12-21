// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>
/// 水电燃气面板：南网 / 国网账号登录、户号切换与账单明细。
/// 设置页「第三方 · 水电燃气」与主页「第三方 · 电网」共用这一份，不两处各写一套。
/// </summary>
public partial class UtilitiesPanelView : UserControl
{
    public UtilitiesPanelView()
    {
        InitializeComponent();
    }

    /// <summary>水电燃气内的平台切换：0 南方电网 / 1 国家电网。</summary>
    private void OnUtilityPanelClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var idx)
            && DataContext is MainViewModel vm)
        {
            vm.SelectUtilityPanel(idx);
        }
    }

    /// <summary>账单明细内的板块切换：基本信息 / 逐日用电 / 月度账单 / 缴费记录。</summary>
    private void OnUtilityDetailClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var idx)
            && DataContext is MainViewModel vm)
        {
            vm.UtilityDetailTab = idx;
        }
    }

    /// <summary>逐日用电月历翻月：Tag 是 +1 / -1。</summary>
    private void OnUtilityCalendarMonthClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var delta)
            && DataContext is MainViewModel vm)
            vm.ShiftUtilityCalendarMonth(delta);
    }
}