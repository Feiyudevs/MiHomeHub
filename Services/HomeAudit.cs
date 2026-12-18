// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>体检/巡检里的一条发现：分类、严重度、一句话结论、依据、建议怎么办。</summary>
public sealed record AuditFinding(string Category, string Severity, string Title, string Detail, string Suggestion);

/// <summary>
/// 全屋静态体检：只看本地快照（设备清单 + 场景），不额外调云端接口。
/// 规则侧不依赖模型，保证同一份快照每次体检结论一致；模型只负责把结论讲成人话、按用户选择去修。
/// </summary>
public static class HomeAudit
{
    /// <summary>真实设备：排除设备组卡、拆分通道卡这类虚拟条目，免得离线/覆盖率统计翻倍。</summary>
    public static bool IsRealDevice(MijiaDevice device)
        => !device.IsGroup && !device.IsSplitChild && !device.IsChannelCard;

    /// <summary>场景里的 did 可能带 .sN 拆分后缀，比对时统一取父 did。</summary>
    public static string BaseDid(string? did)
    {
        var text = (did ?? "").Trim();
        var dot = text.LastIndexOf(".s", StringComparison.Ordinal);
        return dot > 0 ? text[..dot] : text;
    }

    /// <summary>全量体检：离线、低电量/耗材、场景引用失效、空动作、重复场景、停用自动化、未覆盖的灯。</summary>
    public static List<AuditFinding> Analyze(AiHomeSnapshot snapshot)
    {
        var real = snapshot.Devices.Where(IsRealDevice).ToList();
        var findings = new List<AuditFinding>();
        findings.AddRange(BuildOfflineFinding(real));
        findings.AddRange(BuildConsumableFinding(real));

        var byDid = new Dictionary<string, MijiaDevice>(StringComparer.Ordinal);
        foreach (var device in snapshot.Devices)
        {
            var did = (device.Did ?? "").Trim();
            if (did.Length == 0) continue;
            byDid.TryAdd(did, device);
            var baseDid = BaseDid(did);
            if (baseDid != did) byDid.TryAdd(baseDid, device);
        }

        var referenced = new HashSet<string>(StringComparer.Ordinal);
        var sceneTargets = new Dictionary<MijiaScene, List<SceneTarget>>(ReferenceEqualityComparer.Instance);
        var offlineSceneRefs = new List<string>();

        foreach (var scene in snapshot.Scenes)
        {
            var targets = CollectTargets(scene);
            sceneTargets[scene] = targets;

            var missing = targets
                .Where(t => t.Did.Length == 0 || Lookup(byDid, t.Did) is null)
                .Select(t => string.IsNullOrWhiteSpace(t.Name) ? t.Did : t.Name!)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (missing.Count > 0)
            {
                findings.Add(new AuditFinding(
                    "scene", "high",
                    $"场景「{scene.Name}」引用了不存在的设备",
                    $"动作里的「{string.Join("、", missing.Take(5))}」不在当前设备清单里（可能已删除或换过设备），执行到这一步会失效。",
                    "用 update_scene 把这些步骤换成现有设备，或按现有设备重建；不能自动删除，要删这条场景只能让用户在界面右键删除。"));
            }

            var actionCount = (scene.Action?.Actions.Count ?? 0) + (scene.ElseAction?.Actions.Count ?? 0);
            if (actionCount == 0)
            {
                findings.Add(new AuditFinding(
                    "scene", "medium",
                    $"场景「{scene.Name}」没有动作",
                    "这条场景/自动化建出来后没有可执行的步骤，点了或触发了也不会有任何效果。",
                    "如果是自动化，用 update_scene 补上 actions；如果是多余的空场景，告诉用户可以在界面右键删除。"));
            }

            foreach (var target in targets)
            {
                referenced.Add(BaseDid(target.Did));
                var device = Lookup(byDid, target.Did);
                if (device is not null && !device.IsOnline)
                {
                    var line = $"场景「{scene.Name}」→ {DeviceLabel(device)}";
                    if (!offlineSceneRefs.Contains(line)) offlineSceneRefs.Add(line);
                }
            }
        }

        if (offlineSceneRefs.Count > 0)
        {
            findings.Add(new AuditFinding(
                "scene", "medium",
                $"{offlineSceneRefs.Count} 处场景步骤用到离线设备",
                $"{string.Join("；", offlineSceneRefs.Take(5))}{(offlineSceneRefs.Count > 5 ? " 等" : "")}。这些步骤现在执行会失败或没反应。",
                "先按设备离线的原因把设备恢复；如果设备已经不用了，用 update_scene 把这些步骤替换或去掉。"));
        }

        // 重复场景：触发（自动化）+ 动作内容（含控制设备）完全相同的两条及以上
        var groups = new Dictionary<string, List<MijiaScene>>(StringComparer.Ordinal);
        foreach (var scene in snapshot.Scenes)
        {
            var targets = sceneTargets[scene];
            if (targets.Count == 0) continue;
            var dids = string.Join(",", targets.Select(t => BaseDid(t.Did)).Where(d => d.Length > 0)
                .Distinct(StringComparer.Ordinal).OrderBy(d => d, StringComparer.Ordinal));
            var kind = scene.IsAutomation ? "a" : "m";
            var trigger = scene.IsAutomation ? (scene.TriggerSummary ?? "") : "";
            var actions = (scene.ActionSummary ?? "").Replace(" ", "", StringComparison.Ordinal);
            var key = $"{kind}|{trigger}|{dids}|{actions}";
            if (!groups.TryGetValue(key, out var list)) groups[key] = list = [];
            list.Add(scene);
        }

        foreach (var group in groups.Values.Where(g => g.Count > 1))
        {
            var names = string.Join("、", group.Select(s => $"「{s.Name}」"));
            findings.Add(new AuditFinding(
                "scene", "medium",
                $"场景{names}内容几乎一样",
                $"这几条{(group[0].IsAutomation ? "自动化的触发条件" : "手动场景")}和控制动作相同，可能重复创建或互相冲突。",
                "留一条常用的即可，多余的可以在界面右键停用或删除；要改其中一条用 update_scene。"));
        }

        // 停用的自动化
        var disabled = snapshot.Scenes.Where(s => s.IsAutomation && !s.Enable).ToList();
        if (disabled.Count > 0)
        {
            findings.Add(new AuditFinding(
                "scene", "low",
                $"{disabled.Count} 条自动化处于停用状态",
                $"{string.Join("、", disabled.Take(6).Select(s => $"「{s.Name}」"))}{(disabled.Count > 6 ? " 等" : "")}，不会被触发。",
                "如果本来就想让它生效，可以用 update_scene 传 enable:true 打开；如果是有意关掉的，忽略即可。"));
        }

        // 从未出现在任何场景里的灯
        var uncovered = real.Where(d => d.IsOnline && (d.IsLightLike || d.IsLight)
                                        && !referenced.Contains(BaseDid(d.Did)))
            .OrderBy(d => d.RoomName, StringComparer.CurrentCulture)
            .ThenBy(d => d.Name, StringComparer.CurrentCulture)
            .ToList();
        if (uncovered.Count > 0)
        {
            findings.Add(new AuditFinding(
                "coverage", "low",
                $"有 {uncovered.Count} 盏灯没有出现在任何场景里",
                $"{string.Join("、", uncovered.Take(8).Select(DeviceLabel))}{(uncovered.Count > 8 ? " 等" : "")}。",
                "如果这些灯平时也用，可以问用户要不要给它们建手动场景或自动化；用户不需要就不用管。"));
        }

        return findings;
    }

