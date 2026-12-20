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
            + "只有用户明确说「把 XX 的图标换成网上的图 / 给 XX 换个图标」时才传 target（设备名 / 房间名 / 场景名）和 kind（device 设备、room 房间、scene 场景 / 自动化）。"
            + "工具会在对话里列出搜到的候选图，用户可以在卡片上另存为、存到图标库，或选一个设备 / 房间 / 场景设为图标（可换一批、可关闭）；之后按工具返回简短告诉用户即可，搜不到或关闭如实说，不要自己编图片地址。",
            """
            {"type":"object","properties":{"query":{"type":"string","description":"网上搜索图片的关键词，如「电竞房 图片」「空调 图标」「客厅 简约图标」"},"target":{"type":"string","description":"可选：只有用户明确要给某个对象换图标时才填设备名（可用「房间+设备名」）、房间名或场景 / 自动化名"},"kind":{"type":"string","enum":["device","room","scene"],"description":"可选：目标类型，配合 target 使用；device 设备（默认）、room 房间、scene 场景 / 自动化"}},"required":["query"]}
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
                BeforeImage = device.CustomIcon?.Image ?? device.Icon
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
        target = new AiIconTarget(scope, key, device.Name, "设备图标") { BeforeImage = before };
        return true;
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