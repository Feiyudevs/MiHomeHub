// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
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
using MiHomeHub.Services.Windows;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 一扇实时画面窗的视图模型：一台摄像机一份，自己取流、自己解码、自己出声、自己录像。
/// <para>
/// 和详情抽屉、桌面监控卡都不共用一路——抽屉收起、换设备、卡片折叠都碰不到这扇窗；
/// 窗关掉也只停自己这一路。一台摄像头最多一扇窗，由 <see cref="CameraPlayerHost"/> 按 did 去重，
/// 也就是说「同一个摄像头在哪儿点放大，都回到同一扇窗上」。
/// </para>
/// 解码仍复用随包内置的画面源（go2rtc + 硬解），不依赖 ffmpeg / 外置播放器。
/// </summary>
public partial class CameraPlayerVm : ObservableObject
{
    private readonly MijiaDevice _device;
    private readonly Action<string> _log;

    /// <summary>
    /// 这一路打开画面时要不要先静音。
    /// 单窗按设置里的全局偏好；监控大屏每一路用自己上次留下的选择，
    /// 所以声音键在没播时点一下改的就是这里（下次开播照这个来）。
    /// </summary>
    public bool StartMuted { get; set; }

    public CameraPlayerVm(MijiaDevice device, Action<string> log, bool muteOnOpen, bool? startMuted = null)
    {
        _device = device;
        _log = log;
        StartMuted = startMuted ?? muteOnOpen;
        // 还没接上音轨时，声音键先按预置值落一次：停着的这一路也能看出下次开播出不出声
        CameraSoundOn = !StartMuted;
        CameraWindowTitle = $"{device.Name} · 实时画面";
        // 云台转向只认正在播的那条会话；方向盘按这台自己的选择决定露不露
        Ptz.Log = log;
        Ptz.Configure(device);
        // 镜头切换：换镜头要停旧流再按新源重连；本来停着就只记选择，下次开播生效
        Lens.Log = log;
        Lens.Configure(device);
        Lens.Restart = async second =>
        {
            var resume = IsCameraLive || IsCameraConnecting;
            if (resume) StopCore("");
            CameraGo2Rtc.SetLens(Did, second);
            if (resume) await StartCameraLive();
        };
        // 窗一开先把电源状态摸一次：电池摄像机 / 这台电脑在用电池，进窗就该看到提示
        RefreshHostPower();
    }

    public MijiaDevice Device => _device;

    public string Did => _device.Did;

    // ===== 标题与画面状态 =====

    [ObservableProperty] private string _cameraWindowTitle = "实时画面";

    /// <summary>画面已经解出帧、正在播。</summary>
    [ObservableProperty] private bool _isCameraLive;

    /// <summary>还在等第一帧：画面上转圈，别先给一块黑。</summary>
    [ObservableProperty] private bool _isCameraConnecting;

    [ObservableProperty] private string _cameraLiveStatus = "未打开";

    [ObservableProperty] private string _cameraLiveBadge = "";

    /// <summary>这一路的实时画面在局域网里直连传输：徽标旁挂「局域网传输」。</summary>
    [ObservableProperty] private bool _cameraLan;
    private CameraLanProbe? _lanProbe;
    private CameraLanProbe Lan => _lanProbe ??= new CameraLanProbe(v => Dispatcher.UIThread.Post(() => CameraLan = v));

    [ObservableProperty] private string _cameraLiveHint = "";

    [ObservableProperty] private IImage? _cameraLiveFrame;

    /// <summary>每换一帧加一，给画面控件发重绘信号（同一个位图赋值不会自己触发重绘）。</summary>
    [ObservableProperty] private int _cameraFrameVersion;

    // ===== 声音 =====

