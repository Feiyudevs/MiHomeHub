// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using MiHomeHub.Models;

namespace MiHomeHub.Services.Scenes;

/// <summary>
/// 一次「换设备」的映射规则：旧 did → 新 did，以及在两套 MIoT 规格之间搬 siid / piid / aiid / eiid。
///
/// 同型号（model 相同）时编号完全一致，直接换 did 就行；
/// 换型号时按属性短名 / 动作名 / 事件名对齐——米家的 siid/piid 是规格里定的，
/// 名称才是跨机型稳定的那一层。对不上的项一律报告给上层，由预览拦下来，不做静默丢弃。
/// </summary>
public sealed class DeviceReplaceMapping
{
    public required string OldDid { get; init; }
    public required string NewDid { get; init; }

    public string OldModel { get; init; } = "";
    public string NewModel { get; init; } = "";
    public string OldName { get; init; } = "";
    public string NewName { get; init; } = "";
    public string NewUid { get; init; } = "";

    /// <summary>旧设备的规格；旧设备已从账号里删掉时可能拿不到。</summary>
    public DeviceSpec? OldSpec { get; init; }

    /// <summary>新设备的规格；拿不到时只能走同型号直接替换。</summary>
    public DeviceSpec? NewSpec { get; init; }

    /// <summary>同型号 = 编号不用动。model 为空（老报文缺字段）时视为不同，靠规格对齐。</summary>
    public bool IsIdentity =>
        !string.IsNullOrEmpty(OldModel)
        && string.Equals(OldModel, NewModel, StringComparison.OrdinalIgnoreCase);

    /// <summary>缺规格又不同型号时，任何带编号的引用都搬不过去。</summary>
    public bool CanMapNumbers => IsIdentity || (OldSpec != null && NewSpec != null);

    private Dictionary<(int Siid, int Piid), SpecPropertyDef>? _oldProps;
    private Dictionary<string, SpecPropertyDef>? _newProps;
    private HashSet<string>? _ambiguousPropNames;

    private Dictionary<(int Siid, int Piid), SpecPropertyDef> OldProps => _oldProps ??=
        (OldSpec?.Properties ?? new List<SpecPropertyDef>())
        .GroupBy(p => (p.Siid, p.Piid))
        .ToDictionary(g => g.Key, g => g.First());

