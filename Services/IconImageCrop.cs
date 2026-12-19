// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using SkiaSharp;

namespace MiHomeHub.Services;

/// <summary>
/// 图标上传时的正方形裁切源：原图只解码一次留在内存里，
/// 拖动 / 缩放后按选区裁出正方形并编码成 PNG，缩放和裁切由 Skia 一次画完。
/// </summary>
public sealed class IconImageCrop : IDisposable
{
    private readonly SKBitmap _bitmap;

    private IconImageCrop(SKBitmap bitmap)
    {
        _bitmap = bitmap;
        Width = bitmap.Width;
        Height = bitmap.Height;
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>解码用户选的图片；解不出来时返回 null 并给出原因。</summary>
    public static IconImageCrop? TryCreate(byte[] bytes, out string? error)
    {
        error = null;
        if (bytes is null || bytes.Length == 0)
        {
            error = "图片是空的";
            return null;
        }

        try
        {
            var bitmap = SKBitmap.Decode(bytes);
            if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0)
            {
                error = "图片解析失败，换一张 PNG 试试";
                return null;
            }
            return new IconImageCrop(bitmap);
        }
        catch (Exception ex)
        {
            error = "图片解析失败：" + ex.Message;
            return null;
        }
    }

    /// <summary>
    /// 按原图像素坐标裁出一个正方形并编码成 PNG。<paramref name="outputSize"/> 是输出边长的上限：
    /// 选区本身比它小时按选区原尺寸输出，不硬放大。
    /// </summary>
    public byte[]? CropSquarePng(double x, double y, double side, int outputSize, out string? error)
    {
        error = null;
        if (side <= 0 || Width <= 0 || Height <= 0)
        {
            error = "裁切区域无效";
            return null;
        }

        // 选区必须完整落在原图内，边界上的浮点误差统一收回来
        var maxSide = Math.Min(Width, Height);
        var s = Math.Min(side, maxSide);
        var left = Math.Clamp(x, 0, Width - s);
        var top = Math.Clamp(y, 0, Height - s);
        var target = (int)Math.Clamp(Math.Round(s), 1, Math.Max(1, outputSize));

        try
        {
            var info = new SKImageInfo(target, target, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var dst = new SKBitmap(info);
            using (var canvas = new SKCanvas(dst))
            {
                canvas.Clear(SKColors.Transparent);
                using var image = SKImage.FromBitmap(_bitmap);
                using var paint = new SKPaint { IsAntialias = true };
                canvas.DrawImage(image,
                    new SKRect((float)left, (float)top, (float)(left + s), (float)(top + s)),
                    new SKRect(0, 0, target, target),
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None),
                    paint);
            }

            using var encoded = SKImage.FromBitmap(dst).Encode(SKEncodedImageFormat.Png, 100);
            if (encoded is null || encoded.Size == 0)
            {
                error = "裁切后的图片编码失败";
                return null;
            }
            return encoded.ToArray();
        }
        catch (Exception ex)
        {
            error = "裁切图片失败：" + ex.Message;
            return null;
        }
    }

    public void Dispose() => _bitmap.Dispose();
}