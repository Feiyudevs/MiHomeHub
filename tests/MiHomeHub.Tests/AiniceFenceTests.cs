// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.DeviceState;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// AInice 电子围栏传感器（ainice.sensor_occupy.bt）的「设备群」规格：
/// 解析 device-group 与成员 device 服务，回填各成员在线状态、时长、上线方式与绑定信息。
/// </summary>
public class AiniceFenceTests
{
    private static readonly string[] Labels = { "设备①", "设备②", "设备③" };

    private static string BuildSpec(int memberCount = 3, bool withGroup = true)
    {
        var services = new List<string>
        {
            """
            {
              "iid": 2,
              "type": "urn:miot-spec-v2:service:occupancy-sensor:000078C0:ainice-bt:1",
              "description": "Occupancy Sensor",
              "comment": "米家卡片",
              "properties": [
                { "iid": 1, "type": "urn:miot-spec-v2:property:occupancy-status:00000166:ainice-bt:1", "format": "int8", "access": ["read", "notify"], "description": "Occupancy Status", "comment": "卡片信息" }
              ]
            }
            """
        };
        if (withGroup)
        {
            services.Add("""
            {
              "iid": 3,
              "type": "urn:miot-spec-v2:service:device-group:000078C1:ainice-bt:1",
              "description": "Device Group",
              "comment": "设备群",
              "properties": [
                { "iid": 1, "type": "urn:miot-spec-v2:property:online-status:00000001:ainice-bt:1", "format": "uint8", "access": ["read", "notify"], "description": "Online Status", "comment": "在线/离线" },
                { "iid": 2, "type": "urn:miot-spec-v2:property:online-duration:00000002:ainice-bt:1", "format": "uint8", "access": ["read", "notify"], "description": "Online Duration", "comment": "在线持续时长" },
                { "iid": 3, "type": "urn:miot-spec-v2:property:offline-duration:00000003:ainice-bt:1", "format": "uint8", "access": ["read", "notify"], "description": "Offline Duration", "comment": "离线持续时长" },
                { "iid": 4, "type": "urn:miot-spec-v2:property:binding-info:00000004:ainice-bt:1", "format": "string", "access": ["read", "write", "notify"], "description": "Group Binding Info", "comment": "设备群绑定信息" }
              ]
            }
            """);
        }
        for (var i = 0; i < memberCount; i++)
        {
            var siid = 4 + i;
            var label = Labels[i % Labels.Length];
            services.Add($$"""
            {
              "iid": {{siid}},
              "type": "urn:miot-spec-v2:service:device:000078C2:ainice-bt:1",
              "description": "Device",
              "comment": "{{label}}",
              "properties": [
                { "iid": 1, "type": "urn:miot-spec-v2:property:online-status:00000001:ainice-bt:1", "format": "uint8", "access": ["read", "notify"], "description": "Online Status", "comment": "在线/离线" },
                { "iid": 2, "type": "urn:miot-spec-v2:property:online-duration:00000002:ainice-bt:1", "format": "uint8", "access": ["read", "notify"], "description": "Online Duration", "comment": "在线持续时长" },
                { "iid": 3, "type": "urn:miot-spec-v2:property:offline-duration:00000003:ainice-bt:1", "format": "uint8", "access": ["read", "notify"], "description": "Offline Duration", "comment": "离线持续时长" },
                { "iid": 4, "type": "urn:miot-spec-v2:property:offline-interval:00000005:ainice-bt:1", "format": "uint16", "access": ["read", "write", "notify"], "description": "Offline Interval", "comment": "离线判定时间" },
                { "iid": 5, "type": "urn:miot-spec-v2:property:online-mode:00000006:ainice-bt:1", "format": "uint8", "access": ["read", "write", "notify"], "description": "Online Mode", "comment": "上线判定方式" },
                { "iid": 6, "type": "urn:miot-spec-v2:property:joined-group:00000007:ainice-bt:1", "format": "uint8", "access": ["read", "write", "notify"], "description": "Joined Group", "comment": "进群/退群" },
                { "iid": 7, "type": "urn:miot-spec-v2:property:bt-capture-mode:00000008:ainice-bt:1", "format": "uint8", "access": ["read", "write", "notify"], "description": "BT Capture Mode", "comment": "蓝牙追踪模式" },
                { "iid": 8, "type": "urn:miot-spec-v2:property:binding-info:00000009:ainice-bt:1", "format": "string", "access": ["read", "write", "notify"], "description": "Binding Info", "comment": "设备绑定信息" }
              ]
            }
            """);
        }
        return "{\"services\":[" + string.Join(",", services) + "]}";
    }

