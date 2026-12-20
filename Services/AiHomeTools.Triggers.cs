// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// AI 自动化的触发条件：按设备自身能力（状态属性变化 / 设备事件）来挑，
/// 与手动「添加触发条件」弹窗共用 <see cref="SceneTriggerCatalog"/> 的同一份候选。
/// 电脑开机卡、插座、灯这类没有事件、只有开关状态的设备，同样能建出「开关变为开时触发」。
/// </summary>
public static partial class AiHomeTools
{
    /// <summary>get_device_triggers：列出这台设备能做自动化触发条件的项（状态 + 事件）。</summary>
    private static async Task<AiToolResult> GetDeviceTriggersAsync(AiToolCall call, AiToolContext ctx, CancellationToken ct)
    {
        var args = ParseArgs(call.ArgumentsJson);
        var name = ReadString(args, "name");
        if (name.Length == 0) return AiToolResult.Fail(call, "缺少 name");

        var matches = ResolveDevices(ctx.Snapshot.Devices, name, ctx.UserText);
        if (matches.Count == 0) return AiToolResult.Fail(call, $"没找到「{name}」，先用 list_devices 看看设备名");
        if (matches.Count > 1)
            return AiToolResult.Fail(call,
                $"「{name}」匹配到 {matches.Count} 台：{string.Join("、", matches.Select(d => $"{d.RoomName}·{d.Name}"))}，名字要更具体");

        var device = matches[0];
        var client = ctx.Client();
        if (client is null) return AiToolResult.Fail(call, "还没登录米家");

        DeviceSpec? spec;
        try { spec = await DeviceSpecService.GetAsync(client, device).ConfigureAwait(false); }
        catch (Exception ex) { return AiToolResult.Fail(call, $"读不到规格：{ex.Message}"); }
        if (spec is null) return AiToolResult.Fail(call, $"读不到 {device.Name} 的规格");

        var options = SceneTriggerCatalog.BuildOptions(device, spec);
        var states = BuildStateTriggerRows(options);
        var events = BuildEventTriggerRows(options);

        SceneCardSet? cards = null;
        try { cards = await SceneCardCatalog.TryGetAsync(client, device, ctx.Snapshot.HomeId).ConfigureAwait(false); }
        catch { }
        var numbers = BuildNumericTriggerRows(cards);

        var result = new JsonObject
        {
            ["name"] = device.Name,
            ["room"] = device.RoomName,
            ["online"] = device.IsOnline,
            ["states"] = states,
            ["events"] = events,
        };
        if (numbers.Count > 0) result["numbers"] = numbers;
        result["hint"] = states.Count == 0 && events.Count == 0 && numbers.Count == 0
            ? "这台设备没有可用作自动化触发条件的项，换一台或改用 kind=time 定时触发"
            : "状态触发：trigger{kind:\"device\", device, property, value}，value 为开关的 开/关 或档位名；"
              + "事件触发：trigger{kind:\"device\", device, event, filters?}；"
              + "数值触发 / 条件（来自米家官方卡片）：trigger 或 conditions 写 {device, property, op:\">\"|\"<\"|\"=\"|\"in\", value:数值或[下界,上界]}，"
              + "条件可带 duration（持续秒数，仅 as_condition 为 true 的项支持）";
        return new AiToolResult(call.Id, call.Name, true, result.ToJsonString(Json));
    }

