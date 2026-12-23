// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using MiHomeHub.Models;
using MiHomeHub.Services.DeviceState;
using MiHomeHub.Services.ThirdParty;
using MiHomeHub.Services.ThirdParty.Roborock;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 石头本地协议的离线验证：帧布局、时间戳乱序、1.0 加密、CRC 位置、状态解析与投影。
/// 期望值全部来自 python-roborock 的 <c>protocol.py</c> / <c>v1_protocol.py</c>，不需要真机。
/// </summary>
public sealed class RoborockProtocolTests
{
    private const string LocalKey = "0123456789abcdef";

    [Fact]
    public void EncodeTimestampMatchesOfficialScramble()
    {
        // python: f"{1737374400:x}".zfill(8) = "678e3ac0"，按 [5,6,3,7,1,2,0,4] 取字符
        Assert.Equal("ace07863", RoborockProtocol.EncodeTimestamp(1737374400));
    }

    [Fact]
    public void V1KeyIsMd5OfScrambledTimestampAndSalt()
    {
        var expected = System.Security.Cryptography.MD5.HashData(
            Encoding.ASCII.GetBytes("ace07863" + LocalKey + "TXdfu$jyZ#TZHsg4"));
        Assert.Equal(expected, RoborockProtocol.DeriveV1Key(LocalKey, 1737374400));
    }

    [Fact]
    public void BuildsFrameWithLengthThenBodyThenCrc()
    {
        var payload = Encoding.UTF8.GetBytes("{\"dps\":{\"101\":\"{}\"},\"t\":1737374400}");
        var frame = RoborockProtocol.BuildFrame(new RoborockMessage
        {
            Version = RoborockProtocol.VersionV1,
            Seq = 7,
            Random = 12345,
            Timestamp = 1737374400,
            Protocol = 4,
            Payload = payload,
        }, LocalKey);

        Assert.Equal("1.0", Encoding.ASCII.GetString(frame, 4, 3));
        // 长度前缀 = 报文 + CRC，不含前缀自身
        Assert.Equal(frame.Length - 4, ReadInt(frame, 0));
        Assert.Equal(7, ReadInt(frame, 7));
        Assert.Equal(12345, ReadInt(frame, 11));
        Assert.Equal(1737374400, ReadInt(frame, 15));
        Assert.Equal(4, (frame[19] << 8) | frame[20]);

        // 1.0 的载荷是 AES-ECB + PKCS7：长度是 16 的整数倍，且不是明文
        var encryptedLength = (frame[21] << 8) | frame[22];
        Assert.Equal(0, encryptedLength % 16);
        Assert.True(encryptedLength >= payload.Length);

        // 最后 4 字节是 CRC32(报文)，用独立实现复核，避免和被测代码同错
        var body = frame.AsSpan(4, frame.Length - 8).ToArray();
        Assert.Equal(Crc32(body), (uint)ReadInt(frame, frame.Length - 4));
    }

    [Fact]
    public void ParsesFrameAfterGarbage()
    {
        var payload = Encoding.UTF8.GetBytes("{\"dps\":{\"101\":\"{}\"}}");
        var frame = RoborockProtocol.BuildFrame(new RoborockMessage
        {
            Version = RoborockProtocol.VersionV1,
            Seq = 9,
            Random = 42,
            Timestamp = 1737374400,
            Protocol = 4,
            Payload = payload,
        }, LocalKey);

        var garbled = new byte[] { 0x00, 0x01, 0x02 }.Concat(frame).ToArray();
        var messages = RoborockProtocol.Parse(garbled, LocalKey, 0, 0, out var consumed);

        var message = Assert.Single(messages);
        Assert.Equal("1.0", message.Version);
        Assert.Equal(9, message.Seq);
        Assert.Equal(payload, message.Payload);
        Assert.True(message.ChecksumOk);
        Assert.Equal(garbled.Length, consumed);
    }

