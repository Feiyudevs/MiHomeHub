// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace MiHomeHub.Services;

/// <summary>
/// 温湿度历史探针（只读诊断，不写任何云端数据）。
///
/// 首页曲线现在全靠本机 5 分钟采样攒，米家常规属性接口只给当前值。
/// 这个探针把「云端可能带历史」的几条路都打一遍，看哪一种真能给出温湿度序列：
///   1. /v2/user/statistics  按小时 / 按天（电量、水、气在用同一套，key 是 siid.piid 或 prop.siid.piid）
///   2. /user/get_user_device_data     米家插件查设备数据历史的接口（type=prop）
///   3. /v2/user/get_device_data_raw   同上的 v2 原始版
///
/// 用法：
///   MiHomeHub.exe --env-probe                        # 默认温湿度计 + 空气净化器
///   MiHomeHub.exe --env-probe 温湿度计                # 按名称/型号/did 关键字挑设备
///   MiHomeHub.exe --env-probe 温湿度计 2.1001 2.1002  # 只打指定属性
/// 输出：%APPDATA%\Feiyu\MiHomeHub\env-probe\
///   summary.txt        每个 case 的 code / message / 条数 / 首条内容
///   01-xxx.json ...    各接口完整原始响应
/// </summary>
internal static class EnvProbe
{
    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly StringBuilder Log = new();
    private static string _dir = "";
    private static int _idx;

