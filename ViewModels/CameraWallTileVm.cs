// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.ComponentModel;
using System.Threading.Tasks;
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

    public CameraWallTileVm(MijiaDevice device, Action<string> log, bool startMuted, bool startStopped,
        bool secondLens = false, bool autoStart = true, int startDelayMs = 0,
        CameraLinkMode linkMode = CameraLinkMode.Auto)
        : base(device, log, muteOnOpen: startMuted, startMuted: startMuted)
    {
        LinkMode = linkMode;
        SecondLens = secondLens;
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
                CameraGo2Rtc.SetLens(Did, second);
                if (resume && !IsYielded) await StartCameraLive();
            };
            Lens.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(CameraLensSwitch.Visible))
                    OnPropertyChanged(nameof(ShowLensSwitch));
            };
        }
        // 上次没停过的自动开播；上次停着的留一枚播放键，等用户自己点
        if (!startStopped && autoStart && Device.IsOnline) _ = StartCameraLiveDelayed(startDelayMs);
    }

    /// <summary>
    /// 错峰自动开播：远端几路同时开，等于几路同时往同一个 CGNAT 打洞、互相抢映射，
    /// 常常一路接上、另一路超时。排在前面的立刻开，后面的各隔一会儿再开。
    /// </summary>
    private async Task StartCameraLiveDelayed(int delayMs)
    {
        if (delayMs > 0)
        {
            await Task.Delay(delayMs);
            // 等这一会儿的工夫用户可能已经点了停 / 让位给别人，别又把它拉起来
            if (_disposed || IsUserStopped || IsQueued || IsYielded
                || IsCameraLive || IsCameraConnecting) return;
        }
        await StartCameraLive();
    }

    /// <summary>这一格的设置键：双摄两路各记各的（静音、停着），流名天然唯一。</summary>
    public string SettingsKey => StreamName;

    /// <summary>台数多于同时在播的预算：这一格先排队，等用户点播放。</summary>
    [ObservableProperty] private bool _isQueued;

    /// <summary>这一路是用户自己点开的：预算不够时先停自动开的那几路，不抢用户刚点的。</summary>
    public bool IsUserStarted { get; set; }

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

    /// <summary>让位给独立窗时这一格没有自己的流，声音键也不该还能点。</summary>
    public bool MuteEnabled => CanMute && !IsYielded;

    public string MuteTip => !CanMute
        ? "这台设备没有声音通路"
        : CameraSoundOn ? "现在出声，点一下静音" : "现在静音，点一下出声";

    /// <summary>底栏主键上的字：正在播（或正在连）就是停止，否则是播放。</summary>
    public string PlayLabel => IsCameraLive || IsCameraConnecting ? "停止" : "播放";

    public bool IsStreaming => IsCameraLive || IsCameraConnecting;

    /// <summary>真解出画面了：这时候才把格子铺黑、才画帧（连接中仍用主题淡底，转圈看得清）。</summary>
    public bool HasVideo => IsCameraLive && !IsCameraConnecting;

    public bool ShowLoading => IsCameraConnecting && !IsYielded;

    /// <summary>用户手动停着（或排队等点播）：画面中间留一枚播放键。</summary>
    public bool ShowPlayPrompt => (IsUserStopped || IsQueued) && !IsYielded;

    /// <summary>想播但没播起来（离线 / 取流失败 / 中途断流）：给原因和重试。</summary>
    public bool ShowFailure => !IsYielded && !IsUserStopped && !IsCameraLive && (!IsOnline || CameraLiveHint.Length > 0);

    /// <summary>大屏判断这一屏需要放行防火墙：失败格子在「重试」左边挂一枚「放行」。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFirewallAllow))]
    private bool _firewallAllowOffered;

    /// <summary>大屏正在等管理员确认：每一格的放行键一起置灰。</summary>
    [ObservableProperty] private bool _firewallBusy;

    public bool ShowFirewallAllow => FirewallAllowOffered && ShowFailure && IsOnline;

    /// <summary>大屏统一的一键放行：格子上的按钮转给它，所有失败格子一起重连。</summary>
    public Func<Task>? AllowFirewallAsync { get; set; }

    [RelayCommand]
    private Task AllowFirewall() => AllowFirewallAsync?.Invoke() ?? Task.CompletedTask;

    public string FailureText => !IsOnline ? "设备离线，恢复联网后会自动重连" : CameraLiveHint;

    /// <summary>底栏那行小字：在线 / 连接中 / 分辨率帧率 / 已停止 / 失败原因。</summary>
    public string StatusText =>
        !IsOnline ? "设备离线" :
        IsCameraConnecting ? "正在连接…" :
        IsCameraLive ? (string.IsNullOrEmpty(CameraLiveBadge) ? "播放中" : CameraLiveBadge) :
        IsUserStopped ? "已停止" :
        IsQueued ? "未开播，点播放" :
        string.IsNullOrEmpty(CameraLiveHint) ? "未打开" : CameraLiveHint;

    public bool ShowLiveBadges => HasVideo && !IsYielded;

    /// <summary>镜头切换键：双摄才露；第二颗镜头那格不露（两路本来就都在屏上），让位给独立窗时也不露。</summary>
    public bool ShowLensSwitch => Lens.Visible && !SecondLens && !IsYielded;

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
        if (IsYielded) return;      // 正在独立窗里播：这里再点就是重复解一路

        if (IsCameraLive || IsCameraConnecting)
        {
            StopCameraLive();
            SetUserStopped(true);
            AppSettingsStore.SetCameraWallStopped(SettingsKey, true);
            return;
        }

        SetUserStopped(false);
        // 用户自己点的这一路：预算不够时先挤掉自动开的那几路，不挤它
        IsQueued = false;
        IsUserStarted = true;
        AppSettingsStore.SetCameraWallStopped(SettingsKey, false);
        // 「离线」只是上一次同步留下的状态，可能已经旧了：照样去连，
        // 连不上格子里会写明原因，别让播放键点了像没反应
        _ = StartCameraLive();
    }

    /// <summary>这一路现在要不要播着（正在连也算）：大屏「全部停止」时据此挑该停的。</summary>
    public bool IsStreamingNow => IsCameraLive || IsCameraConnecting;

    /// <summary>
    /// 大屏「全部播放」：把这一路拉起来。复用单格播放的同一套判断与落盘，
    /// 让位给独立窗、离线的格子不擅自去连。
    /// </summary>
    public void PlayFromWall()
    {
        if (IsYielded || IsStreamingNow || !Device.IsOnline) return;
        SetUserStopped(false);
        IsQueued = false;
        IsUserStarted = true;
        AppSettingsStore.SetCameraWallStopped(SettingsKey, false);
        _ = StartCameraLive();
    }

    /// <summary>大屏「全部停止」：把正在播的这一路停下并记成停着，下次打开还是停着。</summary>
    public void StopFromWall()
    {
        if (IsYielded || !IsStreamingNow) return;
        StopCameraLive();
        SetUserStopped(true);
        AppSettingsStore.SetCameraWallStopped(SettingsKey, true);
    }

    /// <summary>失败后的重试：把这一路从画面源摘掉重补（放掉可能卡住的旧 P2P 会话），再连一次。</summary>
    [RelayCommand]
    private void Retry()
    {
        if (IsYielded || !Device.IsOnline) return;
        SetUserStopped(false);
        IsQueued = false;
        IsUserStarted = true;
        AppSettingsStore.SetCameraWallStopped(SettingsKey, false);
        if (!IsCameraLive && !IsCameraConnecting)
        {
            CameraGo2Rtc.ResetStream(StreamName);
            _ = StartCameraLive();
        }
    }

    // ===== 静音 =====

    /// <summary>
    /// 这一格的静音：播着就是当场切；停着记的是「下次开播要不要出声」。
    /// 两种都按 did 落一次盘，下次打开大屏照旧。
    /// </summary>
    [RelayCommand]
    private void ToggleMute()
    {
        if (!MuteEnabled) return;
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

    private void OnDeviceChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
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
                    // 离线期间画面源里可能还挂着半条会话，先摘掉再重补
                    CameraGo2Rtc.ResetStream(StreamName);
                    _ = StartCameraLive();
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
        OnPropertyChanged(nameof(ShowLensSwitch));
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
            case nameof(IsCameraLive):
            case nameof(IsCameraConnecting):
                OnPropertyChanged(nameof(PlayLabel));
                OnPropertyChanged(nameof(IsStreaming));
                OnPropertyChanged(nameof(HasVideo));
                OnPropertyChanged(nameof(ShowLoading));
                OnPropertyChanged(nameof(ShowPlayPrompt));
                OnPropertyChanged(nameof(ShowFailure));
                OnPropertyChanged(nameof(ShowLiveBadges));
                OnPropertyChanged(nameof(ShowLensSwitch));
                OnPropertyChanged(nameof(ShowPtzToggle));
                OnPropertyChanged(nameof(ShowPtzPad));
                OnPropertyChanged(nameof(StatusText));
                break;
            case nameof(CameraLiveBadge):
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
