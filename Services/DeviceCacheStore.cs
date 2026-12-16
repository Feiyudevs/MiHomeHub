// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MiHomeHub.Models;
using MiHomeHub.Services.ThirdParty;

namespace MiHomeHub.Services;

/// <summary>
/// 设备列表本地缓存，落在 %APPDATA%\Feiyu\MiHomeHub\devices.json。
/// 启动先读缓存秒开，联网成功后再写回；网络失败时继续用上次列表。
/// </summary>
public static class DeviceCacheStore
{
    private static readonly string Dir = AppPaths.DataDir;
    private static readonly string FilePath = Path.Combine(Dir, "devices.json");

    private static readonly JsonSerializerOptions Json = new()
    {
        // 房间名由 homelist 反查后写入 MijiaDevice.RoomName，缓存要一并带上
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never
    };

    /// <summary>缓存格式版本：2 起带外层对象，1 是裸数组。</summary>
    private const int FormatVersion = 2;

    /// <summary>上次 <see cref="Load"/> 读到的是不是老格式裸数组。</summary>
    public static bool LastLoadWasLegacy { get; private set; }

    /// <summary>落盘形状。老版本直接写裸数组，没有版本号。</summary>
    private sealed class Payload
    {
        public int Version { get; set; } = FormatVersion;

        public List<MijiaDevice> Devices { get; set; } = new();
    }

    public static List<MijiaDevice>? Load()
    {
        LastLoadWasLegacy = false;
        try
        {
            if (!File.Exists(FilePath)) return null;
            var text = File.ReadAllText(FilePath);
            if (string.IsNullOrWhiteSpace(text)) return null;

            // 老格式：裸数组。里面的 isOn 是「上次启动、状态回读之前」写下的快照，
            // 而且每次启动都会在回读前被原样写回，所以永远是同一份旧状态——
            // 开屏灯先亮一下再灭就是它。交给调用方按未知处理。
            if (text.TrimStart().StartsWith('['))
            {
                LastLoadWasLegacy = true;
                var legacy = JsonSerializer.Deserialize<List<MijiaDevice>>(text, Json);
                return legacy is { Count: > 0 } ? legacy : null;
            }

            var payload = JsonSerializer.Deserialize<Payload>(text, Json);
            return payload?.Devices is { Count: > 0 } devices ? devices : null;
        }
        catch
        {
            // 文件损坏时当作没有缓存
            return null;
        }
    }

    public static void Save(IReadOnlyList<MijiaDevice> devices)
    {
        if (devices.Count == 0) return;
        // 临时登录（仅本次生效）：设备名与房间名也不落盘
        if (!MijiaAuth.PersistToDisk) return;
        try
        {
            // 第三方设备不进缓存：它们靠每次启动的局域网扫描重建，
            // 落盘只会让缓存里多一批「上次离线」的假设备
            var persistent = devices.Where(d => !ThirdPartyHub.Instance.Handles(d.Did)).ToList();
            if (persistent.Count == 0) return;
            Directory.CreateDirectory(Dir);
            var payload = JsonSerializer.Serialize(new Payload { Devices = persistent }, Json);
            File.WriteAllText(FilePath, payload);
        }
        catch
        {
            // 写入失败不影响本次运行
        }
    }

    /// <summary>删除本地设备缓存；退出登录后不能再把上个账号的列表当秒开数据。</summary>
    public static void Clear()
    {
        try
        {
            if (File.Exists(FilePath)) File.Delete(FilePath);
        }
        catch
        {
            // 删除失败则下次 Load 仍会读到旧数据，但不阻塞退出流程
        }
    }
}
