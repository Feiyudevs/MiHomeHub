// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;

namespace MiHomeHub.ViewModels;

/// <summary>快捷操作里的一组（按语义或服务名分组），渲染成一个小节 + 双列图标行。</summary>
public sealed class SpecActionGroupVm
{
    public required string Title { get; init; }
    /// <summary>只剩「其他」这一组时不再画小标题和分隔线，避免出现一个没有信息量的分组名。</summary>
    public bool ShowTitle { get; init; } = true;
    public required IReadOnlyList<SpecActionVm> Items { get; init; }
}

/// <summary>
/// 兜底动作的展示分类：把米家规格里各种中文动作名归到「清扫 / 基站 / 地图与遥控」这类语义组，
/// 顺手挑出最该突出的一枚主操作（开始清洁 / 开始烹饪 …），并配一个语义图标键。
/// 匹配不到的动作一律落进「其他」组，不影响原有下发链路。
/// </summary>
public static class SpecActionPresentation
{
    public const string GroupClean = "清扫";
    public const string GroupBase = "基站";
    public const string GroupMap = "地图与遥控";
    public const string GroupOther = "其他";

    private static bool Has(string text, params string[] keys)
    {
        foreach (var k in keys)
            if (text.Contains(k, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>动作归属的语义分组。</summary>
    public static string GroupOf(string? desc)
    {
        var text = desc ?? "";
        if (Has(text, "集尘", "洗拖布", "回洗", "烘干", "出仓", "基站", "上水", "加水", "排水", "补水", "排污", "尘袋"))
            return GroupBase;
        if (Has(text, "建图", "地图", "遥控", "定位", "指哪", "巡航"))
            return GroupMap;
        if (Has(text, "扫", "拖", "清洁", "清扫", "擦拭", "吸尘"))
            return GroupClean;
        return GroupOther;
    }

    /// <summary>分组排序：语义组在前，服务名分组随后，其他垫底。</summary>
    public static int GroupOrder(string? title) => title switch
    {
        GroupClean => 0,
        GroupBase => 1,
        GroupMap => 2,
        GroupOther => 8,
        _ => 5
    };

    /// <summary>最该做成大按钮的主操作评分；0 表示不适合当主操作。</summary>
    public static int FeaturedScore(string? desc)
    {
        var text = desc ?? "";
        if (text.Length == 0) return 0;
        if (Has(text, "停止", "取消", "结束", "退出", "复位", "恢复出厂", "重置")) return 0;
        if (Has(text, "开始清洁", "开始清扫", "开始全屋清扫", "开始扫拖")) return 100;
        if (Has(text, "立即出粮", "立即喂食", "立即投喂")) return 95;
        if (Has(text, "开始烹饪", "开始烧水", "开始加热", "开始洗涤", "开始洗", "开始运行")) return 90;
        if (text.StartsWith("开始", StringComparison.Ordinal)) return 75;
        if (text.StartsWith("启动", StringComparison.Ordinal)) return 65;
        return 0;
    }

    /// <summary>主操作右侧的小方钮评分：只收最常用的暂停 / 回充 / 继续这类短动作。</summary>
    public static int PrimaryTileScore(string? desc)
    {
        var text = desc ?? "";
        if (text.Length == 0 || text.Length > 4) return 0;
        if (Has(text, "停止", "取消", "结束", "退出", "重置")) return 0;
        if (text == "暂停") return 100;
        if (text == "回充" || text == "充电") return 90;
        if (text == "继续") return 60;
        if (text == "找机" || text == "寻找") return 55;
        return 0;
    }

    /// <summary>动作的语义图标键（对应 <c>SpecIconConverter</c>）。</summary>
    public static string IconOf(string? desc)
    {
        var text = desc ?? "";
        if (Has(text, "暂停")) return "pause";
        if (Has(text, "继续")) return "play";
        if (Has(text, "回充", "充电")) return "home";
        if (Has(text, "找机", "寻找", "定位")) return "locate";
        if (Has(text, "集尘", "吸尘")) return "wind";
        if (Has(text, "烘干", "加热", "蒸", "烤", "烧水")) return "heat";
        if (Has(text, "出仓")) return "tray";
        if (Has(text, "建图", "地图", "保存")) return "map";
        if (Has(text, "遥控")) return "remote";
        if (Has(text, "停止", "取消", "结束", "退出", "关闭")) return "stop";
        if (Has(text, "复位", "恢复出厂", "重置", "重启")) return "refresh";
        if (Has(text, "试听", "语音", "播报")) return "speaker";
        if (Has(text, "童锁", "锁定")) return "lock";
        if (Has(text, "出粮", "喂食", "投喂")) return "feed";
        if (Has(text, "洗拖布", "回洗", "拖布", "上水", "加水", "水")) return "drop";
        if (Has(text, "扫", "拖", "清洁", "清扫", "擦")) return "broom";
        if (Has(text, "开始", "启动", "运行")) return "play";
        return "bolt";
    }

    /// <summary>耗材 / 电量项的语义图标键。</summary>
    public static string ConsumableIconOf(string? desc, bool isBattery)
    {
        var text = desc ?? "";
        if (isBattery || Has(text, "电量", "电池", "充电")) return "battery";
        if (Has(text, "拖布", "水")) return "drop";
        if (Has(text, "滤")) return "filter";
        if (Has(text, "袋")) return "bag";
        if (Has(text, "滚")) return "roller";
        if (Has(text, "刷")) return "brush";
        return "sparkle";
    }
}