// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services.ThirdParty.Roborock;

/// <summary>石头云返回的一句话错误（带官方错误码），界面直接展示。</summary>
internal sealed class RoborockCloudException : Exception
{
    public RoborockCloudException(string message, bool credentialError = false) : base(message) =>
        IsCredentialError = credentialError;

    /// <summary>账号 / 密码本身不对：换区域重试没有意义，应立即停手，省下登录配额。</summary>
    public bool IsCredentialError { get; }
}

/// <summary>邮箱归属的服务器与区域：后面所有登录 / 设备请求都发到 <see cref="BaseUrl"/>。</summary>
internal sealed record RoborockLoginRegion(string BaseUrl, string Country, int? CountryCode);

/// <summary>登录后的用户凭据。<paramref name="A"/> 是家庭设备服务器的基址（Hawk 鉴权）。</summary>
internal sealed class RoborockUserData
{
    public required string Token { get; init; }
    public required string U { get; init; }
    public required string S { get; init; }
    public required string H { get; init; }
    public required string A { get; init; }

    /// <summary>登录命中的区域服务器：家庭 id 还要回到这里问。</summary>
    public string BaseUrl { get; init; } = "";

    public bool IsComplete => Token.Length > 0 && U.Length > 0 && S.Length > 0 && H.Length > 0 && A.Length > 0;
}

/// <summary>云端设备清单里的一台石头设备（本地控制只需要 duid + localKey + IP）。</summary>
internal sealed record RoborockCloudDevice(
    string Duid, string Name, string LocalKey, string Model, string Pv, bool Online, JsonObject? Status);

/// <summary>
/// 石头云客户端：邮箱 → 区域 → 验证码登录 → 家庭 id → 设备清单。
/// <para>
/// 全流程照抄 python-roborock 的 <c>web_api</c>：<c>getUrlByEmail</c> 先问出区域服务器，
/// 登录限速 1 次/秒、3 次/分、10 次/小时，所以「发送验证码」必须由用户点，不做自动重试。
/// </para>
/// <para>
/// 设备清单走 RRIoT 服务器（<c>rriot.r.a</c>），鉴权是 Hawk：签名覆盖路径、查询参数与载荷，
/// 少了任一环都会被判签名不符。这里只发 GET，所以 prestr 尾部两段分别是参数哈希与空载荷哈希。
/// </para>
/// </summary>
internal static class RoborockCloudClient
{
    /// <summary>
    /// 区域服务器。中国区放第一位：国内账号占多数，先命中能省掉三次跨区请求，
    /// 也避开登录频控（1 次/秒、3 次/分、10 次/小时）。
    /// </summary>
    private static readonly string[] BaseUrls =
    {
        "https://cniot.roborock.com",
        "https://euiot.roborock.com",
        "https://usiot.roborock.com",
        "https://ruiot.roborock.com",
    };

    /// <summary>
    /// 石头云优先直连：python-roborock 等官方实现对 aiohttp 不做系统代理，直连行为一致。
    /// 系统里开着 Clash 之类的本地代理时，.NET 默认会走它，而它的 TLS 往往握手失败，
    /// 所以这里先直连，真连不上再回退系统代理。
    /// </summary>
    private static readonly HttpClient Direct = CreateClient(useProxy: false);

    private static readonly HttpClient WithSystemProxy = CreateClient(useProxy: true);

