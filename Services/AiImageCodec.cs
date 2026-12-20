// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>图读不进来时抛它，消息直接给用户看。</summary>
public sealed class AiImageException(string message) : Exception(message);

/// <summary>
/// 把本地图片变成模型能收的 base64：小图原样发，大图先等比缩到 1568 像素再转 PNG。
/// <para>
/// 不引第三方图像库：解码用 Avalonia 的 Bitmap，缩放走 RenderTargetBitmap 渲染，
/// 和界面上其它截图同一条路。所有方法都在 UI 线程调用（选图本来就发生在界面上）。
/// </para>
/// </summary>
public static class AiImageCodec
{
    /// <summary>原始文件不超过这个大小就原样发，省一次转码。</summary>
    private const long RawLimit = 3_500_000;

    /// <summary>文件本身的上限：再大解码就可能吃满内存。</summary>
    private const long FileLimit = 15_000_000;

    /// <summary>长边上限：主流视觉模型都在 1500–2000 之间，再大只是烧 token。</summary>
    private const int MaxEdge = 1568;

    /// <summary>预览图长边，输入框上那一排缩略图用。</summary>
    private const int PreviewEdge = 160;

    /// <summary>一次最多带几张图。</summary>
    public const int MaxImages = 3;

    public static bool IsSupportedExtension(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp";

    /// <summary>读一张图，返回给模型的那份和界面预览用的缩略图。</summary>
    public static (AiImage Image, Bitmap Preview) Load(string path)
    {
        if (!File.Exists(path)) throw new AiImageException("图片不在了，换一张");
        if (!IsSupportedExtension(path)) throw new AiImageException("只支持 PNG / JPG / WEBP / GIF");

        var info = new FileInfo(path);
        if (info.Length > FileLimit) throw new AiImageException("图片太大，15MB 以内");

        return LoadBytes(File.ReadAllBytes(path));
    }

    /// <summary>读内存里的一张图（剪贴板粘进来的）：口径与读文件一致。</summary>
    public static (AiImage Image, Bitmap Preview) LoadBytes(byte[] bytes)
    {
        if (bytes.Length > FileLimit) throw new AiImageException("图片太大，15MB 以内");

        Bitmap source;
        try
        {
            using var stream = new MemoryStream(bytes);
            source = new Bitmap(stream);
        }
        catch (Exception)
        {
            throw new AiImageException("这张图打不开");
        }

        var size = source.PixelSize;
        var preview = MakePreview(source);

        try
        {
            var mime = DetectMime(bytes);
            // 尺寸不夸张、体积也不大：原样发，画质不损失
            if (bytes.Length <= RawLimit && mime is not null && Math.Max(size.Width, size.Height) <= MaxEdge * 2)
            {
                return (new AiImage(mime, Convert.ToBase64String(bytes), size.Width, size.Height), preview);
            }

            var (width, height) = Fit(size, MaxEdge);
            using var scaled = Render(source, width, height);
            using var output = new MemoryStream();
            scaled.Save(output);
            return (new AiImage("image/png", Convert.ToBase64String(output.ToArray()), width, height), preview);
        }
        finally
        {
            source.Dispose();
        }
    }

    /// <summary>按文件头认类型，扩展名改了也不影响。</summary>
    private static string? DetectMime(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return "image/png";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return "image/jpeg";
        if (bytes.Length >= 6 && bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F')
            return "image/gif";
        if (bytes.Length >= 12 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F'
            && bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P')
            return "image/webp";
        return null;
    }

    private static (int Width, int Height) Fit(PixelSize size, int edge)
    {
        var longest = Math.Max(size.Width, size.Height);
        if (longest <= edge) return (size.Width, size.Height);
        var scale = (double)edge / longest;
        return (Math.Max(1, (int)Math.Round(size.Width * scale)),
                Math.Max(1, (int)Math.Round(size.Height * scale)));
    }

    /// <summary>缩略图单独渲染一份，原图多大都不必常驻内存。</summary>
    private static Bitmap MakePreview(Bitmap source)
    {
        var (width, height) = Fit(source.PixelSize, PreviewEdge);
        // RenderTargetBitmap 自己就是一份 Bitmap，用完不必再拷
        return Render(source, width, height);
    }

    /// <summary>把源图铺进指定尺寸的新位图（等比已在外层算好）。</summary>
    private static RenderTargetBitmap Render(Bitmap source, int width, int height)
    {
        var target = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
        try
        {
            var image = new Image
            {
                Source = source,
                Stretch = Avalonia.Media.Stretch.Fill,
                Width = width,
                Height = height,
            };
            image.Measure(new Size(width, height));
            image.Arrange(new Rect(0, 0, width, height));
            target.Render(image);
            return target;
        }
        catch
        {
            target.Dispose();
            throw new AiImageException("这张图处理不了，换一张试试");
        }
    }
}
