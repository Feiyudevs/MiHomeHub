// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia.Controls;
using Avalonia.Input;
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
            // 切到 AI 分栏时跟随管家当前在用的服务商与模型
            if (idx == 4) vm.Ai.SyncFromActive();
        }
    }

    /// <summary>AI 分栏里的二级切换：Tag 即二级页序号（0 对话 / 1 绘画 / 2 语音），切进去先重读对应配置。</summary>
    private void OnAiSubTabClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var idx)
            && DataContext is MainViewModel vm)
        {
            vm.AiSettingsSection = idx;
            if (idx == 1) vm.AiChat.Draw.ReloadConfig();
            if (idx == 2) vm.Speech.Reload();
        }
    }

    /// <summary>预设色块：色块在 ItemsControl 的 DataTemplate 里，DataContext 已是 ColorSwatch，
    /// 用 Tag 带出 hex 直接调分区外观 VM 选色（避开编译绑定拿不到父级命令的问题）；
    /// 背景 / 前景两行共用同一个模板，靠 ForText 分派到各自命令。</summary>
    private void OnSwatchClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string hex } button || DataContext is not MainViewModel vm) return;
        if (button.DataContext is ColorSwatch { ForText: true })
            vm.DesktopAppearance.PickTextColorCommand.Execute(hex);
        else
            vm.DesktopAppearance.PickColorCommand.Execute(hex);
    }

    /// <summary>主色调预设色块：点一下整套强调色跟着换。</summary>
    private void OnAccentSwatchClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string hex } && DataContext is MainViewModel vm)
            vm.Accent.PickCommand.Execute(hex);
    }

    /// <summary>主色调自定义：调色盘挑完即时生效。</summary>
    private async void OnAccentCustomClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null) return;

        var picked = await ColorPickerWindow.PickAsync(owner, vm.Accent.Hex);
        if (!string.IsNullOrWhiteSpace(picked)) vm.Accent.PickCommand.Execute(picked);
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

    /// <summary>设置页里的前景色自定义取色：同一个调色盘。</summary>
    private async void OnCustomTextColorClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null) return;

        var appearance = vm.DesktopAppearance;
        var initial = string.IsNullOrWhiteSpace(appearance.TextColorHex)
            ? DesktopAppearanceVm.TextPresetHexes[0]
            : appearance.TextColorHex;
        var picked = await ColorPickerWindow.PickAsync(owner, initial);
        if (!string.IsNullOrWhiteSpace(picked)) appearance.PickTextColorCommand.Execute(picked);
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

    private void OnTestCameraAlert(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.ShowDemoCameraAlert();
    }

    /// <summary>模型标签：点一下切到这个模型，已保存的服务商即时生效。</summary>
    private void OnModelTagPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (DataContext is MainViewModel vm && sender is Control { DataContext: AiModelTag tag })
            vm.Ai.SelectModel(tag);
    }

    /// <summary>右上角圆形关闭：点一下直接移除。</summary>
    private void OnModelRemovePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        // 别让点击继续冒泡到标签本体，否则会顺手切模型
        e.Handled = true;
        if (DataContext is MainViewModel vm && sender is Control { DataContext: AiModelTag tag })
            vm.Ai.RemoveModel(tag);
    }

    /// <summary>模型输入框回车直接添加。</summary>
    private void OnModelInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not MainViewModel vm) return;
        vm.Ai.AddModelCommand.Execute(null);
        e.Handled = true;
    }

    /// <summary>导出用户数据：挑好保存位置后交给 VM 打包，导出完在资源管理器里选中文件。</summary>
    private async void OnExportUserData(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider is null) return;

        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出用户数据",
            SuggestedFileName = $"MiHomeHub-userdata-{DateTime.Now:yyyyMMdd-HHmm}.zip",
            DefaultExtension = "zip",
            ShowOverwritePrompt = true,
            FileTypeChoices = new[]
            {
                new FilePickerFileType("MiHomeHub 备份") { Patterns = new[] { "*.zip" } },
            },
        });
        if (file is null) return;

        var path = file.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path))
        {
            vm.Log("导出位置只支持本机文件夹");
            return;
        }
        vm.ExportUserData(path);
    }

    /// <summary>导入用户数据：选好备份文件后先列出类别让用户确认，确认页再真正写盘。</summary>
    private async void OnPickUserDataImport(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider is null) return;

        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择用户数据备份",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("MiHomeHub 备份") { Patterns = new[] { "*.zip" } },
            },
        });
        if (files.Count == 0) return;

        var path = files[0].TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path))
        {
            vm.Log("备份文件只支持本机路径");
            return;
        }
        vm.PrepareUserDataImport(path);
    }
}
