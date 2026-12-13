// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace MiHomeHub.Controls;

/// <summary>
/// 右键菜单的「滑动悬停胶囊」宿主：容器里第一个子控件是胶囊（Border，名字 PART_HoverPill），
/// 后面才是菜单项。指针滑到哪一项，胶囊就整块滑到哪一项——只改 TranslateTransform.Y，
/// 不重排布局、不改宽高，所以选项高度全程固定。做法对齐 Zonex 的 MenuHoverPill。
///
/// 位移过渡写在 XAML 的 TranslateTransform.Transitions 上（DoubleTransition Property="Y"），
/// 本类只负责算目标 Y；首次定位直接落位，避免菜单一弹出胶囊就从顶部滑下来。
/// </summary>
public class MenuPillPanel : Panel
{
    /// <summary>常规项的胶囊底色。模板里用 DynamicResource 给，和胶囊自身的 Background 同源。</summary>
    public static readonly StyledProperty<IBrush?> PillBrushProperty =
        AvaloniaProperty.Register<MenuPillPanel, IBrush?>(nameof(PillBrush));

    /// <summary>收拾类动作（隐藏、移除）悬停时的胶囊底色。</summary>
    public static readonly StyledProperty<IBrush?> DangerPillBrushProperty =
        AvaloniaProperty.Register<MenuPillPanel, IBrush?>(nameof(DangerPillBrush));

    /// <summary>悬停胶囊（模板里 Name="PART_HoverPill" 的 Border）。</summary>
    private Border? _pill;

    public IBrush? PillBrush
    {
        get => GetValue(PillBrushProperty);
        set => SetValue(PillBrushProperty, value);
    }

    public IBrush? DangerPillBrush
    {
        get => GetValue(DangerPillBrushProperty);
        set => SetValue(DangerPillBrushProperty, value);
    }

    /// <summary>胶囊的常规底色：首次拿到胶囊时记下来，危险项用完要还原。</summary>
    private IBrush? _normalBrush;

    /// <summary>首次定位不做动画。</summary>
    private bool _placed;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _pill = FindPill();
        // 记住常态底色，危险项用完要还原（DynamicResource 可能晚一拍，取到哪个算哪个）
        _normalBrush = PillBrush ?? _pill?.Background;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _pill = null;
        _normalBrush = null;
        _placed = false;
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        Track(e.Source as Visual);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Track(e.Source as Visual);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        // 项与项之间挪动也会冒 PointerExited：延到下一次输入再复查，仍在菜单内就什么都不做
        if (IsPointerOver) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsPointerOver && _pill is not null) _pill.Opacity = 0;
        }, DispatcherPriority.Input);
    }

    /// <summary>收起菜单时清掉高亮：下次打开别停在上一项上（常驻窗口复用同一棵树时用）。</summary>
    public void Reset()
    {
        _placed = false;
        if ((_pill ??= FindPill()) is not null) _pill.Opacity = 0;
    }

    private void Track(Visual? source)
    {
        var pill = _pill ??= FindPill();
        if (pill is null) return;

        var item = FindItem(source);
        if (item is null) return; // 空隙、分组线：停在当前项上，不闪

        var origin = item.TranslatePoint(new Point(0, 0), this);
        if (origin is null) return;

        // 尺寸跟着项走：项高一致时胶囊高度也一直一致，只有 Y 在变
        if (Math.Abs(pill.Height - item.Bounds.Height) > 0.5)
            pill.Height = item.Bounds.Height;

        ApplyBrush(pill, item);

        var transform = pill.RenderTransform as TranslateTransform;
        if (transform is null) return;

        if (!_placed)
        {
            // 第一次落位先摘掉过渡，直接放到位
            var saved = transform.Transitions;
            transform.Transitions = null;
            transform.Y = origin.Value.Y;
            transform.Transitions = saved;
            _placed = true;
        }
        else if (Math.Abs(transform.Y - origin.Value.Y) > 0.5)
        {
            transform.Y = origin.Value.Y;
        }

        if (pill.Opacity < 1) pill.Opacity = 1;
    }

    /// <summary>收拾类动作（隐藏、移除）换淡红底，其余用主题主色。</summary>
    private void ApplyBrush(Border pill, Control item)
    {
        var danger = item.Classes.Any(c => string.Equals(c, "danger", StringComparison.OrdinalIgnoreCase));
        var brush = danger ? DangerBrush(pill) : _normalBrush ??= pill.Background;
        if (brush is null) return;

        // 底色只换、不做过渡：主色与淡红之间插值会经过发灰的中间色，闪一下反而脏
        if (!ReferenceEquals(pill.Background, brush)) pill.Background = brush;
    }

    private IBrush? DangerBrush(Border pill)
    {
        if (DangerPillBrush is not null) return DangerPillBrush;
        // 属性没给（样式被别处覆盖）时退回资源查找，再不行保持原样
        return pill.TryFindResource("DangerSoftBrush", out var res) && res is IBrush brush ? brush : _normalBrush;
    }

    /// <summary>指针下最近的可悬停项：菜单项（ContextMenu）或菜单按钮（托盘菜单）。</summary>
    private Control? FindItem(Visual? source)
    {
        for (var v = source; v is not null && !ReferenceEquals(v, this); v = v.GetVisualParent())
        {
            if (v is MenuItem or Button && v is Control item && item.IsEffectivelyVisible && item.Bounds.Height > 0)
                return item;
        }

        return null;
    }

    private Border? FindPill()
    {
        foreach (var child in Children)
        {
            if (child is Border { Name: "PART_HoverPill" } pill) return pill;
        }

        return null;
    }
}