// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.ComponentModel;
using System.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.CameraMedia;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 监控大屏里的一格：一台摄像头一路画面，自己取流、自己静音、自己停。
/// <para>
/// 解码、声音、帧通路全部复用 <see cref="CameraPlayerVm"/>（和单路独立窗同一套），
/// 这里只补大屏需要的那层壳：格子上的状态文案、播放 / 停止、静音，以及按 did 记在本机的
/// 「上次是静音 / 上次停着」——下次打开大屏照上次的样子还原，不会一开窗又自己响、自己播。
/// </para>
/// 用户手动停止才算「停着」；断流、让位给独立窗都不写这条记录。
/// </summary>
public sealed partial class CameraWallTileVm : CameraPlayerVm
{
    private bool _resumeAfterYield;
    private bool _disposed;
    private readonly Action<CameraWallTileVm>? _toggleSplit;
    private readonly Action<CameraWallTileVm>? _toggleQualityMenu;

    public CameraWallTileVm(MijiaDevice device, Action<string> log, bool startMuted, bool startStopped,
        bool secondLens = false, bool autoStart = true, Action<CancellationToken>? beforeRemoteOpen = null,
        string homeLabel = "", Action<CameraWallTileVm>? toggleSplit = null,
        Action<CameraWallTileVm>? toggleQualityMenu = null)
        : base(device, log, muteOnOpen: startMuted, startMuted: startMuted)
    {
        // 大屏一格 / 托盘预览面积小：界面刷新与解码转帧都压到约 15 帧，多路同看时省 CPU；放大成独立窗仍是完整帧率
        FrameIntervalMs = 66;
        HomeLabel = homeLabel ?? "";
        BeforeRemoteOpen = beforeRemoteOpen;
        _toggleSplit = toggleSplit;
        _toggleQualityMenu = toggleQualityMenu;
        _isWallSplit = CameraGo2Rtc.WallSplit(device);
        // 拆两格时主镜头那格固定播镜头 1：不跟设备的全局镜头选择，和第二颗镜头那格互不相干
        SecondLens = secondLens;
        PinnedFirstLens = !secondLens && _isWallSplit;
        IsUserStopped = startStopped;
        // 摄像头台数多于同时在播的预算时，排在后面的格子先不开播，等用户自己点（点哪路就挤掉一路）
        IsQueued = !startStopped && !autoStart;
        Device.PropertyChanged += OnDeviceChanged;
        // 云台键与方向盘跟着这一格的播放 / 悬停状态露出来
        Ptz.PropertyChanged += OnPtzChanged;
        if (secondLens)
        {
            // 第二颗镜头这一路只负责出画面：云台归第一路，镜头也不再切（两路本来就都在屏上）
            Ptz.Enabled = false;
            Lens.Enabled = false;
        }
        else
        {
            // 大屏上切镜头：本来想播却失败的格子，切完直接按新镜头重试；
            // 用户手动停着的只记选择，不擅自开播
            Lens.Restart = async second =>
            {
                var resume = IsCameraLive || IsCameraConnecting || (!IsUserStopped && Device.IsOnline);
                if (IsCameraLive || IsCameraConnecting) StopCameraLive();
                PinnedFirstLens = false;
                CameraGo2Rtc.SetLens(Did, second);
                if (resume && !IsYielded) await StartCameraLive();
            };
        }
        // 开始等待远程握手前就占用这格，计入播放上限，也能立即响应全部停止。
        if (!startStopped && autoStart && Device.IsOnline)
        {
            if (beforeRemoteOpen != null && !SecondLens && CameraPlayerHost.IsOpenFor(Did))
            {
                IsYielded = true;
                _resumeAfterYield = true;
            }
            else _ = StartCameraLive();
        }
    }

    /// <summary>
    /// 这一格的设置键（静音、停着、收起）：主镜头固定记设备 did，拆两格时流名换成 -lens1 也不变；
    /// 第二颗镜头按 -lens2 单独记。
    /// </summary>
    public string SettingsKey => SecondLens
        ? CameraGo2Rtc.StreamName(Device.Did, true)
        : CameraGo2Rtc.StreamName(Device.Did, false);

    /// <summary>
    /// 所属家庭名：只在监控大屏开了「显示所有家庭」时挂上去，单家庭留空不显示标签。
    /// 家里共用一份设备池，标签随大屏的开关变化，重建宫格时同步更新。
    /// </summary>
    [ObservableProperty] private string _homeLabel = "";

