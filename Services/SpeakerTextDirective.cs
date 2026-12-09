// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 小爱文本指令（execute-text-directive）第二个入参「静默执行」的编码。
/// 规格把它声明成 bool 的音箱直接传布尔；声明成 uint8 的（小爱音箱mini / lx01，0=On、1=Off）
/// 只能传整数——传布尔会被云端按「值错误 -704220043」整条拒掉，音箱毫无反应。
/// </summary>
internal static class SpeakerTextDirective
{
    public const string ActionName = "execute-text-directive";

    /// <summary>静默执行入参：execute-text-directive 里名字带 silent 的那一项，找不到就取第二个 in。</summary>
    public static SpecPropertyDef? SilentArg(DeviceSpec? spec)
    {
        if (spec?.FindAction(ActionName) is not { } action) return null;
        // 个别型号把静默项排在别的位次，先按名字找
        for (var i = 0; i < action.Inputs.Count; i++)
        {
            var prop = spec.ActionInput(action, i);
            if (prop?.Name.Contains("silent", StringComparison.OrdinalIgnoreCase) == true) return prop;
        }
        return spec.ActionInput(action, 1);
    }

    /// <summary>
    /// 静默标志的候选写法：规格声明的类型排最前，后面跟几种旧固件的兼容写法。
    /// 只有云端回负 code（设备没执行）才会换下一种，换写法重试不会让音箱多做一次。
    /// </summary>
    public static IReadOnlyList<object> SilentFlags(SpecPropertyDef? arg, bool silent)
    {
        var flags = new List<object>(4);
        void Add(object value)
        {
            if (!flags.Any(x => Equals(x, value))) flags.Add(value);
        }

        switch (arg?.Format)
        {
            case "bool":
                Add(silent);
                break;
            case "string":
                Add(silent ? "true" : "false");
                break;
            case "int":
            case "int8":
            case "int16":
            case "int32":
            case "int64":
            case "uint8":
            case "uint16":
            case "uint32":
            case "uint64":
                Add(NumericValue(arg, silent));
                break;
        }

        // 规格没拿到 / 固件不按规格收：布尔和 0/1 都排上，值错误时逐个换
        Add(silent);
        Add(NumericValue(null, silent));
        Add(NumericValue(arg, !silent));
        Add(silent ? "true" : "false");
        return flags;
    }

    /// <summary>
    /// 整数静默标志：有值表的按标签挑「开 / 关」（lx01 是 0=On、1=Off），
    /// 没值表的按 0=静默、1=出声的常见约定。
    /// </summary>
    private static int NumericValue(SpecPropertyDef? arg, bool silent)
    {
        if (arg is { Options.Count: > 0 })
        {
            foreach (var o in arg.Options)
            {
                var label = (o.RawLabel + " " + o.Label).ToLowerInvariant();
                if (silent && (label.Contains("on") || label.Contains("开") || label.Contains("静默")))
                    return o.Value;
                if (!silent && (label.Contains("off") || label.Contains("关")))
                    return o.Value;
            }
        }
        return silent ? 0 : 1;
    }
}
