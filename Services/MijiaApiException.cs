// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;

namespace MiHomeHub.Services;

/// <summary>
/// 米家云端业务错误（code ≠ 0）。除了 message，还保留整条响应 JSON：
/// 场景 Edit 这类接口会在 detail 里带 did / homeId，调用方要据此把报错落到具体设备上，
/// 只拿一句 message 根本看不出是哪台设备出的问题。
/// </summary>
public sealed class MijiaApiException : Exception
{
    public int Code { get; }

    /// <summary>云端 message 字段（不含 code 前缀）。</summary>
    public string ApiMessage { get; }

    /// <summary>完整响应 JSON 文本（code / message / detail / result）。</summary>
    public string RawBody { get; }

    public MijiaApiException(int code, string apiMessage, string rawBody)
        : base($"米家 API 错误 {code}: {apiMessage}")
    {
        Code = code;
        ApiMessage = apiMessage;
        RawBody = rawBody;
    }
}
