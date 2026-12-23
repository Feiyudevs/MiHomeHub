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

    private CameraReconnect? _playback;
    private CancellationTokenSource? _cts;
    private byte[]? _frameBuf;
    private int _frameWidth;
    private int _frameHeight;
    private bool _frameDirty;
    private CancellationToken _frameToken;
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
    /// 要不要出画面：默认不出（启动、重开桌面时先停在播放键上，点一下才取流）。
    /// 用户点过播放才置 true，之后折叠再展开会接着播；点了停止又置回 false。
    /// </summary>
    private bool _wantLive;

    /// <summary>这块卡自己选的镜头：没单独选过就跟随设备的全局选择。</summary>
    private bool CardLensSecond(MijiaDevice? device)
    {
        if (device is not { IsCamera: true }) return false;
        // 没开双镜头就只播镜头 1（全局关了双镜头，卡上记过的镜头 2 也不生效）
        if (!(AppSettingsStore.GetCameraDualLensChoice(device.Did) ?? device.IsCameraDualLensDefault)) return false;
        if (Model.CameraLens == "2") return true;
        if (Model.CameraLens == "1") return false;
        return AppSettingsStore.GetCameraLens(device.Did);
    }

    /// <summary>按本卡镜头重配切换键（只同步显示与开关，不清掉本卡自己的选择）。</summary>
    private void SyncLens() => Lens.Configure(_camera, CardLensSecond(_camera));

    /// <summary>这块卡当前播的流名：每张卡固定在自己选的镜头上，同一台摄像头的多张卡各走各的流。</summary>
    private string CardStreamName
    {
        get
        {
            var did = _camera?.Did ?? "";
            if (did.Length == 0) return "";
            var second = Lens.Second;
            return CameraGo2Rtc.StreamName(did, false, pinnedFirst: !second, pinnedSecond: second);
        }
    }

    // ===== 云台方向键（和详情抽屉、详情页放大窗共用 CameraPtzPad）=====
    public CameraPtzPad Ptz { get; } = new();

    // ===== 双镜头切换（和详情抽屉、独立窗、监控大屏共用 CameraLensSwitch）=====
    public CameraLensSwitch Lens { get; } = new();

    /// <summary>镜头切换键：双摄才露；放大窗接管时这一路归窗管，卡片上不露。</summary>
    public bool ShowLensSwitch => Lens.Visible && !IsTheater;

    /// <summary>双镜头开关：摄像头常显，开着也留着这枚——再点一下就把切换键收起来。</summary>
    public bool CanToggleLens => _camera is { IsCamera: true };

    /// <summary>和 <see cref="CanToggleLens"/> 同一个条件：开了双镜头后开关不消失，可以再点关回去。</summary>
    public bool ShowLensToggle => CanToggleLens;

    // ===== 声音（走内置画面源的 RTSP 音频轨，与详情页同一套）=====
    /// <summary>桌面小卡约 15 帧就够看：界面刷新和解码转帧都按这个间隔，省 CPU。</summary>
    private const int CardFrameIntervalMs = 66;
    private CameraAudioSource? _audioSource;
    private CameraAudioPlayer? _audioPlayer;
    /// <summary>用户点声音键触发的那一次重接还没跑完：别叠着连开好几条 RTSP。</summary>
    private volatile bool _audioRetrying;

    // ===== 对讲（点击开关） =====
    private CameraTalkSession? _talk;
    private CameraTalkSession? _talkPending;
    private DispatcherTimer? _talkFirstFrameTimer;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraTalkEnabled))]
    private bool _canTalk;

    /// <summary>
    /// 身份行空间不够：把对讲 / 云台开关 / 双镜头开关收进分区菜单，
    /// 卡片拉宽放得下时再放回身份行（由 DesktopCameraPanel 按实测宽度设置）。
    /// </summary>
    [ObservableProperty] private bool _compactRow;

    partial void OnCompactRowChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowTalkInline));
        OnPropertyChanged(nameof(ShowPtzInline));
        OnPropertyChanged(nameof(ShowLensInline));
    }

    /// <summary>身份行上的对讲键是否露出：放得下才常驻，挤了收进菜单。</summary>
    public bool ShowTalkInline => !CompactRow && TalkSupported;

    /// <summary>身份行上的云台开关是否露出：放得下才常驻，挤了收进菜单。</summary>
    public bool ShowPtzInline => !CompactRow && CanTogglePtz;

    /// <summary>身份行上的双镜头开关是否露出：放得下才常驻，挤了收进菜单。</summary>
    public bool ShowLensInline => !CompactRow && ShowLensToggle;

    public override string CameraTalkActionText => TalkSupported ? TalkLabel : "";
    public override bool CameraTalkEnabled => CanTalk;
    public override string CameraPtzActionText => CanTogglePtz ? "云台方向键" : "";
    public override bool CameraPtzOn => CanTogglePtz && Ptz.Enabled;
    public override string CameraLensActionText => ShowLensToggle ? "双镜头切换键" : "";
    public override bool CameraLensOn => ShowLensToggle && Lens.Enabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TalkLabel))]
    [NotifyPropertyChangedFor(nameof(CameraTalkActionText))]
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
        // 桌面卡固定按本卡选的镜头取流（流名带 -lens1 / -lens2 后缀），云台命令必须发到这一路
        Ptz.ResolveSource = () => CardStreamName;
        // 切镜头＝停掉这一路 → 换成本卡自己选的镜头 → 重连；只改这张卡，别的卡和全局选择都不受影响
        Lens.Log = main.Log;
        Lens.Restart = async second =>
        {
            var did = _camera?.Did ?? "";
            // 放大窗接管时不在卡片上换：那一路的会话归窗，这边换了只会把它顶断
            if (string.IsNullOrEmpty(did) || IsTheater) return;
            var resume = IsLive || IsConnecting || (_wantLive && _attached);
            if (IsLive || IsConnecting) StopLiveCore("正在切换镜头…");
            Model.CameraLens = second ? "2" : "1";
            DesktopHost.Save();
            if (resume) await StartLiveAsync();
        };
        Lens.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CameraLensSwitch.Visible))
            {
                OnPropertyChanged(nameof(ShowLensSwitch));
                OnPropertyChanged(nameof(ShowLensToggle));
                OnPropertyChanged(nameof(ShowLensInline));
            }
            if (e.PropertyName is nameof(CameraLensSwitch.Visible) or nameof(CameraLensSwitch.Enabled))
            {
                OnPropertyChanged(nameof(CameraLensActionText));
                OnPropertyChanged(nameof(CameraLensOn));
            }
        };
        Ptz.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CameraPtzPad.Enabled))
            {
                OnPropertyChanged(nameof(CameraPtzActionText));
                OnPropertyChanged(nameof(CameraPtzOn));
            }
        };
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
        // 防火墙放行是全局一份状态：任意一处放行成功，所有画面上的提示一起收起
        FirewallNeedAllow = CameraFirewallAllow.NeedAllow;
        FirewallBusy = CameraFirewallAllow.Busy;
        CameraFirewallAllow.Changed += OnFirewallAllowChanged;
        CameraFirewallAllow.Allowed += OnFirewallAllowed;
    }

    protected override string DangerText => "关闭监控分区";

    protected override string DangerConfirmText => "确认关闭？";

    /// <summary>副卡钉着的 did 在当前候选池里找不到（别家摄像头且「监控显示所有家庭」没开，或设备已不在）。</summary>
    public bool IsPinnedCameraMissing => !string.IsNullOrEmpty(Model.CameraDid) && _camera == null;

    public override string EmptyHint => IsPinnedCameraMissing
        ? (Main.CameraWallAllHomes ? "找不到这台摄像头" : "这台摄像头不在当前家庭")
        : "家里没有可查看的摄像头";

    /// <summary>副卡钉的摄像头找不到：空态给一句提示和「换一台」，别悄悄顶成当前家庭的默认摄像头。</summary>
    public bool ShowMissingCamera => IsEmpty && IsPinnedCameraMissing;

    /// <summary>空态里能直接换台：候选池里至少有一台。</summary>
    public bool CanPickMissingCamera => ShowMissingCamera && CameraPicks.Count > 0;

    /// <summary>首拉还没结束、摄像头还没认出来：这段是「还没数据」，不是「家里没摄像头」。</summary>
    public bool IsLoading => _camera == null && (Main.SyncPending ||
        (IsPinnedCameraMissing && Main.CameraWallAllHomes && Main.IsLoadingAllHomesSources));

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
        OnPropertyChanged(nameof(ShowFirewallAllow));
        OnPropertyChanged(nameof(ShowRouterTrust));
    }

    partial void OnIsTheaterChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowFirewallAllow));
        OnPropertyChanged(nameof(ShowRouterTrust));
    }

    // ===== 路由安全提示 / 信任当前网络 =====

    /// <summary>这次失败提示了检查路由器安全，且用户还没信任当前网络。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRouterTrust))]
    private bool _routerTrustOffered;

    /// <summary>失败态里挂「信任并重试」：局域网直连失败、防火墙不需要放行时挂出来。</summary>
    public bool ShowRouterTrust => RouterTrustOffered && ShowFailure && !IsTheater;

    /// <summary>用户已关掉路由器安全防护：记住信任选择并马上重连一次。</summary>
    [RelayCommand]
    private void TrustRouter()
    {
        AppSettingsStore.SetCameraRouterTrusted(true);
        RouterTrustOffered = false;
        Main.AppendLog($"{CameraName} 已关掉路由器安全防护并信任当前网络");
        if (ShowFailure && !IsTheater && _wantLive) Retry();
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

    // ===== 防火墙放行 =====

    /// <summary>本机防火墙还没放行取流组件（或画面失败后判定需要放行）：失败态里挂「一键放行」。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFirewallAllow))]
    private bool _firewallNeedAllow;

    /// <summary>正在等管理员确认：按钮一起置灰。</summary>
    [ObservableProperty]
    private bool _firewallBusy;

    /// <summary>
    /// 画面打开失败、本机防火墙又没放行取流组件时挂「一键放行」；
    /// 放行成功后由 <see cref="CameraFirewallAllow"/> 全局收起，其他画面上的提示一起消失。
    /// </summary>
    public bool ShowFirewallAllow => FirewallNeedAllow && ShowFailure && !IsTheater;

    private void OnFirewallAllowChanged()
    {
        FirewallNeedAllow = CameraFirewallAllow.NeedAllow;
        FirewallBusy = CameraFirewallAllow.Busy;
    }

    /// <summary>放行办成了：收起提示，失败停着的这一路自动重新加载一遍。</summary>
    private void OnFirewallAllowed()
    {
        FirewallNeedAllow = false;
        FirewallBusy = false;
        if (ShowFailure && !IsTheater && _wantLive) Retry();
    }

    /// <summary>失败态一键放行：和监控大屏、独立窗、详情页共用同一次管理员确认。</summary>
    [RelayCommand]
    private async Task AllowFirewall()
    {
        var (ok, error) = await CameraFirewallAllow.AllowAsync();
        Main.AppendLog(ok
            ? $"{CameraName} 桌面画面已给取流组件放行防火墙"
            : $"{CameraName} 桌面画面没能放行防火墙：{(string.IsNullOrEmpty(error) ? "管理员确认被取消了" : error)}");
    }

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
        OnPropertyChanged(nameof(LoadingLabel));
    }

    // ===== 唤醒提示（门锁猫眼 / 电池机） =====

    /// <summary>电池机 / 门锁猫眼正在被唤醒：加载态文案换成「正在唤醒…」，别让人以为一直卡在连接。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoadingLabel))]
    private bool _isWaking;

    /// <summary>卡片加载态文案：唤醒阶段明确说正在唤醒，其余时间仍是正在连接。</summary>
    public string LoadingLabel => IsWaking && IsConnecting ? "正在唤醒设备…" : "正在连接摄像机…";

    /// <summary>唤醒开始 / 结束从后台线程切回 UI 更新文案；已经不在连接时不再点亮。</summary>
    private void SetWaking(bool waking) => Dispatcher.UIThread.Post(() =>
    {
        if (waking && !IsConnecting) return;
        IsWaking = waking;
    });

    private void RefreshTalkState()
    {
        CanTalk = TalkSupported && IsLive && !IsConnecting;
        if (!CanTalk && (IsTalking || _talkPending != null)) StopTalkCore("画面已停止，对讲已结束");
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
        OnPropertyChanged(nameof(ShowFirewallAllow));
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
    [NotifyPropertyChangedFor(nameof(ShowLensSwitch))]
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
        // 窗开 / 关都可能伴随「双镜头」开关的改动（那扇窗里也能开），回来顺手按最新设置重配一次
        SyncLens();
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
        // 开播前按本机最新记录重配：在别处开关过双镜头，这边不必等下次换设备才跟上；镜头仍按这张卡自己选的来
        SyncLens();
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
        IsWaking = false;
        IsLive = false;
        LiveFrame = null;
        LiveHint = "";
        RouterTrustOffered = false;
        LiveStatus = "正在连接…";
        if (!cam.IsOnline)
        {
            IsConnecting = false;
            LiveStatus = "未连接";
            LiveHint = "摄像机离线；它恢复联网后会自动重连。";
            return;
        }

        try
        {
            _cts?.Dispose();
            var cts = new CancellationTokenSource();
            _cts = cts;
            var token = cts.Token;
            var streamName = CardStreamName;
            var second = Lens.Second;
            var ensure = await CameraGo2Rtc.EnsureAsync(cam, token, onWaking: SetWaking,
                pinnedFirst: !second, pinnedSecond: second).ConfigureAwait(true);
            if (gen != _generation) return;

            if (!ensure.ok)
            {
                IsConnecting = false;
                LiveStatus = "未连接";
                LiveHint = ensure.error;
                Main.AppendLog($"{cam.Name} 桌面画面失败：{ensure.error}");
                return;
            }

            // 开始解码后再监听电源变化，离线或连接失败的卡片无需常驻定时器。
            StartHostPowerWatch();
            _playback = new CameraReconnect(cam, ensure.baseUrl, token, secondLens: false,
                pinnedFirst: !second, pinnedSecond: second)
            {
                FrameReady = QueueFrame,
                MinFrameIntervalMs = CardFrameIntervalMs,
                LinkChanged = (value, active) => Dispatcher.UIThread.Post(() =>
                {
                    if (active.IsCancellationRequested) return;
                    IsLan = value;
                    IsLanKnown = true;
                }),
                StartAudio = cam.IsCameraVideoOnly || !CameraGo2Rtc.AudioAvailableFor(cam)
                    ? null : active => StartCameraSound(streamName, active),
                OpenFailed = (error, diagnosis) => PostDesktopFailed(token, error, diagnosis),
                Broken = failure => PostDesktopBroken(token, failure),
                Reconnecting = attempt => ShowDesktopReconnecting(token, attempt),
                GaveUp = failure => PostDesktopGaveUp(token, failure),
                WakingChanged = SetWaking,
            };
            _playback.Start("CameraZoneDecode");
            StartFramePump();
            Main.AppendLog($"{cam.Name} 桌面画面开始连接");
        }
        catch (Exception ex)
        {
            if (gen != _generation) return;
            StopHostPowerWatch();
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

        _playback = null;

        // 停画面连带停声音：声音是为这一路流接的，画面没了它就成了孤儿
        StopTalkCore("");
        StopLiveAudio();

        _uiTimer?.Stop();
        _uiTimer = null;
        IsLanKnown = false;
        IsLan = false;

        IsWaking = false;
        IsLive = false;
        IsConnecting = false;
        LiveFrame = null;
        LiveHint = "";
        RouterTrustOffered = false;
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
        Volatile.Write(ref _lastAudioTick, 0);
        SoundLive = false;
        // SoundOn 不跟着清零：没播的时候它记的是「下次开播要不要出声」，用户定过就别丢
    }

    /// <summary>只留最新一帧。交给界面的是解码线程刚写好的整块缓冲，换回上一帧腾出来的那块继续写，不再整帧拷贝。</summary>
    private byte[] QueueFrame(byte[] bgra, int w, int h, CancellationToken token)
    {
        lock (_frameLock)
        {
            if (token.IsCancellationRequested) return bgra;
            var recycle = _frameBuf;
            _frameBuf = bgra;
            _frameWidth = w;
            _frameHeight = h;
            _frameToken = token;
            _frameDirty = true;
            var need = w * h * 4;
            return recycle != null && recycle.Length >= need ? recycle : new byte[Math.Max(need, 1)];
        }
    }

    /// <summary>打开阶段就失败：卡片停在失败态，重试键还能再点一次。</summary>
    private void PostDesktopFailed(CancellationToken token, string error,
        CameraNetDiagnostics.CameraDiagnosis? diagnosis)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (token.IsCancellationRequested) return;
            IsConnecting = false;
            IsLive = false;
            IsConnecting = false;
            LiveStatus = "未连接";
            LiveHint = $"打开画面失败：{error}";
            RouterTrustOffered = diagnosis?.CanTrustRouter == true;
            StopHostPowerWatch();
            _uiTimer?.Stop();
            _uiTimer = null;
            Main.AppendLog($"桌面画面解码失败：{error}");
            // 本机直连失败：重查防火墙，需要时把「一键放行」挂出来（仅局域网开着还会自动申请一次）
            if (diagnosis is { LocalConnectionFailed: true } or { FirewallSuspect: true })
                CameraFirewallAllow.NotifyLocalFailure();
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
            IsLanKnown = false;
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
            StopHostPowerWatch();
            _uiTimer?.Stop();
            _uiTimer = null;
            IsLive = false;
            IsConnecting = false;
            LiveStatus = "未连接";
            LiveHint = failure.Text.Length > 0 ? failure.Text : "画面中断：摄像机可能离线或网络断开。";
            Main.AppendLog($"桌面画面重连放弃：{failure.Kind} {failure.Raw}");
        });
    }

    /// <summary>界面侧按 <see cref="CardFrameIntervalMs"/> 取帧：只画最新一帧，解码再快也不会把消息队列灌满。</summary>
    private void StartFramePump()
    {
        _uiTimer?.Stop();
        _uiTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(CardFrameIntervalMs), DispatcherPriority.Render,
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
            if (_frameToken.IsCancellationRequested) return;
            BlitFrame(_frameBuf, _frameWidth, _frameHeight);
            if (IsConnecting || !IsLive)
            {
                IsConnecting = false;
                IsLive = true;
                LiveHint = "";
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
    private void StartCameraSound(string streamName, CancellationToken token)
    {
        var rtsp = CameraGo2Rtc.RtspUrl;
        if (string.IsNullOrEmpty(rtsp) || string.IsNullOrEmpty(streamName)) return;

        // 静音开播（桌面卡默认如此）：连音轨都不接，省掉一条 RTSP 线程和整条音频解码 / 清洗链；
        // 点声音键或开始对讲时再按需接上。
        if (!IsTalking && !(_soundWanted ?? !Main.CameraMuteOnOpen)) return;

        var player = new CameraAudioPlayer { Muted = true };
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
            if (token.IsCancellationRequested || (attempt > 0 && !CameraReconnect.Wait(1200, token)))
            {
                player.Dispose();
                return;
            }
            var candidate = new CameraAudioSource();
            candidate.Pcm += pcm =>
            {
                if (token.IsCancellationRequested) return;
                Volatile.Write(ref _lastAudioTick, Environment.TickCount64);
                _cameraRecorder?.AddPcm(pcm);
                _cameraWavRecorder?.AddPcm(pcm);
                player.Add(pcm);
            };
            // 这条被同一台设备别处（抽屉 / 独立窗）新接的音轨顶掉了：声音已停，卡上的喇叭图标要收回去
            candidate.Preempted += () => Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_audioSource, candidate)) SoundOn = false;
            });
            if (candidate.Start(rtsp, streamName, out error, token))
            {
                source = candidate;
                break;
            }
            candidate.Dispose();
        }

        if (source == null)
        {
            player.Dispose();
            Dispatcher.UIThread.Post(() =>
            {
                if (!token.IsCancellationRequested && _audioSource is { IsRunning: false }) StopLiveAudio();
            });
            Main.AppendLog($"桌面画面没有声音：{error}");
            return;
        }

        // 停播和换台都在界面线程，确认是当前这一轮才接管音轨。
        Dispatcher.UIThread.Post(() =>
        {
            if (token.IsCancellationRequested)
            {
                source.Dispose();
                player.Dispose();
                return;
            }
            if (_audioSource != null) StopLiveAudio();
            _audioSource = source;
            _audioPlayer = player;
            SoundAvailable = true;
            // 桌面上突然出声比在详情页里更扰人，默认仍按「打开时静音」；
            // 对讲开始时临时打开，这张卡上点过声音键的就按用户的选择，不再被全局偏好盖掉
            var want = _soundWanted ?? (IsTalking || !Main.CameraMuteOnOpen);
            SoundOn = source.IsRunning && want;
            player.Muted = !SoundOn;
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
            var token = _playback?.ActiveToken ?? new CancellationToken(canceled: true);
            var streamName = CardStreamName;
            StopLiveAudio();
            if (!string.IsNullOrEmpty(streamName) && IsStreaming && !token.IsCancellationRequested)
                _ = Task.Run(() => StartCameraSound(streamName, token), token);
            return;
        }

        if (_audioPlayer != null)
        {
            if (SoundOn)
            {
                _audioPlayer.Muted = false;
            }
            else
            {
                // 静音就把音轨整条停掉：不再占着 RTSP 连接，也不再白跑音频解码与清洗链；想听时再按需重接
                StopLiveAudio();
            }
            return;
        }

        // 开播时音轨没接上（画面源刚起来会掐 RTSP / 设备出音轨慢）：想听时再试一次
        if (SoundOn && IsLive && !_audioRetrying)
        {
            var token = _playback?.ActiveToken ?? new CancellationToken(canceled: true);
            var streamName = CardStreamName;
            if (!string.IsNullOrEmpty(streamName) && !token.IsCancellationRequested)
            {
                _audioRetrying = true;
                _ = Task.Run(() =>
                {
                    try { StartCameraSound(streamName, token); }
                    finally { _audioRetrying = false; }
                }, token);
            }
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
        if (_camera is not { IsCamera: true } || string.IsNullOrEmpty(CameraGo2Rtc.BaseUrl) || CardStreamName.Length == 0)
        {
            TalkHint = "画面源还没起来";
            return;
        }

        var session = new CameraTalkSession(CardStreamName, CameraGo2Rtc.BaseUrl,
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
        if (_audioPlayer != null)
        {
            _audioPlayer.Muted = false;
            return;
        }
        // 开播时是静音的、音轨根本没接：对讲临时把音轨接上
        if (!IsLive || _audioRetrying) return;
        var token = _playback?.ActiveToken ?? new CancellationToken(canceled: true);
        var streamName = CardStreamName;
        if (string.IsNullOrEmpty(streamName) || token.IsCancellationRequested) return;
        _audioRetrying = true;
        _ = Task.Run(() =>
        {
            try { StartCameraSound(streamName, token); }
            finally { _audioRetrying = false; }
        }, token);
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

        var decoder = _playback?.Decoder;
        if (decoder is not { IsOpen: true })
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

        var decoder = _playback?.Decoder;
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
    /// 钉住的那台当前找不到（别家摄像头且「监控显示所有家庭」没开 / 设备被删）留空，
    /// 空态提示并给「换一台」，不静默顶成当前家庭的默认摄像头；等它重新出现再自动接回。
    /// </summary>
    private MijiaDevice? ResolveCamera()
    {
        var did = Model.CameraDid;
        return !string.IsNullOrEmpty(did) ? Main.CameraByDid(did) : Main.DesktopCamera;
    }

    /// <summary>
    /// 换摄像头浮层的候选：每次打开都重建，设备表换代后名称 / 房间也能跟上。
    /// 当前项按这块卡实际在看的那台标，不是全局默认那台。
    /// 开着「监控显示所有家庭」时，Main.CameraOptions 里也带着其他家庭的摄像头（标注带家庭名）。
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
                IsOnline = option.IsOnline,
            });
        }

        CameraPicks.Clear();
        foreach (var pick in picks.OrderBy(p => index.TryGetValue(p.Did, out var rank) ? rank : int.MaxValue))
            CameraPicks.Add(pick);

        OnPropertyChanged(nameof(ShowCameraPicker));
        OnPropertyChanged(nameof(CameraPickTip));
        OnPropertyChanged(nameof(CanPickMissingCamera));
    }

    /// <summary>
    /// 在这块卡上换一台：先把旧那一路彻底停掉（画面、声音、对讲、录像一起收），
    /// 再按新那台直接开播——换台就是「我要看这台」，不该还要再点一次播放。
    /// 钉住 did 的副卡改自己的 <see cref="DesktopGroupModel.CameraDid"/>；
    /// 主监控卡跟随设置，改的是全局选中项，设置页和首页同步。
    /// </summary>
    public void PickCamera(string? did)
    {
        if (string.IsNullOrEmpty(did)) return;
        if (string.Equals(did, _camera?.Did, StringComparison.Ordinal)) return;

        // 切台就是要看新的：先让旧流收干净，再把意愿置回「要播」，由 LoadDevices 接上新的那台
        _wantLive = true;
        StopLiveCore("正在切换摄像头…");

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
            NotifyEmptyState();
            return;
        }

        var previousDid = _camera?.Did ?? "";
        var changedDevice = !ReferenceEquals(next, _camera);
        _camera = next;
        // 换到另一台摄像头：这张卡记的镜头选择跟着作废，按新设备重新来
        if (changedDevice && previousDid.Length > 0 &&
            !string.Equals(previousDid, next?.Did ?? "", StringComparison.Ordinal) && Model.CameraLens.Length > 0)
        {
            Model.CameraLens = "";
            DesktopHost.Save();
        }
        if (changedDevice)
        {
            StopTalkCore("");
            OnPropertyChanged(nameof(TalkSupported));
            OnPropertyChanged(nameof(ShowTalkInline));
            OnPropertyChanged(nameof(CameraTalkActionText));
            RefreshTalkState();
            // 换了一台：声音偏好跟着这台已存的选择还原，不再沿用旧卡上的临时意愿
            RestoreSoundForCamera();
        }
        Ptz.Configure(next);
        // 镜头开关与当前镜头按这张卡自己记的来（没选过才跟随这台设备的全局选择）
        SyncLens();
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
            NotifyEmptyState();
        }
        else if (e.PropertyName == nameof(MainViewModel.IsLoadingAllHomesSources))
        {
            NotifyEmptyState();
        }
    }

    /// <summary>加载 / 空态 / 找不到钉住的摄像头这几面一起通知，调用方不用逐个记。</summary>
    private void NotifyEmptyState()
    {
        foreach (var name in new[]
                 {
                     nameof(IsLoading), nameof(IsEmpty), nameof(EmptyHint), nameof(ShowCornerMenu),
                     nameof(IsPinnedCameraMissing), nameof(ShowMissingCamera), nameof(CanPickMissingCamera)
                 })
        {
            OnPropertyChanged(name);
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
                // 名称里写着「双镜头 / 双摄」的靠它认，改了名顺手重判一次
                SyncLens();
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
                     nameof(EmptyHint), nameof(ShowCornerMenu), nameof(IsPinnedCameraMissing),
                     nameof(ShowMissingCamera), nameof(CanPickMissingCamera),
                     nameof(CameraName), nameof(CameraRoom), nameof(CameraMeta),
                     nameof(IsOnline), nameof(IsBatteryCamera), nameof(ShowPowerWarn), nameof(PowerWarnText),
                     nameof(CanToggleSound), nameof(CanTogglePtz), nameof(SoundLabel), nameof(SoundTip),
                     nameof(ShowLensSwitch), nameof(CanToggleLens), nameof(ShowLensToggle),
                     nameof(ShowTalkInline), nameof(ShowPtzInline), nameof(ShowLensInline),
                     nameof(CameraTalkActionText), nameof(CameraTalkEnabled),
                     nameof(CameraPtzActionText), nameof(CameraPtzOn), nameof(CameraLensActionText), nameof(CameraLensOn)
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
        CameraFirewallAllow.Changed -= OnFirewallAllowChanged;
        CameraFirewallAllow.Allowed -= OnFirewallAllowed;
    }
}

/// <summary>桌面监控卡换摄像头浮层里的一台。</summary>
public sealed class CameraPickItem
{
    public required string Label { get; init; }

    /// <summary>房间 / 家庭标注；未分配房间时为 null，不占位。</summary>
    public string? Meta { get; init; }

    public required string Did { get; init; }

    /// <summary>是否就是这块卡眼下在看的那台（选中态只用颜色区分，不加勾）。</summary>
    public bool IsCurrent { get; init; }

    /// <summary>设备是否在线：离线行尾标「离线」，名称压暗一档。</summary>
    public bool IsOnline { get; init; } = true;
}
