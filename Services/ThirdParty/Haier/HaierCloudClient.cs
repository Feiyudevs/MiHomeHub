// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MiHomeHub.Services.ThirdParty.Haier;

/// <summary>海尔云接口异常（登录失败、令牌失效、接口报错等）。</summary>
internal sealed class HaierException : Exception
{
    public HaierException(string message) : base(message) { }
    public HaierException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>海尔 App 来源：app（手机号登录用）/ wxapp（微信小程序）/ oauth（网页授权签发的 token 刷新方式不同）。</summary>
internal sealed record HaierAppSource(string Key, string Label, string AppId, string AppKey)
{
    public static readonly HaierAppSource App = new("app", "海尔 App", "MB-UZHSH-0001", "5dfca8714eb26e3a776e58a8273c8752");
    public static readonly HaierAppSource WxApp = new("wxapp", "微信小程序", "MB-SHEZJAPPWXXCX-0000", "79ce99cc7f9804663939676031b8a427");
    // 网页授权签发的 token 走业务接口时仍用 wxapp 凭据，只有刷新回到 ha.haier.net 的 OAuth 端点
    public static readonly HaierAppSource OAuth = new("oauth", "网页授权", "MB-SHEZJAPPWXXCX-0000", "79ce99cc7f9804663939676031b8a427");

    public static HaierAppSource Resolve(string? key) => key?.ToLowerInvariant() switch
    {
        "app" => App,
        "oauth" => OAuth,
        _ => WxApp,
    };
}

internal sealed class HaierDeviceInfo
{
    public string DeviceId { get; init; } = "";
    public string DeviceName { get; init; } = "";
    public string DeviceType { get; init; } = "";
    public string ProductCode { get; init; } = "";
    public string ProductName { get; init; } = "";
    public string WifiType { get; init; } = "";
    public bool Online { get; init; } = true;
}

/// <summary>数字模型 valueRange 的形态：STEP 数值 / LIST 枚举 / 其他。</summary>
internal enum HaierValueKind
{
    None,
    Step,
    List,
}

/// <summary>枚举项 data 在云端 JSON 里的原始类型（写回时按原类型下发，别把字符串 "1" 一律变成数字）。</summary>
internal enum HaierDataKind
{
    String,
    Bool,
    Number,
}

/// <summary>数字模型 LIST 选项：data 是对外取值（写回用），desc 是中文展示名。</summary>
internal sealed class HaierAttributeOption
{
    public string Data { get; init; } = "";
    public HaierDataKind DataKind { get; init; } = HaierDataKind.String;
    public string Desc { get; init; } = "";

    /// <summary>按键位 / 枚举选项写回云端的值：保留 data 原本的 JSON 类型（bool / 整数或小数 / 字符串）。</summary>
    public object ToPayload() => DataKind switch
    {
        HaierDataKind.Bool => string.Equals(Data, "true", StringComparison.OrdinalIgnoreCase),
        HaierDataKind.Number when long.TryParse(Data, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
        HaierDataKind.Number when double.TryParse(Data, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
        _ => Data,
    };
}

/// <summary>
/// 数字模型里一个属性的完整定义（name / desc / 可读可写 / valueRange）。控制与面板合成全靠它，
/// 以前只留了 name + value，非空调品类就无从翻译成控件。
/// </summary>
internal sealed class HaierAttributeDef
{
    public string Name { get; init; } = "";
    public string Desc { get; init; } = "";
    public bool Readable { get; init; }
    public bool Writable { get; init; }
    public bool HasValue { get; init; }
    public HaierValueKind Kind { get; init; }
    public string DataType { get; init; } = "";
    public double Min { get; init; }
    public double Max { get; init; }
    public double Step { get; init; } = 1;
    public List<HaierAttributeOption> Options { get; init; } = new();

    public string Label => string.IsNullOrWhiteSpace(Desc) ? Name : Desc.Trim();

    public bool IsStep => Kind == HaierValueKind.Step;
    public bool IsList => Kind == HaierValueKind.List;

