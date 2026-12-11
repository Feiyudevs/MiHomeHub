// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>一笔用水记录：米家云端 usage-report 事件上报的四个值。</summary>
public sealed class UsageRecord
{
    /// <summary>这单结束的时间。</summary>
    public DateTime Time { get; init; }

    /// <summary>这单用水（升）。</summary>
    public int WaterL { get; init; }

    /// <summary>这单用气（升，1 m³ = 1000 L）。</summary>
    public int GasL { get; init; }

    /// <summary>这单用时（秒）。</summary>
    public int Seconds { get; init; }

    /// <summary>这单的目标水温（℃）。</summary>
    public int TargetTemp { get; init; }

    public string Signature => $"{Time.Ticks}|{WaterL}|{GasL}|{Seconds}|{TargetTemp}";
}

/// <summary>
/// 热水器的「使用记录」：读米家云端保存的设备事件历史。
///
/// 米家 App 里那页「使用记录」就是这条链路——usage-report 服务的 usage-record 事件，
/// 每次用水结束上报一条 {用水, 用气, 用时, 目标温度}。事件键（siid.eiid）和四个出参的
/// 含义按设备规格取：标准模板是 water-consumption / gas-consumption / used-time / temperature，
/// 早期机型叫 single-water / single-gas 且键落在 7.1 —— 只认一种写法，换型号就整台读不到。
/// 这里用同一套登录态直接取，按时间倒序分页，在本地留一份缓存（最多 12000 条，够画近半年）。
/// </summary>
public static class UsageRecordStore
{
    private const string Uri = "/user/get_user_device_data";
    private const int PageLimit = 1000;

    /// <summary>一次补齐最多翻几页：近半年大约九千多条，十二页留足余量。</summary>
    private const int MaxBackfillPages = 12;

    /// <summary>缓存留最近这么多条（近半年逐单记录用）。</summary>
    private const int CacheKeep = 12000;

    private static readonly string CachePath = Path.Combine(AppPaths.DataDir, "usage-records.json");
    private static readonly object Gate = new();

    private static Dictionary<string, CacheEntry>? _cache;

    private sealed class CacheEntry
    {
        [JsonPropertyName("fetchedAt")] public long FetchedAt { get; set; }
        /// <summary>已经确认拉到过的最早时间（0 = 还不知道）。用来判断要不要往前翻页补齐。</summary>
        [JsonPropertyName("coveredFrom")] public long CoveredFrom { get; set; }
        [JsonPropertyName("items")] public List<CacheItem> Items { get; set; } = new();
    }

    private sealed class CacheItem
    {
        [JsonPropertyName("time")] public long Time { get; set; }
        [JsonPropertyName("water")] public int WaterL { get; set; }
        [JsonPropertyName("gas")] public int GasL { get; set; }
        [JsonPropertyName("seconds")] public int Seconds { get; set; }
        [JsonPropertyName("temp")] public int TargetTemp { get; set; }
    }

    /// <summary>本地缓存的记录（按时间倒序）。</summary>
    public static IReadOnlyList<UsageRecord> Cached(string did)
    {
        lock (Gate)
        {
            EnsureLoaded();
            var entry = _cache!.TryGetValue(did, out var e) ? e : null;
            return entry is null ? Array.Empty<UsageRecord>() : entry.Items
                .Select(i => new UsageRecord
                {
                    Time = DateTimeOffset.FromUnixTimeSeconds(i.Time).LocalDateTime,
                    WaterL = i.WaterL,
                    GasL = i.GasL,
                    Seconds = i.Seconds,
                    TargetTemp = i.TargetTemp
                })
                .ToList();
        }
    }

    /// <summary>缓存是不是还新：没拉过或超过给定时长就该重新拉。</summary>
    public static bool IsFresh(string did, TimeSpan maxAge)
    {
        lock (Gate)
        {
            EnsureLoaded();
            if (_cache!.TryGetValue(did, out var e) is false) return false;
            var at = DateTimeOffset.FromUnixTimeSeconds(e.FetchedAt).LocalDateTime;
            return DateTime.Now - at < maxAge;
        }
    }

