// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.Views;

/// <summary>
/// 桌面媒体分区的音量浮层：独立顶层小窗（贴桌面窗上的 Popup 会被压到普通窗口之下）。
/// 滑杆直接绑这台音箱的 SpeakerVolume，改动交给主视图模型那条 600ms 节流提交，
/// 与抽屉里的音量滑杆是同一条下发路径，不会漂出第二套音量逻辑。
/// </summary>
public partial class DesktopVolumeWindow : Window
{
    private PixelRect _anchor;
    private DateTime _openedAt;
    private MijiaDevice? _device;
    private MainViewModel? _main;

    /// <summary>滑杆初值回填（绑定生效那一帧）不能算用户改动，所以事件在布局完成之后才挂。</summary>
    private bool _armed;

    /// <summary>双击读数胶囊后的就地输入态。</summary>
    private bool _volEditing;

    /// <summary>这枚浮层是为哪个分区开的，宿主关闭时据此配对收掉。</summary>
    public DesktopMediaVm? Target { get; private set; }

    public DesktopVolumeWindow()
    {
        InitializeComponent();
        Deactivated += OnDeactivated;
    }

    public void Bind(DesktopMediaVm vm, PixelRect anchor)
    {
        Target = vm;
        _main = vm.Main;
        _device = vm.Speaker;
        _anchor = anchor;
        DataContext = _device;

        // 先给个「按钮正下方」的粗略落点，避免窗口先在屏幕左上角闪一帧
        Position = new PixelPoint(anchor.X, anchor.Bottom);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _openedAt = DateTime.UtcNow;

        // insetDip 12：窗口那圈透明边只用来放投影（菜单档），贴边对齐的是卡片
        PopupPlacement.AnchorTo(this, _anchor, insetDip: 12);
        Activate();

        // 抓屏磨砂：这一刻窗口还全透明、面板停在收起态，抓到的就是它将要盖住的画面；
        // 面板只有一行读数加一条滑杆，预留 180 高足够，切图与铺底交给它等渲染帧布局
        WindowFrostBackdrop.Apply(this, Card, Width, 180, dim: 0.26, tint: Color.FromRgb(0x18, 0x22, 0x38));

        // 首帧先画在「收起」状态，等渲染循环跑起来再加 .open，过渡才有起点
        Dispatcher.UIThread.Post(() => Card.Classes.Add("open"), DispatcherPriority.Render);

        if (_device != null && _main != null)
        {
            VolSlider.PropertyChanged += OnSliderChanged;
            _armed = true;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_armed) VolSlider.PropertyChanged -= OnSliderChanged;
        _armed = false;
        base.OnClosed(e);
    }

    private void OnSliderChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (!_armed || e.Property != Slider.ValueProperty) return;
        if (_device != null && _main != null) _main.ScheduleSpeakerVolumeCommit(_device);
    }

    /// <summary>双击音量读数：就地换成输入框，回车 / 失焦提交到节流下发。</summary>
    private void OnVolPillPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_volEditing || e.ClickCount != 2) return;
        if (sender is not Visual v || !e.GetCurrentPoint(v).Properties.IsLeftButtonPressed) return;
        if (_device is not { IsOnline: true } d || d.SpeakerVolumeSiid <= 0) return;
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
        if (_device == null || _main == null || _device.SpeakerVolume == value) return;
        _device.SpeakerVolume = value;
        _main.ScheduleSpeakerVolumeCommit(_device);
    }

    private void CancelVolEdit()
    {
        if (!_volEditing) return;
        _volEditing = false;
        VolInputBox.IsVisible = false;
        VolReadText.IsVisible = true;
    }

    /// <summary>
    /// 宿主分区窗是 NOACTIVATE，Show 之后系统可能立刻补一条 WA_INACTIVE ——
    /// 开场 300ms 内的失活一律忽略，否则浮层刚出来就被吞掉。
    /// </summary>
    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (_volEditing) CommitVolEdit();
        if ((DateTime.UtcNow - _openedAt).TotalMilliseconds < 300) return;
        Close();
    }
}
