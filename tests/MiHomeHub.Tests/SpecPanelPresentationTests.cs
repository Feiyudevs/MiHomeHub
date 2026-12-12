// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Linq;
using System.Text.Json;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 路由器高级设置的控件形态：规格没写人话的枚举不再画成「0」胶囊，
/// 信道/带宽走下拉与分段，RGB 颜色走色块，限速走步进器。
/// </summary>
public class SpecPanelPresentationTests
{
    private static MijiaDevice Router() => new() { Name = "路由器", Model = "xiaomi.router.ra80" };

    private static DeviceSpec RouterSpec()
    {
        const string json = """
        [
          {
            "iid": 3,
            "type": "urn:miot-spec-v2:service:wifi:0000788F:xiaomi-ra80:1",
            "description": "WiFi Managerment",
            "comment": "WiFi管理",
            "properties": [
              {
                "iid": 5,
                "type": "urn:miot-spec-v2:property:encrypted-strength:000000E4:xiaomi-ra80:1",
                "description": "Encrypted Strength",
                "format": "uint8",
                "access": ["read", "write", "notify"],
                "value-list": [{ "value": 0, "description": "" }],
                "comment": "加密强度"
              },
              {
                "iid": 6,
                "type": "urn:miot-spec-v2:property:signal-strength:000000E5:xiaomi-ra80:1",
                "description": "Signal Strength",
                "format": "uint8",
                "access": ["read", "write", "notify"],
                "value-list": [{ "value": 0, "description": "" }],
                "comment": "发射信号强度"
              },
              {
                "iid": 7,
                "type": "urn:miot-spec-v2:property:wifi-channel:000000E6:xiaomi-ra80:1",
                "description": "WiFi Channel",
                "format": "uint8",
                "access": ["read", "write", "notify"],
                "value-range": [1, 14, 1],
                "comment": "WiFi网络信道"
              },
              {
                "iid": 8,
                "type": "urn:miot-spec-v2:property:wifi-bandwidth:000000E7:xiaomi-ra80:1",
                "description": "WiFi Bandwidth",
                "format": "uint8",
                "access": ["read", "write", "notify"],
                "value-range": [20, 40, 10],
                "comment": "WiFi信道带宽"
              }
            ]
          },
          {
            "iid": 4,
            "type": "urn:miot-spec-v2:service:guest-wifi:00007890:xiaomi-ra80:1",
            "description": "Guest WiFi",
            "comment": "访客WiFi管理",
            "properties": [
              {
                "iid": 9,
                "type": "urn:miot-spec-v2:property:max-upload-speed:000000E9:xiaomi-ra80:1",
                "description": "Max Upload Speed",
                "format": "uint32",
                "access": ["read", "write", "notify"],
                "value-range": [0, 1000, 1],
                "comment": "最大上传速度"
              },
              {
                "iid": 10,
                "type": "urn:miot-spec-v2:property:max-download-speed:000000EA:xiaomi-ra80:1",
                "description": "Max Download Speed",
                "format": "uint32",
                "access": ["read", "write", "notify"],
                "value-range": [1, 10000, 1],
                "comment": "最大下载速度"
              }
            ]
          },
          {
            "iid": 5,
            "type": "urn:miot-spec-v2:service:indicator-light:00007803:xiaomi-ra80:1",
            "description": "Indicator Light",
            "comment": "指示灯",
            "properties": [
              {
                "iid": 2,
                "type": "urn:miot-spec-v2:property:mode:00000008:xiaomi-ra80:1",
                "description": "Mode",
                "format": "uint8",
                "access": ["read", "write", "notify"],
                "value-list": [{ "value": 0, "description": "Auto", "comment": "自动" }],
                "comment": "模式"
              },
              {
                "iid": 3,
                "type": "urn:miot-spec-v2:property:brightness:0000000D:xiaomi-ra80:1",
                "description": "Brightness",
                "format": "uint8",
                "access": ["read", "write", "notify"],
                "unit": "percentage",
                "value-range": [1, 100, 1],
                "comment": "亮度"
              },
              {
                "iid": 4,
                "type": "urn:miot-spec-v2:property:color:0000000E:xiaomi-ra80:1",
                "description": "Color",
                "format": "uint32",
                "access": ["read", "write", "notify"],
                "unit": "rgb",
                "value-range": [0, 16777215, 1],
                "comment": "颜色"
              },
              {
                "iid": 5,
                "type": "urn:miot-spec-v2:property:color-temperature:0000000F:xiaomi-ra80:1",
                "description": "Color Temperature",
                "format": "uint32",
                "access": ["read", "write", "notify"],
                "unit": "kelvin",
                "value-range": [1000, 10000, 1],
                "comment": "色温"
              }
            ]
          }
        ]
        """;
        using var doc = JsonDocument.Parse(json);
        var spec = DeviceSpecService.Parse(doc.RootElement);
        DeviceSpecService.ApplyModelQuirks(spec, Router());
        return spec;
    }

