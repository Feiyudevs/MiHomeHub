// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 单台设备的 MIoT 规格探针（只读）：先按 did 拉设备列表拿 model / spec_type，
/// 再依次尝试设备级 getspec 与公开规格站，把原始 JSON 落盘并按服务逐条打印
/// siid / 服务短名 / 中文名 / 属性名与可写性。
/// 主要用来核对多电机窗帘（前后双排、左右分控）到底有几个 curtain 服务、服务名怎么写的。
///
/// 用法：MiHomeHub.exe --curtain-spec-probe &lt;did&gt;
/// 输出：控制台 + %APPDATA%\Feiyu\MiHomeHub\diagnostics\curtain-spec-probe\
/// </summary>
internal static class CurtainSpecProbe
{
    private static readonly System.Net.Http.HttpClient SharedHttp =
        new() { Timeout = TimeSpan.FromSeconds(15) };
    public static async Task RunAsync(string did, string? model = null)
    {
        var dir = Path.Combine(AppPaths.DiagnosticsDir, "curtain-spec-probe");
        Directory.CreateDirectory(dir);
        var lines = new List<string> { $"MiHomeHub 设备规格探针  {DateTime.Now:yyyy-MM-dd HH:mm:ss}  did={did}" };

        var auth = MijiaAuth.LoadOrEmpty();
        if (string.IsNullOrEmpty(auth.Auth.ServiceToken))
        {
            lines.Add("!! 没有登录态");
            Finish(dir, lines);
            return;
        }
        if (!auth.HasValidAuth() && !await auth.RefreshServiceTokenAsync())
        {
            lines.Add($"!! 续期失败：{auth.LastRefreshError ?? "未知"}");
            Finish(dir, lines);
            return;
        }

        var client = new MijiaClient(auth);
        JsonElement? specRoot = null;

        // 0) 指定了型号：直接走 App 真实的规格加载链路（含公开索引兜底），并把解析出的通道打出来
        if (!string.IsNullOrWhiteSpace(model))
        {
            var dev = new MijiaDevice { Did = did, Model = model, Name = "probe", IsOnline = true };
            dev.ApplyLegacyDefaults();
            var resolved = await DeviceSpecService.GetAsync(client, dev);
            lines.Add(resolved is null
                ? $"!! 按型号 {model} 也没拿到规格"
                : $"按型号 {model} 拿到规格：属性 {resolved.Properties.Count} 条 / 服务 {string.Join(", ", resolved.Services)}");
            if (resolved != null)
            {
                dev.ApplySpec(resolved);
                var schema = dev.CurtainSchema;
                lines.Add(schema is null
                    ? "!! 规格解析后没有窗帘电机布局"
                    : $"窗帘通道 {schema.Channels.Count} 条（多电机={schema.IsMultiMotor}，有总控={schema.HasPrimary}）");
                if (schema != null)
                {
                    foreach (var ch in schema.Channels)
                        lines.Add($"    {ch.Label}({ch.Key}) siid={ch.Siid} 电机={ch.MotorSiid}.{ch.MotorPiid} " +
                                  $"位置={ch.PositionSiid}.{ch.PositionPiid} 目标={ch.TargetSiid}.{ch.TargetPiid} " +
                                  $"总控={ch.IsPrimary}");
                }
            }
            Finish(dir, lines);
            return;
        }

        // 1) 设备在云端登记的 model / spec_type
        MijiaDevice? me = null;
        try
        {
            var all = await client.GetAllDevicesAsync();
            me = all.FirstOrDefault(x => x.Did == did);
            lines.Add(me == null
                ? $"!! 设备列表里没有 {did}（共 {all.Count} 台）"
                : $"设备：{me.Name}  model={me.Model}  spec_type={me.SpecType}  在线={me.IsOnline}  房间={me.RoomName}");
        }
        catch (Exception ex)
        {
            lines.Add($"!! 拉设备列表失败：{ex.Message}");
        }

        // 2) 设备级 getspec
        try
        {
            var root = await client.GetSpecAsync(did);
            if (root.ValueKind is JsonValueKind.Object)
            {
                specRoot = root;
                lines.Add("设备级 getspec 命中");
            }
        }
        catch (Exception ex)
        {
            lines.Add($"!! getspec 失败：{ex.GetType().Name} {ex.Message}");
            try
            {
                var (bytes, _) = await client.PostSignedAsync("/miotspec/device/getspec",
                    new { did, force = false, language = "zh_CN" });
                lines.Add($"原始响应 {bytes.Length} 字节：{Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 120))}");
            }
            catch (Exception rex)
            {
                lines.Add($"!! 原始请求也失败：{rex.Message}");
            }
        }

        // 3) 公开规格站：按 spec_type 原样、再去掉尾部 ID / 版本段
        if (specRoot == null && me != null && !string.IsNullOrWhiteSpace(me.SpecType))
        {
            var parts = me.SpecType.Split(':');
            var candidates = new List<string> { me.SpecType };
            if (parts.Length >= 8) candidates.Add(string.Join(':', parts.Take(parts.Length - 1)));
            if (parts.Length >= 7) candidates.Add(string.Join(':', parts.Take(parts.Length - 2)));
            foreach (var type in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var url = "https://miot-spec.org/miot-spec-v2/instance?type=" + Uri.EscapeDataString(type);
                    var json = await SharedHttp.GetStringAsync(url);
                    if (!json.Contains("\"services\"", StringComparison.Ordinal)) continue;
                    using var doc = JsonDocument.Parse(json);
                    specRoot = doc.RootElement.Clone();
                    lines.Add($"公开规格站命中：{type}");
                    break;
                }
                catch (Exception pex)
                {
                    lines.Add($"  公开规格站 {type} → {pex.Message}");
                }
            }
        }

