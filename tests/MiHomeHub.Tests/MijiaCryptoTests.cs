// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 米家云端加密与签名：这套参数一旦算错，表现是「登录成功、所有业务接口 401」，
/// 排查成本极高，所以把可离线验证的部分钉死。
/// </summary>
public class MijiaCryptoTests
{
    private static string B64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    [Fact]
    public void SignedNonce_IsStableAndSha256Sized()
    {
        var ssecurity = B64("ssecurity-1234");
        var nonce = B64("nonce-abcd");

        var first = MijiaCrypto.SignedNonce(ssecurity, nonce);
        var second = MijiaCrypto.SignedNonce(ssecurity, nonce);

        Assert.Equal(first, second);
        Assert.Equal(32, Convert.FromBase64String(first).Length);
    }

    [Fact]
    public void SignedNonce_ChangesWhenNonceChanges()
    {
        var ssecurity = B64("ssecurity-1234");
        var a = MijiaCrypto.SignedNonce(ssecurity, B64("nonce-aaaa"));
        var b = MijiaCrypto.SignedNonce(ssecurity, B64("nonce-bbbb"));
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void Rc4_RoundTripsUtf8Text()
    {
        var key = B64("0123456789abcdef");
        const string plain = "客厅灯 亮度 50% — 温度 26℃";

        var cipher = MijiaCrypto.Rc4Encrypt(key, plain);
        var back = Encoding.UTF8.GetString(MijiaCrypto.Rc4Decrypt(key, cipher));

        Assert.NotEqual(plain, cipher);
        Assert.Equal(plain, back);
    }

    [Fact]
    public void Rc4_IsDeterministicForSameKeyAndInput()
    {
        var key = B64("0123456789abcdef");
        Assert.Equal(MijiaCrypto.Rc4Encrypt(key, "hello"), MijiaCrypto.Rc4Encrypt(key, "hello"));
    }

    [Fact]
    public void BuildEncParams_HasSignatureAndNoPlaintextLeft()
    {
        var ssecurity = B64("ssecurity-1234");
        var nonce = B64("nonce-abcd");
        var plain = new Dictionary<string, string>
        {
            ["data"] = "{\"limit\":100}",
            ["limit"] = "100",
        };

        var p = MijiaCrypto.BuildEncParams("/app/v2/home/device_list_page", "POST", ssecurity, nonce, plain);

        Assert.Contains("signature", p.Keys);
        Assert.Contains("rc4_hash__", p.Keys);
        Assert.Equal(ssecurity, p["ssecurity"]);
        Assert.Equal(nonce, p["_nonce"]);
        Assert.DoesNotContain("{\"limit\":100}", p.Values);
        // 除 ssecurity / _nonce 外，其余 value 都应是 base64（RC4 密文或签名），不能残留明文
        foreach (var kv in p.Where(kv => kv.Key is not ("ssecurity" or "_nonce")))
            _ = Convert.FromBase64String(kv.Value);
        // SHA1 的 base64 固定 28 个字符
        Assert.Equal(28, p["signature"].Length);
    }

    [Fact]
    public void BuildEncParams_SignatureIsStableForSameInput()
    {
        var ssecurity = B64("ssecurity-1234");
        var nonce = B64("nonce-abcd");
        var plain = new Dictionary<string, string> { ["data"] = "{\"a\":1}" };

        var a = MijiaCrypto.BuildEncParams("/app/x", "POST", ssecurity, nonce, plain);
        var b = MijiaCrypto.BuildEncParams("/app/x", "POST", ssecurity, nonce, plain);
        Assert.Equal(a["signature"], b["signature"]);
    }

    [Fact]
    public void BuildEncParams_SignatureChangesWithPayload()
    {
        var ssecurity = B64("ssecurity-1234");
        var nonce = B64("nonce-abcd");

        var a = MijiaCrypto.BuildEncParams("/app/x", "POST", ssecurity, nonce,
            new Dictionary<string, string> { ["data"] = "{\"a\":1}" });
        var b = MijiaCrypto.BuildEncParams("/app/x", "POST", ssecurity, nonce,
            new Dictionary<string, string> { ["data"] = "{\"a\":2}" });

        Assert.NotEqual(a["signature"], b["signature"]);
    }

    [Fact]
    public void GenNonce_IsTwelveOrThirteenBytesAndUnique()
    {
        var a = MijiaCrypto.GenNonce();
        var b = MijiaCrypto.GenNonce();

        var bytes = Convert.FromBase64String(a);
        // 8 字节随机 + int(millis/60000) 的最小长度编码，当前年代是 4 字节 → 12 字节
        Assert.InRange(bytes.Length, 12, 13);
        Assert.False(bytes.All(x => x == 0));
        Assert.NotEqual(a, b);
    }
}
