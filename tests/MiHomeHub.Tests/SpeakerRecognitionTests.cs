// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using MiHomeHub.Models;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 音箱识别：带小爱语控的中控屏（如小米智能中控屏 xiaomi.controller.oh4w）规格里有
/// speaker 扬声器服务与 execute-text-directive，应算作音箱，能当语音落点；
/// 只有扬声器、不能喊小爱的中控屏以及电视仍不算音箱。
/// </summary>
public class SpeakerRecognitionTests
{
    private const string SpeakerService = """
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:speaker:0000789A:xiaomi-oh4w:1",
          "description": "Speaker",
          "properties": [
            { "iid": 1, "type": "urn:miot-spec-v2:property:volume:00000012:xiaomi-oh4w:1",
              "description": "Volume", "format": "uint8", "access": ["read", "write", "notify"],
              "value-range": [{ "min": 5, "max": 100, "step": 1 }] }
          ]
        }
        """;

    private const string IntelligentSpeakerService = """
        {
          "iid": 5,
          "type": "urn:miot-spec-v2:service:intelligent-speaker:0000789B:xiaomi-oh4w:1",
          "description": "Intelligent Speaker",
          "properties": [
            { "iid": 1, "type": "urn:miot-spec-v2:property:text-content:000000FA:xiaomi-oh4w:1",
              "description": "Text Content", "format": "string", "access": [] },
            { "iid": 2, "type": "urn:miot-spec-v2:property:silent-execution:000000FB:xiaomi-oh4w:1",
              "description": "Silent Execution", "format": "bool", "access": [] }
          ],
          "actions": [
            { "iid": 4, "type": "urn:miot-spec-v2:action:execute-text-directive:00002842:xiaomi-oh4w:1",
              "description": "Execute Text Directive", "in": [1, 2], "out": [] }
          ]
        }
        """;

    private static DeviceSpec Parse(params string[] services)
    {
        using var doc = JsonDocument.Parse("[" + string.Join(",", services) + "]");
        return DeviceSpecService.Parse(doc.RootElement);
    }

    private static MijiaDevice Device(string model, string specType, DeviceSpec spec)
    {
        var device = new MijiaDevice
        {
            Did = "9000000001",
            Name = "小米智能中控屏",
            CloudName = "小米智能中控屏",
            RoomName = "客厅",
            Model = model,
            SpecType = specType
        };
        device.ApplyLegacyDefaults();
        device.ApplySpec(spec);
        return device;
    }

    [Fact]
    public void 带小爱文本指令的小米中控屏算音箱()
    {
        var panel = Device(
            "xiaomi.controller.oh4w",
            "urn:miot-spec-v2:device:control-panel:0000A099:xiaomi-oh4w:1",
            Parse(SpeakerService, IntelligentSpeakerService));

        Assert.True(panel.IsSpeaker);
        Assert.True(panel.HasTextDirective);
        Assert.Equal(2, panel.SpeakerVolumeSiid);
        Assert.Equal(1, panel.SpeakerVolumePiid);
        Assert.Equal(5, panel.TextDirectiveSiid);
        Assert.Equal(4, panel.TextDirectiveAiid);
    }

    [Fact]
    public void 只有扬声器不能喊小爱的中控屏不算音箱()
    {
        var panel = Device(
            "xiaomi.controller.oh4w",
            "urn:miot-spec-v2:device:control-panel:0000A099:xiaomi-oh4w:1",
            Parse(SpeakerService));

        Assert.False(panel.IsSpeaker);
    }

    [Fact]
    public void 电视即使带扬声器和文本指令也不算音箱()
    {
        var tv = Device(
            "xiaomi.tv.rmax",
            "urn:miot-spec-v2:device:television:0000A00A:xiaomi-rmax:1",
            Parse(SpeakerService, IntelligentSpeakerService));

        Assert.False(tv.IsSpeaker);
    }

    [Fact]
    public void 小爱音箱仍然算音箱()
    {
        var speaker = Device(
            "xiaomi.wifispeaker.lx06",
            "urn:miot-spec-v2:device:speaker:0000A002:xiaomi-lx06:1",
            Parse(SpeakerService, IntelligentSpeakerService));

        Assert.True(speaker.IsSpeaker);
    }
}