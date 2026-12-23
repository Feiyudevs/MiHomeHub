// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using MiHomeHub.Services;
using MiHomeHub.Services.ThirdParty;
using MiHomeHub.Services.ThirdParty.Ai;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 存储层回归：JsonFile 原子写（不留临时文件、覆盖旧内容），以及 AI 对话存档在 SQLite 里的增删查回。
/// 用临时库文件跑，不碰正式环境的数据。
/// </summary>
[Collection("AiDatabase")]
public class AiDatabaseStorageTests
{
    [Fact]
    public void JsonFile_WritesAtomicallyAndOverwrites()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mihomehub-jsonfile-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "nested", "data.json");
        try
        {
            Assert.True(JsonFile.TryWriteAllText(path, "{\"a\":1}"));
            Assert.Equal("{\"a\":1}", File.ReadAllText(path));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));

            JsonFile.WriteAllText(path, "{\"a\":2}");
            Assert.Equal("{\"a\":2}", File.ReadAllText(path));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AiChatStore_RoundTripsSessionsAndImagesInSqlite()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mihomehub-aiqa-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var previous = AiDatabase.OverridePath;
        AiDatabase.OverridePath = Path.Combine(dir, "ai.db");
        try
        {
            var session = new AiStoredSession
            {
                Id = "s-1",
                Kind = "chat",
                Title = "客厅现在多少度",
                UpdatedAt = new DateTime(2026, 12, 20, 10, 30, 0, DateTimeKind.Local),
                Messages =
                [
                    new AiStoredMessage { Kind = "user", Text = "客厅现在多少度" },
                    new AiStoredMessage { Kind = "assistant", Text = "26℃" },
                ],
            };

            Assert.True(AiChatStore.Save(session));
            var loaded = AiChatStore.Load();
            Assert.Single(loaded);
            Assert.Equal("s-1", loaded[0].Id);
            Assert.Equal("客厅现在多少度", loaded[0].Title);
            Assert.Equal(session.UpdatedAt, loaded[0].UpdatedAt);
            Assert.Equal(2, loaded[0].Messages.Count);
            Assert.Equal("26℃", loaded[0].Messages[1].Text);

            // 同一 id 再存一次是覆盖，不会冒出来两条
            session.Title = "改名了";
            Assert.True(AiChatStore.Save(session));
            Assert.Equal("改名了", AiChatStore.Load()[0].Title);

            var bytes = new byte[] { 1, 2, 3, 4 };
            var name = AiChatStore.SaveImage("s-1", bytes, "png");
            Assert.NotNull(name);
            Assert.True(AiChatStore.HasImage("s-1", name!));
            Assert.Equal(bytes, AiChatStore.LoadImage("s-1", name!));
            Assert.False(AiChatStore.HasImage("s-2", name!));

            AiChatStore.Delete("s-1");
            Assert.Empty(AiChatStore.Load());
            Assert.False(AiChatStore.HasImage("s-1", name!));
        }
        finally
        {
            AiDatabase.OverridePath = previous;
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ThirdPartyAiPanelStore_RoundTripsPlanInSqlite()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mihomehub-ai-panel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var previous = AiDatabase.OverridePath;
        AiDatabase.OverridePath = Path.Combine(dir, "ai.db");
        try
        {
            var sheet = new ThirdPartyProtocolSheet
            {
                Brand = "tuya",
                Category = "smart-curtain",
                Model = "tuya.curtain",
                Fields =
                [
                    new ThirdPartyFieldInfo
                    {
                        Key = "percent_control", Kind = "number", Writable = true,
                        Min = 0, Max = 100,
                    },
                ],
            };
            var key = ThirdPartyAiPanelKey.Of(sheet);
            var plan = new ThirdPartyAiPanelPlan
            {
                Title = "窗帘面板",
                Summary = "按真实功能点生成的控件",
                Items =
                [
                    new ThirdPartyAiPanelItem
                    {
                        Field = "percent_control", Label = "开合度", Group = "常用控制",
                        Widget = "slider", Unit = "%",
                    },
                ],
            };

            Assert.False(ThirdPartyAiPanelStore.TryLoad(key, out _));
            ThirdPartyAiPanelStore.Save(key, sheet, plan);

            Assert.True(ThirdPartyAiPanelStore.TryLoad(key, out var loaded));
            Assert.NotNull(loaded);
            Assert.Equal("窗帘面板", loaded!.Title);
            Assert.Equal("按真实功能点生成的控件", loaded.Summary);
            var item = Assert.Single(loaded.Items);
            Assert.Equal("percent_control", item.Field);
            Assert.Equal("开合度", item.Label);
            Assert.Equal("常用控制", item.Group);
            Assert.Equal("slider", item.Widget);
            Assert.Equal("%", item.Unit);

            Assert.False(ThirdPartyAiPanelStore.TryGetAppliedKey("midea:201", out _));
            ThirdPartyAiPanelStore.MarkApplied("midea:201", key);
            Assert.True(ThirdPartyAiPanelStore.TryGetAppliedKey("midea:201", out var appliedKey));
            Assert.Equal(key, appliedKey);

            ThirdPartyAiPanelStore.Clear();
            Assert.False(ThirdPartyAiPanelStore.TryLoad(key, out _));
            Assert.False(ThirdPartyAiPanelStore.TryGetAppliedKey("midea:201", out _));
        }
        finally
        {
            AiDatabase.OverridePath = previous;
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}