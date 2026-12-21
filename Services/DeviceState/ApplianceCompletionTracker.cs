// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using MiHomeHub.Models;

namespace MiHomeHub.Services.DeviceState;

/// <summary>
/// 家电「工作 → 完成」的边沿判定：记着每台设备上一拍的工作阶段，
/// 只有从 Working 落到 Done（已完成 / 保温 / 降温）或 Idle（回到待机）时返回一次提醒；
/// 暂停、关机、故障、预约等待、Unknown 都不算完成，首次观察也不会提醒。
/// </summary>
public sealed class ApplianceCompletionTracker
{
    private readonly Dictionary<string, ApplianceWorkPhase> _last = new(StringComparer.Ordinal);

    /// <summary>记一次观测；返回这次是否应当弹「已完成」提醒。</summary>
    public bool Observe(string did, ApplianceWorkPhase phase)
    {
        if (phase == ApplianceWorkPhase.Unknown) return false;
        var hadPrev = _last.TryGetValue(did, out var prev);
        _last[did] = phase;
        return hadPrev && prev == ApplianceWorkPhase.Working &&
               phase is ApplianceWorkPhase.Done or ApplianceWorkPhase.Idle;
    }

    /// <summary>设备掉线 / 移除时清掉上一拍状态，重新上线后不把旧的工作中当成刚完成。</summary>
    public void Reset(string did) => _last.Remove(did);
}