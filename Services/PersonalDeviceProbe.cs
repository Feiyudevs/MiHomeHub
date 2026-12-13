// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace MiHomeHub.Services;

/// <summary>
/// 「我的设备」（device_list_page）原始响应探针（只读）。
/// 个人蓝牙设备（不在任何家庭 roomlist 里的蓝牙灯、传感器）只走这份清单，
/// 拿来核对：这份接口到底有没有在线位、个人蓝牙灯是否在里面、字段叫什么。
///
/// 用法：MiHomeHub.exe --personal-probe
/// 输出：%APPDATA%\Feiyu\MiHomeHub\personal-probe\{device_list_page.json, summary.txt}
/// </summary>
internal static class PersonalDeviceProbe
{
    public static async Task RunAsync()
    {
        var dir = Path.Combine(AppPaths.DiagnosticsDir, "personal-probe");
        Directory.CreateDirectory(dir);
        var lines = new List<string> { $"MiHomeHub 我的设备清单探针  {DateTime.Now:yyyy-MM-dd HH:mm:ss}" };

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

        string raw;
        try
        {
            var r = await new MijiaClient(auth).GetPersonalDeviceListRawAsync();
            raw = r.GetRawText();
        }
        catch (Exception ex)
        {
            lines.Add($"!! 请求失败：{ex.Message}");
            Finish(dir, lines);
            return;
        }
        File.WriteAllText(Path.Combine(dir, "device_list_page.json"), raw);

        using var doc = JsonDocument.Parse(raw);
        if (!doc.RootElement.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            lines.Add("!! 响应里没有 list");
            Finish(dir, lines);
            return;
        }

        var count = 0;
        var onlineField = new SortedSet<string>(StringComparer.Ordinal);
        var ble = 0;
        var bleOnline = 0;
        foreach (var item in list.EnumerateArray())
        {
            count++;
            var did = Str(item, "did");
            if (did.StartsWith("blt.", StringComparison.OrdinalIgnoreCase))
            {
                ble++;
                if (Bool(item, "isOnline")) bleOnline++;
            }
            foreach (var name in new[] { "isOnline", "online", "is_online" })
                if (item.TryGetProperty(name, out var el)) onlineField.Add($"{name}={el.ValueKind}");
            if (did.StartsWith("blt.", StringComparison.OrdinalIgnoreCase))
                lines.Add($"blt  {did}  {Str(item, "name")}  {Str(item, "model")}  " +
                          $"isOnline={(item.TryGetProperty("isOnline", out var o) ? o.ToString() : "(缺失)")}  " +
                          $"spec={(string.IsNullOrEmpty(Str(item, "spec_type")) ? "(空)" : "有")}  owner={OwnerText(item)}");
        }

        lines.Add($"共 {count} 条；在线位字段：{(onlineField.Count == 0 ? "一个都没有" : string.Join(" / ", onlineField))}");
        lines.Add($"其中 blt. 蓝牙设备 {ble} 台，isOnline=true 的 {bleOnline} 台");
        Finish(dir, lines);
    }

    private static string Str(JsonElement item, string name)
        => item.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : "";

    private static bool Bool(JsonElement item, string name)
        => item.TryGetProperty(name, out var el) &&
           (el.ValueKind == JsonValueKind.True || (el.ValueKind == JsonValueKind.Number && el.GetInt32() == 1));

    private static string OwnerText(JsonElement item)
    {
        if (!item.TryGetProperty("owner", out var el)) return "(无)";
        return el.ValueKind switch
        {
            JsonValueKind.Object => "(对象)",
            JsonValueKind.Array => "(数组)",
            JsonValueKind.String => string.IsNullOrEmpty(el.GetString()) ? "(空串)" : "(非空串)",
            JsonValueKind.Number => el.GetDouble() == 0 ? "0" : "(非零)",
            _ => el.ToString(),
        };
    }

    private static void Finish(string dir, List<string> lines)
    {
        var text = string.Join(Environment.NewLine, lines);
        File.WriteAllText(Path.Combine(dir, "summary.txt"), text);
        Console.WriteLine(text);
    }
}
