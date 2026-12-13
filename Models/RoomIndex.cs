// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

namespace MiHomeHub.Models;

/// <summary>
/// 侧栏房间清单：以米家房间表为底，再并上上屏卡片实际用到的房间。
/// 只按卡片房间反推会漏掉「厨房」这种整间只有一台设备、而那台设备又被并进别的卡片
/// （多键开关的一路、灯组成员）的房间——米家 App 里有这间房，软件里整行都不见了。
/// </summary>
public static class RoomIndex
{
    /// <summary>
    /// 生成房间名列表：
    /// 1) 米家房间表的房间全部保留（没上屏设备也留，和官方房间列表一致）；
    /// 2) 卡片上的房间补在后面（本机手动归位、共享设备这类云端房间表里没有的）；
    /// 3) 有设备的房间按设备数排前面，同数量时保持米家房间表的顺序；
    /// 4) 用户拖过的顺序优先，新出现的房间仍按上面的规则排在后面。
    /// </summary>
    public static List<string> Build(
        IEnumerable<string>? cloudRooms,
        IEnumerable<string> cardRooms,
        IReadOnlyList<string>? savedOrder)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var fromCards = new List<string>();
        foreach (var raw in cardRooms)
        {
            var name = raw?.Trim() ?? "";
            if (name.Length == 0) continue;
            counts[name] = counts.GetValueOrDefault(name) + 1;
            if (!fromCards.Contains(name)) fromCards.Add(name);
        }

        var names = new List<string>();
        if (cloudRooms != null)
        {
            foreach (var raw in cloudRooms)
            {
                var name = raw?.Trim() ?? "";
                // 「全部」是侧栏固定的伪房间，真叫这个名字的房间也只能让位
                if (name.Length == 0 || name == "全部") continue;
                if (!names.Contains(name)) names.Add(name);
            }
        }
        foreach (var name in fromCards)
            if (name != "全部" && !names.Contains(name)) names.Add(name);

        // OrderByDescending 是稳定排序：设备数一样时仍按米家房间表 / 卡片出现的先后
        names = names.OrderByDescending(n => counts.GetValueOrDefault(n)).ToList();

        if (savedOrder is { Count: > 0 })
        {
            var rank = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < savedOrder.Count; i++)
                if (!rank.ContainsKey(savedOrder[i])) rank[savedOrder[i]] = i;
            names = names.OrderBy(n => rank.TryGetValue(n, out var r) ? r : int.MaxValue).ToList();
        }
        return names;
    }
}
