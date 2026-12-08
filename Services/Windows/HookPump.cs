// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.Services.Windows;

/// <summary>
/// 低层输入钩子的专用线程。
///
/// 低层钩子（WH_MOUSE_LL / WH_KEYBOARD_LL）是**全局同步**的：系统把每一次鼠标、按键事件先交给
/// 装钩子的那条线程，等它返回才继续投递给前台程序。所以这条线程一旦被别的事占住，整台机器的
/// 输入就跟着一起排队。以前的装法挂在 Avalonia 的 UI 线程上——UI 线程做一次布局、切一次主题、
/// 被窗口消息链拖一下，全系统就一起卡（2026-11-29 实测：外部强制置顶 + 最小化前台窗口，秒级卡死）。
///
/// 这里把钩子挪到一条独立线程：它只跑消息泵，回调里只判断时间与坐标，判定结果 Post 回 UI 线程。
/// UI 线程再怎么堵，系统输入照常放行，最坏退化成「双击 / 快捷键晚半拍」。
/// 低层钩子只要求装它的线程有消息循环，并不要求是 UI 线程。
/// </summary>
internal static class HookPump
{
    private const uint WM_QUIT = 0x0012;
    private const uint PM_NOREMOVE = 0x0000;
    private const string ExecMessageName = "MiHomeHub.HookPump.Exec";

    private static readonly object Gate = new();
    private static readonly ConcurrentQueue<Action> Queue = new();
    private static readonly ManualResetEventSlim Ready = new(false);

    private static Thread? _thread;
    private static uint _threadId;
    private static uint _execMessage;
    private static volatile bool _running;

    private static bool _gateChecked;
    private static bool _disabled;
    private static string _disabledWhy = "";

    /// <summary>泵是否已经在跑：装钩子必须先确认它起来了，否则回调没人投递。</summary>
    public static bool Running => _running;

    /// <summary>本机是否明确禁用全局钩子（--no-hooks / hooks.off / 环境变量）。救砖用，不需要远程点鼠标。</summary>
    public static bool Disabled
    {
        get
        {
            if (!_gateChecked) EvaluateGate();
            return _disabled;
        }
    }

    /// <summary>
    /// 起钩子线程（幂等）。返回 false 表示没起来：要么被明确禁用，要么线程没能在超时内就绪。
    /// </summary>
    public static bool Start()
    {
        // 整套泵都建在 Win32 消息循环上（GetCurrentThreadId / PostThreadMessageW），
        // macOS 没有低层钩子这回事：那边走 CGEventTap / Carbon 热键，不需要这条线程。
        if (!OperatingSystem.IsWindows())
        {
            DesktopLog.Write("hook pump skipped（非 Windows：由平台自己的输入后端接管）");
            return false;
        }

        if (!_gateChecked) EvaluateGate();
        if (_disabled)
        {
            DesktopLog.Write($"hook pump disabled（{_disabledWhy}）：不装任何全局输入钩子");
            return false;
        }

        lock (Gate)
        {
            if (_running) return true;
            Ready.Reset();
            _thread = new Thread(Pump) { IsBackground = true, Name = "MiHomeHub.HookPump" };
            try { _thread.SetApartmentState(ApartmentState.STA); } catch { /* 平台不支持就按 MTA 跑 */ }
            _thread.Start();
        }

        if (!Ready.Wait(TimeSpan.FromSeconds(3)))
        {
            DesktopLog.Write("hook pump start → timeout");
            return false;
        }

        return _running;
    }

    /// <summary>
    /// 把一件事丢到钩子线程去执行（装 / 卸钩子、改快捷键绑定）。
    /// 泵没起来时就地执行：那种情况下本来就没有钩子，不存在跨线程竞争。
    /// </summary>
    public static void Post(Action action)
    {
        if (!_running)
        {
            action();
            return;
        }

        Queue.Enqueue(action);
        PostThreadMessageW(_threadId, _execMessage, nint.Zero, nint.Zero);
    }

    /// <summary>同步版：装钩子要立刻拿到结果，界面得据此显示「快捷键是否可用」。</summary>
    public static bool Invoke(Action action, int timeoutMs = 2000)
    {
        if (!_running)
        {
            action();
            return true;
        }

        using var done = new ManualResetEventSlim(false);
        Queue.Enqueue(() =>
        {
            try { action(); }
            catch (Exception ex) { DesktopLog.Write($"hook pump invoke failed → {ex.Message}"); }
            finally { done.Set(); }
        });
        PostThreadMessageW(_threadId, _execMessage, nint.Zero, nint.Zero);
        return done.Wait(timeoutMs);
    }

    public static void Stop()
    {
        if (_threadId != 0) PostThreadMessageW(_threadId, WM_QUIT, nint.Zero, nint.Zero);
    }

    private static void EvaluateGate()
    {
        _gateChecked = true;

        if (Environment.GetEnvironmentVariable("MIHOMEHUB_NO_HOOKS") is "1" or "true" or "on")
        {
            _disabled = true;
            _disabledWhy = "env MIHOMEHUB_NO_HOOKS";
            return;
        }

        foreach (var arg in Environment.GetCommandLineArgs())
        {
            if (arg is "--no-hooks" or "--no-input-hooks")
            {
                _disabled = true;
                _disabledWhy = arg;
                return;
            }
        }

        try
        {
            if (File.Exists(Path.Combine(AppPaths.Dir, "hooks.off")))
            {
                _disabled = true;
                _disabledWhy = "hooks.off";
            }
        }
        catch
        {
            // 数据目录读不到就不算禁用
        }
    }

    private static void Pump()
    {
        _threadId = GetCurrentThreadId();
        _execMessage = DesktopNative.RegisterWindowMessageW(ExecMessageName);

        // 线程的消息队列是懒创建的：不先碰一次 USER32，PostThreadMessage 会直接丢消息
        PeekMessageW(out _, nint.Zero, 0, 0, PM_NOREMOVE);

        _running = true;
        Ready.Set();

        try
        {
            while (true)
            {
                var r = GetMessageW(out var msg, nint.Zero, 0, 0);
                if (r == 0) break;   // WM_QUIT
                if (r < 0) break;    // 出错

                if (msg.message == _execMessage)
                {
                    Drain();
                    continue;
                }

                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"hook pump loop died → {ex.Message}");
        }
        finally
        {
            _running = false;
        }
    }

    private static void Drain()
    {
        while (Queue.TryDequeue(out var action))
        {
            try { action(); }
            catch (Exception ex) { DesktopLog.Write($"hook pump action failed → {ex.Message}"); }
        }
    }

    // ===== Win32 =====

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool PeekMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, nint wParam, nint lParam);
}
