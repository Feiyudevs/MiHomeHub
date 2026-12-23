// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Services.ThirdParty.Midea;

namespace MiHomeHub.Services.Diagnostics;

/// <summary>
/// 美的协议探针：<c>MiHomeHub.exe --probe midea [--host=IP] [--seconds=3]</c>。
/// <para>
/// 默认只做发现与状态读取，<b>不下发任何写指令</b>；带下面任一写参数时才发一次写并立刻回读确认：
/// <c>--power=on|off</c>、<c>--program=N</c>、<c>--param1=N</c>、<c>--param2=N</c>、
/// <c>--waterlevel=N</c>、<c>--start=on|off</c>、<c>--ovenmode=0x2900 --temp=180 --minutes=10</c>、
/// <c>--raw=HEX</c>（原样发一个控制帧正文）。落盘内容给全：IP / 端口 / 设备号 / 协议代次 /
/// 序列号 / 型号码 / 是否可控、完整请求与回包 hex、每步写后的回读状态。
/// </para>
/// </summary>
internal static class MideaProbe
{
    public static async Task RunAsync(string? host, int windowSeconds, string[] args)
    {
        try { Console.OutputEncoding = System.Text.Encoding.UTF8; }
        catch (IOException) { /* 控制台重定向时不能改编码，中文照样能落盘 */ }

        var power = Opt(args, "--power");
        var startText = Opt(args, "--start");
        var rawHex = Opt(args, "--raw");
        var program = IntOpt(args, "--program");
        var param1 = IntOpt(args, "--param1");
        var param2 = IntOpt(args, "--param2");
        var waterLevel = IntOpt(args, "--waterlevel");
        var ovenMode = HexOpt(args, "--ovenmode");
        var rawFrameHex = Opt(args, "--rawframe");
        var ovenTemp = IntOpt(args, "--temp");
        var ovenMinutes = IntOpt(args, "--minutes");
        var delayMs = Math.Clamp(IntOpt(args, "--delay") ?? 900, 200, 5000);
        var hasActions = power is "on" or "off" || startText is "on" or "off"
            || program != null || param1 != null || param2 != null || waterLevel != null
            || ovenMode != null || (rawHex != null && rawHex.Length > 0)
            || (rawFrameHex != null && rawFrameHex.Length > 0);

        var total = Stopwatch.StartNew();
        var payload = new JsonObject
        {
            ["generatedAt"] = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
            ["brand"] = "midea",
            ["windowSeconds"] = windowSeconds,
            ["manualHost"] = host ?? "",
        };

        var devices = new JsonArray();
        // 手工 IP 仍走广播扫描，只按 IP 过滤结果：单播探测在 Windows 上遇到 ICMP 端口不可达时容易把收包打断
        var extras = Array.Empty<string>();
        var traces = new JsonArray();

        try
        {
            Console.WriteLine($"扫描美的设备（{windowSeconds} 秒）…");
            var hits = await MideaDiscovery.ScanAsync(TimeSpan.FromSeconds(windowSeconds), extras, CancellationToken.None);
            if (!string.IsNullOrWhiteSpace(host))
                hits = hits.Where(h => h.Ip == host.Trim()).ToList();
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
                            if (client.LastTrace is { } learnTrace) item["learnTrace"] = TraceJson(learnTrace);
                            var (state, queryHex) = await QueryFreshAsync(
                                client, (MideaDeviceType)hit.DeviceType, applianceKind, client.ProtocolVersion, CancellationToken.None);
                            item["frameHex"] = queryHex;
                            if (state == null)
                            {
                                item["query"] = "parse-failed";
                            }
                            else
                            {
                                item["query"] = "ok";
                                item["appliance"] = ApplianceJson(state);
                                var current = state;

                                if (hasActions)
                                {
                                    var steps = new JsonArray();
                                    item["steps"] = steps;

                                    async Task RunStepAsync(string op, MideaFrameType frameType, byte[] body)
                                    {
                                        var step = new JsonObject
                                        {
                                            ["op"] = op,
                                            ["bodyHex"] = MideaCrypto.ToHex(body),
                                        };
                                        steps.Add(step);
                                        try
                                        {
                                            var frame = MideaFrame.Build((MideaDeviceType)hit.DeviceType,
                                                frameType, body, client.ProtocolVersion,
                                                appendMessageIdCrc: false);
                                            var reply = await client.SendFrameAsync(frame, $"appliance-{op}", CancellationToken.None);
                                            step["replyHex"] = MideaCrypto.ToHex(reply);
                                            await Task.Delay(delayMs, CancellationToken.None);
                                            var (after, afterHex) = await QueryFreshAsync(
                                                client, (MideaDeviceType)hit.DeviceType, applianceKind, client.ProtocolVersion, CancellationToken.None);
                                            step["stateHex"] = afterHex;
                                            if (after != null)
                                            {
                                                current = after;
                                                step["state"] = ApplianceJson(after);
                                            }
                                            else
                                            {
                                                step["stateParse"] = "failed";
                                            }
                                        }
                                        catch (Exception ex) when (ex is TimeoutException or MideaProtocolException or IOException)
                                        {
                                            step["error"] = ex.Message;
                                        }
                                    }

                                    if (power is "on" or "off")
                                    {
                                        await RunStepAsync("power-" + power, MideaApplianceCommand.PowerFrameType(applianceKind),
                                            MideaApplianceCommand.PowerBody(applianceKind, power == "on"));
                                    }

                                    if (program != null || param1 != null || param2 != null || waterLevel != null)
                                    {
                                        var body = MideaApplianceCommand.ParamBody(
                                            applianceKind, program, param1, param2, waterLevel);
                                        await RunStepAsync("params", MideaFrameType.Control, body);
                                    }

                                    if (ovenMode is { } modeRaw)
                                    {
                                        var body = MideaApplianceCommand.OvenCookBody(
                                            modeRaw, ovenTemp ?? 100, ovenMinutes ?? 20);
                                        await RunStepAsync("cook", MideaFrameType.Control, body);
                                    }

                                    if (!string.IsNullOrWhiteSpace(rawHex))
                                    {
                                        try
                                        {
                                            var raw = Convert.FromHexString(rawHex.Trim());
                                            await RunStepAsync("raw", MideaFrameType.Control, raw);
                                        }
                                        catch (FormatException ex)
                                        {
                                            item["rawError"] = ex.Message;
                                        }
                                    }

                                    if (!string.IsNullOrWhiteSpace(rawFrameHex))
                                    {
                                        foreach (var frameHex in rawFrameHex.Split(';', StringSplitOptions.RemoveEmptyEntries))
                                        {
                                            try
                                            {
                                                var rawFrame = Convert.FromHexString(frameHex.Trim());
                                                var step = new JsonObject
                                                {
                                                    ["op"] = "rawframe",
                                                    ["bodyHex"] = MideaCrypto.ToHex(rawFrame),
                                                };
                                                steps.Add(step);
                                                try
                                                {
                                                    var reply = await client.SendFrameAsync(rawFrame, "appliance-rawframe", CancellationToken.None);
                                                    step["replyHex"] = MideaCrypto.ToHex(reply);
                                                    await Task.Delay(delayMs, CancellationToken.None);
                                                    var (afterRaw, afterHexRaw) = await QueryFreshAsync(
                                                        client, (MideaDeviceType)hit.DeviceType, applianceKind, client.ProtocolVersion, CancellationToken.None);
                                                    step["stateHex"] = afterHexRaw;
                                                    if (afterRaw != null)
                                                    {
                                                        current = afterRaw;
                                                        step["state"] = ApplianceJson(afterRaw);
                                                    }
                                                }
                                                catch (Exception ex) when (ex is TimeoutException or MideaProtocolException or IOException)
                                                {
                                                    step["error"] = ex.Message;
                                                }
                                            }
                                            catch (FormatException ex)
                                            {
                                                item["rawFrameError"] = ex.Message;
                                            }
                                        }
                                    }

                                    if (startText is "on" or "off")
                                    {
                                        var on = startText == "on";
                                        byte[] body;
                                        if (applianceKind == MideaApplianceKind.Washer)
                                        {
                                            // 洗衣机 v33：只改运行状态并带回当前功能标志位（状态字节 13 = WashData[10]）
                                            var flags = current.WashData.Length > 10 ? current.WashData[10] : (byte)0;
                                            body = MideaApplianceCommand.WasherStartBody(on, flags);
                                        }
                                        else if (applianceKind == MideaApplianceKind.Dryer)
                                        {
                                            var prog = current.Extras.TryGetValue("program", out var pv) && pv is int p ? p : 0;
                                            var dry = current.Extras.TryGetValue("intensity", out var dv) && dv is int d ? d : 2;
                                            body = MideaApplianceCommand.DryerStartBody(on, prog, dry);
                                        }
                                        else
                                        {
                                            body = MideaApplianceCommand.StartBody(on, current.WashData);
                                        }
                                        await RunStepAsync("start-" + startText, MideaFrameType.Control, body);
                                    }

                                    if (current != null) item["applianceAfter"] = ApplianceJson(current);
                                }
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

    /// <summary>发一次查询并读回真正的状态帧：设备可能先插播一条周期上报 / 结束统计，跳过它继续读。</summary>
    private static async Task<(MideaApplianceState? State, string Hex)> QueryFreshAsync(
        MideaClient client, MideaDeviceType deviceType, MideaApplianceKind kind, byte protocolVersion, CancellationToken ct)
    {
        var frame = MideaFrame.Build(deviceType, MideaFrameType.Query,
            MideaApplianceCommand.QueryBody(kind), protocolVersion, appendMessageIdCrc: false);
        var reply = await client.SendFrameAsync(frame, "appliance-query", ct);
        var hex = MideaCrypto.ToHex(reply);
        if (MideaFrame.TryParseAppliance(reply, out _, out var payload)
            && MideaApplianceCommand.TryParseState(kind, payload, out var state))
            return (state, hex);

        for (var i = 0; i < 4; i++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(1500));
            try
            {
                reply = await client.ReadFrameAsync(timeout.Token);
            }
            catch (Exception ex) when (ex is TimeoutException or MideaProtocolException or IOException or OperationCanceledException)
            {
                break;
            }
            hex += " | " + MideaCrypto.ToHex(reply);
            if (MideaFrame.TryParseAppliance(reply, out _, out payload)
                && MideaApplianceCommand.TryParseState(kind, payload, out state))
                return (state, hex);
        }
        return (null, hex);
    }

    private static JsonObject ApplianceJson(MideaApplianceState appliance)
    {
        var extras = new JsonObject();
        foreach (var (key, value) in appliance.Extras)
        {
            extras[key] = value switch
            {
                null => null,
                bool b => b,
                int i => i,
                byte b => (int)b,
                long l => l,
                _ => value.ToString(),
            };
        }

        return new JsonObject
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
            ["extras"] = extras,
        };
    }

    private static string? Opt(string[] args, string name)
    {
        var prefix = name + "=";
        var arg = args.FirstOrDefault(a => a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        return arg?[prefix.Length..];
    }

    private static int? IntOpt(string[] args, string name) =>
        int.TryParse(Opt(args, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static int? HexOpt(string[] args, string name)
    {
        var text = Opt(args, name);
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex) ? hex : null;
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dec) ? dec : null;
    }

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