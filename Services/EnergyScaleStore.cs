// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace MiHomeHub.Services;

/// <summary>
/// 每台计量设备自己的用电倍率（did → 倍率），存在 %APPDATA%\Feiyu\MiHomeHub\energy-scale.json。
///
/// 这里记的是「原始值 × 倍率 = 度」里的那个倍率，和米家同一口径：默认应当等于设备的原始倍率
/// （官方口径表 / 规格单位倍率，见 <see cref="EnergyStatsService.OriginalScaleOf"/>），
/// 用户只在和米家对不上时把它调大或调小。统计已经按原始倍率算过一遍，所以真正作用到数字上的是
/// <see cref="RatioOf"/>（用户倍率 ÷ 原始倍率），没填过就是 1，等于什么都不改。
/// </summary>
public static class EnergyScaleStore
{
    /// <summary>倍率下限：官方口径里最细的是 1e-6 度/格（chuangmi 插座）。</summary>
    public const double MinScale = 0.000001;

    /// <summary>倍率上限：再大一定是误输入。</summary>
    public const double MaxScale = 10000;

    private static readonly string FilePath = Path.Combine(AppPaths.DataDir, "energy-scale.json");

    private static readonly Dictionary<string, double> ByDid = Load();

    /// <summary>用户给这台设备填过的倍率；没填过返回 false，调用方按原始倍率显示。</summary>
    public static bool TryGet(string? did, out double scale)
    {
        if (did is { Length: > 0 } key && ByDid.TryGetValue(key, out scale)) return true;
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

    /// <summary>写一台设备的倍率；等于原始倍率就删掉这一条（回到默认）。</summary>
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

    /// <summary>两个倍率算不算同一个（原始倍率可能是 1e-6，容差跟着量级走）。</summary>
    public static bool Same(double a, double b) =>
        Math.Abs(a - b) <= Math.Max(Math.Abs(b) * 0.0001, 1e-9);

    /// <summary>全部恢复原始倍率。</summary>
    public static void Clear()
    {
        if (ByDid.Count == 0) return;
        ByDid.Clear();
        Save();
    }

    private static void Save()
    {
        var payload = JsonSerializer.Serialize(new Payload { Scales = new Dictionary<string, double>(ByDid) });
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

    /// <summary>文件格式：第一版存的是「相对 1 的系数」，现在改成绝对倍率，认版本号，旧文件直接当没配过。</summary>
    private sealed class Payload
    {
        public int Version { get; set; } = 2;

        public Dictionary<string, double>? Scales { get; set; }
    }

    private static Dictionary<string, double> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new Dictionary<string, double>(StringComparer.Ordinal);
            var raw = JsonSerializer.Deserialize<Payload>(File.ReadAllText(FilePath));
            if (raw is not { Version: 2, Scales: { } scales })
                return new Dictionary<string, double>(StringComparer.Ordinal);
            return new Dictionary<string, double>(scales, StringComparer.Ordinal);
        }
        catch
        {
            return new Dictionary<string, double>(StringComparer.Ordinal);
        }
    }
}
