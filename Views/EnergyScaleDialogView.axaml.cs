// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using MiHomeHub.Models;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

public partial class EnergyScaleDialogView : UserControl
{
    public EnergyScaleDialogView()
    {
        InitializeComponent();
    }

    /// <summary>点四类读数的页签：换页后由 ViewModel 重建设备行。</summary>
    private void OnScaleTabClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var index)
            && DataContext is MainViewModel vm)
        {
            vm.ScaleCenterTab = index;
        }
    }

    /// <summary>失焦即提交：半截数字或空框退回上一档有效倍率，不在框里留一个读不懂的值。</summary>
    private void OnScaleBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: EnergyScaleItem item }) item.CommitText();
    }

    /// <summary>回车提交后接着改；Esc 放弃这次输入，回到原来的倍率。</summary>
    private void OnScaleBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: EnergyScaleItem item } box) return;

        switch (e.Key)
        {
            case Key.Enter:
                item.CommitText();
                box.SelectAll();
                e.Handled = true;
                break;
            case Key.Escape:
                item.CommitText();
                e.Handled = true;
                break;
        }
    }
}