    [Fact]
    public void EmptyPayloadFrameStillCarriesLengthAndCrc()
    {
        // 握手帧没有载荷：长度前缀仍是「报文 + CRC」，设备按长度收满这一条
        var frame = RoborockProtocol.BuildFrame(new RoborockMessage
        {
            Version = RoborockProtocol.VersionV1,
            Seq = 1,
            Random = 10001,
            Timestamp = 1737374400,
            Protocol = 0,
        }, LocalKey);

        Assert.Equal(4 + 19 + 4, frame.Length);   // 长度前缀 + 19 字节头 + CRC（无载荷）
        Assert.Equal(frame.Length - 4, ReadInt(frame, 0));
        Assert.Equal(0, (frame[21] << 8) | frame[22]);
    }
    [Fact]
    public void ParsesDeviceEmptyFrameWithoutLengthField()
    {
        // 真机样本：请求确认帧只有 17 字节头（长度前缀同样是 17），没有载荷长度字段也没有 CRC。
        // 这一段以前会被当成「半包」一直留在缓冲里，把紧随其后的响应帧咬坏
        var ack = Convert.FromHexString("000000114C3031000A1AF3903EE3546B2100220005");

        var messages = RoborockProtocol.Parse(ack, LocalKey, 0, 0, out var consumed);

        var message = Assert.Single(messages);
        Assert.Equal(5, message.Protocol);
        Assert.Empty(message.Payload);
        Assert.Equal(ack.Length, consumed);
    }

    [Fact]
    public void ParsesFrameRightAfterDeviceEmptyFrame()
    {
        var ack = Convert.FromHexString("000000114C3031000A1AF3903EE3546B2100220005");
        var payload = Encoding.UTF8.GetBytes("{\"dps\":{\"101\":\"{}\"}}");
        var frame = RoborockProtocol.BuildFrame(new RoborockMessage
        {
            Version = RoborockProtocol.VersionV1,
            Seq = 11,
            Random = 4242,
            Timestamp = 1737374400,
            Protocol = 4,
            Payload = payload,
        }, LocalKey);

        var messages = RoborockProtocol.Parse(ack.Concat(frame).ToArray(), LocalKey, 0, 0, out _);

        Assert.Equal(2, messages.Count);
        Assert.Equal(payload, messages[1].Payload);
    }

    [Fact]
    public void L01EncryptionMatchesOfficialVector()
    {
        // 向量取自 python-roborock tests/protocols/test_l01_protocol.py：
        // 密钥 / 时间戳 / 序号 / nonce / 连接 nonce / ack nonce 与密文一一对应，能逐字节对账
        var payload = Encoding.UTF8.GetBytes(
            "{\"dps\":{\"101\":\"{\\\"id\\\":1806,\\\"method\\\":\\\"get_prop\\\",\\\"params\\\":[\\\"get_status\\\"]}\"},\"t\":1753606905}");
        var frame = RoborockProtocol.BuildFrame(new RoborockMessage
        {
            Version = RoborockProtocol.VersionL01,
            Seq = 1,
            Random = 304251,
            Timestamp = 1753606905,
            Protocol = 4,
            Payload = payload,
        }, "b8Hj5mFk3QzT7rLp", 893563, 485592656);

        var cipherLength = (frame[21] << 8) | frame[22];
        var cipher = Convert.ToHexString(frame.AsSpan(23, cipherLength)).ToLowerInvariant();

        Assert.Equal(
            "fd60c8daca1ccae67f6077477bfa9d37189a38d75b3c4a907c2435d3c146ee84d8f99597e3e1571a015961ceaa4d64bc3695fae024c341" +
            "6737d77150341de29cad2f95bfaf532358f12bbff89f140fef5b1ee284c3abfe3b83a577910a72056dab4d5a75b182d1a0cba145e3e450" +
            "f3927443", cipher);
    }

    [Fact]
    public void DecryptsL01BroadcastFromRealDevice()
    {
        // 样本是真机 P20 Pro（a134）在 UDP 58866 上的原始广播包：
        // 版本(3) + 未知(4) + 未知(2) + 长度(2) + GCM 密文与 tag + CRC(4)，载荷从第 11 字节开始
        const string Hex =
            "4C3031319EC6500002004728BC1FBB0DAE9DD0EBE72AE381A2E34BEABDAB11C069FF89DD75345C3B92" +
            "549B693810AC91EC21BFE21632961B29A3608422F4BE679AB470D23F171EABAA34AF4534C3E54F2542" +
            "22289E7B";

        var plain = RoborockProtocol.TryDecryptBroadcast(Convert.FromHexString(Hex));

        Assert.NotNull(plain);
        var json = JsonNode.Parse(Encoding.UTF8.GetString(plain!))!;
        Assert.Equal("7mpqvwn3hOntBn3pz4UqNU", (string)json["duid"]!);
        Assert.Equal("192.168.31.253", (string)json["ip"]!);
    }

