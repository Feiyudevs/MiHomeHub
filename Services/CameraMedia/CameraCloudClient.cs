// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 米家摄像头云端回看：看家事件列表、单条云存录像（m3u8）、缩略图。
/// <para>
/// 走的是米家 App 摄像机插件同一套私有接口，域名在 business.smartcamera；
/// 签名与项目里的米家 OpenAPI 完全一样（RC4-drop1024 + SHA1），区别只有 GET 和 query。
/// 接口随时可能随插件升级变化，失败时调用方要退回「本机录像 / 实时画面」。
/// </para>
/// </summary>
public sealed class CameraCloudClient : IDisposable
{
    private const string Region = "CN";
    private const string Language = "zh_CN";
    private const int EventPageLimit = 50;

    private static readonly string[] EventHosts =
    {
        "https://business.smartcamera.api.io.mi.com",
        // 部分米家服务账号只认 mijia.tech 这条域名，两个都试，成功一个就记住
        "https://app.business.smartcamera.api.mijia.tech",
    };

    private readonly MijiaAuth _auth;
    private readonly HttpClient _http;
    private string? _host;

    public CameraCloudClient(MijiaAuth? auth = null)
    {
        _auth = auth ?? MijiaAuth.LoadCurrent();
        _http = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        })
        {
            Timeout = TimeSpan.FromSeconds(20),
        };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", _auth.Auth.UA);
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", BuildCookie());
    }

    public bool HasLogin => !string.IsNullOrEmpty(_auth.Auth.SSecurity) && !string.IsNullOrEmpty(_auth.Auth.ServiceToken);

    /// <summary>
    /// 诊断探针用：打开后把事件列表的 <c>thirdPartPlayUnits</c> 原样留一份，
    /// 便于核对云端到底给了哪些类型字段（eventType 常是 Undefined 这类原始枚举名）。
    /// 正常运行时保持关闭，不占内存。
    /// </summary>
    internal static bool CaptureRawEvents;

    /// <summary>最近一次事件列表的原始单元数组 JSON（<see cref="CaptureRawEvents"/> 打开时才有值）。</summary>
    internal static string? LastRawUnitsJson;

    /// <summary>
    /// 最近一次事件列表的完整响应体 JSON（<see cref="CaptureRawEvents"/> 打开时才有值）。
    /// 单元数组找不到时它就是唯一线索：能看出服务端换了字段名，还是这一天确实没有事件。
    /// </summary>
    internal static string? LastRawBodyJson;

    /// <summary>
    /// 诊断探针用：请求发出前改一次查询参数，用来核对服务端到底认哪套时间单位 / 类型名。
    /// 正常运行时为 null。
    /// </summary>
    internal static Action<Dictionary<string, string>>? EventQueryTweak;

    private static void CaptureUnits(JsonElement? units, JsonElement body)
    {
        if (!CaptureRawEvents) return;
        if (body.ValueKind == JsonValueKind.Object) LastRawBodyJson = body.GetRawText();
        if (units == null) return;
        if (units.Value.ValueKind != JsonValueKind.Array) return;
        LastRawUnitsJson = units.Value.GetRawText();
    }

    private string BuildCookie()
    {
        var a = _auth.Auth;
        return $"userId={a.UserId}; cUserId={a.CUserId}; yetAnotherServiceToken={a.ServiceToken}; serviceToken={a.ServiceToken}; " +
               $"channel=MI_APP_STORE; countryCode={Region}; PassportDeviceId={a.DeviceId}; locale={Language}";
    }

    // ===== 事件列表 =====

    /// <summary>
    /// 拉某一天（本地时间 0 点 ~ 次日 0 点）的全部看家事件。
    /// 自动翻页；单页上限 50，官方超过 60 会报 400201。
    /// </summary>
    public async Task<List<CameraCloudEvent>> GetEventsAsync(
        MijiaDevice device, DateTime day, CancellationToken ct = default)
    {
        var begin = new DateTime(day.Year, day.Month, day.Day, 0, 0, 0, DateTimeKind.Local);
        var end = begin.AddDays(1);
        var list = new List<CameraCloudEvent>();
        var cursorEnd = new DateTimeOffset(end).ToUnixTimeMilliseconds();
        var beginMs = new DateTimeOffset(begin).ToUnixTimeMilliseconds();

        // 服务端分页：只有 isContinue=true 且 nextTime 确实往前退才算还有下一页。
        // 不能按「这一页不足 limit 条就停」判断——needMerge 合并或服务端限流时一页常常不到 50 条，
        // 那样会在第一页就截断，当天后面的事件全丢。
        for (var page = 0; page < 200; page++)
        {
            ct.ThrowIfCancellationRequested();
            var data = new Dictionary<string, string>
            {
                ["did"] = device.Did,
                ["model"] = device.Model,
                ["doorBell"] = IsDoorbell(device.Model) ? "true" : "false",
                ["eventType"] = "Default",
                ["needMerge"] = "true",
                ["sortType"] = "DESC",
                ["region"] = Region,
                ["language"] = Language,
                ["beginTime"] = beginMs.ToString(CultureInfo.InvariantCulture),
                ["endTime"] = cursorEnd.ToString(CultureInfo.InvariantCulture),
                ["limit"] = EventPageLimit.ToString(CultureInfo.InvariantCulture),
            };

            EventQueryTweak?.Invoke(data);
            var root = await GetJsonAsync("/common/app/get/eventlist", data, ct).ConfigureAwait(false);
            var body = Unwrap(root);
            var units = FindUnits(body);
            CaptureUnits(units, body);
            if (units == null) break;

            foreach (var u in units.Value.EnumerateArray())
            {
                var ev = ParseEvent(u);
                if (ev != null) list.Add(ev);
            }

            if (!GetBool(body, "isContinue") || units.Value.GetArrayLength() == 0) break;
            var next = GetLong(body, "nextTime");
            if (next <= 0 || next >= cursorEnd) break;
            cursorEnd = next;
        }

        // 去重（翻页边界可能重复）并按时间从新到旧
        return list
            .GroupBy(e => e.FileId.Length > 0 ? e.FileId : $"{e.CreateTimeMs}:{e.EventType}")
            .Select(g => g.First())
            .OrderByDescending(e => e.CreateTimeMs)
            .ToList();
    }

    /// <summary>
    /// 只拉最近 lookbackSeconds 秒内的看家事件，给后台事件提醒用：一页、不翻页，
    /// 一分钟一拍也只花一次请求。返回按时间从新到旧。
    /// </summary>
    public async Task<List<CameraCloudEvent>> GetRecentEventsAsync(
        MijiaDevice device, int lookbackSeconds, CancellationToken ct = default)
    {
        var endMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var beginMs = endMs - Math.Max(30, lookbackSeconds) * 1000L;
        var data = new Dictionary<string, string>
        {
            ["did"] = device.Did,
            ["model"] = device.Model,
            ["doorBell"] = IsDoorbell(device.Model) ? "true" : "false",
            ["eventType"] = "Default",
            ["needMerge"] = "true",
            ["sortType"] = "DESC",
            ["region"] = Region,
            ["language"] = Language,
            ["beginTime"] = beginMs.ToString(CultureInfo.InvariantCulture),
            ["endTime"] = endMs.ToString(CultureInfo.InvariantCulture),
            ["limit"] = EventPageLimit.ToString(CultureInfo.InvariantCulture),
        };

        EventQueryTweak?.Invoke(data);
        var root = await GetJsonAsync("/common/app/get/eventlist", data, ct).ConfigureAwait(false);
        var body = Unwrap(root);
        var units = FindUnits(body);
        CaptureUnits(units, body);
        var list = new List<CameraCloudEvent>();
        if (units == null) return list;

        foreach (var u in units.Value.EnumerateArray())
        {
            var ev = ParseEvent(u);
            if (ev != null) list.Add(ev);
        }
        return list
            .GroupBy(e => e.FileId.Length > 0 ? e.FileId : $"{e.CreateTimeMs}:{e.EventType}")
            .Select(g => g.First())
            .OrderByDescending(e => e.CreateTimeMs)
            .ToList();
    }

    private static JsonElement? FindUnits(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return null;
        if (body.TryGetProperty("thirdPartPlayUnits", out var units) && units.ValueKind == JsonValueKind.Array)
            return units;
        // 少数版本把列表放在 playUnits / events 下
        foreach (var name in new[] { "playUnits", "events", "eventList" })
        {
            if (body.TryGetProperty(name, out var alt) && alt.ValueKind == JsonValueKind.Array)
                return alt;
        }
        return null;
    }

    private static CameraCloudEvent? ParseEvent(JsonElement u)
    {
        if (u.ValueKind != JsonValueKind.Object) return null;
        var fileId = GetString(u, "fileId");
        var imgStoreId = GetString(u, "imgStoreId");
        var create = GetLong(u, "createTime");
        // 个别版本用 time / timestamp（秒）
        if (create <= 0) create = GetLong(u, "time");
        if (create > 0 && create < 10_000_000_000L) create *= 1000;

        var eventType = GetString(u, "eventType");
        // 顶层 eventType 有时是 Undefined（服务端没落类型），明细里反而有真类型：
        // eventTypeDetail[].event，用「:」拼起来走同一套归一
        if (eventType.Length == 0 || eventType.Equals(CameraCloudEvent.EventTypeUnknown, StringComparison.OrdinalIgnoreCase))
        {
            var detail = DetailEvents(u);
            if (detail.Length > 0) eventType = detail;
        }

        return new CameraCloudEvent
        {
            FileId = fileId,
            ImgStoreId = imgStoreId,
            SegmentIv = GetString(u, "segmentIv"),
            EventType = eventType,
            CreateTimeMs = create,
            DurationSeconds = GetDouble(u, "duration"),
            IsAlarm = GetBool(u, "isAlarm", true),
        };
    }

    /// <summary>单元里 <c>eventTypeDetail[].event</c> 去重后拼成 <c>A:B</c>，没有就返回空串。</summary>
    private static string DetailEvents(JsonElement u)
    {
        if (!u.TryGetProperty("eventTypeDetail", out var detail) || detail.ValueKind != JsonValueKind.Array)
            return "";

        var seen = new List<string>();
        foreach (var d in detail.EnumerateArray())
        {
            if (d.ValueKind != JsonValueKind.Object) continue;
            var name = GetString(d, "event");
            if (name.Length == 0 || name.Equals(CameraCloudEvent.EventTypeUnknown, StringComparison.OrdinalIgnoreCase)) continue;
            if (seen.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            seen.Add(name);
        }
        return string.Join(':', seen);
    }

    // ===== 单条录像 =====

    /// <summary>取一条事件对应的 m3u8：key 地址、IV、各分片地址与时长。</summary>
    public async Task<CameraCloudPlaylist> GetPlaylistAsync(
        MijiaDevice device, CameraCloudEvent ev, CancellationToken ct = default)
    {
        var data = new Dictionary<string, string>
        {
            ["did"] = device.Did,
            ["model"] = device.Model,
            ["fileId"] = ev.FileId,
            ["isAlarm"] = ev.IsAlarm ? "true" : "false",
            ["videoCodec"] = "H265",
        };

        string text;
        try
        {
            text = await GetTextAsync("/common/app/m3u8", data, ct).ConfigureAwait(false);
        }
        catch when (!string.IsNullOrEmpty(ev.FileId))
        {
            // 老机型 / 少数固件只出 H.264 清单
            data["videoCodec"] = "H264";
            text = await GetTextAsync("/common/app/m3u8", data, ct).ConfigureAwait(false);
        }

        return CameraCloudPlaylist.Parse(text, _host ?? EventHosts[0]);
    }

    /// <summary>下载并解密全部分片，封装成可直接播放 / 导出的片段。</summary>
    public async Task<CloudClip> DownloadClipAsync(
        MijiaDevice device, CameraCloudEvent ev,
        IProgress<(int Done, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        var playlist = await GetPlaylistAsync(device, ev, ct).ConfigureAwait(false);
        if (playlist.Segments.Count == 0)
            throw new InvalidOperationException("这条事件没有可下载的录像分片");

        var key = string.IsNullOrEmpty(playlist.KeyUri)
            ? Array.Empty<byte>()
            : await GetBytesAsync(playlist.KeyUri, ct).ConfigureAwait(false);
        if (key.Length == 16)
        {
            // 正常是 16 字节裸 key
        }
        else
        {
            // 少数返回 base64 文本
            var asText = Encoding.UTF8.GetString(key).Trim();
            try { key = Convert.FromBase64String(asText); } catch { /* 保持原样，下面会报错 */ }
        }
        if (key.Length != 16)
            throw new InvalidOperationException($"云端录像密钥长度不对：{key.Length}");

        var iv = playlist.Iv ?? new byte[16];
        var segments = new List<byte[]>(playlist.Segments.Count);
        var durations = new List<double>(playlist.Segments.Count);

        for (var i = 0; i < playlist.Segments.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var seg = playlist.Segments[i];
            var cipher = await GetBytesAsync(seg.Uri, ct).ConfigureAwait(false);
            var plain = AesCbcDecrypt(cipher, key, iv);
            if (!LooksLikeMp4(plain))
                throw new InvalidOperationException($"第 {i + 1} 个分片解密后不是 MP4（{plain.Length} 字节）");
            segments.Add(plain);
            durations.Add(seg.Duration);
            progress?.Report((i + 1, playlist.Segments.Count));
        }

        return new CloudClip(segments, durations, playlist);
    }

    /// <summary>事件缩略图的本地缓存路径，云回看列表和告警提示共用，取过一次就不用再下载。</summary>
    public static string ThumbCachePath(CameraCloudEvent ev)
    {
        var key = ev.FileId.Length > 0 ? ev.FileId : $"{ev.CreateTimeMs}_{ev.EventType}";
        foreach (var c in Path.GetInvalidFileNameChars()) key = key.Replace(c, '_');
        if (key.Length > 80) key = key[..80];
        return Path.Combine(AppPaths.Dir, "camera", "cloud", "thumb", key + ".jpg");
    }

    /// <summary>事件缩略图：每次随机 IV，用 ssecurity 解 ssecurity 对应的 AES-128 图片。</summary>
    public async Task<byte[]?> GetThumbnailAsync(MijiaDevice device, CameraCloudEvent ev, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(ev.ImgStoreId)) return null;

        byte[] key;
        try
        {
            var sec = _auth.Auth.SSecurity.Trim().Replace('-', '+').Replace('_', '/');
            switch (sec.Length % 4)
            {
                case 2: sec += "=="; break;
                case 3: sec += "="; break;
            }
            key = Convert.FromBase64String(sec);
        }
        catch { return null; }
        if (key.Length != 16) return null;

        // 官方缩略图接口的 segmentIv 是客户端随机 IV 的 base64，
        // 不是事件里的分片 IV；返回的密文就用这个 IV 解。
        var iv = new byte[16];
        RandomNumberGenerator.Fill(iv);
        var data = new Dictionary<string, string>
        {
            ["did"] = device.Did,
            ["stoId"] = ev.ImgStoreId,
            ["region"] = Region,
            ["segmentIv"] = Convert.ToBase64String(iv),
        };

        var host = "https://app.processor.smartcamera.api.mijia.tech";
        try
        {
            var bytes = await GetSignedBytesOnHostAsync(
                host, "/common/app/v1/img", data, device.Model, ct).ConfigureAwait(false);
            if (bytes.Length == 0) return null;
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xD8) return bytes;

            var plain = AesCbcDecrypt(bytes, key, iv);
            if (plain.Length >= 2 && plain[0] == 0xFF && plain[1] == 0xD8) return plain;
            plain = AesCbcDecrypt(bytes, key, iv, padding: false);
            return plain.Length >= 2 && plain[0] == 0xFF && plain[1] == 0xD8 ? plain : null;
        }
        catch (Exception ex)
        {
            if (Environment.GetEnvironmentVariable("MIHOME_THUMB_DEBUG") == "1")
                Console.WriteLine("thumb failed: " + ex.GetBaseException().Message);
            return null;
        }
    }

    // ===== HTTP / 签名 =====

    private async Task<JsonElement> GetJsonAsync(string path, Dictionary<string, string> data, CancellationToken ct)
    {
        var text = await GetTextAsync(path, data, ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement.Clone();
        CheckCode(root);
        return root;
    }

    private async Task<string> GetTextAsync(string path, Dictionary<string, string> data, CancellationToken ct)
    {
        var hosts = _host != null ? new[] { _host } : EventHosts;
        Exception? last = null;

        foreach (var host in hosts)
        {
            try
            {
                var text = await GetSignedTextOnHostAsync(host, path, data, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    _host = host;
                    return text;
                }
            }
            catch (Exception ex)
            {
                last = ex;
            }
        }

        if (_host != null && hosts.Length == 1)
        {
            // 记住的域名失效：清掉再按两条域名重试一次
            _host = null;
            return await GetTextAsync(path, data, ct).ConfigureAwait(false);
        }

        throw last ?? new HttpRequestException("云端回看接口没有返回内容");
    }

    private async Task<string> GetSignedTextOnHostAsync(
        string host, string path, Dictionary<string, string> data, CancellationToken ct)
    {
        var nonce = MijiaCrypto.GenNonce();
        // 相机云的 GET 和米家 POST 一样：所有业务参数先包成一个 data JSON，
        // 再对 data + rc4_hash__ 整体签名；逐字段签名会被判 signature mismatch。
        var form = new Dictionary<string, string>
        {
            ["data"] = JsonSerializer.Serialize(data),
        };
        var query = MijiaCrypto.BuildEncParams(path, "GET", _auth.Auth.SSecurity, nonce, form);
        var url = host + path + "?" + string.Join("&", query.Select(kv =>
            $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("miot-encrypt-algorithm", "ENCRYPT-RC4");
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var body = SafeText(bytes);
            throw new HttpRequestException($"云端回看 HTTP {(int)resp.StatusCode}：{Trim(body, 180)}");
        }

        var text = SafeText(bytes).Trim();
        if (text.StartsWith("{", StringComparison.Ordinal) || text.StartsWith("[", StringComparison.Ordinal)
            || text.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
            return text;

        // 加密响应：base64 → RC4(signedNonce) → 可能 gzip
        try
        {
            var signed = MijiaCrypto.SignedNonce(_auth.Auth.SSecurity, nonce);
            var plain = MijiaCrypto.Rc4Decrypt(signed, text);
            if (plain.Length >= 2 && plain[0] == 0x1F && plain[1] == 0x8B)
            {
                using var ms = new MemoryStream(plain);
                using var gz = new GZipStream(ms, CompressionMode.Decompress);
                using var sr = new StreamReader(gz, Encoding.UTF8);
                return await sr.ReadToEndAsync(ct).ConfigureAwait(false);
            }
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("云端回看响应解密失败：" + ex.GetBaseException().Message, ex);
        }
    }

    private async Task<byte[]> GetBytesAsync(string url, CancellationToken ct)
    {
        if (url.StartsWith("/", StringComparison.Ordinal))
            url = (_host ?? EventHosts[0]) + url;
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"云端回看下载 HTTP {(int)resp.StatusCode}");
        return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    /// <summary>图片接口和业务接口一样要签名：data JSON + rc4_hash__，参数走 Query。</summary>
    private async Task<byte[]> GetSignedBytesOnHostAsync(
        string host, string path, Dictionary<string, string> data, string model, CancellationToken ct)
    {
        var nonce = MijiaCrypto.GenNonce();
        var form = new Dictionary<string, string>
        {
            ["data"] = JsonSerializer.Serialize(data),
        };
        var query = MijiaCrypto.BuildEncParams(path, "GET", _auth.Auth.SSecurity, nonce, form);
        var url = host + path + "?" + string.Join("&", query.Select(kv =>
            $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("miot-encrypt-algorithm", "ENCRYPT-RC4");
        req.Headers.TryAddWithoutValidation("MIOT-REQUEST-MODEL", model);
        req.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"云端缩略图 HTTP {(int)resp.StatusCode}：{Trim(SafeText(bytes), 120)}");
        }
        return bytes;
    }

    private static void CheckCode(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return;
        if (!root.TryGetProperty("code", out var c)) return;
        var code = c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0;
        if (code == 0) return;
        var msg = root.TryGetProperty("description", out var d) ? d.GetString()
            : root.TryGetProperty("message", out var m) ? m.GetString() : "";
        throw new InvalidOperationException($"云端回看接口错误 {code}：{msg}");
    }

    private static JsonElement Unwrap(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Object)
            return data;
        return root;
    }

    // ===== 小工具 =====

    public static bool IsDoorbell(string model)
    {
        var m = model.ToLowerInvariant();
        return m.Contains(".lock.") || m.Contains("cateye") || m.Contains("doorbell") || m.Contains(".door.");
    }

    private static bool LooksLikeMp4(byte[] b)
        => b.Length >= 12 && b[4] == (byte)'f' && b[5] == (byte)'t' && b[6] == (byte)'y' && b[7] == (byte)'p';

    private static byte[] AesCbcDecrypt(byte[] cipher, byte[] key, byte[] iv, bool padding = true)
    {
        using var aes = System.Security.Cryptography.Aes.Create();
        aes.Mode = System.Security.Cryptography.CipherMode.CBC;
        aes.Padding = padding
            ? System.Security.Cryptography.PaddingMode.PKCS7
            : System.Security.Cryptography.PaddingMode.None;
        aes.Key = key;
        aes.IV = iv;
        using var dec = aes.CreateDecryptor();
        try
        {
            return dec.TransformFinalBlock(cipher, 0, cipher.Length);
        }
        catch when (padding)
        {
            // 个别分片没有 PKCS7 填充：按无填充再解一次，尾部 0 自己裁掉
            aes.Padding = System.Security.Cryptography.PaddingMode.None;
            using var dec2 = aes.CreateDecryptor();
            var plain = dec2.TransformFinalBlock(cipher, 0, cipher.Length);
            var end = plain.Length;
            while (end > 0 && plain[end - 1] == 0) end--;
            return plain[..end];
        }
    }

    private static byte[]? DecodeIv(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        // hex
        if (s.Length == 32 && s.All(Uri.IsHexDigit))
        {
            try
            {
                return Convert.FromHexString(s);
            }
            catch { /* 不是十六进制就按下面的 base64 继续解 */ }
        }

        s = s.Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
        }
        try { return Convert.FromBase64String(s); } catch { return null; }
    }

    private static string SafeText(byte[] bytes)
    {
        try { return Encoding.UTF8.GetString(bytes); } catch { return ""; }
    }

    private static string Trim(string s, int max)
        => s.Length <= max ? s : s[..max] + "…";

    internal static string GetString(JsonElement e, string name)
        => e.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString()
            : "";

    internal static long GetLong(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number) return v.TryGetInt64(out var n) ? n : (long)v.GetDouble();
        return long.TryParse(v.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var r) ? r : 0;
    }

    internal static double GetDouble(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        return double.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var r) ? r : 0;
    }

    internal static bool GetBool(JsonElement e, string name, bool fallback = false)
    {
        if (!e.TryGetProperty(name, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => v.GetInt32() != 0,
            JsonValueKind.String => bool.TryParse(v.GetString(), out var b) ? b : fallback,
            _ => fallback,
        };
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>一条云端看家事件。</summary>
public sealed class CameraCloudEvent
{
    /// <summary>服务端 proto 枚举的默认值：等于「这条没给类型」。</summary>
    internal const string EventTypeUnknown = "Undefined";

    public string FileId { get; init; } = "";
    public string ImgStoreId { get; init; } = "";
    public string SegmentIv { get; init; } = "";
    public string EventType { get; init; } = "";
    public long CreateTimeMs { get; init; }
    public double DurationSeconds { get; init; }
    public bool IsAlarm { get; init; }

    public DateTime LocalTime => CreateTimeMs > 0
        ? DateTimeOffset.FromUnixTimeMilliseconds(CreateTimeMs).LocalDateTime
        : DateTime.MinValue;

    public string TimeText => LocalTime == DateTime.MinValue ? "--:--" : LocalTime.ToString("HH:mm:ss");

    /// <summary>
    /// 事件类型的中文文案。云端 <c>eventType</c> 是设备侧英文枚举名（<c>PeopleMotion</c>、
    /// <c>Undefined:Unlock</c> 这类），<c>language=zh_CN</c> 只影响错误文案、不翻这个字段，
    /// 所以中文只能在这里本地映射。认不出的一律给「事件 / 报警事件」，不把英文原样丢给用户。
    /// </summary>
    public string TypeText
    {
        get
        {
            var raw = (EventType ?? "").Trim();
            if (raw.Length == 0) return FallbackText;

            // 云端常给冒号拼接的原始类型，如 ObjectMotion:PeopleMotion、Undefined:Unlock。
            // 注意不能按从左到右遇到就返回：ObjectMotion:PeopleMotion 里前者是大类、
            // 后者才是「有人」，必须先按「越具体越优先」的顺序在全部片段里找。
            var tokens = raw.Split(':', '|', '/', ';', ',')
                .Select(t => t.Trim())
                .Where(t => t.Length > 0)
                .ToList();

            // 个别机型云端已给本地化文案，含中文直接照搬
            foreach (var token in tokens)
            {
                if (token.Any(c => c > 0x2E7F)) return token;
            }

            var text = MapTokens(tokens);
            return text ?? FallbackText;
        }
    }

    /// <summary>未知类型不再把英文丢给用户：报警录像给「报警事件」，其余给「事件」。</summary>
    private string FallbackText => IsAlarm ? "报警事件" : "事件";

    /// <summary>按「具体 → 笼统」的顺序在整串类型里找中文标签；全不认识返回 null。</summary>
    private static string? MapTokens(List<string> tokens)
    {
        // 顺序有讲究：Unlock 要在 Lock 之前、PeopleMotion 要在 Motion 之前，
        // 否则会把「开锁」认成「上锁」、「有人」认成「画面变化」。
        if (Has("PeopleMotion", "People", "Person", "Human", "Body")) return "有人";
        if (Has("BabyCry", "Baby", "Cry")) return "哭声";
        if (Has("PetMotion", "Pet", "Cat", "Dog")) return "宠物";
        if (Has("CarMotion", "Vehicle", "Car")) return "车辆";
        if (Has("Package", "Express", "Delivery")) return "包裹";
        if (Has("Face")) return "人脸";
        if (Has("Doorbell", "DoorBell", "Ring", "Bell")) return "门铃";
        if (Has("Visitor", "Visit")) return "访客";
        if (Has("Stay", "Loiter", "Wander")) return "逗留";
        if (Has("Pass")) return "经过";
        if (Has("Fall", "FallDown")) return "跌倒";
        if (Has("Intrusion", "Intrude", "AreaIntrusion")) return "区域入侵";
        if (Has("Unlock")) return "开锁";
        if (Has("Lock")) return "上锁";
        if (Has("Alarm")) return "报警";
        if (Has("Sound", "Audio", "Voice", "Noise")) return "声音";
        if (Has("ObjectMotion", "Motion", "Move", "Movement")) return "画面变化";
        return null;

        bool Has(params string[] keys)
        {
            foreach (var token in tokens)
            {
                foreach (var key in keys)
                {
                    if (token.Contains(key, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            return false;
        }
    }

    public string DurationText => DurationSeconds > 0
        ? TimeSpan.FromSeconds(DurationSeconds).ToString(DurationSeconds >= 60 ? @"m\:ss" : @"s\秒")
        : "";
}

/// <summary>云端 m3u8：key、IV、分片。</summary>
public sealed class CameraCloudPlaylist
{
    public string? KeyUri { get; init; }
    public byte[]? Iv { get; init; }
    public string? MapUri { get; init; }
    public List<CameraCloudSegment> Segments { get; } = new();

    public static CameraCloudPlaylist Parse(string text, string baseUrl)
    {
        var keyUri = "";
        byte[]? iv = null;
        var mapUri = "";
        var segs = new List<CameraCloudSegment>();
        double pendingDuration = 0;

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase))
            {
                var attrs = ParseAttrs(line["#EXT-X-KEY:".Length..]);
                if (attrs.TryGetValue("URI", out var uri)) keyUri = Absolutize(uri, baseUrl);
                if (attrs.TryGetValue("IV", out var ivText)) iv = ParseIv(ivText);
                continue;
            }

            if (line.StartsWith("#EXT-X-MAP:", StringComparison.OrdinalIgnoreCase))
            {
                var attrs = ParseAttrs(line["#EXT-X-MAP:".Length..]);
                if (attrs.TryGetValue("URI", out var uri)) mapUri = Absolutize(uri, baseUrl);
                continue;
            }

            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                var v = line["#EXTINF:".Length..].Split(',')[0];
                _ = double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out pendingDuration);
                continue;
            }

            if (line.StartsWith("#", StringComparison.Ordinal)) continue;

            segs.Add(new CameraCloudSegment { Uri = Absolutize(line, baseUrl), Duration = pendingDuration });
            pendingDuration = 0;
        }

        var result = new CameraCloudPlaylist
        {
            KeyUri = keyUri.Length > 0 ? keyUri : null,
            Iv = iv,
            MapUri = mapUri.Length > 0 ? mapUri : null,
        };
        result.Segments.AddRange(segs);
        return result;
    }

    private static string Absolutize(string uri, string baseUrl)
    {
        if (uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return uri;
        var b = baseUrl.TrimEnd('/');
        return uri.StartsWith("/", StringComparison.Ordinal) ? b + uri : b + "/" + uri;
    }

    private static Dictionary<string, string> ParseAttrs(string text)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var i = 0;
        while (i < text.Length)
        {
            var eq = text.IndexOf('=', i);
            if (eq < 0) break;
            var key = text[i..eq].Trim();
            var j = eq + 1;
            string value;
            if (j < text.Length && text[j] == '"')
            {
                var end = text.IndexOf('"', j + 1);
                if (end < 0) break;
                value = text[(j + 1)..end];
                i = end + 1;
            }
            else
            {
                var comma = text.IndexOf(',', j);
                if (comma < 0) comma = text.Length;
                value = text[j..comma].Trim();
                i = comma + 1;
            }
            if (key.Length > 0) d[key] = value;
            while (i < text.Length && (text[i] == ',' || text[i] == ' ')) i++;
        }
        return d;
    }

    private static byte[]? ParseIv(string text)
    {
        var s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        if (s.Length == 32 && s.All(Uri.IsHexDigit)) return Convert.FromHexString(s);
        s = s.Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
        }
        try { return Convert.FromBase64String(s); } catch { return null; }
    }

}

public sealed class CameraCloudSegment
{
    public string Uri { get; init; } = "";
    public double Duration { get; init; }
}
