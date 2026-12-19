// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace MiHomeHub.Services;

/// <summary>
/// 米家 App「更换图标」里的通用设备图标：清单随程序内置（id / 名称 / 分类 / 图片地址），
/// 图片首次用到时从米家 CDN 下载并缓存到数据目录，之后离线也能选。
/// 不在安装包里塞米家的图片素材，安装包不因此变大，图标本身也始终和米家一致。
/// </summary>
public static class BuiltinIconCatalog
{
    private const string ManifestAsset = "avares://MiHomeHub/Assets/device-icon-catalog.json";

    private static readonly string CacheDir = Path.Combine(AppPaths.Dir, "icons", "builtin");

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    })
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    /// <summary>一次最多下 6 张，40 枚图标几百 KB，几秒内能铺满，不把 CDN 打出并发峰值。</summary>
    private static readonly SemaphoreSlim DownloadGate = new(6);

    private static readonly object Gate = new();
    private static Task<BuiltinIconLoadResult>? _loading;

    static BuiltinIconCatalog() =>
        Http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/120.0 Safari/537.36");

    /// <summary>清单只读，加载成功后常驻内存；有失败项时下次打开弹窗会重试。</summary>
    public static Task<BuiltinIconLoadResult> LoadAsync()
    {
        lock (Gate)
        {
            if (_loading is not null) return _loading;
            _loading = LoadCoreAsync();
            return _loading;
        }
    }

    /// <summary>
    /// 按米家图标 id 单独取一枚内置图标（同步米家给设备 / 按键选的图标时用），
    /// 只读清单里这一项、命中缓存就直接用，不铺满整个图标库。
    /// </summary>
    public static async Task<BuiltinIcon?> GetByIdAsync(uint id)
    {
        if (id == 0) return null;
        try
        {
            List<ManifestItem> manifest;
            using (var stream = AssetLoader.Open(new Uri(ManifestAsset)))
                manifest = JsonSerializer.Deserialize<List<ManifestItem>>(stream) ?? new List<ManifestItem>();
            var item = manifest.FirstOrDefault(m => m.Id == id);
            if (item is null) return null;
            try { Directory.CreateDirectory(CacheDir); }
            catch
            {
                // 缓存目录建不出来仍可下载，只是下次还得重下
            }
            var loaded = await LoadOneAsync(item).ConfigureAwait(false);
            return loaded?.Icon;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<BuiltinIconLoadResult> LoadCoreAsync()
    {
        List<ManifestItem> manifest;
        try
        {
            using var stream = AssetLoader.Open(new Uri(ManifestAsset));
            manifest = JsonSerializer.Deserialize<List<ManifestItem>>(stream) ?? new List<ManifestItem>();
        }
        catch (Exception ex)
        {
            return new BuiltinIconLoadResult(Array.Empty<BuiltinIcon>(), 0, "内置图标清单读取失败：" + ex.Message);
        }

        try
        {
            Directory.CreateDirectory(CacheDir);
        }
        catch
        {
            // 缓存目录建不出来仍可下载，只是下次还得重下
        }

        for (var i = 0; i < manifest.Count; i++) manifest[i].Order = i;

        var loaded = await Task.WhenAll(manifest.Select(LoadOneAsync)).ConfigureAwait(false);
        var icons = loaded
            .Where(item => item is not null)
            .OrderBy(item => item!.Order)
            .Select(item => item!.Icon)
            .ToList();

        var failed = manifest.Count - icons.Count;
        if (failed > 0)
        {
            // 允许下次打开弹窗重试失败项；成功项已落盘，不会重复下载
            lock (Gate) _loading = null;
        }

        return new BuiltinIconLoadResult(
            icons,
            failed,
            icons.Count == 0 && failed > 0 ? "内置图标需要联网加载一次，加载失败时检查网络后再打开" : null);
    }

    private static async Task<LoadedIcon?> LoadOneAsync(ManifestItem item)
    {
        if (item.Id == 0 || string.IsNullOrWhiteSpace(item.Url)) return null;

        var file = Path.Combine(CacheDir, FileNameFor(item));
        byte[]? bytes = null;
        try
        {
            if (File.Exists(file)) bytes = await File.ReadAllBytesAsync(file).ConfigureAwait(false);
        }
        catch
        {
            // 读缓存失败就当没有，重新下载
        }

        var image = bytes is null ? null : TryDecode(bytes);
        if (image is null)
        {
            await DownloadGate.WaitAsync().ConfigureAwait(false);
            try
            {
                bytes = await Http.GetByteArrayAsync(item.Url).ConfigureAwait(false);
                image = TryDecode(bytes);
                if (image is null) return null;

                // 下载成功才落盘：失败时不留下半张图，下次能重试
                try { await File.WriteAllBytesAsync(file, bytes).ConfigureAwait(false); }
                catch { /* 写盘失败只影响下次启动，本次仍可显示 */ }
            }
            catch
            {
                return null;
            }
            finally
            {
                DownloadGate.Release();
            }
        }

        if (bytes is null || image is null) return null;

        return new LoadedIcon(item.Order, new BuiltinIcon
        {
            Id = item.Id,
            Name = item.Name,
            Category = item.Category,
            Image = image,
            Bytes = bytes,
        });
    }

    private static Bitmap? TryDecode(byte[] bytes)
    {
        if (bytes.Length == 0) return null;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            return new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }

    private static string FileNameFor(ManifestItem item)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(item.Url));
        return $"builtin-{item.Id}-{Convert.ToHexString(hash)[..8].ToLowerInvariant()}.png";
    }

    private sealed class ManifestItem
    {
        [JsonPropertyName("id")] public uint Id { get; set; }
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("category")] public string Category { get; set; } = "";
        [JsonPropertyName("url")] public string Url { get; set; } = "";

        /// <summary>清单里的顺序：常用图标排前面，界面按它铺。</summary>
        [JsonIgnore] public int Order { get; set; }
    }

    private sealed record LoadedIcon(int Order, BuiltinIcon Icon);
}

/// <summary>一枚内置设备图标：给弹窗铺格子用，也用它的原始 PNG 字节落进自定义图标目录。</summary>
public sealed class BuiltinIcon
{
    public uint Id { get; init; }
    public string Name { get; init; } = "";
    public string Category { get; init; } = "";
    public required IImage Image { get; init; }
    public required byte[] Bytes { get; init; }
}

/// <summary>内置图标加载结果：Icons 为空时 Hint 说明原因（没网 / 清单坏了）。</summary>
public sealed record BuiltinIconLoadResult(IReadOnlyList<BuiltinIcon> Icons, int Failed, string? Hint);
