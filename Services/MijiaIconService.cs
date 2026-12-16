// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace MiHomeHub.Services;

/// <summary>
/// 设备真机图。按型号取图，来源依次是：
/// 0) 内置的米家设备配置表快照（与米家 App 设备列表同款 168×168 透明拟物图，覆盖 1.2 万个型号）；
/// 1) 米家 App 同款的云端产品配置 `productconfig/single_pull` 的 icon_real——新上架、
///    内置快照还没收录的型号靠它拿图；
/// 2) 产品百科 realIcon 兜底；
/// 3) 设备列表下发的封面（devPicInfo.logo / icon / 更换图标目录）最后兜底。
/// 第三方设备的封面常是一枚通用分类图标（平头熊屏显开关就下发紫色圆环），
/// 压在型号产品图前面会把真机图顶掉，所以封面只能垫底；
/// 有的型号（togo.light.t1）整条产品配置链路都没有记录，靠这一层才不会落到通用矢量图标。
/// 用户在本程序里自定义的图标另走 CustomIconStore，不受这里影响。
/// 产品图 URL 多托管在 iotweb-user-center 或 iotweb-product-center，且带签名参数，必须整段 URL
/// 才能通过 CDN 校验；都查不到的型号返回 null，卡片回退到矢量图标。
/// 结果同时写入 %APPDATA%\Feiyu\MiHomeHub\icons\ 磁盘缓存：命中期内直接读盘，过期后对比 URL
/// 再决定是否重新下载，产品图更新时能自动换新。
/// 磁盘保留接口原图；内存按 UI 所需尺寸解码，不做裁切或抠图，最长边不超过 192px。
/// </summary>
public static class MijiaIconService
{
    private const string ProductApi = "https://home.mi.com/cgi-op/api/v1/baike/v2/product?model=";

    /// <summary>米家 App 设备配置表快照（model → icon_real），gzip 后约 0.5 MB，首次取图时才解压。</summary>
    private const string IconMapAsset = "avares://MiHomeHub/Assets/device-icons.json.gz";

    /// <summary>输出位图统一 96 DPI：Size（DIP）= 像素数，不再继承源图 pHYs（常是 72 或被当成 2835）。</summary>
    private static readonly Vector OutputDpi = new(96, 96);
    private const int MaxDecodedEdge = 192;

    /// <summary>磁盘缓存有效期内不打产品库；过期后若 CDN 路径未变则续期，变了才重下。</summary>
    private static readonly TimeSpan DiskTtl = TimeSpan.FromDays(7);

