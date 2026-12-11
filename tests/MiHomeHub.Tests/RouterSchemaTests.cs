// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Models;
using Xunit;

namespace MiHomeHub.Tests;

public class RouterSchemaTests
{
    [Theory]
    [InlineData(-1, "—")]
    [InlineData(0, "0 分钟")]
    [InlineData(59, "59 分钟")]
    [InlineData(60, "1 小时")]
    [InlineData(61, "1 小时 1 分")]
    [InlineData(1440, "1 天")]
    [InlineData(1500, "1 天 1 小时")]
    public void FormatOnlineTime_UsesReadableUnits(int minutes, string expected) =>
        Assert.Equal(expected, RouterSchema.FormatOnlineTime(minutes));

    [Fact]
    public void ApplyLocal_FillsWifiIpAndRunState_WhenCloudHasNothing()
    {
        var schema = new RouterSchema();

        schema.ApplyLocal("192.168.31.1", "Liang / Liang_5G", reachable: true);

        Assert.Equal("192.168.31.1", schema.IpText);
        Assert.Equal("Liang / Liang_5G", schema.WifiNameText);
        Assert.Equal("—", schema.RunStateText);
        Assert.True(schema.HasInfoValue);
    }

    [Fact]
    public void ApplyLocal_DoesNothing_WhenRouterIsNotReachable()
    {
        var schema = new RouterSchema();

        schema.ApplyLocal("192.168.31.1", "Liang", reachable: false);

        Assert.Equal("—", schema.IpText);
        Assert.Equal("—", schema.WifiNameText);
        Assert.Equal("—", schema.RunStateText);
        Assert.False(schema.HasInfoValue);
    }
}
