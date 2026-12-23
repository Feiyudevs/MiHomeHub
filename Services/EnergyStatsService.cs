// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>一台设备的云端用电统计（今天逐小时 + 今天/昨天累计）。小时值为 NaN 表示那一小时没数据。</summary>
public sealed class DeviceEnergy
{
    public required string Did { get; init; }

    /// <summary>今天 0–23 点各自用了多少度（kWh），没数据的小时是 NaN。</summary>
    public double[] HourlyKwh { get; } = Enumerable.Repeat(double.NaN, 24).ToArray();

    /// <summary>今天累计用了多少度。</summary>
    public double TodayKwh { get; set; }

    /// <summary>昨天累计用了多少度（云端没给就是 NaN）。</summary>
    public double YesterdayKwh { get; set; } = double.NaN;

    /// <summary>按天的历史（含今天），日期升序；云端只给有记录的日子，没用的天不会出现。</summary>
    public List<(DateTime Date, double Kwh)> Days { get; } = new();

    private Dictionary<DateTime, double>? _byDay;

    /// <summary>某一天的统计值；这天没有记录返回 null。查得频繁，建一次索引就不再线性扫列表。</summary>
    public double? DayKwh(DateTime day)
    {
        if (_byDay is null)
        {
            _byDay = new Dictionary<DateTime, double>(Days.Count);
            foreach (var (date, kwh) in Days) _byDay[date.Date] = kwh;
        }
        return _byDay.TryGetValue(day.Date, out var value) ? value : null;
    }

    /// <summary>今天有电可用（可能是 0）。</summary>
    public bool HasData { get; set; }

    /// <summary>小时统计可用（柱子靠它；只有日统计时柱子得退回本地采样）。</summary>
    public bool HasHourly => HourlyKwh.Any(v => !double.IsNaN(v));
}

/// <summary>
/// 米家「电量统计」云接口（app/v2/user/statistics）：设备只报累计耗电量（power-consumption）时，
/// 规格本身给不出当天逐小时用了多少，米家 App 里的用电统计走的是云端统计表，这里照同一套口径取。
///
/// 换算口径（key / 按天数据的维度 / 倍率）一律取 <see cref="EnergyStatTable"/>：这三样只有米家各型号的
/// 插件包里有官方写法，MIoT 规格不可靠（规格写 kWh 的插座实际是 1e-5 度/格）。表里没有的型号直接不显示电量，
/// 不再按规格 / 值域 / 量级修倍率——那种"修正"每次冷启动都能修出另一个数。
///
/// <c>energy-keys.json</c> 只记这台机器上某型号实际认的 key（老电量空调是 8.6 这种），倍率不允许落盘改。
/// </summary>
public static class EnergyStatsService
{
    private const string HourType = "stat_hour_v3";

    /// <summary>一台家用设备一天不可能超过这个度数；超过说明表里的口径和数据对不上，宁可不用。</summary>
    private const double ImpossibleDayKwh = 3000;

    private static readonly string KeyFile = Path.Combine(AppPaths.DataDir, "energy-keys.json");
    private static readonly Dictionary<string, string> KeyByModel = LoadKeys();

    /// <summary>每台设备上一次取数时实际用的倍率。没收录的型号可能按规格单位或 powerCost 兜底，
    /// 只有这里记得住「这次到底乘了几」，弹窗的原始倍率要跟它一致。</summary>
    private static readonly Dictionary<string, double> AppliedScale = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Logged = new(StringComparer.Ordinal);
    private static readonly HashSet<string> LoggedFail = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim Gate = new(2);

    /// <summary>这台设备上次探测成功、可直接用的统计 key；没探测过就是 null。</summary>
    public static string? CachedKey(MijiaDevice d) =>
        d.Model is { Length: > 0 } model && KeyByModel.TryGetValue(model, out var key) ? key : null;