    /// <summary>随轮询做的轻量巡检：只看离线与低电量/耗材，不扫场景，适合每天弹一条气泡。</summary>
    public static List<AuditFinding> WatchDevices(IReadOnlyList<MijiaDevice> devices)
    {
        var real = devices.Where(IsRealDevice).ToList();
        var findings = new List<AuditFinding>();
        findings.AddRange(BuildOfflineFinding(real));
        findings.AddRange(BuildConsumableFinding(real));
        return findings;
    }

    /// <summary>引用这台设备的场景/自动化名（按 did 认，忽略 .sN 后缀）。</summary>
    public static List<string> SceneNamesForDevice(IEnumerable<MijiaScene> scenes, MijiaDevice device)
    {
        var own = new HashSet<string>(StringComparer.Ordinal);
        var did = (device.Did ?? "").Trim();
        if (did.Length > 0)
        {
            own.Add(did);
            own.Add(BaseDid(did));
        }

        var names = new List<string>();
        foreach (var scene in scenes)
        {
            if (scene.Name.Length == 0 && scene.SceneId.Length == 0) continue;
            var hit = CollectTargets(scene).Any(t => own.Contains(BaseDid(t.Did)) || own.Contains(t.Did));
            if (hit) names.Add(scene.Name);
        }
        return names;
    }

