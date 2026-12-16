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
/// 桌面媒体分区的内容：音响身份（点击换音箱）、播放状态、播放控制与音量入口。
/// 这块分区没有标题栏（整卡可拖），菜单入口就是右上角那枚 ⋯。
/// 贴桌面窗永远不激活，所以这里只有按钮与命令，没有需要键盘焦点的控件。
/// </summary>
public partial class DesktopMediaPanel : UserControl
{
    private bool _seekPointerInput;

    public DesktopMediaPanel()
    {
        InitializeComponent();

        // 进度条：整条透明的命中区接管拖动，滑杆只负责画。
        // 按住时条跟着指针走，但不跟本地播放计时往前滚；松手才按松手的位置提交一次 seek。
        SeekHit.AddHandler(PointerPressedEvent, (_, e) =>
        {
            var point = e.GetCurrentPoint(SeekHit);
            if (e.Pointer.Type != PointerType.Touch && !point.Properties.IsLeftButtonPressed) return;
            if (DataContext is not DesktopMediaVm vm || !vm.Track.HasProgress || !vm.Track.CanSeek) return;
            _seekPointerInput = true;
            vm.Main.BeginMediaSeek();
            DragSeekTo(e.GetPosition(SeekHit).X);
            e.Pointer.Capture(SeekHit);
            e.Handled = true;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        SeekHit.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (!_seekPointerInput) return;
            DragSeekTo(e.GetPosition(SeekHit).X);
            e.Handled = true;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        SeekHit.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (!_seekPointerInput) return;
            SubmitSeek(e.GetPosition(SeekHit).X);
            e.Pointer.Capture(null);
            e.Handled = true;
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        SeekHit.AddHandler(PointerCaptureLostEvent, (_, _) =>
        {
            if (!_seekPointerInput) return;
            _seekPointerInput = false;
            if (DataContext is DesktopMediaVm dvm) dvm.Main.CancelMediaSeek();
        }, RoutingStrategies.Direct, handledEventsToo: true);
        DetachedFromVisualTree += (_, _) =>
        {
            if (_seekPointerInput && DataContext is DesktopMediaVm dvm) dvm.Main.CancelMediaSeek();
            _seekPointerInput = false;
        };
    }

    /// <summary>播放队列图标：弹独立小窗展示当前队列，点条目切歌。</summary>
    private void OnQueueClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not DesktopMediaVm vm || sender is not Control anchor) return;
        if (!vm.Track.HasQueue) return;
        vm.OpenQueue(ScreenRect(anchor));
    }

    /// <summary>拖动时只预览曲目位置：条和时间跟着手指，但不跑自动计时。</summary>
    private void DragSeekTo(double x)
    {
        if (DataContext is not DesktopMediaVm vm || SeekHit.Bounds.Width <= 0 || vm.Track.DurationMs <= 0) return;
        var fraction = Math.Clamp(x / SeekHit.Bounds.Width, 0, 1);
        var target = (long)(fraction * vm.Track.DurationMs);
        vm.Main.PreviewMediaSeek(target);
    }

    private void SubmitSeek(double? pointerX = null)
    {
        if (DataContext is not DesktopMediaVm vm) return;
        _seekPointerInput = false;
        if (!vm.Track.HasProgress)
        {
            vm.Main.CancelMediaSeek();
            return;
        }

        var fraction = pointerX.HasValue && SeekHit.Bounds.Width > 0
            ? Math.Clamp(pointerX.Value / SeekHit.Bounds.Width, 0, 1)
            : SeekSlider.Value;
        var target = (long)(fraction * vm.Track.DurationMs);
        _ = vm.Main.SeekMediaAsync(target);
    }

    /// <summary>
    /// 音量 / 换音箱浮层：和分区菜单一样只能开独立小窗（Popup 会被压在普通窗口之下），
    /// 所以把按钮的屏幕矩形整个传过去，浮层才知道往哪贴、下方够不够放。
    /// </summary>
    private void OnVolumeClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not DesktopMediaVm vm || sender is not Control anchor) return;
        vm.OpenVolume(ScreenRect(anchor));
    }

    private void OnSpeakerClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not DesktopMediaVm vm || sender is not Control anchor) return;
        vm.OpenSpeakerPicker(ScreenRect(anchor));
    }

    /// <summary>
    /// 小爱同学：贴着这枚胶囊弹指令面板（与主界面标题栏那块同一份面板）。
    /// 贴桌面窗是 NOACTIVATE，输入框必须落在能激活的独立小窗里，这里只负责把落点矩形带过去。
    /// </summary>
    private void OnVoiceClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not DesktopMediaVm vm || sender is not Control anchor) return;
        vm.OpenVoice(ScreenRect(anchor));
    }

    /// <summary>媒体卡没有标题栏，⋯ 就是这块分区唯一的菜单入口（外观设置 / 关闭媒体分区）。</summary>
    private void OnMoreClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not DesktopZoneVm vm || sender is not Control anchor) return;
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
