// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.CameraMedia;

namespace MiHomeHub.ViewModels;

/// <summary>回看来源：云端事件 / SD 卡。</summary>
public enum CameraReviewMode
{
    Cloud,
    Sd,
}

/// <summary>
/// 统一回看窗的壳：同一台摄像头只开一扇窗，云回看和 SD 卡直接切。
/// 两边都需要独占解码/会话，切换时把另一边整个释放，切回来按当前日期重新读。
/// </summary>
public sealed partial class CameraReviewVm : ObservableObject, IDisposable
{
    private readonly MijiaDevice _device;
    private readonly Action<string> _log;
    private CameraCloudEvent? _focusEvent;
    private bool _isCloud;
    private bool _closed;

    public CameraReviewVm(MijiaDevice device, Action<string> log, CameraReviewMode mode,
        CameraCloudEvent? focusEvent = null)
    {
        _device = device;
        _log = log;
        _focusEvent = focusEvent;
        _isCloud = mode == CameraReviewMode.Cloud;
        CreateCurrent();
    }

    public MijiaDevice Device => _device;
    public string DeviceName => _device.Name;

    public CameraCloudVm? Cloud { get; private set; }
    public CameraSdVm? Sd { get; private set; }

    public bool IsCloud => _isCloud;
    public bool IsSd => !_isCloud;
    public string ModeBadge => _isCloud ? "CLOUD" : "LOCAL";
    public string ModeTitle => _isCloud ? "云回看" : "SD 卡回看";

    [RelayCommand]
    private void ShowCloud() => SwitchTo(CameraReviewMode.Cloud);

    [RelayCommand]
    private void ShowSd() => SwitchTo(CameraReviewMode.Sd);

    [RelayCommand]
    private void Refresh()
    {
        if (_isCloud) Cloud?.RefreshCommand.Execute(null);
        else Sd?.RefreshCommand.Execute(null);
    }

    /// <summary>回看窗已经开着时，从告警跳到指定事件：需要切到云模式再让云 VM 定位。</summary>
    public void FocusCloudEvent(CameraCloudEvent ev)
    {
        if (_closed) return;
        if (!_isCloud) SwitchTo(CameraReviewMode.Cloud);
        Cloud?.FocusEvent(ev);
    }

    public void SwitchTo(CameraReviewMode mode)
    {
        if (_closed) return;
        var cloud = mode == CameraReviewMode.Cloud;
        if (_isCloud == cloud) return;

        // 回看和直播共用一扇窗，切云 / SD 只换内容；进来之前实时流已经收掉。

        DisposeCurrent();
        _isCloud = cloud;
        OnPropertyChanged(nameof(IsCloud));
        OnPropertyChanged(nameof(IsSd));
        OnPropertyChanged(nameof(ModeBadge));
        OnPropertyChanged(nameof(ModeTitle));
        CreateCurrent();
    }

    private void CreateCurrent()
    {
        if (_isCloud)
        {
            Cloud = new CameraCloudVm(_device, _log, _focusEvent);
            // 云端没有录像时，列表里的空状态给一个直达 SD 回看的入口
            Cloud.RequestSdReplay = () => SwitchTo(CameraReviewMode.Sd);
            _focusEvent = null; // 只在首次创建时用一次，手动切云/SD 不再跳
            OnPropertyChanged(nameof(Cloud));
        }
        else
        {
            Sd = new CameraSdVm(_device, _log);
            OnPropertyChanged(nameof(Sd));
        }
    }

    private void DisposeCurrent()
    {
        Cloud?.Dispose();
        Cloud = null;
        OnPropertyChanged(nameof(Cloud));

        Sd?.Dispose();
        Sd = null;
        OnPropertyChanged(nameof(Sd));
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        DisposeCurrent();
    }
}
