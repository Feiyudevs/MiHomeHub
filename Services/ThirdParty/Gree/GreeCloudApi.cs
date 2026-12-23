// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MiHomeHub.Services.ThirdParty.Gree;

/// <summary>格力云接口 / 连接异常（登录失败、接口返回错误、超时等）。</summary>
internal sealed class GreeCloudException : Exception
{
    public GreeCloudException(string message) : base(message) { }
    public GreeCloudException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>格力云区域：REST 地址与 MQTT Broker 一一对应。</summary>
internal sealed record GreeCloudRegion(string Key, string Label, string ApiBase, string MqttHost)
{
    public static readonly GreeCloudRegion[] All =
    {
        new("cn", "中国区", "https://grih.gree.com", "mqtt.gree.com"),
        new("eu", "欧洲", "https://eugrih.gree.com", "mqtt-eu.gree.com"),
        new("na", "北美", "https://nagrih.gree.com", "mqtt-na.gree.com"),
        new("sa", "南美", "https://sagrih.gree.com", "mqtt-sa.gree.com"),
        new("hk", "东南亚 / 香港", "https://hkgrih.gree.com", "mqtt-hk.gree.com"),
        new("au", "澳大利亚", "https://augrih.gree.com", "mqtt-au.gree.com"),
        new("in", "印度", "https://ingrih.gree.com", "mqtt-in.gree.com"),
        new("me", "中东", "https://megrih.gree.com", "mqtt-me.gree.com"),
        new("ru", "俄罗斯", "https://rugrih.gree.com", "mqtt-ru.gree.com"),
    };

    public static GreeCloudRegion Resolve(string? key) =>
        All.FirstOrDefault(r => string.Equals(r.Key, key, StringComparison.OrdinalIgnoreCase)) ?? All[0];
}

/// <summary>格力云设备记录（GetHomes → GetDevsInRoomsOfHomeV2 的原始字段）。</summary>
internal sealed class GreeCloudDeviceInfo
{
    public string Name { get; init; } = "";
    public string Mac { get; init; } = "";
    public string RawMac { get; init; } = "";
    public string Key { get; init; } = "";
    public string Model { get; init; } = "";
    public string Version { get; init; } = "";
    public bool Online { get; init; } = true;
    public string ParentMac { get; init; } = "";
    public string Mid { get; init; } = "";
    public string RoomName { get; init; } = "";
    public string HomeName { get; init; } = "";
}

/// <summary>QueryOnline 返回的旧网关地址（协议版本 &lt; 3.2 的 Wi-Fi 模块走这里）。</summary>
internal sealed record GreeCloudGatewayServer(string Host, int Port, bool Ssl);

/// <summary>
/// 格力云 REST 客户端（Gree+ 账号）：登录 → 家庭 → 房间内设备 → QueryOnline。
/// <para>
/// 报文格式对照 davo22/homeassistant-gree-cloud 的 <c>cloud_api.py</c>：
/// 外层 JSON <c>{api:{appId,r,t,vc}, datVc, ...payload}</c>，AES-128-ECB/PKCS7 加密成 base64
/// POST 到 <c>{base}{endpoint}</c>，响应同样解密 <c>enRes</c>。常量是 Gree+ App 的公开固定值。
/// </para>
/// </summary>
internal sealed class GreeCloudApi : IDisposable
{
    private const string AppIdConst = "4920681951525131286";
    private const string AppHashConst = "0fa513124aa97781d1f3f40d61ca1a89";
    private static readonly byte[] AesKey = Encoding.ASCII.GetBytes("#G$&^jgfujy6ujxt");

    private readonly HttpClient _http;
    private readonly string _base;

    public long UserId { get; private set; }
    public string Token { get; private set; } = "";
    public string Account { get; private set; } = "";
    public string Password { get; private set; } = "";
    public GreeCloudRegion Region { get; }

    public GreeCloudApi(GreeCloudRegion region)
    {
        Region = region;
        _base = region.ApiBase;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
    }

