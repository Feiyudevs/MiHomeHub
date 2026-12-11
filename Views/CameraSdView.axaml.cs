// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia.Controls;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>SD 卡回看内容：左侧事件，右侧时间轴和画面。嵌在统一回看窗里。</summary>
public partial class CameraSdView : UserControl
{
    public CameraSdView()
    {
        InitializeComponent();
        // 只能回看今天及之前，未来日期在日历里置灰不可点。
        DateCalendar.MaxDate = DateTime.Today;
    }

    private void OnSeekRequested(object? sender, DateTime value)
    {
        if (DataContext is CameraSdVm vm) _ = vm.SeekAsync(value);
    }

    private void OnCalendarDatePicked(DateTime date)
    {
        DateCalendar.SelectedDate = date;
        if (DataContext is CameraSdVm vm) vm.SelectedDate = date;
        DateButton.Flyout?.Hide();
    }

    private void OnDateFlyoutOpened(object? sender, EventArgs e)
    {
        // 打开时定位到当前选中日，别停在今天所在的月份。
        DateCalendar.FocusSelection();
    }
}