    [Fact]
    public void DecryptsV1BroadcastWithPayloadRightAfterHeader()
    {
        // 1.0 广播与 L01 头部等长（11 字节），只是用固定 token 的 AES-ECB；
        // 这段曾经按「跳过 2 个未知字节」多偏了 2 字节，设备就永远扫不到
        var json = Encoding.UTF8.GetBytes("{\"duid\":\"DUID1\",\"ip\":\"192.168.1.9\"}");
        byte[] encrypted;
        using (var ecb = System.Security.Cryptography.Aes.Create())
        {
            ecb.Key = Encoding.ASCII.GetBytes(RoborockProtocol.BroadcastToken);
            ecb.Mode = System.Security.Cryptography.CipherMode.ECB;
            ecb.Padding = System.Security.Cryptography.PaddingMode.PKCS7;
            using var encryptor = ecb.CreateEncryptor();
            encrypted = encryptor.TransformFinalBlock(json, 0, json.Length);
        }

        var datagram = new byte[11 + encrypted.Length + 4];
        Encoding.ASCII.GetBytes("1.0").CopyTo(datagram, 0);
        datagram[9] = (byte)(encrypted.Length >> 8);
        datagram[10] = (byte)encrypted.Length;
        encrypted.CopyTo(datagram, 11);

        var plain = RoborockProtocol.TryDecryptBroadcast(datagram);

        Assert.NotNull(plain);
        Assert.Equal(json, plain);
    }

    [Fact]
    public void BuildsRequestPayloadWithTimestamp()
    {
        var bytes = RoborockProtocol.BuildRequestPayload(44444, "get_status", null, 1737374400);
        var json = JsonNode.Parse(Encoding.UTF8.GetString(bytes))!;
        Assert.Equal(1737374400, (int)json["t"]!);

        var innerText = (string)json["dps"]!["101"]!;
        var inner = JsonNode.Parse(innerText)!;
        Assert.Equal(44444, (int)inner["id"]!);
        Assert.Equal("get_status", (string)inner["method"]!);
        Assert.Empty(inner["params"]!.AsArray());
    }

    [Fact]
    public void ParsesGetStatusSample()
    {
        // 样本取自 python-roborock tests/protocols/testdata/v1_protocol/get_status.json
        var result = JsonNode.Parse(
            "[{\"msg_ver\":2,\"msg_seq\":515,\"state\":8,\"battery\":100,\"clean_time\":5405," +
            "\"clean_area\":91287500,\"error_code\":0,\"fan_power\":106,\"in_cleaning\":0}]");

        var snapshot = RoborockStatus.FromGetStatus(result);

        Assert.True(snapshot.Online);
        Assert.False(snapshot.Running);
        Assert.Equal("充电中", snapshot.Status);
        Assert.Equal(100, snapshot.BatteryPercent);
        Assert.Equal(8L, snapshot.Raw["state"]);
    }

    [Fact]
    public void CleaningStateIsRunning()
    {
        var result = JsonNode.Parse("[{\"state\":5,\"battery\":76,\"error_code\":0,\"in_cleaning\":1}]");
        var snapshot = RoborockStatus.FromGetStatus(result);
        Assert.True(snapshot.Running);
        Assert.Equal("清扫中", snapshot.Status);
        Assert.Equal(76, snapshot.BatteryPercent);
    }

    [Fact]
    public void ErrorCodeWinsOverStateName()
    {
        var result = JsonNode.Parse("[{\"state\":12,\"battery\":50,\"error_code\":8,\"in_cleaning\":0}]");
        var snapshot = RoborockStatus.FromGetStatus(result);
        Assert.Equal("故障（错误码 8）", snapshot.Status);
    }

    [Fact]
    public void ProjectsVacuumWithBatteryConsumable()
    {
        var device = new ThirdPartyDevice
        {
            Brand = "roborock",
            Id = "DUID123",
            Name = "石头 S7",
            Model = "vacuum.a15",
            Category = "vacuum",
        };

        var projected = ThirdPartyProjection.Create(device, "home-1");

        Assert.Equal("roborock:DUID123", projected.Did);
        Assert.True(projected.IsVacuum);
        Assert.True(projected.HasVacuumPanel);
        Assert.False(projected.IsAc);
        Assert.False(projected.IsAppliance);
        Assert.False(projected.HasPower);
        Assert.Equal("roborock.vacuum.a15", projected.Model);
        Assert.Equal(ThirdPartyProjection.RoborockVacuumSpecType, projected.SpecType);

        var battery = Assert.Single(projected.Consumables);
        Assert.True(battery.IsBattery);
        Assert.Equal(ThirdPartyProjection.VacuumBatterySiid, battery.Siid);
        Assert.Equal(ThirdPartyProjection.VacuumBatteryPiid, battery.Piid);
    }

