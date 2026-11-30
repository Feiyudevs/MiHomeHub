// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using MiHomeHub.Services;
using MiHomeHub.Services.MacOS;

namespace MiHomeHub.Views;

/// <summary>
/// 看画面的独立窗：只负责摆放和窗上那几颗键，帧与解码都在它自己的
/// <see cref="ViewModels.CameraPlayerVm"/> 里。一台摄像头一扇，可以同时开好几扇，
/// 关掉详情或桌面卡都不会把这扇窗带走。
/// </summary>
public partial class CameraPlayerWindow : Window
{
    private const string MaxData = "M0,0 L10,0 L10,10 L0,10 Z";
    private const string RestoreData = "M0,3 L7,3 L7,10 L0,10 Z M3,3 L3,0 L10,0 L10,7 L7,7";

    public CameraPlayerWindow()
    {
        InitializeComponent();
        // mac 上系统红绿灯被 NoChrome 一起藏了，这里亮出自绘那一组并藏掉右上角三键；
        // Windows 保持原排布（红绿灯隐藏、右上角三键照常）。
        MacWindowCaption.Apply(MacLights, WinCaptionGroup, WinCaptionDivider);
        // 系统标题栏去掉了，最大化后仍要贴满工作区，并把按钮图标换成「还原」
        PropertyChanged += (_, e) =>
        {
            if (e.Property != WindowStateProperty) return;
            UpdateMaxGlyph();
        };
    }

    /// <summary>
    /// 摆出来（或在已经开着的时候叫到前面）。
    /// <paramref name="cascadeDip"/>：多开的窗往后错开一点，免得几扇正好叠死在同一处。
    /// </summary>
    public void ShowCentered(double cascadeDip = 0)
    {
        if (!IsVisible)
        {
            PopupPlacement.CenterOnScreen(this, Width, Height);
            if (cascadeDip > 0)
            {
                var scale = RenderScaling > 0 ? RenderScaling : 1;
                var shift = (int)Math.Round(cascadeDip * scale);
                Position = new PixelPoint(Position.X + shift, Position.Y + shift);
            }
            Show();
            return;
        }

        // 最小化过的窗在 Avalonia 里 IsVisible 仍是 true：点「放大」要把它从任务栏叫回来
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void UpdateMaxGlyph()
    {
        var maximized = WindowState == WindowState.Maximized;
        if (MaxGlyph is not null)
        {
            MaxGlyph.Data = Avalonia.Media.Geometry.Parse(maximized ? RestoreData : MaxData);
        }
    }

    /// <summary>顶栏空白处按下就能拽着窗口走（按钮自己会吃掉点击，不会误拖）。</summary>
    private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        BeginMoveDrag(e);
    }

    private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        UpdateMaxGlyph();
    }

    private void OnMinimize(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnToggleMaximize(object? sender, RoutedEventArgs e) => ToggleMaximize();

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    // ---------- macOS 红绿灯（自绘，和主窗同一套 MacLight 样式） ----------
    // 播放窗的红点就是「关掉这一扇窗」：画面、声音都跟着这一路走，Close 由宿主回收。
    private void OnMacCloseClick(object? sender, RoutedEventArgs e) => Close();

    private void OnMacMinClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    // 绿点沿用窗口自己的最大化 / 还原；mac 上 Avalonia 的 Maximized 就是铺满工作区。
    private void OnMacZoomClick(object? sender, RoutedEventArgs e) => ToggleMaximize();
    // ===== 云台方向键：和详情抽屉同一份 CameraPtzPad =====

    private void OnStagePointerEntered(object? sender, PointerEventArgs e)
    {
        if (DataContext is ViewModels.CameraPlayerVm vm) vm.Ptz.Hover = true;
    }

    private void OnStagePointerExited(object? sender, PointerEventArgs e)
        => CameraPtzInput.Leave(GetPtz());

    private void OnPtzPressed(object? sender, PointerPressedEventArgs e)
        => CameraPtzInput.Press(GetPtz(), sender as Border, e);

    private void OnPtzReleased(object? sender, PointerReleasedEventArgs e)
        => CameraPtzInput.Release(GetPtz(), sender as Border, e);

    private void OnPtzCaptureLost(object? sender, RoutedEventArgs e)
        => CameraPtzInput.CaptureLost(GetPtz(), sender as Border, e);

    private ViewModels.CameraPtzPad? GetPtz()
        => (DataContext as ViewModels.CameraPlayerVm)?.Ptz;
}
