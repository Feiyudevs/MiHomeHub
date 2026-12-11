// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace MiHomeHub.Controls;

/// <summary>
/// 小爱声纹条：4 根竖条按固定高低静态排列，作为语音入口的固定图标，不做起伏律动、不跑定时器。
/// </summary>
public class VoiceBars : UserControl
{
    /// <summary>条数：14~16px 的槽里放 5 根会被缝隙挤成一片糊块，4 根才留得住能看出来的间隙。</summary>
    private const int BarCount = 4;

    /// <summary>各条固定的纵向比例（中间略高、两侧收低），纯静态展示，不随任何状态变化。</summary>
    private static readonly double[] StaticHeights = { 0.55, 0.8, 1.0, 0.7 };

    public static readonly StyledProperty<IBrush?> BarBrushProperty =
        AvaloniaProperty.Register<VoiceBars, IBrush?>(nameof(BarBrush));

    public IBrush? BarBrush
    {
        get => GetValue(BarBrushProperty);
        set => SetValue(BarBrushProperty, value);
    }

    static VoiceBars()
    {
        BarBrushProperty.Changed.AddClassHandler<VoiceBars>((x, _) => x.ApplyBrush());
    }

    public VoiceBars()
    {
        IsHitTestVisible = false;
        var columns = new ColumnDefinitions();
        for (var i = 0; i < BarCount; i++)
            columns.Add(new ColumnDefinition(1, GridUnitType.Star));
        var grid = new Grid
        {
            ColumnDefinitions = columns,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch
        };
        for (var i = 0; i < BarCount; i++)
        {
            var bar = new Border
            {
                // 4 根条时槽宽 4px，左右各留 0.75 → 条宽约 2.5px、缝隙 1.5px；
                // 缝隙必须留到条宽的六成左右，否则缩到 14~16px 的图标尺寸就会糊成一整块
                Margin = new Thickness(0.75, 0),
                CornerRadius = new CornerRadius(2),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch,
                RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                RenderTransform = new ScaleTransform(1, StaticHeights[i])
            };
            Grid.SetColumn(bar, i);
            grid.Children.Add(bar);
        }
        Content = grid;

        ApplyBrush();
    }

    private void ApplyBrush()
    {
        if (Content is not Grid grid) return;
        foreach (var child in grid.Children)
            if (child is Border bar) bar.Background = BarBrush;
    }
}
