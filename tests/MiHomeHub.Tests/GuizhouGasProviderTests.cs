// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Services.Utilities;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 贵州燃气（数联慧云微信服务大厅）适配器的离线测试：
/// 授权链接、回跳取码、换 token、户号列表、余额应缴、月账单阶梯 / 表读数、缴费匹配全部用假 HTTP 回放，不连真实上游。
/// </summary>
public class GuizhouGasProviderTests
{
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
            Calls.Add((request.RequestUri?.PathAndQuery ?? "", body, headers));
            return Responder(request, body);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
    {
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
    }

    private static readonly DateTimeOffset FixedNow = new(2026, 12, 22, 10, 0, 0, TimeSpan.FromHours(8));

    // ---------- 授权链接与取码 ----------

    [Fact]
    public void AuthorizeUrl_UsesWechatOAuthAndRootLanding()
    {
        var url = GuizhouGasUtilityProvider.BuildAuthorizeUrl();
        Assert.StartsWith("https://open.weixin.qq.com/connect/oauth2/authorize?", url);
        Assert.Contains("appid=wx877c386296287c65", url);
        Assert.Contains("response_type=code", url);
        Assert.Contains("#wechat_redirect", url);

        var redirect = Uri.UnescapeDataString(url.Split("redirect_uri=")[1].Split('&')[0]);
        Assert.Equal("https://bc.shulianhuiyun.com/portal/wxauth?from=" + Uri.EscapeDataString("https://bc.shulianhuiyun.com/"), redirect);
    }

    [Fact]
    public void TryExtractAuthCode_HandlesCallbackUrlFragmentAndBareCode()
    {
        Assert.True(GuizhouGasUtilityProvider.TryExtractAuthCode(
            "https://bc.shulianhuiyun.com/?code=071TestCode123456&state=STATE", out var fromUrl));
        Assert.Equal("071TestCode123456", fromUrl);

        Assert.True(GuizhouGasUtilityProvider.TryExtractAuthCode(
            "https://bc.shulianhuiyun.com/?foo=1&code=abcDEF1234567890#/pages/index/index", out var fromFragment));
        Assert.Equal("abcDEF1234567890", fromFragment);

        Assert.True(GuizhouGasUtilityProvider.TryExtractAuthCode("071TestCode123456", out var bare));
        Assert.Equal("071TestCode123456", bare);

        Assert.False(GuizhouGasUtilityProvider.TryExtractAuthCode("short", out _));
        Assert.False(GuizhouGasUtilityProvider.TryExtractAuthCode("   ", out _));
    }

    // ---------- 换 token / 401 ----------

    [Fact]
    public async Task ExchangeCode_PostsJsonBodyAndReadsOpenIdFromAuthData()
    {
        var stub = new StubHandler
        {
            Responder = (_, _) => Json(
                "{\"code\":0,\"msg\":\"success\",\"data\":{\"token\":\"tok123\",\"tenantId\":\"1549700407420260355\","
                + "\"tenantCode\":\"10000001\",\"authData\":{\"code\":0,\"msg\":\"success\",\"data\":"
                + "{\"openid\":\"openid-abc\",\"wxNickName\":\"测试\"}}}}"),
        };
        var provider = new GuizhouGasUtilityProvider(new HttpClient(stub), () => FixedNow);

        var session = await provider.LoginWithAuthCodeAsync(
            "https://bc.shulianhuiyun.com/?code=071TestCode123456");

        Assert.Equal(UtilityAuthState.Valid, session.State);
        Assert.Equal("guizhou-gas", session.ProviderId);
        Assert.Null(session.ExpiresAt);
        Assert.Equal("tok123", session.Credentials["token"]);
        Assert.Equal("openid-abc", session.Credentials["openid"]);
        Assert.Equal("测试", session.Credentials["nick"]);

        var call = Assert.Single(stub.Calls);
        Assert.Equal("/business-hall-admin/user/token/authLoginUser", call.Path);
        Assert.Contains("\"code\":\"071TestCode123456\"", call.Body);
        Assert.Contains("\"clientId\":\"1001\"", call.Body);
        Assert.Contains("\"tenantId\":\"1549700407420260355\"", call.Body);
        Assert.Contains("\"tenantCode\":\"10000001\"", call.Body);
        Assert.Contains("\"thirdPlatform\":1", call.Body);
    }

