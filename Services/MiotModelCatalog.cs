// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services;

/// <summary>公开 MIoT 规格库里的一条：米家型号编码与它对应的规格类型。</summary>
public sealed record MiotModelEntry(string Model, string Type);

/// <summary>
/// 米家公开规格库的「型号 → 规格类型」索引。完整的实例列表有好几 MB，
/// 只在拍照识别需要查陌生型号时才拉一次，落盘缓存 7 天；本地已认识的型号不会走到这里。
/// </summary>
public static class MiotModelCatalog
{
    private const string InstancesUrl = "https://miot-spec.org/miot-spec-v2/instances?status=all";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(25) };
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);
    private static readonly object Gate = new();

    private static Dictionary<string, MiotModelEntry>? _byModel;
    private static DateTime _nextRefresh = DateTime.MinValue;
    private static Task? _loading;

    private static string CachePath => Path.Combine(AppPaths.DataDir, "miot-models.json");

    /// <summary>按型号找规格类型：先精确匹配，再退到包含关系；一次最多回 5 条。</summary>
    public static async Task<IReadOnlyList<MiotModelEntry>> FindAsync(string? model, CancellationToken ct = default)
    {
        var key = NormalizeModel(model);
        if (key.Length == 0) return [];
        var map = await EnsureLoadedAsync(ct).ConfigureAwait(false);
        if (map is null || map.Count == 0) return [];
        return Match(map, key);
    }

    /// <summary>把输入里的空格、下划线、大小写差异抹掉，铭牌上手抄的型号也能对上。</summary>
    public static string NormalizeModel(string? model)
        => (model ?? "").Trim().ToLowerInvariant()
            .Replace(" ", "", StringComparison.Ordinal)
            .Replace("_", ".", StringComparison.Ordinal);

    /// <summary>匹配规则：先完全相等；否则包含（型号写短了或写多了后缀都能命中）。纯函数，方便测试。</summary>
    internal static List<MiotModelEntry> Match(IReadOnlyDictionary<string, MiotModelEntry> map, string normalizedKey)
    {
        var result = new List<MiotModelEntry>();
        if (map.TryGetValue(normalizedKey, out var exact))
        {
            result.Add(exact);
            return result;
        }

        foreach (var pair in map.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (pair.Key.Contains(normalizedKey, StringComparison.Ordinal)
                || (normalizedKey.Length >= 6 && normalizedKey.Contains(pair.Key, StringComparison.Ordinal)))
            {
                result.Add(pair.Value);
                if (result.Count >= 5) break;
            }
        }
        return result;
    }

    /// <summary>读盘缓存或联网刷新；失败时用旧缓存顶着，不把异常抛给工具层。</summary>
    private static async Task<Dictionary<string, MiotModelEntry>?> EnsureLoadedAsync(CancellationToken ct)
    {
        if (_byModel is { Count: > 0 } && DateTime.UtcNow < _nextRefresh) return _byModel;

        Task loading;
        lock (Gate)
        {
            if (_byModel is { Count: > 0 } && DateTime.UtcNow < _nextRefresh) return _byModel;
            loading = _loading ??= LoadCoreAsync();
        }

        try { await loading.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch { /* 失败按空表处理，调用方会给出查不到的提示 */ }
        finally
        {
            lock (Gate)
            {
                if (ReferenceEquals(_loading, loading) && loading.IsCompleted) _loading = null;
            }
        }

        lock (Gate) return _byModel;
    }

    private static async Task LoadCoreAsync()
    {
        var freshDisk = TryLoadFromDisk(freshOnly: true);
        if (freshDisk is { Count: > 0 })
        {
            lock (Gate)
            {
                _byModel = freshDisk;
                _nextRefresh = DiskWriteTimeUtc() + MaxAge;
            }
            return;
        }

        try
        {
            var json = await Http.GetStringAsync(InstancesUrl).ConfigureAwait(false);
            var map = Parse(json);
            if (map.Count > 0)
            {
                lock (Gate)
                {
                    _byModel = map;
                    _nextRefresh = DateTime.UtcNow.AddDays(7);
                }
                try
                {
                    Directory.CreateDirectory(AppPaths.DataDir);
                    await File.WriteAllTextAsync(CachePath, json, Encoding.UTF8).ConfigureAwait(false);
                }
                catch { /* 缓存写不进去不影响这次查询 */ }
                return;
            }
        }
        catch { /* 网络失败时退回旧缓存 */ }

        var stale = TryLoadFromDisk(freshOnly: false);
        lock (Gate)
        {
            if (stale is { Count: > 0 }) _byModel = stale;
            // 联网失败也别每次调用都重试：退避一小时再试
            _nextRefresh = DateTime.UtcNow.AddHours(1);
        }
    }

    private static DateTime DiskWriteTimeUtc()
    {
        try { return File.Exists(CachePath) ? File.GetLastWriteTimeUtc(CachePath) : DateTime.MinValue; }
        catch { return DateTime.MinValue; }
    }

    private static Dictionary<string, MiotModelEntry>? TryLoadFromDisk(bool freshOnly)
    {
        try
        {
            if (!File.Exists(CachePath)) return null;
            if (freshOnly && DateTime.UtcNow - File.GetLastWriteTimeUtc(CachePath) > MaxAge) return null;
            var text = File.ReadAllText(CachePath);
            var map = Parse(text);
            return map.Count > 0 ? map : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>解析实例列表：只留 model 与 type 都不为空的条目，型号统一小写去重，同型号优先要已发布的。</summary>
    internal static Dictionary<string, MiotModelEntry> Parse(string json)
    {
        var picked = new Dictionary<string, (MiotModelEntry Entry, bool Released)>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("instances", out var instances)
                || instances.ValueKind != JsonValueKind.Array)
                return new Dictionary<string, MiotModelEntry>(StringComparer.Ordinal);

            foreach (var item in instances.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var model = item.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String
                    ? NormalizeModel(m.GetString())
                    : "";
                var type = item.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
                    ? (t.GetString() ?? "").Trim()
                    : "";
                if (model.Length == 0 || type.Length == 0) continue;

                var status = item.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String
                    ? s.GetString() ?? ""
                    : "";
                var released = status == "released";
                if (!picked.TryGetValue(model, out var existing) || (released && !existing.Released))
                    picked[model] = (new MiotModelEntry(model, type), released);
            }
        }
        catch
        {
            // 坏 JSON 按空表处理
        }
        return picked.ToDictionary(p => p.Key, p => p.Value.Entry, StringComparer.Ordinal);
    }
}
