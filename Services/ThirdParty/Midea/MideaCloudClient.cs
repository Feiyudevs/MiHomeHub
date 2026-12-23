// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services.ThirdParty.Midea;

internal sealed class MideaCloudException : Exception
{
    public MideaCloudException(string message) : base(message) { }
}

/// <summary>
/// 美居云端的一台设备档案：真实市售型号只有云端知道，局域网发现拿到的是类型码 + sn8。
/// <paramref name="ImageUrl"/> 目前恒为 null——官方没有逐台设备下发图片的接口。
/// </summary>
internal sealed record MideaCloudAppliance(
    long ApplianceCode,
    string Name,
    int ApplianceType,
    string Sn8,
    string ProductModel,
    string RoomName,
    bool Online,
    string? ImageUrl);

/// <summary>
/// 美居云端的最小实现（调研文档 2.2「云只做两件事」）：登录一次，按设备号取 {token, key}。
/// <para>
/// 只对齐国内美居（appId 900）。签名规则照公开实现 midea_ac_lan 的 <c>MeijuCloud</c>：
/// HMAC-SHA256(hmac_key, iot_key + 请求体 JSON + random)。客户端本身不留任何凭据，
/// 落盘（由 <see cref="ThirdPartyCredentialStore"/> 加密）的是每台设备的 token / key，
/// 以及登录成功后的账号与密码——只用于下次打开设置页回填。
/// </para>
/// <para>
/// 若服务端要求验证码或风控拦截，会直接抛错，不做自动重试——反复试错会锁账号。
/// </para>
/// </summary>
internal sealed class MideaCloudClient : IDisposable
{
    private const string ApiUrl = "https://mp-prod.smartmidea.net/mas/v5/app/proxy?alias=";
    private const string AppId = "900";
    private const string AppKey = "46579c15";
    private const string LoginKey = "ad0ee21d48a64bf49f4fb583ab76e799";

