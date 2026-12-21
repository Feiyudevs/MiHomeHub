// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MiHomeHub.Models;

/// <summary>
/// 「替换设备」预览里的一条：引用过旧设备的某条场景 / 自动化，以及命中的位置与阻断项。
/// 命中的条数只用于给用户一个量级，真正写回的是整条场景报文。
/// </summary>
public sealed partial class SceneReplaceResult : ObservableObject
{
    public required MijiaScene Scene { get; init; }

    /// <summary>触发条件里命中旧设备的条数。</summary>
    public int TriggerHits { get; set; }

    /// <summary>「且满足」的状态条件里命中旧设备的条数。</summary>
    public int ConditionHits { get; set; }

    /// <summary>动作（含否则分支）里命中旧设备的条数。</summary>
    public int ActionHits { get; set; }

    public int TotalHits => TriggerHits + ConditionHits + ActionHits;

    /// <summary>搬不过去的项目：任一条存在就不能保存这一条场景，默认不勾选。</summary>
    public List<string> Blockers { get; } = new();

    /// <summary>能搬但需要用户留意的项：替换后会重复控制、可能自触发等。</summary>
    public List<string> Warnings { get; } = new();

    /// <summary>触发/条件里监听的属性，以及动作里写入的属性；两者有交集才提示自激风险。</summary>
    public HashSet<(int Siid, int Piid)> TriggerProps { get; } = new();

    public HashSet<(int Siid, int Piid)> ActionProps { get; } = new();

    /// <summary>默认全选；有阻断项的默认不选，避免一键把半条自动化写坏。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToggleText))]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private bool _isSelected;

    public bool HasBlockers => Blockers.Count > 0;
    public bool HasWarnings => Warnings.Count > 0;
    public bool CanApply => TotalHits > 0 && !HasBlockers;

    /// <summary>左侧选择胶囊上的字：与选中态一起变，不再固定写「替换」让人分不清换还是不换。</summary>
    public string ToggleText => !CanApply ? "不能替换" : IsSelected ? "替换" : "不替换";

    public string KindText => Scene.IsAutomation ? "自动化" : "场景";

    /// <summary>「触发 1 · 动作 2」；一侧没命中就不出现。</summary>
    public string HitText
    {
        get
        {
            var parts = new List<string>(3);
            var trigger = TriggerHits + ConditionHits;
            if (trigger > 0) parts.Add($"触发 {trigger}");
            if (ActionHits > 0) parts.Add($"动作 {ActionHits}");
            return parts.Count == 0 ? "未命中" : string.Join(" · ", parts);
        }
    }

    public string StatusText => HasBlockers ? "有项目对不上" : !CanApply ? "未命中" : IsSelected ? "会替换" : "已跳过";

    /// <summary>阻断项 / 提醒项摊成一段人话，预览里点开某条时直接给全文。</summary>
    public string DetailText
    {
        get
        {
            var lines = new List<string>();
            foreach (var b in Blockers) lines.Add("· " + b);
            foreach (var w in Warnings) lines.Add("· " + w);
            return lines.Count == 0 ? "" : string.Join("\n", lines);
        }
    }

    /// <summary>阻断项的首条，列表行尾用一句话点出「为什么不能全自动」。</summary>
    public string BlockerBrief => Blockers.Count == 0 ? "" : Blockers[0] + (Blockers.Count > 1 ? $" 等 {Blockers.Count} 项" : "");

    /// <summary>提醒项的首条；没有阻断时行尾显示它，避免「可替换」把风险盖住。</summary>
    public string WarningBrief => Warnings.Count == 0 ? "" : Warnings[0] + (Warnings.Count > 1 ? $" 等 {Warnings.Count} 项" : "");

    /// <summary>选中态与可替换性一起决定是否真的写入。</summary>
    public bool ShouldApply => IsSelected && CanApply;
}

/// <summary>
/// 本机引用（快捷键 / 桌面 / 定时 / 设备偏好）里命中的一条。
/// 每一项单独可勾选：用户可能只想换云端自动化，不想动自己排好的桌面。
/// </summary>
public sealed partial class LocalReplaceItem : ObservableObject
{
    /// <summary>来源标识：hotkey / desktop / timer / pref / group。</summary>
    public required string Kind { get; init; }

    public required string Title { get; init; }

    /// <summary>命中的具体内容，一行一条。</summary>
    public string Detail { get; set; } = "";

    /// <summary>能不能自动换；灯组提示、规格对不上的定时都是 false。</summary>
    public bool CanApply { get; init; } = true;

    /// <summary>参与替换时用它定位（快捷键 id / 分区 id / 定时 id）。</summary>
    public string TargetId { get; init; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToggleText))]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private bool _isSelected;

    public string ToggleText => !CanApply ? "不能替换" : IsSelected ? "一起换" : "不换";

    public string SourceText => Kind switch
    {
        "hotkey" => "快捷键",
        "desktop" => "桌面组件",
        "timer" => "本机定时",
        "pref" => "设备偏好",
        "group" => "灯组",
        _ => "其他"
    };

    public string StatusText => !CanApply ? "需要手工处理" : IsSelected ? "会一起换" : "已跳过";

    public bool ShouldApply => IsSelected && CanApply;
}

/// <summary>「替换设备」历史备份里的一条：原样保留报文，撤销时整条回传。</summary>
public sealed class DeviceReplaceBackupEntry
{
    public string SceneId { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsAutomation { get; set; }
    public string HomeId { get; set; } = "";

    /// <summary>替换前的完整报文。</summary>
    public System.Text.Json.Nodes.JsonObject? Raw { get; set; }

    /// <summary>替换后写回的报文快照；撤销前拿它和云端现状比对，发现期间被改过就跳过。</summary>
    public System.Text.Json.Nodes.JsonObject? AfterRaw { get; set; }

    /// <summary>替换完成时云端返回的 update_time；撤销时不一致说明这条场景后来又被改过。</summary>
    public string AfterUpdateTime { get; set; } = "";
}

/// <summary>一次替换的备份文件：撤销只需要 entries，其余字段供界面展示。</summary>
public sealed class DeviceReplaceBackup
{
    public string CreatedAt { get; set; } = "";
    public string OldDid { get; set; } = "";
    public string OldName { get; set; } = "";
    public string OldModel { get; set; } = "";
    public string NewDid { get; set; } = "";
    public string NewName { get; set; } = "";
    public string NewModel { get; set; } = "";

    /// <summary>这次替换是否按同型号处理（决定本机子通道偏好能不能一起搬）。</summary>
    public bool SameModel { get; set; }

    public List<DeviceReplaceBackupEntry> Entries { get; set; } = new();

    /// <summary>本机引用也一起换过时置 true，撤销要连本机一起还原。</summary>
    public bool LocalApplied { get; set; }

    /// <summary>这次实际改过的本机条目，撤销只反这些，没勾的别动。</summary>
    public List<string> LocalHotkeyIds { get; set; } = new();
    public List<string> LocalDesktopIds { get; set; } = new();
    public List<string> LocalTimerIds { get; set; } = new();
    public bool LocalPrefsApplied { get; set; }
}