    [Fact]
    public async Task ExchangeCode_AuthDataFailure_ThrowsAuthException()
    {
        var stub = new StubHandler
        {
            Responder = (_, _) => Json(
                "{\"code\":0,\"msg\":\"success\",\"data\":{\"token\":\"tok123\",\"authData\":"
                + "{\"code\":500,\"msg\":\"获取微信access_token异常\"}}}"),
        };
        var provider = new GuizhouGasUtilityProvider(new HttpClient(stub), () => FixedNow);

        var ex = await Assert.ThrowsAsync<UtilityAuthException>(() =>
            provider.LoginWithAuthCodeAsync("071TestCode123456"));
        Assert.Contains("重新授权", ex.Message);
    }

    [Fact]
    public async Task Fetch_Business401InHttp200Body_MapsToAuthException()
    {
        var stub = new StubHandler
        {
            Responder = (_, _) => Json("{\"code\":401,\"msg\":\"未授权\"}"),
        };
        var provider = new GuizhouGasUtilityProvider(new HttpClient(stub), () => FixedNow);
        var account = new UtilityAccount("acct-1", GuizhouGasUtilityProvider.ProviderId, UtilityKind.Gas,
            "测试户", "0000000000", "");
        var session = FakeSession();

        await Assert.ThrowsAsync<UtilityAuthException>(() =>
            provider.FetchAsync(account, session, new FetchScope()));
    }

    // ---------- 户号、余额、账单、缴费 ----------

    [Fact]
    public async Task DiscoverAccounts_ReadsBoundGasUsers()
    {
        var stub = new StubHandler
        {
            Responder = (_, _) => Json(
                "{\"code\":0,\"total\":\"1\",\"rows\":[{\"gasUserNumber\":\"0000000000\",\"userName\":\"测试户\","
                + "\"gasAddress\":\"测试地址\",\"gasMeterNumber\":\"9999999999\",\"cisDivision\":\"ZY\","
                + "\"defaultFlag\":\"1\"}]}"),
        };
        var provider = new GuizhouGasUtilityProvider(new HttpClient(stub), () => FixedNow);

        var accounts = await provider.DiscoverAccountsAsync(FakeSession());

        var item = Assert.Single(accounts);
        Assert.Equal("0000000000", item.AccountNumber);
        Assert.Equal("测试户", item.UserName);
        Assert.Equal("测试地址", item.Address);
        Assert.Equal("9999999999", item.MeterNumber);
        var call = Assert.Single(stub.Calls);
        Assert.Equal("/business-hall-admin/user/userucuser/list?ucUserId=openid-test&state=1", call.Path);
        Assert.Equal("tok-test", call.Headers["token"]);
        Assert.Equal("1549700407420260355", call.Headers["tenantId"]);
        Assert.Equal("10000001", call.Headers["tenantCode"]);
    }

