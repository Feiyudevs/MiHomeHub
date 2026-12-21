// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MiHomeHub.Controls;
using MiHomeHub.Services;
using MiHomeHub.Services.MacOS;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>
/// 监控大屏窗：只负责窗口本身（顶栏、拖动、最大化、macOS 红绿灯），
/// 每一路画面与静音 / 停止都在 <see cref="ViewModels.CameraWallVm"/> 的格子里。
/// 一台电脑只开一扇，入口在首页「监控」统计卡；关掉窗口时宿主会把这几十路流一起收掉。
/// </summary>
public partial class CameraWallWindow : SurfaceWindow
{
    private const string MaxData = "M0,0 L10,0 L10,10 L0,10 Z";
    private const string RestoreData = "M0,3 L7,3 L7,10 L0,10 Z M3,3 L3,0 L10,0 L10,7 L7,7";

    private CameraWallVm? _vm;
    private ReorderListDrag<CameraWallLayoutItemVm>? _layoutDrag;
    private Flyout? _tileMenuFlyout;

    // 铺满工作区前的普通态落点 / 尺寸：最大化与还原都按这一份写回
    private PixelPoint _normalPosition;
    private Size _normalSize;
    private bool _hasNormalBounds;

    public CameraWallWindow()
    {
        InitializeComponent();
        FollowGlassTheme();
        // 顶栏之外，画面格以外的空白处按住也能拖窗（格里的画面只负责放大后的平移，按钮自己处理）
        WindowDragSurface.Attach(this);
        // mac 上系统红绿灯被 NoChrome 一起藏了，这里亮出自绘那一组并藏掉右上角三键
        MacWindowCaption.Apply(MacLights, WinCaptionGroup, WinCaptionDivider);
        PropertyChanged += (_, e) =>
        {
            if (e.Property != WindowStateProperty) return;
            UpdateMaxGlyph();
        };
    }

    protected override void OnClosed(EventArgs e)
    {
        // 带着「铺满工作区」的几何关窗，下次打开会按最大化尺寸居中：先收掉再关
        if (IsSurfaceMaximized)
        {
            SetSurfaceMaximized(false);
            if (_hasNormalBounds)
            {
                Position = _normalPosition;
                Width = _normalSize.Width;
                Height = _normalSize.Height;
            }
        }
        base.OnClosed(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        var vm = DataContext as CameraWallVm;
        if (vm == _vm) return;

        _vm = vm;
        // 「布局」弹窗里的逐路拖动排序：只认行左侧的抓手，行里的开关照常点
        _layoutDrag = vm is null
            ? null
            : new ReorderListDrag<CameraWallLayoutItemVm>(WallLayoutList, vm.LayoutItems, vm.CommitLayout);
    }

    /// <summary>
    /// 摆出来（或已经开着时叫到前面）。大屏比单路窗大，先按当前屏工作区收一档再居中，
    /// 小屏 / 放大显示下不会顶出屏幕。
    /// </summary>
    public void ShowCentered()
    {
        if (!IsVisible)
        {
            var (width, height) = PopupPlacement.FitToWorkArea(this, Width, Height);
            Width = width;
            Height = height;
            PopupPlacement.CenterOnScreen(this, width, height);
            Show();
            return;
        }

        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void UpdateMaxGlyph()
    {
        var maximized = IsSurfaceMaximized;
        if (MaxGlyph is not null)
        {
            MaxGlyph.Data = Avalonia.Media.Geometry.Parse(maximized ? RestoreData : MaxData);
        }
    }

    /// <summary>双击某一格放大：先让这一格停下，再开这台摄像头的独立窗；格子里自己的按钮不触发。</summary>
    private void OnTileDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not CameraWallVm vm) return;
        if (sender is not Control control || control.DataContext is not CameraWallTileVm tile) return;
        if (IsWithinButton(e.Source)) return;
        vm.OpenTile(tile);
    }

    /// <summary>格子上的双摄图标弹层开了：记住当前这枚，菜单项点完统一收起。</summary>
    private void OnTileMenuOpened(object? sender, EventArgs e)
    {
        if (sender is Button { Flyout: Flyout flyout }) _tileMenuFlyout = flyout;
    }

    private void OnTileMenuClosed(object? sender, EventArgs e)
    {
        if (sender is Button { Flyout: Flyout flyout } && ReferenceEquals(_tileMenuFlyout, flyout))
            _tileMenuFlyout = null;
    }

    private void OnTileMenuItemClick(object? sender, RoutedEventArgs e)
        => Dispatcher.UIThread.Post(() => _tileMenuFlyout?.Hide());

