// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using MiHomeHub.Controls;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 卡片拖拽排序的落点：首页房间宫格、房间页设备列表、智能页的场景与自动化。
/// 落点怎么算、线画在哪一侧由 <see cref="CardDragSort"/> 统一给出，这里只把结果写回数据并落盘。
/// 排序永远只在被拖的那一份列表里换位，不跨房间、不跨分段搬卡片。
/// </summary>
public partial class MainViewModel : ICardReorderSink
{
    /// <summary>首页数据看板的分区 key：面板里的可见卡片按拖动结果换位，顺序写回 trendCardOrder。</summary>
    private const string TrendZone = "trend";

    /// <summary>房间页设备宫格的分区前缀：后面接房间名，和首页的房间宫格共用同一份顺序。</summary>
    private const string RoomZonePrefix = "room:";

    /// <summary>
    /// 房间页宫格的分区 key。「全部」也能拖：那份清单按房间分段排列，拖拽只在本房间那一段里生效，
    /// 不会把设备挪到别的房间去（换房间走左侧导航）。
    /// </summary>
    public string? RoomDragZone => RoomZonePrefix + _selectedRoom;

    public void CardReorder(object? zone, int from, int to, System.Collections.IList? source)
    {
        switch (zone)
        {
            // 首页数据看板：直接拖卡片，顺序写回 trendCardOrder（与编辑弹窗同一份）
            case TrendZone:
                MoveTrendCard(from, to);
                break;

            // 首页房间宫格：分区 key 就是那一组本身
            case DeviceGroup group:
                MoveDevice(group, from, to);
                break;

            // 智能页：场景 / 自动化两个分段各自排序
            case "scene" or "automation":
                MoveSceneCard((string)zone, from, to);
                break;

            // 房间页设备宫格：分区 key 是「room:房间名」，「room:全部」按房间分段各自排
            case string key when key.StartsWith(RoomZonePrefix, StringComparison.Ordinal):
                var room = key[RoomZonePrefix.Length..];
                if (string.Equals(room, "全部", StringComparison.Ordinal)) ReorderAllRoomCards(from, to);
                else ReorderRoomPageCards(room, from, to);
                break;
        }
    }

    /// <summary>
    /// 首页数据看板里换位：按面板当前铺出来的可见卡片序列换，换完按原槽位回填完整顺序，
    /// 隐藏的、开发中的卡片留在原位；编辑弹窗已建好的行序也一起对齐。
    /// </summary>
    private void MoveTrendCard(int from, int to)
    {
        var visible = TrendCardOrder.Where(TrendCardOnScreen).ToList();
        if (from < 0 || from >= visible.Count || to < 0 || to >= visible.Count || from == to) return;

        var moved = visible[from];
        visible.RemoveAt(from);
        visible.Insert(to, moved);

        var visibleSet = visible.ToHashSet(StringComparer.Ordinal);
        var queue = new Queue<string>(visible);
        var keys = new List<string>(TrendCardOrder.Count);
        foreach (var key in TrendCardOrder)
            keys.Add(visibleSet.Contains(key) ? queue.Dequeue() : key);

        AppSettingsStore.SetTrendCardOrder(keys);
        TrendCardOrder = keys;
        if (_trendCardOptionsBuilt) ApplyTrendCardOrderToOptions(keys);

        var name = TrendCardOptions.FirstOrDefault(o => o.Key == moved)?.Title ?? moved;
        Log($"「{name}」移到数据看板第 {to + 1} 位");
    }

    /// <summary>这张数据卡现在会不会铺在首页看板上：空气小卡按它自己的 IsOn（面板 IsVisible 绑的就是它），大卡按 CardShown。</summary>
    private bool TrendCardOnScreen(string key)
    {
        foreach (var air in AirCardItems)
            if (string.Equals(air.Key, key, StringComparison.Ordinal))
                return air.IsOn;
        return CardShown(key);
    }

