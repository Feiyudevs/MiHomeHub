// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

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
}
