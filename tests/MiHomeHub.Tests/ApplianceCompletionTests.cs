// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.DeviceState;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 家电工作完成提醒：规格解析（status / left-time）、状态归一、工作 → 完成的边沿判定，
/// 以及「抽屉没打开时也要轮询家电状态」。
/// </summary>
public class ApplianceCompletionTests
{
    private const string WasherSpec = """
    {
      "services": [
        {
          "iid": 2,
          "type": "urn:miot-spec-v2:service:washer:00007834:test-washer:1",
          "description": "Washer",
          "comment": "洗衣机",
          "properties": [
            {
              "iid": 1,
              "type": "urn:miot-spec-v2:property:on:00000006:test-washer:1",
              "format": "bool",
              "access": ["read", "write", "notify"],
              "comment": "开关"
            },
            {
              "iid": 2,
              "type": "urn:miot-spec-v2:property:status:00000007:test-washer:1",
              "format": "uint8",
              "access": ["read", "notify"],
              "value-list": [
                { "value": 0, "description": "Idle", "comment": "待机中" },
                { "value": 1, "description": "Busy", "comment": "工作中" },
                { "value": 2, "description": "Completed", "comment": "洗涤完成" },
                { "value": 3, "description": "Paused", "comment": "暂停中" },
                { "value": 4, "description": "Delay", "comment": "预约中" },
                { "value": 5, "description": "Off", "comment": "关机中" }
              ],
              "comment": "工作状态"
            },
            {
              "iid": 3,
              "type": "urn:miot-spec-v2:property:left-time:0000003C:test-washer:1",
              "format": "uint16",
              "access": ["read", "notify"],
              "unit": "minutes",
              "value-range": [0, 1440, 1],
              "comment": "剩余时间"
            }
          ]
        }
      ]
    }
    """;

    private static MijiaDevice Parse(string json, string specType, string did = "washer.1")
    {
        var spec = DeviceSpecService.ParseRoot(JsonDocument.Parse(json).RootElement);
        var d = new MijiaDevice
        {
            Did = did,
            SpecType = specType,
            IsOnline = true,
        };
        d.ApplyLegacyDefaults();
        d.ApplySpec(spec);
        return d;
    }

    private static MijiaDevice Washer(string did = "washer.1") =>
        Parse(WasherSpec, "urn:miot-spec-v2:device:washer:0000A01F:test-washer:1", did);

    [Fact]
    public void WasherSpec_BuildsWorkSchema_WithStatusAndLeftTime()
    {
        var d = Washer();
        var schema = d.ApplianceWorkSchema;

        Assert.NotNull(schema);
        Assert.True(schema!.Valid);
        Assert.True(schema.HasStatus);
        Assert.True(schema.HasLeftTime);
        Assert.Equal(
            new[] { (2, 2), (2, 3) },
            schema.PollKeys().ToArray());
    }

    [Fact]
    public void ApplianceWork_IsPolledEvenWithoutDrawerOpen()
    {
        var d = Washer();
        var query = DeviceStateReader.BuildQuery(new[] { d }, drawerDevice: null, includeMetrics: false, now: 1000);

        Assert.Contains((d.Did, 2, 2), query);
        Assert.Contains((d.Did, 2, 3), query);
    }

    [Fact]
    public void NonApplianceDevice_HasNoWorkSchema()
    {
        var d = new MijiaDevice
        {
            Did = "light.1",
            SpecType = "urn:miot-spec-v2:device:light:0000A001:test:1",
            IsOnline = true,
        };
        d.ApplyLegacyDefaults();
        Assert.Null(d.ApplianceWorkSchema);
    }

    [Fact]
    public void WasherWorkStates_UpdatePhaseRunningAndRemain()
    {
        var d = Washer();
        var map = new Dictionary<(string Did, int Siid, int Piid), object?> { [(d.Did, 2, 2)] = 1, [(d.Did, 2, 3)] = 30 };
        d.ApplyApplianceWorkStates(map);
        Assert.Equal(ApplianceWorkPhase.Working, d.AppliancePhase);
        Assert.True(d.ApplianceRunning);
        Assert.Equal(30, d.ApplianceRemainMinutes);
        Assert.Equal("工作中", d.ApplianceStatusText);

        map = new Dictionary<(string Did, int Siid, int Piid), object?> { [(d.Did, 2, 2)] = 2, [(d.Did, 2, 3)] = 0 };
        d.ApplyApplianceWorkStates(map);
        Assert.Equal(ApplianceWorkPhase.Done, d.AppliancePhase);
        Assert.False(d.ApplianceRunning);
        Assert.Equal(0, d.ApplianceRemainMinutes);
        Assert.Equal("洗涤完成", d.ApplianceStatusText);
    }