    public async Task LoginAsync(string account, string password, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var t = now.ToString("yyyy-MM-dd HH:mm:ss");
        var h = Md5(Md5(password) + password);
        var psw = Md5(h + t);
        var payload = new JsonObject
        {
            ["psw"] = psw,
            ["t"] = t,
            ["user"] = account,
        };
        var data = await SendAsync("/App/UserLoginV2", payload, new[] { "user", "psw", "t" }, now, ct);
        if (HasErrorCode(data, out var err)) throw new GreeCloudException($"格力账号登录失败：{err}");

        var (uid, token) = ExtractUidToken(data);
        if (uid <= 0 || string.IsNullOrEmpty(token))
            throw new GreeCloudException("格力账号登录失败：响应里没有 uid / token");

        UserId = uid;
        Token = token;
        Account = account;
        Password = password;
    }

    public async Task<List<(string Id, string Name)>> GetHomesAsync(CancellationToken ct)
    {
        EnsureLoggedIn();
        var now = DateTime.UtcNow;
        var payload = new JsonObject
        {
            ["token"] = Token,
            ["uid"] = UserId,
        };
        var data = await SendAsync("/App/GetHomes", payload, new[] { "token", "uid" }, now, ct);
        if (HasErrorCode(data, out var err)) throw new GreeCloudException($"格力云获取家庭失败：{err}");

        var homes = new List<(string, string)>();
        var node = data["home"];
        var items = AsArray(node);
        foreach (var h in items)
        {
            if (h is not JsonObject ho) continue;
            var id = AsString(ho["id"]);
            if (id.Length == 0) continue;
            homes.Add((id, AsString(ho["name"]).Trim()));
        }
        return homes;
    }

    public async Task<List<GreeCloudDeviceInfo>> GetDevicesAsync(string homeId, string homeName, CancellationToken ct)
    {
        EnsureLoggedIn();
        var now = DateTime.UtcNow;
        // homeId 在协议里按字符串参与 datVc 签名；服务端返回的是数字，这里原样写回数字/字符串皆可
        JsonNode homeIdNode = long.TryParse(homeId, out var homeLong)
            ? JsonValue.Create(homeLong)
            : JsonValue.Create(homeId);
        var payload = new JsonObject
        {
            ["token"] = Token,
            ["homeId"] = homeIdNode,
            ["uid"] = UserId,
        };
        var data = await SendAsync("/App/GetDevsInRoomsOfHomeV2", payload, new[] { "token", "uid", "homeId" }, now, ct);
        if (HasErrorCode(data, out var err)) throw new GreeCloudException($"格力云获取设备失败：{err}");

        var result = new List<GreeCloudDeviceInfo>();
        foreach (var room in AsArray(data["rooms"]))
        {
            if (room is not JsonObject ro) continue;
            var roomName = AsString(ro["name"]).Trim();
            foreach (var dev in AsArray(ro["devs"]))
            {
                if (dev is not JsonObject d) continue;
                var name = AsString(d["name"]).Trim();
                var rawMac = AsString(d["mac"]).Trim();
                var mac = GreeClient.CanonicalMac(rawMac);
                var key = AsString(d["key"]).Trim();
                if (mac.Length == 0 || key.Length == 0) continue;
                result.Add(new GreeCloudDeviceInfo
                {
                    Name = name,
                    Mac = mac,
                    RawMac = rawMac,
                    Key = key,
                    Model = AsString(d["model"]).Trim(),
                    Version = AsString(d["ver"]).Trim(),
                    Online = AsBool(d["online"], true),
                    ParentMac = GreeClient.CanonicalMac(AsString(d["pmac"]).Trim()),
                    Mid = AsString(d["mid"]).Trim(),
                    RoomName = roomName,
                    HomeName = homeName,
                });
            }
        }
        return result;
    }

