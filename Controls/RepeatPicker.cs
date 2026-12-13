// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Data;
using Avalonia.Interactivity;
using Avalonia.Media;
using MiHomeHub.Models;

namespace MiHomeHub.Controls;

/// <summary>
/// 重复选择：预设规则（仅一次 / 每天 / 工作日 / 周末）单选，下面的「周几」可多选。
/// 预设值是 -1 / 0 / 8 / 9；一旦开始勾周几，<see cref="Repeat"/> 切成 10（自定义），
/// 具体日期写进 <see cref="Weekdays"/>（逗号分隔，1=周一 … 7=周日）。弹层在勾周几时不关，
/// 点「完成」或点外面才收起；至少保留一天，避免存出一条永远排不上的任务。
/// </summary>
public partial class RepeatPicker : UserControl
{
    public static readonly StyledProperty<int> RepeatProperty =
        AvaloniaProperty.Register<RepeatPicker, int>(nameof(Repeat),
            HomeTimerSchedule.RepeatDaily, defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<string> WeekdaysProperty =
        AvaloniaProperty.Register<RepeatPicker, string>(nameof(Weekdays),
            "", defaultBindingMode: BindingMode.TwoWay);

    private readonly Dictionary<int, Button> _presets = new();
    private readonly Dictionary<int, Button> _days = new();
    private bool _ready;

    public RepeatPicker()
    {
        InitializeComponent();

        _presets[HomeTimerSchedule.RepeatOnce] = PresetOnce;
        _presets[HomeTimerSchedule.RepeatDaily] = PresetDaily;
        _presets[HomeTimerSchedule.RepeatWorkdays] = PresetWorkdays;
        _presets[HomeTimerSchedule.RepeatWeekend] = PresetWeekend;

        _days[1] = Day1;
        _days[2] = Day2;
        _days[3] = Day3;
        _days[4] = Day4;
        _days[5] = Day5;
        _days[6] = Day6;
        _days[7] = Day7;

        PickerPopup.PlacementTarget = Trigger;
        PickerPopup.PlacementConstraintAdjustment = PopupPositionerConstraintAdjustment.SlideX
            | PopupPositionerConstraintAdjustment.SlideY
            | PopupPositionerConstraintAdjustment.FlipY;
        PickerPopup.Opened += (_, _) =>
        {
            ApplyVisual();
            SetChevron(true);
        };
        PickerPopup.Closed += (_, _) => SetChevron(false);
        Trigger.Click += (_, _) => TogglePopup();

        _ready = true;
        ApplyVisual();
    }

    static RepeatPicker()
    {
        RepeatProperty.Changed.AddClassHandler<RepeatPicker>((p, _) => p.ApplyVisual());
        WeekdaysProperty.Changed.AddClassHandler<RepeatPicker>((p, _) => p.ApplyVisual());
    }

    public int Repeat
    {
        get => GetValue(RepeatProperty);
        set => SetValue(RepeatProperty, value);
    }

    /// <summary>自定义周几，逗号分隔（1=周一 … 7=周日）。</summary>
    public string Weekdays
    {
        get => GetValue(WeekdaysProperty);
        set => SetValue(WeekdaysProperty, value);
    }

    private void TogglePopup()
    {
        if (PickerPopup.IsOpen)
        {
            PickerPopup.IsOpen = false;
            return;
        }

        ApplyVisual();
        PickerPopup.IsOpen = true;
    }

    private void SetChevron(bool open)
    {
        if (Chevron.RenderTransform is RotateTransform rotate) rotate.Angle = open ? 180 : 0;
    }

    private void OnPresetClick(object? sender, RoutedEventArgs e)
    {
        var code = TagValue(sender);
        if (code == int.MinValue) return;

        Repeat = code;
        Weekdays = "";
        ApplyVisual();
        PickerPopup.IsOpen = false;
    }

    private void OnDayClick(object? sender, RoutedEventArgs e)
    {
        var day = TagValue(sender);
        if (day is < 1 or > 7) return;

        var days = ParseDays(Weekdays);
        if (Repeat is >= 1 and <= 7)
        {
            // 从「每周三」切到多选时，把原来的那天也带上
            days = new List<int> { Repeat };
        }
        else if (Repeat != HomeTimerSchedule.RepeatCustom)
        {
            days.Clear();
        }

        if (days.Contains(day))
        {
            if (days.Count <= 1) return;   // 至少留一天
            days.Remove(day);
        }
        else
        {
            days.Add(day);
        }

        Repeat = HomeTimerSchedule.RepeatCustom;
        Weekdays = ToCsv(days);
        ApplyVisual();
    }

    private void OnDoneClick(object? sender, RoutedEventArgs e) => PickerPopup.IsOpen = false;

    private void ApplyVisual()
    {
        if (!_ready || SummaryText == null) return;

        foreach (var (code, button) in _presets)
            button.Classes.Set("sel", Repeat == code);

        var selected = Repeat == HomeTimerSchedule.RepeatCustom
            ? ParseDays(Weekdays)
            : Repeat is >= 1 and <= 7 ? new List<int> { Repeat } : new List<int>();

        foreach (var (day, button) in _days)
            button.Classes.Set("sel", selected.Contains(day));

        SummaryText.Text = BuildSummary();
        ToolTip.SetTip(Trigger, $"重复：{SummaryText.Text}");
    }

    private string BuildSummary() => Repeat switch
    {
        HomeTimerSchedule.RepeatOnce => "仅一次",
        HomeTimerSchedule.RepeatDaily => "每天",
        HomeTimerSchedule.RepeatWorkdays => "工作日",
        HomeTimerSchedule.RepeatWeekend => "周末",
        HomeTimerSchedule.RepeatCustom => HomeTimerSchedule.DescribeWeekdays(ParseDays(Weekdays)),
        >= 1 and <= 7 => $"每{HomeTimerSchedule.WeekName(Repeat)}",
        _ => "每天"
    };

    private static List<int> ParseDays(string? csv) =>
        HomeTimerSchedule.CleanWeekdays(
            (csv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => int.TryParse(s, out var d) ? d : 0));

    /// <summary>XAML 里 Tag 写的是字符串，这里兼容 int / string 两种宿主解析结果。</summary>
    private static int TagValue(object? sender)
    {
        var tag = (sender as Button)?.Tag;
        return tag switch
        {
            int value => value,
            string text when int.TryParse(text, out var value) => value,
            _ => int.MinValue
        };
    }

    private static string ToCsv(IEnumerable<int> days) =>
        string.Join(",", HomeTimerSchedule.CleanWeekdays(days));
}
