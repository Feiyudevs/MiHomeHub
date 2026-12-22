// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;
using MiHomeHub.Services.WebDav;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

public partial class WebDavBackupDialogView : UserControl
{
    public WebDavBackupDialogView()
    {
        InitializeComponent();
    }

    /// <summary>删除远端备份前走统一强确认弹窗。</summary>
    private async void OnDeleteWebDavBackupClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (sender is not Button { DataContext: WebDavRemoteBackup backup }) return;
        if (TopLevel.GetTopLevel(this) is not Window owner) return;

        var confirm = new ConfirmDeleteVm(
            "删除云端备份",
            backup.Name,
            $"设备：{backup.DisplayDevice} · {backup.DisplayTime}",
            new[]
            {
                "删除后无法恢复。",
                "只删除远端这一份备份，本机数据不受影响。",
            });
        if (!await ConfirmDeleteWindow.AskAsync(owner, confirm)) return;
        await vm.DeleteWebDavBackupAsync(backup);
    }

    /// <summary>还原写盘后和本机导入一样立刻重启，各个 Store 才会读到新值。</summary>
    private async void OnConfirmWebDavRestoreClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (!await vm.CommitWebDavRestoreAsync()) return;
        if (TopLevel.GetTopLevel(this) is MainWindow main)
            App.RestartApplication(main);
    }
}
