// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MiHomeHub.Services;

/// <summary>
/// 房间归属只读自检（--room-verify）：一个家庭一个家庭地对账
/// 「设备列表拿到多少台 / 房间表里有多少个 did / 多少台在房间表里查不到」。
/// 设备列表被分页截断、房间表被 300 配额砍尾，只有这三组数摆在一起才分得清是哪一层少的。
///
/// 用法：MiHomeHub.exe --room-verify
/// 输出：%APPDATA%\Feiyu\MiHomeHub\room-verify\summary.txt
/// </summary>
internal static class RoomVerifyProbe
{
    private static readonly StringBuilder Sb = new();

    private static void W(string s)
    {
        Console.WriteLine(s);
        Sb.AppendLine(s);
    }

    public static async Task RunAsync()
    {
        var dir = Path.Combine(AppPaths.DiagnosticsDir, "room-verify");
        Directory.CreateDirectory(dir);
        Sb.Clear();

        W($"MiHomeHub 房间归属自检  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");

        var auth = MijiaAuth.LoadOrEmpty();
        if (string.IsNullOrEmpty(auth.Auth.ServiceToken)) { W("!! 没有登录态"); Finish(dir); return; }
        if (!auth.HasValidAuth() && !await auth.RefreshServiceTokenAsync())
        { W($"!! 续期失败：{auth.LastRefreshError ?? "未知"}"); Finish(dir); return; }

        var client = new MijiaClient(auth);
        var homes = await client.GetHomesAsync(forceRefresh: true);
        if (homes.Count == 0) { W("!! 没有家庭"); Finish(dir); return; }

        var totalDevices = 0;
        var totalRoomDids = 0;
        var unassignedAll = new List<string>();

        foreach (var home in homes)
        {
            var devices = await client.GetDevicesAsync(home);
            var roomDids = home.Rooms.SelectMany(r => r.Dids).Distinct(StringComparer.Ordinal).ToList();
            var missing = devices
                .Where(d => string.IsNullOrEmpty(d.RoomName) || d.RoomName == "未分配房间")
                .ToList();

            W("");
            W($"家庭：{home.Name} id={home.Id}");
            W($"  房间 {home.Rooms.Count} 个，房间表 did {roomDids.Count} 个");
            // 逐个房间列出 did 数与灯组 did：灯组到底归在哪间房、是不是按成员推的，一眼对上
            foreach (var room in home.Rooms)
            {
                var groups = room.Dids.Where(x => x.StartsWith("group.", StringComparison.OrdinalIgnoreCase)).ToList();
                W($"    [{room.Name}] did={room.Dids.Count} 灯组={string.Join(",", groups)}");
            }
            W($"  设备列表 {devices.Count} 台，其中未分配房间 {missing.Count} 台");
            // 灯组最终落在哪间房：核对 AssignRooms 是取了组自己的房间还是按成员推的
            foreach (var g in devices.Where(d => d.IsGroup))
                W($"    灯组最终房间：{g.Name} → {g.RoomName}（成员 {string.Join(",", g.GroupMembers)}）");

            foreach (var d in missing)
                unassignedAll.Add($"{home.Name}\t{d.Did}\t{d.Model}\t{d.Name}");

            // 房间表里有、设备列表里没有：说明设备列表本身还在丢（分页没翻全或被过滤）
            var deviceDids = devices.Select(d => d.Did).ToHashSet(StringComparer.Ordinal);
            var roomOnly = roomDids.Where(d => !deviceDids.Contains(d)).ToList();
            if (roomOnly.Count > 0)
                W($"  !! 房间表有 {roomOnly.Count} 个 did 不在设备列表里（设备列表可能没拉全）：" +
                  string.Join(", ", roomOnly.Take(10)) + (roomOnly.Count > 10 ? " …" : ""));

            totalDevices += devices.Count;
            totalRoomDids += roomDids.Count;
        }

        W("");
        W($"合计：设备 {totalDevices} 台，房间表 did {totalRoomDids} 个，未分配房间 {unassignedAll.Count} 台");
        if (unassignedAll.Count > 0)
        {
            W("未分配房间的设备（家庭 / did / model / 名称）：");
            foreach (var line in unassignedAll.Take(80)) W("  " + line);
            if (unassignedAll.Count > 80) W($"  …另外 {unassignedAll.Count - 80} 台未列出");
        }
        W("");
        W("提示：共享设备与个人蓝牙设备本来就不在家庭房间表里，显示「未分配房间」是正常的；");
        W("      这里只看家庭自有设备有没有被截断漏掉。");

        Finish(dir);
    }

    private static void Finish(string dir)
    {
        // 存储整理可能在跑探针期间把刚建的空目录清掉，落盘前再补一次
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "summary.txt"), Sb.ToString());
    }
}
