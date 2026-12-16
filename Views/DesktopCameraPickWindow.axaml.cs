// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.Views;

/// <summary>
/// 桌面监控卡的换摄像头浮层：独立顶层小窗，贴着身份行下方展开，失焦即收。
/// 换的是这一块卡自己看哪台；画面会先停下，不自动接着播新设备。
/// </summary>
public partial class DesktopCameraPickWindow : Window
{
    private PixelRect _anchor;
    private DateTime _openedAt;
    private DesktopCameraVm? _target;

    /// <summary>这枚浮层是为哪块监控卡开的，宿主关闭 / 再次点身份行时据此配对。</summary>
    public DesktopCameraVm? Target => _target;

    public DesktopCameraPickWindow()
    {
        InitializeComponent();
        Deactivated += OnDeactivated;
    }

    public void Bind(DesktopCameraVm vm, PixelRect anchor)
    {
        _target = vm;
        _anchor = anchor;
        DataContext = vm;
        vm.ReloadCameraPicks();

        // 先给个「身份行正下方」的粗略落点，避免窗口先在屏幕左上角闪一帧
        Position = new PixelPoint(anchor.X, anchor.Bottom);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _openedAt = DateTime.UtcNow;

        // insetDip 12：窗口四周留着画投影的透明边（菜单档），贴边对齐的是面板而不是窗口
        PopupPlacement.AnchorTo(this, _anchor, rightAligned: false, insetDip: 12);
        Activate();

        // 抓屏磨砂：这一刻窗口还全透明、面板停在收起态，抓到的就是它将要盖住的那块画面；
        // 窗口高度自适应、这里还量不到，切图与铺底交给它等渲染帧布局
        WindowFrostBackdrop.Apply(this, Card, Width);

        // 首帧先画在「收起」状态，等渲染循环跑起来再加 .open，过渡才有起点
        Dispatcher.UIThread.Post(() => Card.Classes.Add("open"), DispatcherPriority.Render);
    }

    private void OnPick(object? sender, RoutedEventArgs e)
    {
        if (_target == null || sender is not Button { Tag: string did }) return;
        _target.PickCamera(did);
        Close();
    }

    /// <summary>宿主分区窗是 NOACTIVATE，开场 300ms 内的失活一律忽略，否则刚弹出就被吞掉。</summary>
    private void OnDeactivated(object? sender, EventArgs e)
    {
        if ((DateTime.UtcNow - _openedAt).TotalMilliseconds < 300) return;
        Close();
    }
}
