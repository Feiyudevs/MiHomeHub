// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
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
    private DesktopCameraVm? _densityVm;

    public DesktopCameraPanel()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateRowDensity();
        DataContextChanged += (_, _) => BindDensityVm(DataContext as DesktopCameraVm);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (DataContext is DesktopCameraVm vm) vm.AttachToTree();
        BindDensityVm(DataContext as DesktopCameraVm);
        UpdateRowDensity();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        BindDensityVm(null);
        if (DataContext is DesktopCameraVm vm) vm.DetachFromTree();
        base.OnDetachedFromVisualTree(e);
    }

    private void BindDensityVm(DesktopCameraVm? vm)
    {
        if (ReferenceEquals(_densityVm, vm)) return;
        if (_densityVm != null) _densityVm.PropertyChanged -= OnDensityPropertyChanged;
        _densityVm = vm;
        if (_densityVm != null) _densityVm.PropertyChanged += OnDensityPropertyChanged;
        UpdateRowDensity();
    }

    private void OnDensityPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DesktopCameraVm.CameraName)
            or nameof(DesktopCameraVm.CameraRoom)
            or nameof(DesktopCameraVm.CameraMeta)
            or nameof(DesktopCameraVm.ShowCameraPicker)
            or nameof(DesktopCameraVm.TalkSupported)
            or nameof(DesktopCameraVm.CanTogglePtz)
            or nameof(DesktopCameraVm.ShowLensToggle))
        {
            // 名称和按钮能力随设备加载变化，等这一轮布局落定再量
            Dispatcher.UIThread.Post(UpdateRowDensity, DispatcherPriority.Background);
        }
    }

    /// <summary>
    /// 身份行够宽时把对讲 / 云台 / 双镜头留在卡片上；挤不下才收进分区菜单（菜单里一直有）。
    /// 判定按身份胶囊的自然宽度 + 这一行所有按钮的实际宽度来算，宽度拉回后自动恢复。
    /// </summary>
    private void UpdateRowDensity()
    {
        if (_densityVm is not { } vm) return;

        var width = Bounds.Width;
        if (width <= 1) width = Math.Max(0, vm.Width - 24);
        if (width <= 1) return;

        var nameW = MeasureText(vm.CameraName, 12.5, FontWeight.SemiBold);
        var metaW = MeasureText(vm.CameraMeta, 10, FontWeight.Normal);
        var roomW = string.IsNullOrWhiteSpace(vm.CameraRoom)
            ? 0
            : MeasureText(vm.CameraRoom, 10, FontWeight.Normal) + 10 + 7;
        // 胶囊自然宽度：左右内距 18 + 房间标 + 名称 + 状态（绿点 5 + 间距 5 + 文字）+ 切换箭头；上限同 XAML MaxWidth 220
        var pillNeed = 18 + roomW + nameW + 7 + 5 + 5 + metaW + (vm.ShowCameraPicker ? 5 + 11 : 0);
        pillNeed = Math.Min(220, pillNeed);

        // 常驻 4 枚（播放 / 声音 / 放大 / 菜单）+ 按设备能力出现的 3 枚（对讲 / 云台 / 双镜头）
        var capabilityCount = (vm.TalkSupported ? 1 : 0) + (vm.CanTogglePtz ? 1 : 0) + (vm.ShowLensToggle ? 1 : 0);
        var compact = false;
        if (capabilityCount > 0)
        {
            const double gap = 5;
            const double button = 24;
            var buttons = 4 + capabilityCount;
            var fullNeed = pillNeed + gap + buttons * button + (buttons - 1) * gap;
            compact = width < fullNeed + 4;
        }

        if (vm.CompactRow != compact) vm.CompactRow = compact;
    }

    private static double MeasureText(string? text, double fontSize, FontWeight weight)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var formatted = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default, FontStyle.Normal, weight), fontSize, Brushes.White);
        return formatted.Width;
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

    /// <summary>空态里钉住的摄像头找不到：无论候选几台都直接开换摄像头浮层。</summary>
    private void OnChangeCameraClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not DesktopCameraVm vm || sender is not Control anchor) return;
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
