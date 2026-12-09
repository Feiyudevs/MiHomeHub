using System;
using System.Globalization;
using Avalonia.Data.Converters;

namespace MiHomeHub.Converters;

/// <summary>
/// 按控件实测宽度在两段文案之间切换：ConverterParameter 写 ">=150" 或 "&lt;150"。
/// 用在卡片角上那种「地方够就写全称、挤了只留两个字」的按钮上。
/// </summary>
public sealed class WidthCompareConverter : IValueConverter
{
    public static readonly WidthCompareConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not double width || parameter is not string rule) return false;
        var text = rule.Trim();
        var atLeast = text.StartsWith(">=", StringComparison.Ordinal);
        var raw = text.TrimStart('>', '=', '<');
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var threshold)) return false;
        return atLeast ? width >= threshold : width < threshold;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
