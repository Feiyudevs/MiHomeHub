// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.DeviceState;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 米家智能插座增强版（chuangmi.plug.v3）：规格里没有功率属性，实时功率走旧 miIO 局域网协议
/// get_power（回值 × 0.01 = 瓦）。这里校验协议组包 / 解包，以及补上的虚拟功率读数。
/// </summary>
public class LegacyMiioPowerTests
{
    private const string TokenHex = "00112233445566778899aabbccddeeff";
    private static readonly byte[] Token = Convert.FromHexString(TokenHex);

    [Fact]
    public void HelloPacket_IsMagicWithAllOnes()
    {
        var hello = LegacyMiioPower.BuildHelloPacket();
        Assert.Equal(32, hello.Length);
        Assert.Equal(new byte[] { 0x21, 0x31, 0x00, 0x20 }, hello[..4]);
        Assert.All(hello[4..], b => Assert.Equal(0xFF, b));
    }

    [Fact]
    public void RequestPacket_HeaderChecksumAndPayload()
    {
        var packet = LegacyMiioPower.BuildRequestPacket(Token, 0x01020304, 0x0A0B0C0D, 7, "get_power", Array.Empty<object>());

        var totalLength = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2, 2));
        Assert.Equal(packet.Length, totalLength);
        Assert.Equal(0x21, packet[0]);
        Assert.Equal(0x31, packet[1]);
        Assert.Equal(0x01020304u, BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(8, 4)));
        Assert.Equal(0x0A0B0C0Eu, BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(12, 4)));

        var data = packet[32..];
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        md5.AppendData(packet, 0, 16);
        md5.AppendData(Token);
        md5.AppendData(data);
        Assert.Equal(md5.GetHashAndReset(), packet[16..32]);

        var plain = LegacyMiioPower.Decrypt(Token, data);
        Assert.Equal(0, plain[^1]);
        var json = Encoding.UTF8.GetString(plain, 0, plain.Length - 1);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(7, doc.RootElement.GetProperty("id").GetInt32());
        Assert.Equal("get_power", doc.RootElement.GetProperty("method").GetString());
        Assert.Equal(JsonValueKind.Array, doc.RootElement.GetProperty("params").ValueKind);
    }

    [Fact]
    public void ParsePowerReply_ConvertsCentiwattsToWatts()
    {
        var reply = BuildReply("""{"id":1,"result":[300]}""");
        Assert.Equal(3.0, LegacyMiioPower.ParsePowerReply(reply, Token));
    }

    [Fact]
    public void ParsePowerReply_ZeroAndError()
    {
        Assert.Equal(0.0, LegacyMiioPower.ParsePowerReply(BuildReply("""{"id":1,"result":[0]}"""), Token));
        Assert.Null(LegacyMiioPower.ParsePowerReply(BuildReply("""{"id":1,"error":{"code":-1}}"""), Token));
    }

    [Fact]
    public void ParsePowerReply_WrongTokenRejected()
    {
        var reply = BuildReply("""{"id":1,"result":[300]}""");
        var wrongToken = Convert.FromHexString("ffffffffffffffffffffffffffffffff");
        Assert.Null(LegacyMiioPower.ParsePowerReply(reply, wrongToken));
    }

    [Fact]
    public void SupportsModel_AndTokenValidation()
    {
        Assert.True(LegacyMiioPower.Supports("chuangmi.plug.v3"));
        Assert.False(LegacyMiioPower.Supports("chuangmi.plug.212a01"));
        Assert.True(LegacyMiioPower.IsUsableToken(TokenHex));
        Assert.False(LegacyMiioPower.IsUsableToken("00000000000000000000000000000000"));
        Assert.False(LegacyMiioPower.IsUsableToken("ffffffffffffffffffffffffffffffff"));
        Assert.False(LegacyMiioPower.IsUsableToken("not-a-token"));
    }

    [Fact]
    public void VirtualPowerProp_ReadsAsWattage_NotSentToCloud()
    {
        var spec = new DeviceSpec();
        var device = new MijiaDevice
        {
            Did = "125716026",
            Model = "chuangmi.plug.v3",
            IsOnline = true
        };
        DeviceSpecService.ApplyModelQuirks(spec, device);
        device.Spec = spec;

        var power = Assert.Single(spec.Properties, p => p.Name == "electric-power");
        Assert.Equal(0, power.Siid);
        Assert.Equal(0, power.Piid);
        Assert.Equal("功率", power.Desc);
        Assert.Equal("12.3W", CardMetricsCatalog.FormatValue(power, 12.34));

        var query = DeviceStateReader.BuildQuery(new[] { device }, null, includeMetrics: false, Environment.TickCount64);
        Assert.DoesNotContain(query, k => k.Siid <= 0 || k.Piid <= 0);
        Assert.DoesNotContain("0.0", EnergyStatsService.CandidateKeys(device));
    }

    private static byte[] BuildReply(string json)
    {
        var jsonBytes = Encoding.UTF8.GetBytes(json);
        var plain = new byte[jsonBytes.Length + 1];
        jsonBytes.CopyTo(plain, 0);
        var data = LegacyMiioPower.Encrypt(Token, plain);
        var packet = new byte[32 + data.Length];
        packet[0] = 0x21;
        packet[1] = 0x31;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), (ushort)packet.Length);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8, 4), 0x01020304);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(12, 4), 0x0A0B0C0D);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        md5.AppendData(packet, 0, 16);
        md5.AppendData(Token);
        md5.AppendData(data);
        md5.GetHashAndReset().CopyTo(packet.AsSpan(16, 16));
        data.CopyTo(packet.AsSpan(32));
        return packet;
    }
}