// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace MiHomeHub.Services;

/// <summary>
/// 账号信息（昵称 / 头像）接口探针（只读）。
///
/// 扫码登录只落下 userId / passToken / serviceToken，没有昵称和头像。
/// 探针分两段：
/// 1. 候选账号路径逐个打一遍 —— 404 就是路径猜错，200 就落原始响应；
/// 2. 把业务里已经在用、确定能通的接口（家庭列表 / 设备列表）导出来，
///    扫一遍有没有现成的昵称 / 头像字段（owner、member 这类结构里最容易藏）。
///
/// 用法：MiHomeHub.exe --account-probe
/// 输出：%APPDATA%\Feiyu\MiHomeHub\diagnostics\account-probe\{summary.txt, raw\*.json}
/// </summary>
internal static class AccountProbe
{
    /// <summary>候选接口：路径 + 是否需要带 uid 参数。</summary>
    private static readonly (string Uri, bool WithUid)[] Candidates =
    {
        ("/v2/user/statistics", false),        // 对照：业务里已在用，能证明会话与解码正常
        ("/v2/user/profile", false),
        ("/v2/user/info", false),
        ("/v2/user/user_info", false),
        ("/v2/user/get_user_info", false),
        ("/v2/user/get_profile", false),
        ("/v2/user/getUserInfo", false),
        ("/v2/user/get_user_info_list", false),
        ("/v2/user/user_list", false),
        ("/user/profile", false),
        ("/user/info", false),
        ("/user/get_user_info", false),
        ("/v2/home/user_info", false),
        ("/v2/home/get_user_info", false),
        ("/v2/home/get_user_info_list", false),
        ("/v2/home/member_list", false),
        ("/v2/homeroom/get_home_members", false),
        ("/v2/homeroom/member_list", false),
        ("/v2/member/member_list", false),
        ("/v2/member/member_info", false),
        ("/v2/member/profile", true),
        ("/v2/user/profile", true),
    };

