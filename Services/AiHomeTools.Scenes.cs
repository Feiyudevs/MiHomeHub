// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// P2 的场景写入：新建手动场景 / 自动化、删除场景。
/// <para>
/// 和 P1 一样先结成本地计划：设备名、属性、取值、触发条件都在这边翻译成 siid/piid/cron，
/// 校验完再弹确认卡，用户点了才真正调 Edit 接口。语音指令不走自动化——
/// 米家的语音执行本来就是「场景名字 + 语音别名」，建一条同名手动场景，对小爱说名字就能跑。
/// </para>
/// </summary>
public static partial class AiHomeTools
{
    /// <summary>米家场景名的长度上限；再长在列表里也显示不全。</summary>
    private const int MaxSceneNameLength = 24;

    private static async Task<AiWritePlan> PlanSceneWriteAsync(
        AiToolCall call, JsonObject args, AiToolContext ctx, MijiaClient client)
    {
        switch (call.Name)
        {
            case "create_scene":
                return await PlanCreateSceneAsync(call, args, ctx, client, automation: false);
            case "create_automation":
                return await PlanCreateSceneAsync(call, args, ctx, client, automation: true);
            case "update_scene":
                return await PlanUpdateSceneAsync(call, args, ctx, client);
            default:
                return AiWritePlan.Fail(call, "场景", $"没有这个工具：{call.Name}");
        }
    }

    // ===== 新建 =====

    private static async Task<AiWritePlan> PlanCreateSceneAsync(
        AiToolCall call, JsonObject args, AiToolContext ctx, MijiaClient client, bool automation)
    {
        var kind = automation ? "自动化" : "手动场景";
        var name = ReadString(args, "name");
        if (name.Length == 0) return AiWritePlan.Fail(call, kind, "缺少 name（这条叫什么）");
        if (name.Length > MaxSceneNameLength)
            return AiWritePlan.Fail(call, $"{kind}「{name}」", $"名字太长，米家最多 {MaxSceneNameLength} 个字");

        if (ctx.Snapshot.Scenes.Any(s => Clean(s.Name) == Clean(name)))
            return AiWritePlan.Fail(call, $"{kind}「{name}」", "已经有同名的场景 / 自动化了，换个名字，或者先在列表里确认是不是要改现有的");

        var (actions, actionTexts, actionError) = await BuildActionNodesAsync(args["actions"] as JsonArray, ctx, client);
        if (actionError is not null) return AiWritePlan.Fail(call, $"{kind}「{name}」", actionError);

        // 用户这一句里点名了几台设备，actions 就必须每台都有动作：模型漏掉一台时拦下来让它补，别建半截场景
        var dropped = FindDroppedMentionedDevices(args["actions"] as JsonArray, ctx);
        if (dropped.Count > 0)
            return AiWritePlan.Fail(call, $"{kind}「{name}」",
                $"用户提到的「{string.Join("」「", dropped)}」没有出现在 actions 里。"
                + "被点名的每台设备都必须各有一条动作，一台都不能漏；先用 get_device_controls 查清可写属性，补全后再调用。");

        JsonObject? triggerNode = null;
        var triggerText = automation ? "" : "手动触发";
        if (automation)
        {
            var (node, text, error) = await BuildTriggerNodeAsync(args["trigger"] as JsonObject, ctx, client);
            if (error is not null) return AiWritePlan.Fail(call, $"自动化「{name}」", error);
            triggerNode = node;
            triggerText = text ?? "";
        }

        var title = $"{kind}「{name}」 · {string.Join("；", actionTexts)}";
        if (automation) title = $"{kind}「{name}」 · {triggerText} → {string.Join("；", actionTexts)}";

        return new AiWritePlan(call, title, null, async _ =>
        {
            try
            {
                var home = await ResolveHomeAsync(client, ctx.Snapshot.HomeId);
                var scene = SceneDraftFactory.CreateBlank(home, automation, name);
                if (scene.Raw is null) throw new Exception("空白骨架生成失败");

                if (triggerNode is not null && scene.Raw["scene_trigger"] is JsonObject triggerGroup)
                    triggerGroup["triggers"] = new JsonArray(triggerNode.DeepClone());

                if (scene.Raw["scene_action"] is not JsonObject actionGroup)
                    throw new Exception("空白骨架缺少 action 节点");
                var arr = new JsonArray();
                foreach (var node in actions) arr.Add(node.DeepClone());
                actionGroup["actions"] = arr;

                var enable = ReadBool(args, "enable") ?? true;
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
                var sceneId = await client.SaveSceneAsync(scene, body =>
                {
                    body["name"] = name;
                    body["enable"] = enable;
                    body["enable_push"] = false;
                    body["common_use"] = false;
                    body["create_time"] = now;
                    body["update_time"] = now;
                });

                // 列表刷新要回到 UI 线程，这里不能再 break 掉上下文
                if (ctx.Refresh is { } refresh) await refresh();

                var result = new JsonObject
                {
                    ["ok"] = true,
                    ["created"] = name,
                    ["kind"] = kind,
                    ["trigger"] = triggerText,
                    ["actions"] = new JsonArray(actionTexts.Select(t => (JsonNode?)t).ToArray()),
                    ["id"] = sceneId,
                };
                if (!automation)
                    result["hint"] = $"这是手动场景：对小爱说「{name}」就能执行，也能在首页直接点";
                return new AiToolResult(call.Id, call.Name, true, result.ToJsonString(Json));
            }
            catch (Exception ex)
            {
                return AiToolResult.Fail(call, $"{kind}「{name}」没建成：{ex.Message}");
            }
        });
    }

