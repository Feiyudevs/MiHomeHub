// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiHomeHub.Services.Speech;

/// <summary>语音识别配置：当前引擎的凭证。换引擎只改 <see cref="Engine"/>，凭证沿用。</summary>
public sealed class SpeechConfig
{
    /// <summary>Access Token；非空即视为已配置。豆包流式只认它（X-Api-Key），不需要 AppID。</summary>
    public string Token { get; set; } = "";

    /// <summary>引擎 key，见 <see cref="SpeechEngines.All"/>。</summary>
    public string Engine { get; set; } = SpeechEngines.DefaultKey;

    [JsonIgnore]
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Token);

    [JsonIgnore]
    public SpeechEngine SelectedEngine => SpeechEngines.Find(Engine);

    [JsonIgnore]
    public string ResourceId => SelectedEngine.ResourceId;

    [JsonIgnore]
    public string Url => SelectedEngine.Url;
}

/// <summary>一家语音识别引擎：label 给人看，resourceId / url 给协议用，consoleUrl 给人去拿密钥。</summary>
public sealed record SpeechEngine(string Key, string Label, string ResourceId, string Url, string ConsoleUrl, string Note);

/// <summary>
/// 语音引擎目录。现在只有豆包流式 2.0 的两档计费，
/// 以后接别家就在 <see cref="All"/> 里加一条、再配一个对应的会话实现。
/// </summary>
public static class SpeechEngines
{
    public const string DurationKey = "volc.sauc.duration";
    public const string ConcurrentKey = "volc.sauc.concurrent";

    public const string DefaultKey = DurationKey;

    /// <summary>豆包语音控制台：创建应用后能直接看到 Access Token。</summary>
    private const string VolcConsole = "https://console.volcengine.com/speech/app";

    public static IReadOnlyList<SpeechEngine> All { get; } =
    [
        new(DurationKey, "Doubao Stream 2.0 · Hourly", "volc.seedasr.sauc.duration",
            VolcAsrProtocol.UrlAsync, VolcConsole, "按小时计费，每月有免费额度，个人日常用这个"),
        new(ConcurrentKey, "Doubao Stream 2.0 · Concurrent", "volc.seedasr.sauc.concurrent",
            VolcAsrProtocol.UrlAsync, VolcConsole, "按并发路数计费，多人同时说话才需要"),
    ];

    /// <summary>按 key 找；旧版本存过 duration / concurrent 这种短名，一并兼容。</summary>
    public static SpeechEngine Find(string? key)
    {
        var normalized = key?.Trim() ?? "";
        if (normalized is "duration" or "volc2_duration") normalized = DurationKey;
        if (normalized is "concurrent" or "volc2_concurrent") normalized = ConcurrentKey;
        return All.FirstOrDefault(e => string.Equals(e.Key, normalized, StringComparison.OrdinalIgnoreCase))
               ?? All[0];
    }
}

/// <summary>
/// 语音识别配置的读写：统一落在 <c>%APPDATA%\Feiyu\MiHomeHub\data\ai.db</c> 的 meta 表（见 <see cref="AiDatabase"/>）。
/// 跟 AI 配置一样按「库 + 静态当前值」用，改完立刻落库，两个入口（小爱同学、AI 管家）下一次说话就生效。
/// </summary>
public static class SpeechConfigStore
{
    private const string MetaToken = "speech.token";
    private const string MetaEngine = "speech.engine";

    private static SpeechConfig? _current;

    public static SpeechConfig Current => _current ??= Load();

    public static bool IsConfigured => Current.IsConfigured;

    /// <summary>库被别的实例改过时重新读一遍。</summary>
    public static void RefreshFromDisk() => _current = null;

    public static void Save(SpeechConfig config)
    {
        config.Token = config.Token?.Trim() ?? "";
        config.Engine = SpeechEngines.Find(config.Engine).Key;

        using (var conn = AiDatabase.Open())
        using (var tx = conn.BeginTransaction())
        {
            AiDatabase.SetMeta(conn, tx, MetaToken, config.Token);
            AiDatabase.SetMeta(conn, tx, MetaEngine, config.Engine);
            tx.Commit();
        }
        _current = config;
    }

    private static SpeechConfig Load()
    {
        try
        {
            using var conn = AiDatabase.Open();
            var config = new SpeechConfig
            {
                Token = AiDatabase.GetMeta(conn, null, MetaToken) ?? "",
                Engine = AiDatabase.GetMeta(conn, null, MetaEngine) ?? SpeechEngines.DefaultKey,
            };
            config.Engine = SpeechEngines.Find(config.Engine).Key;
            return config;
        }
        catch
        {
            // 库打不开 / 读坏了别拦启动：当成没填，用户重填一次即可
            return new SpeechConfig();
        }
    }
}
