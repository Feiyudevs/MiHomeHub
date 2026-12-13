// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace MiHomeHub.Services;

/// <summary>倍率设置中心里的四类读数：用电、用水、用气、网速。</summary>
public enum ScaleKind
{
    Power,
    Water,
    Gas,
    Network
}

/// <summary>
/// 每台计量设备自己的读数倍率，存在 %APPDATA%\Feiyu\MiHomeHub\energy-scale.json。
///
/// 用电跟米家同一口径：这里记的是「原始值 × 倍率 = 度」里的那个倍率，默认应当等于设备的原始倍率
/// （官方口径表 / 规格单位倍率，见 <see cref="EnergyStatsService.OriginalScaleOf"/>），
/// 用户只在和米家对不上时把它调大或调小。统计已经按原始倍率算过一遍，所以真正作用到数字上的是
/// <see cref="RatioOf(string?,double)"/>（用户倍率 ÷ 原始倍率），没填过就是 1，等于什么都不改。
///
/// 用水、用气、网速没有「原始倍率」这一层，存的直接就是「原始读数 × 倍率 = 显示的读数」，默认 1×。
/// 四类各自按 did 记，互不影响；旧版只有用电一张表，读进来照旧生效。
/// </summary>
public static class EnergyScaleStore
{
    /// <summary>倍率下限：官方口径里最细的是 1e-6 度/格（chuangmi 插座）。</summary>
    public const double MinScale = 0.000001;

    /// <summary>倍率上限：再大一定是误输入。</summary>
    public const double MaxScale = 10000;

    private static readonly string FilePath = Path.Combine(AppPaths.DataDir, "energy-scale.json");

    private static readonly (Dictionary<string, double> Power, Dictionary<string, double> Water,
        Dictionary<string, double> Gas, Dictionary<string, double> Network) Tables = Load();

    /// <summary>用电倍率（did → 绝对倍率，默认等于设备原始倍率）。</summary>
    private static readonly Dictionary<string, double> ByDid = Tables.Power;

    /// <summary>用水倍率（did → 显示系数，默认 1）。</summary>
    private static readonly Dictionary<string, double> WaterByDid = Tables.Water;

    /// <summary>用气倍率（did → 显示系数，默认 1）。</summary>
    private static readonly Dictionary<string, double> GasByDid = Tables.Gas;

    /// <summary>网速倍率（did → 显示系数，默认 1）。</summary>
    private static readonly Dictionary<string, double> NetworkByDid = Tables.Network;

    /// <summary>用户给这台设备填过的倍率；没填过返回 false，调用方按原始倍率显示。</summary>
    public static bool TryGet(string? did, out double scale) => TryGet(ScaleKind.Power, did, out scale);

    /// <summary>某一类读数下，这台设备填过的倍率；没填过返回 false。</summary>
    public static bool TryGet(ScaleKind kind, string? did, out double scale)
    {
        if (did is { Length: > 0 } key && TableOf(kind).TryGetValue(key, out scale)) return true;
        scale = 0;
        return false;
    }

    /// <summary>
    /// 统计折算系数 = 用户倍率 ÷ 原始倍率。没填过（或原始倍率取不到）就是 1，
    /// 因为缓存里的电量已经乘过原始倍率，不能再乘一次。
    /// </summary>
    public static double RatioOf(string? did, double originalScale)
    {
        if (!TryGet(did, out var scale) || originalScale <= 0) return 1;
        return scale / originalScale;
    }

    /// <summary>
    /// 非用电读数的显示系数：没填过就是 1。用电不走这里（它还要除以设备原始倍率，
    /// 用 <see cref="RatioOf(string?,double)"/>）。
    /// </summary>
    public static double RatioOf(ScaleKind kind, string? did)
    {
        if (kind == ScaleKind.Power) return 1;
        return TryGet(kind, did, out var scale) ? scale : 1;
    }

    /// <summary>写一台设备的用电倍率；等于原始倍率就删掉这一条（回到默认）。</summary>
    public static void Set(string did, double scale, double originalScale)
    {
        if (did.Length == 0) return;
        var value = Math.Round(Math.Clamp(scale, MinScale, MaxScale), 9);
        var original = originalScale > 0 ? originalScale : 1;

        if (Same(value, original))
        {
            if (!ByDid.Remove(did)) return;
        }
        else
        {
            ByDid[did] = value;
        }
        Save();
    }

