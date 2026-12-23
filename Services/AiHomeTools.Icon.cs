// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Media;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>一次「网上搜图换图标」的目标：作用域 + key + 展示名，写进 CustomIconStore 用。</summary>
public sealed record AiIconTarget(string Scope, string Key, string Label, string KindLabel)
{
    /// <summary>换图前这个对象正在用的图标（有自定义图标优先，其次设备真机图）；拿不到为空，对比图里显示占位。</summary>
    public IImage? BeforeImage { get; init; }

    /// <summary>设备线稿回退用的图标 key（设备目标才有）。</summary>
    public string? IconKey { get; init; }

    /// <summary>设备所属房间（选对象弹窗按房间分组、搜索用）。</summary>
    public string? RoomName { get; init; }
}

public static partial class AiHomeTools
{
    /// <summary>
    /// 交互类工具：搜网上图片，在对话里铺候选格子。
    /// 用户只是要图片时只传 query（不需要任何本地房间 / 设备）；明确要给某对象换图标时才传 target / kind。
    /// 只改本机图标、不控制设备，所以不受「允许控制设备」开关限制，始终下发给模型。
    /// </summary>
    public static IReadOnlyList<AiToolSpec> IconSpecs { get; } =
    [
        new("search_icon_from_web",
            "从网上搜图片。用户只是说「找一张 XX 的图片 / 来几张 XX 壁纸」时只传 query，直接搜，不要先查房间或设备，也不要把图片硬当成图标；"
            + "这时如果用户的话里明确点名了家里某台设备 / 某个房间 / 场景（比如「给我找一张小米音箱Pro的图片」，设备清单里对应「小爱音箱Pro」），把清单里那个对象的真实名称填进 suggest_targets（找到多个候选或拿不准是哪个时就把它们都填上，卡片会逐个列出来让用户选）；只是泛泛要图或清单里没有对应对象就不要填，不要硬凑。"
            + "只有用户明确说「把 XX 的图标换成网上的图 / 给 XX 换个图标」时才传 target（设备名 / 房间名 / 场景名）和 kind（device 设备、room 房间、scene 场景 / 自动化）。"
            + "工具会在对话里列出搜到的候选图，用户可以在卡片上另存为、存到图标库，或选一个设备 / 房间 / 场景设为图标（可换一批、可关闭）；之后按工具返回简短告诉用户即可，搜不到或关闭如实说，不要自己编图片地址。",
            """
            {"type":"object","properties":{"query":{"type":"string","description":"网上搜索图片的关键词，如「电竞房 图片」「空调 图标」「客厅 简约图标」"},"suggest_targets":{"type":"array","items":{"type":"string"},"description":"可选：只是找图、但用户话里明确提到家里某个对象时，填本地清单里最匹配的一个或多个真实设备名 / 房间名 / 场景名，按可能性从高到低、最多 3 个；找到多个或拿不准是哪个就都填，卡片会并排列出来让用户点选；必须和清单名字对得上（品牌口语差异可自行对应到那一台），不确定或没有对应对象就不要填"},"suggest_kind":{"type":"string","enum":["device","room","scene"],"description":"可选：suggest_targets 的类型；device 设备、room 房间、scene 场景 / 自动化。不填会自动按本地清单核对是哪一类"},"target":{"type":"string","description":"可选：只有用户明确要给某个对象换图标时才填设备名（可用「房间+设备名」）、房间名或场景 / 自动化名"},"kind":{"type":"string","enum":["device","room","scene"],"description":"可选：目标类型，配合 target 使用；device 设备（默认）、room 房间、scene 场景 / 自动化"}},"required":["query"]}
            """),
    ];

    /// <summary>
    /// 把模型发来的 query / target / kind 翻成本地真实目标：
    /// 只搜图（target 为空）时 target 返回 null，不碰本地清单；给了 target 才按设备 / 房间 / 场景解析，
    /// 重名返回候选让模型问清楚，不擅自挑一个。
    /// </summary>
    public static bool TryResolveIconTarget(
        AiToolCall call, AiHomeSnapshot snapshot, string? userText,
        out AiIconTarget? target, out string query, out string error)
    {
        target = null;
        error = "";

        var args = ParseArgs(call.ArgumentsJson);
        query = ReadString(args, "query");
        var name = ReadString(args, "target");
        if (name.Length == 0) name = ReadString(args, "name");

        // 通用搜图：只要关键词，完全不依赖家里有哪些房间 / 设备
        if (name.Length == 0)
        {
            if (query.Length == 0)
            {
                error = "缺少 query（要搜什么图片）";
                return false;
            }
            return true;
        }

        var kindRaw = ReadString(args, "kind").ToLowerInvariant();
        var kind = kindRaw switch
        {
            "" or "device" or "设备" => "device",
            "room" or "房间" => "room",
            "scene" or "场景" or "自动化" => "scene",
            _ => "",
        };
        if (kind.Length == 0)
            error = "kind 只能是 device（设备）、room（房间）或 scene（场景 / 自动化）";
        else
        {
            bool ok = kind == "device"
                ? TryResolveDeviceTarget(snapshot, name, userText, out target, out error)
                : kind == "room"
                    ? TryResolveRoomTarget(snapshot, name, out target, out error)
                    : TryResolveSceneTarget(snapshot, name, out target, out error);
            if (!ok) return false;
        }

        // 没给关键词就用解析后的真实对象名兜底（口语别名也能搜对）
        if (query.Length == 0) query = (target?.Label ?? name) + " 图标";
        return error.Length == 0;
    }

