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
using System.Threading;
using System.Threading.Tasks;
using Org.BouncyCastle.Asn1.GM;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Paddings;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Math.EC;
using Org.BouncyCastle.Security;

namespace MiHomeHub.Services.Utilities;

/// <summary>
/// 国网 95598 网页接口的信封加密原语：SM4-CBC-PKCS7、SM3、SM2（C1C3C2）。
/// 参数与社区验证过的抓包实现一致：SM4 密钥取 keyText 前 16 个 ASCII 字节，
/// IV 取 keyText 前 8 + 后 8 个 ASCII 字节；SM2 公钥为未压缩点（04 || X || Y）。
/// </summary>
public static class StateGridCrypto
{
    public static string Sm3Hex(string text) => Sm3Hex(Encoding.UTF8.GetBytes(text));

    public static string Sm3Hex(byte[] data)
    {
        var digest = new SM3Digest();
        digest.BlockUpdate(data, 0, data.Length);
        var output = new byte[digest.GetDigestSize()];
        digest.DoFinal(output, 0);
        return Convert.ToHexString(output).ToLowerInvariant();
    }

    /// <summary>SM4-CBC-PKCS7 加密后 Base64（keyText 为 UTF-8 字符串，密钥/IV 按上面的截取规则）。</summary>
    public static string Sm4CbcEncryptBase64(string keyText, string plainText)
    {
        var keyBytes = Encoding.UTF8.GetBytes(keyText);
        var key = keyBytes.Length >= 16 ? keyBytes[..16] : keyBytes;
        var iv = BuildIv(keyBytes);

        var cipher = new PaddedBufferedBlockCipher(new CbcBlockCipher(new SM4Engine()), new Pkcs7Padding());
        cipher.Init(true, new ParametersWithIV(new KeyParameter(key), iv));
        var input = Encoding.UTF8.GetBytes(plainText);
        var output = new byte[cipher.GetOutputSize(input.Length)];
        var length = cipher.ProcessBytes(input, 0, input.Length, output, 0);
        length += cipher.DoFinal(output, length);
        return Convert.ToBase64String(output, 0, length);
    }

    public static byte[] Sm4CbcDecrypt(string keyText, byte[] cipherData)
    {
        var keyBytes = Encoding.UTF8.GetBytes(keyText);
        var key = keyBytes.Length >= 16 ? keyBytes[..16] : keyBytes;
        var iv = BuildIv(keyBytes);

        var cipher = new PaddedBufferedBlockCipher(new CbcBlockCipher(new SM4Engine()), new Pkcs7Padding());
        cipher.Init(false, new ParametersWithIV(new KeyParameter(key), iv));
        var output = new byte[cipher.GetOutputSize(cipherData.Length)];
        var length = cipher.ProcessBytes(cipherData, 0, cipherData.Length, output, 0);
        length += cipher.DoFinal(output, length);
        var result = new byte[length];
        Buffer.BlockCopy(output, 0, result, 0, length);
        return result;
    }

    public static string Sm4CbcDecryptToText(string keyText, string base64)
    {
        return Encoding.UTF8.GetString(Sm4CbcDecrypt(keyText, Convert.FromBase64String(base64)));
    }

    private static byte[] BuildIv(byte[] keyBytes)
    {
        var iv = new byte[16];
        var head = Math.Min(8, keyBytes.Length);
        Buffer.BlockCopy(keyBytes, 0, iv, 0, head);
        var tail = Math.Min(8, keyBytes.Length);
        Buffer.BlockCopy(keyBytes, keyBytes.Length - tail, iv, 16 - tail, tail);
        return iv;
    }

    public static byte[] Sm2Encrypt(string publicKeyHex, byte[] plain)
    {
        var parameters = ECPublicKey(publicKeyHex);
        var engine = new SM2Engine(SM2Engine.Mode.C1C3C2);
        engine.Init(true, new ParametersWithRandom(parameters, new SecureRandom()));
        return engine.ProcessBlock(plain, 0, plain.Length);
    }

    public static byte[] Sm2Decrypt(byte[] privateKeyHex, byte[] cipher)
    {
        var curve = GMNamedCurves.GetByName("sm2p256v1");
        var domain = new ECDomainParameters(curve.Curve, curve.G, curve.N, curve.H);
        var d = new BigInteger(1, privateKeyHex);
        var engine = new SM2Engine(SM2Engine.Mode.C1C3C2);
        engine.Init(false, new ECPrivateKeyParameters(d, domain));
        return engine.ProcessBlock(cipher, 0, cipher.Length);
    }

    /// <summary>用公钥加密字符串的 ASCII 字节，返回小写 hex（以 04 开头，C1C3C2）。</summary>
    public static string Sm2WrapHex(string plainAscii, string publicKeyHex)
    {
        var output = Sm2Encrypt(publicKeyHex, Encoding.ASCII.GetBytes(plainAscii));
        var hex = Convert.ToHexString(output).ToLowerInvariant();
        // BC 的 C1 带 04 前缀；个别实现不带，这里统一成带前缀的未压缩点格式
        return hex.StartsWith("04", StringComparison.Ordinal) ? hex : "04" + hex;
    }

    private static ECPublicKeyParameters ECPublicKey(string publicKeyHex)
    {
        var curve = GMNamedCurves.GetByName("sm2p256v1");
        var domain = new ECDomainParameters(curve.Curve, curve.G, curve.N, curve.H);
        var point = curve.Curve.DecodePoint(Org.BouncyCastle.Utilities.Encoders.Hex.Decode(publicKeyHex));
        return new ECPublicKeyParameters(point, domain);
    }
}

/// <summary>国网网页会话的可序列化状态（存进加密的会话文件，不含密码）。</summary>
public sealed class StateGridSession
{
    public string Account { get; set; } = "";
    public string KeyCode { get; set; } = "";
    public string PublicKey { get; set; } = "";
    public string Token { get; set; } = "";
    public string AccessToken { get; set; } = "";
    public long AccessDeadlineUnix { get; set; }
    public long ExpiresAtUnix { get; set; }
    public string UserInfoJson { get; set; } = "{}";

    public Dictionary<string, string> ToCredentials()
    {
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["account"] = Account,
            ["keyCode"] = KeyCode,
            ["publicKey"] = PublicKey,
            ["token"] = Token,
            ["accessToken"] = AccessToken,
            ["accessDeadline"] = AccessDeadlineUnix.ToString(CultureInfo.InvariantCulture),
            ["expiresAt"] = ExpiresAtUnix.ToString(CultureInfo.InvariantCulture),
            ["userInfo"] = UserInfoJson,
        };
    }

    public static StateGridSession FromCredentials(IReadOnlyDictionary<string, string> credentials)
    {
        string Get(string key) => credentials.TryGetValue(key, out var value) ? value : "";
        long ParseLong(string key) =>
            long.TryParse(Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;

        return new StateGridSession
        {
            Account = Get("account"),
            KeyCode = Get("keyCode"),
            PublicKey = Get("publicKey"),
            Token = Get("token"),
            AccessToken = Get("accessToken"),
            AccessDeadlineUnix = ParseLong("accessDeadline"),
            ExpiresAtUnix = ParseLong("expiresAt"),
            UserInfoJson = Get("userInfo") is { Length: > 0 } info ? info : "{}",
        };
    }

    public string UserId => StateGridFields.Text(StateGridFields.FromJson(UserInfoJson), "userId");

    public string LoginName
    {
        get
        {
            var info = StateGridFields.FromJson(UserInfoJson);
            var name = StateGridFields.Text(info, "loginAccount");
            return name.Length > 0 ? name : StateGridFields.Text(info, "nickname");
        }
    }
}