    [Fact]
    public void WasherWorkStates_KeepPreviousPhase_WhenPollMissesBothKeys()
    {
        var d = Washer();
        d.ApplyApplianceWorkStates(new Dictionary<(string Did, int Siid, int Piid), object?> { [(d.Did, 2, 2)] = 1 });
        Assert.Equal(ApplianceWorkPhase.Working, d.AppliancePhase);

        // 这一拍没回值：保持上一拍状态，不写回 Unknown
        d.ApplyApplianceWorkStates(new Dictionary<(string Did, int Siid, int Piid), object?>());
        Assert.Equal(ApplianceWorkPhase.Working, d.AppliancePhase);
    }

    [Theory]
    [InlineData("烹饪中", "Cooking", ApplianceWorkPhase.Working)]
    [InlineData("预约烹饪中", "Scheduled Cooking", ApplianceWorkPhase.Working)]
    [InlineData("预约中", "Delay", ApplianceWorkPhase.Pending)]
    [InlineData("烹饪已完成", "Cooking Completed", ApplianceWorkPhase.Done)]
    [InlineData("保温中", "Keep Warm", ApplianceWorkPhase.Done)]
    [InlineData("待机中", "Idle", ApplianceWorkPhase.Idle)]
    [InlineData("设备故障", "Device Error", ApplianceWorkPhase.Fault)]
    [InlineData("预热完成", "Preheat Completed", ApplianceWorkPhase.Working)]
    [InlineData("烹饪中阶段性完成", "Cooking Stages Completed", ApplianceWorkPhase.Working)]
    [InlineData("降温中", "Cooling Down", ApplianceWorkPhase.Done)]
    [InlineData("降温完成", "Cooling Completed", ApplianceWorkPhase.Done)]
    [InlineData("工作中", "Busy", ApplianceWorkPhase.Working)]
    [InlineData("已完成", "Completed", ApplianceWorkPhase.Done)]
    [InlineData("已暂停", "Paused", ApplianceWorkPhase.Paused)]
    [InlineData("已关机", "Off", ApplianceWorkPhase.Off)]
    [InlineData("洗涤中", "", ApplianceWorkPhase.Working)]
    [InlineData("待机", "", ApplianceWorkPhase.Idle)]
    [InlineData("未知状态", "", ApplianceWorkPhase.Unknown)]
    public void Classify_LabelsToPhase(string label, string raw, ApplianceWorkPhase expected)
    {
        Assert.Equal(expected, ApplianceWorkState.Classify(label, raw, null, null));
    }

    [Fact]
    public void Classify_FallsBackToRunningAndRemain_WhenStatusMissing()
    {
        Assert.Equal(ApplianceWorkPhase.Working, ApplianceWorkState.Classify("", "", running: true, remainMinutes: null));
        Assert.Equal(ApplianceWorkPhase.Working, ApplianceWorkState.Classify("", "", running: null, remainMinutes: 25));
        Assert.Equal(ApplianceWorkPhase.Idle, ApplianceWorkState.Classify("", "", running: null, remainMinutes: 0));
        Assert.Equal(ApplianceWorkPhase.Unknown, ApplianceWorkState.Classify("", "", running: null, remainMinutes: null));
    }

    [Fact]
    public void Tracker_OnlyAlertsOnWorkingToDoneOrIdle()
    {
        var tracker = new ApplianceCompletionTracker();

        // 首次读到工作中不提醒
        Assert.False(tracker.Observe("d1", ApplianceWorkPhase.Working));
        // 工作中 → 完成：提醒一次，后续收尾阶段不重复
        Assert.True(tracker.Observe("d1", ApplianceWorkPhase.Done));
        Assert.False(tracker.Observe("d1", ApplianceWorkPhase.Done));
        Assert.False(tracker.Observe("d1", ApplianceWorkPhase.Idle));

        // 工作中 → 暂停 / 关机 / 故障：不提醒
        Assert.False(tracker.Observe("d1", ApplianceWorkPhase.Working));
        Assert.False(tracker.Observe("d1", ApplianceWorkPhase.Paused));
        Assert.False(tracker.Observe("d1", ApplianceWorkPhase.Working));
        Assert.False(tracker.Observe("d1", ApplianceWorkPhase.Off));
        Assert.False(tracker.Observe("d1", ApplianceWorkPhase.Working));
        Assert.False(tracker.Observe("d1", ApplianceWorkPhase.Fault));

        // 工作中 → 回到待机（如美的洗衣机洗完回待机）：提醒
        Assert.False(tracker.Observe("d1", ApplianceWorkPhase.Working));
        Assert.True(tracker.Observe("d1", ApplianceWorkPhase.Idle));

        // Unknown 不改写上一拍：工作中 → Unknown → 完成 仍能提醒
        Assert.False(tracker.Observe("d1", ApplianceWorkPhase.Working));
        Assert.False(tracker.Observe("d1", ApplianceWorkPhase.Unknown));
        Assert.True(tracker.Observe("d1", ApplianceWorkPhase.Done));

        // 掉线重置后，重新上线首次读到完成不提醒
        tracker.Reset("d1");
        Assert.False(tracker.Observe("d1", ApplianceWorkPhase.Working));
        tracker.Reset("d1");
        Assert.False(tracker.Observe("d1", ApplianceWorkPhase.Done));
    }
}