    public async Task<Dictionary<string, GreeCloudGatewayServer>> QueryOnlineAsync(IEnumerable<string> macs, CancellationToken ct)
    {
        EnsureLoggedIn();
        var now = DateTime.UtcNow;
        var macArr = new JsonArray();
        foreach (var mac in macs) macArr.Add(mac);
        var payload = new JsonObject
        {
            ["token"] = Token,
            ["uid"] = UserId,
            ["macs"] = macArr,
        };
        var data = await SendAsync("/App/QueryOnline", payload, new[] { "token", "uid", "macs" }, now, ct);
        if (HasErrorCode(data, out var err)) throw new GreeCloudException($"格力云查询在线失败：{err}");

        var result = new Dictionary<string, GreeCloudGatewayServer>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in AsArray(data["online"]))
        {
            if (entry is not JsonObject eo) continue;
            var svr = AsString(eo["svr"]);
            var colon = svr.LastIndexOf(':');
            if (colon <= 0 || colon >= svr.Length - 1) continue;
            if (!int.TryParse(svr[(colon + 1)..], out var port)) continue;
            var mac = GreeClient.CanonicalMac(AsString(eo["mac"]));
            if (mac.Length == 0) continue;
            result[mac] = new GreeCloudGatewayServer(svr[..colon], port, AsBool(eo["isSSL"], false));
        }
        return result;
    }

    /// <summary>取全部家庭的设备并做去重：被别的记录当网关（pmac）的模块记录丢弃；同 key 优先留 MAC 以 00 结尾的长号。</summary>
    public async Task<List<GreeCloudDeviceInfo>> GetAllDevicesAsync(CancellationToken ct)
    {
        var all = new List<GreeCloudDeviceInfo>();
        var homes = await GetHomesAsync(ct);
        foreach (var (id, name) in homes)
        {
            var devices = await GetDevicesAsync(id, name, ct);
            all.AddRange(devices);
        }
        return FilterDuplicateDevices(all);
    }

    internal static List<GreeCloudDeviceInfo> FilterDuplicateDevices(List<GreeCloudDeviceInfo> devices)
    {
        var parentMacs = new HashSet<string>(
            devices.Where(d => d.ParentMac.Length > 0).Select(d => d.ParentMac),
            StringComparer.OrdinalIgnoreCase);
        var candidates = devices.Where(d => d.Mac.Length > 0 && !parentMacs.Contains(d.Mac)).ToList();

        var filtered = new List<GreeCloudDeviceInfo>();
        foreach (var group in candidates.GroupBy(d => d.Key, StringComparer.Ordinal))
        {
            var list = group.ToList();
            if (list.Count == 1)
            {
                filtered.Add(list[0]);
                continue;
            }
            var with00 = list.Where(d => d.Mac.EndsWith("00", StringComparison.OrdinalIgnoreCase) && d.Mac.Length > 12).ToList();
            filtered.AddRange(with00.Count > 0 ? with00 : list);
        }
        return filtered;
    }

    private void EnsureLoggedIn()
    {
        if (UserId <= 0 || string.IsNullOrEmpty(Token))
            throw new GreeCloudException("格力云账号尚未登录");
    }

    private async Task<JsonObject> SendAsync(
        string endpoint, JsonObject payload, string[] hashProps, DateTime utcNow, CancellationToken ct)
    {
        var t = utcNow.ToString("yyyy-MM-dd HH:mm:ss");
        var r = new DateTimeOffset(utcNow).ToUnixTimeSeconds();
        var vc = Md5($"{AppIdConst}_{AppHashConst}_{t}_{r}");

        var props = new List<string>();
        foreach (var prop in hashProps)
        {
            var node = payload[prop];
            if (node is JsonArray arr)
                props.Add(string.Join("_", arr.Select(x => AsString(x))));
            else
                props.Add(AsString(node));
        }
        var datVc = Md5($"{AppHashConst}_{string.Join("_", props)}");

        var body = new JsonObject
        {
            ["api"] = new JsonObject
            {
                ["appId"] = AppIdConst,
                ["r"] = r,
                ["t"] = t,
                ["vc"] = vc,
            },
            ["datVc"] = datVc,
        };
        foreach (var (key, value) in payload)
            body[key] = value?.DeepClone();

        var plain = body.ToJsonString();
        var encrypted = EncryptEcb(plain);
        var base64 = Convert.ToBase64String(encrypted);

        using var req = new HttpRequestMessage(HttpMethod.Post, _base + endpoint);
        req.Headers.TryAddWithoutValidation("Gaen1", "5ac2bdf935bcca70");
        req.Headers.TryAddWithoutValidation("Charset", "utf-8");
        req.Content = new StringContent(base64, Encoding.UTF8);
        req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-www-form-urlencoded");

        string text;
        try
        {
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                throw new GreeCloudException($"格力云接口 HTTP {(int)resp.StatusCode}");
            text = await resp.Content.ReadAsStringAsync(ct);
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException) && !ct.IsCancellationRequested)
        {
            throw new GreeCloudException("连接格力云失败，请检查网络", ex);
        }

