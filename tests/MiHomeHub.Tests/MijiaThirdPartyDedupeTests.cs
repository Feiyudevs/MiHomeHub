// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using MiHomeHub.Models;
using MiHomeHub.Services.ThirdParty;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 第三方账号绑定进米家的同一台设备（如石头）不该在米家房间和第三方入口各出现一次。
/// </summary>
public sealed class MijiaThirdPartyDedupeTests
{
    private const string Duid = "2ufgj5xSk4dt9lfyfaefCf";

    private static ThirdPartyDevice Roborock(string id = Duid, string model = "vacuum.a306",
        string name = "劳模", string ip = "", string note = "等局域网发现 IP") => new()
    {
        Brand = "roborock",
        Id = id,
        Name = name,
        Model = model,
        Category = "vacuum",
        Ip = ip,
        Note = note,
    };

    [Fact]
    public void CloudLinkedMijiaDidWithXPrefixShadowsSameRoborockDevice()
    {
        // 米家「其他平台」绑进来的设备 did 带 x. 前缀，主体就是石头的 duid
        var mijia = new MijiaDevice { Did = "x." + Duid, Model = "roborock.vacuum.a306", Name = "劳模" };
        var identity = MijiaThirdPartyDedupe.Build(new[] { mijia }, _ => false);

        Assert.True(MijiaThirdPartyDedupe.IsShadowed(Roborock(), identity));
    }

    [Fact]
    public void SerialInMijiaRawExtraShadowsSameRoborockDevice()
    {
        using var doc = JsonDocument.Parse(
            $"{{\"did\":\"1234567890\",\"model\":\"roborock.vacuum.a306\",\"extra\":\"{{\\\"sn\\\":\\\"{Duid}\\\",\\\"fw_ver\\\":\\\"4.3.9_1234\\\"}}\"}}");
        var hints = MijiaThirdPartyDedupe.ExtractIdentityHints(doc.RootElement);
        Assert.Contains(Duid, hints);

        var mijia = new MijiaDevice
        {
            Did = "1234567890",
            Model = "roborock.vacuum.a306",
            Name = "扫地机",
            IdentityHints = hints,
        };
        var identity = MijiaThirdPartyDedupe.Build(new[] { mijia }, _ => false);

        Assert.True(MijiaThirdPartyDedupe.IsShadowed(Roborock(), identity));
    }

    [Fact]
    public void ModelAndNameFallbackShadowsUnreachableDuplicateOnly()
    {
        var mijia = new MijiaDevice { Did = "x.9000000001", Model = "roborock.vacuum.a306", Name = "劳模" };
        var identity = MijiaThirdPartyDedupe.Build(new[] { mijia }, _ => false);

        // 米家 did 不带石头 duid，但型号 + 名称对上，并且石头这边连不上局域网
        Assert.True(MijiaThirdPartyDedupe.IsShadowed(Roborock(id: "otherDuid0000000000"), identity));

        // 石头这边能直连（有地址、没报本地失败）：可能是另一台同型号同名的石头，不能藏
        var reachable = Roborock(id: "otherDuid0000000000", ip: "192.168.1.50", note: "");
        Assert.False(MijiaThirdPartyDedupe.IsShadowed(reachable, identity));

        // 名称或型号对不上：另一台设备
        Assert.False(MijiaThirdPartyDedupe.IsShadowed(Roborock(id: "otherDuid0000000000", name: "客厅"), identity));
        Assert.False(MijiaThirdPartyDedupe.IsShadowed(Roborock(id: "otherDuid0000000000", model: "vacuum.a70"), identity));
    }

    [Fact]
    public void BrandPrefixAndSpacesAreIgnoredWhenMatchingName()
    {
        var mijia = new MijiaDevice { Did = "x.9000000002", Model = "roborock.vacuum.a306", Name = "P20 Pro" };
        var identity = MijiaThirdPartyDedupe.Build(new[] { mijia }, _ => false);

        Assert.True(MijiaThirdPartyDedupe.IsShadowed(Roborock(id: "otherDuid0000000001", name: "石头 P20 Pro"), identity));
        Assert.True(MijiaThirdPartyDedupe.IsShadowed(Roborock(id: "otherDuid0000000001", name: "roborock p20 pro"), identity));
    }

    [Fact]
    public void OtherBrandsAndUnrelatedDevicesAreNotShadowed()
    {
        var mijia = new MijiaDevice { Did = "x." + Duid, Model = "roborock.vacuum.a306", Name = "劳模" };
        var identity = MijiaThirdPartyDedupe.Build(new[] { mijia }, _ => false);

        var gree = new ThirdPartyDevice { Brand = "gree", Id = Duid, Name = "空调", Category = "ac" };
        Assert.False(MijiaThirdPartyDedupe.IsShadowed(gree, identity));
        Assert.False(MijiaThirdPartyDedupe.IsShadowed(Roborock(id: "unrelatedDuid000000", name: "书房"), identity));

        // 第三方投影出来的伪米家设备（did 带品牌前缀）不再反哺进米家身份表
        var withProjection = MijiaThirdPartyDedupe.Build(new[]
        {
            mijia,
            new MijiaDevice { Did = "roborock:" + Duid, Model = "roborock.vacuum.a306", Name = "劳模" },
        }, did => did.StartsWith("roborock:"));
        Assert.Contains(Duid, withProjection.Ids);
        Assert.DoesNotContain("roborock:" + Duid, withProjection.Ids);
    }

    [Fact]
    public void AmbiguousDuplicateNamesAreNotHidden()
    {
        // 米家里 1 台「扫地机」，石头云里 2 台同名同型号：分不清谁是谁，宁可不藏
        var mijia = new MijiaDevice { Did = "x.9000000003", Model = "roborock.vacuum.a306", Name = "扫地机" };
        var identity = MijiaThirdPartyDedupe.Build(new[] { mijia }, _ => false);
        var twins = new[]
        {
            Roborock(id: "duidA000000000000001", name: "扫地机"),
            Roborock(id: "duidB000000000000002", name: "扫地机"),
        };

        Assert.Empty(MijiaThirdPartyDedupe.FindShadowed(twins, identity));
    }

    [Fact]
    public void ExtraHintsAreExtractedFromObjectExtra()
    {
        using var doc = JsonDocument.Parse(
            $"{{\"did\":\"x.abc12345\",\"extra\":{{\"deviceSn\":\"{Duid}\",\"fw\":\"1.2.3\"}}}}");
        var hints = MijiaThirdPartyDedupe.ExtractIdentityHints(doc.RootElement);

        Assert.Contains(Duid, hints);
        Assert.Contains("abc12345", hints);
    }
}