// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Runtime.Versioning;
using System.Threading;
using Avalonia.Threading;

namespace MiHomeHub.Services.Windows;

/// <summary>
/// 桌面归属：整台机器只有一块桌面，桌面组件同一时刻只能由一个实例往上面贴。
///
/// <see cref="SingleInstance"/> 对源码目录 / worktree 跑出来的 exe 按仓库路径分了 scope，
/// 几份构建可以同时开着；但它们读的是同一份 desktop.json，贴出来的卡片位置完全重合，
/// 玻璃宿主（HostBackdropBrush）会把另一个实例的卡片内容当成背景采进来、糊成一层鬼影。
/// 这里再抢一把**不带 scope** 的全局锁：拿到的实例才允许建桌面卡窗，其余实例只保留设置与配置。
///
/// 优先级：安装版与一键编译的 publish 产物（<see cref="SingleInstance.IsDesktopPriority"/>）启动时，
/// 如果桌面正被某个 worktree 的开发实例占着，会先拉响让位信号，开发实例听到后收起自己的卡片、放锁，
/// 高优先级实例随后接管——用户日常盯着的那一份永远是它。低优先级实例之间则先到先得。
/// macOS 的 .NET 没有命名互斥体，和 <see cref="SingleInstance"/> 一样改用独占锁文件（没有让位机制，先到先得）。
/// </summary>
internal static class DesktopOwner
{
    private const string MutexName = @"Local\MiHomeHub.DesktopOwner";
    private const string YieldEventName = @"Local\MiHomeHub.DesktopOwnerYield";

    /// <summary>重启 / 静默更新时新进程比旧进程先起来，这里等旧进程放锁；开发实例撞上别人就直接让。</summary>
    private static readonly TimeSpan PriorityWait = TimeSpan.FromSeconds(3);

    private static Mutex? _mutex;
    private static FileStream? _lockFile;
    private static EventWaitHandle? _yieldEvent;
    private static RegisteredWaitHandle? _yieldWait;
    private static Action? _onYield;

    /// <summary>本实例此刻是否拥有桌面（可以建卡窗）。让位后会变 false。</summary>
    internal static bool IsOwner { get; private set; }

    /// <summary>
    /// 抢桌面。<paramref name="priority"/>：生产实例传 true，会等旧进程放锁并叫占着桌面的实例让位。
    /// <paramref name="onYield"/>：被生产实例顶掉时回调（已切回 UI 线程），调用方负责收窗。
    /// </summary>
    internal static bool TryAcquire(bool priority, Action onYield)
    {
        if (OperatingSystem.IsWindows()) return TryAcquireWindows(priority, onYield);
        return TryAcquireMac();
    }

    [SupportedOSPlatform("windows")]
    private static bool TryAcquireWindows(bool priority, Action onYield)
    {
        if (priority)
        {
            // 先叫占着桌面的开发实例让位，再去等锁（它收窗 + 放锁需要一两拍）
            try { using var claim = new EventWaitHandle(false, EventResetMode.ManualReset, YieldEventName); claim.Set(); }
            catch (Exception ex) { DesktopLog.Write($"[desktop-owner] 让位信号置位失败：{ex.Message}"); }
        }

        try
        {
            _mutex = new Mutex(false, MutexName, out _);
            bool got;
            try
            {
                got = _mutex.WaitOne(priority ? PriorityWait : TimeSpan.Zero);
            }
            catch (AbandonedMutexException)
            {
                // 上一个持有者带着锁被杀了（build.cmd 杀旧实例、任务管理器结束进程）：
                // 抛这个异常时锁已经归本线程，按拿到处理，否则就是「握着锁却不建卡窗」
                got = true;
                DesktopLog.Write("[desktop-owner] 上一个持有者未正常放锁（被强杀），锁已由本实例接管");
            }
            if (!got)
            {
                _mutex.Dispose();
                _mutex = null;
                return false;
            }
        }
        catch (Exception ex)
        {
            // 抢锁失败不能把桌面组件整个弄没：按「拥有桌面」继续，最多回到多实例叠加的旧行为
            DesktopLog.Write($"[desktop-owner] 抢锁异常，按拥有桌面继续：{ex.Message}");
            IsOwner = true;
            return true;
        }

        if (priority)
        {
            // 接管后复位：否则信号一直亮着，高优先级实例退出后下一个低优先级实例一起来就会白白让位
            try { using var claim = EventWaitHandle.OpenExisting(YieldEventName); claim.Reset(); } catch { }
            IsOwner = true;
            return true;
        }

        // 开发实例：监听让位信号，高优先级实例启动时收窗放锁
        _onYield = onYield;
        try
        {
            _yieldEvent = new EventWaitHandle(false, EventResetMode.ManualReset, YieldEventName);
            if (_yieldEvent.WaitOne(0))
            {
                // 信号在我们挂监听之前就亮了（高优先级实例刚好在启动）：直接当作收到
                _yieldEvent.Dispose();
                _yieldEvent = null;
                _mutex.ReleaseMutex();
                _mutex.Dispose();
                _mutex = null;
                return false;
            }
            _yieldWait = ThreadPool.RegisterWaitForSingleObject(_yieldEvent, OnYieldSignal, null, -1, executeOnlyOnce: true);
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"[desktop-owner] 让位信号监听失败：{ex.Message}");
        }

        IsOwner = true;
        return true;
    }

    /// <summary>线程池回调：切回 UI 线程收窗，再放锁让生产实例接手。</summary>
    [SupportedOSPlatform("windows")]
    private static void OnYieldSignal(object? state, bool timedOut)
    {
        if (!IsOwner) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsOwner) return;
            IsOwner = false;
            DesktopLog.Write("[desktop-owner] 高优先级实例启动，本实例让出桌面");
            try { _onYield?.Invoke(); } catch (Exception ex) { DesktopLog.Write($"[desktop-owner] 让位收窗失败：{ex.Message}"); }
            Release();
        });
    }

    private static bool TryAcquireMac()
    {
        try
        {
            var path = Path.Combine(AppPaths.DataDir, "desktop-owner.lock");
            _lockFile = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            IsOwner = true;
            return true;
        }
        catch (IOException)
        {
            _lockFile = null;
            return false;
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"[desktop-owner] 锁文件异常，按拥有桌面继续：{ex.Message}");
            return true;
        }
    }

    /// <summary>托盘「重启」前放锁，否则新进程抢不到、起来就是一张没有桌面组件的空桌面。</summary>
    internal static void Release()
    {
        IsOwner = false;
        try { _yieldWait?.Unregister(null); } catch { }
        _yieldWait = null;
        try { _yieldEvent?.Dispose(); } catch { }
        _yieldEvent = null;
        _onYield = null;
        try { _mutex?.ReleaseMutex(); } catch { /* 非拥有线程调用会抛，忽略 */ }
        _mutex?.Dispose();
        _mutex = null;
        try { _lockFile?.Dispose(); } catch { }
        _lockFile = null;
    }
}
