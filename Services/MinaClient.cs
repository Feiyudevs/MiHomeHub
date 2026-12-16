// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.Services;

/// <summary>
/// 小爱音箱正在播放的曲目基础信息（不含歌词）。
/// Status: 1 播放中 / 2 暂停 / 0、3 空闲或停止。
/// </summary>
public sealed record MinaPlayStatus(
    int Status,
    int Volume,
    string Title,
    string Artist,
    string Album,
    string CoverUrl,
    long DurationMs,
    long PositionMs,
    string AudioId,
    string CpOrigin)
{
    public bool HasTrack => !string.IsNullOrWhiteSpace(Title);

    /// <summary>设备端当前播放队列里的 audio_id（通常只包含云端一次下发的 20 首窗口）。</summary>
    public IReadOnlyList<string> TrackIds { get; init; } = Array.Empty<string>();

    /// <summary>回包里带没带 volume：播放器固件有不下发音量的情况，缺省时不能当成 0 去覆盖界面。</summary>
    public bool HasVolume { get; init; }
}

internal sealed class MinaToken
{
    public string UserId { get; set; } = "";
    public string ServiceToken { get; set; } = "";
    public long ExpireTime { get; set; }
}

/// <summary>Mina device_list 里的一台设备：ubus 用的 deviceID，以及是否走 AIVS 3.0 曲目接口。</summary>
internal sealed record MinaDeviceRef(string DeviceId, bool IsAivs3);

/// <summary>music/song_info 或 aivs3/audio/info 回传的曲目基础信息。</summary>
internal sealed record MinaSongInfo(
    string Title,
    string Artist,
    string Album,
    string CoverUrl,
    long DurationMs,
    string CpOrigin)
{
    public string AudioId { get; init; } = "";
}

/// <summary>
/// 小爱（MiNA）云端只读客户端：用米家登录态里的 passToken 换 micoapi 服务令牌，
/// 再通过 player_get_play_status 读取正在播放的曲目基础信息。
///
/// 这是私有接口，不是官方文档能力：
/// - 只读：不碰播放控制，控制仍走米家 MIoT；
/// - 令牌缓存 7 天，401 时用 passToken 重新换；
/// - 设备映射用 Mina device_list 的 miotDID，和米家 did 对齐；
/// - 轮询节流交给调用方，这里只做单次请求与容错。
/// </summary>
public sealed class MinaClient : IDisposable
{
    private const string BaseUrl = "https://api2.mina.mi.com";
    private const string ServiceLoginUrl =
        "https://account.xiaomi.com/pass/serviceLogin?_json=true&sid=micoapi&_locale=zh_CN";
    private static readonly TimeSpan TokenTtl = TimeSpan.FromDays(7);
    private static readonly TimeSpan DeviceTtl = TimeSpan.FromMinutes(10);
    private static readonly string TokenPath = Path.Combine(AppPaths.DataDir, "mina.json");

    private readonly MijiaAuth _auth;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private MinaToken? _token;
    private Dictionary<string, MinaDeviceRef> _deviceIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MinaSongInfo> _songCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _songMissAt = new(StringComparer.Ordinal);
    private long _devicesAt;
    private bool _disposed;

    /// <summary>最近一次失败原因；成功时不清空，便于调用方日志排查。</summary>
    public string? LastError { get; private set; }

    /// <summary>最近一次 ubus 回包里的 info 原文，仅供 --media-probe 诊断无曲目场景。</summary>
    public string? LastRawInfo { get; private set; }

    /// <summary>最近一次 song_info / aivs3/audio/info 的原始回包，仅供探针核对曲目字段。</summary>
    public string? LastRawSongInfo { get; private set; }