/// <summary>从解密后的 JSON 字符串 / JsonElement 里安全取字段的小工具。</summary>
internal static class StateGridFields
{
    public static JsonElement? Prop(JsonElement? element, string name)
    {
        if (element is not { ValueKind: JsonValueKind.Object } obj) return null;
        return obj.TryGetProperty(name, out var value) ? value : null;
    }

    public static string Text(JsonElement? element, string name) => Str(Prop(element, name));

    public static string Str(JsonElement? element)
    {
        if (element is not { } e) return "";
        return e.ValueKind switch
        {
            JsonValueKind.String => e.GetString() ?? "",
            JsonValueKind.Number => e.GetRawText(),
            _ => "",
        };
    }

    public static double? Num(JsonElement? element)
    {
        if (element is not { } e) return null;
        if (e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out var number)) return number;
        if (e.ValueKind != JsonValueKind.String) return null;
        var text = (e.GetString() ?? "").Trim().Replace(",", "");
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    public static double? Num(JsonElement? element, string name) => Num(Prop(element, name));

    /// <summary>业务层结果 data.srvrt（部分接口在网关成功信封里另带业务结果码）。</summary>
    public static JsonElement? ServiceResult(JsonElement? root) => Prop(Prop(root, "data"), "srvrt");

    public static string ServiceResultCode(JsonElement? root) => Text(ServiceResult(root), "resultCode");

    public static bool CheckOk(JsonElement? root)
    {
        var code = Text(root, "code");
        if (code is not ("1" or "0000" or "000000")) return false;
        var resultCode = ServiceResultCode(root);
        return resultCode.Length == 0 || resultCode is "0000" or "0";
    }

    public static string Message(JsonElement? root)
    {
        // 网关外层 code=1 / message=成功 只代表信封成功，业务错误原因在 data.srvrt.resultMessage
        var resultMessage = Text(ServiceResult(root), "resultMessage");
        if (resultMessage.Length > 0) return resultMessage;
        var message = Text(root, "message");
        if (message.Length > 0) return message;
        var errmsg = Text(root, "errmsg");
        if (errmsg.Length > 0) return errmsg;
        return "";
    }

    /// <summary>解包业务层：返回 data.bizrt（如有）否则 data 否则根节点本身。</summary>
    public static JsonElement? Payload(JsonElement? root)
    {
        if (root is not { ValueKind: JsonValueKind.Object } obj) return null;
        if (obj.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            if (data.TryGetProperty("bizrt", out var biz) && biz.ValueKind == JsonValueKind.Object) return biz;
            return data;
        }
        return obj;
    }