    /// <summary>
    /// 规格里的用电属性能拼出的统计 key，只用来在取不到数据时写一行日志（说明试过哪些），
    /// 不再拿它当取数依据。
    /// </summary>
    public static IReadOnlyList<string> CandidateKeys(MijiaDevice d)
    {
        if (d.Spec is not { } spec) return Array.Empty<string>();

        var keys = new List<string>(5);
        foreach (var name in new[] { "power-consumption", "electric-power" })
        {
            var prop = spec.FindMetric(name) ?? spec.FindProp(name);
            // siid 0 是本地虚拟读数（老插座走旧协议读来的功率），不是云端统计字段
            if (prop == null || prop.Siid <= 0) continue;
            var key = $"{prop.Siid}.{prop.Piid}";
            if (!keys.Contains(key)) keys.Add(key);
            // 同一套统计接口在不同机型/固件上认的 key 形式不同：
            // 多数插座吃 "5.1"，也有一部分只认 "prop.5.1"
            var prefixed = $"prop.{key}";
            if (!keys.Contains(prefixed)) keys.Add(prefixed);
        }
        if (keys.Count == 0) return Array.Empty<string>();

        if (!keys.Contains("powerCost")) keys.Add("powerCost");
        return keys;
    }

    /// <summary>这台设备是否会出用电数据：不是中控屏、不在"口径未定"名单里，且要么有官方口径、要么规格能给 key。</summary>
    public static bool MightHaveStats(MijiaDevice d) =>
        !CardMetricsCatalog.IsControlPanel(d) && EnergyStatTable.CanUse(d.Model)
        && (EnergyStatTable.For(d.Model) != null || CandidateKeys(d).Count > 0);

    /// <summary>
    /// 这台设备能不能进用电卡：能问到云端统计（<see cref="MightHaveStats"/>），或者自己能报瞬时功率。
    /// 只有"累计耗电量"一条属性、又拼不出 key 的型号不进来——那种设备只能靠本地差分，算出来的数既不是云端也不是 App。
    /// </summary>
    public static bool CanShowEnergy(MijiaDevice d) =>
        !CardMetricsCatalog.IsControlPanel(d) && EnergyStatTable.CanUse(d.Model)
        && (EnergyStatTable.For(d.Model) != null || CandidateKeys(d).Count > 0 || d.PowerWatts.HasValue);

    /// <summary>
    /// 这台设备的原始倍率（原始值 × 倍率 = 度）：官方口径表优先；表里没收录的按规格里耗电量属性的单位倍率
    /// （规格写 kWh 的多数是 1，0.01 度/Wh 编码的才缩）；连属性都没有就当 1。
    /// 已经取过数的设备用 <see cref="AppliedScaleOf"/>，那个和看板上的数字严格一致。
    /// </summary>
    public static double OriginalScaleOf(MijiaDevice d)
    {
        if (EnergyStatTable.For(d.Model) is { } official) return official.Scale;
        if (d.Spec is { } spec)
            foreach (var p in spec.Properties)
                if (p.Name is "power-consumption" or "energy-consumption")
                    return p.UnitScale > 0 ? p.UnitScale : 1;
        return 1;
    }

    /// <summary>原始倍率是不是官方口径表给的；false 表示按规格兜底或默认 1，拿不准，要和米家对一段电量。</summary>
    public static bool HasOfficialScale(MijiaDevice d) => EnergyStatTable.For(d.Model) is not null;

    /// <summary>
    /// 这台设备「现在实际在用」的倍率：取过一次数就按当时算出的（和缓存里的电量完全一致），
    /// 还没取过再按官方表 / 规格兜底。弹窗默认填它，保证和看板上的数字是同一个口径。
    /// </summary>
    public static double AppliedScaleOf(MijiaDevice d)
    {
        if (d.TargetDid is { Length: > 0 } did && AppliedScale.TryGetValue(did, out var scale)) return scale;
        return OriginalScaleOf(d);
    }

