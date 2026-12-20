// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 一张「触发卡」：米家 App 给这台设备提供的触发能力（真实 sc_id / 协议号 / 比较符）。
/// 属性数值卡带 Range + Operator（&gt; / &lt; / =），枚举卡带 OptionIds（kid/vid）。
/// </summary>
public sealed class SceneTriggerCard
{
    public required string Name { get; init; }
    public required string Key { get; init; }
    public int ValueType { get; init; }
    public int ScId { get; init; }
    public int Protocol { get; init; }
    public int Operation { get; init; }
    public int Version { get; init; }
    public JsonArray OptionIds { get; init; } = new();

    /// <summary>数值比较卡：&gt;、&lt;、= 或 in（区间）。非数值卡为 null。</summary>
    public string? Operator { get; init; }
    public bool IsRange { get; init; }
    public double Min { get; init; }
    public double Max { get; init; }
    public double Step { get; init; }
    public string Unit { get; init; } = "";

    /// <summary>该比较符对应的边界值（equals 卡用不到）。</summary>
    public double? Bound { get; init; }

    /// <summary>固定值卡（开关 / 档位的 value 与类型）。</summary>
    public JsonNode? FixedValue { get; init; }
}

/// <summary>一张「状态条件卡」：属性 + 比较符 + 可选持续时长。</summary>
public sealed class SceneConditionCard
{
    public required string Name { get; init; }
    public required string Key { get; init; }
    public int ScId { get; init; }
    public int Protocol { get; init; }
    public int Operation { get; init; }
    public int Version { get; init; }
    public JsonArray OptionIds { get; init; } = new();

    /// <summary>&gt;、&lt;、=、in（区间）；固定值比较为 null。</summary>
    public string? Operator { get; init; }
    public bool IsRange { get; init; }
    public int ValueType { get; init; }
    public double Min { get; init; }
    public double Max { get; init; }
    public double Step { get; init; }
    public string Unit { get; init; } = "";
    public double? Bound { get; init; }
    public JsonNode? FixedValue { get; init; }

    /// <summary>卡片允许填持续时长（秒）。</summary>
    public bool Sustained { get; init; }
    public string WireName { get; init; } = "";
}

/// <summary>一张「动作卡」：米家 App 里这台设备能选的动作（真实 sa_id 与命令入参）。</summary>
public sealed class SceneActionCard
{
    public required string Name { get; init; }
    public int SaId { get; init; }
    public string Command { get; init; } = "set_properties";
    public int Siid { get; init; }
    public int Piid { get; init; }
    public int Aiid { get; init; }

    /// <summary>固定写入值（set_properties 的非范围卡）。</summary>
    public JsonNode? FixedValue { get; init; }

    /// <summary>范围卡（滑杆写入）：min / max / step。</summary>
    public bool IsRange { get; init; }
    public double Min { get; init; }
    public double Max { get; init; }
    public double Step { get; init; }

    /// <summary>动作入参全为固定值（in 数组），可直接照抄。</summary>
    public JsonArray? FixedInputs { get; init; }

    /// <summary>第一入参是可填文本（播报 / 虚拟事件）。</summary>
    public bool AcceptsText { get; init; }
}

/// <summary>一台设备的场景卡片目录（从 GetSceneTCAConfigV3 解析，米家 App 同源）。</summary>
public sealed class SceneCardSet
{
    public required string DeviceModel { get; init; }
    public List<SceneActionCard> Actions { get; init; } = new();
    public List<SceneTriggerCard> Triggers { get; init; } = new();
    public List<SceneConditionCard> Conditions { get; init; } = new();

    public SceneActionCard? FindPropAction(int siid, int piid) =>
        Actions.FirstOrDefault(a => a.Command == "set_properties" && a.Siid == siid && a.Piid == piid);

    public SceneActionCard? FindCommandAction(int siid, int aiid) =>
        Actions.FirstOrDefault(a => a.Command == "action" && a.Siid == siid && a.Aiid == aiid);

    public SceneActionCard? FindTextAction() =>
        Actions.FirstOrDefault(a => a.AcceptsText && a.Command == "action");

