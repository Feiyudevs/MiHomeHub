// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Media;

namespace MiHomeHub.Services;

/// <summary>「已下载」库里的一枚图标：来自小爱管家搜图换图标的图片，可再给任意设备 / 房间 / 场景选用。</summary>
public sealed class DownloadedIconItem
{
    public required string FileName { get; init; }
    public required string Title { get; init; }
    public required DateTimeOffset SavedAt { get; init; }

    /// <summary>位图图标（规整后的 PNG 字节）；SVG 图标为空。</summary>
    public byte[]? PngBytes { get; init; }

    /// <summary>矢量图标源码；位图图标为空。</summary>
    public string? SvgText { get; init; }

    public bool IsSvg => SvgText is { Length: > 0 };

    /// <summary>格子预览图。</summary>
    public IImage? Preview { get; init; }
}

/// <summary>
/// 小爱管家「从网上搜图换图标」下载下来的本地图标库：
/// 文件落在 <c>%APPDATA%\Feiyu\MiHomeHub\icons\downloaded</c>，清单是同目录 <c>manifest.json</c>。
/// 内容按 SHA-256 去重（同一张图重复点「下载」/「确认替换」不会存两份），最多留 <see cref="MaxItems"/> 枚，超出时删最旧的。
/// 图标设置弹窗里的「已下载」页直接读这里。
/// </summary>
public static class DownloadedIconStore
{
    public const int MaxItems = 60;

    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>测试用：指到临时目录，避免污染真实的 icons\downloaded。</summary>
    internal static string? CustomDirForTests { get; set; }

    private static string Dir => CustomDirForTests ?? Path.Combine(AppPaths.Dir, "icons", "downloaded");
    private static string ManifestPath => Path.Combine(Dir, "manifest.json");

    private sealed class Entry
    {
        [JsonPropertyName("file")] public string File { get; set; } = "";
        [JsonPropertyName("kind")] public string Kind { get; set; } = "png";
        [JsonPropertyName("title")] public string Title { get; set; } = "";
        [JsonPropertyName("savedAt")] public DateTimeOffset SavedAt { get; set; }
    }

    private const int MaxPngBytes = 5 * 1024 * 1024;
    private const int MaxSvgChars = 1_000_000;

    /// <summary>保存一张规整后的 PNG 图标；成功返回库里的条目（重复内容返回已有条目）。</summary>
    public static DownloadedIconItem? SavePng(byte[] png, string? title)
    {
        if (png is null || png.Length == 0 || png.Length > MaxPngBytes) return null;
        return Save("png", png, null, title, "png");
    }

    /// <summary>保存一段 SVG 图标；解析不了返回 null。</summary>
    public static DownloadedIconItem? SaveSvg(string svg, string? title)
    {
        var text = (svg ?? "").Trim();
        if (text.Length == 0 || text.Length > MaxSvgChars) return null;
        return Save("svg", Encoding.UTF8.GetBytes(text), text, title, "svg");
    }

    /// <summary>按清单顺序（新的在前）读出全部可用图标；损坏或已被删掉文件的条目跳过。</summary>
    public static IReadOnlyList<DownloadedIconItem> LoadAll()
    {
        try
        {
            lock (Gate)
            {
                var entries = ReadEntries();
                var list = new List<DownloadedIconItem>();
                foreach (var entry in entries)
                {
                    var item = BuildItem(entry);
                    if (item is not null) list.Add(item);
                }
                return list;
            }
        }
        catch
        {
            return [];
        }
    }

    private static DownloadedIconItem? Save(string kind, byte[] data, string? svg, string? title, string ext)
    {
        var cleanTitle = (title ?? "").Trim();
        if (cleanTitle.Length == 0) cleanTitle = "搜索图片";
        if (cleanTitle.Length > 80) cleanTitle = cleanTitle[..80];
        var fileName = ShortHash(data) + "." + ext;

        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Dir);
                var entries = ReadEntries();

                var existing = entries.FirstOrDefault(e => string.Equals(e.File, fileName, StringComparison.OrdinalIgnoreCase));
                if (existing is not null)
                {
                    var path = Path.Combine(Dir, fileName);
                    if (File.Exists(path)) return BuildItem(existing);
                    entries.Remove(existing);
                }

                var fullPath = Path.Combine(Dir, fileName);
                if (kind == "svg") File.WriteAllText(fullPath, svg ?? "");
                else File.WriteAllBytes(fullPath, data);

                var entry = new Entry
                {
                    File = fileName,
                    Kind = kind,
                    Title = cleanTitle,
                    SavedAt = DateTimeOffset.Now,
                };
                entries.Insert(0, entry);

                // 超出上限：从最旧的开始删文件并出清单
                while (entries.Count > MaxItems)
                {
                    var last = entries[^1];
                    entries.RemoveAt(entries.Count - 1);
                    TryDelete(Path.Combine(Dir, last.File));
                }

                WriteEntries(entries);
                return BuildItem(entry);
            }
        }
        catch
        {
            return null;
        }
    }

    private static DownloadedIconItem? BuildItem(Entry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.File)) return null;
        // 只认本目录里的纯文件名，防止清单被改成路径跳出去
        if (Path.GetFileName(entry.File) != entry.File) return null;
        var path = Path.Combine(Dir, entry.File);
        if (!File.Exists(path)) return null;

        if (string.Equals(entry.Kind, "svg", StringComparison.OrdinalIgnoreCase))
        {
            var svg = File.ReadAllText(path);
            var preview = CustomIconStore.PreviewSvg(svg, "", out _);
            if (preview is null) return null;
            return new DownloadedIconItem
            {
                FileName = entry.File,
                Title = entry.Title.Length > 0 ? entry.Title : "搜索图片",
                SavedAt = entry.SavedAt,
                SvgText = svg,
                Preview = preview,
            };
        }

        var bytes = File.ReadAllBytes(path);
        var bitmap = CustomIconStore.PreviewBitmap(bytes, out _);
        if (bitmap is null) return null;
        return new DownloadedIconItem
        {
            FileName = entry.File,
            Title = entry.Title.Length > 0 ? entry.Title : "搜索图片",
            SavedAt = entry.SavedAt,
            PngBytes = bytes,
            Preview = bitmap,
        };
    }

    private static List<Entry> ReadEntries()
    {
        if (!File.Exists(ManifestPath)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(ManifestPath), Json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static void WriteEntries(List<Entry> entries)
    {
        JsonFile.WriteAllText(ManifestPath, JsonSerializer.Serialize(entries, Json));
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* 删不掉就留着，下次整理再试 */ }
    }

    private static string ShortHash(byte[] data)
    {
        var hash = SHA256.HashData(data);
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }
}