    /// <summary>
    /// 取一台设备今天（含历史与昨天对比）的云端用电；historyDays 最多 365（接口只留一年）。
    /// counterKwh 只用在"数据可疑"的日志里做对照，不参与倍率修正。
    /// </summary>
    public static async Task<DeviceEnergy?> FetchTodayAsync(MijiaClient client, MijiaDevice d, int historyDays = 365,
        double? counterKwh = null)
    {
        if (string.IsNullOrEmpty(d.TargetDid)) return null;

        var model = d.Model ?? "";
        if (!EnergyStatTable.CanUse(model))
        {
            if (LoggedFail.Add("blocked|" + model))
                Log($"口径未定：{d.Name}（{model}）规格与云端对不上、官方系数还没核对完 → 先不显示电量");
            return null;
        }

        // 官方口径表管的是「这个型号的 key 有没有被改过、按哪个维度、原始值怎么折成度」；
        // 表里没有的型号照规格取 key——规格里的 siid.piid 就是设备的属性号，统计接口认的正是它
        // （浦安达保护器规格给 3.1，和插件里写死的 3.1 完全一致）。
        var official = EnergyStatTable.For(model);
        var (day, key, dayType) = await ReadDayAsync(client, d, official, historyDays);
        if (day is null || key is null || dayType is null)
        {
            if (LoggedFail.Add("no-data|" + model))
                Log($"无云统计：{d.Name}（{model}）试过 {string.Join("/", KeysToTry(d, official))}"
                    + $"（维度 {(official?.DayType ?? EnergyStatTable.Day)}）");
            return null;
        }

        // 倍率：官方口径表优先；表里没有的型号按规格里这条属性自己的单位倍率（kWh 就是 1，0.01 度/Wh 编码才缩），
        // 不再做「日档比累计电量还大就自动 /1000」那种运行期修正——它会每次启动改出一个不同的数。
        var scale = official?.Scale ?? SpecScaleOf(d, key);
        var maxDayKwh = day.Items.Count == 0 ? 0 : day.Items.Max(i => i.Value) * scale;
        if (maxDayKwh > ImpossibleDayKwh)
        {
            var counter = d.EnergyKwh ?? counterKwh;
            if (LoggedFail.Add("impossible|" + model))
                Log($"云统计口径对不上：{d.Name}（{model}）日档最高 {maxDayKwh:0.##} 度"
                    + (counter is { } c ? $"（设备累计 {c:0.##} 度）" : "")
                    + $"，key={key} 倍率={scale:0.######} 维度={dayType} → 不采用");
            return null;
        }

        var energy = new DeviceEnergy { Did = d.TargetDid };
        var today = DateTime.Now.Date;
        AppliedScale[d.TargetDid] = scale;

        // 日统计：今天的值就是今天用了多少度；昨天那一笔留着对比；其余日子进历史
        var seenDays = new HashSet<DateTime>();
        foreach (var (time, value) in day.Items)
        {
            var kwh = value * scale;
            var date = time.Date;
            if (date == today)
            {
                energy.TodayKwh = kwh;
                energy.HasData = true;
            }
            else if (date == today.AddDays(-1))
            {
                energy.YesterdayKwh = kwh;
            }
            if (date <= today && seenDays.Add(date)) energy.Days.Add((date, kwh));
        }
        energy.Days.Sort((a, b) => a.Date.CompareTo(b.Date));

        // 小时统计：不是每个型号都申请了这一维度，失败就用本地采样铺柱子
        var hourly = await ReadAsync(client, d, key, HourType, historyDays);
        if (hourly.Ok)
            foreach (var (time, value) in hourly.Items)
                if (time.Date == today)
                    energy.HourlyKwh[time.Hour] = value * scale;

        // 只有小时统计、没有日统计时，把小时值加起来当今天的总量
        if (!energy.HasData && energy.HasHourly)
        {
            energy.TodayKwh = energy.HourlyKwh.Where(v => !double.IsNaN(v)).Sum();
            energy.HasData = true;
        }

        if (energy.HasData && Logged.Add(model + "|" + key))
        {
            var sample = string.Join("/", energy.HourlyKwh.Where(v => !double.IsNaN(v)).Take(6).Select(v => $"{v:0.##}"));
            var daysText = string.Join("/", energy.Days.TakeLast(8).Select(x => $"{x.Date:M-dd}={x.Kwh:0.##}"));
            var monthTotal = energy.Days.Where(x => x.Date >= today.AddDays(-29)).Sum(x => x.Kwh);
            Log($"统计可用：{d.Name} 型号={model} key={key} 维度={dayType} 倍率={scale:0.######}"
                + $" 今日={energy.TodayKwh:0.##} 昨日={energy.YesterdayKwh:0.##}"
                + $" 天数={day.Items.Count} 合计={energy.Days.Sum(x => x.Kwh):0.##} 近30天={monthTotal:0.##}"
                + $" 日档={daysText} 小时样本={sample}");
        }

        return energy;
    }

    /// <summary>按天数据要试的 key 顺序：官方口径（本机记住过的 key → 官方 key → 老电量机型后备 key），
    /// 表里没有型号时退回规格能拼出的那些。</summary>
    private static List<string> KeysToTry(MijiaDevice d, EnergyStatSpec? official)
    {
        var order = new List<string>(5);
        if (CachedKey(d) is { Length: > 0 } cached) order.Add(cached);
        if (official is { } spec)
        {
            if (!order.Contains(spec.Key)) order.Add(spec.Key);
            if (spec.AltKey is { Length: > 0 } alt && !order.Contains(alt)) order.Add(alt);
        }
        else
        {
            foreach (var key in CandidateKeys(d))
                if (!order.Contains(key)) order.Add(key);
        }
        return order;
    }

