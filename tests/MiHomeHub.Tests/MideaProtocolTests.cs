// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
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
    public void ApplianceFrameRoundTripsWithoutMessageIdOrCrc()
    {
        var body = new byte[] { 0x03, 0x01, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x02 };
        var frame = MideaFrame.Build(MideaDeviceType.Dryer, MideaFrameType.Query, body,
            protocolVersion: 0, appendMessageIdCrc: false);

        Assert.Equal(10 + body.Length + 1, frame.Length);   // 只有整帧 checksum，没有消息号 + CRC8
        Assert.True(MideaFrame.TryParseAppliance(frame, out var frameType, out var payload));
        Assert.Equal(MideaFrameType.Query, frameType);
        Assert.Equal(body, payload);                        // 正文最后一字节 0x02 不能被当成 CRC8 切掉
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
        Assert.Equal(22, washerPower.Length);
        Assert.Equal(0x02, washerPower[0]);
        Assert.Equal(0x01, washerPower[1]);
        Assert.All(washerPower[2..], b => Assert.Equal(0xFF, b));  // 后面 20 个 0xFF 都是「不改」

        // 扩展型干衣机同样走 22 字节参数体（3 字节旧式电源帧会被它当成翻转）
        var dryerPower = MideaApplianceCommand.PowerBody(MideaApplianceKind.Dryer, false);
        Assert.Equal(22, dryerPower.Length);
        Assert.Equal(0x00, dryerPower[1]);
        Assert.Equal(0xFF, dryerPower[2]);

        var ovenPower = MideaApplianceCommand.PowerBody(MideaApplianceKind.SteamOven, true);
        Assert.Equal(0x11, ovenPower[1]);              // 蒸烤箱的开机码是 0x11
        Assert.Equal(18, ovenPower.Length);
        var ovenStop = MideaApplianceCommand.OvenStopBody();
        Assert.Equal(18, ovenStop.Length);
        Assert.Equal(0x02, ovenStop[0]);
        Assert.Equal(0x02, ovenStop[1]);               // 先停火回到待机

        var start = MideaApplianceCommand.StartBody(true, new byte[] { 1, 2, 3 });
        Assert.Equal(new byte[] { 0x02, 0xFF, 0x01, 1, 2, 3 }, start);
        Assert.Equal(new byte[] { 0x02, 0xFF, 0x00 }, MideaApplianceCommand.StartBody(false, ReadOnlySpan<byte>.Empty));

        // 洗衣机参数体：程序 [4]、水位 [5]、水温 [7]、脱水 [8]
        var washerParams = MideaApplianceCommand.ParamBody(MideaApplianceKind.Washer, 31, 4, 5, 3);
        Assert.Equal(22, washerParams.Length);
        Assert.Equal(31, washerParams[4]);
        Assert.Equal(3, washerParams[5]);
        Assert.Equal(4, washerParams[7]);
        Assert.Equal(5, washerParams[8]);

        // 干衣机参数体：程序 [4]、干燥度 [9]，没有 [10] 写入
        var dryerParams = MideaApplianceCommand.ParamBody(MideaApplianceKind.Dryer, 3, 2, 9);
        Assert.Equal(3, dryerParams[4]);
        Assert.Equal(2, dryerParams[9]);
        Assert.Equal(0xFF, dryerParams[10]);

        var washerStart = MideaApplianceCommand.WasherStartBody(true, 0x40);
        Assert.Equal(22, washerStart.Length);
        Assert.Equal(0x01, washerStart[2]);
        Assert.Equal(0x40, washerStart[13]);

        var dryerStart = MideaApplianceCommand.DryerStartBody(true, 8, 3);
        Assert.Equal(0x01, dryerStart[2]);
        Assert.Equal(8, dryerStart[4]);
        Assert.Equal(3, dryerStart[9]);
        Assert.Equal(0x00, MideaApplianceCommand.DryerStartBody(false, 8, 2)[2]);

        var cook = MideaApplianceCommand.OvenCookBody(0x5400, 180, 70);
        Assert.Equal(22, cook.Length);
        Assert.Equal(0x01, cook[0]);
        Assert.Equal(0, cook[4]);                       // 旧代码误把 0x11 塞在这里
        Assert.Equal(0x54, cook[6]);
        Assert.Equal(0x00, cook[7]);
        Assert.Equal(1, cook[8]);                       // 70 分钟 = 1 小时 10 分
        Assert.Equal(10, cook[9]);
        Assert.Equal(0xFF, cook[11]);
        Assert.Equal(0, cook[12]);                      // 180 高字节
        Assert.Equal(180, cook[13]);
        Assert.Equal(180, cook[15]);
        Assert.Equal(0, cook[21]);
    }

    [Fact]
    public void ParsesWasherState()
    {
        // body_type 0x03 + 电源 + 运行码 2 + 13 字节洗涤参数 + 进度位（bit2 = 洗涤中）+ 剩余 42 分钟 + 尾部补齐
        var payload = new byte[36];
        payload[0] = 0x03;
        payload[1] = 0x01;
        payload[2] = 0x02;
        payload[4] = 31;                                // 程序：混合洗
        payload[5] = 3;                                 // 水位 3
        payload[7] = 4;                                 // 水温 40℃
        payload[8] = 5;                                 // 脱水 1200 转
        payload[16] = 1 << 2;
        payload[17] = 42;

        Assert.True(MideaApplianceCommand.TryParseState(MideaApplianceKind.Washer, payload, out var state));
        Assert.True(state.Power);
        Assert.True(state.Running);
        Assert.Equal(3, state.Progress);
        Assert.Equal("洗涤中", state.StatusText);
        Assert.Equal(42, state.RemainingMinutes);
        Assert.Equal(13, state.WashData.Length);
        Assert.Equal(31, state.Extras["program"]);
        Assert.Equal(3, state.Extras["waterLevel"]);
        Assert.Equal(4, state.Extras["waterTemp"]);
        Assert.Equal(5, state.Extras["spin"]);
    }

    [Fact]
    public void ParsesDryerState()
    {
        // 干衣机 WashData 12 字节：[4] 程序、[9] 干燥度（2 即穿 / 3 储藏）、[10] 只读当前档
        var payload = new byte[36];
        payload[0] = 0x03;
        payload[1] = 0x01;
        payload[2] = 2;                                 // 运行中
        payload[4] = 8;                                 // 程序：羊毛
        payload[9] = 3;                                 // 储藏
        payload[10] = 2;
        payload[17] = 30;                               // 剩余 30 分钟
        payload[18] = 0;

        Assert.True(MideaApplianceCommand.TryParseState(MideaApplianceKind.Dryer, payload, out var state));
        Assert.True(state.Power);
        Assert.True(state.Running);
        Assert.Equal(12, state.WashData.Length);
        Assert.Equal(30, state.RemainingMinutes);
        Assert.Equal(8, state.Extras["program"]);
        Assert.Equal(3, state.Extras["intensity"]);
        Assert.Equal(2, state.Extras["dryness"]);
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

    /// <summary>0xCA 是冰箱不是空调：解析按 midea-local 的定长状态报文，位定义不能串。</summary>
    [Fact]
    public void ParsesFridgeState()
    {
        // payload = 报文正文（body_type + 24 字节）+ 消息号；TryParseState 会去掉末尾消息号
        var payload = new byte[26];
        payload[0] = 0x00;                              // body_type X00
        payload[2] = 0x5A;                              // 冷藏设定 0x0A、冷冻设定 -12 - 5 = -17
        payload[6] = 0x00;                              // 冷藏 / 冷冻都通电
        payload[12] = 0x86;                             // 24h 能耗 0x0186 = 390 Wh
        payload[13] = 0x01;
        payload[15] = 0x03;                             // 冷藏门 + 冷冻门都开着
        payload[17] = 108;                              // 4.0°C
        payload[18] = 64;                               // -18.0°C

        Assert.True(MideaFridgeCommand.TryParseState(payload, out var state));
        Assert.Equal(4.0, state.FridgeTemp);
        Assert.Equal(-18.0, state.FreezerTemp);
        Assert.Equal(10, state.FridgeSetTemp);
        Assert.Equal(-17, state.FreezerSetTemp);
        Assert.True(state.FridgeDoorOpen);
        Assert.True(state.FreezerDoorOpen);
        Assert.False(state.FlexDoorOpen);
        Assert.Equal(390, state.EnergyWh);
        Assert.True(state.FridgePower);
        Assert.Contains("冷藏 4°C", state.StatusText);
        Assert.Contains("冷冻 -18°C", state.StatusText);
        Assert.Contains("冷藏门未关", state.StatusText);

        // 空调 0x41 那种短回包 / body_type 不对的报文不能当状态
        Assert.False(MideaFridgeCommand.TryParseState(payload.AsSpan(0, 24), out _));
        payload[0] = 0x01;
        Assert.False(MideaFridgeCommand.TryParseState(payload, out _));
    }

    [Theory]
    [InlineData(0xAC, "air-conditioner", "空调", (int)MideaSupport.AirConditioner)]
    [InlineData(0xCC, "air-conditioner", "商用空调", (int)MideaSupport.AirConditioner)]
    [InlineData(0xA1, "air-conditioner", "除湿机", (int)MideaSupport.AirConditioner)]
    [InlineData(0xDB, "washer", "洗衣机", (int)MideaSupport.Appliance)]
    [InlineData(0xD9, "washer", "复式洗衣机", (int)MideaSupport.Appliance)]
    [InlineData(0xDC, "dryer", "干衣机", (int)MideaSupport.Appliance)]
    [InlineData(0xBF, "oven", "蒸烤箱", (int)MideaSupport.Appliance)]
    [InlineData(0xCA, "refrigerator", "冰箱", (int)MideaSupport.Refrigerator)]
    [InlineData(0xE2, "water-heater", "电热水器", (int)MideaSupport.ReadOnly)]
    [InlineData(0xE3, "water-heater", "燃气热水器", (int)MideaSupport.WaterHeater)]
    [InlineData(0xED, "water-purifier", "净水器", (int)MideaSupport.WaterPurifier)]
    [InlineData(0xB6, "range-hood", "抽油烟机", (int)MideaSupport.ReadOnly)]
    [InlineData(0xB8, "robot-vacuum", "扫地机器人", (int)MideaSupport.ReadOnly)]
    [InlineData(0xE1, "dishwasher", "洗碗机", (int)MideaSupport.ReadOnly)]
    [InlineData(0xFA, "air-circulator", "电风扇", (int)MideaSupport.ReadOnly)]
    [InlineData(0xFB, "humidifier", "加湿器", (int)MideaSupport.ReadOnly)]
    [InlineData(0x13, "lamp", "智能灯", (int)MideaSupport.ReadOnly)]
    [InlineData(0x26, "bathroom-heater", "浴霸", (int)MideaSupport.ReadOnly)]
    public void Catalog_RecognizesMideaApplianceTypes(int code, string category, string name, int support)
    {
        var info = MideaDeviceCatalog.Of(code);
        Assert.Equal(category, info.Category);
        Assert.Equal(name, info.TypeName);
        Assert.Equal((MideaSupport)support, info.Support);
        Assert.Equal($"美的{name}", info.Prefix);
    }

    [Fact]
    public void Catalog_UnknownTypesAreIdentificationOnlyNotAc()
    {
        // 以前没列出的型号码一律当空调；现在认不出来就老实说只识别到型号码，不挂空调面板也不发空调报文
        var unknown = MideaDeviceCatalog.Of(0xEE);
        Assert.Equal(MideaDeviceCatalog.GenericCategory, unknown.Category);
        Assert.Equal(MideaSupport.ReadOnly, unknown.Support);
        Assert.NotEqual("air-conditioner", unknown.Category);
        Assert.Equal("美的设备 0xEE", unknown.Prefix);
        Assert.Equal(MideaSupport.ReadOnly, MideaDeviceCatalog.Of(0).Support);
    }

    [Fact]
    public void ProjectsReadOnlyMideaApplianceWithoutAcPanelOrPower()
    {
        var heater = ThirdPartyProjection.Create(new ThirdPartyDevice
        {
            Brand = "midea", Id = "211106253650999", Name = "美的电热水器 0999", Model = "电热水器",
            Category = "water-heater",
        }, "home-1");

        Assert.Equal("water-heater", heater.CategoryName);
        Assert.False(heater.IsAc);
        Assert.Null(heater.AcSchema);                   // 不是空调，不注入空调控制参数
        Assert.False(heater.HasPower);                  // 没有接入控制协议，不给假开关
        Assert.False(heater.HasAppliancePanel);
        Assert.Equal("第三方", heater.RoomName);
    }

    /// <summary>0xD9 复式洗衣机：桶类型 + TLV 帧，没有消息号 / CRC8；帧格式对照云端协议脚本。</summary>
    [Fact]
    public void BuildsAndParsesDuplexWasherFrames()
    {
        Assert.Equal(new byte[] { 0xAA, 0x0E, 0xD9, 0xD0, 0, 0, 0, 0, 0, 0x03, 0xDB, 0x32, 0x01, 0x02, 0x36 },
            MideaDuplexCommand.BuildQuery(MideaDuplexBucket.MainWasher));
        Assert.Equal(new byte[] { 0xAA, 0x0E, 0xD9, 0xD0, 0, 0, 0, 0, 0, 0x03, 0xDA, 0x32, 0x01, 0x01, 0x38 },
            MideaDuplexCommand.BuildQuery(MideaDuplexBucket.SmallWasher));
        Assert.Equal(new byte[] { 0xAA, 0x0E, 0xD9, 0xD0, 0, 0, 0, 0, 0, 0x03, 0xDC, 0x32, 0x01, 0x01, 0x36 },
            MideaDuplexCommand.BuildQuery(MideaDuplexBucket.Dryer));

        // 开关机帧与社区抓包一致：AA 0E D9 ... 02 DA 01 01 01 3A
        Assert.Equal(new byte[] { 0xAA, 0x0E, 0xD9, 0, 0, 0, 0, 0, 0, 0x02, 0xDA, 0x01, 0x01, 0x01, 0x3A },
            MideaDuplexCommand.BuildControl(MideaDuplexBucket.SmallWasher, (MideaDuplexCommand.TagPower, 1)));
        Assert.Equal(new byte[] { 0xAA, 0x0E, 0xD9, 0, 0, 0, 0, 0, 0, 0x02, 0xDB, 0x02, 0x01, 0x01, 0x38 },
            MideaDuplexCommand.BuildControl(MideaDuplexBucket.MainWasher, (MideaDuplexCommand.TagControlStatus, 1)));

        // 回包：大筒 电源开 / 程序 0 / 水温 2 / 脱水 3 / 剩余 42 / 运行 start / 进度 洗涤中 / 无故障 / 位置 2
        var tlvs = new List<byte>();
        void Add(byte tag, params byte[] value)
        {
            tlvs.Add(tag);
            tlvs.Add((byte)value.Length);
            tlvs.AddRange(value);
        }
        Add(0x01, 1);
        Add(0x04, 0);
        Add(0x08, 2);
        Add(0x09, 3);
        Add(0x23, 42);
        Add(0x24, 2);
        Add(0x25, 1 << 2);
        Add(0x26, 0);
        Add(0x32, 2);

        var frame = new byte[11 + tlvs.Count + 1];
        frame[0] = 0xAA;
        frame[1] = (byte)(frame.Length - 1);
        frame[2] = 0xD9;
        frame[9] = 0x03;
        frame[10] = 0xDB;
        tlvs.CopyTo(frame, 11);
        frame[^1] = MideaFrame.Checksum(frame.AsSpan(1, frame.Length - 2));

        Assert.True(MideaDuplexCommand.TryParseReply(frame, out var frameType, out var bucket, out var fields));
        Assert.Equal(MideaFrameType.Query, frameType);
        Assert.Equal(MideaDuplexBucket.MainWasher, bucket);
        Assert.Equal(9, fields.Count);

        var state = MideaDuplexCommand.ParseMainState(fields);
        Assert.True(state.Power);
        Assert.True(state.Running);
        Assert.Equal(3, state.Progress);
        Assert.Equal("洗涤中", state.StatusText);
        Assert.Equal(42, state.RemainingMinutes);
        Assert.Equal(0, state.Extras["program"]);
        Assert.Equal(2, state.Extras["waterTemp"]);
        Assert.Equal(3, state.Extras["spin"]);

        // 校验和被改坏的回包不能当状态
        frame[^1] ^= 0xFF;
        Assert.False(MideaDuplexCommand.TryParseReply(frame, out _, out _, out _));
    }

    /// <summary>
    /// 三个桶的标签不能混用：小筒水温在 0x20、脱水在 0x08；干衣筒只有程序与烘干档。
    /// </summary>
    [Fact]
    public void BuildsPerBucketDuplexParamsAndParsesEachBucket()
    {
        var main = MideaDuplexCommand.ParamFields(MideaDuplexBucket.MainWasher, 3, 4, 5, 1);
        Assert.Equal(new (byte Tag, byte Value)[]
        {
            (0x04, 3), (0x08, 4), (0x09, 5), (0x05, 1),
        }, main);

        var small = MideaDuplexCommand.ParamFields(MideaDuplexBucket.SmallWasher, 26, 2, 4, 1);
        Assert.Equal(new (byte Tag, byte Value)[]
        {
            (0x04, 26), (0x20, 2), (0x08, 4), (0x05, 1),
        }, small);

        var dryer = MideaDuplexCommand.ParamFields(MideaDuplexBucket.Dryer, 16, 2, 4, 1);
        Assert.Equal(new (byte Tag, byte Value)[]
        {
            (0x04, 16), (0x07, 2),
        }, dryer);

        var fields = new Dictionary<byte, byte[]>
        {
            [0x01] = new byte[] { 1 },
            [0x04] = new byte[] { 26 },
            [0x05] = new byte[] { 1 },
            [0x08] = new byte[] { 4 },
            [0x20] = new byte[] { 2 },
            [0x1D] = new byte[] { 18 },
            [0x1E] = new byte[] { 2 },
            [0x1F] = new byte[] { 0 },
            [0x21] = new byte[] { 1 << 4 },
            [0x32] = new byte[] { 1 },
        };
        var state = MideaDuplexCommand.ParseBucketState(MideaDuplexBucket.SmallWasher, fields);
        Assert.True(state.Power);
        Assert.True(state.Running);
        Assert.Equal(26, state.Program);
        Assert.Equal(2, state.WaterTemp);
        Assert.Equal(4, state.Spin);
        Assert.Equal(1, state.WaterLevel);
        Assert.Equal(18, state.RemainMinutes);
        Assert.Equal(5, state.Progress);
        Assert.Equal("烘干中", state.StatusText);

        // 干衣筒：暂停态带故障码按故障算，暂停本身不带故障码
        var dryerFields = new Dictionary<byte, byte[]>
        {
            [0x01] = new byte[] { 1 },
            [0x04] = new byte[] { 16 },
            [0x07] = new byte[] { 3 },
            [0x13] = new byte[] { 3 },
            [0x14] = new byte[] { 0 },
            [0x16] = new byte[] { 25 },
        };
        var dryerState = MideaDuplexCommand.ParseBucketState(MideaDuplexBucket.Dryer, dryerFields);
        Assert.True(dryerState.Paused);
        Assert.Equal("已暂停", dryerState.StatusText);
        Assert.Equal(16, dryerState.Program);
        Assert.Equal(3, dryerState.Intensity);
        Assert.Equal(25, dryerState.RemainMinutes);
    }

    [Fact]
    public void ProjectsFridgeAsReadOnlyWithoutAcPanel()
    {
        var fridge = new ThirdPartyDevice
        {
            Brand = "midea", Id = "211106253651044", Name = "美的冰箱 0449", Model = "冰箱", Category = "refrigerator",
        };
        var projected = ThirdPartyProjection.Create(fridge, "home-1");

        Assert.Equal("device", projected.IconKey);
        Assert.False(projected.IsAc);
        Assert.Null(projected.AcSchema);                // 冰箱不注入空调面板
        Assert.True(projected.IsMideaFridge);
        Assert.False(projected.HasAppliancePanel);      // 美的冰箱走专用面板，不再套通用状态卡
        Assert.False(projected.HasMideaFridgePanel);    // 第一份状态回来前面板不出现
        Assert.False(projected.CanStartPause);
        Assert.False(projected.CanStartWithParams);
    }

    /// <summary>0xE3 燃气热水器：查询 / 开关 / 新老两套参数体与状态解析照 midea-local 对齐。</summary>
    [Fact]
    public void ParsesWaterHeaterStateAndBuildsBodies()
    {
        Assert.Equal(new byte[] { 0x01, 0x01 }, MideaWaterHeaterCommand.QueryBody());
        Assert.Equal(new byte[] { 0x01, 0x01 }, MideaWaterHeaterCommand.PowerBody(true));
        Assert.Equal(new byte[] { 0x02, 0x01 }, MideaWaterHeaterCommand.PowerBody(false));

        var newSet = MideaWaterHeaterCommand.NewSetBody(MideaWaterHeaterCommand.KeyTargetTemp, 45);
        Assert.Equal(21, newSet.Length);
        Assert.Equal(0x14, newSet[0]);
        Assert.Equal(0x08, newSet[1]);
        Assert.Equal(45, newSet[2]);
        Assert.All(newSet[3..], b => Assert.Equal(0, b));

        var legacyState = new MideaWaterHeaterState
        {
            TargetTemp = 44, ZeroColdWater = true, ZeroColdPulse = true, SmartVolume = true, Protection = true,
        };
        var legacy = MideaWaterHeaterCommand.LegacySetBody(legacyState);
        Assert.Equal(15, legacy.Length);
        Assert.Equal(0x04, legacy[0]);
        Assert.Equal(0x01, legacy[1]);
        Assert.Equal(0x03, legacy[2]);                  // 零冷水 0x01 + 固定 0x02
        Assert.Equal(0x38, legacy[3]);                  // 保护 0x08 + 单次 0x10 + 增压 0x20
        Assert.Equal(44, legacy[5]);

        // 状态回包（body_type 0x01）：开机 + 燃烧 + 零冷水，当前 16℃、目标 44℃，单次零冷水 + 水量增压
        var payload = new byte[21];
        payload[0] = 0x01;
        payload[2] = 0x01 | 0x02 | 0x04;
        payload[5] = 16;
        payload[6] = 44;
        payload[8] = 0x08;
        payload[20] = 0x01 | 0x02;
        Assert.True(MideaWaterHeaterCommand.TryParseState(payload, out var parsed));
        Assert.True(parsed.Power);
        Assert.True(parsed.Burning);
        Assert.True(parsed.ZeroColdWater);
        Assert.Equal(16, parsed.CurrentTemp);
        Assert.Equal(44, parsed.TargetTemp);
        Assert.True(parsed.ZeroColdPulse);
        Assert.True(parsed.SmartVolume);
        Assert.Equal("燃烧中", parsed.StatusText);

        payload[2] = 0x04;                              // 关机态：只剩零冷水位
        Assert.True(MideaWaterHeaterCommand.TryParseState(payload, out var off));
        Assert.False(off.Power);
        Assert.Equal("已关机", off.StatusText);

        // 太短的报文不能当状态
        Assert.False(MideaWaterHeaterCommand.TryParseState(payload.AsSpan(0, 6), out _));
    }

    /// <summary>0xE3 燃气热水器投影：拿到整机电源卡，专用面板等第一份状态回来才出现。</summary>
    [Fact]
    public void ProjectsMideaGasWaterHeaterWithPower()
    {
        var heater = ThirdPartyProjection.Create(new ThirdPartyDevice
        {
            Brand = "midea", Id = "211106253650998", Name = "美的燃气热水器 0998", Model = "燃气热水器",
            TypeName = "燃气热水器", Category = "water-heater",
        }, "home-1");

        Assert.True(heater.IsMideaWaterHeater);
        Assert.True(heater.HasPower);
        Assert.True(heater.IsControllable);
        Assert.False(heater.HasMideaWaterHeaterPanel);

        heater.ApplyMideaHeaterState(new Dictionary<string, object?>
        {
            ["power"] = true, ["burning"] = false, ["zeroColdWater"] = true,
            ["zeroColdPulse"] = false, ["smartVolume"] = true, ["currentTemp"] = 16.0, ["targetTemp"] = 44.0,
        });
        Assert.True(heater.HasMideaWaterHeaterPanel);
        Assert.True(heater.IsOn);
        Assert.Equal("待机中", heater.MideaHeaterStatusText);
        Assert.Equal("16℃", heater.MideaHeaterCurrentText);
        Assert.Equal(44, heater.MideaHeaterTargetTemp);
        Assert.True(heater.MideaHeaterZeroCold);
        Assert.True(heater.MideaHeaterSmartVolume);
        Assert.False(heater.MideaHeaterZeroColdPulse);
    }

    /// <summary>0xCA 冰箱长报文：模式位、变温设定、速冷 / 速冻倒计时与保鲜净化字段。</summary>
    [Fact]
    public void ParsesFridgeModesAndFreshnessFields()
    {
        var payload = new byte[33];
        payload[0] = 0x00;
        payload[1] = 0xFF;                              // 八个模式位全亮
        payload[2] = 0x0A | (0x05 << 4);                // 冷藏 10℃、冷冻 -17℃
        payload[3] = 24;                                // 变温 5℃（24 - 19）
        payload[4] = 52;                                // 右变温 -22℃（30 - 52）
        payload[21] = 30;                               // 速冷剩余 30 分钟
        payload[23] = 45;
        payload[24] = 1;                                // 速冻剩余 301 分钟
        payload[27] = 0x01 | 0x02 | 0x04 | (3 << 4);    // 微晶保鲜 + 干区 + 电子净味，湿度档 3
        payload[30] = 0x80 | 5;                         // 智能湿度，湿度设定 5

        Assert.True(MideaFridgeCommand.TryParseState(payload, out var state));
        Assert.True(state.CodeMode);
        Assert.True(state.FreezingMode);
        Assert.True(state.SmartMode);
        Assert.True(state.EnergySavingMode);
        Assert.True(state.HolidayMode);
        Assert.True(state.MoisturizeMode);
        Assert.True(state.PreservationMode);
        Assert.True(state.AcmeFreezingMode);
        Assert.Equal(5, state.FlexSetTemp);
        Assert.Equal(-22, state.RightFlexSetTemp);
        Assert.Equal(30, state.FastColdMinute);
        Assert.Equal(301, state.FastFreezeMinute);
        Assert.True(state.MicrocrystalFresh);
        Assert.True(state.DryZone);
        Assert.True(state.ElectronicSmell);
        Assert.Equal(3, state.HumidityLevel);
        Assert.Equal(5, state.HumiditySetting);
        Assert.True(state.SmartHumidity);
        Assert.Equal(true, MideaFridgeCommand.ToRaw(state)["codeMode"]);
        Assert.Equal(301, MideaFridgeCommand.ToRaw(state)["fastFreezeMinute"]);

        // 冰箱投影回填：冷藏 / 冷冻 / 变温设定、模式标记与倒计时文案
        var fridge = ThirdPartyProjection.Create(new ThirdPartyDevice
        {
            Brand = "midea", Id = "211106253651045", Name = "美的冰箱 0449", Model = "冰箱", TypeName = "冰箱",
            Category = "refrigerator",
        }, "home-1");
        fridge.ApplyMideaFridgeState(MideaFridgeCommand.ToRaw(state));
        Assert.True(fridge.HasMideaFridgePanel);
        Assert.Equal("设定 5℃", fridge.FlexSetText);
        Assert.Equal("设定 10℃", fridge.FridgeSetText);
        Assert.Equal("设定 -17℃", fridge.FreezerSetText);
        Assert.True(fridge.FridgeQuickCool);
        Assert.True(fridge.FridgeQuickFreeze);
        Assert.True(fridge.FridgeMicrocrystalFresh);
        Assert.Equal("速冻剩余 301 分钟", fridge.FridgeFastFreezeText);
        Assert.False(fridge.HasDoorWarning);
    }

    /// <summary>0xED 净水器 FF 记录：真实设备抓包的 FF 正文（去掉帧头与累加和），字段位与 midealan 一致。</summary>
    [Fact]
    public void ParsesWaterPurifierFfRecords()
    {
        var frame = Hex(
            "aa69ed00000000000004ff01030040088201030110000240010000001050563b0000001150"
            + "00c31e00001340730005002030000200236000000000001538a02c01f401e803000000003a"
            + "40000000003b105252100316503c180000003c5041400000000712230f120014");
        var body = frame[10..^1];
        var state = new MideaWaterState();
        Assert.True(MideaWaterCommand.TryApplyResponse(body, state));
        Assert.Equal(0, state.ErrorCode);
        Assert.True(state.Power);
        Assert.True(state.ChildLock);
        Assert.True(state.Standby);
        Assert.True(state.Sleep);
        Assert.True(state.Heat);
        Assert.True(state.Antifreeze);
        Assert.False(state.Wash);
        Assert.False(state.OutWater);
        Assert.False(state.OutHotWater);
        Assert.False(state.Backflow);
        Assert.Equal(82, state.HotPotTemperature);
        Assert.Equal(86, state.Life1);
        Assert.Equal(59, state.Life2);
        Assert.Equal(0, state.Life3);

        // 0x03 定长状态：功耗 / TDS / 滤芯寿命都在各自固定偏移
        var body03 = new byte[52];
        body03[0] = 0x03;
        body03[51] = 0x01;
        body03[20] = 2;
        body03[21] = 3;
        body03[22] = 2;
        body03[23] = 3;
        body03[24] = 4;
        body03[27] = 4;
        body03[28] = 5;
        body03[29] = 6;
        body03[30] = 7;
        var alt = new MideaWaterState();
        Assert.True(MideaWaterCommand.TryApplyResponse(body03, alt));
        Assert.True(alt.Power);
        Assert.False(alt.ChildLock);
        Assert.Equal(770, alt.WaterConsumption);
        Assert.Equal(1284, alt.InTds);
        Assert.Equal(1798, alt.OutTds);
        Assert.Equal(2, alt.Life1);
        Assert.Equal(3, alt.Life2);
        Assert.Equal(4, alt.Life3);
    }

    /// <summary>0x06 茶吧机（子类型 395）：0x06 正文尾部带水温、加热、保温等状态位。</summary>
    [Fact]
    public void ParsesTeaBarBody06()
    {
        var body = new byte[53];
        body[0] = 0x06;
        body[3] = 32;
        body[10] = 45;
        body[48] = 0x01;                                // 保温
        body[49] = 0x01;                                // 加热标志
        body[51] = 0x01 | 0x04;                         // 电源 + 加热中
        var state = new MideaWaterState { Subtype = MideaWaterCommand.TeaBarSubtype };
        Assert.True(MideaWaterCommand.TryApplyResponse(body, state));
        Assert.True(state.Power);
        Assert.True(state.Heating);
        Assert.True(state.KeepWarm);
        Assert.Equal(32, state.CurrentTemp);
        Assert.Equal(45, state.TargetTemp);
        Assert.Equal("加热中", state.StatusText);
        Assert.True(state.IsRunning);

        // 子类型不是茶吧机时同样的正文只当普通 0x06 状态，不解茶吧字段
        var purifier = new MideaWaterState();
        Assert.True(MideaWaterCommand.TryApplyResponse(body, purifier));
        Assert.True(purifier.Power);
        Assert.Null(purifier.CurrentTemp);
        Assert.Null(purifier.Heating);
    }

    [Fact]
    public void BuildsWaterPurifierControlBody()
    {
        // 开关：X15 + 1 条 pack，tag 0x0100 = 电源
        Assert.Equal(new byte[] { 0x15, 0x01, 0x01, 0x00, 0x01, 0x01, 0x00, 0x00 },
            MideaWaterCommand.PowerBody(true));
        // 冲洗：开带 60 秒、关归零
        Assert.Equal(new byte[] { 0x15, 0x01, 0x01, 0x00, 0x03, 0x01, 0x3C, 0x00 },
            MideaWaterCommand.WashBody(true));
        Assert.Equal(new byte[] { 0x15, 0x01, 0x01, 0x00, 0x03, 0x00, 0x00, 0x00 },
            MideaWaterCommand.WashBody(false));
        // 目标温度：先写 0x0401 温度（addition 0x0A）再开加热 0x0405
        var temp = MideaWaterCommand.TargetTempBody(85);
        Assert.Equal(new byte[] { 0x15, 0x01, 0x02, 0x01, 0x04, 85, 0x0A, 0x00, 0x05, 0x04, 0x01, 0x00, 0x00 }, temp);
        // 查询类型按子类型选择，未知子类型三条都问
        Assert.Equal(new byte[] { 0x04 }, MideaWaterCommand.QueryBodyTypes(309));
        Assert.Equal(new byte[] { 0x06 }, MideaWaterCommand.QueryBodyTypes(395));
        Assert.Equal(new byte[] { 0x00, 0x01, 0xFF }, MideaWaterCommand.QueryBodyTypes(0));
        Assert.Equal(new byte[] { 0x01, 0x01 }, MideaWaterCommand.QueryBody(0x01));
    }

    [Fact]
    public void WaterSpecMapsPropertiesAndWrites()
    {
        var spec = MideaWaterSpec.PurifierSpec;
        Assert.True(spec.Valid);
        Assert.Equal("pure-water-output", spec.CumuOutProp?.Name);
        Assert.Equal(3, System.Linq.Enumerable.Count(spec.ConsumableProps));
        Assert.Equal("on", spec.AnyWritableOn?.Name);
        Assert.True(MideaWaterSpec.TryMapWrite(2, 3, out var kind));
        Assert.Equal(ThirdPartyCommandKind.WaterWash, kind);
        Assert.False(MideaWaterSpec.TryMapWrite(3, 1, out _));

        var snapshot = new DeviceSnapshot
        {
            Power = true,
            Raw = new Dictionary<string, object?>
            {
                ["outTds"] = 23,
                ["waterConsumption"] = 1234.5,
                ["life1"] = 80,
                ["life3"] = 40,
            },
        };
        Assert.Equal(23, MideaWaterSpec.ValueOf(snapshot, 2, 5));
        Assert.Equal(1234.5, MideaWaterSpec.ValueOf(snapshot, 2, 6));
        Assert.Equal(80, MideaWaterSpec.ValueOf(snapshot, 3, 1));
        Assert.Equal(40, MideaWaterSpec.ValueOf(snapshot, 3, 3));
        Assert.Null(MideaWaterSpec.ValueOf(snapshot, 3, 4));

        var tea = MideaWaterSpec.TeaBarSpec;
        Assert.Equal("target-temperature", tea.FindProp(2, 9)?.Name);
        Assert.Equal("current-temperature", tea.FindProp(2, 10)?.Name);
    }

    [Fact]
    public void ProjectsMideaWaterPurifierWithLocalSpec()
    {
        var purifier = ThirdPartyProjection.Create(new ThirdPartyDevice
        {
            Brand = "midea", Id = "210006724245047", Name = "净水机", Model = "净水器",
            Category = "water-purifier",
        }, "home-1");
        Assert.True(purifier.IsWaterPurifier);
        Assert.True(purifier.HasAppliancePanel);
        Assert.False(purifier.IsAc);
        Assert.False(purifier.CanStartPause);
        purifier.ApplySpec(MideaWaterSpec.PurifierSpec);
        Assert.True(purifier.HasPower);                 // 本地规格挂了 on，电源卡可用
        Assert.Equal(2, purifier.PowerSiid);
        Assert.Equal(1, purifier.PowerPiid);
    }
}
