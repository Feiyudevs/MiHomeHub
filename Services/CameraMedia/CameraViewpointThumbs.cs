// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia.Media.Imaging;
using MiHomeHub.Services;
using SkiaSharp;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 保存的视角的示例缩略图：把当前画面缩到 320 宽，压成 JPEG（质量 70）存到数据目录，
/// app.json 里只记文件名。文件丢了不影响转向，只是胶囊上少了张预览图。
/// </summary>
public static class CameraViewpointThumbs
{
    public const int ThumbWidth = 320;

    public static string Dir => Path.Combine(AppPaths.DataDir, "camera-viewpoints");

    /// <summary>
    /// 把一帧位图压成缩略图落盘，返回文件名；失败或没画面返回空串。
    /// 画面是 WriteableBitmap，Avalonia 的 CreateScaledBitmap 不支持它，所以直接读像素用 Skia 缩放编码。
    /// </summary>
    public static string Save(WriteableBitmap? frame, Action<string>? log = null)
    {
        if (frame == null)
        {
            log?.Invoke("保存视角：当前没有画面，未生成示例图");
            return "";
        }

        try
        {
            var pw = frame.PixelSize.Width;
            var ph = frame.PixelSize.Height;
            if (pw <= 0 || ph <= 0) return "";

            var w = Math.Min(ThumbWidth, pw);
            var h = Math.Max(1, (int)Math.Round(w * ph / (double)pw));
            Directory.CreateDirectory(Dir);
            var name = Guid.NewGuid().ToString("N") + ".jpg";
            var path = Path.Combine(Dir, name);

            using var fb = frame.Lock();
            var rowBytes = fb.RowBytes;
            var buf = new byte[rowBytes * ph];
            Marshal.Copy(fb.Address, buf, 0, buf.Length);
            var handle = GCHandle.Alloc(buf, GCHandleType.Pinned);
            try
            {
                using var src = new SKBitmap();
                if (!src.InstallPixels(
                        new SKImageInfo(pw, ph, SKColorType.Bgra8888, SKAlphaType.Premul),
                        handle.AddrOfPinnedObject(), rowBytes))
                    return "";

                using var scaled = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
                using (var canvas = new SKCanvas(scaled))
                {
                    canvas.Clear(SKColors.Black);
                    using var img = SKImage.FromBitmap(src);
                    canvas.DrawImage(img, new SKRect(0, 0, w, h),
                        new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
                }
                using var image = SKImage.FromBitmap(scaled);
                using var data = image.Encode(SKEncodedImageFormat.Jpeg, 70);
                if (data == null || data.Size == 0) return "";
                File.WriteAllBytes(path, data.ToArray());
                return name;
            }
            finally
            {
                handle.Free();
            }
        }
        catch (Exception ex)
        {
            // 缩略图只是锦上添花，失败不影响保存视角
            log?.Invoke("生成视角示例图失败：" + ex.GetBaseException().Message);
            return "";
        }
    }

    /// <summary>按文件名读回缩略图；文件不在或坏图返回 null。</summary>
    public static Bitmap? Load(string? name)
    {
        var path = PathFor(name);
        if (path.Length == 0 || !File.Exists(path)) return null;
        try
        {
            return new Bitmap(path);
        }
        catch
        {
            return null;
        }
    }

    public static void Delete(string? name)
    {
        var path = PathFor(name);
        if (path.Length == 0) return;
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 删不掉就留着，不影响列表
        }
    }

    private static string PathFor(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var safe = Path.GetFileName(name);
        return safe.Length == 0 ? "" : Path.Combine(Dir, safe);
    }
}