    /// <summary>写一台设备的用水 / 用气 / 网速倍率；等于 1 就删掉这一条（回到默认）。</summary>
    public static void Set(ScaleKind kind, string did, double scale)
    {
        if (kind == ScaleKind.Power) return;
        if (did.Length == 0) return;

        var table = TableOf(kind);
        var value = Math.Round(Math.Clamp(scale, MinScale, MaxScale), 9);
        if (Same(value, 1))
        {
            if (!table.Remove(did)) return;
        }
        else
        {
            table[did] = value;
        }
        Save();
    }

    /// <summary>两个倍率算不算同一个（原始倍率可能是 1e-6，容差跟着量级走）。</summary>
    public static bool Same(double a, double b) =>
        Math.Abs(a - b) <= Math.Max(Math.Abs(b) * 0.0001, 1e-9);

    /// <summary>某一类读数有没有填过倍率。</summary>
    public static bool HasAny(ScaleKind kind) => kind == ScaleKind.Power ? ByDid.Count > 0 : TableOf(kind).Count > 0;

    /// <summary>四类里任意一类填过倍率。</summary>
    public static bool HasAny() => ByDid.Count + WaterByDid.Count + GasByDid.Count + NetworkByDid.Count > 0;

    /// <summary>全部用电设备恢复原始倍率。</summary>
    public static void Clear() => Clear(ScaleKind.Power);

    /// <summary>某一类读数全部恢复默认（用电回原始倍率，其余回 1×）。</summary>
    public static void Clear(ScaleKind kind)
    {
        var table = TableOf(kind);
        if (table.Count == 0) return;
        table.Clear();
        Save();
    }

    /// <summary>四类一起恢复默认。</summary>
    public static void ClearAll()
    {
        if (!HasAny()) return;
        ByDid.Clear();
        WaterByDid.Clear();
        GasByDid.Clear();
        NetworkByDid.Clear();
        Save();
    }

    private static Dictionary<string, double> TableOf(ScaleKind kind) => kind switch
    {
        ScaleKind.Water => WaterByDid,
        ScaleKind.Gas => GasByDid,
        ScaleKind.Network => NetworkByDid,
        _ => ByDid
    };

    private static void Save()
    {
        var payload = JsonSerializer.Serialize(new Payload
        {
            Scales = new Dictionary<string, double>(ByDid),
            Water = new Dictionary<string, double>(WaterByDid),
            Gas = new Dictionary<string, double>(GasByDid),
            Network = new Dictionary<string, double>(NetworkByDid)
        });
        _ = Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(AppPaths.DataDir);
                File.WriteAllText(FilePath, payload);
            }
            catch
            {
                // 写不进去就只在本次运行内生效
            }
        });
    }

    /// <summary>
    /// 文件格式：第一版存「相对 1 的系数」，第二版改成用电绝对倍率，第三版加上水、气、网速三张表。
    /// 认版本号：01 版当没配过，02 版只读用电，03 版四张表都读。
    /// </summary>
    private sealed class Payload
    {
        public int Version { get; set; } = 3;

        public Dictionary<string, double>? Scales { get; set; }

        public Dictionary<string, double>? Water { get; set; }

        public Dictionary<string, double>? Gas { get; set; }

        public Dictionary<string, double>? Network { get; set; }
    }

    private static (Dictionary<string, double> Power, Dictionary<string, double> Water,
        Dictionary<string, double> Gas, Dictionary<string, double> Network) Load()
    {
        var power = new Dictionary<string, double>(StringComparer.Ordinal);
        var water = new Dictionary<string, double>(StringComparer.Ordinal);
        var gas = new Dictionary<string, double>(StringComparer.Ordinal);
        var network = new Dictionary<string, double>(StringComparer.Ordinal);

        try
        {
            if (!File.Exists(FilePath)) return (power, water, gas, network);
            var raw = JsonSerializer.Deserialize<Payload>(File.ReadAllText(FilePath));
            if (raw is null || raw.Version is < 2 or > 3) return (power, water, gas, network);

            if (raw.Scales is { } scales)
                power = new Dictionary<string, double>(scales, StringComparer.Ordinal);
            if (raw.Version >= 3)
            {
                if (raw.Water is { } w) water = new Dictionary<string, double>(w, StringComparer.Ordinal);
                if (raw.Gas is { } g) gas = new Dictionary<string, double>(g, StringComparer.Ordinal);
                if (raw.Network is { } n) network = new Dictionary<string, double>(n, StringComparer.Ordinal);
            }
        }
        catch
        {
            // 文件坏了就当没配过
        }

        return (power, water, gas, network);
    }
}
