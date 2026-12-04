// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;

namespace MiHomeHub.Services.MacOS;

/// <summary>
/// macOS 托盘图标：状态栏图标（NSStatusItem）+ 原生菜单（NSMenu）。
///
/// Avalonia 11.3 的 TrayIcon 在 macOS 上不抛 Clicked——原生层的 TrayIconImpl 只实现了
/// SetIcon / SetToolTipText / SetIsVisible / SetMenu / SetIsTemplateIcon，从来不设置 OnClicked
/// （源码注释原文："this is only supported on Win32 and some Linux DEs, on OSX this event is not raised"），
/// 所以左键点击没有回调可用。
///
/// 但原生后端会把 TrayIcon.Menu 挂成 NSStatusItem 的菜单：点状态栏图标直接弹出该菜单，
/// 菜单项点击会正常回调到托管的 NativeMenuItem.Click。
/// 所以 macOS 上的交互统一走原生菜单：显示主界面 / 监控大屏 / 显示-隐藏桌面组件 / 切换主题 / 设置 / 重新启动 / 退出。
///
/// 图标用 PNG（logo-256.png 是满画布的 Windows 版，塞进 22pt 的状态栏会比旁边的系统图标大一圈；
/// 改用按 macOS 规范留了 100/1024 边距的 logo-macos-1024.png）。.ico 在 macOS 上解不稳。
/// 托盘图标必须在 Avalonia 应用初始化之后创建；建不出来时上层（TrayIconHost）静默降级。
/// </summary>
internal sealed class MacOsTrayIcon : ITrayIconBackend, ITrayMenuCommands
{
    /// <summary>状态栏图标用带规范留白的 PNG；.ico 在 macOS 上解不稳。</summary>
    private const string IconUri = "avares://MiHomeHub/Assets/logo-macos-1024.png";

    private readonly TrayIcon _tray;
    private bool _disposed;

    /// <summary>macOS 上左键直接弹原生菜单，不回调；保留事件只为接口一致。</summary>
    public event Action? LeftClicked { add { } remove { } }

    /// <summary>macOS 上左键直接弹原生菜单，不回调；保留事件只为接口一致。</summary>
    public event Action? RightClicked { add { } remove { } }

    /// <summary>macOS 通知被点击：由 NSUserNotificationCenter 的 delegate 回调。</summary>
    public event Action? BalloonClicked;

    /// <summary>菜单「显示主界面」。</summary>
    public event Action? ShowMainRequested;

    /// <summary>菜单「监控大屏」。</summary>
    public event Action? OpenCameraWallRequested;

    /// <summary>菜单「显示-隐藏桌面组件」。</summary>
    public event Action? ToggleDesktopWidgetsRequested;

    /// <summary>菜单「切换主题」。</summary>
    public event Action? ToggleThemeRequested;

    /// <summary>菜单「设置」。</summary>
    public event Action? OpenSettingsRequested;

    /// <summary>菜单「重新启动」。</summary>
    public event Action? RestartRequested;

    /// <summary>菜单「退出」。</summary>
    public event Action? ExitRequested;

    public MacOsTrayIcon(string tooltip)
    {
        _tray = new TrayIcon();

        // 图标：PNG 字节流，原生层用 NSImage initWithData: 读（WindowIcon.Save 会原样吐回 PNG）
        using (var stream = AssetLoader.Open(new Uri(IconUri)))
        {
            _tray.Icon = new WindowIcon(stream);
        }

        _tray.ToolTipText = tooltip;

        // 菜单要先挂好再显示：状态栏图标一出现就该能点开菜单
        _tray.Menu = BuildMenu();
        _tray.IsVisible = true;

        DesktopLog.Write("macOS tray icon created (NSStatusItem + native menu)");
    }

    private NativeMenu BuildMenu()
    {
        var menu = new NativeMenu();

        var showMain = new NativeMenuItem("显示主界面");
        showMain.Click += (_, _) => ShowMainRequested?.Invoke();
        menu.Add(showMain);

        var cameraWall = new NativeMenuItem("监控大屏");
        cameraWall.Click += (_, _) => OpenCameraWallRequested?.Invoke();
        menu.Add(cameraWall);

        var toggleWidgets = new NativeMenuItem("显示-隐藏桌面组件");
        toggleWidgets.Click += (_, _) => ToggleDesktopWidgetsRequested?.Invoke();
        menu.Add(toggleWidgets);

        var toggleTheme = new NativeMenuItem("切换主题");
        toggleTheme.Click += (_, _) => ToggleThemeRequested?.Invoke();
        menu.Add(toggleTheme);

        // 设置：spec 的托盘菜单要求有「设置」入口，Windows 版自绘菜单同样补上，两端保持一致。
        var openSettings = new NativeMenuItem("设置");
        openSettings.Click += (_, _) => OpenSettingsRequested?.Invoke();
        menu.Add(openSettings);

        menu.Add(new NativeMenuItemSeparator());

        var restart = new NativeMenuItem("重新启动");
        restart.Click += (_, _) => RestartRequested?.Invoke();
        menu.Add(restart);

        var exit = new NativeMenuItem("退出");
        exit.Click += (_, _) => ExitRequested?.Invoke();
        menu.Add(exit);

        return menu;
    }