    private static MijiaDevice Parse(string json)
    {
        var spec = DeviceSpecService.ParseRoot(JsonDocument.Parse(json).RootElement);
        var d = new MijiaDevice
        {
            Did = "ainice.1",
            SpecType = "urn:miot-spec-v2:device:occupancy-sensor:0000A0BF:ainice-bt:2",
            IsOnline = true
        };
        d.ApplyLegacyDefaults();
        d.ApplySpec(spec);
        return d;
    }

    private static Dictionary<(string Did, int Siid, int Piid), object?> Map(
        params ((int Siid, int Piid) Key, object Value)[] entries)
    {
        var map = new Dictionary<(string Did, int Siid, int Piid), object?>();
        foreach (var (key, value) in entries)
            map[("ainice.1", key.Siid, key.Piid)] = value;
        return map;
    }

    [Fact]
    public void Schema_ResolvesGroupAndMembers()
    {
        var d = Parse(BuildSpec());

        Assert.True(d.HasFencePanel);
        Assert.True(d.IsFenceSensor);
        Assert.Equal("电子围栏传感器", d.SensorKindText);
        Assert.Equal("随身设备在线即判定有人在家", d.SensorKindHint);

        var schema = d.FenceSchema!;
        Assert.Equal(3, schema.GroupSiid);
        Assert.Equal(new[] { 4, 5, 6 }, schema.Members.Select(m => m.Siid).ToArray());
        Assert.Equal(new[] { "设备①", "设备②", "设备③" }, schema.Members.Select(m => m.Label).ToArray());

        // 轮询：设备群 3 个键 + 每台成员 5 个键；绑定信息只在打开抽屉时读
        Assert.Equal(3 + 3 * 5, schema.PollKeys().Count());
        Assert.Contains((4, 8), schema.ReadKeys());
        Assert.Contains((3, 4), schema.ReadKeys());
        Assert.DoesNotContain((4, 8), schema.PollKeys());

        // 只读状态 / 时长 / 绑定信息从高级设置收掉，可写配置仍保留
        var props = d.Spec!.Properties;
        Assert.True(schema.Covers(props.First(p => p.Siid == 3 && p.Name == "online-status")));
        Assert.True(schema.Covers(props.First(p => p.Siid == 4 && p.Name == "binding-info")));
        Assert.True(schema.Covers(props.First(p => p.Siid == 4 && p.Name == "offline-duration")));
        Assert.False(schema.Covers(props.First(p => p.Siid == 4 && p.Name == "joined-group")));
        Assert.False(schema.Covers(props.First(p => p.Siid == 4 && p.Name == "online-mode")));
        Assert.True(schema.Covers(props.First(p => p.Siid == 3 && p.Name == "binding-info")));
        Assert.False(schema.Covers(props.First(p => p.Siid == 2 && p.Name == "occupancy-status")));
    }

    [Fact]
    public void ApplyStates_SplitsOnlineOfflineAndFormatsDuration()
    {
        var d = Parse(BuildSpec());
        d.ApplyFenceStates(Map(
            ((3, 1), 1), ((3, 2), 65), ((3, 3), 0),
            ((4, 1), 1), ((4, 2), 43), ((4, 3), 9), ((4, 5), 0), ((4, 6), 1), ((4, 8), "7899879A3E581534a2168ee2f21bc"),
            ((5, 1), 0), ((5, 2), 0), ((5, 3), 125), ((5, 5), 1), ((5, 6), 1), ((5, 8), "unknown"),
            ((6, 1), 0), ((6, 3), 0), ((6, 6), 0), ((6, 8), "unknown")));

        Assert.Equal(new[] { "设备①" }, d.FenceOnlineMembers.Select(m => m.Label).ToArray());
        Assert.Equal(new[] { "设备②" }, d.FenceOfflineMembers.Select(m => m.Label).ToArray());
        Assert.Equal("1 台在线 · 共 2 台", d.FenceSummaryText);
        Assert.Equal("在线", d.FenceGroupStateText);
        Assert.Equal("1 小时+", d.FenceGroupDurationText);

        var online = d.FenceOnlineMembers[0];
        Assert.Equal("在线", online.StatusText);
        Assert.Equal("43 分钟+", online.DurationText);
        Assert.True(online.BtActive);
        Assert.True(online.WifiActive);
        Assert.Equal("设备①", online.Title);

        var offline = d.FenceOfflineMembers[0];
        Assert.Equal("离线", offline.StatusText);
        Assert.Equal("2 小时+", offline.DurationText);
        Assert.False(offline.BtActive);
        Assert.False(offline.WifiActive);

        // 退群、离线且没有绑定信息的槽位不显示
        var hidden = d.FenceMembers.First(m => m.Def.Siid == 6);
        Assert.False(hidden.IsVisible);
    }

