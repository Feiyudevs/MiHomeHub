// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace MiHomeHub.Services.Profile;

/// <summary>
/// 可以跨电脑同步的用户数据类别：导入时按它勾选，导出时按它分组。
/// 登录态、匿名统计的设备号、本机采样历史都不在这里，见 <see cref="UserDataPackage"/> 的说明。
/// </summary>
public enum UserDataCategory
{
    Appearance,
    Naming,
    Ordering,
    Desktop,
    Icons,
    Timers,
    Calibration,
    FloorPlan,
    Utilities,
}

/// <summary>类别的界面文案，设置页与导入弹窗共用一份，避免两边写岔。</summary>
public sealed class UserDataCategoryInfo
{
    public required UserDataCategory Category { get; init; }

    /// <summary>manifest.json 里记录的稳定标识，改文案不影响老备份。</summary>
    public required string Key { get; init; }

    public required string Title { get; init; }

    public required string Hint { get; init; }

    /// <summary>开发模式专属数据类别（3D 户型、水电燃气账单）：开发模式关闭时备份选项与包内容一起隐藏。</summary>
    public bool DeveloperOnly { get; init; }

    public static IReadOnlyList<UserDataCategoryInfo> All { get; } = new[]
    {
        new UserDataCategoryInfo
        {
            Category = UserDataCategory.Appearance,
            Key = "appearance",
            Title = "界面外观",
            Hint = "明暗主题、主色、侧栏图标与桌面配色",
        },
        new UserDataCategoryInfo
        {
            Category = UserDataCategory.Naming,
            Key = "naming",
            Title = "设备命名与归位",
            Hint = "设备名、房间、按键名与按键绑定、默认音箱与空调",
        },
        new UserDataCategoryInfo
        {
            Category = UserDataCategory.Ordering,
            Key = "ordering",
            Title = "排序与显示",
            Hint = "房间 / 设备 / 场景顺序、隐藏与已移除设备、托盘常用与分组、数据卡",
        },
        new UserDataCategoryInfo
        {
            Category = UserDataCategory.Desktop,
            Key = "desktop",
            Title = "桌面组件布局",
            Hint = "分区成员、位置、大小，以及双击隐藏等桌面设置",
        },
        new UserDataCategoryInfo
        {
            Category = UserDataCategory.Icons,
            Key = "icons",
            Title = "自定义图标",
            Hint = "自己贴的 SVG 与选的图片，以及它们对应到哪个房间 / 场景 / 设备",
        },
        new UserDataCategoryInfo
        {
            Category = UserDataCategory.Timers,
            Key = "timers",
            Title = "定时与快捷键",
            Hint = "本机定时任务、全局快捷键、天气城市",
        },
        new UserDataCategoryInfo
        {
            Category = UserDataCategory.Calibration,
            Key = "calibration",
            Title = "设备偏好与校准",
            Hint = "灯光色温区间、窗帘时长、电水气倍率、摄像头偏好与告警设置",
        },
        new UserDataCategoryInfo
        {
            Category = UserDataCategory.FloorPlan,
            Key = "floorplan",
            Title = "3D 户型",
            Hint = "默认户型与另存的全部方案，含房间、墙体、家具、设备点位与门",
            DeveloperOnly = true,
        },
        new UserDataCategoryInfo
        {
            Category = UserDataCategory.Utilities,
            Key = "utilities",
            Title = "水电燃气账单",
            Hint = "手动记的账单、户号与已接入的缴费账户；登录态与快照缓存不带走，换机后重新授权即可",
            DeveloperOnly = true,
        },
    };

    /// <summary>当前开发模式下可见的数据类别：关闭开发模式时自动隐藏 3D 户型与水电燃气。</summary>
    public static IReadOnlyList<UserDataCategoryInfo> Available =>
        DeveloperFeatures.Visible ? All : All.Where(info => !info.DeveloperOnly).ToList();

    public static bool IsAvailable(UserDataCategory category)
    {
        var info = All.FirstOrDefault(i => i.Category == category);
        return info != null && DeveloperFeatures.IsAvailable(info.DeveloperOnly);
    }
}

/// <summary>
/// 备份包根目录的 manifest.json：只用来校验格式版本、给用户看来源，不参与数据合并。
/// </summary>
public sealed class UserDataManifest
{
    /// <summary>包格式版本。以后改了结构就 +1，旧版应用读到更高的版本要直接拒绝。</summary>
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; } = UserDataPackage.SchemaVersion;

    [JsonPropertyName("appVersion")] public string AppVersion { get; set; } = "";

    [JsonPropertyName("platform")] public string Platform { get; set; } = "";

    /// <summary>导出时的电脑名，只用于确认「这份备份是从哪台机器来的」。</summary>
    [JsonPropertyName("machine")] public string Machine { get; set; } = "";

    [JsonPropertyName("exportedAt")] public string ExportedAt { get; set; } = "";

    /// <summary>包内实际带上的类别 key，对应 <see cref="UserDataCategoryInfo.Key"/>。</summary>
    [JsonPropertyName("categories")] public List<string> Categories { get; set; } = new();

    [JsonPropertyName("fileCount")] public int FileCount { get; set; }
}
