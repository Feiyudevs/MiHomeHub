// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using MiHomeHub.Models;
using MiHomeHub.Services.CameraMedia;

namespace MiHomeHub.Services;

/// <summary>
/// 摄像头云端告警事件的后台提醒：按用户设定的间隔（默认 5 秒）查一次最近的看家事件，
/// 把新出现的具体事件（有人、门铃、哭声、包裹…）交给桌面 toast；「画面变化」
/// 这类泛化事件不算告警，免得一直弹。
/// <para>
/// 米家云端没有给第三方客户端的事件推送通道，只能查事件记录——所以这是
/// 「准实时」：接口的事件本身有上传延迟，弹提示通常比现场晚几十秒。
/// </para>
/// <para>
/// 每台设备第一拍只记基线不弹（刚启用时不要把历史事件全弹一遍）；
/// 之后按 fileId 去重，只有窗口内新出现的事件才提醒。
/// </para>
/// </summary>
public sealed class CameraEventWatch : IDisposable
{
    private const int DefaultPollSeconds = 5;
    /// <summary>回看窗口下限：云端事件本身有上传延迟，查得太窄会漏掉。</summary>
    private const int MinLookbackSeconds = 90;
    /// <summary>去重表保留时长：太久之前的键丢掉，避免长期运行无限涨。</summary>
    private const int SeenKeepSeconds = 600;

    /// <summary>值得弹提示的具体事件（云端原始类型经 <see cref="CameraCloudEvent.TypeText"/> 归一）。
    /// 「画面变化」= 米家手机端说的「移动侦测」，是最常见的告警，必须算进来——之前漏掉它，
    /// 就出现「手机弹了、桌面没弹」。真正不当告警的只有空类型和认不出的兜底文案。</summary>
    public static readonly IReadOnlyList<string> KnownAlertTypes = new[]
    {
        "有人", "画面变化", "门铃", "人脸", "访客", "哭声", "宠物", "车辆", "包裹",
        "逗留", "经过", "跌倒", "区域入侵", "开锁", "上锁", "报警", "声音"
    };

    private static readonly HashSet<string> AlertTypeSet = new(KnownAlertTypes, StringComparer.Ordinal);

    /// <summary>事件类型筛选里「一类都不提醒」的口径（与 OptionPicker 的 MultiNoneValue 一致）。</summary>
    public const string AlertTypeNoneValue = "none";

    private readonly Func<IReadOnlyList<MijiaDevice>> _devices;
    private readonly Func<bool> _enabled;
    private readonly Action<string> _log;
    private readonly Action<CameraCloudEvent, MijiaDevice, Bitmap?> _alert;
    private readonly Func<string> _alertTypeFilter;

    private DispatcherTimer? _timer;
    private CameraCloudClient? _client;
    private bool _polling;
    private long _lastFailLog;

    /// <summary>当前检查间隔与配套的回看窗口；改间隔时一起换，窗口始终不窄于间隔的三倍。</summary>
    private int _pollSeconds;
    private int _lookbackSeconds = MinLookbackSeconds;

    /// <summary>did → 事件键 → 事件时间（毫秒）。</summary>
    private readonly Dictionary<string, Dictionary<string, long>> _seen = new(StringComparer.Ordinal);

    public CameraEventWatch(
        Func<IReadOnlyList<MijiaDevice>> devices,
        Func<bool> enabled,
        Action<string> log,
        Action<CameraCloudEvent, MijiaDevice, Bitmap?> alert,
        int pollSeconds = DefaultPollSeconds,
        Func<string>? alertTypeFilter = null)
    {
        _devices = devices;
        _enabled = enabled;
        _log = log;
        _alert = alert;
        _alertTypeFilter = alertTypeFilter ?? (() => "");
        _pollSeconds = Math.Max(pollSeconds, 1);
        _lookbackSeconds = Math.Max(_pollSeconds * 3, MinLookbackSeconds);
    }

    /// <summary>
    /// 这条事件要不要弹提示：空串 = 全部已知类型，<see cref="AlertTypeNoneValue"/> = 都不提醒，
    /// 否则只认用户勾选的那几类（中文标签与 <see cref="CameraCloudEvent.TypeText"/> 一致）。
    /// 认不出的兜底文案（「事件」「报警事件」）永远不算告警。
    /// </summary>
    private bool IsAlertTypeAllowed(string typeText)
    {
        if (!AlertTypeSet.Contains(typeText)) return false;
        var raw = (_alertTypeFilter() ?? "").Trim();
        if (raw.Length == 0) return true;
        if (StringComparer.OrdinalIgnoreCase.Equals(raw, AlertTypeNoneValue)) return false;
        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(t => StringComparer.Ordinal.Equals(t, typeText));
    }

