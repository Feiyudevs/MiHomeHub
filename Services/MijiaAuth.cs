// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Web;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 米家扫码登录流程（移植自 mijia-api QRlogin）
/// 1. GET serviceLogin → 拿 location（登录页 URL）
/// 2. GET loginUrl → 拿 loginUrl（二维码内容）+ lp（长轮询地址）
/// 3. UI 显示二维码，用户用米家 App 扫
/// 4. GET lp（120s 长轮询）→ 拿 ssecurity/passToken/userId/cUserId/location
/// 5. GET location → Cookie 里拿到 serviceToken
/// </summary>
public class MijiaAuth
{
    private const string ServiceLoginUrl = "https://account.xiaomi.com/pass/serviceLogin?_json=true&sid=mijia&_locale=zh_CN";
    private const string LoginUrlBase = "https://account.xiaomi.com/longPolling/loginUrl";

    /// <summary>扫码流程专用：需要 CookieContainer 串起 serviceLogin → lp → 回调。</summary>
    private static HttpClient NewClient() => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip
    })
    {
        // lp 是 120s 长轮询，默认 100s 超时会在等待期间被掐断
        Timeout = TimeSpan.FromSeconds(150)
    };

    /// <summary>
    /// 换 serviceToken 专用：UseCookies=false，只带我们拼的 passport Cookie。
    /// 共享 CookieContainer 会把上次登录的 serviceToken/过期会话掺进下次 serviceLogin，
    /// 表现为退出后用旧会话续期必失败、只能改扫码。
    /// </summary>
    private static HttpClient NewRefreshClient() => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip,
        UseCookies = false
    })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    private HttpClient _http = NewClient();
    public AuthData Auth { get; private set; } = new();

    /// <summary>丢弃扫码会话的 Cookie，避免退出/下次登录带上旧 Cookie。</summary>
    private void ResetHttp()
    {
        try { _http.Dispose(); } catch { }
        _http = NewClient();
    }

    private static readonly string AuthPath = Path.Combine(AppPaths.DataDir, "auth.json");

    /// <summary>
    /// 主界面当前持有的登录会话。临时登录（「仅本次生效」）的凭证只在内存里，
    /// 启动时静默续期换到的新令牌也只写回内存实例，读盘的 <see cref="LoadOrEmpty"/>
    /// 看不到这些；画面源等共用组件必须用 <see cref="LoadCurrent"/>，不能各自重新读盘。
    /// </summary>
    private static MijiaAuth? _live;

    /// <summary>登记主界面的登录会话，之后 <see cref="LoadCurrent"/> 优先用它。</summary>
    public static void SetLive(MijiaAuth auth) => _live = auth;

    /// <summary>当前生效的登录会话：有主界面会话就用它，没有（探针 / 安装器等）才读盘。</summary>
    public static MijiaAuth LoadCurrent() => _live ?? LoadOrEmpty();

    /// <summary>
    /// 进程级开关：这次登录允不允许把账号数据写到本机。
    /// 公共电脑上勾「仅本次生效」时为 false，凭证只活在内存里，关掉应用就没了；
    /// 设备列表、小爱令牌这些能反推出家里有什么的缓存也跟着不落盘。
    /// </summary>
    public static bool PersistToDisk { get; private set; } = true;

    /// <summary>
    /// 是否把凭证保存在本机。置 false 会立刻删掉已有凭证与设备缓存（含上一次正常登录留下的），
    /// 保证这台机器上不会同时留着旧登录和临时登录两份数据。
    /// </summary>
    public bool PersistCredentials
    {
        get => PersistToDisk;
        set
        {
            if (PersistToDisk == value) return;
            PersistToDisk = value;
            if (value) return;
            DeleteStored();
            DeviceCacheStore.Clear();
        }
    }

    /// <summary>删掉本机凭证文件；文件不在或删不掉都不影响运行（删不掉只记日志）。</summary>
    public static void DeleteStored()
    {
        try
        {
            if (File.Exists(AuthPath)) File.Delete(AuthPath);
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.Note($"[auth] 删除本机凭证失败: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public static MijiaAuth LoadOrEmpty()
    {
        var a = new MijiaAuth();
        try
        {
            if (!File.Exists(AuthPath)) return a;

            var text = File.ReadAllText(AuthPath);

            // 旧版（macOS ≤1.0.x）把整份 auth.json 存进登录钥匙串，文件里只剩 "keychain:1"。
            // 新版彻底不碰钥匙串：读一次就弹一次「想使用登录钥匙串，请输入钥匙串密码」，
            // 用户看到只会当成可疑软件。这里直接按未登录处理，把这个只剩标记的文件删掉，
            // 让用户重新扫码一次；钥匙串里那条旧条目留着也无害，新版永远不去读它。
            if (SecretStore.IsLegacyKeychain(text))
            {
                RuntimeDiagnostics.Note("[auth] 检测到旧版钥匙串凭证，按未登录处理（不再访问钥匙串）");
                try { File.Delete(AuthPath); } catch { }
                return a;
            }

            var legacyPlaintext = false;

            if (SecretStore.IsProtected(text))
            {
                // 本机加密文件 / DPAPI：解密失败（换机器 / 换账户）按未登录处理
                var json = SecretStore.Unprotect(text);
                if (json is null) return a;
                a.Auth = JsonSerializer.Deserialize<AuthData>(json) ?? new AuthData();
            }
            else
            {
                a.Auth = JsonSerializer.Deserialize<AuthData>(text) ?? new AuthData();
                legacyPlaintext = true;
            }

            // 旧版本明文 auth.json：读入后立即改写为本机加密（DPAPI / AES-GCM），完成一次性迁移
            if (legacyPlaintext
                && (!string.IsNullOrEmpty(a.Auth.ServiceToken) || !string.IsNullOrEmpty(a.Auth.PassToken)))
                a.Save();
        }
        catch (Exception ex)
        {
            // 读不回来就按未登录处理，但不能一声不响：登录态莫名消失时，
            // 要能看出是文件损坏、DPAPI 换账户，还是磁盘 IO 失败
            RuntimeDiagnostics.Note($"[auth] 登录态读取失败，按未登录处理: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            // 设备缓存按账号分文件，这里把当前账号告诉缓存层（空串＝未登录）
            AccountStore.ActiveUid = a.Auth.UserId;
        }
        return a;
    }

    public bool HasValidAuth()
    {
        return !string.IsNullOrEmpty(Auth.ServiceToken)
            && !string.IsNullOrEmpty(Auth.SSecurity)
            && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < Auth.ExpireTime;
    }

    /// <summary>是否还留着 passToken：有就能在启动时静默换新 serviceToken，不必重新扫码。</summary>
    public bool CanQuickLogin() => !string.IsNullOrEmpty(Auth.PassToken);

    /// <summary>
    /// 退出登录：会话、passToken 与设备标识一并清掉，凭证文件直接删除，
    /// 本机不留任何登录数据，下次必须重新扫码（公共电脑上退出即无痕）。
    /// </summary>
    public void Logout()
    {
        Auth = new AuthData();
        DeleteStored();
        ResetHttp();
    }

    /// <summary>
    /// 切换到另一个已保存的账号：整套凭证换掉、重置扫码会话并按新账号落盘。
    /// 调用方随后清空界面数据再重建客户端；<see cref="AccountStore.ActiveUid"/> 同步换过去，
    /// 设备缓存才会读新账号那一份。
    /// </summary>
    public void SwitchTo(AuthData auth)
    {
        Auth = auth;
        ResetHttp();
        AccountStore.ActiveUid = auth.UserId;
        Save();
    }

    public void Save()
    {
        // 当前账号先行：即使这次是临时登录不落盘，缓存分层也要认对账号
        AccountStore.ActiveUid = Auth.UserId;
        // 临时登录（仅本次生效）：凭证只留在内存，一个字节都不落盘
        if (!PersistToDisk)
        {
            RuntimeDiagnostics.Note("[auth] 临时登录（仅本次生效）：凭证只留内存，不写 auth.json");
            return;
        }

        var dir = Path.GetDirectoryName(AuthPath)!;
        Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(Auth, new JsonSerializerOptions { WriteIndented = true });

        // 本机加密落盘（仅当前系统用户 / 当前这台机器可解）。
        // 加密不可用时宁可这次不落盘（本进程内仍是登录状态），也不把账号权限写成明文。
        var protectedText = SecretStore.Protect(json);
        if (protectedText is null)
        {
            RuntimeDiagnostics.Note("[auth] 加密存储不可用，本次不落盘（避免明文保存凭证）");
            return;
        }

        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllText(AuthPath, protectedText);
            RuntimeDiagnostics.Note($"[auth] 凭证已写入 auth.json（{protectedText.Length} 字符）");
        }
        catch (Exception ex)
        {
            // 写盘失败不影响本次内存里的登录，但要留下原因，免得之后像“莫名未登录”
            RuntimeDiagnostics.Note($"[auth] 凭证写入 auth.json 失败，本次不落盘: {ex.GetType().Name}: {ex.Message}");
            return;
        }
        if (OperatingSystem.IsMacOS())
        {
            // 凭证文件只给当前用户读写：同目录下别的账户、访达里其它用户都读不到。
            try { File.SetUnixFileMode(AuthPath, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
        }
    }

    private string Ua => string.IsNullOrEmpty(Auth.UA)
        ? (Auth.UA = $"Android-15-11.0.701-Xiaomi-23046RP50C-OS2.0-" +
                    $"{RandomHex(40)}-CN-{RandomHex(32)}-{RandomHex(32)}-SmartHome-MI_APP_STORE-{RandomHex(40)}|{RandomHex(40)}|{Auth.PassO}-64")
        : Auth.UA;

    private static string RandomHex(int n)
    {
        const string c = "0123456789abcdef";
        var b = new char[n];
        var r = Random.Shared;
        for (var i = 0; i < n; i++) b[i] = c[r.Next(c.Length)];
        return new string(b);
    }

    private static string RandomBase64(int n)
    {
        const string c = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ_-";
        var b = new char[n];
        var r = Random.Shared;
        for (var i = 0; i < n; i++) b[i] = c[r.Next(c.Length)];
        return new string(b);
    }

    private void EnsureDeviceId()
    {
        if (string.IsNullOrEmpty(Auth.DeviceId)) Auth.DeviceId = RandomBase64(16);
        if (string.IsNullOrEmpty(Auth.PassO)) Auth.PassO = RandomHex(16);
    }

    /// <summary>装上 passport 侧身份 Cookie（serviceLogin 认这套）。</summary>
    private void UsePassportCookies()
    {
        _http.DefaultRequestHeaders.Clear();
        _http.DefaultRequestHeaders.Add("User-Agent", Ua);
        _http.DefaultRequestHeaders.Add("Cookie",
            $"deviceId={Auth.DeviceId};pass_o={Auth.PassO};passToken={Auth.PassToken};" +
            $"userId={Auth.UserId};cUserId={Auth.CUserId};uLocale=zh_CN;");
    }

    /// <summary>最近一次 RefreshServiceTokenAsync 失败原因（成功时为 null）。</summary>
    public string? LastRefreshError { get; private set; }

    /// <summary>
    /// 用已存的 passToken 换「与该服务配对」的 ssecurity + serviceToken，无需重新扫码。
    /// 必须用 serviceLogin 响应里的 ssecurity 去配它自己 location 下发的 serviceToken；
    /// 用扫码长轮询响应里的 ssecurity 会被判 code=4 auth error。
    /// 每次独立建连，不复用扫码会话的 CookieContainer。
    /// </summary>
    public async Task<bool> RefreshServiceTokenAsync(CancellationToken ct = default)
    {
        LastRefreshError = null;
        EnsureDeviceId();
        using var http = NewRefreshClient();
        http.DefaultRequestHeaders.Add("User-Agent", Ua);
        http.DefaultRequestHeaders.Add("Cookie",
            $"deviceId={Auth.DeviceId};pass_o={Auth.PassO};passToken={Auth.PassToken};" +
            $"userId={Auth.UserId};cUserId={Auth.CUserId};uLocale=zh_CN;");

        try
        {
            var resp = await http.GetAsync(ServiceLoginUrl, ct);
            var text = (await resp.Content.ReadAsStringAsync(ct)).Replace("&&&START&&&", "");
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.TryGetProperty("code", out var c) && c.GetInt32() != 0)
            {
                LastRefreshError = $"serviceLogin code={c.GetInt32()} {Text(root, "description")}";
                return false;
            }
            var ssecurity = Text(root, "ssecurity");
            var location = Text(root, "location");
            if (string.IsNullOrEmpty(ssecurity) || string.IsNullOrEmpty(location))
            {
                LastRefreshError = "serviceLogin 未返回 ssecurity/location";
                return false;
            }

            var locResp = await http.GetAsync(location, ct);
            if ((int)locResp.StatusCode != 200)
            {
                LastRefreshError = $"location HTTP {(int)locResp.StatusCode}";
                return false;
            }
            var token = "";
            if (locResp.Headers.TryGetValues("Set-Cookie", out var cookies))
            {
                foreach (var setCookie in cookies)
                {
                    var kv = setCookie.Split(';')[0];
                    var idx = kv.IndexOf('=');
                    if (idx <= 0) continue;
                    if (kv[..idx] == "serviceToken") token = kv[(idx + 1)..];
                }
            }
            if (string.IsNullOrEmpty(token))
            {
                LastRefreshError = "location 未下发 serviceToken";
                return false;
            }

            Auth.SSecurity = ssecurity;
            Auth.ServiceToken = token;
            // 换到的新会话重新计 30 天，否则过期时间一直停在扫码那一刻，
            // 明明能自动续期，启动却被判成未登录
            Auth.ExpireTime = DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeMilliseconds();
            Save();
            return true;
        }
        catch (OperationCanceledException)
        {
            LastRefreshError = "已取消";
            return false;
        }
        catch (Exception ex)
        {
            LastRefreshError = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    /// <summary>第一步：获取扫码所需数据（loginUrl 用作二维码内容，lp 用于长轮询）</summary>
    public async Task<(string loginUrl, string lp)?> GetQrLoginDataAsync(CancellationToken ct = default)
    {
        // 每次扫码都从干净 Cookie 会话开始，避免上次登录/长轮询残留干扰
        ResetHttp();
        EnsureDeviceId();
        UsePassportCookies();

        // 1) serviceLogin 拿 location
        var resp = await _http.GetAsync(ServiceLoginUrl, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        text = text.Replace("&&&START&&&", "");
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        if (!root.TryGetProperty("location", out var locEl)) return null;
        var location = locEl.GetString()!;

        // 2) 解析 location 的 query，拼到 loginUrl
        var uri = new Uri(location);
        var qs = HttpUtility.ParseQueryString(uri.Query);
        var qb = new StringBuilder();
        qb.Append(LoginUrlBase).Append("?");
        foreach (var k in qs.AllKeys)
        {
            if (k == null) continue;
            qb.Append(Uri.EscapeDataString(k)).Append("=").Append(Uri.EscapeDataString(qs[k] ?? "")).Append("&");
        }
        qb.Append("theme=&bizDeviceType=&_hasLogo=false&_qrsize=240&_dc=").Append(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        var resp2 = await _http.GetAsync(qb.ToString(), ct);
        var text2 = await resp2.Content.ReadAsStringAsync(ct);
        text2 = text2.Replace("&&&START&&&", "");
        using var doc2 = JsonDocument.Parse(text2);
        var root2 = doc2.RootElement;
        if (root2.TryGetProperty("code", out var c) && c.GetInt32() != 0) return null;
        var loginUrl = root2.GetProperty("loginUrl").GetString()!;
        var lp = root2.GetProperty("lp").GetString()!;
        return (loginUrl, lp);
    }

    /// <summary>最近一次 WaitForScanAsync 失败原因（成功或无响应时为 null）。</summary>
    public string? LastScanError { get; private set; }

    /// <summary>取字段文本：小米部分字段（userId 等）是 Number，GetString() 会抛类型异常。</summary>
    private static string Text(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var el)) return "";
        return el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : el.GetRawText();
    }

    /// <summary>从响应的 Set-Cookie 里取 serviceToken（没有就返回空串）。</summary>
    private static string ReadServiceToken(HttpResponseMessage resp)
    {
        var token = "";
        if (resp.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            foreach (var setCookie in cookies)
            {
                var kv = setCookie.Split(';')[0];
                var idx = kv.IndexOf('=');
                if (idx <= 0) continue;
                if (kv[..idx] == "serviceToken") token = kv[(idx + 1)..];
            }
        }
        return token;
    }

    /// <summary>
    /// 拿 lp 下发的 location 换 serviceToken。HttpClient 是 AllowAutoRedirect=false，重定向链要自己跟：
    /// 有的账号回调会先跳到中间页，serviceToken 要到下一跳才下发，只看第一跳会误判成失败。
    /// </summary>
    private async Task<(string token, int status)> FetchServiceTokenAsync(string callback, CancellationToken ct)
    {
        var url = callback;
        var status = 0;
        for (var hop = 0; hop < 6 && !string.IsNullOrEmpty(url); hop++)
        {
            using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            status = (int)resp.StatusCode;
            var token = ReadServiceToken(resp);
            if (!string.IsNullOrEmpty(token)) return (token, status);
            var next = resp.Headers.Location;
            if (status is < 300 or >= 400 || next == null) return ("", status);
            url = next.IsAbsoluteUri ? next.ToString() : new Uri(new Uri(url), next).ToString();
        }
        return ("", status);
    }

    /// <summary>第二步：长轮询等待用户扫码（最长 120s）。成功后填充 Auth 并保存。取消登录时传入的 ct 会立刻打断。</summary>
    public async Task<bool> WaitForScanAsync(string lp, CancellationToken ct = default)
    {
        LastScanError = null;
        var raw = "";
        var lastCallbackStatus = 0;
        // 复用 _http：lp 与回调都依赖第一步登录页下发的 Cookie 会话
        try
        {
            var resp = await _http.GetAsync(lp, ct);
            raw = await resp.Content.ReadAsStringAsync(ct);
            ct.ThrowIfCancellationRequested();
            var text = raw.Replace("&&&START&&&", "");
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.TryGetProperty("code", out var c) && c.GetInt32() != 0)
            {
                LastScanError = $"lp 返回 code={c.GetInt32()} {Text(root, "description")}";
                return false;
            }

            Auth.SSecurity = Text(root, "ssecurity");
            Auth.UserId = Text(root, "userId");
            Auth.CUserId = Text(root, "cUserId");
            Auth.PassToken = Text(root, "passToken");
            Auth.ExpireTime = DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeMilliseconds();
            // lp 已经下发了 passToken / userId：先落盘再换 serviceToken。
            // 换 serviceToken 这一步偶发失败时凭证也已经在盘上，重启就能靠 passToken 自动续期，
            // 不会把手机端已经确认成功的用户一直留在「扫码超时或失败」界面
            Save();

            // 第三步：GET location，从 Set-Cookie 里拿 serviceToken
            var token = "";
            try
            {
                // lp 回来相当于 passport 侧 Cookie 已换成新身份，回调前同步成新的凭证
                UsePassportCookies();
                (token, lastCallbackStatus) = await FetchServiceTokenAsync(Text(root, "location"), ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                RuntimeDiagnostics.Note($"[auth] 回调取 serviceToken 出错，改走 passToken 续期: {ex.GetType().Name}: {ex.Message}");
            }

            if (!string.IsNullOrEmpty(token))
            {
                Auth.ServiceToken = token;
                Save();
                return true;
            }

            // 回调没下发 serviceToken：拿刚拿到的 passToken 直接走一遍续期链路
            RuntimeDiagnostics.Note($"[auth] 回调未下发 serviceToken（HTTP {lastCallbackStatus}），改用 passToken 续期");
            if (await RefreshServiceTokenAsync(ct))
            {
                Save();
                return true;
            }
            LastScanError = $"回调 HTTP {lastCallbackStatus} 未下发 serviceToken，续期也失败：{LastRefreshError}";
            return false;
        }
        catch (OperationCanceledException)
        {
            LastScanError = "已取消";
            return false;
        }
        catch (Exception ex)
        {
            var preview = raw.Length > 160 ? raw[..160] : raw;
            LastScanError = $"{ex.GetType().Name}: {ex.Message} | lp={preview}";
            // lp 已经把 passToken 写进 Auth（本次刚拿到的，或本机原有的）：解析 / 回调出岔子时
            // 再用 passToken 换一次 serviceToken，能救回来就不算登录失败
            if (!ct.IsCancellationRequested
                && !string.IsNullOrEmpty(Auth.PassToken)
                && !string.IsNullOrEmpty(Auth.UserId))
            {
                try
                {
                    if (await RefreshServiceTokenAsync(ct))
                    {
                        Save();
                        return true;
                    }
                }
                catch (OperationCanceledException) { /* 用户取消，按失败返回 */ }
                catch (Exception refreshEx)
                {
                    RuntimeDiagnostics.Note($"[auth] passToken 续期兜底也失败: {refreshEx.GetType().Name}: {refreshEx.Message}");
                }
            }
            return false;
        }
    }
}
