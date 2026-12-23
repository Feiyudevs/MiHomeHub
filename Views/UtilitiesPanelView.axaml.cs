// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>
/// 水电燃气面板：南网 / 国网账号登录、户号切换与账单明细。
/// 设置页「第三方 · 水电燃气」与主页「第三方 · 电网」共用这一份，不两处各写一套。
/// </summary>
public partial class UtilitiesPanelView : UserControl
{
    /// <summary>
    /// 是否展示户号切换与账单明细：接入设置弹窗里只保留登录相关信息，传 false；
    /// 主页「电网」页保持默认 true，照常看账单。
    /// </summary>
    public static readonly StyledProperty<bool> ShowDetailsProperty =
        AvaloniaProperty.Register<UtilitiesPanelView, bool>(nameof(ShowDetails), true);

    public bool ShowDetails
    {
        get => GetValue(ShowDetailsProperty);
        set => SetValue(ShowDetailsProperty, value);
    }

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

    /// <summary>账单明细内的板块切换：逐日用电 / 年度账单。</summary>
    private void OnUtilityDetailClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var idx)
            && DataContext is MainViewModel vm)
        {
            vm.UtilityDetailTab = idx;
        }
    }

    /// <summary>点铅笔记号：打开别名输入框，并把焦点放到输入框里全选，直接打字就能覆盖。</summary>
    private void OnBeginEditUtilityAliasClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        vm.BeginEditUtilityAliasCommand.Execute(null);
        Dispatcher.UIThread.Post(() =>
        {
            var box = this.GetVisualDescendants().OfType<TextBox>()
                .FirstOrDefault(t => Equals(t.Tag, "UtilityAliasBox") && t.IsEffectivelyVisible);
            if (box is null) return;
            box.Focus();
            box.SelectAll();
        }, DispatcherPriority.Input);
    }

    /// <summary>别名输入框：回车保存、Esc 取消。</summary>
    private void OnUtilityAliasKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (e.Key == Key.Enter)
        {
            vm.SaveUtilityAliasCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            vm.CancelEditUtilityAliasCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>账单卡片上点「标为已缴费 / 取消标记」：DataContext 是对应的账单行。</summary>
    private async void OnUtilityBillPaidClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: UtilityDetailBillVm bill } && DataContext is MainViewModel vm)
            await vm.ToggleUtilityBillPaidAsync(bill);
    }

    /// <summary>逐日用电月历翻月：Tag 是 +1 / -1。</summary>
    private void OnUtilityCalendarMonthClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var delta)
            && DataContext is MainViewModel vm)
            vm.ShiftUtilityCalendarMonth(delta);
    }

    /// <summary>贵州燃气授权链接复制到剪贴板，按钮短闪「已复制」。</summary>
    private async void OnCopyGuizhouGasLinkClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || sender is not Button button) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        try
        {
            await clipboard.SetTextAsync(vm.GuizhouGasAuthorizeUrl);
            button.Content = "已复制";
            DispatcherTimer.RunOnce(() => button.Content = "复制链接", TimeSpan.FromSeconds(1.4));
            vm.NotifyGuizhouGasLinkCopied();
        }
        catch (Exception ex)
        {
            vm.Log($"复制授权链接失败：{ex.Message}");
        }
    }

    /// <summary>月度账单翻年：Tag 是 +1 / -1（下一年 / 上一年）。</summary>
    private void OnUtilityBillYearClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var delta)
            && DataContext is MainViewModel vm)
            vm.ShiftUtilityBillYear(delta);
    }
}