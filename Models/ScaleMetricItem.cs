// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

namespace MiHomeHub.Models;

/// <summary>
/// 称重详情里的一格读数。重点指标（BMI、体脂率）字号提一档；
/// 能按通用标准判断的项带一句状态（标准 / 偏高 / 偏低），其余留空，不硬编结论。
/// 没有这项数据时不给值，不留一个 0 误导人。
/// </summary>
public sealed class ScaleMetricItem
{
    public string Label { get; init; } = "";
    public string Value { get; init; } = "";
    public string Unit { get; init; } = "";

    /// <summary>重点指标：字号提一档，一眼能落在最关键的那几项上。</summary>
    public bool IsKey { get; init; }

    /// <summary>这项这次没有测到（例如只称了体重）：整格变淡，不写 0。</summary>
    public bool IsEmpty { get; init; }

    /// <summary>标准 / 偏高 / 偏低这类一句话结论；空串表示这项不判断。</summary>
    public string Status { get; init; } = "";

    public bool HasStatus => Status.Length > 0;

    /// <summary>状态色调：正常（绿）、偏高 / 警惕（琥珀）、偏低（蓝）。</summary>
    public bool StatusGood { get; init; }
    public bool StatusWarn { get; init; }
    public bool StatusLow { get; init; }
}
