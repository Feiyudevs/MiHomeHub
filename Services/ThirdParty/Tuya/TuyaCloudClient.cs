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

namespace MiHomeHub.Services.ThirdParty.Tuya;

/// <summary>
/// 涂鸦云的区域接入点：设备数据归属该区域的云，跨区查不到设备。
/// 中国区（智能生活 App 默认）是 <c>openapi.tuyacn.com</c>。
/// </summary>
public enum TuyaRegion
{
    China,
    UsWest,
    UsEast,
    EuCentral,
    EuWest,
    India,
    Singapore,
}

/// <summary>涂鸦云返回的成功信封之外的业务错误；<see cref="Code"/> 原样保留云端错误码。</summary>
public sealed class TuyaApiException : Exception
{
    public TuyaApiException(int code, string message) : base(message) => Code = code;

    public int Code { get; }
}

/// <summary>云端清单里的一台设备：家庭设备列表已经带上 local_key 与当前状态。</summary>
public sealed class TuyaCloudDevice
{
    public required string Id { get; init; }
    public string Name { get; init; } = "";
    public string Category { get; init; } = "";
    public string ProductName { get; init; } = "";
    public bool Online { get; init; }
    public string LocalKey { get; init; } = "";
    public string Ip { get; init; } = "";
    public Dictionary<string, JsonNode?> Status { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>
/// 涂鸦 OpenAPI 客户端：token 获取 / 刷新、新版签名、设备清单、状态、指令、功能点。
/// <para>
/// 签名规则（现在生效的版本，2026 年文档）：<br/>
/// <c>stringToSign = HTTPMethod + "\n" + SHA256(body) + "\n" + "" + "\n" + path + 按 key 升序的 query</c><br/>
/// token 接口 <c>sign = HMAC-SHA256(client_id + t + nonce + stringToSign, secret)</c>，
/// 业务接口在 client_id 与 t 之间夹一个 access_token；结果统一大写十六进制。
/// </para>
/// <para>
/// 两个和旧教程不一样的坑：token 必须走 <b>GET</b>（POST 会返回 1108 路由不存在）；
/// 设备清单要按「App 账号 UID → 家庭 → 家庭设备」三步拿，老的
/// <c>/v1.0/iot-03/devices?page_no=</c> 在中国区已被当作按 device_ids 批量查。
/// </para>
/// <para>
/// 这里只管协议：设备怎么投影、DP 怎么翻译在 <see cref="TuyaProvider"/> 与
/// <see cref="TuyaSpecBuilder"/> 里。凭据与 token 走 <see cref="ThirdPartyCredentialStore"/>，
/// 与本机其他第三方品牌同一套整块加密落盘。
/// </para>
/// </summary>
public sealed class TuyaCloudClient
{
    private const string Brand = "tuya";
    private const int TokenInvalidCode = 1010;
    private const int TokenExpiredCode = 1011;

    /// <summary>空请求体的 SHA256：常量写死，省一次哈希，也避免 UTF-8 细节踩坑。</summary>
    private const string EmptyBodyHash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private readonly string _clientId;
    private readonly string _secret;
    private readonly TuyaRegion _region;
    private readonly string _appUid;
    private string _token = "";
    private long _expireAt;

    /// <param name="appUid">
    /// 授权过的「智能生活」App 账号 UID（形如 <c>ay…</c>）。涂鸦云项目不是 SaaS 时，
    /// 设备只能按 App 账号 → 家庭 → 设备去查，没有「列出项目下全部设备」的接口。
    /// </param>
    public TuyaCloudClient(string clientId, string secret, TuyaRegion region, string appUid = "")
    {
        _clientId = clientId.Trim();
        _secret = secret.Trim();
        _region = region;
        _appUid = (appUid ?? "").Trim();

        var saved = ThirdPartyCredentialStore.Load(Brand);
        if (saved.TryGetValue("access_token", out var token) &&
            saved.TryGetValue("expire_at", out var expire) &&
            long.TryParse(expire, out var exp) && exp > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
        {
            _token = token;
            _expireAt = exp;
        }
    }

    /// <summary>区域名缩写：落盘与界面下拉共用，不存枚举序号。</summary>
    public static string RegionKey(TuyaRegion region) => region switch
    {
        TuyaRegion.UsWest => "us",
        TuyaRegion.UsEast => "ue",
        TuyaRegion.EuCentral => "eu",
        TuyaRegion.EuWest => "we",
        TuyaRegion.India => "in",
        TuyaRegion.Singapore => "sg",
        _ => "cn",
    };

    public static TuyaRegion ParseRegion(string? key) => key?.ToLowerInvariant() switch
    {
        "us" => TuyaRegion.UsWest,
        "ue" => TuyaRegion.UsEast,
        "eu" => TuyaRegion.EuCentral,
        "we" => TuyaRegion.EuWest,
        "in" => TuyaRegion.India,
        "sg" => TuyaRegion.Singapore,
        _ => TuyaRegion.China,
    };

    private string Host => _region switch
    {
        TuyaRegion.UsWest => "https://openapi.tuyaus.com",
        TuyaRegion.UsEast => "https://openapi-ueaz.tuyaus.com",
        TuyaRegion.EuCentral => "https://openapi.tuyaeu.com",
        TuyaRegion.EuWest => "https://openapi-ueaz.tuyaeu.com",
        TuyaRegion.India => "https://openapi.tuyain.com",
        TuyaRegion.Singapore => "https://openapi-sg.iotbing.com",
        _ => "https://openapi.tuyacn.com",
    };

    /// <summary>拿 token：优先用缓存，过期先试 refresh_token，失败再走简单模式重新取。</summary>
    public async Task<string> EnsureTokenAsync(CancellationToken ct)
    {
        if (_token.Length > 0 && _expireAt - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > 60_000)
            return _token;

        await _tokenGate.WaitAsync(ct);
        try
        {
            if (_token.Length > 0 && _expireAt - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > 60_000)
                return _token;

            // refresh_token 换新 token：仍然是 GET，签名按 token 接口算（不带 access_token）
            var refresh = ThirdPartyCredentialStore.Load(Brand)
                .TryGetValue("refresh_token", out var rt) ? rt : "";
            if (refresh.Length > 0)
            {
                try
                {
                    var refreshed = await RequestAsync(HttpMethod.Get, $"/v1.0/token/{refresh}", null, null, ct);
                    AcceptToken(refreshed);
                    return _token;
                }
                catch (TuyaApiException)
                {
                    // refresh 失效按「没登录过」处理，直接重新申请
                }
            }

            var fresh = await RequestAsync(HttpMethod.Get, "/v1.0/token?grant_type=1", null, null, ct);
            AcceptToken(fresh);
            return _token;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private void AcceptToken(JsonNode root)
    {
        var result = root["result"] as JsonObject;
        var token = result?["access_token"]?.GetValue<string>() ?? "";
        if (token.Length == 0) throw new TuyaApiException(-1, "涂鸦云端没有返回 access_token");
        var expireSeconds = result?["expire_time"]?.GetValue<int>() ?? 7200;
        _token = token;
        // 提前 5 分钟过期，避免卡在边界上被云端拒
        _expireAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + (expireSeconds - 300) * 1000L;

        var map = ThirdPartyCredentialStore.Load(Brand);
        map["access_token"] = _token;
        map["expire_at"] = _expireAt.ToString(CultureInfo.InvariantCulture);
        map["refresh_token"] = result?["refresh_token"]?.GetValue<string>() ?? map.GetValueOrDefault("refresh_token", "");
        map["cloud_uid"] = result?["uid"]?.GetValue<string>() ?? map.GetValueOrDefault("cloud_uid", "");
        ThirdPartyCredentialStore.Save(Brand, map);
    }

    /// <summary>
    /// 全部设备：App 账号 → 家庭 → 家庭设备列表。家庭设备列表本身带 local_key 与状态，
    /// 一次就能把「有哪些设备 + 现在什么状态」都拿到。
    /// </summary>
    public async Task<List<TuyaCloudDevice>> ListDevicesAsync(CancellationToken ct)
    {
        var uid = await ResolveAppUidAsync(ct);
        if (uid.Length == 0) return new List<TuyaCloudDevice>();

        var homesRoot = await BusinessAsync(HttpMethod.Get, $"/v1.0/users/{uid}/homes", null, ct);
        var list = new List<TuyaCloudDevice>();
        foreach (var home in homesRoot["result"]?.AsArray() ?? new JsonArray())
        {
            var homeId = home?["home_id"]?.ToJsonString() ?? "";
            if (homeId.Length == 0) continue;

            var root = await BusinessAsync(HttpMethod.Get, $"/v1.0/homes/{homeId}/devices", null, ct);
            foreach (var item in root["result"]?.AsArray() ?? new JsonArray())
            {
                if (item is not JsonObject d) continue;
                var id = d["id"]?.GetValue<string>() ?? "";
                if (id.Length == 0) continue;

                var status = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
                foreach (var s in d["status"]?.AsArray() ?? new JsonArray())
                {
                    var code = s?["code"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(code)) status[code] = s!["value"]?.DeepClone();
                }

                list.Add(new TuyaCloudDevice
                {
                    Id = id,
                    Name = d["name"]?.GetValue<string>() ?? "",
                    Category = d["category"]?.GetValue<string>() ?? "",
                    ProductName = d["product_name"]?.GetValue<string>() ?? "",
                    Online = d["online"]?.GetValue<bool>() ?? false,
                    LocalKey = d["local_key"]?.GetValue<string>() ?? "",
                    Ip = d["ip"]?.GetValue<string>() ?? "",
                    Status = status,
                });
            }
        }
        return list;
    }

    /// <summary>
    /// App 账号 UID：设置里填了就用填的；没填时试着问云端的关联账号接口
    /// （该接口属于需要单独授权的服务包，多数项目会返回 1106，此时让用户手填）。
    /// </summary>
    private async Task<string> ResolveAppUidAsync(CancellationToken ct)
    {
        if (_appUid.Length > 0) return _appUid;
        throw new TuyaApiException(-1,
            "还没填 App 账号 UID：涂鸦控制台 → 云开发 → 项目 → 设备 → 关联 App 账号 里那一列 ay 开头的就是");
    }

    /// <summary>设备详情：local_key 与 IP 都在这条里，局域网直连只认这两个值。</summary>
    public async Task<TuyaCloudDevice> GetDeviceAsync(string deviceId, CancellationToken ct)
    {
        var root = await BusinessAsync(HttpMethod.Get, $"/v1.0/iot-03/devices/{deviceId}", null, ct);
        var r = root["result"] as JsonObject;
        return new TuyaCloudDevice
        {
            Id = r?["id"]?.GetValue<string>() ?? deviceId,
            Name = r?["name"]?.GetValue<string>() ?? "",
            Category = r?["category"]?.GetValue<string>() ?? "",
            ProductName = r?["product_name"]?.GetValue<string>() ?? "",
            Online = r?["online"]?.GetValue<bool>() ?? false,
            LocalKey = r?["local_key"]?.GetValue<string>() ?? "",
            Ip = r?["ip"]?.GetValue<string>() ?? "",
        };
    }

    /// <summary>当前状态：一条 code → value，值的类型随 DP 类型（bool / int / string）。</summary>
    public async Task<Dictionary<string, JsonNode?>> GetStatusAsync(string deviceId, CancellationToken ct)
    {
        var root = await BusinessAsync(HttpMethod.Get, $"/v1.0/iot-03/devices/{deviceId}/status", null, ct);
        var map = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var item in root["result"]?.AsArray() ?? new JsonArray())
        {
            if (item is not JsonObject o) continue;
            var code = o["code"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(code)) map[code] = o["value"]?.DeepClone();
        }
        return map;
    }

    /// <summary>下发 DP：一次一批，涂鸦按数组顺序逐条执行。</summary>
    public async Task SendCommandsAsync(
        string deviceId, IReadOnlyList<(string Code, JsonNode? Value)> commands, CancellationToken ct)
    {
        if (commands.Count == 0) return;
        var body = new JsonObject
        {
            ["commands"] = new JsonArray(commands
                .Select(c => (JsonNode)new JsonObject
                {
                    ["code"] = c.Code,
                    ["value"] = c.Value?.DeepClone() ?? JsonValue.Create(""),
                })
                .ToArray()),
        };
        await BusinessAsync(HttpMethod.Post, $"/v1.0/iot-03/devices/{deviceId}/commands", body, ct);
    }

    /// <summary>设备日志的一页（免费版分页：has_next + next_row_key，下一页把它当 start_row_key 传回）。</summary>
    public sealed record TuyaLogPage(
        List<(string Code, long EventTime, JsonNode? Value)> Logs,
        bool HasNext,
        string NextRowKey);

    /// <summary>
    /// 设备日志：按任意时间窗查询 DP 上报记录（涂鸦控制台要给项目开通「设备日志」权限，
    /// 否则这里会抛权限类错误，调用方负责翻译成提示）。
    /// <para>
    /// 涂鸦云不再限制只能查近 7 天：start_time / end_time 可传任意 13 位毫秒时间戳
    /// （传 0 才会默认回落近 7 天），单页用 start_row_key 向后翻页。
    /// </para>
    /// </summary>
    public async Task<TuyaLogPage> GetDeviceLogsPageAsync(
        string deviceId, IReadOnlyList<string> codes, int size,
        long startTimeMs, long endTimeMs, string? startRowKey, CancellationToken ct)
    {
        var url = $"/v1.0/devices/{deviceId}/logs?type=7&size={size}" +
                  $"&start_time={startTimeMs}&end_time={endTimeMs}";
        if (codes.Count > 0) url += "&codes=" + string.Join(",", codes);
        if (!string.IsNullOrEmpty(startRowKey))
            url += "&start_row_key=" + Uri.EscapeDataString(startRowKey);

        var root = await BusinessAsync(HttpMethod.Get, url, null, ct);
        var list = new List<(string Code, long EventTime, JsonNode? Value)>();
        if (root["result"] is not JsonObject result) return new(list, false, "");
        foreach (var item in result["logs"]?.AsArray() ?? new JsonArray())
        {
            if (item is not JsonObject o) continue;
            var code = o["code"]?.GetValue<string>() ?? "";
            if (code.Length == 0) continue;
            list.Add((code, ParseLong(o["event_time"]), o["value"]?.DeepClone()));
        }

        var hasNext = ParseBool(result["has_next"]);
        var nextKey = result["next_row_key"] is JsonValue nk && nk.TryGetValue<string>(out var key) ? key : "";
        return new(list, hasNext && nextKey.Length > 0, nextKey);
    }

    private static bool ParseBool(JsonNode? node)
    {
        if (node is null) return false;
        return node.GetValueKind() switch
        {
            JsonValueKind.True => true,
            JsonValueKind.String => bool.TryParse(node.GetValue<string>(), out var b) && b,
            _ => false,
        };
    }

    /// <summary>
    /// 日志字段的时间戳 / 数值有时给数字、有时给字符串（文档写 String，实测又有数字），
    /// 两种都认；认不出给 0，不让一条脏数据把整页日志带崩。
    /// </summary>
    private static long ParseLong(JsonNode? node)
    {
        if (node is null) return 0;
        return node.GetValueKind() switch
        {
            JsonValueKind.Number => node is JsonValue jv && jv.TryGetValue<long>(out var l) ? l : 0,
            JsonValueKind.String => long.TryParse(node.GetValue<string>(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var parsed) ? parsed : 0,
            _ => 0,
        };
    }

    /// <summary>设备功能点：functions 是可下发的 DP，status 是会上报的只读 DP。
    /// 返回原始 JSON，翻译成本地 DeviceSpec 由 <see cref="TuyaSpecBuilder"/> 做。
    /// </summary>
    public async Task<(JsonArray Functions, JsonArray Status)> GetSpecificationsAsync(
        string deviceId, CancellationToken ct)
    {
        var root = await BusinessAsync(HttpMethod.Get,
            $"/v1.0/iot-03/devices/{deviceId}/specifications", null, ct);
        var r = root["result"] as JsonObject;
        return (r?["functions"]?.AsArray() ?? new JsonArray(),
                r?["status"]?.AsArray() ?? new JsonArray());
    }

    /// <summary>业务接口：带 access_token 的签名，token 失效时刷新一次并重试。</summary>
    private async Task<JsonNode> BusinessAsync(
        HttpMethod method, string path, JsonNode? body, CancellationToken ct, bool retried = false)
    {
        var token = await EnsureTokenAsync(ct);
        try
        {
            return await RequestAsync(method, path, body, token, ct);
        }
        catch (TuyaApiException ex) when (!retried && (ex.Code == TokenInvalidCode || ex.Code == TokenExpiredCode))
        {
            // token 被顶掉（另一端重新登录 / 云端回收）：清缓存重取一次
            _token = "";
            _expireAt = 0;
            return await BusinessAsync(method, path, body, ct, retried: true);
        }
    }

    /// <param name="token">业务接口传 access_token，token / refresh 接口传 null。</param>
    private async Task<JsonNode> RequestAsync(
        HttpMethod method, string path, JsonNode? body, string? token, CancellationToken ct)
    {
        var t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var nonce = Guid.NewGuid().ToString("N");
        var bodyText = body?.ToJsonString() ?? "";

        // 签的必须就是发出去的 path（含同名参数按 key 升序），否则 1004
        var signedPath = SortQuery(path);
        var contentHash = bodyText.Length == 0 ? EmptyBodyHash : Sha256Hex(bodyText);
        var stringToSign = $"{method.Method}\n{contentHash}\n\n{signedPath}";
        var signSource = _clientId + (token ?? "") + t + nonce + stringToSign;

        using var request = new HttpRequestMessage(method, Host + signedPath);
        request.Headers.TryAddWithoutValidation("client_id", _clientId);
        request.Headers.TryAddWithoutValidation("sign", Sign(signSource));
        request.Headers.TryAddWithoutValidation("sign_method", "HMAC-SHA256");
        request.Headers.TryAddWithoutValidation("t", t);
        request.Headers.TryAddWithoutValidation("nonce", nonce);
        request.Headers.TryAddWithoutValidation("lang", "zh");
        if (!string.IsNullOrEmpty(token))
            request.Headers.TryAddWithoutValidation("access_token", token);
        if (bodyText.Length > 0)
            request.Content = new StringContent(bodyText, Encoding.UTF8, "application/json");

        using var response = await Http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            throw new TuyaApiException((int)response.StatusCode, $"涂鸦云端返回了非 JSON 内容（HTTP {(int)response.StatusCode}）");
        }
        if (root is null) throw new TuyaApiException((int)response.StatusCode, "涂鸦云端返回了空内容");

        if (root["success"]?.GetValue<bool>() != true)
        {
            var code = root["code"]?.GetValue<int>() ?? (int)response.StatusCode;
            throw new TuyaApiException(code, Humanize(code, root["msg"]?.GetValue<string>() ?? ""));
        }
        return root;
    }

    /// <summary>query 按 key 字母升序重排：签名覆盖 URL，顺序不一致就是 1004。</summary>
    private static string SortQuery(string path)
    {
        var q = path.IndexOf('?');
        if (q < 0) return path;

        var head = path[..q];
        var pairs = path[(q + 1)..]
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .OrderBy(p => p[0], StringComparer.Ordinal)
            .Select(p => p.Length == 2 ? $"{p[0]}={p[1]}" : p[0]);
        return head + "?" + string.Join('&', pairs);
    }

    private static string Sha256Hex(string s) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    /// <summary>签名结果统一大写十六进制。</summary>
    private string Sign(string content) =>
        Convert.ToHexString(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(_secret), Encoding.UTF8.GetBytes(content)));

    /// <summary>把云端错误码翻成用户能看懂的一句；认不出就保留原 msg。</summary>
    private static string Humanize(int code, string msg) => code switch
    {
        1004 => "签名不对：检查 Access Secret 是否复制完整",
        1010 or 1011 => "登录状态失效，正在重新获取",
        1106 => "这个云项目没有权限访问该接口，去涂鸦控制台把对应服务包授权上",
        1108 => "涂鸦云端没有这个接口（签名与回调都没问题，是接口路径/请求方式不对）",
        1109 => "参数不对：检查设备 id 是否属于这个云项目",
        1111 => "云项目配额已用完",
        2008 => "设备不在当前云项目下",
        28841001 or 28841101 => "该 API 未开通：在涂鸦控制台的「服务 API」里把对应服务包授权给项目",
        99963001 => "这个云项目还没注册 SaaS，设备只能按 App 账号的家庭去查（在设置里填 App 账号 UID）",
        2887 => $"云端拒绝了这条指令（{msg}）",
        _ => string.IsNullOrWhiteSpace(msg) ? $"涂鸦云端返回错误 {code}" : msg,
    };
}
