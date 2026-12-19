// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using Avalonia.Media;

namespace MiHomeHub.Models;

/// <summary>
/// 趋势图上的一条曲线：设备名 + 序列 + 颜色。
/// <see cref="PaletteIndex"/> 小于 0 表示只有这一条线，用卡片自己的主色画；否则按设备在候选列表里的
/// 固定序号取调色板颜色，勾选 / 取消别的设备时这条线的颜色不会跟着变。
/// </summary>
public sealed record TrendSeries(
    string Name,
    IReadOnlyList<double> Values,
    IBrush Stroke,
    int PaletteIndex = -1);