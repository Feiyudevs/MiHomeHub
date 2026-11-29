// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;

namespace MiHomeHub.Controls;

/// <summary>
/// 摄像头连接中的加载态（镜头双环 + 渐隐扫光弧 + 呼吸光晕 + 可换文案）。
/// 设备详情抽屉、独立播放窗、桌面摄像头卡片三处共用，改一处三处一起变。
/// </summary>
public partial class CameraLoadingView : UserControl
{
    public static readonly StyledProperty<string> LabelProperty =
        AvaloniaProperty.Register<CameraLoadingView, string>(nameof(Label), "正在连接摄像机…");

    public string Label
    {
        get => GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public CameraLoadingView()
    {
        InitializeComponent();
    }
}
