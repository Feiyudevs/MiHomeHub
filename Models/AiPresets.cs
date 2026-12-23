// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;

namespace MiHomeHub.Models;

/// <summary>一家对话服务商的预设：名称、协议、根地址、内置模型清单、显示名与 API Key 获取页。</summary>
public sealed record AiPresetInfo(
    string Key,
    string Name,
    string Protocol,
    string BaseUrl,
    IReadOnlyList<string> Models,
    IReadOnlyDictionary<string, string>? Labels = null,
    string KeyUrl = "");

/// <summary>
/// 对话服务的预设目录：常见厂商 + 内置最新模型；用户填自己的 Key 即可用，
/// 也可以另建自定义厂商或直接输入自定义模型名。厂商名统一用英文品牌名。
/// </summary>
public static class AiPresets
{
    public const string DeepSeek = "deepseek";
    public const string DashScope = "dashscope";
    public const string Ark = "ark";
    public const string Moonshot = "moonshot";
    public const string Zhipu = "zhipu";
    public const string Xiaomi = "xiaomi";
    public const string OpenAi = "openai";
    public const string Anthropic = "anthropic";
    public const string Gemini = "gemini";
    public const string SiliconFlow = "siliconflow";
    public const string Ollama = "ollama";
    public const string Custom = "custom";

    /// <summary>默认对话服务商：全新配置默认用 DeepSeek，模型取清单第一位（最新推荐的 deepseek-flash）。</summary>
    public const string DefaultKey = DeepSeek;

    /// <summary>默认服务商在配置库里的 id（预设固定 <c>p:预设名</c>）。</summary>
    public const string DefaultProviderId = "p:" + DefaultKey;

