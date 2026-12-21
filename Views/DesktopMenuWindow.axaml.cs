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

/// <summary>
/// 分区「⋯」菜单：独立小窗。
/// 贴桌面的分区窗是 HWND_BOTTOM + NOACTIVATE，用 Flyout / Popup 会被压到普通窗口之下，
/// 所以这里按参考项目的做法开一个自己的顶层菜单窗（置顶 + 失焦即收）。
/// 位置规则：默认贴在按钮下方、右缘对齐按钮右缘；下方放不下才翻到上方。
/// </summary>
public partial class DesktopMenuWindow : Window
{
    /// <summary>按钮在屏幕上的矩形（物理像素）。</summary>
    private PixelRect _anchor;

    /// <summary>窗口四周留给投影 / 圆角的透明边（和 XAML 里外层那个 Border 的 Padding 一致，取菜单档 12）。</summary>
    private const double CardInset = 12;

    private DateTime _openedAt;

    /// <summary>尺寸变化引起的重新定位已排队，避免同一次布局连发多次。</summary>
    private bool _reanchorQueued;

    public DesktopMenuWindow()
    {
        InitializeComponent();
        Deactivated += OnDeactivated;
    }

    public DesktopZoneVm? Target { get; private set; }

    public void Bind(DesktopZoneVm vm, PixelRect anchor)
    {
        Target = vm;
        DataContext = vm;
        _anchor = anchor;

        // 先给个「按钮正下方」的粗略落点，避免窗口先在屏幕左上角闪一帧
        Position = new PixelPoint(anchor.X, anchor.Bottom);
    }

    /// <summary>
    /// 宿主分区窗是 NOACTIVATE，Show 之后系统可能立刻补一条 WA_INACTIVE（窗口还没真激活就失活），
    /// 直接关会把菜单刚开就吞掉 —— 开场 300ms 内的失活一律忽略。
    /// </summary>
    private void OnDeactivated(object? sender, EventArgs e)
    {
        var age = (DateTime.UtcNow - _openedAt).TotalMilliseconds;
        DesktopLog.Write($"[menu] Deactivated age={age:F0}ms");
        if (age < 300) return;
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

        // 落点规则（下方优先、放不下翻上方、右缘对齐按钮）与音量条、选音箱浮层完全一样，统一走 AnchorTo。
        // insetDip 把窗口那圈透明留白一起算进去：贴边对齐的是卡片，不是窗口
        PopupPlacement.AnchorTo(this, _anchor, insetDip: CardInset);
        Activate();
        var posed = ClientSize;

        // 抓屏磨砂：这一刻窗口还全透明、卡片停在收起态，抓到的就是它将要盖住的那块画面；
        // 卡片宽度随菜单项自适应、这里还量不到，先按预留范围抓，切图交给它等渲染帧布局。
        // 压深只给 0.26：底是模糊后的真实画面，压太狠就成了一块黑，反而看不出后面是什么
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
        if (DataContext is not DesktopZoneVm vm) return;
        if (sender is not Button { Tag: string tag }) return;

        switch (tag)
        {
            case "add":
                Close();
                if (vm is DesktopGroupVm g) g.AddDeviceCommand.Execute(null);
                break;
            case "rename":
                Close();
                vm.RenameCommand.Execute(null);
                break;
            case "addzone":
                Close();
                DesktopHost.CreateBlankGroup(vm);
                break;
            case "addcamera":
                Close();
                DesktopHost.CreateCameraZone(vm);
                break;
            case "hoverexpand":
                Close();
                vm.ToggleHoverExpandCommand.Execute(null);
                break;
            case "topmost":
                Close();
                vm.ToggleTopmostCommand.Execute(null);
                break;
            case "appearance":
                Close();
                vm.OpenAppearanceCommand.Execute(null);
                break;
            case "togglelock":
                Close();
                vm.ToggleLockCommand.Execute(null);
                break;
            case "bulklock":
                Close();
                vm.BulkLockCommand.Execute(null);
                break;
            case "resetsize":
                Close();
                DesktopHost.ResetZoneSize(vm);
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
            case "camopen":
                Close();
                if (vm is DesktopCameraVm { Camera: { } camera })
                    CameraPlayerHost.Open(vm.Main, camera);
                break;
            case "camtalk":
                Close();
                if (vm is DesktopCameraVm camTalk) camTalk.ToggleTalkCommand.Execute(null);
                break;
            case "camptz":
                Close();
                if (vm is DesktopCameraVm camPtz) camPtz.Ptz.ToggleCommand.Execute(null);
                break;
            case "camlens":
                Close();
                if (vm is DesktopCameraVm camLens) camLens.Lens.ToggleCommand.Execute(null);
                break;
            case "dissolve":
                vm.DissolveCommand.Execute(null);
                // 第一次点只是进入确认态（文案变了），菜单留着让用户再点一次；
                // 真正执行完（分区已收起 / 媒体分区已关闭）才关掉。
                if (!vm.IsAwaitingDangerConfirm) Close();
                break;
        }
    }
}
