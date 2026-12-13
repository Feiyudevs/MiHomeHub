// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using MiHomeHub.Services.CameraMedia;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 画面走内网还是云端，要看媒体真正的对端地址：同一内网里让云端问一句端口、
/// 画面照样直连的不能算云端（这正是「只开局域网却显示云端」的来历）。
/// </summary>
public class CameraLanAddressTests
{
    [Theory]
    [InlineData("192.168.31.254:10926", "192.168.31.254", true)]   // 摄像机的内网地址
    [InlineData("192.168.31.77:32108", "192.168.31.254", true)]    // 同网段别的地址
    [InlineData("10.4.2.9:5000", "", true)]                        // 另一段私网
    [InlineData("172.20.1.3:5000", "", true)]
    [InlineData("203.0.113.9:5000", "", false)]                    // 公网：走云端
    [InlineData("198.18.0.5:1234", "", false)]                     // 代理 TUN 假地址
    [InlineData("127.0.0.1:80", "", false)]
    public void IsLanAddress_TellsLocalFromCloud(string peer, string cameraIp, bool expected)
    {
        Assert.True(CameraGo2Rtc.TryPeerIp(peer, out var ip));
        Assert.Equal(expected, CameraGo2Rtc.IsLanAddress(ip, cameraIp));
    }

    [Theory]
    [InlineData("192.168.31.254:10926", "192.168.31.254")]
    [InlineData("192.168.31.254", "192.168.31.254")]
    [InlineData("[fe80::1%12]:9000", "fe80::1")]
    public void TryPeerIp_DropsPortAndScope(string peer, string expected)
    {
        Assert.True(CameraGo2Rtc.TryPeerIp(peer, out var ip));
        Assert.Equal(expected, ip.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData(":10926")]
    [InlineData("camera.local:80")]
    public void TryPeerIp_RejectsNonAddress(string peer)
        => Assert.False(CameraGo2Rtc.TryPeerIp(peer, out _));
}