    // 这两个不是随机串：由大整数转十六进制再按 ASCII 读，和公开实现一致
    private static readonly string IotKey = BigIntToAscii("9795516279659324117647275084689641883661667");
    private static readonly string HmacKey = BigIntToAscii("117390035944627627450677220413733956185864939010425");

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(12) };

    public string? AccessToken { get; private set; }

    /// <summary>第一次见到的设备档案字段名（排障用：确认服务端到底给了哪些字段）。</summary>
    public List<string> LastFieldNames { get; } = new();

    /// <summary>账号指纹：美居要求 deviceId 由账号派生，用来区分设备而不是标识用户。</summary>
    public static string DeviceIdOf(string account)
    {
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes($"Hello, {account}!"));
        return Convert.ToHexString(hash).ToLowerInvariant()[..16];
    }

    /// <summary>登录密码字段：sha256(loginId + sha256(password) + loginKey)。</summary>
    public static string EncryptPassword(string loginId, string password)
    {
        var inner = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(password))).ToLowerInvariant();
        var outer = SHA256.HashData(Encoding.ASCII.GetBytes(loginId + inner + LoginKey));
        return Convert.ToHexString(outer).ToLowerInvariant();
    }

    /// <summary>iam 密码字段：md5(md5(password))。</summary>
    public static string EncryptIamPassword(string password)
    {
        var inner = Convert.ToHexString(MD5.HashData(Encoding.ASCII.GetBytes(password))).ToLowerInvariant();
        return Convert.ToHexString(MD5.HashData(Encoding.ASCII.GetBytes(inner))).ToLowerInvariant();
    }

    /// <summary>请求签名：HMAC-SHA256(hmacKey, iotKey + 请求体 + random)。</summary>
    public static string Sign(string body, string random)
    {
        using var hmac = new HMACSHA256(Encoding.ASCII.GetBytes(HmacKey));
        var hash = hmac.ComputeHash(Encoding.ASCII.GetBytes(IotKey + body + random));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>局域网取 token 用的 udpid：sha256(设备号 6 字节) 前后半异或。两种字节序都要试。</summary>
    public static string UdpId(long applianceId, int method)
    {
        var bytes = new byte[6];
        for (var i = 0; i < 6; i++)
        {
            var shift = method == 1 ? (5 - i) * 8 : i * 8;
            bytes[i] = (byte)((applianceId >> shift) & 0xFF);
        }

        var hash = SHA256.HashData(bytes);
        var result = new byte[16];
        for (var i = 0; i < 16; i++) result[i] = (byte)(hash[i] ^ hash[i + 16]);
        return Convert.ToHexString(result).ToLowerInvariant();
    }

    public async Task LoginAsync(string account, string password, CancellationToken ct)
    {
        var deviceId = DeviceIdOf(account);
        var loginId = await GetLoginIdAsync(account, ct)
            ?? throw new MideaCloudException("账号不存在或服务端未返回 loginId");

        var stamp = DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var body = new JsonObject
        {
            ["iotData"] = new JsonObject
            {
                ["clientType"] = 1,
                ["deviceId"] = deviceId,
                ["iampwd"] = EncryptIamPassword(password),
                ["iotAppId"] = AppId,
                ["loginAccount"] = account,
                ["password"] = EncryptPassword(loginId, password),
                ["reqId"] = RandomHex(16),
                ["stamp"] = stamp,
            },
            ["data"] = new JsonObject
            {
                ["appKey"] = AppKey,
                ["deviceId"] = deviceId,
                ["platform"] = 2,
            },
            ["timestamp"] = stamp,
            ["stamp"] = stamp,
        };

        var data = await PostAsync("/mj/user/login", body, ct)
            ?? throw new MideaCloudException("登录被拒绝（账号、密码或风控验证）");

        AccessToken = data["mdata"]?["accessToken"]?.GetValue<string>()
            ?? throw new MideaCloudException("登录成功但没有 accessToken");
    }

    // 服务端偶尔不给某台设备下发专属密钥（常见于洗衣机 / 干衣机 / 蒸烤箱），
    // 这时美居统一发一对公共密钥（上游实现里的 method 99），退回它才连得上 V3 家电
    private const string DefaultTokenHex =
        "ee755a84a115703768bcc7c6c13d3d629aa416f1e2fd798beb9f78cbb1381d09" +
        "1cc245d7b063aad2a900e5b498fbd936c811f5d504b2e656d4f33b3bbc6d1da3";

    private const string DefaultKeyHex =
        "ed37bd31558a4b039aaf4e7a7a59aa7a75fd9101682045f69baf45d28380ae5c";

    /// <summary>公共密钥对（上游 method 99）：部分家电云端不下发专属密钥，退回它才对得上。</summary>
    public static (byte[] Token, byte[] Key) DefaultPair()
        => (MideaCrypto.FromHex(DefaultTokenHex), MideaCrypto.FromHex(DefaultKeyHex));

    /// <summary>
    /// 取一台设备的全部候选 {token, key}：云端下发的所有匹配项（两种 udpid 字节序 + 各家庭 / v1 应答）
    /// 排前面，公共密钥对永远兜底排最后。设备握手只认其中一对时由局域网连接逐个试（对照 midea-local：
    /// 云端按 method 1 / 2 可能同时返回两对，只拿第一对会让部分洗衣机 / 干衣机一直握手失败、被判离线）。
    /// <para>
    /// 美居从 2026-08 起停用了 /v1/iot/secure/getToken（应答 40404 访问地址不存在），
    /// 现在只能走 /v2/iot/secure/getToken：必须带 homegroupId，applianceCodes 也要是数组。
    /// </para>
    /// </summary>
    public async Task<List<(byte[] Token, byte[] Key)>> GetTokenCandidatesAsync(long applianceId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(AccessToken))
            throw new MideaCloudException("还没有登录美居账号");

        var candidates = new List<(byte[] Token, byte[] Key)>();
        void AddRange(IEnumerable<(byte[] Token, byte[] Key)> pairs)
        {
            foreach (var pair in pairs)
                if (!candidates.Any(c => c.Token.AsSpan().SequenceEqual(pair.Token)
                                         && c.Key.AsSpan().SequenceEqual(pair.Key)))
                    candidates.Add(pair);
        }

        string? lastError = null;
        List<string> homes;
        try
        {
            homes = await GetHomeIdsAsync(ct);
        }
        catch (MideaCloudException ex)
        {
            homes = new List<string>();
            lastError = ex.Message;
        }

        // v2：密钥按家庭下发，逐个家庭把返回的候选都收下来
        var v2Answered = false;
        foreach (var homeId in homes)
        {
            try
            {
                var pairs = await TryGetTokenCandidatesAsync(applianceId, "/v2/iot/secure/getToken", homeId, ct);
                v2Answered = true;
                AddRange(pairs);
            }
            catch (MideaCloudException ex)
            {
                lastError = ex.Message;
            }
        }

        // 兜底：还在用 v1 的部署（applianceCodes 是裸字符串）
        try
        {
            var pairs = await TryGetTokenCandidatesAsync(applianceId, "/v1/iot/secure/getToken", null, ct);
            AddRange(pairs);
        }
        catch (MideaCloudException ex)
        {
            lastError ??= ex.Message;
        }

        // 公共密钥对（method 99）永远作为最后一个候选：
        // 洗衣机 / 干衣机 / 蒸烤箱这类家电云端经常不给专属密钥，也有给了专属密钥但设备只认公共对的情况；
        // 握手阶段不匹配只会失败，不会写坏任何东西。
        var hasCloud = candidates.Count > 0;
        AddRange(new[] { DefaultPair() });
        if (!hasCloud)
            DesktopLog.Write($"midea token: device={applianceId} no device-specific key, fallback to default pair ({lastError ?? (v2Answered ? "empty tokenlist" : "no home")})");
        return candidates;
    }

    /// <summary>取首选的一对密钥（兼容旧调用方）：没有专属密钥时就是公共密钥对。</summary>
    public async Task<(byte[] Token, byte[] Key)?> GetTokenAsync(long applianceId, CancellationToken ct)
    {
        var candidates = await GetTokenCandidatesAsync(applianceId, ct);
        return candidates.Count > 0 ? candidates[0] : null;
    }

    /// <summary>家庭列表：v2 取密钥必须带 homegroupId。</summary>
    private async Task<List<string>> GetHomeIdsAsync(CancellationToken ct)
    {
        var data = await PostAsync("/v1/homegroup/list/get", new JsonObject(), ct);
        var homes = new List<string>();
        if (data?["homeList"] is not JsonArray list) return homes;
        foreach (var home in list)
        {
            var id = home?["homegroupId"]?.ToString();
            if (!string.IsNullOrEmpty(id)) homes.Add(id);
        }
        return homes;
    }

    /// <summary>
    /// 按两种 udpid 字节序各要一次。<paramref name="homegroupId"/> 为 null 表示走 v1，
    /// 此时 applianceCodes 传裸字符串（v2 传字符串会被判 1002 参数错误）。
    /// </summary>
    private async Task<List<(byte[] Token, byte[] Key)>> TryGetTokenCandidatesAsync(
        long applianceId, string endpoint, string? homegroupId, CancellationToken ct)
    {
        var result = new List<(byte[] Token, byte[] Key)>();
        var code = applianceId.ToString(CultureInfo.InvariantCulture);
        for (var method = 1; method <= 2; method++)
        {
            var udpId = UdpId(applianceId, method);
            var body = new JsonObject { ["udpid"] = udpId };
            if (homegroupId == null)
            {
                body["applianceCodes"] = code;
            }
            else
            {
                body["homegroupId"] = homegroupId;
                body["applianceCodes"] = new JsonArray { code };
            }

            var data = await PostAsync(endpoint, body, ct);
            if (data?["tokenlist"] is not JsonArray list) continue;

            foreach (var item in list)
            {
                if (!string.Equals(item?["udpId"]?.GetValue<string>(), udpId, StringComparison.OrdinalIgnoreCase))
                    continue;
                var token = MideaCrypto.FromHex(item?["token"]?.GetValue<string>() ?? "");
                var key = MideaCrypto.FromHex(item?["key"]?.GetValue<string>() ?? "");
                if (token.Length > 0 && key.Length > 0) result.Add((token, key));
            }
        }

        return result;
    }

    /// <summary>
    /// 拉取账号下的设备档案：真实市售型号（productModel）、房间，以及服务端若下发的图片地址。
    /// <para>
    /// 美居云端把机型渲染图放在<b>客户端资源</b>里，设备列表本身只有型号 / 类型 / 房间这类档案字段，
    /// 没有逐台设备的图片（这是官方接口的实际边界，不是没找全）。这里仍然把图片字段扫一遍：
    /// 服务端哪天补上，卡片就能直接用，不用再改代码。
    /// </para>
    /// </summary>
    public async Task<List<MideaCloudAppliance>> GetAppliancesAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(AccessToken))
            throw new MideaCloudException("还没有登录美居账号");

        var result = new List<MideaCloudAppliance>();

        // 家庭维度：能顺手带出房间名，投影后房间归属不用再猜
        try
        {
            var data = await PostAsync("/v1/appliance/home/list/get", new JsonObject(), ct);
            if (data?["homeList"] is JsonArray homes)
            {
                foreach (var home in homes)
                {
                    if (home?["roomList"] is not JsonArray rooms) continue;
                    foreach (var room in rooms)
                    {
                        var roomName = room?["roomName"]?.ToString() ?? "";
                        if (room?["applianceList"] is not JsonArray appliances) continue;
                        foreach (var item in appliances) AddAppliance(result, item, roomName);
                    }
                }
            }
        }
        catch (MideaCloudException)
        {
            // 某些账号/改版没有家庭分组，退回下面的账号维度
        }

        // 账号维度兜底：设备不在家庭里时只有这一条路
        if (result.Count == 0)
        {
            var data = await PostAsync("/v1/appliance/user/list/get", new JsonObject(), ct);
            if (data?["list"] is JsonArray list)
            {
                foreach (var item in list) AddAppliance(result, item, "");
            }
        }

        return result;
    }

    private void AddAppliance(List<MideaCloudAppliance> into, JsonNode? item, string roomName)
    {
        if (item is not JsonObject obj) return;
        var codeText = obj["applianceCode"]?.ToString();
        if (!long.TryParse(codeText, out var code) || code <= 0) return;

        // 第一次见到的设备记一份字段清单，排障时能确认服务端到底给了什么
        if (LastFieldNames.Count == 0)
            foreach (var (key, _) in obj) LastFieldNames.Add(key);

        var name = obj["name"]?.ToString();
        if (string.IsNullOrWhiteSpace(name)) name = obj["applianceName"]?.ToString();

        var onlineText = obj["online"]?.ToString() ?? obj["onlineStatus"]?.ToString() ?? "1";

        into.Add(new MideaCloudAppliance(
            code,
            name?.Trim() ?? "",
            (int)ParseInt(obj["type"] ?? obj["applianceType"]),
            obj["sn8"]?.ToString() ?? "",
            FirstNonEmpty(obj["productModel"], obj["modelNumber"], obj["model"]),
            roomName,
            onlineText is "1" or "true" or "True",
            FindImageUrl(obj)));
    }

    /// <summary>
    /// 设备档案里第一个像图片的字段（pic / image / icon / photo / logo）。
    /// 现在是空，留着是为了服务端补字段时自动生效。
    /// </summary>
    private static string? FindImageUrl(JsonObject obj)
    {
        foreach (var (key, value) in obj)
        {
            if (value is not JsonValue jv) continue;
            var lower = key.ToLowerInvariant();
            if (!lower.Contains("pic") && !lower.Contains("image") && !lower.Contains("icon")
                && !lower.Contains("photo") && !lower.Contains("logo")) continue;
            var url = jv.TryGetValue<string>(out var s) ? s?.Trim() : null;
            if (string.IsNullOrEmpty(url)) continue;
            if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return url;
        }
        return null;
    }

    private static string FirstNonEmpty(params JsonNode?[] nodes)
    {
        foreach (var node in nodes)
        {
            var text = node?.ToString()?.Trim();
            if (!string.IsNullOrEmpty(text) && text != "0") return text;
        }
        return "";
    }

    private static long ParseInt(JsonNode? node)
    {
        var text = node?.ToString();
        return long.TryParse(text, out var value) ? value : 0;
    }

    private async Task<string?> GetLoginIdAsync(string account, CancellationToken ct)
    {
        var body = new JsonObject { ["loginAccount"] = account };
        var data = await PostAsync("/v1/user/login/id/get", body, ct);
        return data?["loginId"]?.GetValue<string>();
    }

    /// <summary>统一 POST：补 reqId / stamp、算签名、只接受 code=0，其余按失败抛出原因。</summary>
    private async Task<JsonNode?> PostAsync(string endpoint, JsonObject body, CancellationToken ct)
    {
        body["reqId"] ??= RandomHex(16);
        body["stamp"] ??= DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);

        var dump = body.ToJsonString();
        var random = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

        using var request = new HttpRequestMessage(HttpMethod.Post, ApiUrl + endpoint)
        {
            Content = new StringContent(dump, Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("secretVersion", "1");
        request.Headers.TryAddWithoutValidation("sign", Sign(dump, random));
        request.Headers.TryAddWithoutValidation("random", random);
        if (!string.IsNullOrEmpty(AccessToken))
            request.Headers.TryAddWithoutValidation("accessToken", AccessToken);

        string raw;
        try
        {
            using var response = await _http.SendAsync(request, ct);
            raw = await response.Content.ReadAsStringAsync(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new MideaCloudException($"连不上美居服务：{ex.Message}");
        }

        JsonNode? node;
        try { node = JsonNode.Parse(raw); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException)
        {
            throw new MideaCloudException("美居返回的不是 JSON，可能被网关拦截");
        }

        var code = node?["code"]?.ToString();
        if (code != "0")
        {
            var message = node?["msg"]?.GetValue<string>() ?? "未知错误";
            throw new MideaCloudException($"美居返回 {code}：{message}");
        }

        return node?["data"];
    }

    private static string RandomHex(int bytes) =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    /// <summary>大整数 → 十六进制字符串 → 按 ASCII 取字节。</summary>
    private static string BigIntToAscii(string decimalText)
    {
        var value = BigInteger.Parse(decimalText, CultureInfo.InvariantCulture);
        var hex = value.ToString("x", CultureInfo.InvariantCulture);
        if (hex.Length % 2 == 1) hex = "0" + hex;
        return Encoding.ASCII.GetString(Convert.FromHexString(hex));
    }

    public void Dispose() => _http.Dispose();
}
