// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace MiHomeHub.Controls;

/// <summary>
/// 回看自绘月历：翻月头 + 星期行 + 6×7 圆角日期格。三态：今天（主色字加粗）、
/// 选中（主色实心 + 白字）、范围外置灰；悬停只叠一层淡胶囊底。
/// 颜色全部由 axaml 样式走 DynamicResource，代码只切状态 class，不直接取画刷。
/// </summary>
public partial class ReviewCalendar : UserControl
{
    public static readonly StyledProperty<DateTime?> SelectedDateProperty =
        AvaloniaProperty.Register<ReviewCalendar, DateTime?>(nameof(SelectedDate),
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<DateTime?> MinDateProperty =
        AvaloniaProperty.Register<ReviewCalendar, DateTime?>(nameof(MinDate));

    public static readonly StyledProperty<DateTime?> MaxDateProperty =
        AvaloniaProperty.Register<ReviewCalendar, DateTime?>(nameof(MaxDate));

    /// <summary>
    /// SD 卡里有录像的日期集合。为 null 表示还没读到文件表（不标「无」，免得连不上卡时误判成没录像）；
    /// 非 null 时，范围内的日期不在此集合里就标一枚淡「无」，一眼看出这天不用点进去看。
    /// </summary>
    public static readonly StyledProperty<IReadOnlySet<DateTime>?> RecordedDatesProperty =
        AvaloniaProperty.Register<ReviewCalendar, IReadOnlySet<DateTime>?>(nameof(RecordedDates));

    /// <summary>点中某一天（范围外不触发）。</summary>
    public event Action<DateTime>? DateClicked;

    private const double CellWidth = 34;
    private const double CellHeight = 32;
    private const double CellGap = 2;
    private const int Weeks = 6;

    private readonly List<CalendarCell> _cells = new();
    private DateTime _visible;
    private DateTime? _selected;
    private DateTime? _min;
    private DateTime? _max;
    private DateTime? _hoverDate;
    private DateTime? _pressedDate;
    private IReadOnlySet<DateTime>? _recordedDates;

    static ReviewCalendar()
    {
        SelectedDateProperty.Changed.AddClassHandler<ReviewCalendar>((c, _) => c.SyncSelected());
        MinDateProperty.Changed.AddClassHandler<ReviewCalendar>((c, _) => { c._min = c.MinDate?.Date; c.ApplyAll(); });
        MaxDateProperty.Changed.AddClassHandler<ReviewCalendar>((c, _) => { c._max = c.MaxDate?.Date; c.ApplyAll(); });
        RecordedDatesProperty.Changed.AddClassHandler<ReviewCalendar>((c, _) =>
        {
            c._recordedDates = c.RecordedDates;
            c.ApplyAll();
        });
    }

    public ReviewCalendar()
    {
        InitializeComponent();

        var today = DateTime.Today;
        _visible = new DateTime(today.Year, today.Month, 1);

        PrevBtn.Click += (_, _) => ShiftMonth(-1);
        NextBtn.Click += (_, _) => ShiftMonth(1);

        BuildWeekdays();
        UpdateMonthLabel();
        RebuildCells();
    }

    public DateTime? SelectedDate
    {
        get => GetValue(SelectedDateProperty);
        set => SetValue(SelectedDateProperty, value);
    }

    public DateTime? MinDate
    {
        get => GetValue(MinDateProperty);
        set { SetValue(MinDateProperty, value); _min = value?.Date; }
    }

    public DateTime? MaxDate
    {
        get => GetValue(MaxDateProperty);
        set { SetValue(MaxDateProperty, value); _max = value?.Date; }
    }

    public IReadOnlySet<DateTime>? RecordedDates
    {
        get => GetValue(RecordedDatesProperty);
        set => SetValue(RecordedDatesProperty, value);
    }

    /// <summary>弹层打开时把可见月份定位到当前选中日。</summary>
    public void FocusSelection() => SyncSelected();

    private void SyncSelected()
    {
        _selected = SelectedDate?.Date;
        if (_selected is { } d)
        {
            var month = new DateTime(d.Year, d.Month, 1);
            if (month != _visible)
            {
                _visible = month;
                UpdateMonthLabel();
                RebuildCells();
            }
        }

        ApplyAll();
    }

    private void ShiftMonth(int delta)
    {
        var next = _visible.AddMonths(delta);
        if (_max is { } max && next > new DateTime(max.Year, max.Month, 1)) return;
        if (_min is { } min && next < new DateTime(min.Year, min.Month, 1)) return;

        _visible = next;
        UpdateMonthLabel();
        RebuildCells();
    }

    private void UpdateMonthLabel()
    {
        MonthLabel.Text = $"{_visible.Year} 年 {_visible.Month} 月";

        var minMonth = _min is { } mn ? new DateTime(mn.Year, mn.Month, 1) : DateTime.MinValue;
        var maxMonth = _max is { } mx ? new DateTime(mx.Year, mx.Month, 1) : DateTime.MaxValue;
        PrevBtn.IsEnabled = _visible > minMonth;
        NextBtn.IsEnabled = _visible < maxMonth;
    }

    private void BuildWeekdays()
    {
        foreach (var text in new[] { "一", "二", "三", "四", "五", "六", "日" })
        {
            Weekdays.Children.Add(new TextBlock
            {
                Text = text,
                Width = CellWidth,
                FontSize = 11.5,
                Classes = { "CalWeekHead" },
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 2),
            });
        }
    }

