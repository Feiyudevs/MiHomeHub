// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 「这个模型收不收图」的判定：拦错会让能发图的模型点不动，放错只是多一次服务端报错，
/// 所以这里只允许明确纯文本的模型被判 false。
/// </summary>
public class AiVisionTests
{
    [Theory]
    [InlineData("gpt-4o")]
    [InlineData("gpt-5.5")]
    [InlineData("claude-sonnet-4-5")]
    [InlineData("gemini-2.5-pro")]
    [InlineData("qwen2.5-vl-72b")]
    [InlineData("glm-4v-plus")]
    [InlineData("doubao-1.5-vision-pro")]
    [InlineData("o3")]
    [InlineData("deepseek-flash")]
    public void KnownVisionModels_AreSupported(string model) => Assert.True(AiVision.Supports(model));

    [Theory]
    [InlineData("deepseek-reasoner")]
    [InlineData("deepseek-v4-pro")]
    [InlineData("qwen-max")]
    [InlineData("qwen-plus")]
    [InlineData("glm-4-plus")]
    [InlineData("moonshot-v1-8k")]
    [InlineData("doubao-pro-32k")]
    [InlineData("o3-mini")]
    public void KnownTextOnlyModels_AreRejected(string model) => Assert.False(AiVision.Supports(model));

    [Fact]
    public void UnknownModel_IsAllowed()
        => Assert.True(AiVision.Supports("my-custom-gateway-v2"));

    [Fact]
    public void EmptyModel_IsRejected()
        => Assert.False(AiVision.Supports(""));
}
