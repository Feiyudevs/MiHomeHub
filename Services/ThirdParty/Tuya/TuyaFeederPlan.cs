using System;
using System.Collections.Generic;
using System.Linq;

namespace MiHomeHub.Services.ThirdParty.Tuya;

/// <summary>喂食计划里的一条：每条的星期掩码 bit0=周一 … bit6=周日（0x7F = 每天）。</summary>
public sealed record TuyaFeederPlanItem(int Hour, int Minute, int Portion, int DaysMask)
{
    public string TimeText => $"{Hour:00}:{Minute:00}";
    public string DaysText => TuyaFeederPlan.DaysText(DaysMask);
    public string PortionText => $"{Portion} 份";
    public string Describe() => $"{DaysText} {TimeText} · {PortionText}";
}

/// <summary>
/// 涂鸦喂食器 meal_plan（Raw DP）解码 / 编码：每条计划固定 5 字节 ——
/// [启用][小时][分钟][份数][星期掩码]。
/// 星期掩码 bit0=周一 … bit6=周日（0x7F = 每天）；启用字节非 0 即生效
/// （不同批次固件这个字节是 0x7F / 0xFF，语义相同）。
/// 例：fwkAAgf/DAACAX8SAAIBfxUAAgE= → 周一~周三 09:00 2 份 + 周一 12:00 / 18:00 / 21:00 各 2 份。
/// </summary>
public static class TuyaFeederPlan
{
    private static readonly string[] DayNames = ["周一", "周二", "周三", "周四", "周五", "周六", "周日"];

    /// <summary>解码时认的启用字节；编码统一写回真机同一个值。</summary>
    private const byte EnabledByte = 0x7F;

    /// <summary>涂鸦公版喂食计划最多 10 条。</summary>
    public const int MaxEntries = 10;

    /// <summary>喂食计划份数上限（与面板的份数按钮一致，1–10 份）。</summary>
    public const int MaxPortions = 10;

    /// <summary>把原始 blob 解成结构化条目；格式不认识（长度不对 / 字段越界）时返回空列表。</summary>
    public static List<TuyaFeederPlanItem> ParseItems(string? rawBase64)
    {
        if (string.IsNullOrWhiteSpace(rawBase64)) return [];
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(rawBase64);
        }
        catch (FormatException)
        {
            return [];
        }

        var items = new List<TuyaFeederPlanItem>();
        for (var i = 0; i + 4 < bytes.Length; i += 5)
        {
            var enabled = bytes[i];
            int hour = bytes[i + 1], minute = bytes[i + 2], portion = bytes[i + 3], days = bytes[i + 4];
            // 越界的整条丢掉：宁可少显示一条，也不把错的时间点喂给宠物
            if (enabled == 0 || hour > 23 || minute > 59 || portion is < 1 or > 20 || (days & 0x80) != 0) continue;
            items.Add(new TuyaFeederPlanItem(hour, minute, portion, days & 0x7F));
        }
        return items;
    }

    /// <summary>解成「周一 周三 09:00 · 2 份」这样的行；格式不认识时返回空列表。</summary>
    public static List<string> Parse(string? rawBase64) =>
        ParseItems(rawBase64).Select(item => item.Describe()).ToList();

    /// <summary>
    /// 把编辑好的计划编回 meal_plan 原始 DP（base64）：每条 5 字节 [0x7F][时][分][份数][星期掩码]，
    /// 按时间升序写入；条数 / 字段越界直接抛 <see cref="ArgumentException"/>，不把错计划发出去。
    /// </summary>
    public static string Encode(IReadOnlyCollection<TuyaFeederPlanItem> items)
    {
        if (items.Count == 0) throw new ArgumentException("至少保留一条喂食计划", nameof(items));
        if (items.Count > MaxEntries) throw new ArgumentException($"喂食计划最多 {MaxEntries} 条", nameof(items));

        var bytes = new byte[items.Count * 5];
        var index = 0;
        foreach (var item in items.OrderBy(i => i.Hour).ThenBy(i => i.Minute).ThenBy(i => i.DaysMask))
        {
            if (item.Hour is < 0 or > 23) throw new ArgumentException("小时必须在 0–23 之间", nameof(items));
            if (item.Minute is < 0 or > 59) throw new ArgumentException("分钟必须在 0–59 之间", nameof(items));
            if (item.Portion is < 1 or > MaxPortions)
                throw new ArgumentException($"份数必须在 1–{MaxPortions} 之间", nameof(items));
            var days = item.DaysMask & 0x7F;
            if (days == 0) throw new ArgumentException("每条计划至少选一天", nameof(items));

            var offset = index * 5;
            bytes[offset] = EnabledByte;
            bytes[offset + 1] = (byte)item.Hour;
            bytes[offset + 2] = (byte)item.Minute;
            bytes[offset + 3] = (byte)item.Portion;
            bytes[offset + 4] = (byte)days;
            index++;
        }
        return Convert.ToBase64String(bytes);
    }

    public static string DaysText(int mask)
    {
        var picked = mask & 0x7F;
        if (picked == 0) return "未选日期";
        if (picked == 0x7F) return "每天";
        return string.Join(" ", DayNames.Where((_, i) => (picked & (1 << i)) != 0));
    }
}