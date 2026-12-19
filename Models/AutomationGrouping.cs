// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace MiHomeHub.Models;

/// <summary>
/// 自动化的触发方式大类：智能页把几十条自动化按它分组。
/// 只读云端已有的触发报文，用户不用手工打标签。
/// </summary>
public enum AutomationTriggerKind
{
    /// <summary>timer 触发：每天几点 / 每周几。</summary>
    Timed,

    /// <summary>无线开关、旋钮、遥控这类按一下触发的设备。</summary>
    Button,

    /// <summary>人体、门磁、燃气、温湿度这类靠状态变化触发的传感器。</summary>
    Sensor,

    /// <summary>小爱语音训练出来的自动化，src 多为 user，名称里带「语音」。</summary>
    Voice,

    /// <summary>其余：灯的开关状态变化触发、报文认不出的设备等。</summary>
    Other
}

/// <summary>
/// 自动化分组规则：分类、组名、组内排序键。
/// 判断只看触发源（src / 设备型号 / 设备名），同一份报文每次算出来的组必须一样。
/// </summary>
public static class AutomationGrouping
{
    /// <summary>组在页面上的固定顺序：按时间最常用放最前，「其他」兜底放最后。</summary>
    public static readonly AutomationTriggerKind[] DisplayOrder =
    [
        AutomationTriggerKind.Timed,
        AutomationTriggerKind.Button,
        AutomationTriggerKind.Sensor,
        AutomationTriggerKind.Voice,
        AutomationTriggerKind.Other
    ];

    public static string Title(AutomationTriggerKind kind) => kind switch
    {
        AutomationTriggerKind.Timed => "按时间",
        AutomationTriggerKind.Button => "按键 · 遥控",
        AutomationTriggerKind.Sensor => "传感器",
        AutomationTriggerKind.Voice => "语音",
        _ => "其他"
    };

    // 按键类关键词。注意顺序：先认按键再认传感器 —— 米家的无线开关型号常叫 lumi.sensor_switch，
    // 只按英文 sensor 判会把它错分进传感器。
    private static readonly string[] ButtonWords =
    [
        "无线开关", "开关", "旋钮", "遥控", "按键", "单键", "双键", "三键", "四键", "五键", "六键",
        "单开", "双开", "三开", "四开", "面板", "魔方", "门铃", "手环", "贴墙"
    ];

    private static readonly string[] ButtonTokens =
        ["switch", "button", "remote", "knob", "cube", "wireless"];

    private static readonly string[] SensorWords =
    [
        "传感器", "人体", "有人", "门磁", "门窗", "燃气", "烟雾", "烟感", "水浸", "漏水", "浸水",
        "温湿度", "温度", "湿度", "光照", "照度", "红外", "雷达", "报警"
    ];

    private static readonly string[] SensorTokens =
        ["motion", "magnet", "smoke", "gas", "water", "temp", "humidity", "illumination"];

    private static readonly string[] VoiceWords = ["语音", "小爱", "音箱", "天猫精灵"];

    /// <summary>
    /// 判断一条自动化的触发方式。定时优先（同一时刻还有别的条件也仍是「按时间」），
    /// 其次看设备触发是按键还是传感器，最后用名称兜住语音。
    /// </summary>
    /// <param name="findDevice">按 did 找本机设备（型号、改名后的名称更准）；没有设备清单时传 null。</param>
    public static AutomationTriggerKind Classify(MijiaScene scene, Func<string?, MijiaDevice?>? findDevice = null)
    {
        var triggers = scene.Triggers;

        if (triggers.Any(t => Is(t.Src, "timer")))
            return AutomationTriggerKind.Timed;

        var deviceTriggers = triggers.Where(t => Is(t.Src, "device")).ToList();
        if (deviceTriggers.Count > 0)
        {
            // 只看设备本身（名称 / 型号）：触发条件的名字多是「单击 / 开」这类动作词，
            // 混进来会把「灯被打开」也判成按键
            var parts = new List<string>(deviceTriggers.Count * 3);
            foreach (var t in deviceTriggers)
            {
                var device = findDevice?.Invoke(t.DeviceDid);
                parts.Add(device?.Name ?? "");
                parts.Add(device?.Model ?? "");
                parts.Add(t.Extra?.DeviceName ?? "");
                parts.Add(t.Extra?.Model ?? "");
            }

            var text = string.Join(' ', parts);
            if (HasAny(text, ButtonWords) || HasAny(text, ButtonTokens)) return AutomationTriggerKind.Button;
            if (HasAny(text, SensorWords) || HasAny(text, SensorTokens)) return AutomationTriggerKind.Sensor;

            // 小爱音箱上收到的事件（语音指令）也算语音
            if (HasAny(string.Join(' ', parts.Append(scene.Name)), VoiceWords))
                return AutomationTriggerKind.Voice;

            return AutomationTriggerKind.Other;
        }

        // src=user：小爱语音训练进来的那批，名字里一定有「语音」；剩下的就是纯手动
        var voiceText = string.Join(' ', triggers.Select(t => t.Name).Append(scene.Name));
        return HasAny(voiceText, VoiceWords) ? AutomationTriggerKind.Voice : AutomationTriggerKind.Other;
    }