    private static SpecPropertyDef Prop(DeviceSpec spec, string name) =>
        spec.Properties.Single(p => p.Name == name);

    [Fact]
    public void OpaqueRouterEnums_AreHiddenFromPanel()
    {
        var spec = RouterSpec();
        Assert.True(Prop(spec, "encrypted-strength").HideFromPanel);
        Assert.True(Prop(spec, "signal-strength").HideFromPanel);
    }

    [Fact]
    public void WifiChannel_BecomesChannelChoices()
    {
        var channel = Prop(RouterSpec(), "wifi-channel");
        Assert.Equal(SpecControlKind.Choice, channel.Kind);
        Assert.Equal(14, channel.Options.Count);
        Assert.Equal("信道 1", channel.Options[0].Label);
        Assert.Equal(1, channel.Options[0].Value);
        Assert.Equal("信道 14", channel.Options[^1].Label);
    }

    [Fact]
    public void WifiBandwidth_BecomesMhzChoices()
    {
        var bandwidth = Prop(RouterSpec(), "wifi-bandwidth");
        Assert.Equal(SpecControlKind.Choice, bandwidth.Kind);
        Assert.Equal(new[] { 20, 30, 40 }, bandwidth.Options.Select(o => o.Value));
        Assert.Equal("20 MHz", bandwidth.Options[0].Label);
    }

    [Fact]
    public void MaxSpeed_UsesKilobyteUnitAndStepper()
    {
        var spec = RouterSpec();
        var upload = Prop(spec, "max-upload-speed");
        var download = Prop(spec, "max-download-speed");
        Assert.Equal("KB/s", upload.Unit);
        Assert.Equal("KB/s", download.Unit);
        Assert.True(Vm(spec, upload).IsStepper);
        Assert.True(Vm(spec, download).IsStepper);
    }

    [Fact]
    public void IndicatorColor_IsColorChipNotSlider()
    {
        var color = Prop(RouterSpec(), "color");
        Assert.True(color.IsColor);
        var vm = Vm(RouterSpec(), color);
        Assert.True(vm.IsColor);
        Assert.False(vm.IsSlider);
        vm.SetNumberQuiet(0x336699);
        Assert.Equal("#336699", vm.ColorHex);
    }

    [Fact]
    public void SingleOptionMode_ShowsTextInsteadOfPill()
    {
        var spec = RouterSpec();
        var vm = Vm(spec, Prop(spec, "mode"));
        Assert.True(vm.IsStaticChoice);
        Assert.True(vm.IsValue);
        Assert.False(vm.IsLargeChoice);
        Assert.Equal("自动", vm.ValueText);
    }

    [Fact]
    public void BrightnessAndColorTemperature_KeepSliders()
    {
        var spec = RouterSpec();
        Assert.True(Vm(spec, Prop(spec, "brightness")).IsSlider);
        Assert.False(Vm(spec, Prop(spec, "brightness")).IsStepper);
        Assert.True(Vm(spec, Prop(spec, "color-temperature")).IsSlider);
        Assert.False(Vm(spec, Prop(spec, "color-temperature")).IsStepper);
    }

    private static SpecPropVm Vm(DeviceSpec spec, SpecPropertyDef def)
    {
        var vm = new SpecPropVm { Device = Router(), Def = def };
        foreach (var option in def.Options)
            vm.Options.Add(new SpecOptionVm { Prop = vm, Def = option });
        vm.InitDefaults();
        return vm;
    }
}
