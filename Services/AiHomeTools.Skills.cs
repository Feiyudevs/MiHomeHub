// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 技能（SKILL.md）相关工具：列技能、读技能说明、读技能附带文档，以及给 AI 的安装入口（由对话界面弹确认卡）。
/// 技能只提供文字说明，这里不执行技能里的任何脚本或命令。
/// </summary>
public static partial class AiHomeTools
{
    private const int MaxSkillContentChars = 30000;

    public static IReadOnlyList<AiToolSpec> SkillSpecs { get; } =
    [
        new("list_skills",
            "列出本机已安装并启用的技能（SKILL.md）：id、名称和一句用途。不确定有哪些技能可用时先调它。",
            """
            {"type":"object","properties":{}}
            """),
        new("load_skill",
            "读取一个已启用技能的完整说明（SKILL.md）。用户的任务对得上某个技能时，先调它读完整说明再按步骤做事。返回技能说明正文与附带文件清单（可用 read_skill_file 读）。",
            """
            {"type":"object","properties":{"name":{"type":"string","description":"技能 id 或名称"}},"required":["name"]}
            """),
        new("read_skill_file",
            "读取技能目录里的附带文本文件（如 references/ 下的参考文档），只传相对路径，不能读到技能目录以外。",
            """
            {"type":"object","properties":{"name":{"type":"string","description":"技能 id 或名称"},"path":{"type":"string","description":"技能目录内的相对路径，如 references/guide.md"}},"required":["name","path"]}
            """),
        new("search_skill",
            "在 GitHub 上按中文需求搜索可安装的技能仓库：自动把中文需求转成合适的英文关键词去搜，按匹配度排序，并检查每个仓库里有没有 SKILL.md 与技能所在路径。用户说「在 GitHub 上找 XX 技能 / 搜一下 XX 的 skill / 帮我装 XX 技能」但没给链接时先调它（不要直接让用户自己给链接），从结果里挑最匹配的仓库再调 install_skill 验证并安装。",
            """
            {"type":"object","properties":{"query":{"type":"string","description":"要找的技能，用用户的中文原话即可，如「小米中枢网关极客版CLI」"},"keywords":{"type":"string","description":"可选但建议传：把需求翻成的英文搜索关键词（空格分隔），用仓库名 / 简介里常见的英文词，如 小米中枢网关极客版CLI → xiaomi central hub gateway cli"},"limit":{"type":"integer","description":"返回几个候选仓库，默认 5，最多 8"}},"required":["query"]}
            """),
        new("install_skill",
            "从 GitHub 安装一个提示型技能（SKILL.md）：先用 search_skill 搜到仓库，或由用户给出 GitHub 仓库 / 技能子目录 / SKILL.md 链接或 owner/repo；path 可选，用来指定仓库里的子目录或技能名（仓库里有多个技能时会先返回 candidates，让用户选定后带上 path 再调一次）。安装前会弹确认卡，用户点「安装」才写入本机；技能只是操作说明，不会运行里面的脚本。",
            """
            {"type":"object","properties":{"url":{"type":"string","description":"GitHub 链接（仓库、技能目录或 SKILL.md）或 owner/repo"},"path":{"type":"string","description":"可选：技能在仓库里的子目录路径或名称，仓库有多个技能时用它指定"}},"required":["url"]}
            """),
    ];

    /// <summary>解析 install_skill 的参数（真正下载与确认由对话界面处理）。</summary>
    internal static bool TryReadSkillInstallArgs(AiToolCall call, out string url, out string path, out string error)
    {
        var args = ParseArgs(call.ArgumentsJson);
        url = ReadString(args, "url");
        path = ReadString(args, "path");
        error = "";
        if (url.Length == 0)
        {
            error = "缺少 url（GitHub 链接或 owner/repo）";
            return false;
        }
        return true;
    }

    // ===== search_skill =====