    /// <summary>
    /// 把 actions 数组翻成动作节点：默认改设备属性，另支持执行场景、播报、手机通知、延时。
    /// 出错就整体拒掉，别建出一条半截的场景。
    /// </summary>
    private static async Task<(List<JsonObject> Nodes, List<string> Texts, string? Error)> BuildActionNodesAsync(
        JsonArray? actions, AiToolContext ctx, MijiaClient client, int startOrder = 0)
    {
        var nodes = new List<JsonObject>();
        var texts = new List<string>();
        if (actions is null || actions.Count == 0) return ([], [], "actions 至少要有一项：这条要动哪些设备");
        if (actions.Count > MaxWritesPerRound)
            return ([], [], $"一条最多 {MaxWritesPerRound} 个动作，先拆成两条");

        var pendingDelay = 0;

        foreach (var item in actions)
        {
            if (item is not JsonObject action) return ([], [], "actions 里每一项都该是对象");

            var kind = ReadString(action, "kind").Trim().ToLowerInvariant();
            if (kind.Length == 0)
            {
                // 没写 kind 时按字段猜：给了 scene 是执行场景、text 是播报、seconds 是延时，其余当设备属性
                kind = action["scene"] is not null ? "run_scene"
                    : action["text"] is not null ? "tts"
                    : action["seconds"] is not null ? "delay"
                    : "prop";
            }

            if (kind == "delay")
            {
                var seconds = ReadNumber(action, "seconds");
                if (seconds is null or <= 0) return ([], [], "延时要给 seconds（等几秒，1–3600）");
                if (seconds > 3600) return ([], [], "延时最多 3600 秒（1 小时）");
                if (pendingDelay > 0) return ([], [], "连续两个延时没必要，合成一个就行");
                pendingDelay = (int)Math.Round(seconds.Value);
                continue;
            }

            if (nodes.Count >= MaxWritesPerRound)
                return ([], [], $"一条最多 {MaxWritesPerRound} 个动作，先拆成两条");

            var order = startOrder + nodes.Count + 1;
            JsonObject? node = null;
            string? text = null;

            switch (kind)
            {
                case "run_scene":
                {
                    var wanted = ReadString(action, "scene");
                    if (wanted.Length == 0) return ([], [], "执行场景要给 scene（场景名）");
                    var target = FindSceneByName(ctx.Snapshot.Scenes.Where(s => !s.IsAutomation), wanted);
                    if (target is null)
                    {
                        var names = ctx.Snapshot.Scenes.Where(s => !s.IsAutomation).Select(s => s.Name).Take(12).ToList();
                        return ([], [], names.Count == 0
                            ? "当前家庭还没有手动场景"
                            : $"没找到场景「{wanted}」，现有场景：{string.Join("、", names)}");
                    }
                    node = SceneDraftFactory.BuildRunSceneAction(target, order);
                    text = $"执行场景「{target.Name}」";
                    break;
                }

                case "tts":
                {
                    var spoken = ReadString(action, "text");
                    if (spoken.Length == 0) return ([], [], "播报要给 text（说什么）");
                    var (speaker, error) = ResolveActionDevice(ReadString(action, "device"), ctx);
                    if (error is not null) return ([], [], error);
                    node = SceneDraftFactory.BuildTtsAction(speaker!, spoken, order);
                    text = $"{speaker!.Name} 播报「{spoken}」";
                    break;
                }

                case "notify":
                {
                    var notifyTitle = ReadString(action, "title");
                    if (notifyTitle.Length == 0) return ([], [], "手机通知要给 title（通知标题）");
                    var desc = ReadString(action, "desc");
                    node = SceneDraftFactory.BuildNotifyAction(notifyTitle, desc.Length > 0 ? desc : notifyTitle, order);
                    text = $"手机通知「{notifyTitle}」";
                    break;
                }

                case "toggle":
                {
                    var (toggleNode, toggleText, toggleError) =
                        await BuildToggleNodeAsync(action, ctx, client, order).ConfigureAwait(false);
                    if (toggleError is not null) return ([], [], toggleError);
                    if (toggleNode is null) return ([], [], "切换动作生成失败");
                    node = toggleNode;
                    text = toggleText;
                    break;
                }

                default:
                {
                    var (device, error) = ResolveActionDevice(ReadString(action, "device"), ctx);
                    if (error is not null) return ([], [], error);
                    if (device!.IsLockLike)
                        return ([], [], $"{device.Name} 是门锁，AI 不代开、不代关，也不会把它写进场景里");

                    DeviceSpec? spec;
                    try { spec = await DeviceSpecService.GetAsync(client, device).ConfigureAwait(false); }
                    catch (Exception ex) { return ([], [], $"读不到 {device.Name} 的规格：{ex.Message}"); }
                    if (spec is null) return ([], [], $"读不到 {device.Name} 的规格，换一台或先在详情页刷一次");

                    var prop = FindWritableProp(spec, ReadString(action, "property"));
                    if (prop is null)
                        return ([], [], $"{device.Name} 没有可写的「{ReadString(action, "property")}」，先用 get_device_controls 看能写什么");

                    var propText = string.IsNullOrWhiteSpace(prop.Desc) ? prop.Name : prop.Desc;
                    if (IsToggleValue(action["value"]))
                    {
                        if (!prop.IsBool)
                            return ([], [], $"{device.Name} · {propText} 不是开关，不能切换，只能写具体值");

                        var toggle = FindToggleActionForProp(spec, prop);
                        if (toggle is null)
                            return ([], [], $"{device.Name} · {propText} 没有「切换」动作，场景里只能固定写成开或关");

                        node = SceneDraftFactory.BuildDeviceAction(device, toggle, order);
                        text = $"{device.Name} {propText} 切换（开→关 / 关→开）";
                        break;
                    }

                    var (value, valueText, valueError) = ConvertActionValue(prop, action["value"]);
                    if (valueError is not null) return ([], [], $"{device.Name} · {prop.Desc}：{valueError}");

                    var write = new JsonObject
                    {
                        ["did"] = string.IsNullOrEmpty(device.TargetDid) ? device.Did : device.TargetDid,
                        ["siid"] = prop.Siid,
                        ["piid"] = prop.Piid,
                        ["value"] = value,
                    };
                    node = SceneDraftFactory.BuildDevicePropAction(device, prop, write, order);
                    text = $"{device.Name} {propText} {valueText}";
                    break;
                }
            }

            if (node is null) return ([], [], "动作生成失败");

            if (pendingDelay > 0 && node["payload_json"] is JsonObject payload)
            {
                payload["delay_time"] = pendingDelay;
                text = $"延时 {pendingDelay} 秒后 {text}";
                pendingDelay = 0;
            }

            nodes.Add(node);
            texts.Add(text ?? "");
        }

        if (nodes.Count == 0) return ([], [], "actions 里只有延时，没有真正的动作");
        if (pendingDelay > 0) return ([], [], "最后一个延时后面没有动作，把它删掉或补一个动作");

        return (nodes, texts, null);
    }

