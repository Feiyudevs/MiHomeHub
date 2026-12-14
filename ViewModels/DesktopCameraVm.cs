// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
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
using MiHomeHub.Services.Windows;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 桌面监控分区：一张 16:9 的摄像头实时画面。
/// 看哪台由模型里的 <c>CameraDid</c> 决定（留空 = 跟随设置里选中的那台）；
/// 同一张桌面上可以摆多块监控卡，各钉一台、互不干扰。
/// 解码复用随包内置的画面源与软解（go2rtc + libde265），
/// 不依赖 ffmpeg / 外置播放器 / 系统 HEVC 组件。
///
/// 画面只在分区真正展开、挂上可视树时才取流：折叠 / 收起分区就停流，
/// 免得一块看不见的卡片在后台一直占着解码线程。点画面开详情，详情里能听声音、看大画面。
/// </summary>
public partial class DesktopCameraVm : DesktopZoneVm
{
    /// <summary>解码线程与界面之间只留最新一帧：界面慢就丢帧，不排队。</summary>
    private readonly object _frameLock = new();

    private MijiaDevice? _camera;
    private MijiaDevice? _subscribed;

    private CameraVideoDecoder? _decoder;
    private CancellationTokenSource? _cts;
    private byte[]? _frameBuf;
    private int _frameWidth;
    private int _frameHeight;
    private bool _frameDirty;
    private DispatcherTimer? _uiTimer;
    private WriteableBitmap? _bitmap;
    private int _bitmapWidth;
    private int _bitmapHeight;

    /// <summary>每次取流 +1：换摄像头 / 停止 / 重试时，旧那一路的回调靠它作废。</summary>
    private int _generation;

    /// <summary>面板是否挂在可视树上（折叠会把内容整棵卸掉，那就该停流）。</summary>
    private bool _attached;

    /// <summary>同时有几个宿主在看这一路（桌面卡 / 放大窗）：归零才真正停流。</summary>
    private int _attachHolders;

    /// <summary>
    /// 用户点过「播放」：启动时不自动取流（一块桌面上真的解一路 1080p 是实打实的开销），
    /// 只有点过播放之后，折叠再展开才会接着播。
    /// </summary>
    private bool _wantLive;

    // ===== 云台方向键（和详情抽屉、详情页放大窗共用 CameraPtzPad）=====
    public CameraPtzPad Ptz { get; } = new();

    // ===== 声音（走内置画面源的 RTSP 音频轨，与详情页同一套）=====
    private CameraAudioSource? _audioSource;
    private CameraAudioPlayer? _audioPlayer;

    // ===== 对讲（点击开关） =====
    private CameraTalkSession? _talk;
    private CameraTalkSession? _talkPending;
    private DispatcherTimer? _talkFirstFrameTimer;

