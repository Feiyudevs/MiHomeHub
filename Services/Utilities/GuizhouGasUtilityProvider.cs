// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services.Utilities;

/// <summary>贵州燃气（数联慧云微信服务大厅）账号下绑定的一个燃气户号。</summary>
public sealed record GuizhouGasBoundAccount(
    string AccountNumber,
    string UserName,
    string Address,
    string MeterNumber,
    string CisDivision,
    string DefaultFlag);

/// <summary>微信授权 code 换取登录态后的结果。</summary>
public sealed record GuizhouGasLoginResult(
    string Token,
    string OpenId,
    string TenantId,
    string TenantCode,
    string NickName);

/// <summary>
/// 贵州燃气微信服务大厅（bc.shulianhuiyun.com/business-hall-admin，数联慧云 H5）的只读客户端。
/// 只做微信授权换 token、绑定户号、余额应缴、月度账单（含阶梯与表读数）与缴费记录查询，不包含任何缴费 / 写操作。
/// 接口返回的金额、读数、用气量都是字符串数字，这里统一转成数值。
/// </summary>
public sealed class GuizhouGasApiClient
{
    public const string DefaultBaseUrl = "https://bc.shulianhuiyun.com/business-hall-admin/";
    public const string TenantId = "1549700407420260355";
    public const string TenantCode = "10000001";
    private const string ClientId = "1001";
    private const string Origin = "https://bc.shulianhuiyun.com";
    private const string UserAgent =
        "Mozilla/5.0 (iPhone; CPU iPhone OS 16_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) " +
        "Mobile/15E148 MicroMessenger/8.0.47 NetType/WIFI Language/zh_CN";

    private static readonly JsonSerializerOptions SerializeOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly HttpClient _http;
    private readonly string _baseUrl;

