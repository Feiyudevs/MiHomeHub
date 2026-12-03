// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

public partial class SettingsDialogView : UserControl
{
    public SettingsDialogView()
    {
        InitializeComponent();
    }

    /// <summary>顶部 Tab 切换：Tag 即分栏序号，点哪个就切到哪一栏。</summary>
    private void OnTabClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var idx)
            && DataContext is MainViewModel vm)
        {
            vm.SettingsTab = idx;
        }
    }

    /// <summary>预设色块：色块在 ItemsControl 的 DataTemplate 里，DataContext 已是 ColorSwatch，
    /// 用 Tag 带出 hex 直接调分区外观 VM 选色（避开编译绑定拿不到父级命令的问题）。</summary>
    private void OnSwatchClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string hex } && DataContext is MainViewModel vm)
        {
            vm.DesktopAppearance.PickColorCommand.Execute(hex);
        }
    }

    /// <summary>设置页内联的分区外观也能打开同一套 HSV 调色盘。</summary>
    private async void OnCustomColorClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null) return;

        var appearance = vm.DesktopAppearance;
        var initial = string.IsNullOrWhiteSpace(appearance.ColorHex)
            ? DesktopAppearanceVm.PresetHexes[0]
            : appearance.ColorHex;
        var picked = await ColorPickerWindow.PickAsync(owner, initial);
        if (!string.IsNullOrWhiteSpace(picked)) appearance.PickColorCommand.Execute(picked);
    }

    /// <summary>摄像头截图 / 录像的自定义保存目录：选中后立即生效，不用重启。</summary>
    private async void OnPickCameraCaptureDir(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider is null) return;

        var folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择摄像头截图与录像的保存位置",
            AllowMultiple = false,
        });
        if (folders.Count == 0) return;

        var path = folders[0].TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path))
        {
            vm.Log("摄像头保存位置只支持本机文件夹");
            return;
        }
        vm.SetCameraCaptureDir(path);
    }

    private void OnResetCameraCaptureDir(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.ResetCameraCaptureDir();
    }

    /// <summary>试验入口：打开 2.5D 一居室全屋样张。</summary>
    private void OnOpenFloorPlanDemo(object? sender, RoutedEventArgs e)
    {
        // 先关掉设置面板，再让主界面把户型工作区切上来（不再另开一扇窗）
        var main = TopLevel.GetTopLevel(this) as MainWindow;
        if (DataContext is MainViewModel vm) vm.CloseOverlaysCommand.Execute(null);
        main?.OpenFloorPlan(FloorPlanPage.Overview);
    }
}