    public bool HasHomeLabel => !string.IsNullOrWhiteSpace(HomeLabel);

    /// <summary>台数多于同时在播的预算：这一格先排队，等用户点播放。</summary>
    [ObservableProperty] private bool _isQueued;

    /// <summary>这一路是用户自己点开的：预算不够时先停自动开的那几路，不抢用户刚点的。</summary>
    public bool IsUserStarted { get; set; }

    /// <summary>后台恢复不能抢占已经在播的画面，只有手动点播才能让别的格子排队。</summary>
    internal Func<bool>? HasFreeSlot { get; set; }

    // ===== 大屏这一格自己的状态 =====

    /// <summary>被单路独立窗接管：这一格停下把会话让出去，窗关掉再自己接回来。</summary>
    [ObservableProperty] private bool _isYielded;

    /// <summary>用户在这块大屏上手动停过：不随设备上线下线自动开播。</summary>
    [ObservableProperty] private bool _isUserStopped;

    public bool IsOnline => Device.IsOnline;

    public string Name => SecondLens ? $"{Device.Name} · 镜头 2" : Device.Name;

    public string RoomName => string.IsNullOrWhiteSpace(Device.RoomName) || Device.RoomName == "未分配房间"
        ? ""
        : Device.RoomName;

    /// <summary>第二颗镜头这一路没有音轨可用（声音只挂在设备那条主会话上）。</summary>
    public bool CanMute => !Device.IsCameraVideoOnly && !SecondLens;

    /// <summary>声音键永远能点：没播 / 让位给独立窗时点的是下次开播要不要出声的预置。</summary>
    public bool MuteEnabled => CanMute;

    public string MuteTip => !CanMute
        ? "这台设备没有声音通路"
        : CameraSoundOn
            ? (IsStreaming ? "现在出声，点一下静音" : "打开画面时出声，点一下改成静音")
            : (IsStreaming ? "现在静音，点一下出声" : "打开画面时静音，点一下改成出声");

    /// <summary>底栏主键上的字：正在播（或正在连）就是停止，否则是播放。</summary>
    public string PlayLabel => IsCameraLive || IsCameraConnecting ? "停止" : "播放";

    public bool IsStreaming => IsCameraLive || IsCameraConnecting;

    /// <summary>真解出画面了：这时候才把格子铺黑、才画帧（连接中仍用主题淡底，转圈看得清）。</summary>
    public bool HasVideo => IsCameraLive && !IsCameraConnecting;

    public bool ShowLoading => IsCameraConnecting && !IsYielded;

    /// <summary>用户手动停着（或排队等点播）：画面中间留一枚播放键。</summary>
    public bool ShowPlayPrompt => (IsUserStopped || IsQueued) && !IsYielded;

    /// <summary>想播但没播起来（离线 / 取流失败 / 中途断流）：给原因和重试。</summary>
    public bool ShowFailure => !IsYielded && !IsUserStopped && !IsQueued && !IsStreaming
        && (!IsOnline || CameraLiveError.Length > 0);

    /// <summary>大屏判断这一屏需要放行防火墙：每一个停在这路失败上的在线画面都挂「一键放行」。</summary>
    public override bool ShowFirewallAllow => FirewallNeedAllow && ShowFailure && IsOnline;

    /// <summary>这次失败是不是本机直连上被掐掉的：只有这种才值得对大屏说「可能是防火墙」。</summary>
    internal bool HasLocalFailure => ShowFailure && IsOnline
        && OpenDiagnosis is { LocalConnectionFailed: true } or { FirewallSuspect: true };

    public string FailureText => !IsOnline ? "设备离线，恢复联网后会自动重连"
        : OpenDiagnosis?.Text ?? CameraLiveError;

    /// <summary>底栏那行小字：在线 / 连接中 / 分辨率帧率 / 已停止 / 失败原因。</summary>
    public string StatusText =>
        !IsOnline ? "设备离线" :
        IsCameraConnecting ? (IsCameraWaking ? "正在唤醒…" : "正在连接…") :
        IsCameraLive ? (string.IsNullOrEmpty(CameraLiveBadge) ? "播放中" : CameraLiveBadge) :
        IsUserStopped ? "已停止" :
        IsQueued ? "未开播，点播放" :
        ShowFailure ? OpenDiagnosis?.Title ?? "连接失败" : "未打开";