    [Fact]
    public void ParsesVacuumLevelsAndDetectsCapabilities()
    {
        // 真机 P20 Pro 的 get_status 里这几项都在，能力表按「字段出现即支持」认
        var result = JsonNode.Parse(
            "[{\"state\":8,\"battery\":100,\"fan_power\":102,\"water_box_mode\":202," +
            "\"mop_mode\":300,\"dock_type\":17,\"dry_status\":0,\"in_cleaning\":0}]");

        var snapshot = RoborockStatus.FromGetStatus(result);

        Assert.Equal(102, snapshot.FanLevel);
        Assert.Equal(202, snapshot.WaterLevel);
        Assert.Equal(300, snapshot.MopMode);

        var capability = Assert.IsType<VacuumCapability>(snapshot.Vacuum);
        Assert.True(capability.HasFan);
        Assert.True(capability.HasWater);
        Assert.True(capability.HasMop);
        Assert.True(capability.HasDock);
        Assert.True(capability.HasDry);
        // 勿扰要额外一条 get_dnd_timer，状态回包里没有就不该冒出来
        Assert.False(capability.HasDnd);
        Assert.Contains("吸力档", capability.FeatureText);
        Assert.Contains("水量档", capability.FeatureText);
    }

    [Fact]
    public void DetectsCapabilitiesOnlyForFieldsPresent()
    {
        // 老机型只有 fan_power：水量 / 拖布两行不该出现
        var snapshot = RoborockStatus.FromGetStatus(
            JsonNode.Parse("[{\"state\":8,\"battery\":80,\"fan_power\":101}]"));

        var capability = Assert.IsType<VacuumCapability>(snapshot.Vacuum);
        Assert.True(capability.HasFan);
        Assert.False(capability.HasWater);
        Assert.False(capability.HasMop);
        Assert.False(capability.HasDock);
        Assert.DoesNotContain("水量档", capability.FeatureText);
    }

    [Fact]
    public void ConvertsConsumableWorkTimeToRemainingPercent()
    {
        // 样本取自 python-roborock docs 的 get_consumable 回包
        var result = JsonNode.Parse(
            "[{\"main_brush_work_time\":14151,\"side_brush_work_time\":41638,\"filter_work_time\":14151," +
            "\"filter_element_work_time\":0,\"sensor_dirty_time\":41522," +
            "\"strainer_work_times\":44,\"dust_collection_work_times\":19}]");

        var items = RoborockStatus.ParseConsumables(result);

        // 只算按小时计的耗材；集尘 / 洗拖布的「次数」不是寿命，不混进来
        Assert.Equal(5, items.Count);
        Assert.Equal("主刷", items[0].Name);
        Assert.InRange(items[0].Percent, 98, 100);
        Assert.Equal(100, items.Single(i => i.Name == "滤网").Percent);
        // 传感器标称 30 小时（108000 秒），已用 41522 秒 ≈ 剩 62%
        Assert.InRange(items.Single(i => i.Name == "传感器").Percent, 60, 63);
    }

    [Fact]
    public void ParsesDndTimerWindow()
    {
        var capability = new VacuumCapability();

        RoborockStatus.ApplyDndTimer(capability,
            JsonNode.Parse("[{\"start_hour\":23,\"start_minute\":30,\"end_hour\":7,\"end_minute\":0,\"enabled\":1}]"));

        Assert.True(capability.HasDnd);
        Assert.True(capability.DndEnabled);
        Assert.Equal(23, capability.DndStartHour);
        Assert.Equal(30, capability.DndStartMinute);
        Assert.Equal(7, capability.DndEndHour);
        Assert.Equal(0, capability.DndEndMinute);
    }

    [Fact]
    public void DndCapabilityStaysOffWhenDeviceDoesNotAnswer()
    {
        var capability = new VacuumCapability();

        // 回包缺 enabled：说明这台没有勿扰定时，不能把开关摆出来
        RoborockStatus.ApplyDndTimer(capability, JsonNode.Parse("[{}]"));

        Assert.False(capability.HasDnd);
    }

