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
/// 设备列表本地缓存，落在 %APPDATA%\Feiyu\MiHomeHub\data 下。
/// 启动先读缓存秒开，联网成功后再写回；网络失败时继续用上次列表。
/// 只缓存设备本身（名称 / 房间 / 型号等），开关状态不参与序列化：启动一律按关显示，等状态回读再点亮。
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

    /// <summary>落盘形状。老版本直接写裸数组，没有版本号。</summary>
    private sealed class Payload
    {
        public int Version { get; set; } = FormatVersion;

        public List<MijiaDevice> Devices { get; set; } = new();
    }

    public static List<MijiaDevice>? Load()
    {
        try
        {
            var path = FilePath;
            if (!File.Exists(path))
            {
                // 单账号版本留下的 devices.json：只认领给这个进程启动时的账号，
                // 复制一份到本账号的缓存文件后照常读；之后再换账号不会读到它
                if (_legacyImported || path == LegacyPath || !File.Exists(LegacyPath)) return null;
                _legacyImported = true;
                try
                {
                    File.Copy(LegacyPath, path, overwrite: true);
                    // 认领完就删旧文件，否则下次启动切到别的账号还会被再认领一次
                    try { File.Delete(LegacyPath); } catch { /* 删不掉时本进程内已经挡住重复认领 */ }
                }
                catch { /* 复制失败就直接读旧文件，只是下次切号前仍可能被读到 */ }
                path = File.Exists(path) ? path : LegacyPath;
            }

            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text)) return null;

            // 老格式：裸数组。里面即使带着 isOn 也会被忽略（开关状态不参与反序列化），
            // 设备列表照常可用；开关按关显示，等状态回读再点亮。
            if (text.TrimStart().StartsWith('['))
            {
                var legacy = JsonSerializer.Deserialize<List<MijiaDevice>>(text, Json);
                if (legacy is not { Count: > 0 }) return null;
                // 旧版本缓存里可能混进过第三方投影（品类 / 名称 / 离线状态都是当时那份的），
                // 一律剔掉让第三方自己按当次扫描重建
                var cleaned = legacy.Where(d => !ThirdPartyHub.Instance.Handles(d.Did)).ToList();
                return cleaned.Count > 0 ? cleaned : null;
            }

            var payload = JsonSerializer.Deserialize<Payload>(text, Json);
            if (payload?.Devices is not { Count: > 0 } devices) return null;
            var clean = devices.Where(d => !ThirdPartyHub.Instance.Handles(d.Did)).ToList();
            return clean.Count > 0 ? clean : null;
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
            var payload = JsonSerializer.Serialize(new Payload { Devices = persistent }, Json);
            JsonFile.WriteAllText(FilePath, payload);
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
            var path = FilePath;
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(LegacyPath)) File.Delete(LegacyPath);
        }
        catch
        {
            // 删除失败则下次 Load 仍会读到旧数据，但不阻塞退出流程
        }
    }
}
