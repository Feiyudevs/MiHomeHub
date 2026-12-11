// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace MiHomeHub.Services;

/// <summary>
/// 现场取证：崩溃、以及「界面卡死」都落一份日志到 <c>%APPDATA%\Feiyu\MiHomeHub\logs\crash.log</c>。
///
/// 托盘常驻类程序出问题时用户只能描述「卡死了 / 闪退了」，没有栈就完全无从定位；
/// 这里把托管异常、UI 线程多久没响应、卡了多长时间和当时的系统信息一起记下来。
/// 只写本地文件，不上传任何内容。
/// </summary>
internal static class RuntimeDiagnostics
{
    private const string FileName = "crash.log";

    /// <summary>界面线程超过这个时长还没处理投递过来的空操作，就当成一次卡顿。</summary>
    private const int HangThresholdMs = 4000;

    /// <summary>一次卡死只记一条：两条记录之间至少隔这么久，避免卡住期间刷屏。</summary>
    private const long HangLogCooldownMs = 30_000;

    /// <summary>
    /// 轻卡顿门槛：4 秒的看门狗抓不到「顿一下」的量级，而那些恰恰是先兆。
    /// 界面线程 200ms 才处理一次空投递就记一条 note，用来尽早发现新的同步原生调用。
    /// </summary>
    private const int StallThresholdMs = 200;

    /// <summary>轻卡顿两拍之间的采样间隔。</summary>
    private const int StallSampleIntervalMs = 250;

    /// <summary>轻卡顿记录的最小间隔，避免同一次卡顿刷出十几行。</summary>
    private const long StallLogCooldownMs = 5000;

    /// <summary>启动前几秒本来就在解析 XAML、预热字体，这段不算「顿」，别记。</summary>
    private const int StallStartupGraceMs = 5000;

    /// <summary>真卡死期间不再记轻卡顿（那边已经有一条 hang 了）。</summary>
    private static int _hangInProgress;

    /// <summary>日志超过这个大小就从开头截掉一半，防止常驻程序把盘写满。</summary>
    private const long MaxLogBytes = 1_000_000;

    private static readonly object Gate = new();
    private static bool _installed;
    private static bool _hangWatchStarted;
    private static long _lastHangLogAt;

    /// <summary>
    /// 界面线程此刻正在做的事。调用方在可疑步骤前后各打一次点（结束时打回 "idle"）。
    /// 卡死日志靠它说明「卡在哪一步」——只写「卡了 30 秒」是没法定位的，
    /// 写「卡在 chrome.repair（DWM 压窗口外框）」才知道该去动哪。
    /// </summary>
    private static long _phaseAt;
    private static string _phase = "idle";

    private static string LogPath => Path.Combine(AppPaths.LogsDir, FileName);

    /// <summary>挂上托管异常记录。只碰 AppDomain / TaskScheduler，可以在 Avalonia 初始化之前调用。</summary>
    public static void Install()
    {
        if (_installed) return;
        _installed = true;

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Write("unhandled-exception", e.ExceptionObject as Exception);

        TaskScheduler.UnobservedTaskException += (_, e) =>
            Write("unobserved-task-exception", e.Exception);
    }

    /// <summary>
    /// 订阅 UI 线程异常。必须在 Avalonia 起来之后调用：启动早期碰 <c>Dispatcher.UIThread</c>
    /// 会把调度器绑到空实现上，随后 MainLoop 直接抛 PlatformNotSupportedException。
    /// </summary>
    public static void AttachUiThread()
    {
        try
        {
            Dispatcher.UIThread.UnhandledException += (_, e) => Write("ui-thread-exception", e.Exception);
        }
        catch
        {
            // 没有 UI 线程（安装器 / 各种探针），忽略
        }
    }

    /// <summary>给界面线程打个「正在做什么」的标记；步骤结束时打回 "idle"。</summary>
    public static void Phase(string name)
    {
        _phase = name;
        Interlocked.Exchange(ref _phaseAt, Environment.TickCount64);
    }

    /// <summary>随手记一条现场（例如某一步比正常慢很多），带时间戳进 crash.log。</summary>
    public static void Note(string text) => WriteRaw($"note: {text}");

    private static string PhaseText()
    {
        var name = _phase;
        var at = Interlocked.Read(ref _phaseAt);
        var spent = at == 0 ? 0 : Environment.TickCount64 - at;
        return $"{name}（已停留 {spent}ms）";
    }

    /// <summary>界面线程看门狗：在后台线程每秒投一次空操作，没被处理就记一次卡顿。</summary>
    public static void StartHangWatch()
    {
        if (_hangWatchStarted) return;
        _hangWatchStarted = true;

        var thread = new Thread(WatchLoop)
        {
            IsBackground = true,
            Name = "ui-hang-watch"
        };
        thread.Start();
    }