    private Dictionary<string, SpecPropertyDef> NewProps => _newProps ??=
        (NewSpec?.Properties ?? new List<SpecPropertyDef>())
        .Where(p => !string.IsNullOrEmpty(p.Name))
        .GroupBy(p => p.Name, StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

    /// <summary>新设备里重名的属性（多路开关每一路都叫 on）：按名字对会指错通道，直接拦下。</summary>
    private HashSet<string> AmbiguousPropNames => _ambiguousPropNames ??=
        (NewSpec?.Properties ?? new List<SpecPropertyDef>())
        .Where(p => !string.IsNullOrEmpty(p.Name))
        .GroupBy(p => p.Name, StringComparer.Ordinal)
        .Where(g => g.Count() > 1)
        .Select(g => g.Key)
        .ToHashSet(StringComparer.Ordinal);

    public bool TryMapProp(int siid, int piid, out int newSiid, out int newPiid)
    {
        newSiid = siid;
        newPiid = piid;
        if (IsIdentity) return true;
        if (OldSpec == null || NewSpec == null) return false;
        if (!OldProps.TryGetValue((siid, piid), out var old)) return false;
        if (AmbiguousPropNames.Contains(old.Name)) return false;
        if (!NewProps.TryGetValue(old.Name, out var neo)) return false;
        newSiid = neo.Siid;
        newPiid = neo.Piid;
        return true;
    }

    private Dictionary<(int Siid, int Aiid), SpecActionDef>? _oldActions;
    private Dictionary<string, SpecActionDef>? _newActions;
    private HashSet<string>? _ambiguousActionNames;

    private Dictionary<(int Siid, int Aiid), SpecActionDef> OldActions => _oldActions ??=
        (OldSpec?.Actions ?? new List<SpecActionDef>())
        .GroupBy(a => (a.Siid, a.Aiid))
        .ToDictionary(g => g.Key, g => g.First());

    private Dictionary<string, SpecActionDef> NewActions => _newActions ??=
        (NewSpec?.Actions ?? new List<SpecActionDef>())
        .Where(a => !string.IsNullOrEmpty(a.Name))
        .GroupBy(a => a.Name, StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

    private HashSet<string> AmbiguousActionNames => _ambiguousActionNames ??=
        (NewSpec?.Actions ?? new List<SpecActionDef>())
        .Where(a => !string.IsNullOrEmpty(a.Name))
        .GroupBy(a => a.Name, StringComparer.Ordinal)
        .Where(g => g.Count() > 1)
        .Select(g => g.Key)
        .ToHashSet(StringComparer.Ordinal);

    public bool TryMapAction(int siid, int aiid, out int newSiid, out int newAiid)
    {
        newSiid = siid;
        newAiid = aiid;
        if (IsIdentity) return true;
        if (OldSpec == null || NewSpec == null) return false;
        if (!OldActions.TryGetValue((siid, aiid), out var old)) return false;
        if (AmbiguousActionNames.Contains(old.Name)) return false;
        if (!NewActions.TryGetValue(old.Name, out var neo)) return false;
        // 入参个数不同：同名的动作语义可能已经变了，宁可不换
        if (neo.InputCount != old.InputCount) return false;
        newSiid = neo.Siid;
        newAiid = neo.Aiid;
        return true;
    }

    private Dictionary<(int Siid, int Eiid), SpecEventDef>? _oldEvents;
    private Dictionary<string, SpecEventDef>? _newEvents;
    private HashSet<string>? _ambiguousEventNames;

    private Dictionary<(int Siid, int Eiid), SpecEventDef> OldEvents => _oldEvents ??=
        (OldSpec?.Events ?? new List<SpecEventDef>())
        .GroupBy(e => (e.Siid, e.Eiid))
        .ToDictionary(g => g.Key, g => g.First());

    private Dictionary<string, SpecEventDef> NewEvents => _newEvents ??=
        (NewSpec?.Events ?? new List<SpecEventDef>())
        .Where(e => !string.IsNullOrEmpty(e.Name))
        .GroupBy(e => e.Name, StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

    private HashSet<string> AmbiguousEventNames => _ambiguousEventNames ??=
        (NewSpec?.Events ?? new List<SpecEventDef>())
        .Where(e => !string.IsNullOrEmpty(e.Name))
        .GroupBy(e => e.Name, StringComparer.Ordinal)
        .Where(g => g.Count() > 1)
        .Select(g => g.Key)
        .ToHashSet(StringComparer.Ordinal);

    public bool TryMapEvent(int siid, int eiid, out int newSiid, out int newEiid)
    {
        newSiid = siid;
        newEiid = eiid;
        if (IsIdentity) return true;
        if (OldSpec == null || NewSpec == null) return false;
        if (!OldEvents.TryGetValue((siid, eiid), out var old)) return false;
        if (AmbiguousEventNames.Contains(old.Name)) return false;
        if (!NewEvents.TryGetValue(old.Name, out var neo)) return false;
        // 出参个数不等：同一个事件名在不同代际里可能少传/多传字段，不能硬对
        if (neo.ArgPiids.Count != old.ArgPiids.Count) return false;
        newSiid = neo.Siid;
        newEiid = neo.Eiid;
        return true;
    }

    /// <summary>
    /// 事件出参筛选里的 key 形如 <c>prop.&lt;model&gt;.&lt;事件 siid&gt;.&lt;出参 piid&gt;</c>，
    /// 换型号时事件 siid 与出参 piid 都要跟着换；出参按「同一个事件里第几个出参」对齐。
    /// </summary>
    public bool TryMapEventArg(int siid, int eiid, int argPiid,
                               out int newSiid, out int newEiid, out int newArgPiid)
    {
        newSiid = siid;
        newEiid = eiid;
        newArgPiid = argPiid;
        if (IsIdentity) return true;
        if (OldSpec == null || NewSpec == null) return false;
        if (!OldEvents.TryGetValue((siid, eiid), out var old)) return false;
        if (AmbiguousEventNames.Contains(old.Name)) return false;
        if (!NewEvents.TryGetValue(old.Name, out var neo)) return false;
        if (neo.ArgPiids.Count != old.ArgPiids.Count) return false;

        var index = old.ArgPiids.IndexOf(argPiid);
        if (index < 0 || index >= neo.ArgPiids.Count) return false;

        newSiid = neo.Siid;
        newEiid = neo.Eiid;
        newArgPiid = neo.ArgPiids[index];
        return true;
    }

    /// <summary>did 平移：只认整机完整相等，子通道（<c>1135.s3</c>）不跟着换。</summary>
    public string MapDid(string? did)
    {
        if (string.IsNullOrWhiteSpace(did)) return did ?? "";
        return string.Equals(did, OldDid, StringComparison.Ordinal) ? NewDid : did!;
    }

    /// <summary>只换整名：动作名 / 场景名等于旧设备名时才换成新名字，不做子串替换。</summary>
    public string MapText(string? text)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(OldName) || OldName == NewName) return text ?? "";
        return string.Equals(text, OldName, StringComparison.Ordinal) ? NewName : text!;
    }

    /// <summary>
    /// 跨型号写值前的硬校验：属性存在、可写、类型一致、枚举值在目标选项里、数值在量程里。
    /// 返回 null 表示可以写；否则是要拦下这条场景的原因。
    /// </summary>
    public string? CheckPropWrite(int oldSiid, int oldPiid, JsonNode? value)
    {
        if (IsIdentity) return null;
        if (OldSpec == null || NewSpec == null) return "缺少旧设备或新设备的规格，无法核对写入值";
        if (!OldProps.TryGetValue((oldSiid, oldPiid), out var old))
            return $"旧设备的属性 {oldSiid}.{oldPiid} 不在规格里";
        if (!TryMapProp(oldSiid, oldPiid, out var siid, out var piid))
            return $"属性「{old.Desc}」在新设备上没有对应项";
        var neo = NewSpec.Properties.FirstOrDefault(p => p.Siid == siid && p.Piid == piid);
        if (neo == null) return $"属性「{old.Desc}」在新设备上没有对应项";
        if (!neo.Writable) return $"属性「{old.Desc}」在新设备上是只读的";

        if (Family(old) != Family(neo))
            return $"属性「{old.Desc}」类型不一致：{old.Format} → {neo.Format}";

        if (!neo.IsNumeric) return null;
        if (!TryNumber(value, out var num)) return $"属性「{old.Desc}」的原值不是数字，无法核对量程";

        if (neo.Options.Count > 0
            && neo.Options.All(o => Math.Abs(o.Value - num) > 0.0001))
            return $"「{neo.Desc}」原值 {num.ToString("0.#", CultureInfo.InvariantCulture)} 不在新设备可选项里";

        if (neo.HasRange && (num < neo.Min - 0.0001 || num > neo.Max + 0.0001))
            return $"「{neo.Desc}」原值 {num.ToString("0.#", CultureInfo.InvariantCulture)} 超出新设备范围 "
                 + $"{neo.Min.ToString("0.#", CultureInfo.InvariantCulture)}–{neo.Max.ToString("0.#", CultureInfo.InvariantCulture)}";

        if (IsIntegerFormat(neo.Format) && Math.Abs(num - Math.Round(num)) > 0.0001)
            return $"「{neo.Desc}」在新设备上只接受整数，原值 {num.ToString("0.#", CultureInfo.InvariantCulture)} 带小数";

        return null;
    }

    private static string Family(SpecPropertyDef p)
        => p.IsBool ? "bool" : p.IsText ? "text" : p.IsNumeric ? "num" : "other";

    private static bool IsIntegerFormat(string format)
        => format is "int" or "uint8" or "uint16" or "uint32" or "int8" or "int16" or "int32" or "int64" or "uint64";

    /// <summary>撤销时把映射反过来用：新设备 → 旧设备，规格与型号对调。</summary>
    public DeviceReplaceMapping Reverse() => new()
    {
        OldDid = NewDid,
        NewDid = OldDid,
        OldModel = NewModel,
        NewModel = OldModel,
        OldName = NewName,
        NewName = OldName,
        NewUid = "",
        OldSpec = NewSpec,
        NewSpec = OldSpec
    };

    private static bool TryNumber(JsonNode? node, out double value)
    {
        value = 0;
        if (node is not JsonValue v) return false;
        if (v.TryGetValue<double>(out value)) return true;
        if (v.TryGetValue<int>(out var i)) { value = i; return true; }
        if (v.TryGetValue<long>(out var l)) { value = l; return true; }
        if (v.TryGetValue<string>(out var s))
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        return false;
    }
}
