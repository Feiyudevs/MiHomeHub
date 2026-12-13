// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace MiHomeHub.Converters;

/// <summary>
/// 天气图标：WMO 天气代码 → 24 网格的圆头描边单线几何，和首页其它图标同一套画法
/// （不用系统 emoji，免得 ☀/⛅ 深色主题下时彩时灰）。
/// 颜色不在这里决定：由样式给 Path 定描边色，主题切换自动跟随。
/// </summary>
public sealed class WeatherIconConverter : IValueConverter
{
    // 晴：整圆 + 八道光芒。整圆用两段半圆弧拼，单段重合弧会被几何解析器丢掉。
    private const string Sunny =
        "M12,7.4 A4.6,4.6 0 0 1 12,16.6 A4.6,4.6 0 0 1 12,7.4 Z "
        + "M12,3 V4.9 M12,19.1 V21 M3,12 H4.9 M19.1,12 H21 "
        + "M5.7,5.7 L6.9,6.9 M17.1,17.1 L18.3,18.3 M18.3,5.7 L17.1,6.9 M6.9,17.1 L5.7,18.3";

    // 晴间多云：左上小太阳 + 右下云（云压住太阳一角，一眼能看出是「间多云」）
    private const string Partly =
        "M4.4,7.2 A2.8,2.8 0 0 1 10,7.2 A2.8,2.8 0 0 1 4.4,7.2 Z "
        + "M7.2,1.9 V3.1 M1.9,7.2 H3.1 M3.5,3.5 L4.3,4.3 M10.9,3.5 L10.1,4.3 "
        + "M9.4,19.6 C7.9,19.6 6.8,18.5 6.8,17.1 C6.8,15.8 7.7,14.7 9,14.5 "
        + "C9.3,12.5 11,11 13.1,11 C14.9,11 16.4,12 17.1,13.5 "
        + "C18.6,13.7 19.7,15 19.7,16.5 C19.7,18.2 18.4,19.6 16.7,19.6 Z";

    // 阴 / 多云：一朵云
    private const string Cloud =
        "M6.5,17.5 C4.6,17.5 3.2,16.1 3.2,14.3 C3.2,12.6 4.5,11.2 6.2,11 "
        + "C6.6,8.2 9,6.2 12,6.2 C14.6,6.2 16.8,7.7 17.8,10 "
        + "C19.8,10.3 21,11.9 21,13.8 C21,15.9 19.4,17.5 17.3,17.5 Z";

    // 下面几种「有降水」的图标共用一朵抬高一档的云，把下半格让给雨/雪/雷
    private const string HighCloud =
        "M6.5,15.5 C4.6,15.5 3.2,14.1 3.2,12.3 C3.2,10.6 4.5,9.2 6.2,9 "
        + "C6.6,6.2 9,4.2 12,4.2 C14.6,4.2 16.8,5.7 17.8,8 "
        + "C19.8,8.3 21,9.9 21,11.8 C21,13.9 19.4,15.5 17.3,15.5 Z";

    private const string Rain = HighCloud + " M8.4,17.8 L7.7,20.2 M12,17.8 L11.3,20.2 M15.6,17.8 L14.9,20.2";

    // 雪：三颗圆点（短线 + 圆头描边，落屏就是三个小圆点）
    private const string Snow = HighCloud + " M8.4,19.4 V19.6 M12,19.4 V19.6 M15.6,19.4 V19.6";

    private const string Thunder = HighCloud + " M12.8,17.2 L10.2,20.4 H12.4 L10.8,23";

    private const string Fog = HighCloud + " M7,18 H17 M9,20.8 H15.5";

    private static readonly Geometry SunnyGeometry = Geometry.Parse(Sunny);
    private static readonly Geometry PartlyGeometry = Geometry.Parse(Partly);
    private static readonly Geometry CloudGeometry = Geometry.Parse(Cloud);
    private static readonly Geometry RainGeometry = Geometry.Parse(Rain);
    private static readonly Geometry SnowGeometry = Geometry.Parse(Snow);
    private static readonly Geometry ThunderGeometry = Geometry.Parse(Thunder);
    private static readonly Geometry FogGeometry = Geometry.Parse(Fog);

    public static readonly WeatherIconConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (!typeof(Geometry).IsAssignableFrom(targetType)) return null;
        var code = value is int i ? i : (int)Math.Round(value is double d ? d : 2);
        return For(code);
    }

    /// <summary>按 WMO 天气代码取共享几何；未知代码回落到「多云」。</summary>
    public static Geometry For(int code) => code switch
    {
        0 => SunnyGeometry,
        1 or 2 => PartlyGeometry,
        3 => CloudGeometry,
        45 or 48 => FogGeometry,
        51 or 53 or 55 or 56 or 57 => RainGeometry,
        61 or 63 or 65 or 66 or 67 or 80 or 81 or 82 => RainGeometry,
        71 or 73 or 75 or 77 or 85 or 86 => SnowGeometry,
        95 or 96 or 99 => ThunderGeometry,
        _ => CloudGeometry,
    };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
