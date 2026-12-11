// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 多开开关每一路的键名：「添加动作」「触发条件」里用来分辨是哪一键。
/// 米家把多键开关拆成多个服务，名字常常都叫「开关」，属性也都叫「开关」——
/// 只按属性列选项时每一路长得一模一样，根本选不出要动哪一键。
/// 键名口径与按键墙一致：米家改过的键名（子设备名）优先 → 规格描述 → 多路同名时补路序。
/// </summary>
public static class DeviceActionKeys
{
    /// <summary>
    /// 多开开关每一路的名字：key = siid + piid，value = 键名。
    /// 只有一路可写 on（插座 / 单键开关）或规格取不到时返回空表，调用方按原样展示。
    /// </summary>
    public static IReadOnlyDictionary<(int Siid, int Piid), string> ChannelNames(
        MijiaDevice? device, DeviceSpec? spec)
    {
        var names = new Dictionary<(int Siid, int Piid), string>();
        if (spec == null) return names;

        // 只认可写 on：无线按键没有可写 on，不参与「控制哪一键」
        var channels = spec.OnChannels;
        if (channels.Count < 2) return names;

        // 出厂描述常都是「开关」：同名时按顺序补 1 / 2 / 3（与按键墙 ApplyChannelBaseLabels 同一套）
        var labels = new List<string>(channels.Count);
        foreach (var p in channels)
            labels.Add(string.IsNullOrWhiteSpace(p.Desc) ? $"路 {p.Siid}" : p.Desc);
        if (labels.Distinct(StringComparer.Ordinal).Count() < labels.Count)
        {
            for (var i = 0; i < labels.Count; i++)
                labels[i] = $"{labels[i]} {i + 1}";
        }

        for (var i = 0; i < channels.Count; i++)
            names[(channels[i].Siid, channels[i].Piid)] = labels[i];

        // 设备已经建好通道时以通道名为准：米家里改过的键名（「餐厅灯」）只挂在通道上
        if (device != null)
        {
            foreach (var channel in device.Channels)
            {
                if (string.IsNullOrWhiteSpace(channel.DisplayName)) continue;
                if (names.ContainsKey((channel.Siid, channel.Piid)))
                    names[(channel.Siid, channel.Piid)] = channel.DisplayName;
            }
        }

        return names;
    }

    /// <summary>取某一键的展示名；不是多开开关的通道或没匹配上返回空串。</summary>
    public static string DisplayNameOf(IReadOnlyDictionary<(int Siid, int Piid), string> names,
        int siid, int piid) =>
        names.TryGetValue((siid, piid), out var name) ? KeyWord(name) : "";

    /// <summary>
    /// 键名在动作文案里的写法：「左键开关」只留「左键」，「开关 1」「总开关」原样。
    /// 动作标签自己会补「开 / 关」，键名再带「开关」就成了「左键开关 开」。
    /// </summary>
    public static string KeyWord(string keyName)
    {
        var name = (keyName ?? "").Trim();
        if (name.Length > 2 && name.EndsWith("开关", StringComparison.Ordinal))
        {
            var stem = name[..^2].Trim();
            // 只削「左键开关 / 中键开关」这类键名；「总开关」削完只剩「总」，反而看不懂
            if (stem.EndsWith("键", StringComparison.Ordinal)) name = stem;
        }
        return name;
    }

    /// <summary>
    /// 属性在界面上的完整叫法：多开开关的通道写成「左键 开关」，
    /// 其余属性原样返回属性名。
    /// </summary>
    public static string Label(string keyName, string propDesc)
    {
        var key = KeyWord(keyName);
        return key.Length == 0
            ? propDesc
            : string.IsNullOrWhiteSpace(propDesc) ? key : $"{key} {propDesc}";
    }
}
