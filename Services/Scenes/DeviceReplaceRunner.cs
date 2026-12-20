// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services.Scenes;

/// <summary>场景报文里被引用到的一台设备（可能已经从账号里删掉了，只剩名字和型号）。</summary>
public sealed class DeviceReplaceRef
{
    public required string Did { get; init; }
    public string Name { get; set; } = "";
    public string Model { get; set; } = "";
    public int SceneCount { get; set; }
}

/// <summary>一次替换的结果：成功几条、失败原因、冲突项、以及备份文件位置（撤销要用）。</summary>
public sealed class DeviceReplaceReport
{
    public int Applied { get; set; }
    public List<string> AppliedSceneIds { get; } = new();
    public List<string> Failures { get; } = new();

    /// <summary>撤销时发现场景在替换后又被改过，跳过不覆盖。</summary>
    public List<string> Conflicts { get; } = new();

    /// <summary>不影响替换结果的提醒：读回校验没做完、场景已不存在等。</summary>
    public List<string> Notes { get; } = new();

    public string? BackupPath { get; set; }
    public bool HasFailures => Failures.Count > 0;
    public bool HasConflicts => Conflicts.Count > 0;
}

/// <summary>
/// 「替换设备」的落盘与执行：先把旧报文整份备份，再逐条走 AppSceneService/Edit 原样回传。
/// 串行提交，不并发——同一个账号下多条编辑同时打过去容易撞上云端限流。
/// 全部写完后重新拉一次场景做读回校验：旧 did 还在就算失败，交给上层决定是否自动回滚。
/// </summary>
public sealed class DeviceReplaceRunner
{
    private static readonly JsonSerializerOptions BackupJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly MijiaClient _client;

    public DeviceReplaceRunner(MijiaClient client) => _client = client;

    public static string BackupDirectory => Path.Combine(AppPaths.Dir, "device-replace");

    /// <summary>
    /// 汇总所有场景里出现过的设备：动作 did / 打包控制 filter_dids / 触发条件 extra_json.did。
    /// 返回的 SceneCount 是引用条数，用来给旧设备排序（引用多的排前面）。
    /// </summary>
    public static IReadOnlyList<DeviceReplaceRef> CollectReferences(IEnumerable<MijiaScene> scenes)
    {
        var map = new Dictionary<string, (DeviceReplaceRef Ref, HashSet<string> Scenes)>(StringComparer.Ordinal);

        void Add(string? did, string? name, string? model, string sceneId)
        {
            if (string.IsNullOrWhiteSpace(did)) return;
            if (!map.TryGetValue(did, out var entry))
            {
                entry = (new DeviceReplaceRef { Did = did }, new HashSet<string>(StringComparer.Ordinal));
                map[did] = entry;
            }
            if (string.IsNullOrEmpty(entry.Ref.Name) && !string.IsNullOrWhiteSpace(name)) entry.Ref.Name = name!;
            if (string.IsNullOrEmpty(entry.Ref.Model) && !string.IsNullOrWhiteSpace(model)) entry.Ref.Model = model!;
            entry.Scenes.Add(sceneId);
        }

        foreach (var scene in scenes)
        {
            if (string.IsNullOrEmpty(scene.SceneId)) continue;

            foreach (var action in scene.Actions)
            {
                Add(action.Payload?.Did, action.Payload?.DeviceName, action.Payload?.Model, scene.SceneId);
                foreach (var did in action.FilterDids) Add(did, null, null, scene.SceneId);
            }

            foreach (var trigger in scene.Triggers)
                Add(trigger.Extra?.Did, trigger.Extra?.DeviceName, trigger.Extra?.Model, scene.SceneId);

            if (scene.Condition?.Conditions is { } conditions)
                foreach (var condition in conditions)
                    Add(condition.Extra?.Did, condition.Extra?.DeviceName, condition.Extra?.Model, scene.SceneId);
        }

        foreach (var entry in map.Values)
            entry.Ref.SceneCount = entry.Scenes.Count;

        return map.Values
            .Select(v => v.Ref)
            .OrderByDescending(r => r.SceneCount)
            .ThenBy(r => r.Name, StringComparer.CurrentCulture)
            .ToList();
    }

