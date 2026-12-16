// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using MiHomeHub.Services;
using MiHomeHub.Services.Windows;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>
/// 桌面媒体分区的「小爱同学」面板：音箱胶囊右边那枚入口唤出，内容与主界面标题栏浮层是同一份
/// <see cref="VoicePanelView"/>，只是外面套一扇能激活的小窗。
/// <para>
/// 为什么不能直接嵌在分区卡里：贴桌面的分区窗是 NOACTIVATE（按设计永远抢不到前台），
/// 里面的输入框收不到键盘输入；和改名、选音箱一样，要打字就得开独立小窗。
/// </para>
/// 观感上跟着桌面那档浮层走：卡片是抓屏磨砂的墨色玻璃（<see cref="WindowFrostBackdrop"/>），
/// 面板自己那层实底让给卡片，里面的音箱下拉也换成组件那套玻璃菜单。
/// 交互：贴着入口胶囊向下展开，点窗口外面、按 Esc 或点面板右上角关闭即收。
/// </summary>
public partial class DesktopVoiceWindow : Window
{
    private PixelRect _anchor;
    private DateTime _openedAt;
    private DesktopMediaVm? _target;

    /// <summary>这枚浮层属于哪块分区：宿主关闭分区、再次点入口时据此配对。</summary>
    public DesktopMediaVm? Target => _target;

    public DesktopVoiceWindow()
    {
        InitializeComponent();
        Panel.CloseRequested += (_, _) => Close();
        Deactivated += OnDeactivated;
        // 输入框里的 Esc 已经被面板自己标成 Handled 了（那里只改主界面浮层的开关），
        // 这里走隧道先一步收掉窗口，才不会按了 Esc 什么也不发生
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
    }

    public void Bind(DesktopMediaVm vm, PixelRect anchor)
    {
        _target = vm;
        _anchor = anchor;
        DataContext = vm.Main;

        // 下拉走桌面组件那档玻璃菜单（白透明行 + 自己的抓屏磨砂弹层），
        // 不再用主界面那档深色下拉 —— 压在这块磨砂玻璃上会像浮出第二块黑板
        Panel.UseGlassPicker();

        // 先给个「按钮正下方」的粗略落点，避免窗口先在屏幕左上角闪一帧
        Position = new PixelPoint(anchor.X, anchor.Bottom);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _openedAt = DateTime.UtcNow;

        // 入口在卡片偏左，面板从胶囊左缘向右展开；右边放不下时 PopupPlacement 会自己翻边并夹进工作区
        PopupPlacement.AnchorTo(this, _anchor, rightAligned: false, insetDip: 12);
        Activate();

        // 抓屏磨砂：这一刻窗口还全透明、卡片停在收起态，抓到的就是它将要盖住的那块画面；
        // 面板高度随回话提示变，预留得宽松些，切图与铺底交给它等渲染帧布局
        WindowFrostBackdrop.Apply(this, Card, Width, 360, dim: 0.34, tint: Color.FromRgb(0x0F, 0x14, 0x22));

        // 首帧先画在「收起」状态，等渲染循环跑起来再加 .open，过渡才有起点
        Dispatcher.UIThread.Post(() => Card.Classes.Add("open"), DispatcherPriority.Render);

        // 点开就能直接说话：光标落进输入框
        Panel.FocusInputOnOpen();
    }

    /// <summary>
    /// 宿主分区窗是 NOACTIVATE，Show 之后系统可能立刻补一条 WA_INACTIVE；
    /// 开场 300ms 内的失活一律忽略，否则浮层刚出来就被吞掉。
    /// </summary>
    private void OnDeactivated(object? sender, EventArgs e)
    {
        if ((DateTime.UtcNow - _openedAt).TotalMilliseconds < 300) return;
        Close();
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Close();
    }
}