// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 主界面音乐浮层与桌面媒体分区共用的「当前曲目」。
/// 只放基础信息：歌名、歌手、专辑、封面、时长、进度；不做歌词。
/// 没有曲目时保留占位文案，界面不会因为拿不到详情而空一块或跳动。
/// </summary>
public partial class MediaTrackInfo : ObservableObject
{
    [ObservableProperty] private string _title = "未在播放";
    [ObservableProperty] private string _subtitle = "让小爱播放一首歌，或点下面的播放键";
    [ObservableProperty] private string _statusText = "未在播放";
    [ObservableProperty] private string _sourceText = "";
    [ObservableProperty] private Bitmap? _cover;
    [ObservableProperty] private bool _hasTrack;
    [ObservableProperty] private bool _hasStatus;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private bool _isOffline;
    [ObservableProperty] private long _durationMs;
    [ObservableProperty] private long _positionMs;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private bool _canSeek = true;
    [ObservableProperty] private string _positionText = "0:00";
    [ObservableProperty] private string _durationText = "0:00";
    [ObservableProperty] private bool _hasQueue;
    [ObservableProperty] private bool _isQueueOpen;
    [ObservableProperty] private bool _isQueueLoading;
    [ObservableProperty] private string _queueSummary = "";
    [ObservableProperty] private string _queuePositionText = "";

    /// <summary>设备端当前队列窗口；只展示歌名 / 歌手，不做点选跳播。</summary>
    public ObservableCollection<MediaQueueItem> Queue { get; } = new();

    private string _coverUrl = "";
    private int _coverToken;
    private bool _radioMode;
    private const string RadioAudioId = "1582971365183456177";

    public bool HasCover => Cover is not null;
    public bool HasProgress => HasTrack && DurationMs > 0;
    public bool HasSource => SourceText.Length > 0;
    /// <summary>当前卡面是兜底音乐流（暂停要用 stop 而不是 pause）。</summary>
    public bool IsRadio => _radioMode;

    partial void OnCoverChanged(Bitmap? value) => OnPropertyChanged(nameof(HasCover));

