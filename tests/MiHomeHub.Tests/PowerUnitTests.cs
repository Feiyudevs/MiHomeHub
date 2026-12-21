// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Linq;
using System.Text.Json;
using MiHomeHub.Models;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 功率读数：米家智能插座2 蓝牙网关版（chuangmi.plug.212a01）的规格值域写成 0~6553500，
/// 实际按整数瓦上报；不能按值域上限折 0.01，否则 540W 会显示成 5.4W。
/// </summary>
public class PowerUnitTests
{
    private static DeviceSpec SocketSpec(string format, string range, string unit, string comment)
    {
        var json = $$"""
        [
          {
            "iid": 5,
            "type": "urn:miot-spec-v2:service:power-consumption:00007807:example-plug:1",
            "description": "Power Consumption",
            "properties": [
              {
                "iid": 6,
                "type": "urn:miot-spec-v2:property:electric-power:00000066:example-plug:1",
                "description": "Electric Power",
                "format": "{{format}}",
                "unit": "{{unit}}",
                "access": ["read", "notify"],
                "value-range": [{{range}}],
                "comment": "{{comment}}"
              }
            ]
          }
        ]
        """;
        using var doc = JsonDocument.Parse(json);
        return DeviceSpecService.Parse(doc.RootElement);
    }

    [Theory]
    [InlineData(540, "540W")]
    [InlineData(0, "0W")]
    [InlineData(2500, "2500W")]
    public void Plug2_HugeRangeButWholeWatts_ReadsActualWattage(double raw, string expected)
    {
        var spec = SocketSpec("uint32", "0, 6553500, 1", "watt", "电功率");
        var prop = spec.Properties.Single(p => p.Name == "electric-power");
        Assert.Equal(1, prop.ValueScale);
        Assert.Equal(expected, CardMetricsCatalog.FormatValue(prop, raw));
    }

    [Fact]
    public void CommentDeclaredCentiwatt_StillScales()
    {
        var spec = SocketSpec("uint32", "0, 4294967295, 1", "watt", "电功率（单位：0.01W）");
        var prop = spec.Properties.Single(p => p.Name == "electric-power");
        Assert.Equal(0.01, prop.ValueScale);
        Assert.Equal("540W", CardMetricsCatalog.FormatValue(prop, 54000));
    }

    [Fact]
    public void IntegerFormatFractionalStep_StillScales()
    {
        var spec = SocketSpec("uint32", "0, 100000, 0.1", "watt", "电功率");
        var prop = spec.Properties.Single(p => p.Name == "electric-power");
        Assert.Equal(0.1, prop.ValueScale);
        Assert.Equal("540W", CardMetricsCatalog.FormatValue(prop, 5400));
    }
}