    /// <summary>把当前家庭的设备 / 房间 / 场景展开成可用作图标的目标（供搜图卡片里用户自己挑对象）。</summary>
    public static IReadOnlyList<AiIconTarget> EnumerateIconTargets(AiHomeSnapshot snapshot)
    {
        var list = new List<AiIconTarget>();
        foreach (var device in snapshot.Devices)
        {
            if (string.IsNullOrWhiteSpace(device.Did)) continue;
            var (scope, key) = CustomIconStore.DeviceTarget(device);
            list.Add(new AiIconTarget(scope, key, device.Name, "设备")
            {
                BeforeImage = device.CustomIcon?.Image ?? device.Icon,
                IconKey = device.IconKey,
                RoomName = device.RoomName,
            });
        }
        foreach (var room in snapshot.Devices.Select(d => d.RoomName ?? "").Where(r => r.Length > 0).Distinct(StringComparer.Ordinal).OrderBy(r => r, StringComparer.CurrentCulture))
            list.Add(new AiIconTarget(CustomIconStore.RoomScope, room, room, "房间")
            {
                BeforeImage = CustomIconStore.Get(CustomIconStore.RoomScope, room)?.Image
            });
        foreach (var scene in snapshot.Scenes.Where(s => !string.IsNullOrWhiteSpace(s.SceneId)))
            list.Add(new AiIconTarget(CustomIconStore.SceneScope, scene.SceneId!, scene.Name, scene.IsAutomation ? "自动化" : "场景")
            {
                BeforeImage = CustomIconStore.Get(CustomIconStore.SceneScope, scene.SceneId!)?.Image
            });
        return list;
    }

    private static bool TryResolveDeviceTarget(
        AiHomeSnapshot snapshot, string name, string? userText, out AiIconTarget? target, out string error)
    {
        target = null;
        error = "";

        var matches = ResolveDevices(snapshot.Devices, name, userText);
        if (matches.Count == 0)
        {
            error = snapshot.Devices.Count == 0
                ? "当前没有设备清单，换不了设备图标"
                : $"没找到设备「{name}」，先用 list_devices 看设备名";
            return false;
        }
        if (matches.Count > 1)
        {
            error = $"「{name}」匹配到 {matches.Count} 台设备：{string.Join("、", matches.Select(DeviceLabel))}，名字要更具体或先问用户是哪一台";
            return false;
        }

        var device = matches[0];
        if (string.IsNullOrWhiteSpace(device.Did))
        {
            error = $"「{device.Name}」缺少设备标识，换不了图标";
            return false;
        }

        var (scope, key) = CustomIconStore.DeviceTarget(device);
        var before = device.CustomIcon?.Image ?? device.Icon;
        target = new AiIconTarget(scope, key, device.Name, "设备图标")
        {
            BeforeImage = before,
            IconKey = device.IconKey,
            RoomName = device.RoomName,
        };
        return true;
    }

    /// <summary>
    /// 通用搜图时模型给出的推荐替换对象（suggest_targets / suggest_kind，兼容旧的 suggest_target）：
    /// 模型先对照本地清单选出一个或多个最匹配的候选，这里逐个做本地核对——只保留清单里真实存在且能唯一确定的
    /// 设备 / 房间 / 场景；没填、名字对不上或重名分不清的丢掉，不靠猜、不强行匹配。
    /// </summary>
    public static IReadOnlyList<AiIconTarget> ReadSuggestedIconTargets(AiToolCall call, AiHomeSnapshot snapshot)
    {
        var args = ParseArgs(call.ArgumentsJson);
        var names = ReadStringArray(args, "suggest_targets");
        if (names.Count == 0)
        {
            var single = ReadString(args, "suggest_target");
            if (single.Length > 0) names.Add(single);
        }
        if (names.Count == 0) return [];

        var kindRaw = ReadString(args, "suggest_kind").ToLowerInvariant();
        var kind = kindRaw switch
        {
            "" => "auto",
            "device" or "设备" => "device",
            "room" or "房间" => "room",
            "scene" or "场景" or "自动化" => "scene",
            _ => "",
        };
        if (kind.Length == 0) return [];

        var result = new List<AiIconTarget>();
        foreach (var name in names)
        {
            var resolved = ResolveSuggestedOne(name, kind, snapshot);
            if (resolved is null) continue;
            if (result.Any(t => t.Scope == resolved.Scope && string.Equals(t.Key, resolved.Key, StringComparison.Ordinal))) continue;
            result.Add(resolved);
            if (result.Count >= 4) break;
        }
        return result;
    }

