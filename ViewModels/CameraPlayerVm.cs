// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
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
    private MijiaDevice _device;
    private readonly Action<string> _log;

    /// <summary>回看下拉的候选来源：宿主注入（当前家庭 + 开着「监控显示所有家庭」时其他家庭的摄像头），打开下拉时现取。</summary>
    private readonly Func<IReadOnlyList<MijiaDevice>>? _cameras;

    /// <summary>下拉候选那行弱色标注：宿主注入，本家庭写房间、其他家庭补上家庭名。</summary>
    private readonly Func<MijiaDevice, string?>? _cameraMeta;

    /// <summary>
    /// 这一路打开画面时要不要先静音。
    /// 单窗按设置里的全局偏好；监控大屏每一路用自己上次留下的选择，
    /// 所以声音键在没播时点一下改的就是这里（下次开播照这个来）。
    /// </summary>
    public bool StartMuted { get; set; }

    /// <summary>界面刷新与解码转帧的间隔（毫秒）。独立窗 / 抽屉默认 40（25fps）；大屏格子、托盘预览设成 66 左右（约 15fps）省 CPU。</summary>
    public int FrameIntervalMs { get; set; } = 40;

    public CameraPlayerVm(MijiaDevice device, Action<string> log, bool muteOnOpen, bool? startMuted = null,
        Func<IReadOnlyList<MijiaDevice>>? cameras = null, Func<MijiaDevice, string?>? cameraMeta = null)
    {
        _device = device;
        _log = log;
        _cameras = cameras;
        _cameraMeta = cameraMeta;
        StartMuted = startMuted ?? muteOnOpen;
        // 还没接上音轨时，声音键先按预置值落一次：停着的这一路也能看出下次开播出不出声
        CameraSoundOn = !StartMuted;
        CameraWindowTitle = $"{device.Name} · 实时画面";
        // 云台转向只认正在播的那条会话；方向盘按这台自己的选择决定露不露
        Viewpoints = new CameraViewpointsVm(Ptz, log, CaptureViewpointFrame);
        Ptz.Log = log;
        // 云台 / 变焦命令要发到这一路实际在播的流（拆两格固定主镜头时带 -lens1，不能拿 did 直接发）
        Ptz.ResolveSource = () => StreamName;
        Zoom.ResolveSource = () => StreamName;
        Ptz.Configure(device);
        Viewpoints.Configure(device);
        Zoom.Log = log;
        Zoom.Configure(device);
        // 镜头切换：换镜头要停旧流再按新源重连；本来停着就只记选择，下次开播生效
        Lens.Log = log;
        Lens.Configure(device);
        Lens.Restart = async second =>
        {
            var resume = IsCameraLive || IsCameraConnecting;
            if (resume) StopCore("");
            // 用户主动切镜头就按新选择走，不再钉在第一颗镜头
            PinnedFirstLens = false;
            CameraGo2Rtc.SetLens(Did, second);
            if (resume) await StartCameraLive();
        };
        // 窗一开先把电源状态摸一次：电池摄像机 / 这台电脑在用电池，进窗就该看到提示
        RefreshHostPower();
        // 防火墙放行是全局一份状态：任意一处放行成功，所有画面上的提示一起收起
        FirewallNeedAllow = CameraFirewallAllow.NeedAllow;
        FirewallBusy = CameraFirewallAllow.Busy;
        CameraFirewallAllow.Changed += OnFirewallAllowChanged;
        CameraFirewallAllow.Allowed += OnFirewallAllowed;
    }

    public MijiaDevice Device => _device;

    public string Did => _device.Did;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReview))]
    [NotifyPropertyChangedFor(nameof(ShowReviewCameraPicker))]
    [NotifyPropertyChangedFor(nameof(ShowActionBar))]
    private CameraReviewVm? _review;

    /// <summary>这扇窗现在显示的是回看内容，不是实时画面。</summary>
    public bool IsReview => Review != null;

    /// <summary>底部那排功能键只在实时画面里出现：回看时那排键回到顶栏右侧，迷你告警窗整条不要。</summary>
    public bool ShowActionBar => !IsAlertMini && !IsReview;

    // ===== 标题与画面状态 =====

    [ObservableProperty] private string _cameraWindowTitle = "实时画面";

    // ===== 告警迷你窗 =====

    /// <summary>
    /// 这一扇是告警直接弹出来的迷你窗：整块只有画面这一层框，名字、事件与「查看详情」直接压在画面上，
    /// 镜头和云台键不出现，画面打不开时可就地重试。手动打开的窗一律是 false。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowActionBar))]
    private bool _isAlertMini;

    /// <summary>迷你窗下沿的摄像头名字。</summary>
    [ObservableProperty] private string _alertHead = "";

    /// <summary>迷你窗下沿那条：时间 + 检测到什么。</summary>
    [ObservableProperty] private string _alertBody = "";

    /// <summary>迷你窗右上角的自动关闭倒计时（如「15 秒后自动关闭」）；常驻窗为空串。</summary>
    [ObservableProperty] private string _alertCountdown = "";

    /// <summary>点「查看详情」时由宿主接的回调（一般是打开这台的云回看并定位到该事件）。</summary>
    public Action? AlertDetail { get; set; }

    private long _nextAlertRetryAt;

    /// <summary>新告警只唤醒上次失败的迷你窗。手动停止会清空错误，正在重连时也不能另起一条流。</summary>
    internal void RetryFailedAlert(MijiaDevice device)
    {
        if (device.Did != Did || !ShouldRetryAlert(IsAlertMini, IsReview, IsCameraLive || IsCameraConnecting,
                CameraLiveError, Environment.TickCount64, _nextAlertRetryAt)) return;
        // 同一设备的对象可能已被刷新，用新上报的地址重开。
        _device = device;
        _ = RestartCameraLive();
    }

    internal static bool ShouldRetryAlert(bool mini, bool review, bool busy, string? error, long now, long retryAt)
        => mini && !review && !busy && !string.IsNullOrEmpty(error) && now >= retryAt;

    /// <summary>画面已经解出帧、正在播。</summary>
    [ObservableProperty] private bool _isCameraLive;

    /// <summary>还在等第一帧：画面上转圈，别先给一块黑。</summary>
    [ObservableProperty] private bool _isCameraConnecting;

    [ObservableProperty] private string _cameraLiveStatus = "未打开";

    [ObservableProperty] private string _cameraLiveBadge = "";

    /// <summary>这一路的实时画面在局域网里直连传输：徽标旁挂「局域网监控」。</summary>
    [ObservableProperty] private bool _cameraLan;

    /// <summary>画面源已经给出取流路径：没给之前两边都不挂，免得先闪一下「云端」。</summary>
    [ObservableProperty] private bool _cameraLanKnown;

    /// <summary>画面已经出图、且确认不是局域网直连：标题栏标「云端监控」。</summary>
    public bool CameraCloud => IsCameraLive && CameraLanKnown && !CameraLan;
    partial void OnCameraLanChanged(bool value) => OnPropertyChanged(nameof(CameraCloud));
    partial void OnCameraLanKnownChanged(bool value) => OnPropertyChanged(nameof(CameraCloud));

    [ObservableProperty] private string _cameraLiveHint = "";

    /// <summary>
    /// 最近一次「没打开」的原因：连不上、解码失败、中途断流都写这里。
    /// 独立窗的空态把它摆在播放键下面——不然点完播放又退回空态，用户不知道是为什么。
    /// </summary>
    [ObservableProperty] private string _cameraLiveError = "";

    // ===== 唤醒提示（门锁猫眼 / 电池机） =====

    /// <summary>电池机 / 门锁猫眼正在被唤醒：加载态文案换成「正在唤醒…」，别让人以为一直卡在连接。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraLoadingLabel))]
    private bool _isCameraWaking;

    /// <summary>连接中的加载态文案：唤醒阶段明确说正在唤醒，其余时间仍是正在连接。</summary>
    public string CameraLoadingLabel =>
        IsCameraWaking && IsCameraConnecting ? "正在唤醒设备…" : "正在连接摄像机…";

    /// <summary>唤醒开始 / 结束从后台线程切回 UI 更新文案；已经不在连接时不再点亮。</summary>
    private void SetCameraWaking(bool waking) => Dispatcher.UIThread.Post(() =>
    {
        if (waking && !IsCameraConnecting) return;
        IsCameraWaking = waking;
    });

    // ===== 路由安全提示 / 信任当前网络 =====

    /// <summary>这次失败提示了检查路由器安全，且用户还没信任当前网络。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRouterTrust))]
    private bool _routerTrustOffered;

    /// <summary>失败空态里挂「已关闭路由器安全，信任并重试」：局域网直连失败、防火墙不需要放行时挂出来。</summary>
    public bool ShowRouterTrust =>
        RouterTrustOffered && !IsReview && !IsAlertMini
        && !IsCameraLive && !IsCameraConnecting && CameraLiveError.Length > 0;

    /// <summary>用户已关掉路由器安全防护：记住信任选择并马上重连一次。</summary>
    [RelayCommand]
    private async Task TrustRouter()
    {
        AppSettingsStore.SetCameraRouterTrusted(true);
        RouterTrustOffered = false;
        _log($"{_device.Name} 已关掉路由器安全防护并信任当前网络");
        await RestartCameraLive();
    }

    // ===== 防火墙放行 =====

    /// <summary>本机防火墙还没放行取流组件（或画面失败后判定需要放行）：空态里挂「一键放行」。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFirewallAllow))]
    private bool _firewallNeedAllow;

    /// <summary>正在等管理员确认：按钮一起置灰。</summary>
    [ObservableProperty]
    private bool _firewallBusy;

    /// <summary>
    /// 画面打开失败、本机防火墙又没放行取流组件时，在空态上挂「一键放行」。
    /// 放行成功后由 <see cref="CameraFirewallAllow"/> 全局收起，其他画面上的提示一起消失。
    /// </summary>
    public virtual bool ShowFirewallAllow =>
        FirewallNeedAllow && !IsReview && !IsAlertMini
        && !IsCameraLive && !IsCameraConnecting && CameraLiveError.Length > 0;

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
        if (!IsCameraLive && !IsCameraConnecting && CameraLiveError.Length > 0)
            _ = RestartCameraLive();
    }

    /// <summary>空态一键放行：和监控大屏、详情页共用同一次管理员确认。</summary>
    [RelayCommand]
    private async Task AllowFirewall()
    {
        var (ok, error) = await CameraFirewallAllow.AllowAsync();
        _log(ok
            ? $"{_device.Name} 已给取流组件放行防火墙"
            : $"{_device.Name} 没能放行防火墙：{(string.IsNullOrEmpty(error) ? "管理员确认被取消了" : error)}");
    }

    [ObservableProperty] private IImage? _cameraLiveFrame;

    /// <summary>每换一帧加一，给画面控件发重绘信号（同一个位图赋值不会自己触发重绘）。</summary>
    [ObservableProperty] private int _cameraFrameVersion;

    // ===== 声音 =====

    /// <summary>这一路有没有接上音轨；没接上时声音键不显示「正在出声」，但仍能预置下次开播的选择。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraSoundLabel))]
    private bool _cameraSoundAvailable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraSoundLabel))]
    private bool _cameraSoundOn;

    /// <summary>
    /// 声音键永远能点：只按这台有没有声音通路（第二颗镜头没有音轨）决定，
    /// 和画面开没开、音轨接没接上无关——没开播时点一下改的是「下次开播要不要出声」。
    /// </summary>
    public bool CanToggleSound => !_device.IsCameraVideoOnly && !SecondLens;

    /// <summary>声音键上的字按预置 / 当前状态写，未开播时也能看出下次开播出不出声。</summary>
    public string CameraSoundLabel => CameraSoundOn ? "声音" : "静音";

    // ===== 对讲（点击开关） =====

    /// <summary>这一路能不能对讲：真摄像机 / 门铃，且不是双摄的第二颗镜头。</summary>
    public bool TalkSupported => _device.IsCameraTalkSupported && !SecondLens;

    [ObservableProperty] private bool _canTalk;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TalkLabel))]
    private bool _isTalking;

    public string TalkLabel => IsTalking ? "结束对讲" : "对讲";

    /// <summary>对讲失败原因 / 状态提示；空串表示没有要说的。</summary>
    [ObservableProperty] private string _talkHint = "";

    private CameraTalkSession? _talk;
    private CameraTalkSession? _talkPending;
    private DispatcherTimer? _talkFirstFrameTimer;

    // ===== 截图 / 录像 =====

    [ObservableProperty] private bool _isCameraRecording;

    /// <summary>录像按钮上的字：没录是「录像」，录起来是已录时长；等关键帧时是「等待」。</summary>
    [ObservableProperty] private string _cameraRecordLabel = "录像";

    [ObservableProperty] private string _cameraCaptureToast = "";

    // ===== 云台 =====

    public CameraPtzPad Ptz { get; } = new();

    /// <summary>保存的视角：四角按钮展开底部一行，点一个把云台转回对应角度；跟着云台方向键一起出现。</summary>
    public CameraViewpointsVm Viewpoints { get; }

    /// <summary>物理变焦键：只有画面在播才发得出去，没有变焦镜头的摄像头按用户自己的选择露出。</summary>
    public CameraZoomPad Zoom { get; } = new();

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
            OnPropertyChanged(nameof(TalkSupported));
            OnPropertyChanged(nameof(CanToggleSound));
            RefreshTalkState();
        }
    }

    private bool _secondLens;

    /// <summary>
    /// 这一路固定播第一颗镜头（监控大屏拆两格时的主格）：流名单独带 -lens1 后缀，
    /// 不跟设备的全局镜头选择，别处切镜头也改不到它。拆回一格时清掉。
    /// </summary>
    public bool PinnedFirstLens
    {
        get => _pinnedFirstLens;
        set
        {
            if (_pinnedFirstLens == value) return;
            _pinnedFirstLens = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StreamName));
        }
    }

    private bool _pinnedFirstLens;

    /// <summary>画面源里这一路的流名（第二颗镜头带 -lens2 后缀，拆两格的主镜头带 -lens1）。</summary>
    public string StreamName => CameraGo2Rtc.StreamName(_device.Did, SecondLens, PinnedFirstLens);

    partial void OnIsCameraLiveChanged(bool value)
    {
        Ptz.SetLive(value);
        Zoom.SetLive(value);
        RefreshTalkState();
        OnPropertyChanged(nameof(CameraCloud));
        // 耗电提示只挂在真在看画面上：停止后「看完请停止」已经没有对象
        OnPropertyChanged(nameof(ShowPowerWarn));
    }

    partial void OnIsCameraConnectingChanged(bool value)
    {
        RefreshTalkState();
        OnPropertyChanged(nameof(ShowPowerWarn));
    }

    /// <summary>空态的「一键放行」跟着播放 / 失败状态一起刷新。</summary>
    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(IsCameraLive) or nameof(IsCameraConnecting)
            or nameof(CameraLiveError) or nameof(IsReview) or nameof(IsAlertMini))
        {
            OnPropertyChanged(nameof(ShowFirewallAllow));
            OnPropertyChanged(nameof(ShowRouterTrust));
        }
        if (e.PropertyName == nameof(IsCameraConnecting))
            OnPropertyChanged(nameof(CameraLoadingLabel));
    }

    /// <summary>只有画面真接上了才能说话；停流时把正在说的收掉。</summary>
    private void RefreshTalkState()
    {
        CanTalk = TalkSupported && IsCameraLive && !IsCameraConnecting;
        if (!CanTalk && (IsTalking || _talkPending != null)) StopTalking("画面已停止，对讲已结束");
    }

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

    private CameraReconnect? _playback;
    private protected Action<CancellationToken>? BeforeRemoteOpen { get; init; }
    private protected CameraNetDiagnostics.CameraDiagnosis? OpenDiagnosis { get; private set; }
    private protected bool RecoverOnNetworkChange { get; private set; }
    private CameraAudioSource? _audio;
    private CameraAudioPlayer? _audioPlayer;
    /// <summary>用户在界面上点声音键触发的那一次重接还没跑完：别叠着连开好几条 RTSP。</summary>
    private volatile bool _audioRetrying;
    private CameraMp4Recorder? _recorder;
    private CameraWavRecorder? _wavRecorder;
    private DispatcherTimer? _recordTimer;
    private DispatcherTimer? _toastTimer;
    private bool _streamVideoOnly;
    private CancellationTokenSource? _cts;
    private WriteableBitmap? _bitmap;
    private int _bitmapWidth;
    private int _bitmapHeight;

    /// <summary>
    /// 每次开播 / 停止各自加一：连接过程中用户又把画面停了（或关了窗），
    /// 晚回来的 EnsureAsync 不能再把流挂上；反过来命令也不会因为一次异常永远卡在「正在连接」。
    /// </summary>
    private int _startGeneration;

    // 解码线程与界面之间只留最新一帧：界面慢就丢帧，不排队。
    private readonly object _frameLock = new();
    private byte[]? _frameBuf;
    private int _frameWidth;
    private int _frameHeight;
    private bool _frameDirty;
    private CancellationToken _frameToken;
    private DispatcherTimer? _uiTimer;

    /// <summary>窗打开就自己连：用户点「放大」的意思是现在就想看，不用再点一次播放。</summary>
    [RelayCommand]
    public Task StartCameraLive() => StartCameraLiveCore(refresh: CameraLiveError.Length > 0);

    /// <summary>手动重试或设备恢复在线时，重新确认这一路的画面源登记。</summary>
    protected Task RestartCameraLive() => StartCameraLiveCore(refresh: true);

    private async Task StartCameraLiveCore(bool refresh)
    {
        // 正在连（IsCameraLive 在第一次 await 前就置上了）或已经在播：再点不算，
        // 不靠额外的 _starting 标志——那个标志一旦被异常跳过就永远点不动了。
        if (IsCameraLive || IsCameraConnecting) return;
        // 告警连发时限制自动重试频率，手动重试无需等待。
        if (IsAlertMini && refresh) _nextAlertRetryAt = Environment.TickCount64 + 15_000;
        var generation = ++_startGeneration;

        CameraLiveStatus = "正在连接…";
        CameraLiveBadge = "";
        OpenDiagnosis = null;
        RouterTrustOffered = false;
        RecoverOnNetworkChange = false;
        CameraLiveHint = "";
        CameraLiveError = "";
        IsCameraWaking = false;
        CameraLanKnown = false;
        CameraLan = false;
        IsCameraLive = true;
        // 大屏达到并发上限时，状态通知可能已同步撤销本次开播。
        if (generation != _startGeneration) return;
        IsCameraConnecting = true;
        StartHostPowerWatch();
        _log($"{_device.Name} 独立窗开始连接");

        try
        {
            var device = _device;
            var secondLens = SecondLens;
            var pinnedFirst = PinnedFirstLens && !secondLens;
            _cts?.Dispose();
            var cts = new CancellationTokenSource();
            _cts = cts;
            var token = cts.Token;
            var ensure = refresh
                ? await CameraGo2Rtc.EnsureLiveReconnectAsync(device, token, secondLens,
                        onWaking: SetCameraWaking, pinnedFirst: pinnedFirst)
                    .ConfigureAwait(true)
                : await CameraGo2Rtc.EnsureAsync(device, token, secondLens, SetCameraWaking, pinnedFirst)
                    .ConfigureAwait(true);
            // 等画面源的这段时间里用户停了画面 / 切了镜头：这一轮作废，别再挂一条没人要的流
            if (generation != _startGeneration) return;
            if (!ensure.ok)
            {
                FailToOpen(ensure.error, $"{_device.Name} 独立窗连接失败：{ensure.error}");
                return;
            }

            _streamVideoOnly = device.IsCameraVideoOnly || !CameraGo2Rtc.AudioAvailableFor(device) || secondLens;
            _playback = new CameraReconnect(device, ensure.baseUrl, token, secondLens, pinnedFirst)
            {
                FrameReady = QueueFrame,
                MinFrameIntervalMs = FrameIntervalMs,
                LinkChanged = (value, active) => Dispatcher.UIThread.Post(() =>
                {
                    if (active.IsCancellationRequested) return;
                    CameraLan = value;
                    CameraLanKnown = true;
                }),
                BadgeChanged = (badge, active) => Dispatcher.UIThread.Post(() =>
                {
                    if (!active.IsCancellationRequested) CameraLiveBadge = badge;
                }),
                StartAudio = StartAudio,
                BeforeRemoteOpen = BeforeRemoteOpen,
                OpenFailed = (error, diagnosis) => PostOpenFailed(cts, error, diagnosis),
                Broken = failure => PostStreamBroken(cts, failure),
                Reconnecting = attempt => ShowReconnecting(cts, attempt),
                GaveUp = failure => PostGaveUp(cts, failure),
                WakingChanged = SetCameraWaking,
            };
            _playback.Start("CameraPlayerDecode");
            StartFramePump();
        }
        catch (Exception ex)
        {
            if (generation != _startGeneration) return;
            var message = $"连接画面出错：{ex.GetBaseException().Message}";
            FailToOpen(message, $"{_device.Name} 独立窗连接出错：{ex.GetBaseException().Message}");
        }
    }

    /// <summary>连接阶段失败：状态收干净，把原因留在空态上，播放键还能再点一次。</summary>
    private void FailToOpen(string error, string log)
    {
        RecoverOnNetworkChange = error == CameraGo2Rtc.LocalNetworkRequired;
        CameraLiveError = error;
        CameraLiveHint = error;
        IsCameraLive = false;
        IsCameraConnecting = false;
        IsCameraWaking = false;
        CameraLiveStatus = "未打开";
        CameraLiveBadge = "";
        StopHostPowerWatch();
        _log(log);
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
        CameraFirewallAllow.Changed -= OnFirewallAllowChanged;
        CameraFirewallAllow.Allowed -= OnFirewallAllowed;
        StopCore("已关闭窗口");
        Review?.Dispose();
        Review = null;
        _toastTimer?.Stop();
        _toastTimer = null;
    }

    private void StopCore(string hint)
    {
        // 作废还在路上的那一轮开播（EnsureAsync 晚回来也不能再挂流）
        _startGeneration++;
        Viewpoints.CancelAim();
        Ptz.Stop();
        StopTalking("");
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
        CameraLanKnown = false;
        CameraLan = false;
        _cts?.Dispose();
        _cts = null;
        _playback = null;
        _uiTimer?.Stop();
        _uiTimer = null;
        IsCameraWaking = false;
        IsCameraLive = false;
        IsCameraConnecting = false;
        CameraLiveStatus = "未打开";
        CameraLiveBadge = "";
        OpenDiagnosis = null;
        RouterTrustOffered = false;
        RecoverOnNetworkChange = false;
        CameraLiveError = "";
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
    /// 在首帧后异步接声音，旧连接中止后不再挂回音轨。
    /// </summary>
    private void StartAudio(CancellationToken token)
    {
        if (_streamVideoOnly) return;
        // 默认静音的启动（大屏格子、托盘预览大多如此）：连音轨都不接，省掉一条 RTSP 线程和整条音频解码 / 清洗链。
        // 用户点声音键或开始对讲时再按需接上。
        if (StartMuted) return;
        var rtsp = CameraGo2Rtc.RtspUrl;
        var name = StreamName;
        if (string.IsNullOrEmpty(rtsp) || string.IsNullOrEmpty(name)) return;

        var player = new CameraAudioPlayer { Muted = true };
        if (!player.Available)
        {
            player.Dispose();
            return;
        }

        // 画面源在流刚起来的一小段时间里会把 RTSP 连接掐掉，重试几次基本就能接上
        CameraAudioSource? source = null;
        var error = "";
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (token.IsCancellationRequested || (attempt > 0 && !CameraReconnect.Wait(1500, token)))
            {
                player.Dispose();
                return;
            }
            var candidate = new CameraAudioSource();
            candidate.Pcm += pcm =>
            {
                if (token.IsCancellationRequested) return;
                _recorder?.AddPcm(pcm);
                _wavRecorder?.AddPcm(pcm);
                player.Add(pcm);
            };
            // 这条被同一台设备别处（抽屉 / 桌面卡）新接的音轨顶掉了：声音已停，按钮要收回去
            candidate.Preempted += () => Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_audio, candidate)) CameraSoundOn = false;
            });
            if (candidate.Start(rtsp, name, out error, token))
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
            Dispatcher.UIThread.Post(() =>
            {
                if (!token.IsCancellationRequested && _audio is { IsRunning: false }) StopAudio();
            });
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
            if (_audio != null) StopAudio();
            _audio = source;
            _audioPlayer = player;
            CameraSoundAvailable = true;
            // 按这一路的预置来：想听就点一下「声音」；对讲开始时会把 StartMuted 置回 false
            CameraSoundOn = source.IsRunning && !StartMuted;
            player.Muted = !CameraSoundOn;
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
            // 开播时音轨没接上（画面源刚起来会掐 RTSP / 设备出音轨慢）：想听时再试一次，而不是只记个预置
            if (CameraSoundOn && IsCameraLive && !_audioRetrying)
            {
                var token = _playback?.ActiveToken ?? new CancellationToken(canceled: true);
                if (!token.IsCancellationRequested)
                {
                    _audioRetrying = true;
                    _ = Task.Run(() =>
                    {
                        try { StartAudio(token); }
                        finally { _audioRetrying = false; }
                    });
                }
            }
            _log(CameraSoundOn ? "独立窗声音：开" : "独立窗声音：静音");
            return;
        }

        CameraSoundOn = !CameraSoundOn;
        StartMuted = !CameraSoundOn;
        if (CameraSoundOn && _audio is { IsRunning: false })
        {
            var token = _playback?.ActiveToken ?? new CancellationToken(canceled: true);
            StopAudio();
            if (!token.IsCancellationRequested) Task.Run(() => StartAudio(token));
            return;
        }
        if (!CameraSoundOn)
        {
            // 静音就把音轨整条停掉：不再占着 RTSP 连接，也不再白跑音频解码与清洗链；想听时再按需重接
            StopAudio();
            _log("独立窗声音：静音");
            return;
        }
        _audioPlayer.Muted = false;
        _log("独立窗声音：开");
    }

    // ===== 对讲：点击开关 =====

    /// <summary>
    /// 开始对讲：先把摄像头喇叭打开（画面源会等设备就绪），再开麦克风持续上传。
    /// 只复用正在播的那条 P2P 会话，不另起连接。
    /// </summary>
    [RelayCommand]
    private async Task StartTalk()
    {
        if (IsTalking || _talk != null || _talkPending != null) return;
        if (!CanTalk)
        {
            TalkHint = "画面还没接上，稍等一下再说话";
            return;
        }

        var baseUrl = CameraGo2Rtc.BaseUrl;
        if (string.IsNullOrEmpty(baseUrl))
        {
            TalkHint = "画面源还没起来，先打开一次实时画面";
            return;
        }

        var session = new CameraTalkSession(StreamName, baseUrl,
            msg => Dispatcher.UIThread.Post(() => _log(msg)));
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
            // 上传可能在 StartAsync 返回前就断了：这时会话还在 pending，也要把错误说出来
            if (ReferenceEquals(_talkPending, session))
            {
                _talkPending = null;
                TalkHint = message;
                ShowToast(message);
                _log($"{_device.Name} 对讲中断：{message}");
                return;
            }
            if (!ReferenceEquals(_talk, session)) return;
            _talk = null;
            IsTalking = false;
            RestoreSoundAfterTalk();
            TalkHint = message;
            ShowToast(message);
        });

        TalkHint = "";
        _talkPending = session;
        var error = await session.StartAsync();
        // 启动还没走完，用户已经松开 / 切了镜头 / 停了流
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
            ShowToast(error);
            _log($"{_device.Name} 对讲没打开：{error}");
            return;
        }

        _talk = session;
        IsTalking = true;
        // 对讲默认双向：上行说话时保留摄像头声音。外放会形成声学回声，建议戴耳机；
        // 不想听时点顶栏「声音」即时静音，不必结束对讲。
        EnsureTalkSound();

        // 2.5 秒还没收到任何麦克风数据：多半被系统隐私开关挡住了
        _talkFirstFrameTimer?.Stop();
        _talkFirstFrameTimer = new DispatcherTimer(TimeSpan.FromSeconds(2.5), DispatcherPriority.Normal, (_, _) =>
        {
            _talkFirstFrameTimer?.Stop();
            _talkFirstFrameTimer = null;
            if (!ReferenceEquals(_talk, session) || session.HasAudio) return;
            StopTalking("没有收到麦克风声音：检查系统「麦克风」权限，或换一个输入设备");
        });
        _talkFirstFrameTimer.Start();
        _log($"{_device.Name} 开始对讲");
    }

    [RelayCommand]
    private void StopTalk() => StopTalking("");

    /// <summary>对讲开关：点一下开始，再点一下结束；连接中再点会取消这一轮。</summary>
    [RelayCommand]
    private void ToggleTalk()
    {
        if (IsTalking || _talk != null || _talkPending != null) StopTalking("");
        else _ = StartTalk();
    }

    private void StopTalking(string hint)
    {
        _talkFirstFrameTimer?.Stop();
        _talkFirstFrameTimer = null;

        var pending = _talkPending;
        _talkPending = null;
        pending?.Stop();

        var talk = _talk;
        _talk = null;
        talk?.Dispose();

        if (IsTalking) _log($"{_device.Name} 结束对讲");
        IsTalking = false;
        RestoreSoundAfterTalk();
        if (hint.Length > 0)
        {
            TalkHint = hint;
            ShowToast(hint);
        }
    }

    private void RestoreSoundAfterTalk()
    {
        if (_audioPlayer != null) _audioPlayer.Muted = !CameraSoundOn;
    }

    /// <summary>
    /// 开始对讲时把本机声音接上：已有播放器就取消静音；音轨还在连接就等它接上。
    /// 声音键仍可在对讲中开关，用户不想听摄像头那头时点一下静音即可。
    /// </summary>
    private void EnsureTalkSound()
    {
        StartMuted = false;
        CameraSoundOn = true;
        if (_audioPlayer != null && _audio is { IsRunning: true })
        {
            _audioPlayer.Muted = false;
            return;
        }
        // 开播时是静音的、音轨根本没接：对讲临时把音轨接上
        var token = _playback?.ActiveToken ?? new CancellationToken(canceled: true);
        if (token.IsCancellationRequested || !IsCameraLive) return;
        if (_audio != null) StopAudio();
        if (_audioRetrying) return;
        _audioRetrying = true;
        _ = Task.Run(() =>
        {
            try { StartAudio(token); }
            finally { _audioRetrying = false; }
        });
    }

    // ===== 回看里的摄像头下拉 =====

    /// <summary>回看下拉里的候选：每台一份，打开下拉时按当前设备表重建。</summary>
    public ObservableCollection<CameraPickItem> CameraPicks { get; } = new();

    /// <summary>
    /// 回看时才给下拉：家里只有一台摄像头就还是那行名字，
    /// 不摆一个只能选自己的菜单。
    /// </summary>
    public bool ShowReviewCameraPicker => IsReview && CameraPicks.Count > 1;

    /// <summary>下拉里选了一台：换窗里的设备与回看内容由宿主接管（要重登记窗口）。</summary>
    public Action<string>? SwitchCamera { get; set; }

    /// <summary>重建下拉候选：当前这台标成选中，名字后面带房间。</summary>
    public void ReloadCameraPicks()
    {
        CameraPicks.Clear();
        var cameras = _cameras?.Invoke();
        if (cameras != null)
        {
            foreach (var cam in cameras)
            {
                CameraPicks.Add(new CameraPickItem
                {
                    Label = cam.Name,
                    Meta = _cameraMeta?.Invoke(cam)
                           ?? (cam.RoomName is { Length: > 0 } room && room != "未分配房间" ? room : null),
                    Did = cam.Did,
                    IsCurrent = string.Equals(cam.Did, _device.Did, StringComparison.Ordinal),
                    IsOnline = cam.IsOnline,
                });
            }
        }
        OnPropertyChanged(nameof(ShowReviewCameraPicker));
    }

    /// <summary>下拉里点了一台：同一台不算，交给宿主去换。</summary>
    public void PickCamera(string? did)
    {
        if (string.IsNullOrEmpty(did)) return;
        if (string.Equals(did, _device.Did, StringComparison.Ordinal)) return;
        SwitchCamera?.Invoke(did);
    }

    /// <summary>
    /// 回看窗里就地换一台：先把这一路收干净，设备、标题、云台与镜头配置一起换，
    /// 回看内容整块按新设备重建，仍停在原来的云 / SD 模式。
    /// </summary>
    public void SwitchDevice(MijiaDevice device, CameraReviewMode mode)
    {
        if (string.IsNullOrEmpty(device.Did)) return;
        if (string.Equals(device.Did, _device.Did, StringComparison.Ordinal)) return;

        // 声音、对讲、录像都挂在旧设备那条路上，换之前先停：留着就成了孤儿
        StopCore("已切换摄像头");
        _device = device;
        SecondLens = false;
        PinnedFirstLens = false;
        CameraWindowTitle = $"{device.Name} · 实时画面";
        Ptz.Configure(device);
        Viewpoints.Configure(device);
        Lens.Configure(device);

        OnPropertyChanged(nameof(Device));
        OnPropertyChanged(nameof(Did));
        OnPropertyChanged(nameof(StreamName));
        OnPropertyChanged(nameof(TalkSupported));
        OnPropertyChanged(nameof(PowerWarnText));
        OnPropertyChanged(nameof(ShowPowerWarn));

        var previous = Review;
        Review = new CameraReviewVm(device, _log, mode);
        previous?.Dispose();
        ReloadCameraPicks();
    }

    // ===== 回看（与实时画面共用这一扇窗） =====

    /// <summary>在这扇窗里切到回看：先停实时流，再按云 / SD 建回看内容。</summary>
    public void EnterReview(CameraReviewMode mode, CameraCloudEvent? focusEvent = null)
    {
        // 下拉候选按当前设备表现取一次：进回看这一刻有几台就能切几台
        ReloadCameraPicks();
        if (Review != null)
        {
            Review.SwitchTo(mode);
            // 已经开着回看时，把这条事件直接跳过去（告警提醒点进来就是这条路）
            if (focusEvent != null) Review.FocusCloudEvent(focusEvent);
            return;
        }

        StopCore("已切到回看");
        Review = new CameraReviewVm(_device, _log, mode, focusEvent);
    }

    /// <summary>从回看切回实时画面：把回看整个释放，再重新开流。</summary>
    public void ShowLive()
    {
        if (Review == null) return;
        var review = Review;
        Review = null;
        review.Dispose();
        _ = StartCameraLive();
    }

    /// <summary>开这台的 SD 卡回看；回看和直播不能并行，窗里先收掉实时流。</summary>
    [RelayCommand]
    private void OpenSdReview() => EnterReview(CameraReviewMode.Sd);

    /// <summary>开这台的云回看；同一扇窗里直接切到云模式。</summary>
    [RelayCommand]
    private void OpenCloudReview() => EnterReview(CameraReviewMode.Cloud);

    /// <summary>回看页右上角的「实时」：切回这一路的实时画面。</summary>
    [RelayCommand]
    private void ExitReview() => ShowLive();

    // ===== 投到桌面 =====

    /// <summary>
    /// 顶栏（以及监控大屏每一格）的「桌面」：把这一台摆成桌面上的一块监控卡，
    /// 关掉这扇窗也能在桌面接着看；桌面上已经有它时摆回空位、翻到前面，不再叠一块。
    /// </summary>
    [RelayCommand]
    private void AddToDesktop()
    {
        if (DesktopHost.AddCameraToDesktop(_device) == null)
        {
            ShowToast("桌面组件还没准备好，稍后再试");
            return;
        }
        ShowToast("已添加到桌面监控卡");
    }

    // ===== 截图 =====

    /// <summary>保存视角时取当前帧压示例缩略图；没在播或画面还没出来返回 null。</summary>
    private WriteableBitmap? CaptureViewpointFrame()
    {
        if (!IsCameraLive) return null;
        if (_bitmap == null || _bitmapWidth <= 0 || _bitmapHeight <= 0) return null;
        return _bitmap;
    }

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

    /// <summary>当前有一帧可保存的实时画面（独立窗、监控大屏格、AI 临时抓帧共用）。</summary>
    public bool HasLiveFrame => IsCameraLive && _bitmap is not null && _bitmapWidth > 0 && _bitmapHeight > 0;

    /// <summary>
    /// 把当前这一帧存成 PNG，给 AI 抓帧这类场景用（在界面线程调用）。
    /// 不写进用户的截图目录；只负责落盘，不管路径与清理。
    /// </summary>
    public bool TrySaveCurrentFrame(string path)
    {
        if (_bitmap is null || _bitmapWidth <= 0 || _bitmapHeight <= 0) return false;
        try
        {
            _bitmap.Save(path);
            return true;
        }
        catch
        {
            return false;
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

        var decoder = _playback?.Decoder;
        if (decoder is not { IsOpen: true })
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
        if (!recorder.Start(file, decoder.Codec, decoder.Extradata, w, h, decoder.Timescale, !_streamVideoOnly, out var error))
        {
            recorder.Dispose();
            ShowToast("录像没打开：" + error);
            _log($"录像没打开：{error}");
            return;
        }

        _recorder = recorder;
        // 声音直接编进 MP4；这台机器没有可用的 AAC 编码器时才退回同名 WAV
        if (!_streamVideoOnly && !recorder.AudioEnabled)
        {
            _wavRecorder = new CameraWavRecorder(Path.Combine(dir, stem + ".wav"));
            if (!string.IsNullOrEmpty(recorder.AudioError)) _log($"声音另存为 WAV：{recorder.AudioError}");
        }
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

        var decoder = _playback?.Decoder;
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

    /// <summary>打开阶段就失败：把原因留在空态上，播放键还能再点一次。</summary>
    private void PostOpenFailed(CancellationTokenSource cts, string error, CameraNetDiagnostics.CameraDiagnosis? diagnosis)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_cts, cts)) return;
            OpenDiagnosis = diagnosis;
            RouterTrustOffered = diagnosis?.CanTrustRouter == true;
            RecoverOnNetworkChange = diagnosis?.TransportFailed == true || error == CameraGo2Rtc.LocalNetworkRequired;
            CameraLiveError = $"打开画面失败：{error}";
            CameraLiveHint = $"打开画面失败：{error}";
            IsCameraLive = false;
            IsCameraConnecting = false;
            CameraLiveStatus = "未打开";
            _uiTimer?.Stop();
            StopHostPowerWatch();
            _log($"独立窗解码失败：{error}");
            // 本机直连失败：重查防火墙，需要时把「一键放行」挂出来（仅局域网开着还会自动申请一次）
            if (diagnosis is { LocalConnectionFailed: true } or { FirewallSuspect: true })
                CameraFirewallAllow.NotifyLocalFailure();
        });
    }

    /// <summary>断流当下：声音和录像先收尾，画面停在「正在重连」，别掉成失败态。</summary>
    private void PostStreamBroken(CancellationTokenSource cts, CameraStreamFailure failure)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_cts, cts)) return;
            StopAudio();
            StopRecording(notify: true);
            CameraLiveError = "";
            CameraLiveHint = failure.Text.Length > 0
                ? failure.Text
                : "画面中断：摄像机可能离线或网络断开。";
            CameraLiveStatus = "重连中";
            CameraLanKnown = false;
            CameraLiveBadge = "";
            _log($"独立窗断流：{failure.Kind} {failure.Raw}");
        });
    }

    private void ShowReconnecting(CancellationTokenSource cts, int attempt)
    {
        var text = CameraReconnect.Notice(attempt);
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_cts, cts)) return;
            // 保持「播着但要重连」的语义：格子上显示转圈和这句话，不掉成失败按钮
            IsCameraLive = true;
            IsCameraConnecting = true;
            CameraLiveStatus = "重连中";
            CameraLiveHint = text;
        });
    }

    /// <summary>重连次数用完：收干净状态，把最后一次的原因交给用户。</summary>
    private void PostGaveUp(CancellationTokenSource cts, CameraStreamFailure failure)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_cts, cts)) return;
            StopAudio();
            StopRecording(notify: true);
            RecoverOnNetworkChange = failure.Retryable;
            CameraLiveError = failure.Kind switch
            {
                CameraStreamFailureKind.FirstFrame => "已连接，但没有收到画面，请重试。",
                CameraStreamFailureKind.Stalled => "画面已中断，请重试。",
                _ => string.IsNullOrEmpty(failure.Text) ? "画面已中断，请重试。" : failure.Text,
            };
            CameraLiveHint = CameraLiveError;
            IsCameraLive = false;
            IsCameraConnecting = false;
            CameraLiveStatus = "未打开";
            _uiTimer?.Stop();
            StopHostPowerWatch();
            _log($"独立窗重连放弃：{failure.Kind} {failure.Raw}");
        });
    }

    /// <summary>界面侧按 <see cref="FrameIntervalMs"/> 取帧：只画最新一帧，解码再快也不会把消息队列灌满。</summary>
    private void StartFramePump()
    {
        _uiTimer?.Stop();
        _uiTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(Math.Clamp(FrameIntervalMs, 20, 200)),
            DispatcherPriority.Render, (_, _) => PumpFrame());
        _uiTimer.Start();
    }

    private void PumpFrame()
    {
        if (!IsCameraLive) return;
        lock (_frameLock)
        {
            if (!_frameDirty || _frameBuf == null) return;
            _frameDirty = false;
            if (_frameToken.IsCancellationRequested) return;
            Blit(_frameBuf, _frameWidth, _frameHeight);
            if (IsCameraConnecting)
            {
                IsCameraConnecting = false;
                CameraLiveHint = "";
                CameraLiveStatus = "播放中";
            }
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
