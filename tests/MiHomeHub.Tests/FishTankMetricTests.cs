// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Linq;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.DeviceState;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 智能鱼缸的水温：fish-tank 服务里的 temperature 是水温（米家鱼缸 m100 的 siid=2 / piid=4），
/// 要能进卡片外显、详情读数卡和每拍轮询，但不能被当成室温混进环境概览。
/// </summary>
public class FishTankMetricTests
{
    private static MijiaDevice Device(string specType, string serviceName, string propName = "temperature")
    {
        var d = new MijiaDevice
        {
            Did = "fishtank.1",
            SpecType = specType,
            IsOnline = true,
        };
        d.ApplyLegacyDefaults();
        var spec = new DeviceSpec();
        spec.Properties.Add(new SpecPropertyDef
        {
            Siid = 2,
            Piid = 4,
            Name = propName,
            Desc = "鱼缸当前温度",
            ServiceName = serviceName,
            ServiceDesc = serviceName,
            Format = "int8",
            Readable = true
        });
        d.Spec = spec;
        return d;
    }

    private static MijiaDevice FishTank() =>
        Device("urn:miot-spec-v2:device:fish-tank:0000A0A2:hfjh-m100:3", "fish-tank");

    [Fact]
    public void FishTankTemperature_IsCardMetric()
    {
        var d = FishTank();

        var prop = Assert.Single(CardMetricsCatalog.SelectedProps(d));
        Assert.Equal("temperature", prop.Name);
        Assert.True(CardMetricsCatalog.IsFishTankWaterTemp(d, prop));
    }

    [Fact]
    public void FishTankTemperature_IsDrawerTile()
    {
        var d = FishTank();

        var tile = Assert.Single(CardMetricsCatalog.Candidates(d));
        Assert.Equal("temperature", tile.Name);
    }

    [Fact]
    public void FishTankTemperature_IsPolledEveryTick()
    {
        var query = DeviceStateReader.BuildQuery(new[] { FishTank() }, null, includeMetrics: false, now: 1000);

        Assert.Contains(("fishtank.1", 2, 4), query);
    }

    [Fact]
    public void FishTankTemperature_IsNotAmbientReading()
    {
        Assert.Null(FishTank().Spec!.FindAmbientMetric("temperature"));
    }

    /// <summary>别的设备机身温度（非环境服务）照旧不能上卡片，鱼缸的放行不能把这条规则带松。</summary>
    [Fact]
    public void NonAmbientTemperature_IsNotCardMetric()
    {
        var d = Device("urn:miot-spec-v2:device:humidifier:0000A005:test:1", "humidifier");

        Assert.Empty(CardMetricsCatalog.SelectedProps(d));
    }
}