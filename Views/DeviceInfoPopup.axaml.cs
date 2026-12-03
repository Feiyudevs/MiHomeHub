// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Input;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>
/// 设备「更改信息」弹窗：设备图标、名称、房间都在这里改，只落本机显示。
/// 抽屉与桌面分区共用，草稿和命令仍挂在 MainViewModel.Drawer 上。
/// </summary>
public partial class DeviceInfoPopup : UserControl
{
    public DeviceInfoPopup()
    {
        InitializeComponent();
    }

    /// <summary>输入框里回车保存、Esc 取消，省得每次都去点按钮。</summary>
    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (e.Key == Key.Enter)
        {
            vm.SaveDrawerNamesCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            vm.CancelDrawerNamesCommand.Execute(null);
            e.Handled = true;
        }
    }
}
