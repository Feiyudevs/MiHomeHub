// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiHomeHub.Services;

namespace MiHomeHub.Services.Weather;

/// <summary>
/// 天气数据源配置：用户自己填的和风天气 API Key 与 API Host。
/// 留在本机 <c>%APPDATA%\Feiyu\MiHomeHub\config\weather-config.json</c>，不进备份包、不上传。
/// 留空时继续走免费的 Open-Meteo。
/// </summary>
public sealed class WeatherConfig
{
    /// <summary>和风天气 API KEY（控制台「项目管理 → 凭据」里生成）。</summary>
    public string QWeatherKey { get; set; } = "";

    /// <summary>和风天气 API Host（控制台「设置 → API Host」里那串域名）；老账号可留空用公共地址。</summary>
    public string QWeatherHost { get; set; } = "";

    [JsonIgnore]
    public bool HasKey => !string.IsNullOrWhiteSpace(QWeatherKey);

    /// <summary>去掉协议头、路径与首尾空白后的纯域名，用于拼 https 地址。</summary>
    [JsonIgnore]
    public string NormalizedHost
    {
        get
        {
            var h = (QWeatherHost ?? "").Trim();
            if (h.Length == 0) return "api.qweather.com";
            if (h.Contains("://", StringComparison.Ordinal))
            {
                if (Uri.TryCreate(h, UriKind.Absolute, out var uri)) h = uri.Host;
            }
            int slash = h.IndexOf('/');
            if (slash >= 0) h = h[..slash];
            return h.Length > 0 ? h : "api.qweather.com";
        }
    }
}

public static class WeatherConfigStore
{
    private static readonly string FilePath = Path.Combine(AppPaths.ConfigDir, "weather-config.json");

    private static WeatherConfig? _current;

    public static WeatherConfig Current => _current ??= Load();

    public static void RefreshFromDisk() => _current = null;

    public static void Save(WeatherConfig config)
    {
        config.QWeatherKey = (config.QWeatherKey ?? "").Trim();
        config.QWeatherHost = (config.QWeatherHost ?? "").Trim();
        _current = config;
        try
        {
            Directory.CreateDirectory(AppPaths.ConfigDir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(config));
        }
        catch
        {
            // 写盘失败只在本次运行内生效，不打断输入
        }
    }

    private static WeatherConfig Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<WeatherConfig>(File.ReadAllText(FilePath)) ?? new WeatherConfig();
        }
        catch
        {
            // 文件读坏当没填，继续走 Open-Meteo
        }
        return new WeatherConfig();
    }
}