    /// <summary>已经确认拉到过 <paramref name="from"/> 之前的数据（不会因为那几天没用水就误判成没覆盖）。</summary>
    public static bool Covers(string did, DateTime from)
    {
        lock (Gate)
        {
            EnsureLoaded();
            if (_cache!.TryGetValue(did, out var e) is false || e.CoveredFrom == 0) return false;
            var covered = DateTimeOffset.FromUnixTimeSeconds(e.CoveredFrom).LocalDateTime;
            return covered <= from.AddHours(20);
        }
    }

    /// <summary>
    /// 保证本地记录覆盖到 <paramref name="from"/>：覆盖够就只拉最新一页，
    /// 不够就往前翻页补齐；合并后写回缓存。
    /// </summary>
    public static async Task<IReadOnlyList<UsageRecord>> EnsureAsync(
        MijiaClient client, string did, long uid, DateTime from, DateTime to, DeviceSpec? spec = null)
    {
        var cached = Cached(did).ToList();
        var needBackfill = !Covers(did, from);

        var start = needBackfill ? from : cached.Count > 0 ? cached[0].Time.AddSeconds(-1) : from;
        var end = to;
        var fetched = new List<UsageRecord>();
        var pages = needBackfill ? MaxBackfillPages : 1;
        DateTime? covered = needBackfill ? null : CoveredFrom(did);

        for (var i = 0; i < pages; i++)
        {
            var page = await FetchPageAsync(client, did, uid, start, end, spec);
            if (page.Count == 0)
            {
                // 这一段确实没有更早的记录了：覆盖范围算到查询起点
                covered = Earlier(covered, start);
                break;
            }

            fetched.AddRange(page);
            var oldest = page[^1].Time;
            covered = Earlier(covered, oldest);

            if (oldest <= start.AddMinutes(1))
            {
                covered = Earlier(covered, start);
                break;
            }

            // 这一页没拉满，说明查询区间里就这些了
            if (page.Count < PageLimit)
            {
                covered = Earlier(covered, start);
                break;
            }

            end = oldest.AddSeconds(-1);
            if (!needBackfill) break;
        }

        var merged = Merge(fetched, cached);
        Put(did, merged, covered);
        return merged;
    }

    /// <summary>已经确认覆盖到的最早时间（null = 还没拉过）。</summary>
    private static DateTime? CoveredFrom(string did)
    {
        lock (Gate)
        {
            EnsureLoaded();
            if (_cache!.TryGetValue(did, out var e) is false || e.CoveredFrom == 0) return null;
            return DateTimeOffset.FromUnixTimeSeconds(e.CoveredFrom).LocalDateTime;
        }
    }

    private static DateTime? Earlier(DateTime? a, DateTime b) =>
        a is null || b < a.Value ? b : a;

    private static async Task<List<UsageRecord>> FetchPageAsync(
        MijiaClient client, string did, long uid, DateTime from, DateTime to, DeviceSpec? spec)
    {
        if (to <= from) return new List<UsageRecord>();

        // 规格在就别猜：没有 usage-report 记录事件的机型不去打一个不相干的 7.1
        var eventKey = spec is null ? "7.1" : spec.UsageRecordEventKey;
        if (string.IsNullOrEmpty(eventKey)) return new List<UsageRecord>();

        var ret = await client.RequestRawAsync(Uri, new
        {
            did,
            uid = uid.ToString(CultureInfo.InvariantCulture),
            type = "event",
            key = eventKey,
            time_start = new DateTimeOffset(from).ToUnixTimeSeconds(),
            time_end = new DateTimeOffset(to).ToUnixTimeSeconds(),
            limit = PageLimit
        });

        if (!IsOk(ret)) return new List<UsageRecord>();
        return Parse(ret, spec);
    }

