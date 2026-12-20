// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;

namespace MiHomeHub.Services;

/// <summary>
/// 米家预设场景图标（icon_url 指向 scenetemplate/user_scene/*.png）。
/// 文件很小、地址固定，按 URL 在内存里缓存一次；取不到返回 null，卡片退回本程序的线性默认图标。
/// </summary>
public static class ScenePresetIconCache
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(10)
    };

    private static readonly ConcurrentDictionary<string, Task<Bitmap?>> Cache = new(StringComparer.OrdinalIgnoreCase);

    static ScenePresetIconCache() =>
        Http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/120.0 Safari/537.36");

    public static Task<Bitmap?> LoadAsync(string? url)
    {
        var target = (url ?? "").Trim();
        if (target.Length == 0 || !Uri.TryCreate(target, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return Task.FromResult<Bitmap?>(null);

        return Cache.GetOrAdd(target, FetchAsync);
    }

    private static async Task<Bitmap?> FetchAsync(string url)
    {
        try
        {
            using var response = await Http.GetAsync(url).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            if (bytes.Length == 0 || bytes.Length > 512 * 1024) return null;
            using var stream = new MemoryStream(bytes);
            return new Bitmap(stream);
        }
        catch
        {
            // 失败不留在缓存里，下次还可以重试
            Cache.TryRemove(url, out _);
            return null;
        }
    }
}