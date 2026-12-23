// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>一问一答里的一条消息，角色沿用 system / user / assistant 三档。</summary>
public sealed record AiChatMessage(string Role, string Content)
{
    public static AiChatMessage System(string text) => new("system", text);
    public static AiChatMessage User(string text) => new("user", text);
    public static AiChatMessage Assistant(string text) => new("assistant", text);
}

/// <summary>一次完整回复：失败时 <see cref="Error"/> 是能直接给用户看的一句话。</summary>
public sealed record AiChatReply(bool Ok, string Content, string? Error)
{
    public static AiChatReply Fail(string error) => new(false, "", error);
}

/// <summary>连通性测试结果：耗时与回包都带上，设置页直接展示。</summary>
public sealed record AiTestResult(bool Ok, string Message, string Reply);

/// <summary>流式请求中途出错（HTTP 非 2xx、断流、服务端 error 事件等），调用方接住当一次失败处理。</summary>
public sealed class AiException(string message) : Exception(message);

/// <summary>
/// 第三方 AI 的调用客户端：按配置里的接口格式分两路，业务侧不用关心差异。
/// <list type="bullet">
/// <item><b>OpenAI 兼容</b>：<c>POST {base}/chat/completions</c>，<c>Authorization: Bearer</c>，
/// system 作为一条 message，回包取 <c>choices[0].message.content</c>。</item>
/// <item><b>Anthropic</b>：<c>POST {base}/v1/messages</c>，<c>x-api-key</c> + <c>anthropic-version</c>，
/// system 单独一个字段，回包取 <c>content[].text</c>。</item>
/// </list>
/// <para>
/// 这里只提供最薄的一层：一次问答、流式增量、连通性测试。设备控制、场景生成等业务
/// 能力后续再基于这三个入口往上搭，不把业务逻辑塞进客户端。
/// </para>
/// </summary>
public static partial class AiClient
{
    private const string AnthropicVersion = "2023-06-01";

    private static readonly HttpClient Http = CreateHttp();

    private static readonly JsonSerializerOptions RequestJson = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static HttpClient CreateHttp()
    {
        // 推理型模型首包可能慢，超时给到 90 秒；调用方仍可用 CancellationToken 提前掐断
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("MiHomeHub/1.1.4");
        return http;
    }

    /// <summary>
    /// 把用户填的根地址拼成完整接口地址：只填域名时补 <c>/v1</c>；
    /// 已经填到 <c>/v1</c> 或更深的自定义路径就原样用；误贴完整的
    /// <c>/chat/completions</c>、<c>/messages</c> 也能救回来。
    /// </summary>
    public static string ResolveEndpoint(string baseUrl, string path)
    {
        var url = (baseUrl ?? "").Trim().TrimEnd('/');
        if (url.Length == 0) return "";

        var leaf = "/" + path.TrimStart('/');
        if (url.EndsWith(leaf, StringComparison.OrdinalIgnoreCase))
            url = url[..^leaf.Length];

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "";
        if (uri.AbsolutePath.Trim('/').Length == 0) url += "/v1";
        return url + leaf;
    }

