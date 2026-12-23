// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using System.Threading.Tasks;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>AI 小爱管家作为通用 AI 助手：通用对话身份、读链接工具与网页 / 仓库链接解析。</summary>
public class AiGeneralAssistantTests
{
    private static AiToolCall Call(string name, string json) => new("call-1", name, json);

    [Fact]
    public void SystemPrompt_IdentifiesAsGeneralAssistantAndRoutesLinksToReadLink()
    {
        var prompt = AiChatVm.BuildSystemPrompt(new AiHomeSnapshot("测试之家", [], []), _ => true, allowControl: true);

        Assert.Contains("通用", prompt);
        Assert.Contains("AI Agent", prompt);
        Assert.Contains("日常对话", prompt);
        Assert.Contains("read_link", prompt);
        Assert.Contains("不要调 install_skill", prompt);
        Assert.DoesNotContain("不是通用聊天机器人", prompt);
    }

    [Fact]
    public void SystemPrompt_WithSkillsOff_DoesNotExposeInstallSkill()
    {
        var prompt = AiChatVm.BuildSystemPrompt(
            new AiHomeSnapshot("", [], []),
            k => k != AiFeatures.Skills,
            allowControl: false);

        Assert.Contains("read_link", prompt);
        Assert.DoesNotContain("install_skill", prompt);
    }

    [Fact]
    public async Task ReadLinkTool_RequiresUrl()
    {
        var ctx = new AiToolContext { Snapshot = AiHomeSnapshot.Empty, Client = () => null };
        var result = await AiHomeTools.ExecuteAsync(Call("read_link", "{}"), ctx);
        Assert.False(result.Ok);
        Assert.Contains("缺少 url", result.Content);
    }

    [Fact]
    public void NormalizeInput_FillsSchemeForBareLinks()
    {
        Assert.Equal("https://github.com/ZzX-Cui/zzx-mijia-app-cli",
            WebLinkReader.NormalizeInput("github.com/ZzX-Cui/zzx-mijia-app-cli", out _));
        Assert.Equal("https://example.com/page",
            WebLinkReader.NormalizeInput("example.com/page", out _));
        Assert.Equal("https://example.com/a?b=1",
            WebLinkReader.NormalizeInput("https://example.com/a?b=1", out _));
        Assert.Equal("owner/repo", WebLinkReader.NormalizeInput("owner/repo", out _));

        Assert.Equal("", WebLinkReader.NormalizeInput("   ", out var error));
        Assert.Contains("缺少 url", error);
    }

    [Fact]
    public void IsPublicHost_BlocksLocalAndPrivateAddresses()
    {
        Assert.False(WebLinkReader.IsPublicHost("localhost"));
        Assert.False(WebLinkReader.IsPublicHost("127.0.0.1"));
        Assert.False(WebLinkReader.IsPublicHost("192.168.1.10"));
        Assert.False(WebLinkReader.IsPublicHost("10.0.0.8"));
        Assert.False(WebLinkReader.IsPublicHost("172.16.3.4"));
        Assert.False(WebLinkReader.IsPublicHost("169.254.1.2"));
        Assert.False(WebLinkReader.IsPublicHost("[::1]"));
        Assert.False(WebLinkReader.IsPublicHost("nas.local"));
        Assert.True(WebLinkReader.IsPublicHost("github.com"));
        Assert.True(WebLinkReader.IsPublicHost("1.1.1.1"));
    }

    [Fact]
    public void ExtractHtml_ReadsTitleDescriptionAndArticleText()
    {
        const string html = """
            <!doctype html>
            <html><head>
              <title>zzx-mijia-app-cli - 米家命令行工具</title>
              <meta name="description" content="一个用命令行控制米家 App 的开源项目">
            </head><body>
              <nav>首页 登录 注册</nav>
              <article>
                <h1>zzx-mijia-app-cli</h1>
                <p>这是一个米家 App 的命令行工具，支持设备列表与开关控制。</p>
                <pre>zzx device list</pre>
              </article>
              <footer>版权所有</footer>
              <script>alert('xss')</script>
            </body></html>
            """;

        WebLinkReader.ExtractHtml(html, out var title, out var description, out var content);

        Assert.Equal("zzx-mijia-app-cli - 米家命令行工具", title);
        Assert.Equal("一个用命令行控制米家 App 的开源项目", description);
        Assert.Contains("这是一个米家 App 的命令行工具", content);
        Assert.Contains("zzx device list", content);
        Assert.DoesNotContain("首页", content);
        Assert.DoesNotContain("版权所有", content);
        Assert.DoesNotContain("alert", content);
        Assert.DoesNotContain("<", content);
    }

    [Fact]
    public void ExtractHtml_FallsBackToWholePageWhenNoArticle()
    {
        const string html = "<html><head><title>普通页面</title></head><body><div>第一段</div><div>第二段</div></body></html>";
        WebLinkReader.ExtractHtml(html, out var title, out var description, out var content);

        Assert.Equal("普通页面", title);
        Assert.Equal("", description);
        Assert.Contains("第一段", content);
        Assert.Contains("第二段", content);
    }

    [Fact]
    public void Truncate_KeepsShortTextAndMarksLongText()
    {
        var shortCut = WebLinkReader.Truncate("abc", 10);
        Assert.Equal(("abc", false), shortCut);

        var longCut = WebLinkReader.Truncate(new string('字', 20), 5);
        Assert.True(longCut.Truncated);
        Assert.StartsWith("字字字字字", longCut.Text);
        Assert.Contains("已截断", longCut.Text);
    }

    [Fact]
    public void DecodeText_HandlesUtf8BomAndPlainUtf8()
    {
        var bytes = Encoding.UTF8.GetBytes("米家命令行工具");
        Assert.Equal("米家命令行工具", WebLinkReader.DecodeText(bytes));
        Assert.Equal("米家命令行工具", WebLinkReader.DecodeText([0xEF, 0xBB, 0xBF, .. bytes]));
    }
}