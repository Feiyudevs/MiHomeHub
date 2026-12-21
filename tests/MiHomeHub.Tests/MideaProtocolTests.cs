// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using MiHomeHub.Services.ThirdParty;
using MiHomeHub.Services.ThirdParty.Midea;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 美的协议的离线验证：样本全部来自公开实现 msmart-ng 的测试用例（真实设备回包），
/// 用来钉死「发现解析 / 5A5A 解包 / V3 解包 / 状态解析」四件事，不需要真机。
/// </summary>
public sealed class MideaProtocolTests
{
    private static byte[] Hex(string value) => Convert.FromHexString(value.Replace(" ", ""));

    [Fact]
    public void ParsesV2DiscoveryResponse()
    {
        var raw = Hex(
            "5a5a011178007a8000000000000000000000000060ca0000000e0000000000000000000001000000c08651cb1b88a167bdcf7d37534ef81312d39429bf9b2673f200b635fae369a560fa9655eab8344be22b1e3b024ef5dfd392dc3db64dbffb6a66fb9cd5ec87a78000cd9043833b9f76991e8af29f3496");

        Assert.True(MideaDiscovery.TryParse(raw, "10.100.1.140", out var hit, out var error), error);
        Assert.NotNull(hit);
        Assert.Equal(2, hit!.Version);
        Assert.Equal("10.100.1.140", hit.Ip);
        Assert.Equal(6444, hit.Port);
        Assert.Equal(15393162840672, hit.DeviceId);
        Assert.Equal("net_ac_F7B4", hit.Name);
        Assert.Equal("000000P0000000Q1F0C9D153F7B40000", hit.SerialNumber);
        Assert.Equal(0xAC, hit.DeviceType);
    }

    [Fact]
    public void ParsesV3DiscoveryResponse()
    {
        var raw = Hex(
            "837000c8200f00005a5a0111b8007a800000000061433702060817143daa00000086000000000000000001800000000041c7129527bc03ee009284a90c2fbd2f179764ac35b55e7fb0e4ab0de9298fa1a5ca328046c603fb1ab60079d550d03546b605180127fdb5bb33a105f5206b5f008bffba2bae272aa0c96d56b45c4afa33f826a0a4215d1dd87956a267d2dbd34bdfb3e16e33d88768cc4c3d0658937d0bb19369bf0317b24d3a4de9e6a13106f7ceb5acc6651ce53d684a32ce34dc3a4fbe0d4139de99cc88a0285e14657045");

        Assert.True(MideaDiscovery.TryParse(raw, "10.100.1.239", out var hit, out var error), error);
        Assert.NotNull(hit);
        Assert.Equal(3, hit!.Version);
        Assert.Equal(147334558165565, hit.DeviceId);
        Assert.Equal("net_ac_63BA", hit.Name);
        Assert.Equal("000000P0000000Q1B88C29C963BA0000", hit.SerialNumber);
        Assert.Equal(0xAC, hit.DeviceType);
        Assert.Equal(6444, hit.Port);
    }

    [Fact]
    public void DecodesV2Packet()
    {
        var packet = Hex(
            "5a5a01116800208000000000000000000000000060ca0000000e0000000000000000000001000000c6a90377a364cb55af337259514c6f96bf084e8c7a899b50b68920cdea36cecf11c882a88861d1f46cd87912f201218c66151f0c9fbe5941c5384e707c36ff76");
        var expected = Hex("aa22ac00000000000303c0014566000000300010045cff2070000000000000008bed19");

        Assert.True(MideaPacket.TryDecode(packet, out var frame));
        Assert.Equal(expected, frame);
    }

