// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace MiHomeHub.Services;

/// <summary>
/// 米家 App「更换图标」内置目录探针（只读）：把 /v2/device/switch_subclass 的原始响应落盘，
/// 确认图标 id、名称和图片地址，再决定内置图标怎么接。
/// 用法：MiHomeHub.exe --icon-catalog
/// </summary>
internal static class IconCatalogProbe
{
    public static async Task RunAsync()
    {
        var auth = MijiaAuth.LoadOrEmpty();
        if (!auth.HasValidAuth() && !await auth.RefreshServiceTokenAsync())
        {
            Console.WriteLine("未登录或续期失败：" + (auth.LastRefreshError ?? "未知"));
            return;
        }

        using var client = new MijiaClient(auth);
        var raw = await client.RequestRawAsync("/v2/device/switch_subclass", new { });
        var path = Path.Combine(AppPaths.DiagnosticsDir, "icon-catalog.json");
        Directory.CreateDirectory(AppPaths.DiagnosticsDir);
        await File.WriteAllTextAsync(path, raw.GetRawText());
        Console.WriteLine("已写入：" + path);
    }
}