    public static DateOnly? FromDate(string text)
    {
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length == 0) return null;
        string[] formats =
        {
            "yyyy-MM-dd", "yyyyMMdd", "yyyy/M/d", "yyyy-M-d",
            "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm:ss",
        };
        if (DateTime.TryParseExact(trimmed, formats, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces, out var exact))
            return DateOnly.FromDateTime(exact);
        return DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces,
            out var loose)
            ? DateOnly.FromDateTime(loose)
            : null;
    }

    public static JsonElement? FromJson(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// 国网 95598 网页通道（www.95598.cn/api）：握手换会话密钥 → 账号密码登录（含站点题目挑战）→
/// 授权码换 bearer → 加密信封调业务接口。协议细节来自社区对 95598 网页端的公开分析。
/// </summary>
public sealed class StateGridWebChannel
{
    private const string BaseApi = "https://www.95598.cn/api";
    private const string KeyApi = "/oauth2-95598/outer/c02/f03";
    private const string AuthorizeApi = "/oauth2-95598/oauth/authorize";
    private const string WebTokenApi = "/oauth2-95598/outer/getWebToken";
    private const string LoginApi = "/osg-web0004/open/c44/f06";
    private const string StateValue = "464606a4-184c-4beb-b442-2ab7761d0796";
    private const string AppKey = "0329843199564c55809c77959792b558";
    public const string DefaultServerPublicKey =
        "04461932EDC916BFEF2EA324056296214E8281FDF9F962C82E28D59C7B98BB5ED" +
        "479801B8AB8F86E933B73A136A431D40E0FF769A7209E63E67C8B9326F277A058";
    private const string JsonType = "application/json;charset=UTF-8";
    private const long TokenLifeSeconds = 14 * 86400;

    private static readonly string[] AuthApis =
    {
        "/osg-open-uc0001/member/c9/f02",
        "/osg-open-bc0001/member/c05/f01",
        "/osg-open-bc0001/member/c01/f02",
        "/osg-open-bc0001/member/c04/f03",
        "/osg-web0004/member/c24/f01",
    };

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly HttpClient _http;
    private readonly Func<DateTimeOffset> _clock;
    private readonly string _serverPublicKey;

    public StateGridWebChannel(HttpClient? http = null, Func<DateTimeOffset>? clock = null, string? baseApi = null,
        string? serverPublicKey = null)
    {
        _http = http ?? SharedHttp;
        _clock = clock ?? (() => DateTimeOffset.Now);
        BaseUrl = (baseApi ?? BaseApi).TrimEnd('/');
        _serverPublicKey = string.IsNullOrWhiteSpace(serverPublicKey) ? DefaultServerPublicKey : serverPublicKey;
    }

    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(25) };

    public string BaseUrl { get; }

    private long NowMs() => _clock().ToUnixTimeMilliseconds();
    private long NowSeconds() => _clock().ToUnixTimeSeconds();

    // ---------- 登录 ----------

    /// <summary>账号密码登录，成功后返回带令牌的会话。密码只在本次调用内用于算摘要，不会写进会话。</summary>
    public async Task<StateGridSession> LoginAsync(string account, string password, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(account)) throw new UtilityAuthException("请先填写国网账号（手机号）");
        if (string.IsNullOrWhiteSpace(password)) throw new UtilityAuthException("请先填写国网密码");

        var session = new StateGridSession { Account = account.Trim() };
        var localKey = RandomHex(32);
        await HandshakeAsync(session, localKey, ct).ConfigureAwait(false);

        var digest = Md5HexUpper(password);

        JsonElement plain;
        string code;
        JsonElement? biz;
        string token;
        var retriedTimeout = false;
        while (true)
        {
            plain = await PostEnvelopeAsync(LoginApi, BuildLoginBody(session.Account, digest, withAnswer: false),
                session, wrap: true, ct).ConfigureAwait(false);
            code = StateGridFields.Text(plain, "code");
            biz = StateGridFields.Payload(plain);
            token = StateGridFields.Text(biz, "token");
            if (string.IsNullOrWhiteSpace(token) && code is "RK1003" or "RK007" or "RK008")
            {
                // 空手那一发可能回站点挑战（RK1003 等）：补上题目答案再发一次
                plain = await PostEnvelopeAsync(LoginApi, BuildLoginBody(session.Account, digest, withAnswer: true),
                    session, wrap: true, ct).ConfigureAwait(false);
                code = StateGridFields.Text(plain, "code");
                biz = StateGridFields.Payload(plain);
                token = StateGridFields.Text(biz, "token");
            }

            // 95598 网关限流/超时（code=11401 / 网络连接超时 RK001）：先隔一下重发一次，仍不行在下面给出明确提示
            if (string.IsNullOrWhiteSpace(token) && !retriedTimeout
                && code is not ("RK007" or "RK008" or "RK1003")
                && IsGatewayTimeout(code, StateGridFields.Message(plain)))
            {
                retriedTimeout = true;
                await Task.Delay(TimeSpan.FromMilliseconds(900), ct).ConfigureAwait(false);
                continue;
            }
            break;
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            var resultCode = StateGridFields.ServiceResultCode(plain);
            var message = StateGridFields.Message(plain);
            // 95598 网页通道按登录标识计日额度：RK001 或网关 11401，常伴随「网络连接超时（RK001）」字样；当天重试无用，隔天恢复
            if (code is "RK001" or "11401" || resultCode == "RK001"
                || message.Contains("RK001", StringComparison.Ordinal))
                throw new UtilityTransientException(
                    "国家电网登录今日尝试次数已达上限（RK001），请明天再试；也可先在官方网上国网 App 登录一次后再试");
            if (code is "RK007" or "RK008" or "RK1003")
                throw new UtilityAuthException(
                    $"国家电网登录需要完成滑块/安全验证（{code}），请稍后再试或先在官方网上国网 App 登录一次");
            if (IsGatewayTimeout(code, message))
                throw new UtilityTransientException("国家电网登录服务响应超时，请稍后重试");
            if (code is "-200" or "-201")
                throw new UtilityAuthException("国家电网登录已失效，请重新登录");
            // 网关信封成功（code=1 / 成功）不代表登录成功，真正的业务原因在 data.srvrt.resultCode / resultMessage
            if (resultCode is "0050" or "0100" or "0101" || message.Contains("密码", StringComparison.Ordinal))
                throw new UtilityAuthException($"国家电网登录失败：{(message.Length > 0 ? message : "账号或密码错误")}");
            var shownCode = resultCode.Length > 0 ? resultCode : code;
            var detail = message.Length > 0 && message is not ("成功" or "请求成功!" or "请求成功")
                ? message
                : "账号或密码不正确，或站点要求额外验证";
            throw new UtilityAuthException($"国家电网登录失败（code={shownCode}）：{detail}");
        }

        session.Token = token;
        session.ExpiresAtUnix = NowSeconds() + TokenLifeSeconds;

        var userInfo = StateGridFields.Prop(biz, "userInfo");
        if (userInfo is { ValueKind: JsonValueKind.Array } array && array.GetArrayLength() > 0)
            userInfo = array[0];
        session.UserInfoJson = userInfo is { } info ? info.GetRawText() : "{}";

        await EnsureBearerAsync(session, ct).ConfigureAwait(false);
        return session;
    }

    /// <summary>从导入的会话参数恢复并尝试续 bearer（失败按登录失效处理）。</summary>
    public async Task<StateGridSession> RestoreAsync(IReadOnlyDictionary<string, string> credentials,
        CancellationToken ct = default)
    {
        var session = StateGridSession.FromCredentials(credentials);
        if (string.IsNullOrWhiteSpace(session.KeyCode) || string.IsNullOrWhiteSpace(session.Token))
            throw new UtilityAuthException("导入的国网会话缺少 keyCode / token");
        if (string.IsNullOrWhiteSpace(session.PublicKey)) session.PublicKey = DefaultServerPublicKey;
        if (session.ExpiresAtUnix == 0) session.ExpiresAtUnix = NowSeconds() + 86400;
        await EnsureBearerAsync(session, ct).ConfigureAwait(false);
        return session;
    }

    private async Task HandshakeAsync(StateGridSession session, string localKey, CancellationToken ct)
    {
        // 网关请求异常码（探针实测）：GB013 = skey 解不开；GB014 = skey 解出的密钥打不开 data 密文；
        // GB016 = 时间戳超出窗口（本机时间偏差过大）。GB013/GB014 换新密钥重试一次，第三次改用旧版 raw 写法兼容旧节点。
        const int maxAttempts = 3;
        var code = "";
        var message = "";
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            if (attempt > 0)
            {
                localKey = RandomHex(32);
                await Task.Delay(TimeSpan.FromMilliseconds(350 * attempt), ct).ConfigureAwait(false);
            }

            var ts = NowMs();
            var tsText = ts.ToString(CultureInfo.InvariantCulture);
            var cipher = StateGridCrypto.Sm4CbcEncryptBase64(localKey,
                Compact(new Dictionary<string, object?> { ["client_id"] = AppKey }));
            var skeyPlain = attempt == maxAttempts - 1 ? localKey : HexOfAscii(localKey);
            var body = new Dictionary<string, object?>
            {
                ["data"] = cipher + StateGridCrypto.Sm3Hex(cipher + tsText),
                // 新版网关要求 skey 加密的是本地密钥的十六进制文本（即 hexadecimal ASCII）
                ["skey"] = StateGridCrypto.Sm2WrapHex(skeyPlain, _serverPublicKey),
                ["client_id"] = AppKey,
                ["timestamp"] = tsText,
            };
            var headers = new Dictionary<string, string>
            {
                ["Accept"] = JsonType,
                ["Content-Type"] = JsonType,
                ["version"] = "1.0",
                ["source"] = "0901",
                ["timestamp"] = tsText,
                ["wsgwType"] = "web",
                ["appKey"] = AppKey,
            };

            var raw = await PostRawAsync(BaseUrl + KeyApi, Compact(body), headers, ct).ConfigureAwait(false);
            var decrypted = DecryptResponse(raw, localKey);
            var biz = StateGridFields.Payload(decrypted);

            var keyCode = StateGridFields.Text(biz, "keyCode");
            if (!string.IsNullOrWhiteSpace(keyCode))
            {
                session.KeyCode = keyCode;
                var publicKey = StateGridFields.Text(biz, "publicKey");
                session.PublicKey = publicKey.Length > 0 ? publicKey : DefaultServerPublicKey;
                return;
            }

            code = StateGridFields.Text(decrypted, "code");
            message = StateGridFields.Message(decrypted);
            if (!IsHandshakeRetryable(code, message)) break;
        }
        throw Classify(code, message, "握手没拿到会话密钥");
    }

    private static bool IsHandshakeRetryable(string code, string message)
    {
        if (code is not ("10003" or "10004")) return false;
        var tag = GatewayTag(message);
        return tag is "GB013" or "GB014";
    }

    private static Dictionary<string, object?> BuildLoginBody(string account, string digestUpper, bool withAnswer)
    {
        var body = new Dictionary<string, object?>
        {
            ["params"] = new Dictionary<string, object?>
            {
                ["uscInfo"] = new Dictionary<string, object?>
                {
                    ["devciceIp"] = "",
                    ["tenant"] = "state_grid",
                    ["member"] = "0902",
                    ["devciceId"] = "",
                },
                ["quInfo"] = new Dictionary<string, object?>
                {
                    ["optSys"] = "android",
                    ["pushId"] = "000000",
                    ["addressProvince"] = "110100",
                    ["password"] = digestUpper,
                    ["addressRegion"] = "110101",
                    ["account"] = account,
                    ["addressCity"] = "330100",
                },
            },
        };
        if (withAnswer)
        {
            body["complexSliderRet"] = 0;
            body["complexSliderType"] = "clickImg";
        }
        return body;
    }

    // ---------- bearer 与业务调用 ----------

    public async Task EnsureBearerAsync(StateGridSession session, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(session.AccessToken) && NowSeconds() < session.AccessDeadlineUnix) return;
        if (string.IsNullOrWhiteSpace(session.Token))
            throw new UtilityAuthException("国家电网登录已过期，请重新登录");

        // PKCE：authorize 带 SM3(code_verifier) 的 challenge，换访问令牌时回传原文
        var codeVerifier = GenerateCodeVerifier();
        var codeChallenge = GenerateCodeChallenge(codeVerifier);

        var ts = NowMs();
        var tsText = ts.ToString(CultureInfo.InvariantCulture);
        var form = new Dictionary<string, string>
        {
            ["client_id"] = AppKey,
            ["response_type"] = "code",
            ["redirect_url"] = "/test",
            ["timestamp"] = tsText,
            ["rsi"] = session.Token,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "sm3",
        };
        var formText = string.Join("&", form.Select(kv =>
            Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value)));
        var headers = BuildHeaders(tsText, keyCode: session.KeyCode, session: null);
        headers["Content-Type"] = "application/x-www-form-urlencoded; charset=UTF-8";

        var authRaw = await PostRawAsync(BaseUrl + AuthorizeApi, formText, headers, ct).ConfigureAwait(false);
        var authPlain = DecryptResponse(authRaw, session.Token);
        var authPayload = StateGridFields.Payload(authPlain);
        var redirect = StateGridFields.Text(authPayload, "redirect_url");
        var codeAt = redirect.IndexOf("code=", StringComparison.Ordinal);
        if (codeAt < 0)
        {
            var code = StateGridFields.Text(authPlain, "code");
            throw new UtilityAuthException($"国家电网登录态已失效（换取授权码失败 code={code}），请重新登录");
        }
        var code32 = redirect.Substring(codeAt + 5);
        if (code32.Length > 32) code32 = code32[..32];

        var tokenPayload = new Dictionary<string, object?>
        {
            ["grant_type"] = "authorization_code",
            ["sign"] = StateGridCrypto.Sm3Hex(AppKey + tsText),
            ["state"] = StateValue,
            ["key_code"] = session.KeyCode,
            ["client_id"] = AppKey,
            ["timestamp"] = ts,
            ["code"] = code32,
            ["code_verifier"] = codeVerifier,
        };
        var tokenPlain = await PostEnvelopeAsync(WebTokenApi, tokenPayload, session, wrap: false, ts: ts, ct: ct)
            .ConfigureAwait(false);
        var tokenBiz = StateGridFields.Payload(tokenPlain);
        var accessToken = StateGridFields.Text(tokenBiz, "access_token");
        if (string.IsNullOrWhiteSpace(accessToken))
            throw new UtilityAuthException("国家电网登录态已失效（换取访问令牌失败），请重新登录");

        var expiresIn = StateGridFields.Num(tokenBiz, "expiresIn") ?? 1800;
        session.AccessToken = accessToken;
        session.AccessDeadlineUnix = NowSeconds() + Math.Max(60, (long)expiresIn - 300);
    }

    /// <summary>调用一个业务接口，返回解密后的响应 JSON。要求 code 为成功码。</summary>
    public async Task<JsonElement> CallAsync(StateGridSession session, string api, object payload,
        CancellationToken ct = default)
    {
        await EnsureBearerAsync(session, ct).ConfigureAwait(false);
        var plain = await PostEnvelopeAsync(api, payload, session, wrap: true, ct).ConfigureAwait(false);
        var code = StateGridFields.Text(plain, "code");
        if (code is "-200" or "-201")
            throw new UtilityAuthException($"国家电网登录已失效（code={code}），请重新登录");
        if (!StateGridFields.CheckOk(plain))
        {
            var message = StateGridFields.Message(plain);
            var srvCode = StateGridFields.ServiceResultCode(plain);
            var shownCode = srvCode.Length > 0 ? srvCode : code;
            throw new UtilitySchemaException($"国家电网接口返回错误（code={shownCode}）：{(message.Length > 0 ? message : "未知错误")}");
        }
        return plain;
    }

    private Task<JsonElement> PostEnvelopeAsync(string api, object payload, StateGridSession session,
        bool wrap, CancellationToken ct) => PostEnvelopeAsync(api, payload, session, wrap, NowMs(), ct);

    private async Task<JsonElement> PostEnvelopeAsync(string api, object payload, StateGridSession session,
        bool wrap, long ts, CancellationToken ct)
    {
        // 新版网关：每个请求用一次性的本地密钥（32 位 hex 文本）做 SM4 对称加密，
        // skey 用服务端公钥 SM2 加密该密钥的十六进制文本，回包也用同一把密钥解密。
        var requestKey = RandomHex(32);
        var envelope = BuildEnvelope(payload, session, ts, wrap, requestKey);
        var tsText = ts.ToString(CultureInfo.InvariantCulture);
        var headers = BuildHeaders(tsText, keyCode: session.KeyCode,
            session: api is not null && AuthApis.Contains(api) ? session : null);
        var raw = await PostRawAsync(BaseUrl + api, Compact(envelope), headers, ct).ConfigureAwait(false);
        return DecryptResponse(raw, requestKey);
    }

    private static Dictionary<string, object?> BuildEnvelope(object payload, StateGridSession session, long ts,
        bool wrap, string requestKey)
    {
        var inner = !wrap
            ? payload
            : new Dictionary<string, object?>
            {
                ["_access_token"] = HalfTail(session.AccessToken),
                ["_t"] = HalfTail(session.Token),
                ["_data"] = payload,
                ["timestamp"] = ts,
            };
        var cipher = StateGridCrypto.Sm4CbcEncryptBase64(requestKey, Compact(inner));
        var tsText = ts.ToString(CultureInfo.InvariantCulture);
        return new Dictionary<string, object?>
        {
            ["data"] = cipher + StateGridCrypto.Sm3Hex(cipher + tsText),
            ["skey"] = StateGridCrypto.Sm2WrapHex(HexOfAscii(requestKey), session.PublicKey),
            ["timestamp"] = tsText,
        };
    }

    /// <summary>把字符串的 ASCII 字节再转成十六进制文本（网关 SM2 明文的约定）。</summary>
    private static string HexOfAscii(string text) =>
        Convert.ToHexString(Encoding.ASCII.GetBytes(text)).ToLowerInvariant();

    /// <summary>PKCE：32 字节随机数映射到 64 字符 URL-safe 字母表，再做 base64url 编码。</summary>
    private static string GenerateCodeVerifier()
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~";
        var random = RandomNumberGenerator.GetBytes(32);
        var chars = new byte[random.Length];
        for (var i = 0; i < random.Length; i++) chars[i] = (byte)alphabet[random[i] % alphabet.Length];
        return Base64UrlEncode(chars);
    }

    private static string GenerateCodeChallenge(string verifier)
    {
        var hash = Convert.FromHexString(StateGridCrypto.Sm3Hex(verifier));
        return Base64UrlEncode(hash);
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static string HalfTail(string text) => text.Length == 0 ? "" : text[(text.Length / 2)..];

    private static string HalfHead(string text) => text.Length == 0 ? "" : text[..(text.Length / 2)];

    private Dictionary<string, string> BuildHeaders(string tsText, string? keyCode, StateGridSession? session)
    {
        var headers = new Dictionary<string, string>
        {
            ["Accept"] = JsonType,
            ["Content-Type"] = JsonType,
            ["version"] = "1.0",
            ["source"] = "0901",
            ["timestamp"] = tsText,
            ["wsgwType"] = "web",
            ["appKey"] = AppKey,
        };
        if (!string.IsNullOrEmpty(keyCode)) headers["keyCode"] = keyCode;
        if (session is not null && !string.IsNullOrWhiteSpace(session.AccessToken))
        {
            headers["Authorization"] = "Bearer " + HalfHead(session.AccessToken);
            headers["t"] = HalfHead(session.Token);
        }
        return headers;
    }

    private async Task<JsonElement> PostRawAsync(string url, string body, Dictionary<string, string> headers,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body, Encoding.UTF8),
        };
        foreach (var (key, value) in headers)
        {
            if (key == "Content-Type")
            {
                request.Content.Headers.ContentType =
                    System.Net.Http.Headers.MediaTypeHeaderValue.Parse(value);
                continue;
            }
            request.Headers.TryAddWithoutValidation(key, value);
        }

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
            throw new UtilityTransientException("国家电网接口网络请求失败：" + ex.Message, ex);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (status is 401 or 403) throw new UtilityAuthException($"国家电网登录态已失效（HTTP {status}）");
            if (status == 429 || status >= 500) throw new UtilityTransientException($"国家电网接口暂时不可用（HTTP {status}）");
            if (!response.IsSuccessStatusCode) throw new UtilitySchemaException($"国家电网接口返回异常（HTTP {status}）");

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
                throw new UtilityTransientException("读取国家电网响应失败：" + ex.Message, ex);
            }

            text = text.Trim();
            if (!text.StartsWith('{'))
                throw new UtilityTransientException("国家电网接口返回的不是 JSON（可能触发了验证或限流）");
            var parsed = StateGridFields.FromJson(text);
            if (parsed is null) throw new UtilitySchemaException("国家电网接口返回的 JSON 解析失败");
            return parsed.Value;
        }
    }

    /// <summary>回包有两种形状：{"encryptData":...} 或 {"data":"&lt;密文&gt;"}，用会话密钥 SM4 解开。</summary>
    private JsonElement DecryptResponse(JsonElement plain, string key)
    {
        try
        {
            var blob = StateGridFields.Text(plain, "encryptData");
            if (blob.Length == 0 && plain.ValueKind == JsonValueKind.Object
                && plain.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String)
                blob = data.GetString() ?? "";
            if (blob.Length == 0) return plain;

            var text = StateGridCrypto.Sm4CbcDecryptToText(key, blob);
            return StateGridFields.FromJson(text) ?? plain;
        }
        catch (Exception)
        {
            // 解不开就按明文那份判码，不编造成功
            return plain;
        }
    }

    /// <summary>95598 网关把上游超时包成 code=11401、message 带「网络连接超时 (RK001)」，属于临时故障可重试。</summary>
    private static bool IsGatewayTimeout(string code, string message)
    {
        if (code == "11401") return true;
        return message.Contains("网络连接超时", StringComparison.Ordinal)
               || message.Contains("RK001", StringComparison.Ordinal);
    }

    /// <summary>提取网关请求异常码：message 形如「请求异常【GB014】」。</summary>
    private static string GatewayTag(string message)
    {
        var start = message.IndexOf('【');
        if (start < 0) return "";
        var end = message.IndexOf('】', start + 1);
        if (end <= start + 1) return "";
        var tag = message.Substring(start + 1, end - start - 1).Trim();
        return tag.StartsWith("GB", StringComparison.Ordinal) || tag.StartsWith("GC", StringComparison.Ordinal)
            ? tag
            : "";
    }

    private static UtilityProviderException Classify(string code, string message, string fallback)
    {
        if (code == "RK001")
            return new UtilityAuthException("国家电网登录被限流（RK001），请稍后再试或明天再试");
        if (IsGatewayTimeout(code, message))
            return new UtilityTransientException("国家电网接口响应超时，请稍后重试");
        if (code is "-200" or "-201")
            return new UtilityAuthException($"国家电网登录已失效（code={code}），请重新登录");
        if (string.IsNullOrWhiteSpace(code))
            return new UtilityTransientException($"{fallback}：接口返回为空或网络异常");
        var tag = GatewayTag(message);
        if (tag == "GB016")
            return new UtilityAuthException("国家电网登录校验本机时间失败，请校准电脑系统时间后重试");
        if (tag is "GB013" or "GB014")
            return new UtilityTransientException("国家电网登录握手校验未通过，请重试；仍失败请把 MiHomeHub 更新到最新版");
        if (tag.Length > 0)
            return new UtilityTransientException($"国家电网登录服务暂时不可用（{tag}），请稍后重试");
        return new UtilitySchemaException($"{fallback}（code={code}）：{(message.Length > 0 ? message : "站点返回异常")}");
    }

    private static string Compact(object value) => JsonSerializer.Serialize(value, CompactJson);

    private static string RandomHex(int length)
    {
        var bytes = RandomNumberGenerator.GetBytes(length / 2);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string Md5HexUpper(string text)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash);
    }
}

