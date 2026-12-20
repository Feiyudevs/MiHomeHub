// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 拍照识型号：模型从照片 / 铭牌认出型号编码或设备名称后，用 lookup_device_model
/// 先在家里的设备清单里找同型号 / 同名设备（带真实名称、在线状态与可写属性），
/// 找不到再查米家公开 MIoT 规格库。只读，不写任何东西。
/// </summary>
public static partial class AiHomeTools
{
    /// <summary>lookup_device_model：按型号 / 名称反查设备与米家规格。</summary>
    private static async Task<AiToolResult> LookupDeviceModelAsync(AiToolCall call, AiToolContext ctx, CancellationToken ct)
    {
        var args = ParseArgs(call.ArgumentsJson);
        var rawModel = ReadString(args, "model");
        var query = ReadString(args, "query");
        var model = MiotModelCatalog.NormalizeModel(rawModel);
        if (model.Length == 0 && query.Length == 0)
            return AiToolResult.Fail(call, "缺少 model 或 query：把照片里读到的型号编码（或设备名称 / 品类）传进来");

        var client = ctx.Client();

        // 1. 先在家里的设备清单里找：型号精确 / 包含优先，其次按名称或品类解析（和用户说话时的解析规则一致）
        var local = new List<MijiaDevice>();
        if (model.Length > 0)
        {
            local = ctx.Snapshot.Devices
                .Where(d => HomeAudit.IsRealDevice(d) && ModelMatches(d.Model, model))
                .ToList();
        }
        if (local.Count == 0 && query.Length > 0)
            local = ResolveDevices(ctx.Snapshot.Devices, query, ctx.UserText)
                .Where(HomeAudit.IsRealDevice)
                .ToList();
        if (local.Count > 0)
            return await LocalModelResultAsync(call, ctx, client, local, rawModel, ct).ConfigureAwait(false);

        // 2. 本地没有：按型号查米家公开 MIoT 规格库
        if (model.Length == 0)
        {
            return AiToolResult.Fail(call,
                $"你家设备清单里没找到「{query}」；要查公开规格库，需要铭牌上的型号编码（一般形如 lumi.xxx.yyy 或 xiaomi.xxx.yyy）");
        }

        var entries = await MiotModelCatalog.FindAsync(model, ct).ConfigureAwait(false);
        if (entries.Count == 0)
        {
            return AiToolResult.Fail(call,
                $"你家设备清单里没有型号「{rawModel}」，米家公开规格库里也没找到。先确认型号是不是抄完整了（一般形如 lumi.xxx.yyy / xiaomi.xxx.yyy）；看不清就请用户重拍一张铭牌特写，不要把猜测当型号");
        }

        try { await MiotStdLib.EnsureLoadedAsync().WaitAsync(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch { /* 标准库没就绪时品类留空，不影响规格 */ }

        var chosen = entries[0];
        var spec = await DeviceSpecService.GetByPublicTypeAsync(chosen.Type).ConfigureAwait(false);
        var result = new JsonObject
        {
            ["source"] = "miot-spec",
            ["model"] = chosen.Model,
            ["specType"] = chosen.Type,
            ["category"] = MiotStdLib.Device(chosen.Type) ?? "",
            ["inHome"] = false,
        };
        if (entries.Count > 1)
        {
            result["candidates"] = new JsonArray(entries
                .Select(e => (JsonNode?)new JsonObject
                {
                    ["model"] = e.Model,
                    ["category"] = MiotStdLib.Device(e.Type) ?? "",
                })
                .ToArray());
        }
        if (spec is not null)
        {
            result["controls"] = BuildControlsArray(spec, limit: 16);
            var actions = BuildActionsArray(spec);
            if (actions.Count > 0) result["actions"] = actions;
        }
        else
        {
            result["note"] = "公开规格库里查到了型号，但规格内容没拉下来（网络或规格站问题），不要编造可写属性";
        }
        if (spec is not null && spec.Properties.All(p => !p.Writable))
            result["note"] = "这个型号没有可写属性：它可能是只读传感器，或者规格里没声明可控项";
        result["hint"] = "这是米家公开规格库里的型号资料，不是你家清单里的设备；要控制它得先在米家 App 里添加这台设备";
        return new AiToolResult(call.Id, call.Name, true, result.ToJsonString(Json));
    }

    /// <summary>家里有同型号 / 同名设备：逐台给真实名称、房间、在线状态和可写属性（在线且已登录时读规格）。</summary>
    private static async Task<AiToolResult> LocalModelResultAsync(
        AiToolCall call, AiToolContext ctx, MijiaClient? client, List<MijiaDevice> matches,
        string rawModel, CancellationToken ct)
    {
        var rows = new JsonArray();
        var notes = new List<string>();
        foreach (var device in matches.Take(3))
        {
            ct.ThrowIfCancellationRequested();
            var row = new JsonObject
            {
                ["name"] = device.Name,
                ["room"] = device.RoomName,
                ["type"] = TypeLabel(device),
                ["online"] = device.IsOnline,
                ["model"] = device.Model,
                ["lock"] = device.IsLockLike,
            };

            if (client is null)
            {
                if (!notes.Contains("还没登录米家，读不到可写属性")) notes.Add("还没登录米家，读不到可写属性");
            }
            else
            {
                try
                {
                    var spec = await DeviceSpecService.GetAsync(client, device).ConfigureAwait(false);
                    if (spec is not null)
                    {
                        row["controls"] = BuildControlsArray(spec, limit: 16);
                        var actions = BuildActionsArray(spec);
                        if (actions.Count > 0) row["actions"] = actions;
                    }
                    else if (!notes.Contains("有设备读不到规格，可让它先查 get_device_controls"))
                    {
                        notes.Add("有设备读不到规格，可让它先查 get_device_controls");
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (!notes.Contains($"读规格失败：{ex.Message}")) notes.Add($"读规格失败：{ex.Message}");
                }
            }
            rows.Add(row);
        }

        var result = new JsonObject
        {
            ["source"] = "home",
            ["inHome"] = true,
            ["matchedModel"] = rawModel,
            ["matches"] = rows,
        };
        if (matches.Count > 3) result["truncated"] = true;
        if (notes.Count > 0) result["note"] = string.Join("；", notes);
        result["hint"] = "这是你自己家里的设备，可以直接用设备名读状态或控制；门锁不代开不代关";
        return new AiToolResult(call.Id, call.Name, true, result.ToJsonString(Json));
    }

    /// <summary>型号比对：两边都归一化后完全相等或互相包含（型号抄短 / 抄多个后缀都能对上）。</summary>
    internal static bool ModelMatches(string? deviceModel, string normalizedKey)
    {
        var m = MiotModelCatalog.NormalizeModel(deviceModel);
        if (m.Length == 0 || normalizedKey.Length == 0) return false;
        if (m == normalizedKey) return true;
        if (m.Length >= 4 && normalizedKey.Contains(m, StringComparison.Ordinal)) return true;
        return m.Contains(normalizedKey, StringComparison.Ordinal);
    }

    /// <summary>可写属性压成一份短表：和 get_device_controls 同一套字段，模型读起来不用换脑子。</summary>
    private static JsonArray BuildControlsArray(DeviceSpec spec, int limit)
    {
        var rows = new JsonArray();
        var writable = spec.Properties
            .Where(p => p.Writable)
            .OrderByDescending(p => p.IsBool)
            .ThenByDescending(p => p.Options.Count > 0)
            .Take(limit);
        foreach (var prop in writable)
        {
            var row = new JsonObject
            {
                ["name"] = string.IsNullOrWhiteSpace(prop.Desc) ? prop.Name : prop.Desc,
                ["kind"] = prop.IsBool ? "开关" : prop.Options.Count > 0 ? "枚举" : prop.Format == "string" ? "文本" : "数值",
                ["unit"] = string.IsNullOrWhiteSpace(prop.Unit) ? null : prop.Unit,
            };
            if (prop.HasRange) row["range"] = $"{prop.Min}-{prop.Max}";
            if (prop.Step > 1) row["step"] = prop.Step;
            if (prop.IsBool && FindToggleActionForProp(spec, prop) is not null) row["canToggle"] = true;
            if (prop.Options.Count > 0)
                row["options"] = new JsonArray(prop.Options.Take(12).Select(o => (JsonNode?)o.Label).ToArray());
            rows.Add(row);
        }
        return rows;
    }

    private static JsonArray BuildActionsArray(DeviceSpec spec)
        => new(spec.Actions
            .Take(12)
            .Select(a => (JsonNode?)(string.IsNullOrWhiteSpace(a.Desc) ? a.Name : a.Desc))
            .ToArray());
}
