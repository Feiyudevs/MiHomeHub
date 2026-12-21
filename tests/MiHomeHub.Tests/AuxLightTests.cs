// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using MiHomeHub.Models;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 净烟机这类设备的 light 服务只是一盏灯（on 是独立照明，不是整机电源）：
/// 解析出顶部的照明开关，整机电源仍落在 hood.on，不再只能把整台标成灯具。
/// </summary>
public class AuxLightTests
{
    private const string HoodSpec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:hood:0000783B:xiaomi-jyjp2:1",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:on:00000006:xiaomi-jyjp2:1",
              "format": "bool",
              "access": ["read", "write", "notify"],
              "description": "Switch Status",
              "comment": "开关"
            }
          ]
        },
        {
          "iid": 6,
          "type": "urn:miot-spec-v2:service:light:00007802:xiaomi-jyjp2:1",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:on:00000006:xiaomi-jyjp2:1",
              "format": "bool",
              "access": ["read", "write", "notify"],
              "description": "Switch Status",
              "comment": "照明"
            }
          ],
          "actions": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:action:toggle:00002801:xiaomi-jyjp2:1",
              "description": "Toggle",
              "comment": "开关状态切换"
            }
          ]
        }
      ]
    }
    """;

    [Fact]
    public void Hood_LightServiceGetsTopSwitch_PowerStaysHood()
    {
        var spec = DeviceSpecService.ParseRoot(JsonDocument.Parse(HoodSpec).RootElement);
        var d = new MijiaDevice
        {
            Did = "hood.1",
            SpecType = "urn:miot-spec-v2:device:hood:0000A01B:xiaomi-jyjp2:1",
            IsOnline = true,
        };
        d.ApplyLegacyDefaults();
        d.ApplySpec(spec);

        Assert.True(d.HasPower);
        Assert.Equal(2, d.PowerSiid);
        Assert.Equal(1, d.PowerPiid);

        var light = Assert.Single(d.AuxLights);
        Assert.True(d.HasAuxLights);
        Assert.Equal(6, light.Siid);
        Assert.Equal(1, light.Piid);
        Assert.Equal("照明", light.Label);

        // 整台设备不再提供「标成灯具」
        Assert.False(d.CanMarkAsLight);

        d.ApplyAuxLightStates(new Dictionary<(string, int, int), object?> { [("hood.1", 6, 1)] = true });
        Assert.True(light.IsOn);
        d.ApplyAuxLightStates(new Dictionary<(string, int, int), object?> { [("hood.1", 6, 1)] = false });
        Assert.False(light.IsOn);
    }

    [Fact]
    public void PlainLight_DoesNotGetAuxSwitch()
    {
        var spec = DeviceSpecService.ParseRoot(JsonDocument.Parse("""
        {
          "services": [
            {
              "iid": 2,
              "type": "urn:miot-spec-v2:service:light:00007802:test-bulb:1",
              "properties": [
                {
                  "iid": 1,
                  "type": "urn:miot-spec-v2:property:on:00000006:test-bulb:1",
                  "format": "bool",
                  "access": ["read", "write", "notify"],
                  "description": "Switch Status",
                  "comment": "开关"
                }
              ]
            }
          ]
        }
        """).RootElement);
        var d = new MijiaDevice
        {
            Did = "light.1",
            SpecType = "urn:miot-spec-v2:device:light:0000A001:test-bulb:1",
            IsOnline = true,
        };
        d.ApplyLegacyDefaults();
        d.ApplySpec(spec);

        Assert.False(d.HasAuxLights);
        Assert.True(d.HasPower);
        Assert.Equal(2, d.PowerSiid);
    }
}