    private static readonly string CacheDir = Path.Combine(AppPaths.Dir, "icons");
    private static readonly string IndexPath = Path.Combine(CacheDir, "index.json");

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    })
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    static MijiaIconService() =>
        Http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/120.0 Safari/537.36");

    /// <summary>图标缓存上限：超出时淘汰最久未使用的型号，避免原生 Skia 像素只增不减。</summary>
    private static readonly int MaxIconCache = 64;

    /// <summary>同一型号只查一次（GetOrAdd 的工厂返回 Task，天然合并了并发重复请求）。</summary>
    private static readonly ConcurrentDictionary<string, Task<Bitmap?>> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>LRU 访问顺序，用于淘汰最久未使用的型号图标。</summary>
    private static readonly LinkedList<string> Lru = new();
    private static readonly object LruLock = new();

    private static void TouchLru(string model)
    {
        lock (LruLock)
        {
            Lru.Remove(model);
            Lru.AddLast(model);
            while (Lru.Count > MaxIconCache)
            {
                var old = Lru.First!.Value;
                Lru.RemoveFirst();
                // 设备和多个 Image 正在共享同一张 Bitmap；淘汰缓存不能销毁仍在显示的图片。
                // 无实际持有者后由 Bitmap 的底层资源终结化释放；会话 Reset 仍负责主动清理。
                Cache.TryRemove(old, out _);
            }
        }
    }

    private sealed class IndexEntry
    {
        public string Url { get; set; } = "";
        public long SavedAt { get; set; }
        public string File { get; set; } = "";
    }

    private sealed class IndexRoot
    {
        public Dictionary<string, IndexEntry> Models { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly object IndexLock = new();
    private static IndexRoot? _index;

    /// <summary>内置型号表只读，加载一次常驻；不参与登录态，退出登录不清理。解压/解析放到线程池，避免首屏卡一下。</summary>
    private static readonly Lazy<Task<Dictionary<string, string>>> IconMap =
        new(() => Task.Run(LoadIconMap));

    private static Dictionary<string, string> LoadIconMap()
    {
        try
        {
            using var gz = AssetLoader.Open(new Uri(IconMapAsset));
            using var stream = new GZipStream(gz, CompressionMode.Decompress);
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(stream);
            return parsed is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            // 资源缺失或损坏时退回产品库查询，不让图标整体失效
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static async Task<string?> LookupConfiguredIconAsync(string model)
    {
        var map = await IconMap.Value;
        return map.TryGetValue(model.Trim(), out var url) && !string.IsNullOrEmpty(url) ? url : null;
    }

    /// <summary>产品库兜底：只取 data.realIcon，任何解析/网络问题都当作没有，不抛给上层。</summary>
    private static async Task<string?> QueryProductLibraryIconAsync(string model)
    {
        try
        {
            var json = await Http.GetStringAsync(ProductApi + Uri.EscapeDataString(model));
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Object ||
                !data.TryGetProperty("realIcon", out var icon) ||
                icon.ValueKind != JsonValueKind.String)
                return null;
            return NormalizeIconUrl(icon.GetString());
        }
        catch
        {
            return null;
        }
    }

    /// <summary>icon_real 可能是 //host/... 或 /path；补全成可直接下载的绝对 URL，其他形态一律不认。</summary>
    private static string? NormalizeIconUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var url = raw.Trim();
        if (url.StartsWith("//", StringComparison.Ordinal)) url = "https:" + url;
        else if (url.StartsWith('/')) url = "https://cdn.fds.api.xiaomi.com" + url;
        return url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
               url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? url
            : null;
    }

    /// <summary>云端产品配置（米家 App 同款来源）按型号给出的拟物图地址；查不到就交给百科兜底。</summary>
    private static async Task<string?> QueryConfiguredOnlineIconAsync(
        Func<string, Task<string?>>? onlineResolver, string model)
    {
        if (onlineResolver is null) return null;
        try
        {
            return NormalizeIconUrl(await onlineResolver(model));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 按型号取图；coverUrl 是设备列表下发的封面，只在型号产品图全都没有时兜底，
    /// onlineResolver 通常是 MijiaClient.GetProductIconUrlsAsync 预取后的查表。
    /// </summary>
    public static Task<Bitmap?> GetAsync(string model, string? coverUrl = null,
        Func<string, Task<string?>>? onlineResolver = null)
    {
        if (string.IsNullOrEmpty(model)) return Task.FromResult<Bitmap?>(null);
        var task = Cache.GetOrAdd(model, m => LoadAndCacheAsync(m, coverUrl, onlineResolver));
        // 每次访问都更新 LRU：无论命中内存还是新加入，都保证热门型号留在缓存里
        TouchLru(model);
        return task;
    }

    /// <summary>
    /// 只按给定地址取图并落盘（第三方品牌云端下发的设备图走这里）。
    /// 不做型号查表，也不打任何产品库接口：品牌云的图是「这台设备一张」，和米家型号无关。
    /// </summary>
    public static Task<Bitmap?> GetFromUrlAsync(string cacheKey, string url)
    {
        if (string.IsNullOrWhiteSpace(cacheKey) || string.IsNullOrWhiteSpace(url))
            return Task.FromResult<Bitmap?>(null);
        var key = "url:" + cacheKey;
        var task = Cache.GetOrAdd(key, _ => LoadDirectAsync(key, url));
        TouchLru(key);
        return task;
    }

    private static async Task<Bitmap?> LoadDirectAsync(string cacheKey, string url)
    {
        // 磁盘缓存还在有效期内直接复用，CDN 挂了也能出图
        var cached = TryReadDisk(cacheKey, out var entry);
        if (cached != null && entry != null &&
            DateTime.UtcNow - DateTimeOffset.FromUnixTimeMilliseconds(entry.SavedAt) < DiskTtl)
            return cached;

        try
        {
            var bytes = await Http.GetByteArrayAsync(url);
            WriteDisk(cacheKey, url, bytes);
            var bitmap = FromBytes(bytes);
            cached?.Dispose();
            return bitmap;
        }
        catch
        {
            return cached;
        }
    }

    /// <summary>
    /// 查不到图的型号不留在缓存：首屏可能先用本地缓存铺卡片（此时还没有云端型号表），
    /// 设备刷新后同一个型号要能重新走一遍新来源，否则会一直显示矢量图标。
    /// </summary>
    private static async Task<Bitmap?> LoadAndCacheAsync(string model, string? coverUrl,
        Func<string, Task<string?>>? onlineResolver)
    {
        var bitmap = await LoadAsync(model, coverUrl, onlineResolver);
        if (bitmap == null) Cache.TryRemove(model, out _);
        return bitmap;
    }

    /// <summary>
    /// 退出登录时释放全部已缓存的真机图（Skia 原生像素），并把内存缓存清空，
    /// 让 GC 把这部分常驻内存收回来。磁盘缓存保留，下次登录仍秒出。
    /// 进行中的加载任务（Task 尚未结束）不阻塞等待，其位图随后随任务一起被 GC 回收。
    /// </summary>
    public static void Reset()
    {
        lock (LruLock) Lru.Clear();
        foreach (var task in Cache.Values)
        {
            if (task.IsCompleted)
            {
                try { task.Result?.Dispose(); } catch { }
            }
        }
        Cache.Clear();
    }

    private static async Task<Bitmap?> LoadAsync(string model, string? coverUrl,
        Func<string, Task<string?>>? onlineResolver)
    {
        Bitmap? cached = null;
        try
        {
            cached = TryReadDisk(model, out var entry);
            var builtinUrl = await LookupConfiguredIconAsync(model);
            var onlineUrl = await QueryConfiguredOnlineIconAsync(onlineResolver, model);

            // 旧版本把通用封面排在前面，磁盘上可能已经存了一张圆环图标；
            // 命中缓存时也要和本地型号表比一次，发现缓存不是真机图就继续换掉。
            if (cached != null && entry != null &&
                DateTime.UtcNow - DateTimeOffset.FromUnixTimeMilliseconds(entry.SavedAt) < DiskTtl)
            {
                var top = builtinUrl ?? onlineUrl;
                if (top is null || UrlPath(top) == UrlPath(entry.Url)) return cached;
            }

            // 真机图按可信度排队，设备下发的通用封面只能垫底；同一张图只留一个候选。
            var candidates = new List<string>(4);
            void AddCandidate(string? raw)
            {
                var url = NormalizeIconUrl(raw);
                if (url is null) return;
                if (candidates.Any(c => UrlPath(c) == UrlPath(url))) return;
                candidates.Add(url);
            }
            AddCandidate(builtinUrl);
            AddCandidate(onlineUrl);
            AddCandidate(await QueryProductLibraryIconAsync(model));
            AddCandidate(coverUrl);
            if (candidates.Count == 0) return cached;

            // 图标 URL 带 CDN 签名，每次请求 query 都可能变；只比 path 判断是否换图。
            // 缓存命中的图可能正好是旧优先级下存的通用封面，候选里排在前面的真机图会替换掉它。
            if (cached != null && entry != null)
            {
                var same = candidates.FirstOrDefault(c => UrlPath(c) == UrlPath(entry.Url));
                if (same is not null)
                {
                    TouchIndex(model, same, entry.File);
                    return cached;
                }
            }

            foreach (var url in candidates)
            {
                byte[] bytes;
                try
                {
                    bytes = await Http.GetByteArrayAsync(url);
                }
                catch
                {
                    // 签名过期或 CDN 拒绝时继续试下一个来源，不让一张图拖垮整轮
                    continue;
                }

                WriteDisk(model, url, bytes);
                var replacement = FromBytes(bytes);
                // 这里的过期磁盘图尚未交给调用者，换图后立即释放，避免同时留两份原生像素。
                cached?.Dispose();
                return replacement;
            }

            // 全都没下下来：有过期磁盘图就继续用，避免闪一下再变回矢量图标
            return cached;
        }
        catch
        {
            // 网络失败时复用已解码的过期图，避免重复读盘并丢失第一张图的所有权。
            return cached ?? TryReadDisk(model, out _);
        }
    }

    private static string UrlPath(string url)
    {
        var i = url.IndexOf('?');
        return i < 0 ? url : url[..i];
    }

    private static Bitmap FromBytes(byte[] bytes)
    {
        // 只读取编码头取得尺寸，不先构造一张完整像素 Bitmap 再缩放。
        int width, height;
        using (var metadataStream = new MemoryStream(bytes, writable: false))
        using (var codec = SKCodec.Create(metadataStream))
        {
            if (codec is null) throw new InvalidDataException("Unsupported product icon format.");
            width = codec.Info.Width;
            height = codec.Info.Height;
        }

        using var stream = new MemoryStream(bytes);
        var src = Math.Max(width, height) <= MaxDecodedEdge
            ? new Bitmap(stream)
            : width >= height
                ? Bitmap.DecodeToWidth(stream, MaxDecodedEdge, BitmapInterpolationMode.MediumQuality)
                : Bitmap.DecodeToHeight(stream, MaxDecodedEdge, BitmapInterpolationMode.MediumQuality);
        WriteableBitmap? dst = null;
        try
        {
            // 不裁切、不抠图、不去白描边；解码尺寸已覆盖最大 56 DIP 图标在 3x 屏幕上的需求。
            // 1) 合法预乘（硬抠图边缘缩放时才不会闪脏色）
            // 2) 修正 DPI 到 96，让 DIP 尺寸 = 像素数
            // 缩放到显示尺寸交给界面层 Image 的 MediumQuality 插值（Skia 双线性 + mipmap
            // 预滤波）；不要改成 HighQuality——那是固定 4×4 核三次采样，480→48 缩小 10 倍时
            // 欠采样，白描边会断成锯齿点（见 MainWindow.axaml DevPhoto）。
            var w = src.PixelSize.Width;
            var h = src.PixelSize.Height;
            if (w <= 0 || h <= 0) return src;

            var needPremul = src.AlphaFormat != AlphaFormat.Premul;
            var needDpi = Math.Abs(src.Dpi.X - OutputDpi.X) >= 0.5 ||
                          Math.Abs(src.Dpi.Y - OutputDpi.Y) >= 0.5;
            if (!needPremul && !needDpi) return src;

            var srcStride = w * 4;
            var px = new byte[srcStride * h];
            var handle = GCHandle.Alloc(px, GCHandleType.Pinned);
            try
            {
                src.CopyPixels(new PixelRect(0, 0, w, h), handle.AddrOfPinnedObject(), srcStride * h, srcStride);
            }
            finally
            {
                handle.Free();
            }

            if (needPremul)
                NormalizePremulInPlace(px, px.Length, src.AlphaFormat == AlphaFormat.Unpremul);

            dst = new WriteableBitmap(new PixelSize(w, h), OutputDpi,
                PixelFormat.Bgra8888, AlphaFormat.Premul);
            using (var fb = dst.Lock())
            {
                for (var y = 0; y < h; y++)
                    Marshal.Copy(px, y * srcStride, fb.Address + y * fb.RowBytes, srcStride);
            }
        }
        catch
        {
            // 转换失败时保留原图，释放已经分配但未能交给调用方的目标位图。
            dst?.Dispose();
            return src;
        }

        // 转换成功后只由调用方持有目标位图，原图的 Skia 像素应立即释放。
        src.Dispose();
        return dst!;
    }

    /// <summary>合法预乘：a=0 清零；Unpremul×a；Premul 把通道钳到 ≤a。不删像素、不改轮廓语义。</summary>
    private static void NormalizePremulInPlace(byte[] px, int len, bool fromUnpremul)
    {
        for (var i = 0; i < len; i += 4)
        {
            var a = px[i + 3];
            if (a == 0)
            {
                px[i] = px[i + 1] = px[i + 2] = 0;
                continue;
            }

            if (fromUnpremul)
            {
                px[i] = (byte)(px[i] * a / 255);
                px[i + 1] = (byte)(px[i + 1] * a / 255);
                px[i + 2] = (byte)(px[i + 2] * a / 255);
            }
            else
            {
                if (px[i] > a) px[i] = a;
                if (px[i + 1] > a) px[i + 1] = a;
                if (px[i + 2] > a) px[i + 2] = a;
            }
        }
    }

    private static string FileNameFor(string model)
    {
        var safe = new StringBuilder(model.Length);
        foreach (var ch in model)
            safe.Append(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_' ? ch : '_');
        var sha = SHA1.HashData(Encoding.UTF8.GetBytes(model.ToLowerInvariant()));
        return Convert.ToHexString(sha)[..16] + "_" + safe + ".bin";
    }

    private static IndexRoot LoadIndex()
    {
        lock (IndexLock)
        {
            if (_index != null) return _index;
            try
            {
                if (File.Exists(IndexPath))
                    _index = JsonSerializer.Deserialize<IndexRoot>(File.ReadAllText(IndexPath)) ?? new IndexRoot();
                else
                    _index = new IndexRoot();
            }
            catch
            {
                _index = new IndexRoot();
            }
            return _index;
        }
    }

    private static void SaveIndex()
    {
        lock (IndexLock)
        {
            try
            {
                Directory.CreateDirectory(CacheDir);
                File.WriteAllText(IndexPath, JsonSerializer.Serialize(_index ?? new IndexRoot()));
            }
            catch
            {
                // 写索引失败不影响本次运行
            }
        }
    }

    private static Bitmap? TryReadDisk(string model, out IndexEntry? entry)
    {
        entry = null;
        try
        {
            var idx = LoadIndex();
            if (!idx.Models.TryGetValue(model, out entry) || string.IsNullOrEmpty(entry.File)) return null;
            var path = Path.Combine(CacheDir, entry.File);
            if (!File.Exists(path)) return null;
            var bytes = File.ReadAllBytes(path);
            return bytes.Length == 0 ? null : FromBytes(bytes);
        }
        catch
        {
            return null;
        }
    }

    private static void WriteDisk(string model, string url, byte[] bytes)
    {
        try
        {
            Directory.CreateDirectory(CacheDir);
            var file = FileNameFor(model);
            File.WriteAllBytes(Path.Combine(CacheDir, file), bytes);
            var idx = LoadIndex();
            lock (IndexLock)
            {
                idx.Models[model] = new IndexEntry
                {
                    Url = url,
                    File = file,
                    SavedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                };
            }
            SaveIndex();
        }
        catch
        {
            // 落盘失败只影响下次启动，本次内存结果仍可用
        }
    }

    private static void TouchIndex(string model, string url, string file)
    {
        var idx = LoadIndex();
        lock (IndexLock)
        {
            if (idx.Models.TryGetValue(model, out var e)) e.SavedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            else idx.Models[model] = new IndexEntry
            {
                Url = url,
                File = file,
                SavedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
        }
        SaveIndex();
    }
}
