// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using System.Linq;
using MiHomeHub.Models;
using MiHomeHub.Services.DeviceState;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 状态轮询的取数清单：哪些设备、哪些属性该读。错了的表现是「卡片状态不跟手」或「每拍白读一堆」，
/// 不会抛异常，只能靠这类断言钉住。
/// </summary>
public class DeviceStateReaderTests
{
    private static MijiaDevice Light(string did, bool online = true)
    {
        var d = new MijiaDevice
        {
            Did = did,
            SpecType = "urn:miot-spec-v2:device:light:0000A001:test:1",
            IsOnline = online,
        };
        d.ApplyLegacyDefaults();
        return d;
    }

    private static List<(string Did, int Siid, int Piid)> Build(
        IEnumerable<MijiaDevice> devices, bool includeMetrics = false, MijiaDevice? drawer = null, long now = 1000)
        => DeviceStateReader.BuildQuery(devices, drawer, includeMetrics, now);

    [Fact]
    public void OnlineLight_ReadsItsPower()
    {
        var query = Build(new[] { Light("light.1") });

        var key = Assert.Single(query);
        Assert.Equal("light.1", key.Did);
        Assert.Equal(2, key.Siid);
        Assert.Equal(1, key.Piid);
    }

    [Fact]
    public void OfflineDevice_IsSkipped()
    {
        Assert.Empty(Build(new[] { Light("light.1", online: false) }));
    }

    [Fact]
    public void DeviceInSuppressionWindow_IsSkipped()
    {
        var d = Light("light.1");
        d.PendingUntilMs = 5000;   // 刚下发过指令，5 秒内不回读
        Assert.Empty(Build(new[] { d }, now: 1000));
    }

    [Fact]
    public void SameDid_IsOnlyRequestedOnce()
    {
        var device = Light("light.1");
        var query = Build(new[] { device, device });
        Assert.Single(query);
    }

    [Fact]
    public void CurtainPositionKey_IsNullForNonCurtain()
    {
        Assert.Null(DeviceStateReader.CurtainPositionKey(Light("light.1")));
    }

    [Fact]
    public void IncludeMetrics_DoesNotInventKeysWithoutSpec()
    {
        var without = Build(new[] { Light("light.1") });
        var with = Build(new[] { Light("light.1") }, includeMetrics: true);
        Assert.Equal(without.Count, with.Count);
    }
}
