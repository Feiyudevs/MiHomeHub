// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 各模型接口的错误体识别：同样一个 401 / 429，余额不足、Key 无效、模型不存在、限流要能分开说清楚。
/// 回包样例取自 DeepSeek、OpenAI、通义、智谱、Gemini、Anthropic 与火山方舟的真实错误格式。
/// </summary>
public class AiApiErrorTests
{
    [Fact]
    public void DeepSeekInsufficientBalance_IsReportedAsQuota()
    {
        var text = AiApiError.Describe(402,
            """{"error":{"message":"Insufficient Balance","type":"unknown_error","param":null,"code":"invalid_request_error"}}""");

        Assert.Contains("余额或额度不足", text);
        Assert.Contains("HTTP 402", text);
        Assert.Contains("Insufficient Balance", text);
    }

    [Fact]
    public void OpenAiInvalidKey_IsReportedAsApiKeyError()
    {
        var text = AiApiError.Describe(401,
            """{"error":{"message":"Incorrect API key provided: sk-xxx.","type":"invalid_request_error","param":null,"code":"invalid_api_key"}}""");

        Assert.Contains("API Key 错误", text);
        Assert.DoesNotContain("余额", text);
    }

    [Fact]
    public void OpenAiInsufficientQuota_On429_IsQuotaNotRateLimit()
    {
        var text = AiApiError.Describe(429,
            """{"error":{"message":"You exceeded your current quota, please check your plan and billing details.","type":"insufficient_quota","param":null,"code":"insufficient_quota"}}""");

        Assert.Contains("余额或额度不足", text);
        Assert.DoesNotContain("请求太频繁", text);
    }

    [Fact]
    public void OpenAiRateLimit_IsReportedAsTooFrequent()
    {
        var text = AiApiError.Describe(429,
            """{"error":{"message":"Rate limit reached for gpt-4o in organization org-x","type":"requests","param":null,"code":"rate_limit_exceeded"}}""");

        Assert.Contains("请求太频繁", text);
    }

    [Fact]
    public void OpenAiModelNotFound_IsReportedAsModelUnavailable()
    {
        var text = AiApiError.Describe(404,
            """{"error":{"message":"The model `gpt-x` does not exist or you do not have access to it.","type":"invalid_request_error","param":null,"code":"model_not_found"}}""");

        Assert.Contains("模型不可用", text);
        Assert.Contains("does not exist", text);
    }

    [Fact]
    public void GeminiInvalidKey_On400_IsRecognizedByMessage()
    {
        var text = AiApiError.Describe(400,
            """{"error":{"code":400,"message":"API key not valid. Please pass a valid API key.","status":"INVALID_ARGUMENT","details":[{"@type":"type.googleapis.com/google.rpc.ErrorInfo","reason":"API_KEY_INVALID"}]}}""");

        Assert.Contains("API Key 错误", text);
    }

    [Fact]
    public void DashScopeArrearage_IsReportedAsQuota()
    {
        var text = AiApiError.Describe(400,
            """{"error":{"message":"Access denied, please make sure your account is in good standing.","type":"Arrearage","param":null,"code":"Arrearage"}}""");

        Assert.Contains("余额或额度不足", text);
    }

    [Fact]
    public void ZhipuInsufficientBalance_IsReportedAsQuota()
    {
        var text = AiApiError.Describe(429,
            """{"error":{"code":"1113","message":"余额不足或无可用资源包,请充值。"}}""");

        Assert.Contains("余额或额度不足", text);
        Assert.Contains("余额不足或无可用资源包", text);
    }

    [Fact]
    public void AnthropicCreditBalance_IsReportedAsQuota()
    {
        var text = AiApiError.Describe(400,
            """{"type":"error","error":{"type":"invalid_request_error","message":"Your credit balance is too low to access the Anthropic API. Please go to Plans & Billing to upgrade or purchase credits."}}""");

        Assert.Contains("余额或额度不足", text);
    }

    [Fact]
    public void VolcengineOverdue_IsReportedAsQuota()
    {
        var text = AiApiError.Describe(403,
            """{"error":{"code":"AccountOverdueError","message":"The request failed because your account has an overdue balance."}}""");

        Assert.Contains("余额或额度不足", text);
        Assert.DoesNotContain("没有权限", text);
    }

    [Fact]
    public void ContentFilter_IsReportedAsBlocked()
    {
        var text = AiApiError.Describe(400,
            """{"error":{"code":"DataInspectionFailed","message":"Input data may contain inappropriate content.","type":"invalid_request_error"}}""");

        Assert.Contains("内容被拦截", text);
    }

    [Fact]
    public void ContextLengthExceeded_IsReportedAsTooLong()
    {
        var text = AiApiError.Describe(400,
            """{"error":{"message":"This model's maximum context length is 128000 tokens. However, your messages resulted in 130000 tokens.","type":"invalid_request_error","code":"context_length_exceeded"}}""");

        Assert.Contains("上下文过长", text);
    }

    [Fact]
    public void Plain404_IsReportedAsEndpointError()
    {
        var text = AiApiError.Describe(404, "404 page not found");

        Assert.Contains("接口地址错误", text);
    }

    [Fact]
    public void ServerError_IsReportedAsServerIssue()
    {
        var text = AiApiError.Describe(503, "<html><body>Service Unavailable</body></html>");

        Assert.Contains("服务端异常", text);
        Assert.Contains("HTTP 503", text);
    }

    [Fact]
    public void AnthropicOverloadedStreamError_IsRecognizedWithoutStatus()
    {
        var text = AiApiError.DescribeBody(
            """{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}""");

        Assert.Contains("服务端异常", text);
        Assert.DoesNotContain("HTTP", text);
    }

    [Fact]
    public void OpenAiStreamError_IsRecognizedWithoutStatus()
    {
        var text = AiApiError.DescribeBody(
            """{"error":{"message":"Insufficient Balance","type":"unknown_error","code":"invalid_request_error"}}""");

        Assert.Contains("余额或额度不足", text);
        Assert.Contains("Insufficient Balance", text);
    }

    [Fact]
    public void ImageBadRequest_UsesDrawingAdvice()
    {
        var text = AiApiError.Describe(400,
            """{"error":{"message":"Invalid size","type":"invalid_request_error"}}""",
            "检查模型名、尺寸或参数是否受支持");

        Assert.Contains("请求被拒绝", text);
        Assert.Contains("检查模型名、尺寸或参数是否受支持", text);
    }

    [Fact]
    public void LongDetail_IsTrimmed()
    {
        var text = AiApiError.Describe(500, new string('x', 400));

        Assert.Contains("…", text);
        Assert.True(text.Length < 260);
    }
}