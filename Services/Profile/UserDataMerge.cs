// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace MiHomeHub.Services.Profile;

/// <summary>
/// 导入时的 JSON 合并规则。原则统一为「导入侧优先、本机独有的不丢」：
/// 字典按键合并、同键覆盖；有序清单以导入顺序为准，本机多出来的追加到末尾；
/// 带 id 的清单（桌面分区 / 定时 / 快捷键）按 id 合并。
/// </summary>
internal static class UserDataMerge
{
    /// <summary>对象递归合并：同名键若两边都是对象就继续往下并，否则用导入的值覆盖。</summary>
    public static void MergeObject(JsonObject local, JsonObject incoming)
    {
        foreach (var (key, value) in incoming)
        {
            if (value is null)
            {
                local[key] = null;
                continue;
            }

            if (local.TryGetPropertyValue(key, out var existing) &&
                existing is JsonObject localChild && value is JsonObject incomingChild)
            {
                MergeObject(localChild, incomingChild);
                continue;
            }

            local[key] = value.DeepClone();
        }
    }

    /// <summary>对象里每个值是数组的字典（roomDeviceOrder 这类）：按房间分别做有序合并。</summary>
    public static void MergeArrayMap(JsonObject local, JsonObject incoming)
    {
        foreach (var (key, value) in incoming)
        {
            if (value is JsonArray incomingArray &&
                local.TryGetPropertyValue(key, out var existing) &&
                existing is JsonArray localArray)
            {
                local[key] = MergeOrdered(localArray, incomingArray);
                continue;
            }

            local[key] = value?.DeepClone();
        }
    }

    /// <summary>有序清单：导入的顺序在前，本机多出来的条目按原顺序追加，一条不丢。</summary>
    public static JsonArray MergeOrdered(JsonArray local, JsonArray incoming)
    {
        var result = new JsonArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in incoming)
        {
            if (item is null) continue;
            result.Add(item.DeepClone());
            seen.Add(ScalarKey(item));
        }

        foreach (var item in local)
        {
            if (item is null) continue;
            if (seen.Add(ScalarKey(item))) result.Add(item.DeepClone());
        }

        return result;
    }

    /// <summary>集合并集（隐藏设备这类）：两边都有的只留一份，顺序先本机后导入。</summary>
    public static JsonArray MergeUnion(JsonArray local, JsonArray incoming)
    {
        var result = new JsonArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in local)
        {
            if (item is null) continue;
            if (seen.Add(ScalarKey(item))) result.Add(item.DeepClone());
        }

        foreach (var item in incoming)
        {
            if (item is null) continue;
            if (seen.Add(ScalarKey(item))) result.Add(item.DeepClone());
        }

        return result;
    }

    /// <summary>
    /// 带稳定 id 的清单（桌面分区 / 定时任务 / 快捷键）：同 id 用导入的那条，
    /// 导入的顺序在前，本机独有的接在后面。
    /// </summary>
    public static JsonArray MergeById(JsonArray local, JsonArray incoming, string idField,
        Action<JsonObject>? afterImportItem = null)
    {
        var result = new JsonArray();
        var incomingIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in incoming)
        {
            if (item is null) continue;
            var clone = item.DeepClone();
            if (clone is JsonObject obj)
            {
                afterImportItem?.Invoke(obj);
                var id = IdOf(obj, idField);
                if (id.Length > 0) incomingIds.Add(id);
            }
            result.Add(clone);
        }

        foreach (var item in local)
        {
            if (item is null) continue;
            if (item is JsonObject obj)
            {
                var id = IdOf(obj, idField);
                if (id.Length > 0 && incomingIds.Contains(id)) continue;
            }
            result.Add(item.DeepClone());
        }

        return result;
    }

    private static string IdOf(JsonObject obj, string idField)
    {
        // 桌面布局是 PascalCase，定时 / 快捷键是小写；两种写法都认，省得每个调用点各套一份
        if (obj.TryGetPropertyValue(idField, out var node) && node is JsonValue value &&
            value.TryGetValue<string>(out var id))
            return id ?? "";
        var alt = char.ToUpperInvariant(idField[0]) + idField[1..];
        if (obj.TryGetPropertyValue(alt, out node) && node is JsonValue altValue &&
            altValue.TryGetValue<string>(out var altId))
            return altId ?? "";
        return "";
    }

    /// <summary>数组条目的比较键：字符串直接用，其余按 JSON 文本比。</summary>
    private static string ScalarKey(JsonNode item) =>
        item is JsonValue value && value.TryGetValue<string>(out var text)
            ? text ?? ""
            : item.ToJsonString();
}
