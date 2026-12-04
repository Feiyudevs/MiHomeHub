// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.ComponentModel;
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

    public CameraWallTileVm(MijiaDevice device, Action<string> log, bool startMuted, bool startStopped)
        : base(device, log, muteOnOpen: startMuted, startMuted: startMuted)
    {
        IsUserStopped = startStopped;
        Device.PropertyChanged += OnDeviceChanged;
        // 上次没停过的自动开播；上次停着的留一枚播放键，等用户自己点
        if (!startStopped && Device.IsOnline) _ = StartCameraLive();
    }

    // ===== 大屏这一格自己的状态 =====

    /// <summary>被单路独立窗接管：这一格停下把会话让出去，窗关掉再自己接回来。</summary>
    [ObservableProperty] private bool _isYielded;

    /// <summary>用户在这块大屏上手动停过：不随设备上线下线自动开播。</summary>
    [ObservableProperty] private bool _isUserStopped;

    public bool IsOnline => Device.IsOnline;

    public string Name => Device.Name;

    public string RoomName => string.IsNullOrWhiteSpace(Device.RoomName) || Device.RoomName == "未分配房间"
        ? ""
        : Device.RoomName;

    public bool CanMute => !Device.IsCameraVideoOnly;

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

    /// <summary>用户手动停着：画面中间留一枚播放键。</summary>
    public bool ShowPlayPrompt => IsUserStopped && !IsYielded;

    /// <summary>想播但没播起来（离线 / 取流失败 / 中途断流）：给原因和重试。</summary>
    public bool ShowFailure => !IsYielded && !IsUserStopped && !IsCameraLive && (!IsOnline || CameraLiveHint.Length > 0);

    public string FailureText => !IsOnline ? "设备离线，恢复联网后会自动重连" : CameraLiveHint;

    /// <summary>底栏那行小字：在线 / 连接中 / 分辨率帧率 / 已停止 / 失败原因。</summary>
    public string StatusText =>
        !IsOnline ? "设备离线" :
        IsCameraConnecting ? "正在连接…" :
        IsCameraLive ? (string.IsNullOrEmpty(CameraLiveBadge) ? "播放中" : CameraLiveBadge) :
        IsUserStopped ? "已停止" :
        string.IsNullOrEmpty(CameraLiveHint) ? "未打开" : CameraLiveHint;

    public bool ShowLiveBadges => HasVideo && !IsYielded;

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
            AppSettingsStore.SetCameraWallStopped(Did, true);
            return;
        }

        SetUserStopped(false);
        AppSettingsStore.SetCameraWallStopped(Did, false);
        if (!Device.IsOnline) return;
        _ = StartCameraLive();
    }

    /// <summary>失败后的重试：把这一路从画面源摘掉重补（放掉可能卡住的旧 P2P 会话），再连一次。</summary>
    [RelayCommand]
    private void Retry()
    {
        if (IsYielded || !Device.IsOnline) return;
        SetUserStopped(false);
        AppSettingsStore.SetCameraWallStopped(Did, false);
        if (!IsCameraLive && !IsCameraConnecting)
        {
            CameraGo2Rtc.ResetStream(Did);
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
        AppSettingsStore.SetCameraWallMuted(Did, StartMuted);
    }

    // ===== 与单路独立窗互斥 =====

    /// <summary>
    /// 用户点了放大：这一格先停下并标记让位，独立窗接手后再按原意愿决定关窗时要不要接回来。
    /// 用户本来手动停着的格子，放大看完关掉窗仍然保持停着。
    /// </summary>
    public void YieldToPlayerWindow()
    {
        if (_disposed || IsYielded) return;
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
                // 恢复联网时自动补一次连接，用户本来就想看这一路
                if (Device.IsOnline && !IsUserStopped && !IsYielded &&
                    !IsCameraLive && !IsCameraConnecting)
                {
                    // 离线期间画面源里可能还挂着半条会话，先摘掉再重补
                    CameraGo2Rtc.ResetStream(Did);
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

    partial void OnIsYieldedChanged(bool value)
    {
        OnPropertyChanged(nameof(MuteEnabled));
        OnPropertyChanged(nameof(ShowLoading));
        OnPropertyChanged(nameof(ShowPlayPrompt));
        OnPropertyChanged(nameof(ShowFailure));
        OnPropertyChanged(nameof(ShowLiveBadges));
        OnPropertyChanged(nameof(StatusText));
    }

    partial void OnIsUserStoppedChanged(bool value)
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
                OnPropertyChanged(nameof(StatusText));
                break;
            case nameof(CameraLiveBadge):
            case nameof(CameraLiveHint):
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(ShowFailure));
                OnPropertyChanged(nameof(FailureText));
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
        Dispose();
    }
}