    public bool ShowLiveBadges => HasVideo && !IsYielded;

    /// <summary>
    /// 双摄图标：摄像头两路都给（点开是弹层，里面放镜头切换与拆两格），让位给独立窗时不露。
    /// 开着「拆两格」时图标保持高亮。
    /// </summary>
    public bool ShowLensToggle => Device.IsCamera && !IsYielded;

    /// <summary>
    /// 大屏上这台现在是不是拆成了两格（第二颗镜头单独一格）。
    /// 认不出型号的双摄可以在双摄图标弹层里就地拆开，拆开后同一处变成「合并回一格」。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowLensSwitchItem))]
    [NotifyPropertyChangedFor(nameof(SplitMenuLabel))]
    private bool _isWallSplit;

    /// <summary>弹层里「切换镜头」那一项：第二颗镜头那格与已拆两格时不露。</summary>
    public bool ShowLensSwitchItem => !SecondLens && !IsWallSplit;

    public string SplitMenuLabel => IsWallSplit ? "合并回一格" : "拆成两格";

    /// <summary>拆两格 / 合并：主镜头那格跟着切换固定播镜头 1 / 回到单路，正播着就按新流名重连。</summary>
    partial void OnIsWallSplitChanged(bool value)
    {
        if (SecondLens || _disposed) return;
        if (PinnedFirstLens == value) return;
        if (IsCameraLive || IsCameraConnecting)
        {
            var resume = !IsYielded;
            StopCameraLive();
            PinnedFirstLens = value;
            if (resume) _ = StartCameraLive();
        }
        else
        {
            PinnedFirstLens = value;
        }
    }

    /// <summary>拆两格 / 合并，由大屏宿主落盘并重铺格子。</summary>
    [RelayCommand]
    private void ToggleSplit() => _toggleSplit?.Invoke(this);

    /// <summary>
    /// 这一格底栏画幅点开的「整屏画质」菜单：只在这一格里画，宿主负责把别格关掉。
    /// 画质本身整屏共用一份，菜单只是挑档位的地方。
    /// </summary>
    [ObservableProperty]
    private bool _isQualityMenuOpen;

    /// <summary>点这一格底栏的画幅：开 / 关这层菜单。</summary>
    [RelayCommand]
    private void ToggleQualityMenu() => _toggleQualityMenu?.Invoke(this);

    /// <summary>格子右上角的云台开关：真出画面、单摄主镜头才给；第二颗镜头不归云台管。</summary>
    public bool ShowPtzToggle => HasVideo && !SecondLens && !IsYielded;

    /// <summary>
    /// 这一格的方向盘：这台开了云台、画面真在播，且鼠标正停在这一格上才浮出来。
    /// 一屏同时铺好几路，常驻方向盘会盖住画面；悬停才露，键位和播放窗、桌面卡是同一套。
    /// </summary>
    public bool ShowPtzPad => ShowPtzToggle && Ptz.Enabled && Ptz.Hover;

    // ===== 播放 / 停止 =====

    /// <summary>
    /// 大屏这一格的播放 / 停止：
    /// 播着就停掉并记成「停着」，下次打开还是停着；停着就重新取流并清掉这条记录。
    /// </summary>
    [RelayCommand]
    private void TogglePlay()
    {
        if (_disposed || IsYielded) return;

        if (IsCameraLive || IsCameraConnecting)
        {
            StopCameraLive();
            SetUserStopped(true);
            AppSettingsStore.SetCameraWallStopped(SettingsKey, true);
            return;
        }

        // 「离线」只是上一次同步留下的状态，可能已经旧了：照样去连，
        // 连不上格子里会写明原因，别让播放键点了像没反应
        PlayRequested();
    }

    /// <summary>这一路现在要不要播着（正在连也算）：大屏「全部停止」时据此挑该停的。</summary>
    public bool IsStreamingNow => IsCameraLive || IsCameraConnecting;

    /// <summary>
    /// 大屏「全部播放」：把这一路拉起来。复用单格播放的同一套判断与落盘，
    /// 让位给独立窗、离线的格子不擅自去连。
    /// </summary>
    public void PlayFromWall()
    {
        if (Device.IsOnline) PlayRequested();
    }

