// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>一张画好的图：真实字节，来源记一笔便于排查。</summary>
public sealed record ImageGenItem(byte[] Data, string Source);

/// <summary>一次出图结果：失败时 <see cref="Error"/> 是能直接给用户看的一句话。</summary>
public sealed record ImageGenReply(bool Ok, IReadOnlyList<ImageGenItem> Items, string? Error)
{
    public static ImageGenReply Fail(string error) => new(false, Array.Empty<ImageGenItem>(), error);
}

/// <summary>
/// 绘图服务的调用客户端：统一走 OpenAI 兼容的 <c>POST {base}/images/generations</c>。
/// <para>
/// 回包有两种形态：<c>data[].url</c>（方舟、硅基流动、dall-e）与 <c>data[].b64_json</c>
/// （gpt-image-1，以及部分厂商的默认返回）。这里两种都收，url 的随后下载成字节，
/// 上层拿到的永远是可直接落盘的原始数据，不依赖云端链接的存活时间。
/// </para>
/// </summary>
public static class ImageGenClient
{
    /// <summary>出图比对话慢得多：高清图 60～120 秒很常见，超时给到 3 分钟。</summary>
    private static readonly HttpClient Http = CreateHttp(TimeSpan.FromSeconds(180));

    private static readonly HttpClient DownloadHttp = CreateHttp(TimeSpan.FromSeconds(90));

    private static HttpClient CreateHttp(TimeSpan timeout)
    {
        var http = new HttpClient { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("MiHomeHub/1.1.4");
        return http;
    }

    public static async Task<ImageGenReply> GenerateAsync(
        ImageProviderConfig config,
        string prompt,
        ImageSizeOption size,
        int count,
        CancellationToken ct = default)
    {
        if (config is null || !config.IsConfigured) return ImageGenReply.Fail("还没配置绘图模型");
        if (string.IsNullOrWhiteSpace(prompt)) return ImageGenReply.Fail("先写一句提示词");

        var preset = ImagePresets.Normalize(config.Preset);
        if (preset == ImagePresets.Google)
            return await GenerateGoogleAsync(config, prompt, size, count, ct).ConfigureAwait(false);

        var url = AiClient.ResolveEndpoint(config.BaseUrl, "images/generations");
        if (url.Length == 0) return ImageGenReply.Fail("接口地址无效，检查是否填了完整地址");

        var body = new JsonObject
        {
            ["model"] = config.Model,
            ["prompt"] = prompt.Trim(),
        };
        if (preset == ImagePresets.SiliconFlow)
        {
            // 硅基流动的图片接口用 image_size / batch_size，不是 OpenAI 的 size / n
            body["image_size"] = size.Format(preset);
            body["batch_size"] = Math.Clamp(count, 1, 4);
        }
        else
        {
            body["size"] = size.Format(preset);
            body["n"] = Math.Clamp(count, 1, 4);
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            var key = config.ApiKey?.Trim();
            if (!string.IsNullOrEmpty(key))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
                                           .ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return ImageGenReply.Fail(DescribeError(response.StatusCode, text));

            return await ParseAsync(text, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return ImageGenReply.Fail(ct.IsCancellationRequested ? "已取消" : "请求超时，检查接口地址或网络");
        }
        catch (HttpRequestException ex)
        {
            return ImageGenReply.Fail($"连不上服务：{ex.Message}");
        }
        catch (JsonException)
        {
            return ImageGenReply.Fail("服务返回的不是标准 JSON，检查接口地址");
        }
    }

    /// <summary>
    /// Google 的图片模型走 Gemini 原生 generateContent：密钥放 x-goog-api-key，
    /// 画幅与清晰度放在 generationConfig.imageConfig，回包在 candidates[].content.parts[].inlineData。
    /// 官方一次只回一张，多张就按次数循环请求。
    /// </summary>
    private static async Task<ImageGenReply> GenerateGoogleAsync(
        ImageProviderConfig config,
        string prompt,
        ImageSizeOption size,
        int count,
        CancellationToken ct)
    {
        var model = Uri.EscapeDataString(config.Model);
        var url = AiClient.ResolveEndpoint(config.BaseUrl, $"models/{model}:generateContent");
        if (url.Length == 0) return ImageGenReply.Fail("接口地址无效，检查是否填了完整地址");

        var total = Math.Clamp(count, 1, 4);
        var tier = string.IsNullOrWhiteSpace(size.Tier) ? "2K" : size.Tier;
        var items = new List<ImageGenItem>();

        for (var i = 0; i < total; i++)
        {
            var body = new JsonObject
            {
                ["contents"] = new JsonArray(new JsonObject
                {
                    ["parts"] = new JsonArray(new JsonObject { ["text"] = prompt.Trim() }),
                }),
                ["generationConfig"] = new JsonObject
                {
                    ["responseModalities"] = new JsonArray("TEXT", "IMAGE"),
                    ["imageConfig"] = new JsonObject
                    {
                        ["aspectRatio"] = size.Label,
                        ["imageSize"] = tier,
                    },
                },
            };

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
                };
                var key = config.ApiKey?.Trim();
                if (!string.IsNullOrEmpty(key))
                    request.Headers.TryAddWithoutValidation("x-goog-api-key", key);

                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
                                               .ConfigureAwait(false);
                var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    var error = DescribeError(response.StatusCode, text);
                    return items.Count > 0 ? new ImageGenReply(true, items, null) : ImageGenReply.Fail(error);
                }

                var (images, message) = ParseGoogle(text);
                if (images.Count == 0)
                {
                    var error = message.Length > 0 ? message : "服务没有返回图片";
                    return items.Count > 0 ? new ImageGenReply(true, items, null) : ImageGenReply.Fail(error);
                }

                items.AddRange(images);
            }
            catch (OperationCanceledException)
            {
                return items.Count > 0
                    ? new ImageGenReply(true, items, null)
                    : ImageGenReply.Fail(ct.IsCancellationRequested ? "已取消" : "请求超时，检查接口地址或网络");
            }
            catch (HttpRequestException ex)
            {
                return items.Count > 0
                    ? new ImageGenReply(true, items, null)
                    : ImageGenReply.Fail($"连不上服务：{ex.Message}");
            }
        }

