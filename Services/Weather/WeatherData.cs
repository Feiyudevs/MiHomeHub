// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace MiHomeHub.Services.Weather;

/// <summary>
/// 首页问候区右上角天气胶囊的数据层（Open-Meteo，免 key、免费额度 10k 次/天）。
/// 逻辑与桌面组件项目 Zonex 的天气卡一致，这里只保留首页需要的那部分：
/// 当前实况 + 当天最高最低 + 7 天逐日（给人看的时候只取今天）。
///
/// ① 实况与预报：<c>https://api.open-meteo.com/v1/forecast</c>，一次请求里取
///    current（温度 / 天气代码 / 体感 / 湿度 / 风 / 云量）与 daily（当天最高最低、降水概率）；
///    <c>timezone=auto</c> 让日出日落与「今天」都按当地时区算，换成别的时区的城市也对得上。
/// ② 城市搜索（鼠标移入胶囊后的城市选择）：<b>本地离线索引</b>（全国省 + 市 + 县区，中文 /
///    全拼 / 首字母三路匹配，见 <see cref="ChinaCities"/>），零网络、零配额；没命中
///    （海外城市等）才兜底 <c>geocoding-api.open-meteo.com</c>。**返回候选列表**，
///    点选一个才真正切换。
///
/// JSON 解析一律用 <see cref="JsonDocument"/>（无反射）；一次拉取缓存 30 分钟，
/// 失败返回 null，由调用方保留上一次的读数或转成占位。
/// </summary>
public static class WeatherData
{
    /// <summary>一天预报：日期（yyyy-MM-dd）、WMO 天气代码、最高/最低温（℃）、最大降水概率（%）。</summary>
    public sealed record DayForecast(string Date, int Code, double Tmax, double Tmin, int Pop);

    /// <summary>逐时点：当地小时（0-23）+ 温度（℃）+ 降水概率（%）；「今天」视图逐时曲线用。</summary>
    public sealed record HourPoint(int Hour, double Temp, int Pop);

    /// <summary>当天细节（缺项为 NaN，界面显示「--」）。</summary>
    public sealed record TodayDetail(
        double FeelsLike, double Humidity, double WindKmh, double WindDeg,
        double PrecipMm, double Cloud, double Uv, string Sunrise, string Sunset);

    /// <summary>
    /// 一次完整拉取：当前实况 + 7 天逐日 + 当天细节 + 当天逐时。
    /// <see cref="CurrentHour"/> 是城市当地小时（timezone=auto），「现在」标记按它定位。
    /// </summary>
    public sealed record Forecast(
        double CurrentTemp, int CurrentCode, int CurrentHour,
        IReadOnlyList<DayForecast> Days, IReadOnlyList<HourPoint> Hours,
        TodayDetail? Today, DateTime FetchedAt);

    /// <summary>城市候选：显示名（城市）+ 归属（省 · 国家）+ 完整显示串 + 经纬度。</summary>
    public sealed record GeoPlace(string Name, string Region, string Display, double Lat, double Lon)
    {
        /// <summary>与给定坐标基本同一点（0.01° ≈ 1km，用于标记「当前」）。</summary>
        public bool SameSpot(double lat, double lon)
            => Math.Abs(Lat - lat) < 0.01 && Math.Abs(Lon - lon) < 0.01;
    }

    /// <summary>日志回调（由 ViewModel 接到主窗口日志面板）；为空时不记。</summary>
    public static Action<string>? Log { get; set; }

