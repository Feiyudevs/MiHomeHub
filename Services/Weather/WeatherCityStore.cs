// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace MiHomeHub.Services.Weather;

/// <summary>
/// 首页天气胶囊用的城市：默认北京，用户换过一次就记在 %APPDATA%\Feiyu\MiHomeHub\weather-city.json。
///
/// 城市按家庭分开记：两个家庭的地址常常不在一个城市，切换家庭时天气跟着切过去。
/// 文件里除了每个家庭各一份（homes[家庭id]），还留一份顶层城市当兜底——
/// 老版本文件只有顶层这一份，读完照样能用；新家庭还没选过城市时也先沿用这份，
/// 等用户在这个家庭下点了一次城市，才写进 homes。
///
/// 只存三件事（城市名 / 纬度 / 经度）——天气接口只认经纬度，城市名只用来显示，
/// 所以切换城市时三者必须一起写，缺一个就会「显示广州、查的是北京」。
/// 另外这里还带着常驻的常用城市清单，点开弹窗时先铺这一排，不用联网也能直接换。
/// </summary>
public static class WeatherCityStore
{
    /// <summary>默认城市：北京（用户没换过就是它）。</summary>
    public const string DefaultCity = "北京";
    public const double DefaultLat = 39.9042;
    public const double DefaultLon = 116.4074;

    /// <summary>一个城市：显示名 + 坐标。</summary>
    public sealed record City(string Name, double Lat, double Lon);

    private static readonly string FilePath = Path.Combine(AppPaths.ConfigDir, "weather-city.json");

    /// <summary>文件读一次就缓存住：切换家庭只查内存，不来回碰盘。</summary>
    private static readonly object Gate = new();
    private static Payload? _state;

    /// <summary>写盘序号：连点两次城市时只让最后一次的内容落盘，不会被慢的那次覆盖回去。</summary>
    private static int _writeSeq;

    /// <summary>常用城市（点开弹窗时直接铺出来，按下即换，不用先搜）。</summary>
    public static readonly IReadOnlyList<City> Popular =
    [
        new("北京", 39.9042, 116.4074),
        new("上海", 31.2304, 121.4737),
        new("广州", 23.1291, 113.2644),
        new("深圳", 22.5431, 114.0579),
        new("遵义", 27.7101, 106.9334),
        new("杭州", 30.2741, 120.1551),
        new("成都", 30.5728, 104.0668),
        new("武汉", 30.5928, 114.3055),
        new("西安", 34.3416, 108.9398),
        new("南京", 32.0603, 118.7969),
        new("重庆", 29.5630, 106.5516),
        new("苏州", 31.2989, 120.5853),
    ];

    private static City Default => new(DefaultCity, DefaultLat, DefaultLon);

    /// <summary>
    /// 读这个家庭上次选的城市；这个家庭还没选过（或 homeId 为空）就沿用文件顶层那份，
    /// 文件缺失 / 损坏一律回到默认城市（北京）。
    /// </summary>
    public static City Load(string? homeId)
    {
        lock (Gate)
        {
            var state = State();
            var key = (homeId ?? "").Trim();
            if (key.Length > 0 && state.Homes is not null
                && state.Homes.TryGetValue(key, out var own) && own is not null && IsValid(own))
                return ToCity(own);
            return IsValid(state) ? ToCity(state) : Default;
        }
    }

    /// <summary>这个家庭是否单独记过城市（没记过时 Load 会用顶层那份兜底）。</summary>
    public static bool Has(string? homeId)
    {
        var key = (homeId ?? "").Trim();
        if (key.Length == 0) return false;
        lock (Gate)
        {
            var state = State();
            return state.Homes is not null && state.Homes.TryGetValue(key, out var own)
                   && own is not null && IsValid(own);
        }
    }

    /// <summary>写这个家庭选中的城市（顶层那份同步更新，给还没选过城市的新家庭当兜底）。</summary>
    public static void Save(string? homeId, City city)
    {
        string payload;
        int seq;
        lock (Gate)
        {
            var state = State();
            state.City = city.Name;
            state.Lat = Math.Round(city.Lat, 4);
            state.Lon = Math.Round(city.Lon, 4);

            var key = (homeId ?? "").Trim();
            if (key.Length > 0)
            {
                state.Homes ??= new Dictionary<string, Payload>(StringComparer.Ordinal);
                state.Homes[key] = new Payload
                {
                    City = state.City,
                    Lat = state.Lat,
                    Lon = state.Lon,
                };
            }
            payload = JsonSerializer.Serialize(state);
            seq = ++_writeSeq;
        }

        // 写盘失败只影响下次启动的默认值，不打断界面
        _ = Task.Run(() =>
        {
            if (seq != Volatile.Read(ref _writeSeq)) return;   // 后面还有更新的一次，这次作废
            try
            {
                Directory.CreateDirectory(AppPaths.ConfigDir);
                File.WriteAllText(FilePath, payload);
            }
            catch
            {
                // 写不进去就只在本次运行内生效
            }
        });
    }

    /// <summary>格式化成界面用的坐标串（日志与提示里说明查的是哪个点）。</summary>
    public static string CoordText(City city)
        => city.Lat.ToString("0.00", CultureInfo.InvariantCulture) + ", "
           + city.Lon.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>取（首次读盘）内存里的文件内容；调用方已持锁。</summary>
    private static Payload State()
    {
        if (_state is not null) return _state;
        try
        {
            _state = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<Payload>(File.ReadAllText(FilePath)) ?? new Payload()
                : new Payload();
        }
        catch
        {
            _state = new Payload();
        }
        return _state;
    }

    /// <summary>坐标是否说得过去：城市名不为空、经纬度在范围内、且不是 (0,0)。</summary>
    private static bool IsValid(Payload raw)
        => !string.IsNullOrWhiteSpace(raw.City)
           && Math.Abs(raw.Lat) <= 90 && Math.Abs(raw.Lon) <= 180
           && !(raw.Lat == 0 && raw.Lon == 0);

    private static City ToCity(Payload raw) => new(raw.City!.Trim(), raw.Lat, raw.Lon);

    private sealed class Payload
    {
        /// <summary>最近一次用的城市（老版本文件只有这一份；新家庭没选过时也用它）。</summary>
        public string? City { get; set; }
        public double Lat { get; set; }
        public double Lon { get; set; }

        /// <summary>按家庭分开记的城市：key = 家庭 id。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, Payload>? Homes { get; set; }
    }
}
