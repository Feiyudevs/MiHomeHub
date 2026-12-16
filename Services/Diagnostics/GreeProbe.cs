// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using MiHomeHub.Services.ThirdParty.Gree;

namespace MiHomeHub.Services.Diagnostics;

/// <summary>
/// 格力协议只读探针：<c>MiHomeHub.exe --probe gree [--host=IP] [--seconds=3]</c>。
/// <para>
/// 只做扫描 / 绑定 / 读一次状态，<b>不下发任何写指令</b>（探针不允许改变设备状态）。
/// 落盘内容按调研文档要求给全：设备清单、协议版本、加密方式、一条完整请求/响应 hex、耗时——
/// 以后固件升级导致协议失效，排障全靠这份现场。
/// </para>
/// <para>
/// 产物同时写到应用诊断目录和仓库下的 <c>artifacts\probe\gree.json</c>（后者已 gitignore）。
/// </para>
/// </summary>
internal static class GreeProbe
{
    /// <summary>探针读的字段与正式轮询一致，回包字段名可直接对照。</summary>
    private static readonly string[] Columns =
    {
        "Pow", "Mod", "SetTem", "Add0.5", "WdSpd", "Quiet", "Tur", "Lig", "SwUpDn", "SwingLfRig",
    };

    public static async Task RunAsync(string? host, int windowSeconds)
    {
        try { Console.OutputEncoding = System.Text.Encoding.UTF8; }
        catch (System.IO.IOException) { /* 控制台重定向时不能改编码，中文照样能落盘 */ }

        var total = Stopwatch.StartNew();
        var payload = new JsonObject
        {
            ["generatedAt"] = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
            ["brand"] = "gree",
            ["windowSeconds"] = windowSeconds,
            ["manualHost"] = host ?? "",
        };

        using var client = new GreeClient();
        var devices = new JsonArray();
        var extras = string.IsNullOrWhiteSpace(host) ? Array.Empty<string>() : new[] { host.Trim() };

        try
        {
            Console.WriteLine($"扫描格力设备（{windowSeconds} 秒）…");
            var hits = await client.ScanAsync(TimeSpan.FromSeconds(windowSeconds), extras);
            Console.WriteLine($"发现 {hits.Count} 台");

            foreach (var scan in hits)
            {
                var entry = client.GetOrAddEntry(scan);
                var item = new JsonObject
                {
                    ["mac"] = scan.Mac,
                    ["name"] = scan.Name,
                    ["brand"] = scan.Brand,
                    ["model"] = scan.Model,
                    ["ver"] = scan.Ver,
                    ["mid"] = scan.Mid,
                    ["ip"] = scan.Ip,
                    ["port"] = scan.Port,
                    ["cipherFromScan"] = scan.Cipher == GreeCipherKind.V2 ? "v2(AES-128-GCM)" : "v1(AES-128-ECB)",
                };

                try
                {
                    await client.BindAsync(entry);
                    item["bind"] = "ok";
                    item["cipher"] = entry.Cipher == GreeCipherKind.V2 ? "v2(AES-128-GCM)" : "v1(AES-128-ECB)";
                    item["sessionKeyBytes"] = entry.Key.Length;

                    var status = await client.ReadStatusAsync(entry, Columns);
                    var fields = new JsonObject();
                    foreach (var (key, value) in status)
                        fields[key] = value switch
                        {
                            null => null,
                            int i => JsonValue.Create(i),
                            long l => JsonValue.Create(l),
                            double d => JsonValue.Create(d),
                            bool b => JsonValue.Create(b),
                            _ => JsonValue.Create(value.ToString()),
                        };
                    item["status"] = fields;
                    item["online"] = true;
                }
                catch (Exception ex) when (ex is TimeoutException or GreeProtocolException)
                {
                    // 单台失败不终止整体探针：失败原因本身就是排障要的现场
                    item["bind"] = "failed";
                    item["error"] = ex.Message;
                    item["online"] = false;
                }

                devices.Add(item);
            }
        }
        catch (Exception ex)
        {
            // socket 建不起来（网卡全断）时也落盘一份，别让探针「什么都没有」
            payload["fatalError"] = ex.Message;
        }

        payload["devices"] = devices;
        payload["elapsedMs"] = total.ElapsedMilliseconds;

        // 一条完整请求/响应 hex：优先绑定，其次状态
        var trace = client.Trace
            .OrderByDescending(t => t.Phase == "bind")
            .ThenByDescending(t => t.ElapsedMs)
            .FirstOrDefault();
        if (trace != null)
        {
            payload["wireSample"] = new JsonObject
            {
                ["phase"] = trace.Phase,
                ["endpoint"] = trace.Endpoint,
                ["requestHex"] = trace.RequestHex,
                ["responseHex"] = trace.ResponseHex ?? "",
                ["elapsedMs"] = trace.ElapsedMs,
            };
        }

        var allTraces = new JsonArray();
        foreach (var t in client.Trace)
        {
            allTraces.Add(new JsonObject
            {
                ["phase"] = t.Phase,
                ["endpoint"] = t.Endpoint,
                ["requestHex"] = t.RequestHex,
                ["responseHex"] = t.ResponseHex ?? "",
                ["elapsedMs"] = t.ElapsedMs,
            });
        }
        payload["trace"] = allTraces;

        var target = WriteOut(payload);
        Console.WriteLine($"完成：{devices.Count} 台，耗时 {total.ElapsedMilliseconds} ms");
        Console.WriteLine($"探针产物：{target}");
    }

    /// <summary>落盘：诊断目录必写；当前目录下已有 artifacts 时同步一份到 artifacts\probe。</summary>
    private static string WriteOut(JsonObject payload)
    {
        var text = payload.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        var primary = Path.Combine(AppPaths.DiagnosticsDir, "gree.json");
        try
        {
            Directory.CreateDirectory(AppPaths.DiagnosticsDir);
            File.WriteAllText(primary, text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 诊断目录写不进去（权限/只读）时继续尝试仓库 artifacts，两个都失败再报错
        }

        var artifacts = Path.Combine(Environment.CurrentDirectory, "artifacts", "probe");
        try
        {
            Directory.CreateDirectory(artifacts);
            File.WriteAllText(Path.Combine(artifacts, "gree.json"), text);
            return Path.Combine(artifacts, "gree.json");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 仓库目录不可写（从安装目录运行）时以诊断目录为准
        }
        return primary;
    }
}
