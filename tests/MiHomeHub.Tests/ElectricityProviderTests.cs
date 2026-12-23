// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Services.Utilities;
using Org.BouncyCastle.Asn1.GM;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 南网（CSG App 接口）与国网（95598 网页通道）适配器的离线测试：
/// 加密原语、请求路径与字段映射全部用假 HTTP 回放验证，不连真实上游。
/// </summary>
public class ElectricityProviderTests
{
    // ---------- 通用假 HTTP ----------

    private sealed class StubHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, string, HttpResponseMessage> Responder { get; set; } =
            (_, _) => new HttpResponseMessage(HttpStatusCode.NotFound);

        public List<(string Path, string Body, Dictionary<string, string> Headers)> Calls { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in request.Headers) headers[h.Key] = string.Join(",", h.Value);
            Calls.Add((request.RequestUri?.AbsolutePath ?? "", body, headers));
            return Responder(request, body);
        }
    }

    private static HttpResponseMessage Json(string json, Action<HttpResponseMessage>? configure = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        configure?.Invoke(response);
        return response;
    }

    // ---------- 南网：加密原语 ----------

    [Fact]
    public void CsgParamsEncryption_IsAesCbcWithZeroPadding()
    {
        const string json = "{\"areaCode\":\"030000\",\"acctId\":\"13800000000\",\"code\":\"123456\"}";
        var encoded = CsgCrypto.EncryptParams(json);
        var cipher = Convert.FromBase64String(encoded);
        Assert.True(cipher.Length % 16 == 0);
        Assert.NotEmpty(cipher);

        using var aes = Aes.Create();
        aes.KeySize = 128;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        aes.Key = Encoding.UTF8.GetBytes("cOdHFNHUNkZrjNaN");
        aes.IV = Encoding.UTF8.GetBytes("oMChoRLZnTivcQyR");
        using var decryptor = aes.CreateDecryptor();
        var plain = decryptor.TransformFinalBlock(cipher, 0, cipher.Length);
        Assert.Equal(json, Encoding.UTF8.GetString(plain).TrimEnd('\0'));
        Assert.Equal(encoded, CsgCrypto.EncryptParams(json)); // 固定 key/iv，同输入同输出
    }

    [Fact]
    public void CsgCredentialEncryption_UsesRsaPkcs1()
    {
        var first = Convert.FromBase64String(CsgCrypto.EncryptCredential("secret-pass"));
        var second = Convert.FromBase64String(CsgCrypto.EncryptCredential("secret-pass"));
        Assert.Equal(128, first.Length); // 1024 位公钥
        Assert.NotEqual(first, second);  // PKCS#1 v1.5 随机填充
    }

    // ---------- 南网：登录与抓取回放 ----------

    [Fact]
    public void Csg_ParseAnnualTier_MapsCurrentTierAndLadderPrices()
    {
        var tier = CsgUtilityProvider.ParseAnnualTier(Parse("""
        {"businessDate":"2026-12-21","totalElectricityOfYear":"2665",
         "currentGear":"2","currentElectricityPrice":"0.5056","gearPowerLeft":"999999",
         "ladderInfoList":[
           {"ladderName":"第一档","threshholdBottom":"1","threshholdTop":"2400","priceValue":"0.4556"},
           {"ladderName":"第三档","threshholdBottom":"4801","threshholdTop":"999999","priceValue":"0.7556"}
         ]}
        """), out var yearUsage);

        Assert.NotNull(tier);
        Assert.Equal(2, tier!.Tier);
        Assert.Equal(0.5056, tier.UnitPrice);
        Assert.Null(tier.TierRemainingKwh); // 最高档哨兵值不显示剩余电量
        Assert.Equal(2665, yearUsage);
        Assert.Equal(2, tier.Tiers?.Count);
        Assert.Equal("第一档", tier.Tiers?[0].Name);
        Assert.Equal(2400, tier.Tiers?[0].ToKwh);
        Assert.Null(tier.Tiers?[1].ToKwh);
    }

    private static HttpResponseMessage CsgResponder(HttpRequestMessage request, string body)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";
        if (path.EndsWith("/center/sendMsg", StringComparison.Ordinal))
            return Json("{\"sta\":\"00\",\"message\":\"成功\",\"data\":null}");
        if (path.EndsWith("/center/login", StringComparison.Ordinal))
            return Json("{\"sta\":\"00\",\"message\":\"成功\",\"data\":null}",
                r => r.Headers.TryAddWithoutValidation("x-auth-token", "csg-token-123"));
        if (path.EndsWith("/user/getUserInfo", StringComparison.Ordinal))
            return Json("{\"sta\":\"00\",\"message\":\"成功\",\"data\":{\"custNumber\":\"CUST001\"}}");
        if (path.EndsWith("/eleCustNumber/queryBindEleUsers", StringComparison.Ordinal))
            return Json("""
            {"sta":"00","message":"成功","data":[
              {"eleCustNumber":"4500000000000001","areaCode":"030000","bindingId":"BIND01","eleAddress":"测试地址","userName":"张三"}
            ]}
            """);
        if (path.EndsWith("/charge/queryUserAccountNumberSurplus", StringComparison.Ordinal))
            return Json("{\"sta\":\"00\",\"message\":\"成功\",\"data\":[{\"balance\":\"88.50\",\"arrears\":\"12.30\"}]}");
        if (path.EndsWith("/charge/queryMeteringPoint", StringComparison.Ordinal))
            return Json("{\"sta\":\"00\",\"message\":\"成功\",\"data\":[{\"meteringPointId\":\"MP01\",\"meteringPointNumber\":\"MPN01\"}]}");
        if (path.EndsWith("/charge/queryDayElectricByMPointYesterday", StringComparison.Ordinal))
            return Json("{\"sta\":\"00\",\"message\":\"成功\",\"data\":{\"power\":\"9.87\"}}");
        if (path.EndsWith("/charge/queryDayElectricByMPoint", StringComparison.Ordinal))
            return Json("""
            {"sta":"00","message":"成功","data":{
              "totalPower":"56.78",
              "result":[
                {"date":"2026-12-15","power":"3.2","averageTemperature":"12.5"},
                {"date":"2026-12-16","power":"4.5","averageTemperature":"13.0"}
              ]
            }}
            """);
        if (path.EndsWith("/charge/getAnalyzeFeeDetails", StringComparison.Ordinal))
            return Json("""
            {"sta":"00","message":"成功","data":{
              "totalBillingElectricity":"222.4","totalActualAmount":"158.90",
              "electricAndChargeList":[
                {"yearMonth":"202611","actualTotalAmount":"88.80","billingElectricity":"123.4"},
                {"yearMonth":"2026-10","actualTotalAmount":"70.10","billingElectricity":"99"}
              ]
            }}
            """);
        if (path.EndsWith("/charge/queryAnnualElectricityTierInfo", StringComparison.Ordinal))
            return Json("""
            {"sta":"00","message":"成功","data":{
              "businessDate":"2026-12-21","totalElectricityOfYear":"2665",
              "currentGear":"2","currentElectricityPrice":"0.5056","gearPowerLeft":"735",
              "startDate":"2026-01-01","endDate":"2026-12-31",
              "ladderInfoList":[
                {"ladderName":"第一档","threshholdBottom":"1","threshholdTop":"2400","priceValue":"0.4556"},
                {"ladderName":"第二档","threshholdBottom":"2401","threshholdTop":"4800","priceValue":"0.5056"},
                {"ladderName":"第三档","threshholdBottom":"4801","threshholdTop":"999999","priceValue":"0.7556"}
              ]
            }}
            """);
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Csg_LoginDiscoverAndFetch_MapsOfficialFields()
    {
        var handler = new StubHandler { Responder = CsgResponder };
        var clock = () => new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.FromHours(8));
        var provider = new CsgUtilityProvider(new HttpClient(handler), clock);

        await provider.SendLoginCodeAsync("13800000000");
        var sendBody = handler.Calls.Last().Body;
        Assert.Contains("\"phoneNumber\":\"13800000000\"", sendBody);

        var session = await provider.LoginWithSmsAsync("13800000000", "123456");
        Assert.Equal("csg-token-123", session.Credentials["authToken"]);
        Assert.Equal("CUST001", session.Credentials["custNumber"]);
        var loginCall = handler.Calls.Last(c => c.Path.EndsWith("/center/login", StringComparison.Ordinal));
        Assert.DoesNotContain("123456", loginCall.Body); // 验证码走 AES 加密的 param
        Assert.True(loginCall.Headers.ContainsKey("need-crypto"));

        var bound = await provider.DiscoverAccountsAsync(session);
        var one = Assert.Single(bound);
        Assert.Equal("4500000000000001", one.AccountNumber);
        Assert.Equal("BIND01", one.CustomerId);
        Assert.Equal("测试地址", one.Address);
        Assert.Equal("张三", one.UserName);

        var account = new UtilityAccount("acc-csg", CsgUtilityProvider.ProviderId, UtilityKind.Electricity,
            "家里电费", "4500000000000001", "030000");
        var snapshot = await provider.FetchAsync(account, session, new FetchScope());

        Assert.Equal("csg-south", snapshot.ProviderId);
        Assert.Equal(88.50, snapshot.Balance);
        Assert.Equal(12.30, snapshot.Arrears);
        Assert.Equal(88.80, snapshot.CurrentBillAmount);
        Assert.Equal(2, snapshot.Bills.Count);
        Assert.Contains(snapshot.Bills, b => b.Period == "2026-11" && b.Amount == 88.80 && b.Note!.Contains("123.4"));
        Assert.Contains(snapshot.Bills, b => b.Period == "2026-10" && b.Amount == 70.10);
        // 昨日 1 条 + 逐日 2 条 + 月度 2 条
        Assert.Equal(5, snapshot.Readings.Count);
        Assert.Contains(snapshot.Readings, r => r.Value == 9.87 && r.Unit == "kWh");
        Assert.Contains(snapshot.Readings, r => r.Value == 4.5 && r.Unit == "kWh");
        Assert.Equal(2, snapshot.DailyUsages!.Count);
        Assert.Contains(snapshot.DailyUsages!, u => u.Date == new DateOnly(2026, 12, 15) && u.Kwh == 3.2 && u.AvgTemperature == 12.5);
        Assert.Contains("南网在线", snapshot.Note);
        Assert.Equal(0.7196, snapshot.Tariff?.AveragePrice);
        Assert.Equal(2, snapshot.Tariff?.Tier);
        Assert.Equal(0.5056, snapshot.Tariff?.UnitPrice);
        Assert.Equal(735, snapshot.Tariff?.TierRemainingKwh);
        Assert.Equal(2665, snapshot.YearUsageKwh);
        Assert.Equal(3, snapshot.Tariff?.Tiers?.Count);
        Assert.Equal(0.4556, snapshot.Tariff?.Tiers?[0].PricePerKwh);
        Assert.Null(snapshot.Tariff?.Tiers?[2].ToKwh);
        Assert.Contains("阶梯电价", snapshot.Note);

        var surplusCall = handler.Calls.Last(c => c.Path.EndsWith("/queryUserAccountNumberSurplus", StringComparison.Ordinal));
        Assert.Equal("csg-token-123", surplusCall.Headers["x-auth-token"]);
        Assert.Equal("CUST001", surplusCall.Headers["custNumber"]);
        Assert.Contains("\"areaCode\":\"030000\"", surplusCall.Body);
        Assert.Contains("\"eleCustId\":\"BIND01\"", surplusCall.Body);
    }

    [Fact]
    public async Task Csg_AuthFailure_ThrowsAuthException()
    {
        var handler = new StubHandler
        {
            Responder = (_, _) => Json("{\"sta\":\"04\",\"message\":\"未登录或登录已过期\"}"),
        };
        var provider = new CsgUtilityProvider(new HttpClient(handler));
        var session = new ProviderSession("acc", CsgUtilityProvider.ProviderId, UtilityAuthState.Valid,
            new Dictionary<string, string> { ["authToken"] = "t", ["custNumber"] = "c" },
            DateTimeOffset.Now, DateTimeOffset.Now.AddHours(1));

        var ex = await Assert.ThrowsAsync<UtilityAuthException>(() =>
            provider.FetchAsync(new UtilityAccount("acc", CsgUtilityProvider.ProviderId, UtilityKind.Electricity,
                "电费", "123", "030000"), session, new FetchScope()));
        Assert.Contains("过期", ex.Message);
    }

    [Fact]
    public async Task Csg_UnknownAccountNumber_PromptsReauthWithBoundList()
    {
        var handler = new StubHandler { Responder = CsgResponder };
        var provider = new CsgUtilityProvider(new HttpClient(handler));
        var session = new ProviderSession("acc", CsgUtilityProvider.ProviderId, UtilityAuthState.Valid,
            new Dictionary<string, string> { ["authToken"] = "csg-token-123", ["custNumber"] = "CUST001" },
            DateTimeOffset.Now, DateTimeOffset.Now.AddHours(1));

        var ex = await Assert.ThrowsAsync<UtilityAuthException>(() =>
            provider.FetchAsync(new UtilityAccount("acc", CsgUtilityProvider.ProviderId, UtilityKind.Electricity,
                "电费", "9999999999999999", "030000"), session, new FetchScope()));
        Assert.Contains("4500000000000001", ex.Message);
    }

    [Fact]
    public async Task Csg_SessionImport_RequiresToken()
    {
        var provider = new CsgUtilityProvider(new HttpClient(new StubHandler()));
        await Assert.ThrowsAsync<UtilityAuthException>(() =>
            provider.ConnectAsync("acc", AuthInput.Session(new Dictionary<string, string>())));
    }

    [Fact]
    public async Task Csg_LoginWithoutBoundAccount_0500_ExplainsBinding()
    {
        var handler = new StubHandler
        {
            // 网关无论成败都会带 x-auth-token，0500（NO_BINDS）以前会落成「未知错误」
            Responder = (_, _) => Json("{\"sta\":\"0500\",\"message\":null,\"data\":null}",
                r => r.Headers.TryAddWithoutValidation("x-auth-token", "gw-token")),
        };
        var provider = new CsgUtilityProvider(new HttpClient(handler));

        var ex = await Assert.ThrowsAsync<UtilityAuthException>(() =>
            provider.LoginWithSmsAsync("13800000000", "123456"));
        Assert.Contains("绑定", ex.Message);
        Assert.Contains("官网", ex.Message);
        Assert.DoesNotContain("未知错误", ex.Message);
    }

    [Fact]
    public async Task Csg_GetUserInfoNoBinds_0500_ExplainsBinding()
    {
        var handler = new StubHandler
        {
            Responder = (request, _) =>
            {
                var path = request.RequestUri?.AbsolutePath ?? "";
                if (path.EndsWith("/center/login", StringComparison.Ordinal))
                    return Json("{\"sta\":\"00\",\"message\":\"成功\",\"data\":null}",
                        r => r.Headers.TryAddWithoutValidation("x-auth-token", "T1"));
                return Json("{\"sta\":\"0500\",\"message\":null,\"data\":null}");
            },
        };
        var provider = new CsgUtilityProvider(new HttpClient(handler));

        var ex = await Assert.ThrowsAsync<UtilityAuthException>(() =>
            provider.LoginWithSmsAsync("13800000000", "123456"));
        Assert.Contains("绑定", ex.Message);
    }

    [Fact]
    public async Task Csg_LoginWithWrongVerifyCode_ShowsOfficialMessage()
    {
        var handler = new StubHandler
        {
            Responder = (_, _) => Json("{\"sta\":\"0001003\",\"message\":\"验证码校验失败!\",\"data\":null}",
                r => r.Headers.TryAddWithoutValidation("x-auth-token", "gw-token")),
        };
        var provider = new CsgUtilityProvider(new HttpClient(handler));

        var ex = await Assert.ThrowsAsync<UtilitySchemaException>(() =>
            provider.LoginWithSmsAsync("13800000000", "123456"));
        Assert.Equal("验证码校验失败!", ex.Message);
    }

    // ---------- 国网：加密原语 ----------

    [Fact]
    public void StateGridSm3_MatchesKnownVector()
    {
        Assert.Equal("66c7f0f462eeedd9d1f2d46bdc10e4e24167c4875cf2f7a2297da02b8f4ba8e0",
            StateGridCrypto.Sm3Hex("abc"));
    }

    [Fact]
    public void StateGridSm4Cbc_RoundTrips()
    {
        const string key = "1234567890abcdef1234567890abcdef";
        const string plain = "{\"code\":\"0000\",\"data\":{\"msg\":\"你好，国网\"}}";
        var cipher = StateGridCrypto.Sm4CbcEncryptBase64(key, plain);
        Assert.NotEqual(plain, cipher);
        Assert.Equal(plain, StateGridCrypto.Sm4CbcDecryptToText(key, cipher));

        // 同 key 不同明文：密文不同；长度按块对齐
        var other = StateGridCrypto.Sm4CbcEncryptBase64(key, plain + "x");
        Assert.NotEqual(cipher, other);
    }

    [Fact]
    public void StateGridSm2_EncryptDecryptRoundTrips()
    {
        var curve = GMNamedCurves.GetByName("sm2p256v1");
        var generator = new ECKeyPairGenerator();
        generator.Init(new ECKeyGenerationParameters(
            new ECDomainParameters(curve.Curve, curve.G, curve.N, curve.H), new SecureRandom()));
        var pair = generator.GenerateKeyPair();
        var privateKey = ((ECPrivateKeyParameters)pair.Private).D;
        var publicPoint = ((ECPublicKeyParameters)pair.Public).Q.GetEncoded(false);
        var publicHex = Convert.ToHexString(publicPoint).ToLowerInvariant();
        Assert.Equal(130, publicHex.Length);

        var wrapped = StateGridCrypto.Sm2WrapHex("abcd1234abcd1234abcd1234abcd1234", publicHex);
        Assert.StartsWith("04", wrapped);
        Assert.NotEqual("abcd1234abcd1234abcd1234abcd1234", wrapped);

        var decrypted = StateGridCrypto.Sm2Decrypt(privateKey.ToByteArrayUnsigned(),
            Convert.FromHexString(wrapped));
        Assert.Equal("abcd1234abcd1234abcd1234abcd1234", Encoding.ASCII.GetString(decrypted));
    }

    // ---------- 国网：解析与回放 ----------

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void StateGrid_ParseAccounts_FiltersType05AndKeepsAliases()
    {
        var root = Parse("""
        {"code":"0000","data":{"bizrt":{"powerUserList":[
          {"consNo":"3201234567","consNo_dst":"3201234567","proNo":"320000","orgNo":"ORG1","constType":"01","elecTypeCode":"01","newConsName_dst":"住宅"},
          {"consNo":"3209999999","elecTypeCode":"05"},
          {"consNo":"3208888888","consNo_dst":"3208888888","proNo":"320000","orgNo":"ORG1","elecTypeCode":"03"}
        ]}}}
        """);
        var users = StateGridProtocol.ParseAccounts(root);
        Assert.Equal(2, users.Count);
        Assert.Equal("3201234567", users[0].ConsNoDst);
        Assert.Equal("住宅", users[0].Name);
        Assert.Equal("01", users[0].ConsType);
        Assert.Equal("3208888888", users[1].ConsNoDst);
        Assert.Equal("03", users[1].SceneType);
    }

    [Fact]
    public void StateGrid_ParseBalance_DistinguishesPrepaidAndPostpaid()
    {
        var prepaid = StateGridProtocol.ParseBalance(Parse(
            "{\"code\":\"0000\",\"data\":{\"list\":[{\"accountBalance\":\"0\",\"sumMoney\":\"66.6\",\"consType\":\"1\",\"historyOwe\":\"0\"}]}}"));
        Assert.Equal(66.6, prepaid.Balance);
        Assert.Equal(0, prepaid.Arrears);

        var postpaid = StateGridProtocol.ParseBalance(Parse(
            "{\"code\":\"0000\",\"data\":{\"list\":[{\"accountBalance\":\"55.5\",\"sumMoney\":\"100\",\"consType\":\"0\",\"historyOwe\":\"12.3\"}]}}"));
        Assert.Equal(55.5, postpaid.Balance);
        Assert.Equal(12.3, postpaid.Arrears);

        var postpaidNegative = StateGridProtocol.ParseBalance(Parse(
            "{\"code\":\"0000\",\"data\":{\"list\":[{\"sumMoney\":\"100\",\"consType\":\"0\",\"isMent\":\"0\",\"historyOwe\":\"0\"}]}}"));
        Assert.Equal(-100, postpaidNegative.Balance);
    }

    [Fact]
    public void StateGrid_ParseBalance_PostpaidSmartPaidOff_UsesAccountBalanceNotBillAmount()
    {
        // 账单制已缴清（consType=0、isMent=1）：sumMoney 装的是上期账单金额，余额应为 accountBalance（常为 0）
        var paidOff = StateGridProtocol.ParseBalance(Parse(
            "{\"code\":\"0000\",\"data\":{\"list\":[{\"accountBalance\":\"0\",\"sumMoney\":\"232\",\"consType\":\"0\",\"isMent\":\"1\",\"historyOwe\":\"0\"}]}}"));
        Assert.Equal(0, paidOff.Balance);
        Assert.Equal(0, paidOff.Arrears);

        var withDeposit = StateGridProtocol.ParseBalance(Parse(
            "{\"code\":\"0000\",\"data\":{\"list\":[{\"accountBalance\":\"18.5\",\"sumMoney\":\"232\",\"consType\":\"0\",\"isMent\":\"1\",\"historyOwe\":\"0\"}]}}"));
        Assert.Equal(18.5, withDeposit.Balance);
    }

    [Fact]
    public void StateGrid_ParseYearBillsAndDaily()
    {
        var bills = StateGridProtocol.ParseYearBills(Parse("""
        {"code":"1","data":{
          "mothEleList":[{"month":"202611","monthEleCost":"77.70","monthEleNum":"120.5"},{"month":"202610","monthEleCost":"66.10","monthEleNum":"101"}],
          "dataInfo":{"totalEleNum":"221.5","totalEleCost":"143.8"}
        }}
        """));
        Assert.Equal(2, bills.Bills.Count);
        Assert.Equal(77.70, bills.Bills[0].Cost);
        Assert.Equal(120.5, bills.Bills[0].Usage);
        Assert.Equal(221.5, bills.YearUsage);
        Assert.Equal(143.8, bills.YearCost);

        var daily = StateGridProtocol.ParseDailyUsage(Parse("""
        {"data":{"sevenEleList":[{"day":"2026-12-15","dayElePq":"3.20"},{"day":"2026-12-16","dayElePq":"4.10"},{"day":"bad","dayElePq":"1"}]}}
        """));
        Assert.Equal(2, daily.Count);
        Assert.Equal(new DateOnly(2026, 12, 16), daily[1].Date);
        Assert.Equal(4.10, daily[1].Kwh);
    }

    [Fact]
    public async Task StateGrid_FetchAsync_WithSessionCredentials_DecodesEncryptedResponses()
    {
        const string keyCode = "1234567890abcdef1234567890abcdef";
        var keyPair = GenerateStateGridKeyPair();
        var session = new StateGridSession
        {
            Account = "13800000000",
            KeyCode = keyCode,
            PublicKey = keyPair.PublicHex,
            Token = new string('t', 64),
            AccessToken = new string('a', 64),
            AccessDeadlineUnix = 4102444800,
            ExpiresAtUnix = 4102444800,
            UserInfoJson = "{\"userId\":\"U001\",\"loginAccount\":\"13800000000\"}",
        };

        var handler = new StubHandler();
        // 新版网关每个请求用一次性本地密钥：skey 里 SM2 加密的是「本地密钥的十六进制文本」，
        // 这里用测试私钥解出该密钥，再用同一把密钥给响应加密。
        string RequestKey(string body)
        {
            using var envelope = JsonDocument.Parse(body);
            var skey = envelope.RootElement.GetProperty("skey").GetString()!;
            var plain = StateGridCrypto.Sm2Decrypt(keyPair.Private, Convert.FromHexString(skey));
            return Encoding.ASCII.GetString(Convert.FromHexString(Encoding.ASCII.GetString(plain)));
        }

        handler.Responder = (request, body) =>
        {
            var requestKey = RequestKey(body);
            string Encrypt(string json) => StateGridCrypto.Sm4CbcEncryptBase64(requestKey, json);
            var path = request.RequestUri?.AbsolutePath ?? "";
            if (path.EndsWith(StateGridProtocol.AccountsApi, StringComparison.Ordinal))
                return Json(JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["encryptData"] = Encrypt("""
                    {"code":"0000","data":{"bizrt":{"powerUserList":[
                      {"consNo":"3201234567","consNo_dst":"3201234567","proNo":"320000","orgNo":"ORG1","constType":"01","elecTypeCode":"01","newConsName_dst":"住宅"}
                    ]}}}
                    """),
                }));
            if (path.EndsWith(StateGridProtocol.BalanceApi, StringComparison.Ordinal))
                return Json(JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["encryptData"] = Encrypt(
                        "{\"code\":\"0000\",\"data\":{\"list\":[{\"accountBalance\":\"55.50\",\"sumMoney\":\"100\",\"historyOwe\":\"0\",\"consType\":\"0\"}]}}"),
                }));
            if (path.EndsWith(StateGridProtocol.BillApi, StringComparison.Ordinal))
                return Json(JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["encryptData"] = Encrypt("""
                    {"code":"0000","data":{
                      "mothEleList":[{"month":"202611","monthEleCost":"77.70","monthEleNum":"120.5"},{"month":"202610","monthEleCost":"66.10","monthEleNum":"101"}],
                      "dataInfo":{"totalEleNum":"221.5","totalEleCost":"143.8"}
                    }}
                    """),
                }));
            if (path.EndsWith(StateGridProtocol.DailyApi, StringComparison.Ordinal))
                return Json(JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["encryptData"] = Encrypt(
                        "{\"code\":\"0000\",\"data\":{\"sevenEleList\":[{\"day\":\"2026-12-15\",\"dayElePq\":\"3.20\"},{\"day\":\"2026-12-16\",\"dayElePq\":\"4.10\"}]}}"),
                }));
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        var clock = () => new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.FromHours(8));
        var provider = new StateGridUtilityProvider(new HttpClient(handler), clock);
        var providerSession = new ProviderSession("acc-sgcc", StateGridUtilityProvider.ProviderId,
            UtilityAuthState.Valid, session.ToCredentials(), clock(), DateTimeOffset.FromUnixTimeSeconds(4102444800));

        var account = new UtilityAccount("acc-sgcc", StateGridUtilityProvider.ProviderId, UtilityKind.Electricity,
            "家里电费", "3201234567", "320000");
        var snapshot = await provider.FetchAsync(account, providerSession, new FetchScope());

        Assert.Equal(55.50, snapshot.Balance);
        Assert.Equal(0, snapshot.Arrears);
        Assert.Equal(77.70, snapshot.CurrentBillAmount);
        Assert.Equal(2, snapshot.Bills.Count);
        Assert.Contains(snapshot.Bills, b => b.Period == "2026-11" && b.Amount == 77.70 && b.Note!.Contains("120.5"));
        Assert.Equal(4, snapshot.Readings.Count); // 2 条日用电 + 2 条月用电
        Assert.Contains(snapshot.Readings, r => r.Value == 4.10 && r.Unit == "kWh");
        Assert.Contains("国网 95598", snapshot.Note);
        Assert.Contains("221.5", snapshot.Note);
        Assert.Equal(221.5, snapshot.YearUsageKwh);

        // 业务请求带授权头：Authorization 取 accessToken 前半段，t 取 token 前半段
        var balanceCall = handler.Calls.First(c => c.Path.EndsWith(StateGridProtocol.BalanceApi, StringComparison.Ordinal));
        Assert.Equal("Bearer " + new string('a', 32), balanceCall.Headers["Authorization"]);
        Assert.Equal(new string('t', 32), balanceCall.Headers["t"]);
        Assert.Equal(keyCode, balanceCall.Headers["keyCode"]);
        // 请求体的 data 以 sm3(cipher + timestamp) 结尾，且 skey 以 04 开头
        using var envelope = JsonDocument.Parse(balanceCall.Body);
        var data = envelope.RootElement.GetProperty("data").GetString()!;
        var ts = envelope.RootElement.GetProperty("timestamp").GetString()!;
        Assert.EndsWith(StateGridCrypto.Sm3Hex(data[..^64] + ts), data);
        Assert.StartsWith("04", envelope.RootElement.GetProperty("skey").GetString());
    }

    [Fact]
    public async Task StateGrid_FetchAsync_SessionExpired_ThrowsAuthException()
    {
        var handler = new StubHandler
        {
            Responder = (_, _) => Json("{\"code\":\"-200\",\"message\":\"登录已失效\"}"),
        };
        var clock = () => new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.FromHours(8));
        var provider = new StateGridUtilityProvider(new HttpClient(handler), clock);
        var session = new ProviderSession("acc", StateGridUtilityProvider.ProviderId, UtilityAuthState.Valid,
            new Dictionary<string, string>
            {
                ["account"] = "13800000000",
                ["keyCode"] = "1234567890abcdef1234567890abcdef",
                ["token"] = new string('t', 64),
                ["accessToken"] = new string('a', 64),
                ["accessDeadline"] = "4102444800",
                ["expiresAt"] = "4102444800",
            }, clock(), DateTimeOffset.FromUnixTimeSeconds(4102444800));

        var ex = await Assert.ThrowsAsync<UtilityAuthException>(() =>
            provider.FetchAsync(new UtilityAccount("acc", StateGridUtilityProvider.ProviderId,
                UtilityKind.Electricity, "电费", "3201234567", "320000"), session, new FetchScope()));
        Assert.Contains("失效", ex.Message);
    }

    [Fact]
    public async Task StateGrid_ConnectAsync_PasswordModeRequiresBothFields()
    {
        var provider = new StateGridUtilityProvider(new HttpClient(new StubHandler()));
        await Assert.ThrowsAsync<UtilityAuthException>(() =>
            provider.ConnectAsync("acc", new AuthInput(UtilityAuthMode.Password, new Dictionary<string, string>())));
    }

    [Fact]
    public async Task StateGrid_LoginFlow_UsesNewGatewayProtocolAndPkce()
    {
        const string keyCode = "KEYCODE-123";
        const string token = "tttttttttttttttttttttttttttttttttttttttttttttttttttttttttttttttt";
        const string accessToken = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string authorizeCode = "0123456789abcdef0123456789abcdef";
        var keyPair = GenerateStateGridKeyPair();

        string DecryptSkey(string body)
        {
            using var envelope = JsonDocument.Parse(body);
            var skey = envelope.RootElement.GetProperty("skey").GetString()!;
            var plain = StateGridCrypto.Sm2Decrypt(keyPair.Private, Convert.FromHexString(skey));
            return Encoding.ASCII.GetString(Convert.FromHexString(Encoding.ASCII.GetString(plain)));
        }

        string DecryptData(string body, string key)
        {
            using var envelope = JsonDocument.Parse(body);
            var data = envelope.RootElement.GetProperty("data").GetString()!;
            return StateGridCrypto.Sm4CbcDecryptToText(key, data[..^64]);
        }

        var handler = new StubHandler();
        string? challenge = null;
        handler.Responder = (request, body) =>
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            if (path.EndsWith("/oauth2-95598/outer/c02/f03", StringComparison.Ordinal))
            {
                var localKey = DecryptSkey(body);
                Assert.Equal(32, localKey.Length);
                var plain = DecryptData(body, localKey);
                Assert.Contains("\"client_id\":\"0329843199564c55809c77959792b558\"", plain);
                Assert.DoesNotContain("client_secret", plain);
                return Json(JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["encryptData"] = StateGridCrypto.Sm4CbcEncryptBase64(localKey,
                        JsonSerializer.Serialize(new Dictionary<string, object>
                        {
                            ["code"] = "1",
                            ["data"] = new Dictionary<string, object>
                            {
                                ["bizrt"] = new Dictionary<string, object>
                                {
                                    ["keyCode"] = keyCode,
                                    ["publicKey"] = keyPair.PublicHex,
                                },
                            },
                        })),
                }));
            }

            if (path.EndsWith("/osg-web0004/open/c44/f06", StringComparison.Ordinal))
            {
                Assert.Equal(keyCode, request.Headers.GetValues("keyCode").First());
                var requestKey = DecryptSkey(body);
                var inner = DecryptData(body, requestKey);
                Assert.Contains("\"_data\"", inner);
                Assert.Contains("\"timestamp\"", inner);
                return Json(JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["encryptData"] = StateGridCrypto.Sm4CbcEncryptBase64(requestKey,
                        JsonSerializer.Serialize(new Dictionary<string, object>
                        {
                            ["code"] = "1",
                            ["data"] = new Dictionary<string, object>
                            {
                                ["token"] = token,
                                ["userInfo"] = new[]
                                {
                                    new Dictionary<string, object>
                                    {
                                        ["userId"] = "U001",
                                        ["loginAccount"] = "13800000000",
                                    },
                                },
                            },
                        })),
                }));
            }

            if (path.EndsWith("/oauth2-95598/oauth/authorize", StringComparison.Ordinal))
            {
                Assert.Equal(keyCode, request.Headers.GetValues("keyCode").First());
                var form = body.Split('&').Select(p => p.Split('=')).ToDictionary(
                    p => Uri.UnescapeDataString(p[0]),
                    p => Uri.UnescapeDataString(p.Length > 1 ? p[1] : ""));
                Assert.Equal("sm3", form["code_challenge_method"]);
                Assert.Equal(token, form["rsi"]);
                challenge = form["code_challenge"];
                return Json(JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["data"] = StateGridCrypto.Sm4CbcEncryptBase64(token,
                        JsonSerializer.Serialize(new Dictionary<string, object>
                        {
                            ["code"] = "1",
                            ["data"] = new Dictionary<string, object>
                            {
                                ["redirect_url"] = "/test?code=" + authorizeCode,
                            },
                        })),
                }));
            }

            if (path.EndsWith("/oauth2-95598/outer/getWebToken", StringComparison.Ordinal))
            {
                Assert.Equal(keyCode, request.Headers.GetValues("keyCode").First());
                var requestKey = DecryptSkey(body);
                var payload = DecryptData(body, requestKey);
                using var doc = JsonDocument.Parse(payload);
                var root = doc.RootElement;
                Assert.Equal(authorizeCode, root.GetProperty("code").GetString());
                Assert.Equal(keyCode, root.GetProperty("key_code").GetString());
                Assert.False(root.TryGetProperty("client_secret", out _));
                var verifier = root.GetProperty("code_verifier").GetString()!;
                var hash = Convert.FromHexString(StateGridCrypto.Sm3Hex(verifier));
                var expectedChallenge = Convert.ToBase64String(hash).Replace('+', '-').Replace('/', '_').TrimEnd('=');
                Assert.Equal(challenge, expectedChallenge);
                return Json(JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["encryptData"] = StateGridCrypto.Sm4CbcEncryptBase64(requestKey,
                        JsonSerializer.Serialize(new Dictionary<string, object>
                        {
                            ["code"] = "1",
                            ["data"] = new Dictionary<string, object>
                            {
                                ["access_token"] = accessToken,
                                ["expiresIn"] = 1800,
                            },
                        })),
                }));
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        var channel = new StateGridWebChannel(new HttpClient(handler), serverPublicKey: keyPair.PublicHex);
        var session = await channel.LoginAsync("13800000000", "pass1234");

        Assert.Equal(keyCode, session.KeyCode);
        Assert.Equal(token, session.Token);
        Assert.Equal(accessToken, session.AccessToken);
        Assert.Equal(keyPair.PublicHex, session.PublicKey);
        Assert.Equal("U001", session.UserId);
        Assert.Equal(4, handler.Calls.Count);
    }

    [Fact]
    public async Task StateGrid_LoginRateLimited_RetriesOnceThenReportsDailyQuota()
    {
        const string keyCode = "KEYCODE-123";
        var keyPair = GenerateStateGridKeyPair();
        var loginCalls = 0;
        var handler = new StubHandler();
        handler.Responder = (request, body) =>
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            using var envelope = JsonDocument.Parse(body);
            var skey = envelope.RootElement.GetProperty("skey").GetString()!;
            var plain = StateGridCrypto.Sm2Decrypt(keyPair.Private, Convert.FromHexString(skey));
            var localKey = Encoding.ASCII.GetString(Convert.FromHexString(Encoding.ASCII.GetString(plain)));

            if (path.EndsWith("/oauth2-95598/outer/c02/f03", StringComparison.Ordinal))
            {
                return Json(JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["encryptData"] = StateGridCrypto.Sm4CbcEncryptBase64(localKey,
                        JsonSerializer.Serialize(new Dictionary<string, object>
                        {
                            ["code"] = "1",
                            ["data"] = new Dictionary<string, object>
                            {
                                ["bizrt"] = new Dictionary<string, object>
                                {
                                    ["keyCode"] = keyCode,
                                    ["publicKey"] = keyPair.PublicHex,
                                },
                            },
                        })),
                }));
            }

            if (path.EndsWith("/osg-web0004/open/c44/f06", StringComparison.Ordinal))
            {
                loginCalls++;
                return Json(JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["encryptData"] = StateGridCrypto.Sm4CbcEncryptBase64(localKey,
                        JsonSerializer.Serialize(new Dictionary<string, object>
                        {
                            ["code"] = "11401",
                            ["message"] = "网络连接超时 (RK001) ，请重试!",
                        })),
                }));
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        var channel = new StateGridWebChannel(new HttpClient(handler), serverPublicKey: keyPair.PublicHex);
        var ex = await Assert.ThrowsAsync<UtilityTransientException>(() =>
            channel.LoginAsync("13800000000", "pass1234"));
        Assert.Contains("RK001", ex.Message);
        Assert.Contains("明天再试", ex.Message);
        Assert.Equal(2, loginCalls);
    }

    [Fact]
    public async Task StateGrid_LoginQuotaHiddenInSuccessEnvelope_SurfacesDailyQuotaInsteadOfTimeout()
    {
        const string keyCode = "KEYCODE-123";
        var keyPair = GenerateStateGridKeyPair();
        var loginCalls = 0;
        var handler = new StubHandler();
        handler.Responder = (request, body) =>
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            using var envelope = JsonDocument.Parse(body);
            var skey = envelope.RootElement.GetProperty("skey").GetString()!;
            var plain = StateGridCrypto.Sm2Decrypt(keyPair.Private, Convert.FromHexString(skey));
            var localKey = Encoding.ASCII.GetString(Convert.FromHexString(Encoding.ASCII.GetString(plain)));

            if (path.EndsWith("/oauth2-95598/outer/c02/f03", StringComparison.Ordinal))
            {
                return Json(JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["encryptData"] = StateGridCrypto.Sm4CbcEncryptBase64(localKey,
                        JsonSerializer.Serialize(new Dictionary<string, object>
                        {
                            ["code"] = "1",
                            ["message"] = "请求成功!",
                            ["data"] = new Dictionary<string, object>
                            {
                                ["keyCode"] = keyCode,
                                ["publicKey"] = keyPair.PublicHex,
                            },
                        })),
                }));
            }

            if (path.EndsWith("/osg-web0004/open/c44/f06", StringComparison.Ordinal))
            {
                loginCalls++;
                var payload = loginCalls % 2 == 1
                    ? new Dictionary<string, object>
                    {
                        ["code"] = "RK1003",
                        ["message"] = "网络连接超时（RK1003）,请重试！",
                        ["data"] = "",
                    }
                    : new Dictionary<string, object>
                    {
                        ["code"] = 1,
                        ["message"] = "成功",
                        ["data"] = new Dictionary<string, object>
                        {
                            ["srvrt"] = new Dictionary<string, object>
                            {
                                ["resultCode"] = "9999",
                                ["resultMessage"] = "网络连接超时（RK001）,请重试！",
                            },
                        },
                    };
                return Json(JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["encryptData"] = StateGridCrypto.Sm4CbcEncryptBase64(localKey, JsonSerializer.Serialize(payload)),
                }));
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        var channel = new StateGridWebChannel(new HttpClient(handler), serverPublicKey: keyPair.PublicHex);
        var ex = await Assert.ThrowsAsync<UtilityTransientException>(() =>
            channel.LoginAsync("13800000000", "pass1234"));
        Assert.Contains("RK001", ex.Message);
        Assert.Contains("明天再试", ex.Message);
        Assert.DoesNotContain("超时", ex.Message);
        // 第一轮：RK1003 挑战 + 带答案重发；命中 RK001 后最多再重试一轮
        Assert.Equal(4, loginCalls);
    }

    [Fact]
    public async Task StateGrid_LoginBusinessErrorInsideSuccessEnvelope_SurfacesOfficialReason()
    {
        const string keyCode = "KEYCODE-123";
        var keyPair = GenerateStateGridKeyPair();
        var loginCalls = 0;
        var handler = new StubHandler();
        handler.Responder = (request, body) =>
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            using var envelope = JsonDocument.Parse(body);
            var skey = envelope.RootElement.GetProperty("skey").GetString()!;
            var plain = StateGridCrypto.Sm2Decrypt(keyPair.Private, Convert.FromHexString(skey));
            var localKey = Encoding.ASCII.GetString(Convert.FromHexString(Encoding.ASCII.GetString(plain)));

            if (path.EndsWith("/oauth2-95598/outer/c02/f03", StringComparison.Ordinal))
            {
                return Json(JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["encryptData"] = StateGridCrypto.Sm4CbcEncryptBase64(localKey,
                        JsonSerializer.Serialize(new Dictionary<string, object>
                        {
                            ["code"] = "1",
                            ["message"] = "请求成功!",
                            ["data"] = new Dictionary<string, object>
                            {
                                ["keyCode"] = keyCode,
                                ["publicKey"] = keyPair.PublicHex,
                            },
                        })),
                }));
            }

            if (path.EndsWith("/osg-web0004/open/c44/f06", StringComparison.Ordinal))
            {
                loginCalls++;
                var payload = loginCalls == 1
                    ? new Dictionary<string, object>
                    {
                        ["code"] = "RK1003",
                        ["message"] = "网络连接超时（RK1003）,请重试！",
                        ["data"] = "",
                    }
                    : new Dictionary<string, object>
                    {
                        ["code"] = 1,
                        ["message"] = "成功",
                        ["data"] = new Dictionary<string, object>
                        {
                            ["srvrt"] = new Dictionary<string, object>
                            {
                                ["resultCode"] = "0100",
                                ["resultMessage"] = "账号或密码错误，如连续错误5次，账号将被锁定20分钟，20分钟后自动解锁。",
                            },
                        },
                    };
                return Json(JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["encryptData"] = StateGridCrypto.Sm4CbcEncryptBase64(localKey,
                        JsonSerializer.Serialize(payload)),
                }));
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        var channel = new StateGridWebChannel(new HttpClient(handler), serverPublicKey: keyPair.PublicHex);
        var ex = await Assert.ThrowsAsync<UtilityAuthException>(() =>
            channel.LoginAsync("13800000000", "wrong-pass"));
        Assert.Contains("账号或密码错误", ex.Message);
        Assert.DoesNotContain("成功", ex.Message);
        Assert.Equal(2, loginCalls);
    }

    [Fact]
    public async Task StateGrid_HandshakeGB014Once_RetriesAndReachesLogin()
    {
        var keyPair = GenerateStateGridKeyPair();
        var handshakeCalls = 0;
        var handler = new StubHandler();
        handler.Responder = (request, body) =>
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            using var envelope = JsonDocument.Parse(body);
            var skey = envelope.RootElement.GetProperty("skey").GetString()!;
            var plain = StateGridCrypto.Sm2Decrypt(keyPair.Private, Convert.FromHexString(skey));
            var localKey = Encoding.ASCII.GetString(Convert.FromHexString(Encoding.ASCII.GetString(plain)));

            if (path.EndsWith("/oauth2-95598/outer/c02/f03", StringComparison.Ordinal))
            {
                handshakeCalls++;
                if (handshakeCalls == 1)
                {
                    // 网关解密 data 失败时回明文 GB014
                    return Json(JsonSerializer.Serialize(new Dictionary<string, object>
                    {
                        ["code"] = 10004,
                        ["message"] = "请求异常【GB014】",
                        ["data"] = new Dictionary<string, object>(),
                    }));
                }
                return Json(JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["encryptData"] = StateGridCrypto.Sm4CbcEncryptBase64(localKey,
                        JsonSerializer.Serialize(new Dictionary<string, object>
                        {
                            ["code"] = "1",
                            ["data"] = new Dictionary<string, object>
                            {
                                ["keyCode"] = "KEYCODE-123",
                                ["publicKey"] = keyPair.PublicHex,
                            },
                        })),
                }));
            }

            if (path.EndsWith("/osg-web0004/open/c44/f06", StringComparison.Ordinal))
            {
                return Json(JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["encryptData"] = StateGridCrypto.Sm4CbcEncryptBase64(localKey,
                        JsonSerializer.Serialize(new Dictionary<string, object>
                        {
                            ["code"] = 1,
                            ["message"] = "成功",
                            ["data"] = new Dictionary<string, object>
                            {
                                ["srvrt"] = new Dictionary<string, object>
                                {
                                    ["resultCode"] = "0100",
                                    ["resultMessage"] = "账号或密码错误，如连续错误5次，账号将被锁定20分钟。",
                                },
                            },
                        })),
                }));
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        var channel = new StateGridWebChannel(new HttpClient(handler), serverPublicKey: keyPair.PublicHex);
        var ex = await Assert.ThrowsAsync<UtilityAuthException>(() =>
            channel.LoginAsync("13800000000", "pass1234"));
        // 握手续上了，真正走到登录一步并被官方业务原因拦住
        Assert.Equal(2, handshakeCalls);
        Assert.Contains("账号或密码错误", ex.Message);
    }

    [Fact]
    public async Task StateGrid_HandshakeGB014Persists_RetriesThenExplainsUpdate()
    {
        var keyPair = GenerateStateGridKeyPair();
        var handshakeCalls = 0;
        var handler = new StubHandler();
        handler.Responder = (request, body) =>
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            if (path.EndsWith("/oauth2-95598/outer/c02/f03", StringComparison.Ordinal))
            {
                handshakeCalls++;
                return Json(JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["code"] = 10004,
                    ["message"] = "请求异常【GB014】",
                    ["data"] = new Dictionary<string, object>(),
                }));
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        var channel = new StateGridWebChannel(new HttpClient(handler), serverPublicKey: keyPair.PublicHex);
        var ex = await Assert.ThrowsAsync<UtilityTransientException>(() =>
            channel.LoginAsync("13800000000", "pass1234"));
        Assert.Equal(3, handshakeCalls);
        Assert.Contains("握手校验未通过", ex.Message);
        Assert.Contains("最新版", ex.Message);
        Assert.DoesNotContain("GB014", ex.Message);
        Assert.DoesNotContain("10004", ex.Message);
    }

    [Fact]
    public async Task StateGrid_HandshakeGB016_ReportsClockSkewWithoutRetry()
    {
        var keyPair = GenerateStateGridKeyPair();
        var handshakeCalls = 0;
        var handler = new StubHandler();
        handler.Responder = (request, body) =>
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            if (path.EndsWith("/oauth2-95598/outer/c02/f03", StringComparison.Ordinal))
            {
                handshakeCalls++;
                return Json(JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["code"] = 10004,
                    ["message"] = "请求异常【GB016】",
                    ["data"] = new Dictionary<string, object>(),
                }));
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        var channel = new StateGridWebChannel(new HttpClient(handler), serverPublicKey: keyPair.PublicHex);
        var ex = await Assert.ThrowsAsync<UtilityAuthException>(() =>
            channel.LoginAsync("13800000000", "pass1234"));
        Assert.Equal(1, handshakeCalls);
        Assert.Contains("系统时间", ex.Message);
    }

    // ---------- 注册表 ----------

    [Fact]
    public void Registry_ContainsCsgAndStateGrid()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "MiHomeHub-reg-" + Guid.NewGuid().ToString("N"));
        try
        {
            var accounts = new UtilityAccountStore(System.IO.Path.Combine(dir, "utilities.json"));
            var registry = UtilityProviderRegistry.CreateDefault(accounts, profilesDir: System.IO.Path.Combine(dir, "profiles"));
            Assert.NotNull(registry.Find(CsgUtilityProvider.ProviderId));
            Assert.NotNull(registry.Find(StateGridUtilityProvider.ProviderId));
            Assert.Contains(registry.For(UtilityKind.Electricity, "44"), p => p.Descriptor.Id == CsgUtilityProvider.ProviderId);
            Assert.Contains(registry.For(UtilityKind.Electricity, "320000"), p => p.Descriptor.Id == StateGridUtilityProvider.ProviderId);
            Assert.True(registry.Find(CsgUtilityProvider.ProviderId) is IUtilitySmsLogin);
        }
        finally
        {
            try
            {
                System.IO.Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // 临时目录清不掉交给系统，不影响断言
            }
        }
    }

    private static (string PublicHex, byte[] Private) GenerateStateGridKeyPair()
    {
        var curve = GMNamedCurves.GetByName("sm2p256v1");
        var generator = new ECKeyPairGenerator();
        generator.Init(new ECKeyGenerationParameters(
            new ECDomainParameters(curve.Curve, curve.G, curve.N, curve.H), new SecureRandom()));
        var pair = generator.GenerateKeyPair();
        var publicPoint = ((ECPublicKeyParameters)pair.Public).Q.GetEncoded(false);
        return (Convert.ToHexString(publicPoint).ToLowerInvariant(),
            ((ECPrivateKeyParameters)pair.Private).D.ToByteArrayUnsigned());
    }
}
