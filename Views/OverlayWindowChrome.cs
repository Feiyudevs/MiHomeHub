// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using MiHomeHub.Controls;

namespace MiHomeHub.Views;

/// <summary>
/// 铺满主窗口客户区的「遮罩型」独立弹窗（触发条件 / 添加动作 / 定时 / 快捷键 / 分区选择）的统一口径。
///
/// 为什么要这一层：主窗口是自绘圆角卡片，客户区四周留了一圈透明留白放投影（<see cref="CustomWindow.ShadowMargin"/>）。
/// 这些弹窗是独立透明窗体，尺寸取的是 owner.ClientSize —— 也就是「含留白」的整块客户区，
/// 于是遮罩把留白一起压暗，圆角卡片外面露出一圈方角暗框，看起来像遮罩跑出了窗口。
/// 嵌在主窗口里的弹窗没这问题：它们挂在宿主窗体（<see cref="SurfaceWindow"/>）的 SurfaceClip 里，
/// 圆角裁切已经替遮罩收好边。
///
/// 口径：窗体照旧铺满客户区（点窗外任意处仍能关），遮罩按宿主卡片的留白内缩、按卡片圆角收边，
/// 卡片在收窄后的区域里居中 —— 与设置弹窗这类内嵌弹窗的遮罩范围完全一致。
/// 宿主最大化时留白为 0，遮罩自然铺满，无需另判。
/// </summary>
internal static class OverlayWindowChrome
{
    /// <summary>宿主卡片相对客户区的留白与圆角（与 MainWindow 的 SurfaceClip 同口径）。</summary>
    private static (Thickness Inset, CornerRadius Radius) FrameOf(Window host)
    {
        // 非自绘圆角的宿主（桌面分区窗这类）没有留白，遮罩照旧铺满整窗
        if (host is not CustomWindow custom) return (default, default);

        var inset = custom.EffectiveShadowMargin;
        if (inset <= 0d) return (default, default);

        // 比外轮廓小 1（描边宽度），和 MainWindow 里内容裁剪层 SurfaceClip 用的是同一个数
        var radius = Math.Max(0d, custom.EffectiveCornerRadius - 1d);
        return (new Thickness(inset), new CornerRadius(radius));
    }

    /// <summary>DialogPopup 版浮层：整块（遮罩 + 卡片）内缩到宿主卡片上，卡片随之内缩居中。</summary>
    public static void AlignPopup(DialogPopup popup, Window host)
    {
        var (inset, radius) = FrameOf(host);
        popup.Margin = inset;
        popup.MaskCornerRadius = radius;
    }

    /// <summary>手写遮罩的浮层：根容器跟着内缩（卡片随之居中），遮罩再按卡片圆角收边。</summary>
    public static void AlignMask(Control root, Border mask, Window host)
    {
        var (inset, radius) = FrameOf(host);
        root.Margin = inset;
        mask.CornerRadius = radius;
    }
}