    /// <summary>
    /// macOS 的通知：用 NSUserNotificationCenter 投递，点击时走 delegate 回到 BalloonClicked。
    /// 不再用 osascript —— 它只能弹横幅，点不了，而且 WaitForExit 会阻塞调用线程。
    /// 通知中心未授权/被系统关掉时 deliver 不会抛异常，只记日志。
    /// </summary>
    public void Notify(string title, string text)
    {
        try
        {
            EnsureNotificationDelegate();
            var notificationClass = objc_getClass("NSUserNotification");
            var centerClass = objc_getClass("NSUserNotificationCenter");
            if (notificationClass == IntPtr.Zero || centerClass == IntPtr.Zero || _notificationDelegate == IntPtr.Zero)
            {
                DesktopLog.Write("macOS notify unavailable: NSUserNotification classes not found");
                return;
            }

            var notification = Send(Send(notificationClass, sel_registerName("alloc")), sel_registerName("init"));
            if (notification == IntPtr.Zero) return;
            SendVoid(notification, sel_registerName("setTitle:"), MakeString(title));
            SendVoid(notification, sel_registerName("setInformativeText:"), MakeString(text));

            var center = Send(centerClass, sel_registerName("defaultUserNotificationCenter"));
            if (center == IntPtr.Zero) return;
            SendVoid(center, sel_registerName("setDelegate:"), _notificationDelegate);
            _notificationOwner = this;
            SendVoid(center, sel_registerName("deliverNotification:"), notification);
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"macOS notify failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private const string ObjC = "/usr/lib/libobjc.A.dylib";

    [DllImport(ObjC)]
    private static extern IntPtr objc_getClass(string name);

    [DllImport(ObjC)]
    private static extern IntPtr sel_registerName(string name);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr arg);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoid(IntPtr receiver, IntPtr selector, IntPtr arg);

    [DllImport(ObjC)]
    private static extern IntPtr objc_allocateClassPair(IntPtr superclass, string name, nuint extraBytes);

    [DllImport(ObjC)]
    private static extern bool class_addMethod(IntPtr cls, IntPtr sel, IntPtr imp, string types);

    [DllImport(ObjC)]
    private static extern void objc_registerClassPair(IntPtr cls);

    private delegate void NotificationActivated(IntPtr self, IntPtr cmd, IntPtr center, IntPtr notification);

    private static readonly NotificationActivated NotificationActivatedCallback = OnNotificationActivated;
    private static IntPtr _notificationDelegate;
    private static MacOsTrayIcon? _notificationOwner;

    /// <summary>延迟建 delegate 类：只有真的要发通知时才碰 Objective-C 运行时。</summary>
    private static void EnsureNotificationDelegate()
    {
        if (_notificationDelegate != IntPtr.Zero) return;

        var cls = objc_getClass("MiHomeHubNotificationDelegate");
        if (cls == IntPtr.Zero)
        {
            cls = objc_allocateClassPair(objc_getClass("NSObject"), "MiHomeHubNotificationDelegate", 0);
            if (cls == IntPtr.Zero) return;
            var selector = sel_registerName("userNotificationCenter:didActivateNotification:");
            class_addMethod(cls, selector, Marshal.GetFunctionPointerForDelegate(NotificationActivatedCallback), "v@:@@");
            objc_registerClassPair(cls);
        }

        var delegateObject = Send(Send(cls, sel_registerName("alloc")), sel_registerName("init"));
        if (delegateObject != IntPtr.Zero) _notificationDelegate = delegateObject;
    }

    private static void OnNotificationActivated(IntPtr self, IntPtr cmd, IntPtr center, IntPtr notification)
    {
        var owner = _notificationOwner;
        if (owner is null) return;
        Dispatcher.UIThread.Post(() => owner.BalloonClicked?.Invoke());
    }

    private static IntPtr MakeString(string? value)
    {
        var utf8 = Marshal.StringToCoTaskMemUTF8(value ?? "");
        try
        {
            return Send(objc_getClass("NSString"), sel_registerName("stringWithUTF8String:"), utf8);
        }
        finally
        {
            Marshal.FreeCoTaskMem(utf8);
        }
    }

    /// <summary>macOS 没有公开 API 拿状态栏图标的位置；菜单由系统弹出，App 也不需要锚点。</summary>
    public PixelRect? IconRect() => null;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_notificationOwner == this) _notificationOwner = null;
        try
        {
            _tray.IsVisible = false;
            _tray.Dispose();
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"macOS tray dispose failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
