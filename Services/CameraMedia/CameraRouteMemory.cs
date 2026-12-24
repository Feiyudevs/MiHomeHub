// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 按「设备 + 当前本机网络」记住这台摄像机上次真正出画面走的是哪条路（局域网 / 打洞 / 中继）和出画耗时。
/// 下次同一网络再打开优先走这条路；换网络或记录过期不采用，该路失败时照常回退并重新记。
/// </summary>
internal static class CameraRouteMemory
{
    private readonly record struct Entry(CameraLiveRoute Route, long Ms, bool SkipLan, long At);

    private static readonly object Gate = new();
    private static Dictionary<(string Net, string Did), Entry>? _entries;
    private static readonly long RouteTtlMs = (long)TimeSpan.FromDays(7).TotalMilliseconds;
    private static readonly long SkipLanTtlMs = (long)TimeSpan.FromHours(3).TotalMilliseconds;

    private static string FilePath => Path.Combine(Path.Combine(AppPaths.Dir, "camera"), "routes.json");

    /// <summary>返回同一网络这台摄像机记下的出画线路；<paramref name="skipLan"/> 表示同网段直连上次没出画。</summary>
    internal static (CameraLiveRoute? Route, bool SkipLan) Lookup(string did, string? localIp = null)
    {
        if (string.IsNullOrEmpty(did)) return (null, false);
        var net = CameraGo2Rtc.NetSignature();
        if (net.Length == 0) return (null, false);

        lock (Gate)
        {
            var map = LoadLocked();
            if (!map.TryGetValue((net, did), out var entry)) return (null, false);
            var age = Now() - entry.At;
            if (age < 0 || age > RouteTtlMs)
            {
                map.Remove((net, did));
                return (null, false);
            }
            var skipLan = entry.SkipLan && age <= SkipLanTtlMs && CameraGo2Rtc.OnSameLan(localIp);
            return (entry.Route, skipLan);
        }
    }

    /// <summary>同一网络这台上次真正出画面花了多久（毫秒）；没记录返回 0。</summary>
    internal static long LastMs(string did)
    {
        if (string.IsNullOrEmpty(did)) return 0;
        var net = CameraGo2Rtc.NetSignature();
        if (net.Length == 0) return 0;
        lock (Gate)
        {
            var map = LoadLocked();
            if (!map.TryGetValue((net, did), out var entry)) return 0;
            var age = Now() - entry.At;
            return age < 0 || age > RouteTtlMs ? 0 : entry.Ms;
        }
    }

    /// <summary>记下这一次真正出画面的线路。仅记实际结果，不因为一次尝试失败就改掉偏好。</summary>
    internal static void Remember(string did, string? localIp, CameraLiveRoute actual, long elapsedMs)
    {
        if (string.IsNullOrEmpty(did)) return;
        var net = CameraGo2Rtc.NetSignature();
        if (net.Length == 0) return;

        var route = actual.IsLocal() ? CameraLiveRoute.QuickLan
            : actual == CameraLiveRoute.Relay ? CameraLiveRoute.Relay
            : CameraLiveRoute.Punch;
        // 同网段却走了远端：说明局域网直连确实没出画，下次同网优先云端。
        var skipLan = !route.IsLocal() && CameraGo2Rtc.OnSameLan(localIp);
        var elapsed = Math.Max(0, elapsedMs);

        lock (Gate)
        {
            var map = LoadLocked();
            map[(net, did)] = new Entry(route, elapsed, skipLan, Now());
            SaveLocked(map);
        }

        CameraOpenLog.Write($"记住出画线路 did={did} 线路={route.Label()} 耗时={elapsed}ms"
                            + (skipLan ? "（同网段直连未出画，下次同网优先云端）" : "（下次同网优先这条线路）"));
    }

    /// <summary>记下的线路这次整轮也没接通：清掉当前网络的偏好，下次重新按默认顺序试。</summary>
    internal static void Forget(string did)
    {
        if (string.IsNullOrEmpty(did)) return;
        var net = CameraGo2Rtc.NetSignature();
        lock (Gate)
        {
            var map = LoadLocked();
            if (!map.Remove((net, did))) return;
            SaveLocked(map);
        }
        CameraOpenLog.Write($"清除出画线路记录 did={did}");
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static Dictionary<(string Net, string Did), Entry> LoadLocked()
    {
        if (_entries != null) return _entries;
        var map = new Dictionary<(string, string), Entry>();
        _entries = map;
        try
        {
            var path = FilePath;
            if (!File.Exists(path)) return map;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return map;
            foreach (var netItem in doc.RootElement.EnumerateObject())
            {
                if (netItem.Value.ValueKind != JsonValueKind.Object) continue;
                foreach (var didItem in netItem.Value.EnumerateObject())
                {
                    var value = didItem.Value;
                    if (value.ValueKind != JsonValueKind.Object) continue;
                    if (!TryReadRoute(value, out var route)) continue;
                    var ms = ReadLong(value, "ms");
                    var skipLan = value.TryGetProperty("skipLan", out var skip) && skip.ValueKind == JsonValueKind.True;
                    var at = ReadLong(value, "at");
                    if (at <= 0) continue;
                    map[(netItem.Name, didItem.Name)] = new Entry(route, ms, skipLan, at);
                }
            }
        }
        catch
        {
            // 记录损坏时重新学，不影响打开画面。
        }
        return map;
    }

    private static void SaveLocked(Dictionary<(string Net, string Did), Entry> map)
    {
        try
        {
            var root = new JsonObject();
            var now = Now();
            foreach (var ((net, did), entry) in map)
            {
                if (now - entry.At > RouteTtlMs) continue;
                if (root[net] is not JsonObject nets) root[net] = nets = new JsonObject();
                nets[did] = new JsonObject
                {
                    ["route"] = RouteKey(entry.Route),
                    ["ms"] = entry.Ms,
                    ["skipLan"] = entry.SkipLan,
                    ["at"] = entry.At
                };
            }
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, root.ToJsonString());
        }
        catch
        {
            // 记不下来只是下次按默认顺序再试一遍，不阻塞播放。
        }
    }

    private static string RouteKey(CameraLiveRoute route) => route switch
    {
        CameraLiveRoute.QuickLan or CameraLiveRoute.Lan => "lan",
        CameraLiveRoute.Relay => "relay",
        _ => "punch"
    };

    private static bool TryReadRoute(JsonElement value, out CameraLiveRoute route)
    {
        route = CameraLiveRoute.Race;
        if (!value.TryGetProperty("route", out var routeProp) || routeProp.ValueKind != JsonValueKind.String) return false;
        route = (routeProp.GetString() ?? "").ToLowerInvariant() switch
        {
            "lan" => CameraLiveRoute.QuickLan,
            "relay" => CameraLiveRoute.Relay,
            "punch" => CameraLiveRoute.Punch,
            _ => CameraLiveRoute.Race
        };
        return route != CameraLiveRoute.Race;
    }

    private static long ReadLong(JsonElement value, string name)
        => value.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number
           && prop.TryGetInt64(out var result) ? result : 0;
}