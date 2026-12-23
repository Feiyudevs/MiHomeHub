// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json.Nodes;
using MiHomeHub.Services.ThirdParty;
using MiHomeHub.Services.ThirdParty.Gree;
using MiHomeHub.Services.ThirdParty.Haier;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>海尔云与格力云兜底：品牌投影、原始码表、签名与协议版本分流。</summary>
public class HaierGreeCloudTests
{
    [Fact]
    public void HaierProjection_UsesOwnBrandAndRawSchema()
    {
        var device = new ThirdPartyDevice
        {
            Brand = "haier",
            Id = "device-1",
            Name = "客厅空调",
            Model = "KFR-35GW",
            Category = "ac",
            Port = 0,
            Cipher = "云端",
        };
        var projected = ThirdPartyProjection.Create(device, "home-1");

        Assert.Equal("haier:device-1", projected.Did);
        Assert.True(projected.IsAc);
        Assert.Equal("海尔", projected.ThirdPartyBrand);
        Assert.Equal(ThirdPartyProjection.HaierAcSpecType, projected.SpecType);
        Assert.NotNull(projected.AcSchema);
        var schema = projected.AcSchema!;
        Assert.True(schema.Valid);
        Assert.Equal(16, schema.TempMin);
        Assert.Equal(30, schema.TempMax);
        Assert.Equal(0.5, schema.TempStep, 3);

        // 海尔原始码：0 自动 / 1 制冷 / 2 除湿 / 4 制热 / 6 送风
        Assert.Contains(schema.Modes, m => m.Value == 0);
        Assert.Contains(schema.Modes, m => m.Value == 1);
        Assert.Contains(schema.Modes, m => m.Value == 2);
        Assert.Contains(schema.Modes, m => m.Value == 4);
        Assert.Contains(schema.Modes, m => m.Value == 6);
        Assert.DoesNotContain(schema.Modes, m => m.Value == 3);

        // 海尔的送风模式在 6，不能混进格力原始码（3）
        var gree = ThirdPartyProjection.BuildAcSchema("gree");
        Assert.Contains(gree.Modes, m => m.Value == 3);
        Assert.DoesNotContain(gree.Modes, m => m.Value == 6);

        // 海尔风速：5 自动 / 3 低 / 2 中 / 1 高
        Assert.Contains(schema.Fans, f => f.Value == 5);
        Assert.Contains(schema.Fans, f => f.Value == 3);
        Assert.Contains(schema.Fans, f => f.Value == 2);
        Assert.Contains(schema.Fans, f => f.Value == 1);
        Assert.DoesNotContain(schema.Fans, f => f.Value == 4);
    }

    [Fact]
    public void HaierSign_MatchesReferenceSha256()
    {
        var sign = HaierCloudClient.ComputeSign(
            "/uds/v1/protected/deviceinfos", "",
            "MB-SHEZJAPPWXXCX-0000", "79ce99cc7f9804663939676031b8a427", "1700000000000");
        Assert.Equal("8e5c6d0e557e42bf13fe418b718bca5f71a55f8c7307348314643cd1ef9b46b6", sign);
    }

    [Fact]
    public void HaierCompactJson_StripsWhitespaceAndEscapesNonAscii()
    {
        var node = new JsonObject
        {
            ["username"] = "张三",
            ["password"] = "a b",
        };
        var text = HaierCloudClient.CompactAsciiJson(node);
        Assert.Equal("{\"username\":\"\\u5f20\\u4e09\",\"password\":\"ab\"}", text);
    }

    [Theory]
    [InlineData("V3.5.0", true)]
    [InlineData("v3.2.0", true)]
    [InlineData("V3.1.9", false)]
    [InlineData("V2.12.0", false)]
    [InlineData("V1.0", false)]
    [InlineData("", true)]
    [InlineData("unknown", true)]
    public void GreeCloud_TransportChosenByProtocolVersion(string version, bool expectMqtt)
    {
        Assert.Equal(expectMqtt, GreeCloudService.UsesMqtt(version));
    }

    [Fact]
    public void GreeCloud_FilterDuplicateDevices_DropsGatewayModulesAndKeepsLongUnitMac()
    {
        var list = new List<GreeCloudDeviceInfo>
        {
            new() { Mac = "aabbccddeeff", RawMac = "AABBCCDDEEFF", Key = "1234567890abcdef", ParentMac = "aabbcc000000" },
            new() { Mac = "aabbcc000000", RawMac = "AABBCC000000", Key = "1234567890abcdef", ParentMac = "" },
            new() { Mac = "00112233445500", RawMac = "00112233445500", Key = "fedcba0987654321", ParentMac = "" },
            new() { Mac = "1122334455", RawMac = "1122334455", Key = "fedcba0987654321", ParentMac = "" },
        };

        var filtered = GreeCloudApi.FilterDuplicateDevices(list);

        // 被其它设备当作 pmac 的网关模块记录丢弃，子机保留
        Assert.DoesNotContain(filtered, d => d.Mac == "aabbcc000000");
        Assert.Contains(filtered, d => d.Mac == "aabbccddeeff");
        // 同 key 优先保留 14 位且以 00 结尾的完整机身号
        Assert.Contains(filtered, d => d.Mac == "00112233445500");
        Assert.DoesNotContain(filtered, d => d.Mac == "1122334455");
    }
}