    public GuizhouGasApiClient(HttpClient? http = null, string? baseUrl = null)
    {
        _http = http ?? SharedHttp;
        _baseUrl = (baseUrl ?? DefaultBaseUrl).TrimEnd('/') + "/";
    }

    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(25) };

    /// <summary>微信授权 code 换登录 token 与 openid。code 一次性、约 5 分钟有效，必须放 JSON body。</summary>
    public async Task<GuizhouGasLoginResult> ExchangeCodeAsync(string code, CancellationToken ct = default)
    {
        var root = await SendAsync(HttpMethod.Post, "user/token/authLoginUser", new Dictionary<string, object?>
        {
            ["code"] = code,
            ["clientId"] = ClientId,
            ["tenantId"] = TenantId,
            ["tenantCode"] = TenantCode,
            ["thirdPlatform"] = 1,
        }, null, ct).ConfigureAwait(false);

        var outerCode = JsonAccess.Number(JsonAccess.Get(root, "code"));
        if (outerCode is not null && Math.Abs(outerCode.Value) > 0.001)
        {
            var message = PickText(root, "msg", "message");
            throw new UtilityAuthException("微信授权失败："
                + (message.Length > 0 ? message : $"code={outerCode.Value:0}") + "，请重新打开授权链接");
        }

        var data = DataOf(root);
        if (data.ValueKind != JsonValueKind.Object)
            throw new UtilityAuthException("微信授权失败：未返回登录数据，请重新授权");

        JsonElement? authPayload = null;
        if (JsonAccess.Get(data, "authData") is { ValueKind: JsonValueKind.Object } authData)
        {
            var authCode = JsonAccess.Number(JsonAccess.Get(authData, "code"));
            if (authCode is not null && Math.Abs(authCode.Value) > 0.001)
            {
                var authMessage = PickText(authData, "msg", "message");
                throw new UtilityAuthException("微信授权失败："
                    + (authMessage.Length > 0 ? authMessage : $"code={authCode.Value:0}") + "，请重新授权");
            }
            authPayload = JsonAccess.Get(authData, "data");
        }

        var token = PickText(data, "token");
        var openid = PickText(authPayload, "openid");
        if (openid.Length == 0) openid = PickText(data, "openid");
        if (openid.Length == 0) openid = PickText(JsonAccess.Get(data, "authData"), "openid");
        if (token.Length == 0 || openid.Length == 0)
            throw new UtilityAuthException("微信授权失败：未返回登录令牌或用户标识，请重新授权");

        var nick = PickText(authPayload, "wxNickName", "nickName", "nickname");
        if (nick.Length == 0) nick = PickText(data, "wxNickName", "nickName", "nickname");
        var tenantId = PickText(data, "tenantId");
        var tenantCode = PickText(data, "tenantCode");
        return new GuizhouGasLoginResult(
            token,
            openid,
            tenantId.Length > 0 ? tenantId : TenantId,
            tenantCode.Length > 0 ? tenantCode : TenantCode,
            nick);
    }

    /// <summary>该微信用户（openid）下已绑定的燃气户号。</summary>
    public async Task<IReadOnlyList<GuizhouGasBoundAccount>> QueryBoundAccountsAsync(string token, string openid,
        CancellationToken ct = default)
    {
        var path = "user/userucuser/list?ucUserId=" + Uri.EscapeDataString(openid) + "&state=1";
        var root = await SendAsync(HttpMethod.Get, path, null, token, ct).ConfigureAwait(false);
        EnsureSuccess(root);

        var result = new List<GuizhouGasBoundAccount>();
        foreach (var row in RowsOf(root))
        {
            var accountNo = PickText(row, "gasUserNumber", "userNumber", "acctId");
            if (accountNo.Length == 0) continue;
            result.Add(new GuizhouGasBoundAccount(
                accountNo,
                PickText(row, "userName"),
                PickText(row, "gasAddress", "address"),
                PickText(row, "gasMeterNumber", "badgeNbr"),
                PickText(row, "cisDivision"),
                PickText(row, "defaultFlag")));
        }
        return result;
    }

    /// <summary>账户余额（opayAmt）与应缴金额（cmTotalAmt）。</summary>
    public async Task<JsonElement> QueryOpayAmtAsync(string token, string acctId, CancellationToken ct = default)
    {
        var path = "user/customerbilling/getOpayAmt?acctId=" + Uri.EscapeDataString(acctId);
        var root = await SendAsync(HttpMethod.Get, path, null, token, ct).ConfigureAwait(false);
        EnsureSuccess(root);
        return DataOf(root).ValueKind == JsonValueKind.Undefined ? default : DataOf(root).Clone();
    }

    /// <summary>日期区间内的月账单（含阶梯明细与表读数）。</summary>
    public async Task<JsonElement> QueryBillListAsync(string token, string acctId, DateOnly start, DateOnly end,
        CancellationToken ct = default)
    {
        var path = "user/customerbilling/getBillList"
                   + "?dateStart=" + start.ToString("yyyyMMdd", CultureInfo.InvariantCulture)
                   + "&dateEnd=" + end.ToString("yyyyMMdd", CultureInfo.InvariantCulture)
                   + "&acctId=" + Uri.EscapeDataString(acctId);
        var root = await SendAsync(HttpMethod.Get, path, null, token, ct).ConfigureAwait(false);
        EnsureSuccess(root);
        return DataOf(root).ValueKind == JsonValueKind.Undefined ? default : DataOf(root).Clone();
    }

    /// <summary>日期区间（yyyy-MM）内的缴费订单，自动翻页。</summary>
    public async Task<IReadOnlyList<JsonElement>> QueryPaymentsAsync(string token, string acctId,
        string startCreateDate, string endCreateDate, CancellationToken ct = default)
    {
        const int pageSize = 50;
        var all = new List<JsonElement>();
        for (var page = 1; page <= 10; page++)
        {
            var root = await SendAsync(HttpMethod.Post, "api/cloudPayment/orderList", new Dictionary<string, object?>
            {
                ["page"] = page,
                ["limit"] = pageSize,
                ["gasUserNumber"] = acctId,
                ["startCreateDate"] = startCreateDate,
                ["endCreateDate"] = endCreateDate,
                ["cmPayId"] = "",
                ["payStatus"] = 1,
            }, token, ct).ConfigureAwait(false);
            EnsureSuccess(root);
            var rows = RowsOf(root);
            if (rows.Count == 0) break;
            all.AddRange(rows);
            if (rows.Count < pageSize) break;
        }
        return all;
    }

    // ---------- 传输 ----------

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, string? token,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, _baseUrl + path.TrimStart('/'));
        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, SerializeOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        request.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.TryAddWithoutValidation("Origin", Origin);
        request.Headers.TryAddWithoutValidation("Referer", Origin + "/hallapp/");
        request.Headers.TryAddWithoutValidation("tenantId", TenantId);
        request.Headers.TryAddWithoutValidation("tenantCode", TenantCode);
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.TryAddWithoutValidation("token", token);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            throw new UtilityTransientException("贵州燃气接口网络请求失败：" + ex.Message, ex);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (status is 401 or 403) throw new UtilityAuthException($"贵州燃气登录已过期（HTTP {status}），请重新授权");
            if (status == 429 || status >= 500) throw new UtilityTransientException($"贵州燃气接口暂时不可用（HTTP {status}）");
            if (!response.IsSuccessStatusCode) throw new UtilitySchemaException($"贵州燃气接口返回异常（HTTP {status}）");

            string text;
            try
            {
                text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
            {
                throw new UtilityTransientException("贵州燃气接口响应读取失败：" + ex.Message, ex);
            }

            try
            {
                using var doc = JsonDocument.Parse(text);
                return doc.RootElement.Clone();
            }
            catch (JsonException ex)
            {
                throw new UtilitySchemaException("贵州燃气接口返回的不是有效 JSON", ex);
            }
        }
    }

    /// <summary>业务状态码：0 成功；401/403 视为登录失效；其余按结构异常处理并带上官方提示文字。</summary>
    private static void EnsureSuccess(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new UtilitySchemaException("贵州燃气接口返回结构异常");
        var code = JsonAccess.Number(JsonAccess.Get(root, "code"));
        if (code is null)
            throw new UtilitySchemaException("贵州燃气接口返回缺少状态码");
        if (Math.Abs(code.Value) < 0.001) return;

        var message = PickText(root, "msg", "message");
        if (code.Value is 401 or 403)
            throw new UtilityAuthException(message.Length > 0 ? $"贵州燃气登录已过期：{message}" : "贵州燃气登录已过期，请重新授权");
        throw new UtilitySchemaException(message.Length > 0
            ? $"贵州燃气接口返回错误：{message}"
            : $"贵州燃气接口返回错误（code={code.Value:0}）");
    }

    private static JsonElement DataOf(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) ? data : default;

    private static IReadOnlyList<JsonElement> RowsOf(JsonElement root)
    {
        static IReadOnlyList<JsonElement> From(JsonElement node)
        {
            if (node.ValueKind == JsonValueKind.Array)
            {
                var list = new List<JsonElement>(node.GetArrayLength());
                foreach (var item in node.EnumerateArray()) list.Add(item.Clone());
                return list;
            }
            if (node.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in new[] { "rows", "list", "records" })
                {
                    if (!node.TryGetProperty(key, out var array) || array.ValueKind != JsonValueKind.Array) continue;
                    var list = new List<JsonElement>(array.GetArrayLength());
                    foreach (var item in array.EnumerateArray()) list.Add(item.Clone());
                    return list;
                }
            }
            return Array.Empty<JsonElement>();
        }

        if (root.ValueKind != JsonValueKind.Object) return Array.Empty<JsonElement>();
        if (root.TryGetProperty("rows", out var topRows) && topRows.ValueKind == JsonValueKind.Array)
            return From(topRows);
        return DataOf(root) is { ValueKind: JsonValueKind.Object or JsonValueKind.Array } data
            ? From(data)
            : Array.Empty<JsonElement>();
    }

    private static string PickText(JsonElement? node, params string[] names)
    {
        if (node is not { ValueKind: JsonValueKind.Object } obj) return "";
        foreach (var name in names)
        {
            var text = JsonAccess.Text(JsonAccess.Get(obj, name));
            if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
        }
        return "";
    }
}

