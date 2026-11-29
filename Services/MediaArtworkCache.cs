// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;

namespace MiHomeHub.Services;

/// <summary>
/// 曲目封面小缓存：按 URL 去重下载，最多保留 24 张，避免每次轮询都重新拉图。
/// 下载失败返回 null，由界面回落到占位图形。
/// </summary>
public static class MediaArtworkCache
{
    private const int MaxEntries = 24;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Bitmap> Cache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Task<Bitmap?>> Inflight = new(StringComparer.Ordinal);
    private static readonly Queue<string> Order = new();

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    })
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    public static async Task<Bitmap?> LoadAsync(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != "http" && uri.Scheme != "https") return null;

        Task<Bitmap?> running;
        lock (Gate)
        {
            if (Cache.TryGetValue(url, out var cached)) return cached;
            var existing = Inflight.GetValueOrDefault(url);
            if (existing is not null)
            {
                running = existing;
            }
            else
            {
                running = DownloadAsync(url);
                Inflight[url] = running;
            }
        }

        var bitmap = await running;
        lock (Gate)
        {
            Inflight.Remove(url);
            if (bitmap is not null && !Cache.ContainsKey(url))
            {
                Cache[url] = bitmap;
                Order.Enqueue(url);
                while (Cache.Count > MaxEntries)
                {
                    var oldest = Order.Dequeue();
                    Cache.Remove(oldest);
                }
            }
        }
        return bitmap;
    }

    private static async Task<Bitmap?> DownloadAsync(string url)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
                "(KHTML, like Gecko) Chrome/120.0 Safari/537.36");
            req.Headers.TryAddWithoutValidation("Accept", "image/avif,image/webp,image/png,image/jpeg,image/*;q=0.8,*/*;q=0.5");

            using var resp = await Http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return null;

            var bytes = await resp.Content.ReadAsByteArrayAsync();
            if (bytes.Length < 16) return null;

            using var stream = new MemoryStream(bytes);
            return new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }
}