    /// <summary>
    /// 数值类触发 / 条件卡片压成短表：name / unit / range / operators / as_condition / sustained。
    /// 数值比较（温度高于 28℃、湿度低于 40%）只能走米家官方卡片，没有卡片就不提供。
    /// </summary>
    private static JsonArray BuildNumericTriggerRows(SceneCardSet? cards)
    {
        var rows = new JsonArray();
        if (cards is null) return rows;

        foreach (var group in cards.Triggers.Where(t => t.Operator is not null && t.IsRange)
                     .GroupBy(t => t.Key))
        {
            var first = group.First();
            if (first.Name.Length == 0) continue;
            var condOps = cards.ConditionsFor(first.Key)
                .Where(c => c.Operator is not null).Select(c => c.Operator!).Distinct().ToList();
            var ops = group.Select(t => t.Operator!).Distinct().ToList();
            foreach (var op in condOps) if (!ops.Contains(op)) ops.Add(op);
            var row = new JsonObject
            {
                ["name"] = first.Name,
                ["unit"] = first.Unit,
                ["range"] = new JsonArray(first.Min, first.Max, first.Step),
                ["operators"] = new JsonArray(ops.Select(o => (JsonNode?)o).ToArray()),
                ["as_condition"] = condOps.Count > 0,
                ["sustained"] = cards.ConditionsFor(first.Key).Any(c => c.Sustained),
            };
            rows.Add(row);
        }

        // 只有条件卡、没有触发卡的数值项也列出来（能当条件用）
        foreach (var group in cards.Conditions.Where(c => c.Operator is not null && c.IsRange)
                     .GroupBy(c => c.Key))
        {
            if (cards.Triggers.Any(t => t.Key == group.Key && t.Operator is not null)) continue;
            var first = group.First();
            var row = new JsonObject
            {
                ["name"] = first.Name,
                ["unit"] = first.Unit,
                ["range"] = new JsonArray(first.Min, first.Max, first.Step),
                ["operators"] = new JsonArray(group.Select(c => (JsonNode?)c.Operator).Distinct().ToArray()),
                ["as_condition"] = true,
                ["sustained"] = group.Any(c => c.Sustained),
            };
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>状态类触发条件压成短表：name / kind / values。开关只列 开、关。</summary>
    private static JsonArray BuildStateTriggerRows(IReadOnlyList<TriggerOption> options)
    {
        var rows = new JsonArray();
        foreach (var o in options.Where(o => o.Axis == TriggerAxis.Property))
        {
            var prop = o.Prop!;
            var row = new JsonObject
            {
                ["name"] = o.Title,
                ["kind"] = prop.IsBool ? "开关" : "枚举",
            };
            row["values"] = prop.IsBool
                ? new JsonArray("开", "关")
                : new JsonArray(prop.Options.Take(12).Select(x => (JsonNode?)x.Label).ToArray());
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>事件类触发条件压成短表：name + 可选的 filters（出参名与可选值）。</summary>
    private static JsonArray BuildEventTriggerRows(IReadOnlyList<TriggerOption> options)
    {
        var rows = new JsonArray();
        foreach (var o in options.Where(o => o.Axis == TriggerAxis.Event))
        {
            var row = new JsonObject { ["name"] = o.Title };
            if (o.Args.Count > 0)
            {
                var filters = new JsonArray();
                foreach (var arg in o.Args)
                {
                    var filter = new JsonObject { ["name"] = arg.Name };
                    filter["options"] = arg.IsBool
                        ? new JsonArray("是", "否")
                        : new JsonArray(arg.Options.Take(12).Select(x => (JsonNode?)x.Label).ToArray());
                    filters.Add(filter);
                }
                row["filters"] = filters;
            }
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>
    /// 把 trigger{kind:device/state/property} 翻成一条触发源：
    /// 给了 property 走状态触发（开关 / 枚举属性变为某值），给了 event 走事件触发（可带 filters 筛选）。
    /// 设备实际有什么就用什么；设备没有事件时明确告诉模型它有哪些状态可用、该怎么写。
    /// </summary>
    private static async Task<(JsonObject? Node, string? Text, string? Error)> BuildDeviceTriggerAsync(
        JsonObject trigger, AiToolContext ctx, MijiaClient client)
    {
        var deviceName = ReadString(trigger, "device");
        if (deviceName.Length == 0) return (null, null, "device 触发要给 device（哪台设备）");

        var matches = ResolveDevices(ctx.Snapshot.Devices, deviceName, ctx.UserText);
        if (matches.Count != 1)
            return (null, null, matches.Count == 0
                ? $"没找到设备「{deviceName}」"
                : $"「{deviceName}」匹配到 {matches.Count} 台，名字要更具体");

        var device = matches[0];
        var options = await SceneTriggerCatalog.BuildOptionsAsync(client, device).ConfigureAwait(false);
        if (options.Count == 0)
            return (null, null, $"读不到 {device.Name} 的规格，或它没有可用作自动化触发条件的项，换一台或改用 kind=time 定时触发");

        var states = options.Where(o => o.Axis == TriggerAxis.Property).ToList();
        var events = options.Where(o => o.Axis == TriggerAxis.Event).ToList();

        var propName = ReadString(trigger, "property");
        if (propName.Length == 0) propName = ReadString(trigger, "state");
        if (propName.Length == 0 && trigger["prop"] is JsonValue pv && pv.TryGetValue<string>(out var ps)) propName = ps.Trim();
        var evtName = ReadString(trigger, "event");

        SceneCardSet? cards = null;
        try { cards = await SceneCardCatalog.TryGetAsync(client, device, ctx.Snapshot.HomeId).ConfigureAwait(false); }
        catch { }

        // 数值阈值触发（温度高于 28℃ 等）：只在设备有米家官方数值卡时可用，走真实 card 的 sc_id / 比较符
        if (propName.Length > 0)
        {
            DeviceSpec? spec = null;
            try { spec = await DeviceSpecService.GetAsync(client, device).ConfigureAwait(false); }
            catch { }
            var opRaw = ReadString(trigger, "op");
            if (opRaw.Length == 0) opRaw = ReadString(trigger, "operator");
            if (opRaw.Length == 0) opRaw = ReadString(trigger, "comparison");
            var hasOp = opRaw.Length > 0;
            // get_device_triggers 的 numbers 给的是米家卡片名（如「高于指定温度」）：
            // 先用卡片名+比较符反查 sc 卡对应的规格属性（温度 4.7），再退回按属性名找
            var cardKey = ResolveNumericCardKey(cards, propName, SceneTriggerCatalog.NormalizeOperator(opRaw));
            var numericProp = spec is null
                ? null
                : (cardKey is null ? null : FindPropByCardKey(spec, cardKey)) ?? FindNumericProp(spec, propName);
            var rawValue = trigger["value"];
            var looksNumeric = hasOp || rawValue is JsonArray
                               || (rawValue is JsonValue rv && (rv.TryGetValue<double>(out _) || rv.TryGetValue<int>(out _)));
            if (numericProp is not null && looksNumeric)
                return await BuildNumericTriggerAsync(device, numericProp, trigger, cards).ConfigureAwait(false);
        }

        if (propName.Length > 0)
        {
            if (states.Count == 0)
                return (null, null,
                    $"{device.Name} 没有能按状态触发的条件（可用的是：{DescribeTriggerCapabilities(events, states)}），"
                    + "数值阈值需要米家官方数值卡片，先调 get_device_triggers 看 numbers 里有没有。"
                    + (events.Count > 0 ? $"改用事件触发：{EventTriggerHint(device, events[0].Title)}" : ""));
            return BuildStateTriggerNode(device, states, propName, trigger["value"], cards?.FindTrigger(KeyOfState(states, propName)));
        }

        if (evtName.Length == 0)
            return (null, null, $"{device.Name} 没说触发什么；它可用的触发条件：{DescribeTriggerCapabilities(events, states)}");

        if (events.Count == 0)
        {
            var hint = states.Count > 0
                ? $"它是按状态触发的设备，改用状态触发：{StateTriggerHint(device, states[0].Title)}（可选状态：{DescribeStates(states)}）"
                : "换一台设备或改用 kind=time 定时触发";
            return (null, null, $"{device.Name} 没有能用的事件触发。{hint}");
        }

        var evtKey = events.FirstOrDefault(o => Clean(o.Title) == Clean(evtName))?.Key
                     ?? events.FirstOrDefault(o => Contains(o.Title, evtName) || Contains(evtName, o.Title))?.Key;
        return BuildEventTriggerNode(device, options, events, evtName, trigger,
            cards is not null && evtKey is not null ? cards.FindTrigger(evtKey) : null);
    }

    private static string? KeyOfState(List<TriggerOption> states, string propName)
    {
        var key = Clean(propName);
        var option = states.FirstOrDefault(o => Clean(o.Title) == key || (o.Prop is { } p && Clean(p.Desc) == key))
                     ?? states.FirstOrDefault(o => Contains(o.Title, propName) || (o.Prop is { } p && Contains(p.Desc, propName)));
        return option?.Key;
    }

    /// <summary>在规格里找可做数值比较的属性（可读、数值、不是枚举/文本）。</summary>
    internal static SpecPropertyDef? FindNumericProp(DeviceSpec spec, string query)
    {
        var key = Clean(query);
        var candidates = spec.Properties.Where(p => p.IsNumeric && p.Options.Count == 0).ToList();
        return candidates.FirstOrDefault(p => Clean(p.Desc) == key || Clean(p.Name) == key)
               ?? candidates.FirstOrDefault(p => Contains(p.Desc, query) || Contains(p.Name, query));
    }

    /// <summary>
    /// 用米家卡片名（如「高于指定温度」「低于指定湿度」）反查它对应的 property 键（prop.4.7）。
    /// 同一属性有 &lt; 和 &gt; 两张卡时优先取比较符与 op 一致的那张；名字对不上就按 op 取。
    /// </summary>
    internal static string? ResolveNumericCardKey(SceneCardSet? cards, string query, string? op = null)
    {
        if (cards is null) return null;
        var key = Clean(query);
        if (key.Length == 0) return null;

        var hits = new List<(string CardKey, string Name, string Op)>();
        foreach (var t in cards.Triggers)
            if (t.Operator is not null && t.Name.Length > 0) hits.Add((t.Key, t.Name, t.Operator));
        foreach (var c in cards.Conditions)
        {
            if (c.Operator is null) continue;
            if (c.Name.Length > 0) hits.Add((c.Key, c.Name, c.Operator));
            if (c.WireName.Length > 0) hits.Add((c.Key, c.WireName, c.Operator));
        }

        bool IsHit(string name)
        {
            var clean = Clean(name);
            if (clean.Length == 0) return false;
            var lead = clean.Split('·')[0].Trim();
            if (clean == key || lead == key) return true;
            return key.Length >= 2 && clean.Contains(key, StringComparison.Ordinal);
        }

        var matched = hits.Where(h => IsHit(h.Name)).ToList();
        if (matched.Count == 0) return null;
        if (!string.IsNullOrEmpty(op))
        {
            var opHit = matched.FirstOrDefault(h => h.Op == op);
            if (opHit.CardKey is not null) return opHit.CardKey;
        }
        return matched[0].CardKey;
    }

    /// <summary>卡片键 prop.&lt;siid&gt;.&lt;piid&gt; → 规格里的属性定义。</summary>
    internal static SpecPropertyDef? FindPropByCardKey(DeviceSpec spec, string cardKey)
    {
        var body = cardKey.StartsWith("prop.", StringComparison.Ordinal) ? cardKey[5..] : cardKey;
        var parts = body.Split('.');
        if (parts.Length < 2 || !int.TryParse(parts[0], out var siid) || !int.TryParse(parts[1], out var piid)) return null;
        return spec.Properties.FirstOrDefault(p => p.Siid == siid && p.Piid == piid);
    }

    private static async Task<(JsonObject? Node, string? Text, string? Error)> BuildNumericTriggerAsync(
        MijiaDevice device, SpecPropertyDef prop, JsonObject trigger, SceneCardSet? cards)
    {
        var opRaw = ReadString(trigger, "op");
        if (opRaw.Length == 0) opRaw = ReadString(trigger, "operator");
        if (opRaw.Length == 0) opRaw = ReadString(trigger, "comparison");
        var op = SceneTriggerCatalog.NormalizeOperator(opRaw);
        var propLabel = string.IsNullOrWhiteSpace(prop.Desc) ? prop.Name : prop.Desc;

        if (cards is null)
            return (null, null, $"米家没有给 {device.Name} 下发场景卡片目录，暂时不能按「{propLabel}」的数值触发");

        var key = $"prop.{prop.Siid}.{prop.Piid}";
        var all = cards.Triggers.Where(t => t.Key == key && t.Operator is not null).ToList();
        if (all.Count == 0)
            return (null, null, $"{device.Name} 的官方卡片里没有「{propLabel}」的数值触发（可用：{DescribeTriggerCapabilities(cards) ?? "无"}）");

        var ops = all.Select(t => t.Operator!).Distinct().OrderBy(o => o).ToList();
        if (op is not (">" or "<" or "="))
        {
            return (null, null, $"{device.Name} · {propLabel} 按数值触发要给 op（可用：{string.Join(" / ", ops)}）和 value（数值）");
        }
        var card = all.FirstOrDefault(t => t.Operator == op);
        if (card is null)
            return (null, null, $"{device.Name} · {propLabel} 不支持 op「{op}」，可用：{string.Join(" / ", ops)}");
        if (!TryReadNumber(trigger["value"], out var value))
            return (null, null, $"{device.Name} · {propLabel}：value 要给数值（范围 {SceneTriggerCatalog.FormatNumber(card.Min)}–{SceneTriggerCatalog.FormatNumber(card.Max)}{SceneTriggerCatalog.UnitText(card.Unit)}）");

        var node = SceneTriggerCatalog.BuildRangeTriggerNode(device, card, op, value, 1, out var error);
        if (node is null) return (null, null, $"{device.Name} · {propLabel}：{error}");

        var text = $"{device.Name} · {propLabel}{SceneTriggerCatalog.ComparisonText(op)}{SceneTriggerCatalog.FormatNumber(value)}{SceneTriggerCatalog.UnitText(card.Unit)}";
        return (node, text, null);
    }

    private static string? DescribeTriggerCapabilities(SceneCardSet cards)
    {
        var parts = new List<string>();
        if (cards.Conditions.Count > 0)
            parts.Add("条件 " + string.Join("、", cards.Conditions.Select(c => c.Name).Distinct().Take(8)));
        if (cards.Triggers.Count > 0)
            parts.Add("触发 " + string.Join("、", cards.Triggers.Select(c => c.Name).Distinct().Take(8)));
        return parts.Count == 0 ? null : string.Join("；", parts);
    }

    private static bool TryReadNumber(JsonNode? raw, out double value)
    {
        value = 0;
        if (raw is not JsonValue v) return false;
        if (v.TryGetValue<double>(out value)) return !double.IsNaN(value) && !double.IsInfinity(value);
        if (v.TryGetValue<int>(out var i)) { value = i; return true; }
        if (v.TryGetValue<long>(out var l)) { value = l; return true; }
        return v.TryGetValue<string>(out var s)
               && double.TryParse(s, System.Globalization.NumberStyles.Float,
                   System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    /// <summary>状态触发：设备的状态属性 + 取值 → prop.&lt;siid&gt;.&lt;piid&gt; 触发源。</summary>
    internal static (JsonObject? Node, string? Text, string? Error) BuildStateTriggerNode(
        MijiaDevice device, List<TriggerOption> states, string propName, JsonNode? rawValue, SceneTriggerCard? card = null)
    {
        var key = Clean(propName);
        var exact = states.Where(o => Clean(o.Title) == key || (o.Prop is { } p && Clean(p.Desc) == key)).ToList();
        var matched = exact.Count > 0
            ? exact
            : states.Where(o => Contains(o.Title, propName) || (o.Prop is { } p && Contains(p.Desc, propName))).ToList();
        if (matched.Count == 0)
            return (null, null, $"{device.Name} 没有状态「{propName}」，可选状态：{DescribeStates(states)}");
        if (matched.Count > 1)
            return (null, null, $"{device.Name} 有多个状态匹配「{propName}」：{string.Join("、", matched.Select(o => o.Title))}，property 要写明是哪一个");

        var option = matched[0];
        var prop = option.Prop!;
        TriggerArgGroup group;
        string valueLabel;

        if (prop.IsBool)
        {
            if (!TryParseBoolish(rawValue, out var flag))
                return (null, null, $"{device.Name} · {option.Title}：value 要传 开 或 关（如 value:\"开\"）");
            valueLabel = flag ? "开" : "关";
            group = TriggerArgGroup.Create(new TriggerArgSpec { Piid = prop.Piid, Name = prop.Desc, IsBool = true }, flag);
        }
        else if (prop.Options.Count > 0)
        {
            var (value, label, error) = ParseTriggerOption(prop, rawValue);
            if (error is not null) return (null, null, $"{device.Name} · {option.Title}：{error}");
            valueLabel = label;
            group = TriggerArgGroup.Create(new TriggerArgSpec { Piid = prop.Piid, Name = prop.Desc, Options = prop.Options }, value);
        }
        else
        {
            return (null, null, $"{device.Name} · {option.Title} 不是开关或档位状态，不能按状态触发");
        }

        var node = SceneTriggerCatalog.BuildNode(device, option, new[] { group }, 1, card);
        return (node, $"{device.Name} · {option.Title}变为{valueLabel}", null);
    }

    /// <summary>事件触发：设备事件 + 可选出参筛选 → event.&lt;siid&gt;.&lt;eiid&gt; 触发源。</summary>
    internal static (JsonObject? Node, string? Text, string? Error) BuildEventTriggerNode(
        MijiaDevice device, List<TriggerOption> options, List<TriggerOption> events, string evtName, JsonObject trigger,
        SceneTriggerCard? card = null)
    {
        var option = events.FirstOrDefault(o => Clean(o.Title) == Clean(evtName))
                     ?? events.FirstOrDefault(o => Contains(o.Title, evtName) || Contains(evtName, o.Title));
        if (option is null)
        {
            var states = options.Where(o => o.Axis == TriggerAxis.Property).ToList();
            var stateHint = states.Count > 0
                ? $"；也可以按状态触发：{StateTriggerHint(device, states[0].Title)}（可选状态：{DescribeStates(states)}）"
                : "";
            return (null, null, $"{device.Name} 没有「{evtName}」这个事件，可选事件：{DescribeEvents(events)}{stateHint}");
        }

        var filterNode = trigger["filters"];
        var unknown = FindUnknownFilter(filterNode, option.Args);
        if (unknown is not null)
            return (null, null, option.Args.Count == 0
                ? $"{device.Name} · {option.Title} 没有可筛选的参数，去掉 filters 就行"
                : $"{device.Name} · {option.Title} 没有「{unknown}」这个筛选参数，可选筛选：{string.Join("、", option.Args.Select(a => a.Name))}");

        var groups = new List<TriggerArgGroup>();
        foreach (var arg in option.Args)
        {
            object? picked = null;
            if (TryGetFilterValue(filterNode, arg.Name, out var rawFilter))
            {
                if (arg.IsBool)
                {
                    if (!TryParseBoolish(rawFilter, out var flag))
                        return (null, null, $"{device.Name} · {option.Title} · {arg.Name}：筛选值要传 是 或 否（true / false）");
                    picked = flag;
                }
                else
                {
                    var (value, _, error) = ParseTriggerOption(arg.Options, rawFilter, "筛选值");
                    if (error is not null) return (null, null, $"{device.Name} · {option.Title} · {arg.Name}：{error}");
                    picked = value;
                }
            }
            groups.Add(TriggerArgGroup.Create(arg, picked));
        }

        var node = SceneTriggerCatalog.BuildNode(device, option, groups, 1, card is not null && card.Key == option.Key ? card : null);
        var pickedTexts = groups.Where(g => g.Value != null).Select(g => g.Summary).ToList();
        var text = pickedTexts.Count == 0
            ? $"{device.Name} · {option.Title}"
            : $"{device.Name} · {option.Title}（{string.Join(" · ", pickedTexts)}）";
        return (node, text, null);
    }

    /// <summary>开关值：true / false、开 / 关、是 / 否、1 / 0 都认。</summary>
    private static bool TryParseBoolish(JsonNode? raw, out bool value)
    {
        value = false;
        if (raw is not JsonValue v) return false;
        if (v.TryGetValue<bool>(out var b)) { value = b; return true; }
        if (v.TryGetValue<double>(out var d))
        {
            if (Math.Abs(d) < 0.0001) { value = false; return true; }
            if (Math.Abs(d - 1) < 0.0001) { value = true; return true; }
            return false;
        }
        if (v.TryGetValue<string>(out var text))
        {
            switch (text.Trim().ToLowerInvariant())
            {
                case "开" or "打开" or "开启" or "是" or "true" or "on" or "1": value = true; return true;
                case "关" or "关闭" or "否" or "false" or "off" or "0": value = false; return true;
            }
        }
        return false;
    }

    private static (int Value, string Label, string? Error) ParseTriggerOption(SpecPropertyDef prop, JsonNode? raw)
        => ParseTriggerOption(prop.Options, raw, "value");

    /// <summary>枚举 / 档位值：数值匹配 Value，文字按选项名（完全 → 包含）匹配。</summary>
    private static (int Value, string Label, string? Error) ParseTriggerOption(
        IReadOnlyList<SpecOptionDef> options, JsonNode? raw, string field)
    {
        var choices = "可选：" + string.Join("、", options.Take(12).Select(o => o.Label));
        if (raw is null) return (0, "", $"缺少 {field}（{choices}）");
        if (raw is JsonValue nv && nv.TryGetValue<double>(out var num))
        {
            var hit = options.FirstOrDefault(o => Math.Abs(o.Value - num) < 0.001);
            if (hit is not null) return (hit.Value, hit.Label, null);
        }
        if (raw is JsonValue sv && sv.TryGetValue<string>(out var label) && label.Trim().Length > 0)
        {
            var key = Clean(label);
            var hit = options.FirstOrDefault(o => Clean(o.Label) == key)
                      ?? options.FirstOrDefault(o => Contains(o.Label, label) || Contains(label, o.Label));
            if (hit is not null) return (hit.Value, hit.Label, null);
        }
        return (0, "", $"{field} 不对，{choices}");
    }

    /// <summary>filters 支持 {"参数名":值} 对象，也认 [{"name":…,"value":…}] 数组。</summary>
    private static bool TryGetFilterValue(JsonNode? filters, string argName, out JsonNode? value)
    {
        value = null;
        var key = Clean(argName);
        if (filters is JsonObject obj)
        {
            foreach (var kv in obj)
            {
                if (Clean(kv.Key) == key || Contains(kv.Key, argName) || Contains(argName, kv.Key))
                {
                    value = kv.Value;
                    return value is not null;
                }
            }
            return false;
        }
        if (filters is JsonArray arr)
        {
            foreach (var item in arr.OfType<JsonObject>())
            {
                var name = item["name"]?.ToString() ?? "";
                if (name.Length == 0 || !(Clean(name) == key || Contains(name, argName) || Contains(argName, name))) continue;
                value = item["value"];
                return value is not null;
            }
        }
        return false;
    }

    /// <summary>筛选里有没有这个事件不认识的参数名；没有返回 null。</summary>
    private static string? FindUnknownFilter(JsonNode? filters, IReadOnlyList<TriggerArgSpec> args)
    {
        IEnumerable<string> keys = filters switch
        {
            JsonObject obj => obj.Select(kv => kv.Key),
            JsonArray arr => arr.OfType<JsonObject>().Select(o => o["name"]?.ToString() ?? ""),
            _ => Enumerable.Empty<string>(),
        };
        foreach (var key in keys)
        {
            if (key.Length == 0) continue;
            if (args.Any(a => Clean(a.Name) == Clean(key) || Contains(a.Name, key) || Contains(key, a.Name))) continue;
            return key;
        }
        return null;
    }

    private static string DescribeStates(IEnumerable<TriggerOption> states)
    {
        var parts = states.Select(o =>
        {
            var prop = o.Prop!;
            var values = prop.IsBool ? "开/关" : string.Join("/", prop.Options.Take(6).Select(x => x.Label));
            return values.Length == 0 ? o.Title : $"{o.Title}（{values}）";
        }).ToList();
        return parts.Count == 0 ? "无" : string.Join("、", parts);
    }

    private static string DescribeEvents(IEnumerable<TriggerOption> events)
    {
        var parts = events.Select(o => o.Title).Where(t => t.Length > 0).ToList();
        return parts.Count == 0 ? "无" : string.Join("、", parts);
    }

    /// <summary>设备实际能用的触发条件：状态有哪些、事件有哪些，出错时一并告诉模型。</summary>
    internal static string DescribeTriggerCapabilities(IReadOnlyList<TriggerOption> options)
        => DescribeTriggerCapabilities(
            options.Where(o => o.Axis == TriggerAxis.Event).ToList(),
            options.Where(o => o.Axis == TriggerAxis.Property).ToList());

    private static string DescribeTriggerCapabilities(List<TriggerOption> events, List<TriggerOption> states)
    {
        var parts = new List<string>();
        if (states.Count > 0) parts.Add("状态 " + DescribeStates(states));
        if (events.Count > 0) parts.Add("事件 " + DescribeEvents(events));
        return parts.Count == 0 ? "无" : string.Join("；", parts);
    }

    private static string StateTriggerHint(MijiaDevice device, string stateName)
        => $"trigger {{kind:\"device\", device:\"{device.Name}\", property:\"{stateName}\", value:...}}";

    private static string EventTriggerHint(MijiaDevice device, string eventName)
        => $"trigger {{kind:\"device\", device:\"{device.Name}\", event:\"{eventName}\"}}";

    // ===================================================================
    // 状态条件（conditions）：数值比较（温度高于 28℃ / 湿度区间 / 持续 N 秒）走米家官方条件卡；
    // 开关、枚举这类固定值条件沿用规格，有官方卡片时用卡片的真实 sc_id。
    // ===================================================================

    /// <summary>把一条 condition 翻成 scene_condition.conditions 里的节点（AI 自动化 / 修改自动化共用）。</summary>
    internal static async Task<(JsonObject? Node, string? Text, string? Error)> BuildConditionNodeAsync(
        JsonObject cond, AiToolContext ctx, MijiaClient client, int order)
    {
        var deviceName = ReadString(cond, "device");
        if (deviceName.Length == 0) return (null, null, "条件缺少 device（哪台设备）");

        var matches = ResolveDevices(ctx.Snapshot.Devices, deviceName, ctx.UserText);
        if (matches.Count != 1)
            return (null, null, matches.Count == 0
                ? $"没找到设备「{deviceName}」"
                : $"「{deviceName}」匹配到 {matches.Count} 台，名字要更具体");
        var device = matches[0];
        if (device.IsLockLike)
            return (null, null, $"{device.Name} 是门锁，AI 不会把它写进自动化条件里");

        DeviceSpec? spec;
        try { spec = await DeviceSpecService.GetAsync(client, device).ConfigureAwait(false); }
        catch (Exception ex) { return (null, null, $"读不到 {device.Name} 的规格：{ex.Message}"); }
        if (spec is null) return (null, null, $"读不到 {device.Name} 的规格");

        var propName = ReadString(cond, "property");
        if (propName.Length == 0) propName = ReadString(cond, "state");
        if (propName.Length == 0) return (null, null, "条件缺少 property（要判断设备的哪一项，如 温度、开关、门磁）");

        SceneCardSet? cards = null;
        try { cards = await SceneCardCatalog.TryGetAsync(client, device, ctx.Snapshot.HomeId).ConfigureAwait(false); }
        catch { }

        var opRaw = ReadString(cond, "op");
        if (opRaw.Length == 0) opRaw = ReadString(cond, "operator");
        if (opRaw.Length == 0) opRaw = ReadString(cond, "comparison");
        var op = SceneTriggerCatalog.NormalizeOperator(opRaw);

        // 米家卡片名（「高于指定温度」）反查规格属性，再用规格属性名/开关/档位名匹配
        var cardKey = op is ">" or "<" or "=" or "in" ? ResolveNumericCardKey(cards, propName, op) : null;
        var prop = (cardKey is null ? null : FindPropByCardKey(spec, cardKey)) ?? FindConditionProp(spec, propName);
        if (prop is null)
        {
            var candidates = spec.Properties.Where(p => p.Readable)
                .Select(p => string.IsNullOrWhiteSpace(p.Desc) ? p.Name : p.Desc).Distinct().Take(12);
            return (null, null, $"{device.Name} 没有「{propName}」这个状态，可选：{string.Join("、", candidates)}");
        }
        var propLabel = string.IsNullOrWhiteSpace(prop.Desc) ? prop.Name : prop.Desc;

        var duration = 0;
        var durationRaw = cond["duration"] ?? cond["duration_seconds"];
        if (durationRaw is not null)
        {
            if (!TryReadNumber(durationRaw, out var d) || d < 0 || d > 86400 || Math.Abs(d - Math.Round(d)) > 0.001)
                return (null, null, $"{device.Name} · {propLabel}：duration 要是 0–86400 的整数秒");
            duration = (int)Math.Round(d);
        }

        var key = $"prop.{prop.Siid}.{prop.Piid}";

        if (op is ">" or "<" or "=" or "in")
        {
            if (cards is null)
                return (null, null, $"米家没有给 {device.Name} 下发场景卡片目录，暂时不能按「{propLabel}」的数值做条件");

            var card = cards.ConditionsFor(key, op).FirstOrDefault() ?? FromTriggerCard(cards.FindTrigger(key, op));
            if (card is null || card.Operator is null)
            {
                var allOps = cards.ConditionsFor(key).Where(c => c.Operator is not null).Select(c => c.Operator!)
                    .Concat(cards.Triggers.Where(t => t.Key == key && t.Operator is not null).Select(t => t.Operator!))
                    .Distinct().OrderBy(o => o).ToList();
                var hint = allOps.Count == 0
                    ? $"{device.Name} 的官方卡片里没有「{propLabel}」的数值条件，只能按开关 / 档位判断"
                    : $"{device.Name} · {propLabel} 不支持「{SceneTriggerCatalog.ComparisonText(op)}」，可用：{string.Join(" / ", allOps.Select(o => o + "(" + SceneTriggerCatalog.ComparisonText(o) + ")"))}";
                return (null, null, hint);
            }

            double? value = null, low = null, high = null;
            if (op == "in")
            {
                if (cond["value"] is JsonArray arr && arr.Count == 2
                    && TryReadNumber(arr[0], out var lo) && TryReadNumber(arr[1], out var hi))
                {
                    low = lo; high = hi;
                }
                else if (cond["value"] is JsonObject bounds
                         && TryReadNumber(bounds["min"], out var bmin) && TryReadNumber(bounds["max"], out var bmax))
                {
                    low = bmin; high = bmax;
                }
                else
                {
                    return (null, null, $"{device.Name} · {propLabel}：区间条件要给 value:[下界, 上界]，如 [20,28]（范围 {SceneTriggerCatalog.FormatNumber(card.Min)}–{SceneTriggerCatalog.FormatNumber(card.Max)}{SceneTriggerCatalog.UnitText(card.Unit)}）");
                }
            }
            else if (!TryReadNumber(cond["value"], out var number))
            {
                return (null, null, $"{device.Name} · {propLabel}：conditions 里的 value 要给数值（范围 {SceneTriggerCatalog.FormatNumber(card.Min)}–{SceneTriggerCatalog.FormatNumber(card.Max)}{SceneTriggerCatalog.UnitText(card.Unit)}）");
            }
            else value = number;

            var node = SceneTriggerCatalog.BuildRangeConditionNode(
                device, card, op, value, low, high, duration, order, out var error);
            if (node is null) return (null, null, $"{device.Name} · {propLabel}：{error}");

            var threshold = op == "in"
                ? $"{SceneTriggerCatalog.FormatNumber(low!.Value)}–{SceneTriggerCatalog.FormatNumber(high!.Value)}{SceneTriggerCatalog.UnitText(card.Unit)}"
                : $"{SceneTriggerCatalog.FormatNumber(value!.Value)}{SceneTriggerCatalog.UnitText(card.Unit)}";
            var text = $"{device.Name} {propLabel}{SceneTriggerCatalog.ComparisonText(op)}{threshold}"
                       + (duration > 0 ? $"并持续 {duration} 秒" : "");
            return (node, text, null);
        }

        // 固定值条件：开关 / 枚举 / 数值等值
        object? fixedValue;
        string fixedLabel;
        if (prop.IsBool)
        {
            if (!TryParseBoolish(cond["value"], out var flag))
                return (null, null, $"{device.Name} · {propLabel}：value 要传 true / false（开 / 关）");
            fixedValue = flag;
            fixedLabel = flag ? "开" : "关";
        }
        else if (prop.Options.Count > 0)
        {
            var (choice, label, error) = ParseTriggerOption(prop, cond["value"]);
            if (error is not null) return (null, null, $"{device.Name} · {propLabel}：{error}");
            fixedValue = choice;
            fixedLabel = label;
        }
        else if (TryReadNumber(cond["value"], out var numValue))
        {
            // 没写 op 但给了数值：按等值比较，需要卡片
            var eqCard = cards?.ConditionsFor(key, "=").FirstOrDefault();
            if (eqCard is null)
                return (null, null, $"{device.Name} · {propLabel} 是数值项，要做数值条件要给 op（> / < / = / in）和 value，且需要米家数值卡片支持");
            var eqNode = SceneTriggerCatalog.BuildRangeConditionNode(device, eqCard, "=", numValue, null, null, duration, order, out var eqErr);
            if (eqNode is null) return (null, null, $"{device.Name} · {propLabel}：{eqErr}");
            var unit = eqCard.Unit;
            return (eqNode, $"{device.Name} {propLabel}等于{SceneTriggerCatalog.FormatNumber(numValue)}{unit}"
                            + (duration > 0 ? $"并持续 {duration} 秒" : ""), null);
        }
        else
        {
            return (null, null, $"{device.Name} · {propLabel}：value 不对，开关传 true/false，档位传选项名，数值项要另给 op");
        }

        var fixedCard = cards?.ConditionsFor(key).FirstOrDefault(c => c.Operator is null);
        if (duration > 0 && (fixedCard is null || !fixedCard.Sustained))
            return (null, null, $"{device.Name} · {propLabel} 这张条件卡不支持持续时长（duration），去掉 duration 或换一项");
        if (duration > 0 && fixedCard is null)
            return (null, null, $"米家没有给 {device.Name} 的「{propLabel}」下发带持续时长的条件卡，去掉 duration 再试");

        var fixedNode = SceneTriggerCatalog.BuildFixedConditionNode(
            device, prop, fixedValue, order, fixedCard, duration);
        return (fixedNode, $"{device.Name} {propLabel}为{fixedLabel}" + (duration > 0 ? $"并持续 {duration} 秒" : ""), null);
    }

    private static SceneConditionCard? FromTriggerCard(SceneTriggerCard? card)
    {
        if (card is null || card.Operator is null) return null;
        return new SceneConditionCard
        {
            Name = card.Name,
            WireName = card.Name, Key = card.Key, ScId = card.ScId, Protocol = card.Protocol,
            Operation = card.Operation, Version = card.Version,
            OptionIds = (JsonArray)card.OptionIds.DeepClone(),
            Operator = card.Operator, IsRange = card.IsRange,
            ValueType = card.ValueType, Min = card.Min, Max = card.Max, Step = card.Step,
            Unit = card.Unit, Bound = card.Bound, Sustained = false
        };
    }

    /// <summary>条件里能引用的属性：可读的开关 / 枚举 / 数值都算（元信息类读数不进）。</summary>
    private static SpecPropertyDef? FindConditionProp(DeviceSpec spec, string query)
    {
        var key = Clean(query);
        var candidates = spec.Properties.Where(p => p.Readable).ToList();
        return candidates.FirstOrDefault(p => Clean(p.Desc) == key || Clean(p.Name) == key)
               ?? candidates.FirstOrDefault(p => Contains(p.Desc, query) || Contains(p.Name, query));
    }
}