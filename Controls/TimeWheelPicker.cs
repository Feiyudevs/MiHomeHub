// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace MiHomeHub.Controls;

/// <summary>
/// 时分选择：32 高触发器 + 浮层「时 / 分」双列滚轮，交互取自 FeiyuUI 的 FyTimePicker。
/// 点选 / 滚轮 / 拖动松手都会把选中项吸到列中间；浮层里改的是临时值，点「确定」才写回
/// <see cref="SelectedTime"/>，点外部关闭等同取消。为了两个仓库各自独立构建，这里不引用
/// Feiyu.UI 工程或包，只把控件的行为与结构搬过来、皮肤换成本工程的令牌。
/// </summary>
public partial class TimeWheelPicker : UserControl
{
    public static readonly StyledProperty<TimeSpan?> SelectedTimeProperty =
        AvaloniaProperty.Register<TimeWheelPicker, TimeSpan?>(nameof(SelectedTime),
            defaultBindingMode: BindingMode.TwoWay);

    /// <summary>分钟列步长（1 / 5 / 15），默认 1。</summary>
    public static readonly StyledProperty<int> MinuteStepProperty =
        AvaloniaProperty.Register<TimeWheelPicker, int>(nameof(MinuteStep), 1);

    private const double ItemWidth = 54;
    private const double ItemHeight = 30;
    private const double ItemStep = 32;          // 30 高 + 2 间距
    private const int Rows = 5;                  // 视口 5 整行
    private const int ScrollAnimMs = 180;

    private readonly List<TimeCell> _hours = new();
    private readonly List<TimeCell> _minutes = new();
    private static readonly Dictionary<ScrollViewer, DispatcherTimer> ScrollTimers = new();

    /// <summary>浮层里的临时值：确定前不碰绑定源。</summary>
    private TimeSpan _draft;
    private bool _syncing;

    public TimeWheelPicker()
    {
        InitializeComponent();

        PickerPopup.PlacementTarget = Trigger;
        PickerPopup.PlacementConstraintAdjustment = PopupPositionerConstraintAdjustment.SlideX
            | PopupPositionerConstraintAdjustment.SlideY
            | PopupPositionerConstraintAdjustment.FlipY;
        PickerPopup.Opened += (_, _) =>
        {
            ScrollToSelection();
            SetChevron(true);
        };
        PickerPopup.Closed += (_, _) => SetChevron(false);
        Trigger.Click += (_, _) => TogglePopup();

        BuildColumns();
        HookWheel(HourScroll, true);
        HookWheel(MinuteScroll, false);
        _draft = SelectedTime ?? SnapNow();
        ApplySelection();
        UpdateDisplay();
    }

    static TimeWheelPicker()
    {
        SelectedTimeProperty.Changed.AddClassHandler<TimeWheelPicker>((p, _) => p.OnSelectedTimeChanged());
        MinuteStepProperty.Changed.AddClassHandler<TimeWheelPicker>((p, _) => p.RebuildMinuteColumn());
    }

    public TimeSpan? SelectedTime
    {
        get => GetValue(SelectedTimeProperty);
        set => SetValue(SelectedTimeProperty, value);
    }

    public int MinuteStep
    {
        get => GetValue(MinuteStepProperty);
        set => SetValue(MinuteStepProperty, value);
    }

    private void OnSelectedTimeChanged()
    {
        if (_syncing) return;
        _draft = SelectedTime ?? SnapNow();
        ApplySelection();
        UpdateDisplay();
    }

    private void TogglePopup()
    {
        if (PickerPopup.IsOpen)
        {
            PickerPopup.IsOpen = false;
            return;
        }

        _draft = SelectedTime ?? SnapNow();
        ApplySelection();
        UpdateDisplay();
        PickerPopup.IsOpen = true;
    }

    private void SetChevron(bool open)
    {
        if (Chevron.RenderTransform is RotateTransform rotate) rotate.Angle = open ? 180 : 0;
    }

    // ===== 双列构建 =====

    private void BuildColumns()
    {
        HourList.Children.Clear();
        _hours.Clear();
        for (var value = 0; value < 24; value++) AddCell(HourList, _hours, value, true);
        RebuildMinuteColumn();
    }

    private void RebuildMinuteColumn()
    {
        if (MinuteList == null) return;   // MininiteStep 在 InitializeComponent 前被赋值时跳过

        MinuteList.Children.Clear();
        _minutes.Clear();
        var step = Math.Max(1, MinuteStep);
        for (var value = 0; value < 60; value += step) AddCell(MinuteList, _minutes, value, false);
        ApplySelection();
    }

