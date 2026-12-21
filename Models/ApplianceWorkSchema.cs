// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;

namespace MiHomeHub.Models;

/// <summary>家电工作阶段：把规格 / 第三方上报的状态文案归一出来，只用于「工作完成后提醒」。</summary>
public enum ApplianceWorkPhase
{
    Unknown,
    Idle,
    Pending,
    Working,
    Paused,
    Done,
    Fault,
    Off
}

/// <summary>状态文案 → 工作阶段：中文标签与英文原文都认。</summary>
public static class ApplianceWorkState
{
    public static ApplianceWorkPhase Classify(string? label, string? rawLabel, bool? running, double? remainMinutes)
    {
        var text = $"{label} {rawLabel}".Trim();
        if (text.Length > 0)
        {
            var s = text.ToLowerInvariant();
            if (ContainsAny(s, "未知", "unknown")) return ApplianceWorkPhase.Unknown;
            if (ContainsAny(s, "故障", "错误", "异常", "失效", "维修", "fault", "error"))
                return ApplianceWorkPhase.Fault;
            if (ContainsAny(s, "暂停", "取消", "pause", "cancel"))
                return ApplianceWorkPhase.Paused;
            // 预热完成 / 阶段性完成只是中途节点，整段工作还在继续
            var stageNode = ContainsAny(s, "预热", "preheat", "阶段", "stage");
            if (!stageNode && ContainsAny(s, "完成", "结束", "完毕", "finish", "complete", "done"))
                return ApplianceWorkPhase.Done;
            if (ContainsAny(s, "关机", "关闭", "节能", "升级", "休眠", "off", "upgrad", "sleep"))
                return ApplianceWorkPhase.Off;
            // 保温 / 定温 / 降温 / 冷却都是工作结束后的收尾：算 Done，避免同一次工作重复弹提醒
            if (ContainsAny(s, "保温", "定温", "降温", "冷却", "速冷", "风冷", "余温",
                    "keep warm", "cooling", "rapid cool"))
                return ApplianceWorkPhase.Done;
            if (ContainsAny(s, "待机", "空闲", "停止", "待用", "standby", "idle"))
                return ApplianceWorkPhase.Idle;
            // 预约 / 延时：带工作动词（如「预约烹饪中」）算工作中，单纯等待算 Pending
            if (ContainsAny(s, "预约", "延时", "定时", "appoint", "delay", "schedule", "timing"))
                return HasWorkingVerb(s) ? ApplianceWorkPhase.Working : ApplianceWorkPhase.Pending;
            if (HasWorkingVerb(s)) return ApplianceWorkPhase.Working;
        }
        if (running == true) return ApplianceWorkPhase.Working;
        if (remainMinutes is { } remain)
            return remain > 0 ? ApplianceWorkPhase.Working : ApplianceWorkPhase.Idle;
        return ApplianceWorkPhase.Unknown;
    }

    private static bool HasWorkingVerb(string s) => ContainsAny(s,
        "工作", "运行", "洗涤", "漂洗", "脱水", "烘干", "干燥", "预洗", "称重", "加热", "沸腾", "烧水",
        "烹饪", "煮", "蒸", "烤", "预热", "消毒", "清洁", "发酵", "解冻", "除氯", "煎", "炸",
        "busy", "running", "working", "wash", "rinse", "spin", "dry", "heat", "boil", "cook",
        "steam", "bak", "ferment", "defrost");

    private static bool ContainsAny(string s, params string[] keys)
    {
        foreach (var key in keys)
            if (s.Contains(key, StringComparison.Ordinal))
                return true;
        return false;
    }
}

/// <summary>
/// 家电规格里的工作状态与剩余时间（电饭煲 / 压力锅 / 电热水壶 / 养生壶 / 蒸烤箱 / 微波炉 /
/// 空气炸锅 / 洗衣机 / 干衣机 / 洗碗机 / 电磁炉 等）：按服务名认出家电服务，
/// 从里面取 status 枚举与 left-time 倒计时。只做取数与解析，不碰界面。
/// </summary>
public sealed class ApplianceWorkSchema
{
    public int StatusSiid { get; private set; }
    public int StatusPiid { get; private set; }
    public List<SpecOptionDef> StatusOptions { get; } = new();
    public bool HasStatus => StatusPiid > 0 && StatusOptions.Count > 0;

    public int LeftTimeSiid { get; private set; }
    public int LeftTimePiid { get; private set; }
    public string LeftTimeUnit { get; private set; } = "";
    public bool HasLeftTime => LeftTimePiid > 0;

    public bool Valid => HasStatus || HasLeftTime;

