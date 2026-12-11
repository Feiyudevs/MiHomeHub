// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.CameraMedia;

namespace MiHomeHub.ViewModels;

/// <summary>
/// SD 卡回看：按天读摄像机的文件表，画 24 小时时间轴；点哪段就从那段文件起点播。
/// 回放和直播不能并行，所以打开这扇窗时同一台的实时窗要先关掉。
/// </summary>
public partial class CameraSdVm : ObservableObject, IDisposable
{
    private readonly MijiaDevice _device;
    private readonly Action<string> _log;
    private readonly CameraSdClient _sd = new();
    private readonly object _frameLock = new();
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _playCts;
    private CancellationTokenSource? _exportCts;
    private CameraVideoDecoder? _decoder;
    private bool _closed;
    private bool _suppressEventSeek;

    private CameraSdFile? _currentFile;
    private DateTime? _pausedAt;
    private Stopwatch? _playClock;
    private CameraAudioSource? _audio;
    private CameraAudioPlayer? _audioPlayer;
    /// <summary>用户想不想听回看的声音；换段重建音轨时沿用，不每段回到默认。</summary>
    private bool _soundWanted;
    /// <summary>每次接声音各自一个号：晚接上的音轨发现号变了就自己收掉，别留成没人管的孤儿。</summary>
    private int _audioGeneration;
    private bool _autoNext;
    private byte[]? _frameBuf;
    private int _frameWidth;
    private int _frameHeight;
    private bool _frameDirty;
    private WriteableBitmap? _bitmap;
    private int _bitmapWidth;
    private int _bitmapHeight;
    private DispatcherTimer? _uiTimer;
    private DispatcherTimer? _tickTimer;