        if (specRoot is not { } spec || spec.ValueKind != JsonValueKind.Object)
        {
            lines.Add("!! 没拿到任何规格（设备级与公开站都失败），这台设备只能按默认布局猜");
            Finish(dir, lines);
            return;
        }

        var raw = spec.GetRawText();
        if (spec.ValueKind == JsonValueKind.String)
        {
            try
            {
                var text = Encoding.UTF8.GetString(Convert.FromBase64String(spec.GetString() ?? ""));
                using var decoded = JsonDocument.Parse(text);
                spec = decoded.RootElement.Clone();
                raw = text;
            }
            catch { /* 不是 base64 就按原样落盘 */ }
        }
        File.WriteAllText(Path.Combine(dir, $"spec-{did}.json"), raw);

        var parsed = DeviceSpecService.ParseRoot(spec);
        lines.Add($"解析结果：属性 {parsed.Properties.Count} 条 / 动作 {parsed.Actions.Count} 条 / 服务 {string.Join(", ", parsed.Services)}");

        if (spec.TryGetProperty("services", out var services) && services.ValueKind == JsonValueKind.Array)
        {
            foreach (var svc in services.EnumerateArray())
            {
                var iid = svc.TryGetProperty("iid", out var i) ? i.ToString() : "?";
                var type = svc.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
                var desc = svc.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
                lines.Add($"--- siid {iid}  {UrnTail(type)}  「{desc}」");
                if (svc.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in props.EnumerateArray())
                    {
                        var piid = p.TryGetProperty("iid", out var pi) ? pi.ToString() : "?";
                        var purn = UrnTail(p.TryGetProperty("type", out var pt) ? pt.GetString() ?? "" : "");
                        var pdesc = p.TryGetProperty("description", out var pd) ? pd.GetString() ?? "" : "";
                        var access = p.TryGetProperty("access", out var ac) && ac.ValueKind == JsonValueKind.Array
                            ? string.Join("|", ac.EnumerateArray().Select(x => x.GetString()))
                            : "";
                        var format = p.TryGetProperty("format", out var f) ? f.GetString() ?? "" : "";
                        lines.Add($"    {iid}.{piid}  {purn}  「{pdesc}」  {format}  [{access}]");
                    }
                }
            }
        }
        else
        {
            lines.Add("!! 原始回包里没有 services 数组，见落盘 JSON");
        }

        Finish(dir, lines);
    }

    private static string UrnTail(string urn)
    {
        if (string.IsNullOrEmpty(urn)) return "";
        var parts = urn.Split(':');
        return parts.Length >= 4 ? parts[^2] : urn;
    }

    private static void Finish(string dir, List<string> lines)
    {
        foreach (var line in lines) Console.WriteLine(line);
        File.WriteAllText(Path.Combine(dir, "summary.txt"), string.Join(Environment.NewLine, lines));
    }
}
