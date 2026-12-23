// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using MiHomeHub.Models;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>
/// 设备详情正文（电源/开关/音量/耗材/窗帘/灯光/空调/高级设置/设备信息）。
/// 右侧抽屉与桌面分区的控制弹窗共用这一个组件，避免两份内容各自漂移。
/// 数据挂在 MainViewModel 的 DrawerDevice 上，命令也是主视图模型那一套。
/// 数值步进与手输都在 ctl:NumberStepper 里，这一层不再单独接管指针和焦点。
/// </summary>
public partial class DeviceDetailView : UserControl
{
    /// <summary>用户刚解绑过的按键：下一次点「标注为灯」不再自动猜，直接打开设备选择窗。</summary>
    private readonly HashSet<string> _autoBindSkipped = new(StringComparer.Ordinal);

    public DeviceDetailView()
    {
        InitializeComponent();
    }

    /// <summary>移除设备：先弹强确认弹窗，勾选「我已知晓」并确认后才真的从列表里移除。</summary>
    private async void OnRemoveDeviceClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || vm.DrawerDevice is not { } device) return;
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (await ConfirmDeleteWindow.AskAsync(owner, vm.BuildRemoveDeviceConfirm(device)))
            vm.RemoveDeviceConfirmed(device);
    }

    /// <summary>窗帘动画时长气泡：开合状态同步给主 VM，点外面时先收气泡、再关详情。</summary>
    private void OnCurtainPopoverOpened(object? sender, EventArgs e)
        => (DataContext as MainViewModel)?.SetDrawerPopoverOpen(true);

    private void OnCurtainPopoverClosed(object? sender, EventArgs e)
        => (DataContext as MainViewModel)?.SetDrawerPopoverOpen(false);

    private static string ChannelKey(SwitchChannelState channel) =>
        $"{channel.Device?.TargetDid}:{channel.Siid}";

    /// <summary>双击画面直接放大：正在播才响应，没播时双击不替用户开流。</summary>
    private void OnCameraStageDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || !vm.IsCameraLive) return;
        vm.OpenCameraPlayerWindowCommand.Execute(null);
    }

    /// <summary>灯具按键旁的铅笔：改名并选这一路的房间；父卡、按键墙和独立卡片共用。</summary>
    private async void OnChannelRenameClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SwitchChannelState channel }) return;
        await OpenChannelEditor(channel);
    }

    /// <summary>行首图标同样是入口：点图标和点铅笔打开同一个弹窗，顺手能换这一路的图。</summary>
    private async void OnChannelIconTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control { DataContext: SwitchChannelState channel }) return;
        await OpenChannelEditor(channel);
    }

    /// <summary>打开这一路的编辑窗：名称、房间、图标三项都只写本机。</summary>
    private async Task OpenChannelEditor(SwitchChannelState channel)
    {
        if (DataContext is not MainViewModel vm) return;
        if (TopLevel.GetTopLevel(this) is not Window owner) return;

        var dialog = new ChannelRenameWindow();
        dialog.Bind(channel.DisplayName, vm.GetChannelRoomName(channel),
            vm.GetChannelRoomOptions(channel), channel.ChannelIconKey,
            (name, room) => vm.SaveChannelInfo(channel, name, room));
        await dialog.ShowDialog(owner);
    }

    /// <summary>无线按键标注为灯：先在单击自动化里找控制目标，再找同房间唯一一盏灯；多了让用户手选。</summary>
    private async void OnBindChannelLightClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (sender is not Button { DataContext: SwitchChannelState channel }) return;
        if (TopLevel.GetTopLevel(this) is not Window owner) return;

        var auto = vm.FindKeyClickBindTargets(channel);
        if (!channel.IsBound && !_autoBindSkipped.Contains(ChannelKey(channel)))
        {
            // 这一键的单击自动化里控制的那盏灯最可靠：只有一个灯组就直接绑它（灯组才是米家里
            // 「一盏灯」的写法），没有灯组时只有一盏单灯也认；其余情况弹窗让用户手选
            var lamps = auto.Where(d => d.IsLightLike).ToList();
            var groups = lamps.Where(d => d.IsGroup).ToList();
            var autoLamp = groups.Count == 1 ? groups[0]
                : groups.Count == 0 && lamps.Count == 1 ? lamps[0] : null;
            if (autoLamp is not null)
            {
                vm.BindChannelLight(channel, autoLamp);
                return;
            }
        }

        var candidates = vm.ChannelBindCandidates(channel).ToList();
        if (auto.Count > 0)
        {
            var seen = auto.Select(d => d.Did).ToHashSet(StringComparer.Ordinal);
            candidates = auto.Concat(candidates.Where(d => !seen.Contains(d.Did))).ToList();
        }

        var picker = new TargetPickerWindow();
        picker.ConfigureSingleDevice(candidates, channel.BoundDid,
            "没有可标注的灯具", "标注为灯后，这一路按那台设备的状态显示；它本身是灯时不会重复计数");
        picker.FitTo(owner);
        await picker.ShowDialog(owner);
        if (picker.SelectedDevice is { } device)
            vm.BindChannelLight(channel, device);
    }

    /// <summary>解除无线按键的灯具标注，恢复成「只发单击」的按键卡。</summary>
    private void OnUnbindChannelLightClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm && sender is Button { DataContext: SwitchChannelState channel })
        {
            // 刚解绑说明用户想换一台：下次点绑定直接开选择窗，别又自动猜回原来那台
            _autoBindSkipped.Add(ChannelKey(channel));
            vm.BindChannelLight(channel, null);
        }
    }

    // ===== 云台方向键：指针在哪一格、按下去转哪边，实现在 CameraPtzInput（三个宿主共用）=====

    private void OnCameraStagePointerEntered(object? sender, PointerEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.Ptz.Hover = true;
    }

    private void OnCameraStagePointerExited(object? sender, PointerEventArgs e)
    {
        CameraPtzInput.Leave((DataContext as MainViewModel)?.Ptz);
        GetZoom()?.StopRepeat();
    }

    private void OnPtzPressed(object? sender, PointerPressedEventArgs e)
        => CameraPtzInput.Press((DataContext as MainViewModel)?.Ptz, sender as Border, e);

    private void OnPtzReleased(object? sender, PointerReleasedEventArgs e)
        => CameraPtzInput.Release((DataContext as MainViewModel)?.Ptz, sender as Border, e);

    private void OnPtzCaptureLost(object? sender, RoutedEventArgs e)
        => CameraPtzInput.CaptureLost((DataContext as MainViewModel)?.Ptz, sender as Border, e);

    // ===== 物理变焦键：和云台键同一套「按住连发、松开即停」 =====

    private void OnZoomPressed(object? sender, PointerPressedEventArgs e)
    {
        var pad = GetZoom();
        if (pad == null || sender is not Border key) return;
        if (!e.GetCurrentPoint(key).Properties.IsLeftButtonPressed) return;

        key.Classes.Add("PtzOn");
        pad.Start(key.Tag as string == "in");
        e.Pointer.Capture(key);
        e.Handled = true;
    }

    private void OnZoomReleased(object? sender, PointerReleasedEventArgs e)
    {
        var pad = GetZoom();
        if (pad == null || sender is not Border key) return;
        key.Classes.Remove("PtzOn");
        pad.StopRepeat();
        e.Handled = true;
    }

    private void OnZoomCaptureLost(object? sender, RoutedEventArgs e)
    {
        if (sender is not Border key) return;
        key.Classes.Remove("PtzOn");
        GetZoom()?.StopRepeat();
    }

    private CameraZoomPad? GetZoom() => (DataContext as MainViewModel)?.Zoom;
}