    /// <summary>
    /// 备份后逐条保存，最后读回校验。
    /// 备份写失败就整批不改——没有退路的事情不做。
    /// </summary>
    public async Task<DeviceReplaceReport> ApplyAsync(
        DeviceReplaceMapping map,
        IReadOnlyList<SceneReplaceResult> plans,
        IProgress<(int Done, int Total, string Name)>? progress = null)
    {
        var report = new DeviceReplaceReport();
        var todo = plans.Where(p => p.ShouldApply).ToList();
        if (todo.Count == 0) return report;

        var (path, backup) = WriteBackup(map, todo);
        report.BackupPath = path;

        for (var i = 0; i < todo.Count; i++)
        {
            var plan = todo[i];
            progress?.Report((i, todo.Count, plan.Scene.Name));
            try
            {
                await _client.SaveSceneAsync(plan.Scene, body => DeviceReplaceEngine.ApplyInPlace(body, map));
                report.Applied++;
                report.AppliedSceneIds.Add(plan.Scene.SceneId);
            }
            catch (Exception ex)
            {
                report.Failures.Add($"{plan.Scene.Name}：{ex.Message}");
            }
        }

        progress?.Report((todo.Count, todo.Count, ""));

        // 读回校验：写成功不等于云端真的按我们想的存了。拉一次全集，逐条看旧 did 是否清干净。
        try
        {
            var latest = await _client.GetSceneBundleAsync();
            var byId = latest
                .Where(s => !string.IsNullOrEmpty(s.SceneId))
                .GroupBy(s => s.SceneId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            foreach (var entry in backup.Entries)
            {
                if (!report.AppliedSceneIds.Contains(entry.SceneId)) continue;

                if (!byId.TryGetValue(entry.SceneId, out var current))
                {
                    report.Failures.Add($"{entry.Name}：读回时场景已经不在了");
                    continue;
                }

                entry.AfterUpdateTime = current.UpdateTime;

                if (current.Raw != null && MentionsExactDid(current.Raw, map.OldDid))
                    report.Failures.Add($"{entry.Name}：读回后仍能看到旧设备，云端可能没按预期保存");
            }

            // 把读回时间写进备份，撤销时用它判断「替换后有没有人再改过」
            WriteBackupFile(path, backup);
        }
        catch (Exception ex)
        {
            // 只是没校验成，不代表写入失败：记一条提醒，不能因此把已成功的替换回滚掉
            report.Notes.Add($"读回校验没做完：{ex.Message}");
        }

        return report;
    }

    /// <summary>
    /// 撤销：把备份里的原始报文逐条原样提交回去。
    /// 如果某条场景在替换后又被改过（update_time 变了），不覆盖，记进 Conflicts 让用户自己决定。
    /// <paramref name="onlySceneIds"/> 不为空时只撤销这些场景（失败自动回滚用）。
    /// </summary>
    public async Task<DeviceReplaceReport> UndoAsync(string backupPath, IReadOnlyCollection<string>? onlySceneIds = null)
    {
        var report = new DeviceReplaceReport { BackupPath = backupPath };
        var backup = ReadBackup(backupPath);
        if (backup == null) throw new Exception("备份文件读不出来");

        Dictionary<string, MijiaScene>? current = null;
        if (backup.Entries.Any(e => !string.IsNullOrEmpty(e.AfterUpdateTime)))
        {
            try
            {
                current = (await _client.GetSceneBundleAsync())
                    .Where(s => !string.IsNullOrEmpty(s.SceneId))
                    .GroupBy(s => s.SceneId, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            }
            catch
            {
                // 拉不到最新场景就不做冲突判断，宁可照备份还原
                current = null;
            }
        }

        foreach (var entry in backup.Entries)
        {
            if (entry.Raw == null || string.IsNullOrEmpty(entry.SceneId)) continue;
            if (onlySceneIds != null && !onlySceneIds.Contains(entry.SceneId)) continue;

            if (current != null && !string.IsNullOrEmpty(entry.AfterUpdateTime))
            {
                if (!current.TryGetValue(entry.SceneId, out var now))
                {
                    report.Conflicts.Add($"{entry.Name}：场景已经被删掉了，跳过");
                    continue;
                }
                if (!string.Equals(now.UpdateTime, entry.AfterUpdateTime, StringComparison.Ordinal))
                {
                    report.Conflicts.Add($"{entry.Name}：替换后又被改过，撤销会覆盖这些改动，已跳过");
                    continue;
                }
            }

            var scene = new MijiaScene
            {
                SceneId = entry.SceneId,
                Name = entry.Name,
                HomeId = entry.HomeId,
                IsAutomation = entry.IsAutomation,
                Raw = entry.Raw
            };
            try
            {
                await _client.SaveSceneAsync(scene);
                report.Applied++;
                report.AppliedSceneIds.Add(entry.SceneId);
            }
            catch (Exception ex)
            {
                report.Failures.Add($"{entry.Name}：{ex.Message}");
            }
        }
        return report;
    }

    /// <summary>只替换本机引用时也要留一份记录，撤销才有入口；entries 为空。</summary>
    public static string CreateLocalBackup(DeviceReplaceMapping map)
        => WriteBackup(map, Array.Empty<SceneReplaceResult>()).Path;

    /// <summary>本机引用也换过时把改了哪些写进备份，撤销时只反这些。</summary>
    public static void MarkLocalApplied(string backupPath, IReadOnlyCollection<string> hotkeyIds,
                                        IReadOnlyCollection<string> desktopIds, IReadOnlyCollection<string> timerIds,
                                        bool prefsApplied)
    {
        try
        {
            var backup = ReadBackup(backupPath);
            if (backup == null) return;
            backup.LocalApplied = hotkeyIds.Count > 0 || desktopIds.Count > 0 || timerIds.Count > 0 || prefsApplied;
            backup.LocalHotkeyIds = hotkeyIds.ToList();
            backup.LocalDesktopIds = desktopIds.ToList();
            backup.LocalTimerIds = timerIds.ToList();
            backup.LocalPrefsApplied = prefsApplied;
            WriteBackupFile(backupPath, backup);
        }
        catch { /* 备份没写进去不阻断替换，撤销时按「无本机改动」处理 */ }
    }

    public static DeviceReplaceBackup? LoadBackup(string path) => ReadBackup(path);

    /// <summary>最近一次替换的备份；没有就返回 null。</summary>
    public static string? LatestBackupPath()
    {
        if (!Directory.Exists(BackupDirectory)) return null;
        return Directory.GetFiles(BackupDirectory, "*.json")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    private static (string Path, DeviceReplaceBackup Backup) WriteBackup(
        DeviceReplaceMapping map, IReadOnlyList<SceneReplaceResult> plans)
    {
        Directory.CreateDirectory(BackupDirectory);

        var backup = new DeviceReplaceBackup
        {
            CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            OldDid = map.OldDid,
            OldName = map.OldName,
            OldModel = map.OldModel,
            NewDid = map.NewDid,
            NewName = map.NewName,
            NewModel = map.NewModel,
            SameModel = map.IsIdentity
        };

        foreach (var plan in plans)
        {
            backup.Entries.Add(new DeviceReplaceBackupEntry
            {
                SceneId = plan.Scene.SceneId,
                Name = plan.Scene.Name,
                IsAutomation = plan.Scene.IsAutomation,
                HomeId = plan.Scene.HomeId,
                Raw = plan.Scene.Raw == null ? null : (JsonObject)plan.Scene.Raw.DeepClone()
            });
        }

        var path = Path.Combine(BackupDirectory, $"{DateTime.Now:yyyyMMdd-HHmmss}.json");
        WriteBackupFile(path, backup);
        Prune();
        return (path, backup);
    }

    private static void WriteBackupFile(string path, DeviceReplaceBackup backup)
        => JsonFile.WriteAllText(path, JsonSerializer.Serialize(backup, BackupJson));

    private static DeviceReplaceBackup? ReadBackup(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<DeviceReplaceBackup>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>报文里是否还有完整等于 <paramref name="did"/> 的字符串（子通道不算）。</summary>
    private static bool MentionsExactDid(JsonNode? node, string did)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var pair in obj)
                {
                    if (pair.Value is JsonValue v && v.TryGetValue<string>(out var text))
                    {
                        if (string.Equals(text, did, StringComparison.Ordinal)) return true;
                        continue;
                    }
                    if (MentionsExactDid(pair.Value, did)) return true;
                }
                return false;

            case JsonArray array:
                foreach (var item in array)
                {
                    if (item is JsonValue v && v.TryGetValue<string>(out var text))
                    {
                        if (string.Equals(text, did, StringComparison.Ordinal)) return true;
                        continue;
                    }
                    if (MentionsExactDid(item, did)) return true;
                }
                return false;

            default:
                return false;
        }
    }

    /// <summary>只留最近 10 份备份，免得数据目录越堆越大。</summary>
    private static void Prune()
    {
        try
        {
            var files = Directory.GetFiles(BackupDirectory, "*.json")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Skip(10)
                .ToList();
            foreach (var file in files) File.Delete(file);
        }
        catch { /* 旧备份删不掉就留着，只是目录大一点 */ }
    }
}