    private static HttpClient CreateClient(bool useProxy)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = useProxy,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
    }

    /// <summary>每个进程一个客户端标识：官方客户端用它区分设备，服务端只做统计，不参与鉴权。</summary>
    private static readonly string DeviceIdentifier = NewClientId();

    /// <summary>
    /// 16 位小写字母 + 数字（对齐 python 的 <c>token_urlsafe(16)</c> 长度）。
    /// 不能先生成 Base64 再裁掉 + / =：删字符会让长度缩水，<c>[..16]</c> 直接越界。
    /// </summary>
    internal static string NewClientId()
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
        var chars = new char[16];
        for (var i = 0; i < chars.Length; i++)
            chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        return new string(chars);
    }

    /// <summary>Hawk 的 nonce：8 位随机串，只要每次不同即可。</summary>
    private static string NewNonce()
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        var chars = new char[8];
        for (var i = 0; i < chars.Length; i++)
            chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        return new string(chars);
    }

    /// <summary>
    /// 按邮箱找区域服务器。<b>必须挑返回了 country 的那一台</b>：
    /// 账号不属于某个区时，该区的服务器只会把自己的地址回显回来（country 为 null），
    /// 拿它当区域去发码 / 登录就会得到「账号不存在」，所以先记住回显地址做兜底，
    /// 一旦遇到带 country 的响应当场返回。
    /// </summary>
    public static async Task<RoborockLoginRegion> GetRegionAsync(string email, CancellationToken ct)
    {
        RoborockLoginRegion? echo = null;
        var lastError = "";
        foreach (var baseUrl in BaseUrls)
        {
            JsonObject? response;
            try
            {
                response = await RequestAsync(HttpMethod.Post, baseUrl, "/api/v1/getUrlByEmail",
                    new Dictionary<string, string> { ["email"] = email, ["needtwostepauth"] = "false" },
                    email, ct);
            }
            catch (RoborockCloudException ex) when (ex.Message.StartsWith("连不上石头云", StringComparison.Ordinal))
            {
                // 整个网络都不通：换区域也没用，直接结束，别让用户等 4 个区域 × 2 次超时
                throw;
            }
            catch (Exception ex) when (ex is RoborockCloudException or HttpRequestException or TaskCanceledException)
            {
                lastError = ex.Message;
                continue;
            }
            if (response == null)
            {
                continue;
            }

            var code = Code(response);
            if (code == 200)
            {
                var data = response["data"] as JsonObject;
                var region = new RoborockLoginRegion(
                    Str(data, "url").TrimEnd('/'), Str(data, "country"), Int(data, "countrycode"));
                if (region.Country.Length > 0) return region;
                echo ??= region;
                continue;
            }
            if (code == 2003) throw new RoborockCloudException("邮箱格式不对");
            if (code == 1001) throw new RoborockCloudException("邮箱为空");
            if (code == 9002) lastError = "验证码请求太频繁，稍后再试";
            else lastError = Describe(response);
        }

        if (echo != null) return echo;
        throw new RoborockCloudException(string.IsNullOrEmpty(lastError)
            ? "没有找到这个账号对应的服务器（确认是石头 App 的注册账号）"
            : $"没有找到服务器：{lastError}");
    }

    /// <summary>
    /// 发送邮箱验证码。区域服务器按账号归属优先，账号不存在于该区（2008）时继续换区；
    /// 同一邮箱请求太频繁时云会拒（9002），把原话带给用户。
    /// </summary>
    public static async Task SendEmailCodeAsync(string email, CancellationToken ct)
    {
        var candidates = new List<string>();
        try
        {
            candidates.Add((await GetRegionAsync(email, ct)).BaseUrl);
        }
        catch (RoborockCloudException ex)
            when (!ex.Message.StartsWith("连不上石头云", StringComparison.Ordinal))
        {
            // 区域查询失败不妨碍直接逐个试服务器
        }
        foreach (var url in BaseUrls)
            if (!candidates.Contains(url, StringComparer.OrdinalIgnoreCase))
                candidates.Add(url);

        var errors = new List<string>();
        foreach (var baseUrl in candidates)
        {
            var response = await RequestAsync(HttpMethod.Post, baseUrl, "/api/v1/sendEmailCode",
                new Dictionary<string, string> { ["username"] = email, ["type"] = "auth" }, email, ct)
                ?? throw new RoborockCloudException("云端没有响应");

            var code = Code(response);
            if (code == 200) return;
            if (code == 9002) throw new RoborockCloudException("验证码请求过于频繁（云端限制 3 次/分、10 次/时），过一会儿再试");
            if (code == 2008)
            {
                errors.Add($"{(baseUrl.Contains("cniot") ? "中国区" : new Uri(baseUrl).Host)}：账号不在这个区");
                continue;
            }
            throw new RoborockCloudException(Describe(response));
        }
        throw new RoborockCloudException(
            $"这个邮箱没有注册过石头账号（{string.Join("；", errors)}）");
    }

    /// <summary>用邮箱验证码登录，拿到 token 与 rriot 密钥。</summary>
    public static async Task<RoborockUserData> LoginWithCodeAsync(
        RoborockLoginRegion region, string email, string code, CancellationToken ct)
    {
        var response = await RequestAsync(HttpMethod.Post, region.BaseUrl, "/api/v1/loginWithCode",
            new Dictionary<string, string>
            {
                ["username"] = email,
                ["verifycode"] = code,
                ["verifycodetype"] = "AUTH_EMAIL_CODE",
            }, email, ct)
            ?? throw new RoborockCloudException("云端没有响应");

        var responseCode = Code(response);
        if (responseCode != 200)
        {
            throw new RoborockCloudException(responseCode switch
            {
                1002 => "云端参数错误（1002）：这次登录请求缺字段，请把这行发我",
                2008 => "这个邮箱没有注册过石头账号",
                2018 => "验证码不对或已过期，重新发一封再试",
                3009 => "还没在石头 App 里同意用户协议",
                3006 => "该账号不能这样登录（可能是米家账号，或协议版本过期）",
                3039 => "该区域没有这个账号，确认选的是石头 App 所在区域",
                9002 => "登录请求太频繁，稍后再试",
                _ => Describe(response),
            });
        }

        if (response["data"] is not JsonObject data)
            throw new RoborockCloudException("登录回包缺少用户数据");

        return ParseUserData(data, region.BaseUrl);
    }

    /// <summary>
    /// 账号 + 密码登录（石头账号支持手机号或邮箱）：<c>/api/v1/login</c>。
    /// <para>
    /// 邮箱账号先按 <c>getUrlByEmail</c> 定位区域；手机号账号没有这个提示，直接按
    /// 「中国 → 欧洲 → 美国 → 俄区」逐个试，命中即停。只有「密码错」才立刻停手，
    /// 「账号不在这个区域」继续换区（海外账号会落在后两个区域）。
    /// </para>
    /// </summary>
    public static async Task<RoborockUserData> LoginWithPasswordAsync(
        string account, string password, CancellationToken ct)
    {
        var candidates = new List<string>();
        if (account.Contains('@'))
        {
            try
            {
                candidates.Add((await GetRegionAsync(account, ct)).BaseUrl);
            }
            catch (RoborockCloudException ex)
                when (!ex.Message.StartsWith("连不上石头云", StringComparison.Ordinal))
            {
                // 问区域失败不影响后面直接试服务器
            }
        }
        foreach (var url in BaseUrls)
            if (!candidates.Contains(url, StringComparer.OrdinalIgnoreCase))
                candidates.Add(url);

        var errors = new List<string>();
        foreach (var baseUrl in candidates)
        {
            try
            {
                return await PasswordLoginAtAsync(baseUrl, account, password, ct);
            }
            catch (RoborockCloudException ex)
            {
                // 密码错 / 密码错太多次 / 网络不通：换区域没有意义
                if (ex.IsCredentialError || ex.Message.StartsWith("连不上石头云", StringComparison.Ordinal))
                    throw;
                errors.Add($"{RegionName(baseUrl)}：{ex.Message}");
            }
        }
        throw new RoborockCloudException(errors.Count > 0
            ? Clip(string.Join("；", errors))
            : "没有找到账号对应的服务器");
    }

    /// <summary>区域服务器的中文简称，错误信息里给用户看。</summary>
    private static string RegionName(string baseUrl) => baseUrl.Contains("cniot", StringComparison.OrdinalIgnoreCase)
        ? "中国区"
        : baseUrl.Contains("euiot", StringComparison.OrdinalIgnoreCase)
            ? "欧洲区"
            : baseUrl.Contains("usiot", StringComparison.OrdinalIgnoreCase) ? "美洲区" : "俄区";

    private static async Task<RoborockUserData> PasswordLoginAtAsync(
        string baseUrl, string account, string password, CancellationToken ct)
    {
        var response = await RequestAsync(HttpMethod.Post, baseUrl, "/api/v1/login",
            new Dictionary<string, string>
            {
                ["username"] = account,
                ["password"] = password,
                ["needtwostepauth"] = "false",
            }, account, ct)
            ?? throw new RoborockCloudException("云端没有响应");

        var code = Code(response);
        if (code != 200)
        {
            // 2008「账号不存在」只说明不在这个区域，要继续换区；2013/2027 才是真的密码问题
            var credentialError = code is 2013 or 2027;
            throw new RoborockCloudException(DescribeLoginError(response, code), credentialError);
        }

        if (response["data"] is not JsonObject data)
            throw new RoborockCloudException("登录回包缺少用户数据");
        return ParseUserData(data, baseUrl);
    }

    /// <summary>把登录回包里的 <c>data</c> 解成凭据；验证码登录与密码登录共用同一形状。</summary>
    private static RoborockUserData ParseUserData(JsonObject data, string baseUrl)
    {
        var rriot = data["rriot"] as JsonObject;
        var reference = rriot?["r"] as JsonObject;
        var user = new RoborockUserData
        {
            Token = Str(data, "token"),
            U = Str(rriot, "u"),
            S = Str(rriot, "s"),
            H = Str(rriot, "h"),
            A = Str(reference, "a").TrimEnd('/'),
            BaseUrl = baseUrl,
        };
        if (!user.IsComplete) throw new RoborockCloudException("登录回包缺少 rriot 凭据");
        return user;
    }

    private static string DescribeLoginError(JsonObject response, int code) => code switch
    {
        1002 => "云端参数错误（1002）：这次登录请求缺字段，请把这行发我",
        2003 => "账号格式不对",
        2008 => "这个账号没有注册过石头账号",
        2012 => "账号或密码不对（手机号账号请改用邮箱 + 验证码）",
        2013 => "密码不对",
        2018 => "验证码不对或已过期，重新发一封再试",
        2027 => "密码错误次数过多，稍后再试",
        3006 => "该账号不能这样登录（可能是米家账号，或协议版本过期）",
        3009 => "还没在石头 App 里同意用户协议",
        9002 => "登录请求太频繁，稍后再试",
        _ => Describe(response),
    };

    /// <summary>取默认家庭 id（多家庭账号只取默认那一个，列表页按这个家庭挂设备）。</summary>
    public static async Task<int> GetHomeIdAsync(
        string baseUrl, string token, string email, CancellationToken ct)
    {
        var response = await RequestAsync(HttpMethod.Get, baseUrl, "/api/v1/getHomeDetail", null, email, ct,
            new Dictionary<string, string> { ["Authorization"] = token })
            ?? throw new RoborockCloudException("云端没有响应");
        var code = Code(response);
        if (code == 2010) throw new RoborockCloudException("登录已失效，重新登录一次");
        if (code != 200) throw new RoborockCloudException(Describe(response));
        var homeId = Int(response["data"] as JsonObject, "rrHomeId");
        if (homeId is null or <= 0) throw new RoborockCloudException("账号下没有家庭");
        return homeId.Value;
    }

    /// <summary>取家庭下的设备清单（v3 接口，包含非扫地机产品）。</summary>
    public static async Task<List<RoborockCloudDevice>> GetDevicesAsync(
        RoborockUserData user, int homeId, CancellationToken ct)
    {
        var path = $"/v3/user/homes/{homeId}";
        var response = await RequestAsync(HttpMethod.Get, user.A, path, null, "", ct,
            new Dictionary<string, string> { ["Authorization"] = Hawk(user, path, null) })
            ?? throw new RoborockCloudException("云端没有响应");

        var result = response["result"] as JsonObject;
        if (result == null || result["devices"] is not JsonArray)
            throw new RoborockCloudException(Describe(response));
        return ParseDevices(result);
    }

    /// <summary>把 v3 家庭回包里的 devices 解成设备表（型号从 products[] 反查）。</summary>
    internal static List<RoborockCloudDevice> ParseDevices(JsonObject result)
    {
        // v3 的设备清单是驼峰命名（localKey / productId），型号在 products[] 里按 productId 对应；
        // 老接口是下划线命名，两个都认，避免两边固件/网关版本差异导致整批设备被跳过。
        var models = new Dictionary<string, string>(StringComparer.Ordinal);
        if (result["products"] is JsonArray products)
        {
            foreach (var product in products.OfType<JsonObject>())
            {
                var id = Str(product, "id");
                var model = Str(product, "model");
                if (id.Length > 0 && model.Length > 0) models[id] = model;
            }
        }

        var list = new List<RoborockCloudDevice>();
        if (result["devices"] is not JsonArray devices) return list;
        foreach (var node in devices.OfType<JsonObject>())
        {
            var duid = Str(node, "duid");
            var localKey = FirstNonEmpty(Str(node, "localKey"), Str(node, "local_key"));
            if (duid.Length == 0 || localKey.Length == 0) continue;
            var productId = FirstNonEmpty(Str(node, "productId"), Str(node, "product_id"));
            var model = models.TryGetValue(productId, out var name) ? name : productId;
            list.Add(new RoborockCloudDevice(
                duid,
                Str(node, "name"),
                localKey,
                model,
                Str(node, "pv"),
                node["online"] is JsonValue online && online.TryGetValue<bool>(out var isOnline) && isOnline,
                node["deviceStatus"] as JsonObject));
        }
        return list;
    }

    private static string FirstNonEmpty(string first, string second) =>
        first.Length > 0 ? first : second;

    /// <summary>
    /// 只读探针：用已保存的凭据把「家庭详情」和「家庭设备清单」的原始回包整段返回。
    /// 设备同步出问题时先看这里，不要靠猜字段名。
    /// </summary>
    internal static async Task<JsonObject> DumpAsync(CancellationToken ct)
    {
        var map = ThirdPartyCredentialStore.Load("roborock");
        string Value(string key) => map.TryGetValue(key, out var v) ? v : "";

        var baseUrl = Value("base") is { Length: > 0 } saved ? saved : BaseUrls[0];
        var account = Value("email");
        var dump = new JsonObject
        {
            ["account"] = account,
            ["base"] = baseUrl,
            ["hasToken"] = Value("token").Length > 0,
            ["homeId"] = Value("home_id"),
            ["deviceIds"] = Value("devices"),
        };
        if (Value("token").Length == 0) return dump;

        dump["getHomeDetail"] = await RawAsync(baseUrl, "/api/v1/getHomeDetail", account, ct,
            new Dictionary<string, string> { ["Authorization"] = Value("token") });

        var user = new RoborockUserData
        {
            Token = Value("token"), U = Value("u"), S = Value("s"), H = Value("h"), A = Value("a"),
            BaseUrl = baseUrl,
        };
        if (int.TryParse(Value("home_id"), out var homeId) && homeId > 0 && user.A.Length > 0)
        {
            var path = $"/v3/user/homes/{homeId}";
            dump["homesV3"] = await RawAsync(user.A, path, "", ct,
                new Dictionary<string, string> { ["Authorization"] = Hawk(user, path, null) });
        }
        return dump;
    }

    /// <summary>发一次 GET，原样返回响应文本（探针用，不做 JSON 解析）。</summary>
    private static async Task<string> RawAsync(
        string baseUrl, string path, string email, CancellationToken ct,
        Dictionary<string, string> headers)
    {
        try
        {
            using var response = await SendAsync(() =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, baseUrl.TrimEnd('/') + path);
                request.Headers.TryAddWithoutValidation("header_clientid", ClientId(email.Length > 0 ? email : "probe"));
                foreach (var (key, value) in headers)
                    request.Headers.TryAddWithoutValidation(key, value);
                return request;
            }, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            return $"HTTP {(int)response.StatusCode}\n{(text.Length <= 4000 ? text : text[..4000] + "…")}";
        }
        catch (Exception ex) when (ex is RoborockCloudException or HttpRequestException or TaskCanceledException)
        {
            return "ERROR " + ex.Message;
        }
    }

    /// <summary>Hawk 签名头；参数与载荷都参与签名，缺失时按空串参与（与官方实现一致）。</summary>
    private static string Hawk(
        RoborockUserData user, string path, Dictionary<string, string>? query, string? body = null)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var nonce = NewNonce();
        var paramsHash = HashPairs(query);
        var payloadHash = body == null ? "" : Md5Hex(body);
        var prestr = string.Join(":",
            user.U, user.S, nonce, timestamp.ToString(), Md5Hex(path), paramsHash, payloadHash);
        var mac = Convert.ToBase64String(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(user.H), Encoding.UTF8.GetBytes(prestr)));
        return $"Hawk id=\"{user.U}\",s=\"{user.S}\",ts=\"{timestamp}\",nonce=\"{nonce}\",mac=\"{mac}\"";
    }

    private static string HashPairs(Dictionary<string, string>? values)
    {
        if (values == null || values.Count == 0) return "";
        var joined = string.Join("&", values.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => $"{kv.Key}={kv.Value}"));
        return Md5Hex(joined);
    }

    private static async Task<JsonObject?> RequestAsync(
        HttpMethod method, string baseUrl, string path,
        Dictionary<string, string>? query, string email,
        CancellationToken ct, Dictionary<string, string>? extraHeaders = null)
    {
        var url = baseUrl.TrimEnd('/') + path;
        if (query is { Count: > 0 })
            url += "?" + string.Join("&", query.Select(kv =>
                $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));

        using var response = await SendAsync(() =>
        {
            var request = new HttpRequestMessage(method, url);
            request.Headers.TryAddWithoutValidation("header_clientid", ClientId(email));
            if (extraHeaders != null)
                foreach (var (key, value) in extraHeaders)
                    request.Headers.TryAddWithoutValidation(key, value);
            return request;
        }, ct);

        var text = await response.Content.ReadAsStringAsync(ct);
        try
        {
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            throw new RoborockCloudException(
                $"云端返回了非 JSON 内容（HTTP {(int)response.StatusCode}）：{Clip(text)}");
        }
    }

    /// <summary>
    /// 先直连，失败再回退系统代理；都不行就把最内层的真实原因带出来
    /// （TLS 握手失败、DNS 污染这类问题，外层消息只有一句英文，不给内层没法查）。
    /// </summary>
    private static async Task<HttpResponseMessage> SendAsync(
        Func<HttpRequestMessage> factory, CancellationToken ct)
    {
        try
        {
            using var request = factory();
            return await Direct.SendAsync(request, ct);
        }
        catch (HttpRequestException direct)
        {
            try
            {
                using var request = factory();
                return await WithSystemProxy.SendAsync(request, ct);
            }
            catch (HttpRequestException proxied)
            {
                throw new RoborockCloudException(
                    $"连不上石头云：{RootMessage(proxied)}（直连：{RootMessage(direct)}）");
            }
        }
    }

    /// <summary>取异常链最内层的消息，只保留一句。</summary>
    private static string RootMessage(Exception ex)
    {
        var current = ex;
        while (current.InnerException != null) current = current.InnerException;
        var text = current.Message.Trim();
        return text.Length <= 160 ? text : text[..160] + "…";
    }

    private static string ClientId(string email)
    {
        var digest = MD5.HashData(Encoding.UTF8.GetBytes(email + DeviceIdentifier));
        return Convert.ToBase64String(digest);
    }

    private static string Md5Hex(string value) =>
        Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static int Code(JsonObject response) => Int(response, "code") ?? -1;

    private static string Describe(JsonObject response)
    {
        var message = Str(response, "msg");
        var code = Int(response, "code");
        if (message.Length == 0) message = "未知错误";
        return code.HasValue ? $"{message}（错误码 {code}）" : message;
    }

    private static string Str(JsonObject? obj, string key) =>
        obj?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    private static int? Int(JsonObject? obj, string key) =>
        obj?[key] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    private static string Clip(string text) =>
        text.Length <= 160 ? text : text[..160] + "…";
}