    partial void OnSourceTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasSource));
        OnPropertyChanged(nameof(IsRadio));
    }

    partial void OnHasTrackChanged(bool value)
    {
        OnPropertyChanged(nameof(HasProgress));
        OnPropertyChanged(nameof(IsRadio));
    }

    partial void OnDurationMsChanged(long value)
    {
        OnPropertyChanged(nameof(HasProgress));
        DurationText = Format(value);
        if (PositionMs > value && value > 0) PositionMs = value;
        UpdateProgress();
    }

    partial void OnPositionMsChanged(long value)
    {
        PositionText = Format(value);
        UpdateProgress();
    }

    public void Apply(MinaPlayStatus status, MijiaDevice device)
    {
        HasStatus = true;
        IsOffline = !device.IsOnline;
        IsPlaying = status.Status == 1 && !IsOffline;
        StatusText = IsOffline ? "离线" : StatusWord(status.Status);
        CanSeek = DeviceCanSeek(device.Model);

        if (status.HasTrack)
        {
            // 一旦回传了真正不同的 audio_id，就不再是兜底音乐流。
            if (_radioMode && !string.IsNullOrEmpty(status.AudioId) && status.AudioId != RadioAudioId)
            {
                _radioMode = false;
                OnPropertyChanged(nameof(IsRadio));
            }
            Title = status.Title;
            Subtitle = Join(status.Artist, status.Album);
            SourceText = SourceName(status.CpOrigin);
            HasTrack = true;

            DurationMs = Math.Max(0, status.DurationMs);
            SetPosition(status.PositionMs);

            if (!string.IsNullOrWhiteSpace(status.CoverUrl))
            {
                if (!string.Equals(status.CoverUrl, _coverUrl, StringComparison.Ordinal))
                {
                    _coverUrl = status.CoverUrl;
                    _ = LoadCoverAsync(status.CoverUrl);
                }
            }
            else
            {
                _coverUrl = "";
                Cover = null;
            }
        }
        else
        {
            // 电台流没有 title / artist，轮询回来仍是“无曲目”；别把刚起的电台卡面清掉，
            // 只有真正停下（status 0/3）才回到空状态。
            if (_radioMode && status.Status is 1 or 2)
            {
                HasTrack = true;
                DurationMs = 0;
                SetPosition(0);
                return;
            }
            ClearTrackFields();
        }
    }

    public void ApplyQueue(IReadOnlyList<MediaQueueItem> items)
    {
        Queue.Clear();
        foreach (var item in items) Queue.Add(item);

        HasQueue = items.Count >= 2;
        QueueSummary = HasQueue ? $"播放队列 · {items.Count} 首" : "";
        var current = items.FirstOrDefault(i => i.IsCurrent);
        QueuePositionText = current is not null ? $"第 {current.Index} 首" : "";
        if (!HasQueue) IsQueueOpen = false;
    }

    /// <summary>空队列时由 App 直接起音乐流：没有真实曲目，但用一张固定卡面表示「正在播放」，进度条保持隐藏。</summary>
    public void MarkRadioPlaying(string title, string station)
    {
        _radioMode = true;
        OnPropertyChanged(nameof(IsRadio));
        HasStatus = true;
        IsOffline = false;
        IsPlaying = true;
        StatusText = "播放中";
        HasTrack = true;
        Title = title;
        Subtitle = station;
        SourceText = "电台";
        DurationMs = 0;
        SetPosition(0);
        _coverUrl = "";
        Cover = null;
        ClearQueue();
    }

    /// <summary>
    /// 点队列条目后先用条目里的基础信息把卡片切过去，设备回读在 1~2 秒后到；
    /// 这样即使云端状态慢半拍，用户也能立刻看到自己点的那首，而不是旧曲目。
    /// </summary>
    public void PreviewQueueSelection(MediaQueueItem item)
    {
        HasStatus = true;
        IsOffline = false;
        IsPlaying = true;
        StatusText = "播放中";
        HasTrack = true;
        Title = item.Title;
        Subtitle = Join(item.Artist, item.Album);
        SourceText = SourceName(item.SourceOrigin);
        DurationMs = Math.Max(0, item.DurationMs);
        SetPosition(0);

        if (!string.IsNullOrWhiteSpace(item.CoverUrl))
        {
            if (!string.Equals(item.CoverUrl, _coverUrl, StringComparison.Ordinal))
            {
                _coverUrl = item.CoverUrl;
                _ = LoadCoverAsync(item.CoverUrl);
            }
        }
        else
        {
            _coverUrl = "";
            Cover = null;
        }

        var list = Queue.Select(q => new MediaQueueItem
        {
            Index = q.Index,
            AudioId = q.AudioId,
            Title = q.Title,
            Artist = q.Artist,
            Album = q.Album,
            CoverUrl = q.CoverUrl,
            SourceOrigin = q.SourceOrigin,
            DurationMs = q.DurationMs,
            IsCurrent = string.Equals(q.AudioId, item.AudioId, StringComparison.Ordinal)
        }).ToList();
        ApplyQueue(list);
    }

    public void ClearQueue()
    {
        Queue.Clear();
        HasQueue = false;
        IsQueueOpen = false;
        IsQueueLoading = false;
        QueueSummary = "";
        QueuePositionText = "";
    }

    public void ToggleQueue()
    {
        if (HasQueue) IsQueueOpen = !IsQueueOpen;
    }

    /// <summary>面板切换音箱、退出登录、设备离线时用本地状态兜底。</summary>
    public void ClearFor(MijiaDevice? device)
    {
        HasStatus = device is not null;
        CanSeek = device is not null && DeviceCanSeek(device.Model);
        IsOffline = device is { IsOnline: false };
        IsPlaying = device is not null && (device.PlayingState == 1 || device.IsPlaying);
        StatusText = device is null
            ? "未在播放"
            : IsOffline ? "离线" : IsPlaying ? "播放中" : StatusWord(device.PlayingState);

        ClearQueue();
        ClearTrackFields();
    }

    public void SetPosition(long positionMs)
    {
        if (positionMs < 0) positionMs = 0;
        if (DurationMs > 0 && positionMs > DurationMs) positionMs = DurationMs;
        PositionMs = positionMs;
    }

    private void ClearTrackFields()
    {
        _radioMode = false;
        _coverUrl = "";
        _coverToken++;
        Cover = null;
        HasTrack = false;
        SourceText = "";
        DurationMs = 0;
        SetPosition(0);

        if (IsOffline)
        {
            Title = "音箱离线";
            Subtitle = "连不上这台音箱，稍后再试";
        }
        else if (IsPlaying)
        {
            Title = "正在播放";
            Subtitle = "小爱正在播放，但没有回传曲目信息";
        }
        else if (StatusText == "已暂停")
        {
            Title = "已暂停";
            Subtitle = "当前没有曲目信息";
        }
        else
        {
            Title = "未在播放";
            Subtitle = "让小爱播放一首歌，或点下面的播放键";
        }
    }

    private void UpdateProgress()
    {
        Progress = DurationMs > 0
            ? Math.Clamp(PositionMs / (double)DurationMs, 0, 1)
            : 0;
    }

    private async Task LoadCoverAsync(string url)
    {
        try
        {
            var token = ++_coverToken;
            var bitmap = await MediaArtworkCache.LoadAsync(url);
            if (token != _coverToken || !string.Equals(url, _coverUrl, StringComparison.Ordinal)) return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (token == _coverToken && string.Equals(url, _coverUrl, StringComparison.Ordinal))
                    Cover = bitmap;
            });
        }
        catch
        {
            // 封面只是装饰；下载/解码失败就留占位，不影响曲目文字
        }
    }

    private static string StatusWord(int status) => status switch
    {
        1 => "播放中",
        2 => "已暂停",
        3 => "未在播放",
        _ => "未在播放"
    };

    /// <summary>
    /// 小爱隐藏接口 player_set_positon 不是所有固件都认：L15A 会返回成功但位置不动。
    /// 其余实测机型（X6A / LX06）可用；未知机型先给可拖，拖完回读不对会自己回弹。
    /// </summary>
    private static bool DeviceCanSeek(string? model) =>
        !string.Equals(model, "xiaomi.wifispeaker.l15a", StringComparison.OrdinalIgnoreCase);

    private static string Join(string artist, string album)
    {
        if (!string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(album))
            return $"{artist} · {album}";
        return string.IsNullOrWhiteSpace(artist) ? album : artist;
    }

    private static string SourceName(string origin) => origin.Trim().ToLowerInvariant() switch
    {
        "wangyiyun" => "网易云音乐",
        "qq" or "qqmusic" => "QQ 音乐",
        "qianqian" or "baidu" => "千千音乐",
        "kugou" => "酷狗音乐",
        "kuwo" => "酷我音乐",
        "ximalaya" => "喜马拉雅",
        "qingting" => "蜻蜓 FM",
        _ => ""
    };

    private static string Format(long milliseconds)
    {
        if (milliseconds <= 0) return "0:00";
        var time = TimeSpan.FromMilliseconds(milliseconds);
        if (time.TotalHours >= 1)
            return string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}",
                (int)time.TotalHours, time.Minutes, time.Seconds);
        return string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}", time.Minutes, time.Seconds);
    }
}

/// <summary>播放队列里的一条：只带歌名、歌手和是否为当前曲。</summary>
public sealed class MediaQueueItem
{
    public required int Index { get; init; }
    public required string AudioId { get; init; }
    public required string Title { get; init; }
    public required string Artist { get; init; }
    public string Album { get; init; } = "";
    public string CoverUrl { get; init; } = "";
    public string SourceOrigin { get; init; } = "";
    public long DurationMs { get; init; }
    public bool IsCurrent { get; init; }

    public bool HasArtist => Artist.Length > 0;
}
