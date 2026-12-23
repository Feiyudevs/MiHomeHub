// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using MiHomeHub.FloorPlan;
using MiHomeHub.Services.FloorPlanAi;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// AI 生成任务的落盘与恢复：开始前复制原图并写任务文件，校验通过先记草稿再写方案；
/// 意外退出后下次启动能凭任务文件把方案找回来，请求中被打断的还能按原图续跑。
/// </summary>
public class FloorPlanAiJobTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mihomehub-ai-job-" + Guid.NewGuid().ToString("N"));
    private readonly FloorPlanJobStore _store;
    private readonly string _plansDir;
    private readonly string _sourceImage;

    public FloorPlanAiJobTests()
    {
        Directory.CreateDirectory(_root);
        _store = new FloorPlanJobStore(Path.Combine(_root, "job"));
        _plansDir = Path.Combine(_root, "plans");
        _sourceImage = Path.Combine(_root, "户型图.png");
        File.WriteAllBytes(_sourceImage, [0x89, 0x50, 0x4E, 0x47, 0x01, 0x02, 0x03]);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* 测试临时目录删不掉不拦用例收尾 */ }
    }

    private static string TwoRoomPlan() => """
    {
      "name": "两室一厅",
      "width": 10, "depth": 8, "wall_height": 2.7,
      "walls": [
        {"along_x": true, "at": 0, "from": 0, "to": 10, "thickness": 0.2, "openings": []},
        {"along_x": true, "at": 8, "from": 0, "to": 10, "thickness": 0.2, "openings": []},
        {"along_x": false, "at": 0, "from": 0, "to": 8, "thickness": 0.2, "openings": []},
        {"along_x": false, "at": 10, "from": 0, "to": 8, "thickness": 0.2, "openings": []}
      ],
      "rooms": [{"name": "客厅", "label_x": 5, "label_y": 4}]
    }
    """;

    [Fact]
    public void Begin_CopiesImageAndWritesRunningJob()
    {
        var job = _store.Begin(_sourceImage);

        Assert.Equal(FloorPlanJobStatus.Running, job.Status);
        Assert.True(File.Exists(job.ImagePath));
        Assert.Equal(File.ReadAllBytes(_sourceImage), File.ReadAllBytes(job.ImagePath));
        Assert.NotEqual(_sourceImage, job.ImagePath);   // 复制进任务目录，原图移走也不怕

        // 原图删掉后仍能读到任务与原图副本
        File.Delete(_sourceImage);
        var loaded = _store.Load();
        Assert.NotNull(loaded);
        Assert.Equal(job.ImagePath, loaded!.ImagePath);
        Assert.True(FloorPlanGenerator.CanResume(loaded));
    }

    [Fact]
    public void Clear_RemovesJobAndCopiedImage()
    {
        var job = _store.Begin(_sourceImage);
        _store.Clear();

        Assert.Null(_store.Load());
        Assert.False(File.Exists(job.ImagePath));
        Assert.False(File.Exists(_store.JobPath));
    }

    [Fact]
    public void RecoverCompleted_RebuildsPlanFromValidatedDraft()
    {
        var job = _store.Begin(_sourceImage);
        job.Status = FloorPlanJobStatus.Validated;
        job.ArgsJson = TwoRoomPlan();
        job.Attempts = 1;
        _store.Save(job);

        var recovered = FloorPlanGenerator.RecoverCompleted(_store, _plansDir);

        Assert.NotNull(recovered);
        Assert.True(recovered!.Ok, recovered.Error);
        Assert.NotNull(recovered.PlanPath);
        Assert.True(File.Exists(recovered.PlanPath));
        Assert.Contains("两室一厅", recovered.PlanName);
        Assert.StartsWith(Path.GetFullPath(_plansDir), Path.GetFullPath(recovered.PlanPath!));

        var saved = FloorPlanDocument.FromJson(File.ReadAllText(recovered.PlanPath!));
        Assert.Equal(recovered.PlanName, saved.Name);
        Assert.NotEmpty(saved.Walls);
        Assert.NotEmpty(saved.Rooms);

        var after = _store.Load();
        Assert.NotNull(after);
        Assert.Equal(FloorPlanJobStatus.Done, after!.Status);
        Assert.Equal(recovered.PlanPath, after.PlanPath);
        Assert.Equal(recovered.PlanName, after.PlanName);

        // 再恢复一次直接用已有方案文件，不会重复生成第二份
        var again = FloorPlanGenerator.RecoverCompleted(_store, _plansDir);
        Assert.NotNull(again);
        Assert.Equal(recovered.PlanPath, again!.PlanPath);
        Assert.Single(Directory.GetFiles(_plansDir, "*.json"));
    }

    [Fact]
    public void RecoverCompleted_ReusesExistingPlanFile()
    {
        var check = FloorPlanValidator.Validate(TwoRoomPlan());
        Assert.True(check.Ok, check.Error);
        Directory.CreateDirectory(_plansDir);
        var planPath = Path.Combine(_plansDir, "两室一厅.json");
        var doc = check.Draft!.ToDocument();
        doc.Name = "两室一厅";
        File.WriteAllText(planPath, doc.ToJson());

        var job = _store.Begin(_sourceImage);
        job.Status = FloorPlanJobStatus.Done;
        job.PlanName = "两室一厅";
        job.PlanPath = planPath;
        _store.Save(job);

        var recovered = FloorPlanGenerator.RecoverCompleted(_store, _plansDir);
        Assert.NotNull(recovered);
        Assert.True(recovered!.Ok);
        Assert.Equal(planPath, recovered.PlanPath);
        Assert.Equal("两室一厅", recovered.PlanName);
        Assert.Single(Directory.GetFiles(_plansDir, "*.json"));
    }

    [Fact]
    public void RecoverCompleted_ReturnsNullWhenInterruptedButCanResume()
    {
        _ = _store.Begin(_sourceImage);

        Assert.Null(FloorPlanGenerator.RecoverCompleted(_store, _plansDir));

        var job = _store.Load();
        Assert.NotNull(job);
        Assert.True(FloorPlanGenerator.CanResume(job));
        Assert.Empty(Directory.Exists(_plansDir) ? Directory.GetFiles(_plansDir) : []);
    }

    [Fact]
    public void RecoverCompleted_DiscardsBrokenDraft()
    {
        var job = _store.Begin(_sourceImage);
        job.ArgsJson = "{ 这不是合法 JSON";
        _store.Save(job);

        Assert.Null(FloorPlanGenerator.RecoverCompleted(_store, _plansDir));
        Assert.Null(_store.Load());   // 坏草稿直接清掉，免得每次启动都来问一遍
    }
}