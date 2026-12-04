// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.CameraMedia;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 监控大屏：把当前家庭的摄像头一路一格铺开，一屏看全。
/// <para>
/// 每格复用单路独立窗那套 <see cref="CameraPlayerVm"/>（同一份取流 / 解码 / 声音），
/// 格子里自己静音、自己停；状态按 did 记在本机，下次打开大屏还是上次的样子。
/// 宫格由 <see cref="Controls.CameraWallGrid"/> 自适应：每格保持 16:9，台数多了自动多排一列。
/// </para>
/// 这台窗口同时只开一个，入口在首页「监控」统计卡。
/// </summary>
public partial class CameraWallVm : ObservableObject
{
    private readonly MainViewModel _main;
    private bool _disposed;

    public CameraWallVm(MainViewModel main)
    {
        _main = main;
        Rebuild();
        _main.DevicesReloaded += OnDevicesReloaded;
        // 同一个摄像头的单路独立窗开 / 关：大屏这格让位 / 接回来，别解两路
        CameraPlayerHost.Changed += OnPlayerWindowChanged;
    }

    /// <summary>一屏里的每一路；顺序按「在线的排前面、再按名称」。</summary>
    public ObservableCollection<CameraWallTileVm> Tiles { get; } = new();

    /// <summary>标题下面那行：几台、几路在播、几台离线。</summary>
    [ObservableProperty] private string _subtitle = "";

    [ObservableProperty] private bool _hasTiles;

    public string EmptyText => "家里还没有识别到摄像头";

    /// <summary>
    /// 点某一格：先把这一格停下、标记让位，再打开这台摄像头的独立窗。
    /// 先停再开，独立窗取流时不会和这一格抢同一个摄像头的会话。
    /// </summary>
    public void OpenTile(CameraWallTileVm tile)
    {
        if (_disposed || tile == null || !tile.IsOnline) return;
        tile.YieldToPlayerWindow();
        CameraPlayerHost.Open(_main, tile.Device, tile.StartMuted);
    }

    /// <summary>窗口关掉：每一格自己的解码、声音、录像一起收掉（录到一半的先落盘）。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _main.DevicesReloaded -= OnDevicesReloaded;
        CameraPlayerHost.Changed -= OnPlayerWindowChanged;

        foreach (var tile in Tiles.ToList())
        {
            tile.PropertyChanged -= OnTileChanged;
            tile.DisposeTile();
        }
        Tiles.Clear();
        HasTiles = false;
        Subtitle = "";
    }

    private void OnDevicesReloaded()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Rebuild);
            return;
        }
        Rebuild();
    }

    /// <summary>
    /// 设备表换代（切家庭 / 增删设备 / 轮询回填）后对齐宫格：
    /// 还在一律保留原实例，画面不重连、不闪；新出现的补一格，没了的连同解码一起收掉。
    /// </summary>
    private void Rebuild()
    {
        if (_disposed) return;

        var cameras = _main.CamerasForWall;
        var wanted = new HashSet<string>(cameras.Select(c => c.Did), StringComparer.Ordinal);

        // 先把整屏的摄像头一次登记进画面源，再建格子。
        // 否则第一格启动画面源只带它自己，后面几格各自再补流 / 重启，
        // 先连上的那几路会被掐断，表现为「剩下两格一直正在连接」。
        CameraGo2Rtc.Prime(cameras);

        foreach (var tile in Tiles.Where(t => !wanted.Contains(t.Did)).ToList())
        {
            Tiles.Remove(tile);
            tile.PropertyChanged -= OnTileChanged;
            tile.DisposeTile();
        }

        foreach (var camera in cameras)
        {
            if (Tiles.Any(t => string.Equals(t.Did, camera.Did, StringComparison.Ordinal))) continue;
            Tiles.Add(CreateTile(camera));
        }

        HasTiles = Tiles.Count > 0;
        RefreshSubtitle();
    }

    private CameraWallTileVm CreateTile(MijiaDevice camera)
    {
        var did = camera.Did;
        // 没在大屏里动过这一路就按全局「打开时静音」；停过 / 静过音的一律照上次
        var muted = AppSettingsStore.GetCameraWallMuted(did) ?? _main.CameraMuteOnOpen;
        var stopped = AppSettingsStore.GetCameraWallStopped(did) ?? false;

        var tile = new CameraWallTileVm(camera, _main.Log, muted, stopped);
        tile.PropertyChanged += OnTileChanged;
        return tile;
    }

    private void OnTileChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CameraWallTileVm.IsCameraLive)
            or nameof(CameraWallTileVm.IsCameraConnecting)
            or nameof(CameraWallTileVm.IsOnline))
        {
            RefreshSubtitle();
        }
    }

    private void RefreshSubtitle()
    {
        var total = Tiles.Count;
        // 只算真出画面的：连接中的格子还没出图，不能算「播放中」
        var playing = Tiles.Count(t => t.HasVideo);
        var offline = Tiles.Count(t => !t.IsOnline);

        var text = $"{total} 台摄像头";
        if (playing > 0) text += $" · {playing} 路播放中";
        if (offline > 0) text += $" · {offline} 台离线";
        Subtitle = text;
    }

    private void OnPlayerWindowChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(SyncPlayerWindows);
            return;
        }
        SyncPlayerWindows();
    }

    private void SyncPlayerWindows()
    {
        if (_disposed) return;
        foreach (var tile in Tiles) tile.SyncWithPlayerWindow();
    }
}