    [Fact]
    public async Task Fetch_MapsBalanceBillsTiersReadingsPaymentsAndYearUsage()
    {
        const string opayJson =
            "{\"code\":0,\"msg\":\"success\",\"data\":{\"opayAmt\":\"12.50\",\"cmTotalAmt\":\"45.45\",\"amtDate\":\"2026-12-22\"}}";
        const string billJson =
            "{\"code\":0,\"msg\":\"success\",\"data\":{\"acctId\":\"0000000000\",\"opayAmt\":\"12.50\",\"cmTotalAmt\":\"45.45\","
            + "\"bsegList\":{\"bseg\":["
            + "{\"billDttm\":\"20261123\",\"startDate\":\"20261020\",\"endDate\":\"20261120\",\"bsegAmt\":\"45.45\","
            + "\"state\":\"Y\",\"payoffFlg\":\"Y\",\"saTypeDes\":\"居民管道天然气\","
            + "\"mtrList\":[{\"startBsegReading\":\"100.00\",\"startBsegDt\":\"20261020\",\"endBsegReading\":\"115.00\",\"endBsegDt\":\"20261120\",\"bsegQty\":\"15.00\"}],"
            + "\"linesList\":["
            + "{\"lineSeq\":\"10\",\"lineDes\":\"当期居民管道天然气一阶梯气费15(立方)X￥3.03(元/立方)\",\"lineQty\":\"15.00\",\"lineAmt\":\"45.45\"},"
            + "{\"lineSeq\":\"11\",\"lineDes\":\"当期居民管道天然气二阶梯气费0(立方)X￥3.49(元/立方)\",\"lineQty\":\"0\",\"lineAmt\":\"0\"},"
            + "{\"lineSeq\":\"12\",\"lineDes\":\"当期居民管道天然气三阶梯气费0(立方)X￥4.30(元/立方)\",\"lineQty\":\"0\",\"lineAmt\":\"0\"},"
            + "{\"lineSeq\":\"19\",\"lineDes\":\"往期居民管道天然气一阶梯气费10(立方)X￥2.93(元/立方)\",\"lineQty\":\"10\",\"lineAmt\":\"29.30\"}]},"
            + "{\"billDttm\":\"20261023\",\"startDate\":\"20260920\",\"endDate\":\"20261020\",\"bsegAmt\":\"30.30\","
            + "\"state\":\"Y\",\"payoffFlg\":\"Y\","
            + "\"mtrList\":[{\"startBsegReading\":\"90.00\",\"startBsegDt\":\"20260920\",\"endBsegReading\":\"100.00\",\"endBsegDt\":\"20261020\",\"bsegQty\":\"10.00\"}],"
            + "\"linesList\":[{\"lineSeq\":\"10\",\"lineDes\":\"当期居民管道天然气一阶梯气费10(立方)X￥3.03(元/立方)\",\"lineQty\":\"10.00\",\"lineAmt\":\"30.30\"}]}"
            + "]}}}";
        const string paymentsJson =
            "{\"code\":0,\"total\":\"1\",\"rows\":[{\"id\":1,\"createDate\":\"2026-11-25 09:00:00\",\"amount\":4545,"
            + "\"amountYuan\":45.45,\"tradeNumber\":\"trade-1\",\"payTime\":\"2026-11-25 09:00:05\",\"paymentChannel\":3}]}";

        var stub = new StubHandler
        {
            Responder = (request, _) =>
            {
                var path = request.RequestUri?.AbsolutePath ?? "";
                if (path.EndsWith("/getOpayAmt", StringComparison.Ordinal)) return Json(opayJson);
                if (path.EndsWith("/getBillList", StringComparison.Ordinal)) return Json(billJson);
                if (path.EndsWith("/orderList", StringComparison.Ordinal)) return Json(paymentsJson);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            },
        };
        var provider = new GuizhouGasUtilityProvider(new HttpClient(stub), () => FixedNow);
        var account = new UtilityAccount("acct-1", GuizhouGasUtilityProvider.ProviderId, UtilityKind.Gas,
            "测试户", "0000000000", "");

        var snapshot = await provider.FetchAsync(account, FakeSession(), new FetchScope());

        Assert.Equal(12.50, snapshot.Balance);
        Assert.Equal(45.45, snapshot.Arrears);
        Assert.Equal(45.45, snapshot.CurrentBillAmount);
        Assert.Equal("2026-11", snapshot.CurrentBillPeriod);
        Assert.Null(snapshot.DueDate);
        Assert.Equal(25.0, snapshot.YearUsageKwh);

        Assert.Equal(2, snapshot.Bills.Count);
        var latest = snapshot.Bills.First(b => b.Period == "2026-11");
        Assert.Equal(45.45, latest.Amount);
        Assert.True(latest.IsPaid);
        Assert.Contains("用气 15", latest.Note);
        Assert.Contains("100→115", latest.Note);

        var payment = Assert.Single(snapshot.Payments);
        Assert.Equal("2026-11", payment.Period);
        Assert.Equal(45.45, payment.Amount);
        Assert.Equal("微信缴费", payment.Method);
        Assert.Equal(new DateOnly(2026, 11, 25), payment.PaidOn);
        Assert.Equal(payment.PaidOn, snapshot.LastPaymentDate);
        Assert.Equal(45.45, snapshot.LastPaymentAmount);

        Assert.NotNull(snapshot.Tariff);
        Assert.Equal(1, snapshot.Tariff!.Tier);
        Assert.Equal(3.03, snapshot.Tariff.UnitPrice);
        Assert.Equal(3.03, snapshot.Tariff.AveragePrice);
        Assert.Null(snapshot.Tariff.TierRemainingKwh);
        Assert.Contains("阶梯气价 3.03 / 3.49 / 4.3 元/m³", snapshot.Note);

        Assert.Contains(snapshot.Readings, r => r.MeterId.EndsWith(":month") && r.Value == 15.0 && r.Unit == "m³");
        Assert.Contains(snapshot.Readings, r => r.MeterId.EndsWith(":meter") && r.Value == 115.0);

        Assert.Contains(stub.Calls, c => c.Path.Contains("/getOpayAmt", StringComparison.Ordinal)
                                         && c.Headers["token"] == "tok-test");
        var billCall = Assert.Single(stub.Calls, c => c.Path.Contains("/getBillList", StringComparison.Ordinal));
        Assert.Contains("dateStart=20251122", billCall.Path);
        Assert.Contains("dateEnd=20261222", billCall.Path);
        Assert.Contains("acctId=0000000000", billCall.Path);
        var payCall = Assert.Single(stub.Calls, c => c.Path.Contains("/orderList", StringComparison.Ordinal));
        Assert.Contains("\"gasUserNumber\":\"0000000000\"", payCall.Body);
        Assert.Contains("\"startCreateDate\":\"2024-12\"", payCall.Body);
        Assert.Contains("\"endCreateDate\":\"2026-12\"", payCall.Body);
    }