    /// <summary>故障排查建议：按在线状态、同房间设备、电量/耗材、关联场景给出排好序的步骤。</summary>
    public static List<string> DiagnosisHints(MijiaDevice device, IReadOnlyList<MijiaDevice> roomPeers, int relatedSceneCount)
    {
        var hints = new List<string>();
        if (!device.IsOnline)
        {
            hints.Add("设备离线：先确认设备本身通电/开关开着、电池有电，或插座/空开没有跳闸");
            var offlinePeers = roomPeers.Where(p => !p.IsOnline).ToList();
            if (offlinePeers.Count > 0)
            {
                hints.Add($"同一房间还有 {offlinePeers.Count} 台设备也离线（{string.Join("、", offlinePeers.Take(4).Select(p => p.Name))}）：多半是该房间的路由器、网关或供电问题，先排查网络而不是单台设备");
            }
            else if (roomPeers.Count > 0)
            {
                hints.Add("同房间其他设备在线，问题更可能在这一台：检查电源/电池后长按重置键重新配网");
            }
            else
            {
                hints.Add("这个房间没有其他在线设备可对照：先检查电源/电池，长按重置键重新配网，仍不行联系米家售后");
            }
        }
        else
        {
            hints.Add("设备在线：先重新下发一次控制（set_power / set_light 等）确认是否真的不响应；返回失败再查 get_device_controls 看有没有可写属性");
            hints.Add("手动控制正常但场景不生效时，检查引用它的场景是否启用、动作里写的属性是否正确，可用 update_scene 修");
        }

        var low = device.Consumables.Where(c => c.IsLow).ToList();
        if (low.Count > 0)
        {
            hints.Add($"电量/耗材偏低（{string.Join("、", low.Select(c => $"{c.Desc} {c.Percent}%"))}）：先更换或充电再判断是不是故障");
        }

        if (relatedSceneCount == 0)
            hints.Add("没有任何场景/自动化引用这台设备；如果用户说场景没反应，问题不在这台设备上");

        return hints;
    }

    private static IEnumerable<AuditFinding> BuildOfflineFinding(IReadOnlyList<MijiaDevice> real)
    {
        var offline = real.Where(d => !d.IsOnline).ToList();
        if (offline.Count == 0) yield break;

        var names = offline.Take(8).Select(DeviceLabel).ToList();
        yield return new AuditFinding(
            "device", offline.Count >= 3 ? "high" : "medium",
            $"{offline.Count} 台设备离线",
            $"{string.Join("、", names)}{(offline.Count > 8 ? $" 等 {offline.Count} 台" : "")}。",
            "先看是不是断电、断网或没电；同一个房间多台一起离线，优先查该房间的路由器、网关或供电；单台离线可先检查电源/电池，再长按重置重新配网。");
    }

    private static IEnumerable<AuditFinding> BuildConsumableFinding(IReadOnlyList<MijiaDevice> real)
    {
        var items = new List<string>();
        foreach (var device in real)
        {
            foreach (var item in device.Consumables)
            {
                if (!item.IsLow || !item.HasValue) continue;
                items.Add($"{DeviceLabel(device)} {item.Desc} {item.Percent}%");
            }
        }
        if (items.Count == 0) yield break;

        yield return new AuditFinding(
            "device", "medium",
            $"{items.Count} 项电量/耗材偏低",
            $"{string.Join("、", items.Take(8))}{(items.Count > 8 ? " 等" : "")}。",
            "电量低的换电池或充电；滤芯/刷头/耗材类按提示更换，避免设备因没电离线或效果变差。");
    }

    private static string DeviceLabel(MijiaDevice device)
        => string.IsNullOrWhiteSpace(device.RoomName) ? device.Name : $"{device.RoomName}·{device.Name}";

    private sealed record SceneTarget(string Did, string? Name);

    private static List<SceneTarget> CollectTargets(MijiaScene scene)
    {
        var list = new List<SceneTarget>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in new[] { scene.Action, scene.ElseAction })
        {
            if (group is null) continue;
            foreach (var action in group.Actions)
            {
                var name = action.Payload?.DeviceName;
                Add(action.TargetDid, name);
                foreach (var filter in action.FilterDids) Add(filter, name);
                foreach (var write in action.Writes) Add(write.Did, name);
            }
        }
        return list;

        void Add(string? did, string? name)
        {
            var key = (did ?? "").Trim();
            if (key.Length == 0) return;
            if (seen.Add(key)) list.Add(new SceneTarget(key, name));
            else if (!string.IsNullOrWhiteSpace(name))
            {
                // 同一 did 只留一条，但尽力补上设备名
                var index = list.FindIndex(t => t.Did == key);
                if (index >= 0 && string.IsNullOrWhiteSpace(list[index].Name))
                    list[index] = list[index] with { Name = name };
            }
        }
    }

    private static MijiaDevice? Lookup(Dictionary<string, MijiaDevice> byDid, string did)
    {
        if (byDid.TryGetValue(did, out var hit)) return hit;
        var baseDid = BaseDid(did);
        return byDid.TryGetValue(baseDid, out var parent) ? parent : null;
    }
}