    /// <summary>这一路有没有接上音轨；没接上时声音键置灰，不假装能响。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraSoundLabel))]
    private bool _cameraSoundAvailable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraSoundLabel))]
    private bool _cameraSoundOn;

    /// <summary>声音接上了，但采到的几乎全是静音（多半是摄像机麦克风没开）。</summary>
    [ObservableProperty] private bool _cameraSoundSilent;

    public string CameraSoundLabel => CameraSoundAvailable ? (CameraSoundOn ? "声音" : "静音") : "声音";

    // ===== 截图 / 录像 =====

    [ObservableProperty] private bool _isCameraRecording;

    /// <summary>录像按钮上的字：没录是「录像」，录起来是已录时长；等关键帧时是「等待」。</summary>
    [ObservableProperty] private string _cameraRecordLabel = "录像";

    [ObservableProperty] private string _cameraCaptureToast = "";

    // ===== 云台 =====

    public CameraPtzPad Ptz { get; } = new();

    // ===== 双镜头切换 =====

    /// <summary>双摄摄像头的镜头切换；单摄不显示。大屏瓦片继承这份，重连策略自己再覆一层。</summary>
    public CameraLensSwitch Lens { get; } = new();

    /// <summary>
    /// 这一路是不是双摄设备的第二颗镜头（大屏同屏铺开时用）：
    /// 取流走带后缀的那条流，云台 / 镜头切换 / 声音都不归它管。
    /// </summary>
    public bool SecondLens
    {
        get => _secondLens;
        set
        {
            if (_secondLens == value) return;
            _secondLens = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StreamName));
        }
    }

    private bool _secondLens;

    /// <summary>画面源里这一路的流名（第二颗镜头带后缀）。</summary>
    public string StreamName => CameraGo2Rtc.StreamName(_device.Did, SecondLens);

    partial void OnIsCameraLiveChanged(bool value)
    {
        Ptz.SetLive(value);
        // 耗电提示只挂在真在看画面上：停止后「看完请停止」已经没有对象
        OnPropertyChanged(nameof(ShowPowerWarn));
    }

    partial void OnIsCameraConnectingChanged(bool value) => OnPropertyChanged(nameof(ShowPowerWarn));

    // ===== 耗电提示 =====

    [ObservableProperty] private bool _isHostPowerWarning;

    [ObservableProperty] private string _hostPowerTip = "";

    /// <summary>
    /// 电池摄像机先报设备自己的电池，设备是插电的才轮到「这台电脑在用电池」。
    /// 只在真在看画面（或正在连）时才挂，停掉之后这句话就没有对象了。
    /// </summary>
    public bool ShowPowerWarn =>
        (_device.IsBatteryCamera || IsHostPowerWarning) && (IsCameraLive || IsCameraConnecting);

    public string PowerWarnText => _device.IsBatteryCamera ? _device.BatteryCameraTip : IsHostPowerWarning ? HostPowerTip : "";

    partial void OnIsHostPowerWarningChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowPowerWarn));
        OnPropertyChanged(nameof(PowerWarnText));
    }

    partial void OnHostPowerTipChanged(string value) => OnPropertyChanged(nameof(PowerWarnText));

    private DispatcherTimer? _hostPowerTimer;

    private void RefreshHostPower()
    {
        ApplyHostPower();
        HostPower.RefreshAsync(() => Dispatcher.UIThread.Post(ApplyHostPower));
    }

    private void ApplyHostPower()
    {
        IsHostPowerWarning = HostPower.IsPowerWarning;
        HostPowerTip = HostPower.IsPowerWarning ? HostPower.Tip : "";
    }

    private void StartHostPowerWatch()
    {
        RefreshHostPower();
        _hostPowerTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
        _hostPowerTimer.Tick -= OnHostPowerTick;
        _hostPowerTimer.Tick += OnHostPowerTick;
        _hostPowerTimer.Start();
    }

    private void OnHostPowerTick(object? sender, EventArgs e) => RefreshHostPower();

    private void StopHostPowerWatch()
    {
        _hostPowerTimer?.Stop();
        _hostPowerTimer = null;
    }

    // ===== 运行时状态 =====

    private CameraVideoDecoder? _decoder;
    private CameraAudioSource? _audio;
    private CameraAudioPlayer? _audioPlayer;
    private CameraMp4Recorder? _recorder;
    private CameraWavRecorder? _wavRecorder;
    private DispatcherTimer? _recordTimer;
    private DispatcherTimer? _toastTimer;
    private bool _streamVideoOnly;
    private CancellationTokenSource? _cts;
    private WriteableBitmap? _bitmap;
    private int _bitmapWidth;
    private int _bitmapHeight;
    private bool _starting;

    // 解码线程与界面之间只留最新一帧：界面慢就丢帧，不排队。
    private readonly object _frameLock = new();
    private byte[]? _frameBuf;
    private int _frameWidth;
    private int _frameHeight;
    private bool _frameDirty;
    private DispatcherTimer? _uiTimer;
    private int _drawnFrames;

    /// <summary>窗打开就自己连：用户点「放大」的意思是现在就想看，不用再点一次播放。</summary>
    [RelayCommand]
    public async Task StartCameraLive()
    {
        if (IsCameraLive || _starting) return;
        _starting = true;

        CameraLiveStatus = "正在连接…";
        CameraLiveBadge = "";
        CameraLiveHint = "";
        CameraLan = false;
        Lan.Reset();
        IsCameraLive = true;
        IsCameraConnecting = true;
        StartHostPowerWatch();
        _log($"{_device.Name} 独立窗开始连接");

        var ensure = await CameraGo2Rtc.EnsureAsync(_device, default, SecondLens).ConfigureAwait(true);
        if (!ensure.ok)
        {
            CameraLiveHint = ensure.error;
            IsCameraLive = false;
            IsCameraConnecting = false;
            _starting = false;
            _log($"{_device.Name} 独立窗连接失败：{ensure.error}");
            return;
        }

        _streamVideoOnly = _device.IsCameraVideoOnly || !CameraGo2Rtc.AudioAvailableFor(_device) || SecondLens;
        var url = $"{ensure.baseUrl}/api/stream.mp4?src={Uri.EscapeDataString(StreamName)}";
        _cts = new CancellationTokenSource();
        var cts = _cts;
        _starting = false;

        var thread = new Thread(() => DecodeLoop(url, cts))
        {
            IsBackground = true,
            Name = "CameraPlayerDecode",
        };
        // Media Foundation 必须在 MTA 线程上跑；macOS 没有公寓模型，设了会抛异常。
        if (PlatformInfo.IsWindows) thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    /// <summary>用户点停止（或大屏瓦片让位给独立窗时）停掉这一路。</summary>
    [RelayCommand]
    public void StopCameraLive() => StopCore("已停止画面");

    /// <summary>退出程序前收尾：正录着的文件要补 moov，否则成片打不开。</summary>
    public void StopForShutdown()
    {
        if (IsCameraLive || IsCameraConnecting) StopCore("已停止画面");
    }

    /// <summary>窗关掉：这一路彻底停下，录到一半的先收尾落盘。</summary>
    public void Dispose()
    {
        StopCore("已关闭窗口");
        _toastTimer?.Stop();
        _toastTimer = null;
    }

    private void StopCore(string hint)
    {
        Ptz.Stop();
        StopHostPowerWatch();
        try { _cts?.Cancel(); } catch { }
        StopRecording(notify: false);
        try { _audio?.Dispose(); } catch { }
        try { _audioPlayer?.Dispose(); } catch { }
        _audio = null;
        _audioPlayer = null;
        _streamVideoOnly = false;
        CameraSoundAvailable = false;
        // 停掉后声音键回到「下次开播要不要出声」的预置值；不是一律清零
        CameraSoundOn = !StartMuted;
        CameraSoundSilent = false;
        CameraLan = false;
        Lan.Reset();
        _cts?.Dispose();
        _cts = null;
        _uiTimer?.Stop();
        _uiTimer = null;
        IsCameraLive = false;
        IsCameraConnecting = false;
        CameraLiveStatus = "未打开";
        CameraLiveBadge = "";
        CameraLiveFrame = null;
        _bitmap = null;
        _bitmapWidth = 0;
        _bitmapHeight = 0;
        lock (_frameLock)
        {
            _frameBuf = null;
            _frameDirty = false;
        }
        CameraLiveHint = hint;
    }

    // ===== 声音：单独走画面源的 RTSP 音频轨，起不来就静默降级 =====

    /// <summary>
    /// 在解码线程上跑（接不上会重试几秒）：流被停掉了就别再把晚接上的音轨挂回去。
    /// </summary>
    private void StartAudio(CancellationToken token)
    {
        if (_streamVideoOnly) return;
        var rtsp = CameraGo2Rtc.RtspUrl;
        var name = StreamName;
        if (string.IsNullOrEmpty(rtsp) || string.IsNullOrEmpty(name)) return;

        var player = new CameraAudioPlayer();
        if (!player.Available)
        {
            player.Dispose();
            return;
        }

        // 画面源在流刚起来的一小段时间里会把 RTSP 连接掐掉，重试几次基本就能接上
        CameraAudioSource? source = null;
        var error = "";
        long silentSamples = 0;
        var silentPeak = 0;
        var silentChecked = false;
        var silentCleared = true;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0) Thread.Sleep(1500);
            if (token.IsCancellationRequested) { player.Dispose(); return; }
            var candidate = new CameraAudioSource();
            candidate.Pcm += pcm =>
            {
                _wavRecorder?.AddPcm(pcm);
                player.Add(pcm);
                silentSamples += pcm.Length / 2;
                for (var i = 0; i + 1 < pcm.Length; i += 2)
                {
                    var v = Math.Abs(BitConverter.ToInt16(pcm, i));
                    if (v > silentPeak) silentPeak = v;
                }
                // 先静、后来又出声的（刚接上时头两秒常是空的），提示要自己撤掉
                if (silentCleared && silentChecked && silentPeak > 900)
                {
                    silentCleared = false;
                    Dispatcher.UIThread.Post(() => CameraSoundSilent = false);
                }
                if (silentChecked || silentSamples < 16000 * 5) return;
                silentChecked = true;
                if (silentPeak < 400) Dispatcher.UIThread.Post(() => CameraSoundSilent = true);
            };
            // 这条被同一台设备别处（抽屉 / 桌面卡）新接的音轨顶掉了：声音已停，按钮要收回去
            candidate.Preempted += () => Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_audio, candidate)) CameraSoundOn = false;
            });
            if (candidate.Start(rtsp, name, out error))
            {
                source = candidate;
                break;
            }
            candidate.Dispose();
            _log($"独立窗声音第 {attempt + 1} 次没接上：{error}");
        }

        if (source == null)
        {
            player.Dispose();
            return;
        }

        // 重试这几秒里流可能已经被停了：这时候再挂回去就是一条没人管的孤儿音轨
        if (token.IsCancellationRequested)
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
            // 按这一路的预置来：想听就点一下「声音」
            CameraSoundOn = !StartMuted;
            player.Muted = StartMuted;
        });
    }

    /// <summary>只停声音（画面照常）：流断了、或这条音轨要换掉时收尾用。</summary>
    private void StopAudio()
    {
        try { _audio?.Dispose(); } catch { }
        try { _audioPlayer?.Dispose(); } catch { }
        _audio = null;
        _audioPlayer = null;
        CameraSoundAvailable = false;
        CameraSoundOn = false;
        CameraSoundSilent = false;
    }

    /// <summary>声音开关：接上了就真出声 / 真静音。音轨已经断了（被顶掉或随流掉线）就重新接一条。</summary>
    [RelayCommand]
    private void ToggleCameraSound()
    {
        // 画面还没开播（还没有音轨）：这一下记的是「下次开播要不要出声」，
        // 控制大屏上每一路都能先把声音定好，开播后照这个来。
        if (!CameraSoundAvailable || _audioPlayer == null)
        {
            CameraSoundOn = !CameraSoundOn;
            StartMuted = !CameraSoundOn;
            _log(CameraSoundOn ? "独立窗声音：开" : "独立窗声音：静音");
            return;
        }

        CameraSoundOn = !CameraSoundOn;
        StartMuted = !CameraSoundOn;
        if (CameraSoundOn && _audio is { IsRunning: false })
        {
            var token = _cts?.Token ?? new CancellationToken(canceled: true);
            StopAudio();
            if (!token.IsCancellationRequested) Task.Run(() => StartAudio(token));
            return;
        }
        _audioPlayer.Muted = !CameraSoundOn;
        _log(CameraSoundOn ? "独立窗声音：开" : "独立窗声音：静音");
    }

    // ===== 截图 =====

    [RelayCommand]
    private void TakeCameraSnapshot()
    {
        if (!IsCameraLive) return;
        if (_bitmap == null || _bitmapWidth <= 0 || _bitmapHeight <= 0)
        {
            ShowToast("画面还没出来，等一两秒再截");
            return;
        }

        var dir = CameraCapturePaths.PicturesDir();
        var file = Path.Combine(dir, $"{Stem()}_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");
        try
        {
            Directory.CreateDirectory(dir);
            _bitmap.Save(file);
            ShowToast("截图已保存：" + CameraCapturePaths.Shorten(file));
            _log($"截图已保存：{file}");
        }
        catch (Exception ex)
        {
            ShowToast("截图失败：" + ex.GetBaseException().Message);
            _log($"截图失败：{ex.GetBaseException().Message}");
        }
    }

    // ===== 录像 =====

    [RelayCommand]
    private void ToggleCameraRecording()
    {
        if (IsCameraRecording)
        {
            StopRecording(notify: true);
            return;
        }
        StartRecording();
    }

    private void StartRecording()
    {
        if (!IsCameraLive)
        {
            ShowToast("画面还没出来，等一两秒再录");
            return;
        }
        if (_recorder != null) return;

        var decoder = _decoder;
        if (decoder == null)
        {
            ShowToast("画面还在连接，稍等一下再录");
            return;
        }

        var w = _bitmapWidth > 0 ? _bitmapWidth : decoder.Width;
        var h = _bitmapHeight > 0 ? _bitmapHeight : decoder.Height;
        var dir = CameraCapturePaths.VideosDir();
        var stem = $"{Stem()}_{DateTime.Now:yyyyMMdd_HHmmss_fff}";
        var file = Path.Combine(dir, stem + ".mp4");

        var recorder = new CameraMp4Recorder();
        if (!recorder.Start(file, decoder.Codec, decoder.Extradata, w, h, decoder.Timescale, out var error))
        {
            recorder.Dispose();
            ShowToast("录像没打开：" + error);
            _log($"录像没打开：{error}");
            return;
        }

        _recorder = recorder;
        if (!_streamVideoOnly) _wavRecorder = new CameraWavRecorder(Path.Combine(dir, stem + ".wav"));
        decoder.SampleCaptured += OnSampleCaptured;
        IsCameraRecording = true;
        CameraRecordLabel = "等待";
        _recordTimer?.Stop();
        _recordTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal, (_, _) => UpdateRecordLabel());
        _recordTimer.Start();
        ShowToast("开始录像，正在等关键帧");
        _log($"开始录像：{file}");
    }

    private void OnSampleCaptured(byte[] data, long dts, int dur, bool key, int cto)
    {
        var recorder = _recorder;
        if (recorder == null) return;
        recorder.AddSample(data, dts, dur, key, cto);
        // 视频真正落盘之后才开 WAV：两边都从同一个关键帧起算，不会差出一截
        if (recorder.HasData) _wavRecorder?.EnsureStarted();
    }

    private void UpdateRecordLabel()
    {
        if (!IsCameraRecording) return;
        var started = _recorder?.StartedAtUtc;
        if (started == null)
        {
            CameraRecordLabel = "等待";
            return;
        }

        var span = DateTime.UtcNow - started.Value;
        CameraRecordLabel = span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}"
            : $"{span.Minutes:00}:{span.Seconds:00}";
    }

    private void StopRecording(bool notify)
    {
        _recordTimer?.Stop();
        _recordTimer = null;
        IsCameraRecording = false;
        CameraRecordLabel = "录像";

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
        catch (Exception ex) { _log($"录像收尾失败：{ex.GetBaseException().Message}"); }
        var error = recorder.LastError;
        recorder.Dispose();

        var wavPath = "";
        if (wav != null)
        {
            try { wavPath = wav.Finish(); }
            catch (Exception ex) { _log($"音频收尾失败：{ex.GetBaseException().Message}"); }
            if (!string.IsNullOrEmpty(wav.LastError)) _log(wav.LastError);
            wav.Dispose();
        }

        if (!string.IsNullOrEmpty(path))
        {
            var extra = string.IsNullOrEmpty(wavPath) ? "" : "（同名 .wav）";
            ShowToast("录像已保存：" + CameraCapturePaths.Shorten(path) + extra);
            _log($"录像已保存：{path}");
            if (!string.IsNullOrEmpty(wavPath)) _log($"音频已保存：{wavPath}");
        }
        else
        {
            // 视频没成，音频也别留成孤儿
            if (!string.IsNullOrEmpty(wavPath)) { try { File.Delete(wavPath); } catch { } }
            if (notify)
            {
                ShowToast(string.IsNullOrEmpty(error)
                    ? "这次没录到画面：还没等到关键帧就停了"
                    : "录像失败：" + error);
            }
        }
    }

    private void ShowToast(string text)
    {
        CameraCaptureToast = text;
        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer(TimeSpan.FromSeconds(4), DispatcherPriority.Normal, (_, _) =>
        {
            _toastTimer?.Stop();
            CameraCaptureToast = "";
        });
        _toastTimer.Start();
    }

    private string Stem() => CameraCapturePaths.FileStem(_device.Name);

    // ===== 解码 =====

    private void DecodeLoop(string url, CancellationTokenSource cts)
    {
        var token = cts.Token;
        var decoder = new CameraVideoDecoder(url, _device.LocalIp, _device.IsBatteryCamera);
        if (!decoder.Open(out var error))
        {
            Dispatcher.UIThread.Post(() =>
            {
                CameraLiveHint = $"打开画面失败：{error}";
                IsCameraLive = false;
                IsCameraConnecting = false;
                CameraLiveStatus = "未打开";
                StopHostPowerWatch();
                _log($"独立窗解码失败：{error}");
            });
            decoder.Dispose();
            return;
        }

        _decoder = decoder;
        var w = decoder.Width;
        var h = decoder.Height;
        var bgra = new byte[w * h * 4];
        var frames = 0;
        var audioStarted = false;
        var fpsWindow = DateTime.Now;

        Dispatcher.UIThread.Post(StartFramePump);

        while (!token.IsCancellationRequested)
        {
            if (!decoder.TryReadFrame(ref bgra, token)) break;

            // 第一帧出来说明画面源这边的流已经真跑起来了，这时再接声音才不会被打回
            if (!audioStarted) { audioStarted = true; StartAudio(token); }

            // 局域网标签：第一次立刻查，之后 10 秒一次
            Lan.Tick(_device.Did, _device.LocalIp);

            // 参数集里是编码高度（1088），真正解出来的画面往往裁到 1080：
            // 按实际尺寸裁掉下面那几行空数据，否则画面底部会挂一条杂色。
            var fw = decoder.Width;
            var fh = decoder.Height;
            if (fw > 0 && fh > 0 && (fw != w || fh != h))
            {
                w = fw;
                h = fh;
                Dispatcher.UIThread.Post(() => CameraLiveBadge = $"{w}×{h}");
            }

            lock (_frameLock)
            {
                var need = w * h * 4;
                if (_frameBuf == null || _frameBuf.Length != need) _frameBuf = new byte[need];
                Buffer.BlockCopy(bgra, 0, _frameBuf, 0, need);
                _frameWidth = w;
                _frameHeight = h;
                _frameDirty = true;
            }

            frames++;
            if ((DateTime.Now - fpsWindow).TotalSeconds >= 2)
            {
                var fps = frames / (DateTime.Now - fpsWindow).TotalSeconds;
                frames = 0;
                fpsWindow = DateTime.Now;
                var shown = $"{fps:F1}";
                Dispatcher.UIThread.Post(() =>
                {
                    CameraLiveBadge = $"{w}×{h} · {shown} fps";
                    CameraLiveStatus = "播放中";
                });
            }
        }

        decoder.Dispose();
        if (ReferenceEquals(_decoder, decoder)) _decoder = null;
        Dispatcher.UIThread.Post(() =>
        {
            if (token.IsCancellationRequested)
            {
                // 只收自己这一路：换镜头这类「停完立刻重开」的场景，新流已经挂上，
                // 旧线程晚到的收尾不能把新画面一起停掉
                if (ReferenceEquals(_cts, cts) && (IsCameraLive || IsCameraConnecting)) StopCore("");
            }
            else
            {
                // 画面断了声音也得跟着停：留着它，用户再点播放就新起一条，旧那条还在响，两层叠起来就是回声
                StopAudio();
                StopRecording(notify: true);
                CameraLiveHint = "画面中断：摄像机可能离线或网络断开。";
                IsCameraLive = false;
                IsCameraConnecting = false;
                CameraLiveStatus = "未打开";
                StopHostPowerWatch();
                _uiTimer?.Stop();
            }
        });
    }

    /// <summary>界面侧 25fps 取帧：只画最新一帧，解码再快也不会把消息队列灌满。</summary>
    private void StartFramePump()
    {
        _uiTimer?.Stop();
        _uiTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(40), DispatcherPriority.Render, (_, _) => PumpFrame());
        _uiTimer.Start();
    }

    private void PumpFrame()
    {
        if (!IsCameraLive) return;
        lock (_frameLock)
        {
            if (!_frameDirty || _frameBuf == null) return;
            _frameDirty = false;
            Blit(_frameBuf, _frameWidth, _frameHeight);
            _drawnFrames++;
            if (IsCameraConnecting) IsCameraConnecting = false;
        }
    }

    /// <summary>把一帧 BGRA 写进复用的 WriteableBitmap，再抖给 Image 重绘。</summary>
    private void Blit(byte[] bgra, int w, int h)
    {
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
                // 行宽正好对齐时一次拷完，省掉逐行调用
                Marshal.Copy(bgra, 0, fb.Address, rowBytes * h);
            }
            else
            {
                for (var y = 0; y < h; y++)
                {
                    Marshal.Copy(bgra, y * rowBytes, fb.Address + y * fb.RowBytes, rowBytes);
                }
            }
        }

        // 位图内容变了但实例没变：控件靠版本号知道要重画
        CameraLiveFrame = _bitmap;
        CameraFrameVersion++;
    }
}
