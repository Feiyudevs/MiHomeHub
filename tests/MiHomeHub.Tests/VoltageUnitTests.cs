// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Linq;
using System.Text.Json;
using MiHomeHub.Models;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 电压读数：规格单位写 V，固件却按 mV / 0.01V 上报（鱼缸龟缸插座报 227691），
/// 卡片与详情读数都要折回市电范围，不能显示成「227691V」。
/// </summary>
public class VoltageUnitTests
{
    private static DeviceSpec SocketSpec(string? unit)
    {
        var unitJson = unit == null ? "" : $", \"unit\": \"{unit}\"";
        var json = $$"""
        [
          {
            "iid": 2,
            "type": "urn:miot-spec-v2:service:switch:00007800:example-plug:1",
            "description": "Switch",
            "properties": [
              {
                "iid": 1,
                "type": "urn:miot-spec-v2:property:voltage:00000009:example-plug:1",
                "description": "Voltage",
                "format": "uint32",
                "access": ["read", "notify"]{{unitJson}},
                "comment": "电压"
              }
            ]
          }
        ]
        """;
        using var doc = JsonDocument.Parse(json);
        return DeviceSpecService.Parse(doc.RootElement);
    }

    [Theory]
    [InlineData(227691, "227.7V")]
    [InlineData(224985, "225V")]
    [InlineData(22769, "227.7V")]
    [InlineData(2276, "227.6V")]
    [InlineData(220, "220V")]
    [InlineData(0, "0V")]
    public void Voltage_MislabeledRawValue_FoldsBackToMainsRange(double raw, string expected)
    {
        var prop = SocketSpec("volt").Properties.Single(p => p.Name == "voltage");
        Assert.Equal(expected, CardMetricsCatalog.FormatValue(prop, raw));
    }

    [Fact]
    public void Voltage_DeclaredMillivolts_StillReadsCorrectly()
    {
        var prop = SocketSpec("mv").Properties.Single(p => p.Name == "voltage");
        Assert.Equal("227.7V", CardMetricsCatalog.FormatValue(prop, 227691));
    }
}
