// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 云台角度探针：扫描某台摄像头云端认得的全部 MIoT 属性（按 siid 段批量读），
/// 找出隐藏的云台位置 / 常看位置属性，供「保存视角、一键转到该角度」功能验证使用。
/// 用法：MiHomeHub.exe --camera-ptz-probe &lt;did&gt; scan [fromSiid] [toSiid] [maxPiid]
/// </summary>
internal static class CameraPtzProbe
{
    public static async Task RunAsync(string did, string mode, int fromSiid, int toSiid, int maxPiid)
    {
        var dir = Path.Combine(AppPaths.DiagnosticsDir, "camera-ptz-probe");
        Directory.CreateDirectory(dir);
        var lines = new List<string> { $"MiHomeHub 云台探针  {DateTime.Now:yyyy-MM-dd HH:mm:ss}  did={did} mode={mode}" };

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

        using var client = new MijiaClient(auth);
        if (mode == "scan")
        {
            var keys = new List<(string Did, int Siid, int Piid)>();
            for (var s = fromSiid; s <= toSiid; s++)
            for (var p = 1; p <= maxPiid; p++)
                keys.Add((did, s, p));

            var found = 0;
            foreach (var chunk in keys.Chunk(40))
            {
                try
                {
                    var map = await client.ReadPropsAsync(chunk);
                    foreach (var (k, v) in map)
                    {
                        if (v is null) continue;
                        found++;
                        var text = v is JsonElement je ? je.GetRawText() : v.ToString() ?? "";
                        var line = $"{k.Siid}.{k.Piid} = {text}";
                        lines.Add(line);
                        Console.WriteLine(line);
                    }
                }
                catch (Exception ex)
                {
                    lines.Add($"!! {chunk[0].Siid}.{chunk[0].Piid} 段读取失败：{ex.Message}");
                }
            }
            lines.Add($"扫描完成：{keys.Count} 条候选，命中 {found} 条");
        }
        else
        {
            lines.Add("未知模式（目前只有 scan）");
        }

        Finish(dir, lines);
    }

    private static void Finish(string dir, List<string> lines)
    {
        foreach (var line in lines.Skip(1)) Console.WriteLine(line);
        File.WriteAllText(Path.Combine(dir, "summary.txt"), string.Join(Environment.NewLine, lines));
    }
}