    /// <summary>启动定时检查；重复调用不会叠 timer。必须 / 自动回到 UI 线程。</summary>
    public void Start()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Start);
            return;
        }
        if (_timer != null) return;

        // CameraCloudClient 在构造时抓登录 Cookie：换账号后必须重建，不能复用旧实例
        _client?.Dispose();
        _client = new CameraCloudClient();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(_pollSeconds) };
        _timer.Tick += (_, _) => _ = PollAsync();
        _timer.Start();
        _log($"摄像头告警提醒已开启：每 {_pollSeconds} 秒查一次云端告警");
        // 立即来一拍，首拍只建基线；不用等第一个间隔
        _ = PollAsync();
    }

    /// <summary>改检查间隔（秒）：当场换 timer 的节拍，回看窗口跟着放宽；没在跑也能先设好。</summary>
    public void SetPollSeconds(int seconds)
    {
        var value = Math.Clamp(seconds, 1, 300);
        if (value == _pollSeconds) return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => SetPollSeconds(value));
            return;
        }
        _pollSeconds = value;
        _lookbackSeconds = Math.Max(value * 3, MinLookbackSeconds);
        if (_timer != null) _timer.Interval = TimeSpan.FromSeconds(value);
        _log($"摄像头告警检查间隔改为 {value} 秒");
    }

    /// <summary>停止并释放；退出登录、关掉开关时调用。</summary>
    public void Stop()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Stop);
            return;
        }
        if (_timer == null) return;
        _timer.Stop();
        _timer = null;
        _client?.Dispose();
        _client = null;
        _seen.Clear();
    }

    private async Task PollAsync()
    {
        if (_polling || _client == null || !_enabled()) return;
        _polling = true;
        try
        {
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // 有告警就只弹最新一条：多摄像头同时触发时，toast 单例本来也会互相顶掉
            (CameraCloudEvent Ev, MijiaDevice Device)? newest = null;

            foreach (var d in _devices().Where(x => x.IsCamera && !string.IsNullOrEmpty(x.Did)))
            {
                List<CameraCloudEvent> events;
                try
                {
                    events = await _client.GetRecentEventsAsync(d, _lookbackSeconds).ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    LogFail($"查 {d.Name} 的云端事件失败：{ex.GetBaseException().Message}");
                    continue;
                }

                if (!_seen.TryGetValue(d.Did, out var bucket))
                {
                    bucket = new Dictionary<string, long>(StringComparer.Ordinal);
                    _seen[d.Did] = bucket;
                }

                foreach (var ev in events)
                {
                    var key = ev.FileId.Length > 0 ? ev.FileId : $"{ev.CreateTimeMs}:{ev.EventType}";
                    if (bucket.ContainsKey(key)) continue;
                    bucket[key] = ev.CreateTimeMs;

                    // 首拍也弹：只要事件足够新鲜（云端刚上报、手机端也在弹），
                    // 就不该因为「刚开启监听」被当成基线吞掉。靠回看窗口 + 去重防止把旧事件全弹一遍。
                    if (ev.CreateTimeMs < nowMs - _lookbackSeconds * 1000L) continue;
                    if (ev.CreateTimeMs > nowMs + 60_000L) continue;
                    if (!IsAlertTypeAllowed(ev.TypeText)) continue;
                    if (newest == null || ev.CreateTimeMs > newest.Value.Ev.CreateTimeMs)
                        newest = (ev, d);
                }
            }

            // 清理过期去重键：长期运行不会因为每天的事件把表撑大
            var cutoff = nowMs - SeenKeepSeconds * 1000L;
            foreach (var bucket in _seen.Values)
                foreach (var key in bucket.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList())
                    bucket.Remove(key);

            if (newest is { } hit)
            {
                _log($"摄像头告警：{hit.Device.Name} · {hit.Ev.TypeText} {hit.Ev.TimeText}");
                // 顺带取这张事件的云端截图（命中缓存就不用下载）；取不到就只弹文字，
                // 不让截图拖慢或挡住告警本身。这里已回到 UI 线程，可安全构造 Bitmap。
                var thumb = await LoadThumbAsync(hit.Ev, hit.Device).ConfigureAwait(true);
                _alert(hit.Ev, hit.Device, thumb);
            }
        }
        finally
        {
            _polling = false;
        }
    }

    /// <summary>
    /// 取告警事件的云端截图：先读云回看共用的缩略图缓存，没有再联网取并落盘。
    /// 失败一律返回 null，不影响告警提示本身。必须在 UI 线程调用（Bitmap 构造）。
    /// </summary>
    private async Task<Bitmap?> LoadThumbAsync(CameraCloudEvent ev, MijiaDevice device)
    {
        if (_client == null || string.IsNullOrEmpty(ev.ImgStoreId)) return null;
        try
        {
            var file = CameraCloudClient.ThumbCachePath(ev);
            byte[]? bytes = null;
            if (File.Exists(file)) bytes = await File.ReadAllBytesAsync(file).ConfigureAwait(true);
            if (bytes == null || bytes.Length == 0)
            {
                // 限制画面传输时只用已有缩略图，保留文字告警和用户主动打开的云回看。
                if (AppSettingsStore.CameraLanOnly) return null;
                bytes = await _client.GetThumbnailAsync(device, ev).ConfigureAwait(true);
                if (bytes != null && bytes.Length > 0)
                {
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                        await File.WriteAllBytesAsync(file, bytes).ConfigureAwait(true);
                    }
                    catch
                    {
                        // 缓存写不进去无所谓，这张图照样能显示
                    }
                }
            }
            if (bytes == null || bytes.Length == 0) return null;
            using var ms = new MemoryStream(bytes);
            return new Bitmap(ms);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>失败日志一分钟最多一条：断网时不刷屏。</summary>
    private void LogFail(string text)
    {
        var now = Environment.TickCount64;
        if (now - _lastFailLog < 60_000) return;
        _lastFailLog = now;
        _log(text);
    }

    public void Dispose() => Stop();
}
