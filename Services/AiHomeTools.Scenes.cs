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
    internal const int MaxSceneNameLength = 24;

    /// <summary>
    /// 确认卡上改过的方案名是否可用：空、超长、与已有场景 / 自动化重名、与同批创建的其它方案重名都拦下。
    /// 可用返回空串；纯函数，确认卡每次输入变化都调。
    /// </summary>
    public static string ValidatePlanName(
        string? name, IReadOnlyList<string> existingNames, IReadOnlyList<string> otherNewNames)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length == 0) return "名称不能为空";
        if (trimmed.Length > MaxSceneNameLength) return $"最多 {MaxSceneNameLength} 个字";
        var key = Clean(trimmed);
        if (existingNames.Any(n => Clean(n) == key)) return "已经有同名的场景 / 自动化了";
        if (otherNewNames.Any(n => Clean(n) == key)) return "和其他要创建的方案重名";
        return "";
    }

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

        JsonArray? triggerNodes = null;
        var triggerTexts = new List<string>();
        var triggerText = automation ? "" : "手动触发";
        if (automation)
        {
            var (nodes, texts, error) = await BuildTriggerNodesAsync(args["trigger"], ctx, client).ConfigureAwait(false);
            if (error is not null) return AiWritePlan.Fail(call, $"自动化「{name}」", error);
            triggerNodes = new JsonArray(nodes.Select(n => (JsonNode?)n.DeepClone()).ToArray());
            triggerTexts = texts;
            triggerText = string.Join(" 或 ", texts);
        }

        // 状态条件 / 否则分支 / 生效时段：只有自动化有；手动场景传了直接拒绝，别悄悄丢掉
        var conditionsArg = args["conditions"] as JsonArray;
        var conditionModeRaw = ReadString(args, "condition_mode").Trim().ToLowerInvariant();
        var elseArg = args["else_actions"] as JsonArray;
        var activeWindowArg = args["active_window"];
        if (!automation && (conditionsArg is { Count: > 0 } || elseArg is { Count: > 0 }
                            || activeWindowArg is not null || conditionModeRaw.Length > 0))
            return AiWritePlan.Fail(call, $"{kind}「{name}」",
                "手动场景没有状态条件、否则分支和生效时段（这些只有自动化能用）；把这几个字段去掉再建");

        if (conditionModeRaw.Length > 0 && !IsKnownConditionMode(conditionModeRaw))
            return AiWritePlan.Fail(call, $"自动化「{name}」", "condition_mode 只支持 all（全部满足）或 any（任一满足）");
        var anyMode = IsAnyConditionMode(conditionModeRaw);

        var (condNodes, condTexts, condError) = await BuildConditionNodesAsync(conditionsArg, ctx, client).ConfigureAwait(false);
        if (condError is not null) return AiWritePlan.Fail(call, $"自动化「{name}」", condError);
        if ((elseArg is { Count: > 0 } || conditionModeRaw.Length > 0) && condNodes.Count == 0)
            return AiWritePlan.Fail(call, $"自动化「{name}」", "要写否则分支或条件组合，conditions 至少给一条状态条件");

        List<JsonObject> elseNodes = new();
        List<string> elseTexts = new();
        if (elseArg is { Count: > 0 })
        {
            var (en, et, ee) = await BuildActionNodesAsync(elseArg, ctx, client).ConfigureAwait(false);
            if (ee is not null) return AiWritePlan.Fail(call, $"自动化「{name}」", "否则分支：" + ee);
            elseNodes = en; elseTexts = et;
        }

        JsonObject? timeWindow = null;
        var activeWindowText = "";
        var clearWindow = false;
        if (automation && activeWindowArg is not null)
        {
            if (IsFalseFlag(activeWindowArg)) clearWindow = true;
            else
            {
                var (tw, twText, twError) = BuildActiveWindow(activeWindowArg);
                if (twError is not null) return AiWritePlan.Fail(call, $"自动化「{name}」", twError);
                timeWindow = tw; activeWindowText = twText ?? "";
            }
        }

        SceneDraftFactory.ManualSceneSettings? manualSettings = null;
        if (args["settings"] is not null)
        {
            if (automation)
                return AiWritePlan.Fail(call, $"自动化「{name}」", "settings（别名 / 显示位置 / 通知 / 图标）只支持手动场景");
            var homeForSettings = await ResolveHomeAsync(client, ctx.Snapshot.HomeId).ConfigureAwait(false);
            var (parsed, settingsError) = ParseManualSettings(args["settings"], homeForSettings);
            if (settingsError is not null) return AiWritePlan.Fail(call, $"{kind}「{name}」", settingsError);
            manualSettings = parsed;
        }

        // 确认卡上用户可能改方案名：闭包里统一读 currentName，Rename 在点「创建」前把它换掉
        var currentName = name;
        var detailParts = new List<string>();
        if (automation)
        {
            detailParts.Add(triggerText);
            if (condTexts.Count > 0)
                detailParts.Add((anyMode ? "任一条件：" : "并满足：") + string.Join("，", condTexts));
            if (activeWindowText.Length > 0) detailParts.Add("生效时段 " + activeWindowText);
        }
        detailParts.Add(string.Join("；", actionTexts));
        if (elseTexts.Count > 0) detailParts.Add("否则 " + string.Join("；", elseTexts));
        if (manualSettings is not null) detailParts.Add("含手动场景设置");
        var detail = string.Join(" → ", detailParts);
        var title = $"{kind}「{name}」 · {detail}";

        return new AiWritePlan(call, title, null, async _ =>
        {
            try
            {
                var home = await ResolveHomeAsync(client, ctx.Snapshot.HomeId);
                var scene = SceneDraftFactory.CreateBlank(home, automation, currentName);
                if (scene.Raw is null) throw new Exception("空白骨架生成失败");

                var enable = ReadBool(args, "enable") ?? true;
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
                Action<JsonObject> applyBody = body =>
                {
                    body["name"] = currentName;
                    body["enable"] = enable;
                    body["enable_push"] = false;
                    body["common_use"] = false;
                    body["create_time"] = now;
                    body["update_time"] = now;

                    if (body["scene_action"] is JsonObject actionGroup)
                        actionGroup["actions"] = new JsonArray(actions.Select(n => (JsonNode?)n.DeepClone()).ToArray());

                    if (triggerNodes is not null && body["scene_trigger"] is JsonObject triggerGroup)
                        triggerGroup["triggers"] = triggerNodes.DeepClone();

                    if (automation)
                    {
                        if (body["scene_condition"] is JsonObject condGroup)
                        {
                            condGroup["express"] = anyMode ? 1 : 0;
                            if (condNodes.Count > 0)
                                condGroup["conditions"] = new JsonArray(condNodes.Select(n => (JsonNode?)n.DeepClone()).ToArray());
                        }
                        if (elseNodes.Count > 0)
                            body["scene_else_action"] = new JsonObject
                            {
                                ["mode"] = 1,
                                ["actions"] = new JsonArray(elseNodes.Select(n => (JsonNode?)n.DeepClone()).ToArray())
                            };
                        if (timeWindow is not null) body["timewindow"] = timeWindow.DeepClone();
                        else if (clearWindow) body["timewindow"] = ResetTimeWindow(body["timewindow"] as JsonObject);
                    }

                    if (!automation && manualSettings is not null)
                    {
                        var err = SceneDraftFactory.ApplyManualSettings(body, home, manualSettings);
                        if (err is not null) throw new Exception(err);
                    }
                };

                // 先在预览报文上查行为重复，避免建出一条一模一样的自动化 / 场景
                var previewBody = (JsonObject)scene.Raw.DeepClone();
                applyBody(previewBody);
                var duplicate = SceneWriteGuard.FindBehaviorDuplicate(ctx.Snapshot.Scenes, previewBody, automation);
                if (duplicate is not null)
                    return AiToolResult.Fail(call, $"{kind}「{currentName}」没建成："
                        + $"已经有一条行为完全相同的{(automation ? "自动化" : "场景")}「{duplicate.Name}」，不用重复建；"
                        + "要改它用 update_scene");

                JsonObject? submitted = null;
                var sceneId = await client.SaveSceneAsync(scene, body =>
                {
                    applyBody(body);
                    submitted = (JsonObject)body.DeepClone();
                });

                // 列表刷新要回到 UI 线程，这里不能再 break 掉上下文
                if (ctx.Refresh is { } refresh) await refresh();

                // 新建时服务端偶尔不回 scene_id：从刚刷新的列表按名字认领，回读才能对得上号
                if (string.IsNullOrEmpty(sceneId) || sceneId == "0")
                {
                    try
                    {
                        var freshScenes = await client.GetSceneBundleAsync().ConfigureAwait(false);
                        var created = freshScenes.FirstOrDefault(s =>
                            s.HomeId == home.Id && s.IsAutomation == automation && Clean(s.Name) == Clean(currentName));
                        if (created is not null) sceneId = created.SceneId;
                    }
                    catch { }
                }

                var result = new JsonObject
                {
                    ["ok"] = true,
                    ["created"] = currentName,
                    ["kind"] = kind,
                    ["trigger"] = triggerText,
                    ["actions"] = new JsonArray(actionTexts.Select(t => (JsonNode?)t).ToArray()),
                    ["id"] = sceneId,
                };
                if (condTexts.Count > 0)
                    result["conditions"] = new JsonArray(condTexts.Select((t, i) =>
                        (JsonNode?)new JsonObject { ["text"] = t, ["express"] = anyMode ? 1 : 0 }).ToArray());
                if (elseTexts.Count > 0)
                    result["else_actions"] = new JsonArray(elseTexts.Select(t => (JsonNode?)t).ToArray());
                if (activeWindowText.Length > 0) result["active_window"] = activeWindowText;
                if (manualSettings is not null) result["settings"] = "已应用手动场景设置";

                var diffs = string.IsNullOrEmpty(sceneId) || submitted is null
                    ? null
                    : await SceneWriteGuard.ReadBackDiffAsync(client, home.Id, sceneId, submitted).ConfigureAwait(false);
                result["confirmed"] = diffs is { Count: 0 };
                result["readback"] = diffs is null ? "云端暂时读不回，稍后刷新列表确认" : SceneWriteGuard.DescribeDiff(diffs);
                if (diffs is { Count: > 0 })
                    result["note"] = "云端已受理，但回读和提交的不一致，请打开这条检查一下（可能被米家服务端改写了字段）";

                if (!automation)
                    result["hint"] = $"这是手动场景：对小爱说「{currentName}」就能执行，也能在首页直接点";
                return new AiToolResult(call.Id, call.Name, true, result.ToJsonString(Json));
            }
            catch (Exception ex)
            {
                return AiToolResult.Fail(call, $"{kind}「{currentName}」没建成：{ex.Message}");
            }
        })
        {
            Kind = kind,
            EditableName = name,
            Detail = detail,
            Rename = final => currentName = final,
        };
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

                        var toggleSaId = await CardSaIdAsync(client, device, ctx, toggle.Siid, toggle.Aiid, isAction: true).ConfigureAwait(false);
                        node = SceneDraftFactory.BuildDeviceAction(device, toggle, order, toggleSaId);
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
                    var propSaId = await CardSaIdAsync(client, device, ctx, prop.Siid, prop.Piid, isAction: false).ConfigureAwait(false);
                    node = SceneDraftFactory.BuildDevicePropAction(device, prop, write, order, propSaId);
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

        var node = SceneDraftFactory.BuildDeviceAction(device, toggle, order, await CardSaIdAsync(client, device, ctx, toggle.Siid, toggle.Aiid, isAction: true).ConfigureAwait(false));
        return (node, $"{device.Name} {prop.Desc} 切换（开→关 / 关→开）", null);
    }

    /// <summary>官方卡片里的真实 sa_id（拿不到返回 0，退回随机生成）。</summary>
    private static async Task<int> CardSaIdAsync(
        MijiaClient client, MijiaDevice device, AiToolContext ctx, int siid, int refId, bool isAction)
    {
        try
        {
            var cards = await SceneCardCatalog.TryGetAsync(client, device, ctx.Snapshot.HomeId).ConfigureAwait(false);
            if (cards is null) return 0;
            if (isAction) return cards.FindCommandAction(siid, refId)?.SaId ?? 0;
            return cards.FindPropAction(siid, refId)?.SaId ?? 0;
        }
        catch { return 0; }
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

    /// <summary>
    /// 改一条已有的场景 / 自动化：改名、启停、换 / 追加动作、改触发、状态条件、否则分支、生效时段、手动场景设置。
    /// 原报文为底整条回传；保存前核对云端有没有被别处改过，保存后回读比对。
    /// </summary>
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
        var triggerArg = args["trigger"];
        var conditionsArg = args["conditions"] as JsonArray;
        var conditionModeRaw = ReadString(args, "condition_mode").Trim().ToLowerInvariant();
        var elseArg = args["else_actions"] as JsonArray;
        var activeWindowArg = args["active_window"];
        var settingsArg = args["settings"];

        if (newName.Length == 0 && enable is null && actionsArg is null && triggerArg is null
            && conditionsArg is null && conditionModeRaw.Length == 0 && elseArg is null
            && activeWindowArg is null && settingsArg is null)
            return AiWritePlan.Fail(call, title,
                "没说改什么：给 new_name、enable、actions、trigger、conditions、condition_mode、else_actions、active_window 或 settings");

        if (!scene.IsAutomation && (triggerArg is not null || conditionsArg is not null || conditionModeRaw.Length > 0
                                    || elseArg is not null || activeWindowArg is not null))
            return AiWritePlan.Fail(call, title, "手动场景没有触发条件、状态条件、否则分支和生效时段，只有自动化能改这些");
        if (scene.IsAutomation && settingsArg is not null)
            return AiWritePlan.Fail(call, title, "settings（别名 / 显示位置 / 通知 / 图标）只能改手动场景");
        if (conditionModeRaw.Length > 0 && !IsKnownConditionMode(conditionModeRaw))
            return AiWritePlan.Fail(call, title, "condition_mode 只支持 all（全部满足）或 any（任一满足）");
        var anyMode = IsAnyConditionMode(conditionModeRaw);
        // 没显式给 condition_mode 时沿用原报文的条件关系，别因为改别的字段把「任一满足」悄悄改成「全部满足」
        if (conditionModeRaw.Length == 0 && ((int?)(scene.Raw["scene_condition"]?["express"]) is 1 or 2))
            anyMode = true;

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

        JsonArray? triggerNodes = null;
        if (triggerArg is not null)
        {
            var (nodes, texts, error) = await BuildTriggerNodesAsync(triggerArg, ctx, client).ConfigureAwait(false);
            if (error is not null) return AiWritePlan.Fail(call, title, error);
            triggerNodes = new JsonArray(nodes.Select(n => (JsonNode?)n.DeepClone()).ToArray());
            notes.Add($"触发改成 {string.Join(" 或 ", texts)}");
        }

        var (condNodes, condTexts, condError) = await BuildConditionNodesAsync(conditionsArg, ctx, client).ConfigureAwait(false);
        if (condError is not null) return AiWritePlan.Fail(call, title, condError);
        if (condNodes.Count > 0) notes.Add($"状态条件 {(anyMode ? "任一" : "全部")}满足：{string.Join("，", condTexts)}");

        // 只改「且 / 或」不改条件列表：直接改原报文里的 express
        var existingConds = (scene.Raw["scene_condition"] as JsonObject)?["conditions"] as JsonArray;
        var hasExistingConds = existingConds is { Count: > 0 };
        if (conditionsArg is null && conditionModeRaw.Length > 0 && condNodes.Count == 0 && hasExistingConds)
            notes.Add(anyMode ? "条件组合改成任一满足" : "条件组合改成全部满足");

        var conditionTouched = conditionsArg is not null || conditionModeRaw.Length > 0;

        if ((elseArg is not null || conditionModeRaw.Length > 0) && condNodes.Count == 0 && !hasExistingConds)
            return AiWritePlan.Fail(call, title, "要写否则分支或条件组合，conditions 至少给一条状态条件");

        List<JsonObject>? elseNodes = null;
        if (elseArg is not null)
        {
            if (elseArg.Count == 0)
            {
                elseNodes = new List<JsonObject>();
                notes.Add("清空否则分支");
            }
            else
            {
                var (en, et, ee) = await BuildActionNodesAsync(elseArg, ctx, client).ConfigureAwait(false);
                if (ee is not null) return AiWritePlan.Fail(call, title, "否则分支：" + ee);
                elseNodes = en;
                notes.Add($"否则：{string.Join("；", et)}");
            }
        }

        JsonObject? timeWindow = null;
        var clearWindow = false;
        var activeWindowText = "";
        if (activeWindowArg is not null)
        {
            if (IsFalseFlag(activeWindowArg)) { clearWindow = true; notes.Add("生效时段改为全天"); }
            else
            {
                var (tw, twText, twError) = BuildActiveWindow(activeWindowArg);
                if (twError is not null) return AiWritePlan.Fail(call, title, twError);
                timeWindow = tw; activeWindowText = twText ?? "";
                notes.Add("生效时段 " + activeWindowText);
            }
        }

        SceneDraftFactory.ManualSceneSettings? manualSettings = null;
        if (settingsArg is not null)
        {
            var homeForSettings = await ResolveHomeAsync(client, ctx.Snapshot.HomeId).ConfigureAwait(false);
            var (parsed, settingsError) = ParseManualSettings(settingsArg, homeForSettings);
            if (settingsError is not null) return AiWritePlan.Fail(call, title, settingsError);
            manualSettings = parsed;
            var settingBits = new List<string>();
            if (manualSettings.Aliases is not null) settingBits.Add("别名");
            if (manualSettings.WholeHome is not null) settingBits.Add("全屋页显示");
            if (manualSettings.RoomIds is not null) settingBits.Add("房间页显示");
            if (manualSettings.EnablePush is not null) settingBits.Add("执行通知");
            if (manualSettings.IconKey is not null) settingBits.Add($"图标 {manualSettings.IconKey}");
            notes.Add("设置 " + (settingBits.Count > 0 ? string.Join("、", settingBits) : "未变化"));
        }

        var fullTitle = $"{title} · {string.Join("、", notes)}";
        return new AiWritePlan(call, fullTitle, null, async _ =>
        {
            try
            {
                // 保存前核对：云端如果已经被别处改过，拒绝覆盖
                var conflict = await SceneWriteGuard.CheckConflictAsync(client, scene.HomeId, scene.SceneId, scene.Raw)
                    .ConfigureAwait(false);
                if (conflict is not null) return AiToolResult.Fail(call, $"{title} 没改成：{conflict}");

                var home = await ResolveHomeAsync(client, ctx.Snapshot.HomeId).ConfigureAwait(false);
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
                Action<JsonObject> applyBody = body =>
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

                    if (triggerNodes is not null && body["scene_trigger"] is JsonObject triggerGroup)
                        triggerGroup["triggers"] = triggerNodes.DeepClone();

                    if (conditionTouched && body["scene_trigger"] is JsonObject && scene.IsAutomation)
                    {
                        var condGroup = body["scene_condition"] as JsonObject;
                        if (condGroup is null && condNodes.Count > 0)
                        {
                            condGroup = new JsonObject { ["express"] = anyMode ? 1 : 0, ["conditions"] = new JsonArray() };
                            body["scene_condition"] = condGroup;
                        }
                        if (condGroup is not null)
                        {
                            condGroup["express"] = anyMode ? 1 : 0;
                            if (condNodes.Count > 0)
                                condGroup["conditions"] = new JsonArray(condNodes.Select(n => (JsonNode?)n.DeepClone()).ToArray());
                        }
                    }

                    if (elseNodes is not null)
                    {
                        if (elseNodes.Count == 0) body["scene_else_action"] = null;
                        else
                            body["scene_else_action"] = new JsonObject
                            {
                                ["mode"] = 1,
                                ["actions"] = new JsonArray(elseNodes.Select(n => (JsonNode?)n.DeepClone()).ToArray())
                            };
                    }

                    if (timeWindow is not null) body["timewindow"] = timeWindow.DeepClone();
                    else if (clearWindow) body["timewindow"] = ResetTimeWindow(body["timewindow"] as JsonObject);

                    if (manualSettings is not null && !scene.IsAutomation)
                    {
                        var err = SceneDraftFactory.ApplyManualSettings(body, home, manualSettings);
                        if (err is not null) throw new Exception(err);
                    }
                };

                // 改完之后如果和别的场景行为完全一样，拦下来提示
                var previewBody = (JsonObject)scene.Raw.DeepClone();
                applyBody(previewBody);
                var duplicate = SceneWriteGuard.FindBehaviorDuplicate(ctx.Snapshot.Scenes, previewBody, scene.IsAutomation, scene.SceneId);
                if (duplicate is not null)
                    return AiToolResult.Fail(call, $"{title} 没改成：改完会和已有的「{duplicate.Name}」行为完全相同，没必要保留两条一样的");

                // 改之前先留一份：版本轨据此能退回这一版
                var before = (JsonObject)scene.Raw.DeepClone();
                JsonObject? submitted = null;
                var sceneId = await client.SaveSceneAsync(scene, body =>
                {
                    applyBody(body);
                    submitted = (JsonObject)body.DeepClone();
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
                var diffs = string.IsNullOrEmpty(sceneId) || submitted is null
                    ? null
                    : await SceneWriteGuard.ReadBackDiffAsync(client, scene.HomeId, sceneId, submitted).ConfigureAwait(false);
                result["confirmed"] = diffs is { Count: 0 };
                result["readback"] = diffs is null ? "云端暂时读不回，稍后刷新列表确认" : SceneWriteGuard.DescribeDiff(diffs);
                if (diffs is { Count: > 0 })
                    result["note"] = "云端已受理，但回读和提交的不一致，请打开这条检查一下（可能被米家服务端改写了字段）";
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

        var kind = ReadString(trigger, "kind").Trim().ToLowerInvariant();
        if (kind.Length == 0)
        {
            // 模型偶尔漏掉 kind：给了 device 就是设备触发，只给了 at 就是定时
            if (ReadString(trigger, "device").Length > 0) kind = "device";
            else if (ReadString(trigger, "at").Length > 0) kind = "time";
        }

        switch (kind)
        {
            case "time":
            {
                var at = ReadString(trigger, "at");
                if (!TryParseClock(at, out var hour, out var minute))
                    return (null, null, $"at 要是「HH:mm」，比如 07:30（收到的是「{at}」）");

                var repeatNode = trigger["repeat"] ?? trigger["days"];
                List<int>? days = null;
                if (repeatNode is not null)
                {
                    days = SceneTriggerCatalog.ParseWeekDays(repeatNode);
                    if (days is null)
                        return (null, null,
                            $"repeat 认不出来（收到「{repeatNode}」）。可用：每天 / 工作日 / 周末 / 周一…周日，或数组 [\"周一\",\"周三\"]");
                }
                var node = SceneTriggerCatalog.BuildTimerNodeForDays(hour, minute, days, 1);
                return (node, $"{SceneTriggerCatalog.DowCronLabel(SceneTriggerCatalog.WeekDaysToCron(days))} {hour:00}:{minute:00}", null);
            }

            case "device" or "state" or "property":
                return await BuildDeviceTriggerAsync(trigger, ctx, client).ConfigureAwait(false);

            default:
                return (null, null,
                    "trigger.kind 只支持 time（定时）和 device（设备状态或设备事件）。"
                    + "设备有开关、模式这类状态就用 {kind:\"device\", device, property, value}，有事件就用 {kind:\"device\", device, event}；"
                    + "不确定设备支持什么先调 get_device_triggers 查它的状态与事件。"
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

    // ===== 多触发 / 状态条件 / 生效时段 / 手动场景设置 =====

    /// <summary>trigger 可以是单个对象或数组（最多 4 条，关系为「任一触发」）。</summary>
    private static async Task<(List<JsonObject> Nodes, List<string> Texts, string? Error)> BuildTriggerNodesAsync(
        JsonNode? triggerArg, AiToolContext ctx, MijiaClient client)
    {
        if (triggerArg is null) return (new(), new(), "自动化要给出 trigger（什么时候触发）");
        var items = new List<JsonObject>();
        if (triggerArg is JsonArray arr)
        {
            foreach (var item in arr)
                if (item is JsonObject o) items.Add(o);
            if (items.Count == 0) return (new(), new(), "trigger 数组里没有有效对象");
        }
        else if (triggerArg is JsonObject single) items.Add(single);
        else return (new(), new(), "trigger 要传对象或对象数组");

        if (items.Count > 4) return (new(), new(), "触发条件最多 4 条，多了设备上不好管");
        var nodes = new List<JsonObject>();
        var texts = new List<string>();
        for (var i = 0; i < items.Count; i++)
        {
            var (node, text, error) = await BuildTriggerNodeAsync(items[i], ctx, client).ConfigureAwait(false);
            if (error is not null) return (new(), new(), items.Count > 1 ? $"第 {i + 1} 条触发：" + error : error);
            if (node is not null)
            {
                node["order"] = i + 1;
                nodes.Add(node);
                texts.Add(text ?? "");
            }
        }
        return (nodes, texts, null);
    }

    private static async Task<(List<JsonObject> Nodes, List<string> Texts, string? Error)> BuildConditionNodesAsync(
        JsonArray? conditions, AiToolContext ctx, MijiaClient client)
    {
        if (conditions is null || conditions.Count == 0) return (new(), new(), null);
        if (conditions.Count > 6) return (new(), new(), "状态条件最多 6 条，多了考虑拆成两条自动化");
        var nodes = new List<JsonObject>();
        var texts = new List<string>();
        for (var i = 0; i < conditions.Count; i++)
        {
            if (conditions[i] is not JsonObject cond)
                return (new(), new(), $"第 {i + 1} 条状态条件不是对象");
            var (node, text, error) = await BuildConditionNodeAsync(cond, ctx, client, i + 1).ConfigureAwait(false);
            if (error is not null) return (new(), new(), conditions.Count > 1 ? $"第 {i + 1} 条状态条件：" + error : error);
            if (node is not null)
            {
                nodes.Add(node);
                texts.Add(text ?? "");
            }
        }
        return (nodes, texts, null);
    }

    private static bool IsKnownConditionMode(string raw) =>
        raw is "all" or "and" or "全部" or "且" or "any" or "or" or "任一" or "或";

    private static bool IsAnyConditionMode(string raw) => raw is "any" or "or" or "任一" or "或";

    private static bool IsFalseFlag(JsonNode? node)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) return !b;
            if (v.TryGetValue<string>(out var s) && (s.Equals("false", StringComparison.OrdinalIgnoreCase)
                || s is "0" or "off" or "none" or "无")) return true;
        }
        return false;
    }

    /// <summary>active_window {from:"22:00", to:"07:00", days?:[周一…] / 工作日 / 周末 / 每天} → timewindow。</summary>
    private static (JsonObject? Window, string? Text, string? Error) BuildActiveWindow(JsonNode? node)
    {
        if (node is not JsonObject obj)
            return (null, null, "active_window 要传对象，如 {\"from\":\"22:00\",\"to\":\"07:00\",\"days\":[\"周一\",\"周二\"]}；要取消时段传 false");
        var from = ReadString(obj, "from");
        var to = ReadString(obj, "to");
        if (!TryParseClock(from, out var fh, out var fm))
            return (null, null, $"active_window.from 要是「HH:mm」，比如 22:00（收到「{from}」）");
        if (!TryParseClock(to, out var th, out var tm))
            return (null, null, $"active_window.to 要是「HH:mm」，比如 07:00（收到「{to}」）");

        List<int>? days = null;
        var daysNode = obj["days"] ?? obj["weekdays"];
        if (daysNode is not null)
        {
            days = SceneTriggerCatalog.ParseWeekDays(daysNode);
            if (days is null)
                return (null, null, "active_window.days 认不出来：传 [\"周一\",\"周三\"] 这样的数组，或 \"工作日\" / \"周末\" / \"每天\"");
        }

        var tw = SceneTriggerCatalog.BuildTimeWindow(fh, fm, th, tm, days, out var err);
        if (tw is null) return (null, null, err ?? "生效时段不对");
        return (tw, SceneTriggerCatalog.DescribeTimeWindow(tw), null);
    }

    private static JsonObject ResetTimeWindow(JsonObject? existing)
    {
        var tw = existing is null ? new JsonObject() : (JsonObject)existing.DeepClone();
        tw["from"] = "0 0 0 * * * *";
        tw["to"] = "0 0 0 * * * *";
        tw["filter"] = "";
        tw["extra"] = "";
        if (tw["time_zone"] is null) tw["time_zone"] = "Asia/Shanghai";
        return tw;
    }

    /// <summary>
    /// 解析 AI 的 settings：aliases / whole_home / rooms（名字或 ID）/ enable_push / icon；
    /// 也兼容米家线格式的嵌套 display:{wholeHome, roomIds}。只返回用户传了的字段（用于局部更新）。
    /// </summary>
    private static (SceneDraftFactory.ManualSceneSettings? Settings, string? Error) ParseManualSettings(JsonNode? arg, MijiaHome home)
    {
        if (arg is not JsonObject obj || obj.Count == 0)
            return (null, "settings 要传对象，如 {\"aliases\":[\"睡觉\"],\"whole_home\":true,\"rooms\":[\"卧室\"],\"enable_push\":false,\"icon\":\"moon\"}");
        var display = obj["display"] as JsonObject;

        List<string>? aliases = null;
        if (obj.ContainsKey("aliases"))
        {
            var items = new List<string>();
            var raw = obj["aliases"];
            if (raw is JsonArray arr)
            {
                foreach (var it in arr)
                {
                    var t = it?.ToString() ?? "";
                    if (t.Trim().Length > 0) items.Add(t);
                }
            }
            else if (raw is JsonValue sv && sv.TryGetValue<string>(out var s))
            {
                items.AddRange(s.Split(new[] { ',', '，', '、', ';', '；' }, StringSplitOptions.RemoveEmptyEntries));
            }
            else if (raw is not null)
            {
                return (null, "aliases 要给字符串数组，如 [\"睡觉\",\"晚安\"]");
            }

            aliases = new List<string>();
            foreach (var item in items)
            {
                var norm = SceneDraftFactory.NormalizeAlias(item);
                if (norm.Length == 0)
                    return (null, $"语音别名「{item.Trim()}」在去掉「小爱同学」后是空的，要写对小爱说的完整短语");
                if (!aliases.Contains(norm)) aliases.Add(norm);
            }
        }

        bool? whole = ReadBool(obj, "whole_home") ?? ReadBool(obj, "wholeHome");
        if (whole is null && display is not null)
            whole = ReadBool(display, "wholeHome") ?? ReadBool(display, "whole_home");

        bool? push = ReadBool(obj, "enable_push") ?? ReadBool(obj, "enablePush");
        if (push is null && display is not null)
            push = ReadBool(display, "enablePush") ?? ReadBool(display, "enable_push");

        List<string>? roomIds = null;
        var hasRooms = obj.ContainsKey("rooms") || obj.ContainsKey("room_ids") || obj.ContainsKey("roomIds")
                       || display?.ContainsKey("roomIds") == true || display?.ContainsKey("rooms") == true;
        if (hasRooms)
        {
            var roomsNode = obj["rooms"] ?? obj["room_ids"] ?? obj["roomIds"]
                            ?? display?["roomIds"] ?? display?["rooms"];
            if (roomsNode is not JsonArray rarr)
                return (null, "rooms 要给房间名或房间 ID 的数组；空数组 [] 表示不显示在任何房间页");
            roomIds = new List<string>();
            foreach (var it in rarr)
            {
                var token = it is JsonValue v && v.TryGetValue<string>(out var rs) ? rs.Trim() : it?.ToString()?.Trim() ?? "";
                if (token.Length == 0) continue;
                var room = home.Rooms.FirstOrDefault(r => string.Equals(r.Id, token, StringComparison.Ordinal))
                           ?? home.Rooms.FirstOrDefault(r => string.Equals((r.Name ?? "").Trim(), token, StringComparison.Ordinal));
                if (room is null)
                {
                    var available = home.Rooms.Select(r => r.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Take(12).ToList();
                    return (null, $"房间「{token}」不在当前家庭里，可选：{string.Join("、", available)}（也可以直接传房间 ID）");
                }
                if (!roomIds.Contains(room.Id)) roomIds.Add(room.Id);
            }
        }

        string? iconKey = null;
        var iconRaw = ReadString(obj, "icon");
        if (iconRaw.Length == 0) iconRaw = ReadString(obj, "icon_key");
        if (iconRaw.Length == 0) iconRaw = ReadString(obj, "iconKey");
        if (iconRaw.Length > 0)
        {
            iconKey = SceneDraftFactory.NormalizeIconKey(iconRaw);
            if (iconKey is null)
                return (null, $"不认识的图标「{iconRaw}」，可选 key：{string.Join("、", SceneDraftFactory.PresetSceneIcons.Select(i => i.Key))}");
        }

        if (aliases is null && whole is null && roomIds is null && push is null && iconKey is null)
            return (null, "settings 里没有可识别的字段：可用 aliases、whole_home、rooms、enable_push、icon");
        return (new SceneDraftFactory.ManualSceneSettings(aliases, whole, roomIds, push, iconKey), null);
    }
}
