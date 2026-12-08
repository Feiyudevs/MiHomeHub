// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using MiHomeHub.Models;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 本机定时任务的排期计算：错一次就是「到点不执行」或「同一分钟连发几次」，
/// 而且只在用户面前暴露，必须能离线复现。
/// </summary>
public class TimerScheduleTests
{
    private static readonly TimeSpan Cst = TimeSpan.FromHours(8);
    private static DateTimeOffset At(int y, int m, int d, int hh, int mm) => new(y, m, d, hh, mm, 0, Cst);

    [Theory]
    [InlineData(HomeTimerSchedule.RepeatDaily, DayOfWeek.Monday, true)]
    [InlineData(HomeTimerSchedule.RepeatDaily, DayOfWeek.Sunday, true)]
    [InlineData(HomeTimerSchedule.RepeatWorkdays, DayOfWeek.Friday, true)]
    [InlineData(HomeTimerSchedule.RepeatWorkdays, DayOfWeek.Saturday, false)]
    [InlineData(HomeTimerSchedule.RepeatWeekend, DayOfWeek.Sunday, true)]
    [InlineData(HomeTimerSchedule.RepeatWeekend, DayOfWeek.Monday, false)]
    [InlineData(3, DayOfWeek.Wednesday, true)]
    [InlineData(3, DayOfWeek.Thursday, false)]
    public void MatchesRepeat_CoversBuiltInRules(int repeat, DayOfWeek day, bool expected)
        => Assert.Equal(expected, HomeTimerSchedule.MatchesRepeat(repeat, day));

    [Fact]
    public void MatchesRepeat_CustomWeekdaysUseIsoNumbering()
    {
        var weekdays = new List<int> { 1, 3 };
        Assert.True(HomeTimerSchedule.MatchesRepeat(HomeTimerSchedule.RepeatCustom, weekdays, DayOfWeek.Monday));
        Assert.True(HomeTimerSchedule.MatchesRepeat(HomeTimerSchedule.RepeatCustom, weekdays, DayOfWeek.Wednesday));
        Assert.False(HomeTimerSchedule.MatchesRepeat(HomeTimerSchedule.RepeatCustom, weekdays, DayOfWeek.Sunday));
        // 周日是 7，不是 0
        Assert.True(HomeTimerSchedule.MatchesRepeat(HomeTimerSchedule.RepeatCustom, new List<int> { 7 }, DayOfWeek.Sunday));
    }

    [Fact]
    public void IsoWeekday_MapsSundayToSeven()
    {
        Assert.Equal(7, HomeTimerSchedule.IsoWeekday(DayOfWeek.Sunday));
        Assert.Equal(1, HomeTimerSchedule.IsoWeekday(DayOfWeek.Monday));
    }

    [Fact]
    public void CleanWeekdays_FiltersDedupesAndSorts()
    {
        Assert.Equal(new[] { 1, 3, 7 }, HomeTimerSchedule.CleanWeekdays(new[] { 7, 3, 3, 0, 9, 1 }));
        Assert.Empty(HomeTimerSchedule.CleanWeekdays(null));
    }

    [Theory]
    [InlineData(new[] { 1, 2, 3, 4, 5 }, "工作日")]
    [InlineData(new[] { 6, 7 }, "周末")]
    [InlineData(new[] { 1, 2, 3, 4, 5, 6, 7 }, "每天")]
    [InlineData(new[] { 1, 3, 5 }, "周一、周三、周五")]
    [InlineData(new[] { 1, 3, 5, 6 }, "周一 等 4 天")]
    public void DescribeWeekdays_MatchesUiCopy(int[] weekdays, string expected)
        => Assert.Equal(expected, HomeTimerSchedule.DescribeWeekdays(weekdays));

    [Fact]
    public void DescribeWeekdays_EmptySelectionSaysNothingPicked()
        => Assert.Equal("未选日期", HomeTimerSchedule.DescribeWeekdays(Array.Empty<int>()));

