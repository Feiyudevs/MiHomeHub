// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 与智能家居无关的通用工具：不挂任何家里的功能开关，日常对话随时可用。
/// </summary>
public static partial class AiHomeTools
{
    public static IReadOnlyList<AiToolSpec> GeneralSpecs { get; } =
    [
        new("read_link",
            "读取一个网页或 GitHub 仓库 / 目录 / 文件的内容（只读）：GitHub 仓库返回简介、Star、语言、顶层文件与 README，目录列出文件，文件返回正文；普通网页返回标题与正文纯文本。用户发来链接问「这是什么 / 做什么的 / 写了什么」或需要查资料时调它；不要拿 install_skill 当浏览器用（只有用户明确要安装技能时才调 install_skill）。",
            """
            {"type":"object","properties":{"url":{"type":"string","description":"要读取的链接（http / https），GitHub 也可以直接传 github.com/owner/repo 或 owner/repo"}},"required":["url"]}
            """),
    ];

    private static async Task<AiToolResult> ReadLinkToolAsync(AiToolCall call, CancellationToken ct)
    {
        var args = ParseArgs(call.ArgumentsJson);
        var url = ReadString(args, "url");
        if (url.Length == 0) return AiToolResult.Fail(call, "缺少 url");

        var result = await WebLinkReader.ReadAsync(url, ct).ConfigureAwait(false);
        return result.Ok
            ? new AiToolResult(call.Id, call.Name, true, result.Json)
            : AiToolResult.Fail(call, result.Error);
    }
}