// ---------- 业务请求构造与解析（纯函数，便于回放测试） ----------

/// <summary>国网 95598 业务接口的请求体构造与响应解析。</summary>
public static class StateGridProtocol
{
    public const string AccountsApi = "/osg-open-uc0001/member/c9/f02";
    public const string BalanceApi = "/osg-open-bc0001/member/c05/f01";
    public const string BillApi = "/osg-open-bc0001/member/c01/f02";
    public const string DailyApi = "/osg-web0004/member/c24/f01";

    public static Dictionary<string, object?> AccountsPayload(StateGridSession session)
    {
        return new Dictionary<string, object?>
        {
            ["serviceCode"] = "01010049",
            ["source"] = "0902",
            ["target"] = "-1",
            ["uscInfo"] = UscInfo(),
            ["quInfo"] = new Dictionary<string, object?> { ["userId"] = session.UserId },
            ["token"] = session.Token,
        };
    }

    public static Dictionary<string, object?> BalancePayload(StateGridSession session, StateGridPowerUser user)
    {
        var userName = session.LoginName;
        return new Dictionary<string, object?>
        {
            ["data"] = new Dictionary<string, object?>
            {
                ["srvCode"] = "",
                ["serialNo"] = "",
                ["channelCode"] = "0902",
                ["funcCode"] = "WEBA1007200",
                ["acctId"] = session.UserId,
                ["userName"] = userName,
                ["promotType"] = "1",
                ["promotCode"] = "1",
                ["userAccountId"] = session.UserId,
                ["list"] = new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["consNoSrc"] = user.ConsNoDst,
                        ["proCode"] = user.ProNo,
                        ["sceneType"] = user.SceneType,
                        ["consNo"] = user.ConsNo,
                        ["orgNo"] = user.OrgNo,
                    },
                },
            },
            ["serviceCode"] = "0101143",
            ["source"] = "SGAPP",
            ["target"] = user.ProNo,
        };
    }

    public static Dictionary<string, object?> BillPayload(StateGridSession session, StateGridPowerUser user, int year)
    {
        return new Dictionary<string, object?>
        {
            ["data"] = new Dictionary<string, object?>
            {
                ["acctId"] = session.UserId,
                ["channelCode"] = "0902",
                ["clearCache"] = "11",
                ["consType"] = user.ConsType,
                ["funcCode"] = "ALIPAY_01",
                ["orgNo"] = user.OrgNo,
                ["proCode"] = user.ProNo,
                ["promotCode"] = "1",
                ["promotType"] = "1",
                ["serialNo"] = "",
                ["srvCode"] = "",
                ["userName"] = "",
                ["provinceCode"] = user.ProNo,
                ["userAccountId"] = session.UserId,
                ["consNo"] = user.ConsNoDst,
                ["queryYear"] = year,
            },
            ["serviceCode"] = "BCP_000026",
            ["source"] = "app",
            ["target"] = user.ProNo,
        };
    }

    public static Dictionary<string, object?> DailyPayload(StateGridSession session, StateGridPowerUser user,
        int year, DateOnly start, DateOnly end)
    {
        return new Dictionary<string, object?>
        {
            ["params1"] = new Dictionary<string, object?>
            {
                ["serviceCode"] = "01010049",
                ["source"] = "0902",
                ["target"] = "-1",
                ["uscInfo"] = UscInfo(),
                ["quInfo"] = new Dictionary<string, object?> { ["userId"] = session.UserId },
                ["token"] = session.Token,
            },
            ["params3"] = new Dictionary<string, object?>
            {
                ["data"] = new Dictionary<string, object?>
                {
                    ["acctId"] = session.UserId,
                    ["consNo"] = user.ConsNoDst,
                    ["consType"] = "01",
                    ["endTime"] = end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["orgNo"] = user.OrgNo,
                    ["queryYear"] = year,
                    ["proCode"] = user.ProNo,
                    ["serialNo"] = "",
                    ["srvCode"] = "",
                    ["startTime"] = start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["userName"] = session.LoginName,
                    ["funcCode"] = "WEBALIPAY_01",
                    ["channelCode"] = "0902",
                    ["clearCache"] = "11",
                    ["promotCode"] = "1",
                    ["promotType"] = "1",
                },
                ["serviceCode"] = "BCP_000026",
                ["source"] = "app",
                ["target"] = user.ProNo,
            },
            ["params4"] = "010103",
        };
    }

    private static Dictionary<string, object?> UscInfo() => new()
    {
        ["member"] = "0902",
        ["devciceIp"] = "",
        ["devciceId"] = "",
        ["tenant"] = "state_grid",
    };

    /// <summary>从户号列表响应里解析绑定的国网户号（已解密的 data 节点）。</summary>
    public static IReadOnlyList<StateGridPowerUser> ParseAccounts(JsonElement? plain)
    {
        var data = StateGridFields.Prop(plain, "data");
        var listNode = StateGridFields.Prop(StateGridFields.Prop(data, "bizrt"), "powerUserList");
        if (listNode is not { ValueKind: JsonValueKind.Array } array)
            listNode = StateGridFields.Prop(data, "powerUserList");
        if (listNode is not { ValueKind: JsonValueKind.Array } list) return Array.Empty<StateGridPowerUser>();

        var result = new List<StateGridPowerUser>();
        foreach (var row in list.EnumerateArray())
        {
            var consNo = StateGridFields.Text(row, "consNo");
            var consNoDst = StateGridFields.Text(row, "consNo_dst");
            if (consNoDst.Length == 0) consNoDst = consNo;
            if (consNo.Length == 0) consNo = consNoDst;
            if (consNo.Length == 0) continue;

            var elecTypeCode = StateGridFields.Text(row, "elecTypeCode");
            if (elecTypeCode == "05") continue; // 05 是无关类型，参考实现同样过滤

            var proNo = StateGridFields.Text(row, "proNo");
            if (proNo.Length == 0) proNo = StateGridFields.Text(row, "provinceId");
            var orgNo = StateGridFields.Text(row, "orgNo");
            var consType = StateGridFields.Text(row, "constType");
            if (consType.Length == 0) consType = StateGridFields.Text(row, "consType");
            if (consType.Length == 0) consType = elecTypeCode.Length > 0 ? elecTypeCode : "01";
            var scene = StateGridFields.Text(row, "consSortCode");
            if (scene.Length == 0) scene = elecTypeCode;
            var name = StateGridFields.Text(row, "newConsName_dst");
            if (name.Length == 0) name = StateGridFields.Text(row, "consName_dst");
            if (name.Length == 0) name = StateGridFields.Text(row, "consName");

            result.Add(new StateGridPowerUser(consNo, consNoDst, proNo, orgNo, consType, elecTypeCode, scene, name));
        }
        return result;
    }

    /// <summary>解析余额 / 欠费：取 data.list[0]，余额按预付费 / 后付费与是否智能缴费区分。</summary>
    public static (double? Balance, double? Arrears) ParseBalance(JsonElement? plain)
    {
        var data = StateGridFields.Prop(plain, "data");
        var list = StateGridFields.Prop(data, "list");
        JsonElement? row = null;
        if (list is { ValueKind: JsonValueKind.Array } array && array.GetArrayLength() > 0) row = array[0];
        else if (list is { ValueKind: JsonValueKind.Object }) row = list;
        if (row is null) return (null, null);

        var accountBalance = StateGridFields.Num(row, "accountBalance");
        var sumMoney = StateGridFields.Num(row, "sumMoney");
        var consType = StateGridFields.Text(row, "consType");
        var isMent = StateGridFields.Text(row, "isMent");

        double? balance;
        if (accountBalance is { } ab && Math.Abs(ab) > 0.000001)
        {
            balance = ab;
        }
        else if (consType == "1")
        {
            // 预付费账户：sumMoney 就是可用余额
            balance = sumMoney;
        }
        else if (consType == "0" && isMent == "1")
        {
            // 账单制已缴清：sumMoney 装的是上期账单金额而不是余额，余额以 accountBalance 为准（常为 0）
            balance = accountBalance ?? 0;
        }
        else if (consType == "0" && sumMoney is { } owed)
        {
            // 非智能缴费的账单制：sumMoney 按欠费展示为负数
            balance = -Math.Abs(owed);
        }
        else
        {
            balance = accountBalance ?? sumMoney;
        }

        return (balance, StateGridFields.Num(row, "historyOwe"));
    }

    /// <summary>解析年度逐月账单：data.mothEleList[{month, monthEleCost, monthEleNum}] 与 data.dataInfo 汇总。</summary>
    public static (IReadOnlyList<StateGridMonthlyBill> Bills, double? YearUsage, double? YearCost) ParseYearBills(
        JsonElement? plain)
    {
        var data = StateGridFields.Prop(plain, "data");
        var bills = new List<StateGridMonthlyBill>();
        if (StateGridFields.Prop(data, "mothEleList") is { ValueKind: JsonValueKind.Array } rows)
        {
            foreach (var row in rows.EnumerateArray())
            {
                var month = StateGridFields.Text(row, "month");
                if (month.Length == 0) month = StateGridFields.Text(row, "yearMonth");
                if (month.Length == 0) continue;
                var cost = StateGridFields.Num(row, "monthEleCost");
                if (cost is null) cost = StateGridFields.Num(row, "actualTotalAmount");
                var usage = StateGridFields.Num(row, "monthEleNum");
                if (usage is null) usage = StateGridFields.Num(row, "billingElectricity");
                if (cost is null && usage is null) continue;
                bills.Add(new StateGridMonthlyBill(month, cost, usage));
            }
        }

        var info = StateGridFields.Prop(data, "dataInfo");
        return (bills, StateGridFields.Num(info, "totalEleNum"), StateGridFields.Num(info, "totalEleCost"));
    }

    /// <summary>解析日用电：data.sevenEleList[{day/date, dayElePq}]。</summary>
    public static IReadOnlyList<StateGridDailyUsage> ParseDailyUsage(JsonElement? plain)
    {
        var data = StateGridFields.Prop(plain, "data");
        var rows = StateGridFields.Prop(data, "sevenEleList");
        if (rows is not { ValueKind: JsonValueKind.Array } array) return Array.Empty<StateGridDailyUsage>();

        var result = new List<StateGridDailyUsage>();
        foreach (var row in array.EnumerateArray())
        {
            var day = StateGridFields.Text(row, "day");
            if (day.Length == 0) day = StateGridFields.Text(row, "date");
            var date = StateGridFields.FromDate(day);
            var usage = StateGridFields.Num(row, "dayElePq");
            if (date is null || usage is null) continue;
            result.Add(new StateGridDailyUsage(date.Value, usage.Value));
        }
        return result;
    }
}

