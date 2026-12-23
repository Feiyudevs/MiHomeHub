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
        var target = Path.Combine(AccountScopedData.Dir, "hotkeys.json");
        TryMigrateLegacy(target);
        return target;
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly object IOLock = new();
    private static readonly object MigrateLock = new();
    private static int _pendingVersion;

    /// <summary>
    /// 老版本把快捷键放在 config\hotkeys.json；升级到按账号存储后把它合并进当前账号文件。
    /// 不能像通用认领那样「目标已存在就删旧文件」：那会把老用户的自定义快捷键连同旧文件一起丢掉。
    /// 合并按 id 与组合键去重、当前账号已有的优先；合并成功后再把旧文件收进 backup 目录留底。
    /// </summary>
    private static void TryMigrateLegacy(string target)
    {
        if (!File.Exists(LegacyPath)) return;
        lock (MigrateLock)
        {
            if (!File.Exists(LegacyPath)) return;
            // 旧文件读不出来就原样保留，等下次启动再试，绝不直接删掉
            if (!TryRead(LegacyPath, out var legacy) || legacy == null) return;

            HotkeyStoreData? current = null;
            var targetExists = File.Exists(target);
            if (targetExists && !TryRead(target, out current))
            {
                // 目标文件损坏：先挪到 backup 留证，再用旧配置恢复
                PreserveBroken(target, "corrupt");
                current = null;
                targetExists = false;
            }

            var merged = MergeLegacy(current, legacy, targetExists);
            try
            {
                var dir = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                if (!targetExists || merged.Changed)
                    JsonFile.WriteAllText(target, JsonSerializer.Serialize(merged.Data, Options));
            }
            catch
            {
                // 写目标失败就保留旧文件，下次启动再迁移
                return;
            }

            ArchiveLegacy();
        }
    }

    /// <summary>
    /// 把旧配置并进当前账号配置：旧的自定义项排在前面，当前已有的 id / 组合键不重复加。
    /// 当前账号文件不存在时直接沿用旧配置（含总开关）。
    /// </summary>
    internal static (HotkeyStoreData Data, bool Changed) MergeLegacy(
        HotkeyStoreData? current, HotkeyStoreData legacy, bool targetExists)
    {
        var merged = current ?? new HotkeyStoreData();
        if (!targetExists) merged.Enabled = legacy.Enabled;

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var combos = new HashSet<(int Modifiers, int Key)>();
        foreach (var item in merged.Items)
        {
            if (!string.IsNullOrEmpty(item.Id)) ids.Add(item.Id);
            if (item.VirtualKey > 0) combos.Add((item.Modifiers, item.VirtualKey));
        }

        var added = new List<HotkeyBinding>();
        foreach (var item in legacy.Items)
        {
            if (IsUsable(item) && ids.Add(item.Id) && (item.VirtualKey <= 0 || combos.Add((item.Modifiers, item.VirtualKey))))
                added.Add(item);
        }

        if (added.Count > 0) merged.Items.InsertRange(0, added);
        return (merged, added.Count > 0);
    }

    private static bool IsUsable(HotkeyBinding binding)
        => !string.IsNullOrEmpty(binding.Id) && binding.VirtualKey > 0 && binding.Steps.Count > 0;

    /// <summary>合并完成后的旧文件挪进 backup 目录留底；挪不动就留着原文件，下次再试（合并是幂等的）。</summary>
    private static void ArchiveLegacy()
    {
        try
        {
            var backupDir = Path.Combine(AppPaths.Dir, "backup");
            Directory.CreateDirectory(backupDir);
            var dest = Path.Combine(backupDir, $"hotkeys-legacy-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            if (File.Exists(dest)) dest = Path.Combine(backupDir, $"hotkeys-legacy-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json");
            try
            {
                File.Move(LegacyPath, dest);
            }
            catch
            {
                File.Copy(LegacyPath, dest, overwrite: true);
                File.Delete(LegacyPath);
            }
        }
        catch
        {
            // 留底失败不影响已合并的数据，旧文件还在也只会被幂等跳过
        }
    }

    private static void PreserveBroken(string path, string reason)
    {
        try
        {
            if (!File.Exists(path)) return;
            var backupDir = Path.Combine(AppPaths.Dir, "backup");
            Directory.CreateDirectory(backupDir);
            var dest = Path.Combine(backupDir, $"hotkeys-{reason}-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            if (File.Exists(dest)) dest = Path.Combine(backupDir, $"hotkeys-{reason}-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json");
            try { File.Move(path, dest); }
            catch { File.Copy(path, dest, overwrite: true); }
        }
        catch
        {
            // 备份失败也不阻塞启动
        }
    }

    private static bool TryRead(string path, out HotkeyStoreData? data)
    {
        data = null;
        try
        {
            var json = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize<HotkeyStoreData>(json, Options);
            if (parsed == null) return false;
            parsed.Items ??= new List<HotkeyBinding>();
            foreach (var binding in parsed.Items) binding.NormalizeLegacySteps();
            // 没有 id 的脏数据直接丢弃：删除 / 启停都按 id 定位；没有步骤的绑定按下也没东西可做
            parsed.Items.RemoveAll(x => !IsUsable(x));
            data = parsed;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static HotkeyStoreData Load()
    {
        if (!AccountScopedData.HasAccount) return new HotkeyStoreData();
        try
        {
            var path = ScopedPath();
            if (!File.Exists(path)) return new HotkeyStoreData();
            if (TryRead(path, out var data) && data != null) return data;
            // 解析失败：先把坏文件挪去 backup，避免后面的保存把它悄悄盖掉；本次按空表启动
            PreserveBroken(path, "corrupt");
            RuntimeDiagnostics.Note("[hotkeys] 快捷键配置解析失败，已备份损坏文件");
            return new HotkeyStoreData();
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