    [Fact]
    public void DecodesV3PacketAndInnerFrame()
    {
        var packet = Hex(
            "8370008e2063ec2b8aeb17d4e3aff77094dde7fa65cf22671adf807f490a97b927347943626e9b4f58362cf34b97a0d641f8bf0c8fcbf69ad8cca131d2d7baa70ef048c5e3f3dc78da8af4598ff47aee762a0345c18815d91b50a24dedcacde0663c4ec5e73a963dc8bbbea9a593859996eb79dcfcc6a29b96262fcaa8ea6346366efea214e4a2e48caf83489475246b6fef90192b00");
        var localKey = Hex("55a0a178746a424bf1fc6bb74b9fb9e4515965048d24ce8dc72aca91597d05ab");
        var expectedFrame = Hex("aa23ac00000000000303c00145660000003c0010045c6800000000000000000000018426");

        Assert.True(MideaV3Packet.TryDecodeEncrypted(packet, localKey, out var inner));
        Assert.True(MideaPacket.TryDecode(inner, out var frame));
        Assert.Equal(expectedFrame, frame);
    }

    [Fact]
    public void ParsesStateResponse()
    {
        var frame = Hex("aa22ac00000000000303c0014566000000300010045eff00000000000000000069fdb9");

        Assert.True(MideaFrame.TryParse(frame, out var frameType, out var payload));
        Assert.Equal(MideaFrameType.Query, frameType);
        Assert.True(MideaAcCommand.TryParseState(payload, out var state));
        Assert.Equal(21.0, state.TargetTemp);
        Assert.Equal(22.0, state.IndoorTemp);
        Assert.Null(state.OutdoorTemp);
    }

    [Fact]
    public void BuildsControlBodyWithHalfDegreeAndMode()
    {
        var state = new MideaAcState
        {
            Power = true,
            Mode = 4,
            TargetTemp = 26.5,
            FanRaw = 60,
            Eco = true,
        };

        var body = MideaAcCommand.ControlBody(state);

        Assert.Equal(0x40, body[0]);
        Assert.Equal(0x01, body[1] & 0x01);
        Assert.Equal(0x10, body[2] & 0x10);            // 半度位
        Assert.Equal(10, body[2] & 0x0F);              // 26 - 16
        Assert.Equal(4, (body[2] >> 5) & 0x07);        // 制热
        Assert.Equal(60, body[3]);
        Assert.Equal(0x80, body[9] & 0x80);            // ECO
    }

    [Fact]
    public void RoundTripsControlFrame()
    {
        var state = new MideaAcState { Power = true, Mode = 2, TargetTemp = 24, FanRaw = 102 };
        var frame = MideaFrame.Build(MideaDeviceType.AirConditioner, MideaFrameType.Control,
            MideaAcCommand.ControlBody(state));

        Assert.True(MideaFrame.TryParse(frame, out var frameType, out var payload));
        Assert.Equal(MideaFrameType.Control, frameType);
        // 控制报文（0x40）不是状态回包（0xC0），这里直接查字段位
        Assert.Equal(0x40, payload[0]);
        Assert.Equal(0x01, payload[1] & 0x01);
        Assert.Equal(2, (payload[2] >> 5) & 0x07);
        Assert.Equal(102, payload[3]);
    }

    [Fact]
    public void MapsFanLevels()
    {
        Assert.Equal(0, MideaProvider.FanLevelOf(102));
        Assert.Equal(1, MideaProvider.FanLevelOf(20));
        Assert.Equal(5, MideaProvider.FanLevelOf(100));
        Assert.Equal(3, MideaProvider.FanLevelOf(62));
        Assert.Equal(102, MideaProvider.FanRawOf(0));
        Assert.Equal(100, MideaProvider.FanRawOf(5));
    }

    [Fact]
    public void MideaProjectionUsesRawBrandCodes()
    {
        var device = new ThirdPartyDevice { Brand = "midea", Id = "42", Name = "美的空调 63BA", Model = "空调" };
        var projected = ThirdPartyProjection.Create(device, "home-1");
        var schema = ThirdPartyProjection.BuildAcSchema("midea");

        Assert.Equal("midea:42", projected.Did);
        Assert.Equal("ac", projected.IconKey);
        Assert.Contains(schema.Modes, m => m.Value == 2 && m.Label == "制冷");
        Assert.Contains(schema.Modes, m => m.Value == 5 && m.Label == "送风");
        Assert.Equal(6, schema.Fans.Count);
    }

