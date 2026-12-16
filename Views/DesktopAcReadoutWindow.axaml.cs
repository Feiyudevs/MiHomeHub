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
/// 桌面空调卡的「显示读数」浮层：独立顶层小窗，贴着读数区展开，勾一项就当场排进卡里。
/// 勾选写的是与首页设备卡同一份按类型保存的外显配置，两处永远一致。
/// </summary>
public partial class DesktopAcReadoutWindow : Window
{
    private PixelRect _anchor;
    private DateTime _openedAt;
    private DesktopAcVm? _target;

    /// <summary>这枚浮层是为哪个分区开的，宿主关闭 / 再次点读数区时据此配对。</summary>
    public DesktopAcVm? Target => _target;

    public DesktopAcReadoutWindow()
    {
        InitializeComponent();
        Deactivated += OnDeactivated;
    }

    public void Bind(DesktopAcVm vm, PixelRect anchor)
    {
        _target = vm;
        _anchor = anchor;
        DataContext = vm;
        vm.ReloadReadoutChoices();

        // 先给个「读数区正下方」的粗略落点，避免窗口先在屏幕左上角闪一帧
        Position = new PixelPoint(anchor.X, anchor.Bottom);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _openedAt = DateTime.UtcNow;

        // insetDip 12：窗口四周留着画投影的透明边（菜单档），贴边对齐的是面板而不是窗口
        PopupPlacement.AnchorTo(this, _anchor, rightAligned: false, insetDip: 12);
        Activate();

        // 抓屏磨砂：这一刻窗口还全透明、面板停在收起态，抓到的就是它将要盖住的那块画面
        WindowFrostBackdrop.Apply(this, Card, Width);

        // 首帧先画在「收起」状态，等渲染循环跑起来再加 .open，过渡才有起点
        Dispatcher.UIThread.Post(() => Card.Classes.Add("open"), DispatcherPriority.Render);
    }

    private void OnToggle(object? sender, RoutedEventArgs e)
    {
        if (_target == null || sender is not Button { DataContext: AcReadoutChoice choice }) return;
        _target.ToggleReadoutChoice(choice);
    }

    /// <summary>宿主分区窗是 NOACTIVATE，开场 300ms 内的失活一律忽略，否则刚弹出就被吞掉。</summary>
    private void OnDeactivated(object? sender, EventArgs e)
    {
        if ((DateTime.UtcNow - _openedAt).TotalMilliseconds < 300) return;
        Close();
    }
}
