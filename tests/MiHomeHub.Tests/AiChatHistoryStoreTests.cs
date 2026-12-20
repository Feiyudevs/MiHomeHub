// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Linq;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// AI 管家对话历史：界面上出现过的气泡（工具进度、确认卡、选择卡、快捷按钮、图片）
/// 都原样落盘并翻回来，只有「正在思考」这类瞬时提示不留。
/// </summary>
public class AiChatHistoryStoreTests
{
    [Fact]
    public void StoredSession_RoundTripsFullBubbleState()
    {
        var session = new AiStoredSession
        {
            Id = "abc123",
            Kind = "chat",
            Title = "把客厅的灯关掉",
            Messages =
            [
                new AiStoredMessage { Kind = "user", Text = "把客厅的灯关掉", Images = ["a.png", "b.png"] },
                new AiStoredMessage
                {
                    Kind = "tool",
                    Text = "查找设备 · 客厅",
                    ToolLabel = "查找设备",
                    ToolCount = 2,
                    ToolFailed = false,
                },
                new AiStoredMessage
                {
                    Kind = "pick",
                    Text = "客厅里要控制哪些灯？\n已选：吸顶灯",
                    PickMulti = false,
                    PickAllowInput = true,
                    PickInputHint = "其他灯名",
                    PickInputText = "灯带",
                    PickOptions =
                    [
                        new AiStoredPickOption { Name = "客厅吸顶灯", Label = "吸顶灯", Detail = "开着", Selected = true },
                    ],
                },
                new AiStoredMessage
                {
                    Kind = "confirm",
                    Text = "将执行 1 项：\n已确认，正在执行",
                    ConfirmLabel = "执行",
                    ConfirmItems =
                    [
                        new AiStoredConfirmItem { StaticText = "· 客厅吸顶灯 · 关闭" },
                        new AiStoredConfirmItem { Kind = "手动场景", Name = "阅读模式", Detail = "客厅吸顶灯 打开" },
                    ],
                },
                new AiStoredMessage
                {
                    Kind = "assistant",
                    Text = "已关闭",
                    Actions =
                    [
                        new AiStoredAction { Text = "关闭全部灯（3）", Command = "把这3盏灯关掉" },
                        new AiStoredAction { Text = "执行一次「阅读」", SceneName = "阅读", SceneId = "s1", Runnable = true },
                    ],
                },
                new AiStoredMessage { Kind = "error", Text = "已取消" },
            ],
        };

        var json = AiChatStore.Serialize(session);
        var back = AiChatStore.Deserialize(json);

        Assert.NotNull(back);
        Assert.Equal("abc123", back!.Id);
        Assert.Equal(6, back.Messages.Count);
        Assert.Equal(new[] { "a.png", "b.png" }, back.Messages[0].Images!.ToArray());

        Assert.Equal("查找设备", back.Messages[1].ToolLabel);
        Assert.Equal(2, back.Messages[1].ToolCount);
        Assert.False(back.Messages[1].ToolFailed);

        Assert.Equal("灯带", back.Messages[2].PickInputText);
        Assert.True(back.Messages[2].PickAllowInput);
        Assert.False(back.Messages[2].PickMulti);
        Assert.Equal("客厅吸顶灯", back.Messages[2].PickOptions![0].Name);
        Assert.True(back.Messages[2].PickOptions![0].Selected);

        Assert.Equal("执行", back.Messages[3].ConfirmLabel);
        Assert.Equal("手动场景", back.Messages[3].ConfirmItems![1].Kind);
        Assert.Equal("阅读模式", back.Messages[3].ConfirmItems![1].Name);

        Assert.Equal("把这3盏灯关掉", back.Messages[4].Actions![0].Command);
        Assert.Equal("s1", back.Messages[4].Actions![1].SceneId);
        Assert.Equal("阅读", back.Messages[4].Actions![1].SceneName);
        Assert.True(back.Messages[4].Actions![1].Runnable);
        Assert.Equal("已取消", back.Messages[5].Text);
    }

    [Fact]
    public void ToolBubble_SnapshotText_DropsRunningPrefixAndKeepsFailure()
    {
        var tool = new AiBubble { Kind = "tool", ToolLabel = "读取设备状态" };
        tool.StartTool("客厅吸顶灯");
        Assert.Equal("正在读取设备状态 · 客厅吸顶灯", tool.Text);
        Assert.Equal("读取设备状态 · 客厅吸顶灯", tool.SnapshotText);

        tool.FinishTool(false, "设备离线");
        Assert.Equal("读取设备状态 · 客厅吸顶灯 · 失败：设备离线", tool.SnapshotText);

        var merged = new AiBubble { Kind = "tool", ToolLabel = "批量读设备状态" };
        merged.StartTool("3 台");
        merged.AddTool("4 台");
        Assert.Equal("批量读设备状态 · 2 次", merged.SnapshotText);
    }
}