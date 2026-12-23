// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

namespace MiHomeHub.Services;

/// <summary>托盘图标鼠标点击后的行为。</summary>
public enum TrayClickAction
{
    /// <summary>打开主界面。</summary>
    MainWindow,
    /// <summary>打开托盘窗口里的常用设备 / 场景卡。</summary>
    QuickCenter,
    /// <summary>打开托盘菜单窗口。</summary>
    TrayMenu,
    /// <summary>点了不做任何事。</summary>
    None
}

/// <summary>托盘点击行为与落盘 key 的互转。</summary>
public static class TrayClickActions
{
    public const string MainKey = "main";
    public const string QuickKey = "quick";
    public const string MenuKey = "menu";
    public const string NoneKey = "none";

    public static TrayClickAction Parse(string? key) => key switch
    {
        QuickKey => TrayClickAction.QuickCenter,
        MenuKey => TrayClickAction.TrayMenu,
        NoneKey => TrayClickAction.None,
        _ => TrayClickAction.MainWindow
    };

    public static string ToKey(TrayClickAction action) => action switch
    {
        TrayClickAction.QuickCenter => QuickKey,
        TrayClickAction.TrayMenu => MenuKey,
        TrayClickAction.None => NoneKey,
        _ => MainKey
    };

    /// <summary>不认识的 key 统一落回默认档，避免配置文件写坏后出现空行为。</summary>
    public static string Normalize(string? key, string fallback) =>
        string.IsNullOrWhiteSpace(key) ? fallback : ToKey(Parse(key));
}

/// <summary>托盘菜单窗口这次弹出要展示哪些卡。</summary>
public enum TrayMenuContent
{
    /// <summary>按「显示托盘组件中心」开关决定是否带常用设备卡（默认行为）。</summary>
    Default,
    /// <summary>只弹常用设备 / 场景卡。</summary>
    QuickOnly,
    /// <summary>只弹菜单卡。</summary>
    MenuOnly
}