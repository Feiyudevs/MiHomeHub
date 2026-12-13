// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Models;
using MiHomeHub.ViewModels;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>格式化存储卡 / 磁盘不可逆，设备详情一律不摆这枚键，交给米家 App。</summary>
public class FormatActionPolicyTests
{
    private static SpecActionDef Action(string name, string desc) => new()
    {
        Siid = 2,
        Aiid = 1,
        Name = name,
        Desc = desc,
        ServiceDesc = "摄像机"
    };

    [Theory]
    [InlineData("format", "格式化")]
    [InlineData("format", "Format")]
    [InlineData("format-card", "格式化存储卡")]
    [InlineData("storage-format", "")]
    [InlineData("sd-card-format", "")]
    [InlineData("format-memory-card", "")]
    [InlineData("format-storage", "")]
    [InlineData("disk-format", "")]
    [InlineData("custom", "格式化存储卡")]
    public void FormatActions_AreHidden(string name, string desc) =>
        Assert.True(MainViewModel.IsFormatAction(Action(name, desc)));

    [Theory]
    [InlineData("memory-card-management", "存储卡管理")]
    [InlineData("pop-up", "弹出存储卡")]
    [InlineData("reboot", "重启")]
    [InlineData("toggle", "开关")]
    public void OtherActions_AreKept(string name, string desc) =>
        Assert.False(MainViewModel.IsFormatAction(Action(name, desc)));
}
