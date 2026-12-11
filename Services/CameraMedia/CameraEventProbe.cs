// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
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
    public static async Task RunAsync(string? did, string? model, string? dayText)
    {
        var outDir = AppPaths.DiagnosticsDir;
        Directory.CreateDirectory(outDir);
        var summaryPath = Path.Combine(outDir, "camera-events-probe.txt");
        var rawPath = Path.Combine(outDir, "camera-events-raw.json");

        if (string.IsNullOrWhiteSpace(did) || string.IsNullOrWhiteSpace(model))
        {
            File.WriteAllText(summaryPath,
                "用法：MiHomeHub.exe --camera-event-probe <did> <model> [yyyyMMdd]" + Environment.NewLine,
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

        CameraCloudClient.CaptureRawEvents = true;
        var events = await client.GetEventsAsync(device, day).ConfigureAwait(false);
        var raw = CameraCloudClient.LastRawUnitsJson;

        text.AppendLine($"events={events.Count}");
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
