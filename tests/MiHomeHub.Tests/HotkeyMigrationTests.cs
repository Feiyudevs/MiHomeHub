// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using MiHomeHub.Models;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 快捷键改按账号存储后的老配置迁移：老用户 config\hotkeys.json 里的自定义绑定必须并进当前账号，
/// 不能因为账号文件已存在（只剩内置卡）就把旧文件删掉。
/// </summary>
public class HotkeyMigrationTests
{
    private static HotkeyBinding Binding(string id, string title, int modifiers, int key) => new()
    {
        Id = id,
        Title = title,
        Modifiers = modifiers,
        VirtualKey = key,
        Steps = new List<HotkeyStep>
        {
            new() { Type = HotkeyTargetType.Device, Kind = HotkeyActionKind.ToggleDevice, Id = "did-" + id, Name = title },
        },
    };

    [Fact]
    public void MergeLegacy_LegacyItemsAreKeptWhenAccountFileMissing()
    {
        var legacy = new HotkeyStoreData
        {
            Enabled = false,
            Items = { Binding("c1", "暖脚插座", 1, 219), Binding("b1", "主界面", 7, 77) },
        };

        var (data, changed) = HotkeyStore.MergeLegacy(null, legacy, targetExists: false);

        Assert.True(changed);
        Assert.False(data.Enabled);
        Assert.Equal(new[] { "c1", "b1" }, data.Items.ConvertAll(x => x.Id));
    }

    [Fact]
    public void MergeLegacy_CustomItemsArePrependedToExistingBuiltins()
    {
        var current = new HotkeyStoreData
        {
            Enabled = true,
            Items = { Binding("builtin:system-main-window", "主界面", 7, 77) },
        };
        var legacy = new HotkeyStoreData
        {
            Enabled = true,
            Items =
            {
                Binding("c1", "暖脚插座", 1, 219),
                Binding("builtin:system-main-window", "主界面", 7, 77),
            },
        };

        var (data, changed) = HotkeyStore.MergeLegacy(current, legacy, targetExists: true);

        Assert.True(changed);
        Assert.Equal(new[] { "c1", "builtin:system-main-window" }, data.Items.ConvertAll(x => x.Id));
        Assert.Equal("暖脚插座", data.Items[0].Title);
    }

    [Fact]
    public void MergeLegacy_DuplicateComboOrIdIsSkipped()
    {
        var current = new HotkeyStoreData
        {
            Items = { Binding("c-existing", "书房吸顶灯", 1, 221) },
        };
        var legacy = new HotkeyStoreData
        {
            Items =
            {
                Binding("c-existing", "旧名", 1, 221),
                Binding("c-other", "同组合键", 1, 221),
                Binding("c-new", "书房空调", 1, 220),
            },
        };

        var (data, changed) = HotkeyStore.MergeLegacy(current, legacy, targetExists: true);

        Assert.True(changed);
        Assert.Equal(2, data.Items.Count);
        Assert.Equal(new[] { "c-new", "c-existing" }, data.Items.ConvertAll(x => x.Id));
        Assert.Equal("书房吸顶灯", data.Items[1].Title);
    }

    [Fact]
    public void MergeLegacy_NothingNew_ReportsUnchanged()
    {
        var current = new HotkeyStoreData { Items = { Binding("c1", "暖脚插座", 1, 219) } };
        var legacy = new HotkeyStoreData { Items = { Binding("c1", "暖脚插座", 1, 219) } };

        var (data, changed) = HotkeyStore.MergeLegacy(current, legacy, targetExists: true);

        Assert.False(changed);
        Assert.Single(data.Items);
    }
}