// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace MiHomeHub.Services.Utilities;

/// <summary>
/// 声明式 profile 用的极简字段定位与取值：只支持点路径与数组下标
/// （<c>data.balance</c>、<c>data.bills[0].fee</c>），不实现完整 JSONPath。
/// 够覆盖同构接口的字段映射，且不引入任何依赖。
/// </summary>
internal static class JsonAccess
{
    public static JsonElement? Get(JsonElement root, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        var current = root;
        foreach (var rawSegment in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var segment = rawSegment.Trim();
            if (segment.Length == 0) continue;

            var bracket = segment.IndexOf('[');
            var name = bracket >= 0 ? segment[..bracket] : segment;
            if (name.Length > 0)
            {
                if (current.ValueKind != JsonValueKind.Object) return null;
                if (!TryGetProperty(current, name, out current)) return null;
            }

            while (bracket >= 0)
            {
                var close = segment.IndexOf(']', bracket + 1);
                if (close < 0) return null;

                var indexText = segment[(bracket + 1)..close];
                if (current.ValueKind != JsonValueKind.Array) return null;
                if (!int.TryParse(indexText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index)
                    || index < 0 || index >= current.GetArrayLength())
                    return null;

                current = current[index];
                bracket = segment.IndexOf('[', close + 1);
            }
        }

        return current;
    }

    private static bool TryGetProperty(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value)) return true;

        // 有些接口大小写不稳定（Balance / balance），做一次不区分大小写的兜底
        foreach (var property in obj.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            value = property.Value;
            return true;
        }

        value = default;
        return false;
    }

    public static string? Text(JsonElement? element)
    {
        if (element is not { } e) return null;
        return e.ValueKind switch
        {
            JsonValueKind.String => e.GetString(),
            JsonValueKind.Number => e.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
    }

    public static double? Number(JsonElement? element)
    {
        if (element is not { } e) return null;
        if (e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out var number)) return number;
        if (e.ValueKind != JsonValueKind.String) return null;

        var text = (e.GetString() ?? string.Empty)
            .Trim()
            .Replace("¥", string.Empty, StringComparison.Ordinal)
            .Replace("￥", string.Empty, StringComparison.Ordinal)
            .Replace("元", string.Empty, StringComparison.Ordinal)
            .Replace(",", string.Empty, StringComparison.Ordinal);
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    /// <summary>日期字段：常见 "yyyy-MM-dd" / "yyyyMMdd" / "yyyy/M/d" / 带时间，或 Unix 秒 / 毫秒。</summary>
    public static DateOnly? Date(JsonElement? element)
    {
        if (element is not { } e) return null;

        if (e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var unix))
        {
            var offset = unix > 1_000_000_000_000L
                ? DateTimeOffset.FromUnixTimeMilliseconds(unix)
                : unix > 100_000_000L
                    ? DateTimeOffset.FromUnixTimeSeconds(unix)
                    : (DateTimeOffset?)null;
            return offset?.ToLocalTime().Date is { } dt ? DateOnly.FromDateTime(dt) : null;
        }

        var text = e.ValueKind == JsonValueKind.String ? e.GetString()?.Trim() : null;
        if (string.IsNullOrEmpty(text)) return null;

        string[] formats =
        {
            "yyyy-MM-dd", "yyyy/MM/dd", "yyyy.MM.dd", "yyyyMMdd",
            "yyyy-M-d", "yyyy/M/d", "yyyy-M-d H:mm:ss", "yyyy-MM-dd HH:mm:ss",
            "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:sszzz", "yyyy-MM-ddTHH:mm:ss.fffzzz",
        };
        if (DateTimeOffset.TryParseExact(text, formats, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeLocal, out var parsed))
            return DateOnly.FromDateTime(parsed.Date);
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var dt2))
            return DateOnly.FromDateTime(dt2);
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixText))
            return Date(JsonSerializer.SerializeToElement(unixText));

        return null;
    }

    public static bool? Boolean(JsonElement? element)
    {
        if (element is not { } e) return null;
        switch (e.ValueKind)
        {
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
            case JsonValueKind.Number when e.TryGetInt64(out var n): return n != 0;
            case JsonValueKind.String:
                var text = (e.GetString() ?? string.Empty).Trim();
                if (text.Length == 0) return null;
                if (text is "1" or "true" or "True" or "TRUE" or "yes" or "Y" or "是" or "已缴" or "已缴费" or "已支付")
                    return true;
                if (text is "0" or "false" or "False" or "FALSE" or "no" or "N" or "否" or "未缴" or "未缴费" or "未支付")
                    return false;
                return null;
            default: return null;
        }
    }

    /// <summary>定位到数组节点；路径为空或节点不是数组时返回空列表。</summary>
    public static IReadOnlyList<JsonElement> Items(JsonElement root, string? arrayPath)
    {
        if (Get(root, arrayPath) is not { } node || node.ValueKind != JsonValueKind.Array)
            return Array.Empty<JsonElement>();

        var list = new List<JsonElement>(node.GetArrayLength());
        foreach (var item in node.EnumerateArray()) list.Add(item);
        return list;
    }
}