    /// <summary>
    /// 专用 HttpClient：**绕过系统代理**（本机常见 TUN/Fake-IP 代理，直连路径本来就通，
    /// 但 .NET 默认会做系统代理探测 / WPAD，容易被拖到超时 →「curl 通、应用取不到」）；
    /// 连接 8s / 请求 15s 双超时，自动解压。
    /// </summary>
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(8),
    })
    { Timeout = TimeSpan.FromSeconds(15) };

    private const int Days = 7;
    private const double CacheMinutes = 30;

    private static string? _cacheKey;
    private static Forecast? _cache;

    /// <summary>清空缓存（手动刷新天气时用），下次拉取强制走网络。</summary>
    public static void ClearCache()
    {
        _cacheKey = null;
        _cache = null;
    }

    public static async Task<Forecast?> GetForecastAsync(double lat, double lon)
    {
        // 缓存键按 0.01° 粗化（约 1km），同一城市只走一次网络
        string key = Math.Round(lat, 2).ToString("0.00", CultureInfo.InvariantCulture) + ","
                     + Math.Round(lon, 2).ToString("0.00", CultureInfo.InvariantCulture);
        if (_cacheKey == key && _cache is not null
            && (DateTime.Now - _cache.FetchedAt).TotalMinutes < CacheMinutes)
            return _cache;

        // 用户填了自己的和风 key 就优先走和风（近实时实况 + 1km 预报），失败自动回落 Open-Meteo
        bool fromQWeather = false;
        Forecast? f = null;
        if (WeatherConfigStore.Current.HasKey)
        {
            f = await GetQWeatherForecastAsync(lat, lon).ConfigureAwait(false);
            fromQWeather = f is not null;
        }
        f ??= await GetOpenMeteoForecastAsync(lat, lon).ConfigureAwait(false);
        if (f is null) return null;

        _cacheKey = key;
        _cache = f;
        Log?.Invoke($"[天气] 已拉取 {f.Days.Count} 天 / 逐时 {f.Hours.Count} 点 / "
                    + $"当前 {Math.Round(f.CurrentTemp)}°C code={f.CurrentCode} "
                    + $"来源={(fromQWeather ? "和风" : "Open-Meteo")}（{key}）");
        return f;
    }

    private static async Task<Forecast?> GetOpenMeteoForecastAsync(double lat, double lon)
    {
        try
        {
            string url = "https://api.open-meteo.com/v1/forecast"
                         + $"?latitude={lat.ToString("0.0000", CultureInfo.InvariantCulture)}"
                         + $"&longitude={lon.ToString("0.0000", CultureInfo.InvariantCulture)}"
                         + "&current=temperature_2m,weather_code,apparent_temperature,"
                         + "relative_humidity_2m,wind_speed_10m,wind_direction_10m,cloud_cover"
                         + "&hourly=temperature_2m,precipitation_probability"
                         + "&daily=weather_code,temperature_2m_max,temperature_2m_min,"
                         + "precipitation_probability_max,precipitation_sum,sunrise,sunset,uv_index_max"
                         + "&timezone=auto&forecast_days=" + Days;
            string json = await Http.GetStringAsync(url).ConfigureAwait(false);
            return ParseForecast(json) ?? throw new FormatException("结构不符");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException
                                   or JsonException or FormatException or KeyNotFoundException)
        {
            Log?.Invoke($"[天气] 预报接口失败：{ex.GetType().Name} {ex.Message}");
            return null; // 断网 / 结构变化：调用方保留上一份读数，定时器下次再试
        }
    }

    private static Forecast? ParseForecast(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("daily", out var daily)
            || !daily.TryGetProperty("time", out var timeArr)
            || timeArr.ValueKind != JsonValueKind.Array)
            return null;

        var curEl = root.TryGetProperty("current", out var cur) ? cur : default;
        double curTemp = Num(curEl, "temperature_2m", double.NaN);
        if (double.IsNaN(curTemp)) return null;
        int curCode = (int)Math.Round(Num(curEl, "weather_code", 0));
        int curHour = HourOf(Str(curEl, "time"), DateTime.Now.Hour);

        int n = Math.Min(timeArr.GetArrayLength(), Days);
        var codes = GetDoubleArray(daily, "weather_code", n);
        var tmax = GetDoubleArray(daily, "temperature_2m_max", n);
        var tmin = GetDoubleArray(daily, "temperature_2m_min", n);
        var pop = GetDoubleArray(daily, "precipitation_probability_max", n);

        var list = new List<DayForecast>(n);
        for (int i = 0; i < n; i++)
        {
            string date = timeArr[i].GetString() ?? "";
            if (date.Length == 0) continue;
            list.Add(new DayForecast(date,
                (int)codes[i], tmax[i], tmin[i], (int)Math.Round(pop[i])));
        }
        if (list.Count == 0) return null;

        var today = new TodayDetail(
            Num(curEl, "apparent_temperature", double.NaN),
            Num(curEl, "relative_humidity_2m", double.NaN),
            Num(curEl, "wind_speed_10m", double.NaN),
            Num(curEl, "wind_direction_10m", double.NaN),
            NumAt(daily, "precipitation_sum", 0, double.NaN),
            Num(curEl, "cloud_cover", double.NaN),
            NumAt(daily, "uv_index_max", 0, double.NaN),
            ClockOf(StrAt(daily, "sunrise", 0)),
            ClockOf(StrAt(daily, "sunset", 0)));

        return new Forecast(curTemp, curCode, curHour, list,
            ParseHours(root, list[0].Date), today, DateTime.Now);
    }

    /// <summary>
    /// 当天逐时（0-23 时，最多 24 点）。按 daily 首日（= 当地今天）过滤；
    /// 若时区错位导致一条都不匹配，退回序列最前面的 24 条，保证曲线不为空。
    /// </summary>
    private static List<HourPoint> ParseHours(JsonElement root, string todayDate)
    {
        var sameDay = new List<HourPoint>(24);
        var fallback = new List<HourPoint>(24);
        if (!root.TryGetProperty("hourly", out var hourly)
            || !hourly.TryGetProperty("time", out var tArr)
            || tArr.ValueKind != JsonValueKind.Array)
            return sameDay;

        int n = tArr.GetArrayLength();
        var temps = GetDoubleArray(hourly, "temperature_2m", n);
        var pops = GetDoubleArray(hourly, "precipitation_probability", n);

        for (int i = 0; i < n; i++)
        {
            string t = tArr[i].GetString() ?? "";
            if (t.Length < 13) continue;
            int hour = int.TryParse(t.AsSpan(11, 2), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var h) ? h : i % 24;
            var pt = new HourPoint(hour, temps[i], (int)Math.Round(pops[i]));
            if (fallback.Count < 24) fallback.Add(pt);
            if (todayDate.Length == 0 || !t.AsSpan(0, 10).SequenceEqual(todayDate)) continue;
            sameDay.Add(pt);
            if (sameDay.Count == 24) break;
        }
        return sameDay.Count > 0 ? sameDay : fallback;
    }

    /// <summary>从 ISO 时间取小时（当地时区），解析不出用兜底值。</summary>
    private static int HourOf(string iso, int fallback)
        => iso.Length >= 13 && int.TryParse(iso.AsSpan(11, 2), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var h) ? h : fallback;

    /// <summary>按名取数组，缺失 / null 元素按 0 补齐（降水概率在部分模型下可能为 null）。</summary>
    private static double[] GetDoubleArray(JsonElement parent, string name, int count)
    {
        var result = new double[count];
        if (!parent.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return result;
        for (int i = 0; i < count && i < arr.GetArrayLength(); i++)
        {
            var v = arr[i];
            if (v.ValueKind == JsonValueKind.Number) result[i] = v.GetDouble();
        }
        return result;
    }

    private static double Num(JsonElement obj, string name, double fallback)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        if (v.ValueKind == JsonValueKind.String
            && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            return d;
        return fallback;
    }

    private static string Str(JsonElement obj, string name)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v)
           && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static double NumAt(JsonElement obj, string name, int index, double fallback)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var arr)
            || arr.ValueKind != JsonValueKind.Array || index < 0 || index >= arr.GetArrayLength())
            return fallback;
        var v = arr[index];
        return v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;
    }

    private static string StrAt(JsonElement obj, string name, int index)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var arr)
            || arr.ValueKind != JsonValueKind.Array || index < 0 || index >= arr.GetArrayLength())
            return "";
        var v = arr[index];
        return v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    }

    /// <summary>"2026-11-13T06:52" → "06:52"；解析不出返回空串。</summary>
    private static string ClockOf(string iso)
        => iso.Length >= 16 ? iso.Substring(11, 5) : "";

    /// <summary>风向角度 → 8 方位中文（NaN / 异常值返回空串）。</summary>
    public static string WindDirText(double deg)
    {
        if (double.IsNaN(deg) || double.IsInfinity(deg)) return "";
        double d = ((deg % 360) + 360) % 360;
        string[] dirs = ["北", "东北", "东", "东南", "南", "西南", "西", "西北"];
        return dirs[(int)Math.Round(d / 45) % 8];
    }

    // ───────────────────────── 和风天气（用户自填 API Key） ─────────────────────────
    //
    // 新版 v1 接口：/weather/v1/current|daily|hourly/{lat}/{lon}，1km 分辨率、近实时实况；
    // 认证走 X-QW-Api-Key 请求头，域名用用户控制台里的专属 API Host（老账号留空走 api.qweather.com）。
    // 三个接口分别对应现况 / 7 天 / 24 小时，拼成与 Open-Meteo 同一份 Forecast。

    private static async Task<Forecast?> GetQWeatherForecastAsync(double lat, double lon)
    {
        var cfg = WeatherConfigStore.Current;
        if (!cfg.HasKey) return null;
        try
        {
            string host = cfg.NormalizedHost;
            string latStr = lat.ToString("0.00", CultureInfo.InvariantCulture);
            string lonStr = lon.ToString("0.00", CultureInfo.InvariantCulture);
            string baseUrl = $"https://{host}/weather/v1";

            var nowTask = QWeatherGetAsync(
                $"{baseUrl}/current/{latStr}/{lonStr}?localTime=true&lang=zh", cfg.QWeatherKey);
            var dailyTask = QWeatherGetAsync(
                $"{baseUrl}/daily/{latStr}/{lonStr}?days={Days}&localTime=true&lang=zh", cfg.QWeatherKey);
            var hourlyTask = QWeatherGetAsync(
                $"{baseUrl}/hourly/{latStr}/{lonStr}?hours=24&localTime=true&lang=zh", cfg.QWeatherKey);
            await Task.WhenAll(nowTask, dailyTask, hourlyTask).ConfigureAwait(false);

            return ParseQWeather(nowTask.Result, dailyTask.Result, hourlyTask.Result)
                   ?? throw new FormatException("结构不符");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException
                                   or JsonException or FormatException or KeyNotFoundException)
        {
            Log?.Invoke($"[天气] 和风接口失败，回落 Open-Meteo：{ex.GetType().Name} {ex.Message}");
            return null;
        }
    }

    private static async Task<string> QWeatherGetAsync(string url, string key)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("X-QW-Api-Key", key);
        using var resp = await Http.SendAsync(req).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
    }

    private static Forecast? ParseQWeather(string nowJson, string dailyJson, string hourlyJson)
    {
        using var nowDoc = JsonDocument.Parse(nowJson);
        using var dailyDoc = JsonDocument.Parse(dailyJson);
        using var hourlyDoc = JsonDocument.Parse(hourlyJson);

        var now = nowDoc.RootElement;
        double curTemp = ValNum(now, "temperature", double.NaN);
        if (double.IsNaN(curTemp)) return null;

        int curHour = HourOf(Str(now, "validTime"), DateTime.Now.Hour);
        int curCode = MapQWeatherCode(ParseInt(Str(Obj(now, "condition"), "code"), 999));

        // 逐日：7 天最高最低、白天天气代码、降水概率/降水量、紫外线、日出日落
        var days = new List<DayForecast>(Days);
        string sunrise = "", sunset = "", todayDate = "";
        double todayPrecip = double.NaN, todayUv = double.NaN, todayCloud = double.NaN;
        if (dailyDoc.RootElement.TryGetProperty("days", out var dayArr)
            && dayArr.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (var d in dayArr.EnumerateArray())
            {
                if (days.Count >= Days) break;
                var dayTime = Obj(d, "daytime");
                string date = DateOf(Str(d, "forecastStartTime"));
                if (date.Length == 0)
                    date = DateTime.Now.AddDays(idx).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                double tmax = ValNum(d, "temperatureMax", double.NaN);
                double tmin = ValNum(d, "temperatureMin", double.NaN);
                int code = MapQWeatherCode(ParseInt(Str(Obj(dayTime, "condition"), "code"), 999));
                var precip = Obj(dayTime, "precipitation");
                int pop = (int)Math.Round(Num(precip, "probability", 0) * 100);
                days.Add(new DayForecast(date, code,
                    double.IsNaN(tmax) ? curTemp : tmax,
                    double.IsNaN(tmin) ? curTemp : tmin,
                    Math.Clamp(pop, 0, 100)));

                if (idx == 0)
                {
                    todayDate = date;
                    var astro = Obj(d, "astro");
                    sunrise = ClockFromIso(Str(astro, "sunrise"));
                    sunset = ClockFromIso(Str(astro, "sunset"));
                    todayPrecip = ValNum(precip, "amount", double.NaN);
                    todayUv = Num(d, "uvIndexMax", double.NaN);
                    todayCloud = Num(dayTime, "cloudCover", double.NaN) * 100;
                }
                idx++;
            }
        }
        if (days.Count == 0) return null;

        // 逐时：未来 24 小时（和风只给当前时刻之后的小时）
        var hours = new List<HourPoint>(24);
        if (hourlyDoc.RootElement.TryGetProperty("hours", out var hourArr)
            && hourArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var h in hourArr.EnumerateArray())
            {
                if (hours.Count >= 24) break;
                double t = ValNum(h, "temperature", double.NaN);
                if (double.IsNaN(t)) continue;
                int hour = HourOf(Str(h, "forecastTime"), hours.Count);
                int pop = (int)Math.Round(Num(Obj(h, "precipitation"), "probability", 0) * 100);
                hours.Add(new HourPoint(hour, t, Math.Clamp(pop, 0, 100)));
            }
        }

        // 实况细节（和风 v1 的湿度 / 云量是 0-1 小数、风速 m/s，这里统一换算成界面口径）
        double cloud = Num(now, "cloudCover", double.NaN);
        cloud = double.IsNaN(cloud) ? todayCloud : cloud * 100;
        double uv = Num(now, "uvIndex", double.NaN);
        if (double.IsNaN(uv)) uv = todayUv;

        var wind = Obj(now, "wind");
        var today = new TodayDetail(
            ValNum(now, "feelsLike", double.NaN),
            Num(now, "humidity", double.NaN) * 100,
            ValNum(wind, "speed", double.NaN) * 3.6,
            Num(Obj(wind, "direction"), "degree", double.NaN),
            todayPrecip,
            cloud,
            uv,
            sunrise,
            sunset);

        return new Forecast(curTemp, curCode, curHour, days, hours, today, DateTime.Now);
    }

    private static JsonElement Obj(JsonElement obj, string name)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v)
           && v.ValueKind == JsonValueKind.Object ? v : default;

    /// <summary>取 { "value": x } 结构里的数值；缺项返回兜底值。</summary>
    private static double ValNum(JsonElement obj, string name, double fallback)
        => Num(Obj(obj, name), "value", fallback);

    private static int ParseInt(string s, int fallback)
        => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private static string DateOf(string iso) => iso.Length >= 10 ? iso[..10] : "";

    /// <summary>ISO 时间（当地时区）→ "HH:mm"；解析不出返回空串。</summary>
    private static string ClockFromIso(string iso) => iso.Length >= 16 ? iso.Substring(11, 5) : "";

    /// <summary>和风天气现象代码 → WMO 代码（让图标与描述沿用现有那套映射）。</summary>
    private static int MapQWeatherCode(int icon) => icon switch
    {
        100 or 150 => 0,
        102 or 103 or 152 or 153 => 1,
        101 or 151 => 2,
        104 or 154 => 3,
        302 or 303 => 95,
        304 => 96,
        300 or 350 => 80,
        301 or 351 => 81,
        305 => 61,
        306 or 314 => 63,
        307 or 308 or 310 or 311 or 312 or 315 or 316 or 317 or 318 => 65,
        309 => 51,
        313 => 66,
        399 => 63,
        400 => 71,
        401 or 408 or 499 => 73,
        402 or 403 or 409 or 410 => 75,
        404 or 405 or 406 or 456 => 66,
        407 or 457 => 85,
        >= 500 and <= 515 => 45,
        900 or 901 => 0,
        _ => 3,
    };

    // ───────────────────────── 城市搜索（返回候选列表） ─────────────────────────

    /// <summary>
    /// 城市搜索：**先查本地离线索引**（3 200 余条全国省市县，中文 / 全拼 / 首字母三路匹配），
    /// 没命中才走 Open-Meteo 地理编码（海外城市、境外地名）。这样中文城市「遵义 / 苏州 /
    /// 呼和浩特」秒出，且完全不占在线配额；**返回候选列表**，点选后才真正切城市。
    /// </summary>
    public static async Task<IReadOnlyList<GeoPlace>> SearchCitiesAsync(string name, int limit = 8)
    {
        if (string.IsNullOrWhiteSpace(name)) return Array.Empty<GeoPlace>();
        var local = SearchLocalCities(name, limit);
        if (local.Count > 0) return local;
        return await SearchOpenMeteoAsync(name, limit).ConfigureAwait(false);
    }

    /// <summary>
    /// 本地索引匹配：中文 / 全拼 / 首字母都按「前缀 &gt; 包含」打分，同名城市按归属区分
    /// （「朝阳」会给出北京朝阳区、长春朝阳区等候选，不会悄悄挑一个）。命中 0 条就交在线兜底。
    /// </summary>
    private static List<GeoPlace> SearchLocalCities(string name, int limit)
    {
        string q = name.Trim();
        string lower = q.ToLowerInvariant();
        var scored = new List<(int Score, ChinaCities.Entry E)>(32);

        foreach (var e in ChinaCities.All)
        {
            int score = MatchScore(e, q, lower);
            if (score > 0) scored.Add((score, e));
        }
        // 稳定排序：分高的在前；同分先按行政层级（省 / 市 排在县区前，避免搜「南京」先冒出一堆同音县城）
        scored.Sort((a, b) =>
        {
            int c = b.Score.CompareTo(a.Score);
            if (c != 0) return c;
            c = a.E.Level.CompareTo(b.E.Level);
            return c != 0 ? c : string.CompareOrdinal(a.E.Name, b.E.Name);
        });

        var list = new List<GeoPlace>(Math.Min(limit, scored.Count));
        foreach (var (_, e) in scored)
        {
            GeoPlace place = Make(e.Name, e.Region, e.Lat, e.Lon);
            AddUnique(list, place);
            if (list.Count >= limit) break;
        }
        return list;
    }

    /// <summary>
    /// 单条匹配打分：中文精确/前缀/包含 &gt; 全名 &gt; 拼音全拼/首字母前缀。0 = 不匹配。
    /// 输入带「市 / 省」后缀也能命中（索引存的是简称）。
    /// </summary>
    private static int MatchScore(ChinaCities.Entry e, string query, string lower)
    {
        string name = e.Name;
        string full = e.FullName;
        if (name == query || full == query) return 100;
        if (name.StartsWith(query, StringComparison.Ordinal)) return 90;
        if (full.StartsWith(query, StringComparison.Ordinal)) return 85;
        if (name.Contains(query, StringComparison.Ordinal)) return 70;
        if (full.Contains(query, StringComparison.Ordinal)) return 65;
        if (lower.Length >= 1 && (e.Pinyin.StartsWith(lower, StringComparison.Ordinal)
                                  || e.Initials.StartsWith(lower, StringComparison.Ordinal)))
            return 55;
        if (lower.Length >= 2 && (e.Pinyin.Contains(lower, StringComparison.Ordinal)
                                  || e.Initials.Contains(lower, StringComparison.Ordinal)))
            return 40;
        return 0;
    }

    private static async Task<List<GeoPlace>> SearchOpenMeteoAsync(string name, int limit)
    {
        var list = new List<GeoPlace>(limit);
        try
        {
            string url = "https://geocoding-api.open-meteo.com/v1/search"
                         + $"?count={Math.Clamp(limit, 1, 10)}&language=zh&format=json&name="
                         + Uri.EscapeDataString(name.Trim());
            string json = await Http.GetStringAsync(url).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var results)
                || results.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var r in results.EnumerateArray())
            {
                string city = Str(r, "name");
                double lat = Num(r, "latitude", double.NaN);
                double lon = Num(r, "longitude", double.NaN);
                if (city.Length == 0 || double.IsNaN(lat) || double.IsNaN(lon)) continue;

                string region = JoinRegion(Str(r, "admin1"), Str(r, "country"), city);
                AddUnique(list, Make(city, region, lat, lon));
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException
                                   or JsonException or KeyNotFoundException)
        {
            Log?.Invoke($"[天气] 城市搜索失败：{ex.GetType().Name} {ex.Message}");
        }
        return list;
    }

    private static GeoPlace Make(string city, string region, double lat, double lon)
        => new(city, region,
            region.Length > 0 ? $"{city}（{region}）" : city, lat, lon);

    /// <summary>"北京市" + "中国" → "北京市 · 中国"；与城市同名 / 空串的段丢掉。</summary>
    private static string JoinRegion(string admin1, string country, string city)
    {
        var parts = new List<string>(2);
        if (admin1.Length > 0 && admin1 != city) parts.Add(admin1);
        if (country.Length > 0) parts.Add(country);
        return string.Join(" · ", parts);
    }

    /// <summary>
    /// 同一坐标（1km 内）只保留一条 —— 中英文混排时接口会给出同一点的两条。
    /// ⚠️ 绝不能按名字去重：同名不同省的城市（多个「斯普林菲尔德」）正是需要用户自己挑的情况。
    /// </summary>
    private static void AddUnique(List<GeoPlace> list, GeoPlace place)
    {
        foreach (var e in list)
        {
            if (e.SameSpot(place.Lat, place.Lon)) return;
        }
        list.Add(place);
    }

    // ───────────────────────── WMO 天气代码 → 中文 ─────────────────────────

    /// <summary>WMO 代码转中文描述（刻意用短词，胶囊一行放得下）。</summary>
    public static string Describe(int code) => code switch
    {
        0 => "晴",
        1 => "晴间多云",
        2 => "多云",
        3 => "阴",
        45 or 48 => "雾",
        51 or 53 or 55 => "毛毛雨",
        56 or 57 => "冻毛毛雨",
        61 => "小雨",
        63 => "中雨",
        65 => "大雨",
        66 or 67 => "冻雨",
        71 => "小雪",
        73 => "中雪",
        75 => "大雪",
        77 => "霰",
        80 => "短时小雨",
        81 => "短时中雨",
        82 => "短时大雨",
        85 or 86 => "阵雪",
        95 => "雷阵雨",
        96 or 99 => "雷雨冰雹",
        _ => "未知",
    };

    /// <summary>WMO 代码 → 单字符天气图标（天气卡左列与 7 天列用）。</summary>
    public static string Icon(int code) => code switch
    {
        0 => "☀",
        1 or 2 => "⛅",
        3 => "☁",
        45 or 48 => "🌫",
        >= 51 and <= 67 => "🌧",
        >= 71 and <= 77 or 85 or 86 => "🌨",
        >= 80 and <= 82 => "🌧",
        >= 95 => "⛈",
        _ => "☁",
    };
}
