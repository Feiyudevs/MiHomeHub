// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>timers.json 的落盘结构。</summary>
public sealed class TimerStoreData
{
    [JsonPropertyName("items")] public List<HomeTimer> Items { get; set; } = new();
}

/// <summary>
/// 本地定时 / 联动按账号持久化在 data\accounts\&lt;uid&gt;\timers.json；未登录时不读不写。
/// 文件只有几 KB，直接同步落盘（先写 .tmp 再替换，断电不会留半截 JSON）——
/// 定时任务丢一条就是「到点没动作」，这里不省这点写入开销。
///
/// 多个实例会共用同一份配置目录：所有改动都走 <see cref="Mutate"/> 在跨进程文件锁内
/// 「重新读盘 → 只改要改的那条 → 写回」，不能拿启动时的旧快照整份覆盖。
/// </summary>
public static class TimerStore
{
    /// <summary>测试用：临时把存储指到别的文件，避免动真实的 timers.json。</summary>
    internal static string? TestFilePath { get; set; }

    private static readonly string LegacyPath = Path.Combine(AppPaths.ConfigDir, "timers.json");

    /// <summary>备份 / 导入用的当前实际路径：登录态取账号目录，未登录回落到旧路径。</summary>
    public static string CurrentPath => !string.IsNullOrEmpty(TestFilePath)
        ? TestFilePath
        : AccountScopedData.HasAccount ? ScopedPath() : LegacyPath;

    private static string ScopedPath()
    {
        AccountScopedData.ClaimLegacyFile(LegacyPath, "timers.json");
        return Path.Combine(AccountScopedData.Dir, "timers.json");
    }

    /// <summary>当前实际写入路径；未登录且不是测试环境时返回空串，读写都当作没有数据。</summary>
    private static string FilePath
    {
        get
        {
            if (!string.IsNullOrEmpty(TestFilePath)) return TestFilePath;
            if (!AccountScopedData.HasAccount) return "";
            return ScopedPath();
        }
    }

    private static string LockPath => FilePath + ".lock";

    /// <summary>配置文件最近一次被写入的时刻；其他实例改了文件可以用它发现。</summary>
    public static DateTime GetLastWriteTimeUtc()
    {
        try
        {
            var path = FilePath;
            if (string.IsNullOrEmpty(path)) return DateTime.MinValue;
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        }
        catch
        {
            // 文件被占用或刚被替换：当作没变化，下一秒再查
            return DateTime.MinValue;
        }
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly object IOLock = new();

    public static List<HomeTimer> Load()
    {
        if (string.IsNullOrEmpty(FilePath)) return new List<HomeTimer>();
        lock (IOLock)
        {
            using var fileLock = AcquireFileLock();
            return LoadCore();
        }
    }

    private static List<HomeTimer> LoadCore()
    {
        try
        {
            var path = FilePath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return new List<HomeTimer>();
            var json = File.ReadAllText(path);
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
        if (string.IsNullOrEmpty(FilePath)) return;
        lock (IOLock)
        {
            using var fileLock = AcquireFileLock();
            SaveCore(items);
        }
    }

    /// <summary>
    /// 跨进程读-改-写：拿跨进程文件锁，重新读盘上最新内容，交给 mutate 改完再写回。
    /// mutate 返回 true 表示有改动需要写盘；返回写回后（或未改动时最新的）完整列表。
    /// 多个实例都只改自己动的那一条时，别人的改动不会被旧快照覆盖。
    /// </summary>
    public static List<HomeTimer> Mutate(Func<List<HomeTimer>, bool> mutate)
    {
        if (string.IsNullOrEmpty(FilePath)) return new List<HomeTimer>();
        lock (IOLock)
        {
            using var fileLock = AcquireFileLock();
            var items = LoadCore();
            if (mutate(items)) SaveCore(items);
            return items;
        }
    }

    private static FileStream? AcquireFileLock()
    {
        var path = FilePath;
        if (string.IsNullOrEmpty(path)) return null;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        }
        catch
        {
            // 目录建不出来交给后续读写报错；锁路径仍然可以尝试
        }

        for (var attempt = 0; attempt < 100; attempt++)
        {
            try
            {
                return new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                // 另一个实例正在读写，等一小会儿再试
                if (attempt == 99) return null;
                Thread.Sleep(10);
            }
            catch
            {
                // 锁文件建不出来（只读目录等）：不能因此卡死定时读写，退回无锁
                return null;
            }
        }
        return null;
    }

    private static void SaveCore(IEnumerable<HomeTimer> items)
    {
        try
        {
            var path = FilePath;
            if (string.IsNullOrEmpty(path)) return;
            var payload = JsonSerializer.Serialize(new TimerStoreData { Items = items.ToList() }, Options);
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, payload);
            File.Move(tmp, path, true);
        }
        catch
        {
            // 写入失败不影响本次运行，下次改动会再写
        }
    }
}