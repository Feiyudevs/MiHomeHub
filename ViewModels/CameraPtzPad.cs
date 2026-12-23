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
/// 云台方向键盘：按住往哪边转（每 400ms 补一步）、松开补一条「停」。
/// 三处画面共用一份：详情抽屉、详情页的放大窗、桌面监控卡的放大窗——
/// 这三个宿主各自的视图模型不一样（MainViewModel / DesktopCameraVm），
/// 但转向是同一件事，逻辑不该抄三遍。宿主只负责提供「当前是哪台摄像头、画面在不在播」。
///
/// 命令走画面源已经握住的 P2P 会话：这类摄像头只认一条会话，
/// 另起一条会把正在播的视频挤掉，所以 <see cref="Visible"/> 要求画面在播。
/// </summary>
public partial class CameraPtzPad : ObservableObject
{
    /// <summary>换一台设备：按「用户选择 ?? 型号默认」决定这台要不要方向键。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Visible))]
    [NotifyPropertyChangedFor(nameof(ToggleLabel))]
    private bool _enabled;

    /// <summary>画面在播（有会话可发命令）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Visible))]
    private bool _live;

    /// <summary>鼠标在画面里：方向盘只在这时浮现。</summary>
    [ObservableProperty] private bool _hover;

    /// <summary>正在按的方向（left/right/up/down）；空串 = 没按。</summary>
    [ObservableProperty] private string _active = "";

    /// <summary>方向键该不该出现在画面上。</summary>
    public bool Visible => Enabled && Live;

    public string ToggleLabel => Enabled ? "隐藏方向键" : "显示方向键";

    public Action<string>? Log { get; set; }

    /// <summary>
    /// 当前这一路流的名字（宿主注入）：普通单路就是 did，桌面卡固定镜头 / 大屏拆两格时带 -lens1 等后缀。
    /// 云台命令只认实际在播的那条流，拿 did 去发会打到没连接的流上。
    /// </summary>
    public Func<string>? ResolveSource { get; set; }

    /// <summary>云台命令该发往的画面源流名。</summary>
    public string Source => ResolveSource?.Invoke() is { Length: > 0 } name ? name : _did;

    /// <summary>用户手动按了方向键：宿主可借此取消正在自动转视角的动作。</summary>
    public Action? ManualMove { get; set; }

    private string _did = "";
    private DispatcherTimer? _timer;
    private int _operation;
    private string _lastError = "";

    /// <summary>换设备（或重新打开）时调用：停掉上一台正在转的动作，再按这台的设置定开关。</summary>
    public void Configure(MijiaDevice? device)
    {
        Stop();
        _did = device?.Did ?? "";
        Enabled = device is { IsCamera: true } &&
                  (AppSettingsStore.GetCameraPtzChoice(_did) ?? device.IsCameraPtzDefault);
    }

    public void SetLive(bool live) => Live = live;

    public void Start(string direction)
    {
        if (!Visible) return;
        var op = direction switch
        {
            "left" => 1,
            "right" => 2,
            "up" => 3,
            "down" => 4,
            _ => 0,
        };
        if (op == 0) return;

        ManualMove?.Invoke();
        _operation = op;
        Active = direction;
        _lastError = "";
        _ = FireAsync(op);
        _timer?.Stop();
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Normal, (_, _) =>
        {
            if (Active.Length > 0) _ = FireAsync(_operation);
        });
        _timer.Start();
    }

    /// <summary>松开 / 鼠标离开画面 / 停画面 / 捕获丢失：一律补一条「停」。</summary>
    public void Stop()
    {
        _timer?.Stop();
        _timer = null;
        if (Active.Length == 0) return;
        Active = "";
        _ = CameraGo2Rtc.MoveAsync(Source, -1001);
    }

    /// <summary>
    /// 用户自己决定这台要不要方向键：型号只给默认值，不认识的型号打开就能用
    /// （没有电机的摄像头按下去只是没反应）。选择按 did 记在本机。
    /// </summary>
    [RelayCommand]
    private void Toggle()
    {
        if (_did.Length == 0) return;

        var next = !Enabled;
        if (!next) Stop();
        Enabled = next;
        AppSettingsStore.SetCameraPtzChoice(_did, next);
        Log?.Invoke($"云台方向键：{(next ? "开" : "关")}（记到本机）");
    }

    private async System.Threading.Tasks.Task FireAsync(int op)
    {
        var error = await CameraGo2Rtc.MoveAsync(Source, op).ConfigureAwait(true);
        if (string.IsNullOrEmpty(error) || error == _lastError) return;
        _lastError = error;
        Log?.Invoke($"云台转动失败：{error}");
    }
}
