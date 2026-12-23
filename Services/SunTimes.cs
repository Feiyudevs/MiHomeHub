// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;

namespace MiHomeHub.Services;

/// <summary>某一天的日出 / 日落（当地钟表时间）；极昼极夜时不再给出具体时刻。</summary>
public readonly record struct SunDay(TimeSpan Sunrise, TimeSpan Sunset, bool AlwaysDay, bool AlwaysNight)
{
    /// <summary>这个时刻算不算夜里：日出前和日落后都算，极昼永远不算、极夜永远算。</summary>
    public bool IsNight(TimeSpan time)
    {
        if (AlwaysDay) return false;
        if (AlwaysNight) return true;
        // 正常纬度日出早于日落；时区与坐标错位时可能跨午夜，按跨夜那一段算白天
        if (Sunrise <= Sunset) return time < Sunrise || time >= Sunset;
        return time >= Sunset && time < Sunrise;
    }
}

/// <summary>
/// 按纬度、经度、当地时区算日出日落（NOAA 简化公式，误差约一分钟）。
/// 不联网、不依赖天气接口，3D Home 的昼夜自动切换直接拿它在本地算。
/// </summary>
public static class SunTimes
{
    private const double ZenithDeg = 90.833; // 含大气折射与太阳视半径

    /// <summary>算某一天的日出日落，返回当地钟表时间（0 点起算的分钟数）。</summary>
    public static SunDay ForDate(DateOnly date, double latitude, double longitude, TimeSpan utcOffset)
    {
        // 用当天正午近似太阳赤纬与时差，一天内的误差可以忽略
        double gamma = 2 * Math.PI / 365 * (date.DayOfYear - 1);
        double eqTime = 229.18 * (0.000075
            + 0.001868 * Math.Cos(gamma)
            - 0.032077 * Math.Sin(gamma)
            - 0.014615 * Math.Cos(2 * gamma)
            - 0.040849 * Math.Sin(2 * gamma));
        double decl = 0.006918
            - 0.399912 * Math.Cos(gamma)
            + 0.070257 * Math.Sin(gamma)
            - 0.006758 * Math.Cos(2 * gamma)
            + 0.000907 * Math.Sin(2 * gamma)
            - 0.002697 * Math.Cos(3 * gamma)
            + 0.00148 * Math.Sin(3 * gamma);

        double lat = latitude * Math.PI / 180;
        double cosHour = (Math.Cos(ZenithDeg * Math.PI / 180) - Math.Sin(lat) * Math.Sin(decl))
                         / (Math.Cos(lat) * Math.Cos(decl));
        if (double.IsNaN(cosHour)) return new SunDay(default, default, true, false);
        if (cosHour <= -1) return new SunDay(default, default, AlwaysDay: true, AlwaysNight: false);
        if (cosHour >= 1) return new SunDay(default, default, AlwaysDay: false, AlwaysNight: true);

        double hourAngle = Math.Acos(cosHour) * 180 / Math.PI;
        double sunriseUtc = 720 - 4 * (longitude + hourAngle) - eqTime;
        double sunsetUtc = 720 - 4 * (longitude - hourAngle) - eqTime;
        double offsetMinutes = utcOffset.TotalMinutes;
        return new SunDay(
            TimeSpan.FromMinutes(WrapMinutes(sunriseUtc + offsetMinutes)),
            TimeSpan.FromMinutes(WrapMinutes(sunsetUtc + offsetMinutes)),
            AlwaysDay: false,
            AlwaysNight: false);
    }

    /// <summary>把分钟数折回当天 0–1440 区间，跨天的那一段自动归到今天。</summary>
    private static double WrapMinutes(double minutes)
    {
        double wrapped = minutes % 1440;
        if (wrapped < 0) wrapped += 1440;
        return wrapped >= 1440 ? 0 : wrapped;
    }
}