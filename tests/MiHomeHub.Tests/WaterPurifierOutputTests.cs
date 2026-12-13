// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 净水器累计制水量的几种叫法：老机型 cumu-flow-out、较新的 accumulated-pure-water-output /
/// ro-flow-total，以及 1200G Pro / q1200 这批的 water-use-details.pure-water-output（按毫升上报）。
/// 只认老名字时整台净水器被当成没有水表，首页用水卡一直是「暂无设备」。
/// </summary>
public class WaterPurifierOutputTests
{
    /// <summary>新机型：制水量在 water-use-details 服务里，名字是 pure-water-output。</summary>
    private const string NewModelSpec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:filter:0000780A:xiaomi-n1200g:1",
          "description": "Filter",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:filter-life-level:0000001E:xiaomi-n1200g:1",
              "format": "uint8",
              "access": ["read", "notify"],
              "unit": "percentage",
              "value-range": [0, 100, 1]
            }
          ]
        },
        {
          "iid": 8,
          "type": "urn:miot-spec-v2:service:water-use-details:0000780B:xiaomi-n1200g:1",
          "description": "Water Use Details",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:pure-water-output:000000B1:xiaomi-n1200g:1",
              "format": "uint32",
              "access": ["read", "notify"],
              "unit": "mL",
              "value-range": [0, 4294967295, 1]
            },
            {
              "iid": 2,
              "type": "urn:miot-spec-v2:property:water-production-time:000000B2:xiaomi-n1200g:1",
              "format": "uint32",
              "access": ["read", "notify"],
              "unit": "seconds",
              "value-range": [0, 4294967295, 1]
            }
          ]
        },
        {
          "iid": 4,
          "type": "urn:miot-spec-v2:service:tds-sensor:0000780C:xiaomi-n1200g:1",
          "description": "TDS Sensor",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:tds-out:000000B3:xiaomi-n1200g:1",
              "format": "uint16",
              "access": ["read", "notify"],
              "value-range": [0, 1000, 1]
            }
          ]
        }
      ]
    }
    """;

    /// <summary>老机型：cumu-flow-out，和新名字同时出现时仍以它为准。</summary>
    private const string BothNamesSpec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:water-purifier:0000780D:xiaomi-lx5:1",
          "description": "Water Purifier",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:cumu-flow-out:000000B4:xiaomi-lx5:1",
              "format": "uint32",
              "access": ["read", "notify"],
              "value-range": [0, 4294967295, 1]
            }
          ]
        },
        {
          "iid": 8,
          "type": "urn:miot-spec-v2:service:water-use-details:0000780B:xiaomi-lx5:1",
          "description": "Water Use Details",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:pure-water-output:000000B1:xiaomi-lx5:1",
              "format": "uint32",
              "access": ["read", "notify"],
              "unit": "mL",
              "value-range": [0, 4294967295, 1]
            }
          ]
        }
      ]
    }
    """;

    private static DeviceSpec Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return DeviceSpecService.Parse(doc.RootElement.GetProperty("services"));
    }

    private static SpecPropertyDef Prop(string name, string unit) => new()
    {
        Siid = 8,
        Piid = 1,
        Name = name,
        Desc = name,
        ServiceName = "water-use-details",
        ServiceDesc = "用水详情",
        Format = "uint32",
        Readable = true,
        Unit = unit
    };

    [Fact]
    public void 新机型从用水详情里认出制水量()
    {
        var spec = Parse(NewModelSpec);
        Assert.Equal("pure-water-output", spec.CumuOutProp?.Name);
        Assert.Equal("mL", spec.CumuOutProp?.Unit);
    }

    [Fact]
    public void 老名字还在时优先用老名字()
    {
        var spec = Parse(BothNamesSpec);
        Assert.Equal("cumu-flow-out", spec.CumuOutProp?.Name);
    }

    [Theory]
    [InlineData("mL", 14740, 14.74)]
    [InlineData("ml", 15820, 15.82)]
    [InlineData("", 14740, 14.74)]
    [InlineData("L", 14.74, 14.74)]
    public void 制水量按单位折成升_没写单位按毫升算(string unit, double raw, double expected)
    {
        var liters = MainViewModel.CumuOutLiters(Prop("pure-water-output", unit), raw);
        Assert.Equal(expected, liters, 3);
    }

    [Fact]
    public void 老名字没写单位也按毫升折()
    {
        Assert.Equal(42.5, MainViewModel.CumuOutLiters(Prop("cumu-flow-out", ""), 42500), 3);
    }
}
