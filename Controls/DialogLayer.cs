// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;

namespace MiHomeHub.Controls;

/// <summary>
/// DialogPopup 模板的根布局：遮罩铺满宿主，弹窗卡片按内容量高、按上限（MaxCardHeight）收口并居中。
/// 模板里正文那一行是 *（可滚动）；卡片若按宿主的有限高度去量，* 行会把卡片撑到上限，
/// 内容不多时下面就是一大块空白。这里让卡片先按无限高度量出内容自然高度，
/// 排版时再夹到上限——内容超高时正文区才真正被压缩成滚动视口。
/// </summary>
public sealed class DialogLayer : Panel
{
    public static readonly StyledProperty<double> MaxCardHeightProperty =
        AvaloniaProperty.Register<DialogLayer, double>(nameof(MaxCardHeight), 640d);

    static DialogLayer()
    {
        AffectsMeasure<DialogLayer>(MaxCardHeightProperty);
    }

    public double MaxCardHeight
    {
        get => GetValue(MaxCardHeightProperty);
        set => SetValue(MaxCardHeightProperty, value);
    }

    private Control? FindCard()
    {
        for (var i = 0; i < Children.Count; i++)
            if (Children[i] is Control { Name: "DialogCard" } card) return card;
        return null;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var card = FindCard();
        var desired = default(Size);
        for (var i = 0; i < Children.Count; i++)
        {
            var child = Children[i];
            if (ReferenceEquals(child, card))
            {
                // 不受宿主 / 上限的有限高度约束，星号行按内容自然高度量：
                // 先按无限高量出内容自然高度，内容不多的卡片就不会被 * 行一路撑到上限
                child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
                // 超高时再按上限量一遍：重排后 * 行按剩余高度收口，
                // 底栏（保存 / 取消这类常驻按钮）才不会被挤出卡片底部裁掉。
                // 铺满宿主（撑满整窗、MaxCardHeight=无穷）时上限取宿主可用高度：
                // 否则留在无限高测量态，Grid 的 * 行会按内容撑开，底栏被推出卡片底部一截裁掉。
                var limit = MaxCardHeight;
                if (double.IsPositiveInfinity(limit) && !double.IsPositiveInfinity(availableSize.Height))
                    limit = availableSize.Height;
                if (!double.IsPositiveInfinity(limit) && limit > 0 && child.DesiredSize.Height > limit)
                    child.Measure(new Size(availableSize.Width, limit));
            }
            else
            {
                child.Measure(availableSize);
            }
            desired = new Size(Math.Max(desired.Width, child.DesiredSize.Width),
                               Math.Max(desired.Height, child.DesiredSize.Height));
        }

        var max = MaxCardHeight;
        if (!double.IsPositiveInfinity(max) && max > 0 && desired.Height > max)
            desired = new Size(desired.Width, max);
        return desired;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var card = FindCard();
        var max = MaxCardHeight;
        var slotHeight = finalSize.Height;
        if (!double.IsPositiveInfinity(max) && max > 0)
            slotHeight = Math.Min(slotHeight, max);

        var cardSlot = new Rect(0, Math.Max(0, (finalSize.Height - slotHeight) / 2), finalSize.Width, slotHeight);
        for (var i = 0; i < Children.Count; i++)
        {
            var child = Children[i];
            child.Arrange(ReferenceEquals(child, card) ? cardSlot : new Rect(finalSize));
        }
        return finalSize;
    }
}