    public CameraSdVm(MijiaDevice device, Action<string> log)
    {
        _device = device;
        _log = log;
        _soundWanted = !AppSettingsStore.CameraMuteOnOpen;
        _selectedDate = DateTime.Today;
        DateText = _selectedDate.ToString("yyyy年M月d日");
        DayOfWeekText = _selectedDate.ToString("dddd");

        _uiTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(40), DispatcherPriority.Render,
            (_, _) => PumpFrame());
        _uiTimer.Start();
        _tickTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Normal,
            (_, _) => Tick());
        _tickTimer.Start();

        _ = LoadDayAsync();
    }

    public MijiaDevice Device => _device;
    public string DeviceName => _device.Name;
    public ObservableCollection<SdEventItem> Events { get; } = new();

    /// <summary>左栏「事件」分段：按小时折叠，块里是这一小时的事件。</summary>
    public ObservableCollection<SdHourGroup> EventHours { get; } = new();

    /// <summary>左栏「全天」分段：按小时折叠，块里是这一小时的全部录像片段。</summary>
    public ObservableCollection<SdHourGroup> ClipHours { get; } = new();

    /// <summary>左栏分段：0 = 事件，1 = 全天。</summary>
    [ObservableProperty] private int _reviewTab;

    public bool IsEventsTab => ReviewTab == 0;
    public bool IsClipsTab => ReviewTab == 1;

    /// <summary>有录像但这一天的接口没给事件：事件分段里给一句说明，别留一片空白。</summary>
    public bool ShowNoEvents => IsEventsTab && !IsLoading && DayFiles is { Count: > 0 } && EventHours.Count == 0;

    partial void OnReviewTabChanged(int value)
    {
        OnPropertyChanged(nameof(IsEventsTab));
        OnPropertyChanged(nameof(IsClipsTab));
        OnPropertyChanged(nameof(ShowNoEvents));
    }

    [ObservableProperty] private DateTime _selectedDate;
    [ObservableProperty] private string _dateText = "";
    [ObservableProperty] private string _dayOfWeekText = "";
    [ObservableProperty] private bool _canGoNext;

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string _listStatus = "正在读 SD 卡…";
    [ObservableProperty] private SdEventItem? _selectedEvent;
    [ObservableProperty] private IReadOnlyList<CameraSdFile>? _dayFiles;
    [ObservableProperty] private IReadOnlyList<CameraSdEvent>? _timelineEvents;

    [ObservableProperty] private bool _isBuffering;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private bool _isExporting;
    [ObservableProperty] private bool _hasVideo;
    [ObservableProperty] private string _stageStatus = "点左边的事件或片段开始回看";
    [ObservableProperty] private string _positionText = "0:00";
    [ObservableProperty] private string _durationText = "0:00";
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private int _speed = 1;
    [ObservableProperty] private DateTime? _cursor;

    // ===== 声音 =====

    /// <summary>回看流有没有把音轨接出来；没接上时声音键置灰，不假装能响。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraSoundLabel))]
    private bool _cameraSoundAvailable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraSoundLabel))]
    private bool _cameraSoundOn;

    public string CameraSoundLabel => CameraSoundAvailable ? (CameraSoundOn ? "声音" : "静音") : "声音";

    [ObservableProperty] private IImage? _frame;
    [ObservableProperty] private int _frameVersion;

    /// <summary>
    /// 摄像机存储卡回放侧实际支持的倍速：1 / 4 / 16。2 / 8 这两档固件不识别，
    /// 回放命令发出去摄像机不应答，画面拉不起来，所以不对外提供。
    /// </summary>
    private static readonly int[] SupportedSpeeds = [1, 4, 16];

    public bool IsEmpty => !IsLoading && (DayFiles == null || DayFiles.Count == 0);
    public bool ShowPausedOverlay => HasVideo && !IsPlaying && !IsBuffering;
    public bool ShowEmptyStage => !HasVideo && !IsBuffering;
    public string SpeedText => Speed + "×";
    public bool Speed1 => Speed == 1;
    public bool Speed4 => Speed == 4;
    public bool Speed16 => Speed == 16;

    partial void OnSelectedDateChanged(DateTime value)
    {
        DateText = value.ToString("yyyy年M月d日");
        DayOfWeekText = value.ToString("dddd");
        CanGoNext = value.Date < DateTime.Today;
        _ = LoadDayAsync();
    }

    partial void OnIsLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ShowNoEvents));
    }

    partial void OnDayFilesChanged(IReadOnlyList<CameraSdFile>? value)
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ShowNoEvents));
    }

    partial void OnHasVideoChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowPausedOverlay));
        OnPropertyChanged(nameof(ShowEmptyStage));
    }

    partial void OnIsBufferingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowPausedOverlay));
        OnPropertyChanged(nameof(ShowEmptyStage));
    }

    partial void OnIsPlayingChanged(bool value) => OnPropertyChanged(nameof(ShowPausedOverlay));

    partial void OnSpeedChanged(int value)
    {
        OnPropertyChanged(nameof(SpeedText));
        OnPropertyChanged(nameof(Speed1));
        OnPropertyChanged(nameof(Speed4));
        OnPropertyChanged(nameof(Speed16));
    }

    partial void OnSelectedEventChanged(SdEventItem? value)
    {
        foreach (var item in Events) item.IsSelected = ReferenceEquals(item, value);
        if (value == null || _suppressEventSeek) return;
        _ = SeekAsync(value.LocalTime);
    }

    // ===== 日期 =====

    [RelayCommand]
    private void PrevDay() => SelectedDate = SelectedDate.AddDays(-1);

    [RelayCommand]
    private void NextDay()
    {
        if (SelectedDate.Date >= DateTime.Today) return;
        SelectedDate = SelectedDate.AddDays(1);
    }

    [RelayCommand]
    private void Today() => SelectedDate = DateTime.Today;

    [RelayCommand]
    private Task Refresh() => LoadDayAsync();

    // ===== 读取 =====

    private async Task LoadDayAsync()
    {
        if (_closed) return;
        if (IsExporting)
        {
            StageStatus = "导出中，稍等完成再切日期";
            return;
        }
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        await StopPlaybackCoreAsync("已切换日期").ConfigureAwait(true);
        IsLoading = true;
        ListStatus = "正在读 SD 卡文件表…";
        _suppressEventSeek = true;
        SelectedEvent = null;
        _suppressEventSeek = false;
        Events.Clear();
        EventHours.Clear();
        ClipHours.Clear();
        DayFiles = null;
        TimelineEvents = null;
        Cursor = null;
        HasVideo = false;
        Frame = null;
        StageStatus = "正在读 SD 卡…";

        try
        {
            var ensure = await CameraGo2Rtc.EnsureAsync(_device, ct).ConfigureAwait(true);
            if (!ensure.ok)
            {
                IsLoading = false;
                ListStatus = ensure.error;
                StageStatus = ensure.error;
                return;
            }

            var day = await _sd.GetDayAsync(ensure.baseUrl, _device.Did, SelectedDate, ct)
                .ConfigureAwait(true);
            if (ct.IsCancellationRequested) return;

            var from = SelectedDate.Date;
            var to = from.AddDays(1);
            var files = day.Files
                .Where(f => f.LocalStart < to && f.LocalEnd > from)
                .ToList();
            DayFiles = files;
            TimelineEvents = day.Events;

            foreach (var ev in day.Events)
            {
                var local = DateTimeOffset.FromUnixTimeSeconds(ev.Start).LocalDateTime;
                if (local >= from && local < to) Events.Add(new SdEventItem(ev));
            }

            BuildHours();

            IsLoading = false;
            ListStatus = files.Count == 0
                ? "这一天没有 SD 卡录像"
                : $"{files.Count} 段录像 · {Events.Count} 个事件";
            StageStatus = files.Count == 0
                ? "卡里没有这一天的录像：确认已插卡并开启录制"
                : "点左边的事件或片段开始回看";

            _log($"{_device.Name} SD 回看 {SelectedDate:yyyy-MM-dd}：{files.Count} 段 / {Events.Count} 个事件");
            if (day.EventsError is { Length: > 0 } eerr)
                _log($"{_device.Name} SD 事件读取失败：{eerr}");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            IsLoading = false;
            ListStatus = FriendlyError(ex.GetBaseException().Message);
            StageStatus = ListStatus;
            _log($"{_device.Name} SD 回看读取失败：{ex.GetBaseException().Message}");
        }
        finally
        {
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    private static string FriendlyError(string message)
    {
        if (message.Contains("i/o timeout", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("timeout", StringComparison.OrdinalIgnoreCase))
            return "摄像机没有响应：先退出手机上的看家/回看，再点刷新。";
        if (message.Contains("401", StringComparison.Ordinal))
            return "SD 卡接口鉴权失败：重新登录后再试。";
        return message;
    }

    // ===== 左栏：按小时折叠 =====

    private void BuildHours()
    {
        foreach (var group in Events.GroupBy(e => e.LocalTime.Hour).OrderBy(g => g.Key))
        {
            var hour = new SdHourGroup(group.Key, $"{group.Count()} 个事件", ToggleHour);
            foreach (var item in group) hour.Events.Add(item);
            EventHours.Add(hour);
        }

        if (DayFiles is { Count: > 0 } files)
        {
            foreach (var group in files.GroupBy(f => f.LocalStart.Hour).OrderBy(g => g.Key))
            {
                var hour = new SdHourGroup(group.Key, $"{group.Count()} 段", ToggleHour);
                foreach (var file in group) hour.Clips.Add(new SdClipItem(file));
                ClipHours.Add(hour);
            }
        }

        ExpandDefaultHour();
        OnPropertyChanged(nameof(ShowNoEvents));
    }

    /// <summary>同一列里只开一块：点开某小时时把其它小时都收起，再点自己则收回。</summary>
    private void ToggleHour(SdHourGroup group)
    {
        var column = EventHours.Contains(group) ? EventHours : ClipHours;
        var expand = !group.IsExpanded;
        foreach (var other in column) other.IsExpanded = expand && ReferenceEquals(other, group);
    }

    /// <summary>默认展开当前所在小时（看往日则展开第一个有内容的小时）。</summary>
    private void ExpandDefaultHour()
    {
        var hour = SelectedDate.Date == DateTime.Today ? DateTime.Now.Hour : -1;
        ExpandDefaultHour(EventHours, hour);
        ExpandDefaultHour(ClipHours, hour);
    }

    private static void ExpandDefaultHour(IEnumerable<SdHourGroup> column, int hour)
    {
        var target = column.FirstOrDefault(g => g.Hour == hour) ?? column.FirstOrDefault();
        if (target != null) target.IsExpanded = true;
    }

    /// <summary>回放到哪一小时，就把「全天」列切到那一小时，别让高亮藏在收起的小时里；事件列留给用户自己翻。</summary>
    private void ExpandHourFor(CameraSdFile file) => ExpandPlayedHour(ClipHours, file.LocalStart.Hour);

    private static void ExpandPlayedHour(IEnumerable<SdHourGroup> column, int hour)
    {
        if (column.Any(g => g.IsExpanded && g.Hour == hour)) return;
        var match = column.FirstOrDefault(g => g.Hour == hour);
        if (match == null) return;
        foreach (var other in column) other.IsExpanded = ReferenceEquals(other, match);
    }

    [RelayCommand]
    private void SelectTab(string? value)
    {
        if (int.TryParse(value, out var tab)) ReviewTab = tab;
    }

    [RelayCommand]
    private Task PlayEvent(SdEventItem? item)
    {
        if (item == null) return Task.CompletedTask;
        if (ReferenceEquals(SelectedEvent, item)) return SeekAsync(item.LocalTime);
        SelectedEvent = item;
        return Task.CompletedTask;
    }

    [RelayCommand]
    private Task PlayClip(SdClipItem? clip)
    {
        if (clip == null) return Task.CompletedTask;
        return SeekAsync(clip.File.LocalStart);
    }

    /// <summary>播放时把「全天」网格里对应的那一格点亮，时间轴上换段后也不会留旧高亮。</summary>
    private void SyncClipSelection(CameraSdFile? file)
    {
        foreach (var group in ClipHours)
            foreach (var item in group.Clips)
                item.IsSelected = file != null && item.File.Start == file.Start;
    }

    // ===== 时间轴 / 播放 =====

    public Task SeekAsync(DateTime target)
    {
        if (_closed) return Task.CompletedTask;
        if (IsExporting)
        {
            StageStatus = "导出中，稍等完成再切";
            return Task.CompletedTask;
        }
        var file = FindFile(target);
        if (file == null)
        {
            StageStatus = "这个时间没有 SD 卡录像";
            return Task.CompletedTask;
        }
        return PlayFileAsync(file);
    }

    private CameraSdFile? FindFile(DateTime target)
    {
        var files = DayFiles;
        if (files == null) return null;
        return files.FirstOrDefault(f => f.LocalStart <= target && target < f.LocalEnd);
    }

    private async Task PlayFileAsync(CameraSdFile file)
    {
        if (_closed || IsBuffering) return;
        await StopPlaybackCoreAsync("").ConfigureAwait(true);
        IsBuffering = true;
        IsPlaying = false;
        StageStatus = $"正在打开 {file.LocalStart:HH:mm:ss} 的录像…";
        ProgressValue = 0;
        _pausedAt = null;
        _currentFile = file;
        SyncClipSelection(file);
        ExpandHourFor(file);
        Cursor = file.LocalStart;
        PositionText = file.LocalStart.ToString("HH:mm:ss");
        DurationText = TimeSpan.FromSeconds(file.Duration).ToString(file.Duration >= 3600 ? @"h\:mm\:ss" : @"m\:ss");

        var cts = new CancellationTokenSource();
        _playCts = cts;
        try
        {
            // 正常倍速观看要把声音一起接出来；快放（4× / 16×）设备不一定推音频，只取视频
            var withAudio = Speed == 1 && !_device.IsCameraVideoOnly;
            var start = await CameraGo2Rtc.StartPlaybackAsync(
                _device, file.Start, Speed, 0, cts.Token, withAudio).ConfigureAwait(true);
            if (!start.ok)
            {
                IsBuffering = false;
                StageStatus = FriendlyError(start.error);
                return;
            }
            if (cts.IsCancellationRequested) return;

            var url = $"{start.baseUrl}/api/stream.mp4?src={Uri.EscapeDataString(start.streamName)}";
            var decoder = new CameraVideoDecoder(url, _device.LocalIp, _device.IsBatteryCamera);

            // Open 会连流等首帧，可能要十几秒；放到后台，别把界面卡住。
            var opened = await Task.Run(() =>
            {
                var ok = decoder.Open(out var error);
                return (ok, error);
            }).ConfigureAwait(true);

            if (cts.IsCancellationRequested)
            {
                decoder.Dispose();
                return;
            }

            // 音轨没起来会把整条回看流一起拖垮：退回纯视频再开一次，画面照常、声音按钮置灰
            if (!opened.ok && withAudio)
            {
                decoder.Dispose();
                _log($"{_device.Name} SD 回看带音频打不开，改走纯视频：{opened.error}");
                withAudio = false;
                start = await CameraGo2Rtc.StartPlaybackAsync(
                    _device, file.Start, Speed, 0, cts.Token, false).ConfigureAwait(true);
                if (!start.ok || cts.IsCancellationRequested)
                {
                    IsBuffering = false;
                    HasVideo = false;
                    IsPlaying = false;
                    StageStatus = FriendlyError(start.ok ? "已取消" : start.error);
                    return;
                }

                url = $"{start.baseUrl}/api/stream.mp4?src={Uri.EscapeDataString(start.streamName)}";
                decoder = new CameraVideoDecoder(url, _device.LocalIp, _device.IsBatteryCamera);
                opened = await Task.Run(() =>
                {
                    var ok = decoder.Open(out var error);
                    return (ok, error);
                }).ConfigureAwait(true);
                if (cts.IsCancellationRequested)
                {
                    decoder.Dispose();
                    return;
                }
            }

            if (!opened.ok)
            {
                decoder.Dispose();
                IsBuffering = false;
                HasVideo = false;
                IsPlaying = false;
                StageStatus = FriendlyError(opened.error);
                _log($"{_device.Name} SD 回看解码失败：{opened.error}");
                return;
            }

            _decoder = decoder;
            _playClock = Stopwatch.StartNew();
            HasVideo = true;
            IsBuffering = false;
            IsPlaying = true;
            StageStatus = "SD 卡回放";
            _log($"{_device.Name} SD 回看播放 {file.LocalStart:yyyy-MM-dd HH:mm:ss} +{file.Duration}s");

            // 画面出来了再接声音：这时画面源这条回看流已经真跑起来
            if (withAudio)
            {
                var audioToken = cts.Token;
                var audioGen = ++_audioGeneration;
                _ = Task.Run(() => StartAudio(audioToken, audioGen));
            }

            var thread = new Thread(() => DecodeLoop(decoder, cts))
            {
                IsBackground = true,
                Name = "camera-sd-decode",
            };
            if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }
        catch (OperationCanceledException)
        {
            IsBuffering = false;
        }
        catch (Exception ex)
        {
            IsBuffering = false;
            IsPlaying = false;
            StageStatus = "回看失败：" + ex.GetBaseException().Message;
            _log($"{_device.Name} SD 回看失败：{ex.GetBaseException().Message}");
        }
    }

    private void DecodeLoop(CameraVideoDecoder decoder, CancellationTokenSource cts)
    {
        var token = cts.Token;
        var frame = Array.Empty<byte>();
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (!decoder.TryReadFrame(ref frame, token)) break;
                var w = decoder.Width;
                var h = decoder.Height;
                if (w <= 0 || h <= 0) continue;
                lock (_frameLock)
                {
                    var need = w * h * 4;
                    if (frame.Length < need) continue;
                    if (_frameBuf == null || _frameBuf.Length != need) _frameBuf = new byte[need];
                    Buffer.BlockCopy(frame, 0, _frameBuf, 0, need);
                    _frameWidth = w;
                    _frameHeight = h;
                    _frameDirty = true;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // 结束、断流或被新的一次回看替换：收尾在下面统一做
        }
        finally
        {
            // 这一段播完：声音跟着一起收，不然最后一段的尾音会留在喇叭里
            StopAudio();
            decoder.Dispose();
            if (ReferenceEquals(_decoder, decoder)) _decoder = null;
            cts.Dispose();
            Dispatcher.UIThread.Post(() =>
            {
                if (_closed || !ReferenceEquals(_playCts, cts)) return;
                _playCts = null;
                _playClock = null;
                if (token.IsCancellationRequested) return;
                IsPlaying = false;
                IsBuffering = false;
                StageStatus = "这段播放结束";
                ProgressValue = 1;
            });
        }
    }

    // ===== 声音：走画面源的 RTSP 音频轨，接不上就静默降级 =====

    /// <summary>在后台线程上接声音：回看流刚起来时画面源偶尔会掐断 RTSP，重试几次就能接上。</summary>
    private void StartAudio(CancellationToken token, int generation)
    {
        var rtsp = CameraGo2Rtc.RtspUrl;
        var name = CameraGo2Rtc.PlaybackStreamName(_device.Did);
        if (string.IsNullOrEmpty(rtsp) || string.IsNullOrEmpty(name)) return;

        var player = new CameraAudioPlayer();
        if (!player.Available)
        {
            player.Dispose();
            return;
        }

        CameraAudioSource? source = null;
        var error = "";
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0) Thread.Sleep(1200);
            if (token.IsCancellationRequested) { player.Dispose(); return; }
            var candidate = new CameraAudioSource();
            candidate.Pcm += player.Add;
            if (candidate.Start(rtsp, name, out error))
            {
                source = candidate;
                break;
            }
            candidate.Dispose();
            _log($"{_device.Name} SD 回看声音第 {attempt + 1} 次没接上：{error}");
        }

        if (source == null)
        {
            player.Dispose();
            return;
        }

        if (token.IsCancellationRequested || generation != _audioGeneration || _closed)
        {
            source.Dispose();
            player.Dispose();
            return;
        }

        _audio = source;
        _audioPlayer = player;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_audio, source)) return;
            CameraSoundAvailable = true;
            CameraSoundOn = _soundWanted;
            player.Muted = !_soundWanted;
        });
    }

    /// <summary>只停声音（画面照常）：换段、暂停、关窗时收尾用。</summary>
    private void StopAudio()
    {
        _audioGeneration++;
        try { _audio?.Dispose(); } catch { }
        try { _audioPlayer?.Dispose(); } catch { }
        _audio = null;
        _audioPlayer = null;
        // 可能在解码线程上收尾，界面属性统一回界面线程改
        if (Dispatcher.UIThread.CheckAccess())
        {
            CameraSoundAvailable = false;
            CameraSoundOn = _soundWanted;
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                CameraSoundAvailable = false;
                CameraSoundOn = _soundWanted;
            });
        }
    }

    /// <summary>声音开关：音轨还没接上时记的是「这一扇回看窗要不要出声」。</summary>
    [RelayCommand]
    private void ToggleSound()
    {
        _soundWanted = !_soundWanted;
        CameraSoundOn = _soundWanted;
        if (_audioPlayer != null) _audioPlayer.Muted = !_soundWanted;
        _log(_soundWanted ? "SD 回看声音：开" : "SD 回看声音：静音");
    }

    [RelayCommand]
    private async Task TogglePlay()
    {
        if (IsPlaying)
        {
            var at = EstimatedPosition();
            _pausedAt = at;
            await StopPlaybackCoreAsync("已暂停").ConfigureAwait(true);
            Cursor = at;
            StageStatus = "已暂停";
            return;
        }

        var target = _pausedAt ?? _currentFile?.LocalStart ?? DayFiles?.FirstOrDefault()?.LocalStart;
        if (target is { } t) await SeekAsync(t);
    }

    [RelayCommand]
    private void SetSpeed(string? value)
    {
        if (!int.TryParse(value, out var speed)) return;
        if (!SupportedSpeeds.Contains(speed)) return;
        if (Speed == speed) return;
        Speed = speed;
        if (IsPlaying && _currentFile != null) _ = PlayFileAsync(_currentFile);
    }

    [RelayCommand]
    private async Task PrevFile()
    {
        var files = DayFiles;
        if (files == null || files.Count == 0) return;
        var current = _currentFile?.Start ?? (Cursor is { } c ? FindFile(c)?.Start : null);
        var prev = files.LastOrDefault(f => f.Start < (current ?? long.MaxValue));
        if (prev != null) await PlayFileAsync(prev);
    }

    [RelayCommand]
    private async Task NextFile()
    {
        var files = DayFiles;
        if (files == null || files.Count == 0) return;
        var current = _currentFile?.Start ?? (Cursor is { } c ? FindFile(c)?.Start : null);
        var next = files.FirstOrDefault(f => f.Start > (current ?? long.MinValue));
        if (next != null) await PlayFileAsync(next);
    }

    private DateTime EstimatedPosition()
    {
        if (_currentFile == null) return Cursor ?? DateTime.Now;
        var sec = _playClock?.Elapsed.TotalSeconds * Speed ?? 0;
        return _currentFile.LocalStart.AddSeconds(Math.Clamp(sec, 0, _currentFile.Duration));
    }

    private void Tick()
    {
        if (_closed || !IsPlaying || _currentFile == null) return;
        var sec = _playClock?.Elapsed.TotalSeconds * Speed ?? 0;
        var clamped = Math.Clamp(sec, 0, _currentFile.Duration);
        ProgressValue = _currentFile.Duration > 0 ? clamped / _currentFile.Duration : 0;
        var at = _currentFile.LocalStart.AddSeconds(clamped);
        Cursor = at;
        PositionText = at.ToString("HH:mm:ss");

        if (clamped < _currentFile.Duration || _autoNext) return;
        var files = DayFiles;
        var next = files?.FirstOrDefault(f => f.Start > _currentFile.Start);
        if (next == null) return;
        _autoNext = true;
        _ = PlayFileAsync(next).ContinueWith(_ => _autoNext = false, TaskScheduler.Default);
    }

    private async Task StopPlaybackCoreAsync(string status)
    {
        try { _playCts?.Cancel(); } catch { }
        _playCts = null;
        _playClock = null;
        StopAudio();
        IsPlaying = false;
        IsBuffering = false;
        if (status.Length > 0) StageStatus = status;
        await Task.CompletedTask;
        try { CameraGo2Rtc.StopPlayback(_device.Did); } catch { }
    }

    // ===== 导出 =====

    /// <summary>
    /// 把当前这一整段（约 1 分钟）导出成 MP4。摄像机只给一条回放会话，
    /// 所以先收掉正在播的这路，再从这段开头重新拉一遍，只解封装、不重编码。
    /// </summary>
    [RelayCommand]
    private async Task ExportCurrent()
    {
        if (IsExporting) return;
        var file = _currentFile ?? (Cursor is { } c ? FindFile(c) : null);
        if (file == null)
        {
            StageStatus = "先点时间轴或左边的事件选一段录像";
            return;
        }

        IsExporting = true;
        _exportCts?.Cancel();
        _exportCts?.Dispose();
        _exportCts = new CancellationTokenSource();
        var cts = _exportCts;
        try
        {
            await StopPlaybackCoreAsync($"正在导出 {file.LocalStart:HH:mm:ss} 这一段…").ConfigureAwait(true);

            var dir = Path.Combine(CameraCapturePaths.VideosDir(), "SD回看");
            var target = Path.Combine(dir,
                $"{CameraCapturePaths.FileStem(_device.Name)}_{file.LocalStart:yyyyMMdd_HHmmss}.mp4");

            var progress = new Progress<int>(done =>
                StageStatus = $"正在导出 {Math.Min(done, file.Duration)}/{file.Duration} 秒…");
            var result = await Task.Run(() => ExportFileAsync(file, target, cts.Token, progress), cts.Token)
                .ConfigureAwait(true);
            StageStatus = "已导出：" + CameraCapturePaths.Shorten(result.Path);
            _log($"{_device.Name} SD 回看导出：{result.Path}（{result.Frames} 帧 / 内容 {result.Span:F1}s / 用时 {result.Elapsed:F1}s）");
        }
        catch (OperationCanceledException)
        {
            StageStatus = "已取消导出";
        }
        catch (Exception ex)
        {
            StageStatus = "导出失败：" + FriendlyError(ex.GetBaseException().Message);
            _log($"{_device.Name} SD 回看导出失败：{ex.GetBaseException().Message}");
        }
        finally
        {
            try { CameraGo2Rtc.StopPlayback(_device.Did); } catch { }
            IsExporting = false;
        }
    }

    /// <summary>
    /// 导出用 16 倍速拉：设备全速把整段推下来（米家 App 下载也是这个速度），
    /// 但高倍速下它会把帧时间戳一起压缩，所以先收齐采样、再按帧把整段时长铺回去，最后封装成 MP4。
    /// </summary>
    private const int ExportSpeed = 16;

    private async Task<(string Path, int Frames, double Span, double Elapsed)> ExportFileAsync(
        CameraSdFile file, string target, CancellationToken ct, IProgress<int> progress)
    {
        var start = await CameraGo2Rtc.StartPlaybackAsync(_device, file.Start, ExportSpeed, 0, ct)
            .ConfigureAwait(false);
        if (!start.ok) throw new InvalidOperationException(start.error);

        var url = $"{start.baseUrl}/api/stream.mp4?src={Uri.EscapeDataString(start.streamName)}";
        using var source = new Fmp4LiveSource();
        // 关窗 / 取消时把流关掉，卡在阻塞读里的一帧才能立刻退出
        using var cancel = ct.Register(() => source.Dispose());
        if (!source.Open(url, out var openError))
            throw new InvalidOperationException(
                source.Failure.Kind != CameraStreamFailureKind.None ? source.Failure.Text : openError);
        if (source.Extradata is not { Length: > 0 } extradata)
            throw new InvalidOperationException("这一路没有编码参数，导不出文件");

        var (width, height) = source.Codec == Fmp4LiveSource.VideoCodec.Hevc
            ? HvcC.ReadSize(extradata)
            : AvcC.ReadSize(extradata);
        var timescale = Math.Max(1, source.Timescale);

        // 先收齐采样再封装：高倍速下的时间戳不能用，得按帧重铺
        var packets = new List<(byte[] Data, long Dts, int Dur, bool Key, int Cto)>();
        long firstDts = -1;
        long lastDts = -1;
        var lastDur = 0;
        var reported = -1;
        var clock = Stopwatch.StartNew();
        var lastPacketMs = 0L;
        var limit = TimeSpan.FromSeconds(file.Duration + 30);

        // 设备推完文件有时不关连接：连续几秒没有新包就把流掐掉，别让读一直挂着
        using var idleCts = new CancellationTokenSource();
        var idle = Task.Run(async () =>
        {
            try
            {
                while (!idleCts.IsCancellationRequested)
                {
                    await Task.Delay(500, idleCts.Token).ConfigureAwait(false);
                    if (clock.ElapsedMilliseconds - Volatile.Read(ref lastPacketMs) > 3000)
                    {
                        source.Dispose();
                        return;
                    }
                }
            }
            catch
            {
                // 收尾时正常取消
            }
        });

        try
        {
            while (!ct.IsCancellationRequested && clock.Elapsed < limit)
            {
                if (!source.TryReadPacket(out var packet)) break;
                if (firstDts < 0) firstDts = packet.Dts;
                lastDts = packet.Dts;
                lastDur = (int)Math.Min(packet.Duration, int.MaxValue);
                packets.Add((packet.Data, packet.Dts, lastDur, packet.Key, packet.Cto));
                Volatile.Write(ref lastPacketMs, clock.ElapsedMilliseconds);

                var elapsed = (packet.Dts - firstDts) / (double)timescale;
                if (elapsed >= file.Duration) break;

                var done = (int)elapsed;
                if (done != reported)
                {
                    reported = done;
                    progress.Report(done);
                }
            }
        }
        finally
        {
            idleCts.Cancel();
        }
        ct.ThrowIfCancellationRequested();

        // 设备给的时间轴：正常时就是整段长度，高倍速下会被压缩
        var span = firstDts < 0 || lastDts < 0
            ? 0
            : (lastDts - firstDts + lastDur) / (double)timescale;

        if (packets.Count < file.Duration * 3)
        {
            throw new InvalidOperationException(
                $"只拿到 {packets.Count} 帧（这一段 {file.Duration} 秒），没有导出");
        }

        using var recorder = new CameraMp4Recorder();
        if (!recorder.Start(target, source.Codec, extradata, width, height, timescale, out var startError))
            throw new InvalidOperationException(startError);

        if (span >= file.Duration * 0.6)
        {
            foreach (var p in packets)
                recorder.AddSample(p.Data, p.Dts, p.Dur, p.Key, p.Cto);
        }
        else
        {
            // 时间戳被压缩：按帧把整段时长平均铺回去，画面顺序不变
            var perFrame = (long)Math.Round(file.Duration * (double)timescale / packets.Count);
            if (perFrame <= 0) perFrame = Math.Max(1, timescale / 15);
            long dts = 0;
            foreach (var p in packets)
            {
                var cto = p.Dur > 0 ? (int)Math.Round(p.Cto * (double)perFrame / p.Dur) : p.Cto;
                recorder.AddSample(p.Data, dts, (int)perFrame, p.Key, cto);
                dts += perFrame;
            }
            span = dts / (double)timescale;
        }

        var saved = recorder.Finish();
        if (string.IsNullOrEmpty(saved))
            throw new InvalidOperationException(
                string.IsNullOrEmpty(recorder.LastError) ? "没读到画面数据" : recorder.LastError);

        return (saved, packets.Count, span, clock.Elapsed.TotalSeconds);
    }

    // ===== 帧 =====

    private void PumpFrame()
    {
        if (_closed) return;
        lock (_frameLock)
        {
            if (!_frameDirty || _frameBuf == null) return;
            _frameDirty = false;
            Blit(_frameBuf, _frameWidth, _frameHeight);
        }
    }

    private void Blit(byte[] bgra, int w, int h)
    {
        if (w <= 0 || h <= 0) return;
        if (_bitmap == null || _bitmapWidth != w || _bitmapHeight != h)
        {
            _bitmap = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Premul);
            _bitmapWidth = w;
            _bitmapHeight = h;
        }

        using (var fb = _bitmap.Lock())
        {
            var rowBytes = w * 4;
            if (fb.RowBytes == rowBytes)
            {
                Marshal.Copy(bgra, 0, fb.Address, rowBytes * h);
            }
            else
            {
                for (var y = 0; y < h; y++)
                    Marshal.Copy(bgra, y * rowBytes, fb.Address + y * fb.RowBytes, rowBytes);
            }
        }

        Frame = _bitmap;
        FrameVersion++;
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _loadCts?.Cancel();
        try { _playCts?.Cancel(); } catch { }
        try { _exportCts?.Cancel(); } catch { }
        StopAudio();
        _uiTimer?.Stop();
        _uiTimer = null;
        _tickTimer?.Stop();
        _tickTimer = null;
        _sd.Dispose();
        try { CameraGo2Rtc.StopPlayback(_device.Did); } catch { }
    }
}
