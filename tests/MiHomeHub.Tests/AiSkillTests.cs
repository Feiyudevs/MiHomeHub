// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>提示型技能（SKILL.md）：解析、GitHub 链接识别、压缩包挑技能、本机安装 / 启停 / 读取 / 移除。</summary>
[Collection("AiDatabase")]
public class AiSkillTests
{
    private const string SampleSkill = """
        ---
        name: PDF 工具
        description: 处理和整理 PDF 文件的操作说明
        ---
        # PDF 工具

        先看文档结构，再按步骤处理。
        """;

    [Fact]
    public void ComposerSkillItem_BuildsSnippetAndDisabledFlag()
    {
        var renamed = new AiComposerSkillItem(new AiSkill
        {
            Id = "pdf", Name = "PDF 工具", Description = "处理 PDF", Body = "", Directory = "", Enabled = true,
        });
        Assert.False(renamed.IsDisabled);
        Assert.Equal("使用技能「PDF 工具」（pdf）", renamed.Snippet);

        var same = new AiComposerSkillItem(new AiSkill
        {
            Id = "office", Name = "office", Description = "", Body = "", Directory = "", Enabled = false,
        });
        Assert.True(same.IsDisabled);
        Assert.Equal("使用技能「office」", same.Snippet);
    }

    [Fact]
    public void ParseSkillDocument_ReadsFrontmatterAndBody()
    {
        AiSkillStore.TryParseSkillDocument("\uFEFF---\r\nname: pdf\r\ndescription: >\r\n  处理 PDF\r\n  的操作说明\r\n---\r\n# 标题\r\n正文一\r\n", out var name, out var description, out var body);
        Assert.Equal("pdf", name);
        Assert.Equal("处理 PDF 的操作说明", description);
        Assert.StartsWith("# 标题", body);
        Assert.Contains("正文一", body);
        Assert.DoesNotContain("name: pdf", body);

        // 没有 frontmatter 时用文件夹名/正文兜底（这里只验正文与空 name）
        AiSkillStore.TryParseSkillDocument("# 用法\n第一行说明\n第二行", out var noName, out var derived, out var noFmBody);
        Assert.Equal("", noName);
        Assert.Equal("第一行说明", derived);
        Assert.Contains("第一行说明", noFmBody);

        // 带引号的 description 与块文本 name 不串行
        AiSkillStore.TryParseSkillDocument("---\nname: \"ppt\"\ndescription: '做 演示'\n---\n正文", out var quotedName, out var quotedDesc, out _);
        Assert.Equal("ppt", quotedName);
        Assert.Equal("做 演示", quotedDesc);
    }

    [Fact]
    public void ParseGitHubUrl_AcceptsCommonForms()
    {
        Assert.True(AiSkillStore.TryParseGitHubUrl("https://github.com/anthropics/skills", out var repo, out _));
        Assert.Equal("anthropics", repo.Owner);
        Assert.Equal("skills", repo.Repo);
        Assert.Null(repo.Ref);
        Assert.Null(repo.Path);
        Assert.False(repo.IsFile);

        Assert.True(AiSkillStore.TryParseGitHubUrl("https://github.com/anthropics/skills/tree/main/skills/pdf", out var tree, out _));
        Assert.Equal("main", tree.Ref);
        Assert.Equal("skills/pdf", tree.Path);
        Assert.False(tree.IsFile);

        Assert.True(AiSkillStore.TryParseGitHubUrl("https://github.com/anthropics/skills/blob/main/skills/pdf/SKILL.md", out var blob, out _));
        Assert.True(blob.IsFile);
        Assert.Equal("skills/pdf/SKILL.md", blob.Path);

        Assert.True(AiSkillStore.TryParseGitHubUrl("anthropics/skills", out var shortForm, out _));
        Assert.Equal("anthropics", shortForm.Owner);
        Assert.Equal("skills", shortForm.Repo);

        Assert.True(AiSkillStore.TryParseGitHubUrl("github.com/anthropics/skills/", out var noScheme, out _));
        Assert.Equal("skills", noScheme.Repo);

        Assert.False(AiSkillStore.TryParseGitHubUrl("https://gitlab.com/a/b", out _, out _));
        Assert.False(AiSkillStore.TryParseGitHubUrl("https://github.com/only-owner", out _, out _));
        Assert.False(AiSkillStore.TryParseGitHubUrl("a/b/tree/main/../secret", out _, out _));
        Assert.False(AiSkillStore.TryParseGitHubUrl("", out _, out _));
    }

