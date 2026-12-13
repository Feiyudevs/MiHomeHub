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

    public void Animate(bool open)
    {
        var drawer = DeviceDrawer;
        if (drawer?.RenderTransform is not TranslateTransform tx) return;

        var duration = TimeSpan.FromMilliseconds(open ? 300 : 230);

        drawer.IsVisible = true;
        tx.X = open ? Slide : 0;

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
                if (!open) drawer.IsVisible = false;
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