    [ObservableProperty] private bool _canTalk;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TalkLabel))]
    private bool _isTalking;

    [ObservableProperty] private string _talkHint = "";

    public bool TalkSupported => _camera?.IsCameraTalkSupported == true;
    public string TalkLabel => IsTalking ? "结束对讲" : "对讲";

    /// <summary>
    /// 用户在这张卡上点声音键定下的意愿；null＝还没点过，开播时按设置里的「打开时静音」来。
    /// 选择按设备 did 落盘，重启 / 换设备后按上次的样子还原。
    /// </summary>
    private bool? _soundWanted;

    /// <summary>把当前设备的声音选择写进本机偏好。</summary>
    private void PersistSoundOn()
    {
        var did = _camera?.Did;
        if (string.IsNullOrEmpty(did)) return;
        AppSettingsStore.SetDesktopCameraSoundOn(did, SoundOn);
    }

    /// <summary>按当前设备已存的声音偏好还原；没存过就回落到全局「打开时静音」。</summary>
    private void RestoreSoundForCamera()
    {
        var did = _camera?.Did;
        _soundWanted = !string.IsNullOrEmpty(did) ? AppSettingsStore.GetDesktopCameraSoundOn(did) : null;
        SoundOn = _soundWanted ?? !Main.CameraMuteOnOpen;
    }

    // ===== 截图 / 录像（与详情页共用同一套 PNG、MP4、WAV 落盘组件）=====
    private CameraMp4Recorder? _cameraRecorder;
    private CameraWavRecorder? _cameraWavRecorder;
    private DispatcherTimer? _recordTimer;
    private DispatcherTimer? _toastTimer;

    public DesktopCameraVm(MainViewModel main, DesktopGroupModel model)
        : base(main, model)
    {
        Ptz.Log = main.Log;
        main.PropertyChanged += OnMainChanged;
        // 同一个摄像头的独立窗开 / 关都要回到这张卡：开了就让位，关了接着播
        CameraPlayerHost.Changed += OnPlayerWindowChanged;
        LoadDevices();
        RefreshAppearance();
        // 声音键先按这台设备上次的选择落一次；没存过才回落到全局「打开时静音」
        RestoreSoundForCamera();
        // 卡还没点播放也先把电源状态摸一次：这台电脑在用电池时，展开卡就该看到提示
        RefreshHostPower();
        // 刚建卡时这台可能已经有窗开着（比如先在详情里点过放大）
        SyncWithPlayerWindow();
    }

    protected override string DangerText => "关闭监控分区";

    protected override string DangerConfirmText => "确认关闭？";

    public override string EmptyHint => "家里没有可查看的摄像头";

    /// <summary>首拉还没结束、摄像头还没认出来：这段是「还没数据」，不是「家里没摄像头」。</summary>
    public bool IsLoading => _camera == null && Main.SyncPending;

    public override bool IsEmpty => !IsLoading && _camera == null;

    /// <summary>右上角兜底的分区菜单：没有可看的摄像头时用；有摄像头时菜单在身份行最右。</summary>
    public bool ShowCornerMenu => !ShowControls && !IsLoading;

    // ===== 换摄像头 =====

    /// <summary>这块卡可切换的摄像头。每块卡各自一份，选中态互不串。</summary>
    public ObservableCollection<CameraPickItem> CameraPicks { get; } = new();

    /// <summary>多于一台才给下拉：只有一台时点身份行还是回到详情。</summary>
    public bool ShowCameraPicker => CameraPicks.Count > 1;

    public string CameraPickTip => ShowCameraPicker ? "切换摄像头" : "打开监控详情";

    // ===== 绑定面 =====

    public MijiaDevice? Camera => _camera;

    public bool ShowControls => _camera != null;

    public string CameraName => _camera?.Name ?? "未选择摄像头";

    /// <summary>名称左边的房间标注；未分配房间就不显示。</summary>
    public string? CameraRoom => _camera is { } d && !string.IsNullOrWhiteSpace(d.RoomName) && d.RoomName != "未分配房间"
        ? d.RoomName
        : null;

    /// <summary>副标题只报设备在不在线，取流进度另有一行。</summary>
    public string CameraMeta => _camera is { IsOnline: false } ? "离线" : "在线";

    public bool IsOnline => _camera?.IsOnline ?? false;

    // ===== 耗电提示：被看的是电池设备 / 这台电脑自己在用电池 =====

    /// <summary>这块卡盯着的摄像机是电池供电的（电池摄像机、门铃、门锁猫眼）。</summary>
    public bool IsBatteryCamera => _camera?.IsBatteryCamera == true;

    /// <summary>跑程序的这台机器正靠电池撑着。</summary>
    [ObservableProperty] private bool _isHostPowerWarning;

    /// <summary>本机电池那条提示的正文（有电量就一起报）。</summary>
    [ObservableProperty] private string _hostPowerTip = "";

    /// <summary>
    /// 卡面上要挂的那条耗电提示：先报摄像机自己的电池（最直接、最费的就是它），
    /// 摄像机是插电的才轮到「这台电脑在用电池」。两种都不是就整条收起。
    /// 只在真在看画面时才挂：停掉之后「看完请停止」这句话已经没有对象，
    /// 留着反而占了画面右上角那块最显眼的位置。
    /// </summary>
    public bool ShowPowerWarn => (IsBatteryCamera || IsHostPowerWarning) && IsStreaming;

    public string PowerWarnText => IsBatteryCamera
        ? (_camera?.BatteryCameraTip ?? "")
        : IsHostPowerWarning ? HostPowerTip : "";

    private DispatcherTimer? _hostPowerTimer;

    /// <summary>开播时查一次，之后每 45 秒对一次：插拔电源后提示能自己出现、自己消失。</summary>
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

    // ===== 画面状态 =====

    /// <summary>画面已经解出帧、正在播。</summary>
    [ObservableProperty] private bool _isLive;

    /// <summary>这一路的实时画面在局域网里直连传输：LIVE 角标旁挂「局域网」。</summary>
    [ObservableProperty] private bool _isLan;
    /// <summary>画面源已经给出取流路径：没给之前不标云端，免得先闪一下。</summary>
    [ObservableProperty] private bool _isLanKnown;
    /// <summary>出图后确认不是局域网直连，标「云端」。</summary>
    public bool IsCloud => IsLive && IsLanKnown && !IsLan;
    partial void OnIsLanChanged(bool value) => OnPropertyChanged(nameof(IsCloud));
    partial void OnIsLanKnownChanged(bool value) => OnPropertyChanged(nameof(IsCloud));
    private CameraLanProbe? _lanProbe;
    private CameraLanProbe Lan => _lanProbe ??= new CameraLanProbe(v => Dispatcher.UIThread.Post(() =>
    {
        IsLan = v;
        IsLanKnown = true;
    }));

    /// <summary>还在等第一帧：画面上转圈，别先给一块黑。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowLoading))]
    private bool _isConnecting;

    [ObservableProperty] private string _liveStatus = "未播放";

    /// <summary>取流失败 / 中断的原因；有值时画面上直接给一句人话 + 重试。</summary>
    [ObservableProperty] private string _liveHint = "";

    [ObservableProperty] private IImage? _liveFrame;

    /// <summary>每换一帧加一，给画面控件发重绘信号（同一个位图赋值不会自己触发重绘）。</summary>
    [ObservableProperty] private int _frameVersion;

    /// <summary>流里有音轨、声音通路接上了：只用来描述现状，不再决定声音键能不能点。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SoundLabel))]
    private bool _soundAvailable;

    /// <summary>
    /// 要不要出声：播着就是现在出不出声，没开播就是「下次打开画面播不播声音」的预置。
    /// 没播的时候不清零，用户提前定下的选择一直留着。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SoundLabel))]
    [NotifyPropertyChangedFor(nameof(SoundTip))]
    private bool _soundOn;

    /// <summary>最近一次收到音频包的时刻（Environment.TickCount64），用来判断声音是不是真的在出。</summary>
    private long _lastAudioTick;

    /// <summary>
    /// 声音真的在出：画面播着、没静音、音轨还在一包包送数据。
    /// 声音键只有这时候才亮绿——「下次开播要出声」的预置、静音、音轨还没接上都只是普通图标色。
    /// </summary>
    [ObservableProperty] private bool _soundLive;

    /// <summary>
    /// 声音键永远能点，只按设备有没有声音通路决定：家庭屏这类没有音频回传的才置灰，
    /// 跟画面开没开、音轨接没接上无关——不开播时点的就是下次开播的选择。
    /// </summary>
    public bool CanToggleSound => _camera is { IsCameraVideoOnly: false };

    /// <summary>
    /// 身份行上的云台开关：这台是摄像头就露出来。型号认不全，开不开由用户自己定，
    /// 和详情页标题行那一枚是同一个开关（选择按 did 记在本机，两边同步）。
    /// </summary>
    public bool CanTogglePtz => _camera is { IsCamera: true };

    /// <summary>声音键的悬停说明：没开播说的是「打开时播不播」，播着说的是当场切。</summary>
    public string SoundTip => !CanToggleSound
        ? "这台设备没有声音通路"
        : SoundOn
            ? (IsStreaming ? "现在出声，点一下静音" : "打开画面时出声，点一下改成静音")
            : (IsStreaming ? "现在静音，点一下出声" : "打开画面时静音，点一下改成出声");

    /// <summary>声音键上的字：有声音通路就按预置状态写「声音 / 静音」。</summary>
    public string SoundLabel => CanToggleSound ? (SoundOn ? "声音" : "静音") : "声音";

    /// <summary>正在录像：放大窗顶栏亮 REC，按钮变红并走秒。</summary>
    [ObservableProperty] private bool _isCameraRecording;

    /// <summary>录像按钮上的字：没录是「录像」，录起来是已录时长；等关键帧时是「等待」。</summary>
    [ObservableProperty] private string _cameraRecordLabel = "录像";

    /// <summary>截图 / 录像的落盘提示，放大窗左下角浮几秒。</summary>
    [ObservableProperty] private string _cameraCaptureToast = "";

    public bool HasLiveHint => LiveHint.Length > 0;

    partial void OnLiveHintChanged(string value)
    {
        OnPropertyChanged(nameof(HasLiveHint));
        OnPropertyChanged(nameof(ShowPlayPrompt));
        OnPropertyChanged(nameof(ShowFailure));
    }

    /// <summary>画面没开也没在连：显示占位。</summary>
    public bool ShowPlaceholder => !IsLive && !IsConnecting;

    /// <summary>
    /// 还没开播（启动后 / 手动停止后）：占位上给一枚播放键。
    /// 独立窗接管时不给：这块已经交给窗了，画面中间只留一句「关掉窗后点播放」，
    /// 再叠一层播放键和「已暂停」就跟那句话糊在一起了。
    /// </summary>
    public bool ShowPlayPrompt => ShowPlaceholder && !HasLiveHint && !IsTheater;

    /// <summary>取流失败 / 中断：占位上给原因与重试。</summary>
    public bool ShowFailure => ShowPlaceholder && HasLiveHint;

    /// <summary>播放键下面那句话：从没开过是「点击查看」，手动停过是「已暂停」。</summary>
    public string PlayPrompt => LiveStatus == "已暂停" ? "已暂停，点播放继续" : "点击查看实时画面";

    partial void OnLiveStatusChanged(string value) => OnPropertyChanged(nameof(PlayPrompt));

    partial void OnIsLiveChanged(bool value)
    {
        // 画面一断就没有「正在出声」这回事：喇叭键立刻回到普通图标色，别留着一颗绿键
        if (!value) SoundLive = false;
        NotifyPlaceholder();
        Ptz.SetLive(value);
        OnPropertyChanged(nameof(IsPreviewVisible));
        OnPropertyChanged(nameof(IsCloud));
        RefreshTalkState();
    }

    partial void OnIsConnectingChanged(bool value)
    {
        NotifyPlaceholder();
        RefreshTalkState();
    }

    private void RefreshTalkState()
    {
        CanTalk = TalkSupported && IsLive && !IsConnecting;
        if (!CanTalk && IsTalking) StopTalkCore("画面已停止，对讲已结束");
    }

    /// <summary>正在播或在连：控制行里的主键换成「停止」。</summary>
    public bool IsStreaming => IsLive || IsConnecting;

    /// <summary>独立窗里那颗播放键上的字。</summary>
    public string PlayButtonLabel => IsStreaming ? "停止" : "播放";

    private void NotifyPlaceholder()
    {
        OnPropertyChanged(nameof(ShowPlaceholder));
        OnPropertyChanged(nameof(ShowPlayPrompt));
        OnPropertyChanged(nameof(ShowFailure));
        OnPropertyChanged(nameof(IsStreaming));
        OnPropertyChanged(nameof(PlayButtonLabel));
        // 声音键的说明分「播着 / 没播」两套说法，开播与停止时要跟着换
        OnPropertyChanged(nameof(SoundTip));
        // 耗电提示只挂在真在看画面上，开播 / 停止要跟着出现、消失
        OnPropertyChanged(nameof(ShowPowerWarn));
    }

    // ===== 取流 =====

    /// <summary>
    /// 这台摄像头已经在独立窗里看：卡片上的小画面停住，这一路也交给窗去解，
    /// 同一个摄像头不解两路。窗关掉后卡片自己接着播。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPreviewVisible))]
    [NotifyPropertyChangedFor(nameof(ShowLoading))]
    [NotifyPropertyChangedFor(nameof(ShowPlayPrompt))]
    [NotifyPropertyChangedFor(nameof(ShowFailure))]
    private bool _isTheater;

    /// <summary>卡片上那块小画面该不该画。</summary>
    public bool IsPreviewVisible => IsLive && !IsTheater;

    /// <summary>卡片上的加载动效：独立窗接管时不出，免得点阵压在「已在独立窗口播放」上。</summary>
    public bool ShowLoading => IsConnecting && !IsTheater;

    /// <summary>卡片本体在不在可视树上（折叠 / 收起分区时会卸掉）。</summary>
    private bool _panelInTree;

    /// <summary>面板挂上可视树（展开）时：只在用户点过播放的前提下才接着取流。</summary>
    public void AttachToTree()
    {
        _panelInTree = true;
        AttachLive();
    }

    /// <summary>面板离开可视树（折叠 / 关闭 / 总开关收起）时停流。</summary>
    public void DetachFromTree()
    {
        _panelInTree = false;
        StopLive();
    }

    public void AttachLive()
    {
        _attachHolders++;
        _attached = true;
        if (_camera == null || !_wantLive) return;
        if (IsLive || IsConnecting) return;      // 同一个摄像头别重复起一路
        _ = StartLiveAsync();
    }

    public void StopLive()
    {
        _attachHolders = Math.Max(0, _attachHolders - 1);
        if (_attachHolders > 0) return;
        _attached = false;
        StopLiveCore("已暂停");
    }

    /// <summary>
    /// 和独立窗对齐：这台有窗开着，卡片就不解自己那一路（画面让给窗）；
    /// 窗关掉了、卡片还在桌面上，就把这一路接回来。
    /// </summary>
    private void SyncWithPlayerWindow()
    {
        var open = CameraPlayerHost.IsOpenFor(_camera?.Did);
        if (open == IsTheater) return;
        IsTheater = open;
        if (!_panelInTree) return;
        if (open) StopLive();
        else AttachLive();
    }

    private void OnPlayerWindowChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(SyncWithPlayerWindow);
            return;
        }
        SyncWithPlayerWindow();
    }

    /// <summary>画面上的「重试」：清掉上一路，重新连一次。</summary>
    [RelayCommand]
    private void Retry()
    {
        // 这台在独立窗里播着：卡片上再点重试就是重复解一路，不作数
        if (IsTheater) return;
        _attached = true;
        _wantLive = true;
        _ = StartLiveAsync();
    }

    /// <summary>
    /// 播放 / 停止：没开播就取流，正在播（或正在连）就停掉。
    /// 停止是「用户自己的选择」，从这之后的折叠展开不会再自动连。
    /// </summary>
    [RelayCommand]
    private void TogglePlay()
    {
        if (IsTheater) return;
        if (IsLive || IsConnecting)
        {
            _wantLive = false;
            StopLiveCore("已暂停");
            Main.AppendLog($"{CameraName} 桌面画面已停止");
            return;
        }
        _attached = true;
        _wantLive = true;
        _ = StartLiveAsync();
    }

    private async Task StartLiveAsync()
    {
        var gen = ++_generation;
        // 开播前先落一次声音预置：用户没点过就按「打开时静音」，点过就按他的选择
        SoundOn = _soundWanted ?? !Main.CameraMuteOnOpen;
        StopLiveCore("正在连接…", keepGeneration: true);

        if (_camera is not { IsCamera: true } cam)
        {
            LiveStatus = "未播放";
            return;
        }

        IsConnecting = true;
        IsLive = false;
        LiveFrame = null;
        LiveHint = "";
        LiveStatus = "正在连接…";
        // 这台电脑要靠电池撑一路解码：耗电提示挂上，插拔电源自动跟着变
        StartHostPowerWatch();

        if (!cam.IsOnline)
        {
            IsConnecting = false;
            LiveStatus = "未连接";
            LiveHint = "摄像机离线；它恢复联网后会自动重连。";
            return;
        }

        // 桌面这一格只有一小块地方：观看方式挡住时只留最短一句，别把整段说明铺满画面
        var scope = CameraGo2Rtc.CheckViewScope(cam.LocalIp);
        if (!scope.ok)
        {
            IsConnecting = false;
            LiveStatus = "未连接";
            LiveHint = "只允许局域网查看，远程看请在设置里改成「局域网 + 云端」";
            Main.AppendLog($"{cam.Name} 桌面画面未打开：观看方式只允许局域网");
            return;
        }

        try
        {
            var ensure = await CameraGo2Rtc.EnsureAsync(cam).ConfigureAwait(true);
            if (gen != _generation) return;

            if (!ensure.ok)
            {
                IsConnecting = false;
                LiveStatus = "未连接";
                LiveHint = ensure.error;
                Main.AppendLog($"{cam.Name} 桌面画面失败：{ensure.error}");
                return;
            }

            var url = $"{ensure.baseUrl}/api/stream.mp4?src={Uri.EscapeDataString(cam.Did)}";
            var cts = new CancellationTokenSource();
            _cts = cts;
            var token = cts.Token;

            var thread = new Thread(() => DecodeLoop(url, cam.Did, cam.LocalIp, cam.IsBatteryCamera,
                cam.IsCameraVideoOnly || !CameraGo2Rtc.AudioAvailableFor(cam), token))
            {
                IsBackground = true,
                Name = "CameraZoneDecode",
            };
            // Media Foundation / 解码调用统一放 MTA 线程，别占主线程的消息泵；
            // macOS 上 SetApartmentState 不支持（PlatformNotSupportedException），普通后台线程即可
            if (PlatformInfo.IsWindows) thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
            Main.AppendLog($"{cam.Name} 桌面画面开始连接");
        }
        catch (Exception ex)
        {
            if (gen != _generation) return;
            IsConnecting = false;
            LiveStatus = "未连接";
            LiveHint = $"连接画面出错：{ex.GetBaseException().Message}";
            Main.AppendLog($"{cam.Name} 桌面画面出错：{ex.GetBaseException().Message}");
        }
    }

    /// <summary>停掉现在这一路：取消解码、清帧、清位图，状态行按调用方给的文案落。</summary>
    private void StopLiveCore(string status, bool keepGeneration = false)
    {
        if (!keepGeneration) _generation++;
        StopHostPowerWatch();

        // 画面停掉之前先把录像收尾：还在等关键帧 / 正在写盘的都要补 moov，不能留半截
        StopRecording(notify: false);

        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        _cts = null;

        // 停画面连带停声音：声音是为这一路流接的，画面没了它就成了孤儿
        StopTalkCore("");
        StopLiveAudio();
        Volatile.Write(ref _lastAudioTick, 0);
        SoundLive = false;

        _uiTimer?.Stop();
        _uiTimer = null;
        _decoder = null;
        IsLanKnown = false;
        IsLan = false;
        Lan.Reset();

        IsLive = false;
        IsConnecting = false;
        LiveFrame = null;
        LiveHint = "";
        LiveStatus = status;

        _bitmap = null;
        _bitmapWidth = 0;
        _bitmapHeight = 0;
        lock (_frameLock)
        {
            _frameBuf = null;
            _frameDirty = false;
        }
    }

    /// <summary>只停声音（画面照常）：流断了、或这条音轨要换掉时收尾用。</summary>
    private void StopLiveAudio()
    {
        try { _audioSource?.Dispose(); } catch { }
        try { _audioPlayer?.Dispose(); } catch { }
        _audioSource = null;
        _audioPlayer = null;
        SoundAvailable = false;
        // SoundOn 不跟着清零：没播的时候它记的是「下次开播要不要出声」，用户定过就别丢
    }

    /// <summary>
    /// 解码线程：解出来的帧先放暂存，界面按自己的节奏只取最新一帧。
    /// 界面慢时直接丢中间帧，不会把过期帧堆在消息队列里越积越久。
    /// </summary>
    private void DecodeLoop(string url, string did, string cameraIp, bool batteryPowered, bool videoOnly, CancellationToken token)
    {
        var attempt = 0;

        while (!token.IsCancellationRequested)
        {
            // 重连前先把这一路从画面源摘掉重补：不然新连接可能挂回那个已经卡死的旧会话上
            if (attempt > 0) CameraGo2Rtc.ResetStream(did);

            var decoder = new CameraVideoDecoder(url, cameraIp, batteryPowered);
            if (!decoder.Open(out var error))
            {
                var failed = decoder.LastFailure;
                decoder.Dispose();
                if (token.IsCancellationRequested) return;

                // 第一次打开失败：画面源内部已经试过几轮，直接把原因交给卡片；
                // 重连过程中再失败，还有次数就继续等，次数用完才显示最后一次的原因
                if (attempt == 0 || !failed.Retryable || !CameraReconnect.TryNext(attempt, out var openWait))
                {
                    PostDesktopFailed(token, error);
                    return;
                }

                ShowDesktopReconnecting(token, attempt);
                attempt++;
                if (!CameraReconnect.Wait(openWait, token)) return;
                continue;
            }

            _decoder = decoder;
            var w = decoder.Width;
            var h = decoder.Height;
            // 参数集读不出尺寸时按 1080p 先备一块，别拿 1 字节的缓冲去接第一帧
            var frameBytes = w > 0 && h > 0 ? w * h * 4 : 1920 * 1080 * 4;
            var bgra = new byte[frameBytes];

            Dispatcher.UIThread.Post(StartFramePump);

            var audioStarted = false;
            while (!token.IsCancellationRequested)
            {
                if (!decoder.TryReadFrame(ref bgra, token)) break;

                // 第一帧出来说明这一路流真跑起来了，这时再接声音才不会被打回
                if (!audioStarted)
                {
                    audioStarted = true;
                    IsLanKnown = false;
                    IsLan = false;
                    Lan.Reset();
                    // 触屏音箱的摄像头只有视频轨，接声音只会空转重试
                    if (!videoOnly)
                    {
                        var gen = _generation;
                        StartCameraSound(did, gen);
                    }
                }

                // 局域网标签：第一次立刻查，之后 10 秒一次
                Lan.Tick(did, _camera?.LocalIp);

                // 参数集里是编码高度（1088），真解出来的画面往往裁到 1080：
                // 按实际尺寸裁掉下面那几行空数据，否则预览底部会挂一条杂色。
                var fw = decoder.Width;
                var fh = decoder.Height;
                if (fw > 0 && fh > 0 && fw * fh * 4 > bgra.Length) bgra = new byte[fw * fh * 4];
                if (fw > 0 && fh > 0)
                {
                    w = fw;
                    h = fh;
                }

                lock (_frameLock)
                {
                    var need = w * h * 4;
                    if (need <= 0) continue;
                    if (_frameBuf == null || _frameBuf.Length != need) _frameBuf = new byte[need];
                    Buffer.BlockCopy(bgra, 0, _frameBuf, 0, need);
                    _frameWidth = w;
                    _frameHeight = h;
                    _frameDirty = true;
                }
            }

            var last = decoder.LastFailure;
            decoder.Dispose();
            if (ReferenceEquals(_decoder, decoder)) _decoder = null;
            if (token.IsCancellationRequested) return;

            // 断流（首帧没来、播放中卡住、连接被掐）：声音和录像先收尾，退避后重连
            PostDesktopBroken(token, last);

            if (!CameraReconnect.TryNext(attempt, out var wait))
            {
                PostDesktopGaveUp(token, last);
                return;
            }

            ShowDesktopReconnecting(token, attempt);
            attempt++;
            if (!CameraReconnect.Wait(wait, token)) return;
        }
    }

    /// <summary>打开阶段就失败：卡片停在失败态，重试键还能再点一次。</summary>
    private void PostDesktopFailed(CancellationToken token, string error)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (token.IsCancellationRequested) return;
            IsConnecting = false;
            IsLive = false;
            LiveStatus = "未连接";
            LiveHint = $"打开画面失败：{error}";
            _uiTimer?.Stop();
            _uiTimer = null;
            Main.AppendLog($"桌面画面解码失败：{error}");
        });
    }

    /// <summary>断流当下：声音和录像收尾，卡片停在「正在重连」，别掉成失败态。</summary>
    private void PostDesktopBroken(CancellationToken token, CameraStreamFailure failure)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (token.IsCancellationRequested) return;
            StopLiveAudio();
            StopRecording(notify: true);
            IsLive = true;
            IsConnecting = true;
            LiveStatus = "重连中";
            LiveHint = failure.Text.Length > 0 ? failure.Text : "画面中断：摄像机可能离线或网络断开。";
            Main.AppendLog($"桌面画面断流：{failure.Kind} {failure.Raw}");
        });
    }

    private void ShowDesktopReconnecting(CancellationToken token, int attempt)
    {
        var text = CameraReconnect.Notice(attempt);
        Dispatcher.UIThread.Post(() =>
        {
            if (token.IsCancellationRequested) return;
            IsLive = true;
            IsConnecting = true;
            LiveStatus = "重连中";
            LiveHint = text;
            StartFramePump();
        });
    }

    /// <summary>重连次数用完：收干净状态，把最后一次的原因交给用户。</summary>
    private void PostDesktopGaveUp(CancellationToken token, CameraStreamFailure failure)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (token.IsCancellationRequested) return;
            StopLiveAudio();
            StopRecording(notify: true);
            _uiTimer?.Stop();
            _uiTimer = null;
            IsLive = false;
            IsConnecting = false;
            LiveStatus = "未连接";
            LiveHint = failure.Text.Length > 0 ? failure.Text : "画面中断：摄像机可能离线或网络断开。";
            Main.AppendLog($"桌面画面重连放弃：{failure.Kind} {failure.Raw}");
        });
    }

    /// <summary>界面侧 25fps 取帧：只画最新一帧，解码再快也不会把消息队列灌满。</summary>
    private void StartFramePump()
    {
        _uiTimer?.Stop();
        _uiTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(40), DispatcherPriority.Render,
            (_, _) => PumpFrame());
        _uiTimer.Start();
    }

    private void PumpFrame()
    {
        if (!IsLive && !IsConnecting) return;
        lock (_frameLock)
        {
            if (!_frameDirty || _frameBuf == null) return;
            _frameDirty = false;
            BlitFrame(_frameBuf, _frameWidth, _frameHeight);
            if (IsConnecting) IsConnecting = false;
            if (!IsLive)
            {
                IsLive = true;
                LiveStatus = "播放中";
            }
        }
    }

    /// <summary>把一帧 BGRA 写进复用的 WriteableBitmap，再抖给画面控件重绘。</summary>
    private void BlitFrame(byte[] bgra, int w, int h)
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

        LiveFrame = _bitmap;
        FrameVersion++;
        RefreshSoundLive();
    }

    /// <summary>
    /// 顺手对一次「声音是不是真在出」：跟着刷新帧的节奏走（40ms 一次），不另起定时器。
    /// 音轨断了 1.5 秒还没新数据就算没在出声——喇叭键随即回到普通图标色。
    /// </summary>
    private void RefreshSoundLive()
    {
        var flowing = IsLive && SoundOn && _audioPlayer != null
                      && Environment.TickCount64 - Volatile.Read(ref _lastAudioTick) < 1500;
        if (SoundLive != flowing) SoundLive = flowing;
    }

    // ===== 声音 =====

    /// <summary>
    /// 接声音：mp4 里只有视频，声音是内置画面源那条 PCMA/16000 的 RTSP 音频轨，
    /// 和详情页大画面走完全同一套（自己当 RTSP 客户端、NAudio 直接出声，不装任何东西）。
    /// 起不来就静默降级，画面照常。
    /// </summary>
    private void StartCameraSound(string did, int gen)
    {
        var rtsp = CameraGo2Rtc.RtspUrl;
        if (string.IsNullOrEmpty(rtsp) || string.IsNullOrEmpty(did)) return;

        var player = new CameraAudioPlayer();
        if (!player.Available)
        {
            player.Dispose();
            return;
        }

        // 画面源刚起来的头几秒会把 RTSP 连接掐掉，重试几次基本就能接上
        CameraAudioSource? source = null;
        var error = "";
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (gen != _generation) { player.Dispose(); return; }
            if (attempt > 0) Thread.Sleep(1200);
            var candidate = new CameraAudioSource();
            candidate.Pcm += pcm =>
            {
                Volatile.Write(ref _lastAudioTick, Environment.TickCount64);
                _cameraRecorder?.AddPcm(pcm);
                _cameraWavRecorder?.AddPcm(pcm);
                player.Add(pcm);
            };
            // 这条被同一台设备别处（抽屉 / 独立窗）新接的音轨顶掉了：声音已停，卡上的喇叭图标要收回去
            candidate.Preempted += () => Dispatcher.UIThread.Post(() =>
            {
                if (gen == _generation) SoundOn = false;
            });
            if (candidate.Start(rtsp, did, out error))
            {
                source = candidate;
                break;
            }
            candidate.Dispose();
        }

        if (source == null)
        {
            player.Dispose();
            Main.AppendLog($"桌面画面没有声音：{error}");
            return;
        }

        _audioSource = source;
        _audioPlayer = player;
        Dispatcher.UIThread.Post(() =>
        {
            if (gen != _generation)
            {
                try { source.Dispose(); } catch { }
                try { player.Dispose(); } catch { }
                if (ReferenceEquals(_audioSource, source)) _audioSource = null;
                if (ReferenceEquals(_audioPlayer, player)) _audioPlayer = null;
                return;
            }
            SoundAvailable = true;
            // 桌面上突然出声比在详情页里更扰人，默认仍按「打开时静音」；
            // 对讲开始时临时打开，这张卡上点过声音键的就按用户的选择，不再被全局偏好盖掉
            var want = _soundWanted ?? (IsTalking || !Main.CameraMuteOnOpen);
            SoundOn = want;
            player.Muted = !want;
            RefreshSoundLive();
        });
    }

    /// <summary>
    /// 声音开关：随时都能点。没开播时定的是「下次打开播不播声音」，
    /// 正在连（音轨还没就绪）先记着，接上再落；播着就是当场切。
    /// </summary>
    [RelayCommand]
    private void ToggleSound()
    {
        if (!CanToggleSound) return;

        SoundOn = !SoundOn;
        _soundWanted = SoundOn;
        PersistSoundOn();

        // 音轨已经断了（被别处顶掉或随流掉线）：按用户的意思重新接一条
        if (SoundOn && _audioPlayer != null && _audioSource is { IsRunning: false })
        {
            var gen = _generation;
            var did = _camera?.Did;
            StopLiveAudio();
            if (!string.IsNullOrEmpty(did) && IsStreaming)
                _ = Task.Run(() => StartCameraSound(did, gen));
            return;
        }

        if (_audioPlayer != null)
        {
            _audioPlayer.Muted = !SoundOn;
            return;
        }

        Main.AppendLog(IsStreaming
            ? $"{CameraName} 桌面画面：声音{(SoundOn ? "打开" : "静音")}（等音轨接上）"
            : $"{CameraName} 桌面画面：下次打开{(SoundOn ? "出声" : "静音")}");
    }

    // ===== 对讲：点击开关 =====

    [RelayCommand]
    private async Task StartTalk()
    {
        if (IsTalking || _talk != null || _talkPending != null) return;
        if (!CanTalk)
        {
            TalkHint = "画面还没接上，稍等一下再说话";
            return;
        }
        if (_camera is not { } device || string.IsNullOrEmpty(CameraGo2Rtc.BaseUrl))
        {
            TalkHint = "画面源还没起来";
            return;
        }

        var session = new CameraTalkSession(device.Did, CameraGo2Rtc.BaseUrl,
            msg => Dispatcher.UIThread.Post(() => Main.AppendLog(msg)));
        session.Preempted += () => Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_talk, session)) return;
            _talk = null;
            IsTalking = false;
            RestoreSoundAfterTalk();
            TalkHint = "同一台设备在另一处开始说话了";
        });
        session.Failed += message => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_talkPending, session))
            {
                _talkPending = null;
                TalkHint = message;
                ShowCaptureToast(message);
                Main.AppendLog($"{CameraName} 对讲中断：{message}");
                return;
            }
            if (!ReferenceEquals(_talk, session)) return;
            _talk = null;
            IsTalking = false;
            RestoreSoundAfterTalk();
            TalkHint = message;
            ShowCaptureToast(message);
        });

        TalkHint = "";
        _talkPending = session;
        var error = await session.StartAsync();
        if (!ReferenceEquals(_talkPending, session))
        {
            session.Dispose();
            return;
        }
        _talkPending = null;
        if (error == CameraTalkSession.TalkCanceled)
        {
            session.Dispose();
            return;
        }
        if (error.Length > 0)
        {
            session.Dispose();
            TalkHint = error;
            ShowCaptureToast(error);
            Main.AppendLog($"{CameraName} 对讲没打开：{error}");
            return;
        }

        _talk = session;
        IsTalking = true;
        // 双向对讲：说话时保留摄像头声音；外放建议戴耳机，不想听时点卡上的声音键静音
        EnsureTalkSound();

        _talkFirstFrameTimer?.Stop();
        _talkFirstFrameTimer = new DispatcherTimer(TimeSpan.FromSeconds(2.5), DispatcherPriority.Normal, (_, _) =>
        {
            _talkFirstFrameTimer?.Stop();
            _talkFirstFrameTimer = null;
            if (!ReferenceEquals(_talk, session) || session.HasAudio) return;
            StopTalkCore("没有收到麦克风声音：检查系统「麦克风」权限，或换一个输入设备");
        });
        _talkFirstFrameTimer.Start();
        Main.AppendLog($"{CameraName} 桌面画面：开始对讲");
    }

    [RelayCommand]
    private void StopTalk() => StopTalkCore("");

    /// <summary>对讲开关：点一下开始，再点一下结束；连接中再点会取消这一轮。</summary>
    [RelayCommand]
    private void ToggleTalk()
    {
        if (IsTalking || _talk != null || _talkPending != null) StopTalkCore("");
        else _ = StartTalk();
    }

    private void StopTalkCore(string hint)
    {
        _talkFirstFrameTimer?.Stop();
        _talkFirstFrameTimer = null;

        var pending = _talkPending;
        _talkPending = null;
        pending?.Stop();

        var talk = _talk;
        _talk = null;
        talk?.Dispose();

        if (IsTalking) Main.AppendLog($"{CameraName} 桌面画面：结束对讲");
        IsTalking = false;
        RestoreSoundAfterTalk();
        if (hint.Length > 0)
        {
            TalkHint = hint;
            ShowCaptureToast(hint);
        }
    }

    private void RestoreSoundAfterTalk()
    {
        if (_audioPlayer != null) _audioPlayer.Muted = !SoundOn;
    }

    /// <summary>对讲开始时把卡上的声音接上；音轨还没接好就等它接上再按 SoundOn 出声。对讲是临时打开，不改写落盘偏好。</summary>
    private void EnsureTalkSound()
    {
        if (!CanToggleSound) return;
        SoundOn = true;
        if (_audioPlayer != null) _audioPlayer.Muted = false;
    }

    // ===== 截图 / 录像：和详情页大画面同一套落盘链路，存的是这块卡正在播的那一路 =====

    /// <summary>截图：把这块卡当前显示的一帧存成 PNG，不重新取流。</summary>
    [RelayCommand]
    private void TakeSnapshot()
    {
        if (!IsLive) return;
        if (_bitmap == null || _bitmapWidth <= 0 || _bitmapHeight <= 0)
        {
            ShowCaptureToast("画面还没出来，等一两秒再截");
            return;
        }

        var dir = CameraCapturePaths.PicturesDir();
        var file = Path.Combine(dir,
            $"{CameraCapturePaths.FileStem(CameraName)}_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");
        try
        {
            Directory.CreateDirectory(dir);
            _bitmap.Save(file);
            ShowCaptureToast("截图已保存：" + CameraCapturePaths.Shorten(file));
            Main.AppendLog($"桌面截图已保存：{file}");
        }
        catch (Exception ex)
        {
            ShowCaptureToast("截图失败：" + ex.GetBaseException().Message);
            Main.AppendLog($"桌面截图失败：{ex.GetBaseException().Message}");
        }
    }

    /// <summary>录像开关：开是把这一路已经拆好的采样原样封成 MP4，关就收尾落盘。</summary>
    [RelayCommand]
    private void ToggleRecording()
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
        if (!IsLive)
        {
            ShowCaptureToast("先打开实时画面，再开始录像");
            return;
        }
        if (_cameraRecorder != null) return;

        var decoder = _decoder;
        if (decoder == null)
        {
            ShowCaptureToast("画面还在连接，稍等一下再录");
            return;
        }

        var w = _bitmapWidth > 0 ? _bitmapWidth : decoder.Width;
        var h = _bitmapHeight > 0 ? _bitmapHeight : decoder.Height;
        var dir = CameraCapturePaths.VideosDir();
        var stem = $"{CameraCapturePaths.FileStem(CameraName)}_{DateTime.Now:yyyyMMdd_HHmmss_fff}";
        var file = Path.Combine(dir, stem + ".mp4");

        // 画面没有音轨的摄像头不接声音；有声音的让录像自己把 AAC 一起封进 MP4
        var videoOnly = _camera != null && (!CameraGo2Rtc.AudioAvailableFor(_camera) || _camera.IsCameraVideoOnly);
        var recorder = new CameraMp4Recorder();
        if (!recorder.Start(file, decoder.Codec, decoder.Extradata, w, h, decoder.Timescale, !videoOnly, out var error))
        {
            recorder.Dispose();
            ShowCaptureToast("录像没打开：" + error);
            Main.AppendLog($"桌面录像没打开：{error}");
            return;
        }

        _cameraRecorder = recorder;
        // 没有可用的 AAC 编码器时才退回同名 WAV（等视频真正开始时再开文件）
        if (!videoOnly && !recorder.AudioEnabled)
        {
            _cameraWavRecorder = new CameraWavRecorder(Path.Combine(dir, stem + ".wav"));
            if (!string.IsNullOrEmpty(recorder.AudioError)) Main.AppendLog($"桌面录像声音另存为 WAV：{recorder.AudioError}");
        }

        decoder.SampleCaptured += OnSampleCaptured;
        IsCameraRecording = true;
        CameraRecordLabel = "等待";
        _recordTimer?.Stop();
        _recordTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal,
            (_, _) => UpdateRecordLabel());
        _recordTimer.Start();
        ShowCaptureToast("开始录像，正在等关键帧");
        Main.AppendLog($"桌面录像开始：{file}");
    }

    private void OnSampleCaptured(byte[] data, long dts, int dur, bool key, int cto)
    {
        var recorder = _cameraRecorder;
        if (recorder == null) return;
        recorder.AddSample(data, dts, dur, key, cto);
        // 视频真正落盘之后才开 WAV：两边都从同一个关键帧起算
        if (recorder.HasData) _cameraWavRecorder?.EnsureStarted();
    }

    private void UpdateRecordLabel()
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

    /// <summary>停止并收尾。停画面 / 断线时静默收尾，不弹「没录到画面」。</summary>
    private void StopRecording(bool notify)
    {
        _recordTimer?.Stop();
        _recordTimer = null;
        IsCameraRecording = false;
        CameraRecordLabel = "录像";

        var decoder = _decoder;
        if (decoder != null) decoder.SampleCaptured -= OnSampleCaptured;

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
        catch (Exception ex) { Main.AppendLog($"桌面录像收尾失败：{ex.GetBaseException().Message}"); }
        var error = recorder.LastError;
        recorder.Dispose();

        var wavPath = "";
        if (wav != null)
        {
            try { wavPath = wav.Finish(); }
            catch (Exception ex) { Main.AppendLog($"桌面音频收尾失败：{ex.GetBaseException().Message}"); }
            if (!string.IsNullOrEmpty(wav.LastError)) Main.AppendLog(wav.LastError);
            wav.Dispose();
        }

        if (!string.IsNullOrEmpty(path))
        {
            var extra = string.IsNullOrEmpty(wavPath) ? "" : "（同名 .wav）";
            ShowCaptureToast("录像已保存：" + CameraCapturePaths.Shorten(path) + extra);
            Main.AppendLog($"桌面录像已保存：{path}");
            if (!string.IsNullOrEmpty(wavPath)) Main.AppendLog($"桌面音频已保存：{wavPath}");
        }
        else
        {
            if (!string.IsNullOrEmpty(wavPath)) { try { File.Delete(wavPath); } catch { } }
            if (notify)
            {
                ShowCaptureToast(string.IsNullOrEmpty(error)
                    ? "这次没录到画面：还没等到关键帧就停了"
                    : "录像失败：" + error);
            }
        }
    }

    /// <summary>退出程序前收尾：桌面卡正录着的文件也要补 moov。</summary>
    public void StopRecordingForShutdown() => StopRecording(notify: false);

    /// <summary>落盘提示：放大窗左下角浮一条，4 秒后自动收掉。</summary>
    private void ShowCaptureToast(string text)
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

    // ===== 设备绑定 =====

    /// <summary>
    /// 这块卡看哪台：钉了 did 就只看那台（多块监控卡各看各的）；
    /// 没钉（主监控卡）就跟随「设置 → 桌面组件」里选中的那台。
    /// 钉住的那台暂时不在了（换家庭 / 设备被删）先回落到设置那台，等它回来再自动切回去。
    /// </summary>
    private MijiaDevice? ResolveCamera()
    {
        var did = Model.CameraDid;
        if (!string.IsNullOrEmpty(did))
        {
            var pinned = Main.CameraByDid(did);
            if (pinned != null) return pinned;
        }
        return Main.DesktopCamera;
    }

    /// <summary>
    /// 换摄像头浮层的候选：每次打开都重建，设备表换代后名称 / 房间也能跟上。
    /// 当前项按这块卡实际在看的那台标，不是全局默认那台。
    /// 先后跟监控大屏一致：大屏「布局」里拖出来的次序就是这里的次序，
    /// 大屏上没有的（例如首页把设备隐藏了）接在后面，仍按设备表原有的先后。
    /// </summary>
    public void ReloadCameraPicks()
    {
        var current = _camera?.Did ?? "";

        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var camera in Main.CamerasInWallOrder) index[camera.Did] = index.Count;

        var picks = new List<CameraPickItem>();
        foreach (var option in Main.CameraOptions)
        {
            var did = option.Value as string ?? "";
            picks.Add(new CameraPickItem
            {
                Label = option.Label,
                Meta = option.Meta,
                Did = did,
                IsCurrent = did.Length > 0 && did == current,
            });
        }

        CameraPicks.Clear();
        foreach (var pick in picks.OrderBy(p => index.TryGetValue(p.Did, out var rank) ? rank : int.MaxValue))
            CameraPicks.Add(pick);

        OnPropertyChanged(nameof(ShowCameraPicker));
        OnPropertyChanged(nameof(CameraPickTip));
    }

    /// <summary>
    /// 在这块卡上换一台：先停掉当前画面，且不自动接着播新设备，要点播放才重新取流。
    /// 钉住 did 的副卡改自己的 <see cref="DesktopGroupModel.CameraDid"/>；
    /// 主监控卡跟随设置，改的是全局选中项，设置页和首页同步。
    /// </summary>
    public void PickCamera(string? did)
    {
        if (string.IsNullOrEmpty(did)) return;
        if (string.Equals(did, _camera?.Did, StringComparison.Ordinal)) return;

        _wantLive = false;
        StopLiveCore("已暂停");

        if (!string.IsNullOrEmpty(Model.CameraDid))
        {
            Model.CameraDid = did;
            DesktopHost.Save();
            LoadDevices();
        }
        else
        {
            Main.SelectedCameraValue = did;
            LoadDevices();
        }

        ReloadCameraPicks();
        Main.AppendLog($"{CameraName} 已切换到桌面监控卡");
    }

    /// <summary>设备列表换代（切家庭 / 刷新）后重取摄像头：did 变了或换了一代实例都要跟着走。</summary>
    public override void LoadDevices()
    {
        var next = ResolveCamera();
        if (ReferenceEquals(next, _subscribed) && ReferenceEquals(next, _camera))
        {
            // 设备本体没换，候选列表仍可能刚增删过（新加 / 移除摄像头）
            ReloadCameraPicks();
            return;
        }

        var changedDevice = !ReferenceEquals(next, _camera);
        _camera = next;
        if (changedDevice)
        {
            StopTalkCore("");
            OnPropertyChanged(nameof(TalkSupported));
            RefreshTalkState();
            // 换了一台：声音偏好跟着这台已存的选择还原，不再沿用旧卡上的临时意愿
            RestoreSoundForCamera();
        }
        Ptz.Configure(next);
        if (!ReferenceEquals(_subscribed, next))
        {
            if (_subscribed != null) _subscribed.PropertyChanged -= OnCameraChanged;
            _subscribed = next;
            if (next != null) next.PropertyChanged += OnCameraChanged;
        }

        RaiseAll();
        ReloadCameraPicks();

        // 换成另一台摄像头（设置里改了选中项）或这台没了：正在播就按新的那台重连 / 停流
        if (changedDevice)
        {
            // 换到的这台可能已经有独立窗开着：那就不用卡片再解一路，把旧那台也停掉
            var open = CameraPlayerHost.IsOpenFor(_camera?.Did);
            IsTheater = open;
            if (_camera == null || open) StopLiveCore("已暂停");
            else if (_attached && _wantLive) _ = StartLiveAsync();
        }
    }

    private void OnMainChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.DesktopCamera)
            or nameof(MainViewModel.HasDesktopCamera)
            or nameof(MainViewModel.SelectedCameraValue))
        {
            LoadDevices();
        }
        else if (e.PropertyName == nameof(MainViewModel.SyncPending))
        {
            OnPropertyChanged(nameof(IsLoading));
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(ShowCornerMenu));
        }
    }

    private void OnCameraChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MijiaDevice.IsOnline):
                OnPropertyChanged(nameof(CameraMeta));
                OnPropertyChanged(nameof(IsOnline));
                // 重新上线时自动补一次连接，不用用户手动点重试（只在他本来就在播的前提下）
                if (_camera is { IsOnline: true } && _attached && _wantLive && !IsLive && !IsConnecting)
                    _ = StartLiveAsync();
                break;
            case nameof(MijiaDevice.Name):
            case nameof(MijiaDevice.RoomName):
                OnPropertyChanged(nameof(CameraName));
                OnPropertyChanged(nameof(CameraRoom));
                break;
            case nameof(MijiaDevice.IsBatteryCamera):
            case nameof(MijiaDevice.BatteryCameraTip):
            case nameof(MijiaDevice.BatteryPercent):
                // 规格到手、电量回填：卡面上的耗电提示跟着换
                OnPropertyChanged(nameof(IsBatteryCamera));
                OnPropertyChanged(nameof(ShowPowerWarn));
                OnPropertyChanged(nameof(PowerWarnText));
                break;
        }
    }

    private void RaiseAll()
    {
        foreach (var name in new[]
                 {
                     nameof(Camera), nameof(ShowControls), nameof(IsLoading), nameof(IsEmpty),
                     nameof(ShowCornerMenu), nameof(CameraName), nameof(CameraRoom), nameof(CameraMeta),
                     nameof(IsOnline), nameof(IsBatteryCamera), nameof(ShowPowerWarn), nameof(PowerWarnText),
                     nameof(CanToggleSound), nameof(CanTogglePtz), nameof(SoundLabel), nameof(SoundTip)
                 })
        {
            OnPropertyChanged(name);
        }
    }

    /// <summary>点画面 / 身份行：打开这台摄像头的详情，听声音、看大画面都在那里。</summary>
    [RelayCommand]
    private void OpenPanel()
    {
        if (_camera is { } cam) DesktopHost.OpenDevicePanel(Main, cam, this);
    }

    protected override void RemoveZone() => DesktopHost.HideCamera(this);

    /// <summary>分区被随总开关收起时断开订阅、停掉解码线程，避免旧实例上的事件与线程挂着。</summary>
    public void Detach()
    {
        _attachHolders = 0;      // 整块分区都收起了：所有宿主一起作废
        _attached = false;
        StopLiveCore("已暂停");
        Main.PropertyChanged -= OnMainChanged;
        if (_subscribed != null) _subscribed.PropertyChanged -= OnCameraChanged;
        _subscribed = null;
        // 这一条是静态事件：不退订的话整块卡会被播放器一直拎着，
        // 每次开合窗口还会把已作废的实例叫起来对齐一次
        CameraPlayerHost.Changed -= OnPlayerWindowChanged;
    }
}

/// <summary>桌面监控卡换摄像头浮层里的一台。</summary>
public sealed class CameraPickItem
{
    public required string Label { get; init; }

    /// <summary>房间标注；未分配房间时为 null，不占位。</summary>
    public string? Meta { get; init; }

    public required string Did { get; init; }

    /// <summary>是否就是这块卡眼下在看的那台（选中态只用颜色区分，不加勾）。</summary>
    public bool IsCurrent { get; init; }
}