    private void PlayRequested()
    {
        if (_disposed || IsYielded || IsStreamingNow) return;
        SetUserStopped(false);
        IsQueued = false;
        IsUserStarted = true;
        AppSettingsStore.SetCameraWallStopped(SettingsKey, false);
        _ = StartCameraLive();
    }

    /// <summary>大屏「全部停止」：把正在播的这一路停下并记成停着，下次打开还是停着。</summary>
    public void StopFromWall()
    {
        if (IsYielded || (!IsStreamingNow && !RecoverOnNetworkChange)) return;
        StopCameraLive();
        SetUserStopped(true);
        AppSettingsStore.SetCameraWallStopped(SettingsKey, true);
    }

    /// <summary>失败后刷新该路登记，保留同一台在其他窗口已打开的画面。</summary>
    [RelayCommand]
    private void Retry() => PlayFromWall();

    // ===== 静音 =====

    /// <summary>
    /// 这一格的静音：播着就是当场切；停着 / 让位时记的是「下次开播要不要出声」。
    /// 两种都按 did 落一次盘，下次打开大屏照旧。
    /// </summary>
    [RelayCommand]
    private void ToggleMute()
    {
        if (!CanMute) return;
        ToggleCameraSoundCommand.Execute(null);
        AppSettingsStore.SetCameraWallMuted(SettingsKey, StartMuted);
    }

    // ===== 与单路独立窗互斥 =====

    /// <summary>
    /// 用户点了放大：这一格先停下并标记让位，独立窗接手后再按原意愿决定关窗时要不要接回来。
    /// 用户本来手动停着的格子，放大看完关掉窗仍然保持停着。
    /// </summary>
    public void YieldToPlayerWindow()
    {
        if (_disposed || IsYielded) return;
        // 第二颗镜头这一路和独立窗不是同一条流：窗开它的，这格照播，不用让位
        if (SecondLens) return;
        _resumeAfterYield = IsCameraLive || IsCameraConnecting;
        IsYielded = true;
        if (IsCameraLive || IsCameraConnecting) StopCameraLive();
    }

    /// <summary>
    /// 同一个摄像头不解两路：独立窗开着时这一格停下让位，窗关掉再按原来的意愿接回来；
    /// 用户本来手动停着的那格，窗关掉也不会擅自开播。
    /// </summary>
    public void SyncWithPlayerWindow()
    {
        if (_disposed) return;
        // 第二颗镜头那格不归独立窗管：两条流各自独立，照常播
        if (SecondLens) return;

        var open = CameraPlayerHost.IsOpenFor(Did);
        if (open == IsYielded) return;

        if (open)
        {
            _resumeAfterYield = IsCameraLive || IsCameraConnecting;
            IsYielded = true;
            if (_resumeAfterYield) StopCameraLive();
        }
        else
        {
            IsYielded = false;
            if (_resumeAfterYield && !IsUserStopped && Device.IsOnline &&
                !IsCameraLive && !IsCameraConnecting)
            {
                _ = StartCameraLive();
            }
            _resumeAfterYield = false;
        }
    }

    // ===== 设备状态 =====

    /// <summary>只恢复明确遇到连接故障的格子。权限、开流被拒、手动暂停都不能因换网而重试。</summary>
    internal void RetryAfterNetworkChange()
    {
        if (_disposed || !CanRecoverNetwork(IsOnline, IsStreaming, IsUserStopped, IsQueued, IsYielded, RecoverOnNetworkChange)) return;
        if (HasFreeSlot?.Invoke() == false) return;
        _ = RestartCameraLive();
    }

    internal static bool CanRecoverNetwork(bool online, bool streaming, bool stopped, bool queued,
        bool yielded, bool transportFailed)
        => online && !streaming && !stopped && !queued && !yielded && transportFailed;