    private void RebuildCells()
    {
        Days.Children.Clear();
        _cells.Clear();
        _hoverDate = null;
        _pressedDate = null;

        // 周一为一周起点：Sunday(0) → 6，Monday(1) → 0
        var offset = ((int)_visible.DayOfWeek + 6) % 7;
        var start = _visible.AddDays(-offset);

        for (var row = 0; row < Weeks; row++)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = CellGap };
            for (var col = 0; col < 7; col++)
            {
                var cell = CreateCell(start.AddDays(row * 7 + col));
                line.Children.Add(cell.Box);
                _cells.Add(cell);
            }

            Days.Children.Add(line);
        }

        ApplyAll();
    }

    private CalendarCell CreateCell(DateTime date)
    {
        var label = new TextBlock
        {
            Text = date.Day.ToString(),
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };

        // 无录像时贴在日期下方的一枚淡「无」；没有读到文件表/有录像时不显示
        var emptyMark = new TextBlock
        {
            Text = "无",
            FontSize = 8,
            Classes = { "CalEmptyMark" },
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            IsVisible = false,
        };

        var content = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        content.Children.Add(label);
        content.Children.Add(emptyMark);

        var box = new Border
        {
            Width = CellWidth,
            Height = CellHeight,
            CornerRadius = new CornerRadius(8),
            Classes = { "CalCell" },
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = content,
            Transitions = new Transitions
            {
                new BrushTransition { Property = BackgroundProperty, Duration = TimeSpan.FromSeconds(0.14) },
            },
        };

        var cell = new CalendarCell(date, box, label, emptyMark);

        box.PointerEntered += (_, _) =>
        {
            _hoverDate = date;
            ApplyCell(cell);
        };
        box.PointerExited += (_, _) =>
        {
            if (_hoverDate == date) _hoverDate = null;
            if (_pressedDate == date) _pressedDate = null;
            ApplyCell(cell);
        };
        box.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(box).Properties.IsLeftButtonPressed) return;
            if (!InRange(date)) return;
            _pressedDate = date;
            ApplyCell(cell);
            e.Handled = true;
        };
        box.PointerReleased += (_, e) =>
        {
            if (_pressedDate != date) return;
            _pressedDate = null;
            ApplyCell(cell);
            if (e.InitialPressMouseButton == MouseButton.Left && InRange(date))
                DateClicked?.Invoke(date);
            e.Handled = true;
        };

        return cell;
    }

    private void ApplyAll()
    {
        foreach (var cell in _cells) ApplyCell(cell);
    }

    private void ApplyCell(CalendarCell cell)
    {
        var date = cell.Date;
        var inMonth = date.Year == _visible.Year && date.Month == _visible.Month;
        var selected = _selected == date.Date;
        var today = date.Date == DateTime.Today;
        var disabled = !InRange(date);

        cell.Box.Cursor = new Cursor(disabled ? StandardCursorType.Arrow : StandardCursorType.Hand);
        cell.Box.Opacity = 1;
        cell.Label.Opacity = inMonth || today || selected ? 1 : 0.62;

        // 只有"读到过文件表 + 在本月 + 在可选范围内 + 集合里没有"才标无；
        // 范围外的格子不标（那些天本来就点不了，标无会误导成"有录像但没录"）。
        var noRecord = _recordedDates is { } recorded && inMonth && !disabled && !recorded.Contains(date.Date);
        cell.EmptyMark.IsVisible = noRecord;

        cell.Box.Classes.Set("is-disabled", disabled);
        cell.Box.Classes.Set("is-selected", selected);
        cell.Box.Classes.Set("is-today", today);
        cell.Box.Classes.Set("is-empty", noRecord);
    }

    private bool InRange(DateTime date)
    {
        if (_min is { } min && date.Date < min.Date) return false;
        if (_max is { } max && date.Date > max.Date) return false;
        return true;
    }

    private sealed record CalendarCell(DateTime Date, Border Box, TextBlock Label, TextBlock EmptyMark);
}
