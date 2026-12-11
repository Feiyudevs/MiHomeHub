// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia.Controls;
using Avalonia.Input;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>
/// 城市选择弹窗（主界面版）：外层只是 DialogPopup 的遮罩 + 卡片，正文与交互在
/// <see cref="WeatherCityPickerView"/>。这里只兜两件事：整窗 Esc 关闭、正文请求关闭时收弹窗。
/// </summary>
public partial class WeatherCityDialogView : UserControl
{
    private MainViewModel? WeatherVm => DataContext as MainViewModel;

    public WeatherCityDialogView()
    {
        InitializeComponent();
        Picker.CloseRequested += OnPickerCloseRequested;
    }

    /// <summary>整窗 Esc：光标不在搜索框里时也能关，且不让 Esc 冒泡去关主窗口。</summary>
    private void OnDialogKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        ClosePicker();
        e.Handled = true;
    }

    private void OnPickerCloseRequested(object? sender, EventArgs e) => ClosePicker();

    private void ClosePicker() => WeatherVm?.CloseWeatherPickerCommand.Execute(null);
}