    /// <summary>非流式一问一答；失败不抛异常，统一装进 <see cref="AiChatReply"/>。</summary>
    public static async Task<AiChatReply> ChatAsync(
        AiProviderConfig config,
        IReadOnlyList<AiChatMessage> messages,
        CancellationToken ct = default)
    {
        if (config is null || !config.IsConfigured) return AiChatReply.Fail("还没配置 AI 服务");
        if (messages.Count == 0) return AiChatReply.Fail("消息为空");

        var protocol = AiProtocols.Normalize(config.Protocol);

        try
        {
            using var request = BuildRequest(config, protocol, messages, stream: false);
            if (request is null) return AiChatReply.Fail("接口地址无效，检查是否填了完整地址");

            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
                                           .ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return AiChatReply.Fail(DescribeError(response.StatusCode, text));

            using var doc = JsonDocument.Parse(text);
            // 个别网关 HTTP 200 却回了 {"error":…}，当成功会把空内容当成正常回复
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out _))
                return AiChatReply.Fail(AiApiError.DescribeBody(text));
            return new AiChatReply(true, ReadAnswer(doc.RootElement, protocol), null);
        }
        catch (OperationCanceledException)
        {
            return AiChatReply.Fail(ct.IsCancellationRequested ? "已取消" : "请求超时，检查接口地址或网络");
        }
        catch (HttpRequestException ex)
        {
            return AiChatReply.Fail($"连不上服务：{ex.Message}");
        }
        catch (JsonException)
        {
            return AiChatReply.Fail("服务返回的不是标准 JSON，检查接口格式和接口地址");
        }
    }

    /// <summary>
    /// 流式回复：按 SSE 增量 yield 文本片段，两种格式的 <c>data:</c> 行在这里统一拆。
    /// HTTP 失败或服务端发 error 事件时抛 <see cref="AiException"/>，调用方保留已收到的前半段。
    /// </summary>
    public static async IAsyncEnumerable<string> StreamAsync(
        AiProviderConfig config,
        IReadOnlyList<AiChatMessage> messages,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (config is null || !config.IsConfigured) throw new AiException("还没配置 AI 服务");
        if (messages.Count == 0) throw new AiException("消息为空");

        var protocol = AiProtocols.Normalize(config.Protocol);
        using var request = BuildRequest(config, protocol, messages, stream: true)
                            ?? throw new AiException("接口地址无效，检查是否填了完整地址");
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                                        .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new AiException(DescribeError(response.StatusCode, body));
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var sawData = false;
        var rawBody = new StringBuilder();
        while (true)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null) break;
            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                // 200 但回的是普通 JSON 错误（部分网关会这样）：没有 data 行时把原文攒起来，结束后统一识别
                if (!sawData && line.Trim().Length > 0 && rawBody.Length < 8192)
                    rawBody.AppendLine(line);
                continue;
            }
            sawData = true;

            var data = line[5..].Trim();
            if (data.Length == 0) continue;
            if (data == "[DONE]") break;

            var delta = ReadStreamDelta(data, protocol);
            if (delta.Length > 0) yield return delta;
        }
        if (!sawData && rawBody.Length > 0)
            throw new AiException(AiApiError.DescribeBody(rawBody.ToString()));
    }

    /// <summary>连通性测试：用屏幕上的配置发一句最小请求，回来只给「连没连上」和耗时，不展示模型原话。</summary>
    public static async Task<AiTestResult> TestAsync(AiProviderConfig config, CancellationToken ct = default)
    {
        if (config is null || !config.IsConfigured) return new AiTestResult(false, "先填接口地址和模型", "");

        var probe = new AiProviderConfig
        {
            Preset = config.Preset,
            Protocol = AiProtocols.Normalize(config.Protocol),
            BaseUrl = config.BaseUrl,
            ApiKey = config.ApiKey,
            Model = config.Model,
            Temperature = 0,
            MaxTokens = 64,
        };

        var watch = Stopwatch.StartNew();
        var reply = await ChatAsync(probe, [AiChatMessage.User("只回复两个字：正常")], ct).ConfigureAwait(false);
        watch.Stop();

        if (!reply.Ok) return new AiTestResult(false, reply.Error ?? "连接失败", "");
        // 部分推理模型会把思考过程塞进正文，这里只取耗时，原话不往设置页上贴
        var cost = watch.ElapsedMilliseconds >= 1000
            ? $"{watch.ElapsedMilliseconds / 1000.0:0.0} s"
            : $"{watch.ElapsedMilliseconds} ms";
        return new AiTestResult(true, "连接成功", cost);
    }

    private static HttpRequestMessage? BuildRequest(
        AiProviderConfig config,
        string protocol,
        IReadOnlyList<AiChatMessage> messages,
        bool stream)
        => protocol == AiProtocols.Anthropic
            ? BuildAnthropicRequest(config, messages, stream)
            : BuildOpenAiRequest(config, messages, stream);

    /// <summary>OpenAI 兼容：system 就是普通消息，密钥走 Bearer。</summary>
    private static HttpRequestMessage? BuildOpenAiRequest(
        AiProviderConfig config,
        IReadOnlyList<AiChatMessage> messages,
        bool stream)
    {
        var url = ResolveEndpoint(config.BaseUrl, "chat/completions");
        if (url.Length == 0) return null;

        var array = new JsonArray();
        foreach (var message in messages)
            array.Add(new JsonObject { ["role"] = message.Role, ["content"] = message.Content });

        var body = new JsonObject
        {
            ["model"] = config.Model,
            ["messages"] = array,
            ["temperature"] = Math.Clamp(config.Temperature, 0, 2),
            ["max_tokens"] = Math.Max(1, config.MaxTokens),
            ["stream"] = stream,
        };

        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(RequestJson), Encoding.UTF8, "application/json"),
        };
        var key = config.ApiKey?.Trim();
        if (!string.IsNullOrEmpty(key))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return request;
    }

    /// <summary>Anthropic：system 单独成字段，messages 里只留 user / assistant，密钥走 x-api-key。</summary>
    private static HttpRequestMessage? BuildAnthropicRequest(
        AiProviderConfig config,
        IReadOnlyList<AiChatMessage> messages,
        bool stream)
    {
        var url = ResolveEndpoint(config.BaseUrl, "messages");
        if (url.Length == 0) return null;

        var system = string.Join("\n\n",
            messages.Where(m => m.Role == "system")
                    .Select(m => m.Content)
                    .Where(text => !string.IsNullOrWhiteSpace(text)));

        var array = new JsonArray();
        foreach (var message in messages.Where(m => m.Role is "user" or "assistant"))
            array.Add(new JsonObject { ["role"] = message.Role, ["content"] = message.Content });

        var body = new JsonObject
        {
            ["model"] = config.Model,
            ["max_tokens"] = Math.Max(1, config.MaxTokens),
            ["temperature"] = Math.Clamp(config.Temperature, 0, 1),
            ["messages"] = array,
            ["stream"] = stream,
        };
        if (system.Length > 0) body["system"] = system;

        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(RequestJson), Encoding.UTF8, "application/json"),
        };
        var key = config.ApiKey?.Trim();
        if (!string.IsNullOrEmpty(key))
            request.Headers.TryAddWithoutValidation("x-api-key", key);
        request.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
        return request;
    }

    /// <summary>从完整响应里取答案文本：OpenAI 取 message.content，Anthropic 拼接 content[].text。</summary>
    private static string ReadAnswer(JsonElement root, string protocol)
    {
        if (protocol == AiProtocols.Anthropic)
        {
            if (!root.TryGetProperty("content", out var blocks) || blocks.ValueKind != JsonValueKind.Array)
                return "";
            var text = new StringBuilder();
            foreach (var block in blocks.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object) continue;
                if (ReadText(block, "type") != "text") continue;
                text.Append(ReadText(block, "text"));
            }
            return text.ToString();
        }

        if (!root.TryGetProperty("choices", out var choices)
            || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() == 0)
            return "";

        var choice = choices[0];
        if (choice.TryGetProperty("message", out var message))
        {
            var text = ReadText(message, "content");
            // 推理模型（R1 等）没给正文时，把思考内容兜底返回，至少不是空白
            if (string.IsNullOrWhiteSpace(text)) text = ReadText(message, "reasoning_content");
            if (!string.IsNullOrWhiteSpace(text)) return text;
        }
        return ReadText(choice, "text");
    }

    /// <summary>解析流式的一行 data；心跳 / 注释行返回空串，服务端 error 事件直接抛。</summary>
    private static string ReadStreamDelta(string data, string protocol)
    {
        try
        {
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return "";

            if (protocol == AiProtocols.Anthropic)
            {
                var type = ReadText(root, "type");
                if (type == "error") throw new AiException(AiApiError.DescribeBody(data));
                if (type != "content_block_delta") return "";
                if (!root.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                    return "";
                return ReadText(delta, "text");
            }

            // OpenAI 兼容的流里也可能塞一条 {"error":…}（额度用完、内容被拦等），别当空增量吞掉
            if (root.TryGetProperty("error", out _))
                throw new AiException(AiApiError.DescribeBody(data));

            if (!root.TryGetProperty("choices", out var choices)
                || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() == 0)
                return "";

            var choice = choices[0];
            if (choice.TryGetProperty("delta", out var openAiDelta)) return ReadText(openAiDelta, "content");
            if (choice.TryGetProperty("message", out var message)) return ReadText(message, "content");
            return "";
        }
        catch (JsonException)
        {
            // 心包 / 注释行：不是合法 JSON，跳过即可
            return "";
        }
    }

    private static string ReadText(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    /// <summary>把服务端的错误体整理成一句能看懂的话：按各家的 code / type / message 识别具体原因，取不到才落到状态码。</summary>
    private static string DescribeError(System.Net.HttpStatusCode statusCode, string body)
        => AiApiError.Describe((int)statusCode, body);

    /// <summary>OpenAI 与 Anthropic 的错误体都是 <c>{"error":{"message":…}}</c>，一套读法够用。</summary>
    private static string ReadErrorMessage(JsonElement root)
    {
        if (root.TryGetProperty("error", out var error))
        {
            if (error.ValueKind == JsonValueKind.String) return error.GetString() ?? "";
            if (error.ValueKind == JsonValueKind.Object) return ReadText(error, "message");
        }
        return ReadText(root, "message");
    }
}
