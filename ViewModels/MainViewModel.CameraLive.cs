// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Diagnostics;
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

namespace MiHomeHub.ViewModels;

/// <summary>
/// 摄像头内置画面：用程序自带的画面源取流、显卡硬解，直接把帧画进详情页。
/// 不弹浏览器、不调外部播放器，用户机器上不用预装任何东西。
/// </summary>
public partial class MainViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCameraPreviewVisible))]
    [NotifyPropertyChangedFor(nameof(CameraSoundAudible))]
    private bool _isCameraLive;

    /// <summary>
    /// 放大窗开着：画面交给那扇窗，抽屉里的小画面整块停住（只留一句提示），
    /// 同一路帧不再画两遍。关窗即停，要接着看再点播放。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCameraPreviewVisible))]
    [NotifyPropertyChangedFor(nameof(ShowCameraLoading))]
    private bool _isCameraTheater;

    /// <summary>小画面该不该画：播着、且没被放大窗接管。</summary>
    public bool IsCameraPreviewVisible => IsCameraLive && !IsCameraTheater;

    /// <summary>
    /// 小画面上的加载动效：放大窗接管时整块停掉，
    /// 否则点阵和「正在连接摄像机」会压在「画面已在独立窗口播放」上面。
    /// </summary>
    public bool ShowCameraLoading => IsCameraConnecting && !IsCameraTheater;

    /// <summary>还在等第一帧：界面上转圈，别先给一块黑。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCameraLoading))]
    private bool _isCameraConnecting;
    [ObservableProperty] private string _cameraWindowTitle = "实时画面";
    /// <summary>当前画面流里有没有音轨；没有时声音开关置灰，不假装能响。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraSoundLabel))]
    [NotifyPropertyChangedFor(nameof(CameraSoundAudible))]
    private bool _cameraSoundAvailable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraSoundLabel))]
    [NotifyPropertyChangedFor(nameof(CameraSoundAudible))]
    private bool _cameraSoundOn;

    /// <summary>声音接上了，但采到的几乎全是静音（多半是摄像机麦克风没开）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraSoundAudible))]
    private bool _cameraSoundSilent;

    /// <summary>
    /// 声音真的在出：画面播着、没静音、音轨接上了、采到的也不是一整片静音。
    /// 声音键只有这时候亮绿；「打开时就静音」的预置、音轨还没接上都只是普通图标色。
    /// </summary>
    public bool CameraSoundAudible =>
        IsCameraLive && CameraSoundOn && CameraSoundAvailable && !CameraSoundSilent;

    /// <summary>声音按钮上的字：接上了显示开 / 静音，没接上就还是「声音」。</summary>
    public string CameraSoundLabel => CameraSoundAvailable ? (CameraSoundOn ? "声音" : "静音") : "声音";
    [ObservableProperty] private string _cameraLiveStatus = "未打开";
    [ObservableProperty] private string _cameraLiveBadge = "";
    [ObservableProperty] private string _cameraLiveHint = "";
    [ObservableProperty] private IImage? _cameraLiveFrame;
    [ObservableProperty] private bool _cameraNeedHevc;
    /// <summary>每换一帧加一，给画面控件发重绘信号（同一个位图赋值不会自己触发重绘）。</summary>
    [ObservableProperty] private int _cameraFrameVersion;

    /// <summary>
    /// 详情页「实时画面」入口是否显示。macOS 走系统 VideoToolbox 解码，和 Windows 一样可用；
    /// 只有非摄像头设备不显示这个入口。
    /// </summary>
    public bool ShowCameraPanel => DrawerDevice is { IsCamera: true } && SupportsCameraLive;


    /// <summary>正在录像：按钮变红并走秒，顶栏同时亮 REC。</summary>
    [ObservableProperty] private bool _isCameraRecording;
    /// <summary>录像按钮上的字：没录是「录像」，录起来是已录时长；等关键帧时是「等待」。</summary>
    [ObservableProperty] private string _cameraRecordLabel = "录像";
    /// <summary>截图 / 录像的落盘结果，几秒后自动消失。</summary>
    [ObservableProperty] private string _cameraCaptureToast = "";

    /// <summary>云台方向键：抽屉、放大窗共用这一份（按住连发、松开停）。</summary>
    public CameraPtzPad Ptz { get; } = new();

    // ===== 本机电池：实时画面一直在收流、解码，靠电池撑着会很费电 =====

    /// <summary>跑程序的这台机器现在在用电池：监控画面上给一条醒目提示。</summary>
    [ObservableProperty] private bool _isHostPowerWarning;

    /// <summary>上面那条提示的正文（有电量就一起报剩余百分比）。</summary>
    [ObservableProperty] private string _hostPowerTip = "";

    private DispatcherTimer? _hostPowerTimer;

    /// <summary>开画面时查一次，之后每 45 秒对一次：插上 / 拔掉电源后提示能自己出现、自己消失。</summary>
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

    /// <summary>重新读一次电源状态；没电池的台式机永远不提示。</summary>
    private void RefreshHostPower()
    {
        // 先按缓存落一次，再让后台读一遍，读完回 UI 线程刷新（macOS 读 pmset 不能压主线程）
        ApplyHostPower();
        HostPower.RefreshAsync(() => Dispatcher.UIThread.Post(ApplyHostPower));
    }

    private void ApplyHostPower()
    {
        IsHostPowerWarning = HostPower.IsPowerWarning;
        HostPowerTip = IsHostPowerWarning ? HostPower.Tip : "";
        OnPropertyChanged(nameof(ShowPowerWarn));
        OnPropertyChanged(nameof(PowerWarnText));
    }

    /// <summary>
    /// 详情页 / 独立窗那条耗电提示：先报设备自己的电池（电池摄像机、门铃），
    /// 设备是插电的才轮到「这台电脑在用电池」。
    /// </summary>
    public bool ShowPowerWarn => DrawerDevice?.IsBatteryCamera == true || IsHostPowerWarning;

    public string PowerWarnText => DrawerDevice?.IsBatteryCamera == true
        ? DrawerDevice.BatteryCameraTip
        : IsHostPowerWarning ? HostPowerTip : "";

    partial void OnDrawerDeviceChanged(MijiaDevice? value)
    {
        OnPropertyChanged(nameof(ShowCameraPanel));
        OnPropertyChanged(nameof(ShowPowerWarn));
        OnPropertyChanged(nameof(PowerWarnText));
    }

    /// <summary>鼠标在监控画面里：云台方向键只在这时浮现。</summary>
    public bool IsCameraHover
    {
        get => Ptz.Hover;
        set => Ptz.Hover = value;
    }

    /// <summary>画面播没在播决定方向键有没有会话可用；播起来 / 停下时同步给方向盘。</summary>
    partial void OnIsCameraLiveChanged(bool value) => Ptz.SetLive(value);

    /// <summary>设置页显示的保存位置：没改过就写默认说明，改过就铺完整路径。</summary>
    public string CameraCaptureDirDisplay => string.IsNullOrEmpty(AppSettingsStore.CameraCaptureDir)
        ? "默认：截图进「图片\\MiHomeHub」，录像进「视频\\MiHomeHub」"
        : AppSettingsStore.CameraCaptureDir;

    public bool HasCustomCameraCaptureDir => !string.IsNullOrEmpty(AppSettingsStore.CameraCaptureDir);

    /// <summary>设置里选了新目录：截图和录像都改存这里，下一次落盘立即生效。</summary>
    public void SetCameraCaptureDir(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return;
        AppSettingsStore.SetCameraCaptureDir(dir);
        OnPropertyChanged(nameof(CameraCaptureDirDisplay));
        OnPropertyChanged(nameof(HasCustomCameraCaptureDir));
        Log($"摄像头截图 / 录像保存位置：{dir}");
    }

    /// <summary>恢复默认：截图回图片文件夹、录像回视频文件夹。</summary>
    public void ResetCameraCaptureDir()
    {
        AppSettingsStore.SetCameraCaptureDir("");
        OnPropertyChanged(nameof(CameraCaptureDirDisplay));
        OnPropertyChanged(nameof(HasCustomCameraCaptureDir));
        Log("摄像头截图 / 录像保存位置已恢复默认");
    }

    private CameraVideoDecoder? _cameraDecoder;
    private CameraAudioSource? _cameraAudio;
    private CameraAudioPlayer? _audioPlayer;
    private CameraMp4Recorder? _cameraRecorder;
    private CameraWavRecorder? _cameraWavRecorder;
    private DispatcherTimer? _cameraRecordTimer;
    private DispatcherTimer? _cameraToastTimer;
    private string _cameraStreamDid = "";
    /// <summary>这一路有没有音轨：触屏音箱的摄像头只有画面，别去接声音空转重试。</summary>
    private bool _cameraStreamVideoOnly;
    private CancellationTokenSource? _cameraCts;
    private WriteableBitmap? _cameraBitmap;
    private int _cameraBitmapWidth;
    private int _cameraBitmapHeight;

    // 解码线程与界面之间只留最新一帧：界面慢就丢帧，不排队。
    private readonly object _frameLock = new();
    private byte[]? _frameBuf;
    private int _frameWidth;
    private int _frameHeight;
    private bool _frameDirty;
    private DispatcherTimer? _uiTimer;
    private int _drawnFrames;

    /// <summary>在内置页面里直接播放当前抽屉里的摄像头。</summary>
    [RelayCommand]
    private async Task StartCameraLive()
    {
        if (DrawerDevice is not { IsCamera: true } d) return;
        if (IsCameraLive) return;

        CameraNeedHevc = false;
        IsCameraLive = true;
        IsCameraConnecting = true;
        CameraLiveStatus = "正在连接…";
        CameraLiveBadge = "";
        CameraLiveHint = "";
        // 这台电脑要用电池撑一路实时画面：把耗电提示挂上，插拔电源自动跟着变
        StartHostPowerWatch();
        Log($"{d.Name} 开始连接内置画面");

        var ensure = await CameraGo2Rtc.EnsureAsync(d).ConfigureAwait(true);
        if (!ensure.ok)
        {
            CameraLiveHint = ensure.error;
            IsCameraLive = false;
            Log($"{d.Name} 内置画面失败：{ensure.error}");
            return;
        }

        _cameraStreamDid = d.Did;
        _cameraStreamVideoOnly = d.IsCameraVideoOnly || !CameraGo2Rtc.AudioAvailableFor(d);
        // 云台：这台要不要方向键按它自己的选择，会话要等画面源握手完才有，播起来置 Live
        Ptz.Configure(d);
        var url = $"{ensure.baseUrl}/api/stream.mp4?src={Uri.EscapeDataString(d.Did)}";
        _cameraCts = new CancellationTokenSource();
        var token = _cameraCts.Token;

        var thread = new Thread(() => DecodeLoop(url, token))
        {
            IsBackground = true,
            Name = "CameraLiveDecode",
        };
        // Media Foundation 必须在 MTA 线程上跑，主线程是 STA 会卡在消息泵上。
        // macOS 没有 COM 公寓模型，调 SetApartmentState 直接抛 PlatformNotSupportedException，
        // 那里用系统 VideoToolbox 解，普通后台线程就够。
        if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    [RelayCommand]
    private void StopCameraLive()
    {
        StopCameraLiveCore("");
    }

    /// <summary>放到独立窗口里看：没在播也先把画面拉起来，再开窗。</summary>
    [RelayCommand]
    private async Task OpenCameraPlayerWindow()
    {
        if (DrawerDevice is not { IsCamera: true } d) return;
        CameraWindowTitle = $"{d.Name} · 实时画面";
        // 抽屉里没打开画面也允许放大看：先连上，连不上就不用开一个空窗
        if (!IsCameraLive && !IsCameraConnecting) await StartCameraLive();
        if (!IsCameraLive && !IsCameraConnecting) return;
        CameraPlayerHost.Open(this);
    }

    /// <summary>用户把放大窗关掉：这一路直接停下，抽屉里的小画面不接着播。</summary>
    public void StopCameraFromPlayerWindow()
    {
        if (IsCameraLive || IsCameraConnecting) StopCameraLiveCore("");
    }

    /// <summary>
    /// 声音单独走内置画面源的 RTSP：mp4 里只有视频，音频是那条 PCMA/16000 轨。
    /// 起不来就静默降级，画面不受影响。
    /// </summary>
    private void StartCameraAudio()
    {
        if (_cameraStreamVideoOnly) return;
        var rtsp = CameraGo2Rtc.RtspUrl;
        var name = _cameraStreamDid;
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
            var candidate = new CameraAudioSource();
            candidate.Pcm += pcm =>
            {
                _cameraWavRecorder?.AddPcm(pcm);
                player.Add(pcm);
                silentSamples += pcm.Length / 2;
                for (var i = 0; i + 1 < pcm.Length; i += 2)
                {
                    var v = Math.Abs(BitConverter.ToInt16(pcm, i));
                    if (v > silentPeak) silentPeak = v;
                }
                // 一直盯着峰值：先静、后来又出声的（刚接上时头两秒常是空的），提示要自己撤掉
                if (silentCleared && silentChecked && silentPeak > 900)
                {
                    silentCleared = false;
                    Dispatcher.UIThread.Post(() => CameraSoundSilent = false);
                }
                if (silentChecked || silentSamples < 16000 * 5) return;
                silentChecked = true;
                // 5 秒几乎全静音：多半是摄像头那头麦克风没开，不是我们没解出来
                if (silentPeak < 400) Dispatcher.UIThread.Post(() => CameraSoundSilent = true);
            };
            if (candidate.Start(rtsp, name, out error))
            {
                source = candidate;
                break;
            }
            candidate.Dispose();
            Log($"声音第 {attempt + 1} 次没接上：{error}");
        }

        if (source == null)
        {
            player.Dispose();
            return;
        }

        _cameraAudio = source;
        _audioPlayer = player;
        Dispatcher.UIThread.Post(() =>
        {
            CameraSoundAvailable = true;
            // 默认静音：谁也不想打开监控就被屋里说话声顶一下；想听就点一下「声音」
            CameraSoundOn = !CameraMuteOnOpen;
            player.Muted = CameraMuteOnOpen;
        });
    }

    /// <summary>「打开时静音」这个偏好本身：只影响下次起声音，不打断正在播的现场。</summary>
    [RelayCommand]
    private void ToggleCameraMuteOnOpen()
    {
        CameraMuteOnOpen = !CameraMuteOnOpen;
        Log(CameraMuteOnOpen ? "打开画面时默认静音" : "打开画面时直接出声");
    }
    /// <summary>声音开关：接上了就真出声 / 真静音，没接上就置灰。</summary>
    [RelayCommand]
    private void ToggleCameraSound()
    {
        if (!CameraSoundAvailable || _audioPlayer == null) return;
        CameraSoundOn = !CameraSoundOn;
        _audioPlayer.Muted = !CameraSoundOn;
        Log(CameraSoundOn ? "摄像机声音：开" : "摄像机声音：静音");
    }

    /// <summary>截图：直接把界面上正在显示的那一帧存成 PNG，不重新取流。</summary>
    [RelayCommand]
    private void TakeCameraSnapshot()
    {
        if (!IsCameraLive) return;
        if (_cameraBitmap == null || _cameraBitmapWidth <= 0 || _cameraBitmapHeight <= 0)
        {
            ShowCameraCaptureToast("画面还没出来，等一两秒再截");
            return;
        }

        var dir = CameraPicturesDir();
        var file = Path.Combine(dir, $"{CameraFileStem()}_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");
        try
        {
            Directory.CreateDirectory(dir);
            _cameraBitmap.Save(file);
            ShowCameraCaptureToast("截图已保存：" + ShortenCapturePath(file));
            Log($"截图已保存：{file}");
        }
        catch (Exception ex)
        {
            ShowCameraCaptureToast("截图失败：" + ex.GetBaseException().Message);
            Log($"截图失败：{ex.GetBaseException().Message}");
        }
    }

    /// <summary>录像开关：开是把实时流里已经拆好的采样原样封成 MP4，关就收尾落盘。</summary>
    [RelayCommand]
    private void ToggleCameraRecording()
    {
        if (IsCameraRecording)
        {
            StopCameraRecording(notify: true);
            return;
        }
        StartCameraRecording();
    }

    private void StartCameraRecording()
    {
        if (!IsCameraLive)
        {
            ShowCameraCaptureToast("先打开实时画面，再开始录像");
            return;
        }
        if (_cameraRecorder != null) return;

        var decoder = _cameraDecoder;
        if (decoder == null)
        {
            ShowCameraCaptureToast("画面还在连接，稍等一下再录");
            return;
        }

        var w = _cameraBitmapWidth > 0 ? _cameraBitmapWidth : decoder.Width;
        var h = _cameraBitmapHeight > 0 ? _cameraBitmapHeight : decoder.Height;
        var dir = CameraVideosDir();
        var stem = $"{CameraFileStem()}_{DateTime.Now:yyyyMMdd_HHmmss_fff}";
        var file = Path.Combine(dir, stem + ".mp4");

        var recorder = new CameraMp4Recorder();
        if (!recorder.Start(file, decoder.Codec, decoder.Extradata, w, h, decoder.Timescale, out var error))
        {
            recorder.Dispose();
            ShowCameraCaptureToast("录像没打开：" + error);
            Log($"录像没打开：{error}");
            return;
        }

        _cameraRecorder = recorder;
        // 画面没有音轨的摄像头不建 WAV；有声音的等视频真正开始时再开文件
        if (!_cameraStreamVideoOnly)
            _cameraWavRecorder = new CameraWavRecorder(Path.Combine(dir, stem + ".wav"));
        decoder.SampleCaptured += OnCameraSampleCaptured;
        IsCameraRecording = true;
        CameraRecordLabel = "等待";
        _cameraRecordTimer?.Stop();
        _cameraRecordTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal, (_, _) => UpdateCameraRecordLabel());
        _cameraRecordTimer.Start();
        ShowCameraCaptureToast("开始录像，正在等关键帧");
        Log($"开始录像：{file}");
    }

    private void OnCameraSampleCaptured(byte[] data, long dts, int dur, bool key, int cto)
    {
        var recorder = _cameraRecorder;
        if (recorder == null) return;
        recorder.AddSample(data, dts, dur, key, cto);
        // 视频真正落盘之后才开 WAV：两边都从同一个关键帧起算，不会差出一截
        if (recorder.HasData) _cameraWavRecorder?.EnsureStarted();
    }

    private void UpdateCameraRecordLabel()
    {
        if (!IsCameraRecording) return;
        var started = _cameraRecorder?.StartedAtUtc;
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

    /// <summary>停止并收尾。停实时画面时静默收尾，不弹「没录到画面」。</summary>
    private void StopCameraRecording(bool notify)
    {
        _cameraRecordTimer?.Stop();
        _cameraRecordTimer = null;
        IsCameraRecording = false;
        CameraRecordLabel = "录像";

        var decoder = _cameraDecoder;
        if (decoder != null) decoder.SampleCaptured -= OnCameraSampleCaptured;

        var recorder = _cameraRecorder;
        _cameraRecorder = null;
        var wav = _cameraWavRecorder;
        _cameraWavRecorder = null;

        if (recorder == null)
        {
            wav?.Dispose();
            return;
        }

        var path = "";
        try { path = recorder.Finish(); }
        catch (Exception ex) { Log($"录像收尾失败：{ex.GetBaseException().Message}"); }
        var error = recorder.LastError;
        recorder.Dispose();

        var wavPath = "";
        if (wav != null)
        {
            try { wavPath = wav.Finish(); }
            catch (Exception ex) { Log($"音频收尾失败：{ex.GetBaseException().Message}"); }
            if (!string.IsNullOrEmpty(wav.LastError)) Log(wav.LastError);
            wav.Dispose();
        }

        if (!string.IsNullOrEmpty(path))
        {
            var extra = string.IsNullOrEmpty(wavPath) ? "" : "（同名 .wav）";
            ShowCameraCaptureToast("录像已保存：" + ShortenCapturePath(path) + extra);
            Log($"录像已保存：{path}");
            if (!string.IsNullOrEmpty(wavPath)) Log($"音频已保存：{wavPath}");
        }
        else
        {
            // 视频没成，音频也别留成孤儿
            if (!string.IsNullOrEmpty(wavPath)) { try { File.Delete(wavPath); } catch { } }
            if (notify)
            {
                ShowCameraCaptureToast(string.IsNullOrEmpty(error)
                    ? "这次没录到画面：还没等到关键帧就停了"
                    : "录像失败：" + error);
            }
        }
    }

    /// <summary>落盘提示：抽屉与放大窗共用一条，4 秒后自动收掉。</summary>
    private void ShowCameraCaptureToast(string text)
    {
        CameraCaptureToast = text;
        _cameraToastTimer?.Stop();
        _cameraToastTimer = new DispatcherTimer(TimeSpan.FromSeconds(4), DispatcherPriority.Normal, (_, _) =>
        {
            _cameraToastTimer?.Stop();
            CameraCaptureToast = "";
        });
        _cameraToastTimer.Start();
    }

    /// <summary>文件名用设备名，但 Windows 不认的字符统一换掉。</summary>
    private string CameraFileStem()
        => CameraCapturePaths.FileStem(DrawerDevice?.Name);

    private static string CameraPicturesDir() => CameraCapturePaths.PicturesDir();

    private static string CameraVideosDir() => CameraCapturePaths.VideosDir();

    /// <summary>提示里不铺全路径，系统文件夹换成「图片 / 视频」开头。</summary>
    private static string ShortenCapturePath(string path) => CameraCapturePaths.Shorten(path);

    /// <summary>缺组件时把用户带到商店那一页，装完回来自动按新状态重新连。</summary>
    [RelayCommand]
    private void OpenCameraHevcInstall()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-windows-store://search/?query=HEVC%20video%20extensions")
            {
                UseShellExecute = true,
            });
            CameraLiveHint = "已打开商店的 HEVC 组件页。装完回到这里点「重试」，会自动重新检测。";
            Log("已打开商店的 HEVC 组件页");
        }
        catch (Exception ex)
        {
            CameraLiveHint = $"打开商店失败（{ex.GetBaseException().Message}）：可在商店里搜「HEVC 视频扩展」手动安装。";
            Log($"打开商店失败：{ex.GetBaseException().Message}");
        }
    }

    /// <summary>退出程序前收尾：正录着的文件要补 moov，否则成片打不开。</summary>
    public void StopCameraForShutdown()
    {
        if (IsCameraLive) StopCameraLiveCore("已停止内置画面");
    }

    private void StopCameraLiveCore(string hint)
    {
        // 只停动作，不动「这台要不要方向键」的选择：用户下次播放还按他自己的设置来
        Ptz.Stop();
        StopHostPowerWatch();
        try { _cameraCts?.Cancel(); } catch { }
        StopCameraRecording(notify: false);
        try { _cameraAudio?.Dispose(); } catch { }
        try { _audioPlayer?.Dispose(); } catch { }
        _cameraAudio = null;
        _audioPlayer = null;
        _cameraStreamVideoOnly = false;
        CameraSoundAvailable = false;
        CameraSoundOn = false;
        CameraSoundSilent = false;
        _cameraCts?.Dispose();
        _cameraCts = null;
        _uiTimer?.Stop();
        _uiTimer = null;
        IsCameraLive = false;
        IsCameraConnecting = false;
        CameraLiveStatus = "未打开";
        CameraLiveBadge = "";
        CameraLiveFrame = null;
        CameraPlayerHost.Close();
        _cameraBitmap = null;
        _cameraBitmapWidth = 0;
        _cameraBitmapHeight = 0;
        lock (_frameLock)
        {
            _frameBuf = null;
            _frameDirty = false;
        }
        CameraLiveHint = hint;
    }

    /// <summary>
    /// 解码线程：解出来的帧先放进一块暂存，再由界面按自己的节奏取最新的那一帧。
    /// 界面慢的时候直接丢中间帧，不会把过期的帧堆在消息队列里越积越久。
    /// </summary>
    private void DecodeLoop(string url, CancellationToken token)
    {
        var decoder = new CameraVideoDecoder(url);
        if (!decoder.Open(out var error))
        {
            Dispatcher.UIThread.Post(() =>
            {
                CameraLiveHint = $"打开画面失败：{error}";
                IsCameraLive = false;
                Log($"内置画面解码失败：{error}");
            });
            decoder.Dispose();
            return;
        }

        _cameraDecoder = decoder;
        int w = decoder.Width, h = decoder.Height;
        var bgra = new byte[w * h * 4];
        var frames = 0;
        var audioStarted = false;
        var fpsWindow = DateTime.Now;

        Dispatcher.UIThread.Post(StartFramePump);

        while (!token.IsCancellationRequested)
        {
            if (!decoder.TryReadFrame(ref bgra, token)) break;

            // 第一帧出来说明画面源这边的流已经真跑起来了，这时再接声音才不会被打回
            if (!audioStarted) { audioStarted = true; StartCameraAudio(); }

            // 参数集里是编码高度（1088），真正解出来的画面往往裁到 1080：
            // 按实际尺寸裁掉下面那几行空数据，否则预览底部会挂一条杂色。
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
                var drawn = Volatile.Read(ref _drawnFrames);
                Dispatcher.UIThread.Post(() =>
                {
                    CameraLiveBadge = $"{w}×{h} · {shown} fps";
                    CameraLiveStatus = "播放中";
                });
            }
        }

        decoder.Dispose();
        if (ReferenceEquals(_cameraDecoder, decoder)) _cameraDecoder = null;
        Dispatcher.UIThread.Post(() =>
        {
            if (token.IsCancellationRequested)
            {
                if (IsCameraLive) StopCameraLiveCore("");
            }
            else
            {
                StopCameraRecording(notify: true);
                CameraLiveHint = "画面中断：摄像机可能离线或网络断开。";
                IsCameraLive = false;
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
            BlitCore(_frameBuf, _frameWidth, _frameHeight);
            _drawnFrames++;
            if (IsCameraConnecting) IsCameraConnecting = false;
        }
    }

    /// <summary>把一帧 BGRA 写进复用的 WriteableBitmap，再抖给 Image 重绘。</summary>
    private void BlitCore(byte[] bgra, int w, int h)
    {
        if (_cameraBitmap == null || _cameraBitmapWidth != w || _cameraBitmapHeight != h)
        {
            _cameraBitmap = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Premul);
            _cameraBitmapWidth = w;
            _cameraBitmapHeight = h;
        }

        using (var fb = _cameraBitmap.Lock())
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
        CameraLiveFrame = _cameraBitmap;
        CameraFrameVersion++;
    }
}
