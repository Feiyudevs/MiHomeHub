// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SkiaSharp;

namespace MiHomeHub.Services;

/// <summary>网上搜到的一张候选图：缩略图用于对话里铺格子，原图用于真正设为图标。</summary>
public sealed record WebImageHit(string Title, string ThumbUrl, string FullUrl, string Referer);

/// <summary>
/// 不依赖任何密钥的网上图片搜索：百度图片优先（中文对象名命中率最高），
/// 百度没结果或请求失败时退到 360 图片。
/// 注意别用必应：无 Cookie 直连 images/async 时它会按 IP 返回和关键词完全无关的缓存结果，测出来搜啥都串台。
/// 所有结果都只取 http/https 直链，下载统一带浏览器 UA 与来源 Referer，避免图床防盗链。
/// </summary>
public static class WebImageSearch
{
    private static readonly HttpClient Http = CreateClient();

    private static readonly Regex BaiduThumbRegex = new(@"""thumbURL"":""(.*?)""", RegexOptions.Compiled);
    private static readonly Regex BaiduTitleRegex = new(@"""fromPageTitleEnc"":""(.*?)""", RegexOptions.Compiled);

    private static HttpClient CreateClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            AllowAutoRedirect = true,
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.6");
        return client;
    }

    /// <summary>搜一页图片；两路都失败返回空列表（调用方按「没搜到」提示）。</summary>
    public static async Task<List<WebImageHit>> SearchAsync(string query, int page, int count, CancellationToken ct = default)
    {
        query = (query ?? "").Trim();
        if (query.Length == 0) return [];
        count = Math.Clamp(count, 1, 30);
        var first = Math.Max(0, page) * count;

        var baidu = await TryBaiduAsync(query, first, count, ct).ConfigureAwait(false);
        if (baidu.Count > 0) return baidu;

        return await TrySoAsync(query, first, count, ct).ConfigureAwait(false);
    }

    // ===== 百度 =====

    private static async Task<List<WebImageHit>> TryBaiduAsync(string query, int first, int count, CancellationToken ct)
    {
        try
        {
            var enc = Uri.EscapeDataString(query);
            var url = $"https://image.baidu.com/search/acjson?tn=resultjson_com&ipn=rj&ct=201326592&is=&fp=result&fr=&word={enc}&queryWord={enc}&cl=2&lm=-1&ie=utf-8&oe=utf-8&pn={first}&rn={count}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Referrer = new Uri("https://image.baidu.com/");
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return [];
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseBaidu(json, count);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return [];
        }
    }

    internal static List<WebImageHit> ParseBaidu(string json, int limit)
    {
        var list = new List<WebImageHit>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in data.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var thumb = NormalizeUrl(Str(item, "thumbURL"));
                    var middle = NormalizeUrl(Str(item, "middleURL"));
                    var hover = NormalizeUrl(Str(item, "hoverURL"));
                    var preview = hover.Length > 0 ? hover : thumb;
                    if (preview.Length == 0) continue;

                    // replaceUrl[0].ObjURL 是原图直链（常见透明 PNG，拿来做图标更干净）；拿不到就退回缩略图
                    var original = FirstBaiduOriginal(item);
                    var full = original.Length > 0 ? original : (thumb.Length > 0 ? thumb : middle);
                    if (full.Length == 0) continue;
                    if (!seen.Add(full)) continue;

                    var title = Str(item, "fromPageTitleEnc").Trim();
                    if (title.Length == 0) title = "图片";
                    list.Add(new WebImageHit(title, preview, full, "https://image.baidu.com/"));
                    if (list.Count >= limit) break;
                }
            }
        }
        catch
        {
            // 百度偶尔返回非标准 JSON：退到正则捞缩略图地址
            foreach (Match m in BaiduThumbRegex.Matches(json))
            {
                var full = NormalizeUrl(WebUtility.UrlDecode(m.Groups[1].Value));
                if (full.Length == 0 || !seen.Add(full)) continue;
                var idx = m.Index;
                var title = "";
                var tm = BaiduTitleRegex.Match(json, Math.Max(0, idx - 400), Math.Min(800, json.Length - Math.Max(0, idx - 400)));
                if (tm.Success) title = WebUtility.UrlDecode(tm.Groups[1].Value).Trim();
                if (title.Length == 0) title = "图片";
                list.Add(new WebImageHit(title, full, full, "https://image.baidu.com/"));
                if (list.Count >= limit) break;
            }
        }
        return list;
    }

    private static string FirstBaiduOriginal(JsonElement item)
    {
        if (!item.TryGetProperty("replaceUrl", out var arr) || arr.ValueKind != JsonValueKind.Array) return "";
        foreach (var entry in arr.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            var url = NormalizeUrl(Str(entry, "ObjURL"));
            if (url.Length > 0) return url;
        }
        return "";
    }

    // ===== 360 图片（备源） =====

    private static async Task<List<WebImageHit>> TrySoAsync(string query, int first, int count, CancellationToken ct)
    {
        try
        {
            var url = $"https://image.so.com/j?q={Uri.EscapeDataString(query)}&sn={first}&pn={count}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Referrer = new Uri("https://image.so.com/");
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return [];
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseSo(json, count);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return [];
        }
    }

    internal static List<WebImageHit> ParseSo(string json, int limit)
    {
        var list = new List<WebImageHit>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("list", out var arr)
                || arr.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var img = NormalizeUrl(Str(item, "img"));
                var thumb = NormalizeUrl(Str(item, "thumb"));
                var full = img.Length > 0 ? img : thumb;
                var preview = thumb.Length > 0 ? thumb : img;
                if (full.Length == 0 || preview.Length == 0) continue;
                if (!seen.Add(full)) continue;

                var title = Str(item, "title").Trim();
                if (title.Length == 0) title = "图片";
                list.Add(new WebImageHit(title, preview, full, "https://image.so.com/"));
                if (list.Count >= limit) break;
            }
        }
        catch
        {
            // 返回体不是预期 JSON 就当没搜到，交给调用方提示
        }
        return list;
    }

    // ===== 下载 =====

    /// <summary>下载一页候选图的缩略图；单张失败跳过，保持原顺序。</summary>
    public static async Task<List<(WebImageHit Hit, byte[] Bytes)>> LoadThumbnailsAsync(
        IReadOnlyList<WebImageHit> hits, CancellationToken ct = default)
    {
        if (hits.Count == 0) return [];
        var results = new (WebImageHit Hit, byte[] Bytes)?[hits.Count];
        using var gate = new SemaphoreSlim(6);
        var tasks = hits.Select(async (hit, index) =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                var bytes = await DownloadAsync(hit.ThumbUrl, hit.Referer, 4 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
                if (bytes is { Length: > 0 }) results[index] = (hit, bytes);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 单张缩略图下不下来就少显示一张
            }
            finally
            {
                gate.Release();
            }
        }).ToList();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        return results.Where(r => r is not null).Select(r => r!.Value).ToList();
    }

    /// <summary>下载原图并规整成图标：等比缩到长边不超过 maxEdge 的 PNG（保留透明通道），失败返回 null。</summary>
    public static async Task<byte[]?> LoadIconPngAsync(WebImageHit hit, CancellationToken ct = default)
    {
        foreach (var candidate in CandidateUrls(hit))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var bytes = await DownloadAsync(candidate, hit.Referer, 12 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
            if (bytes is null || bytes.Length == 0) continue;
            var png = ToIconPng(bytes);
            if (png is { Length: > 0 }) return png;
        }
        return null;
    }

    /// <summary>原图可能是图片站直链也可能被防盗链拦下：先试原图（http 再试 https），最后退回缩略图。</summary>
    private static IEnumerable<string> CandidateUrls(WebImageHit hit)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(List<string> list, string url)
        {
            if (url.Length == 0 || !seen.Add(url)) return;
            list.Add(url);
            if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                var https = "https://" + url[7..];
                if (seen.Add(https)) list.Add(https);
            }
        }

        var urls = new List<string>();
        Add(urls, hit.FullUrl);
        Add(urls, hit.ThumbUrl);
        return urls;
    }

    public static async Task<byte[]?> DownloadAsync(string url, string? referer, int maxBytes, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            if (!string.IsNullOrEmpty(referer) && Uri.TryCreate(referer, UriKind.Absolute, out var refUri))
                req.Headers.Referrer = refUri;
            req.Headers.TryAddWithoutValidation("Accept", "image/avif,image/webp,image/apng,image/*,*/*;q=0.8");
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            if (resp.Content.Headers.ContentLength is > 0 and var len && len > maxBytes) return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buffer = new byte[16384];
            int read;
            while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + read > maxBytes) return null;
                ms.Write(buffer, 0, read);
            }
            return ms.Length > 0 ? ms.ToArray() : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    // ===== 规整成图标 =====

    /// <summary>任意位图（PNG / JPG / WebP 等）→ 长边不超过 maxEdge 的 PNG；保留透明通道，解不开返回 null。</summary>
    public static byte[]? ToIconPng(byte[] bytes, int maxEdge = 256)
    {
        if (bytes is null || bytes.Length == 0) return null;
        try
        {
            using var source = SKBitmap.Decode(bytes);
            if (source is null || source.Width <= 0 || source.Height <= 0) return null;

            var longest = Math.Max(source.Width, source.Height);
            var scale = longest > maxEdge ? (double)maxEdge / longest : 1.0;
            var width = Math.Max(1, (int)Math.Round(source.Width * scale));
            var height = Math.Max(1, (int)Math.Round(source.Height * scale));

            SKBitmap? resized = null;
            var bitmap = source;
            try
            {
                if (width != source.Width || height != source.Height)
                {
                    resized = source.Resize(
                        new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul),
                        new SKSamplingOptions(SKFilterMode.Linear));
                    if (resized is null) return null;
                    bitmap = resized;
                }

                using var image = SKImage.FromBitmap(bitmap);
                if (image is null) return null;
                using var data = image.Encode(SKEncodedImageFormat.Png, 100);
                return data?.ToArray();
            }
            finally
            {
                resized?.Dispose();
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>下载到的原图是不是 SVG 源码（iconfont / 图标站常见）：是的话交给 CustomIconStore.SetSvg 当矢量图标存。</summary>
    public static bool TryReadSvg(byte[] bytes, out string svg)
    {
        svg = "";
        if (bytes is null || bytes.Length == 0 || bytes.Length > 1_000_000) return false;
        try
        {
            var text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            if (!text.StartsWith("<", StringComparison.Ordinal)) return false;
            var start = text.IndexOf("<svg", StringComparison.OrdinalIgnoreCase);
            if (start < 0) return false;
            svg = text[start..];
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string Str(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return "";
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number => value.GetRawText(),
            _ => "",
        };
    }

    private static string NormalizeUrl(string? url)
    {
        var text = (url ?? "").Trim();
        if (text.Length == 0) return "";
        if (text.StartsWith("//", StringComparison.Ordinal)) text = "https:" + text;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri)
               && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? text
            : "";
    }
}