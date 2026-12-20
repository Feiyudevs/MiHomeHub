// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace MiHomeHub.Services;

/// <summary>
/// 米家手动场景的模板图标（GetSimpleSceneList 下发的 icon_url，204px 透明 PNG）。
/// 这些 URL 指向公开 CDN，不需要登录态；结果同时写进 %APPDATA%\Feiyu\MiHomeHub\icons\scene\
/// 做磁盘缓存，离线也能显示上次下到的图标。取不到时返回 null，卡片回退到本地线性图标。
/// </summary>
public static class SceneIconService
{
    private static readonly string CacheDir = Path.Combine(AppPaths.Dir, "icons", "scene");

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    })
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    static SceneIconService() =>
        Http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/120.0 Safari/537.36");

    /// <summary>同一个 URL 只下一次；场景模板图标种类很少，缓存常驻即可，单张解码后也只有几百 KB。</summary>
    private static readonly ConcurrentDictionary<string, Task<Bitmap?>> Cache = new(StringComparer.Ordinal);

    public static Task<Bitmap?> GetAsync(string? rawUrl)
    {
        var url = Normalize(rawUrl);
        if (url is null) return Task.FromResult<Bitmap?>(null);
        return Cache.GetOrAdd(url, LoadAsync);
    }

    /// <summary>抓不到图（或解码失败）时不留在缓存里，网络恢复后下一轮刷新还能重试。</summary>
    private static async Task<Bitmap?> LoadAsync(string url)
    {
        var task = LoadCoreAsync(url);
        var bitmap = await task;
        if (bitmap is null) Cache.TryRemove(url, out _);
        return bitmap;
    }

    private static async Task<Bitmap?> LoadCoreAsync(string url)
    {
        try
        {
            var bytes = TryReadDisk(url);
            if (bytes is null)
            {
                bytes = await Http.GetByteArrayAsync(url);
                WriteDisk(url, bytes);
            }
            if (bytes.Length == 0) return null;
            using var ms = new MemoryStream(bytes, writable: false);
            return new Bitmap(ms);
        }
        catch
        {
            return null;
        }
    }

    private static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var url = raw.Trim();
        if (url.StartsWith("//", StringComparison.Ordinal)) url = "https:" + url;
        return url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
               url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? url
            : null;
    }

    private static string PathFor(string url)
    {
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(url));
        var ext = url.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                  url.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ? ".jpg" : ".png";
        return Path.Combine(CacheDir, Convert.ToHexString(hash)[..24] + ext);
    }

    private static byte[]? TryReadDisk(string url)
    {
        try
        {
            var path = PathFor(url);
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch
        {
            return null;
        }
    }

    private static void WriteDisk(string url, byte[] bytes)
    {
        try
        {
            Directory.CreateDirectory(CacheDir);
            File.WriteAllBytes(PathFor(url), bytes);
        }
        catch
        {
            // 落盘失败只影响下次启动，本次内存结果仍可用
        }
    }

    /// <summary>退出登录时释放内存里的位图缓存（磁盘缓存保留）。</summary>
    public static void Reset()
    {
        foreach (var task in Cache.Values)
        {
            if (!task.IsCompleted) continue;
            try { task.Result?.Dispose(); } catch { }
        }
        Cache.Clear();
    }

    /// <summary>裁掉透明边后的小图缓存（按原位图引用记，设备图标换代后自然失效）。</summary>
    private static readonly ConditionalWeakTable<Bitmap, CroppedBitmap> Trimmed = new();

    /// <summary>
    /// 把设备真机图的透明留白裁掉再交给小图标用：168 方图里设备本体常只占一小条，
    /// 直接缩到 30px 会变成一根细线还偏在一边；按实际可见范围裁紧后铺满图标框，
    /// 细长的灯带 / 纱帘也会被拉高居中，接近米家那种图标观感。
    /// </summary>
    public static IImage Tighten(Bitmap source)
    {
        try
        {
            if (Trimmed.TryGetValue(source, out var cached)) return cached;
            var cropped = CropTransparent(source);
            if (cropped is null) return source;
            Trimmed.Add(source, cropped);
            return cropped;
        }
        catch
        {
            return source;
        }
    }

    private static CroppedBitmap? CropTransparent(Bitmap source)
    {
        var w = source.PixelSize.Width;
        var h = source.PixelSize.Height;
        if (w <= 0 || h <= 0) return null;

        var stride = w * 4;
        var px = new byte[stride * h];
        var handle = GCHandle.Alloc(px, GCHandleType.Pinned);
        try
        {
            source.CopyPixels(new PixelRect(0, 0, w, h), handle.AddrOfPinnedObject(), px.Length, stride);
        }
        finally
        {
            handle.Free();
        }

        int minX = w, minY = h, maxX = -1, maxY = -1;
        for (var y = 0; y < h; y++)
        {
            var row = y * stride;
            for (var x = 0; x < w; x++)
            {
                if (px[row + x * 4 + 3] <= 8) continue;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }
        if (maxX < minX) return null;
        if (minX == 0 && minY == 0 && maxX == w - 1 && maxY == h - 1) return null;
        return new CroppedBitmap(source, new PixelRect(minX, minY, maxX - minX + 1, maxY - minY + 1));
    }
}