    public static SceneTriggerCard ToTriggerCard(SceneConditionCard c) => new()
    {
        Name = c.WireName.Length > 0 ? c.WireName : c.Name,
        Key = c.Key,
        ValueType = c.ValueType,
        ScId = c.ScId,
        Protocol = c.Protocol,
        Operation = c.Operation,
        Version = c.Version,
        OptionIds = (JsonArray)c.OptionIds.DeepClone(),
        Operator = c.Operator,
        IsRange = c.IsRange,
        Min = c.Min,
        Max = c.Max,
        Step = c.Step,
        Unit = c.Unit,
        Bound = c.Bound,
        FixedValue = c.FixedValue?.DeepClone()
    };

    public SceneTriggerCard? FindTrigger(string key, string? op = null)
    {
        var list = Triggers.Where(t => t.Key == key).ToList();
        if (list.Count == 0) return null;
        if (op is not null)
        {
            var hit = list.FirstOrDefault(t => t.Operator == op);
            if (hit is not null) return hit;
            // 条件里找比较符卡时别退回到固定值卡
            if (list.All(t => t.Operator is not null)) return null;
        }
        return list.FirstOrDefault(t => t.Operator is null) ?? list[0];
    }

    public List<SceneConditionCard> ConditionsFor(string key, string? op = null)
    {
        var list = Conditions.Where(c => c.Key == key).ToList();
        if (op is not null)
        {
            var hit = list.Where(c => c.Operator == op).ToList();
            if (hit.Count > 0) return hit;
            if (list.All(c => c.Operator is not null)) return new List<SceneConditionCard>();
        }
        return list;
    }
}

/// <summary>
/// 米家「场景卡片」目录服务：调 AppSceneService/GetSceneTCAConfigV3 拿这台设备在米家 App 里
/// 真正可选的触发 / 条件 / 动作卡，带服务端认可的 sc_id、sa_id、protocol_type、value_operation、
/// option_ids、数值量程与比较符。
/// <para>
/// 卡片解码规则对齐公开项目 zzx-mijia-app-cli（src/scenes.js、src/conditions.js，GPL-3.0-or-later）。
/// 拿不到（接口变动 / 没登录 / 设备无卡）时返回 null，调用方退回既有的规格合成逻辑。
/// </para>
/// </summary>
public static class SceneCardCatalog
{
    private const string CardUri = "/appgateway/miot/appsceneservice/AppSceneService/GetSceneTCAConfigV3";

    private static readonly ConcurrentDictionary<string, Lazy<Task<SceneCardSet?>>> Cache = new();

    /// <summary>清空缓存（刷新设备 / 重新登录后调用）。</summary>
    public static void Clear() => Cache.Clear();

    public static Task<SceneCardSet?> TryGetAsync(MijiaClient client, MijiaDevice device, string homeId)
    {
        var home = client.Homes.FirstOrDefault(h => h.Id == homeId) ?? client.Homes.FirstOrDefault();
        if (home is null || string.IsNullOrEmpty(device.Did)) return Task.FromResult<SceneCardSet?>(null);
        var key = $"{home.Id}|{device.Did}|{device.Model}";
        var lazy = Cache.GetOrAdd(key, _ => new Lazy<Task<SceneCardSet?>>(() => FetchAsync(client, device, home)));
        return lazy.Value;
    }

    /// <summary>强制重取一张卡片目录（上次取了张空表时用）。</summary>
    public static async Task<SceneCardSet?> RefreshAsync(MijiaClient client, MijiaDevice device, string homeId)
    {
        var home = client.Homes.FirstOrDefault(h => h.Id == homeId) ?? client.Homes.FirstOrDefault();
        if (home is null || string.IsNullOrEmpty(device.Did)) return null;
        var key = $"{home.Id}|{device.Did}|{device.Model}";
        Cache.TryRemove(key, out _);
        var lazy = Cache.GetOrAdd(key, _ => new Lazy<Task<SceneCardSet?>>(() => FetchAsync(client, device, home)));
        return await lazy.Value.ConfigureAwait(false);
    }

