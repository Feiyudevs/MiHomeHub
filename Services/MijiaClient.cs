// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;
using MiHomeHub.Services.Telemetry;
using MiHomeHub.Services.ThirdParty;

namespace MiHomeHub.Services;

/// <summary>
/// 米家云端 API 客户端（api.mijia.tech/app）
/// 所有请求走 BuildEncParams 加密签名。
/// </summary>
public class MijiaClient : IDisposable
{
    private const string ApiBase = "https://api.mijia.tech/app";
    private const string SceneListUri = "/appgateway/miot/appsceneservice/AppSceneService/GetSimpleSceneList";
    private const string RunSceneUri = "/appgateway/miot/appsceneservice/AppSceneService/NewRunScene";
    private readonly MijiaAuth _auth;
    private readonly HttpClient _http;
    private List<MijiaHome> _homes = new();

    public MijiaClient(MijiaAuth auth)
    {
        _auth = auth;
        _http = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = System.Net.DecompressionMethods.GZip
        })
        {
            // 默认超时 100s，单个请求卡住（DNS 慢/丢包/服务端排队）会把整条链路拖死
            Timeout = TimeSpan.FromSeconds(20)
        };
        ApplyCookies();
    }

    private void ApplyCookies()
    {
        var a = _auth.Auth;
        _http.DefaultRequestHeaders.Clear();
        _http.DefaultRequestHeaders.Add("User-Agent", a.UA);
        _http.DefaultRequestHeaders.Add("accept-encoding", "identity");
        _http.DefaultRequestHeaders.Add("miot-accept-encoding", "GZIP");
        _http.DefaultRequestHeaders.Add("miot-encrypt-algorithm", "ENCRYPT-RC4");
        _http.DefaultRequestHeaders.Add("x-xiaomi-protocal-flag-cli", "PROTOCAL-HTTP2");
        var cookie = $"cUserId={a.CUserId}; yetAnotherServiceToken={a.ServiceToken}; serviceToken={a.ServiceToken}; " +
                     $"channel=MI_APP_STORE; countryCode=CN; PassportDeviceId={a.DeviceId}; locale=zh_CN";
        _http.DefaultRequestHeaders.Add("Cookie", cookie);
    }

    /// <summary>当前登录的小米账号 ID（体脂秤等 eco 接口要拿它当 uid）。</summary>
    public string UserId => _auth.Auth.UserId;

    internal async Task<JsonElement> RequestRawAsync(string uri, object dataObj) =>
        await RequestRawAsync(uri, dataObj, ApiBase);

    /// <summary>
    /// 走「米家生态」接口（<c>/eco/...</c>）：体脂秤的成员与历史记录都挂在这条路上，
    /// 复用同一套签名请求，返回完整信封（code / message / result），由调用方判 code。
    /// </summary>
    public async Task<JsonElement> EcoRequestAsync(string uri, object dataObj) =>
        await RequestRawAsync(uri, dataObj);

    /// <summary>
    /// 底层请求：返回完整响应信封（含 code / message / result），不在这里抛业务错误。
    /// 诊断探针需要看到原始 code 与字段结构，业务层走 <see cref="RequestAsync"/>。
    /// </summary>
    internal async Task<JsonElement> RequestRawAsync(string uri, object dataObj, string baseUrl)
    {
        var (bytes, nonce) = await PostSignedAsync(uri, dataObj, baseUrl);

        JsonElement ret;
        try
        {
            ret = JsonSerializer.Deserialize<JsonElement>(Encoding.UTF8.GetString(bytes));
        }
        catch
        {
            // 加密响应：RC4 解密（可能 gzip）
            var signedNonce = MijiaCrypto.SignedNonce(_auth.Auth.SSecurity, nonce);
            var dec = MijiaCrypto.Rc4Decrypt(signedNonce, Encoding.UTF8.GetString(bytes).Trim());
            try
            {
                var s = Encoding.UTF8.GetString(dec);
                ret = JsonSerializer.Deserialize<JsonElement>(s);
            }
            catch
            {
                // gzip
                using var ms = new MemoryStream(dec);
                using var gz = new GZipStream(ms, CompressionMode.Decompress);
                using var sr = new StreamReader(gz, Encoding.UTF8);
                var s = await sr.ReadToEndAsync();
                ret = JsonSerializer.Deserialize<JsonElement>(s);
            }
        }

        return ret;
    }

    /// <summary>签名并 POST，返回原始响应字节与本次 nonce（解密要用同一个 nonce 推 signedNonce）。</summary>
    internal async Task<(byte[] Bytes, string Nonce)> PostSignedAsync(string uri, object dataObj, string? baseUrl = null)
    {
        var dataJson = JsonSerializer.Serialize(dataObj);
        var nonce = MijiaCrypto.GenNonce();
        var plain = new Dictionary<string, string> { ["data"] = dataJson };
        var form = MijiaCrypto.BuildEncParams(uri, "POST", _auth.Auth.SSecurity, nonce, plain);
        var content = new FormUrlEncodedContent(form);
        var resp = await _http.PostAsync((baseUrl ?? ApiBase) + uri, content);
        return (await resp.Content.ReadAsByteArrayAsync(), nonce);
    }

    /// <summary>业务请求：剥掉外层信封，code≠0 直接抛。</summary>
    private async Task<JsonElement> RequestAsync(string uri, object dataObj)
    {
        var ret = await RequestRawAsync(uri, dataObj);
        if (ret.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number && c.GetInt32() != 0)
        {
            var msg = ret.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                ? m.GetString() ?? ""
                : "未知错误";
            // 保留整条响应：场景 Edit 的 detail 带 did / homeId，界面要据此点名具体设备
            throw new MijiaApiException(c.GetInt32(), msg, ret.GetRawText());
        }
        return ret.TryGetProperty("result", out var r) ? r : ret;
    }

    public async Task<List<MijiaHome>> GetHomesAsync(bool forceRefresh = false)
    {
        if (!forceRefresh && _homes.Count > 0) return _homes;
        var r = await RequestAsync("/v2/homeroom/gethome_merged", new
        {
            fg = true, fetch_share = true, fetch_share_dev = true,
            fetch_cariot = true, limit = 300, app_ver = 7, plat_form = 0
        });
        _homes = r.GetProperty("homelist").Deserialize<List<MijiaHome>>() ?? new();

        // 第一页的 300 是全账号共享的总配额（不是每家庭 300）：家庭一多，设备最多的那户
        // 房间条目会被整体砍掉尾部，App 里分好房间的设备在本地就成了「未分配房间」。
        // 续页只能走专用接口 get_dev_room_page（在 gethome_merged 上翻页服务端一律忽略）。
        await MergeRoomPagesAsync(r).ConfigureAwait(false);

        // 家庭列表变了，did → 家庭 的归属表跟着作废，下次合并时重建
        _deviceHomeMap = null;
        return _homes;
    }

    /// <summary>账号名片：昵称 + 头像直链。</summary>
    public sealed record MijiaAccountProfile(string Uid, string NickName, string AvatarUrl);

    /// <summary>
    /// 读当前账号的昵称与头像。米家没有独立的账号资料接口（/v2/user/profile 一类直接 404），
    /// 名片挂在家庭成员列表 /v2/homeroom/member_list 的 userdetail 里，按 uid 认自己那条。
    /// 头像是账号级的 CDN 直链：换个家庭问，返回的是同一张。
    /// </summary>
    public async Task<MijiaAccountProfile?> GetAccountProfileAsync(string homeId)
    {
        if (string.IsNullOrEmpty(homeId)) return null;
        var r = await RequestAsync("/v2/homeroom/member_list", new
        {
            home_id = long.TryParse(homeId, out var id) ? id : (object)homeId
        });
        if (!r.TryGetProperty("userdetail", out var details) || details.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var d in details.EnumerateArray())
        {
            if (d.ValueKind != JsonValueKind.Object) continue;
            var uid = d.TryGetProperty("uid", out var u) ? u.ToString() : "";
            if (uid != _auth.Auth.UserId) continue;
            return new MijiaAccountProfile(
                uid,
                d.TryGetProperty("nick_name", out var n) ? n.ToString() : "",
                d.TryGetProperty("icon", out var i) ? i.ToString() : "");
        }
        return null;
    }

    /// <summary>列表接口的续页上限：接口异常时最多翻这么多页，避免死循环。</summary>
    private const int MaxListPages = 20;

    /// <summary>响应里的游标字段（max_id / start_id）字符串、数字两种形态都见过，统一取成字符串。</summary>
    private static string ReadCursor(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var v)) return "";
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number => v.ToString(),
            _ => ""
        };
    }

    /// <summary>只认 JSON true 或数字 1 的开关字段（has_more 这类，两种形态都见过）。</summary>
    private static bool ReadFlag(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var v)) return false;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => v.TryGetInt32(out var n) && n != 0,
            _ => false
        };
    }

    /// <summary>
    /// 房间表续页：按 has_more / max_id 循环 /v2/homeroom/get_dev_room_page，
    /// 把被 300 配额砍掉的 did 并回第一页的房间。续页的 roomlist 只有 id 没有名字，
    /// 所以只能按「家庭 id → 房间 id」找回去，名字沿用第一页那份。
    /// </summary>
    private async Task MergeRoomPagesAsync(JsonElement first)
    {
        var cursor = ReadCursor(first, "max_id");
        var more = ReadFlag(first, "has_more");
        for (var page = 0; page < MaxListPages && more && cursor.Length > 0; page++)
        {
            JsonElement res;
            try
            {
                var raw = await RequestRawAsync("/v2/homeroom/get_dev_room_page",
                    new { start_id = cursor, limit = 150 }).ConfigureAwait(false);
                res = raw.TryGetProperty("result", out var inner) ? inner : raw;
            }
            catch
            {
                // 续页拿不到就停在第一页：房间表不完整也比整个家庭列表拿不回来强
                return;
            }

            if (res.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Array)
                foreach (var h in info.EnumerateArray())
                    MergeRoomPage(h);

            var next = ReadCursor(res, "max_id");
            if (!ReadFlag(res, "has_more") || next.Length == 0 || next == cursor) return;
            cursor = next;
        }
    }

    /// <summary>续页返回的一户：按家庭 / 房间 id 并回第一页，只补 did。</summary>
    private void MergeRoomPage(JsonElement homeEl)
    {
        var homeId = ReadCursor(homeEl, "id");
        var home = homeId.Length == 0 ? null : _homes.FirstOrDefault(h => h.Id == homeId);
        if (home == null) return;
        if (!homeEl.TryGetProperty("roomlist", out var rooms) || rooms.ValueKind != JsonValueKind.Array) return;

        foreach (var roomEl in rooms.EnumerateArray())
        {
            var roomId = ReadCursor(roomEl, "id");
            var room = roomId.Length == 0 ? null : home.Rooms.FirstOrDefault(x => x.Id == roomId);
            if (room == null) continue;   // 第一页里没有的房间不给编名字，宁可留空也不瞎归
            if (!roomEl.TryGetProperty("dids", out var dids) || dids.ValueKind != JsonValueKind.Array) continue;
            foreach (var d in dids.EnumerateArray())
            {
                var did = d.ValueKind == JsonValueKind.String ? d.GetString() : d.ToString();
                if (!string.IsNullOrEmpty(did) && !room.Dids.Contains(did)) room.Dids.Add(did);
            }
        }
    }

    /// <summary>home_device_list 一页的设备上限：服务端按这个数封顶。</summary>
    private const int HomeDevicePageSize = 200;

    public async Task<List<MijiaDevice>> GetDevicesAsync(MijiaHome home)
    {
        // 一页最多 200 台：大房子（250+ 台）要按 start_did 续页，否则尾部的小爱、灯组、
        // 蓝牙设备被静默丢掉，界面上就是「设备少了」，还容易被误判成账号不对。
        var list = new List<MijiaDevice>();
        var raws = new List<JsonElement>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var startDid = "";

        for (var page = 0; page < MaxListPages; page++)
        {
            var r = await RequestAsync("/home/home_device_list", new
            {
                home_owner = home.Uid,
                home_id = long.Parse(home.Id),
                limit = HomeDevicePageSize,
                start_did = startDid,
                get_split_device = true,
                support_smart_home = true,
                get_cariot_device = true,
                get_third_device = true
            });

            var added = 0;
            var lastDid = "";
            if (r.TryGetProperty("device_info", out var pageArr) && pageArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in pageArr.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    var did = el.TryGetProperty("did", out var de) ? de.ToString() : "";
                    if (did.Length > 0) lastDid = did;
                    var dev = el.Deserialize<MijiaDevice>();
                    if (dev == null || string.IsNullOrEmpty(dev.Did)) continue;
                    dev.MiiToken = ReadMiiToken(el);
                    dev.IdentityHints = MijiaThirdPartyDedupe.ExtractIdentityHints(el);
                    if (!seen.Add(dev.Did)) continue;
                    list.Add(dev);
                    raws.Add(el.Clone());
                    added++;
                }
            }

            // 还有下一页：服务端说还有，或这一页拿满了；start_did 不往前推就停
            // （服务端忽略游标时会一直回同一页，靠这条兜住）。
            var more = ReadFlag(r, "has_more") || added >= HomeDevicePageSize;
            if (!more || lastDid.Length == 0 || lastDid == startDid) break;
            startDid = lastDid;
        }

        // 设备组（灯组等多设备虚拟设备）的成员 did 只出现在原始响应的
        // extra.member_list.member_ship 里，DTO 不映射，这里补上：
        // 场景里的组动作（type=4）要靠它把「1 个设备组」展开成真实设备数。
        // 同一轮把设备自己的封面图（devPicInfo.logo / icon）也补上：型号产品图查不到时靠它。
        {
            var byDid = new Dictionary<string, MijiaDevice>(StringComparer.Ordinal);
            foreach (var x in list)
                if (!string.IsNullOrEmpty(x.Did)) byDid[x.Did] = x;

            foreach (var el in raws)
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var did = el.TryGetProperty("did", out var de) ? de.ToString() : "";
                var dev = byDid.TryGetValue(did, out var found) ? found : null;
                if (dev != null)
                    dev.CustomIconUrl = ExtractDeviceArtwork(el) ?? dev.CustomIconUrl;

                if (!did.StartsWith("group.", StringComparison.OrdinalIgnoreCase)) continue;
                if (dev == null) continue;
                if (!el.TryGetProperty("extra", out var extra) || extra.ValueKind != JsonValueKind.Object) continue;
                if (!extra.TryGetProperty("member_list", out var ml) || ml.ValueKind != JsonValueKind.Object) continue;
                if (!ml.TryGetProperty("member_ship", out var ms) || ms.ValueKind != JsonValueKind.Object) continue;

                dev.GroupMembers.Clear();
                foreach (var member in ms.EnumerateObject())
                    if (!string.IsNullOrEmpty(member.Name)) dev.GroupMembers.Add(member.Name);
            }
        }
        foreach (var x in list)
        {
            x.HomeId = home.Id;
            if (string.IsNullOrWhiteSpace(x.CloudName)) x.CloudName = x.Name;
        }

        // 米家自带的「更换图标」目录：设备列表里的 subclass_id 选中项，指向目录里的一张图。
        // 只有真的选了图标的设备才会带非 0 id，正常情况下一个家庭一次请求就够。
        var missing = list.Where(item => string.IsNullOrEmpty(item.CustomIconUrl)).ToList();
        if (missing.Any(item => TrySubclassId(item.SubclassId) is not null))
        {
            var icons = await GetSubclassIconsAsync();
            foreach (var item in missing)
            {
                var id = TrySubclassId(item.SubclassId);
                if (id is uint key && icons.TryGetValue(key, out var url))
                    item.CustomIconUrl = url;
            }
        }

        await FillLegacyMiioTokensAsync(list);
        AssignRooms(home, list);
        return list;
    }

    /// <summary>
    /// 老插座（chuangmi.plug.v3）的实时功率只能走旧 miIO 局域网协议，需要设备 token。
    /// 家庭设备清单里没带 token 时，补问一次全量设备清单（各版本接口都会带上 token / localip）。
    /// 拿不到不影响列表加载，下一轮刷新再试。
    /// </summary>
    private async Task FillLegacyMiioTokensAsync(List<MijiaDevice> list)
    {
        var need = list.Where(d => LegacyMiioPower.Supports(d.Model) && d.MiiToken.Length == 0
            && !string.IsNullOrEmpty(d.Did)).ToList();
        if (need.Count == 0) return;
        try
        {
            var r = await RequestAsync("/home/device_list", new { getVirtualModel = false, getHuamiDevices = 0 });
            if (!r.TryGetProperty("list", out var arr) || arr.ValueKind != JsonValueKind.Array) return;
            var byDid = new Dictionary<string, MijiaDevice>(StringComparer.Ordinal);
            foreach (var d in need) byDid[d.Did] = d;
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var did = el.TryGetProperty("did", out var de) ? de.ToString() : "";
                if (!byDid.TryGetValue(did, out var dev)) continue;
                dev.MiiToken = ReadMiiToken(el);
                var ip = el.TryGetProperty("localip", out var ie) ? ie.ToString() : "";
                if (ip.Length > 0 && dev.LocalIp.Length == 0) dev.LocalIp = ip;
            }
        }
        catch
        {
            // 旧清单接口偶发不可用：没有 token 只是读不到功率，下一轮再试
        }
    }

    private Dictionary<uint, string>? _subclassIcons;
    private DateTime _subclassIconsAt;

    /// <summary>米家 App 内置的替换图标目录（id → 图片），短时缓存，失败不重试。</summary>
    private async Task<Dictionary<uint, string>> GetSubclassIconsAsync()
    {
        if (_subclassIcons != null && DateTime.UtcNow - _subclassIconsAt < TimeSpan.FromMinutes(10))
            return _subclassIcons;

        var icons = new Dictionary<uint, string>();
        try
        {
            var r = await RequestAsync("/v2/device/switch_subclass", new { });
            if (r.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in r.EnumerateArray())
                {
                    if (row.ValueKind != JsonValueKind.Object) continue;
                    if (!row.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number) continue;
                    if (!row.TryGetProperty("proxy_category_icon", out var icon) || icon.ValueKind != JsonValueKind.String) continue;
                    if (id.TryGetUInt32(out var key))
                    {
                        var url = NormalizeArtworkUrl(icon.GetString());
                        if (url != null) icons[key] = url;
                    }
                }
            }
        }
        catch
        {
            // 只是可选封面，目录接口失败不影响设备列表
        }
        _subclassIcons = icons;
        _subclassIconsAt = DateTime.UtcNow;
        return icons;
    }

    private static uint? TrySubclassId(string? raw) =>
        uint.TryParse(raw, out var id) && id > 0 ? id : null;

    /// <summary>
    /// 设备自己的封面图：米家 App 里设备图标优先取 devPicInfo.logo（用户上传的封面），
    /// 其次才是设备列表的 icon 字段。两者可能是相对路径，补成云 CDN 的绝对地址。
    /// </summary>
    private static string? ExtractDeviceArtwork(JsonElement raw)
    {
        var logo = "";
        if (raw.TryGetProperty("devPicInfo", out var pic))
        {
            if (pic.ValueKind == JsonValueKind.Object)
                logo = ArtworkString(pic, "logo") ?? "";
            else if (pic.ValueKind == JsonValueKind.String)
            {
                var text = pic.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(text);
                        if (doc.RootElement.ValueKind == JsonValueKind.Object)
                            logo = ArtworkString(doc.RootElement, "logo") ?? "";
                    }
                    catch
                    {
                        // devPicInfo 也可能直接就是一段 URL，不是 JSON
                    }
                    if (string.IsNullOrEmpty(logo)) logo = text;
                }
            }
        }

        var url = NormalizeArtworkUrl(logo);
        if (url != null) return url;

        // 设备列表里下发设备图的字段名不只一个版本，按优先级都试一遍
        foreach (var name in new[] { "icon", "icon_real", "deviceIcon", "iconUrl" })
        {
            if (raw.TryGetProperty(name, out var icon) && icon.ValueKind == JsonValueKind.String)
            {
                url = NormalizeArtworkUrl(icon.GetString());
                if (url != null) return url;
            }
        }
        return null;
    }

    private static string? ArtworkString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string? NormalizeArtworkUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var url = raw.Trim();
        if (url.StartsWith("//", StringComparison.Ordinal)) url = "https:" + url;
        else if (url.StartsWith('/')) url = "https://cdn.fds.api.xiaomi.com" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            // 也见过不带前导斜杠的 CDN 相对路径（iotweb-product-center/xxx.png）
            if (!url.Contains('/') || !url.Contains('.')) return null;
            url = "https://cdn.fds.api.xiaomi.com/" + url.TrimStart('/');
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri)) return null;
        }
        return uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps ? url : null;
    }

    /// <summary>
    /// 探针专用：设备列表的原始响应。DTO 只映射了常用字段，设备组（did 形如 group.xxx）
    /// 的成员信息如果存在，只会出现在原始响应里。
    /// </summary>
    public async Task<JsonElement> GetRawHomeDeviceListAsync(MijiaHome home)
        => await RequestAsync("/home/home_device_list", new
        {
            home_owner = home.Uid,
            home_id = long.Parse(home.Id),
            limit = 200,
            start_did = "",
            get_split_device = true,
            support_smart_home = true,
            get_cariot_device = true,
            get_third_device = true
        });

    /// <summary>
    /// 探针专用：新版设备列表接口（米家 Android 走的也是这一条），字段比旧接口全，
    /// 设备图标的字段名/层级以这里返回的为准。
    /// </summary>
    public async Task<JsonElement> GetRawHomeDeviceListV2Async(MijiaHome home)
        => await RequestAsync("/v2/home/home_device_list", new
        {
            home_owner = home.Uid,
            home_id = long.Parse(home.Id),
            limit = 300,
            get_split_device = true,
            support_smart_home = true,
            get_cariot_device = true,
            get_third_device = true
        });

    public async Task<List<MijiaDevice>> GetAllDevicesAsync()
    {
        var homes = await GetHomesAsync();
        // 多家庭串行拉会让耗时按家庭数叠加，这里并发
        var tasks = homes.Select(async h =>
        {
            try { return await GetDevicesAsync(h); } catch { return new List<MijiaDevice>(); }
        });
        var lists = await Task.WhenAll(tasks);
        var all = lists.SelectMany(x => x).ToList();

        // 别人共享给我的设备不在任何家庭列表里，单独拉一次并按 did 去重合并
        try
        {
            var seen = all.Select(d => d.Did).ToHashSet();
            foreach (var d in await GetSharedDevicesAsync())
                if (seen.Add(d.Did)) all.Add(d);
        }
        catch
        {
            // 共享设备是增量能力，拉取失败不影响自有设备
        }
        return all;
    }

    /// <summary>「我的设备」清单（device_list_page）的请求字段：共享设备与个人蓝牙设备都从这份清单来。</summary>
    private static readonly Dictionary<string, object?> PersonalDeviceListFields = new()
    {
        ["ssid"] = "<unknown ssid>",
        ["bssid"] = "02:00:00:00:00:00",
        ["getVirtualModel"] = true,
        ["getHuamiDevices"] = 1,
        ["get_split_device"] = true,
        ["support_smart_home"] = true,
        ["get_cariot_device"] = true,
        ["get_third_device"] = true,
        ["get_phone_device"] = true,
        ["get_miwear_device"] = true
    };

    /// <summary>每次请求拿一份新的请求体：翻页时只在副本上加 start_did，别动共享模板。</summary>
    private static Dictionary<string, object?> PersonalDeviceListPayload(string startDid = "")
    {
        var payload = new Dictionary<string, object?>(PersonalDeviceListFields.Count + 1);
        foreach (var (key, value) in PersonalDeviceListFields) payload[key] = value;
        if (startDid.Length > 0) payload["start_did"] = startDid;
        return payload;
    }

    /// <summary>诊断用：原样取回「我的设备」清单，确认这份接口有没有在线位（个人蓝牙设备只走这里）。</summary>
    internal Task<JsonElement> GetPersonalDeviceListRawAsync()
        => RequestAsync("/v2/home/device_list_page", PersonalDeviceListPayload());

    /// <summary>
    /// 共享设备 + 个人蓝牙设备。接口把所有「有 owner 的设备」返回来：
    /// - owner 非空 → 别人共享给我的设备，标成「共享设备」；
    /// - owner 为空 → 自家的个人设备（冲牙器、牙刷这类不在家庭 roomlist 里的蓝牙设备），
    ///   也收进列表并标成「未分配房间」，用户可以在详情里手动归到某个房间。
    /// 手机 / 手表 / 平板之类不是智能家居设备，按型号排除。
    /// </summary>
    public async Task<List<MijiaDevice>> GetSharedDevicesAsync()
    {
        // 这条接口一页只给 300 台：账号设备多了，排在尾部的（客厅/书房小爱、共享、第三方）
        // 会被静默截掉，所以按 start_did 接着翻，按 did 去重。
        var list = new List<MijiaDevice>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var startDid = "";

        for (var page = 0; page < MaxListPages; page++)
        {
            var r = await RequestAsync("/v2/home/device_list_page", PersonalDeviceListPayload(startDid));
            if (!r.TryGetProperty("list", out var arr) || arr.ValueKind != JsonValueKind.Array) break;

            var added = 0;
            var lastDid = "";
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                // 个人设备（我的设备里的冲牙器/牙刷）可能根本没有 owner 字段，
                // 不能因此直接丢弃；没有 owner 就按「自家设备」处理。
                var ownerEl = item.TryGetProperty("owner", out var owner) ? owner : default;
                var shared = ownerEl.ValueKind switch
                {
                    JsonValueKind.Object or JsonValueKind.Array => true,
                    JsonValueKind.String => !string.IsNullOrEmpty(ownerEl.GetString()),
                    JsonValueKind.Number => ownerEl.GetDouble() != 0,
                    JsonValueKind.True => true,
                    _ => false
                };
                var d = item.Deserialize<MijiaDevice>();
                var rawDid = item.TryGetProperty("did", out var de) ? de.ToString() : "";
                if (rawDid.Length > 0) lastDid = rawDid;
                if (d == null || string.IsNullOrEmpty(d.Did)) continue;
                d.MiiToken = ReadMiiToken(item);
                d.IdentityHints = MijiaThirdPartyDedupe.ExtractIdentityHints(item);

                // 这份清单是「账号在所有家庭里能访问的设备」，归属信息要留着给合并处判断：
                // owner 的 uid 用来认「别人共享给我的」，原始 home_id 有的话也带一份。
                d.SharedOwnerUid = ReadOwnerUid(ownerEl);
                d.SourceHomeId = item.TryGetProperty("home_id", out var hid) ? hid.ToString() : "";

                if (!shared)
                {
                    // 自家个人设备：只收有 MIoT 规格的智能设备，手机/手表/平板不往里塞。
                    // 牙刷、冲牙器这类蓝牙设备有一部分没有下发布 spec_type，只认 blt. 前缀，
                    // 否则会被当成非智能设备直接丢掉、永远进不了列表。
                    var hasMiotSpec = !string.IsNullOrWhiteSpace(d.SpecType) &&
                                      d.SpecType.StartsWith("urn:miot-spec", StringComparison.OrdinalIgnoreCase);
                    var isBle = d.Did.StartsWith("blt.", StringComparison.OrdinalIgnoreCase);
                    // 第三方账号绑定进米家的云云设备（did 以 x. 开头，常见于中央空调）通常没有米家 MIoT 规格，
                    // 但首页与本地联动都要用到它，不能当普通个人设备丢掉
                    var isCloudLinked = d.Did.StartsWith("x.", StringComparison.OrdinalIgnoreCase);
                    if (!hasMiotSpec && !isBle && !isCloudLinked) continue;
                    var model = d.Model ?? "";
                    if (model.Contains("phone", StringComparison.OrdinalIgnoreCase) ||
                        model.Contains("watch", StringComparison.OrdinalIgnoreCase) ||
                        model.Contains("wear", StringComparison.OrdinalIgnoreCase) ||
                        model.Contains("band", StringComparison.OrdinalIgnoreCase) ||
                        model.Contains("pad", StringComparison.OrdinalIgnoreCase) ||
                        model.Contains("tablet", StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                if (!seen.Add(d.Did)) continue;
                d.HomeId = "shared";
                d.CustomIconUrl = ExtractDeviceArtwork(item) ?? d.CustomIconUrl;
                d.SetRoomName(shared ? "共享设备" : "未分配房间");
                list.Add(d);
                added++;
            }

            // 还有下一页：服务端明确说没有就停；没给 has_more 时才看这一页有没有新设备。
            // 游标优先用服务端自己的 next_start_did，没给才退回「上一页最后一条 did」；
            // 游标不往前推同样停，防止服务端忽略游标时死循环。
            var hasMoreField = r.TryGetProperty("has_more", out _);
            var more = hasMoreField ? ReadFlag(r, "has_more") : added > 0;
            var next = ReadCursor(r, "next_start_did");
            if (next.Length == 0) next = lastDid;
            if (!more || next.Length == 0 || next == startDid) break;
            startDid = next;
        }
        return list;
    }

    /// <summary>设备列表原始项里的旧 miIO token（32 位十六进制，占位值视为没有）。</summary>
    private static string ReadMiiToken(JsonElement el)
    {
        if (!el.TryGetProperty("token", out var te) || te.ValueKind != JsonValueKind.String) return "";
        var token = te.GetString() ?? "";
        return LegacyMiioPower.IsUsableToken(token) ? token : "";
    }

    /// <summary>owner 字段在不同接口版本里有对象 / 数字 / 字符串三种形态，尽力取出其中的 uid。</summary>
    private static long ReadOwnerUid(JsonElement owner)
    {
        static long Parse(JsonElement v) => v.ValueKind switch
        {
            JsonValueKind.Number => v.TryGetInt64(out var n) ? n : 0,
            JsonValueKind.String => long.TryParse(v.GetString(), out var n) ? n : 0,
            _ => 0
        };

        if (owner.ValueKind != JsonValueKind.Object) return Parse(owner);
        foreach (var name in new[] { "uid", "userId", "user_id", "id" })
            if (owner.TryGetProperty(name, out var v))
            {
                var uid = Parse(v);
                if (uid != 0) return uid;
            }
        return 0;
    }

    private Dictionary<string, string>? _deviceHomeMap;
    private DateTime _deviceHomeMapAt;
    private readonly SemaphoreSlim _deviceHomeMapGate = new(1, 1);

    /// <summary>
    /// did → 所属家庭 id。
    /// 「共享设备」接口返回的是账号在全部家庭里能访问的设备，同一账号的第二个家也在里面，
    /// 合并进当前家庭前只有按各家庭自己的设备列表反查归属，才能把别的家的设备挡掉。
    /// 结果缓存 10 分钟，切家直接复用。
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> GetDeviceHomeMapAsync(bool refresh = false)
    {
        if (!refresh && _deviceHomeMap != null && DateTime.UtcNow - _deviceHomeMapAt < TimeSpan.FromMinutes(10))
            return _deviceHomeMap;

        await _deviceHomeMapGate.WaitAsync();
        try
        {
            // 等锁期间别的调用可能已经建好了，再确认一次
            if (!refresh && _deviceHomeMap != null && DateTime.UtcNow - _deviceHomeMapAt < TimeSpan.FromMinutes(10))
                return _deviceHomeMap;

            var homes = _homes.Count > 0 ? _homes : await GetHomesAsync();
            var tasks = homes.Select(async h =>
            {
                try { return (HomeId: h.Id, Devices: await GetDevicesAsync(h)); }
                catch { return (HomeId: h.Id, Devices: new List<MijiaDevice>()); }
            }).ToList();
            var results = await Task.WhenAll(tasks);

            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (homeId, devices) in results)
                foreach (var d in devices)
                    if (!string.IsNullOrEmpty(d.Did)) map[d.Did] = homeId;

            _deviceHomeMap = map;
            _deviceHomeMapAt = DateTime.UtcNow;
            return map;
        }
        finally
        {
            _deviceHomeMapGate.Release();
        }
    }


    /// <summary>当前已缓存的家庭列表；先调 GetHomesAsync / GetAllDevicesAsync 才有内容。</summary>
    public IReadOnlyList<MijiaHome> Homes => _homes;

    /// <summary>按 id 取家庭；找不到返回 null。</summary>
    public MijiaHome? FindHome(string id) => _homes.FirstOrDefault(h => h.Id == id);

    /// <summary>
    /// 房间归属只能从 homelist 的 roomlist[].dids 反查（device_info 的 extra 里没有房间）。
    /// 完整 did 优先；拆分设备（&lt;parent&gt;.sN）才允许退回去后缀的父 did。
    /// group.xxx / blt.3.x 这类命名空间不能按第一个点截断，否则所有灯组、蓝牙设备会被塞进
    /// 「第一个有 group / blt 前缀的房间」。灯组的房间再按成员灯的实际房间校正。
    /// </summary>
    private static void AssignRooms(MijiaHome home, List<MijiaDevice> devices)
    {
        var full = new Dictionary<string, string>(StringComparer.Ordinal);
        var childBase = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var room in home.Rooms)
        {
            var name = string.IsNullOrEmpty(room.Name) ? "未命名房间" : room.Name;
            foreach (var did in room.Dids)
            {
                full[did] = name;
                if (SplitBaseDid(did) is { } baseDid)
                    childBase.TryAdd(baseDid, name);
            }
        }

        var byDid = new Dictionary<string, MijiaDevice>(StringComparer.Ordinal);
        foreach (var d in devices)
            if (!string.IsNullOrEmpty(d.Did)) byDid[d.Did] = d;

        // 云端房间表明确给了这台设备自己的房间（含灯组）：以它为准，米家 App 也是这么显示的。
        var hasOwnRoom = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in devices)
        {
            string? name = null;
            if (full.TryGetValue(d.Did, out var exact))
            {
                name = exact;
                hasOwnRoom.Add(d.Did);
            }
            else if (SplitBaseDid(d.Did) is { } baseDid &&
                     (full.TryGetValue(baseDid, out var parentRoom) ||
                      childBase.TryGetValue(baseDid, out parentRoom)))
            {
                name = parentRoom;
            }
            else if (childBase.TryGetValue(d.Did, out var childRoom))
            {
                // roomlist 里只有这台的 .sN 子设备，父设备取同一路的房间
                name = childRoom;
            }

            if (name != null) d.RoomName = name;
        }

        // 灯组/设备组是虚拟设备：房间表里没有它自己的条目时（有的组根本不在 roomlist 里），
        // 按组内成员的实际房间兜底，否则整组灯会躲进「未分配房间」。
        // 有自己条目的组不再用成员投票覆盖：米家允许组和成员分属不同房间，
        // 组条目才是用户在米家里看到的那间房。
        foreach (var group in devices.Where(x => x.IsGroup && x.GroupMembers.Count > 0))
        {
            if (hasOwnRoom.Contains(group.Did)) continue;
            var memberRooms = new List<string>();
            foreach (var memberDid in group.GroupMembers)
            {
                var member = byDid.TryGetValue(memberDid, out var found) ? found : null;
                var roomName = member?.RoomName;
                if (string.IsNullOrWhiteSpace(roomName) &&
                    full.TryGetValue(memberDid, out var fromRoomList))
                    roomName = fromRoomList;
                if (!string.IsNullOrWhiteSpace(roomName) && roomName != "未分配房间")
                    memberRooms.Add(roomName);
            }
            if (memberRooms.Count == 0) continue;
            // 成员跨房间时取多数；票数相同按名字定序，避免每次刷新来回跳
            var best = memberRooms
                .GroupBy(x => x)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.Ordinal)
                .First().Key;
            if (!string.Equals(group.RoomName, best, StringComparison.Ordinal))
                group.RoomName = best;
        }
    }

    /// <summary>&lt;parent&gt;.sN（N 是纯数字）才返回父 did；group.xxx、blt.3.x 不拆。</summary>
    internal static string? SplitBaseDid(string did)
    {
        var dot = did.LastIndexOf(".s", StringComparison.Ordinal);
        if (dot <= 0) return null;
        var suffix = did[(dot + 2)..];
        return int.TryParse(suffix, out var channel) && channel > 0 ? did[..dot] : null;
    }


    /// <summary>手动场景列表（所有家庭）。</summary>
    public async Task<List<MijiaScene>> GetScenesAsync()
    {
        var homes = _homes.Count > 0 ? _homes : await GetHomesAsync();
        var tasks = homes.Select(async h =>
        {
            var list = new List<MijiaScene>();
            var r = await RequestAsync(SceneListUri, new
            {
                app_version = SceneAppVersion, get_type = 2, home_id = h.Id, owner_uid = h.Uid
            });
            if (r.TryGetProperty("manual_scene_info_list", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in arr.Deserialize<List<MijiaScene>>() ?? new())
                {
                    s.HomeId = h.Id;
                    list.Add(s);
                }
            }
            return list;
        });
        var lists = await Task.WhenAll(tasks);
        return lists.SelectMany(x => x).ToList();
    }

    public async Task RunSceneAsync(MijiaScene scene)
    {
        var owner = _homes.Find(h => h.Id == scene.HomeId)?.Uid ?? 0;
        await RequestAsync(RunSceneUri, new
        {
            scene_id = scene.SceneId, scene_type = 2, phone_id = "null",
            home_id = scene.HomeId, owner_uid = owner
        });
    }

    /// <summary>
    /// 只执行场景里落到指定设备的那几条属性动作：逐条 set_prop 下发，完全不碰云端场景定义。
    /// 用于「我只想开这盏灯，不想整套场景跑一遍」——比改米家场景安全得多，也不受场景里其他设备离线影响。
    /// 返回实际下发条数；tts / 执行其他场景 / 设备组命令这类无法单拆的动作会跳过。
    /// </summary>
    public async Task<(int Applied, int Skipped)> RunSceneOnDeviceAsync(MijiaScene scene, string did)
    {
        var actions = scene.ActionsForDevice(did);
        if (actions.Count == 0) return (0, 0);

        var applied = 0;
        var skipped = 0;
        var errors = new List<string>();

        foreach (var action in actions)
        {
            var writes = action.Writes.Where(w => MijiaScene.SameDid(w.Did ?? action.TargetDid, did)).ToList();
            if (writes.Count == 0)
            {
                // tts 播报、跳转其他场景、设备组命令：参数无法照搬到单设备，跳过并计数
                skipped++;
                continue;
            }

            foreach (var w in writes)
            {
                var value = w.Raw is { } raw ? ReadValue(raw) : null;
                if (value == null)
                {
                    skipped++;
                    continue;
                }

                try
                {
                    await SetPropAsync(w.Did ?? did, w.Siid, w.Piid, value);
                    applied++;
                }
                catch (Exception ex)
                {
                    errors.Add($"{w.Describe()}（{ex.Message}）");
                }
            }
        }

        if (applied == 0 && errors.Count > 0)
            throw new Exception(string.Join("；", errors));

        if (applied == 0 && skipped > 0)
            throw new Exception("这条场景对当前设备只有语音/跳转类动作，无法单独下发");

        return (applied, skipped);
    }

    // ===== 场景 / 自动化全量（2026-11 探针实测结论） =====
    // 两个接口必须一起拿，各缺一半：
    //   GetSimpleSceneList(app_version=N,get_type=2)
    //     → manual_scene_info_list / auto_scene_info_list 分类准确（12 手动 + N 自动化），
    //       且每条已带 scene_action（设备/动作/属性值）与 enable；
    //       但自动化只有 first_trigger，拿不到完整且/或条件与生效时段。
    //   GetSceneList(app_version=N,get_type=2)
    //     → scene_info_list 是全集详情（scene_trigger / scene_condition / scene_action / timewindow / room_id），
    //       但它的 type 字段语义混乱（手动自动化混在一起），且不带 get_type 参数会漏条目。
    // 所以：分类听 Simple，详情听 SceneList，按 scene_id 合并。
    //
    // app_version 是**服务端的内容过滤器**（2026-12-03 实测）：同一个家庭同一个接口，
    // v12/v13 返回 70 条自动化，v14 起 71 条——米家用新版 App 建的自动化（带条件分支、
    // 多触发设备等新特性）在旧版本号下整条不下发，表现为「米家里有、这里没有」。
    // 所以这里统一用 14（能拿到新特性的最低版本），不要退回 12。

    private const int SceneAppVersion = 14;

    private const string SceneFullListUri = "/appgateway/miot/appsceneservice/AppSceneService/GetSceneList";
    private const string SceneStatusUri = "/appgateway/miot/appsceneservice/AppSceneService/SetSceneStatus";

    /// <summary>编辑 / 新建场景（2026-11 实锤：整条对象原样回传，scene_id="0" 表示新建）。</summary>
    private const string SceneEditUri = "/appgateway/miot/appsceneservice/AppSceneService/Edit";

    /// <summary>删除场景（入参 {scene_id}，实测可用）。</summary>
    private const string SceneDeleteUri = "/appgateway/miot/appsceneservice/AppSceneService/Delete";

    /// <summary>
    /// 只取「场景/自动化 → 启停态」的轻量同步：每个家庭一次 GetSimpleSceneList（简化版，带 enable）。
    /// 用于本应用在某处改了开关、或用户在手机 App 上改了之后把界面状态对齐，
    /// 不重建列表、不拉动作详情，网络开销远小于 GetSceneBundleAsync。
    /// </summary>
    public async Task<Dictionary<string, bool>> GetSceneEnableMapAsync()
    {
        var map = new Dictionary<string, bool>(StringComparer.Ordinal);
        var homes = _homes.Count > 0 ? _homes : await GetHomesAsync();

        foreach (var home in homes)
        {
            var raw = await TryRawAsync(SceneListUri, new
            {
                app_version = SceneAppVersion, get_type = 2, home_id = home.Id, owner_uid = home.Uid
            });
            if (Unwrap(raw) is not { } result) continue;

            foreach (var listName in new[] { "manual_scene_info_list", "auto_scene_info_list" })
            {
                foreach (var s in ReadSceneList(result, listName))
                {
                    if (!string.IsNullOrEmpty(s.SceneId)) map[s.SceneId] = s.Enable;
                }
            }
        }

        return map;
    }

    /// <summary>
    /// 启停自动化 / 场景。2026-11 探针实测：SetSceneStatus 幂等写（原值写回）返回 code=0、result=true，
    /// 复核状态未变，说明它就是启停入口；用户实测手机米家 App 同步变化。
    /// 入参同时带 enable(bool) 与 status(1/0)：接口只认其中一个，两个给一致值最稳。
    /// </summary>
    public async Task SetSceneEnabledAsync(MijiaScene scene, bool enable)
    {
        var owner = _homes.Find(h => h.Id == scene.HomeId)?.Uid ?? 0;
        var r = await RequestAsync(SceneStatusUri, new
        {
            app_version = SceneAppVersion,
            scene_id = scene.SceneId,
            enable,
            status = enable ? 1 : 0,
            home_id = scene.HomeId,
            owner_uid = owner
        });
        if (r.ValueKind == JsonValueKind.False)
            throw new Exception("云端未接受这次启停操作");
    }

    /// <summary>
    /// 保存（编辑或新建）场景。整条原始对象原样回传，只做必要字段覆盖，避免漏字段被服务端拒绝。
    /// <paramref name="mutate"/> 就地修改报文（改名称、改动作值等）。
    /// <paramref name="before"/> 是这次改动之前的报文：编辑器在本地改过 <see cref="MijiaScene.Raw"/>，
    /// 得由调用方把开面板时留的那份快照传进来，历史版本记的才是真正的上一版。
    /// 返回服务端确认的 scene_id（新建时是新 id）。
    /// </summary>
    public async Task<string> SaveSceneAsync(
        MijiaScene scene,
        Action<System.Text.Json.Nodes.JsonObject>? mutate = null,
        System.Text.Json.Nodes.JsonObject? before = null)
    {
        // 同一条场景不允许并发写：连点保存 / 手动与 AI 同时改，第二次直接拦下，避免互相覆盖
        var lockKey = $"{scene.HomeId}|{scene.SceneId}";
        if (!SavingScenes.TryAdd(lockKey, 0))
            throw new Exception("这条场景正在保存中，请稍候再试");
        try
        {
            var body = BuildEditPayload(scene);
            mutate?.Invoke(body);
            var previous = before ?? scene.Raw;
            var id = await PostEditAsync(body, scene.SceneId);

            // 存成功才记：失败时场景没变，记下来反而会让「退回上一版」退回同一个内容
            if (previous is not null) SceneVersionStore.Capture(scene, previous, body, "保存");
            return id;
        }
        finally
        {
            SavingScenes.TryRemove(lockKey, out _);
        }
    }

    private static readonly ConcurrentDictionary<string, byte> SavingScenes = new();

    /// <summary>
    /// 从云端重新读一条场景 / 自动化的原始报文（GetSceneList 为准，缺了再退回简化列表）。
    /// 保存前做冲突检测、保存后做回读比对用；读不到返回 null。
    /// </summary>
    public async Task<System.Text.Json.Nodes.JsonObject?> GetSceneRawFromCloudAsync(string homeId, string sceneId)
    {
        if (string.IsNullOrEmpty(sceneId)) return null;
        var home = _homes.FirstOrDefault(h => h.Id == homeId)
                   ?? (await GetHomesAsync().ConfigureAwait(false)).FirstOrDefault(h => h.Id == homeId);
        if (home is null) return null;

        var full = await TryRawAsync(SceneFullListUri, new
        {
            app_version = SceneAppVersion, get_type = 2, home_id = home.Id, owner_uid = home.Uid
        }).ConfigureAwait(false);
        var hit = FindRawScene(full, "scene_info_list", sceneId);
        if (hit is not null) return hit;

        var simple = await TryRawAsync(SceneListUri, new
        {
            app_version = SceneAppVersion, get_type = 2, home_id = home.Id, owner_uid = home.Uid
        }).ConfigureAwait(false);
        return FindRawScene(simple, "manual_scene_info_list", sceneId)
               ?? FindRawScene(simple, "auto_scene_info_list", sceneId);
    }

    private static System.Text.Json.Nodes.JsonObject? FindRawScene(JsonElement? raw, string arrayName, string sceneId)
    {
        var result = Unwrap(raw);
        if (result is not { ValueKind: JsonValueKind.Object } obj) return null;
        if (!obj.TryGetProperty(arrayName, out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            if (!el.TryGetProperty("scene_id", out var sid)) continue;
            if (!string.Equals(sid.ToString(), sceneId, StringComparison.Ordinal)) continue;
            try { return System.Text.Json.Nodes.JsonNode.Parse(el.GetRawText()) as System.Text.Json.Nodes.JsonObject; }
            catch { return null; }
        }
        return null;
    }

    /// <summary>
    /// 把一条场景 / 自动化写回上一版（本地版本轨里游标前一格）。
    /// 成功之后游标前移，连点几次就一路往前退。
    /// </summary>
    public async Task RestoreSceneVersionAsync(MijiaScene scene)
    {
        var previous = SceneVersionStore.Previous(scene.HomeId, scene.SceneId)
                       ?? throw new Exception("没有可退回的版本");

        if (System.Text.Json.Nodes.JsonNode.Parse(previous.Raw) is not System.Text.Json.Nodes.JsonObject version)
            throw new Exception("上一版内容已损坏");

        var body = (System.Text.Json.Nodes.JsonObject)version.DeepClone();
        var owner = _homes.Find(h => h.Id == scene.HomeId)?.Uid
                    ?? (long.TryParse(body["uid"]?.ToString(), out var u) ? u : 0);

        body["app_version"] = SceneAppVersion;
        body["home_id"] = scene.HomeId;
        body["owner_uid"] = owner;
        if (body["uid"] == null) body["uid"] = owner.ToString();
        // 旧报文里的 id 就是这条对象的 id；显式盖一遍，避免历史里带的别的 id 把它写串
        body["scene_id"] = scene.SceneId;

        await PostEditAsync(body, scene.SceneId);
        SceneVersionStore.MarkRestored(scene.HomeId, scene.SceneId);
    }

    /// <summary>
    /// 以场景为模板新建一条副本。副本默认关闭，避免复制完成瞬间就被触发。
    /// </summary>
    public async Task<string> DuplicateSceneAsync(MijiaScene scene, string newName)
    {
        var body = BuildEditPayload(scene);
        body["scene_id"] = "0";
        body["name"] = newName;
        body["enable"] = false;
        body["enable_push"] = false;
        body["common_use"] = false;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        body["create_time"] = now;
        body["update_time"] = now;
        return await PostEditAsync(body, "");
    }

    /// <summary>删除场景 / 自动化。实测入参只要 scene_id + 家庭信息。</summary>
    public async Task DeleteSceneAsync(MijiaScene scene)
    {
        var owner = _homes.Find(h => h.Id == scene.HomeId)?.Uid ?? 0;
        await RequestAsync(SceneDeleteUri, new
        {
            app_version = SceneAppVersion,
            scene_id = scene.SceneId,
            home_id = scene.HomeId,
            owner_uid = owner
        });
    }

    /// <summary>
    /// 构造编辑报文：以原始 JSON 为底（编辑接口要求整条对象结构完整），
    /// 再补 app_version / home_id / owner_uid 这几个接口级字段。
    /// </summary>
    private System.Text.Json.Nodes.JsonObject BuildEditPayload(MijiaScene scene)
    {
        if (scene.Raw == null)
            throw new Exception("这条场景没有保留原始报文，请刷新后重试");

        var body = (System.Text.Json.Nodes.JsonObject)scene.Raw.DeepClone();
        var owner = _homes.Find(h => h.Id == scene.HomeId)?.Uid
                    ?? (long.TryParse(body["uid"]?.ToString(), out var u) ? u : 0);

        body["app_version"] = SceneAppVersion;
        body["home_id"] = scene.HomeId;
        body["owner_uid"] = owner;
        if (body["uid"] == null) body["uid"] = owner.ToString();
        return body;
    }

    private async Task<string> PostEditAsync(System.Text.Json.Nodes.JsonObject body, string fallbackId)
    {
        var r = await RequestAsync(SceneEditUri, body);
        if (r.ValueKind == JsonValueKind.Object)
        {
            if (r.TryGetProperty("scene_id", out var sid) && !string.IsNullOrEmpty(sid.ToString()) && sid.ToString() != "0")
                return sid.ToString();
            // 部分网关把结果再包一层 data
            if (r.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("scene_id", out var sid2) && !string.IsNullOrEmpty(sid2.ToString()))
                return sid2.ToString();
        }
        return fallbackId;
    }

    /// <summary>
    /// 拉当前所有家庭的场景 + 自动化，已合并详情并按 <see cref="MijiaScene.IsAutomation"/> 分类。
    /// 详情接口失败时降级为简化列表（仍有动作与启用态，只是没有完整触发条件）。
    /// </summary>
    public async Task<List<MijiaScene>> GetSceneBundleAsync()
    {
        var homes = _homes.Count > 0 ? _homes : await GetHomesAsync();
        var tasks = homes.Select(LoadHomeScenesAsync);
        var lists = await Task.WhenAll(tasks);
        return lists.SelectMany(x => x).ToList();
    }

    private async Task<List<MijiaScene>> LoadHomeScenesAsync(MijiaHome home)
    {
        var simpleTask = TryRawAsync(SceneListUri, new
        {
            app_version = SceneAppVersion, get_type = 2, home_id = home.Id, owner_uid = home.Uid
        });
        var fullTask = TryRawAsync(SceneFullListUri, new
        {
            app_version = SceneAppVersion, get_type = 2, home_id = home.Id, owner_uid = home.Uid
        });
        await Task.WhenAll(simpleTask, fullTask);

        var manual = new List<MijiaScene>();
        var autos = new List<MijiaScene>();
        if (Unwrap(simpleTask.Result) is { } simple)
        {
            manual = ReadSceneList(simple, "manual_scene_info_list");
            autos = ReadSceneList(simple, "auto_scene_info_list");
        }

        var detail = new Dictionary<string, MijiaScene>(StringComparer.Ordinal);
        if (Unwrap(fullTask.Result) is { } full)
        {
            foreach (var d in ReadSceneList(full, "scene_info_list"))
                if (!string.IsNullOrEmpty(d.SceneId)) detail[d.SceneId] = d;
        }

        var result = new List<MijiaScene>(manual.Count + autos.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(MijiaScene item, bool isAutomation)
        {
            if (string.IsNullOrEmpty(item.SceneId) || !seen.Add(item.SceneId)) return;
            item.HomeId = home.Id;
            item.IsAutomation = isAutomation;
            result.Add(item);
        }

        // 分类以简化列表为准，详情用来补字段（详情对象本身带动作与触发条件）。
        // icon_url 只在简化列表里有，详情替换前先把它带过去。
        foreach (var s in manual)
        {
            if (detail.TryGetValue(s.SceneId, out var d))
            {
                if (string.IsNullOrEmpty(d.IconUrl)) d.IconUrl = s.IconUrl;
                Add(d, false);
            }
            else Add(s, false);
        }
        foreach (var s in autos)
        {
            if (detail.TryGetValue(s.SceneId, out var d))
            {
                if (string.IsNullOrEmpty(d.IconUrl)) d.IconUrl = s.IconUrl;
                Add(d, true);
            }
            else Add(s, true);
        }

        // 详情里多出来的（简化列表没覆盖到的）按有无触发条件归类
        foreach (var d in detail.Values)
        {
            if (seen.Contains(d.SceneId)) continue;
            Add(d, d.Triggers.Count > 0);
        }

        return result;
    }

    /// <summary>剥掉 {code,message,result} 外壳；接口直接返回结果时原样给出。</summary>
    private static JsonElement? Unwrap(JsonElement? raw)
    {
        if (raw is not { } r) return null;
        if (r.ValueKind != JsonValueKind.Object) return r;
        return r.TryGetProperty("result", out var res) ? res : r;
    }

    private static List<MijiaScene> ReadSceneList(JsonElement result, string arrayName)
    {
        var list = new List<MijiaScene>();
        if (result.ValueKind != JsonValueKind.Object) return list;
        if (!result.TryGetProperty(arrayName, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            MijiaScene? s = null;
            try { s = el.Deserialize<MijiaScene>(); } catch { }
            if (s == null || string.IsNullOrEmpty(s.SceneId)) continue;
            // 留一份原始 JSON：编辑接口要整条回传，缺字段会被服务端拒绝
            try { s.Raw = System.Text.Json.Nodes.JsonNode.Parse(el.GetRawText())?.AsObject(); } catch { }
            list.Add(s);
        }
        return list;
    }

    /// <summary>取原始响应，任何异常都返回 null（用于可降级的辅助接口）。</summary>
    private async Task<JsonElement?> TryRawAsync(string uri, object dataObj)
    {
        try
        {
            return await RequestRawAsync(uri, dataObj);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>读属性：did + siid + piid；datasource 默认 1，诊断口可切到 2 / 3 对比云端缓存与设备直读。</summary>
    public async Task<JsonElement> GetPropAsync(string did, int siid, int piid, int datasource = 1)
    {
        var r = await RequestAsync("/miotspec/prop/get", new
        {
            @params = new[] { new { did, siid, piid } },
            datasource
        });
        return r[0];
    }

    /// <summary>拉取设备 MIoT 规格（services[]，含各属性 siid/piid/format/unit/range 或 value-list），用于核对属性定义。</summary>
    public async Task<JsonElement> GetSpecAsync(string did)
    {
        return await RequestAsync("/miotspec/device/getspec", new
        {
            did, force = false, language = "zh_CN"
        });
    }

    /// <summary>
    /// 设备事件记录里最近一次发生的时间（unix 秒）。
    /// Ok=false 表示这次没查成（网络 / 鉴权 / 接口报错），调用方应保持上一次状态；
    /// Ok=true 且 Latest=null 表示时间窗内确实没有事件。
    /// 只有事件、没有可读状态的红外人体传感器靠它推「有人 / 无人」；
    /// key 用规格里的事件编号 siid.eiid（如 2.1008 = 检测到移动）。
    /// </summary>
    public async Task<(bool Ok, long? Latest)> GetLatestDeviceEventAsync(
        string did, string key, int lookbackSeconds, int limit = 20)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var ret = await RequestRawAsync("/user/get_user_device_data", new
        {
            did,
            uid = _auth.Auth.UserId,
            type = "event",
            key,
            time_start = now - Math.Max(60, lookbackSeconds),
            time_end = now,
            limit
        });
        if (!ret.TryGetProperty("code", out var code) || code.GetInt32() != 0) return (false, null);
        if (!ret.TryGetProperty("result", out var arr) || arr.ValueKind != JsonValueKind.Array) return (false, null);

        long? latest = null;
        foreach (var item in arr.EnumerateArray())
        {
            if (!item.TryGetProperty("time", out var t) || t.ValueKind != JsonValueKind.Number) continue;
            var value = t.GetInt64();
            if (latest == null || value > latest) latest = value;
        }
        return (true, latest);
    }

    /// <summary>
    /// 米家扩展程序（插件）元数据：返回 latest_info.download_url / 版本等。
    /// 产品配置里没有图标的型号（如 togo.light.t1），米家列表图实际来自插件包，需要靠这里定位。
    /// </summary>
    public async Task<JsonElement> FetchPluginAsync(string model, int apiVersion = 10117)
    {
        var plugins = new[] { new { model } };
        return await RequestAsync("/v2/plugin/fetch_plugin", new
        {
            is_car_mihome = false,
            latest_req = new
            {
                api_version = apiVersion,
                app_platform = "Android",
                region = "CN",
                plugins,
                package_type = ""
            },
            backup_req = new
            {
                plugins,
                api_level = 111,
                app_platform = "phone"
            }
        });
    }

    /// <summary>产品配置原始查询：按型号问云端要指定字段，一次最多 100 个型号（诊断/取图共用）。</summary>
    public async Task<JsonElement> QueryProductConfigAsync(IEnumerable<string> models, params string[] keys)
    {
        var batch = models
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(100)
            .ToArray();
        return await RequestAsync("/v2/productconfig/single_pull", new { models = batch, keys });
    }

    /// <summary>
    /// 产品拟物图：米家 App 自己用的型号 → 图标来源。`/v2/productconfig/single_pull`
    /// 返回 [{model,name,icon_real}]，覆盖百科产品库查不到、但开发者已经上传拟物图的新型号
    /// （trytogo 这类三方灯具就属于这种）；百科接口只作为兜底。
    /// 一次最多 100 个型号，整批打包成一个签名请求，避免几十张卡片各打一次云。
    /// </summary>
    public async Task<Dictionary<string, string>> GetProductIconUrlsAsync(IEnumerable<string> models)
    {
        var urls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pending = models
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        for (var start = 0; start < pending.Count; start += 100)
        {
            var batch = pending.Skip(start).Take(100).ToArray();
            JsonElement r;
            try
            {
                r = await QueryProductConfigAsync(batch, "model", "name", "icon_real");
            }
            catch
            {
                // 图标是装饰性数据，接口失败不能拖垮设备列表
                continue;
            }
            if (r.ValueKind != JsonValueKind.Array) continue;

            foreach (var row in r.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) continue;
                if (!row.TryGetProperty("model", out var m) || m.ValueKind != JsonValueKind.String) continue;
                if (!row.TryGetProperty("icon_real", out var icon) || icon.ValueKind != JsonValueKind.String) continue;
                var model = m.GetString();
                var url = icon.GetString();
                if (!string.IsNullOrWhiteSpace(model) && !string.IsNullOrWhiteSpace(url))
                    urls[model.Trim()] = url.Trim();
            }
        }
        return urls;
    }

    /// <summary>单个型号的拟物图地址，探针用；正常加载走批量接口。</summary>
    public async Task<string?> GetProductIconUrlAsync(string model)
    {
        if (string.IsNullOrWhiteSpace(model)) return null;
        var urls = await GetProductIconUrlsAsync(new[] { model });
        return urls.TryGetValue(model.Trim(), out var url) ? url : null;
    }

    /// <summary>
    /// 一次读同一设备的多个属性。返回 siid*1000+piid → 原始值（bool / int / double / string，或 null）。
    /// 用组合键避免不同服务出现相同 piid 时互相覆盖（如空调模式 2/2 与风速 3/2）。
    /// 单条失败（设备不支持该属性、离线、越界）云端会带负 code，这里逐条跳过，不回抛。
    /// </summary>
    public async Task<Dictionary<int, object?>> GetPropsAsync(string did, params (int siid, int piid)[] props)
    {
        var map = new Dictionary<int, object?>();
        if (props.Length == 0) return map;
        var r = await RequestAsync("/miotspec/prop/get", new
        {
            @params = props.Select(p => new { did, siid = p.siid, piid = p.piid }).ToArray(),
            datasource = 1
        });
        if (r.ValueKind != JsonValueKind.Array) return map;

        foreach (var item in r.EnumerateArray())
        {
            if (!item.TryGetProperty("siid", out var sp) || sp.ValueKind != JsonValueKind.Number) continue;
            if (!item.TryGetProperty("piid", out var pp) || pp.ValueKind != JsonValueKind.Number) continue;
            var key = sp.GetInt32() * 1000 + pp.GetInt32();
            if (!item.TryGetProperty("value", out var v)) { map[key] = null; continue; }
            map[key] = v.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number => v.TryGetInt32(out var i) ? (object)i : v.GetDouble(),
                JsonValueKind.String => v.GetString(),
                _ => null
            };
        }
        return map;
    }

    /// <summary>灯详情：亮度 + 色温（+ 预设 mode，型号没有这条属性或没读到为 null）。</summary>
    public sealed record LightState(int? Brightness, int? ColorTemp, int? Mode);

    /// <summary>读灯当前值；siid/piid 由规格解析出的 LightSchema 决定，未解析时回落 light 服务 2/2、2/3。</summary>
    public async Task<LightState?> GetLightStateAsync(string did, Models.LightControlSchema? schema = null)
    {
        var bSiid = schema is { HasBrightness: true } s1 ? s1.BrightSiid : 2;
        var bPiid = schema is { HasBrightness: true } s2 ? s2.BrightPiid : 2;
        var cSiid = schema is { HasColorTemp: true } s3 ? s3.CtSiid : 2;
        var cPiid = schema is { HasColorTemp: true } s4 ? s4.CtPiid : 3;

        var props = new List<(int, int)> { (bSiid, bPiid), (cSiid, cPiid) };
        if (schema is { ModePiid: > 0 } s5) props.Add((s5.ModeSiid, s5.ModePiid));

        var m = await GetPropsAsync(did, props.ToArray());
        if (m.Count == 0) return null;

        var bright = m.TryGetValue(bSiid * 1000 + bPiid, out var bv) && bv != null ? ToInt(bv, 0) : (int?)null;
        var ct = m.TryGetValue(cSiid * 1000 + cPiid, out var cv) && cv != null ? ToInt(cv, 0) : (int?)null;
        var mode = schema is { ModePiid: > 0 } s6 &&
                   m.TryGetValue(s6.ModeSiid * 1000 + s6.ModePiid, out var mv) && mv != null
            ? ToInt(mv, 0)
            : (int?)null;

        return new LightState(bright, ct, mode);
    }

    /// <summary>空调详情：模式 + 目标温度 + 风速（按设备规格的 siid/piid 读取）。</summary>
    public sealed record AcState(int Mode, double TargetTemp, int FanLevel);

    public async Task<AcState?> GetAcStateAsync(string did, Models.AcControlSchema schema)
    {
        var m = await GetPropsAsync(did,
            (schema.ModeSiid, schema.ModePiid),
            (schema.TempSiid, schema.TempPiid),
            (schema.FanSiid, schema.FanPiid));
        if (m.Count == 0) return null;
        return new AcState(
            ToInt(m.GetValueOrDefault(schema.ModeSiid * 1000 + schema.ModePiid), 0),
            ToDouble(m.GetValueOrDefault(schema.TempSiid * 1000 + schema.TempPiid), 26),
            ToInt(m.GetValueOrDefault(schema.FanSiid * 1000 + schema.FanPiid), 0));
    }

    private static int ToInt(object? v, int dflt) => v switch
    {
        int i => i,
        double d => (int)d,
        long l => (int)l,
        string s when int.TryParse(s, out var i) => i,
        _ => dflt
    };

    private static double ToDouble(object? v, double dflt) => v switch
    {
        double d => d,
        int i => i,
        long l => l,
        string s when double.TryParse(s, out var d) => d,
        _ => dflt
    };

    /// <summary>
    /// 跨设备批量读属性（轮询用）：一次请求最多 40 条，返回 (did,siid,piid) → 值。
    /// 单条失败（不支持/离线）云端会带负 code，这里跳过，不打断整批。
    /// </summary>
    public async Task<Dictionary<(string Did, int Siid, int Piid), object?>> ReadPropsAsync(
        IReadOnlyList<(string Did, int Siid, int Piid)> props, int datasource = 1)
    {
        var map = new Dictionary<(string, int, int), object?>();
        if (props.Count == 0) return map;

        // 第三方设备走局域网、米家设备走云端：同一拍里分开取，互不拖累。
        // 分流只认 did 前缀，第三方设备的 siid/piid 是本地约定的（见 ThirdPartyHub）。
        var thirdParty = props.Where(p => ThirdPartyHub.Instance.Handles(p.Did)).ToList();
        if (thirdParty.Count > 0)
        {
            try
            {
                await ThirdPartyHub.Instance.FillStateMapAsync(map, thirdParty, CancellationToken.None);
            }
            catch (Exception)
            {
                // 第三方读取失败只影响它们自己，米家设备的状态照常返回
            }
        }

        var cloud = thirdParty.Count == 0 ? props : props.Where(p => !ThirdPartyHub.Instance.Handles(p.Did)).ToList();
        for (var start = 0; start < cloud.Count; start += 40)
        {
            var chunk = cloud.Skip(start).Take(40).ToList();
            var r = await RequestAsync("/miotspec/prop/get", new
            {
                @params = chunk.Select(p => new { did = p.Did, siid = p.Siid, piid = p.Piid }).ToArray(),
                datasource
            });
            if (r.ValueKind != JsonValueKind.Array) continue;

            foreach (var item in r.EnumerateArray())
            {
                if (!item.TryGetProperty("did", out var dd) || dd.ValueKind != JsonValueKind.String) continue;
                if (!item.TryGetProperty("siid", out var sp) || sp.ValueKind != JsonValueKind.Number) continue;
                if (!item.TryGetProperty("piid", out var pp) || pp.ValueKind != JsonValueKind.Number) continue;
                var key = (dd.GetString()!, sp.GetInt32(), pp.GetInt32());
                map[key] = item.TryGetProperty("value", out var v) ? ReadValue(v) : null;
            }
        }
        return map;
    }

    /// <summary>
    /// 家庭 RPC：给电池门铃/猫眼发唤醒（wakeup / wakeup_host）。
    /// 这类设备平时在睡，规格里也没有可执行的 p2p-stream 动作，只能走这条老接口。
    /// </summary>
    public Task<JsonElement> HomeRpcAsync(string did, object request) =>
        RequestAsync($"/home/rpc/{Uri.EscapeDataString(did)}", request);

    /// <summary>执行规格动作：米家 action 接口的 params 是单个对象，不是 prop/set 那样的数组。</summary>
    public Task RunActionAsync(string did, int siid, int aiid) =>
        RunActionWithParamsAsync(did, siid, aiid, null);

    /// <summary>
    /// 带入参的规格动作（小爱文本指令等）：入参按位置数组放在 in 里，
    /// 例如 execute-text-directive 的 in = ["打开客厅灯", false]。
    ///
    /// 注意：外层 code=0 只代表云端收下了请求，设备是否真的执行要看 result 里每条的 code
    /// （<see cref="ThrowIfDeviceRejected"/>）。老固件不支持这条动作时外层照样回 0，
    /// 以前不检查就会「界面提示已发送、音箱毫无反应」。
    /// </summary>
    public async Task RunActionWithParamsAsync(string did, int siid, int aiid, object? input)
    {
        var payload = input == null
            ? (object)new { did, siid, aiid }
            : new { did, siid, aiid, @in = input };
        var r = await RequestAsync("/miotspec/action", new { @params = payload });
        ThrowIfDeviceRejected(r, siid, aiid);
    }

    /// <summary>动作结果逐条看 code：负数才是设备/固件拒绝（-704xxx 不支持/越界），0/1 视为已受理。</summary>
    private static void ThrowIfDeviceRejected(JsonElement result, int siid, int aiid)
    {
        void Check(JsonElement item)
        {
            if (item.ValueKind != JsonValueKind.Object) return;
            if (!item.TryGetProperty("code", out var c) || c.ValueKind != JsonValueKind.Number) return;
            var code = c.GetInt32();
            if (code >= 0) return;
            var msg = item.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            throw new DeviceActionRejectedException(
                string.IsNullOrEmpty(msg)
                    ? $"设备拒绝了动作 siid={siid} aiid={aiid}（code {code}）"
                    : $"设备拒绝了动作 siid={siid} aiid={aiid}（code {code} {msg}）",
                code, siid, aiid);
        }

        if (result.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in result.EnumerateArray()) Check(item);
        }
        else Check(result);
    }

    /// <summary>音箱音量 0–100（speaker 服务 volume 属性）。</summary>
    public async Task SetSpeakerVolumeAsync(string did, int siid, int piid, int volume)
    {
        await SetPropAsync(did, siid, piid, Math.Clamp(volume, 0, 100));
    }

    /// <summary>
    /// 小爱文本指令：execute-text-directive 的入参是 [文本, 静默执行]，
    /// 少传第二个参数云端会直接判定入参不合法，音箱不会有任何反应。
    /// 静默执行只让音箱干活、不回一句应答（连「播放音乐」也不再念话术），
    /// 界面下发一律走静默；自检（MediaProbe）要听应答才留不静默这条路。
    /// </summary>
    public async Task SendTextDirectiveAsync(string did, int siid, int aiid, string text, bool silent = false)
        => await RunActionWithParamsAsync(did, siid, aiid, new object[] { text, silent });

    /// <summary>
    /// 文本指令的「第二参数按原样下发」版：有的固件把静默标志收成了别的类型
    /// （布尔 false 回 -704220043 值错误），子码相同但类型不同就得换写法试，
    /// 所以这里不写死 bool，交给调用方给具体值。
    /// </summary>
    public async Task SendTextDirectiveWithFlagAsync(string did, int siid, int aiid, string text, object silentFlag)
        => await RunActionWithParamsAsync(did, siid, aiid, new object[] { text, silentFlag });

    /// <summary>
    /// 按设备规格下发小爱文本指令：静默标志是布尔还是整数由规格声明决定，
    /// 被云端判「值错误」时换下一种写法再试（负 code 表示设备没执行，重试不会重复执行）。
    /// </summary>
    public async Task SendTextDirectiveAsync(MijiaDevice device, string text, bool silent)
    {
        var flags = device.TextDirectiveSilentFlags(silent);
        for (var i = 0; i < flags.Count; i++)
        {
            try
            {
                await SendTextDirectiveWithFlagAsync(device.TargetDid, device.TextDirectiveSiid,
                    device.TextDirectiveAiid, text, flags[i]);
                return;
            }
            catch (DeviceActionRejectedException ex) when (ex.IsParamValueRejected && i < flags.Count - 1)
            {
                // 这种写法这台固件不认，换下一种
            }
        }
    }

    private static object? ReadValue(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => v.TryGetInt32(out var i) ? i : v.GetDouble(),
        JsonValueKind.String => v.GetString(),
        _ => null
    };

    /// <summary>
    /// 写属性：did + siid + piid + value。
    /// 云端按条目回 code，0/1 是成功，负数才是被设备拒绝（-704xxx 是不支持/越界，-400 只读）。
    /// </summary>
    public async Task SetPropAsync(string did, int siid, int piid, object value)
    {
        // 第三方设备按 did 前缀分流到品牌客户端：设备不在米家账号里，云端写必然被拒
        if (ThirdPartyHub.Instance.Handles(did))
        {
            await ThirdPartyHub.Instance.WriteAsync(did, siid, piid, value, CancellationToken.None);
            return;
        }

        var r = await RequestAsync("/miotspec/prop/set", new
        {
            @params = new[] { new { did, siid, piid, value } }
        });
        // 单条写的 result 是对象、批量写才是数组（云端两种都出现过）。以前只认数组，
        // 对象回包一律当成成功返回，条目里的负 code 全被吞掉——界面记「已下发」而设备毫无动作。
        ThrowIfPropRejected(r, did, siid, piid);
    }

    /// <summary>属性写结果逐条看 code：对象/数组都解析，负数才抛（0/1 是已受理）。</summary>
    private static void ThrowIfPropRejected(JsonElement result, string did, int siid, int piid)
    {
        void Check(JsonElement item)
        {
            if (item.ValueKind != JsonValueKind.Object) return;
            if (!item.TryGetProperty("code", out var c) || c.ValueKind != JsonValueKind.Number) return;
            var code = c.GetInt32();
            if (code >= 0) return;
            var msg = item.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            throw new Exception(string.IsNullOrEmpty(msg)
                ? $"设备拒绝了指令 {did} siid={siid} piid={piid}（code {code}）"
                : $"设备拒绝了指令 {did} siid={siid} piid={piid}（code {code} {msg}）");
        }

        if (result.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in result.EnumerateArray()) Check(item);
        }
        else Check(result);
    }

    /// <summary>bool 开关下发：优先用规格解析出的 siid/piid，未解析时回落 siid=2/piid=1。</summary>
    public async Task SetPowerAsync(MijiaDevice device, bool on)
    {
        await SetPropAsync(device.TargetDid, device.PowerSiid, device.PowerPiid, on);
    }

    /// <summary>多路开关的一路下发；虚拟子设备同样打父 did + 通道 siid。</summary>
    public async Task SetChannelAsync(SwitchChannelState channel, bool on)
    {
        if (channel.Device is not { } device) return;
        await SetPropAsync(device.TargetDid, channel.Siid, channel.Piid, on);
    }

    /// <summary>灯亮度：按规格的 siid/piid 与值域下发；未解析规格时回落 light 服务 2/2、1–100。</summary>
    public async Task SetLightBrightnessAsync(string did, int brightness, Models.LightControlSchema? schema = null)
    {
        var ls = schema is { HasBrightness: true } ? schema : null;
        await SetPropAsync(did, ls?.BrightSiid ?? 2, ls?.BrightPiid ?? 2,
            SnapToRange(brightness, ls?.BrightMin ?? 1, ls?.BrightMax ?? 100, ls?.BrightStep ?? 1));
    }

    /// <summary>
    /// 灯色温，单位 K：siid/piid 按设备规格，量程由调用方给定（设备规格或用户自定义）。
    /// 自定义可以超出规格标注——不少型号真机能力比规格更宽；真机不认的值云端会拒收，调用方据此回读退回。
    /// </summary>
    public async Task SetLightColorTempAsync(string did, int kelvin, Models.LightControlSchema? schema = null,
                                             double? rangeMin = null, double? rangeMax = null)
    {
        var ls = schema is { HasColorTemp: true } ? schema : null;
        await SetPropAsync(did, ls?.CtSiid ?? 2, ls?.CtPiid ?? 3,
            SnapToRange(kelvin, rangeMin ?? ls?.CtMin ?? 1000, rangeMax ?? ls?.CtMax ?? 10000, ls?.CtStep ?? 1));
    }

    /// <summary>按步进取整再夹进量程：设备只认区间内的整点，越界写入会被直接拒绝。</summary>
    private static int SnapToRange(int value, double min, double max, double step)
    {
        var s = step <= 0 ? 1 : step;
        var v = Math.Round(value / s) * s;
        v = Math.Clamp(v, min, max);
        return (int)Math.Round(v);
    }

    /// <summary>空调运行模式（按设备规格的 siid/piid，取值来自该型号 value-list）。</summary>
    public async Task SetAcModeAsync(string did, int siid, int piid, int mode)
    {
        await SetPropAsync(did, siid, piid, mode);
    }

    /// <summary>空调目标温度 ℃（按设备规格的 siid/piid，范围与步进取自 value-range）。</summary>
    public async Task SetAcTargetTempAsync(string did, int siid, int piid, double temp, Models.AcControlSchema schema)
    {
        var rounded = Math.Round(Math.Clamp(temp, schema.TempMin, schema.TempMax) / schema.TempStep) * schema.TempStep;
        await SetPropAsync(did, siid, piid, rounded);
    }

    /// <summary>空调风速档位（按设备规格的 siid/piid，取值来自该型号 value-list）。</summary>
    public async Task SetAcFanLevelAsync(string did, int siid, int piid, int level)
    {
        await SetPropAsync(did, siid, piid, level);
    }

    // ===== 窗帘电机：按设备规格下发（旧型号 2/1，米家 1S 一类在 2/2） =====
    public const int CurtainPause = 0;
    public const int CurtainOpen = 1;
    public const int CurtainClose = 2;

    /// <summary>
    /// 下发窗帘电机指令：0=暂停、1=打开、2=关闭。
    /// siid/piid 与取值来自规格（<paramref name="schema"/>）；规格没解析到时沿用 2/1、0/1/2。
    /// </summary>
    public async Task SetCurtainMotorAsync(string did, int motor, CurtainControlSchema? schema = null)
    {
        if (motor is < 0 or > 2) throw new ArgumentOutOfRangeException(nameof(motor), motor, "窗帘电机指令仅支持 0/1/2");
        var siid = schema is { HasMotor: true, MotorSiid: > 0 } ? schema.MotorSiid : 2;
        var piid = schema is { HasMotor: true, MotorPiid: > 0 } ? schema.MotorPiid : 1;
        var value = motor switch
        {
            CurtainPause => schema?.PauseValue ?? 0,
            CurtainOpen => schema?.OpenValue ?? 1,
            CurtainClose => schema?.CloseValue ?? 2,
            _ => 0,
        };
        await SetPropAsync(did, siid, piid, value);
    }

    /// <summary>兼容卡片快捷开关：true 打开、false 关闭（不发暂停）。</summary>
    public Task SetCurtainAsync(string did, bool open, CurtainControlSchema? schema = null) =>
        SetCurtainMotorAsync(did, open ? CurtainOpen : CurtainClose, schema);

    /// <summary>下发单个分控电机（左帘 / 右帘 / 前帘 / 后帘…）：siid/piid 与开合值取该通道自己的。</summary>
    public async Task SetCurtainMotorAsync(string did, int motor, CurtainChannel channel)
    {
        if (motor is < 0 or > 2) throw new ArgumentOutOfRangeException(nameof(motor), motor, "窗帘电机指令仅支持 0/1/2");
        if (channel.MotorSiid <= 0 || channel.MotorPiid <= 0)
            throw new NotSupportedException($"未解析到{channel.Label}的电机指令");
        var value = motor switch
        {
            CurtainPause => channel.PauseValue,
            CurtainOpen => channel.OpenValue,
            CurtainClose => channel.CloseValue,
            _ => 0,
        };
        await SetPropAsync(did, channel.MotorSiid, channel.MotorPiid, value);
    }

    /// <summary>读某个分控的当前开合度 0–100；该通道没有位置能力时返回 null。</summary>
    public async Task<int?> GetCurtainPositionAsync(string did, CurtainChannel channel)
    {
        if (!channel.HasPosition || channel.PositionSiid <= 0 || channel.PositionPiid <= 0) return null;
        try
        {
            var m = await GetPropsAsync(did, (channel.PositionSiid, channel.PositionPiid));
            if (!m.TryGetValue(channel.PositionSiid * 1000 + channel.PositionPiid, out var v) || v == null) return null;
            return Math.Clamp(ToInt(v, 0), 0, 100);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>把某个分控开到指定开合度：写该通道自己的 target-position。</summary>
    public async Task SetCurtainPositionAsync(string did, int position, CurtainChannel channel)
    {
        if (!channel.HasTarget || channel.TargetSiid <= 0 || channel.TargetPiid <= 0)
            throw new NotSupportedException($"该窗帘的{channel.Label}不支持指定开合度");

        var min = (int)Math.Round(channel.TargetMin);
        var max = (int)Math.Round(channel.TargetMax);
        if (max < min) (min, max) = (0, 100);
        await SetPropAsync(did, channel.TargetSiid, channel.TargetPiid, Math.Clamp(position, min, max));
    }

    /// <summary>读窗帘当前开合度 0–100（位置属性的 siid/piid 按规格解析；没有位置属性时返回 null）。</summary>
    public async Task<int?> GetCurtainPositionAsync(string did, CurtainControlSchema? schema = null)
    {
        if (schema is { HasPosition: false }) return null;
        var refs = schema?.PositionRefs.ToList();
        if (refs is not { Count: > 0 })
            refs = new List<CurtainPositionRef> { new() { Siid = 2, Piid = 3 } };
        var values = new List<int>();
        foreach (var key in refs.Where(r => r.Siid > 0 && r.Piid > 0))
        {
            try
            {
                var m = await GetPropsAsync(did, (key.Siid, key.Piid));
                if (m.TryGetValue(key.Siid * 1000 + key.Piid, out var v) && v != null)
                    values.Add(Math.Clamp(ToInt(v, 0), 0, 100));
            }
            catch
            {
                // 某一路读不回来就按其余几路算，不因为一扇窗没上报就整台没读数
            }
        }
        return values.Count > 0 ? (int)Math.Round(values.Average()) : null;
    }

    /// <summary>
    /// 把窗帘开到指定开合度（0=关、100=开）：写规格里的 target-position，电机自己走到位。
    /// 规格没有可写设定位置的型号直接抛 NotSupported，别退化成「开一下再暂停」的估算——云端只在停稳后上报位置，
    /// 运动中根本读不到走到哪了，靠轮询刹不住车。
    /// </summary>
    public async Task SetCurtainPositionAsync(string did, int position, CurtainControlSchema? schema = null)
    {
        if (schema is not { HasTarget: true } || schema.TargetSiid <= 0 || schema.TargetPiid <= 0)
            throw new NotSupportedException("该窗帘不支持指定开合度");

        var min = (int)Math.Round(schema.TargetMin);
        var max = (int)Math.Round(schema.TargetMax);
        if (max < min) (min, max) = (0, 100);
        var value = Math.Clamp(position, min, max);
        await SetPropAsync(did, schema.TargetSiid, schema.TargetPiid, value);

        // 一机多扇窗（易慧家系统窗的 a / b 两路）：整窗开度要每扇一起写，
        // 只写第一路会变成一扇动、一扇不动
        foreach (var extra in schema.ExtraTargets)
        {
            if (extra.Siid <= 0 || extra.Piid <= 0) continue;
            var emin = (int)Math.Round(extra.Min);
            var emax = (int)Math.Round(extra.Max);
            if (emax < emin) (emin, emax) = (0, 100);
            await SetPropAsync(did, extra.Siid, extra.Piid, Math.Clamp(position, emin, emax));
        }
    }

    /// <summary>读灯开关状态</summary>
    public async Task<bool> GetLightOnAsync(string did)
    {
        try
        {
            var r = await GetPropAsync(did, 2, 1);
            return r.TryGetProperty("value", out var v) && v.GetBoolean();
        }
        catch { return false; }
    }

    /// <summary>
    /// 米家数据统计接口（app/v2/user/statistics，只给最近 365 天）：按小时/按天取某个统计项的累计值。
    /// 设备没申请统计配置、key 不对时云端回非 0 code，这里统一当“不支持”返回 Ok=false，交给调用方换 key 或放弃。
    /// </summary>
    public async Task<StatSeries> GetStatisticsAsync(string did, string key, string dataType, DateTime from, DateTime to,
        int limit = 0)
    {
        // user/statistics 只认 api.mijia.tech 这套会话凭证（api.io.mi.com 直接回 auth error），所以只打一个域名
        var body = new
        {
            did,
            key,
            data_type = dataType,
            time_start = new DateTimeOffset(from).ToUnixTimeSeconds(),
            time_end = new DateTimeOffset(to).ToUnixTimeSeconds(),
            limit
        };

        // 只有 api.mijia.tech 这套会话凭证能用（api.io.mi.com 会直接回 auth error），所以只打一个域名
        var raw = await TryRawAsync("/v2/user/statistics", body);
        return ParseStatSeries(raw);
    }

    /// <summary>把统计接口的原始信封解析成 <see cref="StatSeries"/>。</summary>
    private static StatSeries ParseStatSeries(JsonElement? raw)
    {
        if (raw is null) return new StatSeries(false, Array.Empty<(DateTime, double)>(), -999, "no response");

        var code = 0;
        var message = "";
        if (raw.Value.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
            message = m.GetString() ?? "";
        if (!raw.Value.TryGetProperty("code", out var c) ||
            c.ValueKind != JsonValueKind.Number || (code = c.GetInt32()) != 0)
            return new StatSeries(false, Array.Empty<(DateTime, double)>(), code, message);

        if (!raw.Value.TryGetProperty("result", out var r) || r.ValueKind != JsonValueKind.Array)
            return new StatSeries(true, Array.Empty<(DateTime, double)>());

        var items = new List<(DateTime Time, double Value)>();
        foreach (var item in r.EnumerateArray())
        {
            if (!item.TryGetProperty("time", out var t) || t.ValueKind != JsonValueKind.Number) continue;
            var text = item.TryGetProperty("value", out var v) ? v.ToString() : null;
            if (ParseStatNumber(text) is not { } number) continue;
            items.Add((DateTimeOffset.FromUnixTimeSeconds(t.GetInt64()).ToLocalTime().DateTime, number));
        }
        return new StatSeries(true, items);
    }

    /// <summary>统计值形如 "[22638]" / "22638" / "[51.8,56.9]"（多值取第一个）。</summary>
    private static double? ParseStatNumber(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var s = text.Trim().TrimStart('[').TrimEnd(']');
        var first = s.Split(',')[0].Trim().Trim('"');
        return double.TryParse(first, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : null;
    }


    // ===== 米家「灯光聚合 / 标为灯」与设备名称 / 图标写回 =====

    private static bool IsCodeOk(JsonElement raw) =>
        raw.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number && c.GetInt32() == 0;

    /// <summary>把响应里所有带 did + model 的设备 did 收成集合（removable / alter / aggregation 通用）。</summary>
    private static HashSet<string> CollectDeviceDids(JsonElement raw)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        void Walk(JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.Object)
            {
                if (el.TryGetProperty("did", out var de) && de.ValueKind == JsonValueKind.String &&
                    el.TryGetProperty("model", out _))
                {
                    var did = de.GetString();
                    if (!string.IsNullOrEmpty(did)) set.Add(did);
                }
                foreach (var p in el.EnumerateObject()) Walk(p.Value);
            }
            else if (el.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in el.EnumerateArray()) Walk(item);
            }
        }
        Walk(raw);
        return set;
    }

    private async Task<HashSet<string>?> FetchLightModuleDevicesAsync(long homeId, long ownerId)
    {
        // removable = 当前已纳入灯光聚合的设备（灯 + 标为灯的开关/插座）；
        // 服务端会把多键开关归并成父 did，具体标了哪几路要结合 alter 列表反推。
        var rem = await RequestRawAsync("/smh/get_module_removable_devices", new
        {
            home_id = homeId,
            owner_id = ownerId,
            module = "light"
        });
        if (IsCodeOk(rem)) return CollectDeviceDids(rem);

        var agg = await RequestRawAsync("/smh/get_home_data_aggregation", new
        {
            home_id = homeId,
            owner_id = ownerId,
            modules = new[] { "light" }
        });
        return IsCodeOk(agg) ? CollectDeviceDids(agg) : null;
    }

    private async Task<HashSet<string>?> FetchLightModuleAlterAsync(long homeId, long ownerId)
    {
        // alter = 还能加入灯光聚合的候选设备（含多键开关每一路的 .sN did）；
        // 已标的 did 会从这里消失，所以「已标 = 候选全集 - alter」。
        var alter = await RequestRawAsync("/smh/get_module_alter_devices", new
        {
            home_id = homeId,
            owner_id = ownerId,
            module = "light"
        });
        return IsCodeOk(alter) ? CollectDeviceDids(alter) : null;
    }

    /// <summary>
    /// 读米家「灯光设备管理（标为灯）」的当前状态：<c>Removable</c> 是已纳入的设备，
    /// <c>Alter</c> 是还没纳入的候选。任一接口失败返回 null（调用方保留本地标注，不覆盖）。
    /// </summary>
    public async Task<LightModuleState?> GetLightModuleStateAsync(MijiaHome home)
    {
        if (!long.TryParse(home.Id, out var homeId) || homeId <= 0) return null;
        if (home.Uid <= 0) return null;
        try
        {
            var removable = await FetchLightModuleDevicesAsync(homeId, home.Uid).ConfigureAwait(false);
            if (removable is null) return null;
            var alter = await FetchLightModuleAlterAsync(homeId, home.Uid).ConfigureAwait(false);
            if (alter is null) return null;
            return new LightModuleState(removable, alter);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 写回米家「标为灯」：<paramref name="addDids"/> 加入灯光聚合，<paramref name="delDids"/> 移出。
    /// 多键开关单路用 <c>父did.sN</c>；整机（单键开关 / 插座 / 通断器）用设备 did。
    /// </summary>
    public async Task<bool> SetLightModuleDevicesAsync(MijiaHome home, IEnumerable<string> addDids,
        IEnumerable<string> delDids)
    {
        if (!long.TryParse(home.Id, out var homeId) || homeId <= 0 || home.Uid <= 0) return false;
        var add = addDids.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.Ordinal).ToArray();
        var del = delDids.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.Ordinal).ToArray();
        if (add.Length == 0 && del.Length == 0) return true;
        try
        {
            var r = await RequestRawAsync("/smh/set_module_devices", new Dictionary<string, object>
            {
                ["home_id"] = homeId,
                ["owner_id"] = home.Uid,
                ["module_name"] = "light",
                ["add_dids"] = add,
                ["del_dids"] = del
            }).ConfigureAwait(false);
            return IsCodeOk(r);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>改米家设备 / 子键名（多键开关单路传 <c>父did.sN</c>）。</summary>
    public async Task<bool> RenameDeviceAsync(string did, string newName)
    {
        if (string.IsNullOrWhiteSpace(did) || string.IsNullOrWhiteSpace(newName)) return false;
        try
        {
            var r = await RequestRawAsync("/device/rename", new Dictionary<string, object>
            {
                ["app_version"] = 1,
                ["newName"] = newName,
                ["did"] = did,
                ["isGroup"] = false
            }).ConfigureAwait(false);
            return IsCodeOk(r);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 改米家设备 / 子键的更换图标（class_id 即内置图标目录 id）；
    /// <paramref name="builtinId"/> 传 null 或 0 表示恢复米家默认图标。
    /// </summary>
    public async Task<bool> SetDeviceIconAsync(string did, uint? builtinId)
    {
        if (string.IsNullOrWhiteSpace(did)) return false;
        try
        {
            Dictionary<string, object> body = builtinId is uint id && id > 0
                ? new() { ["did"] = did, ["type"] = "update", ["class_id"] = id }
                : new() { ["did"] = did, ["type"] = "delete" };
            var r = await RequestRawAsync("/v2/device/set_sub_class", body).ConfigureAwait(false);
            return IsCodeOk(r);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 释放底层 HttpClient 与其连接池。每次登录/重登都会新建一个 MijiaClient，
    /// 不复用也不释放就会把旧会话的 socket 与 handler 一直挂在进程里；退出登录、
    /// 切换账号时务必 Dispose，否则常驻内存随登录次数线性增长。
    /// </summary>
    public void Dispose()
    {
        try { _http.Dispose(); } catch { }
    }
}

/// <summary>数据统计接口的一次返回：<c>Ok</c> 表示云端认这个 key（哪怕是空结果）；<c>Items</c> 是「时间 → 值」。
/// 失败时 <c>Code</c>/<c>Message</c> 带上云端原始错误，便于区分「key 不对」和「接口不可用」。</summary>
public sealed record StatSeries(bool Ok, IReadOnlyList<(DateTime Time, double Value)> Items,
    int Code = 0, string Message = "");

/// <summary>米家灯光聚合（标为灯）的当前状态：Removable = 已纳入，Alter = 尚未纳入的候选 did。</summary>
public sealed record LightModuleState(HashSet<string> Removable, HashSet<string> Alter);

/// <summary>
/// 云端按条目回负 code：设备/规格层面没收下这条动作。带上原始 code，
/// 调用方按 code 分辨「参数值不被这台设备接受」还是「根本没执行」，不要靠匹配错误文案。
/// 常见：-704220025 参数个数不匹配、-704220035 参数错误、-704220043 值错误。
/// </summary>
public sealed class DeviceActionRejectedException : Exception
{
    public int Code { get; }
    public int Siid { get; }
    public int Aiid { get; }

    public DeviceActionRejectedException(string message, int code, int siid, int aiid) : base(message)
    {
        Code = code;
        Siid = siid;
        Aiid = aiid;
    }

    /// <summary>是不是「第二个入参（静默标志）这台设备不认」：值错误 / 参数错误。</summary>
    public bool IsParamValueRejected => Code is -704220043 or -704220035;
}

