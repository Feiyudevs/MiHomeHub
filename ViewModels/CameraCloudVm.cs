// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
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
/// 云回看：按天拉看家事件，点一条下载云端片段并在窗口里播。
/// 画面仍走 <see cref="CloudClipPlayer"/> + 内置解码器，不依赖 ffmpeg / 外置播放器。
/// </summary>
public partial class CameraCloudVm : ObservableObject, IDisposable
{
    private readonly MijiaDevice _device;
    private readonly Action<string> _log;
    private readonly CameraCloudClient _client;
    private readonly CloudClipPlayer _player = new();
    private readonly SemaphoreSlim _thumbGate = new(4);
    private CancellationTokenSource? _dayCts;
    private CancellationTokenSource? _thumbCts;
    private CancellationTokenSource? _playCts;
    private bool _closed;

    private CloudClip? _clip;
    private CameraCloudEvent? _clipEvent;

    /// <summary>这一条已经完整播到结尾：再点播放要回到起点重放，而不是从最后一帧续上。</summary>
    private bool _playEnded;
    /// <summary>用户想不想听云端片段的声音；换一条事件重建音轨时沿用。</summary>
    private bool _soundWanted;
    private string _lastAudioError = "";
    /// <summary>打开时就要定位并播放的事件（从告警提示跳过来）。</summary>
    private CameraCloudEvent? _focusEvent;
    /// <summary>同一条事件的定位只跑一遍，别让日期切换与「进回看」两条路各跑一遍。</summary>
    private bool _focusing;

    // 解码线程 → 界面只留最新一帧
    private readonly object _frameLock = new();
    private byte[]? _frameBuf;
    private int _frameWidth;
    private int _frameHeight;
    private bool _frameDirty;
    private WriteableBitmap? _bitmap;
    private int _bitmapWidth;
    private int _bitmapHeight;
    private DispatcherTimer? _frameTimer;
    private DispatcherTimer? _toastTimer;

    public CameraCloudVm(MijiaDevice device, Action<string> log, CameraCloudEvent? focusEvent = null)
    {
        _device = device;
        _log = log;
        _focusEvent = focusEvent;
        _client = new CameraCloudClient();
        _selectedDate = DateTime.Today;
        if (focusEvent != null && focusEvent.CreateTimeMs > 0)
        {
            // 告警可能是昨天的：直接把初始日期挪到事件那天，首拍就会去拉那天的列表
            var local = DateTimeOffset.FromUnixTimeMilliseconds(focusEvent.CreateTimeMs).LocalDateTime.Date;
            if (local != _selectedDate) _selectedDate = local;
        }
        DateText = _selectedDate.ToString("yyyy年M月d日");
        DayOfWeekText = _selectedDate.ToString("dddd");
        CanGoNext = _selectedDate.Date < DateTime.Today;

        _player.FrameReady += OnFrameReady;
        _player.Progress += OnPlayerProgress;
        _player.Ended += OnPlayerEnded;
        _player.AudioChanged += OnAudioChanged;

        _soundWanted = !AppSettingsStore.CameraMuteOnOpen;
        CameraSoundOn = _soundWanted;
        _player.Muted = !_soundWanted;

        _frameTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(40), DispatcherPriority.Render,
            (_, _) => PumpFrame());
        _frameTimer.Start();

