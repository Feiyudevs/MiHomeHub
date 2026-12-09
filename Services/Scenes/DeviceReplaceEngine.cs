// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using MiHomeHub.Models;

namespace MiHomeHub.Services.Scenes;

/// <summary>
/// 「替换设备」的报文改写器。
///
/// 设备在一条场景里可能出现五处：动作的 payload.did、set_properties 的 value[].did、
/// command=action 的 value.did、打包控制的 filter_dids、触发 / 状态条件的 extra_json.did
/// （外加 value_json.sub_props 里写死的 <c>prop.&lt;model&gt;.&lt;siid&gt;.&lt;piid&gt;</c>）。
///
/// 边界：只换「整机」。
/// - 引用了子通道（<c>1135.s3</c>）的条目一律标成阻断项：把整机 did 顶上去会让那条动作落到
///   另一路键上，这类场景默认不勾选、不写回。
/// - 灯组（<c>group.xxx</c>）不是设备，既不能当旧设备也不能当新设备；成组批量动作的
///   filter_dids 里如果点名了这台设备，按设备本身替换，不动组。
///
/// 这里只做纯 JSON 改写，不碰网络、不改 MijiaScene.Raw 本身；
/// 保存仍走 MijiaClient.SaveSceneAsync（整条对象原样回传）。
/// </summary>
public static class DeviceReplaceEngine
{
    /// <summary>只分析一条场景：命中几处、哪些项搬不过去。不改任何数据。</summary>
    public static SceneReplaceResult Analyze(MijiaScene scene, DeviceReplaceMapping map)
    {
        var result = new SceneReplaceResult { Scene = scene };
        if (scene.Raw == null)
        {
            result.Blockers.Add("这条场景没有保留原始报文，刷新后再试");
            return result;
        }

        Walk((JsonObject)scene.Raw.DeepClone(), map, mutate: false, result);

        // 替换后同一台设备在场景里出现两次（原本就写了新设备）：动作会重复下发，提醒用户自己确认
        if (result.TotalHits > 0 && ContainsExact((JsonObject)scene.Raw, map.NewDid))
        {
            result.Warnings.Add("这条场景里本来就有新设备，替换后会有两处控制同一台设备，建议替换后手工合并");
        }

        // 触发监听的就是即将被这条自动化改写的那项属性 → 替换后可能自己触发自己
        if (result.TriggerProps.Overlaps(result.ActionProps))
        {
            result.Warnings.Add("触发条件和动作指向同一项属性，替换后可能自己触发自己，确认一下");
        }

        // 有阻断项的默认不勾选：宁可不改，也不要写出半条自动化
        result.IsSelected = result.CanApply;
        return result;
    }

