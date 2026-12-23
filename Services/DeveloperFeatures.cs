// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

namespace MiHomeHub.Services;

/// <summary>
/// 开发模式专属功能的总闸。关闭开发模式后，第三方（含水电燃气 / 电网）、3D Home、
/// AI 小爱管家及以后新增的开发功能都必须不留任何入口：入口按钮、数据卡、趋势卡、
/// 快捷键系统入口、数据备份类别等统一经这里判断，不要各自再读设置。
/// 新功能若只在开发模式展示，在对应目录标上 DeveloperOnly 或调用 Visible 即可一起藏掉。
/// </summary>
public static class DeveloperFeatures
{
    /// <summary>开发者模式已开启且总开关允许时，开发中的新功能才可见。</summary>
    public static bool Visible => AppSettingsStore.DeveloperModeEntryEnabled && AppSettingsStore.DeveloperMode;

    /// <summary>目录项标了 DeveloperOnly 时，按其是否可见决定去留。</summary>
    public static bool IsAvailable(bool developerOnly) => !developerOnly || Visible;
}