    [Fact]
    public void ExtractFromZip_PicksSingleSkillOrReturnsCandidates()
    {
        var single = BuildZip(
            ("tool-main/SKILL.md", SampleSkill),
            ("tool-main/references/guide.md", "参考内容"));
        var one = AiSkillStore.ExtractSkillFromZip(
            single, new GitHubSkillRef("owner", "tool", null, null, false), "", "main");
        Assert.True(one.Ok, one.Error);
        Assert.Equal("PDF 工具", one.Name);
        Assert.Equal("处理和整理 PDF 文件的操作说明", one.Description);
        Assert.Contains("references/guide.md", one.Files.Keys);
        Assert.Contains("SKILL.md", one.Files.Keys);

        var multi = BuildZip(
            ("skills-main/skills/pdf/SKILL.md", "---\nname: pdf\ndescription: PDF\n---\nbody-pdf"),
            ("skills-main/skills/pptx/SKILL.md", "---\nname: pptx\ndescription: PPT\n---\nbody-pptx"));
        var multiple = AiSkillStore.ExtractSkillFromZip(
            multi, new GitHubSkillRef("owner", "skills", null, null, false), "", "main");
        Assert.False(multiple.Ok);
        Assert.Equal(new[] { "skills/pdf", "skills/pptx" }, multiple.Candidates);

        var picked = AiSkillStore.ExtractSkillFromZip(
            multi, new GitHubSkillRef("owner", "skills", null, null, false), "pptx", "main");
        Assert.True(picked.Ok, picked.Error);
        Assert.Equal("pptx", picked.Name);
        Assert.Contains("body-pptx", picked.Body);

        var missing = AiSkillStore.ExtractSkillFromZip(
            BuildZip(("repo-main/README.md", "no skill here")),
            new GitHubSkillRef("owner", "repo", null, null, false), "", "main");
        Assert.False(missing.Ok);
    }

    [Fact]
    public async Task Skills_RoundTripInstallEnableReadToolAndRemove()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mihomehub-skills-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var previousDb = AiDatabase.OverridePath;
        var previousRoot = AiSkillStore.OverrideRoot;
        AiDatabase.OverridePath = Path.Combine(dir, "ai.db");
        AiSkillStore.OverrideRoot = Path.Combine(dir, "skills");
        try
        {
            var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["SKILL.md"] = Encoding.UTF8.GetBytes(SampleSkill),
                ["references/guide.md"] = Encoding.UTF8.GetBytes("怎么做第一步"),
            };
            var preview = AiSkillInstallPreview.Success("PDF 工具", "处理和整理 PDF 文件的操作说明",
                "# PDF 工具\n\n先看文档结构，再按步骤处理。", "https://github.com/owner/skills/tree/main/pdf", "pdf", files);
            var installed = AiSkillStore.Install(preview, out var error);
            Assert.NotNull(installed);
            Assert.Equal("", error);
            Assert.Equal("pdf", installed!.Id);
            Assert.True(installed.Enabled);
            Assert.True(File.Exists(Path.Combine(installed.Directory, "SKILL.md")));
            Assert.Contains("references/guide.md", installed.Files);

            Assert.True(AiSkillStore.TryFind("pdf", out var byId));
            Assert.Equal("PDF 工具", byId.Name);
            Assert.True(AiSkillStore.TryFind("PDF 工具", out var byName));
            Assert.Equal("pdf", byName.Id);

            // 同名再装一次是更新，不会冒出第二份
            Assert.NotNull(AiSkillStore.Install(preview, out _));
            Assert.Single(AiSkillStore.All());

            // 读附带文件：正常路径能读，越权路径被拒
            Assert.True(AiSkillStore.TryReadSkillFile(installed, "references/guide.md", out var guide, out _));
            Assert.Equal("怎么做第一步", guide);
            Assert.False(AiSkillStore.TryReadSkillFile(installed, "../ai.db", out _, out _));
            Assert.False(AiSkillStore.TryReadSkillFile(installed, "/etc/passwd", out _, out _));

