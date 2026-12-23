// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services.Utilities;

/// <summary>南网在线账号下绑定的一个缴费号（登录后由官方接口返回）。</summary>
public sealed record CsgBoundAccount(
    string AccountNumber,
    string AreaCode,
    string CustomerId,
    string Address,
    string UserName);

/// <summary>
/// 南网在线 App 接口用到的两层加密：
/// 登录参数整体走 AES-128-CBC（零填充，固定 key/iv），密码字段再套 RSA PKCS#1 v1.5。
/// 两个固定值来自公开的社区抓包实现（95598.csg.cn 前端 JS），站点改版可能需要更新。
/// </summary>
public static class CsgCrypto
{
    private const string ParamKey = "cOdHFNHUNkZrjNaN";
    private const string ParamIv = "oMChoRLZnTivcQyR";
    private const string CredentialPublicKey =
        "MIGfMA0GCSqGSIb3DQEBAQUAA4GNADCBiQKBgQD1RJE6GBKJlFQvTU6g0ws9R" +
        "+qXFccKl4i1Rf4KVR8Rh3XtlBtvBxEyTxnVT294RVvYz6THzHGQwREnlgdkjZyGBf7tmV2CgwaHF+ttvupuzOmRVQ" +
        "/difIJtXKM+SM0aCOqBk0fFaLiHrZlZS4qI2/rBQN8VBoVKfGinVMM+USswwIDAQAB";

    /// <summary>登录参数：紧凑 JSON 的 UTF-8 字节按 16 字节零填充 → AES-CBC → Base64。</summary>
    public static string EncryptParams(string json)
    {
        var plain = Encoding.UTF8.GetBytes(json);
        var pad = 16 - plain.Length % 16;
        var padded = new byte[plain.Length + pad];
        Buffer.BlockCopy(plain, 0, padded, 0, plain.Length);

        using var aes = Aes.Create();
        aes.KeySize = 128;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        aes.Key = Encoding.UTF8.GetBytes(ParamKey);
        aes.IV = Encoding.UTF8.GetBytes(ParamIv);
        using var encryptor = aes.CreateEncryptor();
        return Convert.ToBase64String(encryptor.TransformFinalBlock(padded, 0, padded.Length));
    }

    /// <summary>新版接口响应里的 data 同样是 Base64 的 AES-CBC 密文，解出来去掉尾部零填充。</summary>
    public static string DecryptParams(string base64)
    {
        var raw = Convert.FromBase64String(base64);
        using var aes = Aes.Create();
        aes.KeySize = 128;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        aes.Key = Encoding.UTF8.GetBytes(ParamKey);
        aes.IV = Encoding.UTF8.GetBytes(ParamIv);
        using var decryptor = aes.CreateDecryptor();
        var plain = decryptor.TransformFinalBlock(raw, 0, raw.Length);
        return Encoding.UTF8.GetString(plain).TrimEnd('\0');
    }

    /// <summary>密码字段：RSA 公钥 PKCS#1 v1.5 填充加密后 Base64。</summary>
    public static string EncryptCredential(string password)
    {
        using var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(CredentialPublicKey), out _);
        var encrypted = rsa.Encrypt(Encoding.UTF8.GetBytes(password), RSAEncryptionPadding.Pkcs1);
        return Convert.ToBase64String(encrypted);
    }
}

/// <summary>
/// 南网在线（95598.csg.cn，App 接口 ucs/ma/zt/）的只读客户端。
/// 只做登录、绑定户号与电费查询，不包含任何缴费 / 写操作。
/// </summary>
public sealed class CsgApiClient
{
    public const string DefaultBaseUrl = "https://95598.csg.cn/ucs/ma/zt/";
    private const string AreaCodeFallback = "030000";
    private const string UserAgent =
        "Mozilla/5.0 (iPhone; CPU iPhone OS 16_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko)";

    private readonly HttpClient _http;
    private readonly string _baseUrl;