    /// <summary>已知型号的温湿度属性（siid.piid），取自 miot-spec.org 的规格实例。</summary>
    private static readonly Dictionary<string, (int Siid, int Piid, string Metric)[]> KnownMetrics =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["vchon.sensor_ht.mbs17"] = new[] { (2, 1001, "temperature"), (2, 1002, "humidity") },
            ["zhimi.airp.rma3"] = new[] { (3, 7, "temperature"), (3, 1, "humidity") }
        };

    /// <summary>不认识的型号先按这两组常见位置试。</summary>
    private static readonly (int Siid, int Piid, string Metric)[] FallbackMetrics =
    {
        (3, 7, "temperature"), (3, 1, "humidity"), (2, 1001, "temperature"), (2, 1002, "humidity")
    };

    private static readonly string[] DefaultModels = { "vchon.sensor_ht.mbs17", "zhimi.airp.rma3" };

    public static async Task RunAsync(string? filter, IReadOnlyList<(int Siid, int Piid)> explicitKeys)
    {
        _dir = Path.Combine(AppPaths.DiagnosticsDir, "env-probe");
        Directory.CreateDirectory(_dir);
        foreach (var f in Directory.GetFiles(_dir))
        {
            try { File.Delete(f); } catch { }
        }

        W($"MiHomeHub 温湿度历史探针  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        W($"输出目录：{_dir}");

        var auth = MijiaAuth.LoadOrEmpty();
        if (string.IsNullOrEmpty(auth.Auth.ServiceToken))
        {
            W("!! 没有登录态：请先在主程序里扫码登录后重跑");
            Finish();
            return;
        }

        if (!auth.HasValidAuth())
        {
            W(".. serviceToken 已过期，尝试用 passToken 续期");
            var ok = await auth.RefreshServiceTokenAsync();
            W($".. 续期{(ok ? "成功" : "失败：" + (auth.LastRefreshError ?? "未知"))}");
            if (!ok)
            {
                Finish();
                return;
            }
        }

        using var client = new MijiaClient(auth);
        var targets = FindTargets(filter);
        if (targets.Count == 0)
        {
            W("!! devices.json 里没找到目标设备，退出");
            Finish();
            return;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        foreach (var target in targets)
        {
            var did = target["did"]?.GetValue<string>() ?? "";
            var uid = target["uid"]?.ToString() ?? "";
            var model = target["model"]?.GetValue<string>() ?? "";
            var name = target["name"]?.GetValue<string>() ?? "";
            W("");
            W($"===== {name}  model={model}  did={did}");

            var metrics = MetricsOf(model, explicitKeys);
            if (metrics.Count == 0)
            {
                W("   -- 没有可用的温湿度属性，跳过");
                continue;
            }

            foreach (var (siid, piid, metric) in metrics)
            {
                W($"   · {metric}  siid={siid} piid={piid}");

                // 先读一次当前值：确认属性对得上，历史接口失败时也好对照
                await ProbeCurrentAsync(client, did, siid, piid, metric);

                foreach (var key in new[] { $"{siid}.{piid}", $"prop.{siid}.{piid}" })
                {
                    await ProbeAsync(client, $"{metric}-{key}-hour", "/v2/user/statistics", new
                    {
                        did, key, data_type = "stat_hour_v3", time_start = now - 86400, time_end = now, limit = 24
                    });
                    await ProbeAsync(client, $"{metric}-{key}-day", "/v2/user/statistics", new
                    {
                        did, key, data_type = "stat_day_v3", time_start = now - 7L * 86400, time_end = now, limit = 7
                    });
                }

                // 30 天窗口 + limit 压到云端上限以内：v2 原始接口对 limit>=500 直接报错，
                // /user/get_user_device_data 则接受大 limit 但可能悄悄截断
                await ProbeAsync(client, $"{metric}-prop-history", "/user/get_user_device_data", new
                {
                    did, uid, type = "prop", key = $"{siid}.{piid}",
                    time_start = now - 30L * 86400, time_end = now, limit = 499
                });
                await ProbeAsync(client, $"{metric}-prop-history-array", "/user/get_user_device_data", new
                {
                    did, uid, type = "prop", key = new[] { $"{siid}.{piid}" },
                    time_start = now - 30L * 86400, time_end = now, limit = 499
                });
                await ProbeAsync(client, $"{metric}-prop-history-v2", "/v2/user/get_user_device_data", new
                {
                    did, uid, type = "prop", key = $"{siid}.{piid}",
                    time_start = now - 30L * 86400, time_end = now, limit = 499
                });
                await ProbeAsync(client, $"{metric}-prop-history-raw", "/v2/user/get_device_data_raw", new
                {
                    did, uid, type = "prop", key = $"{siid}.{piid}",
                    time_start = now - 30L * 86400, time_end = now, limit = 499
                });
                await ProbeAsync(client, $"{metric}-day30", "/v2/user/statistics", new
                {
                    did, key = $"{siid}.{piid}", data_type = "stat_day_v3",
                    time_start = now - 30L * 86400, time_end = now, limit = 30
                });
            }
        }

        Finish();
    }

    private static List<(int Siid, int Piid, string Metric)> MetricsOf(
        string model, IReadOnlyList<(int Siid, int Piid)> explicitKeys)
    {
        if (explicitKeys.Count > 0)
            return explicitKeys.Select(k => (k.Siid, k.Piid, $"{k.Siid}.{k.Piid}")).ToList();

        if (KnownMetrics.TryGetValue(model, out var known)) return known.ToList();
        return FallbackMetrics.ToList();
    }

    private static async Task ProbeCurrentAsync(MijiaClient client, string did, int siid, int piid, string metric)
    {
        try
        {
            var ret = await client.GetPropAsync(did, siid, piid);
            W($"     [current] {Trim(ret.GetRawText(), 300)}");
        }
        catch (Exception ex)
        {
            W($"     [current] !! {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static async Task ProbeAsync(MijiaClient client, string name, string uri, object body)
    {
        W("");
        W($"   == [{_idx + 1:00}] {name}");
        W($"      POST {uri}");
        W($"      body {JsonSerializer.Serialize(body, Pretty).Replace(Environment.NewLine, " ")}");

        try
        {
            var ret = await client.RequestRawAsync(uri, body);
            var file = Path.Combine(_dir, $"{++_idx:00}-{Safe(name)}.json");
            await File.WriteAllTextAsync(file, ret.GetRawText(), new UTF8Encoding(false));

            var code = ret.TryGetProperty("code", out var c) ? c.ToString() : "?";
            var message = ret.TryGetProperty("message", out var m)
                ? (m.ValueKind == JsonValueKind.String ? m.GetString() : m.ToString()) : "";
            var count = CountResult(ret);
            W($"      -> code={code} message={message} 条数={count}");
            W($"      -> 落盘 {Path.GetFileName(file)}");

            if (count > 0 && FirstResult(ret) is { } first)
                W($"      -> 首条 {Trim(first.GetRawText(), 400)}");
        }
        catch (Exception ex)
        {
            W($"      !! 调用失败 {ex.GetType().Name}: {ex.Message}");
            _idx++;
        }
    }

    private static int CountResult(JsonElement ret)
    {
        foreach (var p in new[] { "result", "data", "list" })
        {
            if (!ret.TryGetProperty(p, out var e)) continue;
            if (e.ValueKind == JsonValueKind.Array) return e.GetArrayLength();
            if (e.ValueKind == JsonValueKind.Object) return 1;
        }
        return 0;
    }

    private static JsonElement? FirstResult(JsonElement ret)
    {
        foreach (var p in new[] { "result", "data", "list" })
        {
            if (!ret.TryGetProperty(p, out var e)) continue;
            if (e.ValueKind == JsonValueKind.Array && e.GetArrayLength() > 0) return e[0];
            if (e.ValueKind == JsonValueKind.Object) return e;
        }
        return null;
    }

    /// <summary>挑设备：带关键字时按型号/名称/did 过滤；不带就用默认型号。</summary>
    private static List<JsonObject> FindTargets(string? filter)
    {
        var path = Path.Combine(AppPaths.DataDir, "devices.json");
        if (!File.Exists(path)) return new List<JsonObject>();

        JsonArray? arr;
        try
        {
            arr = JsonNode.Parse(File.ReadAllText(path)) as JsonArray;
        }
        catch
        {
            return new List<JsonObject>();
        }
        if (arr is null) return new List<JsonObject>();

        var all = arr.OfType<JsonObject>().ToList();
        if (string.IsNullOrWhiteSpace(filter))
            return all.Where(o => DefaultModels.Contains(
                o["model"]?.GetValue<string>() ?? "", StringComparer.OrdinalIgnoreCase)).ToList();

        return all.Where(o =>
            (o["model"]?.GetValue<string>() ?? "").Contains(filter, StringComparison.OrdinalIgnoreCase)
            || (o["name"]?.GetValue<string>() ?? "").Contains(filter, StringComparison.OrdinalIgnoreCase)
            || (o["did"]?.GetValue<string>() ?? "").Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private static string Safe(string s) =>
        string.Concat(s.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '.' or '_' ? ch : '-'));

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private static void W(string s) => Log.AppendLine(s);

    private static void Finish()
    {
        try
        {
            File.WriteAllText(Path.Combine(_dir, "summary.txt"), Log.ToString(), new UTF8Encoding(false));
        }
        catch { }
        Console.WriteLine(Log.ToString());
        Console.WriteLine($"== 结果目录：{_dir}");
    }
}
