// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 带工具的一轮对话：把 <see cref="AiTurn"/> 序列化成两家协议各自认的形状，
/// 再把 <c>tool_calls</c> / <c>tool_use</c> 解析回统一结构。
/// <para>
/// 业务层只跟 <see cref="AiTurn"/>、<see cref="AiToolSpec"/> 打交道，协议差异全部收在这一个文件里。
/// 这里不做流式：工具轮次本来就要等完整参数，最终回复再单独接流式也不迟。
/// </para>
/// </summary>
public static partial class AiClient
{
    /// <summary>最多带 64 个工具；再多说明工具设计有问题，不是模型的问题。</summary>
    private const int MaxTools = 64;

    /// <summary>一轮请求（可带工具），返回正文与工具调用；失败不抛异常，装进 <see cref="AiModelReply"/>。</summary>
    public static async Task<AiModelReply> ChatWithToolsAsync(
        AiProviderConfig config,
        IReadOnlyList<AiTurn> turns,
        IReadOnlyList<AiToolSpec> tools,
        CancellationToken ct = default)
    {
        if (config is null || !config.IsConfigured) return AiModelReply.Fail("还没配置 AI 服务");
        if (turns.Count == 0) return AiModelReply.Fail("消息为空");

        var protocol = AiProtocols.Normalize(config.Protocol);
        var specs = tools.Count > MaxTools ? tools.Take(MaxTools).ToList() : tools;

        try
        {
            using var request = protocol == AiProtocols.Anthropic
                ? BuildAnthropicToolRequest(config, turns, specs)
                : BuildOpenAiToolRequest(config, turns, specs);
            if (request is null) return AiModelReply.Fail("接口地址无效，检查是否填了完整地址");

            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
                                           .ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return AiModelReply.Fail(DescribeError(response.StatusCode, text));

            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out _))
                return AiModelReply.Fail(AiApiError.DescribeBody(text));
            return protocol == AiProtocols.Anthropic
                ? ReadAnthropicToolReply(doc.RootElement)
                : ReadOpenAiToolReply(doc.RootElement);
        }
        catch (OperationCanceledException)
        {
            return AiModelReply.Fail(ct.IsCancellationRequested ? "已取消" : "请求超时，检查接口地址或网络");
        }
        catch (HttpRequestException ex)
        {
            return AiModelReply.Fail($"连不上服务：{ex.Message}");
        }
        catch (JsonException)
        {
            return AiModelReply.Fail("服务返回的不是标准 JSON，检查接口格式和接口地址");
        }
    }

    // ===== 流式 =====

    /// <summary>
    /// 流式版本：正文边到边回，工具调用与正文一起攒到收尾再一次性给出。
    /// <para>
    /// <paramref name="onDelta"/> 在读取循环里同步调用，调用方自己负责切回 UI 线程；
    /// 请求失败 / 中途断开都按 <see cref="AiModelReply.Fail"/> 返回，已流出的前半段由调用方保留。
    /// </para>
    /// </summary>
    public static async Task<AiModelReply> ChatWithToolsStreamAsync(
        AiProviderConfig config,
        IReadOnlyList<AiTurn> turns,
        IReadOnlyList<AiToolSpec> tools,
        Action<string> onDelta,
        CancellationToken ct = default)
    {
        if (config is null || !config.IsConfigured) return AiModelReply.Fail("还没配置 AI 服务");
        if (turns.Count == 0) return AiModelReply.Fail("消息为空");

        var protocol = AiProtocols.Normalize(config.Protocol);
        var specs = tools.Count > MaxTools ? tools.Take(MaxTools).ToList() : tools;
        var text = new StringBuilder();
        var reasoning = new StringBuilder();
        var calls = new Dictionary<int, StreamToolAcc>();

        try
        {
            using var request = protocol == AiProtocols.Anthropic
                ? BuildAnthropicToolRequest(config, turns, specs, stream: true)
                : BuildOpenAiToolRequest(config, turns, specs, stream: true);
            if (request is null) return AiModelReply.Fail("接口地址无效，检查是否填了完整地址");

            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                                           .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                return AiModelReply.Fail(DescribeError(response.StatusCode, error));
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
                    // 200 但回的是普通 JSON 错误（部分网关会这样）：没有 data 行时攒起来等结束后统一识别
                    if (!sawData && line.Trim().Length > 0 && rawBody.Length < 8192)
                        rawBody.AppendLine(line);
                    continue;
                }
                sawData = true;

                var data = line[5..].Trim();
                if (data.Length == 0) continue;
                if (data == "[DONE]") break;

                var finished = protocol == AiProtocols.Anthropic
                    ? ApplyAnthropicChunk(data, text, reasoning, calls, onDelta)
                    : ApplyOpenAiChunk(data, text, reasoning, calls, onDelta);
                if (finished) break;
            }

            if (!sawData && rawBody.Length > 0)
                return AiModelReply.Fail(AiApiError.DescribeBody(rawBody.ToString()));
        }
        catch (AiException ex)
        {
            return AiModelReply.Fail(ex.Message);
        }
        catch (OperationCanceledException)
        {
            return AiModelReply.Fail(ct.IsCancellationRequested ? "已取消" : "请求超时，检查接口地址或网络");
        }
        catch (HttpRequestException ex)
        {
            return AiModelReply.Fail($"连不上服务：{ex.Message}");
        }
        catch (JsonException)
        {
            return AiModelReply.Fail("服务返回的不是标准 JSON，检查接口格式和接口地址");
        }

        // 正文为空时绝不拿思考内容顶替：否则一轮「只想了没答」会把整段思维链当成回答贴进气泡
        return new AiModelReply(text.ToString(), CollectCalls(calls), null, reasoning.ToString());
    }

    /// <summary>流里攒下来的一次工具调用：id / 名字可能只来一半，参数一定是碎片拼起来的。</summary>
    private sealed class StreamToolAcc
    {
        public string Id = "";
        public string Name = "";
        public readonly StringBuilder Args = new();
    }

    private static List<AiToolCall> CollectCalls(Dictionary<int, StreamToolAcc> calls) =>
        calls.OrderBy(pair => pair.Key)
             .Where(pair => pair.Value.Name.Length > 0)
             .Select(pair => new AiToolCall(
                 pair.Value.Id.Length > 0 ? pair.Value.Id : $"call_{pair.Key}",
                 pair.Value.Name,
                 pair.Value.Args.Length > 0 ? pair.Value.Args.ToString() : "{}"))
             .ToList();

    /// <summary>解析 OpenAI 兼容的一条 <c>data:</c>；返回 true 表示这一轮已经说完了。</summary>
    private static bool ApplyOpenAiChunk(
        string data,
        StringBuilder text,
        StringBuilder reasoning,
        Dictionary<int, StreamToolAcc> calls,
        Action<string> onDelta)
    {
        using var doc = JsonDocument.Parse(data);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return false;
        // 流里塞一条 {"error":…}（额度用完、内容被拦等）：按失败抛出，别当空增量吞掉
        if (root.TryGetProperty("error", out _))
            throw new AiException(AiApiError.DescribeBody(data));
        if (!root.TryGetProperty("choices", out var choices)
            || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() == 0)
            return false;

        var choice = choices[0];
        if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
        {
            var piece = ReadText(delta, "content");
            if (piece.Length > 0)
            {
                text.Append(piece);
                onDelta(piece);
            }

            // 不同网关字段名不一样：reasoning_content / reasoning，只攒起来判断是否「只想了没答」
            var think = ReadText(delta, "reasoning_content");
            if (think.Length == 0) think = ReadText(delta, "reasoning");
            if (think.Length > 0) reasoning.Append(think);

            if (delta.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in toolCalls.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var index = item.TryGetProperty("index", out var idx) && idx.TryGetInt32(out var n) ? n : 0;
                    if (!calls.TryGetValue(index, out var acc))
                    {
                        acc = new StreamToolAcc();
                        calls[index] = acc;
                    }

                    var id = ReadText(item, "id");
                    if (id.Length > 0) acc.Id = id;
                    if (item.TryGetProperty("function", out var function) && function.ValueKind == JsonValueKind.Object)
                    {
                        var name = ReadText(function, "name");
                        if (name.Length > 0) acc.Name = name;
                        var args = ReadText(function, "arguments");
                        if (args.Length > 0) acc.Args.Append(args);
                    }
                }
            }
        }

        return choice.TryGetProperty("finish_reason", out var finish)
               && finish.ValueKind == JsonValueKind.String
               && finish.GetString() is { Length: > 0 };
    }

    /// <summary>解析 Anthropic 的一条 <c>data:</c>；返回 true 表示 <c>message_stop</c> 到了。</summary>
    private static bool ApplyAnthropicChunk(
        string data,
        StringBuilder text,
        StringBuilder reasoning,
        Dictionary<int, StreamToolAcc> calls,
        Action<string> onDelta)
    {
        using var doc = JsonDocument.Parse(data);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return false;

        var type = ReadText(root, "type");
        var index = root.TryGetProperty("index", out var idx) && idx.TryGetInt32(out var n) ? n : 0;

        switch (type)
        {
            case "content_block_start":
            {
                if (!root.TryGetProperty("content_block", out var block) || block.ValueKind != JsonValueKind.Object)
                    return false;
                var kind = ReadText(block, "type");
                if (kind == "text")
                {
                    var initial = ReadText(block, "text");
                    if (initial.Length > 0)
                    {
                        text.Append(initial);
                        onDelta(initial);
                    }
                }
                else if (kind == "thinking")
                {
                    var initial = ReadText(block, "thinking");
                    if (initial.Length > 0) reasoning.Append(initial);
                }
                else if (kind == "tool_use")
                {
                    calls[index] = new StreamToolAcc
                    {
                        Id = ReadText(block, "id"),
                        Name = ReadText(block, "name"),
                    };
                }
                return false;
            }
            case "content_block_delta":
            {
                if (!root.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                    return false;
                var kind = ReadText(delta, "type");
                if (kind == "text_delta")
                {
                    var piece = ReadText(delta, "text");
                    if (piece.Length > 0)
                    {
                        text.Append(piece);
                        onDelta(piece);
                    }
                }
                else if (kind == "thinking_delta")
                {
                    var think = ReadText(delta, "thinking");
                    if (think.Length > 0) reasoning.Append(think);
                }
                else if (kind == "input_json_delta")
                {
                    var partial = ReadText(delta, "partial_json");
                    if (partial.Length > 0)
                    {
                        if (!calls.TryGetValue(index, out var acc))
                        {
                            acc = new StreamToolAcc();
                            calls[index] = acc;
                        }
                        acc.Args.Append(partial);
                    }
                }
                return false;
            }
            case "message_stop":
                return true;
            case "error":
                // 服务端在流里报错：按失败抛给调用方，前半段正文由调用方决定留不留
                throw new AiException(AiApiError.DescribeBody(data));
            default:
                return false;
        }
    }

    // ===== OpenAI 兼容 =====

    private static HttpRequestMessage? BuildOpenAiToolRequest(
        AiProviderConfig config,
        IReadOnlyList<AiTurn> turns,
        IReadOnlyList<AiToolSpec> tools,
        bool stream = false)
    {
        var url = ResolveEndpoint(config.BaseUrl, "chat/completions");
        if (url.Length == 0) return null;

        var messages = new JsonArray();
        foreach (var turn in turns)
        {
            switch (turn.Role)
            {
                case "assistant":
                {
                    var message = new JsonObject { ["role"] = "assistant", ["content"] = turn.Text ?? "" };
                    if (turn.Calls is { Count: > 0 })
                    {
                        var calls = new JsonArray();
                        foreach (var call in turn.Calls)
                        {
                            calls.Add(new JsonObject
                            {
                                ["id"] = call.Id,
                                ["type"] = "function",
                                ["function"] = new JsonObject
                                {
                                    ["name"] = call.Name,
                                    ["arguments"] = call.ArgumentsJson,
                                },
                            });
                        }
                        message["tool_calls"] = calls;
                    }
                    messages.Add(message);
                    break;
                }
                case "tool":
                    messages.Add(new JsonObject
                    {
                        ["role"] = "tool",
                        ["tool_call_id"] = turn.ToolCallId ?? "",
                        ["content"] = turn.Text ?? "",
                    });
                    break;
                case "user" when turn.Images is { Count: > 0 }:
                {
                    // 带图的一轮：content 换成块数组，图在前、文字在后（两家都认这个顺序）
                    var blocks = new JsonArray();
                    foreach (var image in turn.Images)
                        blocks.Add(new JsonObject
                        {
                            ["type"] = "image_url",
                            ["image_url"] = new JsonObject { ["url"] = image.DataUrl },
                        });
                    if (!string.IsNullOrWhiteSpace(turn.Text))
                        blocks.Add(new JsonObject { ["type"] = "text", ["text"] = turn.Text });
                    messages.Add(new JsonObject { ["role"] = "user", ["content"] = blocks });
                    break;
                }
                default:
                    messages.Add(new JsonObject { ["role"] = turn.Role, ["content"] = turn.Text ?? "" });
                    break;
            }
        }

        var body = new JsonObject
        {
            ["model"] = config.Model,
            ["messages"] = messages,
            ["temperature"] = Math.Clamp(config.Temperature, 0, 2),
            // 带工具调用的对话常接推理模型：思考内容也吃 max_tokens，
            // 1024 这种旧默认值很容易在思考阶段就被截断（只回思考、没有工具调用也没有正文）。
            ["max_tokens"] = Math.Max(config.MaxTokens, 4096),
            ["stream"] = stream,
        };
        if (config.DisableThinking)
        {
            // 结构化工具调用不需要长思考；DeepSeek 思考模型不关掉思考时，8192 token 全用来推理，永远走不到工具调用
            body["thinking"] = new JsonObject { ["type"] = "disabled" };
        }

        if (tools.Count > 0)
        {
            var array = new JsonArray();
            foreach (var tool in tools)
            {
                array.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["parameters"] = ParseSchema(tool.ParametersJson),
                    },
                });
            }
            body["tools"] = array;
            // 各家对这个字段的容忍度不一样，统一只说 auto
            body["tool_choice"] = "auto";
        }

        return Authorize(new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(RequestJson), Encoding.UTF8, "application/json"),
        }, config, anthropic: false);
    }

    private static AiModelReply ReadOpenAiToolReply(JsonElement root)
    {
        if (!root.TryGetProperty("choices", out var choices)
            || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() == 0)
            return AiModelReply.Fail("服务返回里没有 choices");

        var choice = choices[0];
        if (!choice.TryGetProperty("message", out var message)) return AiModelReply.Fail("服务返回里没有 message");

        var text = ReadText(message, "content");
        var reasoning = ReadText(message, "reasoning_content");
        if (reasoning.Length == 0) reasoning = ReadText(message, "reasoning");

        var calls = new List<AiToolCall>();
        if (message.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in toolCalls.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = ReadText(item, "id");
                if (!item.TryGetProperty("function", out var function) || function.ValueKind != JsonValueKind.Object)
                    continue;
                var name = ReadText(function, "name");
                if (name.Length == 0) continue;
                var arguments = function.TryGetProperty("arguments", out var args)
                    ? args.ValueKind == JsonValueKind.String ? args.GetString() ?? "{}" : args.GetRawText()
                    : "{}";
                calls.Add(new AiToolCall(id.Length > 0 ? id : $"call_{calls.Count}", name, arguments));
            }
        }

        return new AiModelReply(text, calls, null, reasoning);
    }

    // ===== Anthropic =====

    private static HttpRequestMessage? BuildAnthropicToolRequest(
        AiProviderConfig config,
        IReadOnlyList<AiTurn> turns,
        IReadOnlyList<AiToolSpec> tools,
        bool stream = false)
    {
        var url = ResolveEndpoint(config.BaseUrl, "messages");
        if (url.Length == 0) return null;

        var system = string.Join("\n\n", turns
            .Where(t => t.Role == "system")
            .Select(t => t.Text)
            .Where(t => !string.IsNullOrWhiteSpace(t)));

        var messages = new JsonArray();
        // 连续的工具结果必须并进同一条 user 消息，Anthropic 不接受同角色相邻
        var pendingResults = new JsonArray();

        foreach (var turn in turns)
        {
            if (turn.Role is "system") continue;

            if (turn.Role == "tool")
            {
                pendingResults.Add(new JsonObject
                {
                    ["type"] = "tool_result",
                    ["tool_use_id"] = turn.ToolCallId ?? "",
                    ["content"] = turn.Text ?? "",
                });
                continue;
            }

            if (pendingResults.Count > 0)
            {
                messages.Add(new JsonObject { ["role"] = "user", ["content"] = pendingResults });
                pendingResults = new JsonArray();
            }

            if (turn.Role == "assistant")
            {
                var blocks = new JsonArray();
                if (!string.IsNullOrWhiteSpace(turn.Text))
                    blocks.Add(new JsonObject { ["type"] = "text", ["text"] = turn.Text });

                if (turn.Calls is { Count: > 0 })
                {
                    foreach (var call in turn.Calls)
                    {
                        blocks.Add(new JsonObject
                        {
                            ["type"] = "tool_use",
                            ["id"] = call.Id,
                            ["name"] = call.Name,
                            ["input"] = ParseSchema(call.ArgumentsJson),
                        });
                    }
                }

                if (blocks.Count > 0) messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = blocks });
                continue;
            }

            if (turn.Images is { Count: > 0 })
            {
                var blocks = new JsonArray();
                foreach (var image in turn.Images)
                    blocks.Add(new JsonObject
                    {
                        ["type"] = "image",
                        ["source"] = new JsonObject
                        {
                            ["type"] = "base64",
                            ["media_type"] = image.MimeType,
                            ["data"] = image.Base64,
                        },
                    });
                if (!string.IsNullOrWhiteSpace(turn.Text))
                    blocks.Add(new JsonObject { ["type"] = "text", ["text"] = turn.Text });
                messages.Add(new JsonObject { ["role"] = "user", ["content"] = blocks });
                continue;
            }

            messages.Add(new JsonObject { ["role"] = "user", ["content"] = turn.Text ?? "" });
        }

        if (pendingResults.Count > 0)
            messages.Add(new JsonObject { ["role"] = "user", ["content"] = pendingResults });

        var body = new JsonObject
        {
            ["model"] = config.Model,
            // 同上：给推理型模型的思考留足额度，避免只吐思考就被截断
            ["max_tokens"] = Math.Max(config.MaxTokens, 4096),
            ["temperature"] = Math.Clamp(config.Temperature, 0, 1),
            ["messages"] = messages,
            ["stream"] = stream,
        };
        if (system.Length > 0) body["system"] = system;

        if (tools.Count > 0)
        {
            var array = new JsonArray();
            foreach (var tool in tools)
            {
                array.Add(new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["input_schema"] = ParseSchema(tool.ParametersJson),
                });
            }
            body["tools"] = array;
        }

        return Authorize(new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(RequestJson), Encoding.UTF8, "application/json"),
        }, config, anthropic: true);
    }

    private static AiModelReply ReadAnthropicToolReply(JsonElement root)
    {
        if (!root.TryGetProperty("content", out var blocks) || blocks.ValueKind != JsonValueKind.Array)
            return AiModelReply.Fail(ReadErrorMessage(root) is { Length: > 0 } message ? message : "服务返回里没有 content");

        var text = new StringBuilder();
        var reasoning = new StringBuilder();
        var calls = new List<AiToolCall>();
        foreach (var block in blocks.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object) continue;
            var type = ReadText(block, "type");
            if (type == "text")
            {
                text.Append(ReadText(block, "text"));
                continue;
            }
            if (type == "thinking")
            {
                reasoning.Append(ReadText(block, "thinking"));
                continue;
            }
            if (type != "tool_use") continue;

            var name = ReadText(block, "name");
            if (name.Length == 0) continue;
            var id = ReadText(block, "id");
            var input = block.TryGetProperty("input", out var args) ? args.GetRawText() : "{}";
            calls.Add(new AiToolCall(id.Length > 0 ? id : $"tool_{calls.Count}", name, input));
        }

        return new AiModelReply(text.ToString(), calls, null, reasoning.ToString());
    }

    /// <summary>两家协议共用的收尾：补鉴权头。</summary>
    private static HttpRequestMessage Authorize(HttpRequestMessage request, AiProviderConfig config, bool anthropic)
    {
        var key = config.ApiKey?.Trim();
        if (!string.IsNullOrEmpty(key))
        {
            if (anthropic) request.Headers.TryAddWithoutValidation("x-api-key", key);
            else request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        }
        if (anthropic) request.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
        return request;
    }

    /// <summary>工具参数是 JSON Schema；模型侧写坏了也不该让整轮对话崩，退化成空对象。</summary>
    private static JsonNode ParseSchema(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JsonObject();
        try
        {
            return JsonNode.Parse(json) ?? new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }
}