    private static void WatchLoop()
    {
        while (true)
        {
            Thread.Sleep(1000);
            try
            {
                var started = Environment.TickCount64;
                var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Dispatcher.UIThread.Post(() => pending.TrySetResult(true), DispatcherPriority.Normal);
                if (pending.Task.Wait(HangThresholdMs)) continue;

                Interlocked.Exchange(ref _hangInProgress, 1);
                var now = Environment.TickCount64;
                if (now - Interlocked.Read(ref _lastHangLogAt) >= HangLogCooldownMs)
                {
                    Interlocked.Exchange(ref _lastHangLogAt, now);
                    WriteRaw($"hang: pid={Environment.ProcessId} 界面线程 {HangThresholdMs}ms 内没有响应，最后停在 {PhaseText()}，仍在等它恢复…");
                }

                // 一直等到它真的处理完这一拍，把总卡顿时长补记一条
                while (!pending.Task.Wait(2000)) { }
                WriteRaw($"hang: pid={Environment.ProcessId} 界面线程恢复，这次卡顿约 {Environment.TickCount64 - started}ms，停在 {PhaseText()}");
                Interlocked.Exchange(ref _hangInProgress, 0);
            }
            catch
            {
                Interlocked.Exchange(ref _hangInProgress, 0);
                // 看门狗自己绝不能把进程带崩
            }
        }
    }

    /// <summary>
    /// 轻卡顿采样：每 250ms 往界面线程投一次空操作，量它多久被处理。
    /// 超过 200ms 就记一条 <c>note: ui-stall</c>，给「感觉有点顿但说不上来」的现场留证据。
    /// 线程只做计时，不改任何界面状态。
    /// </summary>
    public static void StartStallSampler()
    {
        if (_stallSamplerStarted) return;
        _stallSamplerStarted = true;
        _stallStartedAt = Environment.TickCount64;

        var thread = new Thread(StallLoop)
        {
            IsBackground = true,
            Name = "ui-stall-sampler"
        };
        thread.Start();
    }

    private static bool _stallSamplerStarted;
    private static long _stallStartedAt;
    private static long _lastStallLogAt;

    private static void StallLoop()
    {
        while (true)
        {
            Thread.Sleep(StallSampleIntervalMs);
            // 真卡死由看门狗负责，两条日志不要叠在一起
            if (Volatile.Read(ref _hangInProgress) != 0) continue;
            // 启动预热阶段不算卡顿
            if (Environment.TickCount64 - _stallStartedAt < StallStartupGraceMs) continue;

            try
            {
                var started = Environment.TickCount64;
                var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Dispatcher.UIThread.Post(() => pending.TrySetResult(true), DispatcherPriority.Normal);
                // 等不到 1 秒说明已经是卡死级别，留给看门狗
                if (!pending.Task.Wait(1000)) continue;

                var spent = Environment.TickCount64 - started;
                if (spent < StallThresholdMs) continue;

                var now = Environment.TickCount64;
                if (now - Interlocked.Read(ref _lastStallLogAt) < StallLogCooldownMs) continue;
                Interlocked.Exchange(ref _lastStallLogAt, now);
                WriteRaw($"note: ui-stall pid={Environment.ProcessId} 界面线程 {spent}ms 才处理空投递，停在 {PhaseText()}");
            }
            catch
            {
                // 采样线程同样不能影响程序
            }
        }
    }

    private static void Write(string kind, Exception? exception)
    {
        var text = new StringBuilder();
        text.AppendLine($"=== {kind} ===");
        text.AppendLine($"time={DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  pid={Environment.ProcessId}");
        text.AppendLine($"system={Environment.OSVersion.VersionString}  runtime={Environment.Version}");
        text.AppendLine($"args={string.Join(' ', Environment.GetCommandLineArgs())}");
        if (exception is not null) text.AppendLine(exception.ToString());
        WriteRaw(text.ToString().TrimEnd());
        if (exception is not null) Telemetry.CrashReporter.Report(kind, exception);
    }

    private static void WriteRaw(string text)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.LogsDir);
                if (File.Exists(LogPath) && new FileInfo(LogPath).Length > MaxLogBytes)
                {
                    // 只留后一半：现场最重要的是最近几次
                    var all = File.ReadAllText(LogPath, Encoding.UTF8);
                    var keepFrom = all.Length / 2;
                    var nextBreak = all.IndexOf('\n', keepFrom);
                    File.WriteAllText(LogPath,
                        nextBreak > 0 ? all[(nextBreak + 1)..] : all[keepFrom..], Encoding.UTF8);
                }

                File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} {text}{Environment.NewLine}", Encoding.UTF8);
            }
            catch
            {
                // 写日志失败不能影响程序本身
            }
        }
    }
}
