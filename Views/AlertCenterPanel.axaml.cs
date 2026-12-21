// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using MiHomeHub.Services;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.Views;

/// <summary>消息中心列表：标题栏铃铛浮层与托盘悬停弹窗共用同一份界面。</summary>
public partial class AlertCenterPanel : UserControl
{
    private ScreenFrost.Shot? _shot;

    public AlertCenterPanel()
    {
        InitializeComponent();
    }

    /// <summary>卡片本体（托盘悬停窗拿它铺抓屏磨砂底）。</summary>
    internal Border CardSurface => Card;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        PropertyChanged += OnPanelPropertyChanged;
        ThemeStore.Changed += OnThemeChanged;
        if (IsVisible) OnOpened();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        PropertyChanged -= OnPanelPropertyChanged;
        ThemeStore.Changed -= OnThemeChanged;
        ClearFrost();
    }

    private void OnPanelPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != IsVisibleProperty) return;
        if (IsVisible) OnOpened();
        else ClearFrost();
    }

    private void OnThemeChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!ThemeStore.Glass || !IsVisible) ClearFrost();
            else if (GlassBrushScope.IsMainGlassHost(this) && _shot is null) OnOpened();
        });
    }

    /// <summary>主窗毛玻璃下的标题栏消息浮层：露面之前先抓一块背后的画面，排版后切出自己那一片糊成底。</summary>
    private void OnOpened()
    {
        if (!ThemeStore.Glass || !GlassBrushScope.IsMainGlassHost(this))
        {
            ClearFrost();
            return;
        }
        _shot = GrabBackdrop();
        QueueSlice();
    }

    private ScreenFrost.Shot? GrabBackdrop()
    {
        if (!ScreenFrost.Available) return null;
        if (TopLevel.GetTopLevel(this) is not { } top || top is not Visual topVisual) return null;
        var scale = top.RenderScaling;
        var origin = topVisual.PointToScreen(new Point(0, 0));
        var size = top.ClientSize;
        return ScreenFrost.Grab(new PixelRect(
            origin.X, origin.Y,
            (int)Math.Ceiling(Math.Max(1, size.Width) * scale),
            (int)Math.Ceiling(Math.Max(1, size.Height) * scale)));
    }

    private void QueueSlice(int tries = 0)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsVisible || !ThemeStore.Glass || !GlassBrushScope.IsMainGlassHost(this)) return;
            if (Card.Bounds.Width < 2 || Card.Bounds.Height < 2)
            {
                if (tries < 4) QueueSlice(tries + 1);
                return;
            }
            if (_shot is null)
            {
                // 抓不到屏时退回不透明深底，别留一层透出正文的透明板
                Card.Background = new SolidColorBrush(ScreenFrost.SolidFallback);
                return;
            }
            var brush = ScreenFrost.Slice(_shot, Card, dim: 0.5, tint: Color.FromRgb(0x0E, 0x12, 0x1D));
            Card.Background = (IBrush?)brush ?? new SolidColorBrush(ScreenFrost.SolidFallback);
        }, DispatcherPriority.Render);
    }

    private void ClearFrost()
    {
        _shot = null;
        Card.ClearValue(Border.BackgroundProperty);
    }
}