            // 工具：list_skills / load_skill / read_skill_file
            var ctx = new AiToolContext { Snapshot = AiHomeSnapshot.Empty, Client = () => null };
            var list = await AiHomeTools.ExecuteAsync(new AiToolCall("c1", "list_skills", "{}"), ctx);
            Assert.True(list.Ok);
            Assert.Contains("PDF 工具", list.Content);

            var load = await AiHomeTools.ExecuteAsync(
                new AiToolCall("c2", "load_skill", """{"name":"pdf"}"""), ctx);
            Assert.True(load.Ok);
            Assert.Contains("先看文档结构", load.Content);

            var readFile = await AiHomeTools.ExecuteAsync(
                new AiToolCall("c3", "read_skill_file", """{"name":"pdf","path":"references/guide.md"}"""), ctx);
            Assert.True(readFile.Ok);
            Assert.Contains("怎么做第一步", readFile.Content);

            // 停用后工具拒读，系统提示只列启用的技能
            Assert.True(AiSkillStore.SetEnabled("pdf", false));
            Assert.False(AiSkillStore.Enabled().Any());
            var blocked = await AiHomeTools.ExecuteAsync(
                new AiToolCall("c4", "load_skill", """{"name":"pdf"}"""), ctx);
            Assert.False(blocked.Ok);
            Assert.Contains("停用", blocked.Content);

            Assert.True(AiSkillStore.SetEnabled("pdf", true));
            var promptOn = AiChatVm.BuildSystemPrompt(AiHomeSnapshot.Empty,
                k => k is AiFeatures.HomeRead or AiFeatures.Skills, allowControl: true);
            Assert.Contains("PDF 工具", promptOn);
            Assert.Contains("load_skill", promptOn);
            Assert.Contains("search_skill", promptOn);
            var promptOff = AiChatVm.BuildSystemPrompt(AiHomeSnapshot.Empty,
                k => k is AiFeatures.HomeRead, allowControl: true);
            Assert.DoesNotContain("PDF 工具", promptOff);
            Assert.Contains("技能（SKILL.md）", promptOff);

