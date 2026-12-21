// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

public partial class HomeView : UserControl
{
    public HomeView()
    {
        InitializeComponent();
    }

    private void OnGotoScenes(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.SelectedNavIndex = 2;
    }

    
    private void OnGotoRooms(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.ShowAllDevices();
    }

    /// <summary>「数据看板」标题行双击：真实数据 ⇄ 演示数据。</summary>
    private void OnTrendHeaderPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount >= 2 && DataContext is MainViewModel vm)
        {
            // 标题旁的「编辑」按钮不算标题：连着点两下按钮不该顺手把首页切成演示数据
            if (e.Source is Visual source &&
                (source is Button || source.FindAncestorOfType<Button>() is not null)) return;
            vm.ToggleTrendPreview();
        }
    }

    // ───────────────────────── 天气胶囊：点击弹出城市选择弹窗 ─────────────────────────
    // 弹窗正文、搜索防抖、Esc / 点选城市都搬到了 WeatherCityDialogView；
    // 胶囊这里只负责把弹窗打开，避免再出现「鼠标移过去自动弹浮层、往下列表挪就被收掉」的问题。

    private void OnWeatherChipPressed(object? sender, PointerPressedEventArgs e)
        => (DataContext as MainViewModel)?.OpenWeatherPickerCommand.Execute(null);

    /// <summary>天气卡右上角的设置（齿轮）：和天气胶囊走同一条入口，开主界面里的城市弹窗。</summary>
    private void OnWeatherCardChangeCity(object? sender, EventArgs e)
        => (DataContext as MainViewModel)?.OpenWeatherPickerCommand.Execute(null);
}