    /// <summary>
    /// 定时触发在一天里的位置（分钟），用于组内按时间轴排序。
    /// 不是定时、cron 认不出（倒计时之类）或没有时间点时返回 -1。
    /// </summary>
    public static int TimeOfDay(MijiaScene scene)
    {
        foreach (var t in scene.Triggers)
        {
            if (!Is(t.Src, "timer")) continue;
            if (!TryParseCron(CronOf(t), out var hour, out var minute)) continue;
            return hour * 60 + minute;
        }

        return -1;
    }

    /// <summary>按房间分类时，找不到任何设备归属的自动化都收进这一组。</summary>
    public const string NoRoom = "未分配房间";

    /// <summary>组内排序用的「设备名」：优先第一个设备触发源的名字，其次定时 / 手动触发名，最后场景名。</summary>
    public static string SortName(MijiaScene scene)
    {
        var deviceTrigger = scene.Triggers.FirstOrDefault(t => Is(t.Src, "device"));
        if (deviceTrigger != null)
        {
            var name = deviceTrigger.Extra?.DeviceName;
            if (!string.IsNullOrWhiteSpace(name)) return name!;
            if (!string.IsNullOrWhiteSpace(deviceTrigger.Name)) return deviceTrigger.Name;
        }

        var other = scene.Triggers.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Name));
        return other?.Name ?? scene.Name;
    }

    /// <summary>
    /// 自动化归属的房间：优先触发设备（谁触发就归谁那间房），没有设备触发就看执行条件，
    /// 再退到第一条动作作用的设备（定时自动化通常靠它归位）；都认不出就归「未分配房间」。
    /// </summary>
    /// <param name="findDevice">按 did 找本机设备（房间名来自设备）；没有设备清单时传 null。</param>
    public static string RoomOf(MijiaScene scene, Func<string?, MijiaDevice?>? findDevice = null)
    {
        if (findDevice != null)
        {
            foreach (var t in scene.Triggers)
            {
                if (!Is(t.Src, "device")) continue;
                var room = RoomOfDid(findDevice, t.DeviceDid);
                if (!string.IsNullOrWhiteSpace(room)) return room!;
            }

            if (scene.Condition?.Conditions is { } conditions)
            {
                foreach (var c in conditions)
                {
                    var room = RoomOfDid(findDevice, c.DeviceDid);
                    if (!string.IsNullOrWhiteSpace(room)) return room!;
                }
            }

            foreach (var action in scene.Actions)
            {
                var room = RoomOfDid(findDevice, action.TargetDid);
                if (!string.IsNullOrWhiteSpace(room)) return room!;
                foreach (var write in action.Writes)
                {
                    room = RoomOfDid(findDevice, write.Did);
                    if (!string.IsNullOrWhiteSpace(room)) return room!;
                }
                foreach (var did in action.FilterDids)
                {
                    room = RoomOfDid(findDevice, did);
                    if (!string.IsNullOrWhiteSpace(room)) return room!;
                }
            }
        }

        return NoRoom;
    }

    private static string? RoomOfDid(Func<string?, MijiaDevice?> findDevice, string? did)
    {
        if (string.IsNullOrWhiteSpace(did)) return null;
        var room = findDevice(did)?.RoomName;
        return string.IsNullOrWhiteSpace(room) ? null : room;
    }

    private static bool Is(string? a, string b) => string.Equals(a, b, StringComparison.Ordinal);

    private static bool HasAny(string text, string[] words) =>
        text.Length > 0 && words.Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));

    /// <summary>定时触发里的 cron：多数是纯字符串，个别版本包了一层对象。</summary>
    private static string? CronOf(SceneTrigger trigger)
    {
        if (trigger.ValueJson is { } el)
        {
            return el.ValueKind switch
            {
                JsonValueKind.String => el.GetString(),
                JsonValueKind.Object when el.TryGetProperty("cron", out var cron) => cron.ToString(),
                JsonValueKind.Undefined or JsonValueKind.Null => null,
                _ => el.ToString()
            };
        }

        return string.IsNullOrWhiteSpace(trigger.Value) ? null : trigger.Value;
    }

    /// <summary>cron 取时与分：秒 分 时 日 月 周（米家定时固定六段）。</summary>
    private static bool TryParseCron(string? cron, out int hour, out int minute)
    {
        hour = minute = 0;
        var seg = cron?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (seg is not { Length: >= 6 }) return false;
        return int.TryParse(seg[2], out hour) && hour is >= 0 and <= 23
            && int.TryParse(seg[1], out minute) && minute is >= 0 and <= 59;
    }
}
