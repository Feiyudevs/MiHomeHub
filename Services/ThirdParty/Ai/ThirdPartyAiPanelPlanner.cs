// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services.ThirdParty.Ai;

/// <summary>
/// 把设备真实协议字段交给对话模型，生成「绑定真实字段」的面板配置，并做严格校验。
/// 模型只负责起中文名、分组、挑控件形态；字段必须来自输入表，形态与量程也由这里按协议校正，
/// 不合法条目直接丢弃，一个都不剩时调用方回退到原有规则面板。
/// </summary>
public static class ThirdPartyAiPanelPlanner
{
    private const int MaxItems = 32;
    private const int MaxGroups = 8;
    private const int TimeoutSeconds = 35;

    private static readonly JsonSerializerOptions InputJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    private static readonly JsonSerializerOptions OutputJson = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private const string SystemPrompt = """
        你是智能家居设备面板配置器。只根据用户给出的第三方设备协议字段表生成控制面板配置，不要编造字段，也不要把只读字段做成可写控件。
        协议字段表是 JSON，每项字段含义：
        - key：设备协议原始键，只能原样引用它
        - kind：bool（布尔）/ enum（枚举）/ number（数值）/ text（文本）/ raw（原始块）
        - readable / writable：能否读取 / 能否下发
        - number 带 min / max / step / scale / unit；enum 带 options（原始字符串值）
        只输出一个严格 JSON 对象，不要 markdown 代码块，不要解释，格式：
        {"title":"面板标题","summary":"一句话说明","items":[{"field":"原始key","label":"中文名","group":"分组","widget":"switch|segmented|slider|readout","unit":"单位","options":[{"value":"原始枚举值","label":"中文名"}]}]}
        规则：
        1. field 必须原样复制字段表里的 key，每个字段最多出现一次。
        2. 控件形态：可写 bool→switch；可写 enum→segmented；可写 number 且 min<max→slider；只读字段或 text→readout；raw 字段不要输出。
        3. enum 的 options 按字段表里的顺序补全，value 原样来自字段 options，label 用简短中文（如开/关、制热/制冷/自动）。
        4. label 用简短中文（不超过 8 个字），不要带品牌或字段 key。
        5. group 用 2–5 个中文分组，按使用逻辑聚合（如「常用控制」「运行状态」「环境读数」），优先放常用控制。
        6. readout 只挑有意义的读数，不要把所有原始字段都塞进去；总数不超过 24 项。
        7. number 的 unit 优先沿用字段自带单位，没有就按语义判断；不要自己改 min/max/scale。
        """;

    /// <summary>是否具备运行条件：功能开关开着，并且小爱管家已经配置好对话模型。</summary>
    public static bool Available =>
        AiConfigStore.IsFeatureEnabled(AiFeatures.ThirdPartyAiPanel) && AiConfigStore.IsConfigured;

