// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Linq;
using System.Text.Json;
using MiHomeHub.Models;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 路由器接入设备：型号只认「厂商.router.型号」这一段，清单按 device_list 的字段解，
/// 在线数以 online 为真的条目为准（数组里混着历史终端）。
/// </summary>
public class RouterClientsTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Theory]
    [InlineData("xiaomi.router.ra67", true)]
    [InlineData("xiaomi.router.rn02", true)]
    [InlineData("isa.router.mr01hl", true)]
    [InlineData("redmi.router.rm1800", true)]
    [InlineData("xiaomi.camera.083ac1", false)]
    [InlineData("chuangmi.plug.v3", false)]
    [InlineData("", false)]
    public void Router_models_are_recognised_by_the_middle_segment(string model, bool expected) =>
        Assert.Equal(expected, RouterGateway.Supports(model));

    [Fact]
    public void Gateway_id_comes_from_the_miwifi_prefix()
    {
        var device = new MijiaDevice { Did = "miwifi.4a2b9c0d", Model = "xiaomi.router.ra67" };
        Assert.Equal("4a2b9c0d", RouterGateway.RouterId(device));
        Assert.Null(RouterGateway.RouterId(new MijiaDevice { Did = "12345", Model = "xiaomi.router.ra67" }));
    }

    [Fact]
    public void Device_list_keeps_offline_terminals_but_only_counts_online_ones()
    {
        var root = Json("""
        {
          "code": 0,
          "wanTX": 1200,
          "devices": [
            { "name": "爸爸的手机", "ip": "192.168.31.23", "mac": "AA:BB:CC:DD:EE:01", "online": 1,
              "signal": -46, "company": "小米通讯",
              "events": [{ "text": "5GHz接入", "originatedTime": 20 }, { "text": "2.4GHz接入", "originatedTime": 10 }] },
            { "originName": "客厅电视", "ip": "192.168.31.44", "mac": "AA:BB:CC:DD:EE:02", "online": 0,
              "connectionType": "lan", "model": "TV-4K" },
            { "name": "旧平板", "mac": "AA:BB:CC:DD:EE:03", "online": false }
          ]
        }
        """);

        var clients = RouterGateway.DecodeClients(root);

        Assert.Equal(3, clients.Count);
        Assert.Equal("爸爸的手机", clients[0].Name);
        Assert.Equal("5G", clients[0].Band);
        Assert.True(clients[0].Online);
        Assert.Equal(-46, clients[0].Signal);
        // originName 兜底名字；有线接入不标成 WiFi 频段
        Assert.Equal("客厅电视", clients[1].Name);
        Assert.Equal("有线", clients[1].Band);
        Assert.False(clients[1].Online);
        Assert.Equal("TV-4K", clients[1].Model);
        Assert.Equal("旧平板", clients[2].Name);
        Assert.Null(clients[2].Band);
        Assert.Equal(1, clients.Count(c => c.Online));
    }

    [Fact]
    public void Only_http_icons_and_dirty_rows_are_dropped()
    {
        var root = Json("""
        {
          "devices": [
            { "name": "音箱", "iconUrl": "https://cdn.example/x.png" },
            { "name": "门铃", "iconUrl": "data:image/png;base64,AAAA" },
            { "iconUrl": "https://cdn.example/y.png" }
          ]
        }
        """);

        var clients = RouterGateway.DecodeClients(root);

        Assert.Equal(2, clients.Count);
        Assert.Equal("https://cdn.example/x.png", clients[0].IconUrl);
        Assert.Null(clients[1].IconUrl);
    }

    [Fact]
    public void Wifi_protocol_is_the_fallback_when_events_are_missing()
    {
        var root = Json("""
        { "devices": [
            { "name": "老固件手机", "wifiprotocol": "2.4G" },
            { "name": "无线但有线标记", "wireless": 0 }
        ] }
        """);

        var clients = RouterGateway.DecodeClients(root);

        Assert.Equal("2.4G", clients[0].Band);
        Assert.Equal("有线", clients[1].Band);
    }

    [Fact]
    public void Panel_summary_counts_online_and_total_then_formats_details()
    {
        var report = new RouterGatewayReport(
            new[]
            {
                new RouterClientInfo("手机", "192.168.31.23", "AA:BB:CC:DD:EE:01", true, -46, "5G", null, "小米通讯",
                    "Xiaomi 14", null),
                new RouterClientInfo("旧平板", null, "AA:BB:CC:DD:EE:03", false, null, null, null, null, null, null)
            },
            true, 1, 2, "RA67", "2.16.29", null, System.Array.Empty<string>());

        var panel = new RouterClientsPanel();
        panel.Apply(report);

        Assert.Equal("1 台在线 · 共 2 台", panel.SummaryText);
        Assert.True(panel.HasItems);
        Assert.False(panel.HasNote);
        // 在线的排前面，离线的压暗
        Assert.Equal("手机", panel.Items[0].Name);
        Assert.Equal("5G", panel.Items[0].Band);
        Assert.Equal(1, panel.Items[0].RowOpacity);
        Assert.Equal(0.58, panel.Items[1].RowOpacity, 3);

        var phone = panel.Items[0];
        Assert.False(phone.IsExpanded);
        Assert.Equal("详情", phone.DetailHint);
        Assert.Contains(phone.Details, d => d.Label == "MAC 地址" && d.Value == "AA:BB:CC:DD:EE:01");
        Assert.Contains(phone.Details, d => d.Label == "接入方式" && d.Value == "5G WiFi");
        Assert.Contains(phone.Details, d => d.Label == "信号强度" && d.Value == "-46 dBm");
        Assert.Contains(phone.Details, d => d.Label == "厂商" && d.Value == "小米通讯");
    }

    [Fact]
    public void Panel_keeps_the_count_and_reason_when_the_list_is_missing()
    {
        var report = new RouterGatewayReport(System.Array.Empty<RouterClientInfo>(), false, 10, null, null, null, null,
            new[] { "路由器没有返回接入设备清单，只显示台数。" });

        var panel = new RouterClientsPanel();
        panel.Apply(report);

        Assert.Equal("10 台在线", panel.SummaryText);
        Assert.True(panel.HasNote);
        Assert.False(panel.HasItems);
        Assert.True(panel.IsEmpty);
    }
}