    /// <summary>按官方口径取按天数据；表里没有的型号照规格的候选 key 试。</summary>
    private static async Task<(StatSeries? Day, string? Key, string? Type)> ReadDayAsync(MijiaClient client, MijiaDevice d,
        EnergyStatSpec? official, int historyDays)
    {
        var order = KeysToTry(d, official);
        if (order.Count == 0) return (null, null, null);

        // 官方维度认不到（个别固件没申请这个维度，回 -8）时按标准按天维度再试一次：
        // 宁可少算也不要整台设备没电，倍率仍然只认表里的官方系数
        var officialType = official?.DayType ?? EnergyStatTable.Day;
        var types = officialType == EnergyStatTable.Day
            ? new[] { officialType }
            : new[] { officialType, EnergyStatTable.Day };

        foreach (var type in types)
        {
            foreach (var key in order)
            {
                await Gate.WaitAsync();
                StatSeries probe;
                try
                {
                    probe = await ReadAsync(client, d, key, type, historyDays);
                }
                finally
                {
                    Gate.Release();
                }

                if (!probe.Ok) continue;
                if (key != official?.Key) Remember(d.Model ?? "", key);
                return (probe, key, type);
            }
        }

        return (null, null, null);
    }

    /// <summary>
    /// 规格给这条属性的单位倍率：耗电量计数器按规格自己的 UnitScale（0.01 度 / 瓦时编码的机型需要缩），
    /// 功率属性的统计值本身就是瓦数，不缩。
    /// </summary>
    private static double SpecScaleOf(MijiaDevice d, string key)
    {
        if (d.Spec is not { } spec) return 1;
        var rawKey = key.StartsWith("prop.", StringComparison.OrdinalIgnoreCase) ? key[5..] : key;
        foreach (var p in spec.Properties)
            if ($"{p.Siid}.{p.Piid}" == rawKey)
                return p.Name is "power-consumption" or "energy-consumption" ? p.UnitScale : 1;
        return 1;
    }

    private static Task<StatSeries> ReadAsync(MijiaClient client, MijiaDevice d, string key,
        string dataType, int historyDays)
    {
        var now = DateTime.Now;
        var days = Math.Clamp(historyDays, 1, 365);
        var daily = dataType is EnergyStatTable.Day or EnergyStatTable.Week;
        var from = daily ? now.Date.AddDays(-(days - 1)) : now.Date;
        return client.GetStatisticsAsync(d.TargetDid, key, dataType, from, now);
    }

    private static void Remember(string model, string key)
    {
        if (model.Length == 0) return;
        if (KeyByModel.TryGetValue(model, out var old) && old == key) return;
        if (KeyByModel.TryGetValue(model, out old)) Log($"改用电量统计 key：{model} {old} → {key}");
        KeyByModel[model] = key;
        try
        {
            JsonFile.WriteAllText(KeyFile, JsonSerializer.Serialize(KeyByModel));
        }
        catch
        {
            // 写不进去就只在本次运行内生效
        }
    }

    private static Dictionary<string, string> LoadKeys()
    {
        try
        {
            if (!File.Exists(KeyFile)) return new Dictionary<string, string>(StringComparer.Ordinal);
            var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(KeyFile));
            return raw ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    /// <summary>口径核对记录最多留 512 KB，超出就从空的开始，避免常驻程序把盘写满。</summary>
    private const long LogMaxBytes = 512 * 1024;
    private static readonly object LogGate = new();

    /// <summary>探测结果写进日志文件，方便核对哪些型号对不上口径、哪些还没收录。</summary>
    private static void Log(string message)
    {
        lock (LogGate)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.LogsDir);
                var path = Path.Combine(AppPaths.LogsDir, "energy-stats.log");
                var info = new FileInfo(path);
                if (info.Exists && info.Length > LogMaxBytes) info.Delete();
                File.AppendAllText(path,
                    $"{DateTime.Now:HH:mm:ss} {message}{Environment.NewLine}");
            }
            catch
            {
                // 日志失败不影响取数
            }
        }
    }
}