    [Fact]
    public void VacuumSchemaCarriesProtocolCodes()
    {
        var schema = VacuumControlSchema.Create(hasFan: true, hasWater: true, hasMop: true, hasDnd: true);

        Assert.True(schema.HasOptions);
        Assert.Equal(4, schema.FanOptions.Count);
        Assert.Equal("标准", VacuumControlSchema.LabelOf(schema.FanOptions, 102));
        Assert.Equal("关水", VacuumControlSchema.LabelOf(schema.WaterOptions, 200));
        Assert.Equal("深度", VacuumControlSchema.LabelOf(schema.MopOptions, 301));
        // 认不出的码原样显示，不猜成一个像样的名字
        Assert.Equal("999", VacuumControlSchema.LabelOf(schema.MopOptions, 999));
    }

    [Fact]
    public void VacuumSchemaSkipsRowsTheDeviceDoesNotSupport()
    {
        var schema = VacuumControlSchema.Create(hasFan: true, hasWater: false, hasMop: false, hasDnd: false);

        Assert.True(schema.HasFan);
        Assert.Empty(schema.WaterOptions);
        Assert.Empty(schema.MopOptions);
        Assert.False(schema.HasDnd);
    }

    [Fact]
    public void AppliesVacuumCapabilityAndStateToProjection()
    {
        var device = new ThirdPartyDevice
        {
            Brand = "roborock",
            Id = "DUID123",
            Name = "石头 P20 Pro",
            Model = "vacuum.a134",
            Category = "vacuum",
        };
        var projected = ThirdPartyProjection.Create(device, "home-1");

        projected.ApplyVacuumCapability(hasFan: true, hasWater: true, hasMop: true, hasDnd: true);
        projected.ApplyVacuumInfo("支持：开始 / 暂停 · 吸力档", "固件 02.28.16");

        Assert.True(projected.HasVacuumOptions);
        Assert.True(projected.HasVacuumDnd);
        Assert.True(projected.HasVacuumFeatureText);
        Assert.True(projected.HasVacuumDetailText);

        projected.ApplyVacuumState(102, 202, 300, dnd: true, dndWindow: "22:00–08:00");

        Assert.Equal(102, projected.VacuumFanValue);
        Assert.Equal(202, projected.VacuumWaterValue);
        Assert.Equal(300, projected.VacuumMopValue);
        Assert.True(projected.VacuumDndEnabled);
        Assert.Equal("22:00–08:00", projected.VacuumDndWindowText);
    }

    [Fact]
    public void AppliesVacuumStateMarksSelectedSegments()
    {
        var device = new ThirdPartyDevice
        {
            Brand = "roborock",
            Id = "DUID123",
            Name = "石头 P20 Pro",
            Category = "vacuum",
        };
        var projected = ThirdPartyProjection.Create(device, "home-1");
        projected.ApplyVacuumCapability(hasFan: true, hasWater: true, hasMop: true, hasDnd: false);

        projected.ApplyVacuumState(103, 201, 300, dnd: false, dndWindow: "");

        var schema = Assert.IsType<VacuumControlSchema>(projected.VacuumSchema);
        Assert.True(schema.FanOptions.Single(o => Equals(o.Value, 103)).IsSelected);
        Assert.False(schema.FanOptions.Single(o => Equals(o.Value, 101)).IsSelected);
        Assert.True(schema.WaterOptions.Single(o => Equals(o.Value, 201)).IsSelected);
        Assert.True(schema.MopOptions.Single(o => Equals(o.Value, 300)).IsSelected);
    }

    [Fact]
    public void CleanModeIsDerivedFromFanAndWaterLevels()
    {
        // 协议里没有「模式」字段：关水＝扫地、吸力关闭＝拖地，其余算边扫边拖
        Assert.Equal(VacuumCleanModes.Sweep, VacuumCleanModes.FromLevels(102, 200));
        Assert.Equal(VacuumCleanModes.Mop, VacuumCleanModes.FromLevels(105, 202));
        Assert.Equal(VacuumCleanModes.SweepMop, VacuumCleanModes.FromLevels(102, 202));
        // 两条都关：按扫地算，水都没了谈不上拖
        Assert.Equal(VacuumCleanModes.Sweep, VacuumCleanModes.FromLevels(105, 200));
    }

