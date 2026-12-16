// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.ViewModels;
using Xunit;

namespace MiHomeHub.Tests;

public class CameraAlertRetryTests
{
    [Theory]
    [InlineData(true, false, false, "连接失败", true)]
    [InlineData(true, false, true, "连接失败", false)]
    [InlineData(true, false, false, "", false)]
    [InlineData(false, false, false, "连接失败", false)]
    [InlineData(false, true, false, "连接失败", false)]
    [InlineData(true, true, false, "连接失败", false)]
    public void OnlyFailedIdleMiniWindowCanRestart(bool mini, bool review, bool busy, string error, bool retry)
        => Assert.Equal(retry, CameraPlayerVm.ShouldRetryAlert(mini, review, busy, error, 1_000, 0));

    [Fact]
    public void RepeatedAlertsDuringCooldownDoNotStartAnotherStream()
    {
        const long retryAt = 25_000;
        Assert.False(CameraPlayerVm.ShouldRetryAlert(true, false, false, "连接失败", 24_999, retryAt));
        Assert.True(CameraPlayerVm.ShouldRetryAlert(true, false, false, "连接失败", 25_000, retryAt));
    }
}
