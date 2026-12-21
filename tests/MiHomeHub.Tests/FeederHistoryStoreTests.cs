// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 喂食记录本机存档：涂鸦云只留近 7 天，超过 7 天的旧记录要靠这张表接住。
/// 这里钉住「重复刷新不重复、旧记录不被新一批冲掉、不同设备互不串」。
/// </summary>
public class FeederHistoryStoreTests
{
    [Fact]
    public void Merge_DedupesAndKeepsOlderRecords()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mihomehub-feeder-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var previous = FeederHistoryStore.OverridePath;
        try
        {
            FeederHistoryStore.OverridePath = Path.Combine(dir, "feeder.db");
            var t1 = new DateTime(2026, 12, 1, 9, 0, 0);
            var t2 = new DateTime(2026, 12, 21, 12, 0, 0);
            var t3 = new DateTime(2026, 12, 21, 18, 0, 0);

            FeederHistoryStore.Merge("tuya:dev1",
            [
                new FeederHistoryRecord(t1, 2, false),
                new FeederHistoryRecord(t2, 2, false),
            ]);
            // 刷新时云端只剩近 7 天：同一批里再来一条重复的 + 一条新的，旧记录还要留着
            FeederHistoryStore.Merge("tuya:dev1",
            [
                new FeederHistoryRecord(t2, 2, false),
                new FeederHistoryRecord(t3, 1, true),
            ]);
            // 另一台设备同时间同份数不能混进来
            FeederHistoryStore.Merge("tuya:dev2", [new FeederHistoryRecord(t2, 2, false)]);

            var all = FeederHistoryStore.ReadAll("tuya:dev1");
            Assert.Equal(3, all.Count);
            Assert.Equal(t3, all[0].Time);
            Assert.True(all[0].Manual);
            Assert.Equal(1, all[0].Portion);
            Assert.Equal(t2, all[1].Time);
            Assert.Equal(t1, all[2].Time);
            Assert.Single(FeederHistoryStore.ReadAll("tuya:dev2"));
        }
        finally
        {
            FeederHistoryStore.OverridePath = previous;
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { /* 临时目录清理失败不影响测试结论 */ }
        }
    }
}