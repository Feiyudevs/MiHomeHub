// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 设备列表本地缓存，落在 %APPDATA%\Feiyu\MiHomeHub\data 下。
/// 启动先读缓存秒开，联网成功后再写回；网络失败时继续用上次列表。
/// 多账号起按账号分文件（devices-&lt;uid&gt;.json）：切号后不会把上一个账号的设备当秒开数据铺出来。
/// </summary>
public static class DeviceCacheStore
{
    private static readonly string Dir = AppPaths.DataDir;

    /// <summary>单账号版本留下的缓存文件；首次读到时认领给当前账号。</summary>
    private static readonly string LegacyPath = Path.Combine(Dir, "devices.json");

    /// <summary>单账号缓存只认领一次，切换账号后不再把旧数据算到别人头上。</summary>
    private static bool _legacyImported;

    private static string FilePath
    {
        get
        {
            var uid = AccountStore.SafeUid(AccountStore.ActiveUid);
            return string.IsNullOrEmpty(uid) ? LegacyPath : Path.Combine(Dir, $"devices-{uid}.json");
        }
    }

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
            var path = FilePath;
            if (!File.Exists(path))
            {
                // 单账号版本留下的 devices.json：只认领给这个进程启动时的账号，
                // 复制一份到本账号的缓存文件后照常读；之后再换账号不会读到它
                if (_legacyImported || path == LegacyPath || !File.Exists(LegacyPath)) return null;
                _legacyImported = true;
                try { File.Copy(LegacyPath, path, overwrite: true); } catch { /* 复制失败就直接读旧文件，只是下次切号前仍可能被读到 */ }
                path = File.Exists(path) ? path : LegacyPath;
            }

            var text = File.ReadAllText(path);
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
            Directory.CreateDirectory(Dir);
            var payload = JsonSerializer.Serialize(new Payload { Devices = devices.ToList() }, Json);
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
