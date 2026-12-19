// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using MiHomeHub.Models;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 「小米室外摄像机电池版」套装的室内机（mwc10）与电池摄像机（mwc11）配对。
///
/// 这套设备里摄像机自己没有局域网地址：取流连的是室内机的 IP 和 did，并在源地址上
/// 带 subdid=&lt;摄像机 did&gt; 让室内机转发（见 go2rtc miss/client.go 的 subdid 支持）。
/// 米家设备列表里两者是各自独立的设备条目，靠家庭 / 房间 / 在线状态把它们配成一对。
/// </summary>
internal static class CameraHubRelay
{
    public const string ReceiverModelPrefix = "mxiang.camera.mwc10";
    public const string CameraModelPrefix = "mxiang.camera.mwc11";

    private static readonly object Gate = new();
    private static List<MijiaDevice> _pool = new();

    /// <summary>主程序加载 / 更新设备清单后登记一次：配对要从整份设备池里找室内机。</summary>
    public static void Register(IEnumerable<MijiaDevice> devices)
    {
        var list = devices.Where(d => !string.IsNullOrEmpty(d.Did)).ToList();
        lock (Gate) _pool = list;
    }

    /// <summary>给电池摄像机找它挂靠的室内机；找不到或有歧义时返回 null。</summary>
    public static MijiaDevice? ResolveHub(MijiaDevice camera)
    {
        if (camera.IsBatteryCameraHub || !camera.IsHubRelayedCamera || string.IsNullOrEmpty(camera.Did)) return null;

        List<MijiaDevice> pool;
        lock (Gate) pool = _pool;

        var hubs = pool
            .Where(d => d.IsBatteryCameraHub && !string.Equals(d.Did, camera.Did, StringComparison.Ordinal))
            .ToList();
        if (hubs.Count == 0) return null;
        // 只有一台室内机时，不管房间归属（米家的子摄像机常常不在任何房间里）直接用它
        if (hubs.Count == 1) return hubs[0];

        var scoped = hubs.Where(h => Same(h.HomeId, camera.HomeId)).ToList();
        if (scoped.Count == 0) return null;

        // 同一房间优先（未分配房间不算有效房间）
        if (IsRealRoom(camera.RoomName))
        {
            var sameRoom = scoped
                .Where(h => string.Equals(h.RoomName, camera.RoomName, StringComparison.Ordinal))
                .ToList();
            if (sameRoom.Count == 1) return sameRoom[0];
            if (sameRoom.Count > 1) scoped = sameRoom;
        }
        if (scoped.Count == 1) return scoped[0];

        // 多台室内机同屋时分不出归属就按在线状态再筛一次；还分不出就不猜，免得把别人的画面接错
        var online = scoped.Where(h => h.IsOnline).ToList();
        return online.Count == 1 ? online[0] : null;
    }

    private static bool Same(string? a, string? b) =>
        !string.IsNullOrEmpty(a) && string.Equals(a, b, StringComparison.Ordinal);

    private static bool IsRealRoom(string? room) =>
        !string.IsNullOrWhiteSpace(room) && room != "未分配房间" && room != "共享设备";
}