        _ = LoadDayAsync();
    }

    public MijiaDevice Device => _device;
    public string DeviceName => _device.Name;
    public ObservableCollection<CloudEventItem> Events { get; } = new();

    /// <summary>
    /// 云端这一天没有录像时，空列表里的「去 SD 卡回看」由此切到 SD 那一侧；
    /// 由外层回看壳接线，云回看自己不认识切换逻辑。
    /// </summary>
    public Action? RequestSdReplay { get; set; }

    [RelayCommand]
    private void OpenSdReplay() => RequestSdReplay?.Invoke();

    [ObservableProperty] private DateTime _selectedDate;
    [ObservableProperty] private string _dateText = "";
    [ObservableProperty] private string _dayOfWeekText = "";
    [ObservableProperty] private bool _canGoNext;

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string _listStatus = "正在读取…";
    /// <summary>这一天读失败了（断网、登录态过期、接口报错）：左边面板给错误文案和刷新键，不假装是「没有事件」。</summary>
    [ObservableProperty] private bool _isFailed;
    [ObservableProperty] private string _errorText = "";
    [ObservableProperty] private CloudEventItem? _selectedEvent;

    [ObservableProperty] private bool _isBuffering;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private bool _hasClip;
    [ObservableProperty] private string _stageStatus = "选一条事件，自动回看";
    [ObservableProperty] private string _positionText = "0:00";
    [ObservableProperty] private string _durationText = "0:00";
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private bool _isSeeking;

    [ObservableProperty] private IImage? _frame;
    [ObservableProperty] private int _frameVersion;

    // ===== 声音 =====

    /// <summary>这一段有没有把音轨接出来：只描述现状，不决定声音键能不能点。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraSoundLabel))]
    private bool _cameraSoundAvailable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraSoundLabel))]
    private bool _cameraSoundOn;

    /// <summary>声音键永远能点：没有声音通路的设备才置灰，没播 / 没加载完时点的是下次出声的预置。</summary>
    public bool CanToggleSound => !_device.IsCameraVideoOnly;

    public string CameraSoundLabel => CameraSoundOn ? "声音" : "静音";

    [ObservableProperty] private string _toast = "";
    [ObservableProperty] private string? _toastFolder;

    public bool HasToastFolder => !string.IsNullOrEmpty(ToastFolder);

    partial void OnToastFolderChanged(string? value) => OnPropertyChanged(nameof(HasToastFolder));

    public bool HasEvents => Events.Count > 0;
    public bool IsEmpty => !IsLoading && !IsFailed && Events.Count == 0;
    public bool ShowPlayGlyph => !IsPlaying;
    public bool ShowPausedOverlay => HasClip && !IsPlaying;
    public bool ShowEmptyStage => !HasClip && !IsBuffering;

    partial void OnSelectedEventChanged(CloudEventItem? value)
    {
        foreach (var item in Events) item.IsSelected = ReferenceEquals(item, value);
        _playCts?.Cancel();
        _playCts?.Dispose();
        _playCts = null;

        if (value == null) return;
        if (_clipEvent != null && !ReferenceEquals(_clipEvent, value.Event)) ClearPlayback();

        // 点哪条就播哪条，不再让用户再点一次「播放这条」
        _ = PlaySelected();
    }

    /// <summary>把画面与片段状态收干净：换一条事件、或定位不到时用。</summary>
    private void ClearPlayback()
    {
        _player.Stop();
        IsPlaying = false;
        IsBuffering = false;
        _clip = null;
        _clipEvent = null;
        HasClip = false;
        ProgressValue = 0;
        PositionText = "0:00";
        DurationText = "0:00";
        Frame = null;
        CameraSoundAvailable = false;
        CameraSoundOn = _soundWanted;
    }

    /// <summary>播放器那边音轨接上 / 收掉了：切回界面线程更新声音键。</summary>
    private void OnAudioChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed) return;
            CameraSoundAvailable = _player.AudioAvailable;
            CameraSoundOn = _soundWanted;
            _player.Muted = !_soundWanted;
            var audioError = _player.AudioError;
            if (!string.IsNullOrEmpty(audioError) && audioError != _lastAudioError)
            {
                _lastAudioError = audioError;
                _log($"{_device.Name} 云回看没有声音：{audioError}");
            }
            else if (audioError.Length == 0)
            {
                _lastAudioError = "";
            }
        });
    }

    /// <summary>声音开关：音轨还没接上时记的是「这一扇回看窗要不要出声」。</summary>
    [RelayCommand]
    private void ToggleSound()
    {
        _soundWanted = !_soundWanted;
        CameraSoundOn = _soundWanted;
        _player.Muted = !_soundWanted;
        _log(_soundWanted ? "云回看声音：开" : "云回看声音：静音");
    }

    partial void OnIsPlayingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowPlayGlyph));
        OnPropertyChanged(nameof(ShowPausedOverlay));
    }

    partial void OnHasClipChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowPausedOverlay));
        OnPropertyChanged(nameof(ShowEmptyStage));
    }

    partial void OnIsBufferingChanged(bool value) => OnPropertyChanged(nameof(ShowEmptyStage));

    partial void OnIsLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsEmpty));
    }

    partial void OnIsFailedChanged(bool value) => OnPropertyChanged(nameof(IsEmpty));

    /// <summary>开始拖拽：先暂停，进度条不再被后台播放回推。</summary>
    public void BeginSeek()
    {
        if (IsSeeking) return;
        IsSeeking = true;
        if (_player.IsPlaying)
        {
            _player.Stop();
            IsPlaying = false;
            StageStatus = "已暂停";
        }
    }

    /// <summary>松手后跳到指定位置（ratio 0~1）并续播。</summary>
    public void Seek(double ratio)
    {
        IsSeeking = false;
        if (_clip == null || !HasClip) return;
        ratio = Math.Clamp(ratio, 0, 1);
        var target = (int)(ratio * _clip.FrameCount);
        // 手动拖到别处就不再算「已经播完」；拖到结尾这次播完会重新置上
        _playEnded = false;
        _player.SeekToFrame(target);
        IsPlaying = true;
        IsBuffering = false;
        StageStatus = "正在播放云端片段";
    }

    // ===== 日期 =====

    partial void OnSelectedDateChanged(DateTime value)
    {
        DateText = value.ToString("yyyy年M月d日");
        DayOfWeekText = value.ToString("dddd");
        CanGoNext = value.Date < DateTime.Today;
        _ = LoadDayAsync();
    }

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

    // ===== 列表 =====

    /// <summary>
    /// 已开着的回看窗收到告警跳转：把日期挪到事件那天并重新拉列表，加载完自动选中播放。
    /// </summary>
    public void FocusEvent(CameraCloudEvent ev)
    {
        if (_closed || ev.CreateTimeMs <= 0) return;
        var local = DateTimeOffset.FromUnixTimeMilliseconds(ev.CreateTimeMs).LocalDateTime.Date;
        _focusEvent = ev;
        if (local != SelectedDate)
        {
            SelectedDate = local; // 触发 OnSelectedDateChanged → LoadDayAsync，读完自己接上定位
            return;
        }
        _ = TryFocusAsync();
    }

    /// <summary>
    /// 在当前列表里定位告警那条并播出来。列表还在读就等读完（读完后自己会再进来），
    /// 列表里没有就重拉一次当天列表——刚发生的事件云端列表经常要晚几秒才带上它。
    /// </summary>
    private async Task TryFocusAsync()
    {
        if (_closed || _focusing) return;
        _focusing = true;
        try
        {
            for (var attempt = 0; !_closed; attempt++)
            {
                if (_focusEvent is not { } focus) return;
                if (IsLoading) return; // 列表正在读：读完由 LoadDayAsync 收尾再进来
                if (SelectedDate != DateTimeOffset.FromUnixTimeMilliseconds(focus.CreateTimeMs).LocalDateTime.Date)
                    return; // 日期还没挪过来（另一次加载在路上）

                var target = MatchFocusEvent(focus);
                if (target != null)
                {
                    _focusEvent = null;
                    // 用户点的是「现在就把这条播给我看」：同一条也从头重播，不沿用上次停在的位置
                    if (ReferenceEquals(SelectedEvent, target)) await PlaySelected();
                    else SelectedEvent = target;
                    return;
                }

                if (attempt >= 2) break;
                await Task.Delay(TimeSpan.FromMilliseconds(700 * (attempt + 1)));
                if (_closed || _focusEvent == null) return;
                await LoadDayAsync();
            }

            if (_closed) return;
            // 定位不到就别把上一条留在画面上假装是它：清掉选中与画面，说明原因
            SelectedEvent = null;
            ClearPlayback();
            var missed = _focusEvent;
            _focusEvent = null;
            StageStatus = "这条事件还没同步到云端，稍等一下再点一次提醒";
            if (missed != null)
                _log($"{_device.Name} 云回看没找到告警那条事件（{missed.LocalTime:HH:mm:ss}），当天列表已重拉两次");
        }
        finally
        {
            _focusing = false;
        }
    }

    /// <summary>
    /// 在当前天的事件里找告警那条：fileId 最准；fileId 对不上（告警那条没带，或两个接口给的不一致）时
    /// 按时间找最近的一条，同类型优先——同一段事件的起始时间两个接口偶尔差几秒，不能卡死在 3 秒内。
    /// </summary>
    private CloudEventItem? MatchFocusEvent(CameraCloudEvent focus)
    {
        if (focus.FileId.Length > 0)
        {
            var byId = Events.FirstOrDefault(x => x.Event.FileId == focus.FileId);
            if (byId != null) return byId;
        }

        CloudEventItem? best = null;
        var bestScore = long.MaxValue;
        foreach (var item in Events)
        {
            var gap = Math.Abs(item.Event.CreateTimeMs - focus.CreateTimeMs);
            if (gap > 60_000) continue;
            var score = item.Event.EventType == focus.EventType ? gap : gap + 30_000;
            if (score >= bestScore) continue;
            bestScore = score;
            best = item;
        }
        return best;
    }

    private async Task LoadDayAsync()
    {
        if (_closed) return;
        _dayCts?.Cancel();
        _dayCts?.Dispose();
        _dayCts = new CancellationTokenSource();
        var ct = _dayCts.Token;

        _thumbCts?.Cancel();
        _thumbCts?.Dispose();
        _thumbCts = new CancellationTokenSource();

        IsLoading = true;
        IsFailed = false;
        ErrorText = "";
        // 读取中由面板中央的加载态说明，上面那行不再重复挂一句
        ListStatus = "";
        Events.Clear();
        SelectedEvent = null;
        OnPropertyChanged(nameof(HasEvents));
        OnPropertyChanged(nameof(IsEmpty));

        if (!_client.HasLogin)
        {
            IsLoading = false;
            IsFailed = true;
            ErrorText = "还没有米家登录态，先在设置里扫码登录";
            ListStatus = "";
            StageStatus = ErrorText;
            return;
        }

        try
        {
            var list = await _client.GetEventsAsync(_device, SelectedDate, ct).ConfigureAwait(true);
            if (ct.IsCancellationRequested) return;

            foreach (var ev in list) Events.Add(new CloudEventItem(ev));
            IsLoading = false;
            ListStatus = Events.Count == 0 ? "" : $"{Events.Count} 条事件";
            OnPropertyChanged(nameof(HasEvents));
            OnPropertyChanged(nameof(IsEmpty));
            _log($"{_device.Name} 云回看 {SelectedDate:yyyy-MM-dd}：{Events.Count} 条事件");

            // 从告警提示跳过来：定位到这条事件，选中后自动下载并播放（见 OnSelectedEventChanged）
            // 列表里暂时没有就由 TryFocusAsync 自己重拉，别在这里把定位丢掉
            if (_focusEvent != null) _ = TryFocusAsync();

            _ = LoadThumbnailsAsync(_thumbCts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            IsLoading = false;
            IsFailed = true;
            ErrorText = "读取失败：" + ex.GetBaseException().Message;
            ListStatus = "";
            StageStatus = ErrorText;
            _log($"{_device.Name} 云回看读取失败：{ex.GetBaseException().Message}");
        }
        finally
        {
            OnPropertyChanged(nameof(HasEvents));
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    private async Task LoadThumbnailsAsync(CancellationToken ct)
    {
        var items = Events.ToList();
        foreach (var item in items)
        {
            if (ct.IsCancellationRequested) return;
            await _thumbGate.WaitAsync(ct).ConfigureAwait(false);
            _ = Task.Run(async () =>
            {
                try
                {
                    var bytes = await LoadThumbBytesAsync(item.Event, ct).ConfigureAwait(false);
                    if (bytes == null || ct.IsCancellationRequested) return;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (ct.IsCancellationRequested) return;
                        try
                        {
                            using var ms = new MemoryStream(bytes);
                            item.Thumbnail = new Bitmap(ms);
                        }
                        catch
                        {
                            // 坏图直接不显示，不影响列表
                        }
                    });
                }
                finally
                {
                    _thumbGate.Release();
                }
            }, ct);
        }
    }

    private async Task<byte[]?> LoadThumbBytesAsync(CameraCloudEvent ev, CancellationToken ct)
    {
        var file = ThumbPath(ev);
        try
        {
            if (File.Exists(file)) return await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false);
        }
        catch
        {
        }

        var bytes = await _client.GetThumbnailAsync(_device, ev, ct).ConfigureAwait(false);
        if (bytes != null)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                await File.WriteAllBytesAsync(file, bytes, ct).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        return bytes;
    }

    private static string ThumbPath(CameraCloudEvent ev) => CameraCloudClient.ThumbCachePath(ev);

    // ===== 播放 =====

    [RelayCommand]
    private async Task PlaySelected()
    {
        if (SelectedEvent == null)
        {
            StageStatus = "先在左边选一条事件";
            return;
        }

        if (_clip != null && ReferenceEquals(_clipEvent, SelectedEvent.Event))
        {
            _playEnded = false;
            _player.Play(_clip, 0);
            IsPlaying = true;
            IsBuffering = false;
            StageStatus = "正在播放云端片段";
            return;
        }

        await DownloadAndPlayAsync(SelectedEvent);
    }

    [RelayCommand]
    private async Task TogglePlay()
    {
        if (_player.IsPlaying)
        {
            _player.Stop();
            IsPlaying = false;
            StageStatus = "已暂停";
            return;
        }

        if (_clip != null && _clipEvent == SelectedEvent?.Event)
        {
            // 已经播到结尾：再点播放从起点重放。否则又从最后一帧续播，一开就结束，看着像「按了没反应」。
            // 用「播完了」这个标记判断，不能只看当前帧：解码器到结尾会少吐一两帧，当前帧未必等于最后一帧。
            if (_playEnded || _player.CurrentFrame >= _clip.FrameCount - 1)
            {
                _playEnded = false;
                ProgressValue = 0;
                PositionText = "0:00";
                _player.Play(_clip, 0);
            }
            else
            {
                _player.SeekToFrame(_player.CurrentFrame);
            }
            IsPlaying = true;
            StageStatus = "正在播放云端片段";
            return;
        }

        await PlaySelected();
    }

    [RelayCommand]
    private void StopPlayback()
    {
        _player.Stop();
        _playEnded = false;
        IsPlaying = false;
        IsBuffering = false;
        ProgressValue = 0;
        PositionText = "0:00";
        StageStatus = "已停止";
        CameraSoundAvailable = false;
        CameraSoundOn = _soundWanted;
    }

    private async Task DownloadAndPlayAsync(CloudEventItem item)
    {
        _playCts?.Cancel();
        _playCts?.Dispose();
        _playCts = new CancellationTokenSource();
        var ct = _playCts.Token;

        _player.Stop();
        _playEnded = false;
        IsPlaying = false;
        IsBuffering = true;
        StageStatus = "正在取云端片段…";
        ProgressValue = 0;
        PositionText = "0:00";
        Frame = null;

        try
        {
            var progress = new Progress<(int Done, int Total)>(p =>
                StageStatus = $"正在取云端片段 {p.Done}/{p.Total}");
            var clip = await _client.DownloadClipAsync(_device, item.Event, progress, ct).ConfigureAwait(true);
            if (ct.IsCancellationRequested || !ReferenceEquals(SelectedEvent, item)) return;

            _clip = clip;
            _clipEvent = item.Event;
            HasClip = true;
            DurationText = clip.DurationText;
            IsBuffering = false;
            _player.Play(clip, 0);
            IsPlaying = true;
            StageStatus = "正在播放云端片段";
            _log($"{_device.Name} 云回看开始播放 {item.Event.LocalTime:HH:mm:ss}，{clip.Segments.Count} 段 / {clip.Duration:F1} 秒"
                 + (clip.RepairedMdats > 0 ? $"（{clip.RepairedMdats} 段 mdat 头已改写）" : ""));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested || !ReferenceEquals(SelectedEvent, item)) return;
            IsBuffering = false;
            IsPlaying = false;
            StageStatus = "取片段失败：" + ex.GetBaseException().Message;
            _log($"{_device.Name} 云回看取片段失败：{ex.GetBaseException().Message}");
        }
    }

    [RelayCommand]
    private async Task ExportSelected()
    {
        if (SelectedEvent == null)
        {
            StageStatus = "先在左边选一条事件";
            return;
        }

        try
        {
            var item = SelectedEvent;
            var clip = _clip;
            if (clip == null || !ReferenceEquals(_clipEvent, item.Event))
            {
                StageStatus = "正在准备导出…";
                clip = await _client.DownloadClipAsync(_device, item.Event).ConfigureAwait(true);
                _clip = clip;
                _clipEvent = item.Event;
                HasClip = true;
                DurationText = clip.DurationText;
            }

            var dir = Path.Combine(CameraCapturePaths.VideosDir(), "云端回看");
            var file = Path.Combine(dir,
                $"{CameraCapturePaths.FileStem(_device.Name)}_{item.Event.LocalTime:yyyyMMdd_HHmmss}.mp4");
            await Task.Run(() => clip.SaveTo(file)).ConfigureAwait(true);
            ShowToast("已导出：" + CameraCapturePaths.Shorten(file), dir, autoHide: false);
            _log($"{_device.Name} 云回看导出：{file}");
            StageStatus = "已导出 MP4";
        }
        catch (Exception ex)
        {
            StageStatus = "导出失败：" + ex.GetBaseException().Message;
            _log($"{_device.Name} 云回看导出失败：{ex.GetBaseException().Message}");
        }
    }

    private void ShowToast(string text, string? folder = null, bool autoHide = true)
    {
        Toast = text;
        ToastFolder = folder;
        _toastTimer?.Stop();
        _toastTimer = null;
        if (!autoHide) return;

        _toastTimer = new DispatcherTimer(TimeSpan.FromSeconds(4), DispatcherPriority.Normal, (_, _) =>
        {
            _toastTimer?.Stop();
            _toastTimer = null;
            Toast = "";
            ToastFolder = null;
        });
        _toastTimer.Start();
    }

    /// <summary>导出提示里的「打开文件夹」：留在提示上，直到点叉。</summary>
    [RelayCommand]
    private void OpenToastFolder()
    {
        var folder = ToastFolder;
        if (string.IsNullOrEmpty(folder)) return;
        try
        {
            if (PlatformInfo.IsMacOS)
            {
                Process.Start(new ProcessStartInfo("/usr/bin/open", $"\"{folder}\"")
                {
                    UseShellExecute = false,
                });
            }
            else
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"")
                {
                    UseShellExecute = true,
                });
            }
        }
        catch (Exception ex)
        {
            _log($"{_device.Name} 打开导出文件夹失败：{ex.GetBaseException().Message}");
        }
    }

    [RelayCommand]
    private void DismissToast()
    {
        _toastTimer?.Stop();
        _toastTimer = null;
        Toast = "";
        ToastFolder = null;
    }

    // ===== 解码帧 =====

    private void OnFrameReady(byte[] bgra, int w, int h)
    {
        if (_closed) return;
        lock (_frameLock)
        {
            var need = w * h * 4;
            if (_frameBuf == null || _frameBuf.Length != need) _frameBuf = new byte[need];
            Buffer.BlockCopy(bgra, 0, _frameBuf, 0, need);
            _frameWidth = w;
            _frameHeight = h;
            _frameDirty = true;
        }
    }

    private void OnPlayerProgress(int done, int total)
    {
        if (_closed || total <= 0 || IsSeeking) return;
        var ratio = Math.Clamp(done / (double)total, 0, 1);
        var pos = TimeSpan.FromSeconds(ratio * (_clip?.Duration ?? 0));
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed) return;
            ProgressValue = ratio;
            PositionText = pos.ToString(pos.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss");
        });
    }

    private void OnPlayerEnded(string reason)
    {
        if (_closed) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed) return;
            IsPlaying = false;
            IsBuffering = false;
            if (reason == "播放结束")
            {
                _playEnded = true;
                ProgressValue = 1;
                PositionText = DurationText;
                StageStatus = "播放结束";
            }
            else
            {
                StageStatus = reason;
            }
        });
    }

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
        _dayCts?.Cancel();
        _thumbCts?.Cancel();
        _playCts?.Cancel();
        _player.Dispose();
        _client.Dispose();
        _frameTimer?.Stop();
        _frameTimer = null;
        _toastTimer?.Stop();
        _toastTimer = null;
    }
}