            // 移除：目录与记录一起清掉
            Assert.True(AiSkillStore.Remove("pdf"));
            Assert.Empty(AiSkillStore.All());
            Assert.False(Directory.Exists(installed.Directory));
            Assert.False(AiSkillStore.TryFind("pdf", out _));
        }
        finally
        {
            AiSkillStore.OverrideRoot = previousRoot;
            AiDatabase.OverridePath = previousDb;
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void FilterTools_SkillToolsGatedBySkillsSwitch()
    {
        var on = AiFeatures.FilterTools(false, k => k == AiFeatures.Skills).Select(t => t.Name).ToList();
        Assert.Contains("list_skills", on);
        Assert.Contains("search_skill", on);
        Assert.Contains("load_skill", on);
        Assert.Contains("read_skill_file", on);
        Assert.Contains("install_skill", on);
        Assert.DoesNotContain("set_power", on);

        var off = AiFeatures.FilterTools(true, k => k != AiFeatures.Skills).Select(t => t.Name).ToList();
        Assert.DoesNotContain("list_skills", off);
        Assert.DoesNotContain("search_skill", off);
        Assert.DoesNotContain("load_skill", off);
        Assert.DoesNotContain("read_skill_file", off);
        Assert.DoesNotContain("install_skill", off);
        Assert.All(AiHomeTools.SkillSpecs, s => Assert.Equal(AiFeatures.Skills, AiFeatures.ToolFeature(s.Name)));
    }

    [Fact]
    public void SearchTerms_TranslateChineseAndKeepChineseRuns()
    {
        // 中文技能名：内置词表拆出英文搜索词，修饰词「极客版」丢掉，中文原词另留一路
        AiSkillStore.ExtractSearchTerms("小米中枢网关极客版CLI", null, out var en, out var zh, out _);
        Assert.Equal(new[] { "xiaomi", "central", "hub", "gateway", "cli" }, en);
        Assert.Contains(zh, z => z.Contains("小米中枢网关"));
        Assert.DoesNotContain("极客", string.Join(" ", en));

        // 给了 keywords 就优先用 keywords，不混入词表里的别名
        AiSkillStore.ExtractSearchTerms("小米中枢网关极客版CLI", "xiaomi central hub gateway cli", out var en2, out var zh2, out _);
        Assert.Equal(new[] { "xiaomi", "central", "hub", "gateway", "cli" }, en2);
        Assert.NotEmpty(zh2);

        // 去掉的是指令和泛词，不能把「中枢网关」里的「中」误删
        AiSkillStore.ExtractSearchTerms("在github中查找技能【小红书笔记导出】，验证是否可用并安装", null, out _, out var zh3, out var cleaned);
        Assert.Contains("小红书笔记导出", zh3);
        Assert.DoesNotContain("并安装", cleaned);
    }

    [Fact]
    public void Ranking_PutsBestMatchingSkillRepoFirst()
    {
        const string json = """
            {"items":[
              {"full_name":"someone/random-agent-skills","description":"A collection of agent skills","stargazers_count":9000,"pushed_at":"2026-11-01T00:00:00Z","topics":["skills"],"default_branch":"main","fork":false,"archived":false},
              {"full_name":"eyaeya/xiaomi-central-hub-gateway-cli","description":"xgg · 小米米家云端直控 × 中枢自动化 双栈全面 CLI","stargazers_count":149,"pushed_at":"2026-11-20T00:00:00Z","topics":["xiaomi","cli","gateway"],"default_branch":"main","fork":false,"archived":false},
              {"full_name":"someone/mijia-hub-cli","description":"小米中枢网关极客版命令行工具","stargazers_count":5,"pushed_at":"2025-01-01T00:00:00Z","topics":[],"default_branch":"main","fork":false,"archived":false},
              {"full_name":"other/cooking-recipes","description":"Weekend recipes","stargazers_count":30,"pushed_at":"2026-01-01T00:00:00Z","topics":[],"default_branch":"main","fork":false,"archived":false},
              {"full_name":"fork/xiaomi-central-hub-gateway-cli","description":"forked","stargazers_count":1,"pushed_at":"2026-11-20T00:00:00Z","topics":[],"default_branch":"main","fork":true,"archived":false}
            ]}
            """;
        var repos = AiSkillStore.ParseRepoSearchJson(json);
        Assert.Equal(4, repos.Count); // fork 不算

        AiSkillStore.ExtractSearchTerms("小米中枢网关极客版CLI", null, out var en, out var zh, out _);
        foreach (var repo in repos) repo.Score = AiSkillStore.ScoreRepo(repo, en, zh);
        var ranked = repos.Where(r => r.Score > 0).OrderByDescending(r => r.Score).ToList();

        Assert.Equal("eyaeya/xiaomi-central-hub-gateway-cli", ranked[0].FullName);
        Assert.DoesNotContain(ranked, r => r.FullName == "other/cooking-recipes");
        Assert.Contains(ranked, r => r.FullName == "someone/mijia-hub-cli"); // 中文简介也能命中
    }

    [Fact]
    public void ExtractSkillDirs_DedupesMirrorsAndSkipsNoise()
    {
        var paths = AiSkillStore.ParseJsDelivrFileList("""
            {"files":[
              {"name":"/skills/xgg-rule-authoring/SKILL.md"},
              {"name":"/packages/cli/skills/xgg-rule-authoring/SKILL.md"},
              {"name":"/node_modules/dep/SKILL.md"},
              {"name":"/.hidden/SKILL.md"},
              {"name":"/README.md"},
              {"name":"/SKILL.md"}
            ]}
            """);
        Assert.NotNull(paths);
        var dirs = AiSkillStore.ExtractSkillDirs(paths!);
        Assert.Equal(new[] { "skills/xgg-rule-authoring", "" }, dirs);
        Assert.Null(AiSkillStore.ParseJsDelivrFileList("not json"));
    }

    private static byte[] BuildZip(params (string Path, string Content)[] files)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in files)
            {
                var entry = archive.CreateEntry(path);
                using var stream = entry.Open();
                var bytes = Encoding.UTF8.GetBytes(content);
                stream.Write(bytes, 0, bytes.Length);
            }
        }
        return ms.ToArray();
    }
}