    [Fact]
    public void CleanModeDrivesWhichSettingRowsShow()
    {
        var device = new ThirdPartyDevice
        {
            Brand = "roborock",
            Id = "DUID123",
            Name = "石头 P20 Pro",
            Category = "vacuum",
        };
        var projected = ThirdPartyProjection.Create(device, "home-1");
        projected.ApplyVacuumCapability(hasFan: true, hasWater: true, hasMop: true, hasDnd: true);

        // 边扫边拖：三行全出
        projected.ApplyVacuumState(102, 202, 300, dnd: false, dndWindow: "");
        Assert.True(projected.IsVacuumSweepMop);
        Assert.True(projected.ShowVacuumFanRow);
        Assert.True(projected.ShowVacuumWaterRow);
        Assert.True(projected.ShowVacuumMopRow);

        // 拖地：吸力被设备关掉，吸力行收起
        projected.ApplyVacuumState(105, 202, 300, dnd: false, dndWindow: "");
        Assert.True(projected.IsVacuumMop);
        Assert.False(projected.ShowVacuumFanRow);
        Assert.True(projected.ShowVacuumWaterRow);

        // 扫地：水量与拖布都没意义，只剩吸力
        projected.ApplyVacuumState(102, 200, 300, dnd: false, dndWindow: "");
        Assert.True(projected.IsVacuumSweep);
        Assert.True(projected.ShowVacuumFanRow);
        Assert.False(projected.ShowVacuumWaterRow);
        Assert.False(projected.ShowVacuumMopRow);
    }

    [Fact]
    public void VacuumConsumablesUseTheirOwnRowsNotTheMijiaConsumableList()
    {
        var device = new ThirdPartyDevice
        {
            Brand = "roborock",
            Id = "DUID123",
            Name = "石头 P20 Pro",
            Category = "vacuum",
        };
        var projected = ThirdPartyProjection.Create(device, "home-1");

        projected.ApplyVacuumConsumables(new[]
        {
            new ConsumableItem { DeviceName = "", Desc = "主刷", ValueText = "88%", Percent = 88 },
            new ConsumableItem { DeviceName = "", Desc = "边刷", ValueText = "15%", Percent = 15, IsLow = true },
        });

        Assert.True(projected.HasVacuumConsumables);
        Assert.Equal(2, projected.VacuumConsumables.Count);
        // 行内进度条直接复用耗材行的固定 92px 轨道
        Assert.Equal(92 * 0.15, projected.VacuumConsumables[1].BarWidth, 3);
        // 扫地机耗材不走 MIoT 规格，不混进米家耗材表（那里只有投影挂的电量项）
        Assert.Single(projected.Consumables);
    }

