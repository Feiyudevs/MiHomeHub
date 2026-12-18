// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>勾选卡里的一枚候选设备。</summary>
public sealed record AiPickOption(string Name, string Label, string Detail);

/// <summary>一次「让用户选设备」的请求：标题、单选还是多选、候选列表。</summary>
public sealed record AiPickRequest(string Title, bool Multi, IReadOnlyList<AiPickOption> Options);

public static partial class AiHomeTools
{
    /// <summary>
    /// 把模型发来的 ask_user_select 参数翻成勾选卡内容。
    /// <para>
    /// 房间里的灯由本地设备清单直接列全（不靠模型逐台报名），这样「书房的灯」不会漏掉任何一盏。
    /// 解析失败返回 false，由调用方把原因按工具失败回给模型，让它换参数再来。
    /// </para>
    /// </summary>
    public static bool TryBuildPickRequest(
        AiToolCall call, AiHomeSnapshot snapshot, out AiPickRequest? request, out string error)
    {
        request = null;
        error = "";

        var args = ParseArgs(call.ArgumentsJson);
        var title = ReadString(args, "title");
        var multi = ReadBool(args, "multi") ?? true;
        var devices = ReadStringArray(args, "devices");
        var room = ReadString(args, "room");
        var type = ReadString(args, "type");
        if (type.Length == 0) type = "灯";

        var picked = new List<MijiaDevice>();
        if (devices.Count > 0)
        {
            foreach (var name in devices)
            {
                var matches = ResolveDevices(snapshot.Devices, name);
                if (matches.Count == 0)
                {
                    error = $"没找到设备「{name}」，先用 list_devices 看设备名";
                    return false;
                }
                if (matches.Count > 1)
                {
                    error = $"「{name}」匹配到 {matches.Count} 台：{string.Join("、", matches.Select(DeviceLabel))}，名字要更具体";
                    return false;
                }
                if (!picked.Contains(matches[0])) picked.Add(matches[0]);
            }
        }
        else if (room.Length > 0)
        {
            picked = FindRoomDevices(snapshot.Devices, room, type);
        }
        else
        {
            error = "ask_user_select 要给 room（列出该房间全部灯）或 devices（明确列哪些设备）";
            return false;
        }

        if (picked.Count == 0)
        {
            var rooms = snapshot.Devices.Select(d => RoomKey(d.RoomName))
                .Where(r => r.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(r => r, StringComparer.CurrentCulture)
                .ToList();
            error = rooms.Count > 0
                ? $"{room}里没找到「{type}」设备；现有房间：{string.Join("、", rooms)}。按现有房间名再试，或问用户是哪个房间"
                : $"{room}里没找到「{type}」设备；当前家庭没有房间清单";
            return false;
        }

        var options = picked
            .OrderBy(d => d.Name, StringComparer.CurrentCulture)
            .Select(d => new AiPickOption(d.Name, d.Name, PickDetail(d)))
            .ToList();
        if (title.Length == 0)
            title = room.Length > 0 ? $"{room}里要控制哪些{type}？" : "要控制哪些设备？";
        request = new AiPickRequest(title, multi, options);
        return true;
    }

    /// <summary>按房间 + 类型筛候选：房间精确匹配优先，没有再按包含；「全屋」表示不限房间。</summary>
    private static List<MijiaDevice> FindRoomDevices(IReadOnlyList<MijiaDevice> devices, string room, string type)
    {
        var key = Clean(room);
        var allRooms = key is "全屋" or "所有" or "全部" or "所有房间" or "家里";

        var eligible = devices
            .Where(d => !d.IsLockLike && !d.IsSplitChild && !d.IsChannelCard)
            .Where(d => MatchesPickType(d, type))
            .ToList();
        if (allRooms) return PreferSingles(eligible);

        // 先按现有房间名和同义叫法解析（「主卧室」→「主卧」、「厕所」→「卫生间」、「餐厅」→「客餐厅」）
        var matchedRooms = ResolveRooms(devices, room);
        if (matchedRooms.Count == 0) return [];
        return PreferSingles(eligible
            .Where(d => matchedRooms.Contains(RoomKey(d.RoomName), StringComparer.Ordinal))
            .ToList());
    }

    /// <summary>有单灯就只列单灯，灯组只在没有单灯时兜底，免得同一批灯出现两遍。</summary>
    private static List<MijiaDevice> PreferSingles(List<MijiaDevice> devices)
    {
        var singles = devices.Where(d => !d.IsGroup).ToList();
        return singles.Count > 0 ? singles : devices;
    }

    private static string PickDetail(MijiaDevice device)
    {
        var state = device.IsOnline ? CompactState(device) : "离线";
        return $"{device.RoomName} · {TypeLabel(device)} · {state}";
    }

    private static bool MatchesPickType(MijiaDevice device, string type)
    {
        var key = Clean(type);
        if (key is "" or "灯" or "灯光" or "照明")
            return device.IsLightLike || device.IsLight;

        var label = TypeLabel(device);
        if (label == "设备") return key is "设备";
        return Clean(label) == key || Contains(label, key);
    }
}
