// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

public partial class DataCardView : UserControl
{
    public DataCardView()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 右上角「⋯」：和右键打开同一份 <see cref="CardMenuWindow"/>，
    /// 锚点取按钮本身，菜单贴着按钮下沿、右缘对齐。
    /// </summary>
    private void OnMoreClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not DataCardVm vm || sender is not Control anchor) return;
        DesktopHost.OpenCardMenu(vm, ScreenRect(anchor));
        e.Handled = true;
    }

    /// <summary>
    /// 天气卡右上角的设置（齿轮）：以这张卡为锚点弹独立的城市窗，不叫起主界面。
    /// 和右键菜单里的「更换城市」走同一个入口。
    /// </summary>
    private void OnWeatherCardChangeCity(object? sender, EventArgs e)
    {
        if (sender is Control card) DesktopHost.OpenWeatherCity(ScreenRect(card));
    }

    private static PixelRect ScreenRect(Control c)
    {
        var topLeft = c.PointToScreen(new Point(0, 0));
        var bottomRight = c.PointToScreen(new Point(c.Bounds.Width, c.Bounds.Height));
        return new PixelRect(
            topLeft.X,
            topLeft.Y,
            Math.Max(1, bottomRight.X - topLeft.X),
            Math.Max(1, bottomRight.Y - topLeft.Y));
    }
}
