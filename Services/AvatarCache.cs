// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;

namespace MiHomeHub.Services;

/// <summary>
/// 账号头像缓存：小米 CDN 的头像是原图（单张 400 KB 左右），不缓存的话每次开屏、
/// 每次切家庭都会重新下一遍。这里按 uid 存一份原图 + 一份“它对应哪个 URL”，
/// URL 变了才重下；解码后只留 96 px 宽（3x 屏上 32 DIP 足够清晰）。
///
/// 只有一个账号：内存里只保留当前这一张，退出登录时连磁盘一起清掉。
/// </summary>
public static class AvatarCache
{
    /// <summary>解码宽度：标题栏 18、浮层 34 DIP，3x 屏取 96 已经有余量。</summary>
    private const int DecodeWidth = 96;

    private static readonly string Dir = Path.Combine(AppPaths.DataDir, "avatar");
    private static readonly object Gate = new();

    private static Bitmap? _bitmap;
    private static string _url = "";

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    })
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    /// <summary>取头像；下不动就返回 null，由界面回落成房子图标。</summary>
    public static async Task<Bitmap?> LoadAsync(string uid, string url)
    {
        if (string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(url)) return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != "http" && uri.Scheme != "https") return null;

        lock (Gate)
        {
            if (_bitmap is not null && _url == url) return _bitmap;
        }

        try
        {
            Directory.CreateDirectory(Dir);
            var imgPath = Path.Combine(Dir, SafeName(uid) + ".img");
            var urlPath = Path.Combine(Dir, SafeName(uid) + ".url");

            // 换过头像才重下：旧图配上新 URL 只会在标题栏里显示一张过期照片
            var cachedUrl = File.Exists(urlPath) ? File.ReadAllText(urlPath).Trim() : "";
            if (File.Exists(imgPath) && cachedUrl == url)
            {
                var fromDisk = Decode(await File.ReadAllBytesAsync(imgPath));
                if (fromDisk is not null)
                {
                    Swap(url, fromDisk);
                    return fromDisk;
                }
            }

            var bytes = await Http.GetByteArrayAsync(url);
            if (bytes.Length < 16) return null;
            var bitmap = Decode(bytes);
            if (bitmap is null) return null;

            // 原图落盘（以后换显示尺寸只要重新解码，不用再走网络）
            await File.WriteAllBytesAsync(imgPath, bytes);
            await File.WriteAllTextAsync(urlPath, url);
            Swap(url, bitmap);
            return bitmap;
        }
        catch
        {
            // 网络失败 / CDN 拒绝都不该影响主界面：退回房子图标即可
            return null;
        }
    }

    /// <summary>退出登录时清空（磁盘 + 内存），跟凭证、设备缓存同一套口径。</summary>
    public static void Clear()
    {
        lock (Gate)
        {
            _bitmap = null;
            _url = "";
        }
        try
        {
            if (Directory.Exists(Dir)) Directory.Delete(Dir, recursive: true);
        }
        catch
        {
            // 删不掉（文件被占用）不影响正确性：下次登录 URL 对不上会重下
        }
    }

    private static void Swap(string url, Bitmap bitmap)
    {
        // 不 Dispose 旧图：它还绑在界面上的 Image 里，换引用就够，96 px 的小图留着也无所谓
        lock (Gate)
        {
            _bitmap = bitmap;
            _url = url;
        }
    }

    private static Bitmap? Decode(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes);
            return Bitmap.DecodeToWidth(stream, DecodeWidth, BitmapInterpolationMode.MediumQuality);
        }
        catch
        {
            return null;
        }
    }

    private static string SafeName(string s)
    {
        foreach (var ch in Path.GetInvalidFileNameChars())
            s = s.Replace(ch, '_');
        return s;
    }
}
