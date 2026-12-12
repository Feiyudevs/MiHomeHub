// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>SD 卡回看内容：左侧事件，右侧时间轴和画面。嵌在统一回看窗里。</summary>
public partial class CameraSdView : UserControl
{
    private CameraSdVm? _vm;

    public CameraSdView()
    {
        InitializeComponent();
        // 只能回看今天及之前，未来日期在日历里置灰不可点。
        DateCalendar.MaxDate = DateTime.Today;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm != null)
        {
            _vm.DayChips.CollectionChanged -= OnDayChipsChanged;
            _vm.PropertyChanged -= OnVmPropertyChanged;
        }
        _vm = DataContext as CameraSdVm;
        if (_vm != null)
        {
            _vm.DayChips.CollectionChanged += OnDayChipsChanged;
            _vm.PropertyChanged += OnVmPropertyChanged;
        }
        QueueScrollToSelectedDay();
    }

    private void OnDayChipsChanged(object? sender, NotifyCollectionChangedEventArgs e) => QueueScrollToSelectedDay();

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CameraSdVm.SelectedDate)) QueueScrollToSelectedDay();
    }

    private void OnSeekRequested(object? sender, DateTime value)
    {
        if (DataContext is CameraSdVm vm) _ = vm.SeekAsync(value);
    }

    private void OnScrubStarted(object? sender, EventArgs e)
    {
        if (DataContext is CameraSdVm vm) _ = vm.PauseForScrubAsync();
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

    private void OnDayStripOlder(object? sender, RoutedEventArgs e) => ScrollDayStrip(-1);

    private void OnDayStripNewer(object? sender, RoutedEventArgs e) => ScrollDayStrip(1);

    private void ScrollDayStrip(int direction)
    {
        var scroll = DayStripScroll;
        if (scroll == null) return;
        var max = Math.Max(0, scroll.Extent.Width - scroll.Viewport.Width);
        var step = Math.Max(120, scroll.Viewport.Width * 0.8);
        scroll.Offset = new Vector(
            direction > 0 ? Math.Min(max, scroll.Offset.X + step) : Math.Max(0, scroll.Offset.X - step), 0);
    }

    /// <summary>等布局完再滚：刚重建的日期还没生成按钮，先滚会把位置算歪。</summary>
    private void QueueScrollToSelectedDay() =>
        Dispatcher.UIThread.Post(ScrollSelectedDayIntoView, DispatcherPriority.Loaded);

    private void ScrollSelectedDayIntoView()
    {
        if (_vm == null || DayStripScroll == null) return;
        var selected = _vm.DayChips.FirstOrDefault(c => c.IsSelected);
        if (selected == null) return;

        var chip = DayStrip.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => ReferenceEquals(b.DataContext, selected));
        if (chip != null)
        {
            chip.BringIntoView();
            return;
        }

        // 按钮还没生成：先按一格的宽度估个大致位置，下一次布局后会再对一次
        var index = _vm.DayChips.IndexOf(selected);
        DayStripScroll.Offset = new Vector(Math.Max(0, index * 54 - DayStripScroll.Viewport.Width / 2.0), 0);
    }
}