    /// <summary>格子右下角的放大图标：单击直接放大。</summary>
    private void OnTileExpandClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not CameraWallVm vm) return;
        if (sender is not Control control || control.DataContext is not CameraWallTileVm tile) return;
        vm.OpenTile(tile);
    }

    // ===== 云台方向键：和播放窗、桌面卡共用 CameraPtzPad / CameraPtzInput =====

    /// <summary>鼠标停进某一格：这一格的方向盘浮出来（开没开云台由格子自己的 Ptz.Enabled 决定）。</summary>
    private void OnTilePointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is Control { DataContext: CameraWallTileVm tile }) tile.Ptz.Hover = true;
    }

    /// <summary>鼠标离开这一格：收起方向盘，正在转的也补一条停。</summary>
    private void OnTilePointerExited(object? sender, PointerEventArgs e)
    {
        if (sender is Control { DataContext: CameraWallTileVm tile }) CameraPtzInput.Leave(tile.Ptz);
    }

    private void OnPtzPressed(object? sender, PointerPressedEventArgs e)
        => CameraPtzInput.Press(GetTilePtz(sender), sender as Border, e);

    private void OnPtzReleased(object? sender, PointerReleasedEventArgs e)
        => CameraPtzInput.Release(GetTilePtz(sender), sender as Border, e);

    private void OnPtzCaptureLost(object? sender, RoutedEventArgs e)
        => CameraPtzInput.CaptureLost(GetTilePtz(sender), sender as Border, e);

    /// <summary>方向键在格子的模板里，DataContext 就是那一格的视图模型。</summary>
    private static CameraPtzPad? GetTilePtz(object? sender)
        => (sender as Control)?.DataContext is CameraWallTileVm tile ? tile.Ptz : null;

    private static bool IsWithinButton(object? source)
    {
        var current = source as Visual;
        while (current != null)
        {
            if (current is Button) return true;
            current = current.GetVisualParent();
        }
        return false;
    }

    /// <summary>顶栏双击铺满 / 还原；按住拖动由整窗的 WindowDragSurface 负责。</summary>
    private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
    {
        if (IsSurfaceMaximized) RestoreFromWorkArea();
        else MaximizeToWorkArea();
        UpdateMaxGlyph();
    }

    /// <summary>
    /// 铺满当前屏工作区。系统最大化对外壳窗不能用：透明留白 + 缩放边换算会让卡片贴不到工作区边，
    /// 边上会露出一圈桌面。这里和主窗一样自己算几何，一次写完位置与尺寸。
    /// </summary>
    private void MaximizeToWorkArea()
    {
        var screen = Screens.ScreenFromWindow(this)
                     ?? Screens.ScreenFromPoint(Position)
                     ?? Screens.Primary;
        if (screen is null) return;

        var work = screen.WorkingArea;
        // 工作区为空（显示器热插拔的瞬态）时不能往下走：会把窗口塌成 0×0，之后每弹一次还会越涨越大
        if (work.Width <= 0 || work.Height <= 0) return;

        // 普通态的落点 / 尺寸只在这里记一次，还原时原样写回
        if (!IsSurfaceMaximized && Width > 0 && Height > 0)
        {
            _normalPosition = Position;
            _normalSize = new Size(Width, Height);
            _hasNormalBounds = true;
        }

        var scaling = screen.Scaling <= 0 ? 1 : screen.Scaling;
        // 先把系统外框压干净，再算边界：否则 Width 会按「客户区 + frame」换算，外层溢出工作区
        ApplyWindowChromeNow();
        SetSurfaceMaximized(true);
        SetSurfaceBounds(work);
        Position = work.Position;
        Width = WindowSizeLimits.ClampWidth(work.Width / scaling, MinWidth);
        Height = WindowSizeLimits.ClampHeight(work.Height / scaling, MinHeight);
    }

    /// <summary>还原：先缩回普通边界，再放回四周留白（顺序反了卡片会被工作区裁一圈）。</summary>
    private void RestoreFromWorkArea()
    {
        ApplyWindowChromeNow();
        if (_hasNormalBounds)
        {
            // 落点所在的屏决定换算比例；macOS 的落位单位是逻辑点（Scaling 恒为 1）
            var scale = Screens.ScreenFromPoint(_normalPosition)?.Scaling
                        ?? (OperatingSystem.IsMacOS() ? 1 : RenderScaling);
            if (scale <= 0) scale = 1;
            var width = WindowSizeLimits.ClampWidth(_normalSize.Width, MinWidth);
            var height = WindowSizeLimits.ClampHeight(_normalSize.Height, MinHeight);
            SetSurfaceBounds(new PixelRect(_normalPosition, new PixelSize(
                (int)Math.Round(width * scale),
                (int)Math.Round(height * scale))));
            Position = _normalPosition;
            Width = width;
            Height = height;
        }
        SetSurfaceMaximized(false);
    }

    private void OnMinimize(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnToggleMaximize(object? sender, RoutedEventArgs e) => ToggleMaximize();

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    // ---------- macOS 红绿灯（自绘，和主窗 / 单路播放窗同一套 MacLight 样式） ----------
    private void OnMacCloseClick(object? sender, RoutedEventArgs e) => Close();

    private void OnMacMinClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMacZoomClick(object? sender, RoutedEventArgs e) => ToggleMaximize();
}
