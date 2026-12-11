// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using MiHomeHub.Models;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 窗帘规格解析：开合度靠 current-position 读、指定开合度靠可写的 target-position 写。
/// 取错 piid 的表现是「滑杆一拖写到了状态位」或「永远读不到位置」，只能靠规格断言钉住。
/// </summary>
public class CurtainSchemaTests
{
    /// <summary>平头熊 crus6 的写法：2/1 电机、2/2 设定位置、2/3 当前位置、2/6 状态。</summary>
    private const string Crus6Spec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:curtain:00007811:090615-crus6:1",
          "description": "Curtain",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:motor-control:00000010:090615-crus6:1",
              "description": "Motor Control",
              "format": "uint8",
              "access": ["write"],
              "value-list": [
                { "value": 0, "description": "Pause" },
                { "value": 1, "description": "Open" },
                { "value": 2, "description": "Close" }
              ]
            },
            {
              "iid": 2,
              "type": "urn:miot-spec-v2:property:target-position:0000003A:090615-crus6:1",
              "description": "Target Position",
              "format": "uint8",
              "access": ["read", "write", "notify"],
              "value-range": [0, 100, 1]
            },
            {
              "iid": 3,
              "type": "urn:miot-spec-v2:property:current-position:0000003B:090615-crus6:1",
              "description": "Current Position",
              "format": "uint8",
              "access": ["read", "notify"],
              "value-range": [0, 100, 1]
            },
            {
              "iid": 6,
              "type": "urn:miot-spec-v2:property:status:00000007:090615-crus6:1",
              "description": "Status",
              "format": "uint8",
              "access": ["read", "notify"],
              "value-list": [
                { "value": 0, "description": "Stop" },
                { "value": 1, "description": "Opening" },
                { "value": 2, "description": "Closing" }
              ]
            }
          ]
        }
      ]
    }
    """;

    private static MijiaDevice Parse(string json)
    {
        var spec = DeviceSpecService.ParseRoot(JsonDocument.Parse(json).RootElement);
        var d = new MijiaDevice
        {
            Did = "curtain.1",
            SpecType = "urn:miot-spec-v2:device:curtain:0000A00C:090615-crus6:1",
            IsOnline = true,
        };
        d.ApplyLegacyDefaults();
        d.ApplySpec(spec);
        return d;
    }

    [Fact]
    public void Crus6_ResolvesMotorPositionAndTarget()
    {
        var d = Parse(Crus6Spec);
        var schema = d.CurtainSchema;

        Assert.NotNull(schema);
        Assert.True(schema!.HasMotor);
        Assert.Equal(2, schema.MotorSiid);
        Assert.Equal(1, schema.MotorPiid);
        Assert.Equal(0, schema.PauseValue);
        Assert.Equal(1, schema.OpenValue);
        Assert.Equal(2, schema.CloseValue);

        Assert.True(schema.HasPosition);
        Assert.Equal(2, schema.PositionSiid);
        Assert.Equal(3, schema.PositionPiid);

        Assert.True(schema.HasTarget);
        Assert.Equal(2, schema.TargetSiid);
        Assert.Equal(2, schema.TargetPiid);
        Assert.Equal(0, schema.TargetMin);
        Assert.Equal(100, schema.TargetMax);
        Assert.True(d.CanSetCurtainPosition);
    }

    [Fact]
    public void ReadOnlyTarget_IsNotWritable()
    {
        // 个别型号把 target-position 当状态回显（只读）：不能拿来下发
        var json = """
        {
          "services": [
            {
              "iid": 2,
              "type": "urn:miot-spec-v2:service:curtain:00007811:test:1",
              "properties": [
                {
                  "iid": 1,
                  "type": "urn:miot-spec-v2:property:motor-control:00000010:test:1",
                  "format": "uint8",
                  "access": ["write"],
                  "value-list": [
                    { "value": 0, "description": "Stop" },
                    { "value": 1, "description": "Open" },
                    { "value": 2, "description": "Close" }
                  ]
                },
                {
                  "iid": 2,
                  "type": "urn:miot-spec-v2:property:target-position:0000003A:test:1",
                  "format": "uint8",
                  "access": ["read", "notify"],
                  "value-range": [0, 100, 1]
                },
                {
                  "iid": 3,
                  "type": "urn:miot-spec-v2:property:current-position:0000003B:test:1",
                  "format": "uint8",
                  "access": ["read", "notify"],
                  "value-range": [0, 100, 1]
                }
              ]
            }
          ]
        }
        """;

        var d = Parse(json);
        Assert.True(d.CurtainSchema!.HasPosition);
        Assert.False(d.CurtainSchema.HasTarget);
        Assert.False(d.CanSetCurtainPosition);
    }

    [Fact]
    public void OldCurtainWithoutTarget_KeepsOpenCloseOnly()
    {
        var json = """
        {
          "services": [
            {
              "iid": 2,
              "type": "urn:miot-spec-v2:service:curtain:00007811:test:1",
              "properties": [
                {
                  "iid": 1,
                  "type": "urn:miot-spec-v2:property:motor-control:00000010:test:1",
                  "format": "uint8",
                  "access": ["write"],
                  "value-list": [
                    { "value": 0, "description": "Stop" },
                    { "value": 1, "description": "Open" },
                    { "value": 2, "description": "Close" }
                  ]
                },
                {
                  "iid": 6,
                  "type": "urn:miot-spec-v2:property:current-position:0000003B:test:1",
                  "format": "uint8",
                  "access": ["read"],
                  "value-range": [0, 100, 1]
                }
              ]
            }
          ]
        }
        """;

        var d = Parse(json);
        Assert.True(d.CurtainSchema!.HasPosition);
        Assert.Equal(6, d.CurtainSchema.PositionPiid);
        Assert.False(d.CurtainSchema.HasTarget);
        Assert.False(d.CanSetCurtainPosition);
    }
}
