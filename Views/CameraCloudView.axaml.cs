// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>云回看内容：左侧云端事件，右侧片段播放。嵌在统一回看窗里。</summary>
public partial class CameraCloudView : UserControl
{
    private bool _seekPointer;

    public CameraCloudView()
    {
        InitializeComponent();
        // 只能回看今天及之前，未来日期在日历里置灰不可点。
        DateCalendar.MaxDate = DateTime.Today;

        SeekHit.AddHandler(PointerPressedEvent, OnSeekPressed, RoutingStrategies.Bubble, handledEventsToo: true);
        SeekHit.AddHandler(PointerMovedEvent, OnSeekMoved, RoutingStrategies.Bubble, handledEventsToo: true);
        SeekHit.AddHandler(PointerReleasedEvent, OnSeekReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        SeekHit.AddHandler(PointerCaptureLostEvent, OnSeekCaptureLost, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private void OnSeekPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not CameraCloudVm vm) return;
        if (!e.GetCurrentPoint(SeekHit).Properties.IsLeftButtonPressed) return;
        _seekPointer = true;
        e.Pointer.Capture(SeekHit);
        vm.BeginSeek();
        PreviewSeek(e.GetPosition(SeekHit).X);
    }

    private void OnSeekMoved(object? sender, PointerEventArgs e)
    {
        if (!_seekPointer) return;
        PreviewSeek(e.GetPosition(SeekHit).X);
    }

    private void OnSeekReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_seekPointer) return;
        _seekPointer = false;
        e.Pointer.Capture(null);
        if (DataContext is CameraCloudVm vm) vm.Seek(FractionFromX(e.GetPosition(SeekHit).X));
    }

    private void OnSeekCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _seekPointer = false;

    private void PreviewSeek(double x)
    {
        if (DataContext is not CameraCloudVm) return;
        SeekBar.Value = FractionFromX(x);
    }

    private double FractionFromX(double x) =>
        SeekHit.Bounds.Width <= 0 ? 0 : Math.Clamp(x / SeekHit.Bounds.Width, 0, 1);

    private void OnCalendarDatePicked(DateTime date)
    {
        DateCalendar.SelectedDate = date;
        if (DataContext is CameraCloudVm vm) vm.SelectedDate = date;
        DateButton.Flyout?.Hide();
    }

    private void OnDateFlyoutOpened(object? sender, EventArgs e)
    {
        // 打开时定位到当前选中日，别停在今天所在的月份。
        DateCalendar.FocusSelection();
    }
}
