// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 触发条件目录：按设备 MIoT 规格生成「能触发什么」的候选清单，并负责把用户的选择拼回
/// AppSceneService/Edit 认的触发源结构。
///
/// 结构已实测（2026-11-07，--trigger-test）：
///   {src:"device", key:"event.&lt;siid&gt;.&lt;eiid&gt;"|"prop.&lt;siid&gt;.&lt;piid&gt;",
///    value_type: 1 数值 / 4 布尔 / 5 无参事件 / 6 事件+筛选,
///    value_json: 值；事件筛选为 {sub_props:{attr:[{key:"prop.&lt;model&gt;.&lt;siid&gt;.&lt;piid&gt;",value,value_type:1}],express:0}},
///    sc_id: 服务端只校验 &gt; 0，不校验语义，这里按 siid/piid 生成稳定值}
/// </summary>
public static class SceneTriggerCatalog
{
    /// <summary>合成 sc_id 的基数：真实能力 id 都是 4–5 位，避开以免撞号。</summary>
    private const int ScIdBase = 900_000_000;

    /// <summary>某台设备可用的触发条件：先事件、后属性。</summary>
    public static async Task<List<TriggerOption>> BuildOptionsAsync(MijiaClient client, MijiaDevice device)
    {
        DeviceSpec? spec = null;
        try { spec = await DeviceSpecService.GetAsync(client, device); }
        catch { }
        return spec == null ? new List<TriggerOption>() : BuildOptions(device, spec);
    }

    /// <summary>按已读到的规格生成触发条件候选（纯函数，不依赖云端；AI 查触发能力与单元测试共用）。</summary>
    public static List<TriggerOption> BuildOptions(MijiaDevice device, DeviceSpec spec)
    {
        var list = new List<TriggerOption>();

        // 多开开关的每一路在规格里都叫「开关」：状态条件补上键名才分得清是哪一键
        var keyNames = DeviceActionKeys.ChannelNames(device, spec);

        foreach (var e in spec.Events)
        {
            var args = new List<TriggerArgSpec>();
            foreach (var piid in e.ArgPiids)
            {
                var p = spec.FindProp(e.Siid, piid);
                if (p == null) continue;
                // 枚举/布尔出参才做筛选；时间戳、操作 ID 这类没有筛选意义
                if (p.Options.Count == 0 && !p.IsBool) continue;
                args.Add(new TriggerArgSpec
                {
                    Piid = piid,
                    Name = p.Desc,
                    Options = p.Options,
                    IsBool = p.IsBool
                });
            }

            list.Add(new TriggerOption
            {
                Key = e.Key,
                Title = e.Desc,
                SubTitle = $"事件 · {e.ServiceDesc}",
                Axis = TriggerAxis.Event,
                Siid = e.Siid,
                RefId = e.Eiid,
                Event = e,
                Args = args
            });
        }

        foreach (var p in OrderedProperties(spec))
        {
            var keyName = DeviceActionKeys.DisplayNameOf(keyNames, p.Siid, p.Piid);
            list.Add(new TriggerOption
            {
                Key = $"prop.{p.Siid}.{p.Piid}",
                Title = DeviceActionKeys.Label(keyName, p.Desc),
                SubTitle = $"状态 · {p.ServiceDesc}",
                Axis = TriggerAxis.Property,
                Siid = p.Siid,
                RefId = p.Piid,
                Prop = p
            });
        }

        return list;
    }

    /// <summary>
    /// 属性候选：只留「开关量」和「枚举状态」——这两类才有「变成某值就触发」的意义。
    /// 数值/文本属性（电量、时间戳、统计次数…）走等值触发没有语义，直接不进列表。
    /// 排序：开关量在前，枚举次之；同类按规格顺序。
    /// </summary>
    private static IEnumerable<SpecPropertyDef> OrderedProperties(DeviceSpec spec)
    {
        return spec.Properties
            .Where(p => p.Readable)
            .Where(p => p.IsBool || p.Options.Count > 0)
            .Where(p => !IsReadOnlyReadout(p))
            .OrderBy(p => p.IsBool ? 0 : 1);
    }

    /// <summary>
    /// 纯读数 / 元信息类属性：即使碰巧是枚举，也不该当触发条件（米家 App 的「就执行」列表里同样不给选）。
    /// 按关键词挡掉，避免下拉被「电池电量 / 时间戳 / 统计 / 操作 ID / 操作方式」这类条目淹没。
    /// </summary>
    private static readonly string[] ReadoutKeywords =
    {
        "电量", "时间戳", "时间", "统计", "操作", "次数", "时长", "信号",
        "版本", "序号", "编号", "索引", "功率", "电压", "电流", "固件"
    };

