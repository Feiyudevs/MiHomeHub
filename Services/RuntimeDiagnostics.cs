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
/// 现场取证：崩溃、以及「界面卡死」都落一份日志到 <c>%APPDATA%\Feiyu\MiHomeHub\crash.log</c>。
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

    private static string LogPath => Path.Combine(AppPaths.Dir, FileName);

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

                var now = Environment.TickCount64;
                if (now - Interlocked.Read(ref _lastHangLogAt) >= HangLogCooldownMs)
                {
                    Interlocked.Exchange(ref _lastHangLogAt, now);
                    WriteRaw($"hang: pid={Environment.ProcessId} 界面线程 {HangThresholdMs}ms 内没有响应，最后停在 {PhaseText()}，仍在等它恢复…");
                }

                // 一直等到它真的处理完这一拍，把总卡顿时长补记一条
                while (!pending.Task.Wait(2000)) { }
                WriteRaw($"hang: pid={Environment.ProcessId} 界面线程恢复，这次卡顿约 {Environment.TickCount64 - started}ms，停在 {PhaseText()}");
            }
            catch
            {
                // 看门狗自己绝不能把进程带崩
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
    }

    private static void WriteRaw(string text)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.Dir);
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
