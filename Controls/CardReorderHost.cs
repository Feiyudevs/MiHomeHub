// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.VisualTree;
using MiHomeHub.Models;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Controls;

/// <summary>
/// 给房间宫格挂上长按拖拽排序。
/// XAML 里在包住标题 + 宫格的那层 Grid 上写 <c>ctl:CardReorderHost.Enabled="True"</c>，
/// 下面要有 Name="DeviceItemsControl" 的设备列表和 Name="DeviceDropFrame" 的落点框
/// （框放在一个不吃命中的 Canvas 里，盖在宫格上面）。
/// 提交顺序走 MainViewModel.MoveDevice，按房间持久化，刷新 / 重启都保留。
/// </summary>
public sealed class CardReorderHost
{
    private CardReorderHost() { }

    public static readonly AttachedProperty<bool> EnabledProperty =
        AvaloniaProperty.RegisterAttached<CardReorderHost, Control, bool>("Enabled");

    public static void SetEnabled(Control value, bool enabled) => value.SetValue(EnabledProperty, enabled);

    public static bool GetEnabled(Control value) => value.GetValue(EnabledProperty);

    /// <summary>已经挂上的拖拽实例；模板重挂时按它释放旧处理器。</summary>
    private static readonly AttachedProperty<CardLongPressDrag?> DragProperty =
        AvaloniaProperty.RegisterAttached<CardReorderHost, Control, CardLongPressDrag?>("Drag");

    static CardReorderHost()
    {
        EnabledProperty.Changed.AddClassHandler<Control>(OnEnabledChanged);
    }

    private static void OnEnabledChanged(Control host, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.GetNewValue<bool>())
        {
            host.AttachedToVisualTree += OnAttached;
            host.DetachedFromVisualTree += OnDetached;
            if (host.GetVisualRoot() is not null) Start(host);
        }
        else
        {
            host.AttachedToVisualTree -= OnAttached;
            host.DetachedFromVisualTree -= OnDetached;
            Stop(host);
        }
    }

    private static void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Control host) Start(host);
    }

    private static void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Control host) Stop(host);
    }

    private static void Start(Control host)
    {
        if (host.GetValue(DragProperty) is not null) return;

        var items = host.GetVisualDescendants()
            .OfType<ItemsControl>()
            .FirstOrDefault(x => x.Name == "DeviceItemsControl");
        var frame = host.GetVisualDescendants()
            .OfType<Rectangle>()
            .FirstOrDefault(x => x.Name == "DeviceDropFrame");
        if (items is null || frame is null) return;

        var drag = new CardLongPressDrag(items, frame, (from, to) =>
        {
            if (items.DataContext is not DeviceGroup group) return;
            var vm = host.GetVisualAncestors()
                .Select(a => a.DataContext)
                .OfType<MainViewModel>()
                .FirstOrDefault();
            vm?.MoveDevice(group, from, to);
        });

        host.SetValue(DragProperty, drag);
    }

    private static void Stop(Control host)
    {
        if (host.GetValue(DragProperty) is not { } drag) return;
        drag.Detach();
        host.SetValue(DragProperty, null);
    }
}