public sealed record StateGridPowerUser(
    string ConsNo,
    string ConsNoDst,
    string ProNo,
    string OrgNo,
    string ConsType,
    string ElecTypeCode,
    string SceneType,
    string Name);

public sealed record StateGridMonthlyBill(string Month, double? Cost, double? Usage);

public sealed record StateGridDailyUsage(DateOnly Date, double Kwh);

/// <summary>
/// 国家电网适配器：95598 网页通道登录（账号 + 密码；站点题目挑战由通道自动应答），
/// 抓取绑定户号、余额 / 欠费、年度逐月电费与近 30 天日用电量。
/// 登录得到的令牌加密存放在本地会话里，不保存明文密码；令牌过期后需重新输入密码。
/// </summary>
public sealed class StateGridUtilityProvider : IUtilityProvider, IUtilityBillHistoryProvider
{
    public const string ProviderId = "state-grid";
    public const string ProtocolFamily = "sgcc-web-95598";

    private readonly StateGridWebChannel _channel;
    private readonly Func<DateTimeOffset> _clock;

    public ProviderDescriptor Descriptor { get; } = new(
        ProviderId,
        "国家电网（95598）",
        ProtocolFamily,
        new[] { UtilityKind.Electricity },
        new[]
        {
            "11", "12", "13", "14", "15", "21", "22", "23", "31", "32", "33", "34", "35", "36", "37",
            "41", "42", "43", "50", "51", "54", "61", "62", "63", "64", "65",
            "北京", "天津", "河北", "山西", "山东", "上海", "江苏", "浙江", "安徽", "福建",
            "湖北", "湖南", "河南", "江西", "四川", "重庆", "辽宁", "吉林", "黑龙江", "内蒙古",
            "陕西", "甘肃", "青海", "宁夏", "新疆", "西藏",
        },
        new[] { UtilityAuthMode.Password, UtilityAuthMode.SessionImport },
        ProviderCapability.Balance | ProviderCapability.Arrears | ProviderCapability.Bills | ProviderCapability.DailyUsage,
        ProviderTier.BuiltIn,
        "1.0");