    /// <summary>
    /// 单独一条「切换」动作：按设备名找到开关属性，再翻出规格里的 toggle 动作。
    /// 没有切换动作就直说，别悄悄退化成固定开 / 关。
    /// </summary>
    private static async Task<(JsonObject? Node, string? Text, string? Error)> BuildToggleNodeAsync(
        JsonObject action, AiToolContext ctx, MijiaClient client, int order)
    {
        var (device, error) = ResolveActionDevice(ReadString(action, "device"), ctx);
        if (error is not null) return (null, null, error);
        if (device!.IsLockLike)
            return (null, null, $"{device.Name} 是门锁，AI 不代开、不代关，也不会把它写进场景里");

        DeviceSpec? spec;
        try { spec = await DeviceSpecService.GetAsync(client, device).ConfigureAwait(false); }
        catch (Exception ex) { return (null, null, $"读不到 {device.Name} 的规格：{ex.Message}"); }
        if (spec is null) return (null, null, $"读不到 {device.Name} 的规格，换一台或先在详情页刷一次");

        var prop = FindWritableProp(spec, ReadString(action, "property"));
        if (prop is null || !prop.IsBool)
            return (null, null, $"{device.Name} 没有可切换的开关属性{(prop is null ? "" : $"「{prop.Desc}」")}");

        var toggle = FindToggleActionForProp(spec, prop);
        if (toggle is null)
            return (null, null, $"{device.Name} · {prop.Desc} 没有「切换」动作，场景里只能固定写成开或关");

        var node = SceneDraftFactory.BuildDeviceAction(device, toggle, order);
        return (node, $"{device.Name} {prop.Desc} 切换（开→关 / 关→开）", null);
    }

