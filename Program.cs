// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Media;
using MiHomeHub.Services;
using MiHomeHub.Services.Diagnostics;
using MiHomeHub.Services.MacOS;
using MiHomeHub.Services.Setup;
using System;
using MiHomeHub.Services.Windows;

namespace MiHomeHub;

internal sealed class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // 数据目录先归位：旧 MiHome 目录 → 新 MiHomeHub，旧平铺文件 → config / data。
        // 必须早于安装器与所有 Store：它们都按新路径读配置，晚一步就会看不到用户原有设置。
        AppPaths.TryMigrateLegacy();
        AppPaths.TryMigrateLayout();

        // 隐私锁定密码要早于主视图模型 / 托盘菜单读出来：设置页的开关状态、托盘里的「锁定」入口
        // 都按「有没有设过密码」决定，晚一步首帧就是错的
        Services.PrivacyLockStore.Load();

        // 安装/卸载入口必须早于单实例、托盘与所有探针：--setup / --uninstall 参数由这里接管。
        // macOS 不做程序内安装（走 .app/.dmg 打包分发），整个 Setup 分支在非 Windows 上跳过。
        if (OperatingSystem.IsWindows() && SetupEntry.TryRun(args)) return;

        // 更新的无界面安装：不启 Avalonia、不建窗口，跑完事务后拉起新版本再结束本进程
        if (OperatingSystem.IsWindows() && SetupEntry.Active && SetupEntry.Options is { Silent: true } silentOptions)
            Environment.Exit(SilentSetup.Run(silentOptions));

        // 日志、诊断产物、缩略图缓存都收在固定子目录，这里在后台做一次整理并每 6 小时复查
        Services.StorageHousekeeping.Start();

        // 崩溃与「界面卡死」都落到 crash.log：常驻托盘的应用出问题时，用户只能描述
        // 「卡死 / 闪退」，没有现场信息就无从定位。这里尽量早挂上，连启动期异常一起收。
        Services.RuntimeDiagnostics.Install();

        // 所有只读诊断探针集中在这里：命中就执行并退出（见 Services/Diagnostics/ProbeLauncher）。
        if (ProbeLauncher.RunIfRequested(args)) return;

        // 官方中文规格库先在后台预热，设备面板打开时直接命中；失败不影响启动。
        _ = System.Threading.Tasks.Task.Run(MiotStdLib.WarmupAsync);

        // 窗口尺寸自检（--self-test）：要开真窗口做回归，但不碰单实例互斥体，
        // 否则用户正开着应用时自检会被顶掉、只留下一个唤起信号。
        // 滚动取证（--scroll-probe）同理：自己开一扇窗逐帧推滚动，不抢用户的实例。
        var isSelfTest = args.Any(a => string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase))
            || args.Any(a => string.Equals(a, "--scroll-probe", StringComparison.OrdinalIgnoreCase));

        // 单实例：已有常驻进程时唤起它的主界面，自己直接退出
        // 安装界面是独立任务，不抢主程序互斥体（否则托盘实例会把它顶回去）
        if (!isSelfTest && !SetupEntry.Active && !SingleInstance.TryAcquire())
        {
            // launchd（开机自启）拉起来的副本：安静退出。
            // 它不是用户点的，不该把已有实例的主窗口顶出来
            //（launchd 每次 bootstrap 都会拉一个副本，用户看到的就是「刚启动就自己弹窗」）。
            if (MacOsLaunchAgent.LaunchedByLaunchd)
            {
                DesktopLog.Write("single-instance: launchd 副本，安静退出");
                return;
            }
            SingleInstance.SignalShowMain();
            return;
        }
        // 上次崩溃可能没来得及发出去：这里在后台补发一遍（匿名统计关着时不产生任何请求）
        Services.Telemetry.CrashReporter.FlushPending();

        // macOS：先把显示器唤醒再初始化渲染管线。显示器处在睡眠/待机时，
        // Avalonia.Native 的渲染计时器（CVDisplayLink）建不起来，平台初始化会直接抛
        // “Avalonia.Native was not able to start the RenderTimer”（-6661），
        // 应用在窗口创建之前就退出——用户看到的就是「双击 app 什么都没有」。
        // 唤醒后要等显示器真正回到活动状态再初始化，不然唤醒刚发出就建计时器照样失败。
        MacOsDisplayWake.BeginStartupWake();
        MacOsDisplayWake.WaitForActiveDisplay(5000);

        // 必须在这里就排释放线程，不能放在 StartWithClassicDesktopLifetime 的 finally：
        // 那个调用会一直阻塞到应用退出，finally 里的释放等于永远不执行，
        // 实测断言会挂满整个运行期，屏幕不再休眠。
        // 用独立后台线程而不是 Task.Delay 续延：启动阶段原生 RunLoop 占着主线程，
        // Task 续延同样没有按预期执行。
        // 没拿到断言时 EndStartupWake 是空操作；进程提前退出则由 OS 回收。
        var releaseThread = new Thread(() =>
        {
            try
            {
                Thread.Sleep(12_000);
                MacOsDisplayWake.EndStartupWake();
            }
            catch
            {
                // 进程退出/线程被中断：OS 会随进程回收断言
            }
        })
        { IsBackground = true, Name = "MacOsDisplayWakeRelease" };
        releaseThread.Start();

        StartAvaloniaWithRenderTimerRetry(args);
    }

    /// <summary>进程级重启计数：Avalonia 一个进程只能 Setup 一次，重试只能换新进程。</summary>
    private const string StartupRetryEnv = "MIHOMEHUB_STARTUP_RETRY";
    private const int MaxStartupAttempts = 5;

    /// <summary>
    /// 启动 Avalonia。显示器还在睡眠时渲染计时器会起不来（CVDisplayLink 返回 -6661）。
    /// Avalonia 的 AppBuilder.Setup 在一个进程里只能调用一次（失败也会留下「已调用」的静态标记），
    /// 在同一进程里新建 builder 再试只会抛「Setup was already called on one of AppBuilder instances」，
    /// 所以这里只能唤醒显示器、放掉单实例锁，拉一个全新进程重试。
    /// </summary>
    private static void StartAvaloniaWithRenderTimerRetry(string[] args)
    {
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (InvalidOperationException ex) when (OperatingSystem.IsMacOS() && IsRenderTimerFailure(ex))
        {
            var attempt = int.TryParse(Environment.GetEnvironmentVariable(StartupRetryEnv), out var n) ? n : 0;
            attempt++;
            RuntimeDiagnostics.Note($"[startup] 渲染计时器启动失败（第 {attempt}/{MaxStartupAttempts} 次）：{ex.Message}");
            if (attempt >= MaxStartupAttempts || !TryRelaunchAfterRenderTimerFailure(args, attempt))
                throw;
            // 拉起新进程后本进程直接结束，唤醒断言随进程退出由系统回收
        }
    }

    private static bool TryRelaunchAfterRenderTimerFailure(string[] args, int attempt)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return false;

            // 必须先放掉单实例锁：新进程做 TryAcquire 时本进程还拿着锁，会被当成「已有实例」直接退出
            SingleInstance.Release();

            var psi = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            psi.Environment[StartupRetryEnv] = attempt.ToString();
            using var child = System.Diagnostics.Process.Start(psi);
            if (child is null) return false;

            Console.Error.WriteLine(
                $"[startup] 渲染计时器启动失败（显示器可能处于睡眠），第 {attempt}/{MaxStartupAttempts} 次重试：已拉起新进程");
            return true;
        }
        catch (Exception relaunchError)
        {
            RuntimeDiagnostics.Note($"[startup] 重试拉起新进程失败：{relaunchError.GetType().Name}: {relaunchError.Message}");
            return false;
        }
    }

    private static bool IsRenderTimerFailure(Exception ex) =>
        ex.Message.Contains("RenderTimer", StringComparison.OrdinalIgnoreCase);

    // 渲染管线默认走显卡（AngleEgl + WinUIComposition），拖窗口和滚动不会再靠 CPU 逐帧重绘。
    // 代价是常驻 ANGLE/D3D 资源（同界面约多 119 MiB 私有提交）；要省内存可在设置里关掉硬件加速，
    // 或命令行带 --lowmem。没有可用显卡时 Avalonia 会自动回退软件渲染，所以默认打开不会让老机器起不来。
    // 渲染管线只在启动时决定，改设置后必须重启进程才生效。
    // COM 调试登记表的持续增长由 csproj 的 Release 运行时选项单独规避。
    private static bool UseGpuRendering
    {
        get
        {
            var args = Environment.GetCommandLineArgs();
            if (args.Any(argument => argument is "--lowmem")) return false;
            if (args.Any(argument => argument is "--gpu")) return true;
            return AppSettingsStore.UseGpu;
        }
    }

    /// <summary>本次进程实际选的渲染路线（设置 + 命令行覆盖），只给启动取证日志用。</summary>
    internal static bool GpuRenderingEnabled => UseGpuRendering;

    /// <summary>
    /// 合成后端：默认用 WinUIComposition（Windows.UI.Composition），**不再默认走 DirectComposition**。
    /// 11.3.x 的 DirectComposition 合成循环不按垂直同步等待（WaitForCommitCompletion 常立即返回），
    /// 窗口最小化/收起进托盘后仍会满速空转：实测常驻吃满 1 个核，dwm.exe 也被拖着常年 20%~30%，
    /// 开机自启那一下整机跟着掉帧（表现为「一启动电脑就卡一下」）。上游 #16750/#20873 的结论与建议
    /// 都是把 DirectComposition 从合成列表里去掉。仍想复现旧行为可带 --directcomp。
    /// </summary>
    private static bool UseDirectComposition =>
        Environment.GetCommandLineArgs().Any(argument =>
            string.Equals(argument, "--directcomp", StringComparison.OrdinalIgnoreCase));

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>().UsePlatformDetect();

        // Win32 合成/渲染选项只对 Windows 有意义（AngleEgl + WinUIComposition 依赖 D3D）。
        // macOS / Linux 走各自的原生后端，套 Win32 选项会直接抛平台不支持异常。
        if (OperatingSystem.IsWindows())
        {
            builder = builder.With(new Win32PlatformOptions
            {
                RenderingMode = UseGpuRendering
                    ? new[] { Win32RenderingMode.AngleEgl, Win32RenderingMode.Software }
                    : new[] { Win32RenderingMode.Software },
                // Win10 17134 起才支持 WinUIComposition；老版本会自动落到 RedirectionSurface。
                // 顺序里不放 DirectComposition：它在 Win11 上同样有满速空转问题。
                CompositionMode = UseGpuRendering
                    ? (UseDirectComposition
                        ? new[] { Win32CompositionMode.DirectComposition, Win32CompositionMode.RedirectionSurface }
                        : new[] { Win32CompositionMode.WinUIComposition, Win32CompositionMode.RedirectionSurface })
                    : new[] { Win32CompositionMode.RedirectionSurface }
            });
        }

        // 默认字族必须显式指定为系统里「名字能自解析、字形自足」的字体。
        // 用平台默认（Segoe UI）时，Avalonia 的字型缓存对不上名（请求名 ≠ 实际返回名），
        // 每排版一次都新建一份 GlyphTypeface + 整张 Name 表且释放不掉：
        // 实测空列表、无设备、只点下拉/开关的进程里也能堆出 3906 个 GlyphTypeface、
        // 20 万个字体名表对象（约 17MB 垃圾），滚动/交互越频繁涨得越快。
        // 这条同时覆盖 PopupRoot / ToolTip 等不继承 Window 字体的独立顶层。
        // 11.3.9 平台缺字匹配会重复创建 GlyphTypeface，HarfBuzz 回调使其无法回收，
        // 显式回退优先走字体缓存，也覆盖控件自行设置其他字体时的中文缺字。
        var defaultFamily = DefaultFontFamily();
        builder = builder.With(new FontManagerOptions
        {
            DefaultFamilyName = defaultFamily,
            FontFallbacks = new[]
            {
                new FontFallback { FontFamily = new FontFamily(defaultFamily) }
            }
        });

        return builder.LogToTrace();
    }

    /// <summary>
    /// 各平台的中文默认字族：Windows 用微软雅黑 UI，macOS 用苹方，Linux 用思源黑体。
    /// 名字必须能被字体系统自解析（否则 Avalonia 会反复重建 GlyphTypeface，见上方注释）。
    /// </summary>
    private static string DefaultFontFamily()
    {
        if (OperatingSystem.IsWindows()) return "Microsoft YaHei UI";
        if (OperatingSystem.IsMacOS()) return "PingFang SC";
        return "Noto Sans CJK SC";
    }
}