    public CsgApiClient(HttpClient? http = null, string? baseUrl = null)
    {
        _http = http ?? SharedHttp;
        _baseUrl = (baseUrl ?? DefaultBaseUrl).TrimEnd('/') + "/";
    }

    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(25) };

    public async Task SendSmsAsync(string phone, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["areaCode"] = AreaCodeFallback,
            ["phoneNumber"] = phone,
            ["vcType"] = "1",
            ["msgType"] = "1",
        };
        await PostAsync("center/sendMsg", body, null, null, needCrypto: false, ct).ConfigureAwait(false);
    }

    /// <summary>短信验证码登录，返回 x-auth-token。</summary>
    public async Task<string> LoginWithSmsAsync(string phone, string smsCode, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["areaCode"] = AreaCodeFallback,
            ["acctId"] = phone,
            ["logonChan"] = "4",
            ["credType"] = "11",
            ["code"] = smsCode,
        };

        var (root, headers) = await SendAsync("center/login", body, null, null, needCrypto: true, ct)
            .ConfigureAwait(false);
        var token = FirstHeader(headers, "x-auth-token");
        if (string.IsNullOrWhiteSpace(token))
            throw new UtilityAuthException(ErrorMessage(root) ?? "南网登录未返回令牌，请检查验证码");

        EnsureSuccess(root);
        return token!;
    }

    /// <summary>用登录令牌换客户编号（后续请求头的 custNumber）。</summary>
    public async Task<string> GetCustomerNumberAsync(string authToken, CancellationToken ct = default)
    {
        var root = await PostAsync("user/getUserInfo", null, authToken, null, needCrypto: false, ct)
            .ConfigureAwait(false);
        var data = DataOf(root);
        var cust = JsonAccess.Text(JsonAccess.Get(data, "custNumber"));
        if (string.IsNullOrWhiteSpace(cust))
            throw new UtilityAuthException("南网登录态无效：拿不到客户编号，请重新授权");
        return cust!;
    }

    /// <summary>该登录账号下绑定的全部缴费号。</summary>
    public async Task<IReadOnlyList<CsgBoundAccount>> QueryBoundAccountsAsync(string authToken,
        string custNumber, CancellationToken ct = default)
    {
        var root = await PostAsync("eleCustNumber/queryBindEleUsers",
            new Dictionary<string, object?>(), authToken, custNumber, needCrypto: false, ct)
            .ConfigureAwait(false);
        var data = DataOf(root);

        IEnumerable<JsonElement> rows;
        if (data.ValueKind == JsonValueKind.Array) rows = data.EnumerateArray();
        else if (JsonAccess.Get(data, "list") is { ValueKind: JsonValueKind.Array } list) rows = list.EnumerateArray();
        else rows = Array.Empty<JsonElement>();

        var result = new List<CsgBoundAccount>();
        foreach (var row in rows)
        {
            var accountNo = Text(row, "eleCustNumber", "eleCustNo", "accountNumber");
            var customerId = Text(row, "bindingId", "eleCustId", "customerId");
            if (accountNo.Length == 0 && customerId.Length == 0) continue;
            if (accountNo.Length == 0) accountNo = customerId;
            if (customerId.Length == 0) customerId = accountNo;
            result.Add(new CsgBoundAccount(
                accountNo,
                Text(row, "areaCode"),
                customerId,
                Text(row, "eleAddress", "address"),
                Text(row, "userName", "consName")));
        }
        return result;
    }

    public async Task<JsonElement> QuerySurplusAsync(string authToken, string custNumber,
        string areaCode, string eleCustId, CancellationToken ct = default)
    {
        var root = await PostAsync("charge/queryUserAccountNumberSurplus", new Dictionary<string, object?>
        {
            ["areaCode"] = areaCode,
            ["eleCustId"] = eleCustId,
        }, authToken, custNumber, needCrypto: false, ct).ConfigureAwait(false);
        return DataOf(root).Clone();
    }

    public async Task<JsonElement> QueryMeteringPointAsync(string authToken, string custNumber,
        string areaCode, string eleCustId, CancellationToken ct = default)
    {
        var root = await PostAsync("charge/queryMeteringPoint", new Dictionary<string, object?>
        {
            ["areaCode"] = areaCode,
            ["eleCustNumberList"] = new[] { new Dictionary<string, object?> { ["eleCustId"] = eleCustId, ["areaCode"] = areaCode } },
        }, authToken, custNumber, needCrypto: false, ct).ConfigureAwait(false);
        return DataOf(root).Clone();
    }

    /// <summary>昨日用电量（kWh），接口偶尔返回 null。</summary>
    public async Task<JsonElement> QueryYesterdayAsync(string authToken, string custNumber,
        string areaCode, string eleCustId, CancellationToken ct = default)
    {
        var root = await PostAsync("charge/queryDayElectricByMPointYesterday", new Dictionary<string, object?>
        {
            ["eleCustId"] = eleCustId,
            ["areaCode"] = areaCode,
        }, authToken, custNumber, needCrypto: false, ct).ConfigureAwait(false);
        return DataOf(root).Clone();
    }

    /// <summary>某月逐日用电量（含气温），走新版加密接口。</summary>
    public Task<JsonElement> QueryMonthDailyAsync(string authToken, string custNumber,
        string areaCode, string eleCustId, string yearMonth, string meteringPointId,
        CancellationToken ct = default)
        => QueryMonthDailyRawAsync("charge/queryDayElectricByMPoint", authToken, custNumber,
            areaCode, eleCustId, yearMonth, meteringPointId, ct);

    /// <summary>逐日用电接口原始调用：探针用来对比不同路径 / 参数组合，业务只走上面的固定路径。</summary>
    public async Task<JsonElement> QueryMonthDailyRawAsync(string path, string authToken, string custNumber,
        string areaCode, string eleCustId, string yearMonth, string meteringPointId,
        CancellationToken ct = default)
    {
        var root = await PostAsync(path, new Dictionary<string, object?>
        {
            ["areaCode"] = areaCode,
            ["eleCustId"] = eleCustId,
            ["yearMonth"] = yearMonth,
            ["meteringPointId"] = meteringPointId,
        }, authToken, custNumber, needCrypto: true, ct).ConfigureAwait(false);
        return DataOf(root).Clone();
    }

    /// <summary>某账单年度的缴费流水，走新版加密接口。</summary>
    public async Task<JsonElement> QueryPayRecordsAsync(string authToken, string custNumber,
        string areaCode, string eleCustId, string meteringPointId, int payYear,
        int pageNum = 1, int pageSize = 50, CancellationToken ct = default)
    {
        var root = await PostAsync("charge/queryPayRecord", new Dictionary<string, object?>
        {
            ["areaCode"] = areaCode,
            ["eleCustId"] = eleCustId,
            ["meteringPointId"] = meteringPointId,
            ["payYear"] = payYear.ToString(CultureInfo.InvariantCulture),
            ["pageNum"] = pageNum,
            ["pageSize"] = pageSize,
        }, authToken, custNumber, needCrypto: true, ct).ConfigureAwait(false);
        return DataOf(root).Clone();
    }

    /// <summary>某年度逐月电量与电费。</summary>
    public async Task<JsonElement> QueryYearBillAsync(string authToken, string custNumber,
        string areaCode, string eleCustId, int year, CancellationToken ct = default)
    {
        var root = await PostAsync("charge/getAnalyzeFeeDetails", new Dictionary<string, object?>
        {
            ["areaCode"] = areaCode,
            ["electricityBillYear"] = year,
            ["eleCustId"] = eleCustId,
            ["meteringPointId"] = null,
        }, authToken, custNumber, needCrypto: false, ct).ConfigureAwait(false);
        return DataOf(root).Clone();
    }

    /// <summary>年度阶梯档位信息（当前档位、本档剩余电量、各档区间与单价）。</summary>
    public async Task<JsonElement> QueryAnnualTierAsync(string authToken, string custNumber,
        string areaCode, string eleCustId, int year, CancellationToken ct = default)
    {
        var root = await PostAsync("charge/queryAnnualElectricityTierInfo", new Dictionary<string, object?>
        {
            ["areaCode"] = areaCode,
            ["electricityBillYear"] = year,
            ["eleCustId"] = eleCustId,
            ["meteringPointId"] = null,
        }, authToken, custNumber, needCrypto: false, ct).ConfigureAwait(false);
        return DataOf(root).Clone();
    }

    // ---------- 传输 ----------

    private async Task<JsonElement> PostAsync(string path, object? body, string? authToken,
        string? custNumber, bool needCrypto, CancellationToken ct)
    {
        var (root, _) = await SendAsync(path, body, authToken, custNumber, needCrypto, ct).ConfigureAwait(false);
        EnsureSuccess(root);
        return root;
    }

    private async Task<(JsonElement Root, System.Net.Http.Headers.HttpResponseHeaders Headers)> SendAsync(
        string path, object? body, string? authToken, string? custNumber, bool needCrypto,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _baseUrl + path);
        var json = body is null ? "{}" : Serialize(body);
        if (needCrypto)
        {
            // 新版接口把原始入参整体加密成 { param: AES(JSON) }，响应里的 data 也要用同一把钥匙解开。
            json = Serialize(new Dictionary<string, object?> { ["param"] = CsgCrypto.EncryptParams(json) });
        }
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        request.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,cn;q=0.9");
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.TryAddWithoutValidation("Origin", "file://");
        if (!string.IsNullOrWhiteSpace(authToken))
            request.Headers.TryAddWithoutValidation("x-auth-token", authToken);
        if (!string.IsNullOrWhiteSpace(custNumber))
            request.Headers.TryAddWithoutValidation("custNumber", custNumber);
        if (needCrypto) request.Headers.TryAddWithoutValidation("need-crypto", "true");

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
            throw new UtilityTransientException("南网接口网络请求失败：" + ex.Message, ex);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (status is 401 or 403) throw new UtilityAuthException($"南网登录态已失效（HTTP {status}）");
            if (status == 429 || status >= 500) throw new UtilityTransientException($"南网接口暂时不可用（HTTP {status}）");
            if (!response.IsSuccessStatusCode) throw new UtilitySchemaException($"南网接口返回异常（HTTP {status}）");

            string text;
            try
            {
                text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new UtilityTransientException("读取南网响应失败：" + ex.Message, ex);
            }

            var start = text.IndexOf('{');
            var end = text.LastIndexOf('}');
            if (start < 0 || end <= start)
                throw new UtilitySchemaException("南网接口返回的不是有效 JSON");
            try
            {
                using var document = JsonDocument.Parse(text[start..(end + 1)]);
                var root = document.RootElement.Clone();
                if (needCrypto) root = UnwrapCryptoData(root);
                return (root, response.Headers);
            }
            catch (JsonException ex)
            {
                throw new UtilitySchemaException("南网接口返回的 JSON 解析失败", ex);
            }
        }
    }

    private static JsonElement UnwrapCryptoData(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.String)
            return root;

        var cipher = data.GetString();
        if (string.IsNullOrWhiteSpace(cipher)) return root;
        try
        {
            var plain = CsgCrypto.DecryptParams(cipher);
            if (JsonNode.Parse(root.GetRawText()) is not JsonObject obj) return root;
            obj["data"] = JsonNode.Parse(plain);
            return JsonSerializer.SerializeToElement(obj);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or JsonException or ArgumentException)
        {
            return root;
        }
    }

    private const string StaNoLogin = "04";
    /// <summary>南网官方状态码：账号下还没有绑定任何用电户号（网页端 STA.NO_BINDS）。</summary>
    private const string StaNoBinds = "0500";
    private const string NoBindsMessage = "该账号还没有绑定用电户号，请先到南方电网官网（95598.csg.cn）登录后绑定户号（南网在线小程序里绑定可能不生效）后再试";

    private static void EnsureSuccess(JsonElement root)
    {
        var sta = JsonAccess.Text(JsonAccess.Get(root, "sta")) ?? "";
        if (sta == "00") return;
        var message = JsonAccess.Text(JsonAccess.Get(root, "message"));
        if (sta == StaNoLogin) throw new UtilityAuthException(message is { Length: > 0 } ? message : "南网登录态已失效，请重新登录");
        if (sta == StaNoBinds) throw new UtilityAuthException(NoBindsMessage);
        throw new UtilitySchemaException(FormatError(sta, message));
    }

    private static string? ErrorMessage(JsonElement root)
    {
        var sta = JsonAccess.Text(JsonAccess.Get(root, "sta")) ?? "";
        if (sta == "00") return null;
        var message = JsonAccess.Text(JsonAccess.Get(root, "message"));
        if (sta == StaNoBinds) return NoBindsMessage;
        return FormatError(sta, message);
    }

    /// <summary>官方给了文字原因就直接展示（如「验证码校验失败!」），没有才补状态码兜底。</summary>
    private static string FormatError(string sta, string? message)
        => string.IsNullOrWhiteSpace(message) ? $"南网接口返回错误（sta={sta}）：未知错误" : message.Trim();

    internal static JsonElement DataOf(JsonElement root)
    {
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data)
            ? data
            : default;
    }

    private static string Text(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var value)) continue;
            var text = JsonAccess.Text(value);
            if (!string.IsNullOrWhiteSpace(text)) return text!.Trim();
        }
        return "";
    }

    private static string? FirstHeader(System.Net.Http.Headers.HttpResponseHeaders headers, string name)
    {
        if (headers.TryGetValues(name, out var values)) return values.FirstOrDefault();
        foreach (var (key, value) in headers)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                return value.FirstOrDefault();
        }
        return null;
    }

    private static string Serialize(object value)
    {
        return JsonSerializer.Serialize(value, new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }
}

