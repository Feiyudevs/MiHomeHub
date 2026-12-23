// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MiHomeHub.Services;
using MiHomeHub.Services.Setup;
using MiHomeHub.ViewModels;
using MiHomeHub.Views;
using System.Diagnostics;
using MiHomeHub.Services.Windows;

namespace MiHomeHub;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    /// 拖滑块期间把滚动条钉成可见：指针拖出窗口会让 Window:pointerover 失效，把手会中途消失。
    /// 处理挂的是窗口，sender 是窗口本身，得沿 args.Source（真正被拖的 Thumb）往上找 ScrollBar
    private static void OnThumbDragStarted(object? sender, VectorEventArgs args) => KeepVisibleWhile(args.Source, true);
    private static void OnThumbDragCompleted(object? sender, VectorEventArgs args) => KeepVisibleWhile(args.Source, false);

    private static void KeepVisibleWhile(object? source, bool dragging)
    {
        var bar = (source as Visual)?.GetVisualAncestors().OfType<ScrollBar>().FirstOrDefault();
        if (bar is null) return;
        if (dragging) bar.SetValue(Visual.OpacityProperty, 1d);
        else bar.ClearValue(Visual.OpacityProperty);
    }


    public override void OnFrameworkInitializationCompleted()
    {
        RequestedThemeVariant = ThemeStore.CurrentVariant;
        // 自定义主色：在任何一个窗口建起来之前先把整套强调色改写到位，首帧就是对的
        AccentStore.Load();
        // 未处理异常的落盘兜底：没有它，macOS 上一次未捕获异常只会变成一条
        // 「Abort trap: 6」崩溃报告，栈里全是没符号的托管地址，事后查不出原因。
        InstallCrashLog();
        // 全局 ToolTip 形状：单行胶囊、换行改小圆角矩形（见 Controls/ToolTipShape.cs）
        Controls.ToolTipShape.Install();
        // 独立窗体（弹窗 / 独立画面窗）统一去掉 DWM 那圈用壁纸去饱和画出来的 1px 灰边
        InstallStandaloneWindowBorders();

        // 窗口尺寸自检（--self-test）：开一个真窗口跑「放大 / 还原」回归，不进正常启动流程
        if (Array.Exists(Environment.GetCommandLineArgs(),
                argument => string.Equals(argument, "--self-test", StringComparison.OrdinalIgnoreCase)))
        {
            Dispatcher.UIThread.Post(async () =>
            {
                var code = 2;
                try
                {
                    code = await Services.WindowSelfTest.RunAsync();
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[self-test] EXCEPTION: " + ex);
                }
                Environment.Exit(code);
            }, DispatcherPriority.Background);
            base.OnFrameworkInitializationCompleted();
            return;
        }
        // 首页滚动取证（--scroll-probe）：由程序自己逐帧推 offset 量帧间隔，跑完即退出
        if (Array.Exists(Environment.GetCommandLineArgs(),
                argument => string.Equals(argument, "--scroll-probe", StringComparison.OrdinalIgnoreCase)))
        {
            var noShadow = Array.Exists(Environment.GetCommandLineArgs(),
                argument => string.Equals(argument, "--scroll-probe-noshadow", StringComparison.OrdinalIgnoreCase));
            var slow = Array.Exists(Environment.GetCommandLineArgs(),
                argument => string.Equals(argument, "--scroll-probe-slow", StringComparison.OrdinalIgnoreCase));
            var noMask = Array.Exists(Environment.GetCommandLineArgs(),
                argument => string.Equals(argument, "--scroll-probe-nomask", StringComparison.OrdinalIgnoreCase));
            Dispatcher.UIThread.Post(async () =>
            {
                var code = 2;
                try
                {
                    code = await Services.ScrollProbe.RunAsync(noShadow, slow, noMask);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[scroll-probe] EXCEPTION: " + ex);
                }
                Environment.Exit(code);
            }, DispatcherPriority.Background);
            base.OnFrameworkInitializationCompleted();
            return;
        }

        // 卡片投影偏好可能在启动前就是关闭状态，先落到资源再建窗口，避免首帧闪一下投影
        CardShadowScope.Apply(AppSettingsStore.CardShadow);
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // 安装/卸载/预览是独立任务：只建安装窗口，不碰单实例之外的托盘、桌面组件和主界面。
            // （--silent 的无界面安装已在 Program.Main 里提前处理，不会走到这里）
            if (SetupEntry.Active)
            {
                desktop.MainWindow = new SetupWindow(SetupEntry.Options ?? new SetupOptions());
                base.OnFrameworkInitializationCompleted();
                return;
            }

            // 升级/换目录后 Run 键里可能还是旧 exe 路径
            StartupRegistration.Sync();

            // macOS：直接跑 bin 里的可执行文件时没有 bundle，Dock 会显示成通用「exec」图标；
            // 这里统一把应用图标塞给 NSApplication，双击 .app 和开发直跑看到的图标一致
            Services.MacOS.MacOsAppIcon.Apply();

            // 可选匿名统计：Windows 由安装界面的勾选决定初始开关（默认开）；macOS 没有安装引导，
            // 首次运行先补上默认开启再建主界面，设置页里的开关才不会先显示成「已关闭」
            Services.Telemetry.TelemetryService.ApplyFirstRunDefault();

            // 静默启动只创建窗口句柄供托盘使用，不构建完整主界面。
            // 只有「开机自启拉起的实例」才可能静默：手动打开永远给主界面，否则用户点图标像没反应。
            // --show 是「立即重启」带过来的：主动重启必须看到主界面，否则用户会以为程序没起来。
            var forceShow = Array.Exists(Environment.GetCommandLineArgs(),
                argument => string.Equals(argument, "--show", StringComparison.OrdinalIgnoreCase));
            var silent = !forceShow && Services.StartupLaunch.Silent;
            var startupSw = System.Diagnostics.Stopwatch.StartNew();
            Services.RuntimeDiagnostics.Phase("app.vm");
            var startupVm = new MainViewModel();
            var startupVmMs = startupSw.ElapsedMilliseconds;
            Services.RuntimeDiagnostics.Phase("app.window");
            var window = new MainWindow(deferInitialContent: silent)
            {
                DataContext = startupVm
            };
            var startupWindowMs = startupSw.ElapsedMilliseconds - startupVmMs;
            Services.RuntimeDiagnostics.Phase("idle");
            if (silent)
            {
                window.Opacity = 0;
                window.ShowInTaskbar = false;
            }
            desktop.MainWindow = window;

            // 托盘图标挂在主窗口句柄上（见 SetupTray）：主窗口一旦真被销毁，图标就被系统一起收走。
            // 所以「主窗口没了」必须等于「应用退出」，不能像默认那样等所有窗口都关掉——
            // 否则独立画面窗还在跑，用户看到的就是没有托盘、也没有主界面的裸进程。
            // 正常点叉不受影响：它在 OnClosing 里被改成收进托盘，压根不走真正的关闭。
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;

            // 系统级退出（macOS：Dock 图标右键 → 退出 / ⌘Q）走的是 lifetime 的 ShutdownRequested，
            // 随后窗口会被程序化关闭。默认的「关窗收进托盘」会把这次关闭 cancel 掉，
            // 于是系统收到的是「用户取消」(-128)，表现为点退出毫无反应、只能强杀。
            // 这里在真正退出前先放行，让关闭流程走完。
            desktop.ShutdownRequested += (_, _) => window.AllowSystemShutdown();

            // 桌面组件：读上次的分区布局，开着的分区直接贴回桌面（主窗口收起进托盘也照样显示）
            startupSw.Restart();
            Services.RuntimeDiagnostics.Phase("desktop.init");
            Services.DesktopHost.Initialize((MainViewModel)window.DataContext);
            Services.RuntimeDiagnostics.Phase("idle");
            Services.RuntimeDiagnostics.Note(
                $"startup build: vm={startupVmMs}ms window={startupWindowMs}ms desktop={startupSw.ElapsedMilliseconds}ms");

            // 桌面分区放到首帧之后再一块一块放回（见 DesktopHost.ShowAllOnStartup）：
            // 在这里同步建就是把主界面的显示往后推 2~4 秒，用户只看到「点了没反应」。
            if (Services.DesktopHost.Enabled)
                Dispatcher.UIThread.Post(Services.DesktopHost.ShowAllOnStartup, DispatcherPriority.Background);
            if (window.DataContext is MainViewModel mainVm)
            {
                mainVm.DesktopWidgetsEnabled = Services.DesktopHost.Enabled;
                // 「关于」页更新要用：安装器替换目录前必须先真正退出本进程
                mainVm.RequestExit = window.ExitApplication;
            }
                        Services.Telemetry.TelemetryService.Init();
            // 界面线程看门狗：卡死时把「卡了多久、哪台系统」写进 crash.log，方便回来定位
            Services.RuntimeDiagnostics.AttachUiThread();
            Services.RuntimeDiagnostics.StartHangWatch();
            // 200ms 级轻卡顿采样：4 秒的看门狗只抓「卡死」，先兆得靠它
            Services.RuntimeDiagnostics.StartStallSampler();
            // 启动期不做阻塞式内存整理：窗口刚打开就做完整压缩 GC + 收缩工作集，页面会被系统
            // 立刻换出，紧接着首帧渲染又全部换入（实测启动后几秒硬缺页 300~700 次/秒），
            // 这段时间整机跟着发虚。延后到首屏稳定再回收，且只在界面已经收起来时才真做
            // （完整 GC 会让界面线程停 300~650ms，用户正看着界面时那一下就白挨了）。
            Services.Windows.MemoryTrimmer.TrimWhenHidden(5000);
            desktop.MainWindow.AddHandler(Thumb.DragStartedEvent, OnThumbDragStarted,
                RoutingStrategies.Bubble, handledEventsToo: true);
            desktop.MainWindow.AddHandler(Thumb.DragCompletedEvent, OnThumbDragCompleted,
                RoutingStrategies.Bubble, handledEventsToo: true);
            // 隐私锁定要在托盘、桌面组件、快捷键之前挂上：锁定后这些入口都要先问它
            Services.PrivacyLock.Attach(window);
            // 解锁成功就把主界面带出来：用户输密码就是为了进来
            Services.PrivacyLock.Unlocked += () => ShowMainWindow(window);
            SetupTray(window, desktop, silent);

            // 启动不自动锁：锁只由用户自己按下（托盘「隐私锁定」/ 设置里的「立即锁定」），
            // 锁一次、输一次密码就恢复，重启后也不会再把界面收起来。

            // 单实例：重复启动的进程会发信号过来，弹出主界面
            Services.Windows.SingleInstance.BeginWatch(() => ShowMainWindow(window));

            // 演示/联调：数据目录里放 demo-alert.trigger 就在启动后弹一条示例告警，
            // 用来直观看到「告警提醒」长什么样。弹完即删，不留常驻副作用。
            try
            {
                var demoFlag = System.IO.Path.Combine(Services.AppPaths.Dir, "demo-alert.trigger");
                if (System.IO.File.Exists(demoFlag))
                {
                    System.IO.File.Delete(demoFlag);
                    var demoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                    demoTimer.Tick += (_, _) =>
                    {
                        demoTimer.Stop();
                        if (window.DataContext is MainViewModel demoVm)
                            demoVm.ShowDemoCameraAlert();
                    };
                    demoTimer.Start();
                }
            }
            catch
            {
                // 演示标记读写失败不影响正常启动
            }

            // macOS：点 Dock 图标要把收进菜单栏的主界面叫回来。
            // Windows 上点任务栏是系统管的（最小化会还原），macOS 没有对应机制：
            // 应用被激活而主窗口是收起状态时，把它显示出来。
            if (OperatingSystem.IsMacOS())
            {
                // 先登记主窗口、再接管 AppKit 的 reopen：
                // 原生回调里直接把它从 Dock 里放出来，不必等 Avalonia 的激活事件。
                Services.MacOS.MacOsWindowInterop.TrackMainWindow(window);
                Services.MacOS.MacOsWindowInterop.InstallReopenHandler();
                StartMacActivationWatch(window);
            }

            // macOS：点 Dock 图标 = 系统发 reopen 事件（Avalonia 的 lifetime 把它转成
            // Activated(ActivationKind.Reopen)）。窗口最小化后 IsVisible 仍是 true，
            // 所以上面那条「前台上升沿」的看门狗看不见它，点了 Dock 没反应就是这个原因。
            // 这里单独接住 reopen：原生 deminiaturize（窗口隐藏时后端不会推状态给 NSWindow）
            // + 显示 + 激活。
            //
            // 注意：ClassicDesktopStyleApplicationLifetime 并不实现 IActivatableLifetime
            // （反射实测：它的接口只有 IClassicDesktopStyleApplicationLifetime /
            // IControlledApplicationLifetime / IApplicationLifetime / IDisposable），
            // 所以 `desktop is IActivatableLifetime` 永远是 false，订阅从未发生 —— 这就是
            // 「点 Dock 没反应」的真正原因。承载事件的是 Avalonia.Native 的
            // MacOSActivatableLifetime，要通过 Application.TryGetFeature 拿。
            if (OperatingSystem.IsMacOS()
                && Avalonia.Application.Current?.TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime activatable)
                activatable.Activated += (_, e) =>
                {
                    if (e.Kind != ActivationKind.Reopen) return;
                    Dispatcher.UIThread.Post(() => RestoreMainWindow(window));
                };

            // 全局低层输入钩子（鼠标双击桌面 / 全局快捷键）装在专用钩子线程上（Services/HookPump）：
            // 低层钩子是全局同步的，挂在 UI 线程上时界面一卡，整台机器的输入都在排队等它。
            // 安装动作仍推迟到界面空闲，只是别和首帧抢资源；--no-hooks / hooks.off 时整套不装。
            Dispatcher.UIThread.Post(() => InstallInputHooks(window), DispatcherPriority.ApplicationIdle);

            // macOS：桌面分区卡片的显隐快捷键（Carbon 注册，不需要辅助功能权限）
            if (OperatingSystem.IsMacOS())
                InstallDesktopShortcut();


            // 预热默认字体：强制创建并缓存 GlyphTypeface，避免运行时每排版一次就新建一份
            // 导致 gen2 老生代累积大量字体对象（实测可达 100 MB+）
            try
            {
                var defaultFont = Resources["DefaultFontFamily"] as FontFamily;
                if (defaultFont is not null)
                    _ = new Typeface(defaultFont);
            }
            catch
            {
                // 字体预热失败不影响启动
            }
        }
        base.OnFrameworkInitializationCompleted();
    }

    private TrayIconHost? _trayIcon;
    private TrayMenuWindow? _trayMenu;
    private AlertHoverWindow? _alertHover;

    /// <summary>
    /// 托盘图标没建起来（macOS 上状态栏图标创建失败）。这时「关闭时收进托盘」会把应用
    /// 藏起来且无处找回，所以关窗按钮改成直接退出。
    /// </summary>
    internal static bool TrayUnavailable { get; private set; }

    /// <summary>界面空闲后安装两个低层输入钩子，并把真实的安装结果同步给「快捷键」页。</summary>
    private static void InstallInputHooks(MainWindow window)
    {
        // 先起钩子线程：钩子必须在它身上装，回调才会投递到那里（而不是 UI 线程）。
        // macOS 没有低层钩子，双击走 CGEventTap、快捷键走 Carbon，这条 Win32 泵不用起。
        if (OperatingSystem.IsWindows() && !Services.Windows.HookPump.Start())
        {
            Services.DesktopLog.Write("input hooks skipped（钩子线程未启动，或已被 --no-hooks / hooks.off 禁用）");
        }

        // 桌面分区总开关关着、或「双击桌面切换」关着时，这条钩子不装（Sync 自己按开关判断）
        Services.Windows.DesktopDoubleClickHook.Sync();
        Services.Windows.GlobalHotkeyService.InstallHook();
        if (window.DataContext is MainViewModel vm) vm.SyncHotkeyHookState();
    }

    /// <summary>
    /// macOS：注册「显示 / 隐藏桌面分区卡片」的全局快捷键。
    ///
    /// <para>
    /// 桌面双击在 macOS 上做不了：监听双击要用 CGEventTap，那需要「辅助功能」授权，
    /// 而本项目自签分发、每次重编译签名都变 → 系统把新程序当成另一个应用 → 授权被重置。
    /// 改用 Carbon 的 <c>RegisterEventHotKey</c>：系统级全局热键，<b>不需要任何授权</b>，
    /// 组合固定（设置页可从预设里挑）。
    /// </para>
    /// </summary>
    private static void InstallDesktopShortcut()
    {
        Services.MacOS.MacOsCarbonHotkey.Pressed += combo =>
        {
            try
            {
                Services.DesktopLog.Write($"macOS 桌面组件快捷键触发 combo={combo}");
                Services.DesktopHost.ToggleFromTray();
            }
            catch (Exception ex)
            {
                Services.DesktopLog.Write($"桌面组件快捷键处理失败: {ex.GetType().Name}: {ex.Message}");
            }
        };

        var combo = Services.AppSettingsStore.DesktopToggleHotkey;
        if (string.IsNullOrWhiteSpace(combo)) return;
        if (!Services.MacOS.MacOsCarbonHotkey.TryRegister(combo))
            Services.DesktopLog.Write($"桌面组件快捷键注册失败 combo={combo}（可能已被其它程序占用）");
    }

    /// <summary>托盘菜单打开的时刻：这段时间内不做「激活就弹窗」，免得用户点菜单时窗口自己冒出来。</summary>
    private static DateTime _trayMenuOpenedAt = DateTime.MinValue;

    /// <summary>
    /// macOS：应用被激活（点 Dock 图标、切回本应用）时，把收进菜单栏的主界面叫回来。
    /// Windows 上这一步由系统任务栏负责，macOS 没有等价物，只能自己盯前台应用变化。
    /// </summary>
    private static void StartMacActivationWatch(MainWindow window)
    {
        // 启动瞬间应用自己就是前台，别把这个当成「用户点了 Dock」
        var wasFrontmost = true;
        var startedAt = DateTime.UtcNow;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        timer.Tick += (_, _) =>
        {
            // 点 Dock 图标：原生 reopen 已经被我们接管（MacOsWindowInterop.InstallReopenHandler），
            // 窗口在原生侧已经放出来了；这里把 Avalonia 的状态对齐，并补一次托盘/侧栏的恢复动作。
            if (Services.MacOS.MacOsWindowInterop.ConsumeReopenRequests() > 0)
            {
                Services.DesktopLog.Write("macOS reopen → restore main window");
                RestoreMainWindow(window);
                return;
            }

            var frontmost = Services.MacOS.MacOsForeground.IsForegroundProcess();
            var rising = frontmost && !wasFrontmost;
            wasFrontmost = frontmost;

            // 点桌面组件和点 Dock 一样会把应用带到前台，但那不是「唤回主界面」：
            // 主界面最小化时双击卡片空白处，这一拍若照常还原，看起来就是「点卡片莫名弹出主界面」。
            // 光标压在组件上就当作点卡片，这一拍不动；点 Dock / 菜单栏图标时光标不在组件上。
            try
            {
                if (Services.DesktopHost.IsCursorOnDesktopWidget()) return;
            }
            catch
            {
                // 取光标 / 量窗口失败就按原来的逻辑走，不能因为一次判定把看门狗停掉
            }

            // 点告警提示卡、告警小窗同样会把应用带到前台，但那不是「唤回主界面」：
            // 用户只想看这一条告警的内容。光标压在浮层上、或刚点完浮层，这一拍不动。
            if (Services.AuxiliaryWindowFocus.IsPointerOverOverlay()
                || Services.AuxiliaryWindowFocus.HasRecentInteraction(TimeSpan.FromSeconds(3)))
                return;

            // 最小化这一档每拍都对一次账，不等「前台上升沿」：
            // 窗口最小化时应用本来就在前台，用户再点 Dock 图标不会产生上升沿，
            // 只等上升沿就永远等不到那次「点 Dock 唤回」。
            // 判据是原生窗口的状态：AppKit 点 Dock 时会自己 deminiaturize，
            // 而 Avalonia 的 WindowState 可能还停在 Minimized，两边对不上就恢复不了。
            if (window.WindowState == WindowState.Minimized)
            {
                try
                {
                    if (Services.MacOS.MacOsWindowInterop.IsMiniaturized(window))
                    {
                        // 原生窗口还收在 Dock 里。只有「应用刚被叫到前台」才动手：
                        // 用户自己点黄键最小化时应用可能仍是前台，不能跟这一步抢。
                        if (!rising) return;
                        Services.DesktopLog.Write("macOS activation → 原生窗口仍在 Dock，主动还原");
                        Services.MacOS.MacOsWindowInterop.RestoreMainWindow(window);
                        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                        if (!window.IsVisible) window.Show();
                        window.Activate();
                        return;
                    }

                    window.WindowState = WindowState.Normal;
                    if (!window.IsVisible) window.Show();
                    window.Activate();
                    Services.DesktopLog.Write("macOS activation → 原生窗口已还原，对齐 WindowState");
                }
                catch (Exception ex)
                {
                    Services.DesktopLog.Write($"[showmain] 还原对账失败: {ex.Message}");
                }
                return;
            }

            if (!rising) return;
            // 启动后 5 秒内的首次激活是启动本身带起来的，不当作用户操作
            if (DateTime.UtcNow - startedAt < TimeSpan.FromSeconds(5)) return;
            // 刚点过托盘菜单：菜单交互也会让应用短暂上前台，这时不要弹窗
            if (DateTime.UtcNow - _trayMenuOpenedAt < TimeSpan.FromSeconds(3)) return;
            // 用户刚收起主界面：收起后几秒内还会有一次系统性激活（窗口收尾重绘、浮层关闭、
            // 空间切换），那不是「点了 Dock 图标」，不能拿它把窗口再叫出来。
            if (DateTime.UtcNow - window.LastHiddenUtc < TimeSpan.FromSeconds(8)) return;
            if (window.IsVisible) return;
            Services.DesktopLog.Write("macOS activation → show main window");
            ShowMainWindow(window);
        };
        timer.Start();
    }

    private void SetupTray(MainWindow main, IClassicDesktopStyleApplicationLifetime desktop, bool silent)
    {
        _trayMenu = new TrayMenuWindow((MainViewModel)main.DataContext!);
        _trayMenu.OpenMainRequested += () => ShowMainWindow(main);
        _trayMenu.OpenCameraWallRequested += () => OpenCameraWall(main);
        _trayMenu.ToggleDesktopWidgetsRequested += Services.DesktopHost.ToggleFromTray;
        _trayMenu.OpenSettingsRequested += () => OpenSettings(main);
        _trayMenu.LockRequested += Services.PrivacyLock.Lock;
        _trayMenu.RestartRequested += () => RestartApplication(main);
        _trayMenu.ExitRequested += main.ExitApplication;

        // 快捷键里的内置系统入口：把窗口 / 托盘 / 弹窗的动作交给 App 落地
        if (main.DataContext is MainViewModel hotkeyVm)
        {
            SystemEntryHost.Register(
                openMainWindow: () => ShowMainWindow(main),
                openTrayMenu: () => OpenTrayMenuFromHotkey(main),
                openCameraWall: () => OpenCameraWall(main),
                openVoicePopup: () => VoicePopupHost.Open(hotkeyVm),
                openAiChat: () => hotkeyVm.OpenAiChatCommand.Execute(null),
                openVoiceInput: hotkeyVm.ToggleVoiceInputFromEntry);
        }

        // 托盘消息挂在窗口句柄上，得等窗口真正创建出来
        void Start(object? sender, EventArgs e)
        {
            main.Opened -= Start;
            _trayIcon = TrayIconHost.Create(main, "米家 · 控制中心");
            if (_trayIcon is null)
            {
                // 托盘没建起来（macOS 上状态栏图标创建失败）：绝不能把窗口收进托盘，
                // 否则应用就藏起来再也找不回来了。改成关窗即退出。
                TrayUnavailable = true;
                DesktopLog.Write("tray icon unavailable → close button exits the app");
            }
            else
            {
                // 告警消息有未读时点亮托盘红点；标题栏铃铛与托盘列表都看同一份未读状态
                Services.AlertInbox.Changed += SyncTrayAlertDot;
                Services.AlertInbox.Jumped += () => _alertHover?.HideHover();
                _trayIcon.SetAlertDot(Services.AlertInbox.HasUnread);
                _trayIcon.Hovered += () =>
                {
                    if (Services.PrivacyLock.IsLocked) return;
                    if (_trayMenu?.IsVisible == true) return;
                    ShowAlertHover(main);
                };

                if (OperatingSystem.IsMacOS())
                {
                    // macOS：菜单栏图标点一下按设置执行（默认弹组件中心，弹层语义点别处收起）
                    _trayIcon.LeftClicked += () =>
                    {
                        if (Services.PrivacyLock.IsLocked)
                        {
                            Services.PrivacyLock.ShowPrompt();
                            return;
                        }
                        switch (TrayClickActions.Parse(AppSettingsStore.TrayLeftClickActionKey))
                        {
                            case TrayClickAction.MainWindow:
                                ShowMainWindow(main);
                                break;
                            case TrayClickAction.QuickCenter:
                                _trayMenuOpenedAt = DateTime.UtcNow;
                                _trayMenu?.ToggleAtCursor(TrayMenuContent.QuickOnly);
                                break;
                            case TrayClickAction.TrayMenu:
                                _trayMenuOpenedAt = DateTime.UtcNow;
                                _trayMenu?.ToggleAtCursor();
                                break;
                        }
                    };
                }
                else
                {
                    // 单击 / 双击行为不同时才等系统双击间隔；一样就直接响应当前单击
                    _trayIcon.DeferLeftClick = () =>
                        AppSettingsStore.TrayLeftClickActionKey != AppSettingsStore.TrayLeftDoubleClickActionKey;
                    // 锁定期间托盘不给内容：只弹密码窗，连菜单都不开
                    _trayIcon.LeftClicked += () =>
                        RunTrayClick(main, AppSettingsStore.TrayLeftClickActionKey);
                    _trayIcon.DoubleClicked += () =>
                        RunTrayClick(main, AppSettingsStore.TrayLeftDoubleClickActionKey);
                    _trayIcon.RightClicked += () =>
                        RunTrayClick(main, AppSettingsStore.TrayRightClickActionKey);
                }

                // 点「发现新版本」气泡：把主窗口叫出来，用户自己去「设置 → 关于」安装
                _trayIcon.BalloonClicked += () => ShowMainWindow(main);
            }

            // 启动自动检查发现新版本时走托盘气泡，不抢焦点（强制更新另有模态框）
            if (main.DataContext is MainViewModel vm)
            {
                // 锁定时不弹托盘气泡：标题里常带设备名 / 场景名，等于把内容漏到通知上
                vm.NotifyUser = (title, text) =>
                {
                    if (Services.PrivacyLock.IsLocked) return;
                    _trayIcon?.Notify(title, text);
                };
                // 托盘图标刚建好，这时才弹得出来：补提示上次检查缓存的「有新版本」。
                // 锁定时不弹（标题里常带设备名）
                if (!Services.PrivacyLock.IsLocked) vm.NotifyCachedUpdate();
            }

            if (silent)
            {
                // 恢复常态属性再收起：之后从托盘打开要正常出现在任务栏、不再透明
                main.Opacity = 1;
                main.ShowInTaskbar = true;
                if (TrayUnavailable)
                {
                    // 托盘没建起来：静默启动不能把唯一入口藏掉，否则用户登录后看不到任何东西。
                    // 保持主窗口可见（不抢焦点由启动参数决定），至少可以正常操作和关窗。
                    main.Show();
                    DesktopLog.Write("tray unavailable → keep main window visible after silent startup");
                }
                else
                {
                    main.Hide();
                }
                main.CompleteSilentStartup();
                // 静默启动即收进托盘：立即回收内存，让开机自启的常驻进程体积最小
                Services.Windows.MemoryTrimmer.TrimReleasedUi(delayMilliseconds: 0);
            }
        }

        if (main.IsVisible) Start(null, EventArgs.Empty);
        else main.Opened += Start;

        // 启动指纹：出问题的机器把 crash.log 发回来，一行就能看出渲染路线和屏幕环境，
        // 不用再让对方一条条回答「硬件加速开没开、几块屏、什么缩放」。
        try
        {
            var screen = main.Screens.ScreenFromWindow(main) ?? main.Screens.Primary;
            Services.RuntimeDiagnostics.Note(
                $"startup os={Environment.OSVersion.Version} gpu={Program.GpuRenderingEnabled} " +
                $"silent={silent} screens={main.Screens.All.Count} scale={screen?.Scaling} " +
                $"bounds={screen?.Bounds} work={screen?.WorkingArea}");
        }
        catch
        {
            // 取证日志失败不影响启动
        }

        desktop.Exit += (_, _) =>
        {
            // 桌面组件最后几毫秒里的拖拽 / 拉伸可能还在待写队列里，退出前先落完再走
            Services.DesktopGroupStore.Flush();
            // 密码窗会拦关闭，退出前先放行
            Services.PrivacyLock.Shutdown();
            _trayIcon?.Dispose();
            _alertHover?.Close();
            _alertHover = null;
            VoicePopupHost.CloseForShutdown();
            // 退出前把剩余活跃时长和队列发出去（最多等 3 秒，不拖慢关闭）
            Services.Telemetry.TelemetryService.Shutdown();
        };
    }

    private void SyncTrayAlertDot()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(SyncTrayAlertDot);
            return;
        }
        _trayIcon?.SetAlertDot(Services.AlertInbox.HasUnread);
        // 最后一条消息被关掉 / 清空后托盘悬停面板跟着收起，不留一个空壳
        if (Services.AlertInbox.Items.Count == 0) _alertHover?.HideHover();
    }

    /// <summary>鼠标移入托盘图标：在图标旁边弹出所有告警消息，鼠标移开后自动收起。</summary>
    private void ShowAlertHover(MainWindow main)
    {
        if (Services.PrivacyLock.IsLocked) return;
        if (_trayMenu?.IsVisible == true) return;
        // 没有消息就别弹空面板：鼠标滑过托盘图标不打扰
        if (Services.AlertInbox.Items.Count == 0)
        {
            _alertHover?.HideHover();
            return;
        }
        if (main.DataContext is not MainViewModel vm) return;
        _alertHover ??= new AlertHoverWindow();
        var anchor = TrayMenuWindow.CursorPosition();
        var screen = main.Screens.ScreenFromPoint(anchor) ?? main.Screens.Primary;
        var iconRect = _trayIcon?.IconRect();
        _alertHover.ShowHover(vm, screen, anchor, iconRect);
    }

    /// <summary>按设置执行一次托盘点击行为（Windows 左键单击 / 双击 / 右键都走这里）。</summary>
    private void RunTrayClick(MainWindow main, string actionKey)
    {
        // 锁定期间托盘只弹密码窗：菜单与主界面里都有设备名与场景，等于把内容漏出来
        if (Services.PrivacyLock.IsLocked)
        {
            Services.PrivacyLock.ShowPrompt();
            return;
        }
        _alertHover?.HideHover();
        switch (TrayClickActions.Parse(actionKey))
        {
            case TrayClickAction.MainWindow:
                ShowMainWindow(main);
                break;
            case TrayClickAction.QuickCenter:
                OpenTrayMenu(main, TrayMenuContent.QuickOnly);
                break;
            case TrayClickAction.TrayMenu:
                OpenTrayMenu(main);
                break;
        }
    }

    private void OpenTrayMenu(MainWindow main, TrayMenuContent content = TrayMenuContent.Default)
    {
        _alertHover?.HideHover();
        // 锁定期间托盘只弹密码窗：菜单里有设备名与场景，等于把内容漏出来
        if (Services.PrivacyLock.IsLocked)
        {
            Services.PrivacyLock.ShowPrompt();
            return;
        }
        if (_trayMenu is null) return;
        _trayMenuOpenedAt = DateTime.UtcNow;
        // 锚点直接用鼠标：右键那一刻指针就压在图标上，差几个像素看不出来。
        // 不再调 Shell_NotifyIconGetRect —— 那是跨进程 shell 调用，托盘线程忙的时候
        // 会把 UI 线程一起拖住（表现就是点托盘图标后整段界面没反应），不值得为居中差冒这个险。
        var anchor = TrayMenuWindow.CursorPosition();
        var screens = main.Screens;
        var started = Environment.TickCount64;
        Services.RuntimeDiagnostics.Phase("traymenu.open");
        try
        {
            _trayMenu.ToggleNearAnchor(screens.ScreenFromPoint(anchor) ?? screens.Primary, anchor, content);
        }
        finally
        {
            Services.RuntimeDiagnostics.Phase("idle");
            var spent = Environment.TickCount64 - started;
            if (spent >= 300) Services.RuntimeDiagnostics.Note($"traymenu.open 慢 {spent}ms");
        }
    }

    /// <summary>
    /// 快捷键「托盘菜单」：不反向收起，只按鼠标位置弹出 / 叫到前面。
    /// </summary>
    private void OpenTrayMenuFromHotkey(MainWindow main)
    {
        _alertHover?.HideHover();
        if (Services.PrivacyLock.IsLocked)
        {
            Services.PrivacyLock.ShowPrompt();
            return;
        }
        if (_trayMenu is null) return;
        _trayMenuOpenedAt = DateTime.UtcNow;
        var anchor = TrayAnchor(main);
        _trayMenu.ShowNearAnchor(main.Screens.ScreenFromPoint(anchor) ?? main.Screens.Primary, anchor);
    }

    /// <summary>
    /// 快捷键唤出托盘菜单的锚点：贴在托盘图标上，而不是当前鼠标位置——
    /// 按快捷键时指针多半停在屏幕中间，跟着鼠标弹会跑到和托盘无关的地方。
    /// 图标收在溢出区取不到矩形时，退回主屏工作区靠托盘的那条边（按任务栏所在方向判断）。
    /// </summary>
    private PixelPoint TrayAnchor(MainWindow main)
    {
        if (_trayIcon?.IconRect() is { } r)
            return new PixelPoint(r.X + r.Width / 2, r.Y + r.Height / 2);

        var screen = main.Screens.Primary ?? main.Screens.All.FirstOrDefault();
        if (screen is null) return TrayMenuWindow.CursorPosition();
        var full = screen.Bounds;
        var work = screen.WorkingArea;
        if (work.Y > full.Y) return new PixelPoint(work.Right - 8, work.Y - 1);        // 任务栏在顶部
        if (work.X > full.X) return new PixelPoint(work.X - 1, work.Bottom - 8);       // 任务栏在左侧
        if (work.Right < full.Right) return new PixelPoint(work.Right + 1, work.Bottom - 8); // 任务栏在右侧
        return new PixelPoint(work.Right - 8, work.Bottom + 1);                        // 任务栏在底部（默认）
    }

    /// <summary>
    /// 托盘菜单「设置」：把主窗口叫出来并直接进设置页。
    /// <para>
    /// 设置页是主界面内容树里的一个对话框（<c>SettingsDialogView</c>，绑定 <c>IsSettingsOpen</c>），
    /// 窗口收进托盘时整棵内容树会被拆掉，所以要先切标志位再显示：
    /// 显示时内容树重建，绑定的 <c>IsSettingsOpen</c> 已经是 true，弹窗直接就在。
    /// </para>
    /// </summary>
    /// <summary>
    /// 托盘「监控大屏」：直接打开独立的大屏窗，不把主界面叫出来。
    /// 家里还没有摄像头时退回主界面，避免弹出一扇空窗。
    /// </summary>
    private static void OpenCameraWall(MainWindow main)
    {
        if (main.DataContext is not MainViewModel vm) return;
        if (vm.CamerasForWall.Count == 0)
        {
            ShowMainWindow(main);
            return;
        }
        vm.OpenCameraListCommand.Execute(null);
    }

    private static void OpenSettings(MainWindow main)
    {
        if (main.DataContext is MainViewModel vm) vm.OpenSettingsCommand.Execute(null);
        ShowMainWindow(main);
    }

    private static void ShowMainWindow(MainWindow main)
    {
        // 锁定期间所有「把界面叫出来」的路径（托盘、快捷键、第二实例、Dock）都换成弹密码窗
        if (Services.PrivacyLock.IsLocked)
        {
            Services.PrivacyLock.ShowPrompt();
            return;
        }

        Services.DesktopLog.Write(
            $"[showmain] before visible={main.IsVisible} state={main.WindowState} opacity={main.Opacity} size={main.Width}x{main.Height} pos={main.Position}");

        // 托盘菜单 / 第二实例唤回也走这里。窗口在 macOS 上是「隐藏 + 原生已 miniaturize」时，
        // 只改 WindowState 不一定能把它从 Dock 里还原（Avalonia 收不到状态回落），
        // 所以先走一遍原生还原：deminiaturize + makeKeyAndOrderFront + 激活应用。
        if (OperatingSystem.IsMacOS())
        {
            // 窗口句柄可能比登记那一刻才刚建好：每次唤回都重新登记一次，原生回调才能拿到它
            Services.MacOS.MacOsWindowInterop.TrackMainWindow(main);
            Services.MacOS.MacOsWindowInterop.RestoreMainWindow(main);
        }

        var started = Environment.TickCount64;
        Services.RuntimeDiagnostics.Phase("showmain.show");
        try
        {
            if (main.WindowState == WindowState.Minimized) main.WindowState = WindowState.Normal;
            if (!main.IsVisible) main.Show();
            Services.RuntimeDiagnostics.Phase("showmain.activate");
            // 已经是前台时不再走一遍 SetForegroundWindow：这一步会把前台权在进程之间交接，
            // 交接过程要等当前前台窗口的线程应答，对方恰好忙的时候就白等。
            if (!main.IsActive) main.Activate();
        }
        finally
        {
            Services.RuntimeDiagnostics.Phase("idle");
            var spent = Environment.TickCount64 - started;
            if (spent >= 300) Services.RuntimeDiagnostics.Note($"showmain 慢 {spent}ms");
        }
        Services.DesktopLog.Write($"[showmain] after visible={main.IsVisible} opacity={main.Opacity} state={main.WindowState}");

        if (OperatingSystem.IsMacOS())
        {
            // deminiaturize: 在「空间切换 / Dock 收回动画」期间会被 AppKit 静默吞掉，
            // 一次没放出来就再也不会有第二次机会（用户看到的就是「点了没反应」）。
            // 350ms 后复核原生状态，还在 Dock 里就再放一次。
            var retry = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            retry.Tick += (_, _) =>
            {
                retry.Stop();
                try
                {
                    if (!Services.MacOS.MacOsWindowInterop.IsMiniaturized(main)) return;
                    Services.DesktopLog.Write("[showmain] 仍在 Dock，重试原生还原");
                    Services.MacOS.MacOsWindowInterop.RestoreMainWindow(main);
                    if (main.WindowState == WindowState.Minimized) main.WindowState = WindowState.Normal;
                    main.Activate();
                }
                catch (Exception ex)
                {
                    Services.DesktopLog.Write($"[showmain] 重试还原失败: {ex.Message}");
                }
            };
            retry.Start();
        }
    }

    /// <summary>
    /// 点 Dock 图标（macOS reopen）后把主窗口叫回来。
    /// <para>
    /// 原生侧的还原（deminiaturize + makeKeyAndOrderFront + 激活）由
    /// <see cref="ShowMainWindow"/> 统一负责，这里只是语义上的入口：
    /// 无论窗口是收进 Dock、藏在托盘还是被别的窗口盖住，都走同一条恢复链路。
    /// </para>
    /// </summary>
    private static void RestoreMainWindow(MainWindow main) => ShowMainWindow(main);

    /// <summary>
    /// 所有独立窗体开窗即去掉 DWM 那圈 1px 系统描边。
    /// <para>
    /// 它由 DWM 用壁纸去饱和调出来，壁纸越鲜艳越脏；主窗和桌面分区各自有 chrome 处理，
    /// 只有弹窗（<c>SystemDecorations=None</c>）和独立画面窗（<c>ExtendClientAreaToDecorationsHint</c>）
    /// 一直留着这条默认值 —— 所以这里挂在窗口路由事件上，一次注册盖住全部。
    /// </para>
    /// </summary>
    private static void InstallStandaloneWindowBorders()
    {
        if (!OperatingSystem.IsWindows()) return;

        Window.WindowOpenedEvent.AddClassHandler<Window>(
            static (window, _) => ApplyStandaloneChrome(window, deferred: false),
            RoutingStrategies.Direct | RoutingStrategies.Bubble);

        // 换状态时 Avalonia 可能重算窗口样式（FRAMECHANGED 会把描边色重置回系统默认），补一次
        Window.WindowStateProperty.Changed.AddClassHandler<Window>(
            static (window, _) => ApplyStandaloneChrome(window, deferred: true));
    }

    private static void ApplyStandaloneChrome(Window window, bool deferred)
    {
        // 主窗（CustomWindow）由 WindowChrome 全套接管，这里不重复处理
        if (window is Controls.CustomWindow) return;

        // 整张卡片自绘的弹窗；带系统标题栏的普通窗那圈描边本来就是它的一部分，不动
        var selfDrawn = window.SystemDecorations == SystemDecorations.None;
        if (!selfDrawn && !window.ExtendClientAreaToDecorationsHint) return;

        if (window.TryGetPlatformHandle()?.Handle is not { } hwnd || hwnd == nint.Zero) return;

        // 状态变化可能就发生在 WM_SIZE 的调用栈里，反向调 DWM 有互等风险，统一排到下一轮
        if (deferred) WindowChrome.RequestStandaloneChrome(hwnd, selfDrawn);
        else
        {
            WindowChrome.ApplyStandaloneChrome(hwnd, selfDrawn);
            // Avalonia 的扩展客户区 / 首帧样式还在收尾时可能再来一次 FRAMECHANGED，补一枪兜底
            WindowChrome.RequestStandaloneChrome(hwnd, selfDrawn);
        }
    }

    private static void InstallCrashLog()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Services.CrashLog.Write("AppDomain", e.ExceptionObject as Exception);

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Services.CrashLog.Write("UnobservedTask", e.Exception);
            e.SetObserved();
        };

        try
        {
            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                Services.CrashLog.Write("UI", e.Exception);
                // 兜底：单条 UI 回调抛异常不应该把整个进程带走（macOS 上就是直接 abort，
                // 系统弹「MiHomeHub 意外退出」）。记完日志继续跑，坏掉的最多是一个组件。
                e.Handled = true;
            };
        }
        catch
        {
            // 老版本 Avalonia 没有这个事件，记 AppDomain 的那份就够了
        }
    }

    // 重新拉起一个实例后再退出当前进程。
    // 「立即重启」要看到主界面，所以带 --show（否则偏好是静默启动时会收进托盘，像没重启）；
    // 托盘菜单的重启也走这里，同样回到主界面。
    internal static void RestartApplication(MainWindow main)
    {
        // 先放掉单实例互斥体再拉新进程：否则新进程会判定已有实例在跑、弹一下旧窗口就退出
        Services.Windows.SingleInstance.Release();
        // 桌面归属同理：新进程比本进程先起来，不放锁它抢不到桌面、起来就没有桌面组件
        Services.Windows.DesktopOwner.Release();

        // macOS 从 .app 启动时必须走 open 重新拉起整个 bundle：
        // 直接执行 Contents/MacOS/MiHomeHub 会绕过 Info.plist，Dock 图标/激活策略都会退化。
        if (OperatingSystem.IsMacOS() && Services.MacOS.MacOsUpdater.TryGetRunningBundle(out var bundle))
        {
            try
            {
                var startInfo = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
                startInfo.ArgumentList.Add("-n");
                startInfo.ArgumentList.Add(bundle);
                startInfo.ArgumentList.Add("--args");
                startInfo.ArgumentList.Add("--show");
                Process.Start(startInfo);
                main.ExitApplication();
                return;
            }
            catch (Exception ex)
            {
                Services.DesktopLog.Write($"[restart] open bundle 失败，回退直接启动: {ex.Message}");
            }
        }

        if (Environment.ProcessPath is { } exe)
            Process.Start(new ProcessStartInfo(exe, "--show") { UseShellExecute = true });
        main.ExitApplication();
    }
}
