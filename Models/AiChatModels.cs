// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;

namespace MiHomeHub.Models;

/// <summary>给模型看的一份工具说明；<see cref="ParametersJson"/> 是 JSON Schema 原文。</summary>
public sealed record AiToolSpec(string Name, string Description, string ParametersJson);

/// <summary>模型发起的一次工具调用，参数是模型拼的 JSON 原文，执行前必须本地校验。</summary>
public sealed record AiToolCall(string Id, string Name, string ArgumentsJson);

/// <summary>
/// 工具执行结果；<see cref="Content"/> 原样作为下一轮上下文回给模型。
/// 摄像头抓帧这类工具会把抓到的图片存成临时文件，路径放到 <see cref="ImagePath"/>，
/// 由对话循环读成图片附在下一轮消息里（两家协议的工具结果都只收文字）。
/// </summary>
public sealed record AiToolResult(
    string Id,
    string Name,
    bool Ok,
    string Content,
    string? ImagePath = null,
    string? ImageCaption = null)
{
    public static AiToolResult Fail(AiToolCall call, string message) =>
        new(call.Id, call.Name, false, message);
}

/// <summary>模型一轮回复：正文 + 可能的工具调用；失败时 <see cref="Error"/> 是能直接展示的一句话。</summary>
public sealed record AiModelReply(string Text, IReadOnlyList<AiToolCall> Calls, string? Error, string Reasoning = "")
{
    public bool Ok => Error is null;

    /// <summary>推理模型单独下发的思考内容：只用于判断「只想了没答」，绝不进气泡也不回灌历史。</summary>
    public bool HasReasoning => !string.IsNullOrWhiteSpace(Reasoning);

    public static AiModelReply Fail(string error) => new("", [], error);
}

/// <summary>流式回复的一小段正文；调用方按到达顺序往气泡里追加即可。</summary>
public sealed record AiStreamText(string Delta);

/// <summary>随问题发出去的一张图：只保留 base64 与类型，两家协议各自拼各自的块。</summary>
public sealed record AiImage(string MimeType, string Base64, int Width, int Height)
{
    /// <summary>OpenAI 兼容接口要的完整 data URL。</summary>
    public string DataUrl => $"data:{MimeType};base64,{Base64}";
}

/// <summary>
/// 一段对话轮次。四个角色与两家协议都能对上：
/// <c>system</c> / <c>user</c> / <c>assistant</c>（可带 <see cref="Calls"/>）/ <c>tool</c>（带 <see cref="ToolCallId"/>）。
/// <see cref="Images"/> 只挂在 user 轮上，旧存档与工具轮都是 null。
/// </summary>
public sealed record AiTurn(
    string Role,
    string Text = "",
    IReadOnlyList<AiToolCall>? Calls = null,
    string? ToolCallId = null,
    string? ToolName = null,
    IReadOnlyList<AiImage>? Images = null)
{
    public static AiTurn System(string text) => new("system", text);

    public static AiTurn User(string text, IReadOnlyList<AiImage>? images = null) => new("user", text, Images: images);

    public static AiTurn Assistant(string text, IReadOnlyList<AiToolCall>? calls = null) =>
        new("assistant", text, calls);

    public static AiTurn Tool(string callId, string name, string content) =>
        new("tool", content, null, callId, name);
}
