// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>桌面分区外观弹窗：背景色 / 背景透明度 / 毛玻璃，改动即时生效。</summary>
public partial class DesktopAppearanceWindow : Window
{
    private readonly DesktopAppearanceVm _vm = new();

    public DesktopAppearanceWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        _vm.CloseRequested = Close;
    }

    /// <summary>每次打开都按当前设置回填，避免显示上次的旧值。</summary>
    public void Reload() => _vm.Reload();

    /// <summary>
    /// 预设色块：走代码而不是 XAML 里的 Command 绑定。
    /// 色块在 ItemsControl 的 DataTemplate 里，DataContext 已经被换成了 ColorSwatch，
    /// 命令要靠 $parent[Window] 绕出去，编译绑定在这条路径上拿不到命令（点了没反应）。
    /// 用 Tag 带出 hex、在窗口里直接调 VM，最稳；背景 / 前景两行共用同一份模板，靠 ForText 分派。
    /// </summary>
    private void OnSwatchClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string hex } button) return;
        if (button.DataContext is ColorSwatch { ForText: true }) _vm.PickTextColorCommand.Execute(hex);
        else _vm.PickColorCommand.Execute(hex);
    }

    /// <summary>预设色不够用时，打开 HSV 调色盘取任意颜色；确认后照旧即时生效。</summary>
    private async void OnCustomColorClick(object? sender, RoutedEventArgs e)
    {
        var initial = string.IsNullOrWhiteSpace(_vm.ColorHex)
            ? DesktopAppearanceVm.PresetHexes[0]
            : _vm.ColorHex;
        var picked = await ColorPickerWindow.PickAsync(this, initial);
        if (!string.IsNullOrWhiteSpace(picked)) _vm.PickColorCommand.Execute(picked);
    }

    /// <summary>前景色的自定义取色：同一个调色盘，取完即时刷到所有桌面组件。</summary>
    private async void OnCustomTextColorClick(object? sender, RoutedEventArgs e)
    {
        var initial = string.IsNullOrWhiteSpace(_vm.TextColorHex)
            ? DesktopAppearanceVm.TextPresetHexes[0]
            : _vm.TextColorHex;
        var picked = await ColorPickerWindow.PickAsync(this, initial);
        if (!string.IsNullOrWhiteSpace(picked)) _vm.PickTextColorCommand.Execute(picked);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape) Close();
    }
}