    private static bool IsOk(JsonElement ret) =>
        ret.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number && c.GetInt32() == 0;

    /// <summary>把事件数组拆成一条条记录；同一时间同一组数值只留一条。</summary>
    private static List<UsageRecord> Parse(JsonElement ret, DeviceSpec? spec)
    {
        var list = new List<UsageRecord>();
        if (!ret.TryGetProperty("result", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return list;

        var roles = UsageRoles(spec);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in arr.EnumerateArray())
        {
            if (!item.TryGetProperty("time", out var t) || t.ValueKind != JsonValueKind.Number) continue;
            if (!item.TryGetProperty("value", out var v)) continue;

            // 云端一般给 JSON 字符串，个别机型直接给数组，两种都收
            var rawValue = v.ValueKind switch
            {
                JsonValueKind.String => v.GetString() ?? "",
                JsonValueKind.Array => v.GetRawText(),
                _ => ""
            };

            var fields = ParseFields(rawValue, roles, spec);
            if (fields is not { } f) continue;

            var unix = t.GetInt64();
            var sig = $"{unix}|{f.WaterL}|{f.GasL}|{f.Seconds}|{f.TargetTemp}";
            if (!seen.Add(sig)) continue;

            list.Add(new UsageRecord
            {
                Time = DateTimeOffset.FromUnixTimeSeconds(unix).LocalDateTime,
                WaterL = f.WaterL,
                GasL = f.GasL,
                Seconds = f.Seconds,
                TargetTemp = f.TargetTemp
            });
        }

        list.Sort((a, b) => b.Time.CompareTo(a.Time));
        return list;
    }

    /// <summary>使用记录里的四类出参。</summary>
    private enum UsageField
    {
        Water,
        Gas,
        Time,
        Temp
    }

    /// <summary>
    /// 事件出参 piid → 含义。规格里有 usage-report 就按属性名认；
    /// 认不出来（老机型/规格缺失）退回位置约定：piid 1 水、2 气、3 用时、4 温度。
    /// 值为 null 表示忽略这个 piid。
    /// </summary>
    private static Dictionary<int, (UsageField Field, double Factor)> UsageRoles(DeviceSpec? spec)
    {
        var map = new Dictionary<int, (UsageField, double)>();
        if (spec is not { } s) return map;

        foreach (var p in s.UsageRecordArgs)
        {
            var field = FieldOf(p.Name);
            if (field is null) continue;
            // used-time 按分钟上报，记录里统一存秒
            var factor = field == UsageField.Time ? TimeFactor(p) : 1;
            map[p.Piid] = (field.Value, factor);
        }
        return map;
    }

    private static UsageField? FieldOf(string name) => name switch
    {
        "single-water" or "water-consumption" or "water-used" => UsageField.Water,
        "single-gas" or "gas-consumption" or "gas-used" => UsageField.Gas,
        "used-time" or "usage-time" or "work-time" or "duration" => UsageField.Time,
        "temperature" or "target-temperature" => UsageField.Temp,
        _ => null
    };

    private static double TimeFactor(SpecPropertyDef prop)
    {
        var unit = prop.Unit ?? "";
        if (unit.Contains("分钟") || unit.Contains("minute")) return 60;
        // 规格里写了秒就按秒（米家标准模板的 used-time 单位就是 seconds）
        if (unit.Contains("秒") || unit.Contains("second")) return 1;
        return prop.Name == "used-time" ? 60 : 1;
    }

    /// <summary>
    /// value 是 [{piid:1,value:22},{piid:2,value:46},{piid:3,value:427},{piid:4,value:48}] 这种数组。
    /// 水按升、气折成升（1 m³ = 1000 L）、用时统一成秒。
    /// </summary>
    private static (int WaterL, int GasL, int Seconds, int TargetTemp)? ParseFields(
        string raw, Dictionary<int, (UsageField Field, double Factor)> roles, DeviceSpec? spec)
    {
        if (raw.Length == 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

            double water = 0, gas = 0, seconds = 0, temp = 0;
            var gasToM3 = spec?.UsageGasToM3 ?? 0.001;

            foreach (var p in doc.RootElement.EnumerateArray())
            {
                if (!p.TryGetProperty("piid", out var pi) || pi.ValueKind != JsonValueKind.Number) continue;
                if (!TryNumber(p, out var value)) continue;

                var piid = pi.GetInt32();
                if (!roles.TryGetValue(piid, out var role))
                {
                    if (PositionalField(piid) is not { } fallback) continue;
                    role = fallback;
                }

                var (field, factor) = role;

                switch (field)
                {
                    case UsageField.Water:
                        water = value;
                        break;
                    case UsageField.Gas:
                        gas = value;
                        break;
                    case UsageField.Time:
                        seconds = value * factor;
                        break;
                    case UsageField.Temp:
                        temp = value;
                        break;
                }
            }

            return ((int)Math.Round(water),
                (int)Math.Round(gas * gasToM3 * 1000),
                (int)Math.Round(seconds),
                (int)Math.Round(temp));
        }
        catch
        {
            return null;
        }
    }

    private static (UsageField, double)? PositionalField(int piid) => piid switch
    {
        1 => (UsageField.Water, 1),
        2 => (UsageField.Gas, 1),
        3 => (UsageField.Time, 1),
        4 => (UsageField.Temp, 1),
        _ => null
    };

    private static bool TryNumber(JsonElement p, out double value)
    {
        value = 0;
        if (!p.TryGetProperty("value", out var va)) return false;
        if (va.ValueKind == JsonValueKind.Number) { value = va.GetDouble(); return true; }
        if (va.ValueKind == JsonValueKind.String &&
            double.TryParse(va.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
        {
            value = d;
            return true;
        }
        return false;
    }

    private static List<UsageRecord> Merge(List<UsageRecord> fetched, List<UsageRecord> cached)
    {
        var map = new Dictionary<string, UsageRecord>(StringComparer.Ordinal);
        foreach (var r in fetched) map[r.Signature] = r;
        foreach (var r in cached)
            if (!map.ContainsKey(r.Signature)) map[r.Signature] = r;

        var merged = map.Values.OrderByDescending(r => r.Time).Take(CacheKeep).ToList();
        return merged;
    }

    private static void Put(string did, IReadOnlyList<UsageRecord> records, DateTime? covered)
    {
        lock (Gate)
        {
            EnsureLoaded();
            var entry = _cache!.TryGetValue(did, out var e) ? e : new CacheEntry();
            entry.Items = records.Take(CacheKeep).Select(r => new CacheItem
            {
                Time = new DateTimeOffset(r.Time).ToUnixTimeSeconds(),
                WaterL = r.WaterL,
                GasL = r.GasL,
                Seconds = r.Seconds,
                TargetTemp = r.TargetTemp
            }).ToList();
            entry.FetchedAt = DateTimeOffset.Now.ToUnixTimeSeconds();
            if (covered is { } c) entry.CoveredFrom = new DateTimeOffset(c).ToUnixTimeSeconds();
            _cache[did] = entry;
            Save();
        }
    }

    private static void EnsureLoaded()
    {
        if (_cache is not null) return;
        _cache = new Dictionary<string, CacheEntry>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(CachePath)) return;
            var doc = JsonSerializer.Deserialize<Dictionary<string, CacheEntry>>(
                File.ReadAllText(CachePath, Encoding.UTF8));
            if (doc is not null) _cache = new Dictionary<string, CacheEntry>(doc, StringComparer.Ordinal);
        }
        catch
        {
            // 缓存坏了就当没有，下一次拉取会重写
        }
    }

    private static void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(_cache, new JsonSerializerOptions { WriteIndented = false });
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllText(CachePath, json, new UTF8Encoding(false));
        }
        catch
        {
            // 写缓存失败不影响展示
        }
    }
}
