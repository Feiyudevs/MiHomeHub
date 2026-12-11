// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.ObjectModel;
using System.Linq;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.CameraMedia;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 摄像头云端告警提醒：登录且有摄像头时开一只独立定时器查云端事件，
/// 提示带事件截图、可点，点一下跳到这段事件的云回看。
/// </summary>
public partial class MainViewModel
{
    /// <summary>多选下拉「一台都不勾」时写回的口径（与 OptionPicker 的 MultiNoneValue 一致）。</summary>
    private const string CameraAlertNoneValue = "none";

    private CameraEventWatch? _cameraEventWatch;

    /// <summary>设置里「哪些摄像头弹告警提示」的候选：家里每台摄像头一项，房间做行尾弱色。</summary>
    public ObservableCollection<OptionItem> CameraAlertPickOptions { get; } = new();

    /// <summary>家里没有摄像头时整行收起：摆一个只能选「全部」的空下拉没有意义。</summary>
    public bool HasCameraAlertPick => CameraAlertPickOptions.Count > 0;

    /// <summary>按当前设备表重建候选（设备增删后调用）：值仍是 did，勾选口径留给下拉自己按 SelectedValue 还原。</summary>
    private void ReloadCameraAlertPick()
    {
        var cameras = OrderDevices(_allDevices.Where(d => d.IsCamera)).ToList();
        CameraAlertPickOptions.Clear();
        foreach (var c in cameras)
            CameraAlertPickOptions.Add(new OptionItem
            {
                Label = c.Name,
                Value = c.Did,
                Meta = SpeakerRoom(c),
            });
        OnPropertyChanged(nameof(HasCameraAlertPick));
    }

    /// <summary>
    /// 这台摄像头要不要弹告警提示：空串 = 全部摄像头（以后新增的也自动算上），
    /// 「none」= 一台都不弹，否则只弹列在清单里的那几台。
    /// </summary>
    private bool IsCameraAlertAllowed(MijiaDevice device)
    {
        var raw = CameraAlertDids;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        if (raw.Trim() == CameraAlertNoneValue) return false;
        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(did => string.Equals(did, device.Did, StringComparison.Ordinal));
    }

    /// <summary>按当前登录态与设置开关对齐监听器的启停。</summary>
    private void SyncCameraEventWatch()
    {
        if (!IsLoggedIn || !CameraEventAlerts)
        {
            StopCameraEventWatch();
            return;
        }
        if (_cameraEventWatch != null) return;

        // 只把这台用户勾上的摄像头交给轮询：没勾上的连事件都不查，也不会占着一张缩略图
        _cameraEventWatch = new CameraEventWatch(
            () => _allDevices.Where(IsCameraAlertAllowed).ToList(),
            () => IsLoggedIn && CameraEventAlerts,
            Log,
            OnCameraAlert,
            CameraAlertPollSeconds);
        _cameraEventWatch.Start();
    }

    private void OnCameraAlert(CameraCloudEvent ev, MijiaDevice device, Avalonia.Media.Imaging.Bitmap? thumb)
    {
        // 前台在游戏 / 全屏视频里就先不打扰：事件留在云端，退出全屏后回看照样能看到
        if (CameraAlertPauseFullscreen && PlatformInfo.IsWindows && ForegroundFullScreen.IsActive())
        {
            Log($"{device.Name}：全屏中，{ev.TypeText} 提示先不弹");
            return;
        }

        HotkeyToast.Show(
            $"{device.Name} · {ev.TypeText}",
            $"{ev.TimeText} 检测到{ev.TypeText}",
            HotkeyToastKind.Alert,
            HotkeyToastGlyph.Camera,
            () => OpenCloudReviewFromAlert(device, ev),
            CameraAlertPersistent,
            thumb);
    }

    private void StopCameraEventWatch()
    {
        _cameraEventWatch?.Dispose();
        _cameraEventWatch = null;
    }

    /// <summary>摄像头告警自己的常驻设置：-1 跟随全局 / 0 常驻 / 1 五秒消失。</summary>
    private bool CameraAlertPersistent =>
        CameraAlertDismiss switch
        {
            0 => true,
            1 => false,
            _ => !AppSettingsStore.ToastAutoDismiss
        };

    /// <summary>
    /// 弹一条演示告警：让用户（和联调时）立刻看到真实告警长什么样。
    /// 有摄像头就点开那台，没有就只展示样式、点击不动作。
    /// </summary>
    public void ShowDemoCameraAlert()
    {
        var cam = _allDevices.FirstOrDefault(x => x.IsCamera);
        var name = cam?.Name ?? "摄像头";
        HotkeyToast.Show(
            $"{name} · 有人",
            $"{DateTime.Now:HH:mm:ss} 检测到有人移动",
            HotkeyToastKind.Alert,
            HotkeyToastGlyph.Camera,
            cam is { } target ? () => OpenCloudReviewFromAlert(target, null) : null,
            CameraAlertPersistent);
        Log("已弹出摄像头告警示例提示");
    }

    /// <summary>
    /// 从告警提示跳到这段事件的云回看：打开统一回看窗的云模式，自动定位日期并播放对应事件。
    /// ev 为空（演示提示）时只打开云回看，不指定事件。
    /// </summary>
    private void OpenCloudReviewFromAlert(MijiaDevice device, CameraCloudEvent? ev)
    {
        // 事件上报后设备表可能已换代，按 did 取当前实例
        var d = _allDevices.FirstOrDefault(x => x.Did == device.Did) ?? device;
        if (!d.IsCamera) return;

        // 云回看读的是云端录像，不占本地 P2P 会话；但抽屉/桌面卡还在播这台实时流，
        // 一起播会抢解码资源，先让位再打开回看窗
        if (IsCameraLive || IsCameraConnecting) StopCameraLiveCore("");
        // 走统一播放器窗：它自带「实时 / 云回看 / SD 卡」三态，切回实时不用另开窗
        CameraPlayerHost.OpenReview(this, d, CameraReviewMode.Cloud, ev);
        Log(ev == null ? $"{d.Name}：从提醒打开云回看" : $"{d.Name}：从提醒跳到 {ev.LocalTime:HH:mm:ss} 的云回看");
    }
}