    public StateGridUtilityProvider(HttpClient? http = null, Func<DateTimeOffset>? clock = null,
        string? baseApi = null)
    {
        _clock = clock ?? (() => DateTimeOffset.Now);
        _channel = new StateGridWebChannel(http, _clock, baseApi);
    }

    /// <summary>账号密码登录，返回可持久化的会话（只含令牌，不含密码）。</summary>
    public Task<StateGridSession> LoginAsync(string account, string password, CancellationToken ct = default)
    {
        return _channel.LoginAsync(account, password, ct);
    }

    /// <summary>用已登录会话拉取绑定户号列表，供界面逐个添加。</summary>
    public async Task<IReadOnlyList<StateGridPowerUser>> DiscoverAccountsAsync(StateGridSession session,
        CancellationToken ct = default)
    {
        var response = await _channel.CallAsync(session, StateGridProtocol.AccountsApi,
            StateGridProtocol.AccountsPayload(session), ct).ConfigureAwait(false);
        return StateGridProtocol.ParseAccounts(response);
    }

    public async Task<ProviderSession> ConnectAsync(string accountId, AuthInput input, CancellationToken ct = default)
    {
        StateGridSession session;
        if (input.Mode == UtilityAuthMode.Password)
        {
            input.Fields.TryGetValue("account", out var account);
            input.Fields.TryGetValue("password", out var password);
            session = await _channel.LoginAsync(account ?? "", password ?? "", ct).ConfigureAwait(false);
        }
        else if (input.Mode == UtilityAuthMode.SessionImport)
        {
            session = await _channel.RestoreAsync(input.Fields, ct).ConfigureAwait(false);
        }
        else
        {
            throw new UtilityAuthException("国网只支持账号密码登录或导入会话");
        }

        var now = _clock();
        var expires = session.ExpiresAtUnix > 0
            ? DateTimeOffset.FromUnixTimeSeconds(session.ExpiresAtUnix)
            : now.AddHours(24);
        return new ProviderSession(accountId, ProviderId, UtilityAuthState.Valid,
            session.ToCredentials(), now, expires);
    }

