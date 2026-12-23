// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Services;

namespace MiHomeHub.Services.Windows;

/// <summary>
/// 内存整理工具：在窗口收进托盘等空闲时机回收托管内存并收缩工作集，
/// 对常驻托盘类应用可有效降低任务管理器中的常驻内存占用。
/// 参考 Feido 项目「贴底隐藏时的内存优化」实现。
/// </summary>
public static class MemoryTrimmer
{
    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr min, IntPtr max);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    // macOS 的等价物：让 malloc 归还空闲页给系统（与 SetProcessWorkingSetSize 同样的目的）。
    // zone 传 NULL 表示默认 malloc zone，goal 传 0 表示尽可能多地释放。
    [DllImport("/usr/lib/libSystem.dylib")]
    private static extern int malloc_zone_pressure_relief(IntPtr zone, nuint goal);

    /// <summary>上一次完整回收的 UTC ticks（0 = 从未回收），用 Interlocked 读写，避免并发撕裂。</summary>
    private static long _lastTrimTicks;

    /// <summary>
    /// 所有回收共用的串行闸：两条线程同时跑完整 GC 会一起停在同一段 STW 里，
    /// 界面卡顿翻倍；工作集也会刚被一条压下去、又被另一条重新打回来。
    /// </summary>
    private static readonly SemaphoreSlim TrimGate = new(1, 1);

    /// <summary>界面卸载回收的节流判定闸：保证「6 秒内只做一轮」不会两条线程一起通过。</summary>
    private static readonly object ReleasedTrimLock = new();

    /// <summary>
    /// 回收内存：压缩 LOH、执行完整 GC，并请示操作系统收缩工作集。
    /// 内置 10 秒节流，避免频繁触发。
    /// </summary>
    public static void Trim() => TryTrim(out _);

    /// <summary>尝试自动回收；被节流时返回剩余等待时间，供滚停的一次性定时器延后重试。</summary>
    internal static bool TryTrim(out TimeSpan retryAfter)
    {
        retryAfter = TimeSpan.Zero;
        var now = DateTimeOffset.UtcNow.UtcTicks;
        var last = Interlocked.Read(ref _lastTrimTicks);
        var remaining = TimeSpan.FromSeconds(10) - TimeSpan.FromTicks(now - last);
        if (remaining > TimeSpan.Zero)
        {
            retryAfter = remaining;
            return false;
        }
        // 两条线程同时到这一步时只有一条能占住这次回收机会，另一条按节流处理
        if (Interlocked.CompareExchange(ref _lastTrimTicks, now, last) != last)
        {
            retryAfter = TimeSpan.FromSeconds(10);
            return false;
        }
        DoTrim(markThrottle: false);
        return true;
    }

    /// <summary>
    /// 强制回收内存：忽略节流限制，用于窗口隐藏等关键时机。
    /// 在后台线程异步执行，不阻塞调用方（如关闭/收起窗口）。
    /// </summary>
    public static void TrimForce()
    {
        DoTrim(blocking: false);
    }

    /// <summary>
    /// 界面收起（停靠）时做一次后台回收：延迟后可配置、不做 LOH 压缩、不等终结器、不阻塞界面。
    /// 主界面内容树保留不拆，所以这轮主要回收轮询等产生的垃圾并压工作集（物理内存照样归还系统，
    /// 任务管理器里的占用会在几秒内回落），唤回时内容还在、不用重建。
    /// <para>
    /// 这里**必须**走 non-blocking GC：blocking 的完整回收会让所有托管线程（UI 也在内）
    /// 整段停住，实测单次 300~650ms，而双击桌面收起组件后这一下正好落在用户盯桌面的时候，
    /// 看起来就是「双击隐藏卡一下，双击显示却没事」——显示那条路压根不做回收。
    /// </para>
    /// </summary>
    internal static void TrimReleasedUi(int delayMilliseconds = 3000)
    {
        StartBackgroundThread("MemoryTrimReleasedUi", () =>
        {
            if (delayMilliseconds > 0) Thread.Sleep(delayMilliseconds);
            // 主界面收起和桌面组件收起经常前后脚各来一次：6 秒内只做一轮完整 GC。
            // 节流放在拿到串行闸之后再判：排队期间已经跑过一轮的话这一条直接作废，
            // 既不会两条线程同时 GC，也不会把先后两次收起放大成两轮回收。
            if (!TryEnterReleasedTrim()) return;
            try { TrimBackground(); }
            finally { TrimGate.Release(); }
        });
    }

    /// <summary>拿到回收串行闸，并确认这一轮没被 6 秒节流挡掉；返回 true 时调用方负责 Release。</summary>
    private static bool TryEnterReleasedTrim()
    {
        TrimGate.Wait();
        lock (ReleasedTrimLock)
        {
            var now = DateTime.UtcNow.Ticks;
            if (now - _lastReleasedTrimTicks < TimeSpan.FromSeconds(6).Ticks)
            {
                TrimGate.Release();
                return false;
            }
            _lastReleasedTrimTicks = now;
            return true;
        }
    }

    /// <summary>
    /// 回收这类后台活不能扔进线程池：池里的线程被网络请求、轮询卡住时，这条任务可能排队几十秒
    /// 才开始跑；而它内部还要 Sleep 近一秒，占着池线程只会让别的活更难排上。专用后台线程最省事。
    /// </summary>
    private static void StartBackgroundThread(string name, Action body)
    {
        var thread = new Thread(() =>
        {
            try { body(); }
            catch (Exception ex) { Console.WriteLine($"[MemoryTrimmer] {name} 失败: {ex.Message}"); }
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = name,
        };
        thread.Start();
    }

    /// <summary>
    /// 界面卸载后的后台回收：发起非阻塞 GC，等后台线程收完再归还空闲页。
    /// 全程只占用本条后台线程，界面那一拍早已放行。
    /// <para>
    /// 工作集收缩额外加一道「用户空闲」闸：收缩本身只要几毫秒，但被赶走的页在
    /// 下一次重绘、下一次点按时要重新从 pagefile 读回来 —— 那阵缺页风暴才是
    /// 「刚收起组件，随手一晃鼠标就一顿」的来源。所以先等用户停手，见
    /// <see cref="WaitForUserIdleThenShrink"/>。
    /// </para>
    /// </summary>
    private static void TrimBackground()
    {
        try
        {
            Console.WriteLine("[MemoryTrimmer] 界面卸载回收（后台，不阻塞界面）");

            // blocking:false = 后台 GC：标记/清除跑在专用后台线程，应用线程只在极短的
            // 暂停窗口里被挂住几毫秒，而不是整段回收期间一起停。
            GC.Collect(2, GCCollectionMode.Forced, blocking: false);

            // 只等这条后台线程：让后台 GC 与终结器线程把对象真收完，
            // 否则紧接着压工作集，页还被已死对象占着，压不下去（以前「内存不降」的原因）。
            Thread.Sleep(800);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: false);
            Thread.Sleep(400);

            WaitForUserIdleThenShrink();

            using var process = System.Diagnostics.Process.GetCurrentProcess();
            var workingSetMb = process.WorkingSet64 / 1024 / 1024;
            var privateMemoryMb = process.PrivateMemorySize64 / 1024 / 1024;
            var heapMb = GC.GetTotalMemory(false) / 1024 / 1024;
            Console.WriteLine(
                $"[MemoryTrimmer] 后台回收完成, 托管堆={heapMb}MB, " +
                $"工作集={workingSetMb}MB, 私有内存={privateMemoryMb}MB");
            RuntimeDiagnostics.Note($"[mem] 收起回收 托管堆={heapMb}MB 工作集={workingSetMb}MB 私有={privateMemoryMb}MB");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MemoryTrimmer] 后台回收失败: {ex.Message}");
        }
    }

    /// <summary>等用户停手再收缩工作集，最多等这么久；超时说明一直在忙，照收。</summary>
    private const int MaxWaitForIdleMs = 5000;

    /// <summary>
    /// GC 跑完再决定什么时候赶页。
    /// <para>
    /// 这里原来只判一次「系统输入已空闲 5 秒」，不满足就整轮放弃 —— 可点「关闭 / 最小化」
    /// 那一下本身就是一次输入，而这一轮恰在收起后约 4 秒跑完，距那次点击必然不足 5 秒，
    /// 于是只要窗口是手动收起的，工作集就<b>永远</b>不会被收缩：GC 做了，任务管理器里的
    /// 占用却一点不降，要等系统自己按压力回收，看起来就是几十秒后才「回收完成」。
    /// </para>
    /// <para>
    /// 现在改成等手停下来再压，最多等 <see cref="MaxWaitForIdleMs"/>；超时说明用户一直在忙，
    /// 此时离收起已经很久，随时唤回的概率很低，直接压。
    /// </para>
    /// </summary>
    private static void WaitForUserIdleThenShrink()
    {
        var waited = 0;
        while (IdleMilliseconds() < IdleBeforeShrinkMs)
        {
            if (waited >= MaxWaitForIdleMs)
            {
                Console.WriteLine($"[MemoryTrimmer] 等了 {waited / 1000}s 用户仍在操作，直接收缩工作集");
                break;
            }
            Thread.Sleep(500);
            waited += 500;
        }

        // 让操作系统回收物理内存页（任务管理器/活动监视器中立即下降）
        if (OperatingSystem.IsWindows())
            SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
        else if (OperatingSystem.IsMacOS())
            malloc_zone_pressure_relief(IntPtr.Zero, 0);
    }

    /// <summary>收缩工作集前要求用户已经停下多久（毫秒）：短于这个值说明还在操作，别赶页。</summary>
    private const long IdleBeforeShrinkMs = 5000;

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    /// <summary>
    /// 距最后一次全系统输入（鼠标 / 键盘）过了多久。取不到就当「无穷久」——
    /// 判不出来时宁可照旧收缩，也不能因为这个检测失败就永久不回收。
    /// </summary>
    private static long IdleMilliseconds()
    {
        if (!OperatingSystem.IsWindows()) return long.MaxValue;
        try
        {
            var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
            if (!GetLastInputInfo(ref info)) return long.MaxValue;
            // dwTime 是 32 位 tick，按无符号差值算，跨 49.7 天回绕也不会算成负数
            return (uint)(Environment.TickCount64 - info.dwTime);
        }
        catch
        {
            return long.MaxValue;
        }
    }

    /// <summary>上一次「界面卸载」回收的时间（UtcTicks），用于把前后脚到达的重复请求合并成一次；读写都在 ReleasedTrimLock 内。</summary>
    private static long _lastReleasedTrimTicks;

    /// <summary>
    /// 阻塞式强制回收：GC 同步完成后再返回，用于启动隐藏等 UI 不可见的场景。
    /// <paramref name="compactLoh"/> 关掉时不做 LOH 压缩：压缩会把整段大对象堆搬一遍，
    /// 所有页被重新触碰、工作集瞬间涨回去，遇到大堆还会让 UI 停好几秒（实测 4 秒）。
    /// </summary>
    public static void TrimBlocking(bool compactLoh = true)
    {
        DoTrim(blocking: true, compactLoh: compactLoh);
    }

    /// <summary>
    /// 延迟整理内存：等待 UI 渲染/数据加载稳定后再回收，避免收缩工作集卡掉动画帧。
    /// </summary>
    public static void TrimDelayed(int delayMilliseconds)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMilliseconds);
                Trim();
            }
            catch
            {
                // 后台任务，忽略异常
            }
        });
    }

    /// <summary>
    /// 启动后延时做一次回收，但**只在主界面不可见时**真做。
    /// <para>
    /// 完整 GC 会让所有托管线程（含界面线程）停 300~650ms（实测 20:08~20:31 多次 crash.log 的
    /// <c>ui-stall</c>），而启动后五六秒正是用户开始点的时候 —— 那一下就表现为「刚起来卡一下」。
    /// 界面已经收进托盘 / 最小化时没人看得见，回收亏的只是后台时间；界面还开着就跳过，
    /// 反正收起窗口时 <see cref="TrimReleasedUi"/> 会再收一遍。
    /// </para>
    /// </summary>
    public static void TrimWhenHidden(int delayMilliseconds)
    {
        Avalonia.Threading.DispatcherTimer.RunOnce(() =>
        {
            try
            {
                var main = (Avalonia.Application.Current?.ApplicationLifetime
                            as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
                           ?.MainWindow;
                if (main is null) return;
                // 用户正看着界面：不做阻塞式回收（隐藏/最小化那条路径会补上）
                if (main.IsVisible && main.WindowState != Avalonia.Controls.WindowState.Minimized) return;
                TrimReleasedUi(delayMilliseconds: 0);
            }
            catch
            {
                // 回收只是省内存，失败不影响运行
            }
        }, TimeSpan.FromMilliseconds(delayMilliseconds));
    }

    private static void DoTrim(bool blocking = false, bool releaseUnusedMemory = false, bool compactLoh = true, bool markThrottle = true)
    {
        if (markThrottle)
            Interlocked.Exchange(ref _lastTrimTicks, DateTimeOffset.UtcNow.UtcTicks);

        // 所有回收都得先过串行闸，避免和界面卸载那轮 GC 撞在一起
        if (!blocking)
        {
            Task.Run(() =>
            {
                TrimGate.Wait();
                try { RunTrim(blocking: false, releaseUnusedMemory, compactLoh); }
                finally { TrimGate.Release(); }
            });
            return;
        }
        TrimGate.Wait();
        try { RunTrim(blocking: true, releaseUnusedMemory, compactLoh); }
        finally { TrimGate.Release(); }
    }

    private static void RunTrim(bool blocking, bool releaseUnusedMemory, bool compactLoh)
    {
        try
        {
            Console.WriteLine($"[MemoryTrimmer] 开始回收 blocking={blocking} compactLoh={compactLoh}");

            // 完整 GC；compacting 只在明确要求时才开（见 TrimBlocking 的注释）
            var mode = releaseUnusedMemory ? GCCollectionMode.Aggressive : GCCollectionMode.Forced;
            // Aggressive要求同步GC；调用本身仍在后台任务，不阻塞关闭窗口的调用栈。
            bool waitForGc = blocking || releaseUnusedMemory;
            if (compactLoh)
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, mode, blocking: waitForGc, compacting: compactLoh);
            GC.WaitForPendingFinalizers();

            // 第二轮：回收 Finalizer 释放的对象
            if (compactLoh)
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, mode, blocking: waitForGc, compacting: compactLoh);
            GC.WaitForPendingFinalizers();

            // 让操作系统回收物理内存页（任务管理器/活动监视器中立即下降）
            if (OperatingSystem.IsWindows())
                SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
            else if (OperatingSystem.IsMacOS())
                malloc_zone_pressure_relief(IntPtr.Zero, 0);

            using var process = System.Diagnostics.Process.GetCurrentProcess();
            var workingSetMb = process.WorkingSet64 / 1024 / 1024;
            var privateMemoryMb = process.PrivateMemorySize64 / 1024 / 1024;
            Console.WriteLine(
                $"[MemoryTrimmer] 回收完成, 托管堆={GC.GetTotalMemory(false) / 1024 / 1024}MB, " +
                $"工作集={workingSetMb}MB, 私有内存={privateMemoryMb}MB");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MemoryTrimmer] 内存整理失败: {ex.Message}");
        }
    }
}
