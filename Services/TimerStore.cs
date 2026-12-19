// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>timers.json 的落盘结构。</summary>
public sealed class TimerStoreData
{
    [JsonPropertyName("items")] public List<HomeTimer> Items { get; set; } = new();
}

/// <summary>
/// 本机定时任务持久化在 %APPDATA%\Feiyu\MiHomeHub\timers.json。
/// 文件只有几 KB，直接同步落盘（先写 .tmp 再替换，断电不会留半截 JSON）——
/// 定时任务丢一条就是「到点没动作」，这里不省这点写入开销。
/// </summary>
public static class TimerStore
{
    private static readonly string FilePath = Path.Combine(AppPaths.ConfigDir, "timers.json");

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly object IOLock = new();

    public static List<HomeTimer> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new List<HomeTimer>();
            var json = File.ReadAllText(FilePath);
            var data = JsonSerializer.Deserialize<TimerStoreData>(json, Options);
            if (data?.Items == null) return new List<HomeTimer>();

            var list = new List<HomeTimer>();
            foreach (var item in data.Items)
            {
                if (item == null) continue;
                if (string.IsNullOrWhiteSpace(item.Id)) item.Id = Guid.NewGuid().ToString("N");
                item.Actions ??= new List<HomeTimerAction>();
                foreach (var action in item.Actions)
                {
                    if (action == null) continue;
                    action.Type = action.IsDelay ? HomeTimerAction.TypeDelay
                        : action.IsScene ? HomeTimerAction.TypeScene
                        : HomeTimerAction.TypeDevice;
                    action.DelaySeconds = Math.Clamp(action.DelaySeconds, 1, 24 * 3600);
                }
                // 没有有效动作的定时到点也没东西可做，直接丢弃脏数据
                item.Actions.RemoveAll(a => a == null || !a.IsUsable());
                item.CountdownSeconds = Math.Clamp(item.CountdownSeconds, 1, 30 * 24 * 3600);
                item.IntervalSeconds = Math.Clamp(item.IntervalSeconds, 1, 30 * 24 * 3600);
                list.Add(item);
            }
            return list;
        }
        catch
        {
            // 文件损坏时按空列表启动，不影响主要功能
            return new List<HomeTimer>();
        }
    }

    public static void Save(IEnumerable<HomeTimer> items)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new TimerStoreData { Items = items.ToList() }, Options);
            lock (IOLock)
            {
                Directory.CreateDirectory(AppPaths.ConfigDir);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, payload);
                File.Move(tmp, FilePath, true);
            }
        }
        catch
        {
            // 写入失败不影响本次运行，下次改动会再写
        }
    }
}
