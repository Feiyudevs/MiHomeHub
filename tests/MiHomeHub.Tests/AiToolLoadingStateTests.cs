// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.ViewModels;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>工具进度行的转圈状态：跑的时候亮，跑完 / 取消 / 回看都不再转。</summary>
public class AiToolLoadingStateTests
{
    [Fact]
    public void ToolRow_SpinsWhileRunning_AndStopsWhenFinished()
    {
        var bubble = new AiBubble { Kind = "tool", ToolLabel = "读取链接" };

        bubble.StartTool("github.com/a/b");
        Assert.True(bubble.ToolRunning);
        Assert.Equal("正在读取链接 · github.com/a/b", bubble.Text);

        bubble.FinishTool(true);
        Assert.False(bubble.ToolRunning);
        Assert.Equal("读取链接 · github.com/a/b", bubble.Text);
    }

    [Fact]
    public void ToolRow_StopsWhenMergedCallFinishes()
    {
        var bubble = new AiBubble { Kind = "tool", ToolLabel = "读取链接" };
        bubble.StartTool("a");
        bubble.FinishTool(true);

        bubble.AddTool("b");
        Assert.True(bubble.ToolRunning);

        bubble.FinishTool(true);
        Assert.False(bubble.ToolRunning);
        Assert.Contains("2 次", bubble.Text);
        Assert.Equal("读取链接 · 2 次", bubble.SnapshotText);
    }

    [Fact]
    public void ToolRow_StopsOnCancelAndRestore()
    {
        var bubble = new AiBubble { Kind = "tool", ToolLabel = "读取链接" };
        bubble.StartTool("a");
        bubble.CancelTool();
        Assert.False(bubble.ToolRunning);
        Assert.Contains("已取消", bubble.Text);

        var restored = new AiBubble { Kind = "tool", ToolLabel = "读取链接", Text = "读取链接 · a" };
        restored.RestoreToolState(1, failed: false);
        Assert.False(restored.ToolRunning);
    }
}