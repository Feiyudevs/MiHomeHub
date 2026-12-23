// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

public class SunTimesTests
{
    private static TimeSpan Minutes(double minutes) => TimeSpan.FromMinutes(minutes);

    [Fact]
    public void BeijingWinterSunriseSunsetMatchesReference()
    {
        var day = SunTimes.ForDate(new DateOnly(2026, 12, 23), 39.9042, 116.4074, TimeSpan.FromHours(8));
        Assert.False(day.AlwaysDay || day.AlwaysNight);
        Assert.InRange(day.Sunrise, Minutes(7 * 60 + 31), Minutes(7 * 60 + 35));
        Assert.InRange(day.Sunset, Minutes(16 * 60 + 51), Minutes(16 * 60 + 55));
    }

    [Fact]
    public void BeijingSummerSunriseSunsetMatchesReference()
    {
        var day = SunTimes.ForDate(new DateOnly(2026, 6, 21), 39.9042, 116.4074, TimeSpan.FromHours(8));
        Assert.InRange(day.Sunrise, Minutes(4 * 60 + 44), Minutes(4 * 60 + 48));
        Assert.InRange(day.Sunset, Minutes(19 * 60 + 44), Minutes(19 * 60 + 48));
    }

    [Fact]
    public void NightIsBeforeSunriseAndAfterSunset()
    {
        var day = SunTimes.ForDate(new DateOnly(2026, 12, 23), 39.9042, 116.4074, TimeSpan.FromHours(8));
        Assert.True(day.IsNight(TimeSpan.FromHours(3)));
        Assert.False(day.IsNight(TimeSpan.FromHours(12)));
        Assert.True(day.IsNight(TimeSpan.FromHours(23)));
    }

    [Fact]
    public void PolarDayAndNightAreDetected()
    {
        var summer = SunTimes.ForDate(new DateOnly(2026, 6, 21), 69.6492, 18.9553, TimeSpan.FromHours(2));
        Assert.True(summer.AlwaysDay);
        Assert.False(summer.IsNight(TimeSpan.FromHours(1)));

        var winter = SunTimes.ForDate(new DateOnly(2026, 12, 21), 69.6492, 18.9553, TimeSpan.FromHours(1));
        Assert.True(winter.AlwaysNight);
        Assert.True(winter.IsNight(TimeSpan.FromHours(12)));
    }
}