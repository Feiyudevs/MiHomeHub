// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using MiHomeHub.Services.Windows;
using MiHomeHub.Views;

namespace MiHomeHub.Services;

/// <summary>
/// macOS 的激活看门狗把「应用被带到前台」当成用户点了 Dock，顺手把主界面叫出来。
/// 但点我们自己的浮层（告警提示卡、告警小窗）同样会把应用带到前台 —— 那一下用户只想看告警内容，
/// 不该把主界面拽出来。这里记下浮层上最近一次点击，并判断光标是否正压在某扇浮层窗上，
/// 看门狗据此跳过这一拍的唤回。
/// </summary>
public static class AuxiliaryWindowFocus
{
    /// <summary>点完浮层后多久之内的激活仍算这次点击带来的（看门狗一拍 800ms，留几拍余量）。</summary>
    private const int RecentInteractionMs = 3000;

    private static long _lastInteractionTicks;

    /// <summary>浮层上发生了一次点击：看门狗在接下来几拍里不做「唤回主界面」。</summary>
    public static void NoteInteraction()
        => Volatile.Write(ref _lastInteractionTicks, Environment.TickCount64);

    /// <summary>最近 <paramref name="within"/> 之内点过浮层。</summary>
    public static bool HasRecentInteraction(TimeSpan within)
        => Environment.TickCount64 - Volatile.Read(ref _lastInteractionTicks) <= (long)within.TotalMilliseconds;

    /// <summary>
    /// 光标是否正压在一扇浮层窗上（主窗口除外）：点它带来的激活不是「点 Dock」。
    /// 几何一律按逻辑点算 —— macOS 上 Window.Position / Bounds 与光标坐标本来就是逻辑点。
    /// </summary>
    public static bool IsPointerOverOverlay()
    {
        if (!OperatingSystem.IsMacOS()) return false;
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return false;
        if (!CursorPosition.TryGet(out var point)) return false;

        foreach (var window in desktop.Windows)
        {
            if (window is MainWindow) continue;
            if (!window.IsVisible) continue;

            var width = (int)Math.Round(window.Bounds.Width);
            var height = (int)Math.Round(window.Bounds.Height);
            if (width <= 0 || height <= 0) continue;

            var origin = window.Position;
            if (point.X >= origin.X && point.X < origin.X + width
                && point.Y >= origin.Y && point.Y < origin.Y + height)
                return true;
        }

        return false;
    }
}
