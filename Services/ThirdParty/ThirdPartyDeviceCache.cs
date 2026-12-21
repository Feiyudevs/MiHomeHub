// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MiHomeHub.Services;

namespace MiHomeHub.Services.ThirdParty;

/// <summary>
/// 第三方设备的本机缓存：上次局域网扫到 / 云端同步到的设备记在这里，
/// 下次启动先把卡片铺出来，后台扫描回来后再整体刷新。
/// 超过 <see cref="ExpireDays"/> 天没再见到的设备自动过期，避免早已删掉的设备一直挂在列表里。
/// </summary>
public static class ThirdPartyDeviceCache
{
    private const int FormatVersion = 1;
    private const int ExpireDays = 7;

    private static readonly string FilePath = Path.Combine(AppPaths.DataDir, "thirdparty-devices.json");

    private static readonly JsonSerializerOptions Json = new()
    {
        // Did 是算出来的只读属性，不落盘
        IgnoreReadOnlyProperties = true,
        WriteIndented = true,
    };

    /// <summary>缓存的一条设备：设备描述 + 最后一次真正被扫到 / 同步到的时间。</summary>
    public sealed class Entry
    {
        public ThirdPartyDevice Device { get; set; } = new() { Brand = "", Id = "" };
        public long LastSeenUnix { get; set; }
    }

    private sealed class Payload
    {
        public int Version { get; set; } = FormatVersion;
        public List<Entry> Devices { get; set; } = new();
    }

    public static List<Entry> Load()
    {
        try
        {
            var text = JsonFile.TryReadAllText(FilePath);
            if (string.IsNullOrWhiteSpace(text)) return new();
            var payload = JsonSerializer.Deserialize<Payload>(text, Json);
            if (payload?.Devices is not { Count: > 0 }) return new();
            var cutoff = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - ExpireDays * 86400L;
            return payload.Devices
                .Where(e => e.Device is { Brand.Length: > 0, Id.Length: > 0 } && e.LastSeenUnix >= cutoff)
                .ToList();
        }
        catch
        {
            // 缓存损坏就当作没有缓存，下次扫描会重新写一份
            return new();
        }
    }

    public static void Save(IReadOnlyList<Entry> entries)
    {
        try
        {
            var payload = new Payload { Devices = entries.ToList() };
            JsonFile.WriteAllText(FilePath, JsonSerializer.Serialize(payload, Json));
        }
        catch
        {
            // 缓存写不进去不影响本次运行，下次扫描再写
        }
    }
}