    private static bool IsReadOnlyReadout(SpecPropertyDef p)
    {
        var text = $"{p.Desc} {p.Name}";
        foreach (var k in ReadoutKeywords)
            if (text.Contains(k, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>把「设备 + 条件 + 筛选值」拼成一条触发源。<paramref name="card"/> 是米家官方卡片（可取到真实 sc_id 等），拿不到时为 null 走规格合成。</summary>
    public static JsonObject BuildNode(
        MijiaDevice device,
        TriggerOption option,
        IReadOnlyList<TriggerArgGroup> groups,
        int order,
        SceneTriggerCard? card = null,
        int durationSeconds = 0)
    {
        var filters = groups.Where(g => g.Value != null).ToList();

        JsonNode? valueJson;
        int valueType;
        string name;

        if (option.Axis == TriggerAxis.Event)
        {
            var evt = option.Event!;
            if (filters.Count == 0)
            {
                valueType = 5;
                valueJson = JsonValue.Create("");
                name = evt.Desc;
            }
            else
            {
                valueType = 6;
                var attrs = new JsonArray();
                foreach (var g in filters)
                {
                    attrs.Add(new JsonObject
                    {
                        ["key"] = $"prop.{device.Model}.{evt.Siid}.{g.Piid}",
                        ["value"] = ToNode(g.Value),
                        // 出参里布尔和枚举混着来，按值的实际类型给 value_type
                        ["value_type"] = g.Value is bool ? 4 : 1
                    });
                }
                valueJson = new JsonObject
                {
                    ["sub_props"] = new JsonObject
                    {
                        ["attr"] = attrs,
                        ["express"] = 0
                    }
                };
                name = $"{evt.Desc}（{string.Join(" · ", filters.Select(g => g.Summary))}）";
            }
        }
        else
        {
            var prop = option.Prop!;
            var group = groups.FirstOrDefault();
            var value = group?.Value;
            if (prop.IsBool)
            {
                valueType = 4;
                var on = value is bool b && b;
                valueJson = JsonValue.Create(on);
                name = $"{option.Title}{Suffix(on)}";
            }
            else if (prop.Options.Count > 0)
            {
                valueType = 1;
                valueJson = ToNode(value ?? prop.Options[0].Value);
                name = $"{option.Title} {group?.Summary ?? ""}".Trim();
            }
            else
            {
                valueType = 1;
                valueJson = ToNode(value);
                var unit = string.IsNullOrEmpty(prop.Unit) ? "" : prop.Unit;
                name = $"{option.Title} {group?.Summary ?? ""}{unit}".Trim();
            }
        }

        return new JsonObject
        {
            ["id"] = 0,
            ["order"] = order,
            ["src"] = "device",
            ["key"] = option.Key,
            ["extra"] = "",
            ["name"] = card is { Name.Length: > 0 } ? card.Name : name,
            ["value"] = "",
            ["value_type"] = valueType,
            ["extra_json"] = new JsonObject
            {
                ["device_name"] = device.Name,
                ["did"] = device.Did,
                ["model"] = device.Model
            },
            ["value_json"] = valueJson,
            ["protocol_type"] = card?.Protocol > 0 ? card.Protocol : 2,
            ["sc_id"] = card?.ScId > 0 ? card.ScId : ScIdBase + option.Siid * 100 + option.RefId,
            ["from"] = 1,
            ["value_operation"] = card?.Operation ?? 0,
            ["std_sc_id"] = "",
            ["duration"] = Math.Max(0, durationSeconds),
            ["option_ids"] = card is not null ? (JsonArray)card.OptionIds.DeepClone() : new JsonArray(),
            ["data_ver"] = card?.Version ?? 0
        };
    }

    private static string Suffix(bool on) => on ? "打开" : "关闭";

    // ===================================================================
    // 状态条件（scene_condition.conditions）：wire 结构对齐米家当前写法
    // （公开项目 zzx-mijia-app-cli src/conditions.js 实测）：
    //   {src:"device", key:"prop.<siid>.<piid>", value_type: 1 数值 / 2 小数 / 3 区间 / 4 布尔,
    //    value_json: 值 | {min,max}, extra_json:{did,model,device_name},
    //    protocol_type / sc_id / value_operation / data_ver / option_ids 取官方卡片，
    //    duration: 持续秒数（仅卡片 can_sustained 时可用）, from: 1, need_fill: 0}
    // ===================================================================

    /// <summary>开关 / 枚举类状态条件（固定值比较）：value 为 bool 或档位数值。</summary>
    public static JsonObject BuildFixedConditionNode(
        MijiaDevice device,
        SpecPropertyDef prop,
        object? value,
        int order,
        SceneConditionCard? card = null,
        int durationSeconds = 0,
        string? titleOverride = null)
    {
        var isBool = prop.IsBool || value is bool;
        var isOn = value is bool b && b;
        JsonNode? valueJson;
        int valueType;
        string label;

        if (isBool)
        {
            valueType = 4;
            valueJson = JsonValue.Create(isOn);
            label = isOn ? "开" : "关";
        }
        else if (prop.Options.Count > 0 && value is int i && prop.Options.Any(o => o.Value == i))
        {
            valueType = 1;
            valueJson = JsonValue.Create((long)i);
            label = prop.Options.First(o => o.Value == i).Label;
        }
        else if (value is int or long or double or float)
        {
            valueType = 1;
            valueJson = JsonValue.Create(Convert.ToInt64(value));
            label = valueJson?.ToString() ?? "";
        }
        else
        {
            valueType = 1;
            valueJson = ToNode(value);
            label = value?.ToString() ?? "";
        }

        var name = titleOverride ?? card?.Name
                   ?? (string.IsNullOrWhiteSpace(prop.Desc) ? prop.Name : $"{prop.Desc} {label}".Trim());

        return new JsonObject
        {
            ["id"] = 0,
            ["order"] = order,
            ["src"] = "device",
            ["key"] = $"prop.{prop.Siid}.{prop.Piid}",
            ["extra"] = "",
            ["name"] = name,
            ["value"] = "",
            ["value_type"] = valueType,
            ["extra_json"] = new JsonObject
            {
                ["did"] = device.Did,
                ["model"] = device.Model,
                ["device_name"] = device.Name
            },
            ["value_json"] = valueJson,
            ["protocol_type"] = card?.Protocol > 0 ? card.Protocol : 2,
            ["sc_id"] = card?.ScId > 0 ? card.ScId : ScIdBase + prop.Siid * 100 + prop.Piid,
            ["from"] = 1,
            ["value_operation"] = card?.Operation ?? 0,
            ["std_sc_id"] = "",
            ["duration"] = Math.Max(0, durationSeconds),
            ["option_ids"] = card is not null ? (JsonArray)card.OptionIds.DeepClone() : new JsonArray(),
            ["data_ver"] = card?.Version ?? 0,
            ["need_fill"] = 0
        };
    }

    /// <summary>数值比较条件（&gt; / &lt; / = / in 区间），按官方卡片量程与边界拼 value_json。</summary>
    public static JsonObject? BuildRangeConditionNode(
        MijiaDevice device,
        SceneConditionCard card,
        string op,
        double? value,
        double? low,
        double? high,
        int durationSeconds,
        int order,
        out string? error)
    {
        error = null;
        op = NormalizeOperator(op);
        if (card.Operator is not null && card.Operator != op)
        {
            error = $"这张卡片只支持「{ComparisonText(card.Operator)}」，不能按「{ComparisonText(op)}」判断";
            return null;
        }
        if (card.Operator is null)
        {
            error = "这不是数值比较卡片";
            return null;
        }
        if (durationSeconds > 0 && !card.Sustained)
        {
            error = "这张条件卡不支持持续时长（duration）";
            return null;
        }
        if (durationSeconds is < 0 or > 86400)
        {
            error = "duration 要在 0–86400 秒之间";
            return null;
        }

        JsonNode? valueJson;
        int valueType;
        switch (op)
        {
            case "=":
            {
                if (value is null) { error = "条件缺少 value（要比较的数值）"; return null; }
                var err = CheckNumeric(value.Value, card.Min, card.Max, card.Step);
                if (err is not null) { error = err; return null; }
                valueType = IsWhole(value.Value) ? 1 : 2;
                valueJson = NumberNode(value.Value);
                break;
            }
            case "in":
            {
                if (low is null || high is null) { error = "区间条件要给 [下界, 上界]（value:[20,28]）"; return null; }
                if (low.Value > high.Value) { error = "区间条件下界不能大于上界"; return null; }
                var e1 = CheckNumeric(low.Value, card.Min, card.Max, card.Step);
                if (e1 is not null) { error = "下界：" + e1; return null; }
                var e2 = CheckNumeric(high.Value, card.Min, card.Max, card.Step);
                if (e2 is not null) { error = "上界：" + e2; return null; }
                valueType = 3;
                valueJson = new JsonObject { ["min"] = NumberNode(low.Value), ["max"] = NumberNode(high.Value) };
                break;
            }
            case ">":
            {
                if (value is null) { error = "条件缺少 value（要比较的数值）"; return null; }
                var err = CheckNumeric(value.Value, card.Min, card.Max, card.Step);
                if (err is not null) { error = err; return null; }
                var upper = card.Bound ?? card.Max;
                if (upper < value.Value) { error = $"上界 {upper} 小于阈值 {value.Value}，这张卡片写不了"; return null; }
                valueType = 3;
                valueJson = new JsonObject { ["min"] = NumberNode(value.Value), ["max"] = NumberNode(upper) };
                break;
            }
            case "<":
            {
                if (value is null) { error = "条件缺少 value（要比较的数值）"; return null; }
                var err = CheckNumeric(value.Value, card.Min, card.Max, card.Step);
                if (err is not null) { error = err; return null; }
                var lower = card.Bound ?? card.Min;
                if (lower > value.Value) { error = $"下界 {lower} 大于阈值 {value.Value}，这张卡片写不了"; return null; }
                valueType = 3;
                valueJson = new JsonObject { ["min"] = NumberNode(lower), ["max"] = NumberNode(value.Value) };
                break;
            }
            default:
                error = $"不支持的比较符「{op}」，只用 > < = in";
                return null;
        }

        return new JsonObject
        {
            ["id"] = 0,
            ["order"] = order,
            ["src"] = "device",
            ["key"] = card.Key,
            ["extra"] = "",
            ["name"] = card.Name,
            ["value"] = "",
            ["value_type"] = valueType,
            ["extra_json"] = new JsonObject
            {
                ["did"] = device.Did,
                ["model"] = device.Model,
                ["device_name"] = device.Name
            },
            ["value_json"] = valueJson,
            ["protocol_type"] = card.Protocol > 0 ? card.Protocol : 2,
            ["sc_id"] = card.ScId,
            ["from"] = 1,
            ["value_operation"] = card.Operation,
            ["std_sc_id"] = "",
            ["duration"] = durationSeconds,
            ["option_ids"] = (JsonArray)card.OptionIds.DeepClone(),
            ["data_ver"] = card.Version,
            ["need_fill"] = 0
        };
    }

    /// <summary>数值比较触发源（温度高于 28℃ 等），按官方触发卡片的量程拼 value_json。</summary>
    public static JsonObject? BuildRangeTriggerNode(
        MijiaDevice device,
        SceneTriggerCard card,
        string op,
        double value,
        int order,
        out string? error)
    {
        error = null;
        op = NormalizeOperator(op);
        if (card.Operator is not null && card.Operator != op)
        {
            error = $"这张触发卡只支持「{ComparisonText(card.Operator)}」，不能按「{ComparisonText(op)}」触发";
            return null;
        }
        if (card.Operator is null)
        {
            error = "这不是数值比较触发卡";
            return null;
        }

        var err = CheckNumeric(value, card.Min, card.Max, card.Step);
        if (err is not null) { error = err; return null; }

        JsonNode valueJson;
        int valueType;
        switch (op)
        {
            case "=":
                valueType = IsWhole(value) ? 1 : 2;
                valueJson = NumberNode(value);
                break;
            case ">":
                valueType = 3;
                valueJson = new JsonObject { ["min"] = NumberNode(value), ["max"] = NumberNode(card.Max) };
                break;
            case "<":
                valueType = 3;
                valueJson = new JsonObject { ["min"] = NumberNode(card.Min), ["max"] = NumberNode(value) };
                break;
            default:
                error = $"触发条件不支持「{ComparisonText(op)}」，只用 > < =";
                return null;
        }

        return new JsonObject
        {
            ["id"] = 0,
            ["order"] = order,
            ["src"] = "device",
            ["key"] = card.Key,
            ["extra"] = "",
            ["name"] = card.Name,
            ["value"] = "",
            ["value_type"] = valueType,
            ["extra_json"] = new JsonObject
            {
                ["device_name"] = device.Name,
                ["did"] = device.Did,
                ["model"] = device.Model
            },
            ["value_json"] = valueJson,
            ["protocol_type"] = card.Protocol > 0 ? card.Protocol : 2,
            ["sc_id"] = card.ScId,
            ["from"] = 1,
            ["value_operation"] = card.Operation,
            ["std_sc_id"] = "",
            ["duration"] = 0,
            ["option_ids"] = (JsonArray)card.OptionIds.DeepClone(),
            ["data_ver"] = card.Version,
            ["need_fill"] = 0
        };
    }

    /// <summary>AI / 面板传进来的比较符写法规整：&gt;、&lt;、=、in（区间、between、range 都认）。</summary>
    public static string NormalizeOperator(string? raw)
    {
        var op = (raw ?? "").Trim().ToLowerInvariant();
        return op switch
        {
            ">" or "gt" or "above" or "higher" or "高于" or "大于" => ">",
            "<" or "lt" or "below" or "lower" or "低于" or "小于" => "<",
            "=" or "==" or "eq" or "equal" or "等于" => "=",
            "in" or "range" or "between" or "区间" => "in",
            _ => op
        };
    }

    public static string ComparisonText(string op) => op switch
    {
        ">" => "高于",
        "<" => "低于",
        "=" => "等于",
        "in" => "区间",
        _ => op
    };

    /// <summary>米家卡片里的原始单位名翻成界面习惯的符号（celsius → ℃、percentage → %）。</summary>
    public static string UnitText(string unit) => unit switch
    {
        "celsius" => "℃",
        "fahrenheit" => "℉",
        "percentage" => "%",
        _ => unit
    };

    /// <summary>数值是否落在卡片量程并按步进对齐；合法返回 null，否则返回给模型 / 用户看的原因。</summary>
    public static string? CheckNumeric(double value, double min, double max, double step)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            return "值不是有效数字";
        if (value < min - 0.0001 || value > max + 0.0001)
            return $"值 {FormatNumber(value)} 超出范围（{FormatNumber(min)}–{FormatNumber(max)}）";
        if (step > 0)
        {
            var ratio = (value - min) / step;
            if (Math.Abs(ratio - Math.Round(ratio)) > 1e-6)
                return $"值 {FormatNumber(value)} 不在步进 {FormatNumber(step)} 的刻度上";
        }
        return null;
    }

    public static string FormatNumber(double value) =>
        Math.Abs(value - Math.Round(value)) < 1e-6
            ? Math.Round(value).ToString("0", System.Globalization.CultureInfo.InvariantCulture)
            : value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

    private static bool IsWhole(double v) => Math.Abs(v - Math.Round(v)) < 1e-9;

    private static JsonNode NumberNode(double v) =>
        IsWhole(v) ? JsonValue.Create((long)Math.Round(v)) : JsonValue.Create(Math.Round(v, 3));

    // ===================================================================
    // 生效时段（timewindow）：from cron 带星期，to cron 的星期恒为 *
    // ===================================================================

    /// <summary>把星期列表（1=周一…7=周日）拼成 cron 的星期字段：没给或 7 天 = 每天。</summary>
    public static string WeekDaysToCron(IEnumerable<int>? days)
    {
        if (days is null) return "*";
        var picked = days.Where(d => d is >= 1 and <= 7).Distinct().OrderBy(d => d).ToList();
        return picked.Count is 0 or 7 ? "*" : string.Join(",", picked);
    }

    /// <summary>「周一 / 周二 / 工作日 / 周末 / 每天」等 → 1–7 的星期列表；认不出来返回 null。</summary>
    public static List<int>? ParseWeekDays(JsonNode? node)
    {
        if (node is null) return null;
        var tokens = new List<string>();
        if (node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is null) continue;
                if (item is JsonValue v && v.TryGetValue<int>(out var n))
                {
                    if (n is >= 1 and <= 7) tokens.Add(n.ToString());
                    continue;
                }
                var text = item.ToString();
                tokens.AddRange(text.Split(new[] { ',', '，', '、', ' ', '/' }, StringSplitOptions.RemoveEmptyEntries));
            }
        }
        else if (node is JsonValue sv && sv.TryGetValue<string>(out var single))
        {
            tokens.AddRange(single.Split(new[] { ',', '，', '、', ' ', '/' }, StringSplitOptions.RemoveEmptyEntries));
        }
        else if (node is JsonValue nv && nv.TryGetValue<int>(out var one) && one is >= 1 and <= 7)
        {
            return new List<int> { one };
        }

        var days = new HashSet<int>();
        foreach (var raw in tokens)
        {
            var t = raw.Trim().ToLowerInvariant();
            switch (t)
            {
                case "每天" or "天天" or "每日" or "daily" or "*" or "0":
                    days.UnionWith(new[] { 1, 2, 3, 4, 5, 6, 7 });
                    continue;
                case "工作日" or "weekday" or "workdays":
                    days.UnionWith(new[] { 1, 2, 3, 4, 5 });
                    continue;
                case "周末" or "weekend" or "weekends":
                    days.UnionWith(new[] { 6, 7 });
                    continue;
            }
            var d = ParseSingleWeekDay(t);
            if (d is null) return null;
            days.Add(d.Value);
        }
        return days.Count == 0 ? null : days.OrderBy(d => d).ToList();
    }

