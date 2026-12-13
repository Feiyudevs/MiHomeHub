// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Linq;
using System.Text.Json;
using MiHomeHub.Models;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 开窗器规格解析：领普平开推窗器 WD2 的电机服务叫 window-opener，属性名与窗帘同款，
/// 面板、位置回读、开合动画都复用窗帘那套；取错服务或把「开窗、关窗、停」那个兼做正反转的
/// 枚举值当成开窗，点开窗就会变成原地停一下。
/// </summary>
public class WindowOpenerSchemaTests
{
    private const string Wd2LbSpec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:window-opener:00007812:linp-wd2lb:1",
          "description": "Window Opener",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:motor-control:00000038:linp-wd2lb:1",
              "description": "Motor Control",
              "format": "uint8",
              "access": ["write"],
              "value-list": [
                { "value": 0, "description": "暂停" },
                { "value": 1, "description": "开窗" },
                { "value": 2, "description": "关窗" },
                { "value": 3, "description": "开窗/关窗/停" }
              ]
            },
            {
              "iid": 2,
              "type": "urn:miot-spec-v2:property:current-position:00000039:linp-wd2lb:1",
              "description": "Current Position",
              "format": "uint8",
              "access": ["read", "notify"],
              "value-range": [0, 100, 1]
            },
            {
              "iid": 3,
              "type": "urn:miot-spec-v2:property:target-position:0000003A:linp-wd2lb:1",
              "description": "Target Position",
              "format": "uint8",
              "access": ["read", "write", "notify"],
              "value-range": [0, 100, 1]
            }
          ],
          "actions": [
            {
              "iid": 2,
              "type": "urn:miot-spec-v2:action:motor-calibrate:00002805:linp-wd2lb:1",
              "description": "电机校准"
            }
          ]
        }
      ]
    }
    """;

    private static MijiaDevice Parse(string json, string specType)
    {
        var spec = DeviceSpecService.ParseRoot(JsonDocument.Parse(json).RootElement);
        var d = new MijiaDevice { Did = "wopener.1", SpecType = specType, IsOnline = true };
        d.ApplyLegacyDefaults();
        d.ApplySpec(spec);
        return d;
    }

    [Fact]
    public void Wd2Lb_IsControllableAndMapsMotorValues()
    {
        var d = Parse(Wd2LbSpec,
            "urn:miot-spec-v2:device:window-opener:0000A043:linp-wd2lb:1:0000C825");

        Assert.True(d.IsWindowOpener);
        Assert.False(d.IsCurtain);          // 统计里不混进窗帘
        Assert.True(d.IsCurtainLike);       // 但控制链路按帘类走
        Assert.True(d.IsControllable);      // 卡片右侧要有开关
        Assert.Equal("window", d.IconKey);
        Assert.Equal("开窗器", d.CurtainPanelTitle);
        Assert.Equal("开窗", d.CurtainOpenLabel);
        Assert.Equal("关窗", d.CurtainCloseLabel);
        Assert.Equal("开度", d.CurtainPositionLabel);

        var schema = d.CurtainSchema;
        Assert.NotNull(schema);
        Assert.True(schema!.HasMotor);
        Assert.Equal(2, schema.MotorSiid);
        Assert.Equal(1, schema.MotorPiid);
        Assert.Equal(0, schema.PauseValue);
        Assert.Equal(1, schema.OpenValue);   // 「开窗/关窗/停」那一档不能顶掉开窗
        Assert.Equal(2, schema.CloseValue);

        Assert.True(schema.HasPosition);
        Assert.Equal(2, schema.PositionSiid);
        Assert.Equal(2, schema.PositionPiid);

        Assert.True(schema.HasTarget);
        Assert.Equal(2, schema.TargetSiid);
        Assert.Equal(3, schema.TargetPiid);
        Assert.Equal(100, schema.TargetMax);
        Assert.True(d.CanSetCurtainPosition);
    }

    [Fact]
    public void Curtain_IsNotWindowOpener()
    {
        var d = Parse(Wd2LbSpec, "urn:miot-spec-v2:device:curtain:0000A00C:090615-crus6:1");
        Assert.True(d.IsCurtain);
        Assert.False(d.IsWindowOpener);
        Assert.Equal("窗帘", d.CurtainPanelTitle);
    }

    /// <summary>
    /// 易慧家这类系统窗：window-opener 服务只给开 / 停 / 关，位置与设定位置按扇写在
    /// param-set-a / param-set-b 里（current-position-a 11、target-position-a 12）。
    /// 以前只认主服务的 target-position，详情里就只剩三枚按键、拖不了开度。
    /// </summary>
    [Fact]
    public void Evecca_ParamSetPositions_StillGetsSlider()
    {
        var d = Parse(EveccaNa03maSpec,
            "urn:miot-spec-v2:device:window-opener:0000A043:evecca-na03ma:4");

        Assert.True(d.IsWindowOpener);
        Assert.True(d.IsCurtainLike);
        Assert.True(d.CanSetCurtainPosition);

        var schema = d.CurtainSchema;
        Assert.NotNull(schema);
        Assert.True(schema!.HasMotor);
        Assert.Equal(2, schema.MotorSiid);
        Assert.Equal(2, schema.MotorPiid);
        Assert.Equal(0, schema.PauseValue);
        Assert.Equal(1, schema.OpenValue);
        Assert.Equal(2, schema.CloseValue);

        // 主设定位置取 a 扇，b 扇挂在 ExtraTargets 上，两条一起写
        Assert.True(schema.HasTarget);
        Assert.Equal((8, 12), (schema.TargetSiid, schema.TargetPiid));
        Assert.Equal(0, schema.TargetMin);
        Assert.Equal(100, schema.TargetMax);
        Assert.Equal(new[] { (9, 12) }, schema.ExtraTargets.Select(t => (t.Siid, t.Piid)));
        Assert.Equal(new[] { (8, 12), (9, 12) }, schema.TargetRefs.Select(t => (t.Siid, t.Piid)));

        // 当前位置同服务里取，读数取两扇平均
        Assert.True(schema.HasPosition);
        Assert.Equal((8, 11), (schema.PositionSiid, schema.PositionPiid));
        Assert.Equal(new[] { (8, 11), (9, 11) }, schema.PositionRefs.Select(t => (t.Siid, t.Piid)));
    }

    /// <summary>主服务自带 target-position 的型号（易慧家推拉 1C）仍按原位解析，不多写别的服务。</summary>
    [Fact]
    public void Evecca_StandardTarget_NoExtraRefs()
    {
        var d = Parse(EveccaBwp03Spec,
            "urn:miot-spec-v2:device:window-opener:0000A043:evecca-bwp03:1");

        var schema = d.CurtainSchema;
        Assert.NotNull(schema);
        Assert.True(schema!.HasTarget);
        Assert.Equal((2, 8), (schema.TargetSiid, schema.TargetPiid));
        Assert.Empty(schema.ExtraTargets);
        Assert.Equal((2, 7), (schema.PositionSiid, schema.PositionPiid));
        Assert.Empty(schema.ExtraPositions);
    }

    private const string EveccaNa03maSpec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:window-opener:00007889:evecca-na03ma:1",
          "description": "Window Opener",
          "properties": [
            {
              "iid": 2,
              "type": "urn:miot-spec-v2:property:motor-control:00000038:evecca-na03ma:1",
              "description": "Motor Control",
              "format": "uint8",
              "access": ["write"],
              "value-list": [
                { "value": 0, "description": "Pause" },
                { "value": 1, "description": "Open" },
                { "value": 2, "description": "Close" }
              ]
            }
          ]
        },
        {
          "iid": 8,
          "type": "urn:evecca-spec:service:param-set-a:00007802:evecca-na03ma:1",
          "description": "param-set-a",
          "properties": [
            {
              "iid": 10,
              "type": "urn:evecca-spec:property:motor-control-a:0000000a:evecca-na03ma:1",
              "format": "uint8",
              "access": ["write"],
              "value-list": [
                { "value": 0, "description": "Pause" },
                { "value": 1, "description": "Open" },
                { "value": 2, "description": "Close" }
              ]
            },
            {
              "iid": 11,
              "type": "urn:evecca-spec:property:current-position-a:0000000b:evecca-na03ma:1",
              "format": "uint8",
              "access": ["notify", "read"],
              "unit": "percentage",
              "value-range": [0, 100, 1]
            },
            {
              "iid": 12,
              "type": "urn:evecca-spec:property:target-position-a:0000000c:evecca-na03ma:1",
              "format": "uint8",
              "access": ["notify", "read", "write"],
              "unit": "percentage",
              "value-range": [0, 100, 1]
            }
          ]
        },
        {
          "iid": 9,
          "type": "urn:evecca-spec:service:param-set-b:00007803:evecca-na03ma:1",
          "description": "param-set-b",
          "properties": [
            {
              "iid": 10,
              "type": "urn:evecca-spec:property:motor-control-b:0000000a:evecca-na03ma:1",
              "format": "uint8",
              "access": ["write"],
              "value-list": [
                { "value": 0, "description": "Pause" },
                { "value": 1, "description": "Open" },
                { "value": 2, "description": "Close" }
              ]
            },
            {
              "iid": 11,
              "type": "urn:evecca-spec:property:current-position-b:0000000b:evecca-na03ma:1",
              "format": "uint8",
              "access": ["notify", "read"],
              "unit": "percentage",
              "value-range": [0, 100, 1]
            },
            {
              "iid": 12,
              "type": "urn:evecca-spec:property:target-position-b:0000000c:evecca-na03ma:1",
              "format": "uint8",
              "access": ["notify", "read", "write"],
              "unit": "percentage",
              "value-range": [0, 100, 1]
            }
          ]
        }
      ]
    }
    """;

    private const string EveccaBwp03Spec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:window-opener:00007889:evecca-bwp03:1",
          "description": "Window Opener",
          "properties": [
            {
              "iid": 2,
              "type": "urn:miot-spec-v2:property:motor-control:00000038:evecca-bwp03:1",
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
              "iid": 7,
              "type": "urn:miot-spec-v2:property:current-position:00000039:evecca-bwp03:1",
              "description": "Current Position",
              "format": "uint8",
              "access": ["read", "notify"],
              "unit": "percentage",
              "value-range": [0, 100, 1]
            },
            {
              "iid": 8,
              "type": "urn:miot-spec-v2:property:target-position:0000003A:evecca-bwp03:1",
              "description": "Target Position",
              "format": "uint8",
              "access": ["read", "write", "notify"],
              "unit": "percentage",
              "value-range": [0, 100, 1]
            }
          ]
        },
        {
          "iid": 7,
          "type": "urn:evecca-spec:service:param-set:00007801:evecca-bwp03:1",
          "description": "param-set",
          "properties": [
            {
              "iid": 3,
              "type": "urn:evecca-spec:property:speed:00000003:evecca-bwp03:1",
              "format": "uint8",
              "access": ["notify", "read", "write"],
              "value-range": [1, 10, 1]
            }
          ]
        }
      ]
    }
    """;
}