    private static AiIconTarget? ResolveSuggestedOne(string name, string kind, AiHomeSnapshot snapshot)
    {
        if (kind == "auto")
        {
            // 先按全名 / 房间+名字精确对：唯一命中就直接用（重名分不清则丢掉）
            var key = NormalizeQuery(name);
            var exact = EnumerateIconTargets(snapshot)
                .Where(t => NormalizeQuery(t.Label) == key
                            || (t.Scope == CustomIconStore.DeviceScope
                                && NormalizeQuery((t.RoomName ?? "") + t.Label) == key))
                .ToList();
            if (exact.Count > 0) return exact.Count == 1 ? exact[0] : null;

            // 没有精确命中：同一名字只能唯一落到某一种对象才采用，设备 / 房间重名分不清就丢掉
            var hits = new List<AiIconTarget>();
            if (TryResolveDeviceTarget(snapshot, name, null, out var device, out _) && device is not null) hits.Add(device);
            if (TryResolveRoomTarget(snapshot, name, out var room, out _) && room is not null) hits.Add(room);
            if (TryResolveSceneTarget(snapshot, name, out var scene, out _) && scene is not null) hits.Add(scene);
            return hits.Count == 1 ? hits[0] : null;
        }

        AiIconTarget? target;
        string error;
        var ok = kind == "device"
            ? TryResolveDeviceTarget(snapshot, name, null, out target, out error)
            : kind == "room"
                ? TryResolveRoomTarget(snapshot, name, out target, out error)
                : TryResolveSceneTarget(snapshot, name, out target, out error);
        return ok ? target : null;
    }

    private static bool TryResolveRoomTarget(AiHomeSnapshot snapshot, string name, out AiIconTarget? target, out string error)
    {
        target = null;
        error = "";
        var rooms = ResolveRooms(snapshot.Devices, name);
        if (rooms.Count == 0)
        {
            var all = snapshot.Devices.Select(d => RoomKey(d.RoomName))
                .Where(r => r.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(r => r, StringComparer.CurrentCulture)
                .ToList();
            error = all.Count > 0
                ? $"没找到房间「{name}」；现有房间：{string.Join("、", all)}。按现有房间名再试"
                : $"没找到房间「{name}」；当前家庭没有房间清单";
            return false;
        }
        if (rooms.Count > 1)
        {
            error = $"「{name}」匹配到 {rooms.Count} 个房间：{string.Join("、", rooms)}，名字要更具体";
            return false;
        }

        target = new AiIconTarget(CustomIconStore.RoomScope, rooms[0], rooms[0], "房间图标")
        {
            BeforeImage = CustomIconStore.Get(CustomIconStore.RoomScope, rooms[0])?.Image,
        };
        return true;
    }

    private static bool TryResolveSceneTarget(AiHomeSnapshot snapshot, string name, out AiIconTarget? target, out string error)
    {
        target = null;
        error = "";
        var key = NormalizeQuery(name);

        var all = snapshot.Scenes.Where(s => !string.IsNullOrWhiteSpace(s.SceneId)).ToList();
        var hits = all.Where(s => NormalizeQuery(s.Name) == key).ToList();
        if (hits.Count == 0 && key.Length > 0)
            hits = all.Where(s => NormalizeQuery(s.Name).Contains(key, StringComparison.Ordinal)).ToList();

        if (hits.Count == 0)
        {
            error = all.Count > 0
                ? $"没找到场景或自动化「{name}」，先用 list_scenes 看准确名字"
                : $"没找到场景或自动化「{name}」；当前家庭没有场景清单";
            return false;
        }
        if (hits.Count > 1)
        {
            error = $"「{name}」匹配到 {hits.Count} 条：{string.Join("、", hits.Select(s => s.Name))}，名字要更具体";
            return false;
        }

        var scene = hits[0];
        var kindLabel = scene.IsAutomation ? "自动化图标" : "场景图标";
        target = new AiIconTarget(CustomIconStore.SceneScope, scene.SceneId, scene.Name, kindLabel)
        {
            BeforeImage = CustomIconStore.Get(CustomIconStore.SceneScope, scene.SceneId)?.Image,
        };
        return true;
    }
}