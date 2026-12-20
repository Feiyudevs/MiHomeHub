// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 体检与排障工具：audit_home 只读本地快照做全屋体检；diagnose_device 给单台设备做故障诊断。
/// 这两支不写任何东西，结论完全由本地规则算出，模型只负责转述和引导下一步操作。
/// </summary>
public static partial class AiHomeTools
{
    /// <summary>audit_home：返回摘要统计 + 按严重程度排好的发现列表。</summary>
    private static AiToolResult AuditHomeTool(AiToolCall call, AiToolContext ctx)
    {
        var args = ParseArgs(call.ArgumentsJson);
        var focus = ReadString(args, "focus");
        var snapshot = ctx.Snapshot;
        var findings = HomeAudit.Analyze(snapshot);
        if (focus is "devices" or "device")
            findings = findings.Where(f => f.Category == "device").ToList();
        else if (focus is "scenes" or "scene")
            findings = findings.Where(f => f.Category is "scene" or "coverage").ToList();

        var real = snapshot.Devices.Where(HomeAudit.IsRealDevice).ToList();
        var rows = new JsonArray();
        foreach (var finding in findings)
        {
            rows.Add(new JsonObject
            {
                ["category"] = finding.Category,
                ["severity"] = finding.Severity,
                ["title"] = finding.Title,
                ["detail"] = finding.Detail,
                ["suggestion"] = finding.Suggestion,
            });
        }

        var result = new JsonObject
        {
            ["summary"] = new JsonObject
            {
                ["home"] = snapshot.HomeName,
                ["devices"] = real.Count,
                ["online"] = real.Count(d => d.IsOnline),
                ["offline"] = real.Count(d => !d.IsOnline),
                ["scenes"] = snapshot.Scenes.Count(s => !s.IsAutomation),
                ["automations"] = snapshot.Scenes.Count(s => s.IsAutomation),
                ["disabledAutomations"] = snapshot.Scenes.Count(s => s.IsAutomation && !s.Enable),
            },
            ["findingCount"] = findings.Count,
            ["findings"] = rows,
        };
        if (findings.Count == 0)
            result["note"] = "按本地清单和场景检查，没有发现问题。需要健康读数可再对关键设备调 get_device_states。";
        return new AiToolResult(call.Id, call.Name, true, result.ToJsonString(Json));
    }

    /// <summary>diagnose_device：在线状态、实时读数、同房间设备、电量耗材、关联场景与排查提示。</summary>
    private static async Task<AiToolResult> DiagnoseDeviceAsync(AiToolCall call, AiToolContext ctx, CancellationToken ct)
    {
        var args = ParseArgs(call.ArgumentsJson);
        var name = ReadString(args, "name");
        if (name.Length == 0) return AiToolResult.Fail(call, "缺少 name");

        var matches = ResolveDevices(ctx.Snapshot.Devices, name, ctx.UserText);
        if (matches.Count == 0)
        {
            var nearby = ctx.Snapshot.Devices
                .Where(HomeAudit.IsRealDevice)
                .OrderBy(d => d.RoomName, StringComparer.CurrentCulture)
                .ThenBy(d => d.Name, StringComparer.CurrentCulture)
                .Take(10)
                .Select(DeviceLabel)
                .ToList();
            return AiToolResult.Fail(call,
                new JsonObject
                {
                    ["error"] = $"没找到「{name}」，先用 list_devices 看设备名，或问用户是哪一台",
                    ["devices"] = new JsonArray(nearby.Select(n => (JsonNode?)n).ToArray()),
                }.ToJsonString(Json));
        }
        if (matches.Count > 1)
        {
            return AiToolResult.Fail(call,
                $"「{name}」匹配到 {matches.Count} 台：{string.Join("、", matches.Select(DeviceLabel))}，先让用户确认是哪一台，或用「房间+设备名」再调一次");
        }

        var device = matches[0];
        var room = RoomKey(device.RoomName);
        var peers = ctx.Snapshot.Devices
            .Where(d => HomeAudit.IsRealDevice(d) && !ReferenceEquals(d, device))
            .Where(d => RoomKey(d.RoomName) == room && room.Length > 0)
            .ToList();
        var relatedScenes = HomeAudit.SceneNamesForDevice(ctx.Snapshot.Scenes, device);

        var consumables = new JsonArray();
        foreach (var item in device.Consumables)
        {
            consumables.Add(new JsonObject
            {
                ["name"] = item.Desc,
                ["percent"] = item.Percent,
                ["low"] = item.IsLow,
                ["isBattery"] = item.IsBattery,
            });
        }

        JsonObject? values = null;
        string? readError = null;
        if (device.IsOnline && ctx.Client() is { } client)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                values = await ReadKeyValuesAsync(client, device).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                readError = ex.Message;
            }
        }

        var peersOnline = peers.Count(p => p.IsOnline);
        var peersOffline = peers.Where(p => !p.IsOnline).Select(p => p.Name).ToList();

        var hints = HomeAudit.DiagnosisHints(device, peers, relatedScenes.Count);
        var result = new JsonObject
        {
            ["device"] = new JsonObject
            {
                ["name"] = device.Name,
                ["room"] = device.RoomName,
                ["type"] = TypeLabel(device),
                ["online"] = device.IsOnline,
                ["lock"] = device.IsLockLike,
            },
            ["values"] = values,
            ["consumables"] = consumables,
            ["roomPeers"] = new JsonObject
            {
                ["total"] = peers.Count,
                ["online"] = peersOnline,
                ["offlineCount"] = peersOffline.Count,
                ["offline"] = new JsonArray(peersOffline.Take(8).Select(n => (JsonNode?)n).ToArray()),
            },
            ["relatedScenes"] = new JsonArray(relatedScenes.Take(10).Select(n => (JsonNode?)n).ToArray()),
            ["hints"] = new JsonArray(hints.Select(h => (JsonNode?)h).ToArray()),
        };
        if (readError is not null) result["readError"] = readError;
        return new AiToolResult(call.Id, call.Name, true, result.ToJsonString(Json));
    }
}
