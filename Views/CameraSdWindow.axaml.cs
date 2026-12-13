// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using MiHomeHub.Services;
using MiHomeHub.Services.MacOS;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>SD 卡回看的独立窗：左边事件，右边时间轴和画面。</summary>
public partial class CameraSdWindow : Window
{
    private const string MaxData = "M0,0 L10,0 L10,10 L0,10 Z";
    private const string RestoreData = "M0,3 L7,3 L7,10 L0,10 Z M3,3 L3,0 L10,0 L10,7 L7,7";

    public CameraSdWindow()
    {
        InitializeComponent();
        MacWindowCaption.Apply(MacLights, WinCaptionGroup, WinCaptionDivider);
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty) UpdateMaxGlyph();
        };
    }

    public void ShowCentered(double cascadeDip = 0)
    {
        if (!IsVisible)
        {
            PopupPlacement.CenterOnScreen(this, Width, Height);
            if (cascadeDip > 0)
            {
                var scale = RenderScaling > 0 ? RenderScaling : 1;
                var shift = (int)Math.Round(cascadeDip * scale);
                Position = new PixelPoint(Position.X + shift, Position.Y + shift);
            }
            Show();
            return;
        }

        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void OnSeekRequested(object? sender, DateTime value)
    {
        if (DataContext is CameraSdVm vm) _ = vm.SeekAsync(value);
    }

    private void OnScrubStarted(object? sender, EventArgs e)
    {
        if (DataContext is CameraSdVm vm) _ = vm.PauseForScrubAsync();
    }

    private void UpdateMaxGlyph()
    {
        var maximized = WindowState == WindowState.Maximized;
        // 最大化铺满工作区时最外圈那 1px 自绘描边要收掉，否则屏幕边上会多一条线
        if (WinFrame is not null) WinFrame.IsVisible = !maximized;
        if (MaxGlyph is not null)
            MaxGlyph.Data = Avalonia.Media.Geometry.Parse(maximized ? RestoreData : MaxData);
    }

    private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        BeginMoveDrag(e);
    }

    private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        UpdateMaxGlyph();
    }

    private void OnMinimize(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnToggleMaximize(object? sender, RoutedEventArgs e) => ToggleMaximize();

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    private void OnMacCloseClick(object? sender, RoutedEventArgs e) => Close();

    private void OnMacMinClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMacZoomClick(object? sender, RoutedEventArgs e) => ToggleMaximize();
}
