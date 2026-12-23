// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.CameraMedia;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 物理变焦键：按住 +/- 连续变倍（每 350ms 走半档），松开就停，画面回到 1 倍时显示 1×。
/// 命令和云台同一条会话：只有画面在播才发得出去。没有变焦镜头的摄像头收到命令只是忽略，
/// 所以这一排要不要出现和云台一样交给用户选择，按 did 记在本机。
/// </summary>
public partial class CameraZoomPad : ObservableObject
{
    /// <summary>换一台设备：按用户自己的选择决定这台要不要变焦键（型号认不全，不设默认）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Visible))]
    [NotifyPropertyChangedFor(nameof(ToggleLabel))]
    private bool _enabled;

    /// <summary>画面在播（有会话可发命令）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Visible))]
    private bool _live;

    /// <summary>当前倍率（1–9，步进 0.5）；停画面时收回 1 倍。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LevelText))]
    private double _level = 1;

    public bool Visible => Enabled && Live;

    public string LevelText => $"{Level:0.#}×";

    public string ToggleLabel => Enabled ? "隐藏变焦" : "显示变焦";

    public Action<string>? Log { get; set; }

    /// <summary>当前这一路流的名字（宿主注入）：固定镜头 / 拆两格时带后缀，见 <see cref="CameraPtzPad.ResolveSource"/>。</summary>
    public Func<string>? ResolveSource { get; set; }

    private string Source => ResolveSource?.Invoke() is { Length: > 0 } name ? name : _did;

    private string _did = "";
    private DispatcherTimer? _timer;
    private bool _zoomingIn;
    private string _lastError = "";

    private const double Step = 0.5;
    private const double Max = 9;

    /// <summary>换设备（或重新打开）时调用：倍率收回 1 倍，按这台的选择定开关。</summary>
    public void Configure(MijiaDevice? device)
    {
        StopRepeat();
        _did = device?.Did ?? "";
        Level = 1;
        Enabled = device is { IsCamera: true } && AppSettingsStore.GetCameraZoomChoice(_did) == true;
    }

    public void SetLive(bool live)
    {
        Live = live;
        if (live) return;
        // 画面停了：变倍会话没了，倍率也收回 1，下次开播从头开始
        StopRepeat();
        Level = 1;
    }

    /// <summary>按住变焦键：立刻走一步，然后按住连发。</summary>
    public void Start(bool zoomIn)
    {
        if (!Visible) return;
        _zoomingIn = zoomIn;
        _lastError = "";
        _ = FireAsync();
        _timer?.Stop();
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(350), DispatcherPriority.Normal, (_, _) =>
        {
            if (zoomIn && Level >= Max || !zoomIn && Level <= 1) { StopRepeat(); return; }
            _ = FireAsync();
        });
        _timer.Start();
    }

    /// <summary>松开：连发收掉（变焦没有「停」这条命令，走到哪倍就是哪倍）。</summary>
    public void StopRepeat()
    {
        _timer?.Stop();
        _timer = null;
    }

    /// <summary>用户自己决定这台要不要变焦键；选择按 did 记在本机。</summary>
    [RelayCommand]
    private void Toggle()
    {
        if (_did.Length == 0) return;
        Enabled = !Enabled;
        AppSettingsStore.SetCameraZoomChoice(_did, Enabled);
        Log?.Invoke($"物理变焦键：{(Enabled ? "开" : "关")}（记到本机）");
    }

    private async System.Threading.Tasks.Task FireAsync()
    {
        var next = Math.Clamp(Level + (_zoomingIn ? Step : -Step), 1, Max);
        if (Math.Abs(next - Level) < 0.001) return;
        Level = next;

        var error = await CameraGo2Rtc.ZoomAsync(Source, (int)Math.Round(next * 10)).ConfigureAwait(true);
        if (string.IsNullOrEmpty(error) || error == _lastError) return;
        _lastError = error;
        Log?.Invoke($"变焦失败：{error}");
    }
}
