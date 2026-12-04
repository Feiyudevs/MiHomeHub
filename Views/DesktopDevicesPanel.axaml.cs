// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using MiHomeHub.Controls;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>桌面设备分区的内容：设备宫格 + 场景宫格 + 空态。样式与主窗口那张设备卡同源，只在这里覆盖成玻璃底。</summary>
public partial class DesktopDevicesPanel : UserControl
{
    private readonly CardReorderDrag _deviceDrag;
    private readonly CardReorderDrag _sceneDrag;

    public DesktopDevicesPanel()
    {
        InitializeComponent();

        // 两块宫格各自一套拖拽排序：只在同一面里换顺序，设备不会拖进场景那面
        _deviceDrag = new CardReorderDrag(DeviceItems, DeviceDropBar, DeviceDropFrame, MoveDevice);
        _sceneDrag = new CardReorderDrag(SceneItems, SceneDropBar, SceneDropFrame, MoveScene);

        // 宫格卡宽跟随当前宽度档（400 / 336）：模板里写死 240 会跟统一宽度脱节
        ApplyCardWidth();
        AttachedToVisualTree += (_, _) =>
        {
            ApplyCardWidth();
            ApplyAccentSelection();
        };
        DetachedFromVisualTree += (_, _) => AccentStore.Changed -= ApplyAccentSelection;
        Loaded += (_, _) => ApplyCardWidth();
    }

    /// <summary>
    /// 分区里的右键菜单恒浅色，选中底要走浅色主题那一档的主色。
    /// 主色可在设置里随时改，所以在这里按当前主色重算，换色时跟着刷新。
    /// </summary>
    private void ApplyAccentSelection()
    {
        AccentStore.Changed -= ApplyAccentSelection;
        AccentStore.Changed += ApplyAccentSelection;

        Set("SelBgBrush", "SelBgBrush");
        Set("SelBgHoverBrush", "SelBgHoverBrush");
        Set("SelBgPressBrush", "SelBgPressBrush");

        void Set(string localKey, string accentKey)
        {
            if (AccentStore.Find(accentKey, ThemeVariant.Light) is IBrush brush)
                Resources[localKey] = brush;
        }
    }

    /// <summary>
    /// 把两张宫格的单卡最小宽度设成当前档的大卡宽。模板默认是 220，
    /// 不覆盖的话窄档分区（336）会被排成 2 列、每张卡只剩 160 宽。
    /// </summary>
    private void ApplyCardWidth()
    {
        var width = DesktopCardSize.BigWidth;
        foreach (var items in new[] { DeviceItems, SceneItems })
        {
            if (items.ItemsPanelRoot is AdaptiveGridPanel grid && Math.Abs(grid.MinItemWidth - width) > 0.5)
                grid.MinItemWidth = width;
        }
    }

    private void MoveDevice(int from, int to)
    {
        if (DataContext is DesktopGroupVm vm) vm.MoveDevice(from, to);
    }

    private void MoveScene(int from, int to)
    {
        if (DataContext is DesktopGroupVm vm) vm.MoveScene(from, to);
    }
}
