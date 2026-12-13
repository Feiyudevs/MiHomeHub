// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using MiHomeHub.Services;
using MiHomeHub.Services.MacOS;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>
/// 云回看的独立窗：左边按天列事件，右边播云端片段。
/// 一台摄像头一扇，按 did 去重；关掉窗口后由宿主回收帧和解码线程。
/// </summary>
public partial class CameraCloudWindow : Window
{
    private const string MaxData = "M0,0 L10,0 L10,10 L0,10 Z";
    private const string RestoreData = "M0,3 L7,3 L7,10 L0,10 Z M3,3 L3,0 L10,0 L10,7 L7,7";
    private bool _seekPointer;

    public CameraCloudWindow()
    {
        InitializeComponent();
        MacWindowCaption.Apply(MacLights, WinCaptionGroup, WinCaptionDivider);
        PropertyChanged += (_, e) =>
        {
            if (e.Property != WindowStateProperty) return;
            UpdateMaxGlyph();
        };

        SeekHit.AddHandler(PointerPressedEvent, OnSeekPressed, RoutingStrategies.Bubble, handledEventsToo: true);
        SeekHit.AddHandler(PointerMovedEvent, OnSeekMoved, RoutingStrategies.Bubble, handledEventsToo: true);
        SeekHit.AddHandler(PointerReleasedEvent, OnSeekReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        SeekHit.AddHandler(PointerCaptureLostEvent, OnSeekCaptureLost, RoutingStrategies.Bubble, handledEventsToo: true);
    }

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

        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void UpdateMaxGlyph()
    {
        var maximized = WindowState == WindowState.Maximized;
        // 最大化铺满工作区时最外圈那 1px 自绘描边要收掉，否则屏幕边上会多一条线
        if (WinFrame is not null) WinFrame.IsVisible = !maximized;
        if (MaxGlyph is not null)
        {
            MaxGlyph.Data = Avalonia.Media.Geometry.Parse(maximized ? RestoreData : MaxData);
        }
    }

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

    private void OnSeekPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not CameraCloudVm vm) return;
        if (!e.GetCurrentPoint(SeekHit).Properties.IsLeftButtonPressed) return;
        _seekPointer = true;
        e.Pointer.Capture(SeekHit);
        vm.BeginSeek();
        PreviewSeek(e.GetPosition(SeekHit).X);
    }

    private void OnSeekMoved(object? sender, PointerEventArgs e)
    {
        if (!_seekPointer) return;
        PreviewSeek(e.GetPosition(SeekHit).X);
    }

    private void OnSeekReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_seekPointer) return;
        _seekPointer = false;
        e.Pointer.Capture(null);
        if (DataContext is CameraCloudVm vm) vm.Seek(FractionFromX(e.GetPosition(SeekHit).X));
    }

    private void OnSeekCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _seekPointer = false;

    private void PreviewSeek(double x)
    {
        if (DataContext is not CameraCloudVm) return;
        SeekBar.Value = FractionFromX(x);
    }

    private double FractionFromX(double x) =>
        SeekHit.Bounds.Width <= 0 ? 0 : Math.Clamp(x / SeekHit.Bounds.Width, 0, 1);

    private void OnMacCloseClick(object? sender, RoutedEventArgs e) => Close();

    private void OnMacMinClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMacZoomClick(object? sender, RoutedEventArgs e) => ToggleMaximize();
}