    [Fact]
    public void BuildsApplianceQueriesPerCategory()
    {
        // 洗衣机 / 干衣机查询正文只有一个 body_type 0x03，蒸烤箱是 0x01
        Assert.Equal(new byte[] { 0x03 }, MideaApplianceCommand.QueryBody(MideaApplianceKind.Washer));
        Assert.Equal(new byte[] { 0x03 }, MideaApplianceCommand.QueryBody(MideaApplianceKind.Dryer));
        Assert.Equal(new byte[] { 0x01 }, MideaApplianceCommand.QueryBody(MideaApplianceKind.SteamOven));

        var washerPower = MideaApplianceCommand.PowerBody(MideaApplianceKind.Washer, true);
        Assert.Equal(0x02, washerPower[0]);
        Assert.Equal(0x01, washerPower[1]);
        Assert.Equal(19, washerPower.Length - 2);      // 后面 19 个 0xFF 都是「不改」

        var ovenPower = MideaApplianceCommand.PowerBody(MideaApplianceKind.SteamOven, true);
        Assert.Equal(0x11, ovenPower[1]);              // 蒸烤箱的开机码是 0x11

        var start = MideaApplianceCommand.StartBody(true, new byte[] { 1, 2, 3 });
        Assert.Equal(new byte[] { 0x02, 0xFF, 0x01, 1, 2, 3 }, start);
        Assert.Equal(new byte[] { 0x02, 0xFF, 0x00 }, MideaApplianceCommand.StartBody(false, ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void ParsesWasherState()
    {
        // body_type 0x03 + 电源 + 运行码 2 + 13 字节洗涤参数 + 进度位（bit2 = 洗涤中）+ 剩余 42 分钟
        var payload = new byte[19];
        payload[0] = 0x03;
        payload[1] = 0x01;
        payload[2] = 0x02;
        payload[16] = 1 << 2;
        payload[17] = 42;

        Assert.True(MideaApplianceCommand.TryParseState(MideaApplianceKind.Washer, payload, out var state));
        Assert.True(state.Power);
        Assert.True(state.Running);
        Assert.Equal(3, state.Progress);
        Assert.Equal("洗涤中", state.StatusText);
        Assert.Equal(42, state.RemainingMinutes);
        Assert.Equal(13, state.WashData.Length);
    }

    [Fact]
    public void ParsesOvenState()
    {
        var payload = new byte[33];
        payload[0] = 0x01;
        payload[22] = 1;                                // 1 小时
        payload[23] = 2;                                // 2 分
        payload[24] = 3;                                // 3 秒
        payload[25] = 0;
        payload[26] = 180;                              // 当前腔体温度
        payload[31] = 0x03;                             // 工作中
        payload[32] = 0x02;                             // 门开着

        Assert.True(MideaApplianceCommand.TryParseState(MideaApplianceKind.SteamOven, payload, out var state));
        Assert.True(state.Running);
        Assert.Equal("工作中", state.StatusText);
        Assert.Equal(63, state.RemainingMinutes);       // 3723 秒向上取整
        Assert.Equal(180, state.CurrentTemp);
        Assert.True(state.DoorOpen);
    }

    [Fact]
    public void ProjectsApplianceWithoutAcPanel()
    {
        var washer = new ThirdPartyDevice
        {
            Brand = "midea", Id = "7", Name = "美的洗衣机 0866", Model = "洗衣机", Category = "washer",
        };
        var projected = ThirdPartyProjection.Create(washer, "home-1");

        Assert.Equal("washer", projected.IconKey);
        Assert.True(projected.IsAppliance);
        Assert.True(projected.CanStartPause);
        Assert.Null(projected.AcSchema);                // 家电不注入空调面板
        Assert.True(projected.HasPower);                // 但保留整机开关
        Assert.False(projected.IsAc);

        var oven = ThirdPartyProjection.Create(new ThirdPartyDevice
        {
            Brand = "midea", Id = "8", Name = "美的蒸烤箱 0403", Model = "蒸烤箱", Category = "oven",
        }, "home-1");
        Assert.Equal("oven", oven.IconKey);
        Assert.False(oven.CanStartPause);               // 蒸烤箱只有开关
    }
}