    /// <summary>
    /// 「全部」清单里的换位：只在那张卡所属房间的那一段里生效，落点被夹回本段（拖到别家设备上也不会搬过去），
    /// 顺序照样写回那间房的 roomDeviceOrder，单房间列表与首页同一间房的宫格立刻对齐。
    /// </summary>
    private void ReorderAllRoomCards(int from, int to)
    {
        if (from < 0 || from >= Devices.Count || to < 0) return;

        var room = Devices[from].RoomName;
        var block = new List<int>(Devices.Count);
        for (var i = 0; i < Devices.Count; i++)
            if (string.Equals(Devices[i].RoomName, room, StringComparison.Ordinal))
                block.Add(i);
        if (block.Count < 2) return;

        to = Math.Clamp(to, block[0], block[^1]);
        if (to == from) return;

        Devices.Move(from, to);

        var keys = new List<string>(block.Count);
        foreach (var d in Devices)
            if (string.Equals(d.RoomName, room, StringComparison.Ordinal))
                keys.Add(d.CardKey);

        AppSettingsStore.SetRoomDeviceOrder(room, MergeRoomOrder(room, keys));
        if (HomeGroups.FirstOrDefault(g => string.Equals(g.Name, room, StringComparison.Ordinal)) is { } group)
            AlignOrder(group.Items, keys);

        Log($"{Devices[to].CardName} 移到「{room}」第 {keys.IndexOf(Devices[to].CardKey) + 1} 位");
    }

    /// <summary>
    /// 房间页（左侧导航选中某一间房）的设备宫格排序：换位、写回顺序，
    /// 首页同一间房的宫格立刻按新顺序对齐——两边看的是同一份 roomDeviceOrder。
    /// </summary>
    private void ReorderRoomPageCards(string room, int from, int to)
    {
        if (from < 0 || to < 0 || from >= Devices.Count || to >= Devices.Count || from == to) return;

        Devices.Move(from, to);
        var keys = Devices.Select(d => d.CardKey).ToList();
        AppSettingsStore.SetRoomDeviceOrder(room, MergeRoomOrder(room, keys));

        if (HomeGroups.FirstOrDefault(g => string.Equals(g.Name, room, StringComparison.Ordinal)) is { } group)
            AlignOrder(group.Items, keys);

        Log($"{Devices[to].CardName} 移到「{room}」第 {to + 1} 位");
    }

    /// <summary>
    /// 场景 / 自动化卡落点：两个分段各自排序，不互相搬。搜索筛选时宫格里只有一部分卡，
    /// 按「插在哪张卡前面」换算回完整列表的位置，没上屏的卡片位置不会被打乱。
    /// </summary>
    private void MoveSceneCard(string zone, int from, int to)
    {
        var automation = string.Equals(zone, "automation", StringComparison.Ordinal);
        var full = automation ? AutomationItems : SceneItems;
        var view = automation ? AutomationViewItems : SceneViewItems;
        if (from < 0 || from >= view.Count || from >= full.Count) return;

        var card = view[from];
        var at = full.IndexOf(card);
        if (at < 0) return;

        int target;
        if (view.Count == full.Count)
        {
            // 没有筛选：宫格顺序就是完整列表顺序，落点下标可以直接用
            target = Math.Clamp(to, 0, full.Count - 1);
            if (target == at) return;
            full.Move(at, target);
            view.Move(from, target);
        }
        else
        {
            // 有搜索词：落点换成「插到全量列表里的第几位」，先摘后插要扣掉自己那一位
            var boundary = to < view.Count ? view[to] : view[^1];
            var anchorIndex = full.IndexOf(boundary);
            if (anchorIndex < 0) return;
            target = anchorIndex;
            if (target > at) target--;
            target = Math.Clamp(target, 0, full.Count - 1);
            if (target == at) return;

            full.Move(at, target);
            ApplySceneFilter();
        }

        AppSettingsStore.SetSceneOrder(automation, MergeSceneOrder(automation, full));
        Log($"「{card.Name}」移到{AutomationCountTextOf(automation)}第 {target + 1} 位");
    }

    /// <summary>
    /// 顺序回写：当前家庭上屏的卡片按新顺序填回原槽位，别的家庭（或这次没上屏）的条目留在原位，
    /// 一次拖拽不会把别家的顺序抹掉。
    /// </summary>
    private static List<string> MergeSceneOrder(bool automation, IEnumerable<SceneCardItem> shown)
    {
        var keys = shown.Select(c => c.Scene.SceneId).ToList();
        var saved = AppSettingsStore.GetSceneOrder(automation);
        if (saved.Count == 0) return keys;

        var shownSet = new HashSet<string>(keys, StringComparer.Ordinal);
        var next = new List<string>(saved.Count + keys.Count);
        var i = 0;
        foreach (var key in saved)
        {
            if (shownSet.Contains(key) && i < keys.Count) next.Add(keys[i++]);
            else next.Add(key);
        }
        foreach (var key in keys)
            if (!next.Contains(key))
                next.Add(key);
        return next;
    }

    private static string AutomationCountTextOf(bool automation) => automation ? "自动化" : "场景";
}
