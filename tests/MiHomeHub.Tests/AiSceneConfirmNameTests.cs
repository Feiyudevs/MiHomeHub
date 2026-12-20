// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Linq;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 确认卡上的方案命名：新建场景 / 自动化时默认填 AI 起好的名字，用户可以改，
/// 名称空 / 超长 / 与已有或同批方案重名时不能创建；点创建后按改后的名字落库。
/// </summary>
public class AiSceneConfirmNameTests
{
    private static AiToolCall Call(string name, string json) => new("call-1", name, json);

    [Fact]
    public void ValidatePlanName_AcceptsUsableNames()
    {
        Assert.Equal("", AiHomeTools.ValidatePlanName("电脑开机开书房灯", ["书房灯切换"], []));
        Assert.Equal("", AiHomeTools.ValidatePlanName("  电脑开机开书房灯  ", [], []));
        Assert.Equal("", AiHomeTools.ValidatePlanName(new string('灯', 24), [], []));
    }

    [Fact]
    public void ValidatePlanName_RejectsEmptyTooLongAndDuplicates()
    {
        Assert.Contains("不能为空", AiHomeTools.ValidatePlanName("", [], []));
        Assert.Contains("不能为空", AiHomeTools.ValidatePlanName("   ", [], []));
        Assert.Contains("最多 24 个字", AiHomeTools.ValidatePlanName(new string('灯', 25), [], []));
        Assert.Contains("同名", AiHomeTools.ValidatePlanName("书房灯切换", ["书房灯切换"], []));
        Assert.Contains("同名", AiHomeTools.ValidatePlanName("书 房灯切换", ["书房灯切换"], []));
        Assert.Contains("重名", AiHomeTools.ValidatePlanName("阅读模式", [], ["阅读模式"]));
    }

    [Fact]
    public void RenamePlan_RunUsesFinalNameAndTitleFollows()
    {
        var call = Call("create_scene", """{"name":"书房灯切换"}""");
        var currentName = "书房灯切换";
        var plan = new AiWritePlan(call, "手动场景「书房灯切换」 · 书房吸顶灯 打开", null, _ => null!)
        {
            Kind = "手动场景",
            EditableName = "书房灯切换",
            Detail = "书房吸顶灯 打开",
            Rename = n => currentName = n,
        };

        Assert.True(plan.CanRename);
        Assert.Equal("手动场景「书房灯切换」 · 书房吸顶灯 打开", plan.TitleWithName("书房灯切换"));

        plan.Rename!("书房阅读开灯");
        Assert.Equal("书房阅读开灯", currentName);
        Assert.Equal("手动场景「书房阅读开灯」 · 书房吸顶灯 打开", plan.TitleWithName("书房阅读开灯"));

        var control = new AiWritePlan(Call("set_power", "{}"), "书房吸顶灯 · 开", null, _ => null!);
        Assert.False(control.CanRename);
        Assert.Equal("书房吸顶灯 · 开", control.TitleWithName("随便改"));
    }

    [Fact]
    public void ConfirmBubble_BlocksConfirmWhileAnyNameInvalid()
    {
        var bubble = new AiBubble { Kind = "confirm", IsPending = true };
        var item = new AiConfirmItem { Kind = "自动化", Name = "电脑开机开书房灯", Detail = "电脑 · 开关变为开 → 书房吸顶灯 打开" };
        bubble.ConfirmItems = [item, new AiConfirmItem { StaticText = "· 书房吸顶灯 · 打开" }];

        Assert.True(bubble.HasConfirmItems);
        Assert.True(bubble.CanConfirm);
        Assert.Equal("8/24", item.CountText);

        item.Error = "最多 24 个字";
        bubble.NotifyConfirmChanged();
        Assert.False(bubble.CanConfirm);
        Assert.True(item.HasError);

        item.Error = "";
        item.Name = "电脑开机开灯";
        bubble.NotifyConfirmChanged();
        Assert.True(bubble.CanConfirm);
        Assert.Equal("6/24", item.CountText);
    }

    [Fact]
    public void ConfirmBubble_StaticItemsOnly_StayConfirmable()
    {
        var bubble = new AiBubble { Kind = "confirm" };
        bubble.ConfirmItems = [new AiConfirmItem { StaticText = "· 书房吸顶灯 · 开" }];

        Assert.True(bubble.HasConfirmItems);
        Assert.True(bubble.CanConfirm);
        Assert.False(bubble.ConfirmItems[0].Editable);
    }
}