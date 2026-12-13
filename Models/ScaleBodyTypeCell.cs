// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

namespace MiHomeHub.Models;

/// <summary>
/// 「身体类型」参考图里的一格：只负责名字和是不是这次命中的那格。
/// 这张图是按 BMI × 体脂率铺的通用参考，具体结论以米家 App 为准。
/// </summary>
public sealed class ScaleBodyTypeCell
{
    public string Name { get; init; } = "";

    /// <summary>这次的身高体重落在这格：铺主色淡底、文字提亮一档。</summary>
    public bool IsCurrent { get; init; }
}
