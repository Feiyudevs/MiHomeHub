// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Platform;
using Avalonia.Threading;

namespace MiHomeHub.Services.MacOS;

/// <summary>
/// macOS 状态栏图标：自己拿 NSStatusItem 建，点击回调走 button 的 target/action。
///
/// 为什么不用 Avalonia 的 TrayIcon：11.3 的原生 TrayIconImpl 在 macOS 上只实现
/// SetIcon / SetToolTipText / SetIsVisible / SetMenu / SetIsTemplateIcon，从来不设置 OnClicked
/// （源码注释原文："this is only supported on Win32 and some Linux DEs, on OSX this event is not raised"），
/// 挂上 Menu 之后左键还会被系统直接拿去弹菜单。结果是托管层永远收不到「图标被点了」，
/// 自绘的组件中心只能藏在原生菜单的第二层里。
///
/// 现在自己建状态栏项，左键一下直接回调托管：锚点用点击那一刻的光标位置
/// （菜单栏在 Screen.WorkingArea 之上，TrayMenuWindow 的贴边逻辑会自动落到图标正下方），
/// 不再有「点图标 → 弹系统菜单 → 再点组件中心」这两步。
///
/// 图标用 PNG：logo-macos-1024.png 是按 macOS 规范留了 100/1024 边距的版本，
/// 满画布的 Windows 版塞进 18pt 的状态栏会跟旁边的系统图标不成比例；.ico 在 macOS 上解不稳。
/// 托盘图标必须在 Avalonia 应用初始化之后创建；建不出来时上层（TrayIconHost）静默降级。
/// </summary>
internal sealed class MacOsTrayIcon : ITrayIconBackend
{
    /// <summary>状态栏图标用带规范留白的 PNG；.ico 在 macOS 上解不稳。</summary>
    private const string IconUri = "avares://MiHomeHub/Assets/logo-macos-1024.png";

    /// <summary>状态栏图标高度（pt）。资产已经留了边距，定 18 和系统图标同一档。</summary>
    private const double IconSize = 18;

    private const string ObjC = "/usr/lib/libobjc.A.dylib";

    private IntPtr _statusItem;
    private bool _disposed;

    /// <summary>菜单栏图标被点了（左右键都算）。锚点由调用方按光标位置算，这里只负责通知。</summary>
    public event Action? LeftClicked;

    /// <summary>macOS 上右键和左键走同一个动作，不再单独暴露。</summary>
    public event Action? RightClicked { add { } remove { } }

    /// <summary>macOS 状态栏点击不区分单击 / 双击。</summary>
    public event Action? DoubleClicked { add { } remove { } }

    public Func<bool>? DeferLeftClick { get; set; }

    /// <summary>macOS 没有托盘 hover 回调，事件留空实现。</summary>
    public event Action? Hovered { add { } remove { } }

    /// <summary>macOS 状态栏图标暂不画红点（红点以标题栏铃铛为准）。</summary>
    public void SetAlertDot(bool on)
    {
    }

    /// <summary>macOS 通知被点击：由 NSUserNotificationCenter 的 delegate 回调。</summary>
    public event Action? BalloonClicked;

    public MacOsTrayIcon(string tooltip)
    {
        var bar = Send(objc_getClass("NSStatusBar"), sel_registerName("systemStatusBar"));
        if (bar == IntPtr.Zero) throw new InvalidOperationException("NSStatusBar 不可用");

        // NSSquareStatusItemLength = -2：宽度跟菜单栏高度一致，图标不会被拉成扁的
        _statusItem = SendDouble(bar, sel_registerName("statusItemWithLength:"), -2d);
        if (_statusItem == IntPtr.Zero) throw new InvalidOperationException("statusItemWithLength: 返回空");

        // 状态栏不持有这个 item，自己 retain，Dispose 时再 release
        Send(_statusItem, sel_registerName("retain"));

        var button = Send(_statusItem, sel_registerName("button"));
        if (button == IntPtr.Zero) throw new InvalidOperationException("状态栏按钮不可用");

        var image = LoadStatusImage();
        if (image == IntPtr.Zero) throw new InvalidOperationException("状态栏图标解不出来");
        SendVoid(button, sel_registerName("setImage:"), image);
        SendLong(button, sel_registerName("setImagePosition:"), 1);   // NSImageOnly
        SendVoid(button, sel_registerName("setToolTip:"), MakeString(tooltip));

        // 按钮的 target 不持有目标对象：目标类由静态字段拿住，否则回调会打到野指针上
        EnsureClickTarget();
        SendVoid(button, sel_registerName("setTarget:"), _clickTarget);
        SendVoid(button, sel_registerName("setAction:"), sel_registerName("statusItemClicked:"));
        // 左键抬起 + 右键抬起都发同一个动作（默认只认左键）：
        // 以前右键是弹原生菜单，现在菜单整块并进了组件中心，右键也得能把它叫出来
        SendLong(button, sel_registerName("sendActionOn:"), 4 | 16);

        _statusOwner = this;
        DesktopLog.Write("macOS status item created (NSStatusItem + click action)");
    }

