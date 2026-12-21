// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using MiHomeHub.Services.ThirdParty.Gree;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 格力 pack 编解码：两代算法与公共密钥是协议事实，写错的表现是「扫描得到设备、绑定永远超时」，
/// 现场很难判断是密钥错、信封错还是设备不响应。这里把可离线验证的部分钉死。
/// </summary>
public class GreeCipherTests
{
    [Fact]
    public void GenericKeys_AreSixteenBytes()
    {
        // AES-128 的密钥长度就是 16；常量写错时加密直接抛，必须提前守住
        Assert.Equal(16, GreeCipher.GenericKeyV1.Length);
        Assert.Equal(16, GreeCipher.GenericKeyV2.Length);
        Assert.Equal("a3K8Bx%2r8Y7#xDh", Encoding.ASCII.GetString(GreeCipher.GenericKeyV1));
        Assert.Equal("{yxAHAY_Lm6pbC/<", Encoding.ASCII.GetString(GreeCipher.GenericKeyV2));
    }

    [Fact]
    public void V1_RoundTripsJson()
    {
        const string json = "{\"t\":\"status\",\"mac\":\"502cc6aabbcc\",\"cols\":[\"Pow\",\"Mod\"]}";
        var (pack, tag) = GreeCipher.Encrypt(GreeCipherKind.V1, GreeCipher.GenericKeyV1, json);

        Assert.Null(tag);
        Assert.NotEqual(json, pack);

        var back = GreeCipher.Decrypt(GreeCipherKind.V1, GreeCipher.GenericKeyV1, pack, null);
        Assert.Equal(json, back);
    }

    [Fact]
    public void V1_WrongKeyReturnsNull()
    {
        var (pack, _) = GreeCipher.Encrypt(GreeCipherKind.V1, GreeCipher.GenericKeyV1, "{\"t\":\"scan\"}");
        Assert.Null(GreeCipher.Decrypt(GreeCipherKind.V1, GreeCipher.GenericKeyV2, pack, null));
    }

    [Fact]
    public void V2_RoundTripsWithTagAndRejectsTamperedTag()
    {
        const string json = "{\"t\":\"bindok\",\"key\":\"0123456789abcdef\",\"r\":200}";
        var (pack, tag) = GreeCipher.Encrypt(GreeCipherKind.V2, GreeCipher.GenericKeyV2, json);

        Assert.NotNull(tag);
        Assert.Equal(json, GreeCipher.Decrypt(GreeCipherKind.V2, GreeCipher.GenericKeyV2, pack, tag));

        var flipped = (char)(tag![0] == 'A' ? 'B' : 'A') + tag[1..];
        Assert.Null(GreeCipher.Decrypt(GreeCipherKind.V2, GreeCipher.GenericKeyV2, pack, flipped));
        // v2 没有 tag 时不能猜，必须判失败（GCM 的完整性校验靠它）
        Assert.Null(GreeCipher.Decrypt(GreeCipherKind.V2, GreeCipher.GenericKeyV2, pack, null));
    }

    [Fact]
    public void CanonicalMac_StripsSeparatorsAndLowercases()
    {
        Assert.Equal("502cc6aabbcc", GreeClient.CanonicalMac("50:2C:C6:AA:BB:CC"));
        Assert.Equal("502cc6aabbcc", GreeClient.CanonicalMac("502CC6-AABB-CC"));
        Assert.Equal("502cc6aabbcc", GreeClient.CanonicalMac("502cc6aabbcc"));
        Assert.Equal("", GreeClient.CanonicalMac(null));
    }
}