    /// <summary>动作里的设备名 → 唯一设备；重名或不存在都直接说清楚。</summary>
    private static (MijiaDevice? Device, string? Error) ResolveActionDevice(string deviceName, AiToolContext ctx)
    {
        if (deviceName.Length == 0) return (null, "动作缺少 device（设备名）");

        var matches = ResolveDevices(ctx.Snapshot.Devices, deviceName, ctx.UserText);
        if (matches.Count == 0)
            return (null, $"没找到设备「{deviceName}」，先用 list_devices 看看设备名");
        if (matches.Count > 1)
            return (null, $"「{deviceName}」匹配到 {matches.Count} 台：{string.Join("、", matches.Select(DeviceLabel))}，名字要更具体");
        return (matches[0], null);
    }

    /// <summary>
    /// 用户这句话里点名的设备，actions 里有没有漏掉。
    /// 设备名（或「房间+设备名」）出现在用户原话里、却没有被任何一条动作覆盖时，返回这些设备。
    /// 同义叫法（顶灯 ↔ 吸顶灯）也认。
    /// </summary>
    internal static List<string> FindDroppedMentionedDevices(JsonArray? actions, AiToolContext ctx)
    {
        var dropped = new List<string>();
        var text = Clean(ctx.UserText);
        if (text.Length == 0) return dropped;

        var aliasText = CanonicalAlias(ctx.UserText);
        var covered = new HashSet<MijiaDevice>();
        if (actions is not null)
        {
            foreach (var item in actions.OfType<JsonObject>())
            {
                var deviceName = ReadString(item, "device");
                if (deviceName.Length == 0) continue;
                foreach (var match in ResolveDevices(ctx.Snapshot.Devices, deviceName, ctx.UserText)) covered.Add(match);
            }
        }

        foreach (var device in ctx.Snapshot.Devices)
        {
            if (device.IsLockLike || device.IsGroup || device.IsSplitChild || device.IsChannelCard) continue;
            var name = Clean(device.Name);
            var room = Clean(device.RoomName);
            var full = room + name;
            // 设备名自带房间前缀时（如「书房吸顶灯」），再去掉前缀看裸灯名「吸顶灯」+
            // 用户原话里得同时提到这个房间，避免「书房吸顶灯」和「客厅吸顶灯」互相误伤
            var bare = room.Length > 0 && name.StartsWith(room, StringComparison.Ordinal) && name.Length > room.Length
                ? name[room.Length..]
                : name;
            var roomCanonical = CanonicalAlias(room);
            var roomMentioned = room.Length == 0
                                || text.Contains(room, StringComparison.Ordinal)
                                || (roomCanonical.Length > 0 && aliasText.Contains(roomCanonical, StringComparison.Ordinal));

            var mentioned = (name.Length >= 2 && text.Contains(name, StringComparison.Ordinal))
                            || (full.Length >= 2 && text.Contains(full, StringComparison.Ordinal))
                            || (bare.Length >= 2 && roomMentioned && text.Contains(bare, StringComparison.Ordinal));
            if (!mentioned)
            {
                var aliasBare = CanonicalAlias(bare);
                mentioned = (aliasBare.Length >= 2 && aliasText.Contains(aliasBare, StringComparison.Ordinal) && roomMentioned)
                            || (CanonicalAlias(name).Length >= 2 && aliasText.Contains(CanonicalAlias(name), StringComparison.Ordinal))
                            || (CanonicalAlias(full).Length >= 2 && aliasText.Contains(CanonicalAlias(full), StringComparison.Ordinal));
            }
            if (!mentioned) continue;
            if (!covered.Contains(device)) dropped.Add(DeviceLabel(device));
        }

        return dropped;
    }