    private void OnDeviceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed) return;
        switch (e.PropertyName)
        {
            case nameof(MijiaDevice.LocalIp):
                RetryAfterNetworkChange();
                break;
            case nameof(MijiaDevice.IsOnline):
                OnPropertyChanged(nameof(IsOnline));
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(ShowFailure));
                OnPropertyChanged(nameof(FailureText));
                OnPropertyChanged(nameof(ShowPlayPrompt));
                // 恢复联网时自动补一次连接，用户本来就想看这一路（排队等点播的格子不抢流）
                if (Device.IsOnline && !IsUserStopped && !IsQueued && !IsYielded &&
                    !IsCameraLive && !IsCameraConnecting)
                {
                    if (HasFreeSlot?.Invoke() == false)
                    {
                        IsQueued = true;
                        break;
                    }
                    _ = RestartCameraLive();
                }
                break;
            case nameof(MijiaDevice.Name):
                OnPropertyChanged(nameof(Name));
                break;
            case nameof(MijiaDevice.RoomName):
                OnPropertyChanged(nameof(RoomName));
                break;
            case nameof(MijiaDevice.IsCameraVideoOnly):
                OnPropertyChanged(nameof(CanMute));
                OnPropertyChanged(nameof(MuteEnabled));
                OnPropertyChanged(nameof(MuteTip));
                break;
        }
    }

    private void SetUserStopped(bool stopped) => IsUserStopped = stopped;

    /// <summary>云台开关 / 悬停一变，这一格的方向盘和右上角那枚键跟着露 / 收。</summary>
    private void OnPtzChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CameraPtzPad.Enabled) or nameof(CameraPtzPad.Hover))
            OnPropertyChanged(nameof(ShowPtzPad));
    }

    partial void OnIsYieldedChanged(bool value)
    {
        OnPropertyChanged(nameof(MuteEnabled));
        OnPropertyChanged(nameof(ShowLoading));
        OnPropertyChanged(nameof(ShowPlayPrompt));
        OnPropertyChanged(nameof(ShowFailure));
        OnPropertyChanged(nameof(ShowLiveBadges));
        OnPropertyChanged(nameof(ShowLensToggle));
        OnPropertyChanged(nameof(ShowPtzToggle));
        OnPropertyChanged(nameof(ShowPtzPad));
        OnPropertyChanged(nameof(StatusText));
    }

    partial void OnIsUserStoppedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowPlayPrompt));
        OnPropertyChanged(nameof(ShowFailure));
        OnPropertyChanged(nameof(StatusText));
    }

    partial void OnIsQueuedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowPlayPrompt));
        OnPropertyChanged(nameof(ShowFailure));
        OnPropertyChanged(nameof(StatusText));
    }

    /// <summary>
    /// 每换一个基类状态，把这一格算出来的显示属性一起抬起来
    /// （编译绑定不会追属性之间的间接依赖）。
    /// </summary>
    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        switch (e.PropertyName)
        {
            case nameof(IsCameraWaking):
                OnPropertyChanged(nameof(StatusText));
                break;
            case nameof(IsCameraLive):
            case nameof(IsCameraConnecting):
                OnPropertyChanged(nameof(MuteTip));
                OnPropertyChanged(nameof(PlayLabel));
                OnPropertyChanged(nameof(IsStreaming));
                OnPropertyChanged(nameof(HasVideo));
                OnPropertyChanged(nameof(ShowLoading));
                OnPropertyChanged(nameof(ShowPlayPrompt));
                OnPropertyChanged(nameof(ShowFailure));
                OnPropertyChanged(nameof(ShowLiveBadges));
                OnPropertyChanged(nameof(ShowLensToggle));
                OnPropertyChanged(nameof(ShowPtzToggle));
                OnPropertyChanged(nameof(ShowPtzPad));
                OnPropertyChanged(nameof(StatusText));
                break;
            case nameof(CameraLiveBadge):
            case nameof(CameraLiveError):
            case nameof(CameraLiveHint):
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(ShowFailure));
                OnPropertyChanged(nameof(FailureText));
                break;
            case nameof(ShowFailure):
            case nameof(IsOnline):
                OnPropertyChanged(nameof(ShowFirewallAllow));
                break;
            case nameof(CameraSoundOn):
            case nameof(CameraSoundAvailable):
                OnPropertyChanged(nameof(MuteTip));
                break;
        }
    }

    /// <summary>窗口关掉 / 设备被移除：退回订阅并彻底停下这一路（录到一半的先收尾）。</summary>
    public void DisposeTile()
    {
        if (_disposed) return;
        _disposed = true;
        Device.PropertyChanged -= OnDeviceChanged;
        Ptz.PropertyChanged -= OnPtzChanged;
        Dispose();
    }
}
