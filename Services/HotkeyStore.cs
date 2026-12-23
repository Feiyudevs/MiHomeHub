// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>hotkeys.json 的落盘结构：总开关 + 绑定列表。</summary>
public sealed class HotkeyStoreData
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("items")] public List<HotkeyBinding> Items { get; set; } = new();
}

/// <summary>
/// 全局快捷键按账号持久化在 data\accounts\&lt;uid&gt;\hotkeys.json；未登录时不读不写。
/// 写盘仍在后台线程；退出登录前会中止未落盘的旧快照，避免把已删除的账号文件又写回来。
/// </summary>
public static class HotkeyStore
{
    private static readonly string LegacyPath = Path.Combine(AppPaths.ConfigDir, "hotkeys.json");

    /// <summary>备份 / 导入用的当前实际路径：登录态取账号目录，未登录回落到旧路径（导入后再登录会被认领）。</summary>
    public static string CurrentPath => AccountScopedData.HasAccount
        ? ScopedPath()
        : LegacyPath;

    private static string ScopedPath()
    {
        AccountScopedData.ClaimLegacyFile(LegacyPath, "hotkeys.json");
        return Path.Combine(AccountScopedData.Dir, "hotkeys.json");
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly object IOLock = new();
    private static int _pendingVersion;

    public static HotkeyStoreData Load()
    {
        if (!AccountScopedData.HasAccount) return new HotkeyStoreData();
        try
        {
            var path = ScopedPath();
            if (!File.Exists(path)) return new HotkeyStoreData();
            var json = File.ReadAllText(path);
            var data = JsonSerializer.Deserialize<HotkeyStoreData>(json, Options);
            if (data == null) return new HotkeyStoreData();
            data.Items ??= new List<HotkeyBinding>();
            foreach (var binding in data.Items) binding.NormalizeLegacySteps();
            // 没有 id 的脏数据直接丢弃：删除 / 启停都按 id 定位；没有步骤的绑定按下也没东西可做
            data.Items.RemoveAll(x => string.IsNullOrEmpty(x.Id) || x.VirtualKey <= 0 || x.Steps.Count == 0);
            return data;
        }
        catch
        {
            // 文件损坏时按「全空 + 默认启用」，不影响启动
            return new HotkeyStoreData();
        }
    }

    public static void Save(bool enabled, IEnumerable<HotkeyBinding> items)
    {
        if (!AccountScopedData.HasAccount) return;
        var path = ScopedPath();
        var snapshot = new HotkeyStoreData { Enabled = enabled, Items = new List<HotkeyBinding>(items) };
        var payload = JsonSerializer.Serialize(snapshot, Options);
        var version = Interlocked.Increment(ref _pendingVersion);

        _ = Task.Run(() =>
        {
            try
            {
                lock (IOLock)
                {
                    // 排队期间又改过一次：本次结果已过期，直接放弃，让后一次落盘
                    if (version != Volatile.Read(ref _pendingVersion)) return;
                    JsonFile.WriteAllText(path, payload);
                }
            }
            catch
            {
                // 写入失败不影响本次运行，下次改动会再写
            }
        });
    }

    /// <summary>
    /// 退出登录删除账号目录前调用：让排队中的旧快照全部作废，并等正在写的那份落完，
    /// 这样删完目录后不会又被一笔迟到的写入重建出来。
    /// </summary>
    public static void AbortPendingWrites()
    {
        Interlocked.Increment(ref _pendingVersion);
        lock (IOLock)
        {
            // 等正在进行的写入退出
        }
    }
}