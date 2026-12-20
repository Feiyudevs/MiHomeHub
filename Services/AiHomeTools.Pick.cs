// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>勾选卡里的一枚候选：设备名或自定义选项，带一行补充说明。</summary>
public sealed record AiPickOption(string Name, string Label, string Detail);

/// <summary>
/// 一次「问用户」的请求：标题、单选还是多选、候选列表；
/// AllowInput 为 true 时卡片带输入框，用户可以不打勾、直接填内容。
/// </summary>
public sealed record AiPickRequest(
    string Title, bool Multi, IReadOnlyList<AiPickOption> Options, bool AllowInput = false, string InputHint = "");

public static partial class AiHomeTools
{
    /// <summary>
    /// 把模型发来的 ask_user_select 参数翻成选择卡内容。三种用法可混用：
    /// ① 设备勾选：room + type 由本地设备清单直接列全（不靠模型逐台报名），或 devices 明确列出；
    /// ② 自定义选项：options（字符串或 {label, detail}），用于让用户在几个方案 / 取值里选；
    /// ③ 自由输入：input:true 带输入框，可单独用（只给 title）也可和选项并存。
    /// 解析失败返回 false，由调用方把原因按工具失败回给模型，让它换参数再来。
    /// </summary>
    public static bool TryBuildPickRequest(
        AiToolCall call, AiHomeSnapshot snapshot, out AiPickRequest? request, out string error)
    {
        request = null;
        error = "";

        var args = ParseArgs(call.ArgumentsJson);
        var title = ReadString(args, "title");
        var multi = ReadBool(args, "multi") ?? true;
        var inputHint = ReadString(args, "input_hint");
        var allowInput = (ReadBool(args, "input") ?? false) || inputHint.Length > 0;
        var rawOptions = ParsePickOptions(args["options"]);
        var devices = ReadStringArray(args, "devices");
        var room = ReadString(args, "room");
        var type = ReadString(args, "type");
        if (type.Length == 0) type = "灯";

        List<AiPickOption> options;
        if (rawOptions.Count > 0)
        {
            if (title.Length == 0)
            {
                error = "ask_user_select 缺少 title（要问用户什么）";
                return false;
            }
            options = rawOptions;
        }
        else if (devices.Count > 0 || room.Length > 0)
        {
            if (!TryBuildDeviceOptions(snapshot, devices, room, type, out options, out error)) return false;
        }
        else if (allowInput)
        {
            if (title.Length == 0)
            {
                error = "ask_user_select 缺少 title（要问用户什么）";
                return false;
            }
            options = [];
        }
        else
        {
            error = "ask_user_select 要给 room / devices（列设备勾选）、options（自定义选项）或 input:true（让用户输入）";
            return false;
        }

        if (title.Length == 0)
            title = room.Length > 0 ? $"{room}里要控制哪些{type}？" : "要控制哪些设备？";
        if (allowInput && inputHint.Length == 0) inputHint = "也可以直接输入…";
        request = new AiPickRequest(title, multi, options, allowInput, inputHint);
        return true;
    }

    /// <summary>按设备清单生成勾选候选：devices 优先，其次按 room + type 列出整个房间。</summary>
    private static bool TryBuildDeviceOptions(
        AiHomeSnapshot snapshot, List<string> devices, string room, string type,
        out List<AiPickOption> options, out string error)
    {
        options = [];
        error = "";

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
        else
        {
            picked = FindRoomDevices(snapshot.Devices, room, type);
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

        options = picked
            .OrderBy(d => d.Name, StringComparer.CurrentCulture)
            .Select(d => new AiPickOption(d.Name, d.Name, PickDetail(d)))
            .ToList();
        return true;
    }

    /// <summary>自定义选项：字符串直接当标签；对象认 label / name / text 与可选的 detail / desc。</summary>
    private static List<AiPickOption> ParsePickOptions(JsonNode? node)
    {
        var list = new List<AiPickOption>();
        if (node is not JsonArray arr) return list;
        foreach (var item in arr)
        {
            if (item is JsonValue v && v.TryGetValue<string>(out var text))
            {
                text = text.Trim();
                if (text.Length > 0) list.Add(new AiPickOption(text, text, ""));
                continue;
            }
            if (item is not JsonObject obj) continue;
            var label = ReadString(obj, "label");
            if (label.Length == 0) label = ReadString(obj, "name");
            if (label.Length == 0) label = ReadString(obj, "text");
            if (label.Length == 0) continue;
            var detail = ReadString(obj, "detail");
            if (detail.Length == 0) detail = ReadString(obj, "desc");
            list.Add(new AiPickOption(label, label, detail));
        }
        return list;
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