using System;
using System.Collections.Generic;
using System.Linq;

namespace MiHomeHub.Services.ThirdParty.Tuya;

/// <summary>
/// 涂鸦喂食器 meal_plan（Raw DP）解码：每条计划固定 5 字节 ——
/// [启用][小时][分钟][份数][星期掩码]。
/// 星期掩码 bit0=周一 … bit6=周日（0x7F = 每天）；启用字节非 0 即生效
/// （不同批次固件这个字节是 0x7F / 0xFF，语义相同）。
/// 例：fwkAAgf/DAACAX8SAAIBfxUAAgE= → 周一~周三 09:00 2 份 + 周一 12:00 / 18:00 / 21:00 各 2 份。
/// </summary>
public static class TuyaFeederPlan
{
    private static readonly string[] DayNames = ["周一", "周二", "周三", "周四", "周五", "周六", "周日"];

    /// <summary>解成「周一 周三 09:00 · 2 份」这样的行；格式不认识（长度不对 / 字段越界）时返回空列表。</summary>
    public static List<string> Parse(string? rawBase64)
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

        var lines = new List<string>();
        for (var i = 0; i + 4 < bytes.Length; i += 5)
        {
            var enabled = bytes[i];
            int hour = bytes[i + 1], minute = bytes[i + 2], portion = bytes[i + 3], days = bytes[i + 4];
            // 越界的整条丢掉：宁可少显示一条，也不把错的时间点喂给宠物
            if (enabled == 0 || hour > 23 || minute > 59 || portion is < 1 or > 20 || (days & 0x80) != 0) continue;
            lines.Add($"{DaysText(days)} {hour:00}:{minute:00} · {portion} 份");
        }
        return lines;
    }

    private static string DaysText(int mask)
    {
        var picked = mask & 0x7F;
        if (picked == 0) return "未选日期";
        if (picked == 0x7F) return "每天";
        return string.Join(" ", DayNames.Where((_, i) => (picked & (1 << i)) != 0));
    }
}
