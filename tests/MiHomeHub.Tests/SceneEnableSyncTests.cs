// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using MiHomeHub.Models;
using MiHomeHub.Services.Scenes;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 启停态对齐的节奏与合并：这几条规则错了不会抛异常，只会让开关自己跳回去，
/// 或者把用户刚点的状态覆盖掉。
/// </summary>
public class SceneEnableSyncTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 8, 0, 0, DateTimeKind.Utc);

    private static SceneEnableSync NewSync() => new(TimeSpan.FromSeconds(30));

    private static MijiaScene Scene(string id, bool enable = true) => new() { SceneId = id, Enable = enable };

    [Fact]
    public void NotLoggedIn_NeverRuns()
    {
        var sync = NewSync();
        Assert.False(sync.ShouldRun(loggedIn: false, 3, 1, force: true, Now));
    }

    [Fact]
    public void EmptyLists_Skip()
    {
        var sync = NewSync();
        Assert.False(sync.ShouldRun(true, 0, 0, force: true, Now));
    }

    [Fact]
    public void BeforeInterval_SkipsUnlessForced()
    {
        var sync = NewSync();
        sync.Begin();
        sync.Complete(Now);

        Assert.False(sync.ShouldRun(true, 3, 0, force: false, Now.AddSeconds(10)));
        Assert.True(sync.ShouldRun(true, 3, 0, force: true, Now.AddSeconds(10)));
        Assert.True(sync.ShouldRun(true, 3, 0, force: false, Now.AddSeconds(31)));
    }

    [Fact]
    public void InFlight_BlocksSecondPass()
    {
        var sync = NewSync();
        sync.Begin();

        Assert.False(sync.ShouldRun(true, 3, 0, force: true, Now));
    }

    [Fact]
    public void Abort_DoesNotAdvanceLastSync()
    {
        var sync = NewSync();
        sync.Begin();
        sync.Abort();

        Assert.Equal(DateTime.MinValue, sync.LastSyncUtc);
        Assert.True(sync.ShouldRun(true, 3, 0, force: false, Now));
    }

    [Fact]
    public void ApplyEnableMap_ChangesOnlyDifferingAndSkipsToggling()
    {
        var scenes = new List<MijiaScene> { Scene("s1", true), Scene("s2", true), Scene("s3", false) };
        var map = new Dictionary<string, bool>
        {
            ["s1"] = false,   // 要改
            ["s2"] = true,    // 本来就一致
            ["s3"] = true,    // 正在切换中 → 跳过
            ["s9"] = false,   // 本地没有这条
        };
        var toggling = new HashSet<string> { "s3" };

        var changed = SceneEnableSync.ApplyEnableMap(scenes, map, toggling);

        Assert.Equal(1, changed);
        Assert.False(scenes[0].Enable);
        Assert.True(scenes[1].Enable);
        Assert.False(scenes[2].Enable);
    }
}