    /// <summary>dataType 是整型（Integer/Int/Long…），否则按浮点写。</summary>
    public bool IsInteger =>
        !DataType.Contains("double", StringComparison.OrdinalIgnoreCase)
        && !DataType.Contains("float", StringComparison.OrdinalIgnoreCase)
        && !DataType.Contains("decimal", StringComparison.OrdinalIgnoreCase);

    public bool IsNumericDataType =>
        IsInteger
        || DataType.Contains("double", StringComparison.OrdinalIgnoreCase)
        || DataType.Contains("float", StringComparison.OrdinalIgnoreCase)
        || DataType.Contains("decimal", StringComparison.OrdinalIgnoreCase);

    /// <summary>两项都为布尔 / 0-1 的 LIST：按开关处理（写回 true/false）。</summary>
    public bool IsBinaryList => Kind == HaierValueKind.List && IsBinaryOptions(Options);

    /// <summary>只有一项且是布尔的 LIST：单向命令（例如冰箱一键杀菌），按下发一次。</summary>
    public bool IsOneWayBoolCommand =>
        Kind == HaierValueKind.List && Options.Count == 1 && IsBoolText(Options[0].Data);

    /// <summary>
    /// 两项都是布尔（JSON true/false 或字符串 "true"/"false"）的 LIST：按开关处理（写回 true/false）。
    /// 注意不能把 0/1 两项的 LIST（如洗涤程序）算成开关，参考实现也只认 true/false。
    /// </summary>
    public static bool IsBinaryOptions(IReadOnlyList<HaierAttributeOption> options)
    {
        if (options.Count != 2) return false;
        static bool IsBoolOption(HaierAttributeOption o) =>
            o.DataKind == HaierDataKind.Bool || IsBoolText(o.Data);
        return IsBoolOption(options[0]) && IsBoolOption(options[1])
               && !string.Equals(options[0].Data, options[1].Data, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsBoolText(string text) =>
        text.Equals("true", StringComparison.OrdinalIgnoreCase)
        || text.Equals("false", StringComparison.OrdinalIgnoreCase);
}

/// <summary>数字模型快照：值、全部属性名与每个属性的完整定义（面板 / 控制靠定义合成）。</summary>
internal sealed class HaierSnapshot
{
    public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Names { get; } = new(StringComparer.Ordinal);

    /// <summary>按云端返回顺序的属性定义（名字全集，含暂时没有 value 的属性）。</summary>
    public List<HaierAttributeDef> Definitions { get; } = new();
    public Dictionary<string, HaierAttributeDef> DefsByName { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// 海尔智家云客户端：手机号 + 密码登录 / 刷新令牌续期 / 设备清单 / 数字模型快照 / WebSocket 网关地址。
/// <para>
/// 报文格式对照 banto6/haier 的 <c>client.py</c>：公共头带 accessToken、appId、appKey、clientId、
/// sequenceId（20 位）、timestamp（毫秒）、timezone、language 与 sign；
/// <c>sign = sha256(path + body + appId + appKey + timestamp)</c>，body 必须是紧凑且非 ASCII 转义后的同一串。
/// </para>
/// </summary>
internal sealed class HaierCloudClient : IDisposable
{
    private const string PhoneLoginApi = "https://zj.haier.net/api-gw/oauthserver/account/v1/login";
    private const string RefreshTokenApi = "https://zj.haier.net/api-gw/oauthserver/account/v1/refreshToken";
    private const string OAuthRefreshApi = "https://ha.haier.net/api-gw/ha/se/account/refresh/token";
    private const string GetDevicesApi = "https://uws.haier.net/uds/v1/protected/deviceinfos";
    private const string GetGatewayApi = "https://uws.haier.net/gmsWS/wsag/assign";
    private const string GetDigitalModelApi = "https://uws.haier.net/shadow/v1/devdigitalmodels";
    private const string OAuthAppId = "MB-ISP72111109101-0004";
    private const string OAuthAppVersion = "1.0.0";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly JsonSerializerOptions RawJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly int _appId;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    public string ClientId { get; }
    public HaierAppSource Source { get; }
    public string Token { get; private set; }
    public string RefreshToken { get; private set; }
    public long ExpiresAt { get; private set; }   // unix 秒

    /// <summary>自动刷新令牌成功后触发：调用方把新令牌写回凭据库。</summary>
    public event Action<HaierCloudClient>? TokenRefreshed;

    public HaierCloudClient(string clientId, string token, string refreshToken, HaierAppSource source, long expiresAt)
    {
        ClientId = clientId;
        Token = token;
        RefreshToken = refreshToken;
        Source = source;
        ExpiresAt = expiresAt;
    }

    public bool CanRefresh => !string.IsNullOrWhiteSpace(RefreshToken);

    public bool NeedsRefresh()
    {
        if (!CanRefresh) return false;
        return ExpiresAt > 0 && DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= ExpiresAt - 43200;
    }

    /// <summary>手机号 + 密码登录（官方 App 来源）。返回已带令牌的客户端。</summary>
    public static async Task<HaierCloudClient> LoginWithPasswordAsync(string phone, string password, CancellationToken ct)
    {
        var client = new HaierCloudClient(phone.Trim(), "", "", HaierAppSource.App, 0);
        var payload = new JsonObject
        {
            ["username"] = phone.Trim(),
            ["password"] = password,
        };
        var content = await client.SendRawAsync(HttpMethod.Post, PhoneLoginApi, payload, allowAuthRetry: false, ct);
        var info = content["data"]?["tokenInfo"];
        if (info == null)
            throw new HaierException("海尔登录响应里没有令牌（可能账号或密码错误）");
        client.ApplyTokenInfo(info);
        if (string.IsNullOrEmpty(client.Token))
            throw new HaierException("海尔登录响应里没有 accessToken");
        return client;
    }

    /// <summary>列表 / 快照 / 网关接口。</summary>
    public async Task<List<HaierDeviceInfo>> GetDevicesAsync(CancellationToken ct)
    {
        var content = await SendAsync(HttpMethod.Get, GetDevicesApi, null, ct);
        var list = new List<HaierDeviceInfo>();
        foreach (var node in AsArray(content["deviceinfos"]))
        {
            if (node is not JsonObject d) continue;
            var id = AsString(d["deviceId"]);
            if (id.Length == 0) continue;
            list.Add(new HaierDeviceInfo
            {
                DeviceId = id,
                DeviceName = AsString(d["deviceName"]).Trim(),
                DeviceType = AsString(d["deviceType"]).Trim(),
                ProductCode = AsString(d["productCodeT"]).Trim(),
                ProductName = AsString(d["productNameT"]).Trim(),
                WifiType = AsString(d["wifiType"]).Trim(),
                Online = AsBool(d["online"], true),
            });
        }
        return list;
    }

    public async Task<HaierSnapshot> GetSnapshotAsync(string deviceId, CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["deviceInfoList"] = new JsonArray
            {
                new JsonObject { ["deviceId"] = deviceId },
            },
        };
        var content = await SendAsync(HttpMethod.Post, GetDigitalModelApi, payload, ct);
        var detail = content["detailInfo"] as JsonObject;
        var raw = AsString(detail?[deviceId]);
        var result = new HaierSnapshot();
        if (raw.Length == 0) return result;
        JsonNode? root;
        try { root = JsonNode.Parse(raw); }
        catch { return result; }
        foreach (var attr in AsArray(root?["attributes"]))
        {
            if (attr is not JsonObject ao) continue;
            var name = AsString(ao["name"]);
            if (name.Length == 0) continue;
            var hasValue = ao.ContainsKey("value");
            result.Names.Add(name);

            var range = ao["valueRange"] as JsonObject;
            var rangeType = AsString(range?["type"]).ToUpperInvariant();
            var step = rangeType == "STEP" ? range?["dataStep"] as JsonObject : null;
            var options = new List<HaierAttributeOption>();
            if (rangeType == "LIST")
            {
                foreach (var item in AsArray(range?["dataList"]))
                {
                    if (item is not JsonObject oo) continue;
                    var dataNode = oo["data"];
                    if (dataNode is null) continue;
                    var kind = dataNode.GetValueKind() switch
                    {
                        JsonValueKind.True or JsonValueKind.False => HaierDataKind.Bool,
                        JsonValueKind.Number => HaierDataKind.Number,
                        _ => HaierDataKind.String,
                    };
                    var data = AsString(dataNode);
                    options.Add(new HaierAttributeOption
                    {
                        Data = data,
                        DataKind = kind,
                        Desc = AsString(oo["desc"]),
                    });
                }
            }

            var def = new HaierAttributeDef
            {
                Name = name,
                Desc = AsString(ao["desc"]),
                Readable = AsBool(ao["readable"], false),
                Writable = AsBool(ao["writable"], false),
                HasValue = hasValue,
                Kind = rangeType switch
                {
                    "STEP" => HaierValueKind.Step,
                    "LIST" => HaierValueKind.List,
                    _ => HaierValueKind.None,
                },
                DataType = AsString(step?["dataType"]),
                Min = AsDouble(step?["minValue"]),
                Max = AsDouble(step?["maxValue"]),
                Step = step is not null && AsDouble(step["step"]) > 0 ? AsDouble(step["step"]) : 1,
                Options = options,
            };
            result.Definitions.Add(def);
            result.DefsByName[name] = def;

            if (!hasValue) continue;
            result.Values[name] = AsString(ao["value"]);
        }
        return result;
    }

    public async Task<string> GetGatewayUrlAsync(CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["clientId"] = ClientId,
            ["token"] = Token,
        };
        var content = await SendAsync(HttpMethod.Post, GetGatewayApi, payload, ct);
        var addr = AsString(content["agAddr"]);
        if (addr.Length == 0) throw new HaierException("海尔云未返回消息网关地址");
        if (addr.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            addr = "wss://" + addr[7..];
        else if (addr.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            addr = "wss://" + addr[8..];
        return addr;
    }

    /// <summary>刷新令牌（auto 为 true 时若已快过期由调用方提前触发）。</summary>
    public async Task RefreshTokenAsync(bool force, CancellationToken ct)
    {
        if (!CanRefresh) throw new HaierException("缺少刷新令牌，请重新登录海尔账号");
        await _refreshGate.WaitAsync(ct);
        try
        {
            if (!force && !NeedsRefresh()) return;
            if (Source.Key == HaierAppSource.OAuth.Key)
                await RefreshOAuthAsync(ct);
            else
                await RefreshStandardAsync(ct);
            TokenRefreshed?.Invoke(this);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task RefreshStandardAsync(CancellationToken ct)
    {
        var payload = new JsonObject { ["refreshToken"] = RefreshToken };
        var content = await SendRawAsync(HttpMethod.Post, RefreshTokenApi, payload, allowAuthRetry: false, ct);
        var info = content["data"]?["tokenInfo"];
        if (info == null) throw new HaierException("刷新海尔登录令牌失败，请重新登录");
        ApplyTokenInfo(info);
    }

    private async Task RefreshOAuthAsync(CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["refreshToken"] = RefreshToken,
            ["clientId"] = ClientId,
            ["grantType"] = "refresh_token",
        };
        var body = CompactAsciiJson(payload);
        using var req = new HttpRequestMessage(HttpMethod.Post, OAuthRefreshApi);
        req.Headers.TryAddWithoutValidation("Connection", "keep-alive");
        req.Headers.TryAddWithoutValidation("appId", OAuthAppId);
        req.Headers.TryAddWithoutValidation("appVersion", OAuthAppVersion);
        req.Headers.TryAddWithoutValidation("clientId", ClientId);
        req.Headers.TryAddWithoutValidation("Accept-Language", "zh");
        req.Headers.TryAddWithoutValidation("timestamp", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString());
        req.Headers.TryAddWithoutValidation("User-Agent", "Apache-HttpClient/4.5.14 (Java/1.8.0_442)");
        req.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };

        var (content, _) = await ExecuteAsync(req, allowAuthRetry: false, ct);
        if (HasErrorCode(content, out var message)) throw new HaierException($"刷新海尔登录令牌失败：{message}");
        var data = content["data"] as JsonObject;
        var access = AsString(data?["accessToken"]);
        if (access.Length == 0) throw new HaierException("刷新海尔登录令牌失败，请重新登录");
        var newRefresh = AsString(data?["refreshToken"]);
        var expiresIn = AsLong(data?["expiresIn"], 86400);
        Token = access;
        if (newRefresh.Length > 0) RefreshToken = newRefresh;
        ExpiresAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + expiresIn;
    }

    private void ApplyTokenInfo(JsonNode info)
    {
        var token = AsString(info["accountToken"]);
        var refresh = AsString(info["refreshToken"]);
        var expires = AsLong(info["expiresIn"], 86400);
        if (token.Length > 0) Token = token;
        if (refresh.Length > 0) RefreshToken = refresh;
        ExpiresAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + expires;
    }

    private async Task<JsonObject> SendAsync(
        HttpMethod method, string url, JsonNode? body, CancellationToken ct, bool allowAuthRetry = true)
    {
        for (var attempt = 0; ; attempt++)
        {
            var path = new Uri(url).AbsolutePath;
            var bodyText = body == null ? "" : CompactAsciiJson(body);
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
            var sequenceId = DateTime.Now.ToString("yyyyMMddHHmmss") +
                             RandomNumberGenerator.GetInt32(100000, 1000000);
            var sign = ComputeSign(path, bodyText, Source.AppId, Source.AppKey, timestamp);

            using var req = new HttpRequestMessage(method, url);
            req.Headers.TryAddWithoutValidation("accessToken", Token);
            req.Headers.TryAddWithoutValidation("appId", Source.AppId);
            req.Headers.TryAddWithoutValidation("appKey", Source.AppKey);
            req.Headers.TryAddWithoutValidation("clientId", ClientId);
            req.Headers.TryAddWithoutValidation("sequenceId", sequenceId);
            req.Headers.TryAddWithoutValidation("sign", sign);
            req.Headers.TryAddWithoutValidation("timestamp", timestamp);
            req.Headers.TryAddWithoutValidation("timezone", "+8");
            req.Headers.TryAddWithoutValidation("language", "zh-CN");
            if (body != null)
            {
                req.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(bodyText));
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            }

            var (content, needRefresh) = await ExecuteAsync(req, allowAuthRetry, ct);
            if (!needRefresh) return content;
            if (attempt == 0 && allowAuthRetry && CanRefresh)
            {
                try
                {
                    await RefreshTokenAsync(force: true, ct);
                }
                catch (HaierException)
                {
                    throw new HaierException("海尔登录已过期，请重新登录");
                }
                continue;
            }
            throw new HaierException(ExtractError(content, "海尔登录已过期，请重新登录"));
        }
    }

    private async Task<JsonObject> SendRawAsync(
        HttpMethod method, string url, JsonNode? body, bool allowAuthRetry, CancellationToken ct)
    {
        var path = new Uri(url).AbsolutePath;
        var bodyText = body == null ? "" : CompactAsciiJson(body);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        var sequenceId = DateTime.Now.ToString("yyyyMMddHHmmss") +
                         RandomNumberGenerator.GetInt32(100000, 1000000);
        var sign = ComputeSign(path, bodyText, Source.AppId, Source.AppKey, timestamp);

        using var req = new HttpRequestMessage(method, url);
        req.Headers.TryAddWithoutValidation("accessToken", Token);
        req.Headers.TryAddWithoutValidation("appId", Source.AppId);
        req.Headers.TryAddWithoutValidation("appKey", Source.AppKey);
        req.Headers.TryAddWithoutValidation("clientId", ClientId);
        req.Headers.TryAddWithoutValidation("sequenceId", sequenceId);
        req.Headers.TryAddWithoutValidation("sign", sign);
        req.Headers.TryAddWithoutValidation("timestamp", timestamp);
        req.Headers.TryAddWithoutValidation("timezone", "+8");
        req.Headers.TryAddWithoutValidation("language", "zh-CN");
        if (body != null)
        {
            req.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(bodyText));
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        var (content, _) = await ExecuteAsync(req, allowAuthRetry, ct);
        return content;
    }

    private static async Task<(JsonObject Content, bool NeedRefresh)> ExecuteAsync(
        HttpRequestMessage req, bool allowAuthRetry, CancellationToken ct)
    {
        int status;
        string text;
        try
        {
            using var resp = await Http.SendAsync(req, ct);
            status = (int)resp.StatusCode;
            text = await resp.Content.ReadAsStringAsync(ct);
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException) && !ct.IsCancellationRequested)
        {
            throw new HaierException("连接海尔云失败，请检查网络", ex);
        }

        JsonObject? content = null;
        try { content = JsonNode.Parse(text) as JsonObject; }
        catch { /* 非 JSON 响应在下面按 HTTP 状态码处理 */ }

        if (content == null)
        {
            if (status == 401 && allowAuthRetry) return (new JsonObject(), true);
            if (status < 200 || status >= 300) throw new HaierException($"海尔云接口 HTTP {status}");
            throw new HaierException("海尔云返回了无法解析的数据");
        }

        if (HasErrorCode(content, out var message))
        {
            if (allowAuthRetry && IsAuthCode(AsString(content["retCode"])))
                return (content, true);
            throw new HaierException($"海尔云接口报错：{message}");
        }
        if (status == 401 && allowAuthRetry)
            return (content, true);
        if (status < 200 || status >= 300)
            throw new HaierException($"海尔云接口 HTTP {status}");
        return (content, false);
    }

    private static bool IsAuthCode(string code) =>
        code is "43005" or "43004" or "43001" or "401" or "403" or "10003";

    private static bool HasErrorCode(JsonObject content, out string message)
    {
        message = "";
        if (!content.TryGetPropertyValue("retCode", out var codeNode)) return false;
        var code = AsString(codeNode);
        if (code.Length == 0 || code == "00000") return false;
        var info = AsString(content["retInfo"]);
        message = string.IsNullOrWhiteSpace(info) ? $"错误码 {code}" : info;
        return true;
    }

    private static string ExtractError(JsonObject content, string fallback)
    {
        var info = AsString(content["retInfo"]);
        return string.IsNullOrWhiteSpace(info) ? fallback : info;
    }

    /// <summary>sign = sha256(path + body + appId + appKey + timestamp) 小写 hex。</summary>
    internal static string ComputeSign(string path, string body, string appId, string appKey, string timestamp)
    {
        var raw = path + body + appId + appKey + timestamp;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// 紧凑 JSON + 非 ASCII 转成 \uXXXX，并去掉所有空格 / 制表 / 换行
    /// （对齐参考实现 _sign 里对 json.dumps 串做的全局空白剥离；发送的 body 也用这同一串，服务端校验才一致）。
    /// </summary>
    internal static string CompactAsciiJson(JsonNode node)
    {
        var json = node.ToJsonString(RawJson);
        var sb = new StringBuilder(json.Length + 16);
        foreach (var ch in json)
        {
            if (ch is ' ' or '\t' or '\r' or '\n') continue;
            if (ch > 0x7F)
                sb.Append("\\u").Append(((int)ch).ToString("x4"));
            else
                sb.Append(ch);
        }
        return sb.ToString();
    }

    private static IEnumerable<JsonNode?> AsArray(JsonNode? node)
    {
        if (node is JsonArray arr) return arr;
        if (node is JsonObject obj) return new JsonNode?[] { obj };
        return Array.Empty<JsonNode?>();
    }

    private static string AsString(JsonNode? node)
    {
        if (node is null) return "";
        if (node is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) return s;
            if (v.TryGetValue<bool>(out var b)) return b ? "true" : "false";
            if (v.TryGetValue<long>(out var l)) return l.ToString();
            if (v.TryGetValue<double>(out var d)) return d.ToString("0.###");
            return v.ToJsonString().Trim('"');
        }
        return "";
    }

    private static long AsLong(JsonNode? node, long fallback)
    {
        var text = AsString(node);
        return long.TryParse(text, out var value) ? value : fallback;
    }

    private static double AsDouble(JsonNode? node)
    {
        var text = AsString(node);
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    private static bool AsBool(JsonNode? node, bool fallback)
    {
        if (node is not JsonValue v) return fallback;
        if (v.TryGetValue<bool>(out var b)) return b;
        if (v.TryGetValue<long>(out var l)) return l != 0;
        if (v.TryGetValue<string>(out var s))
        {
            s = s.Trim().ToLowerInvariant();
            if (s is "true" or "1") return true;
            if (s is "false" or "0" or "") return false;
        }
        return fallback;
    }

    public void Dispose()
    {
        _refreshGate.Dispose();
    }
}