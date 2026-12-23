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
using MiHomeHub.Services.ThirdParty;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 摄像头内置画面：用程序自带的画面源取流、显卡硬解，直接把帧画进详情页。
/// 不弹浏览器、不调外部播放器，用户机器上不用预装任何东西。
/// </summary>
public partial class MainViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCameraPreviewVisible))]
    [NotifyPropertyChangedFor(nameof(ShowCameraPlayPrompt))]
    [NotifyPropertyChangedFor(nameof(ShowPowerWarn))]
    [NotifyPropertyChangedFor(nameof(CameraSoundAudible))]
    private bool _isCameraLive;

    /// <summary>
    /// 这台摄像头已经在独立窗里看：抽屉里的小画面整块停住（只留一句去处），
    /// 同一个摄像头不解两路。窗是常驻的，抽屉收起、换设备都不影响它；
    /// 窗自己关掉后这里会回落到 false，点播放就能回到抽屉里接着看。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCameraPreviewVisible))]
    [NotifyPropertyChangedFor(nameof(ShowCameraLoading))]
    [NotifyPropertyChangedFor(nameof(ShowCameraPlayPrompt))]
    private bool _isCameraTheater;

    /// <summary>小画面该不该画：播着、且这台没被独立窗接管。</summary>
    public bool IsCameraPreviewVisible => IsCameraLive && !IsCameraTheater;

    /// <summary>
    /// 小画面上那枚播放键 + 「画面没有打开」：独立窗接管时不出，
    /// 否则会和「关掉窗口后点播放」那句糊在同一块地方。
    /// </summary>
    public bool ShowCameraPlayPrompt => !IsCameraLive && !IsCameraTheater;

    /// <summary>
    /// 小画面上的加载动效：独立窗接管时整块停掉，
    /// 否则点阵和「正在连接摄像机」会压在「画面已在独立窗口播放」上面。
    /// </summary>
    public bool ShowCameraLoading => IsCameraConnecting && !IsCameraTheater;

    /// <summary>还在等第一帧：界面上转圈，别先给一块黑。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCameraLoading))]
    [NotifyPropertyChangedFor(nameof(ShowPowerWarn))]
    [NotifyPropertyChangedFor(nameof(CameraLoadingLabel))]
    private bool _isCameraConnecting;

    // ===== 唤醒提示（门锁猫眼 / 电池机） =====

    /// <summary>电池机 / 门锁猫眼正在被唤醒：加载态文案换成「正在唤醒…」，别让人以为一直卡在连接。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraLoadingLabel))]
    private bool _cameraWaking;

    /// <summary>抽屉小画面加载态文案：唤醒阶段明确说正在唤醒，其余时间仍是正在连接。</summary>
    public string CameraLoadingLabel =>
        CameraWaking && IsCameraConnecting ? "正在唤醒设备…" : "正在连接摄像机…";

    /// <summary>唤醒开始 / 结束从后台线程切回 UI 更新文案；已经不在连接时不再点亮。</summary>
    private void SetCameraWaking(bool waking) => Dispatcher.UIThread.Post(() =>
    {
        if (waking && !IsCameraConnecting) return;
        CameraWaking = waking;
    });
    /// <summary>当前画面流里有没有音轨：只描述现状，不决定声音键能不能点。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraSoundLabel))]
    [NotifyPropertyChangedFor(nameof(CameraSoundAudible))]
    private bool _cameraSoundAvailable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraSoundLabel))]
    [NotifyPropertyChangedFor(nameof(CameraSoundAudible))]
    private bool _cameraSoundOn;

    /// <summary>声音键上的字按预置 / 当前状态写，没接上音轨时也能看出要不要出声。</summary>
    public string CameraSoundLabel => CameraSoundOn ? "声音" : "静音";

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

    // ===== 对讲（点击开关） =====

    [ObservableProperty] private bool _canCameraTalk;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraTalkLabel))]
    private bool _isCameraTalking;

    [ObservableProperty] private string _cameraTalkHint = "";

    public bool CameraTalkSupported => DrawerDevice?.IsCameraTalkSupported == true;
    public string CameraTalkLabel => IsCameraTalking ? "结束对讲" : "对讲";
    [ObservableProperty] private string _cameraLiveStatus = "未打开";
    [ObservableProperty] private string _cameraLiveBadge = "";
    /// <summary>这一路的实时画面在局域网里直连传输：徽标旁挂「局域网监控」。</summary>
    [ObservableProperty] private bool _cameraLan;
    /// <summary>画面源已经给出取流路径：没给之前两边都不挂，免得先闪一下「云端」。</summary>
    [ObservableProperty] private bool _cameraLanKnown;
    /// <summary>画面已经出图、且确认不是局域网直连：标「云端监控」。</summary>
    public bool CameraCloud => IsCameraLive && CameraLanKnown && !CameraLan;
    partial void OnCameraLanChanged(bool value) => OnPropertyChanged(nameof(CameraCloud));
    partial void OnCameraLanKnownChanged(bool value) => OnPropertyChanged(nameof(CameraCloud));
    /// <summary>
    /// 实时画面那块提示卡：打不开的原因、声音静默、截图结果都走这一份。
    /// 语气决定配色，明细决定中间排什么，界面只有一套排版。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraNoticeShow))]
    [NotifyPropertyChangedFor(nameof(CameraNoticeShowBody))]
    [NotifyPropertyChangedFor(nameof(CameraNoticeShowPair))]
    [NotifyPropertyChangedFor(nameof(CameraNoticeShowTag))]
    [NotifyPropertyChangedFor(nameof(CameraNoticeShowFile))]
    [NotifyPropertyChangedFor(nameof(CameraNoticeShowNote))]
    [NotifyPropertyChangedFor(nameof(CameraNoticeShowAction))]
    [NotifyPropertyChangedFor(nameof(CameraNoticeShowSettings))]
    [NotifyPropertyChangedFor(nameof(CameraNoticeShowTrust))]
    [NotifyPropertyChangedFor(nameof(CameraNoticeIsBlock))]
    [NotifyPropertyChangedFor(nameof(CameraNoticeIsNotice))]
    [NotifyPropertyChangedFor(nameof(ShowCameraFirewallAllow))]
    private CameraNoteCard? _cameraNotice;

    public bool CameraNoticeShow => CameraNotice is not null;
    public bool CameraNoticeShowBody => !string.IsNullOrWhiteSpace(CameraNotice?.Body);
    public bool CameraNoticeShowPair => CameraNotice?.Detail == CameraNoteDetail.AddressPair;
    public bool CameraNoticeShowTag => CameraNotice?.Detail == CameraNoteDetail.AddressTag;
    public bool CameraNoticeShowFile =>
        CameraNotice is { Detail: CameraNoteDetail.File } file && !string.IsNullOrEmpty(file.File);
    public bool CameraNoticeShowNote => !string.IsNullOrWhiteSpace(CameraNotice?.Note);
    public bool CameraNoticeShowAction => !string.IsNullOrWhiteSpace(CameraNotice?.Action);
    /// <summary>这张提示要挂「去修改设置」：只有「仅局域网挡住了云端访问」这一类才挂。</summary>
    public bool CameraNoticeShowSettings => CameraNotice?.CanOpenCameraSettings == true;
    /// <summary>这张提示要挂「已关闭路由器安全，信任并重试」：局域网直连失败且还没信任过当前网络时挂。</summary>
    public bool CameraNoticeShowTrust => CameraNotice?.CanTrustRouter == true;
    public bool CameraNoticeIsBlock => CameraNotice?.Tone == CameraNoteTone.Block;
    public bool CameraNoticeIsNotice => CameraNotice?.Tone == CameraNoteTone.Notice;

    /// <summary>防火墙里真有一条拦着取流组件的规则（或出站默认被改成阻止）：一键放行入口常驻，直到真放行才收。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCameraFirewallAllow))]
    private bool _cameraFirewallNeedAllow;

    /// <summary>
    /// 常驻的「一键放行防火墙」：只有真被拦着时才挂出来，不跟着诊断卡走——
    /// 诊断卡换成别的原因、或画面停下来之后，放行这件事仍然没办完。
    /// 诊断卡自己已经带放行按钮时这里让位，避免同一屏出现两枚一样的按钮。
    /// </summary>
    public bool ShowCameraFirewallAllow =>
        CameraFirewallNeedAllow && ShowCameraPanel && !(CameraNotice?.CanAutoFix ?? false);

    private bool _cameraFirewallHooked;

    /// <summary>
    /// 后台重查一次「要不要放行」。放行状态全局只有一份（见 CameraFirewallAllow），
    /// 任意一处放行成功，抽屉和所有画面上的提示一起收起。
    /// </summary>
    private void RefreshCameraFirewallAllow()
    {
        if (!PlatformInfo.IsWindows) { CameraFirewallNeedAllow = false; return; }
        if (!_cameraFirewallHooked)
        {
            _cameraFirewallHooked = true;
            CameraFirewallAllow.Changed += OnCameraFirewallAllowChanged;
            CameraFirewallAllow.Allowed += OnCameraFirewallAllowed;
        }
        CameraFirewallNeedAllow = CameraFirewallAllow.NeedAllow;
        // 别的画面已经挂出来的失败提示不在这里收回（keepOffer）
        CameraFirewallAllow.Refresh(offerOnFailure: false, keepOffer: true);
    }

    private void OnCameraFirewallAllowChanged() => CameraFirewallNeedAllow = CameraFirewallAllow.NeedAllow;

    /// <summary>放行办成了：收起提示，停在失败卡上的这台自动重新打开画面。</summary>
    private void OnCameraFirewallAllowed()
    {
        CameraFirewallNeedAllow = false;
        if (IsCameraLive || IsCameraConnecting) return;
        if (DrawerDevice is not { IsCamera: true } d || _cameraStreamDid != d.Did) return;
        if (CameraNotice is { Tone: CameraNoteTone.Block }) _ = StartCameraLive();
    }

    [RelayCommand]
    private Task CopyCameraIssueFile() => CopyTextAsync(CameraNotice?.File ?? "");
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
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraToastShow))]
    [NotifyPropertyChangedFor(nameof(CameraToastDoneShow))]
    [NotifyPropertyChangedFor(nameof(CameraToastHintShow))]
    private string _cameraCaptureToast = "";
    /// <summary>这条结果是「已经办成了」：绿底；否则按叮嘱处理，走琥珀。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraToastDoneShow))]
    [NotifyPropertyChangedFor(nameof(CameraToastHintShow))]
    private bool _cameraToastDone;

    public bool CameraToastShow => !string.IsNullOrEmpty(CameraCaptureToast);
    public bool CameraToastDoneShow => CameraToastShow && CameraToastDone;
    public bool CameraToastHintShow => CameraToastShow && !CameraToastDone;

    /// <summary>云台方向键：抽屉、放大窗共用这一份（按住连发、松开停）。</summary>
    public CameraPtzPad Ptz { get; } = new();

    /// <summary>物理变焦键：会话同样来自这一路正在播的流，没播就发不出去。</summary>
    public CameraZoomPad Zoom { get; } = new();

    /// <summary>双镜头切换：抽屉这份决定显不显示切换键，换镜头后按新源重连。</summary>
    public CameraLensSwitch Lens { get; } = new();

    /// <summary>抽屉里这台是不是双摄（切换键的可见性）；单摄不露，独立窗接管时也不露——那一路归那扇窗管。</summary>
    public bool ShowCameraLensSwitch => Lens.Visible && !IsCameraTheater;

    /// <summary>镜头切换接线：只在抽屉里看过画面，重连也走抽屉这条流。</summary>
    private string _cameraLensDid = "";
    private bool _cameraLensHooked;

    private void ConfigureCameraLens()
    {
        _cameraLensDid = DrawerDevice?.Did ?? "";
        Lens.Log = Log;
        Lens.Configure(DrawerDevice);
        Lens.Restart = async second =>
        {
            var resume = IsCameraLive || IsCameraConnecting;
            if (resume) StopCameraLiveCore("");
            CameraGo2Rtc.SetLens(_cameraLensDid, second);
            if (resume) await StartCameraLive();
        };
        if (_cameraLensHooked) return;
        _cameraLensHooked = true;
        Lens.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(CameraLensSwitch.Visible))
                OnPropertyChanged(nameof(ShowCameraLensSwitch));
        };
    }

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
    /// 只在真在看画面（或正在连）时才挂：停掉之后「看完请停止」已经没有对象，
    /// 留着反而占了画面右上角最显眼的位置。
    /// </summary>
    public bool ShowPowerWarn =>
        (DrawerDevice?.IsBatteryCamera == true || IsHostPowerWarning) && (IsCameraLive || IsCameraConnecting);

    public string PowerWarnText => DrawerDevice?.IsBatteryCamera == true
        ? DrawerDevice.BatteryCameraTip
        : IsHostPowerWarning ? HostPowerTip : "";

    partial void OnDrawerDeviceChanged(MijiaDevice? value)
    {
        // 换到另一台（或退出详情）：旧那一路必须当场收掉。
        // 否则解码线程还在往画面上灌上一台的帧，新设备一打开就已经是「在播」的状态，
        // 用户看到的就是「点了别的摄像头，还是上一次的监控」，还得先手动停止。
        if (IsCameraLive || IsCameraConnecting)
        {
            var liveDid = _cameraStreamDid;
            var nextDid = value?.Did ?? "";
            if (string.IsNullOrEmpty(liveDid) || !string.Equals(liveDid, nextDid, StringComparison.Ordinal))
                StopCameraLiveCore("");
        }

        // 换到另一台设备时上一台的 AI 优化提示不再沿用
        DrawerAiOptimizeStatus = "";

        OnPropertyChanged(nameof(ShowCameraPanel));
        OnPropertyChanged(nameof(ShowCameraFirewallAllow));
        OnPropertyChanged(nameof(ShowCameraLensSwitch));
        OnPropertyChanged(nameof(ShowPowerWarn));
        OnPropertyChanged(nameof(PowerWarnText));
        OnPropertyChanged(nameof(HasCustomDrawerName));
        OnPropertyChanged(nameof(CameraTalkSupported));
        OnPropertyChanged(nameof(DrawerHasPowerScale));
        OnPropertyChanged(nameof(DrawerHasWaterScale));
        OnPropertyChanged(nameof(DrawerHasGasScale));
        OnPropertyChanged(nameof(DrawerHasNetworkScale));
        OnPropertyChanged(nameof(DrawerHasAnyScale));
        RefreshCameraTalkState();
        // 打开摄像头详情就摸一次防火墙：还没放行的话，不用等播放失败就能看到一键放行
        if (value is { IsCamera: true }) RefreshCameraFirewallAllow();
        // 「没有开关指令，仅列出状态」也要按新设备重判：遥控上一台没有、这一台有虚拟按键
        OnPropertyChanged(nameof(ShowReadOnlyHint));
        // 石头登录过期提示只在石头设备抽屉里出现；打开石头设备时顺手确认一次登录态
        OnPropertyChanged(nameof(ShowDrawerRoborockAuthBanner));
        if (value is { } roborockDrawer
            && roborockDrawer.Did.StartsWith("roborock:", StringComparison.OrdinalIgnoreCase))
            _ = ThirdPartyHub.Instance.CheckRoborockAuthAsync(CancellationToken.None);
        // 手势可用性跟着规格走：换一台只支持单击的遥控，整条手势选择器要收掉
        RaiseRemoteGestureStates();
        // 换到的这台可能已经有独立窗开着（刚从它的详情里点过放大），小画面要让位
        HookCameraWindowHost();
        RefreshCameraTheater();
        // 双镜头：换设备按这台的设置决定切换键露不露，镜头选择照本机记的来
        ConfigureCameraLens();
        // 「全部按键独立 / 恢复整台卡片」按这台自己的选择换文案
        OnPropertyChanged(nameof(SplitSwitchKeysActionText));
    }

    private bool _cameraHostHooked;

    /// <summary>独立窗的开关变化（关掉一扇）要回到抽屉：关的是当前这台就让位的事作废。</summary>
    private void HookCameraWindowHost()
    {
        if (_cameraHostHooked) return;
        _cameraHostHooked = true;
        CameraPlayerHost.Changed += () => Dispatcher.UIThread.Post(RefreshCameraTheater);
    }

    /// <summary>鼠标在监控画面里：云台方向键只在这时浮现。</summary>
    public bool IsCameraHover
    {
        get => Ptz.Hover;
        set => Ptz.Hover = value;
    }

    /// <summary>画面播没在播决定方向键有没有会话可用；播起来 / 停下时同步给方向盘。</summary>
    partial void OnIsCameraLiveChanged(bool value)
    {
        Ptz.SetLive(value);
        Zoom.SetLive(value);
        RefreshCameraTalkState();
        OnPropertyChanged(nameof(CameraCloud));
    }

    partial void OnIsCameraConnectingChanged(bool value)
    {
        RefreshCameraTalkState();
        OnPropertyChanged(nameof(CameraLoadingLabel));
    }

    private void RefreshCameraTalkState()
    {
        CanCameraTalk = CameraTalkSupported && IsCameraLive && !IsCameraConnecting;
        if (!CanCameraTalk && (IsCameraTalking || _cameraTalkPending != null)) StopCameraTalkCore("画面已停止，对讲已结束");
    }

    /// <summary>设置页显示的保存位置：没改过就写默认说明，改过就铺完整路径。</summary>
    public string CameraCaptureDirDisplay => string.IsNullOrEmpty(AppSettingsStore.CameraCaptureDir)
        ? "默认：图片\\MiHomeHub、视频\\MiHomeHub"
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

    private CameraReconnect? _cameraPlayback;
    private CameraAudioSource? _cameraAudio;
    private CameraAudioPlayer? _audioPlayer;
    /// <summary>用户点声音键触发的那一次重接还没跑完：别叠着连开好几条 RTSP。</summary>
    private volatile bool _cameraAudioRetrying;
    private CameraTalkSession? _cameraTalk;
    private CameraTalkSession? _cameraTalkPending;
    private DispatcherTimer? _cameraTalkFirstFrameTimer;
    private CameraMp4Recorder? _cameraRecorder;
    private CameraWavRecorder? _cameraWavRecorder;
    private DispatcherTimer? _cameraRecordTimer;
    private DispatcherTimer? _cameraToastTimer;
    private string _cameraStreamDid = "";
    /// <summary>这一路有没有音轨：触屏音箱的摄像头只有画面，别去接声音空转重试。</summary>
    private bool _cameraStreamVideoOnly;
    /// <summary>这一路想不想出声：没开播或音轨还没接上时点声音键改的是这里，接上后照这个来。</summary>
    private bool _cameraSoundWanted;
    private CancellationTokenSource? _cameraCts;
    /// <summary>
    /// 每开播 / 停止各加一：EnsureAsync 可能要等几秒，这期间用户又把画面停了的话，
    /// 晚回来的结果不能再把流挂上；异常也不会让按钮永久卡在「正在连接」。
    /// </summary>
    private int _cameraStartGeneration;
    private WriteableBitmap? _cameraBitmap;
    private int _cameraBitmapWidth;
    private int _cameraBitmapHeight;

    // 解码线程与界面之间只留最新一帧：界面慢就丢帧，不排队。
    private readonly object _frameLock = new();
    private byte[]? _frameBuf;
    private int _frameWidth;
    private int _frameHeight;
    private bool _frameDirty;
    private CancellationToken _frameToken;
    private DispatcherTimer? _uiTimer;

    /// <summary>在内置页面里直接播放当前抽屉里的摄像头。</summary>
    [RelayCommand]
    private async Task StartCameraLive()
    {
        if (DrawerDevice is not { IsCamera: true } d) return;
        if (IsCameraLive) return;
        var generation = ++_cameraStartGeneration;
        _cameraStreamDid = d.Did;

        CameraNeedHevc = false;
        CameraWaking = false;
        _cameraSoundWanted = IsCameraTalking || !CameraMuteOnOpen;
        CameraSoundOn = _cameraSoundWanted;
        IsCameraLive = true;
        IsCameraConnecting = true;
        CameraLiveStatus = "正在连接…";
        CameraLiveBadge = "";
        CameraNotice = null;
        // 这台电脑要用电池撑一路实时画面：把耗电提示挂上，插拔电源自动跟着变
        StartHostPowerWatch();
        // 开播前再对一次防火墙状态：用户可能刚在系统里改过开关
        RefreshCameraFirewallAllow();
        Log($"{d.Name} 开始连接内置画面");

        try
        {
            _cameraCts?.Dispose();
            var cts = new CancellationTokenSource();
            _cameraCts = cts;
            var token = cts.Token;
            var ensure = await CameraGo2Rtc.EnsureAsync(d, token, onWaking: SetCameraWaking).ConfigureAwait(true);
            // 等画面源的这会儿用户已经把画面停了：这一轮作废
            if (generation != _cameraStartGeneration) return;
            if (!ensure.ok)
            {
                CameraNotice = new CameraNoteCard(CameraNoteTone.Block, "画面没打开", ensure.error,
                    CanOpenCameraSettings: ensure.error == CameraGo2Rtc.LocalNetworkRequired);
                FailCameraOpen("未打开");
                Log($"{d.Name} 内置画面失败：{ensure.error}");
                return;
            }

            // 第一次打开画面时，取流组件还没被防火墙放行就直接申请一次（只弹一次管理员确认），
            // 别让用户自己去翻「允许应用通过防火墙」。用户取消了还有界面上的按钮兜底。
            await TryAutoAllowCameraFirewallAsync().ConfigureAwait(true);
            if (generation != _cameraStartGeneration) return;

            CameraLanKnown = false;
            CameraLan = false;
            _cameraStreamVideoOnly = d.IsCameraVideoOnly || !CameraGo2Rtc.AudioAvailableFor(d);
            // 云台：这台要不要方向键按它自己的选择，会话要等画面源握手完才有，播起来置 Live
            Ptz.Configure(d);
            Zoom.Configure(d);
            _cameraPlayback = new CameraReconnect(d, ensure.baseUrl, token)
            {
                FrameReady = QueueFrame,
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
                StartAudio = StartCameraAudio,
                OpenFailed = (error, diagnosis) => PostCameraOpenFailed(token, error,
                    diagnosis is { } value && !string.IsNullOrEmpty(value.Title)
                        ? CameraNoteCard.From(value)
                        : new CameraNoteCard(CameraNoteTone.Block, "画面没打开", error),
                    diagnosis),
                Broken = failure => PostCameraBroken(token, failure),
                Reconnecting = attempt => ShowCameraReconnecting(token, attempt),
                GaveUp = failure => PostCameraGaveUp(token, failure),
                WakingChanged = SetCameraWaking,
            };
            _cameraPlayback.Start("CameraLiveDecode");
            StartFramePump();
        }
        catch (Exception ex)
        {
            if (generation != _cameraStartGeneration) return;
            var message = $"连接画面出错：{ex.GetBaseException().Message}";
            CameraNotice = new CameraNoteCard(CameraNoteTone.Block, "画面没打开", message);
            FailCameraOpen("未打开");
            Log($"{d.Name} 内置画面连接出错：{ex.GetBaseException().Message}");
        }
    }

    /// <summary>连接阶段失败：收干净转圈和耗电监听，让播放键能再点一次。</summary>
    private void FailCameraOpen(string status)
    {
        CameraWaking = false;
        IsCameraLive = false;
        IsCameraConnecting = false;
        CameraLiveStatus = status;
        CameraLiveBadge = "";
        StopHostPowerWatch();
    }

    [RelayCommand]
    private void StopCameraLive()
    {
        StopCameraLiveCore("");
    }

    private bool _cameraFirewallAutoTried;

    /// <summary>
    /// 每个进程只自动申请一次放行：只有防火墙里真压着一条拦取流组件的规则、
    /// 或本机把出站默认改成了阻止时才走一遍（管理员确认一次）。用户取消就退回到界面上的常驻按钮。
    /// 普通电脑默认出站全放行，不该为它弹管理员确认。
    /// </summary>
    private async Task TryAutoAllowCameraFirewallAsync()
    {
        if (_cameraFirewallAutoTried || !PlatformInfo.IsWindows) return;
        _cameraFirewallAutoTried = true;
        if (!CameraFirewallCheck.NeedsAllow()) return;
        Log("取流组件还没被防火墙放行，自动申请一次放行");
        await FixCameraFirewall().ConfigureAwait(true);
    }

    /// <summary>
    /// 一键放行：走一次管理员确认，把取流组件名下的规则清掉再加重建（出站 + 入站放行），
    /// 成功就自动重连。真被拦着时入口常驻；诊断卡指向防火墙时卡里也有一枚。
    /// 第三方安全软件不进 Windows 防火墙的规则表，这条对它无效——那种情况界面的补充行会点名那个软件。
    /// </summary>
    /// <summary>
    /// 已关掉路由器安全防护并信任这个网络：记住选择后直接重新连接，以后局域网失败不再反复提示路由器安全。
    /// </summary>
    [RelayCommand]
    private async Task TrustCameraRouter()
    {
        AppSettingsStore.SetCameraRouterTrusted(true);
        Log("已关掉路由器安全防护并信任当前网络，重新连接画面");
        CameraNotice = null;
        ShowCameraCaptureToast("已信任当前网络，正在重新连接", done: true);
        await StartCameraLive();
    }

    /// <summary>
    /// 一键放行：走一次管理员确认，把取流组件名下的规则清掉再加重建（出站 + 入站放行），
    /// 成功就自动重连。真被拦着时入口常驻；诊断卡指向防火墙时卡里也有一枚。
    /// 第三方安全软件不进 Windows 防火墙的规则表，这条对它无效——那种情况界面的补充行会点名那个软件。
    /// </summary>
    [RelayCommand]
    private async Task FixCameraFirewall()
    {
        // 放行状态全局只有一份：和监控大屏、独立窗、桌面监控卡共用同一次管理员确认，
        // 办成后所有画面上的「一键放行」一起收起，失败停着的画面自动重新加载。
        var (ok, error) = await CameraFirewallAllow.AllowAsync().ConfigureAwait(true);

        if (!ok)
        {
            CameraNotice = new CameraNoteCard(CameraNoteTone.Block, "没能放行防火墙",
                string.IsNullOrEmpty(error) ? "管理员确认被取消了。" : error);
            return;
        }

        CameraFirewallNeedAllow = false;
        CameraNotice = null;
        if (IsCameraLive)
        {
            ShowCameraCaptureToast("已给取流组件放行", done: true);
            return;
        }
        ShowCameraCaptureToast("已给取流组件放行，正在重新连接", done: true);
        await StartCameraLive();
    }

    /// <summary>
    /// 放到独立窗口里看：这台摄像头已经有窗就唤起它，没有就开一扇新的。
    /// 窗自己取流，抽屉里的小画面先停掉、让位（同一个摄像头不解两路）；
    /// 反过来，抽屉收起或换设备都不会把这扇窗带走。
    /// </summary>
    [RelayCommand]
    private void OpenCameraPlayerWindow()
    {
        if (DrawerDevice is not { IsCamera: true } d) return;

        HookCameraWindowHost();
        // 小画面正在播就先停：窗里马上会自己连上，抽屉这块直接让位，不留一行说明占地方
        if (IsCameraLive || IsCameraConnecting) StopCameraLiveCore("");

        CameraPlayerHost.Open(this, d);
        RefreshCameraTheater();
    }

    /// <summary>抽屉头上的「SD 卡回看」：看卡里的全天录像。</summary>
    [RelayCommand]
    private void OpenCameraSd()
    {
        if (DrawerDevice is not { IsCamera: true } d) return;
        HookCameraWindowHost();
        // 回看和实时画面共用一扇窗：抽屉里的小画面先停，别和回看抢会话。
        if (IsCameraLive || IsCameraConnecting) StopCameraLiveCore("");
        CameraPlayerHost.OpenReview(this, d, CameraReviewMode.Sd);
        RefreshCameraTheater();
    }

    /// <summary>抽屉头上的「回看」：按天拉云端事件，在同一扇窗里播。</summary>
    [RelayCommand]
    private void OpenCameraCloud()
    {
        if (DrawerDevice is not { IsCamera: true } d) return;
        HookCameraWindowHost();
        if (IsCameraLive || IsCameraConnecting) StopCameraLiveCore("");
        CameraPlayerHost.OpenReview(this, d, CameraReviewMode.Cloud);
        RefreshCameraTheater();
    }

    /// <summary>抽屉这块小画面该不该让位：这台摄像头已经有独立窗开着。</summary>
    public void RefreshCameraTheater()
    {
        IsCameraTheater = CameraPlayerHost.IsOpenFor(DrawerDevice?.Did);
        OnPropertyChanged(nameof(ShowCameraLensSwitch));
    }

    /// <summary>
    /// 声音单独走内置画面源的 RTSP：mp4 里只有视频，音频是那条单独的音轨。
    /// 起不来就静默降级，画面不受影响。
    /// 在首帧后异步接声音，旧连接中止后不再挂回音轨。
    /// </summary>
    private void StartCameraAudio(CancellationToken token)
    {
        if (_cameraStreamVideoOnly) return;
        // 默认静音开播：连音轨都不接，省掉一条 RTSP 线程和整条音频解码 / 清洗链；点声音键或开始对讲时再按需接上
        if (!IsCameraTalking && !_cameraSoundWanted) return;
        var rtsp = CameraGo2Rtc.RtspUrl;
        var name = _cameraStreamDid;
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
        long silentSamples = 0;
        var silentPeak = 0;
        var silentChecked = false;
        var silentCleared = true;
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
                _cameraRecorder?.AddPcm(pcm);
                _cameraWavRecorder?.AddPcm(pcm);
                player.Add(pcm);
                silentSamples += pcm.Length / 2;
                for (var i = 0; i + 1 < pcm.Length; i += 2)
                {
                    var v = Math.Abs((int)BitConverter.ToInt16(pcm, i));
                    if (v > silentPeak) silentPeak = v;
                }
                // 一直盯着峰值：先静、后来又出声的（刚接上时头两秒常是空的），提示要自己撤掉
                if (silentCleared && silentChecked && silentPeak > 900)
                {
                    silentCleared = false;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (ReferenceEquals(_cameraAudio, candidate)) CameraSoundSilent = false;
                    });
                }
                if (silentChecked || silentSamples < 16000 * 5) return;
                silentChecked = true;
                // 5 秒几乎全静音：多半是摄像头那头麦克风没开，不是我们没解出来
                if (silentPeak < 400) Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(_cameraAudio, candidate)) CameraSoundSilent = true;
                });
            };
            // 这条被同一台设备别处（独立窗 / 桌面卡）新接的音轨顶掉了：声音已停，按钮要收回去
            candidate.Preempted += () => Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_cameraAudio, candidate))
                {
                    _cameraSoundWanted = false;
                    CameraSoundOn = false;
                }
            });
            if (candidate.Start(rtsp, name, out error, token))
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
            Dispatcher.UIThread.Post(() =>
            {
                if (!token.IsCancellationRequested && _cameraAudio is { IsRunning: false }) StopCameraAudio();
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
            var wantSound = IsCameraTalking || _cameraSoundWanted;
            if (_cameraAudio != null) StopCameraAudio();
            _cameraAudio = source;
            _audioPlayer = player;
            CameraSoundAvailable = true;
            // 对讲期间默认双向；其余时候按用户点声音键定下的选择
            CameraSoundOn = source.IsRunning && wantSound;
            player.Muted = !CameraSoundOn;
        });
    }

    /// <summary>只停声音（画面照常）：流断了、或这条音轨要换掉时收尾用。</summary>
    private void StopCameraAudio()
    {
        try { _cameraAudio?.Dispose(); } catch { }
        try { _audioPlayer?.Dispose(); } catch { }
        _cameraAudio = null;
        _audioPlayer = null;
        CameraSoundAvailable = false;
        CameraSoundOn = _cameraSoundWanted;
        CameraSoundSilent = false;
    }

    /// <summary>「打开时静音」这个偏好本身：只影响下次起声音，不打断正在播的现场。</summary>
    [RelayCommand]
    private void ToggleCameraMuteOnOpen()
    {
        CameraMuteOnOpen = !CameraMuteOnOpen;
        Log(CameraMuteOnOpen ? "打开画面时默认静音" : "打开画面时直接出声");
    }
    /// <summary>声音开关：任何时候都能点。没接上音轨时记的是「这一路要不要出声」，接上后照这个来；音轨断了就重新接一条。</summary>
    [RelayCommand]
    private void ToggleCameraSound()
    {
        if (DrawerDevice is { IsCameraVideoOnly: true }) return;
        _cameraSoundWanted = !_cameraSoundWanted;
        CameraSoundOn = _cameraSoundWanted;
        if (CameraSoundOn && _audioPlayer == null && IsCameraLive && !_cameraAudioRetrying)
        {
            // 开播时音轨没接上（画面源刚起来会掐 RTSP / 设备出音轨慢）：想听时再试一次
            var token = _cameraPlayback?.ActiveToken ?? new CancellationToken(canceled: true);
            if (!token.IsCancellationRequested)
            {
                _cameraAudioRetrying = true;
                _ = Task.Run(() =>
                {
                    try { StartCameraAudio(token); }
                    finally { _cameraAudioRetrying = false; }
                });
            }
        }
        else if (CameraSoundOn && _audioPlayer != null && _cameraAudio is { IsRunning: false })
        {
            var token = _cameraPlayback?.ActiveToken ?? new CancellationToken(canceled: true);
            StopCameraAudio();
            if (!token.IsCancellationRequested) Task.Run(() => StartCameraAudio(token));
            Log(CameraSoundOn ? "摄像机声音：开" : "摄像机声音：静音");
            return;
        }
        if (_audioPlayer != null)
        {
            if (CameraSoundOn) _audioPlayer.Muted = false;
            // 静音就把音轨整条停掉：不再占着 RTSP 连接，也不再白跑音频解码与清洗链；想听时再按需重接
            else StopCameraAudio();
        }
        else if (!CameraSoundOn)
        {
            StopCameraAudio();
        }
        Log(CameraSoundOn ? "摄像机声音：开" : "摄像机声音：静音");
    }

    // ===== 对讲：点击开关 =====

    [RelayCommand]
    private async Task StartCameraTalk()
    {
        if (IsCameraTalking || _cameraTalk != null || _cameraTalkPending != null) return;
        if (!CanCameraTalk)
        {
            CameraTalkHint = "画面还没接上，稍等一下再说话";
            return;
        }
        if (string.IsNullOrEmpty(_cameraStreamDid) || string.IsNullOrEmpty(CameraGo2Rtc.BaseUrl))
        {
            CameraTalkHint = "画面源还没起来";
            return;
        }

        var session = new CameraTalkSession(_cameraStreamDid, CameraGo2Rtc.BaseUrl,
            msg => Dispatcher.UIThread.Post(() => Log(msg)));
        session.Preempted += () => Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_cameraTalk, session)) return;
            _cameraTalk = null;
            IsCameraTalking = false;
            RestoreCameraSoundAfterTalk();
            CameraTalkHint = "同一台设备在另一处开始说话了";
        });
        session.Failed += message => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_cameraTalkPending, session))
            {
                _cameraTalkPending = null;
                CameraTalkHint = message;
                ShowCameraCaptureToast(message);
                Log($"{DrawerDevice?.Name} 对讲中断：{message}");
                return;
            }
            if (!ReferenceEquals(_cameraTalk, session)) return;
            _cameraTalk = null;
            IsCameraTalking = false;
            RestoreCameraSoundAfterTalk();
            CameraTalkHint = message;
            ShowCameraCaptureToast(message);
        });

        CameraTalkHint = "";
        _cameraTalkPending = session;
        var error = await session.StartAsync();
        if (!ReferenceEquals(_cameraTalkPending, session))
        {
            session.Dispose();
            return;
        }
        _cameraTalkPending = null;
        if (error == CameraTalkSession.TalkCanceled)
        {
            session.Dispose();
            return;
        }
        if (error.Length > 0)
        {
            session.Dispose();
            CameraTalkHint = error;
            ShowCameraCaptureToast(error);
            Log($"{DrawerDevice?.Name} 对讲没打开：{error}");
            return;
        }

        _cameraTalk = session;
        IsCameraTalking = true;
        // 双向对讲：说话时保留摄像头声音；外放建议戴耳机，不想听时点顶栏声音键静音
        EnsureCameraTalkSound();

        _cameraTalkFirstFrameTimer?.Stop();
        _cameraTalkFirstFrameTimer = new DispatcherTimer(TimeSpan.FromSeconds(2.5), DispatcherPriority.Normal, (_, _) =>
        {
            _cameraTalkFirstFrameTimer?.Stop();
            _cameraTalkFirstFrameTimer = null;
            if (!ReferenceEquals(_cameraTalk, session) || session.HasAudio) return;
            StopCameraTalkCore("没有收到麦克风声音：检查系统「麦克风」权限，或换一个输入设备");
        });
        _cameraTalkFirstFrameTimer.Start();
        Log($"{DrawerDevice?.Name} 开始对讲");
    }

    [RelayCommand]
    private void StopCameraTalk() => StopCameraTalkCore("");

    /// <summary>对讲开关：点一下开始，再点一下结束；连接中再点会取消这一轮。</summary>
    [RelayCommand]
    private void ToggleCameraTalk()
    {
        if (IsCameraTalking || _cameraTalk != null || _cameraTalkPending != null) StopCameraTalkCore("");
        else _ = StartCameraTalk();
    }

    private void StopCameraTalkCore(string hint)
    {
        _cameraTalkFirstFrameTimer?.Stop();
        _cameraTalkFirstFrameTimer = null;

        var pending = _cameraTalkPending;
        _cameraTalkPending = null;
        pending?.Stop();

        var talk = _cameraTalk;
        _cameraTalk = null;
        talk?.Dispose();

        if (IsCameraTalking) Log($"{DrawerDevice?.Name} 结束对讲");
        IsCameraTalking = false;
        RestoreCameraSoundAfterTalk();
        if (hint.Length > 0)
        {
            CameraTalkHint = hint;
            ShowCameraCaptureToast(hint);
        }
    }

    private void RestoreCameraSoundAfterTalk()
    {
        if (_audioPlayer != null) _audioPlayer.Muted = !CameraSoundOn;
    }

    /// <summary>对讲开始时把抽屉小画面的声音接上；音轨晚到也会按 IsCameraTalking 出声。</summary>
    private void EnsureCameraTalkSound()
    {
        _cameraSoundWanted = true;
        CameraSoundOn = true;
        if (_audioPlayer != null)
        {
            _audioPlayer.Muted = false;
            return;
        }
        // 开播时是静音的、音轨根本没接：对讲临时把音轨接上
        if (!IsCameraLive || _cameraAudioRetrying) return;
        var token = _cameraPlayback?.ActiveToken ?? new CancellationToken(canceled: true);
        if (token.IsCancellationRequested) return;
        _cameraAudioRetrying = true;
        _ = Task.Run(() =>
        {
            try { StartCameraAudio(token); }
            finally { _cameraAudioRetrying = false; }
        });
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
            ShowCameraCaptureToast("截图已保存：" + ShortenCapturePath(file), done: true);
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

        var decoder = _cameraPlayback?.Decoder;
        if (decoder is not { IsOpen: true })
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
        if (!recorder.Start(file, decoder.Codec, decoder.Extradata, w, h, decoder.Timescale, !_cameraStreamVideoOnly, out var error))
        {
            recorder.Dispose();
            ShowCameraCaptureToast("录像没打开：" + error);
            Log($"录像没打开：{error}");
            return;
        }

        _cameraRecorder = recorder;
        // 声音直接编进 MP4；没有可用的 AAC 编码器时才退回同名 WAV（等视频真正开始时再开文件）
        if (!_cameraStreamVideoOnly && !recorder.AudioEnabled)
        {
            _cameraWavRecorder = new CameraWavRecorder(Path.Combine(dir, stem + ".wav"));
            if (!string.IsNullOrEmpty(recorder.AudioError)) Log($"录像声音另存为 WAV：{recorder.AudioError}");
        }
        decoder.SampleCaptured += OnCameraSampleCaptured;
        IsCameraRecording = true;
        CameraRecordLabel = "等待";
        _cameraRecordTimer?.Stop();
        _cameraRecordTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal, (_, _) => UpdateCameraRecordLabel());
        _cameraRecordTimer.Start();
        ShowCameraCaptureToast("开始录像，正在等关键帧", done: true);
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

        var decoder = _cameraPlayback?.Decoder;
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
            ShowCameraCaptureToast("录像已保存：" + ShortenCapturePath(path) + extra, done: true);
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
    private void ShowCameraCaptureToast(string text, bool done = false)
    {
        CameraToastDone = done;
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
            CameraNotice = new CameraNoteCard(CameraNoteTone.Notice, "已打开商店的 HEVC 组件页",
                "装完回到这里点「重试」，会自动重新检测。");
            Log("已打开商店的 HEVC 组件页");
        }
        catch (Exception ex)
        {
            CameraNotice = new CameraNoteCard(CameraNoteTone.Notice, "打开商店失败",
                $"{ex.GetBaseException().Message}：可在商店里搜「HEVC 视频扩展」手动安装。");
            Log($"打开商店失败：{ex.GetBaseException().Message}");
        }
    }

    /// <summary>退出程序前收尾：正录着的文件要补 moov，否则成片打不开。</summary>
    public void StopCameraForShutdown()
    {
        if (IsCameraLive) StopCameraLiveCore("已停止内置画面");
    }

    /// <summary>
    /// 桌面设备弹窗关掉时把这一路收掉：画面没人看了就不该继续解码。
    /// 主界面抽屉也开着同一台时不收——那条流归抽屉，弹窗关掉不影响它。
    /// </summary>
    public void ReleaseCameraPanelStream()
    {
        if (IsDrawerOpen) return;
        if (IsCameraLive || IsCameraConnecting) StopCameraLiveCore("已停止内置画面");
    }

    private void StopCameraLiveCore(string hint)
    {
        // 还在路上的那一轮开播作废（EnsureAsync 晚回来也不能再挂流）
        _cameraStartGeneration++;
        // 只停动作，不动「这台要不要方向键」的选择：用户下次播放还按他自己的设置来
        Ptz.Stop();
        StopCameraTalkCore("");
        StopHostPowerWatch();
        try { _cameraCts?.Cancel(); } catch { }
        StopCameraRecording(notify: false);
        try { _cameraAudio?.Dispose(); } catch { }
        try { _audioPlayer?.Dispose(); } catch { }
        _cameraAudio = null;
        _audioPlayer = null;
        _cameraStreamVideoOnly = false;
        _cameraSoundWanted = false;
        CameraSoundAvailable = false;
        CameraSoundOn = false;
        CameraSoundSilent = false;
        _cameraCts?.Dispose();
        _cameraCts = null;
        _cameraPlayback = null;
        _uiTimer?.Stop();
        _uiTimer = null;
        CameraWaking = false;
        IsCameraLive = false;
        IsCameraConnecting = false;
        CameraLiveStatus = "未打开";
        CameraLiveBadge = "";
        CameraLanKnown = false;
        CameraLan = false;
        CameraLiveFrame = null;
        // 独立窗是它自己的：抽屉这条流停下来（收起抽屉 / 换设备 / 点停止）都不去关别人的窗
        _cameraBitmap = null;
        _cameraBitmapWidth = 0;
        _cameraBitmapHeight = 0;
        lock (_frameLock)
        {
            _frameBuf = null;
            _frameDirty = false;
        }
        CameraNotice = string.IsNullOrEmpty(hint)
            ? null
            : new CameraNoteCard(CameraNoteTone.Notice, hint);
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

    /// <summary>打开阶段就失败：抽屉停在失败卡上，播放键还能再点一次。</summary>
    /// <param name="diagnosis">这次失败的体检结论：本机直连上被掐掉时据此挂出「一键放行」。</param>
    private void PostCameraOpenFailed(CancellationToken token, string error, CameraNoteCard note,
        CameraNetDiagnostics.CameraDiagnosis? diagnosis = null)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (token.IsCancellationRequested) return;
            // 失败原因体检时已经拆成「标题 / 说明 / 明细 / 下一步」，整张卡按它排，
            // 不再分「是不是防火墙」两种待遇：别的毛病同样有话说。
            CameraNotice = note;
            // 失败必须把「正在连接」一起收掉：只关 IsCameraLive 的话，
            // 转圈和「正在连接…」会一直压在「画面没有打开」上面不动。
            IsCameraLive = false;
            IsCameraConnecting = false;
            CameraLiveStatus = "未打开";
            StopHostPowerWatch();
            _uiTimer?.Stop();
            // 本机直连失败：重查防火墙，需要时把「一键放行」挂出来（仅局域网开着还会自动申请一次）
            if (diagnosis is { LocalConnectionFailed: true } or { FirewallSuspect: true })
                CameraFirewallAllow.NotifyLocalFailure();
            else
                // 诊断卡之后可能被别的原因顶掉：放行状态单独再对一次，没放行就一直留着入口
                RefreshCameraFirewallAllow();
            Log($"内置画面解码失败：{error}");
        });
    }

    /// <summary>断流当下：声音和录像收尾，抽屉停在「正在重连」，别掉成失败卡。</summary>
    private void PostCameraBroken(CancellationToken token, CameraStreamFailure failure)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (token.IsCancellationRequested) return;
            StopCameraAudio();
            StopCameraRecording(notify: true);
            IsCameraLive = true;
            IsCameraConnecting = true;
            CameraLiveStatus = "重连中";
            CameraLanKnown = false;
            CameraLiveBadge = "";
            Log($"内置画面断流：{failure.Kind} {failure.Raw}");
        });
    }

    private void ShowCameraReconnecting(CancellationToken token, int attempt)
    {
        var text = CameraReconnect.Notice(attempt);
        Dispatcher.UIThread.Post(() =>
        {
            if (token.IsCancellationRequested) return;
            IsCameraLive = true;
            IsCameraConnecting = true;
            CameraLiveStatus = "重连中";
            CameraNotice = new CameraNoteCard(CameraNoteTone.Notice, text);
        });
    }

    /// <summary>重连次数用完：收干净状态，把最后一次的原因交给用户。</summary>
    private void PostCameraGaveUp(CancellationToken token, CameraStreamFailure failure)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (token.IsCancellationRequested) return;
            StopCameraAudio();
            StopCameraRecording(notify: true);
            IsCameraLive = false;
            IsCameraConnecting = false;
            CameraLiveStatus = "未打开";
            CameraLiveBadge = "";
            StopHostPowerWatch();
            _uiTimer?.Stop();
            CameraNotice = failure.Text.Length > 0
                ? new CameraNoteCard(CameraNoteTone.Block, "画面中断", failure.Text, Action: "点「打开实时画面」重连。")
                : new CameraNoteCard(CameraNoteTone.Block, "画面中断",
                    "摄像机可能离线，或者网络断开了。", Action: "点「打开实时画面」重连。");
            Log($"内置画面重连放弃：{failure.Kind} {failure.Raw}");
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
            if (_frameToken.IsCancellationRequested) return;
            BlitCore(_frameBuf, _frameWidth, _frameHeight);
            if (IsCameraConnecting)
            {
                IsCameraConnecting = false;
                if (CameraLiveStatus == "重连中") CameraNotice = null;
                CameraLiveStatus = "播放中";
            }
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