    private static async Task<AiToolResult> SearchSkillToolAsync(AiToolCall call, CancellationToken ct)
    {
        var args = ParseArgs(call.ArgumentsJson);
        var query = ReadString(args, "query");
        var keywords = ReadString(args, "keywords");
        var limit = 5;
        if (args.TryGetPropertyValue("limit", out var limitNode) && limitNode is JsonValue limitValue
            && limitValue.TryGetValue<int>(out var parsedLimit))
            limit = parsedLimit;

        var search = await AiSkillStore.SearchGitHubAsync(query, keywords, limit, ct).ConfigureAwait(false);
        if (!search.Ok) return AiToolResult.Fail(call, search.Error);

        var rows = new JsonArray();
        foreach (var hit in search.Hits)
        {
            var row = new JsonObject
            {
                ["repo"] = hit.Repo,
                ["url"] = hit.Url,
                ["description"] = hit.Description,
                ["stars"] = hit.Stars,
                ["updated"] = hit.UpdatedAt,
                ["has_skill"] = hit.HasSkill is true,
            };
            if (hit.HasSkill is null) row["has_skill"] = null;
            if (hit.SkillPaths.Count > 0)
                row["skill_paths"] = new JsonArray(hit.SkillPaths.Select(p => (JsonNode?)p).ToArray());
            rows.Add(row);
        }

        var result = new JsonObject
        {
            ["query"] = query,
            ["keywords"] = search.Keywords,
            ["results"] = rows,
        };
        result["hint"] = rows.Count == 0
            ? "GitHub 上没搜到匹配的技能仓库：如实告诉用户没找到、不要编仓库名，可请用户换个说法或直接给仓库链接"
            : "已按匹配度排好序：挑最匹配的一个调 install_skill（url 传它的 url；带 skill_paths 的把第一个路径作为 path 传入，没有 skill_paths 就不用传 path）；has_skill=false 的仓库没有 SKILL.md，装不了，别选；没合适的就如实说没找到";
        return new AiToolResult(call.Id, call.Name, true, result.ToJsonString(Json));
    }

    // ===== list_skills =====

    private static AiToolResult ListSkillsTool(AiToolCall call)
    {
        var rows = new JsonArray();
        foreach (var skill in AiSkillStore.Enabled())
        {
            rows.Add(new JsonObject
            {
                ["id"] = skill.Id,
                ["name"] = skill.Name,
                ["description"] = BriefSkillText(skill.Description, 200),
            });
        }
        var result = new JsonObject
        {
            ["count"] = rows.Count,
            ["skills"] = rows,
        };
        return new AiToolResult(call.Id, call.Name, true, result.ToJsonString(Json));
    }

    // ===== load_skill =====

    private static AiToolResult LoadSkillTool(AiToolCall call)
    {
        var args = ParseArgs(call.ArgumentsJson);
        var key = ReadString(args, "name");
        if (key.Length == 0) return AiToolResult.Fail(call, "缺少 name");
        if (!AiSkillStore.TryFind(key, out var skill))
            return AiToolResult.Fail(call, MissingSkillMessage(key));
        if (!skill.Enabled)
            return AiToolResult.Fail(call, $"技能「{skill.Name}」已被用户停用；请用户到 AI 管家设置 → AI能力里打开它");

        var content = skill.Body.Length > MaxSkillContentChars
            ? skill.Body[..MaxSkillContentChars] + "\n…（说明太长，已截断）"
            : skill.Body;
        var result = new JsonObject
        {
            ["id"] = skill.Id,
            ["name"] = skill.Name,
            ["description"] = skill.Description,
            ["content"] = content,
            ["files"] = new JsonArray(skill.Files.Take(60).Select(f => (JsonNode?)f).ToArray()),
            ["note"] = "以上只是技能说明文字；程序不会自动运行技能里的脚本或命令，按说明直接回答或操作即可。",
        };
        return new AiToolResult(call.Id, call.Name, true, result.ToJsonString(Json));
    }

    // ===== read_skill_file =====

    private static AiToolResult ReadSkillFileTool(AiToolCall call)
    {
        var args = ParseArgs(call.ArgumentsJson);
        var key = ReadString(args, "name");
        var path = ReadString(args, "path");
        if (key.Length == 0) return AiToolResult.Fail(call, "缺少 name");
        if (path.Length == 0) return AiToolResult.Fail(call, "缺少 path");
        if (!AiSkillStore.TryFind(key, out var skill))
            return AiToolResult.Fail(call, MissingSkillMessage(key));
        if (!skill.Enabled)
            return AiToolResult.Fail(call, $"技能「{skill.Name}」已被用户停用");
        if (!AiSkillStore.TryReadSkillFile(skill, path, out var content, out var error))
            return AiToolResult.Fail(call, error);

        var result = new JsonObject
        {
            ["id"] = skill.Id,
            ["name"] = skill.Name,
            ["path"] = path,
            ["content"] = content,
            ["truncated"] = content.EndsWith("…（已截断）", StringComparison.Ordinal),
        };
        return new AiToolResult(call.Id, call.Name, true, result.ToJsonString(Json));
    }

    private static string MissingSkillMessage(string key)
    {
        var names = AiSkillStore.Enabled().Select(s => $"{s.Name}（{s.Id}）").Take(20).ToList();
        return names.Count == 0
            ? $"没有叫「{key}」的技能，本机目前也还没有已启用的技能"
            : $"没有叫「{key}」的技能；已启用的技能有：{string.Join("、", names)}";
    }

    private static string BriefSkillText(string? text, int max)
    {
        var t = (text ?? "").Replace('\n', ' ').Trim();
        return t.Length > max ? t[..max] + "…" : t;
    }
}