    private static async Task<SceneCardSet?> FetchAsync(MijiaClient client, MijiaDevice device, MijiaHome home)
    {
        try
        {
            DeviceSpec? spec;
            try { spec = await DeviceSpecService.GetAsync(client, device).ConfigureAwait(false); }
            catch { spec = null; }

            var actions = new List<SceneActionCard>();
            var triggers = new List<SceneTriggerCard>();
            var conditions = new List<SceneConditionCard>();
            JsonObject? cursor = null;

            for (var page = 0; page < 30; page++)
            {
                var payload = new JsonObject
                {
                    ["app_version"] = 13,
                    ["query_type"] = 1,
                    ["with_spec"] = 1,
                    ["limit"] = 20,
                    ["status_filter"] = 1,
                    ["home_data_list"] = new JsonArray(new JsonObject
                    {
                        ["home_id"] = home.Id,
                        ["owner_uid"] = home.Uid,
                        ["did"] = new JsonArray(device.Did)
                    })
                };
                if (cursor is not null)
                    foreach (var kv in cursor) payload[kv.Key] = kv.Value?.DeepClone();

                var raw = await client.RequestRawAsync(CardUri, payload).ConfigureAwait(false);
                var root = Unwrap(raw);
                if (root is null) return null;
                var data = root["data"] is JsonObject d ? d : root;
                if (data["TCA_list"]?["model_TCA_list"] is not JsonArray groups)
                    return null;

                foreach (var group in groups.OfType<JsonObject>())
                {
                    var model = group["model"]?.ToString() ?? "";
                    if (model.Length > 0 && model != device.Model) continue;
                    if (!GroupAppliesToDevice(group, device.Did)) continue;

                    var value = group["value"] as JsonObject;
                    if (value?["action_list"] is JsonArray actionList)
                    {
                        foreach (var rawCard in actionList.OfType<JsonObject>())
                        {
                            var card = DecodeAction(rawCard, device, spec);
                            if (card is not null) actions.Add(card);
                        }
                    }

                    if (value?["launch"] is JsonArray launchList)
                    {
                        foreach (var rawCard in launchList.OfType<JsonObject>())
                        {
                            if (!CardApplies(rawCard, device)) continue;
                            triggers.AddRange(DecodeTrigger(rawCard, device));
                            conditions.AddRange(DecodeConditions(rawCard, device, spec));
                        }
                    }
                }

                if (!IsTrue(data["has_more"])) break;
                var next = new JsonObject
                {
                    ["max_home_id"] = data["max_home_id"]?.DeepClone(),
                    ["max_did"] = data["max_did"]?.DeepClone()
                };
                if (cursor is not null && next.ToJsonString() == cursor.ToJsonString()) break;
                cursor = next;
            }

            return new SceneCardSet
            {
                DeviceModel = device.Model,
                Actions = actions.GroupBy(a => $"{a.SaId}|{a.Command}|{a.Siid}|{a.Piid}|{a.Aiid}|{a.AcceptsText}").Select(g => g.First()).ToList(),
                Triggers = triggers.GroupBy(t => $"{t.Key}|{t.ScId}|{t.Operator}|{t.ValueType}").Select(g => g.First()).ToList(),
                Conditions = conditions.GroupBy(c => $"{c.Key}|{c.Operator}|{c.Name}|{c.ScId}").Select(g => g.First()).ToList(),
            };
        }
        catch
        {
            return null;
        }
    }

    private static JsonObject? Unwrap(JsonElement raw)
    {
        try
        {
            if (raw.ValueKind != JsonValueKind.Object) return null;
            if (raw.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number && code.GetInt32() != 0)
                return null;
            var node = JsonNode.Parse(raw.GetRawText());
            if (node is not JsonObject obj) return null;
            return obj["result"] as JsonObject ?? obj;
        }
        catch
        {
            return null;
        }
    }

    // ===== 适用范围 =====

