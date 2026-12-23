// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MiHomeHub.Models;

namespace MiHomeHub.Services.ThirdParty.Ai;

/// <summary>
/// 把 AI 返回的面板方案落成一份只供详情页展示的 <see cref="DeviceSpec"/>：
/// 属性名统一加 <c>ai-</c> 前缀，避免被当成电源 / 灯 / 窗帘等核心语义重算设备能力；
/// 读写仍用字段表里登记的真实 siid/piid，由 <see cref="ThirdPartyHub"/> 翻回品牌命令。
/// </summary>
public static class ThirdPartyAiSpecBuilder
{
    public static DeviceSpec? Build(ThirdPartyProtocolSheet sheet, ThirdPartyAiPanelPlan plan)
    {
        if (plan.Items.Count == 0) return null;
        var fields = new Dictionary<string, ThirdPartyFieldInfo>(System.StringComparer.Ordinal);
        foreach (var field in sheet.Fields)
        {
            if (field.Siid > 0 && field.Piid > 0) fields[field.Key] = field;
        }

        var spec = new DeviceSpec { AiGenerated = true };
        var used = new HashSet<(int Siid, int Piid)>();
        foreach (var item in plan.Items)
        {
            if (!fields.TryGetValue(item.Field, out var field)) continue;
            if (!used.Add((field.Siid, field.Piid))) continue;

            var isBool = field.Kind == "bool";
            var isNumber = field.Kind == "number";
            var isEnum = field.Kind == "enum";
            var options = new List<SpecOptionDef>();
            if (isEnum)
            {
                foreach (var opt in item.Options)
                {
                    if (!int.TryParse(opt.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
                        continue;
                    options.Add(new SpecOptionDef
                    {
                        Value = value,
                        Label = string.IsNullOrWhiteSpace(opt.Label) ? value.ToString(CultureInfo.InvariantCulture) : opt.Label.Trim(),
                        RawLabel = opt.Value,
                    });
                }
            }

            var isSlider = isNumber && field.Writable && item.Widget == "slider" && field.Max > field.Min;
            spec.Properties.Add(new SpecPropertyDef
            {
                Siid = field.Siid,
                Piid = field.Piid,
                Name = $"ai-{field.Key}",
                Desc = string.IsNullOrWhiteSpace(item.Label) ? field.Name : item.Label.Trim(),
                RawDesc = field.Name,
                ServiceName = "ai-panel",
                ServiceDesc = string.IsNullOrWhiteSpace(item.Group) ? "AI 优化" : item.Group.Trim(),
                Format = isBool ? "bool" : isNumber ? "double" : "int",
                Readable = true,
                Writable = field.Writable && item.Widget != "readout",
                Min = field.Min,
                Max = field.Max,
                Step = field.Step <= 0 ? 1 : field.Step,
                HasRange = isSlider,
                PreferStepper = isNumber && field.PreferStepper,
                Options = options,
                Unit = string.IsNullOrWhiteSpace(item.Unit) ? field.Unit : item.Unit.Trim(),
            });
        }

        return spec.Properties.Count == 0 ? null : spec;
    }
}