    public double LeftTimeToMinutes(double raw) => LeftTimeUnit switch
    {
        "秒" => raw / 60,
        "小时" => raw * 60,
        _ => raw
    };

    public IEnumerable<(int Siid, int Piid)> PollKeys()
    {
        if (HasStatus) yield return (StatusSiid, StatusPiid);
        if (HasLeftTime) yield return (LeftTimeSiid, LeftTimePiid);
    }

    public static ApplianceWorkSchema? Build(DeviceSpec spec, string category)
    {
        if (spec.Properties.Count == 0) return null;
        var props = spec.Properties.Where(p => IsApplianceService(p.ServiceName)).ToList();
        if (props.Count == 0) return null;

        var status = props.FirstOrDefault(p =>
                         p.Readable && p.IsNumeric && p.Options.Count > 0 && p.Name == "status")
                     ?? props.FirstOrDefault(p =>
                         p.Readable && p.IsNumeric && p.Options.Count > 0 &&
                         p.Name is "working-status" or "work-status" or "device-status" or "wash-status" or "running-status")
                     ?? props.FirstOrDefault(p =>
                         p.Readable && p.IsNumeric && p.Options.Count > 0 && LooksLikeStatusOptions(p));

        var left = props.FirstOrDefault(p =>
                       p.Readable && p.IsNumeric && p.Options.Count == 0 && p.Name == "left-time")
                   ?? props.FirstOrDefault(p =>
                       p.Readable && p.IsNumeric && p.Options.Count == 0 && IsLeftTimeName(p.Name));
        if (status == null && left == null) return null;

        var schema = new ApplianceWorkSchema();
        if (status != null)
        {
            schema.StatusSiid = status.Siid;
            schema.StatusPiid = status.Piid;
            schema.StatusOptions.AddRange(status.Options);
        }
        if (left != null)
        {
            schema.LeftTimeSiid = left.Siid;
            schema.LeftTimePiid = left.Piid;
            schema.LeftTimeUnit = left.Unit ?? "";
        }
        return schema;
    }

    /// <summary>是不是带「工作状态」的家电服务：烹饪类沿用 CookingControlSchema 的判定，其余按服务短名认。</summary>
    public static bool IsApplianceService(string name) =>
        CookingControlSchema.IsCookService(name)
        || name is "oven" or "steam-oven" or "microwave-oven" or "air-fryer" or "electric-steamer"
            or "washer" or "washer-dryer" or "dryer" or "clothes-dryer" or "dishwasher" or "dish-washer"
            or "induction-cooker"
        || name.Contains("washer", StringComparison.OrdinalIgnoreCase)
        || name.Contains("oven", StringComparison.OrdinalIgnoreCase)
        || (name.Contains("dryer", StringComparison.OrdinalIgnoreCase)
            && !name.Contains("hand", StringComparison.OrdinalIgnoreCase)
            && !name.Contains("hair", StringComparison.OrdinalIgnoreCase)
            && !name.Contains("pet", StringComparison.OrdinalIgnoreCase));

    private static bool LooksLikeStatusOptions(SpecPropertyDef p)
    {
        foreach (var o in p.Options)
        {
            var label = o.Label ?? "";
            var raw = o.RawLabel ?? "";
            if (label.Contains("待机") || label.Contains("工作") || label.Contains("烹饪") ||
                label.Contains("加热") || label.Contains("保温") || label.Contains("洗涤") ||
                label.Contains("漂洗") || label.Contains("脱水") || label.Contains("烘干") ||
                label.Contains("预约") || label.Contains("完成") || label.Contains("暂停") ||
                label.Contains("运行") || label.Contains("关机") || label.Contains("待用") ||
                raw.Contains("idle", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("busy", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("working", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("running", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("standby", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsLeftTimeName(string name) =>
        name is "remain-time" or "remaining-time" or "left-time-minute" or "remaining-minutes"
            or "remain-minutes" or "left-time-min" or "remain-time-min"
        || (name.EndsWith("left-time", StringComparison.Ordinal) &&
            !name.Contains("keep-warm", StringComparison.Ordinal) &&
            !name.Contains("reservation", StringComparison.Ordinal) &&
            !name.Contains("appoint", StringComparison.Ordinal) &&
            !name.Contains("filter", StringComparison.Ordinal) &&
            !name.Contains("descale", StringComparison.Ordinal) &&
            !name.Contains("uv", StringComparison.Ordinal) &&
            !name.Contains("brush", StringComparison.Ordinal) &&
            !name.Contains("consumable", StringComparison.Ordinal));
}