// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

namespace MiHomeHub.Models;

/// <summary>
/// 称重详情里的一格成分读数。重点指标（体脂、内脏脂肪、基础代谢）用主色显示，
/// 其余指标保持普通文字色；没有这项数据时不给值，不留一个 0 误导人。
/// </summary>
public sealed class ScaleMetricItem
{
    public string Label { get; init; } = "";
    public string Value { get; init; } = "";
    public string Unit { get; init; } = "";

    /// <summary>重点指标：色值和字号都提一档，一眼能落在最关键的那几项上。</summary>
    public bool IsKey { get; init; }

    /// <summary>这项这次没有测到（例如只称了体重）：整格变淡，不写 0。</summary>
    public bool IsEmpty { get; init; }
}
