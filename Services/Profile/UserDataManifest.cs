// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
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
    WebDav,
    Login,
}

/// <summary>类别的界面文案，设置页与导入弹窗共用一份，避免两边写岔。</summary>
public sealed class UserDataCategoryInfo
{
    public required UserDataCategory Category { get; init; }

    /// <summary>manifest.json 里记录的稳定标识，改文案不影响老备份。</summary>
    public required string Key { get; init; }

    public required string Title { get; init; }

    public required string Hint { get; init; }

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
            Hint = "房间 / 设备 / 场景顺序、隐藏设备、托盘常用与分组、数据卡",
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
        },
        new UserDataCategoryInfo
        {
            Category = UserDataCategory.Utilities,
            Key = "utilities",
            Title = "水电燃气账单",
            Hint = "手动记的账单、户号与已接入的缴费账户；登录态与快照缓存不带走，换机后重新授权即可",
        },
        new UserDataCategoryInfo
        {
            Category = UserDataCategory.WebDav,
            Key = "webdav",
            Title = "WebDAV 设置",
            Hint = "服务器地址、账号、密码、远端目录、设备名与保留数量；密码将明文随备份包上传",
        },
        new UserDataCategoryInfo
        {
            Category = UserDataCategory.Login,
            Key = "login",
            Title = "登录信息",
            Hint = "⚠ 登录凭证将明文随备份包上传，可在新电脑还原登录；请妥善保管备份文件",
        },
    };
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

    /// <summary>云端备份的设备名（备注）；本机导出的旧包为空。</summary>
    [JsonPropertyName("deviceName")] public string DeviceName { get; set; } = "";

    [JsonPropertyName("exportedAt")] public string ExportedAt { get; set; } = "";

    /// <summary>包内实际带上的类别 key，对应 <see cref="UserDataCategoryInfo.Key"/>。</summary>
    [JsonPropertyName("categories")] public List<string> Categories { get; set; } = new();

    /// <summary>包内登录信息里携带的账号（只用于还原页勾选与展示，不含任何凭证）。</summary>
    [JsonPropertyName("accounts")] public List<UserDataManifestAccount> Accounts { get; set; } = new();

    [JsonPropertyName("fileCount")] public int FileCount { get; set; }
}

/// <summary>备份包 manifest 里的账号摘要：uid、昵称与是否为备份时的当前登录账号。</summary>
public sealed class UserDataManifestAccount
{
    [JsonPropertyName("uid")] public string Uid { get; set; } = "";

    [JsonPropertyName("label")] public string Label { get; set; } = "";

    [JsonPropertyName("active")] public bool Active { get; set; }
}
