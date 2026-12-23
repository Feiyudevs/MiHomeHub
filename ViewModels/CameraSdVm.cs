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
    private CameraVideoDecoder? _decoder;
    private bool _closed;
    private bool _suppressEventSeek;

    private CameraSdFile? _currentFile;
    private DateTime? _pausedAt;
    private Stopwatch? _playClock;
    private CameraAudioSource? _audio;
    private CameraAudioPlayer? _audioPlayer;
    private CameraMp4Recorder? _recorder;
    private CameraWavRecorder? _wavRecorder;
    private DispatcherTimer? _recordTimer;
    private DispatcherTimer? _toastTimer;
    private DateTime _dayStripStart;
    /// <summary>用户想不想听回看的声音；换段重建音轨时沿用，不每段回到默认。</summary>
    private bool _soundWanted;
    /// <summary>每次接声音各自一个号：晚接上的音轨发现号变了就自己收掉，别留成没人管的孤儿。</summary>
    private int _audioGeneration;
    private volatile bool _audioConnecting;
    private bool _autoNext;
    /// <summary>续播换段的时间点与当时的帧号：到点还没新画面就退回整段重开，别把画面冻在那儿。</summary>
    private long _switchAt;
    private int _switchFrameVersion;
    private const int SwitchFrameTimeoutMs = 8_000;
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
        CameraSoundOn = _soundWanted;
        _selectedDate = DateTime.Today;
        DateText = _selectedDate.ToString("yyyy年M月d日");
        DayOfWeekText = _selectedDate.ToString("dddd");
        ResetDayStrip(_selectedDate);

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

    // ===== 日期横条 =====

    /// <summary>时间轴上方那条日期：默认铺到最近两个月，左右滚动看更早的日期。</summary>
    public ObservableCollection<SdDayChip> DayChips { get; } = new();

    /// <summary>
    /// SD 卡全量文件表里出现过录像的日期；null = 还没成功读到文件表（连不上卡时别误判成"没录像"）。
    /// 一次 GetDayAsync 就能拿全，所以日历和日期横条都能标出哪些天不用点进去看。
    /// </summary>
    [ObservableProperty] private IReadOnlySet<DateTime>? _recordedDates;

    partial void OnRecordedDatesChanged(IReadOnlySet<DateTime>? value) => RefreshDayChipEmpty();

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string _listStatus = "正在读 SD 卡…";
    /// <summary>读卡本身失败（连不上画面源 / 接口报错 / 超时）：和「这一天确实没录像」分开显示，失败时给重试。</summary>
    [ObservableProperty] private bool _isFailed;
    [ObservableProperty] private string _errorText = "";
    [ObservableProperty] private SdEventItem? _selectedEvent;
    [ObservableProperty] private IReadOnlyList<CameraSdFile>? _dayFiles;
    [ObservableProperty] private IReadOnlyList<CameraSdEvent>? _timelineEvents;

    [ObservableProperty] private bool _isBuffering;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private bool _hasVideo;
    [ObservableProperty] private string _stageStatus = "点左边的事件或片段开始回看";
    [ObservableProperty] private string _positionText = "0:00";
    [ObservableProperty] private string _durationText = "0:00";
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private int _speed = 1;
    [ObservableProperty] private DateTime? _cursor;

    // ===== 截图 / 录像 =====

    [ObservableProperty] private bool _isRecording;

    /// <summary>录像按钮上的字：没录是「录像」，录起来是已录时长；等关键帧时是「等待」。</summary>
    [ObservableProperty] private string _recordLabel = "录像";

    /// <summary>截图 / 录像的结果，浮在画面右下角几秒。</summary>
    [ObservableProperty] private string _captureToast = "";

    // ===== 声音 =====

    /// <summary>回看流有没有把音轨接出来：只描述现状，不决定声音键能不能点。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraSoundLabel))]
    private bool _cameraSoundAvailable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraSoundLabel))]
    private bool _cameraSoundOn;

    /// <summary>声音键永远能点：没有声音通路的设备才置灰，没播 / 没加载完时点的是下次出声的预置。</summary>
    public bool CanToggleSound => !_device.IsCameraVideoOnly;

    public string CameraSoundLabel => CameraSoundOn ? "声音" : "静音";

    [ObservableProperty] private IImage? _frame;
    [ObservableProperty] private int _frameVersion;

    /// <summary>
    /// 摄像机存储卡回放侧实际支持的倍速：1 / 4 / 16。2 / 8 这两档固件不识别，
    /// 回放命令发出去摄像机不应答，画面拉不起来，所以不对外提供。
    /// </summary>
    private static readonly int[] SupportedSpeeds = [1, 4, 16];

    /// <summary>日期横条一次铺多少天；够划过两个月，再早的日期从日历跳。</summary>
    private const int DayStripDays = 60;
    private static readonly DateTime DayStripEarliest = new(2000, 1, 1);

    public bool IsEmpty => !IsLoading && !IsFailed && (DayFiles == null || DayFiles.Count == 0);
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
        SyncDayStrip(value);
        _ = LoadDayAsync();
    }

    partial void OnIsLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ShowNoEvents));
    }

    partial void OnIsFailedChanged(bool value) => OnPropertyChanged(nameof(IsEmpty));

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
    private void PickDay(SdDayChip? chip)
    {
        if (chip == null || chip.Date == SelectedDate.Date) return;
        SelectedDate = chip.Date;
    }

    /// <summary>换日期时把横条对齐到那天：还在横条里就只挪高亮，不整条重排。</summary>
    private void SyncDayStrip(DateTime focus)
    {
        if (DayChips.Count > 0 && focus.Date >= DayChips[0].Date && focus.Date <= DayChips[^1].Date)
        {
            foreach (var chip in DayChips) chip.IsSelected = chip.Date == focus.Date;
            return;
        }
        ResetDayStrip(focus);
    }

    /// <summary>
    /// 横条一次铺两个月、一直排到今天；选中日期更早时改成以它为中心铺，
    /// 左右浏览靠横条自己滚，不再靠箭头翻页。
    /// </summary>
    private void ResetDayStrip(DateTime focus)
    {
        var start = DateTime.Today.AddDays(1 - DayStripDays);
        if (focus.Date < start) start = focus.Date.AddDays(-7);
        if (start < DayStripEarliest) start = DayStripEarliest;
        _dayStripStart = start;
        RebuildDayChips();
    }

    private void RebuildDayChips()
    {
        DayChips.Clear();
        for (var i = 0; i < DayStripDays; i++)
        {
            var day = _dayStripStart.AddDays(i);
            if (day > DateTime.Today) break;
            DayChips.Add(new SdDayChip(day)
            {
                IsSelected = day == SelectedDate.Date,
                IsEmpty = IsDayEmpty(day),
            });
        }
    }

    /// <summary>读到文件表之前一律不算"无"（不误判）；读到之后按集合判断某天有没有录像。</summary>
    private bool IsDayEmpty(DateTime day) =>
        RecordedDates is { } recorded && !recorded.Contains(day.Date);

    /// <summary>文件表到手后重刷横条每一格；跨天翻页重建时也走这里。</summary>
    private void RefreshDayChipEmpty()
    {
        foreach (var chip in DayChips) chip.IsEmpty = IsDayEmpty(chip.Date);
    }

    [RelayCommand]
    private Task Refresh() => LoadDayAsync();

    // ===== 读取 =====

    private async Task LoadDayAsync()
    {
        if (_closed) return;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        // 刷新按钮点下去马上进加载态：停回看流可能要等画面源一小会儿
        IsLoading = true;
        IsFailed = false;
        ErrorText = "";
        ListStatus = "正在读 SD 卡文件表…";

        await StopPlaybackCoreAsync("已切换日期").ConfigureAwait(true);
        if (ct.IsCancellationRequested) return;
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
                IsFailed = true;
                ErrorText = string.IsNullOrWhiteSpace(ensure.error)
                    ? "连不上摄像机，请稍后重试。"
                    : ensure.error;
                IsLoading = false;
                ListStatus = "";
                StageStatus = ErrorText;
                _log($"{_device.Name} SD 回看连接失败：{ensure.error}");
                return;
            }

            var day = await _sd.GetDayAsync(ensure.baseUrl, _device.Did, SelectedDate, ct)
                .ConfigureAwait(true);
            if (ct.IsCancellationRequested) return;

            // 接口返回的 files 是整张卡的全量文件表（day 只筛事件），拿它建"有录像的日期"集合，
            // 日历和横条就能标出没录像的日子。只有真正读成功才赋值，失败/超时保持 null 不误判。
            RecordedDates = day.Files.Select(f => f.LocalStart.Date).ToHashSet();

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
            IsFailed = true;
            ErrorText = FriendlyError(ex.GetBaseException().Message);
            IsLoading = false;
            ListStatus = "";
            StageStatus = ErrorText;
            _log($"{_device.Name} SD 回看读取失败：{ex.GetBaseException().Message}");
        }
        finally
        {
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    private static string FriendlyError(string message)
    {
        if (IsTimeoutMessage(message))
            return "摄像机没有响应：先退出手机上的看家/回看，再点刷新。";
        if (message.Contains("401", StringComparison.Ordinal))
            return "SD 卡接口鉴权失败：重新登录后再试。";
        return message;
    }

    private static bool IsTimeoutMessage(string message) =>
        message.Contains("i/o timeout", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("timeout", StringComparison.OrdinalIgnoreCase);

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
            var dayStart = SelectedDate.Date;
            // 跨零点的片段起点落在头一天，单拎成前导一组放在最前面（时间上它排在最前）
            foreach (var group in files
                .GroupBy(f => (PrevDay: f.LocalStart.Date < dayStart, f.LocalStart.Hour))
                .OrderBy(g => g.Key.PrevDay ? 0 : 1)
                .ThenBy(g => g.Key.Hour))
            {
                var hour = new SdHourGroup(group.Key.Hour, $"{group.Count()} 段", ToggleHour);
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
        var day = SelectedDate.Date;
        var hour = day == DateTime.Today ? DateTime.Now.Hour : -1;
        ExpandDefaultHour(EventHours, g => g.Hour == hour);
        ExpandDefaultHour(ClipHours, g => g.Hour == hour && g.Clips.Any(c => c.File.LocalStart.Date == day));
    }

    private static void ExpandDefaultHour(IEnumerable<SdHourGroup> column, Func<SdHourGroup, bool> match)
    {
        var target = column.FirstOrDefault(match) ?? column.FirstOrDefault();
        if (target != null) target.IsExpanded = true;
    }

    /// <summary>回放到哪一段，就把「全天」列切到它所在的小时，别让高亮藏在收起的小时里；事件列留给用户自己翻。</summary>
    private void ExpandHourFor(CameraSdFile file) =>
        ExpandPlayedHour(ClipHours, g => g.Clips.Any(c => c.File.Start == file.Start));

    private static void ExpandPlayedHour(IEnumerable<SdHourGroup> column, Func<SdHourGroup, bool> match)
    {
        if (column.Any(g => g.IsExpanded && match(g))) return;
        var hit = column.FirstOrDefault(match);
        if (hit == null) return;
        foreach (var other in column) other.IsExpanded = ReferenceEquals(other, hit);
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

    /// <summary>开始拖动时间轴：先把画面停住，落点等松手再跳，拖动中不反复重开回看流。</summary>
    public async Task PauseForScrubAsync()
    {
        if (_closed || (!IsPlaying && !IsBuffering)) return;
        _pausedAt = EstimatedPosition();
        await StopPlaybackCoreAsync("拖动定位").ConfigureAwait(true);
    }

    public Task SeekAsync(DateTime target)
    {
        if (_closed) return Task.CompletedTask;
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
        DurationText = FormatDuration(file.Duration);
        _switchAt = 0;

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

            // 音轨没起来会把整条回看流一起拖垮：退回纯视频再开一次，画面照常、只是暂时没有声音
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
                _switchAt = 0;
                if (token.IsCancellationRequested) return;
                // 这一段自然播完：还在录就顺手收尾，别把录像挂在这一段上
                StopRecording(notify: true);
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
        if (_audioConnecting) return;
        _audioConnecting = true;
        try
        {
            ConnectAudio(token, generation);
        }
        finally
        {
            _audioConnecting = false;
        }
    }

    private void ConnectAudio(CancellationToken token, int generation)
    {
        var rtsp = CameraGo2Rtc.RtspUrl;
        var name = CameraGo2Rtc.PlaybackStreamName(_device.Did);
        if (string.IsNullOrEmpty(rtsp) || string.IsNullOrEmpty(name)) return;

        var player = new CameraAudioPlayer { Muted = !_soundWanted };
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
            // 录像的 WAV 跟播放共用一个声音源：静音只影响喇叭，不影响录像
            candidate.Pcm += OnRecordPcm;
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
        try { _audio?.Dispose(); } catch { /* 音频源已停：重复释放忽略 */ }
        try { _audioPlayer?.Dispose(); } catch { /* 音频输出已停：重复释放忽略 */ }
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

    /// <summary>声音开关：音轨还没接上时记的是「这一扇回看窗要不要出声」；正播着 1× 却没接上音轨，点开时再试一次。</summary>
    [RelayCommand]
    private void ToggleSound()
    {
        _soundWanted = !_soundWanted;
        CameraSoundOn = _soundWanted;
        if (_audioPlayer != null)
        {
            _audioPlayer.Muted = !_soundWanted;
        }
        else if (_soundWanted && IsPlaying && Speed == 1 && !_audioConnecting)
        {
            var cts = _playCts;
            if (cts != null && !cts.Token.IsCancellationRequested)
            {
                var gen = _audioGeneration;
                _ = Task.Run(() => StartAudio(cts.Token, gen));
            }
        }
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

        if (WatchContinuedPlayback()) return;

        if (clamped < _currentFile.Duration || _autoNext) return;
        var files = DayFiles;
        var next = files?.FirstOrDefault(f => f.Start > _currentFile.Start);
        if (next == null) return;
        _autoNext = true;
        _ = NextFileAsync(next).ContinueWith(_ => _autoNext = false, TaskScheduler.Default);
    }

    /// <summary>
    /// 这一段播完接下一段：先在这条 P2P 会话里直接换段（画面 / 解码器 / 声音都不重开），
    /// 画面源没接住（旧版内置画面源、会话已放掉）再退回整段重开。
    /// </summary>
    private async Task NextFileAsync(CameraSdFile next)
    {
        if (_closed) return;
        if (await ContinueIntoAsync(next).ConfigureAwait(true)) return;
        // 等这一下的工夫用户已经换了落点 / 停了播放：不要再把画面抢到下一段
        if (_closed || _playCts == null) return;
        await PlayFileAsync(next).ConfigureAwait(true);
    }

    /// <summary>同会话换段：只把簿记挪到下一段，解码线程继续从原来那条流里读。</summary>
    private async Task<bool> ContinueIntoAsync(CameraSdFile next)
    {
        var cts = _playCts;
        if (cts == null || cts.IsCancellationRequested) return false;

        bool ok;
        try
        {
            ok = await CameraGo2Rtc.ContinuePlaybackAsync(_device.Did, next.Start, Speed, cts.Token)
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        if (!ok || _closed || cts.IsCancellationRequested || !ReferenceEquals(_playCts, cts)) return false;

        _currentFile = next;
        _playClock?.Restart();
        SyncClipSelection(next);
        ExpandHourFor(next);
        Cursor = next.LocalStart;
        PositionText = next.LocalStart.ToString("HH:mm:ss");
        DurationText = FormatDuration(next.Duration);
        ProgressValue = 0;
        _pausedAt = null;
        _switchAt = Environment.TickCount64;
        _switchFrameVersion = FrameVersion;
        _log($"{_device.Name} SD 回看续播 {next.LocalStart:HH:mm:ss}（同一会话，未重连）");
        return true;
    }

    /// <summary>
    /// 续播切过去之后画面迟迟不来（摄像机没接这条请求 / 会话已经断）：
    /// 退回整段重开，别让画面一直停在上一段最后一帧。返回 true 表示已经转去重开。
    /// </summary>
    private bool WatchContinuedPlayback()
    {
        if (_switchAt == 0) return false;
        if (FrameVersion != _switchFrameVersion)
        {
            _switchAt = 0;
            return false;
        }
        if (Environment.TickCount64 - _switchAt < SwitchFrameTimeoutMs) return false;

        _switchAt = 0;
        var file = _currentFile;
        if (file == null) return false;
        _log($"{_device.Name} SD 回看续播没等到画面，改整段重开 {file.LocalStart:HH:mm:ss}");
        _ = PlayFileAsync(file);
        return true;
    }

    private static string FormatDuration(double seconds) =>
        TimeSpan.FromSeconds(seconds).ToString(seconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss");

    private async Task StopPlaybackCoreAsync(string status)
    {
        // 先收录像：播放一停，正在录的这段就到此为止
        StopRecording(notify: true);
        _switchAt = 0;
        try { _playCts?.Cancel(); } catch { /* 已经停过：重复取消没有副作用 */ }
        _playCts = null;
        _playClock = null;
        StopAudio();
        IsPlaying = false;
        IsBuffering = false;
        if (status.Length > 0) StageStatus = status;
        await CameraGo2Rtc.StopPlaybackAsync(_device.Did);
    }

    // ===== 截图 / 录像 =====

    [RelayCommand]
    private void TakeSnapshot()
    {
        if (_bitmap == null || _bitmapWidth <= 0 || _bitmapHeight <= 0)
        {
            ShowCaptureToast("画面还没出来，等一两秒再截");
            return;
        }

        var dir = Path.Combine(CameraCapturePaths.PicturesDir(), "SD回看");
        var file = Path.Combine(dir,
            $"{CameraCapturePaths.FileStem(_device.Name)}_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");
        try
        {
            Directory.CreateDirectory(dir);
            _bitmap.Save(file);
            ShowCaptureToast("截图已保存：" + CameraCapturePaths.Shorten(file));
            _log($"{_device.Name} SD 回看截图：{file}");
        }
        catch (Exception ex)
        {
            ShowCaptureToast("截图失败：" + ex.GetBaseException().Message);
            _log($"{_device.Name} SD 回看截图失败：{ex.GetBaseException().Message}");
        }
    }

    [RelayCommand]
    private void ToggleRecording()
    {
        if (IsRecording)
        {
            StopRecording(notify: true);
            return;
        }
        StartRecording();
    }

    /// <summary>从按下这一刻开始录正在播的回放流：解封装原样写 MP4，1× 时把声音一起存成同名 WAV。</summary>
    private void StartRecording()
    {
        var decoder = _decoder;
        if (decoder == null || !IsPlaying)
        {
            ShowCaptureToast("回放播放中才能录");
            return;
        }
        if (_recorder != null) return;

        var w = _bitmapWidth > 0 ? _bitmapWidth : decoder.Width;
        var h = _bitmapHeight > 0 ? _bitmapHeight : decoder.Height;
        var dir = Path.Combine(CameraCapturePaths.VideosDir(), "SD回看");
        var stem = $"{CameraCapturePaths.FileStem(_device.Name)}_SD_{DateTime.Now:yyyyMMdd_HHmmss}";
        var file = Path.Combine(dir, stem + ".mp4");

        // 声音只在 1× 回放里接得到；快放没有音轨，录完就是纯画面
        var withAudio = Speed == 1 && !_device.IsCameraVideoOnly;
        var recorder = new CameraMp4Recorder();
        if (!recorder.Start(file, decoder.Codec, decoder.Extradata, w, h, decoder.Timescale, withAudio, out var error))
        {
            recorder.Dispose();
            ShowCaptureToast("录像没打开：" + error);
            _log($"{_device.Name} SD 回看录像没打开：{error}");
            return;
        }

        _recorder = recorder;
        // 没有可用的 AAC 编码器时才退回同名 WAV
        if (withAudio && !recorder.AudioEnabled)
        {
            _wavRecorder = new CameraWavRecorder(Path.Combine(dir, stem + ".wav"));
            if (!string.IsNullOrEmpty(recorder.AudioError)) _log($"{_device.Name} SD 回看声音另存为 WAV：{recorder.AudioError}");
        }

        decoder.SampleCaptured += OnSampleCaptured;
        IsRecording = true;
        RecordLabel = "等待";
        _recordTimer?.Stop();
        _recordTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal,
            (_, _) => UpdateRecordLabel());
        _recordTimer.Start();
        ShowCaptureToast("开始录像，正在等关键帧");
        _log($"{_device.Name} SD 回看开始录像：{file}");
    }

    private void OnSampleCaptured(byte[] data, long dts, int dur, bool key, int cto)
    {
        var recorder = _recorder;
        if (recorder == null) return;
        recorder.AddSample(data, dts, dur, key, cto);
        // 画面真正落盘之后才开 WAV：两边都从同一个关键帧起算，不会差出一截
        if (recorder.HasData) _wavRecorder?.EnsureStarted();
    }

    private void OnRecordPcm(byte[] pcm)
    {
        _recorder?.AddPcm(pcm);
        _wavRecorder?.AddPcm(pcm);
    }

    private void UpdateRecordLabel()
    {
        if (!IsRecording) return;
        var started = _recorder?.StartedAtUtc;
        if (started == null)
        {
            RecordLabel = "等待";
            return;
        }

        var span = DateTime.UtcNow - started.Value;
        RecordLabel = span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}"
            : $"{span.Minutes:00}:{span.Seconds:00}";
    }

    private void StopRecording(bool notify)
    {
        _recordTimer?.Stop();
        _recordTimer = null;
        if (!IsRecording)
        {
            _wavRecorder?.Dispose();
            _wavRecorder = null;
            return;
        }

        IsRecording = false;
        RecordLabel = "录像";

        var decoder = _decoder;
        if (decoder != null) decoder.SampleCaptured -= OnSampleCaptured;

        var recorder = _recorder;
        _recorder = null;
        var wav = _wavRecorder;
        _wavRecorder = null;

        if (recorder == null)
        {
            wav?.Dispose();
            return;
        }

        var path = "";
        try { path = recorder.Finish(); }
        catch (Exception ex) { _log($"{_device.Name} SD 回看录像收尾失败：{ex.GetBaseException().Message}"); }
        var error = recorder.LastError;
        recorder.Dispose();

        var wavPath = "";
        if (wav != null)
        {
            try { wavPath = wav.Finish(); }
            catch (Exception ex) { _log($"{_device.Name} SD 回看音频收尾失败：{ex.GetBaseException().Message}"); }
            if (!string.IsNullOrEmpty(wav.LastError)) _log($"{_device.Name} SD 回看音频：{wav.LastError}");
            wav.Dispose();
        }

        if (!string.IsNullOrEmpty(path))
        {
            var extra = string.IsNullOrEmpty(wavPath) ? "" : "（同名 .wav）";
            ShowCaptureToast("录像已保存：" + CameraCapturePaths.Shorten(path) + extra);
            _log($"{_device.Name} SD 回看录像已保存：{path}");
            if (!string.IsNullOrEmpty(wavPath)) _log($"{_device.Name} SD 回看音频已保存：{wavPath}");
            return;
        }

        // 视频没成，音频也别留成孤儿
        if (!string.IsNullOrEmpty(wavPath)) { try { File.Delete(wavPath); } catch { /* 删不掉也不影响回放 */ } }
        if (notify)
        {
            ShowCaptureToast(string.IsNullOrEmpty(error)
                ? "这次没录到画面：还没等到关键帧就停了"
                : "录像失败：" + error);
        }
    }

    private void ShowCaptureToast(string text)
    {
        if (_closed) return;
        CaptureToast = text;
        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer(TimeSpan.FromSeconds(4), DispatcherPriority.Normal, (_, _) =>
        {
            _toastTimer?.Stop();
            CaptureToast = "";
        });
        _toastTimer.Start();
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
        try { _playCts?.Cancel(); } catch { /* 已经停过：重复取消没有副作用 */ }
        StopRecording(notify: false);
        StopAudio();
        _uiTimer?.Stop();
        _uiTimer = null;
        _tickTimer?.Stop();
        _tickTimer = null;
        _toastTimer?.Stop();
        _toastTimer = null;
        _sd.Dispose();
        // Dispose 是同步的，删流交给后台：这一下最坏要等画面源 15 秒超时，不能压在这里
        _ = CameraGo2Rtc.StopPlaybackAsync(_device.Did);
    }
}
