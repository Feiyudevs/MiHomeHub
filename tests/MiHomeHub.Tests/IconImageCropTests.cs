// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Services;
using SkiaSharp;
using Xunit;

namespace MiHomeHub.Tests;

public class IconImageCropTests
{
    /// <summary>左半红、右半蓝的横图，宽 8 高 4：裁哪一块一眼能看出颜色。</summary>
    private static byte[] MakeWidePng()
    {
        using var bitmap = new SKBitmap(new SKImageInfo(8, 4, SKColorType.Bgra8888, SKAlphaType.Premul));
        for (var y = 0; y < 4; y++)
        for (var x = 0; x < 8; x++)
            bitmap.SetPixel(x, y, x < 4 ? SKColors.Red : SKColors.Blue);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static byte[] MakeGradientPng(int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
            bitmap.SetPixel(x, y, new SKColor((byte)(x * 255 / Math.Max(1, width - 1)), (byte)(y * 255 / Math.Max(1, height - 1)), 0));
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    [Fact]
    public void CropSquare_LeftAndRightRegions_KeepTheirColorAndSquareShape()
    {
        using var crop = IconImageCrop.TryCreate(MakeWidePng(), out var error);
        Assert.NotNull(crop);
        Assert.Null(error);
        Assert.Equal(8, crop!.Width);
        Assert.Equal(4, crop.Height);

        var left = crop.CropSquarePng(0, 0, 4, 512, out error);
        Assert.Null(error);
        using (var bmp = SKBitmap.Decode(left))
        {
            Assert.Equal(bmp.Width, bmp.Height);
            Assert.Equal(new SKColor(255, 0, 0), bmp.GetPixel(1, 1));
            Assert.Equal(new SKColor(255, 0, 0), bmp.GetPixel(bmp.Width - 2, bmp.Height - 2));
        }

        var right = crop.CropSquarePng(4, 0, 4, 512, out error);
        Assert.Null(error);
        using (var bmp = SKBitmap.Decode(right))
        {
            Assert.Equal(bmp.Width, bmp.Height);
            Assert.Equal(new SKColor(0, 0, 255), bmp.GetPixel(1, 1));
            Assert.Equal(new SKColor(0, 0, 255), bmp.GetPixel(bmp.Width - 2, bmp.Height - 2));
        }
    }

    [Fact]
    public void CropSquare_LargeSelection_DownscalesToRequestedSize()
    {
        using var crop = IconImageCrop.TryCreate(MakeGradientPng(200, 120), out _);
        Assert.NotNull(crop);

        var png = crop!.CropSquarePng(40, 0, 120, 64, out var error);
        Assert.Null(error);
        using var bmp = SKBitmap.Decode(png);
        Assert.Equal(64, bmp.Width);
        Assert.Equal(64, bmp.Height);
    }

    [Fact]
    public void CropSquare_SelectionOutOfBounds_IsPulledInsideImage()
    {
        using var crop = IconImageCrop.TryCreate(MakeGradientPng(100, 60), out _);
        Assert.NotNull(crop);

        var png = crop!.CropSquarePng(90, -20, 60, 512, out var error);
        Assert.Null(error);
        using var bmp = SKBitmap.Decode(png);
        Assert.Equal(bmp.Width, bmp.Height);
        Assert.True(bmp.Width <= 60);
    }
}