    public MinaClient(MijiaAuth auth)
    {
        _auth = auth;
        _http = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            UseCookies = false
        })
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
        _token = LoadToken();
    }

    /// <summary>
    /// 读一台音箱的播放状态与曲目基础信息。did 用米家的 did（与 Mina 的 miotDID 相同）。
    /// 拿不到（未登录 / 设备不在 Mina / 网络失败 / 接口变更）返回 null，由调用方回落 MIoT 状态。
    /// </summary>
    public async Task<MinaPlayStatus?> GetPlayStatusAsync(string miotDid, CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(miotDid)) return null;

        await _gate.WaitAsync(ct);
        try
        {
            LastRawInfo = null;
            if (!await EnsureDevicesAsync(false, ct)) return null;

            var device = _deviceIds.GetValueOrDefault(miotDid);
            if (device is null)
            {
                if (!await EnsureDevicesAsync(true, ct)) return null;
                device = _deviceIds.GetValueOrDefault(miotDid);
            }
            if (device is null)
            {
                LastError = $"小爱设备列表里没有这台音箱（did={miotDid}）";
                return null;
            }

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var token = await EnsureTokenAsync(ct);
                if (string.IsNullOrEmpty(token)) return null;

                var form = new Dictionary<string, string>
                {
                    ["deviceId"] = device.DeviceId,
                    ["message"] = "{}",
                    ["method"] = "player_get_play_status",
                    ["path"] = "mediaplayer"
                };
                var (status, body) = await PostFormAsync($"{BaseUrl}/remote/ubus", form,
                    $"userId={_auth.Auth.UserId};serviceToken={token};", ct);

                if (status == (int)HttpStatusCode.Unauthorized && attempt == 0)
                {
                    InvalidateToken();
                    continue;
                }
                if (status != (int)HttpStatusCode.OK)
                {
                    LastError = $"player_get_play_status HTTP {status}";
                    return null;
                }

                var parsed = ParseUbusBody(body);
                if (parsed is null) return null;
                return await EnrichWithSongInfoAsync(parsed, device, ct);
            }
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LastError = $"{ex.GetType().Name}: {ex.Message}";
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>诊断用：读取音箱当前播放队列（player_get_latest_playlist）与播放上下文（player_get_context）的原始回包。</summary>
    internal async Task<string?> GetUbusInfoRawAsync(string miotDid, string method, string message = "{}", string path = "mediaplayer")
    {
        if (_disposed || string.IsNullOrWhiteSpace(miotDid)) return null;
        await _gate.WaitAsync();
        try
        {
            if (!await EnsureDevicesAsync(false, default)) return null;
            var device = _deviceIds.GetValueOrDefault(miotDid);
            if (device is null) return null;

            var token = await EnsureTokenAsync(default);
            if (string.IsNullOrEmpty(token)) return null;

            var form = new Dictionary<string, string>
            {
                ["deviceId"] = device.DeviceId,
                ["message"] = message,
                ["method"] = method,
                ["path"] = path
            };
            var (httpStatus, body) = await PostFormAsync($"{BaseUrl}/remote/ubus", form,
                $"userId={_auth.Auth.UserId};serviceToken={token};", default);
            if (httpStatus != (int)HttpStatusCode.OK)
            {
                LastError = $"{method} HTTP {httpStatus}";
                return null;
            }
            return body;
        }
        catch (Exception ex)
        {
            LastError = $"{method} 失败：{ex.Message}";
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private MinaPlayStatus? ParseUbusBody(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            var outerCode = Int(root, "code", 0);
            if (outerCode != 0)
            {
                LastError = $"ubus 外层 code={outerCode} {Str(root, "message")}";
                return null;
            }

            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                LastError = "ubus 没有返回 data";
                return null;
            }

            var innerCode = Int(data, "code", 0);
            if (innerCode != 0)
            {
                LastError = $"ubus 内层 code={innerCode} {Str(data, "message")}";
                return null;
            }

            if (!data.TryGetProperty("info", out var infoEl)) return null;
            LastRawInfo = infoEl.ValueKind == JsonValueKind.String
                ? infoEl.GetString()
                : infoEl.GetRawText();

            JsonDocument? infoDoc = null;
            try
            {
                JsonElement info = infoEl;
                if (infoEl.ValueKind == JsonValueKind.String)
                {
                    infoDoc = JsonDocument.Parse(infoEl.GetString() ?? "{}");
                    info = infoDoc.RootElement;
                }
                if (info.ValueKind != JsonValueKind.Object) return null;

                var status = Int(info, "status", 0);
                var hasVolume = info.TryGetProperty("volume", out _);
                var volume = Int(info, "volume", 0);
                var trackIds = StrList(info, "track_list");
                var detail = info.TryGetProperty("play_song_detail", out var ps) && ps.ValueKind == JsonValueKind.Object
                    ? ps
                    : default;

                if (detail.ValueKind != JsonValueKind.Object)
                {
                    return new MinaPlayStatus(status, volume, "", "", "", "", 0, 0, "", "")
                    {
                        TrackIds = trackIds,
                        HasVolume = hasVolume
                    };
                }

                return new MinaPlayStatus(
                    status,
                    volume,
                    Str(detail, "title"),
                    Str(detail, "artist"),
                    Str(detail, "album"),
                    Str(detail, "cover"),
                    Long(detail, "duration"),
                    Long(detail, "position"),
                    Str(detail, "audio_id"),
                    Str(detail, "cp_origin"))
                {
                    TrackIds = trackIds,
                    HasVolume = hasVolume
                };
            }
            finally
            {
                infoDoc?.Dispose();
            }
        }
        catch (Exception ex)
        {
            LastError = $"解析 ubus 回包失败：{ex.Message}";
            return null;
        }
    }

    /// <summary>小爱播放器直接播一个音频流（mp3 / aac 等），不经过 MIoT。</summary>
    public Task<bool> PlayUrlAsync(string miotDid, string url, int type = 2, string media = "app_android", CancellationToken ct = default)
        => SendPlayerMessageAsync(miotDid, "player_play_url", new { url, type, media }, ct);

    /// <summary>部分机型（X6A / L06 等）的 player_play_url 只回成功但不换曲，必须用 player_play_music 的结构化音频项。</summary>
    public Task<bool> PlayMusicUrlAsync(string miotDid, string url, int type = 2, string audioId = "1582971365183456177",
        string cpId = "355454500", CancellationToken ct = default)
    {
        var music = new
        {
            payload = new
            {
                audio_type = type == 1 ? "MUSIC" : "",
                audio_items = new[]
                {
                    new
                    {
                        item_id = new
                        {
                            audio_id = audioId,
                            cp = new { album_id = "-1", episode_index = 0, id = cpId, name = "xiaowei" }
                        },
                        stream = new { url }
                    }
                },
                list_params = new { listId = "-1", loadmore_offset = 0, origin = "xiaowei", type = "MUSIC" }
            },
            play_behavior = "REPLACE_ALL"
        };
        return SendPlayerMessageAsync(miotDid, "player_play_music",
            new { startaudioid = audioId, music = JsonSerializer.Serialize(music) }, ct);
    }

    private async Task<bool> SendPlayerMessageAsync(string miotDid, string method, object message, CancellationToken ct)
    {
        if (_disposed || string.IsNullOrWhiteSpace(miotDid)) return false;

        await _gate.WaitAsync(ct);
        try
        {
            LastRawInfo = null;
            if (!await EnsureDevicesAsync(false, ct)) return false;
            var device = _deviceIds.GetValueOrDefault(miotDid);
            if (device is null)
            {
                if (!await EnsureDevicesAsync(true, ct)) return false;
                device = _deviceIds.GetValueOrDefault(miotDid);
            }
            if (device is null)
            {
                LastError = $"小爱设备列表里没有这台音箱（did={miotDid}）";
                return false;
            }

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var token = await EnsureTokenAsync(ct);
                if (string.IsNullOrEmpty(token)) return false;

                var form = new Dictionary<string, string>
                {
                    ["deviceId"] = device.DeviceId,
                    ["message"] = JsonSerializer.Serialize(message),
                    ["method"] = method,
                    ["path"] = "mediaplayer"
                };
                var (httpStatus, body) = await PostFormAsync($"{BaseUrl}/remote/ubus", form,
                    $"userId={_auth.Auth.UserId};serviceToken={token};", ct);

                if (httpStatus == (int)HttpStatusCode.Unauthorized && attempt == 0)
                {
                    InvalidateToken();
                    continue;
                }
                if (httpStatus != (int)HttpStatusCode.OK)
                {
                    LastError = $"{method} HTTP {httpStatus}";
                    return false;
                }

                try
                {
                    using var doc = JsonDocument.Parse(body);
                    var code = Int(doc.RootElement, "code", -1);
                    if (code == 0) return true;
                    LastError = $"{method} code={code} {body}";
                    return false;
                }
                catch
                {
                    LastError = $"{method} 回包解析失败：{body}";
                    return false;
                }
            }
            return false;
        }
        catch (Exception ex)
        {
            LastError = $"{method} 失败：{ex.Message}";
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 小爱播放器音量（0–100）：走 mediaplayer 的 player_set_volume。
    /// 部分音箱的 MIoT volume 属性会被固件拒绝（-704090001），这条 ubus 通道仍能生效。
    /// </summary>
    public async Task<bool> SetVolumeAsync(string miotDid, int volume, CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(miotDid)) return false;
        volume = Math.Clamp(volume, 0, 100);

        await _gate.WaitAsync(ct);
        try
        {
            LastRawInfo = null;
            if (!await EnsureDevicesAsync(false, ct)) return false;

            var device = _deviceIds.GetValueOrDefault(miotDid);
            if (device is null)
            {
                if (!await EnsureDevicesAsync(true, ct)) return false;
                device = _deviceIds.GetValueOrDefault(miotDid);
            }
            if (device is null)
            {
                LastError = $"小爱设备列表里没有这台音箱（did={miotDid}）";
                return false;
            }

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var token = await EnsureTokenAsync(ct);
                if (string.IsNullOrEmpty(token)) return false;

                var message = JsonSerializer.Serialize(new { volume });
                var form = new Dictionary<string, string>
                {
                    ["deviceId"] = device.DeviceId,
                    ["message"] = message,
                    ["method"] = "player_set_volume",
                    ["path"] = "mediaplayer"
                };
                var (httpStatus, body) = await PostFormAsync($"{BaseUrl}/remote/ubus", form,
                    $"userId={_auth.Auth.UserId};serviceToken={token};", ct);

                if (httpStatus == (int)HttpStatusCode.Unauthorized && attempt == 0)
                {
                    InvalidateToken();
                    continue;
                }
                if (httpStatus != (int)HttpStatusCode.OK)
                {
                    LastError = $"player_set_volume HTTP {httpStatus}";
                    return false;
                }

                try
                {
                    using var doc = JsonDocument.Parse(body);
                    var code = Int(doc.RootElement, "code", -1);
                    if (code == 0) return true;
                    LastError = $"player_set_volume code={code} {body}";
                    return false;
                }
                catch
                {
                    LastError = $"player_set_volume 回包解析失败：{body}";
                    return false;
                }
            }
            return false;
        }
        catch (Exception ex)
        {
            LastError = $"player_set_volume 失败：{ex.Message}";
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>诊断用：直接向小爱播放器下发 play / pause（部分老机型 MIoT 没暴露播放动作）。</summary>
    internal async Task<bool> PlayOperationAsync(string miotDid, string action = "play", string media = "app_android")
    {
        if (_disposed || string.IsNullOrWhiteSpace(miotDid)) return false;
        await _gate.WaitAsync();
        try
        {
            if (!await EnsureDevicesAsync(false, default)) return false;
            var device = _deviceIds.GetValueOrDefault(miotDid);
            if (device is null) return false;

            var token = await EnsureTokenAsync(default);
            if (string.IsNullOrEmpty(token)) return false;

            var form = new Dictionary<string, string>
            {
                ["deviceId"] = device.DeviceId,
                ["message"] = JsonSerializer.Serialize(new { action, media }),
                ["method"] = "player_play_operation",
                ["path"] = "mediaplayer"
            };
            var (httpStatus, body) = await PostFormAsync($"{BaseUrl}/remote/ubus", form,
                $"userId={_auth.Auth.UserId};serviceToken={token};", default);
            if (httpStatus != (int)HttpStatusCode.OK)
            {
                LastError = $"player_play_operation HTTP {httpStatus}";
                return false;
            }
            using var doc = JsonDocument.Parse(body);
            var code = Int(doc.RootElement, "code", -1);
            if (code == 0) return true;
            LastError = $"player_play_operation code={code} {body}";
            return false;
        }
        catch (Exception ex)
        {
            LastError = $"player_play_operation 失败：{ex.Message}";
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 选播队列里的某一首：调用小爱隐藏的 player_play_index，index 从 0 开始，对应 track_list。
    /// 只对带 track_list 的云端曲目有效；老机型 / 本地音源可能返回成功但不动。
    /// </summary>
    internal async Task<bool> PlayIndexAsync(string miotDid, int index, string media = "app_android", CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(miotDid) || index < 0) return false;

        await _gate.WaitAsync(ct);
        try
        {
            LastRawInfo = null;
            if (!await EnsureDevicesAsync(false, ct)) return false;

            var device = _deviceIds.GetValueOrDefault(miotDid);
            if (device is null)
            {
                if (!await EnsureDevicesAsync(true, ct)) return false;
                device = _deviceIds.GetValueOrDefault(miotDid);
            }
            if (device is null)
            {
                LastError = $"小爱设备列表里没有这台音箱（did={miotDid}）";
                return false;
            }

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var token = await EnsureTokenAsync(ct);
                if (string.IsNullOrEmpty(token)) return false;

                var message = JsonSerializer.Serialize(new { index });
                var form = new Dictionary<string, string>
                {
                    ["deviceId"] = device.DeviceId,
                    ["message"] = message,
                    ["method"] = "player_play_index",
                    ["path"] = "mediaplayer"
                };
                var (httpStatus, body) = await PostFormAsync($"{BaseUrl}/remote/ubus", form,
                    $"userId={_auth.Auth.UserId};serviceToken={token};", ct);

                if (httpStatus == (int)HttpStatusCode.Unauthorized && attempt == 0)
                {
                    InvalidateToken();
                    continue;
                }
                if (httpStatus != (int)HttpStatusCode.OK)
                {
                    LastError = $"player_play_index HTTP {httpStatus}";
                    return false;
                }

                try
                {
                    using var doc = JsonDocument.Parse(body);
                    var code = Int(doc.RootElement, "code", -1);
                    if (code == 0) return true;
                    LastError = $"player_play_index code={code} {body}";
                    return false;
                }
                catch
                {
                    LastError = $"player_play_index 回包解析失败：{body}";
                    return false;
                }
            }
            return false;
        }
        catch (Exception ex)
        {
            LastError = $"player_play_index 失败：{ex.Message}";
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 拖动进度：调用小爱隐藏的 player_set_positon（接口名原样，少一个 i），单位毫秒。
    /// 暂停状态也能改位置；成功后下一次 player_get_play_status 会回读新位置。
    /// </summary>
    public async Task<bool> SetPositionAsync(string miotDid, long positionMs, string media = "app_android", CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(miotDid) || positionMs < 0) return false;

        await _gate.WaitAsync(ct);
        try
        {
            LastRawInfo = null;
            if (!await EnsureDevicesAsync(false, ct)) return false;

            var device = _deviceIds.GetValueOrDefault(miotDid);
            if (device is null)
            {
                if (!await EnsureDevicesAsync(true, ct)) return false;
                device = _deviceIds.GetValueOrDefault(miotDid);
            }
            if (device is null)
            {
                LastError = $"小爱设备列表里没有这台音箱（did={miotDid}）";
                return false;
            }

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var token = await EnsureTokenAsync(ct);
                if (string.IsNullOrEmpty(token)) return false;

                var message = JsonSerializer.Serialize(new
                {
                    position = positionMs,
                    media
                });
                var form = new Dictionary<string, string>
                {
                    ["deviceId"] = device.DeviceId,
                    ["message"] = message,
                    ["method"] = "player_set_positon",
                    ["path"] = "mediaplayer"
                };
                var (httpStatus, body) = await PostFormAsync($"{BaseUrl}/remote/ubus", form,
                    $"userId={_auth.Auth.UserId};serviceToken={token};", ct);

                if (httpStatus == (int)HttpStatusCode.Unauthorized && attempt == 0)
                {
                    InvalidateToken();
                    continue;
                }
                if (httpStatus != (int)HttpStatusCode.OK)
                {
                    LastError = $"player_set_positon HTTP {httpStatus}";
                    return false;
                }

                try
                {
                    using var doc = JsonDocument.Parse(body);
                    var code = Int(doc.RootElement, "code", -1);
                    if (code == 0) return true;
                    LastError = $"player_set_positon code={code} {body}";
                    return false;
                }
                catch
                {
                    LastError = $"player_set_positon 回包解析失败：{body}";
                    return false;
                }
            }
            return false;
        }
        catch (Exception ex)
        {
            LastError = $"player_set_positon 失败：{ex.Message}";
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    // ===== 曲目详情补全 =====

    /// <summary>
    /// 老机型（L15A / LX06 等）的 player_get_play_status 只回 audio_id、position、duration，
    /// 不回 title / artist / album。用 audio_id 再查一次 song_info（AIVS 3.0 机型走 aivs3/audio/info）。
    /// 查不到就保留原状态，由界面回落“正在播放，但没有回传曲目信息”。
    /// </summary>
    private async Task<MinaPlayStatus> EnrichWithSongInfoAsync(
        MinaPlayStatus status, MinaDeviceRef device, CancellationToken ct)
    {
        if (status.HasTrack || string.IsNullOrWhiteSpace(status.AudioId)) return status;
        if (status.Status is 0 or 3) return status;

        var song = await GetSongInfoAsync(device, status.AudioId, ct);
        if (song is null || string.IsNullOrWhiteSpace(song.Title)) return status;

        return status with
        {
            Title = song.Title,
            Artist = song.Artist,
            Album = song.Album,
            CoverUrl = song.CoverUrl,
            DurationMs = song.DurationMs > 0 ? song.DurationMs : status.DurationMs,
            CpOrigin = song.CpOrigin
        };
    }

    /// <summary>
    /// 批量反查播放队列：把 track_list 里的 audio_id 一次发给 song_info（AIVS 3.0 走 aivs3/audio/info），
    /// 返回 audio_id → 基础信息。按 20 个一批发，避免单次表单过长；失败项负缓存 20 秒。
    /// </summary>
    internal async Task<Dictionary<string, MinaSongInfo>> GetSongInfosAsync(
        string miotDid, IReadOnlyList<string> audioIds, CancellationToken ct = default)
    {
        var result = new Dictionary<string, MinaSongInfo>(StringComparer.Ordinal);
        if (_disposed || string.IsNullOrWhiteSpace(miotDid) || audioIds.Count == 0) return result;

        await _gate.WaitAsync(ct);
        try
        {
            if (!await EnsureDevicesAsync(false, ct)) return result;
            var device = _deviceIds.GetValueOrDefault(miotDid);
            if (device is null && !await EnsureDevicesAsync(true, ct)) return result;
            device = _deviceIds.GetValueOrDefault(miotDid);
            if (device is null) return result;

            var requested = audioIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (requested.Count == 0) return result;

            var now = Environment.TickCount64;
            var missing = new List<string>();
            foreach (var id in requested)
            {
                var key = device.DeviceId + "|" + id;
                if (_songCache.TryGetValue(key, out var cached))
                {
                    result[id] = cached;
                    continue;
                }
                if (_songMissAt.TryGetValue(key, out var missAt)
                    && now - missAt < TimeSpan.FromSeconds(20).TotalMilliseconds)
                {
                    continue;
                }
                missing.Add(id);
            }
            if (missing.Count == 0) return result;

            var path = device.IsAivs3 ? "/aivs3/audio/info" : "/music/song_info";
            var field = device.IsAivs3 ? "audioIdList" : "songIdList";
            var stillMissing = new List<string>(missing);

            for (var attempt = 0; attempt < 2 && stillMissing.Count > 0; attempt++)
            {
                var token = await EnsureTokenAsync(ct);
                if (string.IsNullOrEmpty(token)) break;

                var unauthorized = false;
                for (var offset = 0; offset < stillMissing.Count; offset += 20)
                {
                    var chunk = stillMissing.Skip(offset).Take(20).ToList();
                    var form = new Dictionary<string, string>
                    {
                        [field] = JsonSerializer.Serialize(chunk)
                    };
                    var (httpStatus, body) = await PostFormAsync($"{BaseUrl}{path}", form,
                        $"userId={_auth.Auth.UserId};serviceToken={token};", ct);

                    LastRawSongInfo = body;

                    if (httpStatus == (int)HttpStatusCode.Unauthorized)
                    {
                        unauthorized = true;
                        break;
                    }
                    if (httpStatus != (int)HttpStatusCode.OK)
                    {
                        LastError = $"song_info 批量 HTTP {httpStatus} ({path})";
                        break;
                    }

                    foreach (var song in ParseSongInfoItems(body))
                    {
                        if (string.IsNullOrEmpty(song.AudioId)) continue;
                        var key = device.DeviceId + "|" + song.AudioId;
                        if (_songCache.Count >= 256) _songCache.Clear();
                        _songCache[key] = song;
                        _songMissAt.Remove(key);
                        if (requested.Contains(song.AudioId, StringComparer.Ordinal))
                            result[song.AudioId] = song;
                    }
                }

                if (unauthorized && attempt == 0)
                {
                    InvalidateToken();
                    continue;
                }
                break;
            }

            foreach (var id in requested)
            {
                if (result.ContainsKey(id)) continue;
                var key = device.DeviceId + "|" + id;
                if (_songMissAt.Count >= 256) _songMissAt.Clear();
                _songMissAt[key] = Environment.TickCount64;
            }
            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LastError = $"song_info 批量失败：{ex.Message}";
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<MinaSongInfo?> GetSongInfoAsync(
        MinaDeviceRef device, string audioId, CancellationToken ct)
    {
        var key = device.DeviceId + "|" + audioId;
        if (_songCache.TryGetValue(key, out var cached)) return cached;

        var now = Environment.TickCount64;
        if (_songMissAt.TryGetValue(key, out var missAt)
            && now - missAt < TimeSpan.FromSeconds(20).TotalMilliseconds)
        {
            return null;
        }

        var path = device.IsAivs3 ? "/aivs3/audio/info" : "/music/song_info";
        var field = device.IsAivs3 ? "audioIdList" : "songIdList";

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await EnsureTokenAsync(ct);
            if (string.IsNullOrEmpty(token)) return null;

            var form = new Dictionary<string, string>
            {
                [field] = JsonSerializer.Serialize(new[] { audioId })
            };
            var (httpStatus, body) = await PostFormAsync($"{BaseUrl}{path}", form,
                $"userId={_auth.Auth.UserId};serviceToken={token};", ct);

            if (httpStatus == (int)HttpStatusCode.Unauthorized && attempt == 0)
            {
                InvalidateToken();
                continue;
            }
            if (httpStatus != (int)HttpStatusCode.OK)
            {
                LastError = $"song_info HTTP {httpStatus} ({path})";
                break;
            }

            var song = ParseSongInfoBody(body, audioId);
            if (song is not null)
            {
                if (_songCache.Count >= 64) _songCache.Clear();
                _songCache[key] = song;
                _songMissAt.Remove(key);
                return song;
            }
            break;
        }

        if (_songMissAt.Count >= 64) _songMissAt.Clear();
        _songMissAt[key] = Environment.TickCount64;
        return null;
    }

    private static MinaSongInfo? ParseSongInfoBody(string body, string requestedAudioId)
    {
        foreach (var song in ParseSongInfoItems(body))
        {
            if (string.IsNullOrEmpty(song.AudioId) || song.AudioId == requestedAudioId)
                return song;
        }
        return null;
    }

    private static List<MinaSongInfo> ParseSongInfoItems(string body)
    {
        var result = new List<MinaSongInfo>();
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (Int(root, "code", 0) != 0) return result;

            JsonElement list = default;
            if (root.TryGetProperty("data", out var data))
            {
                if (data.ValueKind == JsonValueKind.Array)
                {
                    list = data;
                }
                else if (data.ValueKind == JsonValueKind.Object
                         && data.TryGetProperty("list", out var nested)
                         && nested.ValueKind == JsonValueKind.Array)
                {
                    list = nested;
                }
            }
            if (list.ValueKind != JsonValueKind.Array) return result;

            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;

                var id = Text(item, "audioId", "audio_id", "songId", "songID", "id", "global_id");
                var title = Text(item, "title", "name", "songName", "audioName", "audio_name");
                if (string.IsNullOrWhiteSpace(title)) continue;

                var artist = Text(item, "artist", "artistName", "artist_name");
                if (string.IsNullOrEmpty(artist) && item.TryGetProperty("artists", out var artists)
                    && artists.ValueKind == JsonValueKind.Array)
                {
                    artist = string.Join(" / ", artists.EnumerateArray()
                        .Where(a => a.ValueKind == JsonValueKind.String)
                        .Select(a => a.GetString())
                        .Where(a => !string.IsNullOrWhiteSpace(a)));
                }

                var album = Text(item, "album", "albumName", "album_name");
                var cover = Text(item, "cover", "coverUrl", "coverURL", "cover_url", "albumCover");
                if (cover.StartsWith("//", StringComparison.Ordinal)) cover = "https:" + cover;

                var duration = Long(item, "duration");
                if (duration <= 0) duration = Long(item, "duration_in_ms");
                if (duration > 0 && duration < 20000) duration *= 1000;

                result.Add(new MinaSongInfo(
                    title.Trim(),
                    artist.Trim(),
                    album.Trim(),
                    cover,
                    duration,
                    Text(item, "cp_origin", "cpOrigin"))
                {
                    AudioId = id
                });
            }
        }
        catch
        {
            // 解析失败按没有详情处理，界面回落 MIoT 状态
        }
        return result;
    }

    private static string Text(JsonElement el, params string[] names)
    {
        if (el.ValueKind != JsonValueKind.Object) return "";
        foreach (var name in names)
        {
            if (!el.TryGetProperty(name, out var v)) continue;
            switch (v.ValueKind)
            {
                case JsonValueKind.String:
                    var s = v.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) return s;
                    break;
                case JsonValueKind.Number:
                    return v.ToString();
                case JsonValueKind.Object:
                    if (v.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                        return n.GetString() ?? "";
                    break;
            }
        }
        return "";
    }

    // ===== 鉴权 =====

    private async Task<string?> EnsureTokenAsync(CancellationToken ct)
    {
        var auth = _auth.Auth;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        if (_token is { } cached
            && !string.IsNullOrEmpty(cached.ServiceToken)
            && string.Equals(cached.UserId, auth.UserId, StringComparison.Ordinal)
            && (cached.ExpireTime <= 0 || now < cached.ExpireTime))
        {
            return cached.ServiceToken;
        }

        if (string.IsNullOrEmpty(auth.PassToken) || string.IsNullOrEmpty(auth.UserId))
        {
            LastError = "登录态里没有 passToken，无法换小爱服务令牌";
            return null;
        }

        var cookie = PassportCookie(auth);
        var (status, body) = await GetAsync(ServiceLoginUrl, cookie, ct);
        if (status != (int)HttpStatusCode.OK)
        {
            LastError = $"serviceLogin HTTP {status}";
            return null;
        }

        var text = body.Replace("&&&START&&&", "");
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        var code = Int(root, "code", -1);
        if (code != 0)
        {
            LastError = $"serviceLogin code={code} {Str(root, "description")}";
            return null;
        }

        var ssecurity = Str(root, "ssecurity");
        var location = Str(root, "location");
        var nonce = Str(root, "nonce");
        if (string.IsNullOrEmpty(location))
        {
            LastError = "serviceLogin 没有返回 location";
            return null;
        }

        var stsUrl = location;
        if (!string.IsNullOrEmpty(ssecurity) && !string.IsNullOrEmpty(nonce))
        {
            var sign = Convert.ToBase64String(
                SHA1.HashData(Encoding.UTF8.GetBytes($"nonce={nonce}&{ssecurity}")));
            stsUrl += (stsUrl.Contains('?') ? "&" : "?") + "clientSign=" + Uri.EscapeDataString(sign);
        }

        var token = await FetchServiceTokenAsync(stsUrl, cookie, ct);
        if (string.IsNullOrEmpty(token))
        {
            LastError = "sts 没有下发 serviceToken";
            return null;
        }

        _token = new MinaToken
        {
            UserId = auth.UserId,
            ServiceToken = token,
            ExpireTime = DateTimeOffset.UtcNow.Add(TokenTtl).ToUnixTimeMilliseconds()
        };
        SaveToken(_token);
        return token;
    }

    /// <summary>
    /// 单独取 Set-Cookie 的 serviceToken：GetAsync 默认把响应头丢掉了，
    /// 这里保留原始响应，只读 Cookie，不读正文。
    /// </summary>
    private async Task<string?> FetchServiceTokenAsync(string url, string cookie, CancellationToken ct)
    {
        var current = url;
        for (var hop = 0; hop < 5; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, current);
            req.Headers.TryAddWithoutValidation("Cookie", cookie);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            using var resp = await _http.SendAsync(req, ct);

            if (resp.Headers.TryGetValues("Set-Cookie", out var values))
            {
                foreach (var value in values)
                {
                    var first = value.Split(';')[0];
                    var idx = first.IndexOf('=');
                    if (idx <= 0) continue;
                    if (first[..idx].Trim() == "serviceToken") return first[(idx + 1)..].Trim();
                }
            }

            if (resp.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect
                && resp.Headers.Location is { } location)
            {
                current = new Uri(new Uri(current), location).ToString();
                continue;
            }
            return null;
        }
        return null;
    }

    private string PassportCookie(Models.AuthData auth)
        => $"deviceId={auth.DeviceId};pass_o={auth.PassO};passToken={auth.PassToken};" +
           $"userId={auth.UserId};cUserId={auth.CUserId};uLocale=zh_CN;";

    private string UserAgent => string.IsNullOrWhiteSpace(_auth.Auth.UA)
        ? "MiHome/6.0.103"
        : _auth.Auth.UA;

    // ===== 设备列表 =====

    private async Task<bool> EnsureDevicesAsync(bool force, CancellationToken ct)
    {
        var now = Environment.TickCount64;
        if (!force && _deviceIds.Count > 0 && now - _devicesAt < DeviceTtl.TotalMilliseconds)
            return true;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await EnsureTokenAsync(ct);
            if (string.IsNullOrEmpty(token)) return false;

            var (status, body) = await GetAsync($"{BaseUrl}/admin/v2/device_list?master=0",
                $"userId={_auth.Auth.UserId};serviceToken={token};", ct);

            if (status == (int)HttpStatusCode.Unauthorized && attempt == 0)
            {
                InvalidateToken();
                continue;
            }
            if (status != (int)HttpStatusCode.OK)
            {
                LastError = $"device_list HTTP {status}";
                return false;
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var code = Int(root, "code", 0);
            if (code != 0)
            {
                LastError = $"device_list code={code} {Str(root, "message")}";
                return false;
            }

            var map = new Dictionary<string, MinaDeviceRef>(StringComparer.Ordinal);
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in data.EnumerateArray())
                {
                    var did = Str(item, "miotDID");
                    var id = Str(item, "deviceID");
                    if (string.IsNullOrEmpty(did) || string.IsNullOrEmpty(id)) continue;

                    var isAivs3 = item.TryGetProperty("capabilities", out var caps)
                                  && caps.ValueKind == JsonValueKind.Object
                                  && Int(caps, "ai_protocol_3_0", 0) != 0;
                    map[did] = new MinaDeviceRef(id, isAivs3);
                }
            }

            _deviceIds = map;
            _devicesAt = Environment.TickCount64;
            if (map.Count == 0) LastError = "device_list 没有返回可用的音箱映射";
            return true;
        }
        return false;
    }

    // ===== 令牌缓存 =====

    private MinaToken? LoadToken()
    {
        try
        {
            if (!File.Exists(TokenPath)) return null;
            var text = File.ReadAllText(TokenPath);
            var json = DpapiStore.IsProtected(text) ? DpapiStore.Unprotect(text) : text;
            if (json is null) return null;

            var token = JsonSerializer.Deserialize<MinaToken>(json);
            if (token is null || string.IsNullOrEmpty(token.ServiceToken)) return null;
            if (!string.Equals(token.UserId, _auth.Auth.UserId, StringComparison.Ordinal)) return null;
            if (token.ExpireTime > 0 &&
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= token.ExpireTime) return null;
            return token;
        }
        catch
        {
            return null;
        }
    }

    private static void SaveToken(MinaToken token)
    {
        // 临时登录（仅本次生效）：小爱令牌同样不落盘
        if (!MijiaAuth.PersistToDisk) return;
        try
        {
            var json = JsonSerializer.Serialize(token, new JsonSerializerOptions { WriteIndented = true });
            var protectedText = DpapiStore.Protect(json);
            if (string.IsNullOrEmpty(protectedText)) return;
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllText(TokenPath, protectedText);
        }
        catch
        {
            // 缓存失败不影响本次请求；下次重新换令牌即可
        }
    }

    private void InvalidateToken()
    {
        _token = null;
        try { File.Delete(TokenPath); } catch { }
    }

    /// <summary>退出登录 / 切换账号时清掉本机缓存的小爱令牌。</summary>
    public static void DeleteCache()
    {
        try { File.Delete(TokenPath); } catch { }
    }

    // ===== HTTP 辅助 =====

    private async Task<(int Status, string Body)> GetAsync(
        string url, string cookie, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Cookie", cookie);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        using var resp = await _http.SendAsync(req, ct);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync(ct));
    }

    private async Task<(int Status, string Body)> PostFormAsync(
        string url, Dictionary<string, string> form, string cookie, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(form)
        };
        req.Headers.TryAddWithoutValidation("Cookie", cookie);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        using var resp = await _http.SendAsync(req, ct);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync(ct));
    }

    private static string Str(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString() ?? "",
                JsonValueKind.Number => v.ToString(),
                _ => ""
            }
            : "";

    private static int Int(JsonElement el, string name, int fallback)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetInt32(out var i) => i,
            JsonValueKind.String when int.TryParse(v.GetString(), out var i) => i,
            _ => fallback
        };
    }

    private static List<string> StrList(JsonElement el, string name)
    {
        var result = new List<string>();
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v)
            || v.ValueKind != JsonValueKind.Array)
        {
            return result;
        }
        foreach (var item in v.EnumerateArray())
        {
            var s = item.ValueKind switch
            {
                JsonValueKind.String => item.GetString(),
                JsonValueKind.Number => item.ToString(),
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(s)) result.Add(s);
        }
        return result;
    }

    private static long Long(JsonElement el, string name)    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v)) return 0;
        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetInt64(out var i) => i,
            JsonValueKind.Number => (long)v.GetDouble(),
            JsonValueKind.String when long.TryParse(v.GetString(), out var i) => i,
            _ => 0
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _gate.Dispose(); } catch { }
        try { _http.Dispose(); } catch { }
    }
}
