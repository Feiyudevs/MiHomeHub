// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 极客版地址收敛：独立网关走 80、内置中枢的路由器走 8086，端口丢了就会开到路由器后台（或打不开）。
/// 用户又爱直接粘「http://192.168.31.1:8086/」，这几种写法都必须收敛成同一种。
/// </summary>
public class HubGeekAddressTests
{
    [Theory]
    [InlineData("192.168.31.25", "192.168.31.25")]
    [InlineData("192.168.31.1:8086", "192.168.31.1:8086")]
    [InlineData("http://192.168.31.1:8086/", "192.168.31.1:8086")]
    [InlineData(" http://192.168.31.1:8086/graph/1 ", "192.168.31.1:8086")]
    [InlineData("192.168.31.1:80", "192.168.31.1")]
    [InlineData("10.0.0.1:9999", "10.0.0.1:9999")]
    public void NormalizeAddress_KeepsPortButDropsSchemeAndPath(string input, string expected)
        => Assert.Equal(expected, HubGeek.NormalizeAddress(input));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("miwifi.com")]
    [InlineData("192.168.31")]
    [InlineData("fe80::1")]
    public void NormalizeAddress_RejectsNonLanIPv4(string? input)
        => Assert.Equal("", HubGeek.NormalizeAddress(input));

    [Theory]
    [InlineData("192.168.31.1:8086", "192.168.31.1")]
    [InlineData("http://192.168.31.1:8086/x", "192.168.31.1")]
    [InlineData("192.168.31.25", "192.168.31.25")]
    public void HostOf_AlwaysReturnsBareIp(string input, string expected)
        => Assert.Equal(expected, HubGeek.HostOf(input));

    [Theory]
    [InlineData("192.168.31.1:8086", 8086)]
    [InlineData("http://192.168.31.1:8086/x", 8086)]
    [InlineData("192.168.31.25", 0)]
    [InlineData("192.168.31.25:0", 0)]
    public void PortOf_ReturnsWrittenPortOrZero(string input, int expected)
        => Assert.Equal(expected, HubGeek.PortOf(input));

    [Theory]
    [InlineData("192.168.31.1", 80, "192.168.31.1")]
    [InlineData("192.168.31.1", 8086, "192.168.31.1:8086")]
    [InlineData("192.168.31.1:8086", 8086, "192.168.31.1:8086")]
    public void Qualify_OmitsDefaultPort(string host, int port, string expected)
        => Assert.Equal(expected, HubGeek.Qualify(host, port));

    [Theory]
    [InlineData("", "")]
    [InlineData("192.168.31.25", "http://192.168.31.25")]
    [InlineData("192.168.31.1:8086", "http://192.168.31.1:8086")]
    public void BuildUrl_PassesPortThrough(string address, string expected)
        => Assert.Equal(expected, HubGeek.BuildUrl(address));
}