    private static int? ParseSingleWeekDay(string t) => t switch
    {
        "1" or "周一" or "星期一" or "一" or "mon" or "monday" => 1,
        "2" or "周二" or "星期二" or "二" or "tue" or "tuesday" => 2,
        "3" or "周三" or "星期三" or "三" or "wed" or "wednesday" => 3,
        "4" or "周四" or "星期四" or "四" or "thu" or "thursday" => 4,
        "5" or "周五" or "星期五" or "五" or "fri" or "friday" => 5,
        "6" or "周六" or "星期六" or "六" or "sat" or "saturday" => 6,
        "7" or "周日" or "周天" or "星期日" or "星期天" or "日" or "天" or "sun" or "sunday" => 7,
        _ => null
    };

    /// <summary>
    /// 生效时段：from / to（HH:mm）+ 可选重复星期。开始与结束相同视为不限时段（返回 null 并给出原因）。
    /// </summary>
    public static JsonObject? BuildTimeWindow(
        int fromHour, int fromMinute, int toHour, int toMinute, IEnumerable<int>? days, out string? error)
    {
        error = null;
        if (fromHour is < 0 or > 23 || toHour is < 0 or > 23 || fromMinute is < 0 or > 59 || toMinute is < 0 or > 59)
        {
            error = "生效时段时间不对，要 HH:mm";
            return null;
        }
        if (fromHour == toHour && fromMinute == toMinute)
        {
            error = "生效时段的开始和结束时间不能相同（要全天不限时段就不要传 active_window）";
            return null;
        }
        var dayField = WeekDaysToCron(days);
        return new JsonObject
        {
            ["from"] = $"0 {fromMinute} {fromHour} * * {dayField} *",
            ["to"] = $"0 {toMinute} {toHour} * * * *",
            ["filter"] = "",
            ["extra"] = "",
            ["time_zone"] = TimeZoneId()
        };
    }

