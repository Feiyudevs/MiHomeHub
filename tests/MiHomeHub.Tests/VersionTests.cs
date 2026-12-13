// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Services.Setup;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 版本归一化与比较：更新链路上「明明有新版本却不提示」「同版本反复提示」都是这类判断错了。
/// </summary>
public class VersionTests
{
    [Theory]
    [InlineData("1.1.3.0", "1.1.3")]
    [InlineData(" 1.1.3 ", "1.1.3")]
    [InlineData("1.1.3", "1.1.3")]
    public void NormalizeVersion_KeepsMajorMinorPatch(string input, string expected)
        => Assert.Equal(expected, SetupFiles.NormalizeVersion(input));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void NormalizeVersion_ReturnsNullForBlank(string? input)
        => Assert.Null(SetupFiles.NormalizeVersion(input));

    [Theory]
    [InlineData("1.1.3", "1.1.10", -1)]
    [InlineData("1.1.10", "1.1.3", 1)]
    [InlineData("1.1.3", "1.1.3.0", 0)]
    [InlineData("2.0", "1.9.9", 1)]
    [InlineData("1.0.0", "1.0.0", 0)]
    public void CompareVersions_HandlesMissingSegments(string a, string b, int expected)
        => Assert.Equal(expected, System.Math.Sign(SetupFiles.CompareVersions(a, b)));

    [Fact]
    public void CompareVersions_TreatsNullAsZero()
    {
        Assert.True(SetupFiles.CompareVersions(null, "0.0.1") < 0);
        Assert.Equal(0, SetupFiles.CompareVersions(null, "0.0.0"));
    }
}