/// <summary>
/// 贵州燃气适配器：微信授权（回跳链接取 code / 导入会话）→ 绑定户号 → 余额应缴、近 12 期月账单（含阶梯与表读数）、缴费记录。
/// 只读取官方接口返回的字段：没有到期日、没有逐日用量就保持 null，不推算。
/// </summary>
public sealed class GuizhouGasUtilityProvider : IUtilityProvider, IUtilityBillHistoryProvider
{
    public const string ProviderId = "guizhou-gas";
    public const string ProtocolFamily = "shulian-wx-h5";
    /// <summary>授权后微信回跳的落地页：站点根路径是纯文本 404，不会消费 code，用户复制地址栏链接即可。</summary>
    public const string OAuthLandingUrl = "https://bc.shulianhuiyun.com/";
    private const string OAuthAppId = "wx877c386296287c65";
    private const string OAuthAuthorizeEndpoint = "https://open.weixin.qq.com/connect/oauth2/authorize";
    private const string WxAuthRedirect = "https://bc.shulianhuiyun.com/portal/wxauth";

    private static readonly Regex TierRegex = new("([一二三])阶梯", RegexOptions.Compiled);
    private static readonly Regex PriceRegex = new(@"￥\s*([0-9]+(?:\.[0-9]+)?)", RegexOptions.Compiled);

    private readonly GuizhouGasApiClient _client;
    private readonly Func<DateTimeOffset> _clock;

    public ProviderDescriptor Descriptor { get; } = new(
        ProviderId,
        "贵州燃气",
        ProtocolFamily,
        new[] { UtilityKind.Gas },
        new[] { "52", "贵州" },
        new[] { UtilityAuthMode.SessionImport, UtilityAuthMode.QrScan },
        ProviderCapability.Balance | ProviderCapability.Arrears | ProviderCapability.Bills
            | ProviderCapability.PaymentHistory | ProviderCapability.MeterReading,
        ProviderTier.BuiltIn,
        "1.0");

