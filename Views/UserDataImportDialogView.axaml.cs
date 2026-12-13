// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

public partial class UserDataImportDialogView : UserControl
{
    public UserDataImportDialogView()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 合并写盘后立刻重启：各个 Store 还缓存着旧值，不重启的话下一次保存会把导入结果覆盖回去。
    /// </summary>
    private void OnImport(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (!vm.CommitUserDataImport()) return;
        if (TopLevel.GetTopLevel(this) is MainWindow main)
            App.RestartApplication(main);
    }
}
