// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;

namespace MiHomeHub.Services;

/// <summary>
/// 一个型号在米家云端用电统计里的官方口径：统计 key、按天数据走哪个维度、把原始值折成「度」的系数。
/// 三样都只在米家对应型号的插件包里（Android <c>main.bundle</c>），MIoT 规格给不出：
/// 规格把 yutai 插座的电量写成 kWh、值域 0~4294967295，实际却是 1e-5 度/格，
/// 照规格或值域换算会把一台插座 300 天的 0.4 度读成 4 万度。
/// </summary>
/// <param name="Key">官方插件请求统计时用的 key（<c>siid.piid</c>）。</param>
/// <param name="DayType">按天数据走哪个统计维度：多数是 <c>stat_day_v3</c>，个别型号按天值只在 <c>stat_week_v3</c> 里。</param>
/// <param name="Scale">原始值 × Scale = 度。</param>
/// <param name="Source">官方算子出处，改这条时照它回插件包里核对。</param>
/// <param name="AltKey">官方 key 取不到时的后备 key（同一型号的老电量机型），没有就是 null。</param>
public sealed record EnergyStatSpec(string Key, string DayType, double Scale, string Source, string? AltKey = null);

/// <summary>
/// 型号 → 官方用电口径。这里每一行都必须能在对应型号的插件包里找到算式，不再按规格 / 值域 / 量级猜。
/// 没收录的型号宁可不显示电量（<see cref="EnergyStatsService"/> 会记一行日志），
/// 因为猜错一次就是把 0.4 度显示成 5 万度，比空着更糟。
/// </summary>
public static class EnergyStatTable
{
    public const string Day = "stat_day_v3";
    public const string Week = "stat_week_v3";

    private static readonly Dictionary<string, EnergyStatSpec> Official = new(StringComparer.Ordinal)
    {
        // yutai.plug.fsov8m 暂不收录：插件月/年视图的 value / 1000 / 100（×1e-5）和这台设备自己的
        // 计数器对不上 100 倍——同一台插座持续 25~51W 时 4.1 从 400 涨到 901，按 30W 折算是 0.3~0.5 度，
        // 1 个字约等于 0.001 度；而且官方该型号的日视图走 prop 4.1 历史点，不走统计表，系数不能直接套。
        // 拿到该型号在米家 App 上的一天电量核对后再补，先按"未收录"处理（不显示，不猜）。

        ["chuangmi.plug.212a01"] = new("5.1", Day, 1e-6,
            "chuangmi212 插件：n >= 1e5 ? n / 1e6 : (n == 0 ? \"0\" : \"<0.1\")"),

        ["iot.switch.padwb1"] = new("3.1", Day, 1,
            "padwb1 插件：getUserStatistics key 3.1 / stat_day_v3，JSON.parse(value)[0] 直接当度显示"
            + "（整数原样、≥10000 取整、否则两位小数），无乘除"),

        ["iot.plug.pw6u1"] = new("3.1", Day, 1,
            "pw6u1 插件：stat_day_v3 的 value 直接当度用，全程没有除法"),

        ["cuco.plug.v3"] = new("11.1", Day, 0.01,
            "cuco v3 插件：.01 * JSON.parse(value)[0]，小于 0.01 官方显示「<0.01」"),

        ["xiaomi.airc.rr1r00"] = new("20.1", Day, 1,
            "空调插件：totalBattery 固定 20.1，取回后只 toFixed(1)，没有除法"),

        ["xiaomi.aircondition.m18"] = new("20.1", Day, 1,
            "空调插件：totalBattery 取回来只做 formatElecAmount → toFixed(1)，没有除法；老电量机型走 8.6",
            "8.6"),

        ["xiaomi.airc.r24r00"] = new("20.1", Day, 1,
            "空调插件：isNewBattery 机型 totalBattery = 20.1，否则 8.6；取回后只 toFixed(1)",
            "8.6")
    };

    /// <summary>
    /// 口径未定的型号：知道它对不上（规格与云端差 100 倍这类），但还没定案，先整台不显示电量。
    /// 只有"确实不能用"才进这里，别拿它当"懒得收录"的抽屉——没收录的型号照规格取 key、按规格单位倍率，照常显示。
    /// </summary>
    private static readonly HashSet<string> Blocked = new(StringComparer.Ordinal)
    {
        // 规格写 kWh、值域 0~4294967295，1 字约 0.001 度；插件月/年视图却按 value/1000/100（1e-5）算，
        // 同一台插座持续 25~51W 时 4.1 从 400 涨到 901，两边对不上 100 倍；且该型号官方日视图走 prop 历史，
        // 不走统计表。等米家 App 上的一天电量能核对后再收录。
        "yutai.plug.fsov8m"
    };

    /// <summary>这个型号能不能出电量（不在"口径未定"名单里）。</summary>
    public static bool CanUse(string? model) =>
        model is not { Length: > 0 } m || !Blocked.Contains(m);

    /// <summary>这个型号的官方口径；没收录返回 null。</summary>
    public static EnergyStatSpec? For(string? model) =>
        model is { Length: > 0 } m && Official.TryGetValue(m, out var spec) ? spec : null;

    /// <summary>已收录的型号，排障时列出来看。</summary>
    public static IEnumerable<string> Models => Official.Keys;
}