    public static async Task RunAsync()
    {
        var dir = Path.Combine(AppPaths.DiagnosticsDir, "account-probe");
        var rawDir = Path.Combine(dir, "raw");
        Directory.CreateDirectory(rawDir);
        var lines = new List<string> { $"MiHomeHub 账号信息接口探针  {DateTime.Now:yyyy-MM-dd HH:mm:ss}" };

        var auth = MijiaAuth.LoadOrEmpty();
        if (string.IsNullOrEmpty(auth.Auth.ServiceToken))
        {
            lines.Add("!! 没有登录态");
            Finish(dir, lines);
            return;
        }
        if (!auth.HasValidAuth() && !await auth.RefreshServiceTokenAsync())
        {
            lines.Add($"!! 续期失败：{auth.LastRefreshError ?? "未知"}");
            Finish(dir, lines);
            return;
        }

        lines.Add($"userId={auth.Auth.UserId}  cUserId={auth.Auth.CUserId}");
        lines.Add("");

        using var client = new MijiaClient(auth);

        // ── 一、候选账号路径 ──
        lines.Add("── 候选账号接口（api.mijia.tech/app）──");
        foreach (var (uri, withUid) in Candidates)
        {
            var payload = new Dictionary<string, object>();
            if (withUid) payload["uid"] = auth.Auth.UserId;
            var tag = withUid ? uri + " (带 uid)" : uri;

            string? body;
            try
            {
                var (bytes, nonce) = await client.PostSignedAsync(uri, payload);
                var decoded = Decode(bytes, nonce, auth.Auth.SSecurity);
                if (decoded == null)
                {
                    lines.Add($"  {tag,-38} 非 JSON（{bytes.Length} 字节）：{OneLine(Encoding.UTF8.GetString(bytes), 100)}");
                    continue;
                }
                body = decoded;
            }
            catch (Exception ex)
            {
                lines.Add($"  {tag,-38} !! {ex.GetType().Name}: {OneLine(ex.Message, 100)}");
                continue;
            }

            File.WriteAllText(Path.Combine(rawDir, Slug(uri) + (withUid ? "_uid" : "") + ".json"), body);
            using var doc = JsonDocument.Parse(body);
            var env = doc.RootElement;
            lines.Add($"  {tag,-38} code={EnvCode(env)} msg={OneLine(EnvMessage(env), 50)} 长度={body.Length}");
            AppendHits(lines, env, maxDepth: 3, budget: 12);
            await Task.Delay(120);
        }

        // ── 二、已知可用接口：昵称 / 头像是不是本来就在里面 ──
        lines.Add("");
        lines.Add("── 已知可用接口（家庭 / 设备列表里找现成字段）──");
        JsonElement merged;
        try
        {
            merged = await client.RequestRawAsync("/v2/homeroom/gethome_merged", new
            {
                fg = true, fetch_share = true, fetch_share_dev = true,
                fetch_cariot = true, limit = 300, app_ver = 7, plat_form = 0
            });
        }
        catch (Exception ex)
        {
            lines.Add($"  gethome_merged !! {ex.GetType().Name}: {OneLine(ex.Message, 100)}");
            Finish(dir, lines);
            return;
        }
        Dump(lines, rawDir, "gethome_merged", merged, maxDepth: 6, budget: 40);

        var inner = merged.TryGetProperty("result", out var innerEl) ? innerEl : merged;
        if (inner.TryGetProperty("homelist", out var homes) &&
            homes.ValueKind == JsonValueKind.Array && homes.GetArrayLength() > 0)
        {
            var home = homes[0];
            var homeIdText = home.TryGetProperty("id", out var idEl) ? idEl.ToString() : "";
            var ownerUid = home.TryGetProperty("uid", out var uidEl) ? uidEl.ToString() : "";
            object homeId = long.TryParse(homeIdText, out var hid) ? hid : homeIdText;
            lines.Add($"  第一个家庭：id={homeIdText} uid={ownerUid} name={(home.TryGetProperty("name", out var ne) ? ne.ToString() : "")}");

            try
            {
                var dev = await client.RequestRawAsync("/home/home_device_list", new
                {
                    home_owner = ownerUid,
                    home_id = homeId,
                    limit = 20,
                    start_did = "",
                    get_split_device = true,
                    support_smart_home = true,
                    get_cariot_device = true,
                    get_third_device = true
                });
                Dump(lines, rawDir, "home_device_list", dev, maxDepth: 6, budget: 60);
            }
            catch (Exception ex)
            {
                lines.Add($"  home_device_list !! {ex.GetType().Name}: {OneLine(ex.Message, 100)}");
            }

            // ── 三、每个家庭的成员列表：自己的昵称 / 头像是不是每家不同 ──
            lines.Add("");
            lines.Add("── 各家庭成员列表（对照自己的昵称 / 头像）──");
            var n = 0;
            foreach (var h in homes.EnumerateArray())
            {
                n++;
                var hidText = h.TryGetProperty("id", out var hidEl) ? hidEl.ToString() : "";
                var payload = new Dictionary<string, object> { ["home_id"] = long.TryParse(hidText, out var hidNum) ? hidNum : hidText };
                try
                {
                    var (bytes, nonce) = await client.PostSignedAsync("/v2/homeroom/member_list", payload);
                    var body = Decode(bytes, nonce, auth.Auth.SSecurity);
                    if (body == null)
                    {
                        lines.Add($"  家庭{n} id={hidText,-14} 非 JSON：{OneLine(Encoding.UTF8.GetString(bytes), 60)}");
                        continue;
                    }
                    File.WriteAllText(Path.Combine(rawDir, $"member_list_home{n}.json"), body);
                    using var doc = JsonDocument.Parse(body);
                    var res = doc.RootElement.TryGetProperty("result", out var resEl) ? resEl : doc.RootElement;
                    var selfUid = auth.Auth.UserId;
                    var selfText = "(成员列表里没有自己)";
                    if (res.TryGetProperty("userdetail", out var details) && details.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var d in details.EnumerateArray())
                        {
                            var uid = d.TryGetProperty("uid", out var uidE) ? uidE.ToString() : "";
                            var nick = d.TryGetProperty("nick_name", out var nickEl) ? nickEl.ToString() : "";
                            var icon = d.TryGetProperty("icon", out var ie) ? ie.ToString() : "";
                            var mark = uid == selfUid ? " ← 自己" : "";
                            lines.Add($"  家庭{n} {nick,-10} uid={uid,-12} icon={OneLine(icon, 90)}{mark}");
                            if (uid == selfUid) selfText = $"{nick} / {icon}";
                        }
                    }
                    lines.Add($"  家庭{n} id={hidText,-14} 自己的记录：{OneLine(selfText, 110)}");
                }
                catch (Exception ex)
                {
                    lines.Add($"  家庭{n} id={hidText,-14} !! {ex.GetType().Name}: {OneLine(ex.Message, 90)}");
                }
                await Task.Delay(120);
            }
        }