    private void AddCell(StackPanel host, List<TimeCell> cells, int value, bool isHour)
    {
        // 每一格必须持有自己的数值：循环变量被闭包捕获时，所有格子都会读到末值
        var slot = value;
        var label = new TextBlock
        {
            Text = slot.ToString("00"),
            FontSize = 12.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };

        var box = new Border
        {
            Width = ItemWidth,
            Height = ItemHeight,
            CornerRadius = new CornerRadius(8),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = label
        };
        box.Classes.Add("TimeCell");

        var cell = new TimeCell(slot, isHour, box);
        box.PointerEntered += (_, _) =>
        {
            cell.Hovered = true;
            ApplyCell(cell);
        };
        box.PointerExited += (_, _) =>
        {
            // 只清悬停：按下后指针滑出格子不该取消这次点选
            cell.Hovered = false;
            ApplyCell(cell);
        };
        box.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(box).Properties.IsLeftButtonPressed) return;
            cell.Pressed = true;
            ApplyCell(cell);
            // 按下即提交，不等抬手：抬手时格子可能已被滚动动画挪走
            Pick(cell);
            e.Handled = true;
        };
        box.PointerReleased += (_, e) =>
        {
            if (!cell.Pressed) return;
            cell.Pressed = false;
            ApplyCell(cell);
            e.Handled = true;
        };

        host.Children.Add(box);
        cells.Add(cell);
    }

    // ===== 选中 / 滚动 =====

    private void Pick(TimeCell cell)
    {
        _draft = cell.IsHour
            ? new TimeSpan(cell.Value, _draft.Minutes, 0)
            : new TimeSpan(_draft.Hours, cell.Value, 0);

        ApplySelection();
        UpdateBigValue();

        var scroll = cell.IsHour ? HourScroll : MinuteScroll;
        var cells = cell.IsHour ? _hours : _minutes;
        var index = cells.IndexOf(cell);
        AnimateOffset(scroll, OffsetForRow(cells.Count, index));
    }

    private void ApplySelection()
    {
        foreach (var cell in _hours) ApplyCell(cell);
        foreach (var cell in _minutes) ApplyCell(cell);
    }

    private void ApplyCell(TimeCell cell)
    {
        var selected = cell.IsHour ? cell.Value == _draft.Hours : cell.Value == _draft.Minutes;
        cell.Box.Classes.Set("sel", selected);
        cell.Box.Classes.Set("hov", !selected && cell.Hovered);
        cell.Box.Classes.Set("press", !selected && cell.Pressed);
    }

    private void UpdateDisplay()
    {
        var time = SelectedTime;
        ValueText.Text = time is { } t ? $"{t.Hours:00}:{t.Minutes:00}" : "选择时间";
        ValueText.Classes.Set("empty", time is null);
        UpdateBigValue();
    }

    private void UpdateBigValue()
    {
        BigHour.Text = _draft.Hours.ToString("00");
        BigMinute.Text = _draft.Minutes.ToString("00");
    }

    /// <summary>把选中项滚到两列中间；弹层刚打开时视口可能还没量出来，分几拍补写。</summary>
    private void ScrollToSelection()
    {
        void Apply()
        {
            ScrollColumn(HourScroll, _hours, _draft.Hours);
            ScrollColumn(MinuteScroll, _minutes, _draft.Minutes);
        }

        Apply();
        Dispatcher.UIThread.Post(Apply, DispatcherPriority.Loaded);
        foreach (var delay in new[] { 60, 140, 260 })
            DispatcherTimer.RunOnce(Apply, TimeSpan.FromMilliseconds(delay));
    }

    private static void ScrollColumn(ScrollViewer scroll, List<TimeCell> cells, int selected)
    {
        if (cells.Count == 0) return;

        var index = 0;
        for (var i = 0; i < cells.Count; i++)
        {
            if (cells[i].Value == selected)
            {
                index = i;
                break;
            }
        }

        var offset = OffsetForRow(cells.Count, index);
        if (Math.Abs(scroll.Offset.Y - offset) <= 1.5) return;

        scroll.Offset = new Vector(0, offset);
        if (Math.Abs(scroll.Offset.Y - offset) > 1.5)
        {
            // 还没量出 extent：先让选中项滚进来，下一拍再居中
            cells[index].Box.BringIntoView();
        }
    }

    /// <summary>视口按整行取整，选中项恒落在正中那一行，两列不会露半行。</summary>
    private static double OffsetForRow(int count, int index)
    {
        var target = (index - Rows / 2) * ItemStep;
        var max = Math.Max(0, count * ItemStep - Rows * ItemStep);
        return Math.Clamp(target, 0, max);
    }

    /// <summary>滚轮一格：改值后把新的选中项缓动到正中。</summary>
    private void StepHours(int delta)
    {
        var next = Math.Clamp(_draft.Hours + delta, 0, 23);
        if (next == _draft.Hours) return;

        _draft = new TimeSpan(next, _draft.Minutes, 0);
        ApplySelection();
        UpdateBigValue();
        AnimateOffset(HourScroll, OffsetForRow(_hours.Count, next));
    }

    private void StepMinutes(int delta)
    {
        if (_minutes.Count == 0) return;

        var step = Math.Max(1, MinuteStep);
        var index = Math.Clamp(_draft.Minutes / step + delta, 0, _minutes.Count - 1);
        if (_minutes[index].Value == _draft.Minutes) return;

        _draft = new TimeSpan(_draft.Hours, _minutes[index].Value, 0);
        ApplySelection();
        UpdateBigValue();
        AnimateOffset(MinuteScroll, OffsetForRow(_minutes.Count, index));
    }

    /// <summary>拖滚动条松手后，把离正中最近的那一格吸到中间并设为选中值。</summary>
    private void SnapToCenter(ScrollViewer scroll, List<TimeCell> cells, bool isHour)
    {
        if (cells.Count == 0) return;
        var index = (int)Math.Round(scroll.Offset.Y / ItemStep, MidpointRounding.AwayFromZero) + Rows / 2;
        index = Math.Clamp(index, 0, cells.Count - 1);

        var value = cells[index].Value;
        var unchanged = isHour ? value == _draft.Hours : value == _draft.Minutes;
        if (!unchanged)
        {
            _draft = isHour
                ? new TimeSpan(value, _draft.Minutes, 0)
                : new TimeSpan(_draft.Hours, value, 0);
            ApplySelection();
            UpdateBigValue();
        }
        AnimateOffset(scroll, OffsetForRow(cells.Count, index));
    }

    /// <summary>Offset 缓动到指定位置（ease-out cubic，180ms）；重复触发时先停掉上一段。</summary>
    private static void AnimateOffset(ScrollViewer scroll, double to)
    {
        if (ScrollTimers.TryGetValue(scroll, out var running))
        {
            running.Stop();
            ScrollTimers.Remove(scroll);
        }

        var from = scroll.Offset.Y;
        if (Math.Abs(from - to) < 0.5)
        {
            scroll.Offset = new Vector(0, to);
            return;
        }

        var watch = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        ScrollTimers[scroll] = timer;
        timer.Tick += (_, _) =>
        {
            var t = Math.Min(1.0, watch.ElapsedMilliseconds / (double)ScrollAnimMs);
            var eased = 1 - Math.Pow(1 - t, 3);
            scroll.Offset = new Vector(0, from + (to - from) * eased);
            if (t >= 1.0)
            {
                timer.Stop();
                ScrollTimers.Remove(scroll);
                scroll.Offset = new Vector(0, to);
            }
        };
        timer.Start();
    }

    private void HookWheel(ScrollViewer scroll, bool isHour)
    {
        scroll.AddHandler(
            PointerWheelChangedEvent,
            (_, e) =>
            {
                var delta = e.Delta.Y;
                if (Math.Abs(delta) < 0.01) return;
                e.Handled = true;

                var dir = delta > 0 ? -1 : 1;   // 往上滚 = 更小的值
                if (isHour) StepHours(dir);
                else StepMinutes(dir);
            },
            RoutingStrategies.Tunnel);

        scroll.PointerReleased += (_, _) =>
        {
            // 动画在跑（点选 / 滚轮落位）时不动它
            if (ScrollTimers.ContainsKey(scroll)) return;
            SnapToCenter(scroll, isHour ? _hours : _minutes, isHour);
        };
    }

    // ===== 浮层按钮 =====

    private void OnNowClick(object? sender, RoutedEventArgs e)
    {
        _draft = SnapNow();
        ApplySelection();
        UpdateBigValue();
        ScrollToSelection();
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => PickerPopup.IsOpen = false;

    private void OnConfirmClick(object? sender, RoutedEventArgs e)
    {
        _syncing = true;
        SelectedTime = _draft;
        _syncing = false;
        UpdateDisplay();
        PickerPopup.IsOpen = false;
    }

    private TimeSpan SnapNow()
    {
        var step = Math.Max(1, MinuteStep);
        var now = DateTime.Now;
        return new TimeSpan(now.Hour, now.Minute / step * step, 0);
    }

    private sealed class TimeCell
    {
        public TimeCell(int value, bool isHour, Border box)
        {
            Value = value;
            IsHour = isHour;
            Box = box;
        }

        public int Value { get; }
        public bool IsHour { get; }
        public Border Box { get; }
        public bool Hovered { get; set; }
        public bool Pressed { get; set; }
    }
}
