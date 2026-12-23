// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace MiHomeHub.Services;

/// <summary>
/// 把各家模型接口的错误回包翻成能直接看懂的中文提示：先按错误体里的 code / type / message
/// 识别余额不足、API Key 无效、模型不可用这类常见原因，再按 HTTP 状态码兜底。
/// 对话、绘图、设置页的连通性测试共用这一套，不再只甩一个状态码和英文原文。
/// </summary>
public static class AiApiError
{
    private const int MaxDetailLength = 160;

    private enum Kind
    {
        Unknown,
        Quota,
        Auth,
        Model,
        Permission,
        Rate,
        Context,
        Content,
        Endpoint,
        BadRequest,
        Server,
    }

    /// <summary>HTTP 非 2xx：按状态码和错误体给出完整提示。<paramref name="badRequestAdvice"/> 用于绘图这类对 400 有更具体解释的场景。</summary>
    public static string Describe(int statusCode, string? body, string? badRequestAdvice = null)
    {
        var parsed = Parse(body);
        var kind = Classify(statusCode, parsed);
        return Format(kind, statusCode, parsed.Message, badRequestAdvice);
    }

    /// <summary>流式响应里服务端发来的 error 事件（没有 HTTP 状态码），按错误体本身识别。</summary>
    public static string DescribeBody(string? body)
    {
        var parsed = Parse(body);
        var kind = Classify(0, parsed);
        return Format(kind, 0, parsed.Message, null);
    }

    private sealed record Parsed(string Code, string Type, string Message);

