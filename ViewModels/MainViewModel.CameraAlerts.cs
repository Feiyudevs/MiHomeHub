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

    /// <summary>设置里「哪些摄像头弹告警提示」的候选：家里每台摄像头一项（开着「监控显示所有家庭」时含其他家庭），房间 / 家庭做行尾弱色。</summary>
    public ObservableCollection<OptionItem> CameraAlertPickOptions { get; } = new();

    /// <summary>家里没有摄像头时整行收起：摆一个只能选「全部」的空下拉没有意义。</summary>
    public bool HasCameraAlertPick => CameraAlertPickOptions.Count > 0;

    /// <summary>没有摄像头时「告警事件类型」单独铺满一行，不留半截空位。</summary>
    public bool HasNoCameraAlertPick => !HasCameraAlertPick;

    /// <summary>按当前设备表重建候选（设备增删后调用）：值仍是 did，勾选口径留给下拉自己按 SelectedValue 还原。</summary>
    private void ReloadCameraAlertPick()
    {
        var cameras = OrderDevices(CameraSwitchPool.Where(d => d.IsCamera && !IsDeletedDevice(d))).ToList();
        CameraAlertPickOptions.Clear();
        foreach (var c in cameras)
            CameraAlertPickOptions.Add(new OptionItem
            {
                Label = c.Name,
                Value = c.Did,
                Meta = CameraPickMeta(c),
                Device = c,
            });
        OnPropertyChanged(nameof(HasCameraAlertPick));
        OnPropertyChanged(nameof(HasNoCameraAlertPick));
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
            () => CameraSwitchPool.Where(d => !IsDeletedDevice(d) && IsCameraAlertAllowed(d)).ToList(),
            () => IsLoggedIn && CameraEventAlerts,
            Log,
            OnCameraAlert,
            CameraAlertPollSeconds,
            () => AppSettingsStore.CameraAlertEventTypes);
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

        // 设置里开着提示音就先响一声，消息卡和画面小窗都照此
        if (CameraAlertSound) AlertSound.Play();

        // 设置里选了「画面小窗」：直接把这台的实时画面弹到右下角，不再另弹一张消息卡
        if (CameraAlertView == AppSettingsStore.CameraAlertViewWindow)
        {
            OpenAlertWindow(device, ev);
            return;
        }

        HotkeyToast.Show(
            $"{device.Name} · {ev.TypeText}",
            $"{ev.TimeText} 检测到{ev.TypeText}",
            HotkeyToastKind.Alert,
            HotkeyToastGlyph.Camera,
            () => OpenCloudReviewFromAlert(device, ev),
            AppSettingsStore.EffectiveCameraAlertDismissSecondsFor(device.IsBatteryCamera),
            thumb,
            bypassFullscreenPause: true);
    }

    /// <summary>
    /// 告警直接弹实时画面：一台一扇小窗，已经在开就只叫到前面、不重开。
    /// 抽屉里正播着这台就先让位，同一个摄像头只解一路。
    /// </summary>
    private void OpenAlertWindow(MijiaDevice device, CameraCloudEvent? ev)
    {
        // 事件上报后设备表可能已换代，按 did 取当前实例
        var d = CameraSwitchPool.FirstOrDefault(x => x.Did == device.Did) ?? device;
        if (!d.IsCamera) return;

        HookCameraWindowHost();
        if (DrawerDevice?.Did == d.Did && (IsCameraLive || IsCameraConnecting)) StopCameraLiveCore("");

        // 迷你窗只有画面这一层框：名字、时间与事件、查看详情都压在画面上；「查看详情」直接进这台的云回看并定位到该事件
        var body = ev is null
            ? $"{DateTime.Now:HH:mm:ss} 告警测试"
            : $"{ev.TimeText} 检测到{ev.TypeText}";
        var detail = ev is null ? null : (Action)(() => OpenCloudReviewFromAlert(d, ev));
        // 走消息卡的告警由 HotkeyToast.Show 自动记进消息中心；小窗这条路径不经过 toast，
        // 要在这里补一条，否则默认「视频小窗」下铃铛里永远看不到告警消息
        AlertInbox.Add($"{d.Name} · {(ev is null ? "有人" : ev.TypeText)}", body, HotkeyToastGlyph.Camera, detail);
        CameraPlayerHost.Open(this, d, alert: new CameraAlertNotice(d.Name, body, detail));
        Log(ev == null ? $"{d.Name}：告警弹实时画面迷你窗" : $"{d.Name}：{ev.TypeText} 告警弹实时画面迷你窗");
    }

    private void StopCameraEventWatch()
    {
        _cameraEventWatch?.Dispose();
        _cameraEventWatch = null;
    }

    /// <summary>
    /// 弹一条演示告警：让用户（和联调时）立刻看到真实告警长什么样。
    /// 有摄像头就点开那台，没有就只展示样式、点击不动作。
    /// </summary>
    public void ShowDemoCameraAlert()
    {
        // 按「告警摄像头」勾选口径挑一台：只勾了某几台时测试提醒就弹勾中的那台，
        // 不能拿设备表里排在最前面的摄像头（比如带镜头的家庭屏）凑数
        var cameras = CameraSwitchPool.Where(d => d.IsCamera && !IsDeletedDevice(d)).ToList();
        var cam = cameras.FirstOrDefault(IsCameraAlertAllowed);
        if (cam is null && cameras.Count > 0)
        {
            // 勾了「都不提醒」，或勾中的摄像头已经不在设备表里：测试提醒和真实告警同一口径，不弹
            Log("已没有勾选弹告警的摄像头，测试提醒未弹出");
            return;
        }

        // 测试提醒和真实告警走同一套：开着提示音就一并响一声
        if (CameraAlertSound) AlertSound.Play();

        // 选了画面小窗就按真实告警来：直接弹那台的小窗；一台摄像头都没有时退回消息卡
        if (CameraAlertView == AppSettingsStore.CameraAlertViewWindow && cam is not null)
        {
            OpenAlertWindow(cam, null);
            return;
        }

        var name = cam?.Name ?? "摄像头";
        HotkeyToast.Show(
            $"{name} · 有人",
            $"{DateTime.Now:HH:mm:ss} 检测到有人移动",
            HotkeyToastKind.Alert,
            HotkeyToastGlyph.Camera,
            cam is { } target ? () => OpenCloudReviewFromAlert(target, null) : null,
            AppSettingsStore.EffectiveCameraAlertDismissSecondsFor(cam?.IsBatteryCamera == true),
            bypassFullscreenPause: true);
        Log("已弹出摄像头告警示例提示");
    }

    /// <summary>
    /// 从告警提示跳到这段事件的云回看：打开统一回看窗的云模式，自动定位日期并播放对应事件。
    /// ev 为空（演示提示）时只打开云回看，不指定事件。
    /// </summary>
    private void OpenCloudReviewFromAlert(MijiaDevice device, CameraCloudEvent? ev)
    {
        // 事件上报后设备表可能已换代，按 did 取当前实例
        var d = CameraSwitchPool.FirstOrDefault(x => x.Did == device.Did) ?? device;
        if (!d.IsCamera) return;

        // 云回看读的是云端录像，不占本地 P2P 会话；但抽屉/桌面卡还在播这台实时流，
        // 一起播会抢解码资源，先让位再打开回看窗
        if (IsCameraLive || IsCameraConnecting) StopCameraLiveCore("");
        // 走统一播放器窗：它自带「实时 / 云回看 / SD 卡」三态，切回实时不用另开窗
        CameraPlayerHost.OpenReview(this, d, CameraReviewMode.Cloud, ev);
        Log(ev == null ? $"{d.Name}：从提醒打开云回看" : $"{d.Name}：从提醒跳到 {ev.LocalTime:HH:mm:ss} 的云回看");
    }
}