    /// <summary>按名字找场景：完全同名 → 包含。</summary>
    private static MijiaScene? FindSceneByName(IEnumerable<MijiaScene> scenes, string name)
    {
        var list = scenes.ToList();
        var key = Clean(name);
        return list.FirstOrDefault(s => Clean(s.Name) == key)
               ?? list.FirstOrDefault(s => Contains(s.Name, name) || Contains(name, s.Name));
    }

    /// <summary>数一条场景里已有的动作数（追加时用来算 order）。</summary>
    private static int CountActions(JsonObject raw) =>
        raw["scene_action"] is JsonObject group && group["actions"] is JsonArray array ? array.Count : 0;

    /// <summary>按名字找可写属性：完全同名 → 包含 → 只读属性兜底（有些规格漏标 writable）。</summary>
    private static SpecPropertyDef? FindWritableProp(DeviceSpec spec, string query)
    {
        var writable = spec.Properties.Where(p => p.Writable).ToList();
        if (query.Length == 0)
            return writable.FirstOrDefault(p => p.IsOn) ?? writable.FirstOrDefault(p => p.IsBool);

        var key = Clean(query);
        return writable.FirstOrDefault(p => Clean(p.Desc) == key || Clean(p.Name) == key)
               ?? writable.FirstOrDefault(p => Contains(p.Desc, query) || Contains(p.Name, query))
               ?? spec.Properties.FirstOrDefault(p => Contains(p.Desc, query) || Contains(p.Name, query));
    }

    /// <summary>
    /// 开关属性的「切换」动作：米家规格里一般叫 toggle / 描述为「切换」「翻转」。
    /// 有它就能在一条场景里做到开→关、关→开；没有它只能固定写开或关。
    /// </summary>
    internal static SpecActionDef? FindToggleActionForProp(DeviceSpec spec, SpecPropertyDef prop)
    {
        // 只认无入参的 toggle：带参数的切换动作没法在场景里凭空补齐入参
        var exact = spec.FindToggleAction(prop.Siid);
        if (exact is { InputCount: 0 }) return exact;

        return spec.Actions.FirstOrDefault(a => a.Siid == prop.Siid
                   && a.InputCount == 0
                   && (a.Name.Contains("toggle", StringComparison.OrdinalIgnoreCase)
                       || a.Desc.Contains("切换", StringComparison.Ordinal)
                       || a.Desc.Contains("翻转", StringComparison.Ordinal)));
    }

    /// <summary>模型 / 用户说「切换」的几种写法；true 表示要把开关翻转，而不是固定写值。</summary>
    private static bool IsToggleValue(JsonNode? raw)
    {
        if (raw is not JsonValue value || !value.TryGetValue<string>(out var text)) return false;
        return text.Trim().ToLowerInvariant() switch
        {
            "toggle" or "flip" or "switch" or "切换" or "翻转" or "取反" or "开/关切换" or "切换开关" => true,
            _ => false,
        };
    }