    [Fact]
    public async Task FetchBillYear_FiltersRequestedYear()
    {
        const string billJson =
            "{\"code\":0,\"data\":{\"bsegList\":{\"bseg\":["
            + "{\"billDttm\":\"20260125\",\"bsegAmt\":\"20.00\",\"state\":\"Y\",\"payoffFlg\":\"Y\"},"
            + "{\"billDttm\":\"20251225\",\"bsegAmt\":\"30.00\",\"state\":\"Y\",\"payoffFlg\":\"Y\"}]}}}";
        var stub = new StubHandler
        {
            Responder = (request, _) =>
            {
                var path = request.RequestUri?.AbsolutePath ?? "";
                if (path.EndsWith("/getBillList", StringComparison.Ordinal)) return Json(billJson);
                if (path.EndsWith("/orderList", StringComparison.Ordinal)) return Json("{\"code\":0,\"total\":\"0\",\"rows\":[]}");
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            },
        };
        var provider = new GuizhouGasUtilityProvider(new HttpClient(stub), () => FixedNow);
        var account = new UtilityAccount("acct-1", GuizhouGasUtilityProvider.ProviderId, UtilityKind.Gas,
            "测试户", "0000000000", "");

        var year = await provider.FetchBillYearAsync(account, FakeSession(), 2026);

        var bill = Assert.Single(year.Bills);
        Assert.Equal("2026-01", bill.Period);
        Assert.Empty(year.Payments);
        var billCall = Assert.Single(stub.Calls, c => c.Path.Contains("/getBillList", StringComparison.Ordinal));
        Assert.Contains("dateStart=20260101", billCall.Path);
        Assert.Contains("dateEnd=20261231", billCall.Path);
    }

    private static ProviderSession FakeSession() => new(
        "acct-1",
        GuizhouGasUtilityProvider.ProviderId,
        UtilityAuthState.Valid,
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["token"] = "tok-test",
            ["openid"] = "openid-test",
            ["tenantId"] = GuizhouGasApiClient.TenantId,
            ["tenantCode"] = GuizhouGasApiClient.TenantCode,
        },
        FixedNow,
        null);
}