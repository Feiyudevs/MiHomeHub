// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using System;
using System.ComponentModel;
using System.Threading.Tasks;
using MiHomeHub.Services;
using MiHomeHub.Services.Windows;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

public partial class DeviceDrawerView : UserControl
{
    private const double Slide = 430;
    private static readonly Easing Ease = new CubicEaseOut();

    /// <summary>当前绑定的主视图：用来听「换设备 / 打开详情」，把滚动条收回顶部。</summary>
    private MainViewModel? _vm;

    public DeviceDrawerView()
    {
        InitializeComponent();
    }

    // 毛玻璃主题：抽屉露面之前先抓一块它背后的屏幕画面，排版后切出抽屉那一块糊成底
    private ScreenFrost.Shot? _drawerFrostShot;

    private void GrabDrawerFrost()
    {
        _drawerFrostShot = null;
        if (!ThemeStore.Glass || !ScreenFrost.Available) return;
        if (TopLevel.GetTopLevel(this) is not { } top || top is not Visual topVisual) return;
        var scale = top.RenderScaling;
        var origin = topVisual.PointToScreen(new Point(0, 0));
        var size = top.ClientSize;
        _drawerFrostShot = ScreenFrost.Grab(new PixelRect(
            origin.X, origin.Y,
            (int)Math.Ceiling(Math.Max(1, size.Width) * scale),
            (int)Math.Ceiling(Math.Max(1, size.Height) * scale)));
    }

    private void QueueDrawerFrost(Border drawer, int tries = 0)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!ThemeStore.Glass || !drawer.IsVisible) return;
            if (drawer.Bounds.Width < 2 || drawer.Bounds.Height < 2)
            {
                if (tries < 4) QueueDrawerFrost(drawer, tries + 1);
                return;
            }
            if (_drawerFrostShot is null)
            {
                // 抓不到屏时退回不透明深底，别留一层透出正文的透明板
                drawer.Background = new SolidColorBrush(ScreenFrost.SolidFallback);
                return;
            }
            PixelPoint? origin = null;
            if (drawer.Parent is Visual parent)
                origin = parent.PointToScreen(new Point(drawer.Bounds.X, drawer.Bounds.Y));
            var brush = ScreenFrost.Slice(_drawerFrostShot, drawer, dim: 0.5,
                tint: Color.FromRgb(0x0E, 0x12, 0x1D), detail: 1, screenOrigin: origin);
            IBrush chosen = (IBrush?)brush ?? new SolidColorBrush(ScreenFrost.SolidFallback);
            drawer.Background = chosen;
        }, DispatcherPriority.Render);
    }

    private void OnThemeStoreChanged()
    {
        if (ThemeStore.Glass || DeviceDrawer is null) return;
        _drawerFrostShot = null;
        DeviceDrawer.ClearValue(Border.BackgroundProperty);
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ThemeStore.Changed -= OnThemeStoreChanged;
        ThemeStore.Changed += OnThemeStoreChanged;
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ThemeStore.Changed -= OnThemeStoreChanged;
    }

    public void Animate(bool open)
    {
        var drawer = DeviceDrawer;
        if (drawer?.RenderTransform is not TranslateTransform tx) return;

        var duration = TimeSpan.FromMilliseconds(open ? 300 : 230);

        // 抽屉从关到开：先抓屏再露面，等排版后把磨砂铺到抽屉上
        if (open && !drawer.IsVisible) GrabDrawerFrost();
        drawer.IsVisible = true;
        tx.X = open ? Slide : 0;
        if (open && ThemeStore.Glass) QueueDrawerFrost(drawer);

        var slideAnim = new Animation
        {
            Duration = duration,
            Easing = Ease,
            FillMode = FillMode.Forward
        };
        slideAnim.Children.Add(new KeyFrame
        {
            Cue = new Cue(1d),
            Setters = { new Setter(TranslateTransform.XProperty, open ? 0 : Slide) }
        });

        _ = slideAnim.RunAsync(drawer).ContinueWith(_ =>
            Dispatcher.UIThread.Post(() =>
            {
                tx.X = 0;
                if (!open)
                {
                    drawer.IsVisible = false;
                    // 收起后交还主题画刷，下次打开重新抓屏
                    _drawerFrostShot = null;
                    drawer.ClearValue(Border.BackgroundProperty);
                }
            }));
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm != null) _vm.PropertyChanged -= OnViewModelChanged;
        _vm = DataContext as MainViewModel;
        if (_vm != null) _vm.PropertyChanged += OnViewModelChanged;
    }

    /// <summary>
    /// 换一台设备（含灯组里点进单灯、返回灯组）或重新打开详情时，正文从顶部开始看：
    /// 上一台的滚动位置留在这里，新内容一出画面就停在半截。
    /// </summary>
    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.DrawerDevice) &&
            e.PropertyName != nameof(MainViewModel.IsDrawerOpen))
            return;
        if (_vm is { IsDrawerOpen: false }) return;

        // 排到下一次布局之后再收回：内容刚换，此时 Extent 还是旧的
        Dispatcher.UIThread.Post(() =>
        {
            if (DetailScroll != null) DetailScroll.Offset = new Vector(0, 0);
        }, DispatcherPriority.Background);
    }
}
