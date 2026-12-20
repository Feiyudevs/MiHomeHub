// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.Views;

/// <summary>数据卡右键菜单：切换大小 / 外观设置 / 关闭（保留位置） / 移除（删配置）。</summary>
public partial class CardMenuWindow : Window
{
    private PixelRect _anchor;
    private DateTime _openedAt;

    /// <summary>尺寸变化引起的重新定位已排队，避免同一次布局连发多次。</summary>
    private bool _reanchorQueued;

    /// <summary>窗口四周留给投影 / 圆角的透明边（和 XAML 里外层那个 Border 的 Padding 一致，取菜单档 12）。</summary>
    private const double CardInset = 12;

    public CardMenuWindow()
    {
        InitializeComponent();
        Deactivated += OnDeactivated;
    }

    public DataCardVm? Target { get; private set; }

    public void Bind(DataCardVm vm, PixelRect anchor)
    {
        Target = vm;
        DataContext = vm;
        _anchor = anchor;
        Position = new PixelPoint(anchor.X, anchor.Y);
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        if ((DateTime.UtcNow - _openedAt).TotalMilliseconds < 300) return;
        Close();
    }

    /// <summary>
    /// 菜单收起时把「一键智能排序」的确认态撤掉：点了第一下又没点第二下就关掉菜单，
    /// 下次打开还得是静息文案，红字的确认态不能留到下一轮。
    /// </summary>
    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        Target?.ResetSortConfirm();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _openedAt = DateTime.UtcNow;
        PopupPlacement.AnchorTo(this, _anchor, insetDip: CardInset);
        Activate();
        var posed = ClientSize;

        // 抓屏磨砂：这一刻窗口还全透明、卡片停在收起态，抓到的就是它将要盖住的那块画面；
        // 卡片宽度随菜单项自适应、这里还量不到，先按预留范围抓，切图交给它等渲染帧布局。
        // 压深只给 0.26：底是模糊后的真实画面，压太狠就成了一块黑（与分区菜单同一档）
        WindowFrostBackdrop.Apply(this, Card, 360, dim: 0.26, tint: Color.FromRgb(0x18, 0x22, 0x38));

        // 首帧先画在「收起」状态，等渲染循环跑起来再加 .open，过渡才有起点；
        // 同一帧再核一次尺寸：菜单项是绑在数据上的，开窗时可能还有几项没显形，窗口随后被撑高会把卡片顶出落点
        Dispatcher.UIThread.Post(() =>
        {
            var size = ClientSize;
            if (Math.Abs(size.Width - posed.Width) > 0.5 || Math.Abs(size.Height - posed.Height) > 0.5)
                PopupPlacement.AnchorTo(this, _anchor, insetDip: CardInset);
            Card.Classes.Add("open");
        }, DispatcherPriority.Render);
    }

    /// <summary>
    /// 菜单项文案切到二次确认时会把卡片撑宽；等布局稳定后重新贴回触发按钮，
    /// 否则窗口只往右长，卡片右缘会离开按钮、被屏幕边缘吃掉。
    /// </summary>
    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (_openedAt == default || !IsVisible || _reanchorQueued) return;
        if ((DateTime.UtcNow - _openedAt).TotalMilliseconds < 300) return;

        _reanchorQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _reanchorQueued = false;
            if (IsVisible) PopupPlacement.AnchorTo(this, _anchor, insetDip: CardInset);
        }, DispatcherPriority.Render);
    }

    private void OnItemClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not DataCardVm vm || sender is not Button { Tag: string tag }) return;

        switch (tag)
        {
            case "city":
                // 独立小窗弹出城市选择（不碰主界面），落点参考这张卡的位置；选完两边一起换
                Close();
                DesktopHost.OpenWeatherCity(_anchor);
                break;
            case "size":
                Close();
                DesktopHost.SetDataCardSize(vm, vm.IsFull);
                break;
            case "resetsize":
                Close();
                DesktopHost.ResetDataCardSize(vm);
                break;
            case "resetall":
                Close();
                DesktopHost.ResetAllSizes();
                break;
            case "smartsort":
                vm.SmartSortCommand.Execute(null);
                // 第一次点只是进入确认态（文案变成「确认重排布局？」），菜单留着让用户再点一次；
                // 真正重排后才关掉。
                if (!vm.IsAwaitingSmartSortConfirm) Close();
                break;
            case "appearance":
                Close();
                DesktopHost.OpenAppearance();
                break;
            case "togglelock":
                Close();
                vm.ToggleLockCommand.Execute(null);
                break;
            case "bulklock":
                Close();
                vm.BulkLockCommand.Execute(null);
                break;
            case "close":
                Close();
                DesktopHost.CloseDataCard(vm);
                break;
            case "remove":
                // 移除是不可逆的删配置：菜单里点一次就执行（用户已经在右键菜单里明确选了这项）
                Close();
                DesktopHost.RemoveDataCard(vm);
                break;
        }
    }
}