/// <summary>
/// 南方电网适配器：登录（短信验证码 / 导入会话）→ 绑定缴费号 → 余额欠费、昨日与当月逐日用量、年度逐月账单。
/// 只读取官方接口返回的字段：没有缴费流水的地方保持 null，不推算。
/// </summary>
public sealed class CsgUtilityProvider : IUtilityProvider, IUtilitySmsLogin, IUtilityDailyHistoryProvider
{
    public const string ProviderId = "csg-south";
    public const string ProtocolFamily = "csg-app";
    private static readonly TimeSpan SessionLife = TimeSpan.FromHours(72);

    private readonly CsgApiClient _client;
    private readonly Func<DateTimeOffset> _clock;

    public ProviderDescriptor Descriptor { get; } = new(
        ProviderId,
        "南方电网（南网在线）",
        ProtocolFamily,
        new[] { UtilityKind.Electricity },
        new[] { "44", "45", "46", "52", "53", "广东", "广西", "海南", "贵州", "云南" },
        new[] { UtilityAuthMode.SessionImport, UtilityAuthMode.SmsCode },
        ProviderCapability.Balance | ProviderCapability.Arrears | ProviderCapability.Bills
            | ProviderCapability.PaymentHistory | ProviderCapability.DailyUsage,
        ProviderTier.BuiltIn,
        "1.0");

