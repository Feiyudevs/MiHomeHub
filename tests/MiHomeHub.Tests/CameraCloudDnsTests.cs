// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using MiHomeHub.Services.CameraMedia;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 云端接口域名解析成什么样就说明路由器在拦：小米路由器「安全防火墙」把 api.io.mi.com
/// 指到自己的 127.8.0.1，界面一切正常、只有画面打不开。这里把几种解析结果钉住。
/// </summary>
public class CameraCloudDnsTests
{
    [Theory]
    [InlineData("127.8.0.1", "Hijacked")]    // 小米路由器现场反馈的这个地址
    [InlineData("127.0.0.1", "Hijacked")]
    [InlineData("0.0.0.0", "Hijacked")]
    [InlineData("169.254.1.1", "Hijacked")]
    [InlineData("192.168.31.1", "Hijacked")]  // 路由器把自己的内网地址填给域名
    [InlineData("10.0.0.5", "Hijacked")]
    [InlineData("172.20.1.3", "Hijacked")]
    [InlineData("198.18.1.16", "Proxy")]      // 代理 / VPN 的 TUN 假地址
    [InlineData("203.0.113.9", "Ok")]
    [InlineData("1.2.3.4", "Ok")]
    public void Classify_TellsHijackFromRealAddress(string ip, string expected)
        => Assert.Equal(expected, CameraCloudDns.Classify(IPAddress.Parse(ip)).ToString());

    [Fact]
    public void CloudUsable_OnlyRefusesHijacked()
    {
        Assert.False(new CameraCloudDns.Result(CameraCloudDns.Status.Hijacked, "127.8.0.1").CloudUsable);
        // 代理 TUN 照试不误：TUN 会把流量接走，很多机器上这样反而能通
        Assert.True(new CameraCloudDns.Result(CameraCloudDns.Status.Proxy, "198.18.1.16").CloudUsable);
        Assert.True(new CameraCloudDns.Result(CameraCloudDns.Status.Ok, "203.0.113.9").CloudUsable);
        // 探不到（离线 / 解析超时）不臆断，仍按能用处理
        Assert.True(CameraCloudDns.Result.Unknown.CloudUsable);
    }

    [Fact]
    public void Result_TextNamesTheAddress()
        => Assert.Equal("路由器把 api.io.mi.com 解析成了 127.8.0.1",
            new CameraCloudDns.Result(CameraCloudDns.Status.Hijacked, "127.8.0.1").Text);
}
