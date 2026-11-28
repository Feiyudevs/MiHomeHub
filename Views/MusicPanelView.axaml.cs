// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>
/// 音箱播放控制浮层：由标题栏音乐胶囊唤出。
/// 可见性由动画驱动（打开淡入轻落 / 关闭收起后隐藏），与语音浮层同一套开合手感。
/// </summary>
public partial class MusicPanelView : UserControl
{
    private MainViewModel? Vm => DataContext as MainViewModel;
    private bool _volumePointerInput;
    private bool _volumeKeyInput;
    private bool _volumeWheelInput;
    private bool _seekPointerInput;

    public MusicPanelView()
    {
        InitializeComponent();
        // 只提交真实输入期间的变化；按需重建或服务端回填不能被误当成音量操作。
        VolSlider.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(VolSlider).Properties.IsLeftButtonPressed) _volumePointerInput = true;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        VolSlider.AddHandler(PointerReleasedEvent, (_, _) => _volumePointerInput = false,
            RoutingStrategies.Bubble, handledEventsToo: true);
        VolSlider.AddHandler(PointerCaptureLostEvent, (_, _) => _volumePointerInput = false,
            RoutingStrategies.Direct, handledEventsToo: true);
        VolSlider.AddHandler(Thumb.DragCompletedEvent, (_, _) => _volumePointerInput = false,
            RoutingStrategies.Bubble, handledEventsToo: true);
        VolSlider.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown)
                _volumeKeyInput = true;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        VolSlider.AddHandler(KeyUpEvent, (_, _) => _volumeKeyInput = false,
            RoutingStrategies.Bubble, handledEventsToo: true);
        VolSlider.AddHandler(PointerWheelChangedEvent, (_, _) =>
        {
            _volumeWheelInput = true;
            Dispatcher.UIThread.Post(() => _volumeWheelInput = false);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        VolSlider.LostFocus += (_, _) => _volumeKeyInput = false;
        DetachedFromVisualTree += (_, _) =>
        {
            _volumePointerInput = _volumeKeyInput = _volumeWheelInput = false;
            if (_seekPointerInput)
            {
                Vm?.CancelMediaSeek();
            }
            _seekPointerInput = false;
        };
        VolSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property == Slider.ValueProperty
                && (_volumePointerInput || _volumeKeyInput || _volumeWheelInput)
                && Vm?.MediaSpeaker is { } d)
                Vm.ScheduleSpeakerVolumeCommit(d);
        };

        // 进度条：整条透明的命中区接管拖动，滑杆只负责画。
        // 按住时条跟着指针走，但不跟本地播放计时往前滚；松手才按松手的位置提交一次 seek。
        SeekHit.AddHandler(PointerPressedEvent, (_, e) =>
        {
            var point = e.GetCurrentPoint(SeekHit);
            if (e.Pointer.Type != PointerType.Touch && !point.Properties.IsLeftButtonPressed) return;
            var vm = Vm;
            if (vm is null || !vm.MediaTrack.HasProgress || !vm.MediaTrack.CanSeek) return;
            _seekPointerInput = true;
            vm.BeginMediaSeek();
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
            // 拖到一半窗口失焦、指针捕获被系统收走：不提交，把预览的位置退回真实进度。
            if (!_seekPointerInput) return;
            _seekPointerInput = false;
            Vm?.CancelMediaSeek();
        }, RoutingStrategies.Direct, handledEventsToo: true);
    }

    /// <summary>右下角列表图标：弹独立队列小窗（与桌面同一类抓屏磨砂，卡内 Popup 做不到真模糊）。</summary>
    private void OnQueueClick(object? sender, RoutedEventArgs e)
    {
        var vm = Vm;
        if (vm is null || !vm.MediaTrack.HasQueue || sender is not Control anchor) return;
        DesktopHost.OpenQueueWindow(vm.MediaTrack, vm, ScreenRect(anchor), null);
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

    /// <summary>拖动时只预览曲目位置：条和时间跟着手指，但不跑自动计时。</summary>
    private void DragSeekTo(double x)
    {
        var vm = Vm;
        if (vm is null || SeekHit.Bounds.Width <= 0 || vm.MediaTrack.DurationMs <= 0) return;
        var fraction = Math.Clamp(x / SeekHit.Bounds.Width, 0, 1);
        var target = (long)(fraction * vm.MediaTrack.DurationMs);
        vm.PreviewMediaSeek(target);
    }

    private void SubmitSeek(double? pointerX = null)
    {
        var vm = Vm;
        if (vm is null)
            return;
        _seekPointerInput = false;
        if (!vm.MediaTrack.HasProgress)
        {
            vm.CancelMediaSeek();
            return;
        }

        var fraction = pointerX.HasValue && SeekHit.Bounds.Width > 0
            ? Math.Clamp(pointerX.Value / SeekHit.Bounds.Width, 0, 1)
            : SeekSlider.Value;
        var target = (long)(fraction * vm.MediaTrack.DurationMs);
        _ = vm.SeekMediaAsync(target);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        // 若初始就是打开状态则直接落位（无动画）
        if (Vm is { IsMusicOpen: true })
        {
            MusicPanel.IsVisible = true;
            MusicPanel.Opacity = 1;
        }
    }

    /// <summary>
    /// 左沿对齐唤出按钮：由 MainWindow 传入按钮左沿在浮层坐标系中的位置（已夹在窗口内）。
    /// </summary>
    public void AlignToButton(double left)
    {
        MusicPanel.Margin = new Thickness(left, 2, 0, 0);
    }

    /// <summary>卡片本体宽度（宿主 UserControl 是整窗宽，夹取必须用卡片宽）。</summary>
    public double CardWidth => MusicPanel.Bounds.Width > 0 ? MusicPanel.Bounds.Width : 344;

    public void Animate(bool open)
    {
        if (!open) DesktopHost.CloseQueueWindowFor(null);
        OverlayReveal.Run(MusicPanel, open, () => Vm?.IsMusicOpen == true);
    }
}