    private static bool GroupAppliesToDevice(JsonObject group, string did)
    {
        if (group["dids"] is not JsonArray dids || dids.Count == 0) return true;
        foreach (var item in dids)
        {
            var text = item is JsonObject o ? o["did"]?.ToString() : item?.ToString();
            if (string.Equals(text, did, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static bool CardApplies(JsonObject card, MijiaDevice device)
    {
        var model = card["model"]?.ToString() ?? "";
        if (model.Length > 0 && model != device.Model) return false;
        if (ContainsDid(card["black_dids"], device.Did)) return false;
        if (card["white_dids"] is JsonArray white && white.Count > 0 && !ContainsDid(white, device.Did)) return false;
        return true;
    }

    private static bool ContainsDid(JsonNode? node, string did) =>
        node is JsonArray arr && arr.Any(x => string.Equals(
            x is JsonObject o ? o["did"]?.ToString() : x?.ToString(), did, StringComparison.Ordinal));

    // ===== 触发卡 =====

    private static IEnumerable<SceneTriggerCard> DecodeTrigger(JsonObject card, MijiaDevice device)
    {
        if ((card["src"]?.ToString() ?? "") != "device") yield break;
        if (!TryInt(card["sc_id"], out var scId) || scId <= 0) yield break;
        if (IsTrue(card["need_fill"]) || IsTrue(card["is_condition_only"]) || IsTrue(card["only_condition"])) yield break;
        if (card["is_trigger"] is not null && IsFalse(card["is_trigger"])) yield break;

        var rawKey = card["key"]?.ToString() ?? "";
        var key = rawKey
            .Replace($"event.{device.Model}.", "event.", StringComparison.Ordinal)
            .Replace($"prop.{device.Model}.", "prop.", StringComparison.Ordinal);
        if (!IsAddressKey(key)) yield break;

        if (!TryInt(card["protocol_type"], out var protocol) || protocol <= 0) yield break;
        if (!TryInt(card["value_type"], out var valueType)) yield break;
        var name = TriggerName(card);
        if (name.Length == 0) yield break;

        var operation = TryInt(card["value_operation"], out var op) ? op : 0;
        var version = TryInt(card["data_ver"], out var dv) ? dv : 0;

        var attr = FirstAttr(card);
        if (attr is not null)
        {
            var p = attr["params"] as JsonObject;
            if (p is null || !TryDouble(p["min_val"], out var min) || !TryDouble(p["max_val"], out var max)
                || !TryDouble(p["interval"], out var step) || min > max || step < 0)
            {
                yield break;
            }
            var unit = p["degree"]?.ToString() ?? "";
            var choices = p["opt_list"] as JsonArray ?? attr["opt_list"] as JsonArray;
            if (choices is not null)
            {
                if (!TryInt(attr["attr_id"], out var attrId)) yield break;
                foreach (var choice in choices.OfType<JsonObject>())
                {
                    var comp = choice["opt"]?.ToString() ?? "";
                    if (comp is not (">" or "<" or "=")) continue;
                    if (!TryInt(choice["id"], out var vid)) continue;
                    yield return new SceneTriggerCard
                    {
                        Name = name, Key = key, ValueType = valueType, ScId = scId, Protocol = protocol,
                        Operation = operation, Version = version,
                        OptionIds = new JsonArray(new JsonObject { ["kid"] = attrId, ["vid"] = vid }),
                        Operator = comp, IsRange = true, Min = min, Max = max, Step = step, Unit = unit
                    };
                }
                yield break;
            }

            var tagOp = p["json_val_tag"]?.ToString() switch
            {
                "equal" => "=",
                "min" => "<",
                "max" => ">",
                _ => null
            };
            if (tagOp is null) yield break;
            yield return new SceneTriggerCard
            {
                Name = name, Key = key, ValueType = valueType, ScId = scId, Protocol = protocol,
                Operation = operation, Version = version, Operator = tagOp,
                IsRange = true, Min = min, Max = max, Step = step, Unit = unit
            };
            yield break;
        }

        if (!card.ContainsKey("plug_id") || card["plug_id"] is null)
        {
            var value = card["value"];
            var fixedOk =
                valueType == 5
                || (valueType is 1 or 2 or 4 && (value is JsonValue jv && (jv.TryGetValue<bool>(out _) || jv.TryGetValue<double>(out _))))
                || (valueType == 3 && value is JsonObject range && TryDouble(range["min"], out var rmin)
                    && TryDouble(range["max"], out var rmax) && rmin <= rmax)
                || (valueType == 6 && value?["sub_props"]?["attr"] is JsonArray attrs && attrs.Count > 0
                    && attrs.OfType<JsonObject>().All(a => !string.IsNullOrEmpty(a["key"]?.ToString()) && a["value"] is not null));
            if (fixedOk)
            {
                yield return new SceneTriggerCard
                {
                    Name = name, Key = key, ValueType = valueType, ScId = scId, Protocol = protocol,
                    Operation = operation, Version = version, FixedValue = value?.DeepClone() ?? JsonValue.Create("")
                };
            }
        }
    }

    private static string TriggerName(JsonObject card)
    {
        var name = card["name_when_v2"]?.ToString();
        if (string.IsNullOrWhiteSpace(name)) name = card["name_when"]?.ToString();
        if (string.IsNullOrWhiteSpace(name)) name = card["name"]?.ToString();
        return (name ?? "").Trim();
    }

    // ===== 条件卡 =====

    private static IEnumerable<SceneConditionCard> DecodeConditions(JsonObject card, MijiaDevice device, DeviceSpec? spec)
    {
        if ((card["src"]?.ToString() ?? "") != "device") yield break;
        if (!TryInt(card["sc_id"], out var scId) || scId <= 0) yield break;
        if (!TryInt(card["protocol_type"], out var protocol) || protocol <= 0) yield break;
        if (!TryInt(card["value_type"], out var valueType)) yield break;
        var operation = TryInt(card["value_operation"], out var op) ? op : 0;
        var version = TryInt(card["data_ver"], out var dv) ? dv : 0;

        var sustained = IsTrue(card["can_sustained"]);
        var trId = TryInt(card["tr_id"], out var tr) ? tr : 0;
        if (trId is 101 or 103 or 104 or 108) yield break;
        var hasNameIf = !string.IsNullOrWhiteSpace(card["name_if"]?.ToString()) || !string.IsNullOrWhiteSpace(card["name_if_v2"]?.ToString());
        if (!(trId > 0 || hasNameIf || sustained || IsTrue(card["is_condition_only"]) || IsTrue(card["only_condition"])))
            yield break;

        var name = card["name_if_v2"]?.ToString();
        if (string.IsNullOrWhiteSpace(name)) name = card["name_if"]?.ToString();
        if (string.IsNullOrWhiteSpace(name)) name = card["name"]?.ToString();
        name = (name ?? "").Trim();
        if (name.Length == 0) yield break;

        var rawKey = card["key"]?.ToString() ?? "";
        var key = rawKey
            .Replace($"prop.{device.Model}.", "prop.", StringComparison.Ordinal);
        if (!TryPropKey(key, out var siid, out var piid)) yield break;
        if (spec is not null && spec.FindProp(siid, piid) is null) yield break;

        var wireName = card["name"]?.ToString() ?? "";
        var attr = FirstAttr(card);
        if (attr is not null)
        {
            var p = attr["params"] as JsonObject;
            if (p is null) yield break;
            if (!TryDouble(p["min_val"], out var min) || !TryDouble(p["max_val"], out var max)
                || !TryDouble(p["interval"], out var step) || min > max || step < 0)
            {
                yield break;
            }
            var unit = p["degree"]?.ToString() ?? "";
            var choices = p["opt_list"] as JsonArray ?? attr["opt_list"] as JsonArray;
            if (choices is not null)
            {
                if (!TryInt(attr["attr_id"], out var attrId)) yield break;
                foreach (var choice in choices.OfType<JsonObject>())
                {
                    var comp = choice["opt"]?.ToString() ?? "";
                    if (comp is not ("in" or ">" or "<" or "=")) continue;
                    if (!TryInt(choice["id"], out var vid)) continue;
                    yield return new SceneConditionCard
                    {
                        Name = $"{name} · {ComparisonLabel(comp)}", WireName = wireName, Key = key,
                        ScId = scId, Protocol = protocol, Operation = operation, Version = version,
                        OptionIds = new JsonArray(new JsonObject { ["kid"] = attrId, ["vid"] = vid }),
                        Operator = comp, IsRange = true, ValueType = valueType,
                        Min = min, Max = max, Step = step, Unit = unit, Sustained = sustained
                    };
                }
                yield break;
            }

            var tagOp = p["json_val_tag"]?.ToString() switch
            {
                "equal" => "=",
                "min" => "<",
                "max" => ">",
                _ => null
            };
            if (tagOp is null) yield break;

            double? bound = null;
            if (tagOp == "<")
            {
                if (TryDouble(card["value"]?["min"], out var lo)) bound = lo;
                else if (!IsTrue(card["can_sustained"])) bound = min;
            }
            else if (tagOp == ">")
            {
                if (TryDouble(card["value"]?["max"], out var hi)) bound = hi;
                else bound = max;
            }
            yield return new SceneConditionCard
            {
                Name = $"{name} · {ComparisonLabel(tagOp)}", WireName = wireName, Key = key,
                ScId = scId, Protocol = protocol, Operation = operation, Version = version,
                Operator = tagOp, IsRange = true, ValueType = valueType,
                Min = min, Max = max, Step = step, Unit = unit, Bound = bound, Sustained = sustained
            };
            yield break;
        }

        // 区间卡（value 是 {min,max} 且带 plug_id）
        var value = card["value"];
        if (value is JsonObject bounds && TryDouble(bounds["min"], out var bmin) && TryDouble(bounds["max"], out var bmax)
            && bmin <= bmax && card["plug_id"] is not null)
        {
            var step = spec?.FindProp(siid, piid)?.Step ?? 1;
            if (step <= 0) step = 1;
            yield return new SceneConditionCard
            {
                Name = $"{name} · {ComparisonLabel("in")}", WireName = wireName, Key = key,
                ScId = scId, Protocol = protocol, Operation = operation, Version = version,
                Operator = "in", IsRange = true, ValueType = 3, Min = bmin, Max = bmax, Step = step,
                Unit = spec?.FindProp(siid, piid)?.Unit ?? "", Sustained = sustained
            };
            yield break;
        }

        if (IsTrue(card["need_fill"]) || valueType == 99 || value is null) yield break;
        yield return new SceneConditionCard
        {
            Name = name, WireName = wireName, Key = key, ScId = scId, Protocol = protocol,
            Operation = operation, Version = version, Operator = null, ValueType = valueType,
            FixedValue = value.DeepClone(), Sustained = sustained
        };
    }

    private static string ComparisonLabel(string op) => op switch
    {
        "in" => "区间",
        ">" => "高于",
        "<" => "低于",
        "=" => "等于",
        _ => op
    };

    // ===== 动作卡 =====

    private static SceneActionCard? DecodeAction(JsonObject card, MijiaDevice device, DeviceSpec? spec)
    {
        if (!CardApplies(card, device)) return null;
        var name = card["name"]?.ToString() ?? "";
        if (name.Length == 0) return null;
        if (!TryInt(card["type"], out var type) || type != 0) return null;
        if (!TryInt(card["protocol_type"], out var protocol) || protocol != 2) return null;
        if (!TryInt(card["sa_id"], out var saId) || saId <= 0) return null;
        var payload = card["payload"] as JsonObject;
        var rawCommand = payload?["command"]?.ToString() ?? "";
        if (rawCommand.Length == 0) return null;
        var prefix = device.Model + ".";
        var command = rawCommand.StartsWith(prefix, StringComparison.Ordinal) ? rawCommand[prefix.Length..] : rawCommand;

        if (command == "action")
        {
            if (payload!["attr"] is not null) return null;
            if (payload["value"] is not JsonObject slot || slot["in"] is not JsonArray inputSlots) return null;
            if (!TryInt(slot["siid"], out var siid) || !TryInt(slot["aiid"], out var aiid)) return null;

            var plugId = payload["plug_id"]?.ToString() ?? "";
            if (plugId.Length > 0 && plugId is not ("set_then_param" or "SceneTTS")) return null;
            var specAction = spec?.Actions.FirstOrDefault(a => a.Siid == siid && a.Aiid == aiid);
            if (spec is not null && specAction is null) return null;
            if (specAction is not null && specAction.InputCount != inputSlots.Count) return null;

            // 入参是否全部写死在卡片里（播报 / 虚拟事件的第一项是可填文本）
            var fixedAll = true;
            var acceptsText = false;
            var fixedInputs = new JsonArray();
            for (var i = 0; i < inputSlots.Count; i++)
            {
                var input = inputSlots[i] as JsonObject;
                if (input is null) { fixedAll = false; break; }
                var value = input["value"];
                var isTextSlot = plugId is "SceneTTS" or "set_then_param" && inputSlots.Count == 1;
                if (isTextSlot && specAction is not null && specAction.InputCount == 1)
                {
                    var inputProp = spec.ActionInput(specAction, 0);
                    if (inputProp is not null && inputProp.IsText)
                    {
                        acceptsText = true;
                        fixedAll = false;
                        break;
                    }
                }
                if (value is null || (value is JsonValue jv && jv.TryGetValue<string>(out var s) && s.Length == 0))
                {
                    fixedAll = false;
                    break;
                }
                var copy = (JsonObject)input.DeepClone();
                copy["did"] = device.Did;
                fixedInputs.Add(copy);
            }

            return new SceneActionCard
            {
                Name = name, SaId = saId, Command = "action", Siid = siid, Aiid = aiid,
                FixedInputs = fixedAll ? fixedInputs : null, AcceptsText = acceptsText
            };
        }

        if (command != "set_properties") return null;
        if (payload!["plug_id"] is not null) return null;
        if (payload["value"] is not JsonArray values || values.Count != 1) return null;
        if (values[0] is not JsonObject only) return null;
        if (!TryInt(only["siid"], out var psiid) || !TryInt(only["piid"], out var ppiid)) return null;

        var prop = spec?.Properties.FirstOrDefault(p => p.Siid == psiid && p.Piid == ppiid && p.Writable);
        if (spec is not null && prop is null) return null;

        if (payload["attr"] is null)
            return new SceneActionCard
            {
                Name = name, SaId = saId, Command = "set_properties", Siid = psiid, Piid = ppiid,
                FixedValue = only["value"]?.DeepClone()
            };

        var attr = payload["attr"] as JsonObject;
        var prm = attr?["params"] as JsonObject;
        if (attr is null || prm is null || !TryInt(attr["attr_id"], out var aid) || aid != 2001)
            return null;
        if ((prm["json_val_tag"]?.ToString() ?? "") != "equal") return null;
        if (!TryDouble(prm["min_val"], out var min) || !TryDouble(prm["max_val"], out var max)
            || !TryDouble(prm["interval"], out var step) || min > max || step < 0)
            return null;

        return new SceneActionCard
        {
            Name = name, SaId = saId, Command = "set_properties", Siid = psiid, Piid = ppiid,
            IsRange = true, Min = min, Max = max, Step = step
        };
    }

    // ===== 小工具 =====

    private static JsonObject? FirstAttr(JsonObject card)
    {
        if (card["attr_new"] is JsonObject a && a.Count > 0) return a;
        if (card["attr"] is JsonObject b && b.Count > 0) return b;
        return null;
    }

    private static bool IsAddressKey(string key)
    {
        var seg = key.Split('.');
        return seg.Length == 3 && (seg[0] == "prop" || seg[0] == "event")
               && int.TryParse(seg[1], out var a) && int.TryParse(seg[2], out var b) && a > 0 && b > 0;
    }

    private static bool TryPropKey(string key, out int siid, out int piid)
    {
        siid = piid = 0;
        var seg = key.Split('.');
        return seg.Length == 3 && seg[0] == "prop"
               && int.TryParse(seg[1], out siid) && int.TryParse(seg[2], out piid) && siid > 0 && piid > 0;
    }

    private static bool TryInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is not JsonValue v) return false;
        if (v.TryGetValue<int>(out value)) return true;
        if (v.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue) { value = (int)l; return true; }
        if (v.TryGetValue<double>(out var d) && Math.Abs(d - Math.Round(d)) < 0.0001 && d is >= int.MinValue and <= int.MaxValue)
        {
            value = (int)Math.Round(d);
            return true;
        }
        if (v.TryGetValue<string>(out var s) && int.TryParse(s, out value)) return true;
        return false;
    }

    private static bool TryDouble(JsonNode? node, out double value)
    {
        value = 0;
        if (node is not JsonValue v) return false;
        if (v.TryGetValue<double>(out value)) return !double.IsNaN(value) && !double.IsInfinity(value);
        if (v.TryGetValue<int>(out var i)) { value = i; return true; }
        if (v.TryGetValue<long>(out var l)) { value = l; return true; }
        if (v.TryGetValue<string>(out var s)
            && double.TryParse(s, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out value))
            return !double.IsNaN(value) && !double.IsInfinity(value);
        return false;
    }

    private static bool IsTrue(JsonNode? node)
    {
        if (node is not JsonValue v) return false;
        if (v.TryGetValue<bool>(out var b)) return b;
        if (v.TryGetValue<double>(out var d)) return Math.Abs(d - 1) < 0.0001;
        if (v.TryGetValue<string>(out var s)) return s == "1" || s.Equals("true", StringComparison.OrdinalIgnoreCase);
        return false;
    }

    private static bool IsFalse(JsonNode? node)
    {
        if (node is not JsonValue v) return false;
        if (v.TryGetValue<bool>(out var b)) return !b;
        if (v.TryGetValue<double>(out var d)) return Math.Abs(d) < 0.0001;
        if (v.TryGetValue<string>(out var s)) return s == "0" || s.Equals("false", StringComparison.OrdinalIgnoreCase);
        return false;
    }
}