    private static bool ContainsExact(JsonNode? node, string did)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var pair in obj)
                {
                    if (pair.Value is JsonValue v && v.TryGetValue<string>(out var text))
                    {
                        if (string.Equals(text, did, StringComparison.Ordinal)) return true;
                        continue;
                    }
                    if (ContainsExact(pair.Value, did)) return true;
                }
                return false;

            case JsonArray array:
                foreach (var item in array)
                {
                    if (item is JsonValue v && v.TryGetValue<string>(out var text))
                    {
                        if (string.Equals(text, did, StringComparison.Ordinal)) return true;
                        continue;
                    }
                    if (ContainsExact(item, did)) return true;
                }
                return false;

            default:
                return false;
        }
    }

    /// <summary>就地改一份场景报文（SaveSceneAsync 的 mutate 回调里调用）。调用方须保证这条场景没有阻断项。</summary>
    public static void ApplyInPlace(JsonObject body, DeviceReplaceMapping map)
        => Walk(body, map, mutate: true, null);

    private static void Walk(JsonObject body, DeviceReplaceMapping map, bool mutate, SceneReplaceResult? result)
    {
        if (body["scene_action"] is JsonObject main) WalkActions(main, map, mutate, result);
        if (body["scene_else_action"] is JsonObject otherwise) WalkActions(otherwise, map, mutate, result);
        if (body["scene_trigger"] is JsonObject trigger) WalkTriggers(trigger, "triggers", false, map, mutate, result);
        if (body["scene_condition"] is JsonObject condition) WalkTriggers(condition, "conditions", true, map, mutate, result);

        // 兜底：已知位置之外（米家新版报文可能加字段）里出现的旧 did 也一起换掉。
        // 只认完整相等——<did>.sN 这种子通道引用不能顺手带走。
        Sweep(body, map, mutate);
    }

    // ===== 动作 =====

    private static void WalkActions(JsonObject group, DeviceReplaceMapping map, bool mutate, SceneReplaceResult? result)
    {
        if (group["actions"] is not JsonArray actions) return;

        foreach (var node in actions)
        {
            if (node is not JsonObject action) continue;

            var payload = action["payload_json"] as JsonObject;
            var label = Str(action["name"]) ?? "动作";
            var hit = false;

            // 动作作用的设备（payload.did；个别老报文把 did 放在动作顶层）
            var holder = Str(payload?["did"]) != null
                ? payload!
                : Str(action["did"]) != null ? action : null;
            var did = Str(holder?["did"]);
            switch (HitOf(did, map))
            {
                case DidHit.Exact:
                    hit = true;
                    if (mutate) WriteDeviceFields(holder!, map);
                    break;
                case DidHit.Split:
                    hit = true;
                    Block(result, $"「{label}」引用的是子通道 {did}，不能随整机替换");
                    break;
            }

            // set_properties：value 是 [{did, siid, piid, value}]
            if (payload?["value"] is JsonArray writes)
            {
                foreach (var item in writes)
                {
                    if (item is not JsonObject write) continue;
                    var writeDid = Str(write["did"]) ?? did;
                    var writeHit = HitOf(writeDid, map);
                    if (writeHit == DidHit.None) continue;

                    hit = true;
                    if (writeHit == DidHit.Split)
                    {
                        Block(result, $"「{label}」写入的是子通道 {writeDid}，不能随整机替换");
                        continue;
                    }

                    var siid = IntOf(write["siid"]);
                    var piid = IntOf(write["piid"]);
                    result?.ActionProps.Add((siid, piid));
                    var complaint = result == null ? null : map.CheckPropWrite(siid, piid, write["value"]);
                    if (complaint != null)
                    {
                        Block(result, $"「{label}」{complaint}");
                        continue;
                    }

                    if (mutate)
                    {
                        write["did"] = map.NewDid;
                        if (map.TryMapProp(siid, piid, out var newSiid, out var newPiid))
                        {
                            write["siid"] = newSiid;
                            write["piid"] = newPiid;
                        }
                    }
                }
            }

            // command=action：value 是 {did, siid, aiid, in}。必须自带 did——type=4 的
            // value 只是 filter_dids 的壳子，不能拿 payload.did 去当它的目标设备。
            if (payload?["value"] is JsonObject command && Str(command["did"]) is { } commandDid)
            {
                switch (HitOf(commandDid, map))
                {
                    case DidHit.Exact:
                        hit = true;
                        var siid = IntOf(command["siid"]);
                        var aiid = IntOf(command["aiid"]);
                        if (mutate) command["did"] = map.NewDid;

                        if (!map.TryMapAction(siid, aiid, out var newSiid, out var newAiid))
                            Block(result, $"「{label}」的设备动作在新设备上没有对应项");
                        else if (mutate)
                        {
                            command["siid"] = newSiid;
                            command["aiid"] = newAiid;
                        }
                        break;

                    case DidHit.Split:
                        hit = true;
                        Block(result, $"「{label}」控制的是子通道 {commandDid}，不能随整机替换");
                        break;
                }
            }

            // 打包控制（type=4）：filter_dids 可能是数组，也可能是以 did 为键的对象
            foreach (var box in FilterBoxes(payload))
                hit |= ReplaceFilterDids(box, map, mutate, result);

            if (!hit) continue;

            if (mutate)
            {
                var actionName = Str(action["name"]);
                if (actionName != null) action["name"] = map.MapText(actionName);
            }
            if (result != null) result.ActionHits++;
        }
    }

    private static IEnumerable<JsonObject> FilterBoxes(JsonObject? payload)
    {
        if (payload == null) yield break;
        yield return payload;
        if (payload["value"] is JsonObject value) yield return value;
        if (payload["value_json"] is JsonObject valueJson) yield return valueJson;
    }

    private static bool ReplaceFilterDids(JsonObject box, DeviceReplaceMapping map, bool mutate, SceneReplaceResult? result)
    {
        var hit = false;
        foreach (var key in new[] { "filter_dids", "dids" })
        {
            switch (box[key])
            {
                case JsonArray array:
                    for (var i = 0; i < array.Count; i++)
                    {
                        var did = Str(array[i]);
                        switch (HitOf(did, map))
                        {
                            case DidHit.Exact:
                                hit = true;
                                if (array.Any(x => string.Equals(Str(x), map.NewDid, StringComparison.Ordinal)))
                                {
                                    Block(result, "批量控制里本来就有新设备，替换会把两路并成一路");
                                    break;
                                }
                                if (mutate) array[i] = map.NewDid;
                                break;
                            case DidHit.Split:
                                hit = true;
                                Block(result, $"批量控制里点名了子通道 {did}，不能随整机替换");
                                break;
                        }
                    }
                    break;

                case JsonObject obj:
                    // { "<did>": {...} } 形态：键名就是 did
                    if (obj.ContainsKey(map.NewDid)
                        && obj.Select(p => p.Key).Any(k => IsExact(k, map)))
                    {
                        Block(result, "批量控制里本来就有新设备，替换会把两路并成一路");
                        break;
                    }
                    var renames = new List<(string From, string To)>();
                    foreach (var key2 in obj.Select(p => p.Key))
                    {
                        switch (HitOf(key2, map))
                        {
                            case DidHit.Exact:
                                hit = true;
                                renames.Add((key2, map.NewDid));
                                break;
                            case DidHit.Split:
                                hit = true;
                                Block(result, $"批量控制里点名了子通道 {key2}，不能随整机替换");
                                break;
                        }
                    }
                    if (!mutate || renames.Count == 0) break;
                    foreach (var (from, to) in renames)
                    {
                        if (string.Equals(from, to, StringComparison.Ordinal)) continue;
                        var value = obj[from];
                        obj.Remove(from);
                        obj[to] = value;
                    }
                    break;
            }
        }
        return hit;
    }

    // ===== 触发条件 / 状态条件 =====

    private static void WalkTriggers(JsonObject group, string arrayName, bool isCondition,
                                     DeviceReplaceMapping map, bool mutate, SceneReplaceResult? result)
    {
        if (group[arrayName] is not JsonArray list) return;

        foreach (var node in list)
        {
            if (node is not JsonObject trigger) continue;

            var extra = trigger["extra_json"] as JsonObject;
            var did = Str(extra?["did"]) ?? Str(trigger["did"]);
            var hitKind = HitOf(did, map);
            if (hitKind == DidHit.None) continue;

            var label = Str(trigger["name"]) ?? (isCondition ? "状态条件" : "触发条件");

            if (hitKind == DidHit.Split)
            {
                Block(result, $"「{label}」引用的是子通道 {did}，不能随整机替换");
                if (result != null)
                {
                    if (isCondition) result.ConditionHits++;
                    else result.TriggerHits++;
                }
                continue;
            }

            if (mutate)
            {
                if (extra != null)
                {
                    extra["did"] = map.NewDid;
                    if (!string.IsNullOrEmpty(map.NewModel)) extra["model"] = map.NewModel;
                    if (!string.IsNullOrEmpty(map.NewName)) extra["device_name"] = map.NewName;
                }
                if (trigger["did"] != null) trigger["did"] = map.NewDid;
                var triggerName = Str(trigger["name"]);
                if (triggerName != null) trigger["name"] = map.MapText(triggerName);
            }

            // key：event.<siid>.<eiid> / prop.<siid>.<piid>
            var key = Str(trigger["key"]) ?? "";
            var parsed = ParseKey(key);
            if (parsed is { } k)
            {
                if (k.Kind == "event")
                {
                    if (!map.TryMapEvent(k.Siid, k.Index, out var newSiid, out var newEiid))
                    {
                        Block(result, $"「{label}」的事件在新设备上没有对应项");
                    }
                    else if (mutate)
                    {
                        trigger["key"] = $"event.{newSiid}.{newEiid}";
                    }
                }
                else if (k.Kind == "prop")
                {
                    result?.TriggerProps.Add((k.Siid, k.Index));
                    if (!map.TryMapProp(k.Siid, k.Index, out var newSiid, out var newPiid))
                    {
                        Block(result, $"「{label}」的属性 {k.Siid}.{k.Index} 在新设备上没有对应项");
                    }
                    else if (mutate)
                    {
                        trigger["key"] = $"prop.{newSiid}.{newPiid}";
                    }
                }
            }

            // 事件出参筛选：value_json.sub_props.attr[].key = prop.<model>.<事件 siid>.<出参 piid>
            if (trigger["value_json"] is JsonObject valueJson
                && valueJson["sub_props"] is JsonObject subProps
                && subProps["attr"] is JsonArray attrs)
            {
                foreach (var attr in attrs)
                {
                    if (attr is not JsonObject a) continue;
                    if (!TryParseSubKey(Str(a["key"]), out var eventSiid, out var argPiid)) continue;

                    var eventEiid = parsed is { Kind: "event" } pk && pk.Siid == eventSiid ? pk.Index : -1;
                    if (eventEiid < 0)
                    {
                        // 拿不到事件编号就没法按事件对齐，只能报出来
                        if (!map.IsIdentity)
                            Block(result, $"「{label}」的出参筛选 {Str(a["key"])} 无法对应");
                        continue;
                    }

                    if (!map.TryMapEventArg(eventSiid, eventEiid, argPiid,
                                            out var newEventSiid, out var newEventEiid, out var newArgPiid))
                    {
                        Block(result, $"「{label}」的出参筛选 {Str(a["key"])} 在新设备上没有对应项");
                    }
                    else if (mutate)
                    {
                        a["key"] = $"prop.{map.NewModel}.{newEventSiid}.{newArgPiid}";
                    }
                }
            }

            if (result != null)
            {
                if (isCondition) result.ConditionHits++;
                else result.TriggerHits++;
            }
        }
    }

    private readonly record struct TriggerKey(string Kind, int Siid, int Index);

    private static TriggerKey? ParseKey(string key)
    {
        var parts = key.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3) return null;
        if (parts[0] is not ("event" or "prop")) return null;
        return int.TryParse(parts[1], out var siid) && int.TryParse(parts[2], out var index)
            ? new TriggerKey(parts[0], siid, index)
            : null;
    }

    /// <summary>取 <c>prop.&lt;model&gt;.&lt;siid&gt;.&lt;piid&gt;</c> 的后两段。</summary>
    private static bool TryParseSubKey(string? key, out int siid, out int piid)
    {
        siid = piid = 0;
        if (string.IsNullOrWhiteSpace(key)) return false;
        var parts = key.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 4) return false;
        return int.TryParse(parts[^2], out siid) && int.TryParse(parts[^1], out piid);
    }

    // ===== 兜底 =====

    private static void Sweep(JsonNode? node, DeviceReplaceMapping map, bool mutate)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var pair in obj.ToList())
                {
                    if (pair.Value is JsonValue value && value.TryGetValue<string>(out var text))
                    {
                        if (IsExact(text, map) && mutate) obj[pair.Key] = map.NewDid;
                        continue;
                    }
                    Sweep(pair.Value, map, mutate);
                }

                if (!mutate) break;

                // 键名本身是 did（对象形态的 filter_dids）
                foreach (var key in obj.Select(p => p.Key).ToList())
                {
                    if (!IsExact(key, map)) continue;
                    var value = obj[key];
                    obj.Remove(key);
                    obj[map.NewDid] = value;
                }
                break;

            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    if (array[i] is JsonValue value && value.TryGetValue<string>(out var text))
                    {
                        if (IsExact(text, map) && mutate) array[i] = map.NewDid;
                        continue;
                    }
                    Sweep(array[i], map, mutate);
                }
                break;
        }
    }

    // ===== 小工具 =====

    private enum DidHit
    {
        None,
        /// <summary>就是这台整机。</summary>
        Exact,
        /// <summary>同一台设备的子通道（<c>1135.s3</c>）：不跟着整机换，交给人决定。</summary>
        Split
    }

    private static DidHit HitOf(string? did, DeviceReplaceMapping map)
    {
        if (string.IsNullOrWhiteSpace(did)) return DidHit.None;
        if (IsExact(did, map)) return DidHit.Exact;
        return MijiaScene.SameDid(did!, map.OldDid) ? DidHit.Split : DidHit.None;
    }

    private static bool IsExact(string? did, DeviceReplaceMapping map)
        => !string.IsNullOrWhiteSpace(did) && string.Equals(did, map.OldDid, StringComparison.Ordinal);

    private static void Block(SceneReplaceResult? result, string text)
    {
        if (result == null) return;
        if (!result.Blockers.Contains(text)) result.Blockers.Add(text);
    }

    private static void WriteDeviceFields(JsonObject holder, DeviceReplaceMapping map)
    {
        var did = Str(holder["did"]);
        if (did != null) holder["did"] = map.NewDid;
        if (!string.IsNullOrEmpty(map.NewModel)) holder["model"] = map.NewModel;
        if (!string.IsNullOrEmpty(map.NewName)) holder["device_name"] = map.NewName;
        if (!string.IsNullOrEmpty(map.NewUid)) holder["uid"] = map.NewUid;
    }

    private static string? Str(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<string>(out var text)) return text;
        return value.ToJsonString();
    }

    private static int IntOf(JsonNode? node)
    {
        if (node is not JsonValue value) return 0;
        if (value.TryGetValue<int>(out var i)) return i;
        if (value.TryGetValue<long>(out var l)) return (int)l;
        if (value.TryGetValue<string>(out var s) && int.TryParse(s, out var parsed)) return parsed;
        return 0;
    }
}
