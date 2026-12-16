// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Runtime.InteropServices;
using System.Text;

namespace MiHomeHub.Services.Windows;

/// <summary>
/// 前台是不是被别的程序全屏占着（游戏、全屏视频、投屏演示）。
/// 只在要弹告警前问一次，不挂全局钩子也不起轮询，代价就几次窗口查询。
/// </summary>
internal static class ForegroundFullScreen
{
    /// <summary>系统判定「独占全屏」。</summary>
    private const int QunsRunningD3dFullScreen = 3;

    /// <summary>系统判定「演示模式」（全屏放映）。</summary>
    private const int QunsPresentationMode = 4;

    /// <summary>覆盖判定容差（像素）：窗口阴影 / 边框会让外接矩形差一两像素。</summary>
    private const int CoverTolerance = 2;

    /// <summary>当前前台是否有别的全屏程序；自己的窗口和桌面壳不算。</summary>
    public static bool IsActive()
    {
        // 独占全屏 / 演示模式下前台窗口矩形不一定铺满，先认系统判定
        if (Win32.SHQueryUserNotificationState(out var state) == 0 &&
            state is QunsRunningD3dFullScreen or QunsPresentationMode)
            return true;

        var hwnd = Win32.GetForegroundWindow();
        if (hwnd == 0 || !Win32.IsWindowVisible(hwnd) || Win32.IsIconic(hwnd)) return false;

        // 自己的全屏窗口（监控大屏、全屏画面）不算「别人在玩」
        Win32.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == (uint)Environment.ProcessId) return false;

        // 点桌面时前台会落到桌面壳上，它同样铺满整屏，但不是在全屏使用
        if (IsShellWindow(hwnd)) return false;

        if (!Win32.GetWindowRect(hwnd, out var rect)) return false;
        var monitor = Win32.MonitorFromWindow(hwnd, Win32.MONITOR_DEFAULTTONEAREST);
        var info = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
        if (!Win32.GetMonitorInfoW(monitor, ref info)) return false;

        // 铺满整块显示器（不是工作区）才算全屏：普通最大化会让出任务栏
        return rect.Left <= info.rcMonitor.Left + CoverTolerance
            && rect.Top <= info.rcMonitor.Top + CoverTolerance
            && rect.Right >= info.rcMonitor.Right - CoverTolerance
            && rect.Bottom >= info.rcMonitor.Bottom - CoverTolerance;
    }

    /// <summary>
    /// 把窗口抢到前台：前台锁生效时 SetForegroundWindow 会被系统静默忽略，
    /// 借前台窗口线程的输入队列（AttachThreadInput）再调一次才真的交接。
    /// </summary>
    public static bool TryTakeForeground(nint hwnd)
    {
        if (hwnd == 0 || !Win32.IsWindowVisible(hwnd)) return false;

        var foreground = Win32.GetForegroundWindow();
        if (foreground == hwnd) return true;

        var fgThread = foreground != 0 ? Win32.GetWindowThreadProcessId(foreground, out _) : 0;
        var self = Win32.GetCurrentThreadId();
        var attached = fgThread != 0 && fgThread != self && Win32.AttachThreadInput(self, fgThread, true);
        try
        {
            Win32.SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attached) Win32.AttachThreadInput(self, fgThread, false);
        }
        return Win32.GetForegroundWindow() == hwnd;
    }

    /// <summary>只重申置顶位（不动位置、不抢前台）：别的窗把层级插到上面后补一枪。</summary>
    public static void ReassertTopmost(nint hwnd)
    {
        if (hwnd == 0) return;
        Win32.SetWindowPos(hwnd, Win32.HWND_TOPMOST, 0, 0, 0, 0,
            Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
    }

    private static bool IsShellWindow(nint hwnd)
    {
        var sb = new StringBuilder(64);
        if (Win32.GetClassNameW(hwnd, sb, sb.Capacity) <= 0) return false;
        return sb.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
    }
}
