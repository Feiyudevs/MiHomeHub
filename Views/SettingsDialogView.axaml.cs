// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Diagnostics;
using System.IO;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

public partial class SettingsDialogView : UserControl
{
    public SettingsDialogView()
    {
        InitializeComponent();
        // 显示器可能随时插拔：每次打开设置按当下的屏重建「小窗屏幕」候选
        Loaded += (_, _) =>
        {
            if (DataContext is MainViewModel vm && TopLevel.GetTopLevel(this)?.Screens is { } screens)
                vm.ReloadCameraAlertScreens(screens.All);
        };
    }

    /// <summary>顶部 Tab 切换：Tag 即分栏序号，点哪个就切到哪一栏。</summary>
    private void OnTabClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var idx)
            && DataContext is MainViewModel vm)
        {
            if (idx != 6) _versionTapCount = 0;
            vm.SettingsTab = idx;
            // 页签固定在顶部后随时能切：新一页从顶部开始看，不沿用上一页滚到一半的位置
            SettingsPopup.ScrollToTop();
            // 切到 AI 分栏时跟随管家当前在用的服务商与模型
            if (idx == 5) vm.Ai.SyncFromActive();
        }
    }

    /// <summary>已移除设备里点「恢复」：把这台设备放回原来的房间。</summary>
    private void OnRestoreDeletedDevice(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: MijiaDevice device } && DataContext is MainViewModel vm)
            vm.RestoreDeletedDeviceCommand.Execute(device);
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

    // 关于页版本号连点 5 次切换开发模式；两下之间隔太久就重新计数
    private const int VersionTapTarget = 5;
    private const long VersionTapMaxGapMs = 2000;
    private int _versionTapCount;
    private long _lastVersionTapMs;

    private void OnVersionTap(object? sender, RoutedEventArgs e)
    {
        if (!AppSettingsStore.DeveloperModeEntryEnabled) return;
        if (DataContext is not MainViewModel vm) return;
        var now = Environment.TickCount64;
        if (now - _lastVersionTapMs > VersionTapMaxGapMs) _versionTapCount = 0;
        _lastVersionTapMs = now;
        _versionTapCount++;
        if (_versionTapCount < VersionTapTarget) return;
        _versionTapCount = 0;
        vm.DeveloperMode = !vm.DeveloperMode;
    }

    /// <summary>水电燃气内的板块切换：账单总览 / 国家电网 / 南方电网 / 手动记账。</summary>
    private void OnUtilityPanelClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var idx)
            && DataContext is MainViewModel vm)
        {
            vm.SelectUtilityPanel(idx);
        }
    }

    /// <summary>点「查看明细」或平台页户号选择条：切到对应平台页并显示该户号明细。</summary>
    private void OnSelectUtilityAccountClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id } && DataContext is MainViewModel vm)
            vm.SelectUtilityAccount(id);
    }

    /// <summary>账单明细内的板块切换：基本信息 / 逐日用电 / 年度账单。</summary>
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

    /// <summary>水电燃气列表里点「移除」：Tag 是账户 id。</summary>
    private void OnRemoveUtilityAccountClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string accountId } && DataContext is MainViewModel vm)
            vm.RemoveUtilityAccount(accountId);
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

    /// <summary>主窗口外观预设色块：边框色 / 背景色两行共用同一模板；
    /// 第一枚是主题默认色（点了回到跟随主题），其余靠 ForWindowBg 分派到各自命令。</summary>
    private void OnWindowChromeSwatchClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string hex } button || DataContext is not MainViewModel vm) return;
        if (button.DataContext is not ColorSwatch swatch) return;
        if (swatch.ForWindowDefault)
        {
            if (swatch.ForWindowBg) vm.WindowChrome.FollowBgDefaultCommand.Execute(null);
            else vm.WindowChrome.FollowBorderDefaultCommand.Execute(null);
        }
        else if (swatch.ForWindowBg)
        {
            vm.WindowChrome.PickBgColorCommand.Execute(hex);
        }
        else
        {
            vm.WindowChrome.PickBorderColorCommand.Execute(hex);
        }
    }

    /// <summary>主窗口边框色自定义：走主色调同一套调色盘。</summary>
    private async void OnWindowBorderCustomClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null) return;

        var chrome = vm.WindowChrome;
        var initial = string.IsNullOrWhiteSpace(chrome.BorderColorHex)
            ? ThemeStore.DefaultBorderHex
            : chrome.BorderColorHex;
        var picked = await ColorPickerWindow.PickAsync(owner, initial);
        if (!string.IsNullOrWhiteSpace(picked)) chrome.PickBorderColorCommand.Execute(picked);
    }

    /// <summary>毛玻璃背景色自定义：同一个调色盘。</summary>
    private async void OnWindowBgCustomClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null) return;

        var chrome = vm.WindowChrome;
        var initial = string.IsNullOrWhiteSpace(chrome.BgColorHex)
            ? ThemeStore.DefaultGlassBgHex
            : chrome.BgColorHex;
        var picked = await ColorPickerWindow.PickAsync(owner, initial);
        if (!string.IsNullOrWhiteSpace(picked)) chrome.PickBgColorCommand.Execute(picked);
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

    /// <summary>试听告警提示音：不受开关影响，点了就播一声。</summary>
    private void OnPreviewCameraAlertSound(object? sender, RoutedEventArgs e) => AlertSound.Play();

    private void OnTestSensorAlert(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.ShowDemoSensorAlert();
    }

    // ===== 隐私锁定 =====

    /// <summary>第一次设置密码：成功即开启隐私锁定。</summary>
    private async void OnSetPrivacyPassword(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        if (!await PrivacyPasswordWindow.ShowAsync(owner, PrivacyPasswordMode.Create)) return;
        FinishPrivacyChange("隐私锁定已开启");
    }

    /// <summary>改密码：先验当前密码，再收新密码。</summary>
    private async void OnChangePrivacyPassword(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        if (!await PrivacyPasswordWindow.ShowAsync(owner, PrivacyPasswordMode.Change)) return;
        FinishPrivacyChange("隐私锁定密码已更新");
    }

    /// <summary>关闭隐私锁定：验过当前密码就删掉记录，之后不再锁定。</summary>
    private async void OnDisablePrivacyLock(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        if (!await PrivacyPasswordWindow.ShowAsync(owner, PrivacyPasswordMode.Disable)) return;
        FinishPrivacyChange("隐私锁定已关闭");
    }

    /// <summary>立即锁定：设置页本身也会跟着主窗一起藏起来，解锁后回到这里。</summary>
    private void OnLockNowClick(object? sender, RoutedEventArgs e) => PrivacyLock.Lock();

    private void FinishPrivacyChange(string message)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.RefreshPrivacyLock();
            vm.Log(message);
        }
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

    /// <summary>快捷目录的 Tag 对应的实际路径。</summary>
    private static string ResolveAppDir(string key) => key switch
    {
        "data" => AppPaths.DataDir,
        "config" => AppPaths.ConfigDir,
        "logs" => AppPaths.LogsDir,
        "diagnostics" => AppPaths.DiagnosticsDir,
        _ => AppPaths.Dir,
    };

    /// <summary>关于页快捷目录：按 Tag 打开对应的应用目录，还没生成过的先建出来再打开。</summary>
    private void OnOpenAppDir(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key }) return;
        var dir = ResolveAppDir(key);

        try
        {
            Directory.CreateDirectory(dir);
            if (PlatformInfo.IsWindows)
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
            }
            else if (PlatformInfo.IsMacOS)
            {
                var start = new ProcessStartInfo("open") { UseShellExecute = false };
                start.ArgumentList.Add(dir);
                Process.Start(start);
            }
        }
        catch (Exception ex)
        {
            if (DataContext is MainViewModel vm) vm.Log($"打开目录失败：{ex.Message}");
        }
    }

    /// <summary>关于页快捷目录：一键复制完整路径，按钮短闪一下「已复制」。</summary>
    private async void OnCopyAppDir(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key } button) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;

        try
        {
            await clipboard.SetTextAsync(ResolveAppDir(key));
            button.Content = "已复制";
            DispatcherTimer.RunOnce(() => button.Content = "复制", TimeSpan.FromSeconds(1.4));
        }
        catch (Exception ex)
        {
            if (DataContext is MainViewModel vm) vm.Log($"复制路径失败：{ex.Message}");
        }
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
