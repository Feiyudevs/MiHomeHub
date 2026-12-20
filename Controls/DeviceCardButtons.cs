// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;

namespace MiHomeHub.Controls;

// Dedicated style keys keep every card from subscribing to the unrelated application-wide
// Button.<class> rules and the Fluent button theme. Input, command and automation behavior
// still comes from Button / ToggleButton; the existing card styles supply the appearance.
public sealed class DeviceCardButton : Button
{
    /// <summary>卡面最小高度（模板里的 Border#Card 绑定它）。默认 80，场景 / 自动化这类单行卡可以调矮。</summary>
    public static readonly StyledProperty<double> CardMinHeightProperty =
        AvaloniaProperty.Register<DeviceCardButton, double>(nameof(CardMinHeight), 80.0);

    public double CardMinHeight
    {
        get => GetValue(CardMinHeightProperty);
        set => SetValue(CardMinHeightProperty, value);
    }

    /// <summary>卡面内距（模板里的 Border#Card 绑定它），默认 15,13。</summary>
    public static readonly StyledProperty<Thickness> CardPaddingProperty =
        AvaloniaProperty.Register<DeviceCardButton, Thickness>(nameof(CardPadding), new Thickness(15, 13));

    public Thickness CardPadding
    {
        get => GetValue(CardPaddingProperty);
        set => SetValue(CardPaddingProperty, value);
    }

    protected override Type StyleKeyOverride => typeof(DeviceCardButton);

    private bool _textRemeasurePending;

    /// <summary>
    /// 卡片容器会被回收复用：换上新设备后，卡片里带 TextTrimming 的文字（名称、房间）
    /// 可能还留着上一次（空数据）量出来的宽度，上屏就是一片空白，滚出再滚回来才自愈。
    /// 数据一换就把卡片里的文字全部标脏，保证首帧量出来的就是当前设备的文字。
    /// </summary>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DataContextProperty && !ReferenceEquals(change.OldValue, change.NewValue))
            _textRemeasurePending = true;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_textRemeasurePending && DataContext is not null)
        {
            _textRemeasurePending = false;
            InvalidateTextMeasure(invalidOnly: false);
        }

        var size = base.MeasureOverride(availableSize);

        // 兜底：文字非空却量出 0 宽，说明这一格的测量被缓存挡掉了，补量一次。
        if (InvalidateTextMeasure(invalidOnly: true))
            size = base.MeasureOverride(availableSize);

        return size;
    }

    private bool InvalidateTextMeasure(bool invalidOnly)
    {
        var touched = false;
        foreach (var text in this.GetVisualDescendants().OfType<TextBlock>())
        {
            if (string.IsNullOrEmpty(text.Text)) continue;
            if (invalidOnly && text.DesiredSize.Width > 0.5) continue;
            text.InvalidateMeasure();
            touched = true;
        }

        return touched;
    }
}

public sealed class DevicePowerButton : ToggleButton
{
    protected override Type StyleKeyOverride => typeof(DevicePowerButton);
}