        JsonNode? outer;
        try { outer = JsonNode.Parse(text); }
        catch { throw new GreeCloudException("格力云返回了无法解析的数据"); }
        var enRes = outer?["enRes"]?.GetValue<string>();
        if (string.IsNullOrEmpty(enRes))
            throw new GreeCloudException("格力云返回缺少 enRes");

        byte[] cipher;
        try { cipher = Convert.FromBase64String(enRes); }
        catch { throw new GreeCloudException("格力云返回密文损坏"); }

        string plainResp;
        try { plainResp = DecryptEcb(cipher); }
        catch { throw new GreeCloudException("格力云返回解密失败"); }

        try { return JsonNode.Parse(plainResp) as JsonObject ?? new JsonObject(); }
        catch { throw new GreeCloudException("格力云返回内容无法解析"); }
    }

    private static (long Uid, string Token) ExtractUidToken(JsonObject data)
    {
        JsonNode? uidNode = data["uid"];
        JsonNode? tokenNode = data["token"];
        if (uidNode is null && data["data"] is JsonObject inner)
        {
            uidNode = inner["uid"];
            tokenNode = inner["token"];
        }
        long uid = 0;
        var uidText = AsString(uidNode);
        if (uidText.Length > 0) long.TryParse(uidText, out uid);
        return (uid, AsString(tokenNode));
    }

    private static bool HasErrorCode(JsonObject data, out string message)
    {
        message = "";
        var rNode = data["r"];
        if (rNode is null) return false;
        var rText = AsString(rNode);
        if (rText.Length == 0 || rText == "200") return false;
        var msg = AsString(data["msg"]);
        message = string.IsNullOrWhiteSpace(msg) ? $"错误码 {rText}" : msg;
        return true;
    }

    private static byte[] EncryptEcb(string plain)
    {
        using var aes = Aes.Create();
        aes.Key = AesKey;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.PKCS7;
        using var enc = aes.CreateEncryptor();
        var data = Encoding.UTF8.GetBytes(plain);
        return enc.TransformFinalBlock(data, 0, data.Length);
    }

    private static string DecryptEcb(byte[] cipher)
    {
        using var aes = Aes.Create();
        aes.Key = AesKey;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.PKCS7;
        using var dec = aes.CreateDecryptor();
        var data = dec.TransformFinalBlock(cipher, 0, cipher.Length);
        return Encoding.UTF8.GetString(data);
    }

    private static string Md5(string input)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string AsString(JsonNode? node)
    {
        if (node is null) return "";
        if (node is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) return s;
            if (v.TryGetValue<long>(out var l)) return l.ToString();
            if (v.TryGetValue<double>(out var d)) return d.ToString("0.###");
            if (v.TryGetValue<bool>(out var b)) return b ? "true" : "false";
            return v.ToJsonString().Trim('"');
        }
        return node.ToJsonString();
    }

    private static bool AsBool(JsonNode? node, bool fallback)
    {
        if (node is not JsonValue v) return fallback;
        if (v.TryGetValue<bool>(out var b)) return b;
        if (v.TryGetValue<long>(out var l)) return l != 0;
        if (v.TryGetValue<double>(out var d)) return d != 0;
        if (v.TryGetValue<string>(out var s))
        {
            s = s.Trim().ToLowerInvariant();
            if (s is "1" or "true") return true;
            if (s is "0" or "false" or "") return false;
        }
        return fallback;
    }

    private static IEnumerable<JsonNode?> AsArray(JsonNode? node)
    {
        if (node is JsonArray arr) return arr;
        if (node is JsonObject obj) return new JsonNode?[] { obj };
        return Array.Empty<JsonNode?>();
    }

    public void Dispose() => _http.Dispose();
}