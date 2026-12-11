// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services.Telemetry;

/// <summary>
/// 崩溃上报：本地 crash.log 之外，再把异常栈匿名送到后台「崩溃」模块聚合。
///
/// 只在「匿名使用统计」打开时发送（关掉即零网络请求），只带异常栈、版本与平台，
/// 不含账号、设备 / 家庭名称与令牌。崩溃发生的那一下进程可能马上就没了，所以先把
/// 记录写进待上报队列，当场尽力发一次；发不出去的留到下次启动补发。
/// </summary>
internal static class CrashReporter
{
    private const string QueueFileName = "crash-pending.jsonl";
    private const int MaxPending = 20;
    private const int MaxPerSession = 5;
    private const int ImmediateTimeoutMs = 1500;
    private const int BackfillTimeoutMs = 3000;
    private const int MaxMessageChars = 500;
    private const int MaxStackChars = 20_000;
    private static readonly TimeSpan MaxPendingAge = TimeSpan.FromDays(7);

    private static readonly object Gate = new();
    private static readonly HashSet<string> Seen = new(StringComparer.Ordinal);
    private static readonly HttpClient Http = CreateClient();
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static int _sessionCount;
    private static int _backfillStarted;

    private static string QueuePath => Path.Combine(AppPaths.DataDir, QueueFileName);

    /// <summary>
    /// 记一条崩溃并尝试上报。只从异常处理路径调用，任何失败都必须吞掉，
    /// 不能把「记崩溃」本身变成新的崩溃。
    /// </summary>
    public static void Report(string source, Exception? ex)
    {
        try
        {
            // 同一个异常会被 AppDomain / TaskScheduler / UI 三路各抓一次，
            // 本地两套日志也可能各记一遍：指纹只认异常本身，后台一条崩溃只出现一次。
            var fingerprint = Fingerprint(ex?.ToString() ?? source);
            lock (Gate)
            {
                if (!Seen.Add(fingerprint)) return;
            }
            if (Interlocked.Increment(ref _sessionCount) > MaxPerSession) return;
            if (!TelemetryService.TryGetBackend(out var endpoint, out var appId, out var deviceId)) return;

            var item = new Pending
            {
                Key = fingerprint,
                Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Version = typeof(CrashReporter).Assembly.GetName().Version?.ToString(3) ?? "1.0.0",
                Platform = PlatformInfo.Platform,
                Os = DescribeOs(),
                Message = Truncate(ex is null ? source : $"{source}: {ex.GetType().Name}: {ex.Message}", MaxMessageChars),
                Stack = Truncate(ex?.ToString() ?? source, MaxStackChars),
            };

            Append(item);
            // 不阻塞崩溃线程：当场发一次，进程真被带走也还有队列兜底
            _ = Task.Run(() =>
            {
                if (Send(item, endpoint, appId, deviceId, ImmediateTimeoutMs)) Remove(item.Key);
            });
        }
        catch
        {
            // 崩溃路径上绝不二次抛出
        }
    }

    /// <summary>
    /// 启动后调用：把上次没来得及发出去的崩溃补发一遍（后台线程，不阻塞启动）。
    /// 统计开关关着时直接返回，不读队列也不产生任何请求。
    /// </summary>
    public static void FlushPending()
    {
        if (Interlocked.Exchange(ref _backfillStarted, 1) != 0) return;
        if (!TelemetryService.TryGetBackend(out _, out _, out _)) return;
        _ = Task.Run(BackfillAsync);
    }

    private static async Task BackfillAsync()
    {
        try
        {
            var items = ReadQueue();
            if (items.Count == 0) return;
            if (!TelemetryService.TryGetBackend(out var endpoint, out var appId, out var deviceId)) return;

            var cutoff = DateTimeOffset.UtcNow - MaxPendingAge;
            var done = new List<string>();
            foreach (var item in items.OrderBy(i => i.Ts).Take(MaxPending))
            {
                if (item.Ts > 0 && DateTimeOffset.FromUnixTimeMilliseconds(item.Ts) < cutoff)
                {
                    done.Add(item.Key);
                    continue;
                }
                if (await SendAsync(item, endpoint, appId, deviceId, BackfillTimeoutMs).ConfigureAwait(false))
                    done.Add(item.Key);
            }
            RemoveKeys(done);
        }
        catch
        {
            // 补发失败不影响使用，队列留着下次再试
        }
    }

