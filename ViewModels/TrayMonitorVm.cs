// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using MiHomeHub.Models;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 托盘组件中心里的一路监控。
/// 点一下就在卡片里直接出画面（不跳独立播放窗），换到另一台、收起卡片、关掉菜单都会把这一路停掉。
/// 画面本身复用大屏那一格的 <see cref="CameraWallTileVm"/>：同一套取流、重连、画质逻辑，
/// 托盘这边只负责「谁在播」和静音——托盘是随手看一眼的地方，不在这里出声、不做云台。
/// </summary>
public sealed partial class TrayMonitorVm : ObservableObject
{
    private readonly Action<string> _log;
    private bool _disposed;

    public TrayMonitorVm(MijiaDevice device, Action<string> log)
    {
        Device = device;
        _log = log;
        // 摄像头掉线 / 回线在托盘卡片上也该立刻看出来：轮询会改 Online，这里跟着转发一次
        Device.PropertyChanged += OnDevicePropertyChanged;
    }

    public MijiaDevice Device { get; }

    public string DisplayName => Device.CardName;

    /// <summary>这台摄像头眼下在不在线：卡面右上角挂一枚琥珀「离线」，不挡着播放键。</summary>
    public bool IsOnline => Device.IsOnline;

    public bool ShowOffline => !Device.IsOnline;

    private void OnDevicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not nameof(MijiaDevice.IsOnline)) return;
        OnPropertyChanged(nameof(IsOnline));
        OnPropertyChanged(nameof(ShowOffline));
    }

    public string RoomName => Device.RoomName;

    public bool ShowRoom => Device.ShowCardRoom;

    /// <summary>卡面左上那一行字：房间 · 名字，放不下就省略；没房间就只写名字。</summary>
    public string Caption => ShowRoom && !string.IsNullOrWhiteSpace(RoomName)
        ? $"{RoomName} · {DisplayName}"
        : DisplayName;

    /// <summary>正在卡片里播的播放器；没点过播放时为 null。</summary>
    [ObservableProperty] private CameraWallTileVm? _tile;

    public bool IsPlaying => Tile != null;

    /// <summary>还没开始播：卡片上盖一层摄像机线稿 + 播放键。</summary>
    public bool ShowIdle => !IsPlaying;

    /// <summary>点了但还没出帧：播放键换成「连接中」。</summary>
    public bool ShowConnecting => Tile is { IsCameraConnecting: true };

    partial void OnTileChanged(CameraWallTileVm? value)
    {
        OnPropertyChanged(nameof(IsPlaying));
        OnPropertyChanged(nameof(ShowIdle));
        OnPropertyChanged(nameof(ShowConnecting));
    }

    /// <summary>开始播：新建一路静音画面，构造即开播（设备离线时它自己会挂出提示）。</summary>
    public void Play()
    {
        if (_disposed || Tile != null) return;
        var tile = new CameraWallTileVm(Device, _log, startMuted: true, startStopped: false, autoStart: true);
        tile.PropertyChanged += OnTilePropertyChanged;
        Tile = tile;
    }

    /// <summary>停下来：解码、声音、对讲、录到一半的文件一起收，不留后台线程。</summary>
    public void Stop()
    {
        var tile = Tile;
        if (tile == null) return;
        tile.PropertyChanged -= OnTilePropertyChanged;
        Tile = null;
        try
        {
            tile.StopCameraLive();
            tile.DisposeTile();
        }
        catch
        {
            // 收尾失败不该把托盘卡住：这一路的下一次点播会重新建
        }
    }

    private void OnTilePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CameraPlayerVm.IsCameraConnecting))
            OnPropertyChanged(nameof(ShowConnecting));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Device.PropertyChanged -= OnDevicePropertyChanged;
        Stop();
    }
}