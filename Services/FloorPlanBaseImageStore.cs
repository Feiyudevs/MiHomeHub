// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace MiHomeHub.Services;

/// <summary>
/// 户型编辑器「最近一次选过的底图」持久化在 %APPDATA%\Feiyu\MiHomeHub\floorplan-base.json。
/// 新建 / 还没设自己底图的户型直接拿这张来描，不用每次都去选图。
/// </summary>
public static class FloorPlanBaseImageStore
{
    private static readonly string Dir = AppPaths.Dir;
    private static readonly string FilePath = Path.Combine(Dir, "floorplan-base.json");

    /// <summary>上次导入的底图绝对路径；没选过就是 null。</summary>
    public static string? LastPath { get; private set; }

    static FloorPlanBaseImageStore()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
                if (doc.RootElement.TryGetProperty("path", out var p))
                {
                    var path = p.GetString();
                    if (!string.IsNullOrWhiteSpace(path)) LastPath = path;
                }
            }

            // 第一次用这个功能：从已有方案里挑最近改过、底图还在的那张，省得用户再选一遍
            LastPath ??= FindFromSavedPlans();
        }
        catch
        {
            // 文件损坏就当没选过，不影响编辑器打开
        }
    }

    /// <summary>已有户型里最近用过的底图（按方案文件的修改时间倒序找第一个还在的）。</summary>
    private static string? FindFromSavedPlans()
    {
        try
        {
            var files = new List<string>();
            var plansDir = Path.Combine(Dir, "floorplans");
            if (Directory.Exists(plansDir)) files.AddRange(Directory.GetFiles(plansDir, "*.json"));
            var single = Path.Combine(Dir, "floorplan.json");
            if (File.Exists(single)) files.Add(single);

            foreach (var file in files.OrderByDescending(File.GetLastWriteTimeUtc))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                    if (!doc.RootElement.TryGetProperty("BaseImage", out var p)) continue;
                    var path = p.GetString();
                    if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) return path;
                }
                catch
                {
                    // 单个方案坏了不影响继续找下一个
                }
            }
        }
        catch
        {
            // 读目录失败就当没有
        }

        return null;
    }

    public static void Set(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        LastPath = path;
        var payload = JsonSerializer.Serialize(new { path });
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(Dir);
                File.WriteAllText(FilePath, payload);
            }
            catch
            {
                // 写入失败不影响本次运行
            }
        });
    }
}
