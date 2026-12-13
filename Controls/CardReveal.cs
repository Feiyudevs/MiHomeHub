// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace MiHomeHub.Controls;

/// <summary>
/// 卡片入场动画：淡入 + 轻轻上浮，同一列表第 N 张延后 30ms（最多错开 10 张）。
/// 好几种页面都是在数据到货的那一帧整块冒出来，位移一大、曲线一硬，看起来就是「一排卡片被推过来」；
/// 这里统一改成上浮：位移只有 10px，底子还是淡入，缓动前段快、后段绵长，观感更像内容自己浮上来。
/// 「数据看板」这类整块出现的卡片用 <paramref name="soft"/> 那一档：位移略大、时间更长，慢慢落定。
/// 位移挂在 item 容器的 RenderTransform 上 —— 容器没有别处设置的 RenderTransform，
/// 不会和卡片自身的悬停抬起冲突。
/// </summary>
internal static class CardReveal
{
    private const int StepMs = 30;
    private const int MaxStep = 10;

    /// <summary>列表档：上浮 10、总时长 300ms。</summary>
    private const double EnterMs = 300;
    private const double EnterOffsetY = 10;

    /// <summary>柔和档：上浮 14、总时长 420ms。</summary>
    private const double SoftEnterMs = 420;
    private const double SoftOffsetY = 14;

    /// <summary>第 index 张卡片的入场延迟：0、30、60…300ms，之后一律 300ms。</summary>
    public static int DelayFor(int index) => Math.Min(Math.Max(index, 0), MaxStep) * StepMs;

    /// <summary>
    /// 先把容器压成全透明再播动画。调用点必须落在卡片上屏之前（容器准备 / 布局完成后的渲染前），
    /// 否则会看到「卡片先整块亮一帧、再被拉回透明重放」的闪屏。
    /// 延迟写进关键帧时间线（前两个关键帧数值相同＝原地等）而不是 Animation.Delay：
    /// 这样动画第一拍就接管了不透明度，回收池里带着上一次终值的容器也不会漏亮一帧。
    /// </summary>
    /// <param name="soft">true：位移略大、时长更长的柔和档（数据看板）；false：列表档（更快的轻上浮）。</param>
    public static void Play(Control card, int delayMs, bool soft = false)
    {
        var delay = Math.Max(0, delayMs);
        var enterMs = soft ? SoftEnterMs : EnterMs;

        // 两档都只走上浮：列表从右侧推入的横向位移在大批卡片同时入场时像「流水线」，
        // 换成几像素的纵向位移，观感安静得多。
        var offsetStart = soft ? SoftOffsetY : EnterOffsetY;

        card.RenderTransform = new TranslateTransform(0, offsetStart);
        card.Opacity = 0;

        var total = TimeSpan.FromMilliseconds(delay + enterMs);
        var anim = new Animation
        {
            Duration = total,
            // 两档都用「前段快、后段绵长」的曲线：4/5 的时间就走完大半位移，剩下慢慢落定，
            // 不会有按固定速度匀速滑进来的机械感
            Easing = new SplineEasing(0.16, 1, 0.3, 1),
            FillMode = FillMode.Forward,
        };
        anim.Children.Add(new KeyFrame
        {
            Cue = new Cue(0d),
            Setters =
            {
                new Setter(Visual.OpacityProperty, 0d),
                new Setter(TranslateTransform.YProperty, offsetStart),
            }
        });
        if (delay > 0)
        {
            anim.Children.Add(new KeyFrame
            {
                Cue = new Cue(delay / (delay + enterMs)),
                Setters =
                {
                    new Setter(Visual.OpacityProperty, 0d),
                    new Setter(TranslateTransform.YProperty, offsetStart),
                }
            });
        }
        anim.Children.Add(new KeyFrame
        {
            Cue = new Cue(1d),
            Setters =
            {
                new Setter(Visual.OpacityProperty, 1d),
                new Setter(TranslateTransform.YProperty, 0d),
            }
        });
        _ = anim.RunAsync(card);
    }
}
