// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Services.ThirdParty.Midea;

namespace MiHomeHub.Services.Diagnostics;

/// <summary>
/// 美的协议探针：<c>MiHomeHub.exe --probe midea [--host=IP] [--seconds=3] [--power=on|off]</c>。
/// <para>
/// 默认只做发现与状态读取，<b>不下发任何写指令</b>；只有显式传 <c>--power</c> 时才发一次开关，
/// 并回读确认设备是否接受。落盘内容给全：IP / 端口 / 设备号 / 协议代次 / 序列号 / 型号码 /
/// 是否可控、以及完整请求与回包 hex——V3 现场排查全靠这份。
/// </para>
/// </summary>
internal static class MideaProbe
{
    public static async Task RunAsync(string? host, int windowSeconds, string? power = null)
    {
        try { Console.OutputEncoding = System.Text.Encoding.UTF8; }
        catch (IOException) { /* 控制台重定向时不能改编码，中文照样能落盘 */ }

        var total = Stopwatch.StartNew();
        var payload = new JsonObject
        {
            ["generatedAt"] = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
            ["brand"] = "midea",
            ["windowSeconds"] = windowSeconds,
            ["manualHost"] = host ?? "",
        };

        var devices = new JsonArray();
        var extras = string.IsNullOrWhiteSpace(host) ? Array.Empty<string>() : new[] { host.Trim() };
        var traces = new JsonArray();

        try
        {
            Console.WriteLine($"扫描美的设备（{windowSeconds} 秒）…");
            var hits = await MideaDiscovery.ScanAsync(TimeSpan.FromSeconds(windowSeconds), extras, CancellationToken.None);
            Console.WriteLine($"发现 {hits.Count} 台");

            foreach (var hit in hits)
            {
                var item = new JsonObject
                {
                    ["deviceId"] = hit.DeviceId,
                    ["name"] = hit.Name,
                    ["friendlyName"] = MideaProvider.FriendlyName(hit),
                    ["ip"] = hit.Ip,
                    ["port"] = hit.Port,
                    ["version"] = hit.Version,
                    ["deviceType"] = $"0x{hit.DeviceType:X2}",
                    ["deviceTypeName"] = MideaProvider.DeviceTypeName(hit.DeviceType),
                    ["sn"] = hit.SerialNumber,
                    ["controllable"] = MideaProvider.CanControl(hit),
                    ["note"] = MideaProvider.CanControl(hit) ? "" : "需美居 token",
                };

                if (hit.Version == 2 || (hit.Version == 3 && MideaProvider.CanControl(hit)))
                {
                    try
                    {
                        var (token, key) = MideaProvider.CloudKeyOf(hit.DeviceId);
                        using var client = await MideaClient.ConnectAsync(hit, token, key, CancellationToken.None);
                        var kind = MideaApplianceKindOf.FromDeviceType(hit.DeviceType);
                        if (kind is { } applianceKind)
                        {
                            // 家电先学协议版本再组查询帧；洗衣机 / 干衣机 / 蒸烤箱的命令体与空调完全不同
                            await client.LearnProtocolVersionAsync((byte)hit.DeviceType, CancellationToken.None);
                            item["protocolVersion"] = client.ProtocolVersion;
                            var applianceFrame = MideaFrame.Build((MideaDeviceType)hit.DeviceType,
                                MideaFrameType.Query, MideaApplianceCommand.QueryBody(applianceKind),
                                client.ProtocolVersion);
                            var applianceReply = await client.SendFrameAsync(applianceFrame, "appliance-query", CancellationToken.None);
                            item["query"] = "ok";
                            item["frameHex"] = MideaCrypto.ToHex(applianceReply);

                            if (MideaFrame.TryParse(applianceReply, out _, out var appliancePayload)
                                && MideaApplianceCommand.TryParseState(applianceKind, appliancePayload, out var appliance))
                            {
                                item["appliance"] = ApplianceJson(appliance);

                                // --power=on|off：只有显式传了才发写指令，发完再查一次看设备有没有真接受
                                if (power is "on" or "off")
                                {
                                    var on = power == "on";
                                    var powerFrame = MideaFrame.Build((MideaDeviceType)hit.DeviceType,
                                        MideaApplianceCommand.PowerFrameType(applianceKind),
                                        MideaApplianceCommand.PowerBody(applianceKind, on),
                                        client.ProtocolVersion);
                                    var powerReply = await client.SendFrameAsync(powerFrame, "appliance-power", CancellationToken.None);
                                    item["control"] = on ? "on" : "off";
                                    item["controlReplyHex"] = MideaCrypto.ToHex(powerReply);

                                    await Task.Delay(1500, CancellationToken.None);
                                    var reQuery = MideaFrame.Build((MideaDeviceType)hit.DeviceType,
                                        MideaFrameType.Query, MideaApplianceCommand.QueryBody(applianceKind),
                                        client.ProtocolVersion);
                                    var reReply = await client.SendFrameAsync(reQuery, "appliance-query-after", CancellationToken.None);
                                    item["frameHexAfter"] = MideaCrypto.ToHex(reReply);
                                    if (MideaFrame.TryParse(reReply, out _, out var afterPayload)
                                        && MideaApplianceCommand.TryParseState(applianceKind, afterPayload, out var after))
                                        item["applianceAfter"] = ApplianceJson(after);
                                }
                            }
                            else
                            {
                                item["query"] = "parse-failed";
                            }
                        }
                        else
                        {
                            var frame = MideaFrame.Build(MideaDeviceType.AirConditioner, MideaFrameType.Query,
                                MideaAcCommand.QueryBody());
                            var reply = await client.SendFrameAsync(frame, "query", CancellationToken.None);
                            item["query"] = "ok";
                            item["frameHex"] = MideaCrypto.ToHex(reply);

                            if (MideaFrame.TryParse(reply, out _, out var statePayload)
                                && MideaAcCommand.TryParseState(statePayload, out var state))
                            {
                                item["state"] = new JsonObject
                                {
                                    ["power"] = state.Power,
                                    ["mode"] = state.Mode,
                                    ["targetTemp"] = state.TargetTemp,
                                    ["fanRaw"] = state.FanRaw,
                                    ["fanLevel"] = MideaProvider.FanLevelOf(state.FanRaw),
                                    ["indoorTemp"] = state.IndoorTemp,
                                    ["outdoorTemp"] = state.OutdoorTemp,
                                    ["swing"] = state.SwingMode,
                                    ["eco"] = state.Eco,
                                    ["turbo"] = state.Turbo,
                                    ["sleep"] = state.Sleep,
                                    ["errorCode"] = state.ErrorCode,
                                };
                            }
                            else
                            {
                                item["query"] = "parse-failed";
                            }
                        }

                        if (client.LastTrace is { } trace) traces.Add(TraceJson(trace));
                    }
                    catch (Exception ex) when (ex is TimeoutException or MideaProtocolException or IOException)
                    {
                        item["query"] = "failed";
                        item["error"] = ex.Message;
                    }
                }
                else if (hit.Version == 3)
                {
                    // V3 没 token 时连不上，这里只报「需要 token」，不伪造成功
                    item["query"] = MideaProvider.CanControl(hit) ? "not-run" : "need-token";
                }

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

    private static JsonObject ApplianceJson(MideaApplianceState appliance) => new()
    {
        ["power"] = appliance.Power,
        ["running"] = appliance.Running,
        ["status"] = appliance.StatusText,
        ["statusCode"] = appliance.StatusCode,
        ["progress"] = appliance.Progress,
        ["remainingMinutes"] = appliance.RemainingMinutes,
        ["currentTemp"] = appliance.CurrentTemp,
        ["door"] = appliance.DoorOpen,
        ["washData"] = Convert.ToHexString(appliance.WashData),
    };

    private static JsonObject TraceJson(MideaTrace trace) => new()
    {
        ["phase"] = trace.Phase,
        ["endpoint"] = trace.Endpoint,
        ["requestHex"] = trace.RequestHex,
        ["responseHex"] = trace.ResponseHex ?? "",
        ["elapsedMs"] = trace.ElapsedMs,
    };

    /// <summary>与格力探针一致：诊断目录必写，仓库 artifacts\probe 可写再同步一份。</summary>
    private static string WriteOut(JsonObject payload)
    {
        var text = payload.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        var primary = Path.Combine(AppPaths.DiagnosticsDir, "midea.json");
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
            File.WriteAllText(Path.Combine(artifacts, "midea.json"), text);
            return Path.Combine(artifacts, "midea.json");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 仓库目录不可写（从安装目录运行）时以诊断目录为准
        }
        return primary;
    }
}