    /// <summary>账单翻月跨到本地还没缓存的年份时按需补拉该年逐月账单。</summary>
    public async Task<UtilityBillYear> FetchBillYearAsync(UtilityAccount account, ProviderSession session,
        int year, CancellationToken ct = default)
    {
        var state = StateGridSession.FromCredentials(session.Credentials);
        if (string.IsNullOrWhiteSpace(state.KeyCode) || string.IsNullOrWhiteSpace(state.Token))
            throw new UtilityAuthException("国网会话缺少令牌，请重新登录");
        if (string.IsNullOrWhiteSpace(state.PublicKey)) state.PublicKey = StateGridWebChannel.DefaultServerPublicKey;

        var accountsResp = await _channel.CallAsync(state, StateGridProtocol.AccountsApi,
            StateGridProtocol.AccountsPayload(state), ct).ConfigureAwait(false);
        var users = StateGridProtocol.ParseAccounts(accountsResp);
        var user = users.FirstOrDefault(u =>
            string.Equals(u.ConsNoDst, account.AccountNo, StringComparison.OrdinalIgnoreCase)
            || string.Equals(u.ConsNo, account.AccountNo, StringComparison.OrdinalIgnoreCase));
        if (user is null)
        {
            if (account.AccountNo.Length == 0 && users.Count > 0) user = users[0];
            else return new UtilityBillYear(Array.Empty<UtilityBill>(), Array.Empty<UtilityPayment>());
        }

        var billResp = await _channel.CallAsync(state, StateGridProtocol.BillApi,
            StateGridProtocol.BillPayload(state, user, year), ct).ConfigureAwait(false);
        var (monthly, _, _) = StateGridProtocol.ParseYearBills(billResp);
        var bills = new List<UtilityBill>();
        foreach (var month in monthly)
        {
            var period = CsgUtilityProvider.NormalizePeriod(month.Month);
            if (period.Length < 7) continue;
            var amount = month.Cost ?? 0;
            bills.Add(new UtilityBill(
                $"{account.Id}:{period}", account.Id, period, Math.Round(amount, 2),
                null, false, null, null, null,
                month.Usage is { } used ? $"用电量 {used:0.##} kWh" : null));
        }
        return new UtilityBillYear(bills, Array.Empty<UtilityPayment>());
    }

