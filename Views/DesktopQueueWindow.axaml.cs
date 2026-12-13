// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.Views;

/// <summary>
/// 播放队列浮层：主界面与桌面媒体共用。贴桌面窗上的 Popup 会被压到普通窗口之下，
/// 所以统一开独立顶层小窗；底色与菜单同档，靠 WindowFrostBackdrop 抓屏磨砂。
/// </summary>
public partial class DesktopQueueWindow : Window
{
    private PixelRect _anchor;
    private DateTime _openedAt;
    private MainViewModel? _main;

    /// <summary>这枚浮层属于哪块分区；主界面传 null，桌面分区传对应 VM，宿主关闭时据此配对收掉。</summary>
    public object? Target { get; private set; }

    public DesktopQueueWindow()
    {
        InitializeComponent();
        Deactivated += OnDeactivated;
    }

    public void Bind(MediaTrackInfo track, MainViewModel main, PixelRect anchor, object? target = null)
    {
        Target = target;
        _main = main;
        _anchor = anchor;
        DataContext = track;
        // 先摆在按钮左上角，OnOpened 拿到真实高度后再精确贴到按钮左侧
        Position = new PixelPoint(anchor.X, anchor.Y);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _openedAt = DateTime.UtcNow;
        // 队列是竖着长的一条，贴在图标左边、顶边对齐图标 —— 挂到图标下方会整张盖住媒体卡
        PopupPlacement.BesideLeft(this, _anchor, insetDip: 16);
        Activate();

        // 队列最长按 34 首、列表区封顶 300：预留 400 足够抓到整块背景，
        // 卡片真实尺寸出来后再从这张抓图里切，和菜单 / 音量浮层同一条路径
        WindowFrostBackdrop.Apply(this, Card, Width, 400, dim: 0.26,
            tint: Color.FromRgb(0x18, 0x22, 0x38));

        Dispatcher.UIThread.Post(() => Card.Classes.Add("open"), DispatcherPriority.Render);
    }

    private async void OnPick(object? sender, RoutedEventArgs e)
    {
        if (_main is null || sender is not Button button) return;
        var index = button.Tag switch
        {
            int i => i,
            _ => Convert.ToInt32(button.Tag)
        };
        var item = DataContext is MediaTrackInfo track
            ? track.Queue.FirstOrDefault(q => q.Index == index)
            : null;
        if (item is null) return;
        Close();
        await _main.PlayMediaQueueItemAsync(item);
    }

    /// <summary>桌面宿主窗是 NOACTIVATE，Show 后系统可能立刻补一条 WA_INACTIVE；开场 300ms 内忽略。</summary>
    private void OnDeactivated(object? sender, EventArgs e)
    {
        if ((DateTime.UtcNow - _openedAt).TotalMilliseconds < 300) return;
        Close();
    }
}
