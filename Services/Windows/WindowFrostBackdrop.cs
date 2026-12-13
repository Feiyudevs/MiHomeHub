// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace MiHomeHub.Services.Windows;

/// <summary>
/// 独立浮层小窗（空调 / 音箱选择）的抓屏磨砂底。
/// <para>
/// 这类窗口高度是自适应的，<c>Opened</c> 那一刻卡片还没布局 —— 量不到高度就抓不了图。
/// 所以分两步：打开瞬间先按「窗宽 + 预留高度」抓一大块（这一刻窗口还全透明，拍到的就是它将要盖住的画面），
/// 等渲染循环把真实尺寸算出来之后再从这块像素里切图铺底。
/// </para>
/// </summary>
internal static class WindowFrostBackdrop
{
    /// <summary>抓图 + 等布局铺底；任何一步失败都保持原来的半透明玻璃底，不影响开合。</summary>
    /// <param name="window">浮层窗口（调用时已完成定位）。</param>
    /// <param name="card">铺底的卡片（窗口内容根）。</param>
    /// <param name="widthDip">窗口标称宽度，用来定抓取范围。</param>
    /// <param name="reservedHeightDip">预留高度：列表最多十几台设备也装得下。</param>
    /// <param name="dim">向 <paramref name="tint"/> 压深的比例：越小越透出背后的模糊画面。</param>
    /// <param name="tint">压深用的底色。</param>
    internal static void Apply(Window window, Border card, double widthDip, double reservedHeightDip = 480,
        double dim = 0.42, Color tint = default)
    {
        // 没有抓屏能力（macOS）就先退回固定底色：面板本身是半透明的，留着只会透出壁纸，没有模糊
        if (!ScreenFrost.Available)
        {
            card.Background = new SolidColorBrush(ScreenFrost.SolidFallback);
            DesktopLog.Write("[frost] 当前平台没有抓屏，浮层改用固定底色");
            return;
        }

        var scale = window.RenderScaling;
        var pad = (int)Math.Round(24 * scale);   // 四周余量：切图时不必正好卡在窗口边上

        // 无边框窗的 Position 就是客户区左上角（物理像素）
        var shot = ScreenFrost.Grab(new PixelRect(
            window.Position.X - pad,
            window.Position.Y - pad,
            (int)Math.Round(widthDip * scale) + pad * 2,
            (int)Math.Round(reservedHeightDip * scale) + pad * 2));

        if (shot is null)
        {
            // 抓不到（远程桌面 / 独占全屏 / 驱动异常）：同样退回实心底，别把半透明面板留成一块透明板
            card.Background = new SolidColorBrush(ScreenFrost.SolidFallback);
            return;
        }
        SliceWhenReady(shot, card, dim, tint, 0);
    }

    private static void SliceWhenReady(ScreenFrost.Shot shot, Border card, double dim, Color tint, int tries)
    {
        if (card.Bounds.Width < 2 || card.Bounds.Height < 2)
        {
            // 还没布局出尺寸：等下一帧，最多三帧，仍量不到就放弃（保留玻璃底）
            if (tries < 3)
                Dispatcher.UIThread.Post(() => SliceWhenReady(shot, card, dim, tint, tries + 1), DispatcherPriority.Render);
            return;
        }

        if (ScreenFrost.Slice(shot, card, dim, tint) is { } brush)
            card.Background = brush;
    }
}
