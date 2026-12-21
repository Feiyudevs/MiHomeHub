// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Services.ThirdParty;
using MiHomeHub.Services.ThirdParty.Roborock;

namespace MiHomeHub.Services.Diagnostics;

/// <summary>
/// 石头本地协议只读探针：<c>MiHomeHub.exe --probe roborock [--host=IP] [--seconds=3]</c>。
/// <para>
/// 用凭据库里已登录的设备逐台握手 + <c>get_status</c>，<b>不下发任何动作命令</b>；
/// 落盘含 IP / 协议版本（1.0 或 L01）/ 握手与非对称细节 / 完整状态字段 / 收发包 hex。
/// 现场遇到「登录成功但读不到状态」时，先看这份里握手用了哪一代、是否 CRC 校验通过。
/// </para>
/// </summary>
internal static class RoborockProbe
{
    public static async Task RunAsync(string? host, int windowSeconds)
    {
        try { Console.OutputEncoding = System.Text.Encoding.UTF8; }
        catch (IOException) { /* 控制台重定向时不能改编码，中文照样能落盘 */ }

        var total = Stopwatch.StartNew();
        var payload = new JsonObject
        {
            ["generatedAt"] = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
            ["brand"] = "roborock",
            ["windowSeconds"] = windowSeconds,
            ["manualHost"] = host ?? "",
        };

        var map = ThirdPartyCredentialStore.Load("roborock");
        var duids = (map.TryGetValue("devices", out var raw) ? raw : "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        payload["loggedIn"] = map.ContainsKey("token");
        payload["storedDevices"] = duids.Count;

        var devices = new JsonArray();
        var traces = new JsonArray();

        try
        {
            Console.WriteLine($"监听石头广播（{windowSeconds} 秒）…");
            var ips = await RoborockProvider.DiscoverIpsAsync(TimeSpan.FromSeconds(windowSeconds), CancellationToken.None);
            Console.WriteLine($"解出 {ips.Count} 台设备的局域网地址");

            foreach (var duid in duids)
            {
                var localKey = map.TryGetValue($"key:{duid}", out var key) ? key : "";
                var pv = map.TryGetValue($"pv:{duid}", out var savedPv) ? savedPv : "";
                var ip = !string.IsNullOrWhiteSpace(host)
                    ? host.Trim()
                    : ips.TryGetValue(duid, out var found)
                        ? found
                        : (map.TryGetValue($"ip:{duid}", out var savedIp) ? savedIp : "");

                var item = new JsonObject
                {
                    ["duid"] = duid,
                    ["name"] = map.TryGetValue($"name:{duid}", out var name) ? name : "",
                    ["model"] = map.TryGetValue($"model:{duid}", out var model) ? model : "",
                    ["pv"] = pv,
                    ["ip"] = ip,
                    ["hasLocalKey"] = localKey.Length > 0,
                };

                if (localKey.Length == 0 || ip.Length == 0)
                {
                    item["query"] = "not-run";
                    item["note"] = localKey.Length == 0 ? "凭据库里没有 localKey（先登录一次）" : "没有发现 IP";
                    devices.Add(item);
                    continue;
                }

                using var client = new RoborockLocalClient(ip, localKey, pv);
                try
                {
                    var result = await client.GetStatusAsync(CancellationToken.None);
                    var snapshot = RoborockStatus.FromGetStatus(result);
                    item["query"] = "ok";
                    item["negotiatedVersion"] = client.Version;
                    item["state"] = new JsonObject
                    {
                        ["online"] = snapshot.Online,
                        ["running"] = snapshot.Running,
                        ["status"] = snapshot.Status,
                        ["battery"] = snapshot.BatteryPercent,
                        ["fan"] = snapshot.FanLevel,
                        ["water"] = snapshot.WaterLevel,
                        ["mop"] = snapshot.MopMode,
                    };
                    // 能力表靠三条扩展命令补齐：耗材 / 勿扰 / 固件能力位。
                    // 真机核对时看这一段就知道界面上会出哪几行控件
                    if (snapshot.Vacuum is { } capability)
                    {
                        await RoborockCapabilityReader.FillAsync(client, capability, CancellationToken.None);
                        RoborockStatus.Describe(capability);
                        var consumables = new JsonArray();
                        foreach (var consumable in capability.Consumables)
                            consumables.Add(new JsonObject
                            {
                                ["name"] = consumable.Name,
                                ["percent"] = consumable.Percent,
                            });
                        item["capability"] = new JsonObject
                        {
                            ["fan"] = capability.HasFan,
                            ["water"] = capability.HasWater,
                            ["mop"] = capability.HasMop,
                            ["dock"] = capability.HasDock,
                            ["dry"] = capability.HasDry,
                            ["dnd"] = capability.HasDnd,
                            ["dndEnabled"] = capability.DndEnabled,
                            ["dndWindow"] = $"{capability.DndStartHour:00}:{capability.DndStartMinute:00}-{capability.DndEndHour:00}:{capability.DndEndMinute:00}",
                            ["features"] = capability.FeatureText,
                            ["detail"] = capability.Detail,
                            ["consumables"] = consumables,
                        };
                    }
                    item["raw"] = result?.ToJsonString() ?? "";
                }
                catch (Exception ex) when (ex is RoborockLocalException or TimeoutException or IOException)
                {
                    item["query"] = "failed";
                    item["error"] = ex.Message;
                }

                foreach (var trace in client.Trace) traces.Add(TraceJson(trace));
                devices.Add(item);
            }
        }
        catch (Exception ex)
        {
            payload["fatalError"] = ex.Message;
        }

        payload["devices"] = devices;
        payload["trace"] = traces;
        payload["elapsedMs"] = total.ElapsedMilliseconds;

        var target = WriteOut(payload);
        Console.WriteLine($"完成：{devices.Count} 台，耗时 {total.ElapsedMilliseconds} ms");
        Console.WriteLine($"探针产物：{target}");
    }

    /// <summary>云端只读探针：把家庭详情与设备清单的原始回包落盘，用于排查「登录成功但没有设备」。</summary>
    public static async Task RunCloudAsync()
    {
        try { Console.OutputEncoding = System.Text.Encoding.UTF8; }
        catch (IOException) { /* 控制台重定向时不能改编码，产物照样能落盘 */ }

        JsonObject dump;
        try
        {
            dump = await RoborockCloudClient.DumpAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is RoborockCloudException or HttpRequestException or TaskCanceledException)
        {
            dump = new JsonObject { ["fatalError"] = ex.Message };
        }

        var target = WriteOut(dump, "roborock-cloud.json");
        Console.WriteLine($"探针产物：{target}");
    }

    private static JsonObject TraceJson(RoborockTrace trace) => new()
    {
        ["direction"] = trace.Direction,
        ["hex"] = trace.Hex,
        ["elapsedMs"] = trace.ElapsedMs,
    };

    /// <summary>与格力 / 美的探针一致：诊断目录必写，仓库 artifacts\probe 可写再同步一份。</summary>
    private static string WriteOut(JsonObject payload, string fileName = "roborock.json")
    {
        var text = payload.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        var primary = Path.Combine(AppPaths.DiagnosticsDir, fileName);
        try
        {
            Directory.CreateDirectory(AppPaths.DiagnosticsDir);
            File.WriteAllText(primary, text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 诊断目录不可写时继续尝试仓库目录
        }

        var artifacts = Path.Combine(Environment.CurrentDirectory, "artifacts", "probe");
        try
        {
            Directory.CreateDirectory(artifacts);
            File.WriteAllText(Path.Combine(artifacts, fileName), text);
            return Path.Combine(artifacts, fileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 仓库目录不可写（从安装目录运行）时以诊断目录为准
        }
        return primary;
    }
}
