// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using MiHomeHub.Models;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 人体 / 人在传感器的状态回填：有人无人、照度、设备自报的无人时长。
/// 详情抽屉与轮询共用这一份口径，设备实例上留最近活动时刻，换抽屉再打开也能接着算。
/// </summary>
public partial class MainViewModel
{
    /// <summary>把这一拍读到的传感器值回填到设备上；没有可读项时什么都不做。</summary>
    private void ApplySensorState(MijiaDevice d,
        Dictionary<(string Did, int Siid, int Piid), object?> map)
    {
        if (!d.IsBodySensor) return;
        var spec = d.Spec;
        if (spec == null) return;

        var did = d.TargetDid;
        bool? active = null;
        double? idleMinutes = null;
        double? activeMinutes = null;
        double? lux = null;

        var presence = spec.FindPresenceState();
        var motion = spec.FindMotionState();
        var idleProp = spec.FindNoMotionDuration();
        var activeProp = spec.FindSomeoneDuration();
        var luxProp = spec.FindIllumination();

        // 「有人/无人」优先认专用状态属性；没有时用移动状态；再没有就按无人时长反推
        if (presence != null &&
            map.TryGetValue((did, presence.Siid, presence.Piid), out var pv) && pv != null)
        {
            active = StateIsOn(presence, pv);
        }
        else if (motion != null &&
                 map.TryGetValue((did, motion.Siid, motion.Piid), out var mv) && mv != null)
        {
            active = StateIsOn(motion, mv);
        }

        if (idleProp != null &&
            map.TryGetValue((did, idleProp.Siid, idleProp.Piid), out var iv) && iv != null)
        {
            idleMinutes = IdleMinutesOf(idleProp, iv);
            active ??= idleMinutes <= 0;
        }

        if (activeProp != null &&
            map.TryGetValue((did, activeProp.Siid, activeProp.Piid), out var av) && av != null)
            activeMinutes = Math.Max(0, ToDouble(av));

        if (luxProp != null &&
            map.TryGetValue((did, luxProp.Siid, luxProp.Piid), out var lv) && lv != null)
            lux = ToDouble(lv);

        if (active == null && idleMinutes == null && activeMinutes == null && lux == null) return;
        d.ApplySensorReading(active, lux, idleMinutes, activeMinutes, DateTime.Now);
    }

    /// <summary>状态值 → 有人与否：bool 直接认；数值枚举按选中项文案认「有人」，认不出时非 0 视为有人。</summary>
    private static bool StateIsOn(SpecPropertyDef prop, object raw)
    {
        if (raw is bool b) return b;
        var value = ToInt(raw);
        if (prop.Options.Count > 0)
        {
            var label = prop.Options.FirstOrDefault(o => o.Value == value)?.Label ?? "";
            if (label.Contains("有人", StringComparison.Ordinal) ||
                label.Contains("存在", StringComparison.Ordinal) ||
                label.Contains("presence", StringComparison.OrdinalIgnoreCase))
                return true;
            if (label.Contains("无人", StringComparison.Ordinal) ||
                label.Contains("none", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return value > 0;
    }

    /// <summary>
    /// 无人时长 → 分钟数。这个属性常带枚举选项（1 分钟 / 3 分钟 / 5 分钟 / 10 分钟），
    /// 设备回的是选项值而不是分钟本身，必须按选项文案里的数字折算，否则「3 分钟」会被读成 2。
    /// </summary>
    private static double IdleMinutesOf(SpecPropertyDef prop, object raw)
    {
        var value = ToDouble(raw);
        if (prop.Options.Count == 0) return Math.Max(0, value);
        var option = prop.Options.FirstOrDefault(o => o.Value == (int)Math.Round(value));
        if (option == null) return Math.Max(0, value);
        var digits = new string(option.Label.Where(char.IsDigit).ToArray());
        return digits.Length > 0 && double.TryParse(digits, out var minutes) ? minutes : Math.Max(0, value);
    }
}