    public GuizhouGasUtilityProvider(HttpClient? http = null, Func<DateTimeOffset>? clock = null, string? baseUrl = null)
    {
        _client = new GuizhouGasApiClient(http, baseUrl);
        _clock = clock ?? (() => DateTimeOffset.Now);
    }

    /// <summary>
    /// 微信网页授权链接：open.weixin.qq.com 授权后 302 到 /portal/wxauth，再盲跳回 from 并原样拼上 ?code=。
    /// from 用站点根路径当落地页，不消费 code，方便用户复制跳转后的链接粘回来。
    /// </summary>
    public static string BuildAuthorizeUrl(string? from = null)
    {
        var landing = string.IsNullOrWhiteSpace(from) ? OAuthLandingUrl : from.Trim();
        var redirect = $"{WxAuthRedirect}?from={Uri.EscapeDataString(landing)}";
        return $"{OAuthAuthorizeEndpoint}?appid={OAuthAppId}"
               + $"&redirect_uri={Uri.EscapeDataString(redirect)}"
               + "&response_type=code&scope=snsapi_userinfo&state=STATE#wechat_redirect";
    }

    /// <summary>从用户粘贴的跳转链接（或裸授权码）里取出微信 code。</summary>
    public static bool TryExtractAuthCode(string? text, out string code)
    {
        code = "";
        var raw = (text ?? "").Trim().Trim('"', '\'', '“', '”', ' ');
        if (raw.Length == 0) return false;

        if (raw.Contains("://", StringComparison.Ordinal) || raw.Contains("code=", StringComparison.Ordinal))
        {
            string? extracted = null;
            if (Uri.TryCreate(raw, UriKind.Absolute, out var uri))
                extracted = QueryValue(uri.Query, "code");
            if (string.IsNullOrEmpty(extracted))
            {
                var index = raw.IndexOf("code=", StringComparison.Ordinal);
                if (index >= 0)
                {
                    var rest = raw[(index + 5)..];
                    var end = rest.IndexOfAny(new[] { '&', '#', ' ', '\r', '\n' });
                    extracted = end >= 0 ? rest[..end] : rest;
                }
            }
            code = Uri.UnescapeDataString(extracted ?? "").Trim();
            return code.Length > 0;
        }

        // 裸授权码：微信 oauth code 是 16~64 位字母数字
        if (raw.Length is < 16 or > 64) return false;
        if (!raw.All(c => char.IsLetterOrDigit(c) || c is '_' or '-')) return false;
        code = raw;
        return true;
    }

