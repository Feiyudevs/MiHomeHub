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
/// 图标选择器里的内置图库，两个来源合在一起：
/// <para>
/// 1. 随包内置的通用品类图（空调 / 洗衣机 / 干衣机 / 蒸烤箱 / 扫地机 / 灯 / 插座 / 开关 /
/// 净化器 / 风扇 / 喂食器），就是第三方设备卡片用的那一套，离线也立刻可选，排在最前；
/// </para>
/// <para>
/// 2. 米家 App「更换图标」里的通用设备图标：清单随程序内置（id / 名称 / 分类 / 图片地址），
/// 图片首次用到时从米家 CDN 下载并缓存到数据目录。不在安装包里塞米家的图片素材，
/// 安装包不因此变大，图标本身也始终和米家一致。
/// </para>
/// </summary>
public static class BuiltinIconCatalog
{
    private const string ManifestAsset = "avares://MiHomeHub/Assets/device-icon-catalog.json";

    /// <summary>随包内置的品类图：id 从 9001 起，避让米家清单里的编号。</summary>
    private const string LocalAssetRoot = "avares://MiHomeHub/Assets/thirdparty/";

    private static readonly (uint Id, string Name, string File)[] LocalList =
    {
        (9001, "空调", "ac.png"),
        (9002, "洗衣机", "washer.png"),
        (9003, "干衣机", "dryer.png"),
        (9004, "蒸烤箱", "oven.png"),
        (9005, "扫地机", "vacuum.png"),
        (9006, "灯", "light.png"),
        (9007, "插座", "outlet.png"),
        (9008, "开关", "switch.png"),
        (9009, "净化器", "purifier.png"),
        (9010, "风扇", "fan.png"),
        (9011, "单开", "switch-1.png"),
        (9012, "双开", "switch-2.png"),
        (9013, "三开", "switch-3.png"),
        (9014, "四开", "switch-4.png"),
        (9015, "窗帘", "curtain.png"),
        (9016, "温湿度", "sensor.png"),
        (9017, "门锁", "lock.png"),
        (9018, "摄像头", "camera.png"),
        (9019, "热水器", "water-heater.png"),
        (9020, "电饭煲", "rice-cooker.png"),
        (9021, "洗碗机", "dishwasher.png"),
        (9022, "加湿器", "humidifier.png"),
        (9023, "喂食器", "feeder.png"),
    };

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
        // 随包品类图先铺上：没有网络也能选，所以放在图库最前面
        var icons = LoadLocalIcons();

        List<ManifestItem> manifest;
        try
        {
            using var stream = AssetLoader.Open(new Uri(ManifestAsset));
            manifest = JsonSerializer.Deserialize<List<ManifestItem>>(stream) ?? new List<ManifestItem>();
        }
        catch (Exception ex)
        {
            return icons.Count > 0
                ? new BuiltinIconLoadResult(icons, 0, null)
                : new BuiltinIconLoadResult(Array.Empty<BuiltinIcon>(), 0, "内置图标清单读取失败：" + ex.Message);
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
        var remote = loaded
            .Where(item => item is not null)
            .OrderBy(item => item!.Order)
            .Select(item => item!.Icon)
            .ToList();
        icons.AddRange(remote);

        var failed = manifest.Count - remote.Count;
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

    /// <summary>读随包的品类图。某一张读不出来就跳过，不影响其余图标。</summary>
    private static List<BuiltinIcon> LoadLocalIcons()
    {
        var list = new List<BuiltinIcon>(LocalList.Length);
        foreach (var (id, name, file) in LocalList)
        {
            try
            {
                using var stream = AssetLoader.Open(new Uri(LocalAssetRoot + file));
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                var bytes = buffer.ToArray();
                var image = TryDecode(bytes);
                if (image is null) continue;

                list.Add(new BuiltinIcon
                {
                    Id = id,
                    Name = name,
                    Category = "通用",
                    Image = image,
                    Bytes = bytes,
                    IsLocal = true,
                });
            }
            catch
            {
                // 单张缺图只少一个格子
            }
        }
        return list;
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

    /// <summary>随包内置（不联网就有），界面文案写「通用图标」而不是「米家图标」。</summary>
    public bool IsLocal { get; init; }
}

/// <summary>内置图标加载结果：Icons 为空时 Hint 说明原因（没网 / 清单坏了）。</summary>
public sealed record BuiltinIconLoadResult(IReadOnlyList<BuiltinIcon> Icons, int Failed, string? Hint);
