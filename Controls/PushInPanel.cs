// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;

namespace MiHomeHub.Controls;

/// <summary>
/// 整块内容「推入」：从不占位（高度 0）连续展开到自然高度，下面的内容被一起推下去，
/// 而不是一帧跳到位。用在开屏时数据看板就绪后第一次出现的那一下。
///
/// 用法：
/// <code>
/// &lt;StackPanel IsVisible="{Binding ShowTrendSolo}" ctl:PushInPanel.IsOpen="{Binding ShowTrendSolo}"&gt;
/// </code>
///
/// 要点：
/// - 只在 <see cref="IsOpenProperty"/> 从 false 翻到 true 时播一次；后续内部刷新、窗口缩放都不打扰。
/// - 展开前先把自身 <see cref="Layoutable.HeightProperty"/> 量出来（内容高度是自适应的，
///   没有固定值可写），展完立刻恢复成 <c>NaN</c>（Auto），不然以后内容变高、窗口缩放都会被这个高度卡死。
/// - 展开期间临时打开 <see cref="Visual.ClipToBoundsProperty"/>：内容高度比容器高，
///   不裁的话卡片会先溢到下面的内容上，看着像重叠。
/// - 面板里那些带 <c>ctl:CardEnter.Enabled</c> 的卡片自己在同一次显隐翻转里播上浮淡入，
///   两层叠起来正好是「面板铺开 + 卡片浮现」。
/// </summary>
public static class PushInPanel
{
    /// <summary>这块内容是否该出现了：只在 false → true 那一次播展开。</summary>
    public static readonly AttachedProperty<bool> IsOpenProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("IsOpen", typeof(PushInPanel));

    public static void SetIsOpen(Control control, bool value) => control.SetValue(IsOpenProperty, value);

    public static bool GetIsOpen(Control control) => control.GetValue(IsOpenProperty);

    /// <summary>展开时长：比卡片入场（300ms）略长一点，收尾时卡片已经落定。</summary>
    private const double DurationMs = 320;

    /// <summary>正在播展开的那块面板：重复触发时先把上一轮收掉，避免两个定时器各改各的。</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Control, RevealState> _running = new();

    private sealed class RevealState
    {
        public required DispatcherTimer Timer { get; init; }
        public Transitions? SavedTransitions { get; init; }
        public bool SavedClip { get; init; }
    }

    static PushInPanel()
    {
        IsOpenProperty.Changed.AddClassHandler<Control>((control, e) =>
        {
            if (e.GetNewValue<bool>()) Reveal(control);
        });
    }

    private static void Reveal(Control control)
    {
        // 页面还在构建 / 没上树（首帧前）就直接显示：那时候没有「从无到有」的过渡可看，
        // 硬要动画反而会把自己的高度写死一次。
        if (TopLevel.GetTopLevel(control) is null) return;

        // IsVisible 与 IsOpen 是两条独立绑定，同一拍里的响应顺序不保证；还没变可见就等一帧再来。
        // （Render 优先级仍在渲染之前，不会让完整内容先上一帧再收紧。）
        if (!control.IsVisible)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (control.IsVisible) Reveal(control);
            }, DispatcherPriority.Render);
            return;
        }

        var target = MeasureNaturalHeight(control);
        if (target <= 2) return;

        if (_running.TryGetValue(control, out var previous)) previous.Timer.Stop();

        var savedTransitions = control.Transitions;
        var savedClip = control.ClipToBounds;

        control.Height = 0;
        control.ClipToBounds = true;
        control.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Layoutable.HeightProperty,
                Duration = TimeSpan.FromMilliseconds(DurationMs),
                Easing = new CubicEaseOut(),
            },
        };

        // 隔一个渲染拍再改终点：同一拍里 0 → target 会被合成器并成一帧，等于没动画
        Dispatcher.UIThread.Post(() => control.Height = target, DispatcherPriority.Render);

        // 到点收尾：把高度交还给内容（Auto），撤销临时裁剪与过渡
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(DurationMs + 48) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _running.Remove(control);
            control.Transitions = savedTransitions;
            control.ClipToBounds = savedClip;
            control.Height = double.NaN;
        };
        _running.AddOrUpdate(control, new RevealState
        {
            Timer = timer,
            SavedTransitions = savedTransitions,
            SavedClip = savedClip,
        });
        timer.Start();
    }

    /// <summary>把高度临时放开（Auto）量一次内容高度，量完恢复原值。</summary>
    private static double MeasureNaturalHeight(Control control)
    {
        var saved = control.Height;
        control.Height = double.NaN;

        // 宽度优先用已经排过的实际宽度；还没排过就借父容器/窗口的宽度（这几种面板都是满宽）
        var width = control.Bounds.Width;
        if (width <= 0) width = (control.Parent as Visual)?.Bounds.Width ?? 0;
        if (width <= 0) width = TopLevel.GetTopLevel(control)?.ClientSize.Width ?? 900;

        control.Measure(new Size(width, double.PositiveInfinity));
        var height = control.DesiredSize.Height;

        control.Height = saved;
        return height;
    }
}
