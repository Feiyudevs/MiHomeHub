// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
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
/// 绘图服务的调用客户端。
/// <para>
/// 多数服务商走 OpenAI 兼容的 <c>POST {base}/images/generations</c>，回包收
/// <c>data[].url</c>（方舟、硅基流动、Grsai）与 <c>data[].b64_json</c>（gpt-image-1 等）；
/// Google 走 Gemini 原生 generateContent；Grsai 另有统一生图口 <c>POST {base}/api/generate</c>，
/// 支持更全的画幅、质量、透明底与输出格式，一次只回一张，多张按次数循环。
/// 上层拿到的永远是可直接落盘的原始字节，不依赖云端链接的存活时间。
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

    /// <summary>
    /// 连通性测试：不真的出图（太慢），改请求各家的模型列表接口，校验地址、密钥与模型名。
    /// 15 秒内必回，结果和耗时交给设置页展示。
    /// </summary>
    public static async Task<AiTestResult> TestAsync(ImageProviderConfig config, CancellationToken ct = default)
    {
        if (config is null || !config.IsConfigured) return new AiTestResult(false, "先填接口地址和模型", "");

        var url = AiClient.ResolveEndpoint(config.BaseUrl, "models");
        if (url.Length == 0) return new AiTestResult(false, "接口地址无效，检查是否填了完整地址", "");

        var preset = ImagePresets.Normalize(config.Preset);
        var key = config.ApiKey?.Trim() ?? "";
        var model = config.Model?.Trim() ?? "";

        var watch = Stopwatch.StartNew();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrEmpty(key))
            {
                if (preset == ImagePresets.Google)
                    request.Headers.TryAddWithoutValidation("x-goog-api-key", key);
                else
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            }

            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token)
                                           .ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            watch.Stop();

            if (!response.IsSuccessStatusCode)
                return new AiTestResult(false, DescribeTestError(response.StatusCode, text), "");

            var ids = ReadModelIds(text);
            // 预设厂商的模型是目录自带的，列表接口未必全收录；只对自定义接口核对模型名
            if (preset == ImagePresets.Custom
                && ids is { Count: > 0 }
                && !model.StartsWith("ep-", StringComparison.OrdinalIgnoreCase)
                && !ids.Any(id => string.Equals(id, model, StringComparison.OrdinalIgnoreCase)))
            {
                return new AiTestResult(false, $"接口已连通，但模型列表里没有「{model}」", "");
            }

            var cost = watch.ElapsedMilliseconds >= 1000
                ? $"{watch.ElapsedMilliseconds / 1000.0:0.0} s"
                : $"{watch.ElapsedMilliseconds} ms";
            return new AiTestResult(true, "连接成功", cost);
        }
        catch (OperationCanceledException)
        {
            return new AiTestResult(false, ct.IsCancellationRequested ? "已取消" : "请求超时，检查接口地址或网络", "");
        }
        catch (HttpRequestException ex)
        {
            return new AiTestResult(false, $"连不上服务：{ex.Message}", "");
        }
        catch (JsonException)
        {
            return new AiTestResult(false, "服务返回的不是标准 JSON，检查接口地址", "");
        }
    }

    /// <summary>从模型列表回包里取模型 id；OpenAI 兼容是 data[].id，Gemini 是 models[].name。</summary>
    private static List<string>? ReadModelIds(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return null;

            var ids = new List<string>();
            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = ReadText(item, "id");
                if (id.Length == 0) id = ReadText(item, "name");
                if (id.StartsWith("models/", StringComparison.Ordinal)) id = id["models/".Length..];
                if (id.Length > 0) ids.Add(id);
            }

            return ids;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>测试阶段的错误提示：针对模型列表接口，不套用出图接口的「尺寸不支持」说法。</summary>
    private static string DescribeTestError(HttpStatusCode statusCode, string body)
    {
        var status = (int)statusCode;
        var hint = status switch
        {
            401 or 403 => "密钥被拒绝，检查 API Key",
            404 => "接口地址无效，检查是否填了完整地址",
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

    public static Task<ImageGenReply> GenerateAsync(
        ImageProviderConfig config,
        string prompt,
        ImageSizeOption size,
        int count,
        CancellationToken ct = default) =>
        GenerateAsync(config, prompt, size, new ImageGenOptions(), count, null, ct);

    public static async Task<ImageGenReply> GenerateAsync(
        ImageProviderConfig config,
        string prompt,
        ImageSizeOption size,
        ImageGenOptions options,
        int count,
        IReadOnlyList<AiImage>? references = null,
        CancellationToken ct = default)
    {
        if (config is null || !config.IsConfigured) return ImageGenReply.Fail("还没配置绘图模型");
        if (string.IsNullOrWhiteSpace(prompt)) return ImageGenReply.Fail("先写一句提示词");
        options ??= new ImageGenOptions();
        references ??= [];

        var preset = ImagePresets.Normalize(config.Preset);
        if (preset == ImagePresets.Google)
            return await GenerateGoogleAsync(config, prompt, size, count, references, ct).ConfigureAwait(false);
        if (preset == ImagePresets.Grsai)
            return await GenerateGrsaiAsync(config, prompt, size, options, count, references, ct).ConfigureAwait(false);

        // 带了参考图：Gemini 一样走自己的协议；OpenAI 改走编辑口；通义万相走原生多模态口
        if (references.Count > 0 && preset == ImagePresets.OpenAi)
            return await GenerateOpenAiEditAsync(config, prompt, size, options, count, references, ct).ConfigureAwait(false);
        if (references.Count > 0 && preset == ImagePresets.DashScope)
        {
            var model = config.Model ?? "";
            if (model.StartsWith("wan2.7", StringComparison.OrdinalIgnoreCase))
                return await GenerateDashScopeEditAsync(config, prompt, size, count, references, ct).ConfigureAwait(false);
            return ImageGenReply.Fail("当前模型不支持参考图，换 Wan 2.7 或其它支持图生图的模型");
        }

        var url = AiClient.ResolveEndpoint(config.BaseUrl, "images/generations");
        if (url.Length == 0) return ImageGenReply.Fail("接口地址无效，检查是否填了完整地址");

        var body = BuildOpenAiBody(preset, config.Model, prompt, size, options, count, references);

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

    /// <summary>OpenAI 兼容 /images/generations 的请求体：按模型能力补上质量、透明底与输出格式；有参考图时按各家字段带上。</summary>
    internal static JsonObject BuildOpenAiBody(
        string preset,
        string model,
        string prompt,
        ImageSizeOption size,
        ImageGenOptions options,
        int count,
        IReadOnlyList<AiImage>? references = null)
    {
        preset = ImagePresets.Normalize(preset);
        var body = new JsonObject
        {
            ["model"] = model,
            ["prompt"] = prompt.Trim(),
        };

        if (preset == ImagePresets.SiliconFlow)
        {
            // 硅基流动的图片接口用 image_size / batch_size，不是 OpenAI 的 size / n
            body["image_size"] = size.Format(preset);
            body["batch_size"] = Math.Clamp(count, 1, 4);
            if (references is { Count: > 0 })
            {
                // 参考图放在 images 数组里，每项是 { url }，url 可以是 data URL
                var images = new JsonArray();
                foreach (var image in references)
                    images.Add(new JsonObject { ["url"] = ImageDataUrl(image) });
                body["images"] = images;
            }
            return body;
        }

        body["size"] = size.Format(preset);
        body["n"] = Math.Clamp(count, 1, 4);

        if (references is { Count: > 0 })
        {
            // 方舟 Seedream 与多数兼容中转认 image（单张字符串 / 多张数组），用 data URL 传
            if (references.Count == 1)
                body["image"] = ImageDataUrl(references[0]);
            else
                body["image"] = new JsonArray(references.Select(image => (JsonNode)JsonValue.Create(ImageDataUrl(image))!).ToArray());
        }

        var spec = ImageModelCatalog.For(preset, model);
        if (spec.Transparent && options.Transparent)
            body["background"] = "transparent";

        if (spec.Qualities.Count > 1)
            body["quality"] = spec.Qualities.Contains(options.Quality, StringComparer.Ordinal)
                ? options.Quality
                : spec.Qualities[0];

        if (spec.Formats.Count > 1)
        {
            var format = spec.Formats.Contains(options.Format, StringComparer.Ordinal)
                ? options.Format
                : spec.Formats[0];
            // 方舟：jpeg 与透明底不能同时用，透明时固定 png
            if (spec.Transparent && options.Transparent && preset == ImagePresets.Ark && format != "png")
                format = "png";
            body["output_format"] = format;
        }

        return body;
    }

    /// <summary>Grsai /v1/api/generate 的请求体：按文档用 aspectRatio / imageSize / quality / background / outputFormat。</summary>
    internal static JsonObject BuildGrsaiBody(
        string model,
        string prompt,
        ImageSizeOption size,
        ImageGenOptions options,
        IReadOnlyList<AiImage>? references = null)
    {
        var spec = ImageModelCatalog.For(ImagePresets.Grsai, model);
        var nano = ImageModelCatalog.IsNanoBanana(model);
        var gpt = ImageModelCatalog.IsGptImage(model);

        var text = prompt.Trim();
        // nano-banana-3 的透明度走提示词，文档没有背景参数
        if (nano && spec.Transparent && options.Transparent)
            text += "，背景透明，输出带透明通道的 PNG";

        var body = new JsonObject
        {
            ["model"] = model,
            ["prompt"] = text,
            ["replyType"] = "json",
        };

        if (references is { Count: > 0 })
        {
            // Grsai 统一生图口的参考图字段是 images：数组，支持 base64 与 URL
            var images = new JsonArray();
            foreach (var image in references)
                images.Add(JsonValue.Create(ImageDataUrl(image)));
            body["images"] = images;
        }

        if (nano)
        {
            body["aspectRatio"] = string.IsNullOrWhiteSpace(size.Label) ? "1:1" : size.Label;
            body["imageSize"] = string.IsNullOrWhiteSpace(size.Tier) ? "2K" : size.Tier;
            return body;
        }

        if (gpt)
        {
            // flare / sunburst / vip 只认像素值（2048x2048），基础款可直接写比例（16:9）
            body["aspectRatio"] = size.IsAuto
                ? "auto"
                : ImageModelCatalog.IsGptPro(model)
                    ? $"{size.Width}x{size.Height}"
                    : size.Label;
            if (spec.Qualities.Count > 0)
                body["quality"] = spec.Qualities.Contains(options.Quality, StringComparer.Ordinal)
                    ? options.Quality
                    : spec.Qualities[0];
            if (spec.Transparent && options.Transparent)
                body["background"] = "transparent";
            if (spec.Formats.Count > 1)
                body["outputFormat"] = spec.Formats.Contains(options.Format, StringComparer.Ordinal)
                    ? options.Format
                    : spec.Formats[0];
            return body;
        }

        // 预设里手填的其他模型：按比例兜底
        body["aspectRatio"] = size.IsAuto ? "auto" : string.IsNullOrWhiteSpace(size.Label) ? "1:1" : size.Label;
        return body;
    }

    /// <summary>
    /// Grsai 的统一生图口：返回 <c>{ id, status, results[] }</c>，一次只出一张，多张按次数循环；
    /// 服务端若回 running 就按 id 轮询结果接口。
    /// </summary>
    private static async Task<ImageGenReply> GenerateGrsaiAsync(
        ImageProviderConfig config,
        string prompt,
        ImageSizeOption size,
        ImageGenOptions options,
        int count,
        IReadOnlyList<AiImage> references,
        CancellationToken ct)
    {
        var url = AiClient.ResolveEndpoint(config.BaseUrl, "api/generate");
        if (url.Length == 0) return ImageGenReply.Fail("接口地址无效，检查是否填了完整地址");

        var total = Math.Clamp(count, 1, 4);
        var key = config.ApiKey?.Trim();
        var items = new List<ImageGenItem>();

        for (var i = 0; i < total; i++)
        {
            var body = BuildGrsaiBody(config.Model, prompt, size, options, references);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
                };
                if (!string.IsNullOrEmpty(key))
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
                                               .ConfigureAwait(false);
                var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    var error = DescribeError(response.StatusCode, text);
                    return items.Count > 0 ? new ImageGenReply(true, items, null) : ImageGenReply.Fail(error);
                }

                var (images, message) = await ParseGrsaiAsync(text, config, ct).ConfigureAwait(false);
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
            catch (JsonException)
            {
                return items.Count > 0
                    ? new ImageGenReply(true, items, null)
                    : ImageGenReply.Fail("服务返回的不是标准 JSON，检查接口地址");
            }
        }

        return new ImageGenReply(true, items, null);
    }

    /// <summary>解析 Grsai 的生成回包：成功即下载 <c>results[].url</c>，running 则轮询结果接口。</summary>
    private static async Task<(List<ImageGenItem> Items, string Error)> ParseGrsaiAsync(
        string text,
        ImageProviderConfig config,
        CancellationToken ct)
    {
        var current = text;
        for (var attempt = 0; attempt <= 120; attempt++)
        {
            if (string.IsNullOrWhiteSpace(current)) return ([], "查询生成结果失败");

            List<string> links;
            var taskId = "";
            var running = false;

            using (var doc = JsonDocument.Parse(current))
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return ([], "服务返回的不是标准 JSON");

                var message = ReadMessage(root);
                var status = ReadText(root, "status").ToLowerInvariant();
                taskId = ReadText(root, "id");

                if (status == "violation")
                    return ([], message.Length > 0 ? $"内容没通过审核：{message}" : "内容没通过审核，换个描述再试");
                if (status is "failed" or "error")
                    return ([], message.Length > 0 ? message : "生成失败");

                links = ReadGrsaiLinks(root);
                if (links.Count == 0)
                {
                    if (status is "succeeded" or "success" or "completed")
                        return ([], message.Length > 0 ? message : "服务没有返回图片");
                    if (status == "running" || taskId.Length > 0) running = true;
                    else return ([], message.Length > 0 ? message : "服务没有返回图片");
                }
            }

            if (links.Count > 0)
            {
                var items = new List<ImageGenItem>();
                foreach (var link in links)
                {
                    var payload = await DownloadAsync(link, ct).ConfigureAwait(false);
                    if (payload is { Length: > 0 }) items.Add(new ImageGenItem(payload, link));
                }
                return items.Count > 0 ? (items, "") : ([], "服务返回了空图片，换一个模型或稍后再试");
            }

            if (!running || taskId.Length == 0) return ([], "服务没有返回图片");

            await Task.Delay(TimeSpan.FromMilliseconds(1200), ct).ConfigureAwait(false);
            current = await FetchGrsaiResultAsync(config, taskId, ct).ConfigureAwait(false);
        }

        return ([], "生成超时了，稍后在服务商后台查一下结果");
    }

    private static async Task<string> FetchGrsaiResultAsync(ImageProviderConfig config, string id, CancellationToken ct)
    {
        var baseUrl = AiClient.ResolveEndpoint(config.BaseUrl, "api/result");
        if (baseUrl.Length == 0) return "";
        var url = $"{baseUrl}?id={Uri.EscapeDataString(id)}";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        var key = config.ApiKey?.Trim();
        if (!string.IsNullOrEmpty(key))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
                                       .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return "";
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private static List<string> ReadGrsaiLinks(JsonElement root)
    {
        var links = new List<string>();
        if (!root.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            return links;

        foreach (var entry in results.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.String)
            {
                var direct = entry.GetString();
                if (!string.IsNullOrWhiteSpace(direct)) links.Add(direct);
                continue;
            }
            if (entry.ValueKind != JsonValueKind.Object) continue;

            var link = ReadText(entry, "url");
            if (link.Length > 0) links.Add(link);
        }

        return links;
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
        IReadOnlyList<AiImage> references,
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
            var parts = new JsonArray();
            // 参考图直接作为 inlineData 放进同一轮 content，Gemini 按顺序对应提示词里的「图 1 / 图 2」
            foreach (var image in references)
            {
                parts.Add(new JsonObject
                {
                    ["inlineData"] = new JsonObject
                    {
                        ["mimeType"] = image.MimeType,
                        ["data"] = image.Base64,
                    },
                });
            }
            parts.Add(new JsonObject { ["text"] = prompt.Trim() });

            var body = new JsonObject
            {
                ["contents"] = new JsonArray(new JsonObject { ["parts"] = parts }),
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

    /// <summary>
    /// OpenAI 带参考图改走 /images/edits：multipart 表单，参考图按 image（单张）或 image[]（多张）塞文件字段，
    /// 质量、透明底与输出格式和生成口同一套口径；回包仍是 data[].b64_json / url。
    /// </summary>
    private static async Task<ImageGenReply> GenerateOpenAiEditAsync(
        ImageProviderConfig config,
        string prompt,
        ImageSizeOption size,
        ImageGenOptions options,
        int count,
        IReadOnlyList<AiImage> references,
        CancellationToken ct)
    {
        var url = AiClient.ResolveEndpoint(config.BaseUrl, "images/edits");
        if (url.Length == 0) return ImageGenReply.Fail("接口地址无效，检查是否填了完整地址");

        var spec = ImageModelCatalog.For(ImagePresets.OpenAi, config.Model);
        using var form = new MultipartFormDataContent
        {
            { new StringContent(config.Model ?? ""), "model" },
            { new StringContent(prompt.Trim()), "prompt" },
            { new StringContent(Math.Clamp(count, 1, 4).ToString()), "n" },
            { new StringContent(size.Format(ImagePresets.OpenAi)), "size" },
        };

        if (spec.Transparent && options.Transparent)
            form.Add(new StringContent("transparent"), "background");
        if (spec.Qualities.Count > 1)
        {
            var quality = spec.Qualities.Contains(options.Quality, StringComparer.Ordinal)
                ? options.Quality
                : spec.Qualities[0];
            form.Add(new StringContent(quality), "quality");
        }
        if (spec.Formats.Count > 1)
        {
            var format = spec.Formats.Contains(options.Format, StringComparer.Ordinal)
                ? options.Format
                : spec.Formats[0];
            form.Add(new StringContent(format), "output_format");
        }

        var field = references.Count == 1 ? "image" : "image[]";
        for (var i = 0; i < references.Count; i++)
        {
            var image = references[i];
            var bytes = Convert.FromBase64String(image.Base64);
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new MediaTypeHeaderValue(image.MimeType);
            form.Add(content, field, $"reference-{i + 1}{ExtensionForMime(image.MimeType)}");
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = form };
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
        catch (FormatException)
        {
            return ImageGenReply.Fail("参考图数据无效，重新选一张图");
        }
    }

    /// <summary>
    /// 通义万相带参考图走原生多模态口：input.messages[].content 里按顺序放 image（data URL）与 text，
    /// 输出宽高比跟随最后一张参考图，清晰度只认 1K / 2K；回包图在 output.choices[].message.content[].image。
    /// </summary>
    private static async Task<ImageGenReply> GenerateDashScopeEditAsync(
        ImageProviderConfig config,
        string prompt,
        ImageSizeOption size,
        int count,
        IReadOnlyList<AiImage> references,
        CancellationToken ct)
    {
        var url = ResolveDashScopeNativeUrl(config.BaseUrl);
        if (url.Length == 0) return ImageGenReply.Fail("接口地址无效，检查是否填了完整地址");

        var tier = string.IsNullOrWhiteSpace(size.Tier) ? "2K" : size.Tier;
        if (!tier.Equals("1K", StringComparison.OrdinalIgnoreCase)) tier = "2K";

        var content = new JsonArray();
        foreach (var image in references)
            content.Add(new JsonObject { ["image"] = ImageDataUrl(image) });
        content.Add(new JsonObject { ["text"] = prompt.Trim() });

        var body = new JsonObject
        {
            ["model"] = config.Model,
            ["input"] = new JsonObject
            {
                ["messages"] = new JsonArray(new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = content,
                }),
            },
            ["parameters"] = new JsonObject
            {
                ["size"] = tier,
                ["n"] = Math.Clamp(count, 1, 4),
                ["watermark"] = false,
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
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
                                           .ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return ImageGenReply.Fail(DescribeError(response.StatusCode, text));

            return await ParseDashScopeAsync(text, ct).ConfigureAwait(false);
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

    /// <summary>通义万相的原生多模态地址：从兼容口地址推出来，兼容口和原生口都能对得上。</summary>
    private static string ResolveDashScopeNativeUrl(string? baseUrl)
    {
        var raw = (baseUrl ?? "").Trim().TrimEnd('/');
        if (raw.Length == 0) return "";
        const string compat = "/compatible-mode/v1";
        if (raw.EndsWith(compat, StringComparison.OrdinalIgnoreCase))
            return raw[..^compat.Length] + "/api/v1/services/aigc/multimodal-generation/generation";
        if (raw.EndsWith("/api/v1", StringComparison.OrdinalIgnoreCase))
            return raw + "/services/aigc/multimodal-generation/generation";
        return AiClient.ResolveEndpoint(raw, "api/v1/services/aigc/multimodal-generation/generation");
    }

    private static async Task<ImageGenReply> ParseDashScopeAsync(string text, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        var items = new List<ImageGenItem>();
        var fallback = "";

        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Object
            && output.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array)
        {
            foreach (var choice in choices.EnumerateArray())
            {
                if (choice.ValueKind != JsonValueKind.Object) continue;
                if (!choice.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) continue;
                if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) continue;

                foreach (var part in content.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object) continue;
                    var say = ReadText(part, "text");
                    if (fallback.Length == 0 && say.Length > 0) fallback = say;

                    var link = ReadText(part, "image");
                    if (link.Length == 0) continue;
                    var payload = await DownloadAsync(link, ct).ConfigureAwait(false);
                    if (payload is { Length: > 0 }) items.Add(new ImageGenItem(payload, "dashscope"));
                }
            }
        }

        if (items.Count > 0) return new ImageGenReply(true, items, null);

        var error = ReadMessage(root);
        if (error.Length == 0) error = fallback;
        return ImageGenReply.Fail(error.Length > 0 ? error : "服务没有返回图片");
    }

    private static string ImageDataUrl(AiImage image) => $"data:{image.MimeType};base64,{image.Base64}";

    private static string ExtensionForMime(string? mime) => (mime ?? "").ToLowerInvariant() switch
    {
        "image/jpeg" => ".jpg",
        "image/webp" => ".webp",
        "image/gif" => ".gif",
        _ => ".png",
    };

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