    [Theory]
    [InlineData(0, "刚刚")]
    [InlineData(1, "1 分钟+")]
    [InlineData(59, "59 分钟+")]
    [InlineData(60, "1 小时+")]
    [InlineData(125, "2 小时+")]
    [InlineData(1439, "23 小时+")]
    [InlineData(1440, "1 天+")]
    [InlineData(2879, "1 天+")]
    [InlineData(2880, "2 天+")]
    public void FormatDuration_MatchesMiHomeStyle(int minutes, string expected)
    {
        Assert.Equal(expected, AiniceFenceSchema.FormatDuration(minutes));
    }

    [Fact]
    public void BindingInfo_ExtractsNamesWhenReadable()
    {
        var d = Parse(BuildSpec());
        d.ApplyFenceStates(Map(
            ((3, 1), 1),
            ((3, 4), "[\"Xiaomi15\", \"HUAWEI P30 Pro\"]"),
            ((4, 1), 1), ((4, 6), 1), ((4, 8), "{\"name\":\"Xiaomi15\",\"mac\":\"AA:BB:CC\"}"),
            ((5, 1), 0), ((5, 6), 1), ((5, 8), "{\"name\":\"HUAWEI P30 Pro\"}"),
            ((6, 1), 0), ((6, 6), 0), ((6, 8), "unknown")));

        Assert.Equal("设备① · Xiaomi15", d.FenceOnlineMembers[0].Title);
        Assert.Equal("设备② · HUAWEI P30 Pro", d.FenceOfflineMembers[0].Title);
        Assert.False(AiniceFenceSchema.LooksBound("unknown"));
        Assert.False(AiniceFenceSchema.LooksBound("0000000000000000"));
        Assert.True(AiniceFenceSchema.LooksBound("7899879A3E581534a2168ee2f21bc"));
    }

    [Fact]
    public void JoinedMember_ShowsUpEvenWithoutOnlineState()
    {
        var d = Parse(BuildSpec());
        d.ApplyFenceStates(Map(((4, 1), 0), ((4, 3), 5), ((4, 6), 1)));
        Assert.Equal(new[] { "设备①" }, d.FenceOfflineMembers.Select(m => m.Label).ToArray());
        Assert.Equal("5 分钟+", d.FenceOfflineMembers[0].DurationText);
    }

    [Fact]
    public void FenceKeys_ArePolledOnlyWhileDrawerIsOpen()
    {
        var d = Parse(BuildSpec());

        var open = DeviceStateReader.BuildQuery(new[] { d }, d, includeMetrics: false, now: 0);
        Assert.Contains(("ainice.1", 3, 1), open);
        Assert.Contains(("ainice.1", 4, 6), open);
        Assert.DoesNotContain(("ainice.1", 4, 8), open);

        var closed = DeviceStateReader.BuildQuery(new[] { d }, null, includeMetrics: false, now: 0);
        Assert.DoesNotContain(("ainice.1", 3, 1), closed);
        Assert.DoesNotContain(("ainice.1", 4, 1), closed);
    }

    [Fact]
    public void PlainOccupancySensor_HasNoFencePanel()
    {
        var d = Parse(BuildSpec(memberCount: 0, withGroup: false));
        Assert.False(d.HasFencePanel);
        Assert.Null(d.FenceSchema);
        Assert.False(d.IsFenceSensor);
        Assert.Equal("人在传感器", d.SensorKindText);
    }
}