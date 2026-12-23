// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using MiHomeHub.Services;

namespace MiHomeHub.Models;

/// <summary>控制目标的类型：设备 / 手动场景 / 自动化 / 内置系统入口。</summary>
public enum HotkeyTargetType
{
    Device = 0,
    Scene = 1,
    Automation = 2,

    /// <summary>内置系统入口：主界面 / 托盘菜单 / 监控大屏 / 小爱同学 / 小爱管家，不依赖米家登录态。</summary>
    System = 3,
}

/// <summary>一步控制动作的类型。设备可开 / 关 / 切换，场景只能执行，自动化可开启 / 关闭 / 切换。</summary>
public enum HotkeyActionKind
{
    /// <summary>设备开关切换（当前态取反）。</summary>
    ToggleDevice = 0,

    /// <summary>打开设备（整机电源 / 单路开关 / 窗帘打开）。</summary>
    DeviceOn = 1,

    /// <summary>关闭设备。</summary>
    DeviceOff = 2,

    /// <summary>执行手动场景。</summary>
    RunScene = 3,

    /// <summary>自动化启停切换（当前启停态取反）。</summary>
    ToggleAutomation = 4,

    /// <summary>开启自动化。</summary>
    AutomationOn = 5,

    /// <summary>关闭自动化。</summary>
    AutomationOff = 6,

    /// <summary>打开内置系统入口（窗口 / 弹层）。</summary>
    OpenEntry = 7,
}

/// <summary>组合键里的修饰键，位标志与 Win32 无关，仅为本地存储/匹配服务。</summary>
[Flags]
public enum HotkeyModifier
{
    None = 0,
    Ctrl = 1,
    Alt = 2,
    Shift = 4,
    Win = 8,
}

/// <summary>一次按下的组合键（修饰键 + 主键 Win32 虚拟键码）。</summary>
public readonly record struct HotkeyCombo(HotkeyModifier Modifiers, int VirtualKey)
{
    public bool IsEmpty => VirtualKey <= 0;
}

/// <summary>
/// 一条快捷键里的一步控制：目标 + 对目标做的动作。
/// 设备用 did，场景 / 自动化用 scene_id；Name 是绑定当时的名称快照。
/// </summary>
public sealed class HotkeyStep
{
    [JsonPropertyName("type")] public HotkeyTargetType Type { get; set; }
    [JsonPropertyName("kind")] public HotkeyActionKind Kind { get; set; }
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
}