    private static string? QueryValue(string query, string name)
    {
        if (string.IsNullOrEmpty(query)) return null;
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            var key = eq >= 0 ? part[..eq] : part;
            if (!string.Equals(Uri.UnescapeDataString(key), name, StringComparison.OrdinalIgnoreCase)) continue;
            return eq >= 0 ? part[(eq + 1)..] : "";
        }
        return null;
    }

    /// <summary>用授权回跳链接 / code 换一份可直接 DiscoverAccountsAsync 的会话。</summary>
    public async Task<ProviderSession> LoginWithAuthCodeAsync(string callbackOrCode, CancellationToken ct = default)
    {
        if (!TryExtractAuthCode(callbackOrCode, out var code))
            throw new UtilityAuthException("没识别到授权码，请粘贴微信授权后跳转页面的完整链接");
        var login = await _client.ExchangeCodeAsync(code, ct).ConfigureAwait(false);
        return BuildSession("", login);
    }

    public async Task<ProviderSession> ConnectAsync(string accountId, AuthInput input, CancellationToken ct = default)
    {
        if (input.Mode == UtilityAuthMode.SessionImport)
        {
            input.Fields.TryGetValue("token", out var token);
            input.Fields.TryGetValue("openid", out var openid);
            if (!string.IsNullOrWhiteSpace(token) && !string.IsNullOrWhiteSpace(openid))
            {
                input.Fields.TryGetValue("tenantId", out var tenantId);
                input.Fields.TryGetValue("tenantCode", out var tenantCode);
                var login = new GuizhouGasLoginResult(
                    token!.Trim(),
                    openid!.Trim(),
                    string.IsNullOrWhiteSpace(tenantId) ? GuizhouGasApiClient.TenantId : tenantId!.Trim(),
                    string.IsNullOrWhiteSpace(tenantCode) ? GuizhouGasApiClient.TenantCode : tenantCode!.Trim(),
                    "");
                return BuildSession(accountId, login);
            }

            input.Fields.TryGetValue("url", out var url);
            input.Fields.TryGetValue("code", out var code);
            var raw = !string.IsNullOrWhiteSpace(url) ? url : code;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                var session = await LoginWithAuthCodeAsync(raw!, ct).ConfigureAwait(false);
                return session with { AccountId = accountId };
            }
            throw new UtilityAuthException("缺少贵州燃气会话参数：token、openid");
        }

        if (input.Mode == UtilityAuthMode.QrScan)
        {
            input.Fields.TryGetValue("url", out var url);
            input.Fields.TryGetValue("code", out var code);
            var raw = !string.IsNullOrWhiteSpace(url) ? url : code;
            var session = await LoginWithAuthCodeAsync(raw ?? "", ct).ConfigureAwait(false);
            return session with { AccountId = accountId };
        }

        throw new UtilityAuthException("贵州燃气暂只支持微信授权登录或导入会话");
    }

    /// <summary>用已登录会话列出该微信用户下绑定的燃气户号（界面据此添加全部户号）。</summary>
    public async Task<IReadOnlyList<GuizhouGasBoundAccount>> DiscoverAccountsAsync(ProviderSession session,
        CancellationToken ct = default)
    {
        var (token, openid, _, _) = RequireCredentials(session);
        return await _client.QueryBoundAccountsAsync(token, openid, ct).ConfigureAwait(false);
    }

    public async Task<ProviderSnapshot> FetchAsync(UtilityAccount account, ProviderSession session,
        FetchScope scope, CancellationToken ct = default)
    {
        var (token, _, _, _) = RequireCredentials(session);
        var acctId = RequireAccountNo(account);
        var now = _clock();
        var today = DateOnly.FromDateTime(now.LocalDateTime);

        // 余额 / 应缴
        double? balance = null, arrears = null;
        var opayData = await _client.QueryOpayAmtAsync(token, acctId, ct).ConfigureAwait(false);
        if (opayData.ValueKind == JsonValueKind.Object)
        {
            balance = JsonAccess.Number(JsonAccess.Get(opayData, "opayAmt"));
            arrears = JsonAccess.Number(JsonAccess.Get(opayData, "cmTotalAmt"));
        }

        var infos = new List<GuizhouGasBillInfo>();
        if (scope.IncludeBills || scope.IncludeReadings)
        {
            var data = await _client.QueryBillListAsync(token, acctId, today.AddMonths(-13), today, ct)
                .ConfigureAwait(false);
            infos = ParseBills(data, account);
        }

        var payments = new List<UtilityPayment>();
        if (scope.IncludeBills)
        {
            var startMonth = now.AddYears(-2).ToString("yyyy-MM", CultureInfo.InvariantCulture);
            var endMonth = now.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            var rows = await _client.QueryPaymentsAsync(token, acctId, startMonth, endMonth, ct).ConfigureAwait(false);
            payments = ParsePayments(rows, account, infos);
        }

        var bills = infos.Select(i => i.Bill).ToList();
        var latest = infos.OrderByDescending(i => i.BillDate).ThenByDescending(i => i.Bill.Period, StringComparer.Ordinal)
            .FirstOrDefault();
        var latestPayment = payments.OrderByDescending(p => p.PaidOn).ThenBy(p => p.Id, StringComparer.Ordinal)
            .FirstOrDefault();

        var readings = new List<MeterReading>();
        if (scope.IncludeReadings)
        {
            foreach (var info in infos)
            {
                if (info.Usage is null && info.EndReading is null) continue;
                var atDate = info.CycleEnd ?? info.BillDate;
                var at = new DateTimeOffset(atDate.ToDateTime(TimeOnly.MinValue), now.Offset);
                if (info.Usage is { } usage)
                {
                    readings.Add(new MeterReading(account.AccountNo + ":month", at, Math.Round(usage, 2),
                        "m³", ReadingKind.Gas, ReadingAggregation.Total));
                }
                if (info.EndReading is { } endReading)
                {
                    readings.Add(new MeterReading(account.AccountNo + ":meter", at, Math.Round(endReading, 2),
                        "m³", ReadingKind.Gas, ReadingAggregation.TotalIncreasing));
                }
            }
        }

        // 今年用气量：把本自然年已出账月份的用气量相加（接口没有单独的年累计字段）
        var thisYear = now.LocalDateTime.Year;
        var yearUsages = infos.Where(i => i.BillDate.Year == thisYear && i.Usage is not null)
            .Select(i => i.Usage!.Value).ToList();
        double? yearUsage = yearUsages.Count > 0 ? Math.Round(yearUsages.Sum(), 2) : null;

        // 阶梯气价：取最近一期账单的阶梯分项（阶梯档位、单价、综合气价）
        ElectricityTariff? tariff = null;
        var priceParts = new List<string>();
        if (latest is not null && latest.Tiers.Count > 0)
        {
            var used = latest.Tiers.Where(t => t.Quantity > 0).OrderBy(t => t.Tier).ToList();
            var top = used.Count > 0 ? used[^1] : latest.Tiers.OrderBy(t => t.Tier).First();
            double? unitPrice = top.UnitPrice;
            if (unitPrice is null)
                unitPrice = latest.Tiers.OrderBy(t => t.Tier).Select(t => t.UnitPrice).FirstOrDefault(p => p is not null);
            double? average = latest.Usage is > 0
                ? Math.Round(latest.Bill.Amount / latest.Usage.Value, 4)
                : null;
            tariff = new ElectricityTariff(
                used.Count > 0 ? used[^1].Tier : 1,
                unitPrice,
                null,
                average);
            foreach (var tier in latest.Tiers.OrderBy(t => t.Tier))
            {
                if (tier.UnitPrice is { } price)
                    priceParts.Add(price.ToString("0.##", CultureInfo.InvariantCulture));
            }
        }

        var noteParts = new List<string> { "贵州燃气微信服务大厅" };
        if (priceParts.Count > 0) noteParts.Add("阶梯气价 " + string.Join(" / ", priceParts) + " 元/m³");

        return new ProviderSnapshot(
            account.Id,
            ProviderId,
            now,
            balance,
            arrears,
            latest?.Bill.Amount,
            DueDate: null,
            LastPaymentDate: latestPayment?.PaidOn,
            LastPaymentAmount: latestPayment?.Amount,
            readings,
            bills,
            payments,
            string.Join(" · ", noteParts),
            DailyUsages: null,
            CurrentBillPeriod: latest?.Bill.Period,
            Tariff: tariff,
            YearUsageKwh: yearUsage);
    }

    /// <summary>账单翻月跨到本地还没缓存的年份时，按年补拉该年逐月账单与缴费记录。</summary>
    public async Task<UtilityBillYear> FetchBillYearAsync(UtilityAccount account, ProviderSession session,
        int year, CancellationToken ct = default)
    {
        var (token, _, _, _) = RequireCredentials(session);
        var acctId = RequireAccountNo(account);
        var start = new DateOnly(year, 1, 1);
        var end = new DateOnly(year, 12, 31);
        var data = await _client.QueryBillListAsync(token, acctId, start, end, ct).ConfigureAwait(false);
        var infos = ParseBills(data, account);
        var rows = await _client.QueryPaymentsAsync(token, acctId,
            year.ToString("0000", CultureInfo.InvariantCulture) + "-01",
            year.ToString("0000", CultureInfo.InvariantCulture) + "-12", ct).ConfigureAwait(false);
        var payments = ParsePayments(rows, account, infos);

        return new UtilityBillYear(
            infos.Where(i => i.BillDate.Year == year).Select(i => i.Bill).ToList(),
            payments);
    }

    // ---------- 解析 ----------

    private static List<GuizhouGasBillInfo> ParseBills(JsonElement data, UtilityAccount account)
    {
        var result = new List<GuizhouGasBillInfo>();
        if (data.ValueKind != JsonValueKind.Object) return result;

        var bsegNode = JsonAccess.Get(data, "bsegList");
        IEnumerable<JsonElement> rows;
        if (bsegNode is { ValueKind: JsonValueKind.Object } bsegList
            && JsonAccess.Get(bsegList, "bseg") is { ValueKind: JsonValueKind.Array } bsegArray)
            rows = bsegArray.EnumerateArray();
        else if (bsegNode is { ValueKind: JsonValueKind.Array } bsegArray2)
            rows = bsegArray2.EnumerateArray();
        else
            return result;

        var byPeriod = new Dictionary<string, GuizhouGasBillInfo>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var billDate = JsonAccess.Date(JsonAccess.Get(row, "billDttm"))
                           ?? JsonAccess.Date(JsonAccess.Get(row, "endDate"));
            if (billDate is null) continue;
            var amount = JsonAccess.Number(JsonAccess.Get(row, "bsegAmt"));
            if (amount is null) continue;

            var period = billDate.Value.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            DateOnly? cycleStart = JsonAccess.Date(JsonAccess.Get(row, "startDate"));
            DateOnly? cycleEnd = JsonAccess.Date(JsonAccess.Get(row, "endDate"));

            double? usage = null, startReading = null, endReading = null;
            if (JsonAccess.Get(row, "mtrList") is { ValueKind: JsonValueKind.Array } meters
                && meters.GetArrayLength() > 0)
            {
                var meter = meters[0];
                usage = JsonAccess.Number(JsonAccess.Get(meter, "bsegQty"));
                startReading = JsonAccess.Number(JsonAccess.Get(meter, "startBsegReading"));
                endReading = JsonAccess.Number(JsonAccess.Get(meter, "endBsegReading"));
                cycleStart ??= JsonAccess.Date(JsonAccess.Get(meter, "startBsegDt"));
                cycleEnd ??= JsonAccess.Date(JsonAccess.Get(meter, "endBsegDt"));
            }

            var tiers = ParseTierLines(row, out var lineQtySum);
            usage ??= lineQtySum;

            var payoff = PickText(row, "payoffFlg", "payoffFlag");
            var state = PickText(row, "state");
            var stateUnpaid = string.Equals(state, "N", StringComparison.OrdinalIgnoreCase);
            var isPaid = !stateUnpaid
                         && (string.Equals(payoff, "Y", StringComparison.OrdinalIgnoreCase)
                             || (payoff.Length == 0 && string.Equals(state, "Y", StringComparison.OrdinalIgnoreCase)));

            var noteParts = new List<string>();
            if (usage is { } used) noteParts.Add($"用气 {used:0.##} m³");
            if (cycleStart is { } cs && cycleEnd is { } ce) noteParts.Add($"{cs:MM-dd}~{ce:MM-dd}");
            if (startReading is { } sr && endReading is { } er) noteParts.Add($"表 {sr:0.##}→{er:0.##}");

            var bill = new UtilityBill(
                $"{account.Id}:{period}",
                account.Id,
                period,
                Math.Round(amount.Value, 2),
                null,
                isPaid,
                null,
                null,
                null,
                noteParts.Count > 0 ? string.Join(" · ", noteParts) : null);

            var info = new GuizhouGasBillInfo(bill, billDate.Value, usage, startReading, endReading,
                cycleStart, cycleEnd, tiers);

            if (byPeriod.TryGetValue(period, out var existing) && existing.BillDate > billDate.Value) continue;
            byPeriod[period] = info;
        }

        return byPeriod.Values
            .OrderByDescending(i => i.BillDate)
            .ToList();
    }

    /// <summary>
    /// 从 linesList 解析三档阶梯气费：只取当前账期行（lineSeq 10/11/12），没有当前行再退回任意带「阶梯」的行；
    /// 历史行（lineSeq 19/20/21）不参与，避免把旧气价当现价。
    /// </summary>
    private static List<GuizhouGasTier> ParseTierLines(JsonElement billRow, out double? qtySum)
    {
        qtySum = null;
        if (JsonAccess.Get(billRow, "linesList") is not { ValueKind: JsonValueKind.Array } lines)
            return new List<GuizhouGasTier>();

        var candidates = new List<TierCandidate>();
        foreach (var line in lines.EnumerateArray())
        {
            var des = PickText(line, "lineDes", "lineDescr", "lineDesc");
            if (des.Length == 0) continue;
            var match = TierRegex.Match(des);
            if (!match.Success) continue;
            var tier = match.Groups[1].Value switch { "一" => 1, "二" => 2, "三" => 3, _ => 0 };
            if (tier == 0) continue;

            var lineSeq = PickText(line, "lineSeq");
            var isCurrent = lineSeq is "10" or "11" or "12";
            var qty = JsonAccess.Number(JsonAccess.Get(line, "lineQty"));
            var amt = JsonAccess.Number(JsonAccess.Get(line, "lineAmt"));
            double? unitPrice = null;
            var priceMatch = PriceRegex.Match(des);
            if (priceMatch.Success
                && double.TryParse(priceMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture,
                    out var parsedPrice))
            {
                unitPrice = parsedPrice;
            }
            else if (qty is > 0 && amt is { } lineAmount)
            {
                unitPrice = Math.Round(lineAmount / qty.Value, 4);
            }

            candidates.Add(new TierCandidate(tier, unitPrice, qty ?? 0, isCurrent, candidates.Count));
        }

        if (candidates.Count == 0) return new List<GuizhouGasTier>();
        var hasCurrent = candidates.Any(c => c.IsCurrent);
        var selected = hasCurrent ? candidates.Where(c => c.IsCurrent).ToList() : candidates;

        var byTier = new Dictionary<int, GuizhouGasTier>();
        var totalQty = 0d;
        foreach (var candidate in selected.OrderBy(c => c.Order))
        {
            totalQty += candidate.Qty;
            if (!byTier.ContainsKey(candidate.Tier))
                byTier[candidate.Tier] = new GuizhouGasTier(candidate.Tier, candidate.UnitPrice, candidate.Qty);
        }
        qtySum = totalQty > 0 ? Math.Round(totalQty, 2) : null;
        return byTier.Values.OrderBy(t => t.Tier).ToList();
    }

    private static List<UtilityPayment> ParsePayments(IReadOnlyList<JsonElement> rows, UtilityAccount account,
        IReadOnlyList<GuizhouGasBillInfo> bills)
    {
        var payments = new Dictionary<string, UtilityPayment>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var paidOn = JsonAccess.Date(JsonAccess.Get(row, "payTime"))
                         ?? JsonAccess.Date(JsonAccess.Get(row, "createDate"));
            if (paidOn is null) continue;

            double? amount = JsonAccess.Number(JsonAccess.Get(row, "amountYuan"));
            if (amount is null && JsonAccess.Number(JsonAccess.Get(row, "amount")) is { } cents)
                amount = cents / 100d;
            if (amount is null) continue;

            var serial = PickText(row, "tradeNumber", "masterOrder", "id");
            if (serial.Length == 0)
                serial = paidOn.Value.ToString("yyyyMMdd", CultureInfo.InvariantCulture)
                         + "-" + amount.Value.ToString("0.00", CultureInfo.InvariantCulture);
            var id = $"{account.Id}:pay:{serial}";
            if (payments.ContainsKey(id)) continue;

            var channel = JsonAccess.Number(JsonAccess.Get(row, "paymentChannel"));
            string? method = channel is 3 ? "微信缴费" : null;
            var period = MatchBillPeriod(paidOn.Value, amount.Value, bills);
            payments[id] = new UtilityPayment(id, account.Id, paidOn.Value, Math.Round(amount.Value, 2),
                period, method);
        }
        return payments.Values
            .OrderByDescending(p => p.PaidOn)
            .ThenBy(p => p.Id, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>缴费单不带账期：在已缴账单里找金额一致、缴费日期在出账日之后 70 天内的最近一期。</summary>
    private static string? MatchBillPeriod(DateOnly paidOn, double amount, IReadOnlyList<GuizhouGasBillInfo> bills)
    {
        GuizhouGasBillInfo? best = null;
        foreach (var bill in bills)
        {
            if (!bill.Bill.IsPaid) continue;
            if (Math.Abs(bill.Bill.Amount - amount) > 0.005) continue;
            var days = paidOn.DayNumber - bill.BillDate.DayNumber;
            if (days < 0 || days > 70) continue;
            if (best is null || bill.BillDate > best.BillDate) best = bill;
        }
        return best?.Bill.Period;
    }

    private ProviderSession BuildSession(string accountId, GuizhouGasLoginResult login)
    {
        var now = _clock();
        var credentials = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["token"] = login.Token,
            ["openid"] = login.OpenId,
            ["tenantId"] = string.IsNullOrWhiteSpace(login.TenantId) ? GuizhouGasApiClient.TenantId : login.TenantId,
            ["tenantCode"] = string.IsNullOrWhiteSpace(login.TenantCode) ? GuizhouGasApiClient.TenantCode : login.TenantCode,
        };
        if (login.NickName.Length > 0) credentials["nick"] = login.NickName;
        // 官方登录响应没有返回过期时间，保持 null，等接口 401 再提示重新授权
        return new ProviderSession(accountId, ProviderId, UtilityAuthState.Valid, credentials, now, null);
    }

    private static (string Token, string OpenId, string TenantId, string TenantCode) RequireCredentials(
        ProviderSession session)
    {
        session.Credentials.TryGetValue("token", out var token);
        session.Credentials.TryGetValue("openid", out var openid);
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(openid))
            throw new UtilityAuthException("贵州燃气会话缺少参数，请重新授权");
        session.Credentials.TryGetValue("tenantId", out var tenantId);
        session.Credentials.TryGetValue("tenantCode", out var tenantCode);
        return (
            token!,
            openid!,
            string.IsNullOrWhiteSpace(tenantId) ? GuizhouGasApiClient.TenantId : tenantId!,
            string.IsNullOrWhiteSpace(tenantCode) ? GuizhouGasApiClient.TenantCode : tenantCode!);
    }

    private static string RequireAccountNo(UtilityAccount account)
    {
        var number = (account.AccountNo ?? "").Trim();
        if (number.Length == 0) throw new UtilityAuthException("贵州燃气户号为空，请重新绑定户号");
        return number;
    }

    private static string PickText(JsonElement? node, params string[] names)
    {
        if (node is not { ValueKind: JsonValueKind.Object } obj) return "";
        foreach (var name in names)
        {
            var text = JsonAccess.Text(JsonAccess.Get(obj, name));
            if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
        }
        return "";
    }

    private sealed record TierCandidate(int Tier, double? UnitPrice, double Qty, bool IsCurrent, int Order);

    private sealed record GuizhouGasTier(int Tier, double? UnitPrice, double Quantity);

    private sealed record GuizhouGasBillInfo(
        UtilityBill Bill,
        DateOnly BillDate,
        double? Usage,
        double? StartReading,
        double? EndReading,
        DateOnly? CycleStart,
        DateOnly? CycleEnd,
        IReadOnlyList<GuizhouGasTier> Tiers);
}