// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;

namespace MiHomeHub.Services.MacOS;

/// <summary>
/// 播放窗的窗口键按平台二选一：macOS 上亮出自己画的一组红绿灯，右上角那组
/// Windows 风格三键整组藏掉；Windows 反过来，红绿灯保持隐藏。
///
/// 为什么 mac 上要自绘、不用系统那组：这两个窗是 ExtendClientArea + ChromeHints=NoChrome，
/// macOS 后端会把标题栏连同系统红绿灯一起藏掉（实测打开「实时画面」窗左上角一颗灯都没有）。
/// 窗口本身仍保留 SystemDecorations 默认 Full，所以原生圆角、投影和边缘缩放都还在，
/// 只是窗口键改由内容自己画 —— 和主窗共用同一套 Button.MacLight 样式。
///
/// 顶栏排布两边完全一致：红绿灯排在设备图标前面，由 StackPanel 占位，不改 Margin。
/// </summary>
public static class MacWindowCaption
{
    /// <summary>
    /// 按平台摆一次标题栏：mac 亮出自绘红绿灯、藏掉自绘窗口键（连同前面的分隔线）；
    /// 其它平台直接返回，红绿灯保持 XAML 里的隐藏状态。
    /// </summary>
    /// <param name="macLights">自绘红绿灯那一组（关闭 / 最小化 / 缩放）。</param>
    /// <param name="captionGroup">右上角那组自绘窗口键（最小化 / 最大化 / 关闭）。</param>
    /// <param name="separator">窗口键前面的竖分隔线，可能没有，传 null。</param>
    public static void Apply(Control? macLights, Control? captionGroup, Control? separator)
    {
        if (!OperatingSystem.IsMacOS()) return;

        if (macLights is not null) macLights.IsVisible = true;
        if (captionGroup is not null) captionGroup.IsVisible = false;
        if (separator is not null) separator.IsVisible = false;
    }
}