/// <summary>
/// 一条全局快捷键绑定：一组组合键 + 一串按顺序执行的控制步骤。
/// 一步可以是「关灯」「开灯」「执行场景」「关掉自动化」，整串按下后逐条下发。
/// </summary>
public sealed class HotkeyBinding
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";

    /// <summary>用户给这条快捷键起的名字；空 = 用第一步目标名兜底。</summary>
    [JsonPropertyName("title")] public string Title { get; set; } = "";

    /// <summary>控制步骤（界面上的「控制卡片」），顺序即执行顺序。</summary>
    [JsonPropertyName("steps")] public List<HotkeyStep> Steps { get; set; } = new();

    /// <summary><see cref="HotkeyModifier"/> 的位组合。</summary>
    [JsonPropertyName("modifiers")] public int Modifiers { get; set; }

    /// <summary>Win32 虚拟键码。</summary>
    [JsonPropertyName("key")] public int VirtualKey { get; set; }

    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;

    // ===== 旧格式：只用于兼容读取，迁移后不再写出 =====

    /// <summary>旧的「一个绑定一个动作类型」。</summary>
    [JsonPropertyName("kind")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HotkeyActionKind? LegacyKind { get; set; }

    /// <summary>更早的单目标字段。</summary>
    [JsonPropertyName("target")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyTargetId { get; set; }

    [JsonPropertyName("targetName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyTargetName { get; set; }

    /// <summary>上一版的多目标字段（同一动作类型打全部目标）。</summary>
    [JsonPropertyName("targets")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<HotkeyTarget>? LegacyTargets { get; set; }

    /// <summary>把旧格式升级成步骤列表，并清掉兼容字段。</summary>
    public void NormalizeLegacySteps()
    {
        Steps ??= new List<HotkeyStep>();

        if (Steps.Count == 0)
        {
            var kind = LegacyKind ?? HotkeyActionKind.ToggleDevice;

            if (LegacyTargets is { Count: > 0 })
            {
                foreach (var t in LegacyTargets)
                    Steps.Add(MakeStep(kind, null, t.Id, t.Name));
            }
            else if (!string.IsNullOrWhiteSpace(LegacyTargetId))
            {
                Steps.Add(MakeStep(kind, null, LegacyTargetId!, LegacyTargetName));
            }
        }

        LegacyKind = null;
        LegacyTargetId = null;
        LegacyTargetName = null;
        LegacyTargets = null;

        Steps.RemoveAll(s => string.IsNullOrWhiteSpace(s.Id));
    }

    /// <summary>按动作类型推断目标类型。</summary>
    public static HotkeyTargetType TypeOf(HotkeyActionKind kind) => kind switch
    {
        HotkeyActionKind.RunScene => HotkeyTargetType.Scene,
        HotkeyActionKind.ToggleAutomation
            or HotkeyActionKind.AutomationOn
            or HotkeyActionKind.AutomationOff => HotkeyTargetType.Automation,
        HotkeyActionKind.OpenEntry => HotkeyTargetType.System,
        _ => HotkeyTargetType.Device,
    };

    private static HotkeyStep MakeStep(HotkeyActionKind kind, HotkeyTargetType? type, string? id, string? name)
    {
        var targetType = type ?? TypeOf(kind);
        var targetId = id ?? "";
        return new HotkeyStep
        {
            Type = targetType,
            Kind = kind,
            Id = targetId,
            Name = string.IsNullOrWhiteSpace(name) ? targetId : name!,
        };
    }
}

/// <summary>旧版多目标字段的落盘形状，仅供反序列化兼容，不再写入。</summary>
public sealed class HotkeyTarget
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
}

/// <summary>
/// 快捷键可绑定的内置系统入口。入口是本机窗口 / 弹层，不依赖米家登录态；
/// 每个入口带一组默认组合键，首次启动就能直接用，用户仍可在快捷键页改键或停用。
/// </summary>
public static class HotkeySystemEntries
{
    public const string MainWindow = "system-main-window";
    public const string TrayMenu = "system-tray-menu";
    public const string CameraWall = "system-camera-wall";
    public const string XiaoAi = "system-xiaoai";
    public const string AiChat = "system-ai-chat";
    public const string VoiceInput = "system-voice-input";

    /// <summary>一个入口：id 落盘，Name 进列表，IconKey 指到 Icons.axaml 的几何资源。</summary>
    public sealed class Entry
    {
        public Entry(string id, string name, string detail, string iconKey,
            HotkeyModifier defaultModifiers, int defaultVirtualKey, bool developerOnly = false)
        {
            Id = id;
            Name = name;
            Detail = detail;
            IconKey = iconKey;
            DefaultModifiers = defaultModifiers;
            DefaultVirtualKey = defaultVirtualKey;
            DeveloperOnly = developerOnly;
        }

        public string Id { get; }
        public string Name { get; }

        /// <summary>开发模式专属入口：关闭开发模式后连同快捷键卡片一起隐藏，且不响应。</summary>
        public bool DeveloperOnly { get; }

        /// <summary>选择弹窗 / 步骤卡上的一句说明。</summary>
        public string Detail { get; }

        /// <summary>Icons.axaml 里的资源键（GeoHome / GeoTray / GeoCamera / GeoSpeaker / GeoSparkle）。</summary>
        public string IconKey { get; }

        /// <summary>默认组合键的修饰键（Ctrl + Alt + Shift），Ctrl / Alt 不加用不到的 Win 以免和系统热键打架。</summary>
        public HotkeyModifier DefaultModifiers { get; }

        /// <summary>默认组合键的主键（Win32 虚拟键码）。</summary>
        public int DefaultVirtualKey { get; }
    }

    /// <summary>顺序即选择弹窗里「系统」组的排列顺序。</summary>
    public static IReadOnlyList<Entry> All { get; } = new List<Entry>
    {
        new(MainWindow, "主界面", "打开米家控制中心主窗口", "GeoHome",
            HotkeyModifier.Ctrl | HotkeyModifier.Alt | HotkeyModifier.Shift, 0x4D),
        new(TrayMenu, "托盘菜单", "在鼠标位置弹出托盘菜单", "GeoTray",
            HotkeyModifier.Ctrl | HotkeyModifier.Alt | HotkeyModifier.Shift, 0x54),
        new(CameraWall, "监控大屏", "打开摄像头监控大屏", "GeoCamera",
            HotkeyModifier.Ctrl | HotkeyModifier.Alt | HotkeyModifier.Shift, 0x43),
        new(XiaoAi, "小爱同学", "弹出小爱语音指令窗", "GeoSpeaker",
            HotkeyModifier.Ctrl | HotkeyModifier.Alt | HotkeyModifier.Shift, 0x41),
        new(AiChat, "小爱管家", "打开 AI 小爱管家对话窗", "GeoSparkle",
            HotkeyModifier.Ctrl | HotkeyModifier.Alt | HotkeyModifier.Shift, 0x4B, developerOnly: true),
        new(VoiceInput, "语音输入", "短按开关语音输入，长按说话、松开结束", "GeoMic",
            VoiceInputDefaultModifiers, VoiceInputDefaultKey, developerOnly: true),
    };

    // Windows 键盘的 Fn 键由固件拦下、基本不上报给系统，默认给一组能直接按的组合（Mac 上 Fn 可上报，仍用 Fn）
    private static HotkeyModifier VoiceInputDefaultModifiers => OperatingSystem.IsMacOS()
        ? HotkeyModifier.None
        : HotkeyModifier.Ctrl | HotkeyModifier.Alt | HotkeyModifier.Shift;

    private static int VoiceInputDefaultKey => OperatingSystem.IsMacOS()
        ? HotkeyKeyMap.VirtualKeyFn
        : 0x51;   // Q

    /// <summary>当前模式下可展示 / 可绑定的入口：开发模式关闭时过滤掉小爱管家等开发入口。</summary>
    public static IReadOnlyList<Entry> Available =>
        DeveloperFeatures.Visible ? All : All.Where(entry => !entry.DeveloperOnly).ToList();

    public static bool IsAvailable(string? id)
        => Find(id) is { } entry && DeveloperFeatures.IsAvailable(entry.DeveloperOnly);

    public static Entry? Find(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        foreach (var entry in All)
        {
            if (string.Equals(entry.Id, id, StringComparison.Ordinal)) return entry;
        }
        return null;
    }
}
