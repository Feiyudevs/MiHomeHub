// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Services.ThirdParty.Midea;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 美居云端登录的离线校验：期望值由 midea_ac_lan 的 MeijuCloud 公式独立算出，
/// 用来钉死 deviceId / 两种密码 / 请求签名 / udpid 的字节序，避免签名错了还去撞账号。
/// </summary>
public sealed class MideaCloudTests
{
    [Fact]
    public void DerivesDeviceIdFromAccount()
    {
        Assert.Equal("0cc899b1e4de7fc2", MideaCloudClient.DeviceIdOf("13800000000"));
    }

    [Fact]
    public void EncryptsLoginPassword()
    {
        Assert.Equal("a9be7537d4b4c077c454f40482d5b9947bbab3e4a4c90b38e6ddd1c9a73f0406",
            MideaCloudClient.EncryptPassword("abcdef0123456789", "Passw0rd!"));
    }

    [Fact]
    public void EncryptsIamPassword()
    {
        Assert.Equal("1910efa2365ca60c63d421f81a441bfa", MideaCloudClient.EncryptIamPassword("Passw0rd!"));
    }

    [Fact]
    public void SignsRequestBody()
    {
        const string body = "{\"udpid\": \"00112233445566778899aabbccddeeff\"}";
        Assert.Equal("fff63eb325b6fae1dc71cb1c36b034bd577992d63e4691b5d246e878a773fb1e",
            MideaCloudClient.Sign(body, "1765600000"));
    }

    [Fact]
    public void ComputesUdpIdForBothEndians()
    {
        Assert.Equal("a3ae1572b5aae1e1f9aa1bd39566dcaa", MideaCloudClient.UdpId(15393162840672, 1));
        Assert.Equal("d3ac621dd9a5088a53ca8e926e03b28b", MideaCloudClient.UdpId(15393162840672, 2));
    }
}