    [Fact]
    public void ConnectTimeoutMessageIsReadableInsteadOfRawCanceled()
    {
        // .NET 超时只抛「The operation was canceled.」，展示给用户前要翻成看得懂的话
        var text = RoborockLocalClient.DescribeConnectError("192.168.31.234", 58867, new OperationCanceledException());

        Assert.Contains("192.168.31.234:58867", text);
        Assert.Contains("无响应", text);
        Assert.DoesNotContain("canceled", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RefusedConnectionTellsPortIsClosedOrAddressReused()
    {
        var text = RoborockLocalClient.DescribeConnectError("192.168.31.234", 58867,
            new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused));

        Assert.Contains("192.168.31.234:58867", text);
        Assert.Contains("拒绝连接", text);
    }

    [Fact]
    public void ClientIdIsAlwaysSixteenChars()
    {
        // 回归：旧实现先 Base64 再删 + / =，长度会缩水，静态字段初始化直接抛异常
        for (var i = 0; i < 200; i++)
        {
            var id = RoborockCloudClient.NewClientId();
            Assert.Equal(16, id.Length);
            Assert.Matches("^[a-z0-9]{16}$", id);
        }
    }

    [Theory]
    [InlineData("P20 Pro", "石头 P20 Pro")]
    [InlineData("石头 S7", "石头 S7")]
    [InlineData("roborock S8", "roborock S8")]
    [InlineData("", "石头扫地机")]
    public void BrandNameAddsBrandPrefixWhenCloudNameIsOnlyModel(string cloudName, string expected)
    {
        Assert.Equal(expected, RoborockProvider.BrandName(cloudName));
    }

    [Fact]
    public void ParsesCloudDevicesWithCamelCaseFields()
    {
        // 回归：v3 家庭回包是驼峰（localKey / productId），按 local_key 取会把所有设备当「缺密钥」丢掉
        var result = JsonNode.Parse("""
        {
          "products": [ { "id": "5kMP4XSarnF1WKmeirC2kr", "model": "roborock.vacuum.a134" } ],
          "devices": [ {
            "duid": "7mpqvwn3hOntBn3pz4UqNU",
            "name": "P20 Pro",
            "localKey": "OtA270U5HXmSjyVD",
            "productId": "5kMP4XSarnF1WKmeirC2kr",
            "pv": "1.0",
            "online": true
          } ]
        }
        """)!.AsObject();

        var devices = RoborockCloudClient.ParseDevices(result);

        var device = Assert.Single(devices);
        Assert.Equal("7mpqvwn3hOntBn3pz4UqNU", device.Duid);
        Assert.Equal("OtA270U5HXmSjyVD", device.LocalKey);
        Assert.Equal("roborock.vacuum.a134", device.Model);
        Assert.Equal("1.0", device.Pv);
        Assert.True(device.Online);
    }

    [Fact]
    public void ParsesWetDryVacCategoryFromProducts()
    {
        var result = JsonNode.Parse("""
        {
          "products": [ { "id": "p1", "model": "roborock.wetdryvac.a157", "category": "roborock.wetdryvac" } ],
          "devices": [ {
            "duid": "DUID-A30",
            "name": "A30 Pro 3.0",
            "localKey": "0123456789abcdef",
            "productId": "p1",
            "pv": "A01",
            "online": true,
            "deviceStatus": { "201": 3, "209": 88, "216": 0 }
          } ]
        }
        """)!.AsObject();

        var device = Assert.Single(RoborockCloudClient.ParseDevices(result));

        Assert.Equal(RoborockCategories.WetDryVacuum, device.Category);
        Assert.Equal("roborock.wetdryvac.a157", device.Model);
        Assert.Equal("A01", device.Pv);
        Assert.Equal(88, (int)device.Status!["209"]!);
    }

    [Fact]
    public void InfersWetDryVacFromModelPrefixWhenProductCategoryIsMissing()
    {
        // 老接口的 products[] 没有 category：靠型号前缀 roborock.wetdryvac. 认，不能落回扫地机
        var result = JsonNode.Parse("""
        {
          "products": [ { "id": "p1", "model": "roborock.wetdryvac.a154" } ],
          "devices": [ { "duid": "D1", "localKey": "0123456789abcdef", "productId": "p1", "pv": "A01", "online": true } ]
        }
        """)!.AsObject();

        var device = Assert.Single(RoborockCloudClient.ParseDevices(result));

        Assert.Equal(RoborockCategories.WetDryVacuum, device.Category);
        Assert.True(RoborockCategories.IsWetDryVac(device.Category, device.Model));
        Assert.False(RoborockCategories.IsWetDryVac(RoborockCategories.Vacuum, "roborock.vacuum.a134"));
    }

    [Fact]
    public void ProjectsFloorWasherWithStatusPanelAndBattery()
    {
        var device = new ThirdPartyDevice
        {
            Brand = "roborock",
            Id = "DUID-A30",
            Name = "",
            Model = "wetdryvac.a157",
            Category = RoborockCategories.FloorWasher,
        };

        var projected = ThirdPartyProjection.Create(device, "home-1");

        Assert.Equal("石头洗地机", projected.Name);
        Assert.Equal("mopping-machine", projected.CategoryName);
        Assert.Equal(ThirdPartyProjection.RoborockFloorWasherSpecType, projected.SpecType);
        Assert.True(projected.IsMoppingMachine);
        Assert.True(projected.HasAppliancePanel);
        Assert.False(projected.IsVacuum);               // 不套扫地机的本地协议面板
        Assert.False(projected.HasVacuumPanel);
        Assert.False(projected.IsAppliance);
        Assert.False(projected.CanStartPause);         // 只读状态，不给启动 / 暂停
        Assert.False(projected.HasPower);
        Assert.Equal("电量 —", projected.MoppingMachineBatteryText);

        var battery = Assert.Single(projected.Consumables);
        Assert.True(battery.IsBattery);
        Assert.Equal(ThirdPartyProjection.VacuumBatterySiid, battery.Siid);
        Assert.Equal(ThirdPartyProjection.VacuumBatteryPiid, battery.Piid);
    }

    [Fact]
    public void FloorWasherPollsThroughBatteryKeyLikeVacuum()
    {
        var device = new ThirdPartyDevice
        {
            Brand = "roborock",
            Id = "DUID-A30",
            Name = "石头 A30 Pro 3.0",
            Model = "wetdryvac.a157",
            Category = RoborockCategories.FloorWasher,
        };
        var projected = ThirdPartyProjection.Create(device, "home-1");

        var query = DeviceStateReader.BuildQuery(new[] { projected }, drawerDevice: null, includeMetrics: false, now: 1000);

        var key = Assert.Single(query);
        Assert.Equal("roborock:DUID-A30", key.Did);
        Assert.Equal(ThirdPartyProjection.VacuumBatterySiid, key.Siid);
        Assert.Equal(ThirdPartyProjection.VacuumBatteryPiid, key.Piid);
    }

    [Fact]
    public void ParsesDyadCloudStatusAndBattery()
    {
        var snapshot = RoborockDyadStatus.FromCloudStatus(
            JsonNode.Parse("""{ "201": 4, "209": 76, "216": 0 }""")!.AsObject());

        Assert.True(snapshot.Online);
        Assert.True(snapshot.Running);
        Assert.Equal("自清洁中", snapshot.Status);
        Assert.Equal(76, snapshot.BatteryPercent);
        Assert.Equal(4, snapshot.Raw["dp201"]);
    }

    [Theory]
    [InlineData(1, "洗地中", true)]
    [InlineData(3, "充电中", false)]
    [InlineData(6, "深度自清洁中", true)]
    [InlineData(9, "烘干中", true)]
    [InlineData(13, "自清洁暂停", false)]
    [InlineData(15, "洗烘中", true)]
    [InlineData(99, "未知状态", false)]
    public void MapsDyadStateNames(int state, string expected, bool running)
    {
        var snapshot = RoborockDyadStatus.FromCloudStatus(new JsonObject { ["201"] = state, ["209"] = 100 });

        Assert.Equal(expected, snapshot.Status);
        Assert.Equal(running, snapshot.Running);
    }

    [Fact]
    public void DyadFaultWinsOverStateName()
    {
        var snapshot = RoborockDyadStatus.FromCloudStatus(new JsonObject { ["201"] = 2, ["216"] = 20002 });

        Assert.Equal("故障：清水箱缺水，请加水", snapshot.Status);
        Assert.False(snapshot.Running);
    }

    [Fact]
    public void DyadOfflineDeviceReportsOffline()
    {
        var snapshot = RoborockDyadStatus.FromCloudStatus(
            new JsonObject { ["201"] = 2, ["209"] = 80 }, online: false);

        Assert.False(snapshot.Online);
        Assert.Null(snapshot.Status);
    }

    [Theory]
    [InlineData("robot.vacuum.cleaner", "roborock.vacuum.a134", "vacuum", true)]
    [InlineData("roborock.wetdryvac", "roborock.wetdryvac.a157", "mopping-machine", true)]
    [InlineData("roborock.wm", "roborock.wm.a1", "washing-machine", false)]
    [InlineData("roborock.mower", "roborock.mower.a1", "mower", false)]
    [InlineData("", "roborock.wm.a1", "washing-machine", false)]
    [InlineData("roborock.something", "roborock.something.x", "roborock-device", false)]
    public void RecognizesRoborockCategorySemantics(string cloudCategory, string model, string expected, bool supported)
    {
        Assert.Equal(expected, RoborockCategories.Semantic(cloudCategory, model));
        Assert.Equal(supported, RoborockCategories.IsSupported(cloudCategory, model));
    }

    [Theory]
    [InlineData("washing-machine", "石头洗衣机")]
    [InlineData("mower", "石头割草机")]
    public void ProjectsIdentificationOnlyRoborockDevicesWithoutVacuumPanel(string category, string expectedName)
    {
        var device = new ThirdPartyDevice
        {
            Brand = "roborock",
            Id = "DUID-IDONLY",
            Name = "",
            Model = "",
            Category = category,
        };

        var projected = ThirdPartyProjection.Create(device, "home-1");

        Assert.Equal(expectedName, projected.Name);
        Assert.Equal(category, projected.CategoryName);
        Assert.False(projected.IsVacuum);
        Assert.False(projected.HasVacuumPanel);
        Assert.False(projected.HasPower);
        Assert.Empty(projected.Consumables);
        Assert.Contains($"device:{category}", projected.SpecType);
    }

    [Fact]
    public void BrandNameUsesFloorWasherFallbackForWetDryVac()
    {
        Assert.Equal("石头洗地机", RoborockProvider.BrandName("", wetDry: true));
        Assert.Equal("石头 A30 Pro 3.0", RoborockProvider.BrandName("A30 Pro 3.0", wetDry: true));
    }

    private static int ReadInt(byte[] data, int offset) =>
        (data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3];

    /// <summary>独立的 CRC32（与 zlib 同参数），用来复核被打包代码里的实现。</summary>
    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        return crc ^ 0xFFFFFFFFu;
    }
}
