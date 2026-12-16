// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>
/// 桌面监控分区的内容：一张 16:9 实时画面 + 身份行（这块分区看的是哪台摄像头）。
/// 这块分区没有标题栏，画面外的留白（收起后是标题栏）可以拖动整块卡；画面本身只服务于放大后的平移，
/// 按在画面上不会再把分区挪走。菜单入口在身份行最右那枚 ⋯。
/// 身份行点开是换摄像头下拉（只有一台时进详情），放大键也进详情。
/// 取流跟着可视树走：挂上就开、卸掉（折叠 / 收起）就停，看不见的卡片不占解码线程。
/// </summary>
public partial class DesktopCameraPanel : UserControl
{
    public DesktopCameraPanel()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (DataContext is DesktopCameraVm vm) vm.AttachToTree();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (DataContext is DesktopCameraVm vm) vm.DetachFromTree();
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// 点身份行：有多台摄像头时开切换下拉；只有一台时没有可换的，仍然打开详情。
    /// 详情也可以走右侧的放大键。
    /// </summary>
    private void OnCameraPickClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not DesktopCameraVm vm) return;
        if (!vm.ShowCameraPicker)
        {
            vm.OpenPanelCommand.Execute(null);
            return;
        }
        if (sender is not Control anchor) return;
        DesktopHost.OpenCameraPicker(vm, ScreenRect(anchor));
    }

    /// <summary>
    /// 点放大键：和详情抽屉里那颗「放大」一样，给这台摄像头开一扇独立的实时画面窗
    /// （按设备去重，同一台已经开着就唤起它）。窗开起来后卡片自己让位，不停两张一样的画面。
    /// </summary>
    private void OnOpenClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not DesktopCameraVm { Camera: { } camera } vm) return;
        CameraPlayerHost.Open(vm.Main, camera);
    }

    // ===== 云台方向键：和详情页同一份 CameraPtzPad / CameraPtzInput =====

    private void OnStagePointerEntered(object? sender, PointerEventArgs e)
    {
        if (DataContext is DesktopCameraVm vm) vm.Ptz.Hover = true;
    }

    private void OnStagePointerExited(object? sender, PointerEventArgs e)
        => CameraPtzInput.Leave((DataContext as DesktopCameraVm)?.Ptz);

    private void OnPtzPressed(object? sender, PointerPressedEventArgs e)
        => CameraPtzInput.Press((DataContext as DesktopCameraVm)?.Ptz, sender as Border, e);

    private void OnPtzReleased(object? sender, PointerReleasedEventArgs e)
        => CameraPtzInput.Release((DataContext as DesktopCameraVm)?.Ptz, sender as Border, e);

    private void OnPtzCaptureLost(object? sender, RoutedEventArgs e)
        => CameraPtzInput.CaptureLost((DataContext as DesktopCameraVm)?.Ptz, sender as Border, e);

    /// <summary>没有标题栏的分区里，⋯ 是唯一的菜单入口（外观设置 / 关闭监控分区）。</summary>
    private void OnMoreClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not DesktopCameraVm vm || sender is not Control anchor) return;
        DesktopHost.OpenGroupMenu(vm, ScreenRect(anchor));
    }

    private static PixelRect ScreenRect(Control c)
    {
        var topLeft = c.PointToScreen(new Point(0, 0));
        var bottomRight = c.PointToScreen(new Point(c.Bounds.Width, c.Bounds.Height));
        return new PixelRect(
            topLeft.X,
            topLeft.Y,
            Math.Max(1, bottomRight.X - topLeft.X),
            Math.Max(1, bottomRight.Y - topLeft.Y));
    }
}