    /// <summary>把用户 / 模型给的值翻成设备认的格式：布尔写 bool、枚举写数值、数值按量程夹住并取步进。</summary>
    private static (JsonNode? Value, string Text, string? Error) ConvertActionValue(SpecPropertyDef prop, JsonNode? raw)
    {
        if (raw is null) return (null, "", "缺少 value（要改成什么）");

        if (prop.IsBool)
        {
            bool? flag = raw is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
            if (flag is null && raw is JsonValue sv && sv.TryGetValue<string>(out var s))
            {
                flag = s.Trim() switch
                {
                    "开" or "打开" or "开启" or "true" or "on" => true,
                    "关" or "关闭" or "false" or "off" => false,
                    _ => null,
                };
            }
            return flag is null
                ? (null, "", "这个属性是开关，value 要给 true / false（开 / 关）")
                : (JsonValue.Create(flag.Value), flag.Value ? "打开" : "关闭", null);
        }

        if (prop.Options.Count > 0)
        {
            if (raw is JsonValue nv && nv.TryGetValue<double>(out var num))
            {
                var hit = prop.Options.FirstOrDefault(o => Math.Abs(o.Value - num) < 0.001);
                if (hit is not null) return (JsonValue.Create((long)hit.Value), hit.Label, null);
            }
            if (raw is JsonValue ov && ov.TryGetValue<string>(out var label))
            {
                var hit = prop.Options.FirstOrDefault(o => Clean(o.Label) == Clean(label))
                          ?? prop.Options.FirstOrDefault(o => Contains(o.Label, label));
                if (hit is not null) return (JsonValue.Create((long)hit.Value), hit.Label, null);
            }
            return (null, "", "取值不对，可选：" + string.Join("、", prop.Options.Select(o => o.Label)));
        }

        if (prop.Format is "string")
            return (JsonValue.Create(raw.ToString()), raw.ToString() ?? "", null);

        double? number = null;
        if (raw is JsonValue dv && dv.TryGetValue<double>(out var d)) number = d;
        else if (raw is JsonValue tv && tv.TryGetValue<string>(out var ts)
                 && double.TryParse(ts, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            number = parsed;

        if (number is null) return (null, "", "这个属性要填数字");

        var min = prop.HasRange ? prop.Min : double.MinValue;
        var max = prop.HasRange ? prop.Max : double.MaxValue;
        var step = prop.Step <= 0 ? 1 : prop.Step;
        var value = Math.Clamp(Math.Round(number.Value / step) * step, min, max);
        var shown = prop.ValueScale > 0 && prop.ValueScale != 1 ? value * prop.ValueScale : value;
        var text = (Math.Abs(shown - Math.Round(shown)) < 0.01
            ? Math.Round(shown).ToString("0")
            : shown.ToString("0.#", CultureInfo.InvariantCulture)) + prop.Unit;

        var node = step >= 1 && Math.Abs(value - Math.Round(value)) < 0.0001
            ? JsonValue.Create((long)Math.Round(value))
            : JsonValue.Create(Math.Round(value, 2));
        return (node, text, null);
    }

    // ===== 修改 =====

    /// <summary>改一条已有的场景 / 自动化：改名、启停、换 / 追加动作、改触发。原报文为底，整条回传。</summary>
    private static async Task<AiWritePlan> PlanUpdateSceneAsync(
        AiToolCall call, JsonObject args, AiToolContext ctx, MijiaClient client)
    {
        var name = ReadString(args, "name");
        if (name.Length == 0) return AiWritePlan.Fail(call, "场景", "缺少 name（要改哪一条）");

        var scene = FindSceneByName(ctx.Snapshot.Scenes, name);
        if (scene is null)
        {
            var names = ctx.Snapshot.Scenes.Select(s => s.Name).Take(12).ToList();
            return AiWritePlan.Fail(call, name,
                names.Count == 0 ? "当前家庭没有场景" : $"没找到「{name}」，现有场景与自动化：{string.Join("、", names)}");
        }

        var kind = scene.IsAutomation ? "自动化" : "场景";
        var title = $"{kind}「{scene.Name}」";
        if (scene.Raw is null) return AiWritePlan.Fail(call, title, "还没读到这条的原始配置，先在场景列表刷新一次再改");

        var newName = ReadString(args, "new_name");
        var enable = ReadBool(args, "enable");
        var actionsArg = args["actions"] as JsonArray;
        var triggerArg = args["trigger"] as JsonObject;

        if (newName.Length == 0 && enable is null && actionsArg is null && triggerArg is null)
            return AiWritePlan.Fail(call, title, "没说改什么：给 new_name、enable、actions 或 trigger");

        var notes = new List<string>();

        if (newName.Length > 0)
        {
            if (newName.Length > MaxSceneNameLength)
                return AiWritePlan.Fail(call, title, $"名字太长，米家最多 {MaxSceneNameLength} 个字");
            if (ctx.Snapshot.Scenes.Any(s => s.SceneId != scene.SceneId && Clean(s.Name) == Clean(newName)))
                return AiWritePlan.Fail(call, title, $"已经有同名的「{newName}」了，换个名字");
            notes.Add($"改名为「{newName}」");
        }

        if (enable is { } flag) notes.Add(flag ? "启用" : "停用");

        var append = ReadBool(args, "append") ?? false;
        List<JsonObject>? newNodes = null;
        if (actionsArg is { Count: > 0 })
        {
            var existing = append ? CountActions(scene.Raw) : 0;
            if (existing + actionsArg.Count > MaxWritesPerRound)
                return AiWritePlan.Fail(call, title, $"一条最多 {MaxWritesPerRound} 个动作，先删掉一些或拆成两条");

            var (nodes, _, error) = await BuildActionNodesAsync(actionsArg, ctx, client, existing).ConfigureAwait(false);
            if (error is not null) return AiWritePlan.Fail(call, title, error);
            if (!append)
            {
                var dropped = FindDroppedMentionedDevices(actionsArg, ctx);
                if (dropped.Count > 0)
                    return AiWritePlan.Fail(call, title,
                        $"用户提到的「{string.Join("」「", dropped)}」没有出现在 actions 里。"
                        + "被点名的每台设备都必须各有一条动作，一台都不能漏；补全后再调用。");
            }
            newNodes = nodes;
            notes.Add(append ? $"追加 {nodes.Count} 个动作" : $"换成 {nodes.Count} 个动作");
        }

        JsonObject? triggerNode = null;
        if (triggerArg is not null)
        {
            if (!scene.IsAutomation) return AiWritePlan.Fail(call, title, "手动场景没有触发条件，只有自动化能改触发");
            var (node, text, error) = await BuildTriggerNodeAsync(triggerArg, ctx, client).ConfigureAwait(false);
            if (error is not null) return AiWritePlan.Fail(call, title, error);
            triggerNode = node;
            notes.Add($"触发改成 {text}");
        }

        var fullTitle = $"{title} · {string.Join("、", notes)}";
        return new AiWritePlan(call, fullTitle, null, async _ =>
        {
            try
            {
                // 改之前先留一份：版本轨据此能退回这一版
                var before = (JsonObject)scene.Raw.DeepClone();
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
                var sceneId = await client.SaveSceneAsync(scene, body =>
                {
                    if (newName.Length > 0) body["name"] = newName;
                    if (enable is { } value) body["enable"] = value;
                    body["update_time"] = now;

                    if (newNodes is not null && body["scene_action"] is JsonObject group)
                    {
                        var array = new JsonArray();
                        if (append && group["actions"] is JsonArray old)
                            foreach (var node in old) array.Add(node?.DeepClone());
                        foreach (var node in newNodes) array.Add(node.DeepClone());
                        group["actions"] = array;
                    }

                    if (triggerNode is not null && body["scene_trigger"] is JsonObject triggerGroup)
                        triggerGroup["triggers"] = new JsonArray(triggerNode.DeepClone());
                }, before).ConfigureAwait(false);

                if (ctx.Refresh is { } refresh) await refresh();

                var result = new JsonObject
                {
                    ["ok"] = true,
                    ["updated"] = newName.Length > 0 ? newName : scene.Name,
                    ["kind"] = kind,
                    ["changes"] = new JsonArray(notes.Select(n => (JsonNode?)n).ToArray()),
                    ["id"] = sceneId,
                    ["hint"] = "改坏了可以退回上一版：场景卡右键「退回上一版」，或编辑面板底部同名字按钮",
                };
                return new AiToolResult(call.Id, call.Name, true, result.ToJsonString(Json));
            }
            catch (Exception ex)
            {
                return AiToolResult.Fail(call, $"{title} 没改成：{ex.Message}");
            }
        });
    }

    // ===== 触发条件 =====

    private static async Task<(JsonObject? Node, string? Text, string? Error)> BuildTriggerNodeAsync(
        JsonObject? trigger, AiToolContext ctx, MijiaClient client)
    {
        if (trigger is null) return (null, null, "自动化要给出 trigger（什么时候触发）");

        var kind = ReadString(trigger, "kind");
        switch (kind)
        {
            case "time":
            {
                var at = ReadString(trigger, "at");
                if (!TryParseClock(at, out var hour, out var minute))
                    return (null, null, $"at 要是「HH:mm」，比如 07:30（收到的是「{at}」）");

                var dow = ReadString(trigger, "repeat") switch
                {
                    "工作日" => SceneTriggerCatalog.DowWorkday,
                    "周末" => SceneTriggerCatalog.DowWeekend,
                    "周一" => 1, "周二" => 2, "周三" => 3, "周四" => 4, "周五" => 5, "周六" => 6, "周日" => 7,
                    _ => SceneTriggerCatalog.DowEveryDay,
                };
                var node = SceneTriggerCatalog.BuildTimerNode(hour, minute, dow, 1);
                return (node, $"{SceneTriggerCatalog.DowLabelOf(dow)} {hour:00}:{minute:00}", null);
            }

            case "device":
            {
                var deviceName = ReadString(trigger, "device");
                var evt = ReadString(trigger, "event");
                if (deviceName.Length == 0) return (null, null, "device 触发要给 device（哪台设备）");

                var matches = ResolveDevices(ctx.Snapshot.Devices, deviceName, ctx.UserText);
                if (matches.Count != 1)
                    return (null, null, matches.Count == 0
                        ? $"没找到设备「{deviceName}」"
                        : $"「{deviceName}」匹配到 {matches.Count} 台，名字要更具体");

                var device = matches[0];
                var options = await SceneTriggerCatalog.BuildOptionsAsync(client, device).ConfigureAwait(false);
                var events = options.Where(o => o.Axis == TriggerAxis.Event).ToList();
                if (events.Count == 0) return (null, null, $"{device.Name} 没有能用的事件触发，换一台或改用 timer");

                var option = events.FirstOrDefault(o => evt.Length > 0 && Clean(o.Title) == Clean(evt))
                             ?? events.FirstOrDefault(o => evt.Length > 0 && Contains(o.Title, evt));
                if (option is null)
                    return (null, null,
                        $"{device.Name} 没有「{evt}」这个事件，可选：{string.Join("、", events.Select(e => e.Title).Take(10))}");

                var node = SceneTriggerCatalog.BuildNode(device, option, Array.Empty<TriggerArgGroup>(), 1);
                return (node, $"{device.Name} · {option.Title}", null);
            }

            default:
                return (null, null,
                    "trigger.kind 只支持 time（定时）和 device（设备事件）。"
                    + "用户说的是「以后我说某某就把…」这种语音指令时，改用 create_scene 建一条同名手动场景，"
                    + "然后告诉他对小爱说这个名字就能执行");
        }
    }

    private static bool TryParseClock(string text, out int hour, out int minute)
    {
        hour = 0;
        minute = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var cleaned = text.Trim().Replace("：", ":", StringComparison.Ordinal);
        var parts = cleaned.Split(':', StringSplitOptions.TrimEntries);
        if (parts.Length != 2) return false;
        if (!int.TryParse(parts[0], out hour) || !int.TryParse(parts[1], out minute)) return false;
        return hour is >= 0 and <= 23 && minute is >= 0 and <= 59;
    }

    // ===== 删除 =====
    //
    // 刻意不提供：删场景 / 删自动化 / 删设备都是不可逆的危险操作，
    // 只允许用户自己在界面上完成。模型硬调过来也在这里挡掉。

    private static AiWritePlan RefuseDelete(AiToolCall call) =>
        AiWritePlan.Fail(call, "删除",
            "AI 不能删除场景、自动化或设备。这类操作只能你在界面上手动做：场景卡右键删除，设备在米家 App 里解绑。");

    /// <summary>当前家庭：优先用界面上选中的那个，拿不到才退回第一个。</summary>
    private static async Task<MijiaHome> ResolveHomeAsync(MijiaClient client, string homeId)
    {
        var homes = client.Homes.Count > 0 ? client.Homes : await client.GetHomesAsync().ConfigureAwait(false);
        if (homeId.Length > 0 && homes.FirstOrDefault(h => h.Id == homeId) is { } selected) return selected;
        return homes.FirstOrDefault() ?? throw new Exception("先登录米家，读到家庭信息再建");
    }
}
