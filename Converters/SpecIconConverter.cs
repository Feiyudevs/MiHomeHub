// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace MiHomeHub.Converters;

/// <summary>
/// 兜底动作 / 耗材的语义图标：按 <c>SpecActionPresentation</c> 给出的键取 24×24 线性几何。
/// 统一走 Stroke 描边（线宽 2），与抽屉里其余图标同一套画法。
/// </summary>
public sealed class SpecIconConverter : IValueConverter
{
    public static readonly SpecIconConverter Instance = new();

    private static readonly Dictionary<string, Geometry> Cache = new(StringComparer.Ordinal);

    private static readonly Dictionary<string, string> PathData = new(StringComparer.Ordinal)
    {
        ["play"] = "M8,5.5 L18.5,12 L8,18.5 Z",
        ["pause"] = "M9,5 V19 M15,5 V19",
        ["stop"] = "M7,7 L17,17 M17,7 L7,17",
        ["home"] = "M3,11 L12,3 L21,11 M5,9.5 V20 H19 V9.5 M12,12 V17 M9.5,14.5 H14.5",
        ["broom"] = "M20.4,3.6 L13.8,10.2 M13,9.8 L14.6,11.4 L9.7,20.9 L3.1,14.3 Z M13.2,10.9 L5.6,16.9 M14,11.9 L7.6,18.9",
        ["drop"] = "M12,3 C12,3 17.5,9.4 17.5,13.8 A5.5,5.5 0 0 1 6.5,13.8 C6.5,9.4 12,3 12,3 Z",
        ["heat"] = "M12,3 C12,3 7.4,8.5 7.4,12.8 A4.6,4.6 0 0 0 16.6,12.8 C16.6,8.5 12,3 12,3 Z",
        ["wind"] = "M4,8 H13 A3,3 0 1 0 10,5 M4,12 H17 A3,3 0 1 1 14,15 M4,16 H9",
        ["map"] = "M3,6 L9,4 L15,6 L21,4 V18 L15,20 L9,18 L3,20 Z M9,4 V18 M15,6 V18",
        ["remote"] = "M8,7 H16 A4,4 0 0 1 20,11 V13 A4,4 0 0 1 16,17 H8 A4,4 0 0 1 4,13 V11 A4,4 0 0 1 8,7 Z M8,12 H12 M10,10 V14 M15.5,11 H15.6 M17.5,13 H17.6",
        ["refresh"] = "M21,12 A9,9 0 1 1 18,5.3 M21,3 V9 H15",
        ["tray"] = "M4,4 H20 V15 H4 Z M12,7.5 V12 M9.5,9.5 L12,12 L14.5,9.5",
        ["lock"] = "M5,10 H19 V21 H5 Z M8,10 V7 A4,4 0 0 1 16,7 V10",
        ["bolt"] = "M13,2 L4,14 H11 L10,22 L19,10 H12 Z",
        ["speaker"] = "M5,9.5 V14.5 H8.5 L13,18 V6 L8.5,9.5 Z M16,9 A4,4 0 0 1 16,15",
        ["locate"] = "M12,3 V6 M12,18 V21 M3,12 H6 M18,12 H21 M12,8 A4,4 0 1 0 12,16 A4,4 0 1 0 12,8 Z",
        ["battery"] = "M4,8 H18 A2,2 0 0 1 20,10 V14 A2,2 0 0 1 18,16 H4 A2,2 0 0 1 2,14 V10 A2,2 0 0 1 4,8 Z M22,11 V13 M6,10.5 V13.5 M9.5,10.5 V13.5",
        ["filter"] = "M4,5 H20 V19 H4 Z M4,9 H20 M8,5 V9 M16,5 V9",
        ["bag"] = "M6,7 H18 L16.6,20 H7.4 Z M9,7 V4 H15 V7",
        ["brush"] = "M4,20 L10,14 L12,16 L6,22 Z M11,13 L19,4 L22,7 L13,15 Z",
        ["roller"] = "M12,4 A8,8 0 1 0 12,20 A8,8 0 1 0 12,4 Z M12,9.5 A2.5,2.5 0 1 0 12,14.5 A2.5,2.5 0 1 0 12,9.5 Z",
        ["sparkle"] = "M12,3 L14,9 L20,11 L14,13 L12,19 L10,13 L4,11 L10,9 Z",
        ["feed"] = "M4,11 H20 A8,8 0 0 1 4,11 Z M8,7 C8,6 9,5.6 9,4.5 M12,7 C12,6 13,5.6 13,4.5 M16,7 C16,6 17,5.6 17,4.5",
        ["clock"] = "M12,3 A9,9 0 1 0 12,21 A9,9 0 1 0 12,3 Z M12,7 V12 L15,14",
        ["power"] = "M12,3 V11 M6.7,6.7 A7.5,7.5 0 1 0 17.3,6.7",
        ["temp"] = "M10,4 A2,2 0 0 1 14,4 V13 A4,4 0 1 1 10,13 Z"
    };

    public static Geometry For(string? key)
    {
        var k = string.IsNullOrEmpty(key) ? "bolt" : key!;
        if (Cache.TryGetValue(k, out var geo)) return geo;
        if (!PathData.TryGetValue(k, out var data)) data = PathData["bolt"];
        geo = Geometry.Parse(data);
        Cache[k] = geo;
        return geo;
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => For(value as string);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}