    /// <summary>生效时段 → 人话（「工作日 22:00 至 07:00」）；全天返回空串。</summary>
    public static string DescribeTimeWindow(JsonObject? tw)
    {
        if (tw is null) return "";
        var from = tw["from"]?.ToString() ?? "";
        var to = tw["to"]?.ToString() ?? "";
        var fs = from.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var ts = to.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fs.Length < 6 || ts.Length < 6) return "";
        if (!int.TryParse(fs[2], out var fh) || !int.TryParse(fs[1], out var fm)
            || !int.TryParse(ts[2], out var th) || !int.TryParse(ts[1], out var tm))
            return "";
        if (fh == 0 && fm == 0 && th == 0 && tm == 0) return "";
        var dayText = DowCronLabel(fs[5]);
        return $"{dayText} {fh:00}:{fm:00} 至 {th:00}:{tm:00}";
    }

    public static string DowCronLabel(string field)
    {
        if (string.IsNullOrWhiteSpace(field) || field == "*") return "每天";
        var days = field.Split(',')
            .Select(s => int.TryParse(s, out var d) && d is >= 1 and <= 7 ? d : 0)
            .Where(d => d > 0).Distinct().OrderBy(d => d).ToList();
        if (days.Count == 0 || days.Count == 7) return "每天";
        if (days.SequenceEqual(new[] { 1, 2, 3, 4, 5 })) return "工作日";
        if (days.SequenceEqual(new[] { 6, 7 })) return "周末";
        return "每" + string.Join("、", days.Select(d => WeekNames[d - 1]));
    }

    // ===================================================================
    // 定时触发（src=timer）。结构 2026-11-08 按真实报文实锤（scene-probe/04-scene-list.json）：
    //   {src:"timer", key:"timer.crontab", value_type:5, value:"",
    //    extra_json:{time_zone:"Asia/Shanghai"}, value_json:"0 0 6 * * * *", sc_id:12, from:0}
    // cron 为 7 段：秒 分 时 日 月 周 年；星期 1=周一 … 7=周日（米家网关同源约定）。
    // ===================================================================

    /// <summary>星期字段的特殊值：0=每天，8=工作日（周一至周五），9=周末；1–7 = 单个星期几。</summary>
    public const int DowEveryDay = 0;
    public const int DowWorkday = 8;
    public const int DowWeekend = 9;

    private static readonly string[] WeekNames = { "周一", "周二", "周三", "周四", "周五", "周六", "周日" };

    /// <summary>星期字段 → cron 片段。</summary>
    private static string DowToCron(int dow) => dow switch
    {
        DowWorkday => "1,2,3,4,5",
        DowWeekend => "6,7",
        DowEveryDay or < 0 => "*",
        >= 1 and <= 7 => dow.ToString(),
        _ => "*"
    };

    /// <summary>1–7 → 「周一…周日」。</summary>
    public static string WeekDayName(int dow) =>
        dow is >= 1 and <= 7 ? WeekNames[dow - 1] : "每天";

    /// <summary>星期字段的中文描述（不带时间）。</summary>
    private static string DowLabel(int dow) => dow switch
    {
        DowWorkday => "工作日",
        DowWeekend => "周末",
        DowEveryDay or < 0 => "每天",
        >= 1 and <= 7 => WeekNames[dow - 1],
        _ => "每天"
    };

    /// <summary>星期字段值 → 中文描述（供预览文案复用）。</summary>
    public static string DowLabelOf(int dow) => DowLabel(dow);

    /// <summary>把「时间 + 重复」拼成一条定时触发源（结构照抄真实报文）。</summary>
    public static JsonObject BuildTimerNode(int hour, int minute, int dow, int order)
    {
        hour = Math.Clamp(hour, 0, 23);
        minute = Math.Clamp(minute, 0, 59);
        var cron = $"0 {minute} {hour} * * {DowToCron(dow)} *";
        var name = $"{hour:00}:{minute:00} {DowLabel(dow)}";

        return new JsonObject
        {
            ["id"] = 0,
            ["order"] = order,
            ["src"] = "timer",
            ["key"] = "timer.crontab",
            ["extra"] = "",
            ["name"] = name,
            ["value"] = "",
            ["value_type"] = 5,
            ["extra_json"] = new JsonObject { ["time_zone"] = TimeZoneId() },
            ["value_json"] = cron,
            ["protocol_type"] = 2,
            ["sc_id"] = 12,
            ["from"] = 0,
            ["value_operation"] = 0,
            ["std_sc_id"] = "",
            ["duration"] = 0,
            ["option_ids"] = new JsonArray(),
            ["data_ver"] = 0
        };
    }

    /// <summary>定时触发：任意星期组合（周一 / 周三 / 周末…）都走这里；结构同 <see cref="BuildTimerNode"/>。</summary>
    public static JsonObject BuildTimerNodeForDays(int hour, int minute, IEnumerable<int>? days, int order)
    {
        hour = Math.Clamp(hour, 0, 23);
        minute = Math.Clamp(minute, 0, 59);
        var dayField = WeekDaysToCron(days);
        var cron = $"0 {minute} {hour} * * {dayField} *";
        var name = $"{hour:00}:{minute:00} {DowCronLabel(dayField)}";

        return new JsonObject
        {
            ["id"] = 0,
            ["order"] = order,
            ["src"] = "timer",
            ["key"] = "timer.crontab",
            ["extra"] = "",
            ["name"] = name,
            ["value"] = "",
            ["value_type"] = 5,
            ["extra_json"] = new JsonObject { ["time_zone"] = TimeZoneId() },
            ["value_json"] = cron,
            ["protocol_type"] = 2,
            ["sc_id"] = 12,
            ["from"] = 0,
            ["value_operation"] = 0,
            ["std_sc_id"] = "",
            ["duration"] = 0,
            ["option_ids"] = new JsonArray(),
            ["data_ver"] = 0
        };
    }

    /// <summary>解析已有定时触发的 cron（形态不对时回退 08:00 每天）。</summary>
    public static (int Hour, int Minute, int Dow) ParseTimerNode(JsonObject node)
    {
        var cron = node["value_json"]?.ToString();
        var seg = cron?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? Array.Empty<string>();
        if (seg.Length < 6
            || !int.TryParse(seg[2], out var hour) || hour is < 0 or > 23
            || !int.TryParse(seg[1], out var minute) || minute is < 0 or > 59)
            return (8, 0, DowEveryDay);

        var dowField = seg[5];
        var dow = dowField switch
        {
            "*" => DowEveryDay,
            "1,2,3,4,5" => DowWorkday,
            "6,7" => DowWeekend,
            _ when int.TryParse(dowField, out var d) && d is >= 1 and <= 7 => d,
            _ => DowEveryDay
        };
        return (hour, minute, dow);
    }

    /// <summary>cron → 人话（「每天 08:00」），列表副标题用。</summary>
    public static string DescribeTimerCron(string? cron)
    {
        var seg = cron?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? Array.Empty<string>();
        if (seg.Length < 6
            || !int.TryParse(seg[2], out var hour) || hour is < 0 or > 23
            || !int.TryParse(seg[1], out var minute) || minute is < 0 or > 59)
            return "按时间触发";

        var dowField = seg[5];
        if (dowField != "*" && dowField.Contains(',', StringComparison.Ordinal)
            && dowField != "1,2,3,4,5" && dowField != "6,7")
        {
            var days = dowField
                .Split(',')
                .Select(s => int.TryParse(s, out var d) && d is >= 1 and <= 7 ? WeekNames[d - 1] : null)
                .Where(s => s != null);
            return $"每周{string.Join("、", days)} {hour:00}:{minute:00}";
        }

        var dow = dowField switch
        {
            "*" => DowEveryDay,
            "1,2,3,4,5" => DowWorkday,
            "6,7" => DowWeekend,
            _ when int.TryParse(dowField, out var d) && d is >= 1 and <= 7 => d,
            _ => DowEveryDay
        };
        return $"{DowLabel(dow)} {hour:00}:{minute:00}";
    }

    /// <summary>定时触发写进 extra_json 的时区，与新建场景骨架同一套判定。</summary>
    private static string TimeZoneId()
    {
        try
        {
            return TimeZoneInfo.Local.BaseUtcOffset == TimeSpan.FromHours(8)
                ? "Asia/Shanghai"
                : TimeZoneInfo.Local.Id;
        }
        catch
        {
            return "Asia/Shanghai";
        }
    }

    private static JsonNode? ToNode(object? value) => value switch
    {
        null => null,
        bool b => JsonValue.Create(b),
        int i => JsonValue.Create(i),
        long l => JsonValue.Create(l),
        double d => JsonValue.Create(d),
        string s => JsonValue.Create(s),
        _ => JsonValue.Create(value.ToString())
    };

    /// <summary>
    /// 已有触发源的次级描述：属性触发显示「= 值」，事件触发显示筛选条件。
    /// 规格拿不到时退回 key 的原始形态，不至于空着。
    /// </summary>
    /// <summary>
    /// 安全取子节点：父节点不是对象时返回 null。
    /// 云端个别触发源的 value_json / extra_json 直接给成字符串或数字，
    /// 直接 ?["x"] 会抛 InvalidOperationException（"The node must be of type 'JsonObject'"）并崩进程。
    /// </summary>
    public static JsonNode? Sub(JsonNode? node, string key) =>
        node is JsonObject obj && obj.TryGetPropertyValue(key, out var value) ? value : null;

    public static async Task<string> DescribeAsync(MijiaClient? client, MijiaDevice? device, JsonObject node)
    {
        var key = node["key"]?.ToString() ?? "";
        var valueJson = node["value_json"];

        if (client == null || device == null)
            return valueJson is null ? key : valueJson.ToJsonString();

        DeviceSpec? spec = null;
        try { spec = await DeviceSpecService.GetAsync(client, device); }
        catch { }
        if (spec == null) return key;

        var parts = key.Split('.');
        if (parts.Length < 3) return key;

        if (parts[0] == "event" && int.TryParse(parts[1], out var siid) && int.TryParse(parts[2], out var eiid))
        {
            var attrs = Sub(Sub(valueJson, "sub_props"), "attr") as JsonArray;
            if (attrs == null || attrs.Count == 0) return "任意上报都触发";
            var labels = new List<string>();
            foreach (var a in attrs.OfType<JsonObject>())
            {
                var propKey = a["key"]?.ToString() ?? "";
                var seg = propKey.Split('.');
                if (seg.Length < 4 || !int.TryParse(seg[^2], out var s2) || !int.TryParse(seg[^1], out var p2))
                    continue;
                var def = spec.FindProp(s2, p2);
                var valText = LabelOf(def, a["value"]);
                labels.Add(string.IsNullOrEmpty(def?.Desc) ? valText : $"{def!.Desc} {valText}".Trim());
            }
            return labels.Count == 0 ? "任意上报都触发" : string.Join(" · ", labels);
        }

        if (parts[0] == "prop" && int.TryParse(parts[1], out var psiid) && int.TryParse(parts[2], out var ppiid))
        {
            var def = spec.FindProp(psiid, ppiid);
            var unit = UnitText(def?.Unit ?? "");

            // 数值比较类卡片（高于 / 低于 / 区间）：value_json 是 {min,max} 量程，直接展示 JSON 不好读，
            // 按卡片名字里的比较方向把阈值翻成人话「温度高于 28℃」
            if (valueJson is JsonObject range && range["min"] is not null && range["max"] is not null)
            {
                var minText = NodeNumber(range["min"]);
                var maxText = NodeNumber(range["max"]);
                var nm = node["name"]?.ToString() ?? "";
                var threshold = nm.Contains("高于") || nm.Contains("大于") || nm.Contains("超过") || nm.Contains("以上")
                    ? $"高于 {minText}{unit}"
                    : nm.Contains("低于") || nm.Contains("小于") || nm.Contains("不足") || nm.Contains("以下")
                        ? $"低于 {maxText}{unit}"
                        : nm.Contains("区间") || nm.Contains("之间") || nm.Contains("范围")
                            ? $"{minText}{unit}–{maxText}{unit}"
                            : $"{minText}{unit}–{maxText}{unit}";
                return string.IsNullOrEmpty(def?.Desc) ? threshold : $"{def!.Desc} {threshold}";
            }

            var text = LabelOf(def, valueJson);
            if (valueJson is JsonValue nv && nv.TryGetValue<double>(out _) && unit.Length > 0 && !text.EndsWith(unit, StringComparison.Ordinal))
                text += unit;
            if (string.IsNullOrEmpty(def?.Desc)) return key;
            // 多开开关的几路都叫「开关」：描述里带上键名，「左键 开关 = 开」才分得清
            var keyName = DeviceActionKeys.DisplayNameOf(DeviceActionKeys.ChannelNames(device, spec), psiid, ppiid);
            return $"{DeviceActionKeys.Label(keyName, def!.Desc)} = {text}";
        }

        return key;
    }

    private static string NodeNumber(JsonNode? node)
        => node is JsonValue v && v.TryGetValue<double>(out var d) ? FormatNumber(d) : node?.ToString() ?? "";

    private static string LabelOf(SpecPropertyDef? def, JsonNode? value)
    {
        if (value == null) return "";
        if (value is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) return b ? "开" : "关";
            if (v.TryGetValue<int>(out var i))
                return def?.Options.FirstOrDefault(o => o.Value == i)?.Label ?? i.ToString();
        }
        return value.ToJsonString().Trim('"');
    }
}