    public async Task<ProviderSnapshot> FetchAsync(UtilityAccount account, ProviderSession session,
        FetchScope scope, CancellationToken ct = default)
    {
        var state = StateGridSession.FromCredentials(session.Credentials);
        if (string.IsNullOrWhiteSpace(state.KeyCode) || string.IsNullOrWhiteSpace(state.Token))
            throw new UtilityAuthException("国网会话缺少令牌，请重新登录");
        if (string.IsNullOrWhiteSpace(state.PublicKey)) state.PublicKey = StateGridWebChannel.DefaultServerPublicKey;

        var now = _clock();
        var today = DateOnly.FromDateTime(now.LocalDateTime);

        var accountsResp = await _channel.CallAsync(state, StateGridProtocol.AccountsApi,
            StateGridProtocol.AccountsPayload(state), ct).ConfigureAwait(false);
        var users = StateGridProtocol.ParseAccounts(accountsResp);
        var user = users.FirstOrDefault(u =>
            string.Equals(u.ConsNoDst, account.AccountNo, StringComparison.OrdinalIgnoreCase)
            || string.Equals(u.ConsNo, account.AccountNo, StringComparison.OrdinalIgnoreCase));
        if (user is null)
        {
            if (account.AccountNo.Length == 0 && users.Count > 0) user = users[0];
            else
            {
                var known = users.Count == 0
                    ? "该账号下没有绑定户号"
                    : "已绑定：" + string.Join("、", users.Select(u => u.ConsNoDst));
                throw new UtilityAuthException($"当前国网账号下找不到户号 {account.AccountNo}（{known}），请重新授权对应账号");
            }
        }

        // 余额 / 欠费
        double? balance = null, arrears = null;
        var balanceResp = await _channel.CallAsync(state, StateGridProtocol.BalanceApi,
            StateGridProtocol.BalancePayload(state, user), ct).ConfigureAwait(false);
        (balance, arrears) = StateGridProtocol.ParseBalance(balanceResp);

        var readings = new List<MeterReading>();
        var bills = new List<UtilityBill>();
        var dailyUsages = new List<UtilityDailyUsage>();
        double? currentBill = null;
        double? yearUsage = null;
        var offset = TimeSpan.Zero;

        // 上月 + 本月的日用电量：月历可翻看上一月，本机没记录的日子留空
        if (scope.IncludeReadings)
        {
            var thisMonth = new DateOnly(today.Year, today.Month, 1);
            var seenDays = new HashSet<DateOnly>();
            var dailyByDate = new Dictionary<DateOnly, double>();
            foreach (var month in new[] { thisMonth.AddMonths(-1), thisMonth })
            {
                var start = month;
                var monthEnd = month.AddMonths(1).AddDays(-1);
                var end = monthEnd >= today ? today.AddDays(-1) : monthEnd;
                if (end < start) continue;
                try
                {
                    var dailyResp = await _channel.CallAsync(state, StateGridProtocol.DailyApi,
                        StateGridProtocol.DailyPayload(state, user, start.Year, start, end), ct).ConfigureAwait(false);
                    foreach (var row in StateGridProtocol.ParseDailyUsage(dailyResp))
                    {
                        if (!seenDays.Add(row.Date)) continue;
                        var kwh = Math.Round(row.Kwh, 2);
                        dailyByDate[row.Date] = kwh;
                        readings.Add(new MeterReading(account.AccountNo + ":day",
                            new DateTimeOffset(row.Date.ToDateTime(TimeOnly.MinValue), offset),
                            kwh, "kWh", ReadingKind.Energy, ReadingAggregation.Total));
                    }
                }
                catch (UtilityProviderException)
                {
                    // 日用电是补充字段：某个月失败不拖累余额、另一月与月度账单
                }
            }
            dailyUsages = dailyByDate.OrderBy(kv => kv.Key)
                .Select(kv => new UtilityDailyUsage(kv.Key, kv.Value))
                .ToList();
        }

        // 年度逐月账单
        string? currentBillPeriod = null;
        ElectricityTariff? tariff = null;
        var pricedPeriod = "";
        double? pricedUnit = null;
        if (scope.IncludeBills)
        {
            try
            {
                var billResp = await _channel.CallAsync(state, StateGridProtocol.BillApi,
                    StateGridProtocol.BillPayload(state, user, today.Year), ct).ConfigureAwait(false);
                var (monthly, totalUsage, totalCost) = StateGridProtocol.ParseYearBills(billResp);
                yearUsage = totalUsage;
                foreach (var month in monthly)
                {
                    var period = CsgUtilityProvider.NormalizePeriod(month.Month);
                    if (period.Length < 7) continue;
                    var amount = month.Cost ?? 0;
                    bills.Add(new UtilityBill(
                        $"{account.Id}:{period}", account.Id, period, Math.Round(amount, 2),
                        null, false, null, null, null,
                        month.Usage is { } used ? $"用电量 {used:0.##} kWh" : null));

                    if (month.Cost is { } cost && month.Usage is { } usedMonth && cost > 0 && usedMonth > 0
                        && string.CompareOrdinal(period, pricedPeriod) > 0)
                    {
                        pricedPeriod = period;
                        pricedUnit = Math.Round(cost / usedMonth, 4);
                    }

                    if (scope.IncludeReadings && month.Usage is { } usage)
                    {
                        readings.Add(new MeterReading(account.AccountNo + ":month",
                            new DateTimeOffset(new DateTime(int.Parse(period[..4]), int.Parse(period[5..7]), 1),
                                offset),
                            Math.Round(usage, 2), "kWh", ReadingKind.Energy, ReadingAggregation.Total));
                    }
                }

                var latestBill = bills.OrderByDescending(b => b.Period, StringComparer.Ordinal).FirstOrDefault();
                currentBill = latestBill?.Amount;
                currentBillPeriod = latestBill?.Period;
                if (pricedUnit is { } unit) tariff = new ElectricityTariff(AveragePrice: unit);
            }
            catch (UtilityProviderException)
            {
                // 月度账单失败仍保留余额与日用量
            }
        }

        var noteParts = new List<string> { "国网 95598 网页接口" };
        if (user.Name.Length > 0) noteParts.Add(user.Name);
        if (yearUsage is { } total) noteParts.Add($"本年累计 {total:0.##} kWh");
        if (tariff?.AveragePrice is { } avgPrice) noteParts.Add($"综合电价约 {avgPrice:0.####} 元/度");

        return new ProviderSnapshot(
            account.Id, ProviderId, now,
            balance, arrears, currentBill,
            DueDate: null,
            LastPaymentDate: null, LastPaymentAmount: null,
            readings, bills, Array.Empty<UtilityPayment>(),
            string.Join(" · ", noteParts),
            dailyUsages,
            currentBillPeriod,
            tariff,
            YearUsageKwh: yearUsage);
    }
}
