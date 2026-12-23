// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace MiHomeHub.Models;

/// <summary>
/// 一路第三方 AI 服务的连接配置：接口格式只有两档，换服务商就是换地址 + 模型名，调用代码不用动。
/// <list type="bullet">
/// <item><c>openai</c>：OpenAI 兼容的 <c>/chat/completions</c>，绝大多数国内服务商都走这套。</item>
/// <item><c>anthropic</c>：Claude 的 <c>/v1/messages</c>，密钥走 <c>x-api-key</c> 头。</item>
/// </list>
/// <para>
/// <see cref="ApiKey"/> 只在内存里是明文；写盘前由 <c>AiConfigStore</c> 走 <c>SecretStore</c>
/// 加密，配置文件里不留明文。
/// </para>
/// </summary>
public sealed class AiProviderConfig
{
    /// <summary>服务商 id：预设固定 <c>p:预设名</c>，自定义 <c>c:随机串</c>；空 = 尚未保存。</summary>
    public string Id { get; set; } = "";

    /// <summary>显示名：自定义厂商自己起名，预设用预设名。</summary>
    public string Name { get; set; } = "";

    /// <summary>true = 用户自建的厂商（下拉里排在预设前面）。</summary>
    public bool IsCustom { get; set; }

    /// <summary>来自哪家预设（openai / xiaomi / deepseek / … / custom）。</summary>
    public string Preset { get; set; } = "custom";

    /// <summary>接口格式：<see cref="AiProtocols.OpenAi"/> 或 <see cref="AiProtocols.Anthropic"/>。</summary>
    public string Protocol { get; set; } = AiProtocols.OpenAi;

    /// <summary>接口根地址，如 <c>https://api.deepseek.com/v1</c>；只填域名时请求前自动补 <c>/v1</c>。</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>API Key；本机服务（Ollama 等）可以留空。</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>当前使用的模型名，原样透传给服务商，如 <c>deepseek-chat</c>。</summary>
    public string Model { get; set; } = "";

    /// <summary>这家服务商下用户添加过的全部模型，切换时从里面挑。</summary>
    public List<string> Models { get; set; } = new();

    /// <summary>采样温度；0 更稳定，1 更发散。</summary>
    public double Temperature { get; set; } = 0.7;

    /// <summary>单次回复的 token 上限。</summary>
    public int MaxTokens { get; set; } = 4096;

    /// <summary>
    /// 请求时告诉服务商关闭思考过程（DeepSeek 的思考模型带图调工具时会把 max_tokens 全花在思考上，
    /// 根本走不到工具调用）。只影响单次请求的副本，不读写配置。
    /// </summary>
    [JsonIgnore]
    public bool DisableThinking { get; set; }

    /// <summary>地址和模型都填了才算配好；缺一个就不发请求。</summary>
    [JsonIgnore]
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(Model);
}

/// <summary>接口格式的字符串口径（落盘用字符串，改枚举不会把旧配置读坏）。</summary>
public static class AiProtocols
{
    public const string OpenAi = "openai";
    public const string Anthropic = "anthropic";

    /// <summary>认不出来的值一律按 OpenAI 兼容处理。</summary>
    public static string Normalize(string? value) =>
        string.Equals(value, Anthropic, StringComparison.OrdinalIgnoreCase) ? Anthropic : OpenAi;
}
