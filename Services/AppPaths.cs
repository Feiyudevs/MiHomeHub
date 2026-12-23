// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;

namespace MiHomeHub.Services;

/// <summary>
/// 应用数据根目录：Windows 是 %APPDATA%\Feiyu\MiHomeHub，
/// macOS 是 ~/Library/Application Support/Feiyu/MiHomeHub（同一套 SpecialFolder.ApplicationData）。
/// 根目录只留子目录：配置在 config、登录与设备数据在 data、其余按用途分目录。
/// </summary>
public static class AppPaths
{
    public static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Feiyu", "MiHomeHub");

    /// <summary>用户设置与界面偏好：app / 主题 / 快捷键 / 窗口位置 / 桌面布局 / 定时 / 天气城市 / 隐私开关。</summary>
    public static readonly string ConfigDir = Path.Combine(Dir, "config");

    /// <summary>登录态、设备缓存与历史记录：auth / devices / 能耗口径 / 使用记录 / 崩溃待上报队列。</summary>
    public static readonly string DataDir = Path.Combine(Dir, "data");

    /// <summary>运行日志目录：崩溃、卡死、取流失败、能耗核对都收在这里。</summary>
    public static readonly string LogsDir = Path.Combine(Dir, "logs");

    /// <summary>诊断探针产物目录：手动跑 --xxx-probe 落下的原始响应与样张，可随时整目录删除。</summary>
    public static readonly string DiagnosticsDir = Path.Combine(Dir, "diagnostics");

    /// <summary>社区品牌插件：plugins/&lt;插件 id&gt;/&lt;版本&gt;/（含 manifest.json 与 dll），从插件市场下载安装。</summary>
    public static readonly string PluginsDir = Path.Combine(Dir, "plugins");

    /// <summary>插件专属可写数据目录：plugin-data/&lt;插件 id&gt;/，卸载插件时一并清掉。</summary>
    public static readonly string PluginDataDir = Path.Combine(Dir, "plugin-data");

    /// <summary>改名前的数据目录（MiHome），仅用于一次性迁移。</summary>
    public static readonly string LegacyDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Feiyu", "MiHome");

    private static readonly string[] ConfigFiles =
    {
        "app.json", "desktop.json", "theme.json", "iconstyle.json", "hotkeys.json",
        "window.json", "tray-quick.json", "timers.json", "weather-city.json", "telemetry.json",
    };

    private static readonly string[] DataFiles =
    {
        "auth.json", "accounts.json", "devices.json", "mina.json", "env-history.json", "usage-records.json",
        "energy-keys.json", "energy-scale.json", "crash-pending.jsonl",
    };

    /// <summary>
    /// 品牌改名后首次启动：把旧目录里的登录态、设备缓存、图标、桌面布局与偏好整体搬过来。
    /// 只有新目录还没有登录态/设备缓存时才执行；旧目录保留不删，迁移失败也不阻塞启动。
    /// </summary>
    public static void TryMigrateLegacy()
    {
        try
        {
            if (!Directory.Exists(LegacyDir)) return;
            if (File.Exists(Path.Combine(DataDir, "auth.json"))
                || File.Exists(Path.Combine(DataDir, "devices.json"))
                || File.Exists(Path.Combine(Dir, "auth.json"))
                || File.Exists(Path.Combine(Dir, "devices.json")))
                return;
            CopyDirectory(LegacyDir, Dir);
        }
        catch
        {
            // 迁移失败就当没有旧数据：用户重新登录即可，不能因此起不来。
        }
    }

    /// <summary>
    /// 旧版本把所有配置平铺在数据根目录；升级后一次性挪进 config / data。
    /// 目标位置已有同名文件时不动，由后台整理线程清掉旧文件。失败的下次启动再试。
    /// </summary>
    public static void TryMigrateLayout()
    {
        try
        {
            Directory.CreateDirectory(ConfigDir);
            Directory.CreateDirectory(DataDir);
        }
        catch
        {
            return;
        }

        MoveRootFiles(ConfigFiles, ConfigDir);
        MoveRootFiles(DataFiles, DataDir);
    }

    private static void MoveRootFiles(string[] names, string targetDir)
    {
        foreach (var name in names)
        {
            try
            {
                var source = Path.Combine(Dir, name);
                if (!File.Exists(source)) continue;
                var target = Path.Combine(targetDir, name);
                if (!File.Exists(target))
                {
                    File.Move(source, target);
                    continue;
                }

                // 两个位置都有：旧版本进程可能还在往根目录写，保留较新的那份，然后清掉根目录副本
                if (File.GetLastWriteTimeUtc(source) > File.GetLastWriteTimeUtc(target))
                    File.Copy(source, target, overwrite: true);
                File.Delete(source);
            }
            catch
            {
                // 单个文件被占用就留到下次启动再挪
            }
        }
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            try
            {
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
            }
            catch
            {
                // 单个文件失败（占用/损坏）不影响其余数据
            }
        }
        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(dir, Path.Combine(target, Path.GetFileName(dir)));
        }
    }
}
