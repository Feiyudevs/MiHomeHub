// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services;

/// <summary>
/// 官方中文规格库：miot-spec.org 的 template/list/{device,service,property,event,action}
/// 与 normalization/list/property_value。
///
/// template 里的 description 是 { zh_cn, en, ... }，按 URN 前 5 段
/// （urn:miot-spec-v2:property:on:00000006）查；枚举值按
/// 「服务 URN 前 5 段|属性短名|英文标签」查。它只覆盖标准功能，
/// 厂商私有服务（空调 machine-state、体重秤 syncinfo 等）查不到，
/// 调用方继续回落到 comment / 英文原文。
///
/// 表会缓存到数据目录 spec-lib，启动时先读盘、后台按需刷新；
/// 没网或首次启动也不会阻塞设备加载，查不到就走原来的回落链。
/// </summary>
public static class MiotStdLib
{
    private const string BaseUrl = "https://miot-spec.org/miot-spec-v2/";
    private static readonly string CacheDir = Path.Combine(AppPaths.Dir, "spec-lib");
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static volatile Dictionary<string, string> _devices = new(StringComparer.Ordinal);
    private static volatile Dictionary<string, string> _services = new(StringComparer.Ordinal);
    private static volatile Dictionary<string, string> _properties = new(StringComparer.Ordinal);
    private static volatile Dictionary<string, string> _events = new(StringComparer.Ordinal);
    private static volatile Dictionary<string, string> _actions = new(StringComparer.Ordinal);
    private static volatile Dictionary<string, string> _values = new(StringComparer.Ordinal);

    private static bool _loaded;
    private static DateTime _fetchedAt = DateTime.MinValue;
    private static DateTime _nextRetry = DateTime.MinValue;

    /// <summary>设备大类的官方中文名。</summary>
    public static string? Device(string? urn) => Lookup(_devices, urn);

    /// <summary>服务的官方中文名（短标签，如「摄像机控制」「播放控制」）。</summary>
    public static string? Service(string? urn) => Lookup(_services, urn);

    /// <summary>
    /// 属性的官方中文说明。多数是一条完整描述（「画面翻转角度,用于摄像机倒装时…」），
    /// 展示前要交给 CleanLabel 在逗号/句号处截短。
    /// </summary>
    public static string? Property(string? urn) => Lookup(_properties, urn);

    /// <summary>事件的官方中文名。</summary>
    public static string? Event(string? urn) => Lookup(_events, urn);

    /// <summary>动作的官方中文名。</summary>
    public static string? Action(string? urn) => Lookup(_actions, urn);

    /// <summary>
    /// 枚举值的官方中文：服务 URN 前 5 段 + 属性短名 + 规格里的英文标签。
    /// 大小写、空格、末尾标点不敏感。
    /// </summary>
    public static string? Value(string? serviceUrn, string propertyName, string? label)
    {
        if (string.IsNullOrWhiteSpace(propertyName) || string.IsNullOrWhiteSpace(label)) return null;
        var service = UrnKey(serviceUrn);
        if (service == null) return null;

        var key = $"{service}|{propertyName}|{Normalize(label)}";
        return _values.TryGetValue(key, out var zh) && !string.IsNullOrWhiteSpace(zh) ? zh : null;
    }

    /// <summary>启动预热：读盘 + 必要时后台刷新；失败只记一行诊断，不影响启动。</summary>
    public static async Task WarmupAsync()
    {
        try
        {
            await EnsureLoadedAsync();
        }
        catch
        {
            // 官方表只是增强，拿不到就继续用 comment / 英文原文
        }
    }

    /// <summary>首次用到规格时调用；同一进程只真正加载/刷新一次。</summary>
    public static async Task EnsureLoadedAsync()
    {
        if (_loaded && DateTime.UtcNow - _fetchedAt < MaxAge) return;

        await Gate.WaitAsync();
        try
        {
            if (_loaded && DateTime.UtcNow - _fetchedAt < MaxAge) return;
            if (DateTime.UtcNow < _nextRetry && _loaded) return;

            if (!_loaded)
            {
                LoadFromDisk();
                _loaded = true;
            }

            if (DateTime.UtcNow - _fetchedAt < MaxAge) return;

            try
            {
                await FetchAsync();
                _nextRetry = DateTime.MinValue;
                RuntimeDiagnostics.Note(
                    $"spec-lib loaded: device={_devices.Count} service={_services.Count} " +
                    $"property={_properties.Count} event={_events.Count} action={_actions.Count} value={_values.Count}");
            }
            catch (Exception ex)
            {
                // 刷新失败保留旧缓存；十分钟内不再重试，避免每台设备都卡一次网络
                _nextRetry = DateTime.UtcNow.AddMinutes(10);
                RuntimeDiagnostics.Note($"spec-lib refresh failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    private static string? Lookup(Dictionary<string, string> map, string? urn)
    {
        var key = UrnKey(urn);
        if (key == null) return null;
        return map.TryGetValue(key, out var zh) && !string.IsNullOrWhiteSpace(zh) ? zh : null;
    }

    /// <summary>
    /// 取 URN 前 5 段：urn:miot-spec-v2:property:on:00000006:vendor-model:1
    /// → urn:miot-spec-v2:property:on:00000006。非 miot-spec-v2 的厂商命名空间不查。
    /// </summary>
    private static string? UrnKey(string? urn)
    {
        if (string.IsNullOrWhiteSpace(urn)) return null;
        var parts = urn.Split(':');
        if (parts.Length < 5) return null;
        if (!parts[0].Equals("urn", StringComparison.OrdinalIgnoreCase)) return null;
        if (!parts[1].Equals("miot-spec-v2", StringComparison.OrdinalIgnoreCase)) return null;
        return string.Join(':', parts, 0, 5);
    }

    private static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text.Trim().ToLowerInvariant())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
            }
            else
            {
                sb.Append(ch);
            }
        }
        return sb.ToString().Trim().TrimEnd('.', ',', ';', '，', '。', '；');
    }