        Finish(dir, lines);
    }

    private static void Dump(List<string> lines, string rawDir, string name, JsonElement env, int maxDepth, int budget)
    {
        var raw = env.GetRawText();
        File.WriteAllText(Path.Combine(rawDir, name + ".json"), raw);
        lines.Add($"  {name,-22} code={EnvCode(env)} msg={OneLine(EnvMessage(env), 40)} 长度={raw.Length}");
        AppendHits(lines, env, maxDepth, budget);
    }

    /// <summary>
    /// 按 MijiaClient 同一套规则解响应：明文 JSON → RC4 → RC4 + gzip。
    /// 都解不开返回 null，由调用方把原始字节打出来看是什么（多半是 404 的纯文本）。
    /// </summary>
    private static string? Decode(byte[] bytes, string nonce, string ssecurity)
    {
        var text = Encoding.UTF8.GetString(bytes);
        try
        {
            using var probe = JsonDocument.Parse(text);
            return text;
        }
        catch (JsonException)
        {
            // 走加密分支
        }

        try
        {
            var signedNonce = MijiaCrypto.SignedNonce(ssecurity, nonce);
            var dec = MijiaCrypto.Rc4Decrypt(signedNonce, text.Trim());
            var plain = Encoding.UTF8.GetString(dec);
            try
            {
                using var probe = JsonDocument.Parse(plain);
                return plain;
            }
            catch (JsonException)
            {
                // 再试 gzip
            }

            using var ms = new MemoryStream(dec);
            using var gz = new GZipStream(ms, CompressionMode.Decompress);
            using var sr = new StreamReader(gz, Encoding.UTF8);
            return sr.ReadToEnd();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>把响应里像昵称 / 头像 / 用户名的字段摘出来（有层数上限与条数预算）。</summary>
    private static void AppendHits(List<string> lines, JsonElement el, int maxDepth, int budget,
        string path = "", int depth = 0, int[]? seen = null, bool broad = false)
    {
        seen ??= new[] { 0 };
        if (depth > maxDepth || seen[0] >= budget) return;

        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in el.EnumerateObject())
                {
                    if (seen[0] >= budget) return;
                    var p = path.Length == 0 ? prop.Name : path + "." + prop.Name;
                    if (IsInteresting(prop.Name, broad) && prop.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                    {
                        lines.Add($"      › {p} = {OneLine(prop.Value.ToString(), 140)}");
                        seen[0]++;
                    }
                    AppendHits(lines, prop.Value, maxDepth, budget, p, depth + 1, seen, broad);
                }
                break;
            case JsonValueKind.Array:
                var i = 0;
                foreach (var item in el.EnumerateArray())
                {
                    if (i++ >= 8 || seen[0] >= budget) break;   // 只看前几条，够认字段名就行
                    AppendHits(lines, item, maxDepth, budget, $"{path}[{i}]", depth + 1, seen, broad);
                }
                break;
        }
    }

    private static bool IsInteresting(string name, bool broad)
    {
        foreach (var key in new[] { "nick", "icon", "avatar", "portrait", "photo", "headimg", "head_img", "username", "uid", "owner_name", "member_name" })
            if (name.Contains(key, StringComparison.OrdinalIgnoreCase)) return true;
        if (broad)
            foreach (var key in new[] { "name", "id", "member", "role" })
                if (name.Equals(key, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static string EnvCode(JsonElement root)
        => root.TryGetProperty("code", out var c) ? c.ToString() : "(无)";

    private static string EnvMessage(JsonElement root)
    {
        foreach (var name in new[] { "message", "description", "msg" })
            if (root.TryGetProperty(name, out var m) && m.ValueKind == JsonValueKind.String) return m.GetString() ?? "";
        return "";
    }

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s)
            if (char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-') sb.Append(ch);
            else if (ch is '/' or '?' or '=' or '&' or ':') sb.Append('_');
        var text = sb.ToString().Trim('_');
        return text.Length > 60 ? text[^60..] : text;
    }

    /// <summary>多行内容压成一行，方便读 summary。</summary>
    private static string OneLine(string s, int max)
    {
        s = s.Replace("\r", " ").Replace("\n", " ").Trim();
        while (s.Contains("  ", StringComparison.Ordinal)) s = s.Replace("  ", " ");
        return s.Length <= max ? s : s[..max] + "…";
    }

    private static void Finish(string dir, List<string> lines)
    {
        var text = string.Join(Environment.NewLine, lines);
        File.WriteAllText(Path.Combine(dir, "summary.txt"), text);
        Console.WriteLine(text);
    }
}