    /// <summary>
    /// 状态栏图标：PNG 字节 → NSData → NSImage，再按 pt 定尺寸。
    /// 1024 的资产不定尺寸会按原始像素画，占满整条菜单栏。
    /// </summary>
    private static IntPtr LoadStatusImage()
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri(IconUri));
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            var bytes = memory.ToArray();
            if (bytes.Length == 0) return IntPtr.Zero;

            var data = SendBytes(objc_getClass("NSData"), sel_registerName("dataWithBytes:length:"),
                bytes, (nuint)bytes.Length);
            if (data == IntPtr.Zero) return IntPtr.Zero;

            var imageClass = objc_getClass("NSImage");
            var image = SendPtr(Send(imageClass, sel_registerName("alloc")),
                sel_registerName("initWithData:"), data);
            if (image == IntPtr.Zero) return IntPtr.Zero;

            SendSize(image, sel_registerName("setSize:"),
                new NSSize { Width = IconSize, Height = IconSize });
            return image;
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"macOS status image failed: {ex.GetType().Name}: {ex.Message}");
            return IntPtr.Zero;
        }
    }

    // ===== 点击回调：运行时注册一个只带一个动作的 NSObject 子类 =====

    private delegate void StatusItemClickedCallback(IntPtr self, IntPtr cmd, IntPtr sender);

    private static readonly StatusItemClickedCallback ClickCallback = OnStatusItemClicked;
    private static IntPtr _clickTarget;
    private static MacOsTrayIcon? _statusOwner;

    private static void EnsureClickTarget()
    {
        if (_clickTarget != IntPtr.Zero) return;

        var cls = objc_getClass("MiHomeHubStatusItemTarget");
        if (cls == IntPtr.Zero)
        {
            cls = objc_allocateClassPair(objc_getClass("NSObject"), "MiHomeHubStatusItemTarget", 0);
            if (cls == IntPtr.Zero)
                throw new InvalidOperationException("无法注册状态栏点击目标类");
            class_addMethod(cls, sel_registerName("statusItemClicked:"),
                Marshal.GetFunctionPointerForDelegate(ClickCallback), "v@:@");
            objc_registerClassPair(cls);
        }

        _clickTarget = Send(Send(cls, sel_registerName("alloc")), sel_registerName("init"));
        if (_clickTarget == IntPtr.Zero)
            throw new InvalidOperationException("状态栏点击目标实例创建失败");
    }

    /// <summary>AppKit 在主线程发动作，这里再回 UI 线程：弹窗、量尺寸都只能在 UI 线程做。</summary>
    private static void OnStatusItemClicked(IntPtr self, IntPtr cmd, IntPtr sender)
    {
        var owner = _statusOwner;
        if (owner is null || owner._disposed) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (owner._disposed) return;
            owner.LeftClicked?.Invoke();
        });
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

    // ===== Objective-C 运行时 =====

    [DllImport(ObjC)]
    private static extern IntPtr objc_getClass(string name);

    [DllImport(ObjC)]
    private static extern IntPtr sel_registerName(string name);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendPtr(IntPtr receiver, IntPtr selector, IntPtr arg);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendDouble(IntPtr receiver, IntPtr selector, double arg);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendBytes(IntPtr receiver, IntPtr selector, byte[] bytes, nuint length);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoid(IntPtr receiver, IntPtr selector, IntPtr arg);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoidNoArg(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendSize(IntPtr receiver, IntPtr selector, NSSize size);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern long SendLong(IntPtr receiver, IntPtr selector, long arg);

    [StructLayout(LayoutKind.Sequential)]
    private struct NSSize
    {
        public double Width;
        public double Height;
    }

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
        if (owner is null || owner._disposed) return;
        Dispatcher.UIThread.Post(() => owner.BalloonClicked?.Invoke());
    }

    private static IntPtr MakeString(string? value)
    {
        var utf8 = Marshal.StringToCoTaskMemUTF8(value ?? "");
        try
        {
            return SendPtr(objc_getClass("NSString"), sel_registerName("stringWithUTF8String:"), utf8);
        }
        finally
        {
            Marshal.FreeCoTaskMem(utf8);
        }
    }

    /// <summary>macOS 没有公开 API 拿状态栏图标的位置；组件中心的锚点由光标位置算，App 也不需要它。</summary>
    public PixelRect? IconRect() => null;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_statusOwner == this) _statusOwner = null;
        if (_notificationOwner == this) _notificationOwner = null;

        try
        {
            if (_statusItem != IntPtr.Zero)
            {
                var bar = Send(objc_getClass("NSStatusBar"), sel_registerName("systemStatusBar"));
                if (bar != IntPtr.Zero) SendVoid(bar, sel_registerName("removeStatusItem:"), _statusItem);
                SendVoidNoArg(_statusItem, sel_registerName("release"));
                _statusItem = IntPtr.Zero;
            }
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"macOS status item dispose failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
