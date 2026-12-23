// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace MiHomeHub.Controls;

/// <summary>
/// 标题栏胶囊的出场动画：胶囊在加载完成后才显示出来（从看不见变成看得见）时，
/// 宽度从 0 连续撑开到自然宽度（同时淡入），旁边的按钮被宽度变化一路挤开，
/// 而不是一帧蹦出来、旁边的按钮瞬间跳到新位置。
/// 初始就可见的胶囊（随窗口一起出现）不播，只对后续由隐藏转显示的那一次负责。
///
/// 用法：
/// <code>
/// &lt;Button ctl:ChipEnter.Enabled="True" ... /&gt;
/// </code>
/// 靠动画 <see cref="Layoutable.WidthProperty"/> 驱动布局逐帧重排（与 <see cref="PushInPanel"/> 同一套做法），
/// 展开期间临时 <see cref="Visual.ClipToBoundsProperty"/> 裁掉溢出的内容，结束后把宽度交还给内容（Auto）。
/// </summary>
public static class ChipEnter
{
    /// <summary>挂到胶囊上：后续从隐藏变为显示时撑开入场。</summary>
    public static readonly AttachedProperty<bool> EnabledProperty =
        AvaloniaProperty.RegisterAttached<object, Control, bool>("Enabled");

    /// <summary>撑开时长：比卡片入场（300ms）短一点，标题栏的小胶囊落位更利落。</summary>
    private const double ExpandMs = 260;
    private const double FadeMs = 140;

    private sealed class WatchState
    {
        public bool WasVisible;
        public EventHandler<AvaloniaPropertyChangedEventArgs>? VisibilityChanged;
        public EventHandler<VisualTreeAttachmentEventArgs>? Attached;
        public EventHandler<VisualTreeAttachmentEventArgs>? Detached;
        public DispatcherTimer? Timer;
        public Transitions? SavedTransitions;
        public bool SavedClip;
    }

    private static readonly ConditionalWeakTable<Control, WatchState> Watches = new();

    static ChipEnter()
    {
        // XAML 直接设 AvaloniaProperty，不保证调用 CLR setter，订阅必须跟随属性变更。
        EnabledProperty.Changed.AddClassHandler<Control>((chip, change) =>
        {
            if (change.GetNewValue<bool>()) StartWatching(chip);
            else StopWatching(chip);
        });
    }

    public static bool GetEnabled(Control element) => element.GetValue(EnabledProperty);

    public static void SetEnabled(Control element, bool value) => element.SetValue(EnabledProperty, value);

    private static void StartWatching(Control chip)
    {
        if (Watches.TryGetValue(chip, out _)) return;

        var state = new WatchState();
        Watches.Add(chip, state);

        state.VisibilityChanged = (_, e) =>
        {
            if (e.Property != Visual.IsVisibleProperty) return;
            if (!chip.IsVisible)
            {
                Finish(chip, state);
                state.WasVisible = false;
                return;
            }
            if (state.WasVisible) return;

            state.WasVisible = true;
            Expand(chip, state);
        };
        state.Attached = (_, _) =>
        {
            // 初始就在屏幕上的胶囊随窗口一起出现，不算「后续加载出现」，只记下当前状态不播动画
            state.WasVisible = IsVisibleNow(chip);
        };
        state.Detached = (_, _) =>
        {
            Finish(chip, state);
            state.WasVisible = false;
        };

        chip.PropertyChanged += state.VisibilityChanged;
        chip.AttachedToVisualTree += state.Attached;
        chip.DetachedFromVisualTree += state.Detached;

        if (chip.GetVisualRoot() is not null) state.WasVisible = IsVisibleNow(chip);
    }

    private static void StopWatching(Control chip)
    {
        if (!Watches.TryGetValue(chip, out var state)) return;

        Finish(chip, state);
        chip.PropertyChanged -= state.VisibilityChanged!;
        chip.AttachedToVisualTree -= state.Attached!;
        chip.DetachedFromVisualTree -= state.Detached!;
        Watches.Remove(chip);
    }

    /// <summary>胶囊真正上屏：挂在可视化树上，且整条祖先链都没有被收起。</summary>
    private static bool IsVisibleNow(Control chip)
    {
        if (chip.GetVisualRoot() is null) return false;

        Visual? current = chip;
        while (current is not null)
        {
            if (!current.IsVisible) return false;
            current = current.GetVisualParent();
        }
        return true;
    }

    private static void Expand(Control chip, WatchState state)
    {
        // 还没上屏（首帧前）就直接显示：那时候没有过渡可看，硬写宽度反而多余
        if (TopLevel.GetTopLevel(chip) is null) return;

        Finish(chip, state);

        // 先把宽度放开量一次自然宽度（内容宽 + 自身内边距，不含外边距）
        var savedTransitions = chip.Transitions;
        var savedClip = chip.ClipToBounds;
        chip.Width = double.NaN;
        var height = chip.Bounds.Height > 0 ? chip.Bounds.Height : double.PositiveInfinity;
        chip.Measure(new Size(double.PositiveInfinity, height));
        var natural = chip.DesiredSize.Width - chip.Margin.Left - chip.Margin.Right;
        if (natural <= 4) return;

        chip.Width = 0;
        chip.ClipToBounds = true;
        chip.Opacity = 0;
        chip.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Layoutable.WidthProperty,
                Duration = TimeSpan.FromMilliseconds(ExpandMs),
                Easing = new CubicEaseOut(),
            },
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(FadeMs),
                Easing = new CubicEaseOut(),
            },
        };

        // 隔一个渲染拍再改终点：同一拍里 0 → natural 会被合成器并成一帧，等于没动画；
        // 宽度逐帧变化会驱动父级布局逐帧重排，旁边的按钮自然跟着被挤开
        Dispatcher.UIThread.Post(() =>
        {
            if (!chip.IsVisible || state.Timer is null) return;
            chip.Width = natural;
            chip.Opacity = 1;
        }, DispatcherPriority.Render);

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ExpandMs + 48) };
        timer.Tick += (_, _) => Finish(chip, state);
        state.Timer = timer;
        state.SavedTransitions = savedTransitions;
        state.SavedClip = savedClip;
        timer.Start();
    }

    /// <summary>动画收尾（或中途被隐藏 / 重新触发）：撤掉临时宽度与裁剪，把宽度交还给内容。</summary>
    private static void Finish(Control chip, WatchState state)
    {
        if (state.Timer is null) return;

        state.Timer.Stop();
        state.Timer = null;
        chip.Transitions = state.SavedTransitions;
        chip.ClipToBounds = state.SavedClip;
        chip.Width = double.NaN;
        chip.Opacity = 1;
    }
}