// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.DeviceState;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 水浸 / 烟雾 / 燃气传感器的报警判定与轮询取数：
/// 正常态不能误报，报警态给出对的那句提示；卡片外显关掉也要照常读回来。
/// </summary>
public class SensorAlertTests
{
    private static SpecPropertyDef SafetyProp(string name, string format = "bool",
        string serviceName = "sensor", string serviceDesc = "sensor")
    {
        var p = new SpecPropertyDef
        {
            Siid = 2,
            Piid = 1,
            Name = name,
            Desc = name,
            ServiceName = serviceName,
            ServiceDesc = serviceDesc,
            Format = format,
            Readable = true
        };
        return p;
    }

    [Fact]
    public void Leak_Bool_OnlyAlarmsWhenTrue()
    {
        var p = SafetyProp("leak-state");

        Assert.False(CardMetricsCatalog.TryGetSafetyAlarm("leak", p, false, out _));
        Assert.True(CardMetricsCatalog.TryGetSafetyAlarm("leak", p, true, out var text));
        Assert.Equal("检测到漏水", text);
    }

    [Fact]
    public void Leak_GasService_ReadsAsGasLeak()
    {
        var p = SafetyProp("leak", serviceName: "gas-sensor", serviceDesc: "燃气");

        Assert.True(CardMetricsCatalog.TryGetSafetyAlarm("leak", p, true, out var text));
        Assert.Equal("检测到漏气", text);
    }

    [Fact]
    public void Smoke_OnlyAlarmsWhenTrue()
    {
        var p = SafetyProp("smoke");

        Assert.False(CardMetricsCatalog.TryGetSafetyAlarm("smoke-state", p, false, out _));
        Assert.True(CardMetricsCatalog.TryGetSafetyAlarm("smoke-state", p, true, out var text));
        Assert.Equal("检测到烟雾", text);
    }

    [Fact]
    public void GasStatus_OnlyLeakAlarms()
    {
        var p = SafetyProp("status", "uint8", "gas-sensor", "燃气");
        p.Options.Add(new SpecOptionDef { Value = 0, Label = "正常" });
        p.Options.Add(new SpecOptionDef { Value = 1, Label = "寿命到期" });
        p.Options.Add(new SpecOptionDef { Value = 2, Label = "泄漏报警" });

        Assert.False(CardMetricsCatalog.TryGetSafetyAlarm("gas-status", p, 0, out _));
        Assert.False(CardMetricsCatalog.TryGetSafetyAlarm("gas-status", p, 1, out _));
        Assert.True(CardMetricsCatalog.TryGetSafetyAlarm("gas-status", p, 2, out var text));
        Assert.Equal("检测到燃气泄漏", text);
    }

    [Fact]
    public void SafetyProps_ArePolledEvenWhenCardMetricsEmpty()
    {
        var d = new MijiaDevice
        {
            Did = "smoke.1",
            SpecType = "urn:miot-spec-v2:device:smoke-sensor:0000A00B:test:1",
            IsOnline = true,
        };
        d.ApplyLegacyDefaults();
        var spec = new DeviceSpec();
        spec.Properties.Add(SafetyProp("smoke"));
        d.Spec = spec;

        var query = DeviceStateReader.BuildQuery(new[] { d }, null, includeMetrics: false, now: 1000);

        Assert.Contains(("smoke.1", 2, 1), query);
    }
}