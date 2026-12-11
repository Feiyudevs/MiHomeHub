// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 蓝牙设备（pid 6 = 蓝牙直连、16 = 蓝牙 Mesh）诊断探针（只读）：
/// 把每台蓝牙设备的云端在线位、链路、是不是灯、归属（组 / 隐藏）和离线设备的属性回读结果
/// 一次列全，用来回答两件事——「为什么显示离线」「为什么没出现在全屋灯光里」。
///
/// 用法：MiHomeHub.exe --mesh-probe
/// 输出：%APPDATA%\Feiyu\MiHomeHub\mesh-probe\summary.txt
/// </summary>
internal static class MeshProbe
{
    public static async Task RunAsync()
    {
        var dir = Path.Combine(AppPaths.DiagnosticsDir, "mesh-probe");
        Directory.CreateDirectory(dir);
        var lines = new List<string> { $"MiHomeHub 蓝牙设备诊断  {DateTime.Now:yyyy-MM-dd HH:mm:ss}" };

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
        var homes = await client.GetHomesAsync(forceRefresh: true);
        lines.Add($"家庭 {homes.Count} 个");
        foreach (var home in homes)
        {
            List<MijiaDevice> devices;
            try
            {
                devices = await client.GetDevicesAsync(home);
            }
            catch (Exception ex)
            {
                lines.Add($"!! 「{home.Name}」设备列表失败：{ex.Message}");
                continue;
            }

            var byDid = new Dictionary<string, MijiaDevice>(StringComparer.Ordinal);
            foreach (var d in devices)
                if (!string.IsNullOrEmpty(d.Did)) byDid[d.Did] = d;

            var groups = devices.Where(d => d.IsGroup).ToList();
            var groupsOf = new Dictionary<string, List<MijiaDevice>>(StringComparer.Ordinal);
            foreach (var g in groups)
                foreach (var m in g.GroupMembers)
                {
                    if (!groupsOf.TryGetValue(m, out var list)) groupsOf[m] = list = new List<MijiaDevice>();
                    list.Add(g);
                }

            var mesh = devices.Where(d => d.IsBluetoothLink)
                .OrderBy(d => d.IsOnline ? 1 : 0).ThenBy(d => d.Name, StringComparer.CurrentCulture).ToList();
            lines.Add("");
            lines.Add($"== 「{home.Name}」设备 {devices.Count} 台，蓝牙链路 {mesh.Count} 台，其中离线 {mesh.Count(d => !d.IsOnline)} 台 ==");

            // 离线的那几台读一次电源属性：云端能给出回包（code 0）时再看 updateTime 判断是不是实时值
            var offline = mesh.Where(d => !d.IsOnline).Take(40).ToList();
            var reads = new Dictionary<string, string>(StringComparer.Ordinal);
            using var gate = new SemaphoreSlim(6);
            await Task.WhenAll(offline.Select(async d =>
            {
                await gate.WaitAsync();
                try
                {
                    var siid = d.PowerSiid > 0 ? d.PowerSiid : 2;
                    var piid = d.PowerPiid > 0 ? d.PowerPiid : 1;
                    var r = await client.GetPropAsync(d.TargetDid, siid, piid);
                    var code = r.TryGetProperty("code", out var c) ? c.ToString() : "?";
                    var when = r.TryGetProperty("updateTime", out var t) && t.ValueKind == JsonValueKind.Number
                        ? DateTimeOffset.FromUnixTimeSeconds(t.GetInt64()).ToLocalTime().ToString("MM-dd HH:mm")
                        : "无";
                    reads[d.Did] = $"{siid}.{piid} code={code} 最后上报={when}";
                }
                catch (Exception ex)
                {
                    reads[d.Did] = $"读取失败：{ex.Message}";
                }
                finally
                {
                    gate.Release();
                }
            }));

            foreach (var d in mesh)
            {
                var link = d.Pid == 16 ? "蓝牙Mesh" : "蓝牙直连";
                var inGroups = groupsOf.TryGetValue(d.Did, out var gs)
                    ? string.Join("/", gs.Select(g => $"{g.Name}{(g.IsOnline ? "" : "(组离线)")}"))
                    : "-";
                var placement = d.IsGroup ? "组卡"
                    : groupsOf.ContainsKey(d.Did) ? "组内成员（默认由组卡代表，掉线/组离线时才单列）"
                    : d.IsHidden ? "已隐藏"
                    : "上屏";
                var extra = reads.TryGetValue(d.Did, out var s) ? $" | 读状态 {s}" : "";
                lines.Add($"{d.Name} | {d.Model} | {link} | 在线={d.IsOnline} | 是灯={(d.IsLightLike ? "是" : "否")}" +
                          $" | 归属={placement} | 组={inGroups}{extra}");
            }

            var missing = groups
                .SelectMany(g => g.GroupMembers.Select(m => (Group: g, Did: m)))
                .Where(x => !byDid.ContainsKey(x.Did))
                .Select(x => $"{x.Group.Name} → {x.Did}（设备清单里没有这台）")
                .Distinct().ToList();
            if (missing.Count > 0)
            {
                lines.Add("组内成员在设备清单里找不到：");
                lines.AddRange(missing.Select(x => "  " + x));
            }
        }

        Finish(dir, lines);
    }

    private static void Finish(string dir, List<string> lines)
    {
        var text = string.Join(Environment.NewLine, lines);
        File.WriteAllText(Path.Combine(dir, "summary.txt"), text);
        Console.WriteLine(text);
    }
}