    public CsgUtilityProvider(HttpClient? http = null, Func<DateTimeOffset>? clock = null, string? baseUrl = null)
    {
        _client = new CsgApiClient(http, baseUrl);
        _clock = clock ?? (() => DateTimeOffset.Now);
    }

    public Task SendLoginCodeAsync(string phone, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(phone)) throw new UtilityAuthException("请先填写手机号");
        return _client.SendSmsAsync(phone.Trim(), ct);
    }

    /// <summary>短信验证码登录：返回一份带 authToken / custNumber 的会话，可直接 DiscoverAccountsAsync。</summary>
    public async Task<ProviderSession> LoginWithSmsAsync(string phone, string smsCode, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(phone)) throw new UtilityAuthException("请先填写手机号");
        if (string.IsNullOrWhiteSpace(smsCode)) throw new UtilityAuthException("请先获取并填写短信验证码");

        var token = await _client.LoginWithSmsAsync(phone.Trim(), smsCode.Trim(), ct).ConfigureAwait(false);
        var cust = await _client.GetCustomerNumberAsync(token, ct).ConfigureAwait(false);
        return BuildSession("", token, cust);
    }

    public async Task<ProviderSession> ConnectAsync(string accountId, AuthInput input, CancellationToken ct = default)
    {
        if (input.Mode == UtilityAuthMode.SessionImport)
        {
            input.Fields.TryGetValue("authToken", out var token);
            if (string.IsNullOrWhiteSpace(token)) input.Fields.TryGetValue("token", out token);
            if (string.IsNullOrWhiteSpace(token)) throw new UtilityAuthException("缺少南网会话参数：authToken");
            input.Fields.TryGetValue("custNumber", out var cust);
            cust ??= await _client.GetCustomerNumberAsync(token!, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(cust)) throw new UtilityAuthException("缺少南网会话参数：custNumber");
            return BuildSession(accountId, token!, cust!);
        }

        if (input.Mode == UtilityAuthMode.SmsCode)
        {
            input.Fields.TryGetValue("phone", out var phone);
            input.Fields.TryGetValue("smsCode", out var smsCode);
            if (string.IsNullOrWhiteSpace(smsCode)) throw new UtilityAuthException("请先获取并填写短信验证码");
            var session = await LoginWithSmsAsync(phone ?? "", smsCode, ct).ConfigureAwait(false);
            return session with { AccountId = accountId };
        }

        throw new UtilityAuthException("南网暂只支持短信验证码登录或导入会话");
    }

    /// <summary>用已登录会话列出该手机号下的缴费号（供界面添加多个户号）。</summary>
    public async Task<IReadOnlyList<CsgBoundAccount>> DiscoverAccountsAsync(ProviderSession session,
        CancellationToken ct = default)
    {
        var (token, cust) = RequireCredentials(session);
        return await _client.QueryBoundAccountsAsync(token, cust, ct).ConfigureAwait(false);
    }

    /// <summary>月历翻到本地没有的月份时按需补拉该月逐日用电（官方接口可回查到 2025-04）。</summary>
    public async Task<IReadOnlyList<UtilityDailyUsage>> FetchDailyMonthAsync(UtilityAccount account,
        ProviderSession session, DateOnly month, CancellationToken ct = default)
    {
        var (token, cust) = RequireCredentials(session);
        var bound = await _client.QueryBoundAccountsAsync(token, cust, ct).ConfigureAwait(false);
        var binding = FindBinding(account, bound);
        if (binding is null) return Array.Empty<UtilityDailyUsage>();

        var metering = await _client.QueryMeteringPointAsync(token, cust, binding.AreaCode, binding.CustomerId, ct)
            .ConfigureAwait(false);
        var point = FirstRow(metering);
        var meteringPointId = point is { } p ? JsonAccess.Text(JsonAccess.Get(p, "meteringPointId")) ?? "" : "";
        if (meteringPointId.Length == 0) return Array.Empty<UtilityDailyUsage>();

        var daily = await _client.QueryMonthDailyAsync(token, cust, binding.AreaCode, binding.CustomerId,
            month.ToString("yyyyMM", CultureInfo.InvariantCulture), meteringPointId, ct).ConfigureAwait(false);
        return ParseDailyRows(daily);
    }

    private static CsgBoundAccount? FindBinding(UtilityAccount account, IReadOnlyList<CsgBoundAccount> bound)
    {
        return bound.FirstOrDefault(b =>
            string.Equals(b.AccountNumber, account.AccountNo, StringComparison.OrdinalIgnoreCase)
            || string.Equals(b.CustomerId, account.AccountNo, StringComparison.OrdinalIgnoreCase));
    }

    private static List<UtilityDailyUsage> ParseDailyRows(JsonElement daily)
    {
        var rows = new List<UtilityDailyUsage>();
        var seen = new HashSet<DateOnly>();
        foreach (var row in JsonAccess.Items(daily, "result"))
        {
            var date = JsonAccess.Date(JsonAccess.Get(row, "date"));
            var power = JsonAccess.Number(JsonAccess.Get(row, "power"));
            if (date is not { } d || power is not { } used || !seen.Add(d)) continue;
            var avgTemp = JsonAccess.Number(JsonAccess.Get(row, "averageTemperature"));
            rows.Add(new UtilityDailyUsage(d, Math.Round(used, 2), null,
                avgTemp is { } t ? Math.Round(t, 1) : null));
        }
        return rows.OrderBy(u => u.Date).ToList();
    }

    public async Task<ProviderSnapshot> FetchAsync(UtilityAccount account, ProviderSession session,
        FetchScope scope, CancellationToken ct = default)
    {
        var (token, cust) = RequireCredentials(session);
        var bound = await _client.QueryBoundAccountsAsync(token, cust, ct).ConfigureAwait(false);

        var binding = FindBinding(account, bound);
        if (binding is null)
        {
            if (account.AccountNo.Length == 0 && bound.Count > 0) binding = bound[0];
            else
            {
                var known = bound.Count == 0
                    ? "该账号下没有绑定缴费号"
                    : "已绑定：" + string.Join("、", bound.Select(b => b.AccountNumber));
                throw new UtilityAuthException($"当前南网账号下找不到缴费号 {account.AccountNo}（{known}），请重新授权对应账号");
            }
        }

        var now = _clock();
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        var readings = new List<MeterReading>();
        var dailyUsages = new List<UtilityDailyUsage>();
        var bills = new List<UtilityBill>();

        // 余额 / 欠费
        double? balance = null, arrears = null;
        var surplus = await _client.QuerySurplusAsync(token, cust, binding.AreaCode, binding.CustomerId, ct)
            .ConfigureAwait(false);
        var surplusNode = FirstRow(surplus);
        if (surplusNode is { } surplusRow)
        {
            balance = JsonAccess.Number(JsonAccess.Get(surplusRow, "balance"));
            arrears = JsonAccess.Number(JsonAccess.Get(surplusRow, "arrears"));
        }

        // 昨日用电量
        try
        {
            var yesterday = await _client.QueryYesterdayAsync(token, cust, binding.AreaCode, binding.CustomerId, ct)
                .ConfigureAwait(false);
            var power = JsonAccess.Number(JsonAccess.Get(yesterday, "power"));
            if (power is { } kwh)
            {
                readings.Add(new MeterReading(account.AccountNo + ":day", now,
                    Math.Round(kwh, 2), "kWh", ReadingKind.Energy, ReadingAggregation.Total));
            }
        }
        catch (UtilityProviderException)
        {
            // 昨日用量是补充字段：接口这次没给不影响余额与账单
        }

        // 表计编号：逐日用电与缴费记录都要用它
        var meteringPointId = "";
        try
        {
            var metering = await _client.QueryMeteringPointAsync(token, cust, binding.AreaCode, binding.CustomerId, ct)
                .ConfigureAwait(false);
            var point = FirstRow(metering);
            if (point is { } p) meteringPointId = JsonAccess.Text(JsonAccess.Get(p, "meteringPointId")) ?? "";
        }
        catch (UtilityProviderException)
        {
            // 表计查询失败不影响余额与年度账单
        }

        // 逐日用电量（含气温）：拉上月 + 本月，月历可翻看上一月；更早的月份由按需补拉接口负责
        if (meteringPointId.Length > 0 && scope.IncludeReadings)
        {
            var thisMonth = new DateOnly(now.LocalDateTime.Year, now.LocalDateTime.Month, 1);
            var seenDays = new HashSet<DateOnly>();
            foreach (var month in new[] { thisMonth.AddMonths(-1), thisMonth })
            {
                try
                {
                    var daily = await _client.QueryMonthDailyAsync(token, cust, binding.AreaCode, binding.CustomerId,
                        month.ToString("yyyyMM", CultureInfo.InvariantCulture), meteringPointId, ct).ConfigureAwait(false);
                    foreach (var usage in ParseDailyRows(daily))
                    {
                        if (!seenDays.Add(usage.Date)) continue;
                        dailyUsages.Add(usage);
                        readings.Add(new MeterReading(account.AccountNo + ":month-day",
                            new DateTimeOffset(usage.Date.ToDateTime(TimeOnly.MinValue), now.Offset),
                            usage.Kwh, "kWh", ReadingKind.Energy, ReadingAggregation.Total));
                    }
                }
                catch (UtilityProviderException)
                {
                    // 某一个月的逐日明细失败不拖累余额、另一月与年度账单
                }
            }
            dailyUsages = dailyUsages.OrderBy(u => u.Date).ToList();
        }

        // 年度逐月账单
        ElectricityTariff? tariff = null;
        double? yearUsage = null;
        double? currentBill = null;
        string? currentBillPeriod = null;
        var pricedPeriod = "";
        double? pricedUnit = null;
        if (scope.IncludeBills)
        {
            try
            {
                var year = await _client.QueryYearBillAsync(token, cust, binding.AreaCode, binding.CustomerId,
                    now.LocalDateTime.Year, ct).ConfigureAwait(false);
                foreach (var row in JsonAccess.Items(year, "electricAndChargeList"))
                {
                    var period = NormalizePeriod(RowText(row, "yearMonth"));
                    var amount = JsonAccess.Number(JsonAccess.Get(row, "actualTotalAmount"));
                    if (period.Length == 0 || amount is null) continue;
                    var kwh = JsonAccess.Number(JsonAccess.Get(row, "billingElectricity"));
                    bills.Add(new UtilityBill(
                        $"{account.Id}:{period}", account.Id, period, Math.Round(amount.Value, 2),
                        null, false, null, null, null,
                        kwh is { } billed ? $"用电量 {billed:0.##} kWh" : null));

                    // 官方逐日接口不返回阶梯字段，用最近一期账单的 实缴金额 / 计费电量 折出综合电价
                    if (amount.Value > 0 && kwh is > 0 && string.CompareOrdinal(period, pricedPeriod) > 0)
                    {
                        pricedPeriod = period;
                        pricedUnit = Math.Round(amount.Value / kwh.Value, 4);
                    }

                    if (scope.IncludeReadings && kwh is { } usage)
                    {
                        readings.Add(new MeterReading(account.AccountNo + ":month",
                            new DateTimeOffset(new DateTime(int.Parse(period[..4]), int.Parse(period[5..7]), 1), now.Offset),
                            Math.Round(usage, 2), "kWh", ReadingKind.Energy, ReadingAggregation.Total));
                    }
                }
                var latest = bills.OrderByDescending(b => b.Period, StringComparer.Ordinal).FirstOrDefault();
                currentBill = latest?.Amount;
                currentBillPeriod = latest?.Period;
                if (pricedUnit is { } unit) tariff = new ElectricityTariff(AveragePrice: unit);
            }
            catch (UtilityTransientException)
            {
                // 年度账单失败仍保留余额与用量
            }
            catch (UtilitySchemaException)
            {
                // 年度账单结构变化：不把它当致命错误，保留余额/欠费
            }

            // 年度阶梯档位：部分省份账号返回失败（sta=02），失败时保留账单折算的综合电价
            try
            {
                var tierData = await _client.QueryAnnualTierAsync(token, cust, binding.AreaCode,
                    binding.CustomerId, now.LocalDateTime.Year, ct).ConfigureAwait(false);
                var annual = ParseAnnualTier(tierData, out yearUsage);
                if (annual is not null)
                    tariff = annual with { AveragePrice = tariff?.AveragePrice };
            }
            catch (UtilityTransientException)
            {
                // 阶梯接口失败不影响余额、账单与综合电价
            }
            catch (UtilitySchemaException)
            {
                // 阶梯接口结构变化不影响其余字段
            }
        }

        // 缴费流水：按账单年度查今年与去年，合并去重
        var payments = new List<UtilityPayment>();
        if (scope.IncludeBills && meteringPointId.Length > 0)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var payYear in new[] { now.LocalDateTime.Year, now.LocalDateTime.Year - 1 })
            {
                try
                {
                    var records = await _client.QueryPayRecordsAsync(token, cust, binding.AreaCode,
                        binding.CustomerId, meteringPointId, payYear, ct: ct).ConfigureAwait(false);
                    foreach (var row in JsonAccess.Items(records, "payRecordList"))
                    {
                        var paidOn = ParseDateOnly(RowText(row, "payTime", "actualDate", "paymentDate"));
                        var amount = JsonAccess.Number(JsonAccess.Get(row, "actualElectricity"))
                                     ?? JsonAccess.Number(JsonAccess.Get(row, "receieElectricity"));
                        if (paidOn is null || amount is null) continue;
                        var period = NormalizePeriod(RowText(row, "electricityBillYearMonth"));
                        var serial = RowText(row, "receieAccountSerialNum", "actualAccountSerialNum", "orderNo");
                        var id = $"{account.Id}:{(period.Length > 0 ? period : paidOn.Value.ToString("yyyyMMdd"))}:{serial}";
                        if (!seen.Add(id)) continue;
                        payments.Add(new UtilityPayment(
                            id, account.Id, paidOn.Value, Math.Round(amount.Value, 2),
                            period.Length > 0 ? period : null,
                            NullIfEmpty(RowText(row, "tradeWayCode"))));
                    }
                }
                catch (UtilityTransientException)
                {
                    // 某一年的缴费记录失败仍保留另一年
                }
                catch (UtilitySchemaException)
                {
                    // 缴费记录结构变化不拖累余额与账单
                }
            }
            payments = payments.OrderByDescending(p => p.PaidOn).ToList();
        }

        var latestPayment = payments.FirstOrDefault();

        var noteParts = new List<string> { "南网在线官方接口" };
        if (binding.Address.Length > 0) noteParts.Add(binding.Address);
        if (tariff?.AveragePrice is { } avgPrice) noteParts.Add($"综合电价约 {avgPrice:0.####} 元/度");
        if (tariff is not null && (tariff.Tiers is { Count: > 0 } || tariff.Tier is not null))
        {
            var tierText = tariff.Tier is { } currentTier ? $"第 {currentTier} 档" : "分档计费";
            noteParts.Add(tariff.UnitPrice is { } tierPrice
                ? $"阶梯电价 {tierText} {tierPrice:0.####} 元/度"
                : $"阶梯电价 {tierText}");
        }

        return new ProviderSnapshot(
            account.Id, ProviderId, now,
            balance, arrears, currentBill,
            DueDate: null,
            LastPaymentDate: latestPayment?.PaidOn,
            LastPaymentAmount: latestPayment?.Amount,
            readings, bills, payments,
            string.Join(" · ", noteParts),
            dailyUsages,
            currentBillPeriod,
            tariff,
            YearUsageKwh: yearUsage);
    }

    /// <summary>南网年度阶梯接口返回的上限哨兵值（999999 度），表示该档无上限 / 最高档剩余电量不限。</summary>
    private const double TierUnlimitedSentinel = 999999;

    /// <summary>
    /// 解析南网年度阶梯档位接口的 data：当前档位、当前阶梯单价、本档剩余电量（最高档哨兵值不显示）、
    /// 各档电量区间与单价，以及今年累计用电量。
    /// </summary>
    public static ElectricityTariff? ParseAnnualTier(JsonElement data, out double? yearUsage)
    {
        yearUsage = null;
        if (data.ValueKind != JsonValueKind.Object) return null;

        yearUsage = JsonAccess.Number(JsonAccess.Get(data, "totalElectricityOfYear"));

        int? currentTier = null;
        if (JsonAccess.Number(JsonAccess.Get(data, "currentGear")) is { } gear)
            currentTier = (int)Math.Round(gear);

        var unitPrice = JsonAccess.Number(JsonAccess.Get(data, "currentElectricityPrice"));

        double? remaining = null;
        if (JsonAccess.Number(JsonAccess.Get(data, "gearPowerLeft")) is { } left && left < TierUnlimitedSentinel)
            remaining = Math.Round(left, 2);

        var tiers = new List<ElectricityTierRate>();
        foreach (var row in JsonAccess.Items(data, "ladderInfoList"))
        {
            var name = RowText(row, "ladderName");
            var from = JsonAccess.Number(JsonAccess.Get(row, "threshholdBottom"));
            var top = JsonAccess.Number(JsonAccess.Get(row, "threshholdTop"));
            var price = JsonAccess.Number(JsonAccess.Get(row, "priceValue"));
            if (name.Length == 0 && from is null && top is null && price is null) continue;
            tiers.Add(new ElectricityTierRate(
                name.Length > 0 ? name : $"第{tiers.Count + 1}档",
                from,
                top is { } to && to < TierUnlimitedSentinel ? to : null,
                price));
        }

        if (currentTier is null && unitPrice is null && tiers.Count == 0) return null;
        return new ElectricityTariff(currentTier, unitPrice, remaining, null,
            tiers.Count > 0 ? tiers : null);
    }

    private static DateOnly? ParseDateOnly(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return DateTime.TryParse(raw.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
            ? DateOnly.FromDateTime(value)
            : null;
    }

    private static string RowText(JsonElement row, params string[] names)
    {
        foreach (var name in names)
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty(name, out var value)) continue;
            var text = JsonAccess.Text(value);
            if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
        }
        return "";
    }

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private ProviderSession BuildSession(string accountId, string token, string custNumber)
    {
        var now = _clock();
        var credentials = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["authToken"] = token,
            ["custNumber"] = custNumber,
        };
        return new ProviderSession(accountId, ProviderId, UtilityAuthState.Valid, credentials,
            now, now + SessionLife);
    }

    private static (string Token, string Cust) RequireCredentials(ProviderSession session)
    {
        session.Credentials.TryGetValue("authToken", out var token);
        session.Credentials.TryGetValue("custNumber", out var cust);
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(cust))
            throw new UtilityAuthException("南网会话缺少参数，请重新登录或导入会话");
        return (token!, cust!);
    }

    private static JsonElement? FirstRow(JsonElement data)
    {
        return data.ValueKind switch
        {
            JsonValueKind.Array when data.GetArrayLength() > 0 => data[0],
            JsonValueKind.Object => data,
            _ => null,
        };
    }

    /// <summary>账单期间统一成 yyyy-MM：接口可能是 202611、2026-11、2026/11。</summary>
    internal static string NormalizePeriod(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return "";
        var digits = new string(text.Where(char.IsDigit).ToArray());
        if (digits.Length < 6) return text;
        return digits[..4] + "-" + digits.Substring(4, 2);
    }
}
