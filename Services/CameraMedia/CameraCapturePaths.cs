// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Text;
using MiHomeHub.Services;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 摄像头截图 / 录像的落盘位置。默认截图进「图片\MiHomeHub」、录像进「视频\MiHomeHub」；
/// 设置里改过保存位置后，两种都写进那一个文件夹（同名 MP4 / WAV 仍并排放）。
/// </summary>
public static class CameraCapturePaths
{
    public static string PicturesDir()
        => CustomRoot() ?? Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "captures");

    public static string VideosDir()
        => CustomRoot() ?? Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "recordings");

    /// <summary>文件名主干：设备名去掉 Windows 不认的字符，截到 40 字。</summary>
    public static string FileStem(string? deviceName)
    {
        var name = string.IsNullOrWhiteSpace(deviceName) ? "摄像头" : deviceName;

        var bad = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var c in name) sb.Append(Array.IndexOf(bad, c) >= 0 ? '_' : c);

        var stem = sb.ToString().Trim();
        if (stem.Length > 40) stem = stem[..40];
        return stem.Length == 0 ? "摄像头" : stem;
    }

    /// <summary>提示里不铺全路径：默认的图片 / 视频文件夹换成「图片 / 视频」开头。</summary>
    public static string Shorten(string path)
    {
        var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (!string.IsNullOrEmpty(pictures) && path.StartsWith(pictures, StringComparison.OrdinalIgnoreCase))
            return "图片" + path[pictures.Length..];

        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (!string.IsNullOrEmpty(videos) && path.StartsWith(videos, StringComparison.OrdinalIgnoreCase))
            return "视频" + path[videos.Length..];

        return path;
    }

    private static string? CustomRoot()
    {
        var dir = AppSettingsStore.CameraCaptureDir.Trim();
        return dir.Length > 0 ? dir : null;
    }

    private static string Combine(string root, string fallback)
    {
        if (string.IsNullOrEmpty(root)) return Path.Combine(AppPaths.Dir, fallback);
        return Path.Combine(root, "MiHomeHub");
    }
}