    private static Parsed Parse(string? body)
    {
        var raw = (body ?? "").Trim();
        if (raw.Length == 0) return new Parsed("", "", "");

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new Parsed("", "", raw);

            var message = "";
            var code = "";
            var type = "";

            if (root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String)
                {
                    message = error.GetString() ?? "";
                }
                else if (error.ValueKind == JsonValueKind.Object)
                {
                    message = ReadString(error, "message");
                    if (message.Length == 0) message = ReadString(error, "msg");
                    if (message.Length == 0) message = ReadString(error, "error_msg");
                    code = ReadAny(error, "code");
                    type = ReadString(error, "type");
                    // Gemini 把原因放在 status / details[].reason 里
                    if (type.Length == 0) type = ReadString(error, "status");
                    if (code.Length == 0 && error.TryGetProperty("details", out var details)
                        && details.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var detail in details.EnumerateArray())
                        {
                            if (detail.ValueKind != JsonValueKind.Object) continue;
                            var reason = ReadString(detail, "reason");
                            if (reason.Length > 0)
                            {
                                code = reason;
                                break;
                            }
                        }
                    }
                }
            }

            if (message.Length == 0)
            {
                foreach (var name in new[] { "message", "msg", "error_msg", "errmsg", "detail" })
                {
                    message = ReadString(root, name);
                    if (message.Length > 0) break;
                }
            }
            if (code.Length == 0) code = ReadAny(root, "code");
            if (type.Length == 0) type = ReadString(root, "type");
            if (type.Length == 0 && code.Length == 0) type = ReadString(root, "status");

            return new Parsed(code, type, message);
        }
        catch (JsonException)
        {
            // 不是 JSON（网关错误页、纯文本回包）：原文留给提示里截取
            return new Parsed("", "", raw);
        }
    }

    private static Kind Classify(int status, Parsed parsed)
    {
        var code = parsed.Code.ToLowerInvariant();
        var type = parsed.Type.ToLowerInvariant();
        var message = parsed.Message.ToLowerInvariant();
        var blob = code + " " + type + " " + message;

        bool Has(params string[] keys)
        {
            foreach (var key in keys)
                if (blob.Contains(key, StringComparison.Ordinal)) return true;
            return false;
        }

        // 1) 余额 / 额度
        if (status == 402
            || type is "billing_error" or "insufficient_quota"
            || code is "insufficient_quota" or "insufficient_balance" or "arrearage" or "1113" or "30001"
                or "billing_hard_limit_reached" or "accountoverdueerror"
            || Has("insufficient balance", "insufficient_quota", "insufficient quota", "exceeded your current quota",
                   "exceeded_current_quota", "credit balance is too low", "in good standing", "arrearage",
                   "overdue balance", "account has an overdue", "balance is insufficient", "insufficient funds",
                   "insufficient credit", "insufficient_credits", "quota exceeded", "billing hard limit",
                   "余额不足", "欠费", "请充值", "资源包", "额度已用完", "额度不足"))
            return Kind.Quota;

        // 2) 模型不存在 / 未开通
        if (type == "not_found_error" && message.Contains("model", StringComparison.Ordinal)
            || code is "model_not_found" or "modelnotexist" or "model_not_open" or "modelnotopen"
                or "model_not_available" or "model_not_supported" or "1211" or "invalidendpointormodel.notfound"
            || Has("model not found", "model_not_found", "model not exist", "model_not_exist",
                   "model does not exist", "model doesn't exist", "no such model", "invalid model",
                   "model not available", "model is not available", "model not open", "modelnotopen",
                   "not activated", "unknown model", "unsupported model", "doesnotexist",
                   "未开通", "模型不存在", "不存在该模型", "不支持该模型", "模型不可用", "模型未找到", "没有这个模型"))
            return Kind.Model;

        // 3) 内容审核 / 安全拦截
        if (code is "content_filter" or "datainspectionfailed" or "data_inspection_failed"
                or "content_policy_violation" or "content_blocked" or "1301"
            || type is "content_filter"
            || Has("content_filter", "content filter", "content policy", "content_policy", "safety system",
                   "safety checker", "moderation", "inappropriate", "sensitive content", "sensitivecontent",
                   "data inspection", "content exists risk", "content blocked", "内容审核", "未通过审核",
                   "审核", "违规", "敏感", "不安全", "不合规"))
            return Kind.Content;

        // 4) 上下文 / 输入过长
        if (code is "context_length_exceeded" or "context_length"
            || Has("context_length", "context length", "maximum context", "context window", "too many tokens",
                   "token limit", "input length", "prompt is too long", "input is too long", "reduce the length",
                   "exceeds the maximum length", "上下文", "文本过长", "长度超过", "超出最大长度", "超过最大长度"))
            return Kind.Context;

        // 5) 限流 / 并发
        if (type is "rate_limit_error" or "too_many_requests"
            || code is "rate_limit_exceeded" or "too_many_requests" or "1302"
            || Has("rate limit", "rate_limit", "too many requests", "throttl", "concurrency", "rpm", "tpm",
                   "请求过于频繁", "频率", "并发", "系统繁忙", "server busy"))
            return Kind.Rate;

        // 6) 服务端过载 / 故障
        if (type is "overloaded_error" or "api_error" or "server_error" or "internal_server_error"
            || code is "overloaded_error" or "api_error" or "server_error"
            || Has("overloaded", "service unavailable", "bad gateway", "internal error")
            || status >= 500)
            return Kind.Server;

        // 7) API Key / 鉴权
        if (code is "invalid_api_key" or "invalidapikey" or "authenticationerror" or "authentication_error"
                or "invalidtoken" or "invalid_token" or "unauthorized" or "1000" or "1001"
            || Has("invalid api key", "invalid_api_key", "api_key_invalid", "api key not valid",
                   "incorrect api key", "invalid x-api-key", "invalid api-key", "invalid_api-key",
                   "invalid token", "invalid_token", "invalid authentication", "authentication fails",
                   "authentication_error", "authenticationerror", "unauthorized", "no api key",
                   "missing api key", "api key is required", "api key not provided",
                   "无效的令牌", "令牌无效", "令牌已过期", "密钥无效", "无效的密钥", "鉴权失败", "身份验证失败"))
            return Kind.Auth;

        // 8) 状态码兜底
        return status switch
        {
            401 => Kind.Auth,
            403 => Kind.Permission,
            404 => Kind.Endpoint,
            429 => Kind.Rate,
            400 or 422 => Kind.BadRequest,
            _ => Kind.Unknown,
        };
    }

    private static string Format(Kind kind, int status, string detail, string? badRequestAdvice)
    {
        var (title, advice) = kind switch
        {
            Kind.Quota => ("余额或额度不足", "账户余额 / 额度已用完，请到服务商控制台充值或提额"),
            Kind.Auth => ("API Key 错误", "密钥无效、已过期或没填，检查后重试"),
            Kind.Model => ("模型不可用", "模型名不存在或当前账号未开通，检查模型名与模型列表"),
            Kind.Permission => ("没有权限", "当前 API Key 无权访问该模型或接口"),
            Kind.Rate => ("请求太频繁", "稍后再试，或降低并发与发送频率"),
            Kind.Context => ("上下文过长", "清空或压缩对话内容后重试"),
            Kind.Content => ("内容被拦截", "请求内容没通过审核，调整后重试"),
            Kind.Endpoint => ("接口地址错误", "检查接口地址和接口格式是否填对"),
            Kind.BadRequest => ("请求被拒绝", badRequestAdvice ?? "检查模型名、参数和所填内容"),
            Kind.Server => ("服务端异常", "服务商暂时出错，稍后再试"),
            _ => ("请求失败", ""),
        };

        var text = advice.Length > 0 ? $"{title}：{advice}" : title;
        if (status > 0) text += $"（HTTP {status}）";

        var clean = CleanDetail(detail);
        if (clean.Length > 0 && !text.Contains(clean, StringComparison.OrdinalIgnoreCase))
            text += $" · {clean}";
        return text;
    }

    private static string CleanDetail(string detail)
    {
        if (string.IsNullOrWhiteSpace(detail)) return "";
        var single = detail.Replace('\r', ' ').Replace('\n', ' ').Trim();
        var sb = new StringBuilder(single.Length);
        var lastSpace = false;
        foreach (var ch in single)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (lastSpace) continue;
                lastSpace = true;
                sb.Append(' ');
            }
            else
            {
                lastSpace = false;
                sb.Append(ch);
            }
        }
        var text = sb.ToString();
        return text.Length > MaxDetailLength ? text[..MaxDetailLength] + "…" : text;
    }

    private static string ReadString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static string ReadAny(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return "";
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number => value.GetRawText(),
            _ => "",
        };
    }
}