// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia.Media;

namespace MiHomeHub.Services;

/// <summary>
/// 多条设备曲线叠加时的配色盘：每个设备按固定序号取一支，深浅主题各一套，
/// 在两种卡面底色上都分得清，也不容易和网格线混在一起。
/// </summary>
public static class TrendSeriesPalette
{
    private static readonly string[] DarkColors =
    {
        "#67A8FF", "#FFB454", "#57D68C", "#FF7597",
        "#B49BFF", "#43D0DC", "#FFD75E", "#FF9570"
    };

    private static readonly string[] LightColors =
    {
        "#2F7FE8", "#D97A1C", "#1F9D60", "#D9466F",
        "#7C63E0", "#0E9DB0", "#B8860B", "#D16A48"
    };

    public static IBrush Brush(int index, bool light)
    {
        var palette = light ? LightColors : DarkColors;
        var hex = palette[((index % palette.Length) + palette.Length) % palette.Length];
        return new SolidColorBrush(Color.Parse(hex));
    }
}