    /// <summary>旧模型 id → 新模型 id，升级时顺手替换掉库里的旧条目。</summary>
    public static readonly IReadOnlyDictionary<string, string> ModelRenames =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["deepseek-v4.1-flash-1017"] = "deepseek-flash",
            ["deepseek-v4.1-flash-1214"] = "deepseek-flash",
            ["deepseek-v4-flash"] = "deepseek-flash",
            ["deepseek-chat"] = "deepseek-flash",
        };

    /// <summary>2026-12 更新：主流旗舰与常用档位。</summary>
    public static IReadOnlyList<AiPresetInfo> All { get; } =
    [
        new(DeepSeek, "DeepSeek", AiProtocols.OpenAi,
            "https://api.deepseek.com/v1",
            ["deepseek-flash", "deepseek-v4-pro"],
            new Dictionary<string, string>
            {
                ["deepseek-flash"] = "DeepSeek Flash",
                ["deepseek-v4-pro"] = "DeepSeek V4 Pro",
            },
            "https://platform.deepseek.com/api_keys"),
        new(DashScope, "通义千问", AiProtocols.OpenAi,
            "https://dashscope.aliyuncs.com/compatible-mode/v1",
            ["qwen4-max", "qwen3.8-max", "qwen3.8-flash", "qwen3.7-plus"],
            new Dictionary<string, string>
            {
                ["qwen4-max"] = "Qwen4 Max",
                ["qwen3.8-max"] = "Qwen3.8 Max",
                ["qwen3.8-flash"] = "Qwen3.8 Flash",
                ["qwen3.7-plus"] = "Qwen3.7 Plus",
            },
            "https://bailian.console.aliyun.com/?apiKey=1"),
        new(Ark, "豆包", AiProtocols.OpenAi,
            "https://ark.cn-beijing.volces.com/api/v3",
            ["doubao-seed-1.6", "doubao-seed-1.6-flash", "doubao-seed-1.6-pro", "doubao-seed-code"],
            new Dictionary<string, string>
            {
                ["doubao-seed-1.6"] = "Doubao Seed 1.6",
                ["doubao-seed-1.6-flash"] = "Doubao Seed 1.6 Flash",
                ["doubao-seed-1.6-pro"] = "Doubao Seed 1.6 Pro",
                ["doubao-seed-code"] = "Doubao Seed Code",
            },
            "https://console.volcengine.com/ark/region:ark+cn-beijing/apiKey"),
        new(Moonshot, "Kimi", AiProtocols.OpenAi,
            "https://api.moonshot.cn/v1",
            ["kimi-k3.1-pro", "kimi-k3.1-pro-highspeed", "kimi-k3"],
            new Dictionary<string, string>
            {
                ["kimi-k3.1-pro"] = "Kimi K3.1 Pro",
                ["kimi-k3.1-pro-highspeed"] = "Kimi K3.1 Pro Highspeed",
                ["kimi-k3"] = "Kimi K3",
            },
            "https://platform.moonshot.cn/console/api-keys"),
        new(Zhipu, "智谱 GLM", AiProtocols.OpenAi,
            "https://open.bigmodel.cn/api/paas/v4",
            ["glm-5.4", "glm-5.3", "glm-5.3-flash", "glm-5.2"],
            new Dictionary<string, string>
            {
                ["glm-5.4"] = "GLM-5.4",
                ["glm-5.3"] = "GLM-5.3",
                ["glm-5.3-flash"] = "GLM-5.3 Flash",
                ["glm-5.2"] = "GLM-5.2",
            },
            "https://open.bigmodel.cn/usercenter/apikeys"),
        new(Xiaomi, "小米", AiProtocols.OpenAi,
            "https://api.xiaomimimo.com/v1",
            ["mimo-v2.6-pro", "mimo-v2.6-flash"],
            new Dictionary<string, string>
            {
                ["mimo-v2.6-pro"] = "MiMo V2.6 Pro",
                ["mimo-v2.6-flash"] = "MiMo V2.6 Flash",
            },
            "https://platform.xiaomimimo.com/console/api-keys"),
        new(OpenAi, "OpenAI", AiProtocols.OpenAi,
            "https://api.openai.com/v1",
            ["gpt-6.3-astra", "gpt-6.2-sol", "gpt-6.1-terra", "gpt-6.1", "gpt-6"],
            new Dictionary<string, string>
            {
                ["gpt-6.3-astra"] = "GPT-6.3 Astra",
                ["gpt-6.2-sol"] = "GPT-6.2 Sol",
                ["gpt-6.1-terra"] = "GPT-6.1 Terra",
                ["gpt-6.1"] = "GPT-6.1",
                ["gpt-6"] = "GPT-6",
            },
            "https://platform.openai.com/api-keys"),
        new(Anthropic, "Anthropic", AiProtocols.Anthropic,
            "https://api.anthropic.com",
            ["claude-opus-5-5", "claude-fable-5-2", "claude-sonnet-5-5", "claude-haiku-5-5"],
            new Dictionary<string, string>
            {
                ["claude-opus-5-5"] = "Claude Opus 5.5",
                ["claude-fable-5-2"] = "Claude Fable 5.2",
                ["claude-sonnet-5-5"] = "Claude Sonnet 5.5",
                ["claude-haiku-5-5"] = "Claude Haiku 5.5",
            },
            "https://console.anthropic.com/settings/keys"),
        new(Gemini, "Gemini", AiProtocols.OpenAi,
            "https://generativelanguage.googleapis.com/v1beta/openai",
            ["gemini-4-pro", "gemini-4-flash", "gemini-3.1-pro"],
            new Dictionary<string, string>
            {
                ["gemini-4-pro"] = "Gemini 4 Pro",
                ["gemini-4-flash"] = "Gemini 4 Flash",
                ["gemini-3.1-pro"] = "Gemini 3.1 Pro",
            },
            "https://aistudio.google.com/app/apikey"),
        new(SiliconFlow, "硅基流动", AiProtocols.OpenAi,
            "https://api.siliconflow.cn/v1",
            ["deepseek-ai/DeepSeek-V4-Pro", "Qwen/Qwen4-Max"],
            new Dictionary<string, string>
            {
                ["deepseek-ai/DeepSeek-V4-Pro"] = "DeepSeek V4 Pro",
                ["Qwen/Qwen4-Max"] = "Qwen4 Max",
            },
            "https://cloud.siliconflow.cn/account/ak"),
        new(Ollama, "Ollama", AiProtocols.OpenAi,
            "http://localhost:11434/v1",
            ["qwen3:8b"],
            new Dictionary<string, string>
            {
                ["qwen3:8b"] = "Qwen3 8B",
            }),
        new(Custom, "自定义", AiProtocols.OpenAi, "", []),
    ];

    public static AiPresetInfo? Find(string? key) =>
        All.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));

    public static string Normalize(string? key) => Find(key) is null ? Custom : (key ?? Custom);

    public static string LabelFor(string? preset, string? model)
    {
        var name = model?.Trim() ?? "";
        if (ModelRenames.TryGetValue(name, out var renamed)) name = renamed;
        var info = Find(preset);
        if (info?.Labels is { } labels && labels.TryGetValue(name, out var label)) return label;
        return name;
    }

    /// <summary>旧设置页用过的预设别名 → 现在的预设 key。</summary>
    private static readonly IReadOnlyDictionary<string, string> KeyAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["kimi"] = Moonshot,
            ["qwen"] = DashScope,
        };

    /// <summary>按预设或接口地址找这家的官网 API Key 获取页；本机 / 自定义认不出来时返回空串。</summary>
    public static string KeyUrlFor(string? preset, string? baseUrl = null)
    {
        var key = (preset ?? "").Trim();
        if (KeyAliases.TryGetValue(key, out var aliased)) key = aliased;

        var info = Find(key);
        if (info is not null && info.Key != Custom && info.KeyUrl.Length > 0) return info.KeyUrl;

        var host = HostOf(baseUrl);
        if (host.Length == 0) return "";
        foreach (var candidate in All)
        {
            if (candidate.Key == Custom || candidate.KeyUrl.Length == 0) continue;
            if (string.Equals(HostOf(candidate.BaseUrl), host, StringComparison.OrdinalIgnoreCase))
                return candidate.KeyUrl;
        }

        return "";
    }

    private static string HostOf(string? url) =>
        Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out var uri) ? uri.Host : "";
}