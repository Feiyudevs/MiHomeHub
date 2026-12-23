// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Text.Json;

namespace MiHomeHub.Services.FloorPlanAi;

/// <summary>任务状态：running = 请求中；validated = 模型结果已通过校验；done = 方案文件已落盘。</summary>
public static class FloorPlanJobStatus
{
    public const string Running = "running";
    public const string Validated = "validated";
    public const string Done = "done";
}

/// <summary>一次还没被取走的 AI 生成任务：开始前落盘，中途退出 / 重启后靠它把结果找回来。</summary>
public sealed class FloorPlanAiJob
{
    /// <summary>复制进任务目录的那张户型图（用户原图移走 / 删掉也能恢复）。</summary>
    public string ImagePath { get; set; } = "";
    public string Status { get; set; } = FloorPlanJobStatus.Running;

    /// <summary>模型返回且通过校验的 generate_floorplan 参数（方案文件没来得及写时靠它补存）。</summary>
    public string? ArgsJson { get; set; }

    public string? PlanName { get; set; }
    public string? PlanPath { get; set; }
    public int Attempts { get; set; }
    public string CreatedAt { get; set; } = "";
}

/// <summary>
/// AI 生成任务的落盘目录：默认在数据目录的 floorplan-ai\ 下（不放进 floorplans\，
/// 免得被方案列表当成一个新方案列出来）。写入统一先写临时文件再改名，不留半截 JSON。
/// </summary>
public sealed class FloorPlanJobStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string? _fixedDir;

    /// <summary>默认位置：当前账号目录下 accounts\&lt;uid&gt;\floorplan-ai\job.json。</summary>
    public static FloorPlanJobStore Default { get; } = new();

    public FloorPlanJobStore() { }

    public FloorPlanJobStore(string dir) => _fixedDir = dir;

    public string Dir
    {
        get
        {
            if (_fixedDir is not null) return _fixedDir;
            AccountScopedData.ClaimLegacyFloorPlan();
            return Path.Combine(AccountScopedData.Dir, "floorplan-ai");
        }
    }

    public string JobPath => Path.Combine(Dir, "job.json");

    public FloorPlanAiJob? Load()
    {
        try
        {
            if (!File.Exists(JobPath)) return null;
            return JsonSerializer.Deserialize<FloorPlanAiJob>(File.ReadAllText(JobPath), JsonOpts);
        }
        catch
        {
            /* 坏文件当作没有任务，免得恢复流程每次启动都卡在这里 */
            return null;
        }
    }

    public void Save(FloorPlanAiJob job)
    {
        Directory.CreateDirectory(Dir);
        var tmp = JobPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(job, JsonOpts));
        File.Move(tmp, JobPath, overwrite: true);
    }

    /// <summary>开始一次生成：把选的图复制进任务目录，并落一份 running 任务。</summary>
    public FloorPlanAiJob Begin(string sourceImagePath, int attempts = 0)
    {
        Directory.CreateDirectory(Dir);
        var ext = Path.GetExtension(sourceImagePath).ToLowerInvariant();
        if (string.IsNullOrEmpty(ext)) ext = ".png";
        var dest = Path.Combine(Dir, "source" + ext);
        if (!string.Equals(Path.GetFullPath(sourceImagePath), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
            File.Copy(sourceImagePath, dest, overwrite: true);
        // 清掉上次留下的别的后缀原图
        foreach (var file in Directory.GetFiles(Dir, "source.*"))
        {
            if (!string.Equals(Path.GetFullPath(file), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(file); }
                catch { /* 旧缓存图删不掉不影响本次生成 */ }
            }
        }
        var job = new FloorPlanAiJob
        {
            ImagePath = dest,
            Status = FloorPlanJobStatus.Running,
            Attempts = attempts,
            CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
        };
        Save(job);
        return job;
    }

    /// <summary>清掉任务与复制的原图（成功载入方案后 / 用户忽略恢复提示时调用）。</summary>
    public void Clear()
    {
        try { if (File.Exists(JobPath)) File.Delete(JobPath); }
        catch { /* 删不掉只是多留一份恢复提示 */ }
        try { if (File.Exists(JobPath + ".tmp")) File.Delete(JobPath + ".tmp"); }
        catch { /* 临时文件残留无害 */ }
        try
        {
            if (!Directory.Exists(Dir)) return;
            foreach (var file in Directory.GetFiles(Dir, "source.*"))
            {
                try { File.Delete(file); }
                catch { /* 原图缓存删不掉不影响流程 */ }
            }
        }
        catch { /* 目录读不了就留着，下次生成会覆盖 */ }
    }
}