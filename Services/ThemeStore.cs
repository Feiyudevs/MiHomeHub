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

/// <summary>界面主题：深色 / 浅色 / 毛玻璃（深色玻璃质感）。</summary>
public enum ThemeMode
{
    Dark,
    Light,
    Glass,
}

/// <summary>主题偏好持久化在 %APPDATA%\Feiyu\MiHomeHub\theme.json，与 auth.json 同目录。</summary>
public static class ThemeStore
{
    private static readonly string Dir = AppPaths.ConfigDir;
    private static readonly string FilePath = Path.Combine(Dir, "theme.json");

    /// <summary>未选过、或偏好文件损坏时都是深色。</summary>
    public static ThemeMode Mode { get; private set; } = ThemeMode.Dark;

    /// <summary>实际明暗：毛玻璃走深色底；拿不到平台信息按深色算。</summary>
    public static bool IsLight => Mode == ThemeMode.Light;

    /// <summary>毛玻璃主题：主窗挂原生磨砂，并换上一整套半透明玻璃画刷。</summary>
    public static bool Glass => Mode == ThemeMode.Glass;

    /// <summary>自定义主色（#RRGGBB）；空串表示用默认品牌紫。</summary>
    public static string AccentHex { get; private set; } = "";

    static ThemeStore()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
                var legacyGlass = doc.RootElement.TryGetProperty("glass", out var g) && g.ValueKind == JsonValueKind.True;
                Mode = doc.RootElement.TryGetProperty("theme", out var t)
                    ? t.GetString() switch
                    {
                        "light" => ThemeMode.Light,
                        "glass" => ThemeMode.Glass,
                        // 旧版「跟随系统」取消后按当前系统明暗落到深 / 浅两档
                        "system" => SystemIsLight ? ThemeMode.Light : ThemeMode.Dark,
                        _ => legacyGlass ? ThemeMode.Glass : ThemeMode.Dark,
                    }
                    : legacyGlass ? ThemeMode.Glass : ThemeMode.Dark;
                AccentHex = doc.RootElement.TryGetProperty("accent", out var a) ? a.GetString() ?? "" : "";
            }
        }
        catch
        {
            // 偏好文件损坏时静默回落深色
        }
        // 不支持毛玻璃的平台回落深色
        if (Mode == ThemeMode.Glass && !GlassBrushScope.IsSupported) Mode = ThemeMode.Dark;
    }

    /// <summary>交给 Avalonia 的明暗变体：毛玻璃复用深色资源字典，半透明色值由 GlassBrushScope 覆盖。</summary>
    public static ThemeVariant CurrentVariant => Mode == ThemeMode.Light ? ThemeVariant.Light : ThemeVariant.Dark;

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

    /// <summary>主题模式变更通知（供弹窗等常驻控件在切回实色主题时撤掉抓屏磨砂底）。</summary>
    public static event Action? Changed;

    public static void Set(ThemeMode mode)
    {
        if (Mode == mode) return;
        Mode = mode;
        Write();
        Changed?.Invoke();
    }

    /// <summary>只切换明暗的旧入口。</summary>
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
            ThemeMode.Glass => "glass",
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