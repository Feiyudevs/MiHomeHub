// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Platform;
using Avalonia.Styling;

namespace MiHomeHub.Services;

/// <summary>界面明暗：深色 / 浅色 / 跟随系统。</summary>
public enum ThemeMode
{
    Dark,
    Light,
    System,
}

/// <summary>主题偏好持久化在 %APPDATA%\Feiyu\MiHomeHub\theme.json，与 auth.json 同目录。</summary>
public static class ThemeStore
{
    private static readonly string Dir = AppPaths.ConfigDir;
    private static readonly string FilePath = Path.Combine(Dir, "theme.json");

    /// <summary>未选过、或偏好文件损坏时都是深色。</summary>
    public static ThemeMode Mode { get; private set; } = ThemeMode.Dark;

    /// <summary>实际明暗：跟随系统时取系统配色，取不到按深色算。</summary>
    public static bool IsLight => Mode switch
    {
        ThemeMode.Light => true,
        ThemeMode.Dark => false,
        _ => SystemIsLight,
    };

    public static bool IsSystem => Mode == ThemeMode.System;

    /// <summary>自定义主色（#RRGGBB）；空串表示用默认品牌紫。</summary>
    public static string AccentHex { get; private set; } = "";

    static ThemeStore()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
                Mode = doc.RootElement.TryGetProperty("theme", out var t)
                    ? t.GetString() switch
                    {
                        "light" => ThemeMode.Light,
                        "system" => ThemeMode.System,
                        _ => ThemeMode.Dark,
                    }
                    : ThemeMode.Dark;
                AccentHex = doc.RootElement.TryGetProperty("accent", out var a) ? a.GetString() ?? "" : "";
            }
        }
        catch
        {
            // 偏好文件损坏时静默回落深色
        }
    }

    /// <summary>跟随系统时交给 Avalonia 的 Default：系统明暗一变，整套资源自己换。</summary>
    public static ThemeVariant CurrentVariant => Mode switch
    {
        ThemeMode.Light => ThemeVariant.Light,
        ThemeMode.Dark => ThemeVariant.Dark,
        _ => ThemeVariant.Default,
    };

    /// <summary>系统此刻是不是浅色；拿不到平台信息时按深色（默认）算。</summary>
    public static bool SystemIsLight
    {
        get
        {
            try
            {
                return Application.Current?.PlatformSettings?.GetColorValues().ThemeVariant
                    == PlatformThemeVariant.Light;
            }
            catch
            {
                return false;
            }
        }
    }

    public static void Set(ThemeMode mode)
    {
        Mode = mode;
        Write();
    }

    /// <summary>只切换明暗的旧入口：跟随系统时由调用方决定落到哪一档。</summary>
    public static void Set(bool light) => Set(light ? ThemeMode.Light : ThemeMode.Dark);

    /// <summary>记住主色：与明暗主题同一份偏好文件，互不覆盖。</summary>
    public static void SetAccent(string hex)
    {
        AccentHex = hex ?? "";
        Write();
    }

    private static void Write()
    {
        var theme = Mode switch
        {
            ThemeMode.Light => "light",
            ThemeMode.System => "system",
            _ => "dark",
        };
        var payload = JsonSerializer.Serialize(new { theme, accent = AccentHex });
        // 写盘出 UI 线程；进程被强杀时可能丢最后一次偏好，可接受
        _ = Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(Dir);
                File.WriteAllText(FilePath, payload);
            }
            catch
            {
                // 写入失败不影响本次运行
            }
        });
    }
}
