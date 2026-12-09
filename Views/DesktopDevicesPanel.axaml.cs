// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using MiHomeHub.Controls;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>桌面设备分区的内容：设备宫格 + 场景宫格 + 空态。样式与主窗口那张设备卡同源，只在这里覆盖成玻璃底。</summary>
public partial class DesktopDevicesPanel : UserControl
{
    public DesktopDevicesPanel()
    {
        InitializeComponent();

        // 两块宫格的拖拽排序由 CardDragSort 统一接管（XAML 里各自标了 Zone / Family），
        // 提交回分区 VM：设备只在设备面里换位，场景只在场景面里换位。

        // 宫格的单卡最小宽度写在 XAML 的 ItemsPanelTemplate 里（MinItemWidth="200"）：
        // 这里不能再按尺寸档去改写 —— 宫格面板随折叠重建，改写时机时有时无，
        // 会让同一块分区「收起再展开」前后排成不同列数。
        AttachedToVisualTree += (_, _) => ApplyAccentSelection();
        DetachedFromVisualTree += (_, _) => AccentStore.Changed -= ApplyAccentSelection;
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
}