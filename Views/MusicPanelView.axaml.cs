// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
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
    private bool _volEditing;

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
            _volEditing = false;
            VolInputBox.IsVisible = false;
            VolReadText.IsVisible = true;
            VolPopup.IsOpen = false;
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

        // 音量浮层贴在胶囊正下方；点击面板里胶囊与浮层以外的地方就收起，
        // 不靠 Popup 的 LightDismiss（那层透明层会把胶囊自己的点击一起吃掉，再点一下就关不掉/开不回来）。
        VolPopup.PlacementTarget = VolBtn;
        MusicPanel.AddHandler(PointerPressedEvent, OnPanelPressed, RoutingStrategies.Tunnel,
            handledEventsToo: true);
    }

    /// <summary>音量胶囊：点一下在下方弹出滑杆卡，再点一下收起。</summary>
    private void OnVolumeClick(object? sender, RoutedEventArgs e)
        => VolPopup.IsOpen = !VolPopup.IsOpen;

    /// <summary>双击音量读数：就地换成输入框，回车 / 失焦提交到节流下发。</summary>
    private void OnVolPillPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_volEditing || e.ClickCount != 2) return;
        if (sender is not Visual v || !e.GetCurrentPoint(v).Properties.IsLeftButtonPressed) return;
        if (Vm?.MediaSpeaker is not { IsOnline: true } d || !Vm.MediaHasVolume) return;
        _volEditing = true;
        VolInputBox.Text = d.SpeakerVolume.ToString();
        VolReadText.IsVisible = false;
        VolInputBox.IsVisible = true;
        VolInputBox.Focus();
        VolInputBox.CaretIndex = VolInputBox.Text.Length;
        e.Handled = true;
    }

    private void OnVolInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitVolEdit();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CancelVolEdit();
            e.Handled = true;
        }
    }

    private void OnVolInputLostFocus(object? sender, RoutedEventArgs e) => CommitVolEdit();

    private void CommitVolEdit()
    {
        if (!_volEditing) return;
        _volEditing = false;
        var text = VolInputBox.Text?.Trim().TrimEnd('%');
        VolInputBox.IsVisible = false;
        VolReadText.IsVisible = true;
        if (!int.TryParse(text, out var value)) return;
        value = Math.Clamp(value, 0, 100);
        if (Vm?.MediaSpeaker is not { } d || d.SpeakerVolume == value) return;
        d.SpeakerVolume = value;
        Vm.ScheduleSpeakerVolumeCommit(d);
    }

    private void CancelVolEdit()
    {
        if (!_volEditing) return;
        _volEditing = false;
        VolInputBox.IsVisible = false;
        VolReadText.IsVisible = true;
    }

    /// <summary>面板里按到胶囊/浮层以外的地方（含点播放键）时收起音量卡。</summary>
    private void OnPanelPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!VolPopup.IsOpen) return;
        if (e.Source is Visual src && IsWithin(src, VolBtn)) return;
        if (HitTestVolumePopup(this, e.GetPosition(this))) return;
        VolPopup.IsOpen = false;
    }

    /// <summary>
    /// 这一下点击是不是落在音量浮层上。浮层会挂进独立的浮层宿主，
    /// 那时它的视觉父链已经不通到本控件，只能按屏幕矩形判——绕视觉树判断会把
    /// 拖滑条的那一下当成「点了外面」，浮层刚拖就没了。
    /// </summary>
    public bool HitTestVolumePopup(Visual relativeTo, Point point)
    {
        if (!VolPopup.IsOpen || VolPopup.Child is not Control child) return false;
        if (child.Bounds.Width <= 0 || child.Bounds.Height <= 0) return false;
        var p = relativeTo.PointToScreen(point);
        var topLeft = child.PointToScreen(new Point(0, 0));
        var bottomRight = child.PointToScreen(new Point(child.Bounds.Width, child.Bounds.Height));
        return p.X >= topLeft.X && p.X <= bottomRight.X
            && p.Y >= topLeft.Y && p.Y <= bottomRight.Y;
    }

    private static bool IsWithin(Visual src, Visual? container)
    {
        if (container == null) return false;
        for (Visual? v = src; v != null; v = v.GetVisualParent())
            if (v == container) return true;
        return false;
    }

    /// <summary>窗口失活（点到别的软件上）也收起，避免音量卡孤零零挂在桌面上。</summary>
    private Window? _hostWindow;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _hostWindow = TopLevel.GetTopLevel(this) as Window;
        if (_hostWindow is not null) _hostWindow.Deactivated += OnHostDeactivated;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_hostWindow is not null) _hostWindow.Deactivated -= OnHostDeactivated;
        _hostWindow = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnHostDeactivated(object? sender, EventArgs e)
    {
        // 浮层里的输入框拿到键盘焦点时，主窗可能被记一次失活，正在输入就不要收掉
        if (_volEditing) return;
        VolPopup.IsOpen = false;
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
        if (!open)
        {
            VolPopup.IsOpen = false;
            DesktopHost.CloseQueueWindowFor(null);
        }
        OverlayReveal.Run(MusicPanel, open, () => Vm?.IsMusicOpen == true);
    }
}
