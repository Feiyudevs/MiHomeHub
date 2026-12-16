// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>SD 卡上的一段录像（约 60 秒一段）。</summary>
public sealed record CameraSdFile(long Start, int Duration, bool Motion, bool Saved)
{
    public DateTime LocalStart => DateTimeOffset.FromUnixTimeSeconds(Start).LocalDateTime;
    public DateTime LocalEnd => LocalStart.AddSeconds(Duration);
}

/// <summary>SD 卡事件（人、车、哭声等），Start 是事件所在文件的起点或事件秒。</summary>
public sealed record CameraSdEvent(long Start, int Type);

public sealed class CameraSdDay
{
    public List<CameraSdFile> Files { get; init; } = new();
    public List<CameraSdEvent> Events { get; init; } = new();
    public string? EventsError { get; init; }
}

/// <summary>
/// 从内置 go2rtc 的 /api/xiaomi/sd 读 SD 卡索引。go2rtc 用摄像机已经握住的会话，
/// 没有会话时自己开一条短的；这里只负责 HTTP，不碰 P2P。
/// </summary>
public sealed class CameraSdClient : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };

    public async Task<CameraSdDay> GetDayAsync(
        string baseUrl, string streamName, DateTime day, CancellationToken ct = default)
    {
        try
        {
            return await ReadDayAsync(baseUrl, streamName, day, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && LooksLikeTimeout(ex.GetBaseException().Message))
        {
            // 索引挂在实时流那条会话上：这台摄像机在局域网里对直连握手一声不吭时
            // （新固件只认云端问到的端口），第一次必然是 i/o timeout，
            // 把这一路换到云端通道再读一次，别让用户在「读不出 SD 卡」上反复点刷新。
            if (!CameraGo2Rtc.TrySwitchToCloud(streamName)) throw;
            CameraOpenLog.Write($"SD 卡读不到 {streamName}，改走云端通道再读一次：{ex.GetBaseException().Message}");
            await Task.Delay(400, ct).ConfigureAwait(false);
            return await ReadDayAsync(baseUrl, streamName, day, ct).ConfigureAwait(false);
        }
    }

    private static bool LooksLikeTimeout(string message) =>
        message.Contains("i/o timeout", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("timeout", StringComparison.OrdinalIgnoreCase);

    private async Task<CameraSdDay> ReadDayAsync(
        string baseUrl, string streamName, DateTime day, CancellationToken ct)
    {
        var url = $"{baseUrl.TrimEnd('/')}/api/xiaomi/sd" +
                  $"?src={Uri.EscapeDataString(streamName)}&day={day:yyyyMMdd}";
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var text = body.Trim();
            if (text.Length > 220) text = text[..220];
            throw new HttpRequestException($"SD 卡读取失败 HTTP {(int)resp.StatusCode}：{text}");
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var result = new CameraSdDay();

        if (root.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in files.EnumerateArray())
            {
                var start = GetLong(f, "start");
                if (start <= 0) continue;
                var duration = (int)GetLong(f, "duration", 60);
                if (duration <= 0) duration = 60;
                result.Files.Add(new CameraSdFile(
                    start, duration, GetBool(f, "motion"), GetBool(f, "saved")));
            }
            result.Files.Sort((a, b) => a.Start.CompareTo(b.Start));
        }

        if (root.TryGetProperty("events", out var events) && events.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in events.EnumerateArray())
            {
                var start = GetLong(e, "start");
                if (start <= 0) continue;
                result.Events.Add(new CameraSdEvent(start, (int)GetLong(e, "type")));
            }
            result.Events.Sort((a, b) => a.Start.CompareTo(b.Start));
        }

        return new CameraSdDay
        {
            Files = result.Files,
            Events = result.Events,
            EventsError = root.TryGetProperty("eventsError", out var ee) ? ee.GetString() : null,
        };
    }

    private static long GetLong(JsonElement e, string name, long fallback = 0)
    {
        if (!e.TryGetProperty(name, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)) return n;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out n)) return n;
        return fallback;
    }

    private static bool GetBool(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return false;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => v.TryGetInt32(out var n) && n != 0,
            JsonValueKind.String => bool.TryParse(v.GetString(), out var b) && b,
            _ => false,
        };
    }

    public void Dispose() => _http.Dispose();
}
