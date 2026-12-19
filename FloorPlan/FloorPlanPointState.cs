// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;

namespace MiHomeHub.FloorPlan;

/// <summary>
/// 户型点位绑定多台真机时的开关口径：任意一台开着就算点位亮着。
/// 3D 圆点、顶栏「全开灯 / 全关灯」、快捷面板都走这一套，不能只看第一台绑定设备。
/// </summary>
public static class FloorPlanPointState
{
    /// <summary>按绑定 did 列表聚合真机开关态；一台都查不到返回 null（沿用方案里的旧状态）。</summary>
    public static bool? Power(IEnumerable<string>? boundDids, Func<string, bool?>? lookup)
    {
        if (boundDids is null || lookup is null) return null;
        bool? anyKnown = null;
        foreach (var did in boundDids)
        {
            if (string.IsNullOrWhiteSpace(did)) continue;
            if (lookup(did) is not { } on) continue;
            if (on) return true;
            anyKnown = false;
        }
        return anyKnown;
    }
}