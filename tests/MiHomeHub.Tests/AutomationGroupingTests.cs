// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using MiHomeHub.Models;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 自动化分组的回归：组靠云端报文自动推出来，推错一次就是一整段卡片进错组。
/// 重点钉住「无线开关型号叫 lumi.sensor_switch」这种会被英文 sensor 骗到的坑。
/// </summary>
public class AutomationGroupingTests
{
    private static MijiaScene Scene(string name, params SceneTrigger[] triggers) => new()
    {
        SceneId = name,
        Name = name,
        IsAutomation = true,
        Trigger = new SceneTriggerGroup { Triggers = triggers.ToList() }
    };

    private static SceneTrigger Timer(string cron) => new()
    {
        Src = "timer",
        Name = "每天 08:00",
        ValueJson = JsonSerializer.SerializeToElement(cron)
    };

    private static SceneTrigger DeviceTrigger(string deviceName, string? model = null, string did = "1001") => new()
    {
        Src = "device",
        Key = "event.",
        Name = "按键单击",
        Extra = new SceneTriggerExtra { DeviceName = deviceName, Model = model, Did = did }
    };

    private static SceneTrigger UserTrigger(string name) => new() { Src = "user", Name = name };

    [Fact]
    public void TimerScene_IsTimed_AndCarriesTimeOfDay()
    {
        var scene = Scene("08:00 每天…", Timer("0 0 8 * * *"));

        Assert.Equal(AutomationTriggerKind.Timed, AutomationGrouping.Classify(scene));
        Assert.Equal(8 * 60, AutomationGrouping.TimeOfDay(scene));
    }

    [Fact]
    public void TimerScene_NonZeroMinute_IsParsed()
    {
        var scene = Scene("20:30 每天…", Timer("0 30 20 * * *"));

        Assert.Equal(20 * 60 + 30, AutomationGrouping.TimeOfDay(scene));
    }

    [Fact]
    public void WirelessSwitchModel_NamedSensorSwitch_StaysButton()
    {
        // 米家的无线开关型号是 lumi.sensor_switch.aq2：按英文 sensor 判会错进传感器组
        var scene = Scene("PTX 无线开关 单击", DeviceTrigger("PTX 无线开关", "lumi.sensor_switch.aq2"));

        Assert.Equal(AutomationTriggerKind.Button, AutomationGrouping.Classify(scene));
    }

    [Fact]
    public void Knob_IsButton()
    {
        var scene = Scene("中枢旋钮开…", DeviceTrigger("中枢旋钮", "miot.controller.knob"));

        Assert.Equal(AutomationTriggerKind.Button, AutomationGrouping.Classify(scene));
    }

    [Fact]
    public void MotionSensor_IsSensor()
    {
        var scene = Scene("有人离家等 2 分钟", DeviceTrigger("人体传感器", "lumi.sensor_motion.aq2"));

        Assert.Equal(AutomationTriggerKind.Sensor, AutomationGrouping.Classify(scene));
    }

    [Fact]
    public void GasAlarm_IsSensor()
    {
        var scene = Scene("燃气超标提醒", DeviceTrigger("小米天然气卫士", "lumi.sensor_gas.mcn02"));

        Assert.Equal(AutomationTriggerKind.Sensor, AutomationGrouping.Classify(scene));
    }

    [Fact]
    public void VoiceScene_IsVoice()
    {
        var scene = Scene("语音打开客厅灯", UserTrigger("语音"));

        Assert.Equal(AutomationTriggerKind.Voice, AutomationGrouping.Classify(scene));
    }

    [Fact]
    public void LampStateTrigger_IsOther()
    {
        var scene = Scene("客厅灯打开时", DeviceTrigger("客厅灯", "mijia.lamp.v1"));

        Assert.Equal(AutomationTriggerKind.Other, AutomationGrouping.Classify(scene));
    }

    [Fact]
    public void DeviceLookup_RecoversNameWhenTriggerOnlyHasDid()
    {
        var scene = Scene("有人经过", DeviceTrigger("", "", "2002"));
        var devices = new Dictionary<string, MijiaDevice>
        {
            ["2002"] = new() { Did = "2002", Name = "人体传感器", Model = "lumi.sensor_motion.aq2" }
        };

        var kind = AutomationGrouping.Classify(scene, did => did != null && devices.TryGetValue(did, out var d) ? d : null);

        Assert.Equal(AutomationTriggerKind.Sensor, kind);
    }

    [Fact]
    public void SortName_PrefersTriggerDeviceName()
    {
        var scene = Scene("次卧关灯", DeviceTrigger("次卧门口单键"));

        Assert.Equal("次卧门口单键", AutomationGrouping.SortName(scene));
    }
}