        return new ImageGenReply(true, items, null);
    }

    private static (List<ImageGenItem> Items, string Error) ParseGoogle(string text)
    {
        var items = new List<ImageGenItem>();
        string fallback = "";
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;

        if (root.TryGetProperty("error", out _))
            return (items, ReadMessage(root));

        if (!root.TryGetProperty("candidates", out var candidates)
            || candidates.ValueKind != JsonValueKind.Array)
            return (items, "");

        foreach (var candidate in candidates.EnumerateArray())
        {
            if (candidate.ValueKind != JsonValueKind.Object) continue;
            if (!candidate.TryGetProperty("content", out var content)
                || content.ValueKind != JsonValueKind.Object
                || !content.TryGetProperty("parts", out var parts)
                || parts.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var part in parts.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object) continue;

                var say = ReadText(part, "text");
                if (fallback.Length == 0 && say.Length > 0) fallback = say;

                if (!part.TryGetProperty("inlineData", out var inline)
                    && !part.TryGetProperty("inline_data", out inline))
                    continue;
                if (inline.ValueKind != JsonValueKind.Object) continue;

                var data = ReadText(inline, "data");
                var bytes = DecodeBase64(data);
                if (bytes is { Length: > 0 }) items.Add(new ImageGenItem(bytes, "google"));
            }
        }

        return (items, fallback);
    }

    private static async Task<ImageGenReply> ParseAsync(string text, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;

        if (!root.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array
            || data.GetArrayLength() == 0)
        {
            var message = ReadMessage(root);
            return ImageGenReply.Fail(message.Length > 0 ? message : "服务没有返回图片");
        }

        var items = new List<ImageGenItem>();
        foreach (var entry in data.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;

            var base64 = ReadText(entry, "b64_json");
            if (base64.Length > 0)
            {
                var bytes = DecodeBase64(base64);
                if (bytes is { Length: > 0 }) items.Add(new ImageGenItem(bytes, "b64"));
                continue;
            }

            var link = ReadText(entry, "url");
            if (link.Length == 0) continue;

            var payload = await DownloadAsync(link, ct).ConfigureAwait(false);
            if (payload is { Length: > 0 }) items.Add(new ImageGenItem(payload, link));
        }

        return items.Count > 0
            ? new ImageGenReply(true, items, null)
            : ImageGenReply.Fail("服务返回了空图片，换一个模型或稍后再试");
    }

    /// <summary>b64 可能是裸串，也可能带 <c>data:image/png;base64,</c> 前缀。</summary>
    private static byte[]? DecodeBase64(string value)
    {
        try
        {
            var comma = value.IndexOf(",", StringComparison.Ordinal);
            if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma > 0)
                value = value[(comma + 1)..];
            return Convert.FromBase64String(value);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static async Task<byte[]?> DownloadAsync(string link, CancellationToken ct)
    {
        try
        {
            if (link.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                return DecodeBase64(link);

            using var response = await DownloadHttp.GetAsync(link, HttpCompletionOption.ResponseContentRead, ct)
                                                   .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string ReadText(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    /// <summary>把服务端错误整理成一句能看懂的话。</summary>
    private static string DescribeError(HttpStatusCode statusCode, string body)
    {
        var status = (int)statusCode;
        var hint = status switch
        {
            400 => "请求被拒绝，多半是尺寸或模型名不支持",
            401 or 403 => "密钥被拒绝，检查 API Key",
            404 => "接口地址或模型不存在",
            429 => "请求太频繁或额度用完了",
            >= 500 => "服务端异常，稍后再试",
            _ => "",
        };

        var message = ExtractMessage(body);
        if (string.IsNullOrWhiteSpace(message))
            message = body.Length > 240 ? body[..240] : body;

        var text = $"HTTP {status}";
        if (hint.Length > 0) text += $" · {hint}";
        if (!string.IsNullOrWhiteSpace(message)) text += $" · {message.Trim()}";
        return text;
    }

    private static string ExtractMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            return ReadMessage(doc.RootElement);
        }
        catch (JsonException)
        {
            return "";
        }
    }

    /// <summary>OpenAI 是 <c>{"error":{"message":…}}</c>，部分国内厂商是 <c>{"message":…}</c> 或 <c>{"code":…,"message":…}</c>。</summary>
    private static string ReadMessage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return "";
        if (root.TryGetProperty("error", out var error))
        {
            if (error.ValueKind == JsonValueKind.String) return error.GetString() ?? "";
            if (error.ValueKind == JsonValueKind.Object) return ReadText(error, "message");
        }
        return ReadText(root, "message");
    }
}
