// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;

namespace MiHomeHub.Services;

/// <summary>
/// 贴桌面层的调试日志：只有设了 MIHOMEHUB_DESKTOP_DEBUG=1 才写盘。
/// 分区窗是 HWND_BOTTOM + NOACTIVATE 的特殊窗口，很多问题（点击没到、菜单被系统失活吞掉）
/// 在普通日志里看不到，只能在关键节点落一行。
/// </summary>
internal static class DesktopLog
{
    public static readonly bool Enabled =
        Environment.GetEnvironmentVariable("MIHOMEHUB_DESKTOP_DEBUG") == "1";

    /// <summary>排障线索不该长成吃硬盘的日志，超过 256 KB 就从空的开始。</summary>
    private const long MaxBytes = 256 * 1024;

    private static readonly object Gate = new();
    private static readonly string File = Path.Combine(AppPaths.LogsDir, "desktop-debug.log");

    public static void Write(string message)
    {
        if (!Enabled) return;
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.LogsDir);
                var info = new FileInfo(File);
                if (info.Exists && info.Length > MaxBytes) info.Delete();
                System.IO.File.AppendAllText(File, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
            catch
            {
                // 日志失败不能影响交互
            }
        }
    }
}