    private static bool Send(Pending item, string endpoint, int appId, string deviceId, int timeoutMs)
        => SendAsync(item, endpoint, appId, deviceId, timeoutMs).GetAwaiter().GetResult();

    private static async Task<bool> SendAsync(
        Pending item, string endpoint, int appId, string deviceId, int timeoutMs)
    {
        try
        {
            var body = new
            {
                app_id = appId,
                device_id = deviceId,
                app_version = item.Version,
                platform = item.Platform,
                os = item.Os,
                message = item.Message,
                stack = item.Stack,
            };
            using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var timeout = new CancellationTokenSource(timeoutMs);
            using var response = await Http
                .PostAsync(endpoint.TrimEnd('/') + "/track/error", content, timeout.Token)
                .ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    // ─────────────────────────────── 待上报队列 ───────────────────────────────

    private sealed class Pending
    {
        public string Key { get; set; } = "";
        public long Ts { get; set; }
        public string Version { get; set; } = "";
        public string Platform { get; set; } = "";
        public string Os { get; set; } = "";
        public string Message { get; set; } = "";
        public string Stack { get; set; } = "";
    }

    private static void Append(Pending item)
    {
        lock (Gate)
        {
            try
            {
                var lines = ReadLinesLocked();
                lines.Add(JsonSerializer.Serialize(item, Json));
                if (lines.Count > MaxPending) lines.RemoveRange(0, lines.Count - MaxPending);
                WriteLinesLocked(lines);
            }
            catch
            {
                // 写不进队列就只靠本地日志；不能影响崩溃处理
            }
        }
    }

    private static List<Pending> ReadQueue()
    {
        lock (Gate)
        {
            var items = new List<Pending>();
            foreach (var line in ReadLinesLocked())
            {
                try
                {
                    var item = JsonSerializer.Deserialize<Pending>(line, Json);
                    if (item is not null && !string.IsNullOrEmpty(item.Key)) items.Add(item);
                }
                catch
                {
                    // 坏行直接跳过，等下一次写队列时自然清掉
                }
            }
            return items;
        }
    }

    private static List<string> ReadLinesLocked()
    {
        try
        {
            if (!File.Exists(QueuePath)) return new List<string>();
            return File.ReadAllLines(QueuePath, Encoding.UTF8)
                .Where(line => !string.IsNullOrWhiteSpace(line))
                .ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    private static void WriteLinesLocked(List<string> lines)
    {
        Directory.CreateDirectory(AppPaths.DataDir);
        if (lines.Count == 0)
        {
            if (File.Exists(QueuePath)) File.Delete(QueuePath);
            return;
        }
        File.WriteAllLines(QueuePath, lines, new UTF8Encoding(false));
    }

    private static void Remove(string key) => RemoveKeys(new[] { key });

    private static void RemoveKeys(IReadOnlyCollection<string> keys)
    {
        if (keys.Count == 0) return;
        var done = new HashSet<string>(keys, StringComparer.Ordinal);
        lock (Gate)
        {
            try
            {
                var keep = new List<string>();
                foreach (var line in ReadLinesLocked())
                {
                    string? key = null;
                    try { key = JsonSerializer.Deserialize<Pending>(line, Json)?.Key; }
                    catch { key = null; }
                    if (key is null || !done.Contains(key)) keep.Add(line);
                }
                WriteLinesLocked(keep);
            }
            catch
            {
                // 删不掉就留到下次，最坏情况是重复上报，后台会按 issueKey 聚合
            }
        }
    }

    // ─────────────────────────────── 工具 ───────────────────────────────

    private static string Fingerprint(string text)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    private static string DescribeOs()
        => OperatingSystem.IsMacOS()
            ? "macOS " + Environment.OSVersion.Version
            : "Windows " + Environment.OSVersion.Version.Build;

    private static string Truncate(string text, int max)
    {
        text ??= "";
        return text.Length <= max ? text : text[..max];
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("MiHomeHub", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }
}
