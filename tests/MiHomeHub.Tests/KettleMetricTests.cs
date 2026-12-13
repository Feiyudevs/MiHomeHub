// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Linq;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.DeviceState;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 电水壶的水温：kettle 服务里的 temperature 是水温，要能进卡片外显、详情读数卡和每拍轮询，
/// 但不能被当成室温混进环境概览。
/// </summary>
public class KettleMetricTests
{
    private static MijiaDevice Device(string specType, string serviceName, string propName = "temperature")
    {
        var d = new MijiaDevice
        {
            Did = "kettle.1",
            SpecType = specType,
            IsOnline = true,
        };
        d.ApplyLegacyDefaults();
        var spec = new DeviceSpec();
        spec.Properties.Add(new SpecPropertyDef
        {
            Siid = 2,
            Piid = 1,
            Name = propName,
            Desc = "温度",
            ServiceName = serviceName,
            ServiceDesc = serviceName,
            Format = "float",
            Readable = true
        });
        d.Spec = spec;
        return d;
    }

    private static MijiaDevice Kettle() =>
        Device("urn:miot-spec-v2:device:kettle:0000A009:test:1", "kettle");

    [Fact]
    public void KettleTemperature_IsCardMetric()
    {
        var d = Kettle();

        var prop = Assert.Single(CardMetricsCatalog.SelectedProps(d));
        Assert.Equal("temperature", prop.Name);
        Assert.True(CardMetricsCatalog.IsKettleWaterTemp(d, prop));
    }

    [Fact]
    public void KettleTemperature_IsDrawerTile()
    {
        var d = Kettle();

        var tile = Assert.Single(CardMetricsCatalog.Candidates(d));
        Assert.Equal("temperature", tile.Name);
    }

    [Fact]
    public void KettleTemperature_IsPolledEveryTick()
    {
        var query = DeviceStateReader.BuildQuery(new[] { Kettle() }, null, includeMetrics: false, now: 1000);

        Assert.Contains(("kettle.1", 2, 1), query);
    }

    [Fact]
    public void KettleTemperature_IsNotAmbientReading()
    {
        Assert.Null(Kettle().Spec!.FindAmbientMetric("temperature"));
    }

    /// <summary>别的设备机身温度（非环境服务）照旧不能上卡片，水壶的放行不能把这条规则带松。</summary>
    [Fact]
    public void NonAmbientTemperature_IsNotCardMetric()
    {
        var d = Device("urn:miot-spec-v2:device:humidifier:0000A005:test:1", "humidifier");

        Assert.Empty(CardMetricsCatalog.SelectedProps(d));
    }
}