    /// <summary>调用对话模型生成方案；失败或模型输出不合法返回 null。</summary>
    public static async Task<ThirdPartyAiPanelPlan?> GenerateAsync(
        ThirdPartyProtocolSheet sheet, CancellationToken ct = default)
    {
        if (!Available || sheet.Fields.Count == 0) return null;

        var current = AiConfigStore.Current;
        var config = new AiProviderConfig
        {
            Preset = current.Preset,
            Protocol = AiProtocols.Normalize(current.Protocol),
            BaseUrl = current.BaseUrl,
            ApiKey = current.ApiKey,
            Model = current.Model,
            Temperature = 0.2,
            // 推理型模型会先输出思考过程，给足预算，避免正文被截断成半截 JSON
            MaxTokens = 4096,
        };

        // 给输入瘦身：字段描述已经够用，当前值只截短做语义提示
        var input = new ThirdPartyProtocolSheet
        {
            Brand = sheet.Brand,
            BrandLabel = sheet.BrandLabel,
            Category = sheet.Category,
            TypeName = sheet.TypeName,
            Model = sheet.Model,
            DeviceName = Trim(sheet.DeviceName, 24),
            Fields = sheet.Fields.Select(f => new ThirdPartyFieldInfo
            {
                Key = f.Key,
                Name = Trim(f.Name, 32),
                Kind = f.Kind,
                Readable = f.Readable,
                Writable = f.Writable,
                Min = f.Min,
                Max = f.Max,
                Step = f.Step,
                Scale = f.Scale,
                Unit = f.Unit,
                Options = f.Options,
                CurrentValue = Trim(f.CurrentValue, 60),
            }).ToList(),
        };

        var user = "设备协议字段表：\n" + JsonSerializer.Serialize(input, InputJson);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));
        AiChatReply reply;
        try
        {
            reply = await AiClient.ChatAsync(
                config,
                [AiChatMessage.System(SystemPrompt), AiChatMessage.User(user)],
                timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        if (!reply.Ok) return null;
        var raw = ParseJson(reply.Content);
        return raw is null ? null : Validate(raw, sheet);
    }

    /// <summary>从模型回复里截出 JSON 对象（兼容 markdown 代码块与前后解释文字）。</summary>
    public static ThirdPartyAiPanelPlan? ParseJson(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        var text = content.Trim();
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            var plan = JsonSerializer.Deserialize<ThirdPartyAiPanelPlan>(
                text[start..(end + 1)], OutputJson);
            return plan;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 按协议字段表校正模型输出：未知字段丢弃、控件形态按字段能力重定、
    /// 枚举选项只认协议原值、数字量程与单位沿用协议。通过全部校验的条目才保留。
    /// </summary>
    public static ThirdPartyAiPanelPlan? Validate(ThirdPartyAiPanelPlan? raw, ThirdPartyProtocolSheet sheet)
    {
        if (raw?.Items is null || raw.Items.Count == 0) return null;

        var byKey = new Dictionary<string, ThirdPartyFieldInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in sheet.Fields)
            if (!string.IsNullOrWhiteSpace(field.Key)) byKey[field.Key] = field;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = new List<ThirdPartyAiPanelItem>();
        foreach (var candidate in raw.Items)
        {
            if (candidate is null || items.Count >= MaxItems) continue;
            var key = (candidate.Field ?? "").Trim();
            if (key.Length == 0 || !byKey.TryGetValue(key, out var field)) continue;
            if (!seen.Add(field.Key)) continue;

            var kind = (field.Kind ?? "").Trim().ToLowerInvariant();
            var widget = kind switch
            {
                "bool" => field.Writable ? "switch" : "readout",
                "enum" => field.Writable && field.Options.Count > 0 ? "segmented" : "readout",
                "number" => field.Writable && field.Max > field.Min ? "slider" : "readout",
                "text" => "readout",
                _ => "",
            };
            // raw / 未知形态没有安全的面板展示方式，直接丢弃（调试区仍能看到原始值）
            if (widget.Length == 0) continue;
            // 既不可读也不可写的字段没有意义
            if (!field.Readable && !field.Writable) continue;

            var label = Clean(candidate.Label, 8);
            if (label.Length == 0) label = Clean(field.Name, 8);
            if (label.Length == 0) label = Clean(field.Key, 8);

            var group = Clean(candidate.Group, 8);
            if (group.Length == 0) group = field.Writable ? "控制" : "状态";

            var unit = "";
            if (kind == "number")
            {
                var suggested = Clean(candidate.Unit, 4);
                unit = suggested.Length > 0 ? suggested : field.Unit;
            }

            var options = new List<ThirdPartyAiPanelOption>();
            if (kind == "enum")
            {
                var suggested = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var option in candidate.Options ?? new List<ThirdPartyAiPanelOption>())
                {
                    var value = (option?.Value ?? "").Trim();
                    if (value.Length == 0) continue;
                    var optionLabel = Clean(option?.Label, 8);
                    if (optionLabel.Length > 0) suggested.TryAdd(value, optionLabel);
                }

                foreach (var value in field.Options)
                {
                    var optionLabel = suggested.GetValueOrDefault(value) ?? Clean(value, 8);
                    options.Add(new ThirdPartyAiPanelOption { Value = value, Label = optionLabel });
                }
            }

            items.Add(new ThirdPartyAiPanelItem
            {
                Field = field.Key,
                Label = label,
                Group = group,
                Widget = widget,
                Unit = unit,
                Options = options,
            });
        }

        if (items.Count == 0) return null;

        // 分组上限：超出的并进最后一个分组，避免模型铺出十几个分组
        var groups = new List<string>();
        foreach (var item in items)
            if (!groups.Contains(item.Group, StringComparer.Ordinal)) groups.Add(item.Group);
        if (groups.Count > MaxGroups)
        {
            var kept = groups.Take(MaxGroups - 1).ToList();
            var tail = groups[^1];
            foreach (var item in items)
                if (!kept.Contains(item.Group, StringComparer.Ordinal)) item.Group = tail;
        }

        var fallbackTitle = string.IsNullOrWhiteSpace(sheet.TypeName) ? sheet.Category : sheet.TypeName;
        return new ThirdPartyAiPanelPlan
        {
            Title = Clean(raw.Title, 12) is { Length: > 0 } title ? title : $"{fallbackTitle}面板",
            Summary = Clean(raw.Summary, 60),
            Items = items,
        };
    }

    private static string Clean(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var single = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return single.Length <= max ? single : single[..max];
    }

    private static string Trim(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Length <= max ? text : text[..max];
    }
}