    // ===== 磁盘缓存 =====

    private static void LoadFromDisk()
    {
        try
        {
            var valuesPath = Path.Combine(CacheDir, "values.json");
            if (!File.Exists(valuesPath)) return;

            _fetchedAt = File.GetLastWriteTimeUtc(valuesPath);
            _devices = ReadTemplate("device.json");
            _services = ReadTemplate("service.json");
            _properties = ReadTemplate("property.json");
            _events = ReadTemplate("event.json");
            _actions = ReadTemplate("action.json");
            _values = ReadValues("values.json");
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.Note($"spec-lib cache read failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static Dictionary<string, string> ReadTemplate(string fileName)
    {
        var path = Path.Combine(CacheDir, fileName);
        if (!File.Exists(path)) return new Dictionary<string, string>(StringComparer.Ordinal);
        return ParseTemplate(File.ReadAllText(path));
    }

    private static Dictionary<string, string> ReadValues(string fileName)
    {
        var path = Path.Combine(CacheDir, fileName);
        if (!File.Exists(path)) return new Dictionary<string, string>(StringComparer.Ordinal);
        return ParseValues(File.ReadAllText(path));
    }

    private static Dictionary<string, string> KeepCurrent(
        Dictionary<string, string> current, Dictionary<string, string> fetched) =>
        fetched.Count > 0 || current.Count == 0 ? fetched : current;

    // ===== 网络刷新 =====

    private static async Task FetchAsync()
    {
        Directory.CreateDirectory(CacheDir);

        var deviceTask = FetchOneAsync("template/list/device", "device.json", ParseTemplate);
        var serviceTask = FetchOneAsync("template/list/service", "service.json", ParseTemplate);
        var propertyTask = FetchOneAsync("template/list/property", "property.json", ParseTemplate);
        var eventTask = FetchOneAsync("template/list/event", "event.json", ParseTemplate);
        var actionTask = FetchOneAsync("template/list/action", "action.json", ParseTemplate);
        var valueTask = FetchOneAsync("normalization/list/property_value", "values.json", ParseValues);

        await Task.WhenAll(deviceTask, serviceTask, propertyTask, eventTask, actionTask, valueTask);

        if (deviceTask.Result.Count > 0) _devices = KeepCurrent(_devices, deviceTask.Result);
        if (serviceTask.Result.Count > 0) _services = KeepCurrent(_services, serviceTask.Result);
        if (propertyTask.Result.Count > 0) _properties = KeepCurrent(_properties, propertyTask.Result);
        if (eventTask.Result.Count > 0) _events = KeepCurrent(_events, eventTask.Result);
        if (actionTask.Result.Count > 0) _actions = KeepCurrent(_actions, actionTask.Result);
        if (valueTask.Result.Count > 0) _values = KeepCurrent(_values, valueTask.Result);

        _fetchedAt = DateTime.UtcNow;
    }

    private static async Task<Dictionary<string, string>> FetchOneAsync(
        string path, string fileName, Func<string, Dictionary<string, string>> parse)
    {
        try
        {
            var url = BaseUrl + path;
            var json = await Http.GetStringAsync(url);
            var map = parse(json);
            if (map.Count == 0) return map;

            var target = Path.Combine(CacheDir, fileName);
            var tmp = target + ".tmp";
            await File.WriteAllTextAsync(tmp, json);
            File.Move(tmp, target, overwrite: true);
            return map;
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.Note($"spec-lib {fileName} failed: {ex.GetType().Name}: {ex.Message}");
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private static Dictionary<string, string> ParseTemplate(string json)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("result", out var result) ||
            result.ValueKind != JsonValueKind.Array)
            return map;

        foreach (var item in result.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (!item.TryGetProperty("type", out var typeEl)) continue;
            if (!item.TryGetProperty("description", out var descEl) ||
                descEl.ValueKind != JsonValueKind.Object) continue;
            if (!descEl.TryGetProperty("zh_cn", out var zhEl)) continue;

            var key = UrnKey(typeEl.GetString());
            var zh = zhEl.GetString()?.Trim();
            if (key != null && !string.IsNullOrEmpty(zh)) map[key] = zh;
        }
        return map;
    }

    private static Dictionary<string, string> ParseValues(string json)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("result", out var result) ||
            result.ValueKind != JsonValueKind.Array)
            return map;

        foreach (var item in result.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (!item.TryGetProperty("urn", out var urnEl)) continue;
            if (!item.TryGetProperty("proName", out var propEl)) continue;
            if (!item.TryGetProperty("normalization", out var normEl)) continue;
            if (!item.TryGetProperty("description", out var descEl)) continue;

            var service = UrnKey(urnEl.GetString());
            var propName = propEl.GetString();
            var norm = normEl.GetString();
            var zh = descEl.GetString()?.Trim();
            if (service == null || string.IsNullOrWhiteSpace(propName) ||
                string.IsNullOrWhiteSpace(norm) || string.IsNullOrEmpty(zh))
                continue;

            map[$"{service}|{propName}|{Normalize(norm)}"] = zh;
        }
        return map;
    }
}
