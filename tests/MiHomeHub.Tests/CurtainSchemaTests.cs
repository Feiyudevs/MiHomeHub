// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Linq;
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

    /// <summary>左右分控：标准写法是「总控 + 左帘 + 右帘」三个 curtain 服务，靠服务描述区分。</summary>
    private const string LeftRightSpec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:curtain:00007811:test:1",
          "description": "Curtain",
          "properties": [
            { "iid": 1, "type": "urn:miot-spec-v2:property:motor-control:00000010:test:1", "format": "uint8", "access": ["write"],
              "value-list": [{ "value": 0, "description": "Pause" }, { "value": 1, "description": "Open" }, { "value": 2, "description": "Close" }] },
            { "iid": 2, "type": "urn:miot-spec-v2:property:target-position:0000003A:test:1", "format": "uint8", "access": ["read", "write"], "value-range": [0, 100, 1] },
            { "iid": 3, "type": "urn:miot-spec-v2:property:current-position:0000003B:test:1", "format": "uint8", "access": ["read"], "value-range": [0, 100, 1] }
          ]
        },
        {
          "iid": 3,
          "type": "urn:miot-spec-v2:service:curtain:00007811:test:1",
          "description": "Left curtain",
          "properties": [
            { "iid": 1, "type": "urn:miot-spec-v2:property:motor-control:00000010:test:1", "format": "uint8", "access": ["write"],
              "value-list": [{ "value": 0, "description": "Pause" }, { "value": 1, "description": "Open" }, { "value": 2, "description": "Close" }] },
            { "iid": 2, "type": "urn:miot-spec-v2:property:target-position:0000003A:test:1", "format": "uint8", "access": ["read", "write"], "value-range": [0, 100, 1] },
            { "iid": 3, "type": "urn:miot-spec-v2:property:current-position:0000003B:test:1", "format": "uint8", "access": ["read"], "value-range": [0, 100, 1] }
          ]
        },
        {
          "iid": 4,
          "type": "urn:miot-spec-v2:service:curtain:00007811:test:1",
          "description": "Right curtain",
          "properties": [
            { "iid": 1, "type": "urn:miot-spec-v2:property:motor-control:00000010:test:1", "format": "uint8", "access": ["write"],
              "value-list": [{ "value": 0, "description": "Pause" }, { "value": 1, "description": "Open" }, { "value": 2, "description": "Close" }] },
            { "iid": 2, "type": "urn:miot-spec-v2:property:target-position:0000003A:test:1", "format": "uint8", "access": ["read", "write"], "value-range": [0, 100, 1] },
            { "iid": 3, "type": "urn:miot-spec-v2:property:current-position:0000003B:test:1", "format": "uint8", "access": ["read"], "value-range": [0, 100, 1] }
          ]
        }
      ]
    }
    """;

    [Fact]
    public void LeftRightCurtain_ResolvesPrimaryPlusTwoChannels()
    {
        var d = Parse(LeftRightSpec);
        var schema = d.CurtainSchema;

        Assert.NotNull(schema);
        Assert.True(schema!.IsMultiMotor);
        Assert.True(schema.HasPrimary);
        Assert.Equal(3, schema.Channels.Count);
        Assert.Equal(2, d.CurtainSubChannels.Count);

        Assert.True(schema.Channels[0].IsPrimary);
        Assert.Equal("总控", schema.Channels[0].Label);
        Assert.Equal(2, schema.Channels[0].Siid);
        Assert.Equal(2, schema.MotorSiid);

        Assert.Equal("左帘", schema.Channels[1].Label);
        Assert.Equal(3, schema.Channels[1].Siid);
        Assert.Equal(3, schema.Channels[1].MotorSiid);

        Assert.Equal("右帘", schema.Channels[2].Label);
        Assert.Equal(4, schema.Channels[2].Siid);

        // 整体滑杆让位给两条分控，各自都有位置与设定位置
        Assert.False(d.CanSetCurtainPosition);
        Assert.True(schema.Channels.All(c => c.HasPosition && c.HasTarget));
        Assert.Equal(new[] { (3, 3), (4, 3) }, d.CurtainSubChannels.Select(c => (c.PositionSiid, c.PositionPiid)));
    }

    /// <summary>前后双排：厂商可能只给「前帘 + 后帘」两个服务，没有总控，两条各控各的。</summary>
    [Fact]
    public void FrontRearCurtainWithoutPrimary_ExposesBothChannels()
    {
        const string json = """
        {
          "services": [
            {
              "iid": 3,
              "type": "urn:miot-spec-v2:service:curtain:00007811:test:1",
              "description": "Front curtain",
              "properties": [
                { "iid": 1, "type": "urn:miot-spec-v2:property:motor-control:00000010:test:1", "format": "uint8", "access": ["write"],
                  "value-list": [{ "value": 0, "description": "Pause" }, { "value": 1, "description": "Open" }, { "value": 2, "description": "Close" }] },
                { "iid": 2, "type": "urn:miot-spec-v2:property:target-position:0000003A:test:1", "format": "uint8", "access": ["read", "write"], "value-range": [0, 100, 1] },
                { "iid": 3, "type": "urn:miot-spec-v2:property:current-position:0000003B:test:1", "format": "uint8", "access": ["read"], "value-range": [0, 100, 1] }
              ]
            },
            {
              "iid": 4,
              "type": "urn:miot-spec-v2:service:curtain:00007811:test:1",
              "description": "Rear curtain",
              "properties": [
                { "iid": 1, "type": "urn:miot-spec-v2:property:motor-control:00000010:test:1", "format": "uint8", "access": ["write"],
                  "value-list": [{ "value": 0, "description": "Pause" }, { "value": 1, "description": "Open" }, { "value": 2, "description": "Close" }] },
                { "iid": 2, "type": "urn:miot-spec-v2:property:target-position:0000003A:test:1", "format": "uint8", "access": ["read", "write"], "value-range": [0, 100, 1] },
                { "iid": 3, "type": "urn:miot-spec-v2:property:current-position:0000003B:test:1", "format": "uint8", "access": ["read"], "value-range": [0, 100, 1] }
              ]
            }
          ]
        }
        """;

        var d = Parse(json);
        var schema = d.CurtainSchema;

        Assert.NotNull(schema);
        Assert.True(schema!.IsMultiMotor);
        Assert.False(schema.HasPrimary);
        Assert.Equal(2, schema.Channels.Count);
        Assert.Equal(2, d.CurtainSubChannels.Count);
        Assert.Equal("前帘", schema.Channels[0].Label);
        Assert.Equal("后帘", schema.Channels[1].Label);
        Assert.False(d.ShowCurtainOverallControls);
    }

    /// <summary>
    /// NOVO 前后双排（novo.curtain.e65）的真实写法：前帘走 standard 的 curtain 服务，
    /// 后帘挂在厂商自己的 urn:novo-spec 下、服务短名叫 rear-curtain。
    /// 服务名带方向词时也要认成第二台电机，否则整台设备只剩前帘，后帘怎么点都不动。
    /// </summary>
    private const string NovoCurtinE65Spec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:curtain:00007816:novo-e65:1:0000D031",
          "description": "Curtain",
          "properties": [
            { "iid": 1, "type": "urn:miot-spec-v2:property:motor-control:00000038:novo-e65:1:0000D031", "format": "uint8", "access": ["write"],
              "value-list": [{ "value": 0, "description": "Pause" }, { "value": 1, "description": "Open" }, { "value": 2, "description": "Close" }] },
            { "iid": 3, "type": "urn:miot-spec-v2:property:current-position:00000039:novo-e65:1:0000D031", "format": "uint8", "access": ["read", "notify"], "value-range": [0, 100, 1] },
            { "iid": 4, "type": "urn:miot-spec-v2:property:target-position:0000003A:novo-e65:1:0000D031", "format": "uint8", "access": ["read", "write", "notify"], "value-range": [0, 100, 1] }
          ]
        },
        {
          "iid": 4,
          "type": "urn:novo-spec:service:rear-curtain:00007801:novo-e65:1",
          "description": "rear-curtain",
          "properties": [
            { "iid": 1, "type": "urn:novo-spec:property:motor-control:00000001:novo-e65:1", "format": "uint8", "access": ["write"],
              "value-list": [{ "value": 0, "description": "Pause" }, { "value": 1, "description": "Open" }, { "value": 2, "description": "Close" }] },
            { "iid": 5, "type": "urn:novo-spec:property:current-position:00000004:novo-e65:1", "format": "uint8", "access": ["read", "notify"], "value-range": [0, 100, 1] },
            { "iid": 6, "type": "urn:novo-spec:property:target-position:00000005:novo-e65:1", "format": "uint8", "access": ["read", "write", "notify"], "value-range": [0, 100, 1] }
          ]
        }
      ]
    }
    """;

    [Fact]
    public void NovoCurtinE65_ResolvesFrontAndRearAsSeparateChannels()
    {
        var d = Parse(NovoCurtinE65Spec);
        var schema = d.CurtainSchema;

        Assert.NotNull(schema);
        Assert.True(schema!.IsMultiMotor);
        // 两片帘没有总控：整机按键让位，面板只铺前帘 / 后帘两条
        Assert.False(schema.HasPrimary);
        Assert.False(d.ShowCurtainOverallControls);
        Assert.Equal(2, d.CurtainSubChannels.Count);

        var front = schema.Channels[0];
        Assert.Equal("前帘", front.Label);
        Assert.Equal("front", front.Key);
        Assert.Equal(2, front.MotorSiid);
        Assert.Equal(3, front.PositionPiid);
        Assert.Equal(4, front.TargetPiid);

        var rear = schema.Channels[1];
        Assert.Equal("后帘", rear.Label);
        Assert.Equal("rear", rear.Key);
        Assert.Equal(4, rear.MotorSiid);
        Assert.Equal(1, rear.MotorPiid);
        Assert.Equal(5, rear.PositionPiid);
        Assert.Equal(6, rear.TargetPiid);

        Assert.True(schema.Channels.All(c => c.HasPosition && c.HasTarget && c.CanSetPosition));
    }

    [Fact]
    public void MultiMotor_PollKeys_IncludeEveryChannelPosition()
    {
        var d = Parse(LeftRightSpec);
        var keys = MiHomeHub.Services.DeviceState.DeviceStateReader.CurtainPositionKeys(d).ToList();

        Assert.Equal(new[] { (2, 3), (3, 3), (4, 3) }, keys);
    }
}