    [Fact]
    public void NextClockOccurrence_SameDayWhenStillAhead()
    {
        var next = HomeTimerSchedule.NextClockOccurrence("08:30", HomeTimerSchedule.RepeatDaily, At(2026, 12, 7, 8, 0));
        Assert.Equal(At(2026, 12, 7, 8, 30), next);
    }

    [Fact]
    public void NextClockOccurrence_SkipsToTomorrowWhenExactlyOnTime()
    {
        // 保存时刻正好落在当前这一秒：算下一次，避免保存完立刻补执行一次
        var next = HomeTimerSchedule.NextClockOccurrence("08:30", HomeTimerSchedule.RepeatDaily, At(2026, 12, 7, 8, 30));
        Assert.Equal(At(2026, 12, 8, 8, 30), next);
    }

    [Fact]
    public void NextClockOccurrence_WeeklyRuleRollsToNextWeek()
    {
        // 2026-12-07 是周一，周一规则从当天 9 点看应排到下周一
        var next = HomeTimerSchedule.NextClockOccurrence("08:30", 1, null, At(2026, 12, 7, 9, 0));
        Assert.Equal(At(2026, 12, 14, 8, 30), next);
    }

    [Fact]
    public void NextClockOccurrence_CustomWeekdaySkipsToWednesday()
    {
        var next = HomeTimerSchedule.NextClockOccurrence("08:30", HomeTimerSchedule.RepeatCustom,
            new List<int> { 3 }, At(2026, 12, 7, 8, 0));
        Assert.Equal(At(2026, 12, 9, 8, 30), next);
    }

    [Fact]
    public void NextClockOccurrence_InvalidTimeFallsBackToEightOClock()
    {
        var next = HomeTimerSchedule.NextClockOccurrence("25:99", HomeTimerSchedule.RepeatDaily, At(2026, 12, 7, 9, 0));
        Assert.Equal(At(2026, 12, 8, 8, 0), next);
    }

    [Fact]
    public void ComputeFromNow_CountdownAndIntervalCountFromNow()
    {
        var now = At(2026, 12, 7, 10, 0);

        var countdown = new HomeTimer { Mode = HomeTimerMode.Countdown, CountdownSeconds = 90 };
        Assert.Equal(now.AddSeconds(90).ToUnixTimeSeconds(), HomeTimerSchedule.ComputeFromNow(countdown, now));

        var interval = new HomeTimer { Mode = HomeTimerMode.Interval, IntervalSeconds = 3600 };
        Assert.Equal(now.AddSeconds(3600).ToUnixTimeSeconds(), HomeTimerSchedule.ComputeFromNow(interval, now));
    }

    [Fact]
    public void ComputeFromNow_ClockUsesTimeOfDay()
    {
        var now = At(2026, 12, 7, 10, 0);
        var timer = new HomeTimer { Mode = HomeTimerMode.Clock, TimeOfDay = "22:00", Repeat = HomeTimerSchedule.RepeatDaily };
        Assert.Equal(At(2026, 12, 7, 22, 0).ToUnixTimeSeconds(), HomeTimerSchedule.ComputeFromNow(timer, now));
    }

    [Fact]
    public void ActionToValue_RoundsWholeNumbersToLong()
    {
        Assert.IsType<long>(new HomeTimerAction { Kind = "number", NumValue = 26.00001 }.ToValue());
        Assert.Equal(26L, (long)new HomeTimerAction { Kind = "number", NumValue = 26.00001 }.ToValue());
        Assert.Equal(26.5, (double)new HomeTimerAction { Kind = "number", NumValue = 26.5 }.ToValue());
        Assert.True((bool)new HomeTimerAction { Kind = "bool", BoolValue = true }.ToValue());
        Assert.Equal("手动", (string)new HomeTimerAction { Kind = "text", TextValue = "手动" }.ToValue());
    }

    [Fact]
    public void ActionSummary_DoesNotRepeatDeviceNameForSwitches()
    {
        var action = new HomeTimerAction { DeviceName = "客厅灯", Kind = "bool", BoolValue = true };
        Assert.Equal("客厅灯打开", action.SummaryText);
    }
}
