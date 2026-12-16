// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 云端事件列表只读探针：拉一天的事件，把**服务端原始 JSON** 和解析结果各落一份文件，
/// 用来核对事件类型字段（云端给的 eventType 有时是 Undefined 这类原始枚举名）。
/// 用法：MiHomeHub.exe --camera-event-probe &lt;did&gt; &lt;model&gt; [yyyyMMdd]
/// 落盘：%APPDATA%\Feiyu\MiHomeHub\diagnostics\camera-events-raw.json / camera-events-probe.txt
/// </summary>
internal static class CameraEventProbe
{
    /// <summary>参数变体：核对服务端到底认哪套时间单位与类型名（列表为空时用来排除请求参数写错）。</summary>
    private static readonly (string Name, Action<Dictionary<string, string>> Tweak)[] Variants =
    {
        ("baseline", _ => { }),
        ("seconds", d =>
        {
            d["beginTime"] = (long.Parse(d["beginTime"]) / 1000).ToString(CultureInfo.InvariantCulture);
            d["endTime"] = (long.Parse(d["endTime"]) / 1000).ToString(CultureInfo.InvariantCulture);
        }),
        ("no-eventType", d => d.Remove("eventType")),
        ("eventType=All", d => d["eventType"] = "All"),
        ("needMerge=false", d => d["needMerge"] = "false"),
        ("sortType=ASC", d => d["sortType"] = "ASC"),
        ("limit=100", d => d["limit"] = "100"),
        // 事件类型名可能是白名单枚举：逐个试设备上真实出现过的类型
        ("eventType=PeopleMotion", d => d["eventType"] = "PeopleMotion"),
        ("eventType=ObjectMotion", d => d["eventType"] = "ObjectMotion"),
        ("eventType=Motion", d => d["eventType"] = "Motion"),
        ("eventType=Alarm", d => d["eventType"] = "Alarm"),
        // 最近 7 天：排除「只有所选这天没录像」这种可能，顺便验证时间单位确实按毫秒算
        ("last7d", d =>
        {
            var now = DateTimeOffset.Now.ToUnixTimeMilliseconds();
            d["beginTime"] = (now - 7L * 24 * 3600 * 1000).ToString(CultureInfo.InvariantCulture);
            d["endTime"] = now.ToString(CultureInfo.InvariantCulture);
        }),
    };

    public static async Task RunAsync(string? did, string? model, string? dayText, bool variants = false)
    {
        var outDir = AppPaths.DiagnosticsDir;
        Directory.CreateDirectory(outDir);
        var summaryPath = Path.Combine(outDir, "camera-events-probe.txt");
        var rawPath = Path.Combine(outDir, "camera-events-raw.json");

        if (string.IsNullOrWhiteSpace(did) || string.IsNullOrWhiteSpace(model))
        {
            File.WriteAllText(summaryPath,
                "用法：MiHomeHub.exe --camera-event-probe <did> <model> [yyyyMMdd] [variants]" + Environment.NewLine,
                Encoding.UTF8);
            return;
        }

        var day = DateTime.TryParse(dayText, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed.Date
            : DateTime.Today;

        var device = new MijiaDevice { Did = did, Model = model };
        var text = new StringBuilder();
        text.AppendLine($"day={day:yyyy-MM-dd} did={did} model={model}");

        using var client = new CameraCloudClient();
        if (!client.HasLogin)
        {
            text.AppendLine("没有米家登录态");
            File.WriteAllText(summaryPath, text.ToString(), Encoding.UTF8);
            return;
        }

        if (variants)
        {
            CameraCloudClient.CaptureRawEvents = true;
            text.AppendLine("variants:");
            foreach (var (name, tweak) in Variants)
            {
                CameraCloudClient.LastRawBodyJson = null;
                CameraCloudClient.LastRawUnitsJson = null;
                CameraCloudClient.EventQueryTweak = tweak;
                try
                {
                    var list = await client.GetEventsAsync(device, day).ConfigureAwait(false);
                    text.AppendLine($"  {name}: events={list.Count} body={CameraCloudClient.LastRawBodyJson}");
                }
                catch (Exception ex)
                {
                    text.AppendLine($"  {name}: {ex.GetBaseException().Message}");
                }
            }
            CameraCloudClient.EventQueryTweak = null;
            File.WriteAllText(summaryPath, text.ToString(), Encoding.UTF8);
            return;
        }

        CameraCloudClient.CaptureRawEvents = true;
        var events = await client.GetEventsAsync(device, day).ConfigureAwait(false);
        // 整份响应体最有信息量（分页标志、单元数组都在里面）；只有拿不到体时才退回单元数组
        var raw = CameraCloudClient.LastRawBodyJson ?? CameraCloudClient.LastRawUnitsJson;

        text.AppendLine($"events={events.Count}");
        text.AppendLine($"units={(CameraCloudClient.LastRawUnitsJson ?? "(none)").Length}B");
        foreach (var e in events)
        {
            text.AppendLine(
                $"  {e.LocalTime:HH:mm:ss} {e.DurationSeconds:F1}s raw={e.EventType} text={e.TypeText} alarm={e.IsAlarm}");
        }

        File.WriteAllText(summaryPath, text.ToString(), Encoding.UTF8);
        File.WriteAllText(rawPath, string.IsNullOrEmpty(raw) ? "(empty)" : raw, Encoding.UTF8);

        // 各字段名统计：一眼看出服务端到底提供了哪些可用的类型线索
        var names = System.Text.RegularExpressions.Regex
            .Matches(raw ?? "", "\"([A-Za-z][A-Za-z0-9_]*)\"\\s*:")
            .Select(m => m.Groups[1].Value)
            .Distinct()
            .OrderBy(s => s, StringComparer.Ordinal);
        File.AppendAllText(summaryPath,
            "fields: " + string.Join(", ", names) + Environment.NewLine, Encoding.UTF8);
    }
}
