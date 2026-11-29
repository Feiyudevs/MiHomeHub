// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using MiHomeHub.Services;
using MiHomeHub.Services.MacOS;

namespace MiHomeHub.Views;

/// <summary>桌面监控卡放大后的独立窗：帧与解码都还在 DesktopCameraVm 里，本窗只负责摆放。</summary>
public partial class DesktopCameraPlayerWindow : Window
{
    private const string MaxData = "M0,0 L10,0 L10,10 L0,10 Z";
    private const string RestoreData = "M0,3 L7,3 L7,10 L0,10 Z M3,3 L3,0 L10,0 L10,7 L7,7";

    public DesktopCameraPlayerWindow()
    {
        InitializeComponent();
        // 和详情页放大窗同一套：mac 上系统红绿灯被 NoChrome 一起藏了，这里亮出自绘那一组，
        // 右上角自绘三键藏掉；Windows 保持原排布。
        MacWindowCaption.Apply(MacLights, WinCaptionGroup, null);
        PropertyChanged += (_, e) =>
        {
            if (e.Property != WindowStateProperty) return;
            UpdateMaxGlyph();
        };
    }

    public void ShowCentered()
    {
        if (!IsVisible)
        {
            PopupPlacement.CenterOnScreen(this, Width, Height);
            Show();
        }
        else
        {
            Activate();
        }
    }

    private void UpdateMaxGlyph()
    {
        var maximized = WindowState == WindowState.Maximized;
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

    // ---------- macOS 红绿灯（自绘，和主窗同一套 MacLight 样式） ----------
    // 红点关掉这一扇窗：宿主在 Closed 里停流，卡片的画面不受影响。
    private void OnMacCloseClick(object? sender, RoutedEventArgs e) => Close();

    private void OnMacMinClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMacZoomClick(object? sender, RoutedEventArgs e) => ToggleMaximize();
    // ===== 云台方向键：和详情抽屉同一份 CameraPtzPad =====

    private void OnStagePointerEntered(object? sender, PointerEventArgs e)
    {
        if (DataContext is ViewModels.DesktopCameraVm vm) vm.Ptz.Hover = true;
    }

    private void OnStagePointerExited(object? sender, PointerEventArgs e)
        => CameraPtzInput.Leave(GetPtz());

    private void OnPtzPressed(object? sender, PointerPressedEventArgs e)
        => CameraPtzInput.Press(GetPtz(), sender as Border, e);

    private void OnPtzReleased(object? sender, PointerReleasedEventArgs e)
        => CameraPtzInput.Release(GetPtz(), sender as Border, e);

    private void OnPtzCaptureLost(object? sender, RoutedEventArgs e)
        => CameraPtzInput.CaptureLost(GetPtz(), sender as Border, e);

    private ViewModels.CameraPtzPad? GetPtz()
        => (DataContext as ViewModels.DesktopCameraVm)?.Ptz;
}
