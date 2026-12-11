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
/// 单台设备属性回读探针（只读）：把 <c>/miotspec/prop/get</c> 的原始回包逐条打印出来，
/// 用来核对「云端说离线」和「实际能不能读到值」是不是一回事
/// （蓝牙 / 蓝牙 Mesh 设备的 isOnline 由网关上报，可能和真实可达性对不上）。
///
/// 用法：MiHomeHub.exe --state-probe &lt;did&gt; [siid.piid ...] [--ds=2]（默认读 2.1，datasource=1）
/// 输出：控制台 + %APPDATA%\Feiyu\MiHomeHub\state-probe\summary.txt
/// </summary>
internal static class StateProbe
{
    public static async Task RunAsync(IReadOnlyList<(string Did, int Siid, int Piid)> keys, int datasource = 1)
    {
        var dir = Path.Combine(AppPaths.DiagnosticsDir, "state-probe");
        Directory.CreateDirectory(dir);
        var lines = new List<string> { $"MiHomeHub 属性回读探针  {DateTime.Now:yyyy-MM-dd HH:mm:ss}  datasource={datasource}" };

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
        foreach (var (did, siid, piid) in keys)
        {
            string text;
            try
            {
                var r = await client.GetPropAsync(did, siid, piid, datasource);
                text = r.ValueKind == JsonValueKind.Undefined ? "(空)" : r.ToString();
            }
            catch (Exception ex)
            {
                text = $"!! 请求失败：{ex.Message}";
            }
            lines.Add($"{did} {siid}.{piid} → {text}");
            Console.WriteLine(lines[^1]);
        }

        Finish(dir, lines);
    }

    private static void Finish(string dir, List<string> lines)
        => File.WriteAllText(Path.Combine(dir, "summary.txt"), string.Join(Environment.NewLine, lines));
}
