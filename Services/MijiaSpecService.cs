// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 从公开 MIoT 规格站(miot-spec.org)按设备 spec_type 拉取属性定义，解析出空调控制参数。
/// 空调各型号属性布局差异大（温度 piid、模式取值、风速服务各不相同），必须按规格驱动。
/// 按 spec_type 缓存，避免每次开抽屉重复请求；通用属性/开关通道走 <see cref="DeviceSpecService"/>。
/// </summary>
public static class MijiaSpecService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly Dictionary<string, AcControlSchema> Cache = new();

    public static async Task<AcControlSchema?> GetAcSchemaAsync(string specType)
    {
        if (string.IsNullOrEmpty(specType)) return null;
        lock (Cache)
        {
            if (Cache.TryGetValue(specType, out var hit)) return hit;
        }

        var schema = new AcControlSchema();
        try
        {
            // 官方枚举表先就绪，空调模式/风速档位才能拿到官方中文；最多等 3 秒，慢网不阻塞面板
            try { await MiotStdLib.EnsureLoadedAsync().WaitAsync(TimeSpan.FromSeconds(3)); }
            catch { /* 标准库没就绪就用静态词表兜底，不阻塞空调面板 */ }
            var url = "http://miot-spec.org/miot-spec-v2/instance?type=" + Uri.EscapeDataString(specType);
            var json = await Http.GetStringAsync(url);
            using var doc = JsonDocument.Parse(json);
            var services = doc.RootElement.GetProperty("services");

            JsonElement? air = null, ir = null, fan = null;
            foreach (var s in services.EnumerateArray())
            {
                var t = s.GetProperty("type").GetString() ?? "";
                if (t.Contains(":service:air-conditioner:", StringComparison.Ordinal)) air = s;
                else if (t.Contains(":service:ir-aircondition-control:", StringComparison.Ordinal)) ir = s;
                else if (t.Contains(":service:fan-control:", StringComparison.Ordinal)) fan = s;
            }

            // 标准空调服务优先；红外遥控器类（小爱音箱红外）只有 ir-aircondition-control 服务
            var airSvc = air ?? ir;

            if (airSvc is { } airSvcEl)
            {
                var airSvcType = airSvcEl.GetProperty("type").GetString();
                schema.ModeSiid = airSvcEl.GetProperty("iid").GetInt32();
                schema.TempSiid = airSvcEl.GetProperty("iid").GetInt32();
                foreach (var p in airSvcEl.GetProperty("properties").EnumerateArray())
                {
                    var type = p.GetProperty("type").GetString() ?? "";
                    var piid = p.GetProperty("iid").GetInt32();
                    if (type.Contains(":property:mode:", StringComparison.Ordinal)
                        || type.Contains(":property:ir-mode:", StringComparison.Ordinal))
                    {
                        schema.ModePiid = piid;
                        FillAcModes(p, schema.Modes, airSvcType);
                    }
                    else if (type.Contains(":property:target-temperature:", StringComparison.Ordinal)
                             || type.Contains(":property:ir-temperature:", StringComparison.Ordinal))
                    {
                        schema.TempPiid = piid;
                        if (p.TryGetProperty("value-range", out var vr) && vr.ValueKind == JsonValueKind.Array)
                        {
                            var arr = vr.EnumerateArray().ToList();
                            if (arr.Count >= 3)
                            {
                                schema.TempMin = arr[0].GetDouble();
                                schema.TempMax = arr[1].GetDouble();
                                schema.TempStep = arr[2].GetDouble();
                            }
                        }
                    }
                }

                // 红外类空调风速只有升/降动作，没有档位属性
                if (airSvcEl.TryGetProperty("actions", out var actions) && actions.ValueKind == JsonValueKind.Array)
                {
                    foreach (var a in actions.EnumerateArray())
                    {
                        var aiid = a.GetProperty("iid").GetInt32();
                        var name = ActionName(a);
                        if (name == "fan-speed-up")
                        {
                            schema.HasFanActions = true;
                            schema.FanUpSiid = airSvcEl.GetProperty("iid").GetInt32();
                            schema.FanUpAiid = aiid;
                        }
                        else if (name == "fan-speed-down")
                        {
                            schema.HasFanActions = true;
                            schema.FanDownSiid = airSvcEl.GetProperty("iid").GetInt32();
                            schema.FanDownAiid = aiid;
                        }
                    }
                }
            }

            if (fan is { } fanSvc)
            {
                schema.FanSiid = fanSvc.GetProperty("iid").GetInt32();
                foreach (var p in fanSvc.GetProperty("properties").EnumerateArray())
                {
                    var type = p.GetProperty("type").GetString() ?? "";
                    if (type.Contains(":property:fan-level:", StringComparison.Ordinal))
                    {
                        schema.FanPiid = p.GetProperty("iid").GetInt32();
                        FillOptions(p, schema.Fans, fanSvc.GetProperty("type").GetString(), "fan-level");
                    }
                }
            }

            // 至少要有目标温度 piid，且模式 / 档位属性 / 升档动作任一项可用，才视为有效
            schema.Valid = schema.TempPiid > 0 && (schema.ModePiid > 0 || schema.FanPiid > 0 || schema.HasFanActions);

            lock (Cache) Cache[specType] = schema;
            return schema;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>从动作 urn 取短名（fan-speed-up / turn-on …），urn 形如 urn:miot-spec-v2:action:fan-speed-up:0000281B:…。</summary>
    private static string ActionName(JsonElement act) =>
        act.TryGetProperty("type", out var t) && t.GetString() is { } type
            ? type.Split(':').ElementAtOrDefault(3) ?? ""
            : "";

    /// <summary>空调模式枚举：红外规格只带英文 description，优先查官方枚举表，再走固定中文化（Fan 是送风而非风扇）。</summary>
    private static void FillAcModes(JsonElement prop, List<AcOptionItem> into, string? serviceType)
    {
        if (!prop.TryGetProperty("value-list", out var vl) || vl.ValueKind != JsonValueKind.Array) return;
        var propName = (prop.TryGetProperty("type", out var pt) ? pt.GetString() ?? "" : "")
            .Split(':').ElementAtOrDefault(3) ?? "mode";
        foreach (var item in vl.EnumerateArray())
        {
            var value = item.GetProperty("value").GetInt32();
            var desc = item.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
            var raw = !SpecZh.RawEnglish && item.TryGetProperty("comment", out var c) && c.GetString() is { Length: > 0 } s ? s : desc;
            var official = MiotStdLib.Value(serviceType, propName, desc);
            into.Add(new AcOptionItem { Value = value, Label = AcModeLabel(value, raw, official) });
        }
    }

    private static string AcModeLabel(int value, string raw, string? official)
    {
        if (!string.IsNullOrWhiteSpace(official)) return official;
        var key = raw.Trim().ToLowerInvariant();
        switch (key)
        {
            case "auto": return "自动";
            case "cool": return "制冷";
            case "dry": return "除湿";
            case "heat": return "制热";
            case "fan": return "送风";
        }
        var localized = SpecZh.LocalizeValue(raw);
        return string.IsNullOrWhiteSpace(localized)
            ? (SpecZh.Disabled ? $"Mode {value}" : $"模式{value}")
            : localized;
    }

    /// <summary>解析 value-list 为可选段：官方枚举表 → 中文 comment → description（英文的按词表翻中文）。</summary>
    private static void FillOptions(JsonElement prop, List<AcOptionItem> into, string? serviceType, string propertyName)
    {
        if (!prop.TryGetProperty("value-list", out var vl) || vl.ValueKind != JsonValueKind.Array) return;
        foreach (var item in vl.EnumerateArray())
        {
            var value = item.GetProperty("value").GetInt32();
            var desc = item.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
            var raw = !SpecZh.RawEnglish && item.TryGetProperty("comment", out var c) && c.GetString() is { Length: > 0 } s ? s : desc;
            var official = MiotStdLib.Value(serviceType, propertyName, desc);
            var label = official ?? (string.IsNullOrWhiteSpace(raw)
                ? (SpecZh.Disabled ? $"Level {value}" : $"档{value}")
                : SpecZh.LocalizeValue(raw));
            into.Add(new AcOptionItem { Value = value, Label = label });
        }
    }
}
