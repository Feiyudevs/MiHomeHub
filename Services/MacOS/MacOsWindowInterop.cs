// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia.Controls;

namespace MiHomeHub.Services.MacOS;

/// <summary>
/// macOS 窗口层级 / 行为操作（纯托管 P/Invoke + objc runtime；不引新 NuGet、不写原生代码）。
///
/// <para>
/// Windows 那套「贴桌面」是靠 Progman + WS_EX_* + SetWindowPos(HWND_BOTTOM) 拼出来的，
/// macOS 没有等价 API，对应关系是：
/// <list type="bullet">
/// <item>HWND_BOTTOM（永远压在普通窗口之下）→ <c>NSWindow.setLevel(kCGDesktopWindowLevel)</c>。</item>
/// <item>HWND_TOPMOST（浮在所有窗口之上）→ <c>NSWindow.setLevel(kCGFloatingWindowLevel)</c>。</item>
/// <item>贴壁纸层还要「跟着所有桌面空间走、不进 Cmd+Tab」→ <c>setCollectionBehavior</c>。</item>
/// <item>WS_EX_NOACTIVATE（点卡片不抢焦点）→ <c>MakeNonActivating</c>（在窗口类上替换
/// canBecomeKeyWindow / canBecomeMainWindow 的 IMP，按实例标记决定返回 NO 还是透传；
/// <c>ShowActivated=false</c> 只管显示时不要激活，管不了点击）。</item>
/// </list>
/// </para>
///
/// <para>
/// 取 NSWindow 指针有两条路：Avalonia 的 <c>TryGetPlatformHandle()</c>（Window 在 macOS 上
/// 句柄就是 NSWindow；TopLevel 拿到的是 NSView，需要向上问一次 window），
/// 以及反射 <c>PlatformImpl.MacOSTopLevelHandle.NSWindow</c>（该类型是 internal，编译期拿不到）。
/// 两条都失败时返回 false —— 调用方据此降级（卡片退化成普通浮窗），绝不抛异常打断启动。
/// </para>
/// </summary>
internal static class MacOsWindowInterop
{
    /// <summary>
    /// 贴壁纸层：<c>kCGDesktopWindowLevel</c>（= AppKit 的 <c>NSDesktopWindowLevel</c>）。
    /// 桌面壁纸与普通应用窗口都在它之上/之下由系统决定，桌面小部件就停在这一层。
    /// </summary>
    public const long DesktopWindowLevel = -2147483623;

    /// <summary>
    /// 桌面图标层：<c>kCGDesktopIconWindowLevel</c>（= AppKit 的 <c>NSDesktopIconWindowLevel</c>）。
    /// 访达的桌面图标窗就在这一层，而且是<b>铺满整块屏幕</b>的：
    /// 卡片停在 <see cref="DesktopWindowLevel"/> 会被它整个盖住 → 点不动、拖不动
    /// （本机实测访达桌面窗 layer = -2147483603）。抬到图标层后卡片才真正可交互，
    /// 同时仍然低于普通应用窗口（level 0），视觉上依旧「贴在桌面上」。
    /// </summary>
    public const long DesktopIconWindowLevel = -2147483603;

    /// <summary>
    /// 桌面卡片层：比访达桌面图标层（-2147483603）高一层，比普通应用窗口（0）低。
    /// <para>
    /// 用在「贴在桌面上」的卡片窗口：访达的桌面图标窗是<b>铺满整块屏幕</b>的，
    /// 和卡片停在同一层时，谁在前取决于窗口创建顺序与激活顺序 ——
    /// 主窗口一最小化，系统激活访达桌面，访达窗口就排到卡片前面，
    /// 卡片随即变成「看得见但点不动」（用户反馈：主窗口缩小后悬浮组件无法点击和拖动）。
    /// 高一层就彻底避开这个顺序问题，同时仍然低于普通应用窗口。
    /// </para>
    /// </summary>
    public const long DesktopCardWindowLevel = -2147483602;

    /// <summary>
    /// 浮层：<c>kCGFloatingWindowLevel</c>（= <c>NSWindowLevelForKey(.floating)</c>），
    /// 对应 Windows 的 HWND_TOPMOST（标题栏图钉态）。
    /// </summary>
    public const long FloatingWindowLevel = 3;

    /// <summary>
    /// 桌面浮层专用层级：<c>NSWindowLevelForKey(.statusPanel)</c>（= 20），比浮层级（3）高一层。
    /// 菜单 / 音量 / 重命名 / 音箱 / 空调这些浮层在 Windows 上是 Topmost（压在置顶分区卡片之上），
    /// macOS 上「浮层」和「钉住的卡片」是同一个 level（3），谁在前看激活顺序 → 浮层可能被卡片盖住。
    /// </summary>
    public const long PopupWindowLevel = 20;

    /// <summary>
    /// 对话框层级：比桌面浮层（20）再高一档。
    /// <para>
    /// 从「桌面组件外观」这类被抬到 20 级的窗口里 ShowDialog 时，子窗只带 Topmost，
    /// Avalonia 给的是浮动层（3）—— 在 macOS 上层级优先于激活顺序，子窗永远排在 owner 后面，
    /// 而 ShowDialog 又把 owner 禁掉：两个窗都点不动、Esc 也没人接（用户反馈「调色盘遮在后面关不掉」）。
    /// 子窗必须压到 owner 之上，固定 21。
    /// </para>
    /// </summary>
    public const long DialogWindowLevel = PopupWindowLevel + 1;

    /// <summary>
    /// <c>NSWindowCollectionBehavior</c>：CanJoinAllSpaces(1) | Stationary(16) |
    /// IgnoresCycle(64) | FullScreenAuxiliary(256)。
    /// CanJoinAllSpaces = 所有「桌面空间」都显示（对应 Windows 桌面组件跟着桌面走）；
    /// IgnoresCycle = 不参与 Cmd+Tab 轮换（对应 Windows 上属于 Explorer 的桌面窗口，
    /// 不出现在 Alt+Tab 里）；FullScreenAuxiliary = 全屏应用时也留在桌面上。
    /// </summary>
    public const long DesktopCollectionBehavior = 1 | 16 | 64 | 256;

    private const string ObjC = "/usr/lib/libobjc.dylib";

    [DllImport(ObjC, EntryPoint = "sel_registerName")]
    private static extern nint sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    /// <summary>返回指针的 objc 消息（取 NSView 的 window 等）。</summary>
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint objc_msgSend_ptr(nint self, nint sel);

    /// <summary>无返回值的 objc 消息（displayIfNeeded 等无参 setter）。</summary>
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_void(nint self, nint sel);

    /// <summary>参数为 64 位整数的 objc 消息（setLevel: / setCollectionBehavior:）。</summary>
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_long(nint self, nint sel, long arg);

    /// <summary>返回 64 位整数的无参 objc 消息（level）。</summary>
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern long objc_msgSend_long_ret(nint self, nint sel);

    /// <summary>参数为 BOOL（1 字节）的 objc 消息（setIgnoresMouseEvents: / setOpaque:）。</summary>
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_bool(nint self, nint sel, byte arg);

    /// <summary>参数为 BOOL（1 字节）、无返回值的 objc 消息（activateIgnoringOtherApps:）。</summary>
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_void_bool(nint self, nint sel, byte arg);

    /// <summary>返回 BOOL（1 字节）、不带参数的 objc 消息（isMiniaturized）。</summary>
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern byte objc_msgSend_bool0(nint self, nint sel);

    /// <summary>参数为对象指针的 objc 消息（setBackgroundColor:）。</summary>
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_obj(nint self, nint sel, nint arg);

    /// <summary>参数为 double（CGFloat）的 objc 消息（setCornerRadius:）。</summary>
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_double(nint self, nint sel, double arg);

    /// <summary>返回 double（CGFloat / NSTimeInterval）的 objc 消息（doubleClickInterval）。</summary>
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern double objc_msgSend_double_ret(nint self, nint sel);

    /// <summary>取 objc 类对象（NSColor 等）。</summary>
    [DllImport(ObjC, EntryPoint = "objc_getClass")]
    private static extern nint objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    /// <summary>取实例的真实类对象。</summary>
    [DllImport(ObjC, EntryPoint = "object_getClass")]
    private static extern nint object_getClass(nint obj);

    /// <summary>取实例类名的 C 字符串。</summary>
    [DllImport(ObjC, EntryPoint = "object_getClassName")]
    private static extern nint object_getClassName(nint obj);

    /// <summary>运行时建一个子类（不写原生代码、不引新依赖）。</summary>
    [DllImport(ObjC, EntryPoint = "objc_allocateClassPair")]
    private static extern nint objc_allocateClassPair(nint superClass, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, nint extraBytes);

    /// <summary>注册运行时建的类。</summary>
    [DllImport(ObjC, EntryPoint = "objc_registerClassPair")]
    private static extern void objc_registerClassPair(nint cls);

    /// <summary>往类上挂一个方法实现（imp 是原生函数指针）。</summary>
    [DllImport(ObjC, EntryPoint = "class_addMethod")]
    private static extern nint class_addMethod(nint cls, nint sel, nint imp, [MarshalAs(UnmanagedType.LPUTF8Str)] string types);

    /// <summary>取某个方法的实现指针（imp）。</summary>
    [DllImport(ObjC, EntryPoint = "class_getMethodImplementation")]
    private static extern nint class_getMethodImplementation(nint cls, nint sel);

    /// <summary>取某个方法（class_getInstanceMethod）：用来把原方法的类型编码原样抄过来。</summary>
    [DllImport(ObjC, EntryPoint = "class_getInstanceMethod")]
    private static extern nint class_getInstanceMethod(nint cls, nint sel);

    /// <summary>取方法的类型编码 C 字符串（method_getTypeEncoding）。</summary>
    [DllImport(ObjC, EntryPoint = "method_getTypeEncoding")]
    private static extern nint method_getTypeEncoding(nint method);

    /// <summary>替换一个方法的实现并返回原 IMP（method_setImplementation）。</summary>
    [DllImport(ObjC, EntryPoint = "method_setImplementation")]
    private static extern nint method_setImplementation(nint method, nint imp);

    /// <summary>取父类（class_getSuperclass）。</summary>
    [DllImport(ObjC, EntryPoint = "class_getSuperclass")]
    private static extern nint class_getSuperclass(nint cls);

    /// <summary>把实例换到另一个类上（子类才允许）。</summary>
    [DllImport(ObjC, EntryPoint = "object_setClass")]
    private static extern nint object_setClass(nint obj, nint cls);

    /// <summary>
    /// 给对象挂一个关联值（objc_setAssociatedObject）：用它让每块卡「认领」自己那一层磨砂。
    /// 只按类名在 contentView 的 subviews 里搜是不够的 —— Avalonia 重排子视图后，
    /// 层可能被埋掉甚至摘掉，而对象自己不会收到任何通知，只有窗口还记得它。
    /// </summary>
    [DllImport(ObjC, EntryPoint = "objc_setAssociatedObject")]
    private static extern void objc_setAssociatedObject(nint obj, nint key, nint value, nint policy);

    /// <summary>取回关联值（objc_getAssociatedObject）。</summary>
    [DllImport(ObjC, EntryPoint = "objc_getAssociatedObject")]
    private static extern nint objc_getAssociatedObject(nint obj, nint key);

    /// <summary>
    /// 关联键：objc runtime 只要求「进程内唯一的地址」，用途上等价 ObjC 里的 <c>static char key</c>。
    /// </summary>
    private static readonly nint EffectViewKey = Marshal.AllocHGlobal(1);

    /// <summary>OBJC_ASSOCIATION_RETAIN_NONATOMIC：窗口自己持有这层视图，窗口释放时跟着走。</summary>
    private const nint AssociationRetain = 1;

    /// <summary>OBJC_ASSOCIATION_ASSIGN：不持有关联值，用于指向常驻类对象的“不抢焦点”标记。</summary>
    private const nint AssociationAssign = 0;

    /// <summary>
    /// 关联键：标记某个 NSWindow 是「桌面卡、不抢焦点」。
    /// canBecomeKeyWindow / canBecomeMainWindow 的替换实现靠它判断返回 NO 还是透传原实现。
    /// 同样只需进程内唯一地址（同 <see cref="EffectViewKey"/>）。
    /// </summary>
    private static readonly nint NonActivateKey = Marshal.AllocHGlobal(1);

    /// <summary>
    /// 取 TopLevel 对应的 NSWindow 指针。取不到返回 false，调用方走降级路径。
    /// </summary>
    public static bool TryGetNativeWindow(TopLevel top, out nint nsWindow)
    {
        nsWindow = nint.Zero;
        if (top is null) return false;

        try
        {
            // 1) 平台句柄：Window 在 macOS 上的 Handle 就是 NSWindow
            var platform = top.TryGetPlatformHandle();
            if (platform is not null && platform.Handle != nint.Zero)
            {
                if (string.Equals(platform.HandleDescriptor, "NSWindow", StringComparison.Ordinal))
                {
                    nsWindow = platform.Handle;
                    return true;
                }

                // TopLevel（非 Window）拿到的是 NSView，向上问一次它的 window
                var fromView = WindowFromView(platform.Handle);
                if (fromView != nint.Zero)
                {
                    nsWindow = fromView;
                    return true;
                }
            }

            // 2) 反射 PlatformImpl → MacOSTopLevelHandle.NSWindow（internal 类型，只能反射取）
            //    注意：Window 上 TopLevel 与 Window 各有一个同名 PlatformImpl 属性，
            //    用 GetProperty 查会抛 AmbiguousMatchException，所以这里遍历同名属性逐个试。
            foreach (var implProp in top.GetType()
                         .GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (!string.Equals(implProp.Name, "PlatformImpl", StringComparison.Ordinal)) continue;
                var impl = implProp.GetValue(top);
                if (impl is null) continue;

                var nsWindowProp = impl.GetType()
                    .GetProperty("NSWindow", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                var value = nsWindowProp?.GetValue(impl);
                if (value is IntPtr handle && handle != nint.Zero)
                {
                    nsWindow = handle;
                    return true;
                }

                // 形状不同时（不同 Avalonia 版本 NSWindow 可能是带 Handle 的对象）
                var handleProp = impl.GetType()
                    .GetProperty("Handle", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (handleProp?.GetValue(impl) is IntPtr nested && nested != nint.Zero)
                {
                    nsWindow = nested;
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[mac] 取 NSWindow 失败: {ex.Message}");
        }

        nsWindow = nint.Zero;
        return false;
    }

    /// <summary>设置 NSWindow 层级（level）。拿不到窗口指针就什么都不做。</summary>
    public static void SetLevel(TopLevel top, long level)
    {
        if (!TryGetNativeWindow(top, out var win)) return;
        try
        {
            objc_msgSend_long(win, sel_registerName("setLevel:"), level);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[mac] setLevel 失败: {ex.Message}");
        }
    }

    /// <summary>读回窗口当前 level：拿不到指针返回 <see cref="long.MinValue"/>，供日志核对层级是否真的落下。</summary>
    public static long GetLevel(TopLevel top)
    {
        if (!TryGetNativeWindow(top, out var win)) return long.MinValue;
        try
        {
            return objc_msgSend_long_ret(win, sel_registerName("level"));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[mac] getLevel 失败: {ex.Message}");
            return long.MinValue;
        }
    }

    /// <summary>
    /// 让模态子窗浮到 owner 之上：owner 已被抬到浮层以上（菜单 / 外观 / 重命名这些 20 级窗）时，
    /// 只靠子窗自己的 Topmost（3 级）会被 owner 整个盖住，必须显式改层级并重新提到最前。
    /// owner 是普通窗口时什么都不做 —— 子窗的 Topmost 已经够，抬到 21 反而会压过其它 App 的正常窗口。
    /// </summary>
    public static void RaiseDialogAbove(TopLevel dialog, TopLevel? owner)
    {
        if (owner is null) return;
        if (!TryGetNativeWindow(dialog, out var win)) return;

        var ownerLevel = GetLevel(owner);
        if (ownerLevel == long.MinValue || ownerLevel < PopupWindowLevel) return;

        var level = Math.Max(DialogWindowLevel, ownerLevel + 1);
        SetLevel(dialog, level);

        // 只改 level 不会重排已经显示的窗口，再把它提到最前一次。
        // orderFrontRegardless 不受 App 是否激活影响，正好用于「owner 被模态禁用」的这一刻。
        try
        {
            objc_msgSend_void(win, sel_registerName("orderFrontRegardless"));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[mac] orderFrontRegardless 失败: {ex.Message}");
        }
    }

    /// <summary>贴到壁纸层（kCGDesktopWindowLevel）。</summary>
    public static void SetDesktopLevel(TopLevel top) => SetLevel(top, DesktopWindowLevel);

    /// <summary>
    /// 贴到桌面图标层（kCGDesktopIconWindowLevel）：比壁纸层高一层，刚好压过铺满全屏的访达桌面窗，
    /// 卡片才能真正收到点击与拖拽；又仍然低于普通应用窗口，不会盖住正在用的 App。
    /// </summary>
    public static void SetDesktopIconLevel(TopLevel top) => SetLevel(top, DesktopIconWindowLevel);

    /// <summary>
    /// 贴到「桌面卡片层」（比访达桌面图标层高一层）：卡片永远压在访达桌面窗之上，
    /// 主窗口最小化、系统激活访达桌面时也不会把卡片盖住 → 卡片始终可点、可拖。
    /// </summary>
    public static void SetDesktopCardLevel(TopLevel top) => SetLevel(top, DesktopCardWindowLevel);

    /// <summary>
    /// 把原生窗口背景改成「透明 + 非不透明」。
    /// Avalonia 只保证自己的绘制层透明，NSWindow 自身的背景色默认仍可能画出一块不透明底
    /// （自绘圆角卡片四周会露出黑边）。这里显式 setBackgroundColor: clearColor + setOpaque: NO。
    /// </summary>
    public static void MakeTransparent(TopLevel top)
    {
        if (!TryGetNativeWindow(top, out var win)) return;
        try
        {
            var colorClass = objc_getClass("NSColor");
            if (colorClass != nint.Zero)
            {
                var clear = objc_msgSend_ptr(colorClass, sel_registerName("clearColor"));
                if (clear != nint.Zero)
                    objc_msgSend_obj(win, sel_registerName("setBackgroundColor:"), clear);
            }

            objc_msgSend_bool(win, sel_registerName("setOpaque:"), 0);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[mac] MakeTransparent 失败: {ex.Message}");
        }
    }

    /// <summary>浮到普通窗口之上（kCGFloatingWindowLevel，对应标题栏图钉）。</summary>
    public static void SetFloatingLevel(TopLevel top) => SetLevel(top, FloatingWindowLevel);

    /// <summary>
    /// 把窗口内容按圆角裁剪（对应 Windows 的 DWM 圆角）。
    /// <para>
    /// macOS 的窗口级毛玻璃是 NSVisualEffectView，它<b>铺满整个窗口矩形</b>：
    /// 自绘圆角收不住它，四角会露出方块的模糊边（用户反馈「四个角显示黑边」）。
    /// 把 contentView 的图层设成 cornerRadius + masksToBounds，
    /// 模糊层和 Avalonia 画的卡片一起被裁成圆角，形状就和 Windows 版一致了。
    /// </para>
    /// </summary>
    public static bool RoundContentCorners(TopLevel top, double radius)
    {
        if (!TryGetNativeWindow(top, out var win)) return false;
        try
        {
            var content = objc_msgSend_ptr(win, sel_registerName("contentView"));
            if (content == nint.Zero) return false;
            // 只读图层，不要为了拿 layer 去 setWantsLayer：contentView 一旦变成 layer-backed，
            // 里面那层 NSVisualEffectView 的 BehindWindow 底图就没了，磨砂会回落成一块实心黑。
            var layer = objc_msgSend_ptr(content, sel_registerName("layer"));
            if (layer == nint.Zero) return false;
            objc_msgSend_double(layer, sel_registerName("setCornerRadius:"), radius);
            objc_msgSend_bool(layer, sel_registerName("setMasksToBounds:"), 1);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[mac] RoundContentCorners 失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 给效果层自己的 CALayer 切圆角（形状与卡片一致）。
    /// <para>
    /// 父层 contentView 的 masksToBounds 不一定能裁到这个图层背衬的 NSVisualEffectView，
    /// 它自己不做圆角时就是一块方边，压在 20px 圆角的卡片下面会在四个角显形。
    /// </para>
    /// </summary>
    private static void RoundLayer(nint view, double radius)
    {
        try
        {
            objc_msgSend_bool(view, sel_registerName("setWantsLayer:"), 1);
            var layer = objc_msgSend_ptr(view, sel_registerName("layer"));
            if (layer == nint.Zero) return;
            objc_msgSend_double(layer, sel_registerName("setCornerRadius:"), radius);
            objc_msgSend_bool(layer, sel_registerName("setMasksToBounds:"), 1);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[mac] RoundLayer 失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 系统双击间隔（毫秒）：macOS 对应 <c>[NSEvent doubleClickInterval]</c>。
    /// Windows 版用 <c>GetDoubleClickTime()</c>，两端读的都是系统设置里的那一个值。
    /// </summary>
    public static int DoubleClickIntervalMs()
    {
        try
        {
            var evtClass = objc_getClass("NSEvent");
            if (evtClass == nint.Zero) return 0;
            var seconds = objc_msgSend_double_ret(evtClass, sel_registerName("doubleClickInterval"));
            if (seconds <= 0) return 0;
            return (int)Math.Round(seconds * 1000);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[mac] DoubleClickInterval 失败: {ex.Message}");
            return 0;
        }
    }

    /// <summary>自建效果层的类名（区别于 Avalonia 自己那两个 NSVisualEffectView）。</summary>
    private const string EffectViewClassName = "MiHomeHubEffectView";

    /// <summary>NSSize（两个 double，按值传参）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct NSSize
    {
        public double Width;
        public double Height;
    }

    /// <summary>参数为 NSSize 的 objc 消息（setFrameSize:）。</summary>
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_size(nint self, nint sel, NSSize size);

    /// <summary>返回 int 的 objc 消息（NSArray.count）。</summary>
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern int objc_msgSend_int(nint self, nint sel);

    /// <summary>参数为 int 的 objc 消息（NSArray.objectAtIndex:）。</summary>
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint objc_msgSend_ptr_int(nint self, nint sel, int index);

    // 注意：三个参数的 objc_msgSend（addSubview:positioned:relativeTo:）在本机 arm64 上
    // 经 .NET P/Invoke 调用会直接把进程打死（SIGKILL，纯 ObjC 里同一句没问题）。
    // 所以只用 1 个参数的 addSubview:，再用「把 Avalonia 的绘制视图重新 addSubview 一次」
    // 的方式把效果层挪到它下面。

    /// <summary>
    /// 给窗口装一层<b>真毛玻璃</b>（macOS 的 NSVisualEffectView）。
    /// <para>
    /// 为什么不用 Avalonia 的 <c>WindowTransparencyLevel.AcrylicBlur</c>：
    /// Avalonia 11.3.9 在 macOS 上确实会建 NSVisualEffectView，但它一直停在
    /// hidden=1 / state=FollowsWindowActiveState / material=Titlebar（本机探针实测），
    /// 也就是说那层模糊<b>根本没生效</b>，拿不到 Windows 版 DWM 亚克力的观感。
    /// 这里自己建一个 <c>NSVisualEffectView</c> 子类：BehindWindow 混合 + HUDWindow 材质 + Active 状态，
    /// 插在 contentView 的最底层（Avalonia 的绘制层画在它上面），
    /// 再靠 contentView 的圆角裁剪（见 <see cref="RoundContentCorners"/>）收成和 Windows 版一样的圆角。
    /// </para>
    /// </summary>
    /// <param name="top">目标窗口。</param>
    /// <param name="enabled">true=开毛玻璃；false=关（隐藏效果层，回到纯色半透）。</param>
    /// <param name="radius">圆角半径（点），与 Windows 版的 DWM 圆角一致（8）。</param>
    /// <param name="width">内容宽度（点）。</param>
    /// <param name="height">内容高度（点）。</param>
    /// <returns>效果层是否就绪。</returns>
    public static bool SetDesktopBlur(TopLevel top, bool enabled, double radius, double width, double height)
    {
        if (!TryGetNativeWindow(top, out var win)) return false;
        try
        {
            var content = objc_msgSend_ptr(win, sel_registerName("contentView"));
            if (content == nint.Zero) return false;

            var view = TrackedEffectView(win, content);
            if (!enabled)
            {
                if (view != nint.Zero) objc_msgSend_bool(view, sel_registerName("setHidden:"), 1);
                RoundContentCorners(top, radius);
                return false;
            }

            // 刚建窗 / SizeToContent 还没量出高度时，ClientSize 可能为 0、Height 还是 NaN。
            // 把 NaN / 0 / 负数交给 -[NSView setFrameSize:] 会进 AppKit 几何校验并在 macOS 26/27 上
            // 抛异常拖死主线程；尺寸没就绪就先藏起效果层，等布局出真实尺寸后再重贴。
            if (!double.IsFinite(width) || !double.IsFinite(height) || width < 1 || height < 1)
            {
                if (view != nint.Zero) objc_msgSend_bool(view, sel_registerName("setHidden:"), 1);
                return false;
            }

            if (view == nint.Zero)
            {
                view = CreateEffectView();
                if (view == nint.Zero) return false;
            }

            // 每次重贴都把层序摆正一遍，而不是只在「第一次建层」时排一次。
            // Avalonia 会为了透明度/主题重排 contentView 的子视图：磨砂层可能被埋到绘制视图下面，
            // 也可能被整层摘掉。它不会通知我们，窗口自己也没有别的事件能发现 ——
            // 结果就是那几块卡「回到没有磨砂」的样子，直到下一次改外观才碰巧恢复。
            // addSubview: 对已有子视图等价于「移到最上层」，所以顺序固定为：先效果层，再把绘制视图垫回顶上。
            objc_msgSend_obj(content, sel_registerName("addSubview:"), view);
            var renderView = FindRenderView(content);
            if (renderView == nint.Zero)
            {
                // 绘制视图还没建好：先藏起来，别让它盖在卡面上把点击全吃掉；
                // 不摘层 —— 下一次重贴还能接着用，摘掉就得多建一层。
                objc_msgSend_bool(view, sel_registerName("setHidden:"), 1);
                return false;
            }

            objc_msgSend_obj(content, sel_registerName("addSubview:"), renderView);
            // 认领：把这一层挂到窗口上，后面重排/重贴都按窗口找回同一个实例，不再靠类名撞运气。
            objc_setAssociatedObject(win, EffectViewKey, view, AssociationRetain);

            objc_msgSend_long(view, sel_registerName("setBlendingMode:"), 0);   // BehindWindow
            // NSVisualEffectMaterial 的原始值：11 是 Sheet，HUDWindow 是 13。
            // 之前写成 11（注释还标着 HUDWindow），卡片实际用的是浅色「表单纸」材质，磨砂偏差明显。
            objc_msgSend_long(view, sel_registerName("setMaterial:"), 13);      // HUDWindow
            objc_msgSend_long(view, sel_registerName("setState:"), 1);          // Active（窗口不激活也要有磨砂）
            objc_msgSend_size(view, sel_registerName("setFrameSize:"), new NSSize { Width = width, Height = height });
            objc_msgSend_long(view, sel_registerName("setAutoresizingMask:"), 2 | 16); // 宽高自适应
            objc_msgSend_bool(view, sel_registerName("setHidden:"), 0);

            // 效果层自己也要切圆角。只靠 contentView 的 masksToBounds 收不住它：
            // NSVisualEffectView 是独立图层背衬的视图，父层的圆角掩码不一定跟着它走，
            // 效果层于是露出一块方形边角。卡片是 20px 圆角、它却是方的，四个角就像卡片里
            // 又套了一圈细框（关掉磨砂回落成实心背景时最扎眼）。这里让它和卡面同一条弧。
            RoundLayer(view, radius);

            RoundContentCorners(top, radius);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[mac] SetDesktopBlur 失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 取这一块窗口自己的磨砂层：优先取关联在 NSWindow 上的那一枚 —— 子视图重排不会影响关联；
    /// 关联层被摘掉或换了父视图时，再按类名兜底找一次（兼容同一次运行里先前装下的层）。
    /// </summary>
    private static nint TrackedEffectView(nint win, nint content)
    {
        try
        {
            var view = objc_getAssociatedObject(win, EffectViewKey);
            if (view != nint.Zero)
            {
                if (objc_msgSend_ptr(view, sel_registerName("superview")) == content) return view;
                // 已经被摘出 contentView（比如整块 contentView 换了）：关联作废，重新建
                objc_setAssociatedObject(win, EffectViewKey, nint.Zero, AssociationRetain);
            }

            var existing = FindEffectView(content);
            if (existing != nint.Zero) objc_setAssociatedObject(win, EffectViewKey, existing, AssociationRetain);
            return existing;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[mac] TrackedEffectView 失败: {ex.Message}");
            return nint.Zero;
        }
    }

    /// <summary>
    /// 磨砂层是否仍在正确的位置上：还挂着、没被隐藏、且排在 Avalonia 绘制视图下面。
    /// 只读检查，给窗口的低频巡检用 —— 层序被改动没有任何通知，只能主动问一次。
    /// </summary>
    public static bool IsDesktopBlurPinned(TopLevel top)
    {
        if (!TryGetNativeWindow(top, out var win)) return false;
        try
        {
            var content = objc_msgSend_ptr(win, sel_registerName("contentView"));
            if (content == nint.Zero) return false;

            var view = objc_getAssociatedObject(win, EffectViewKey);
            if (view == nint.Zero) return false;
            if (objc_msgSend_ptr(view, sel_registerName("superview")) != content) return false;
            if (objc_msgSend_bool0(view, sel_registerName("isHidden")) != 0) return false;

            var subs = objc_msgSend_ptr(content, sel_registerName("subviews"));
            if (subs == nint.Zero) return false;
            var count = objc_msgSend_int(subs, sel_registerName("count"));
            var effectIndex = -1;
            var renderIndex = -1;
            for (var i = 0; i < count; i++)
            {
                var item = objc_msgSend_ptr_int(subs, sel_registerName("objectAtIndex:"), i);
                if (item == nint.Zero) continue;
                if (item == view) { effectIndex = i; continue; }
                var name = Marshal.PtrToStringAnsi(object_getClassName(object_getClass(item))) ?? string.Empty;
                if (name.Contains("Avn", StringComparison.Ordinal)) renderIndex = i;
            }

            return effectIndex >= 0 && renderIndex > effectIndex;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[mac] IsDesktopBlurPinned 失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 调试用：把窗口的「透不透」状态拼成一行 —— 毛玻璃不出效果时先看这行，
    /// 能立刻分清是窗口本身不透明（背景没清掉）、还是效果层没装上/被藏了。
    /// </summary>
    public static string DescribeWindow(TopLevel top)
    {
        if (!TryGetNativeWindow(top, out var win)) return "no-window";
        try
        {
            var opaque = objc_msgSend_bool0(win, sel_registerName("isOpaque"));
            var winAlpha = objc_msgSend_double_ret(win, sel_registerName("alphaValue"));
            var bg = objc_msgSend_ptr(win, sel_registerName("backgroundColor"));
            var bgAlpha = bg == nint.Zero ? -1 : objc_msgSend_double_ret(bg, sel_registerName("alphaComponent"));
            var content = objc_msgSend_ptr(win, sel_registerName("contentView"));
            var effect = objc_getAssociatedObject(win, EffectViewKey);
            var effectHidden = effect == nint.Zero ? -1 : (objc_msgSend_bool0(effect, sel_registerName("isHidden")) != 0 ? 1 : 0);
            var subs = content == nint.Zero ? -1 : objc_msgSend_int(objc_msgSend_ptr(content, sel_registerName("subviews")), sel_registerName("count"));
            return $"level={objc_msgSend_long_ret(win, sel_registerName("level"))} opaque={opaque} winAlpha={winAlpha:0.###} " +
                   $"bgAlpha={bgAlpha:0.###} effectHidden={effectHidden} subviews={subs}";
        }
        catch (Exception ex)
        {
            return "describe-failed:" + ex.Message;
        }
    }

    /// <summary>找 Avalonia 自己的绘制视图（类名带 Avn），用来把它挪回最上层。</summary>
    private static nint FindRenderView(nint content)
    {
        try
        {
            var subs = objc_msgSend_ptr(content, sel_registerName("subviews"));
            if (subs == nint.Zero) return nint.Zero;
            var count = objc_msgSend_int(subs, sel_registerName("count"));
            for (var i = count - 1; i >= 0; i--)
            {
                var item = objc_msgSend_ptr_int(subs, sel_registerName("objectAtIndex:"), i);
                if (item == nint.Zero) continue;
                var name = Marshal.PtrToStringAnsi(object_getClassName(object_getClass(item))) ?? string.Empty;
                if (name.Contains("Avn", StringComparison.Ordinal))
                    return item;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[mac] FindRenderView 失败: {ex.Message}");
        }

        return nint.Zero;
    }

    /// <summary>在 contentView 的子视图里找我们自建的效果层。</summary>
    private static nint FindEffectView(nint content)
    {
        try
        {
            var subs = objc_msgSend_ptr(content, sel_registerName("subviews"));
            if (subs == nint.Zero) return nint.Zero;
            var count = objc_msgSend_int(subs, sel_registerName("count"));
            for (var i = 0; i < count; i++)
            {
                var item = objc_msgSend_ptr_int(subs, sel_registerName("objectAtIndex:"), i);
                if (item == nint.Zero) continue;
                var name = Marshal.PtrToStringAnsi(object_getClassName(object_getClass(item)));
                if (string.Equals(name, EffectViewClassName, StringComparison.Ordinal))
                    return item;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[mac] FindEffectView 失败: {ex.Message}");
        }

        return nint.Zero;
    }

    /// <summary>建一个 NSVisualEffectView 子类实例（BehindWindow + HUDWindow + Active）。</summary>
    private static nint CreateEffectView()
    {
        var superClass = objc_getClass("NSVisualEffectView");
        if (superClass == nint.Zero) return nint.Zero;

        var cls = objc_getClass(EffectViewClassName);
        if (cls == nint.Zero)
        {
            cls = objc_allocateClassPair(superClass, EffectViewClassName, nint.Zero);
            if (cls == nint.Zero) cls = objc_getClass(EffectViewClassName);
            else objc_registerClassPair(cls);
        }

        if (cls == nint.Zero) return nint.Zero;
        var alloc = objc_msgSend_ptr(cls, sel_registerName("alloc"));
        if (alloc == nint.Zero) return nint.Zero;
        return objc_msgSend_ptr(alloc, sel_registerName("init"));
    }

    /// <summary>
    /// 让窗口点击时<b>不激活本 App</b>（对应 Windows 的 WS_EX_NOACTIVATE）。
    /// <para>
    /// NSWindowStyleMaskNonactivatingPanel 对普通 NSWindow 无效：AppKit 直接把这一位丢掉
    /// （本机实测 styleMask 加 1&lt;&lt;7 后读回原值）。
    /// 真正管用的是「这个窗口不能成为 key window」。这里不再用 object_setClass 换 isa（macOS 26/27 上
    /// AppKit 会按窗口原类挂 KVO，换类后关窗移除 <c>_windowLayerContext</c> 观察者时抛 NSRangeException → SIGABRT），
    /// 改为在窗口类上一次性替换 canBecomeKeyWindow / canBecomeMainWindow 的 IMP：
    /// 带 <see cref="NonActivateKey"/> 标记的窗口返回 NO，其余透传原实现，isa 不动、KVO 不受影响。
    /// 影响面只限被标记的窗口实例：主窗口照旧能正常接收键盘输入。
    /// </para>
    /// </summary>
    public static bool MakeNonActivating(TopLevel top)
    {
        if (!TryGetNativeWindow(top, out var win)) return false;
        try
        {
            var cls = object_getClass(win);
            if (cls == nint.Zero) return false;
            if (!EnsureNoActivatePatch(cls)) return false;

            // 关联值用 NSNumber 类对象（进程级常驻、永非零），策略 ASSIGN 不持有不释放：
            // 回调只在窗口存活期间读它，窗口 dealloc 后不再有人读，类对象指针始终有效。
            var marker = objc_getClass("NSNumber");
            if (marker == nint.Zero) return false;
            objc_setAssociatedObject(win, NonActivateKey, marker, AssociationAssign);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[mac] MakeNonActivating 失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 在窗口类上一次性替换 canBecomeKeyWindow / canBecomeMainWindow 的实现。
    /// 必须打在实际定义这两个方法的最底窗类（AvnWindow）上：它自己 override 了这两个方法，
    /// 打在 NSWindow 基类会被它挡住。原 IMP 按「定义该方法的类」记表，回调沿 self 的继承链向上找。
    /// </summary>
    private static bool EnsureNoActivatePatch(nint cls)
    {
        lock (_noActivatePatchLock)
        {
            var ok = true;
            unsafe
            {
                ok &= PatchMethod(cls, "canBecomeKeyWindow", _origCanBecomeKey,
                    (nint)(delegate* unmanaged[Cdecl]<nint, nint, byte>)&NoActivateKeyImp);
                ok &= PatchMethod(cls, "canBecomeMainWindow", _origCanBecomeMain,
                    (nint)(delegate* unmanaged[Cdecl]<nint, nint, byte>)&NoActivateMainImp);
            }
            return ok;
        }
    }

    private static unsafe bool PatchMethod(nint cls, string selector, Dictionary<nint, nint> originals, nint callback)
    {
        var sel = sel_registerName(selector);
        var method = class_getInstanceMethod(cls, sel);
        if (method == nint.Zero) return false;

        var owner = FindDefiningClass(cls, sel, method);
        if (owner == nint.Zero) return false;
        if (originals.ContainsKey(owner)) return true;   // 这个类的这个方法已经换过

        var original = method_setImplementation(method, callback);
        if (original == nint.Zero) return false;
        originals[owner] = original;
        DesktopLog.Write($"[mac] no-activate patch installed: {selector} on {Marshal.PtrToStringAnsi(object_getClassName(owner))}");
        return true;
    }

    /// <summary>找定义了这个方法的那个类（class_getInstanceMethod 对继承来的方法会返回父类的同一个 Method）。</summary>
    private static nint FindDefiningClass(nint cls, nint sel, nint method)
    {
        for (var c = cls; c != nint.Zero; c = class_getSuperclass(c))
        {
            var super = class_getSuperclass(c);
            var superMethod = super != nint.Zero ? class_getInstanceMethod(super, sel) : nint.Zero;
            if (class_getInstanceMethod(c, sel) != superMethod) return c;
        }
        return nint.Zero;
    }

    /// <summary>按实例的类（含 AppKit 动态 KVO 子类）向上找原 IMP。</summary>
    private static nint FindOriginalImp(nint self, Dictionary<nint, nint> originals)
    {
        for (var c = object_getClass(self); c != nint.Zero; c = class_getSuperclass(c))
            if (originals.TryGetValue(c, out var imp)) return imp;
        return nint.Zero;
    }

    /// <summary>canBecomeKeyWindow 的替换实现：带标记的窗口返回 NO，其余透传原 IMP。</summary>
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static byte NoActivateKeyImp(nint self, nint cmd)
    {
        if (objc_getAssociatedObject(self, NonActivateKey) != nint.Zero) return 0;
        var original = FindOriginalImp(self, _origCanBecomeKey);
        if (original == nint.Zero) return 1;   // 找不到原实现时放行，宁可抢焦点也别让普通窗口变残废
        unsafe { return ((delegate* unmanaged[Cdecl]<nint, nint, byte>)original)(self, cmd); }
    }

    /// <summary>canBecomeMainWindow 的替换实现：带标记的窗口返回 NO，其余透传原 IMP。</summary>
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static byte NoActivateMainImp(nint self, nint cmd)
    {
        if (objc_getAssociatedObject(self, NonActivateKey) != nint.Zero) return 0;
        var original = FindOriginalImp(self, _origCanBecomeMain);
        if (original == nint.Zero) return 1;
        unsafe { return ((delegate* unmanaged[Cdecl]<nint, nint, byte>)original)(self, cmd); }
    }

    private static readonly object _noActivatePatchLock = new();

    /// <summary>每个被替换的方法（按定义它的类）对应的原 IMP。只在主线程读写。</summary>
    private static readonly Dictionary<nint, nint> _origCanBecomeKey = new();
    private static readonly Dictionary<nint, nint> _origCanBecomeMain = new();

    /// <summary>把窗口抬到指定层级并置前（<c>orderFrontRegardless</c>，不受 App 是否激活影响）。</summary>
    public static void RaiseToLevel(TopLevel top, long level)
    {
        SetLevel(top, level);
        if (!TryGetNativeWindow(top, out var win)) return;
        try
        {
            objc_msgSend_void(win, sel_registerName("orderFrontRegardless"));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[mac] orderFrontRegardless 失败: {ex.Message}");
        }
    }

    /// <summary>设置窗口行为：跟随所有桌面空间、不参与 Cmd+Tab。</summary>
    public static void SetCollectionBehavior(TopLevel top)
    {
        if (!TryGetNativeWindow(top, out var win)) return;
        try
        {
            objc_msgSend_long(win, sel_registerName("setCollectionBehavior:"), DesktopCollectionBehavior);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[mac] setCollectionBehavior 失败: {ex.Message}");
        }
    }

    /// <summary>窗口是否忽略鼠标点击（true = 鼠标穿透，false = 正常接收）。</summary>
    public static void SetIgnoresMouseEvents(TopLevel top, bool ignore)
    {
        if (!TryGetNativeWindow(top, out var win)) return;
        try
        {
            objc_msgSend_bool(win, sel_registerName("setIgnoresMouseEvents:"), ignore ? (byte)1 : (byte)0);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[mac] setIgnoresMouseEvents 失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 原生最小化（收进 Dock）：<c>miniaturize:</c>。
    /// </summary>
    public static void Miniaturize(TopLevel top)
    {
        if (!TryGetNativeWindow(top, out var win)) return;
        try
        {
            objc_msgSend_void(win, sel_registerName("miniaturize:"));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[mac] miniaturize 失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 原生还原（从 Dock 展开）：<c>deminiaturize:</c>。
    /// <para>
    /// 为什么不能只靠 Avalonia 的 <c>WindowState = Normal</c>：窗口隐藏时
    /// （托盘启动、点红点收起）后端不会把状态推给 NSWindow，用户点 Dock 图标时
    /// 系统把 NSWindow 展开，Avalonia 那边却还记着 Minimized，
    /// 于是「点了没反应 / 展开成空白」。这里直接对 NSWindow 发原生消息把两边对齐。
    /// </para>
    /// </summary>
    public static void Deminiaturize(TopLevel top)
    {
        if (!TryGetNativeWindow(top, out var win)) return;
        try
        {
            objc_msgSend_void(win, sel_registerName("deminiaturize:"));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[mac] deminiaturize 失败: {ex.Message}");
        }
    }

    /// <summary>NSWindow 是否处于最小化（收在 Dock 里）。取不到窗口指针时返回 false。</summary>
    public static bool IsMiniaturized(TopLevel top)
    {
        if (!TryGetNativeWindow(top, out var win)) return false;
        try
        {
            return objc_msgSend_bool0(win, sel_registerName("isMiniaturized")) != 0;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[mac] isMiniaturized 失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 把主窗口真正放回屏幕：<c>unhide → deminiaturize → makeKeyAndOrderFront → 激活应用</c>，
    /// 并在返回前核实一次原生状态。
    /// <para>
    /// 只发 <c>deminiaturize:</c> 不够：窗口被最小化、应用被切走、空间还在切换的那一瞬间，
    /// AppKit 会把这条消息吞掉（没有报错，也没有通知），Avalonia 那边却以为已经还原了，
    /// 于是用户点托盘「显示主界面」或再点一次图标，什么都不发生。
    /// 这里把「显示 + 置顶 + 激活」一整套补齐，调用方再用 <see cref="IsMiniaturized"/> 复核。
    /// </para>
    /// </summary>
    public static bool RestoreMainWindow(TopLevel top)
    {
        if (!TryGetNativeWindow(top, out var win)) return false;
        try
        {
            var app = objc_msgSend_ptr(objc_getClass("NSApplication"), sel_registerName("sharedApplication"));
            if (app != nint.Zero) objc_msgSend_void(app, sel_registerName("unhide:"));

            var miniaturized = objc_msgSend_bool0(win, sel_registerName("isMiniaturized")) != 0;
            if (miniaturized) objc_msgSend_void(win, sel_registerName("deminiaturize:"));
            // makeKeyAndOrderFront: 自己也会把最小化的窗放出来，是 deminiaturize 被吞时的第二道保险
            objc_msgSend_void(win, sel_registerName("makeKeyAndOrderFront:"));
            if (app != nint.Zero) objc_msgSend_void_bool(app, sel_registerName("activateIgnoringOtherApps:"), 1);

            var stillMiniaturized = objc_msgSend_bool0(win, sel_registerName("isMiniaturized")) != 0;
            var visible = objc_msgSend_bool0(win, sel_registerName("isVisible")) != 0;
            DesktopLog.Write($"[mac] restore miniaturized={miniaturized}→{stillMiniaturized} visible={visible}");
            return !stillMiniaturized && visible;
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"[mac] restore 失败: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    // ───────────────────────── 点 Dock 图标（AppKit reopen）─────────────────────────

    /// <summary>主窗口指针。原生回调里不能碰托管对象，只记指针。</summary>
    private static nint _trackedMainWindow;

    /// <summary>收到过多少次 reopen（原生回调里加，UI 线程取走清零）。</summary>
    private static int _reopenRequests;

    /// <summary>已经挂上去的 delegate 子类（避免重复包装）。</summary>
    private static nint _reopenDelegateClass;

    /// <summary>登记主窗口，供原生 reopen 回调直接还原。</summary>
    public static void TrackMainWindow(TopLevel top)
    {
        if (TryGetNativeWindow(top, out var win)) _trackedMainWindow = win;
    }

    /// <summary>取走「用户点了 Dock 图标」的次数。</summary>
    public static int ConsumeReopenRequests() => Interlocked.Exchange(ref _reopenRequests, 0);

    /// <summary>
    /// 接管 AppKit 的 <c>applicationShouldHandleReopen:hasVisibleWindows:</c>。
    /// <para>
    /// 两个问题都出在它身上：
    /// <list type="number">
    /// <item>桌面分区卡片本身就是一直可见的 NSWindow，AppKit 判 <c>hasVisibleWindows=YES</c> 时
    ///       Avalonia 不一定会把 reopen 抛上来 —— 表现就是「窗口收进 Dock 后点 Dock 图标没反应」。</item>
    /// <item>默认实现返回 YES 后，AppKit 会按「重新打开这个 app」处理。开发直跑时进程没有 .app 包，
    ///       LaunchServices 里这个 app 的 bundle 路径就是那个裸可执行文件，于是它被当成「文件」打开，
    ///       弹出一个访达窗口停在 <c>bin/Debug/net10.0</c> —— 用户看到的就是「点了图标跳到文件目录」。</item>
    /// </list>
    /// 这里统一改成：原生先把主窗口放出来，再返回 NO（我们处理完了，别让系统再 open 一次）。
    /// </para>
    /// </summary>
    public static void InstallReopenHandler()
    {
        try
        {
            var app = objc_msgSend_ptr(objc_getClass("NSApplication"), sel_registerName("sharedApplication"));
            if (app == nint.Zero) return;
            var del = objc_msgSend_ptr(app, sel_registerName("delegate"));
            if (del == nint.Zero) return;

            var current = object_getClass(del);
            var sel = sel_registerName("applicationShouldHandleReopen:hasVisibleWindows:");
            if (_reopenDelegateClass != nint.Zero && current == _reopenDelegateClass) return;

            var subclass = objc_allocateClassPair(current, "MiHomeHubAppDelegate", nint.Zero);
            if (subclass == nint.Zero)
            {
                // 同名类已经存在（delegate 被换回原类后重装）：直接复用
                subclass = objc_getClass("MiHomeHubAppDelegate");
                if (subclass == nint.Zero) return;
            }
            else
            {
                // 类型编码从原方法原样抄：BOOL 在不同架构上是 'B' 或 'c'，写死会让 ABI 对不上
                var types = "B@:@B";
                var existing = class_getInstanceMethod(current, sel);
                if (existing != nint.Zero && method_getTypeEncoding(existing) is var encoding && encoding != nint.Zero)
                {
                    var text = Marshal.PtrToStringAnsi(encoding);
                    if (!string.IsNullOrEmpty(text)) types = text!;
                }

                unsafe
                {
                    delegate* unmanaged[Cdecl]<nint, nint, nint, byte, byte> callback = &OnApplicationShouldHandleReopen;
                    class_addMethod(subclass, sel, (nint)callback, types);
                }
                objc_registerClassPair(subclass);
            }

            object_setClass(del, subclass);
            _reopenDelegateClass = subclass;
            DesktopLog.Write("[mac] reopen handler installed");
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"[mac] 安装 reopen handler 失败: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// AppKit 的 reopen 回调（主线程）。只做原生层面的还原，托管状态留给 UI 线程巡检对齐 ——
    /// 这里抛出的任何异常都会直接穿过 AppKit 的栈，必须自己吞掉。
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static byte OnApplicationShouldHandleReopen(nint self, nint cmd, nint sender, byte hasVisibleWindows)
    {
        try
        {
            Interlocked.Increment(ref _reopenRequests);
            var app = objc_msgSend_ptr(objc_getClass("NSApplication"), sel_registerName("sharedApplication"));
            // 应用被 Hide（⌘H / 红点收起后系统隐藏）时，先取消隐藏，否则窗口放出来也看不见
            if (app != nint.Zero) objc_msgSend_void(app, sel_registerName("unhide:"));

            var win = Volatile.Read(ref _trackedMainWindow);
            if (win != nint.Zero)
            {
                if (objc_msgSend_bool0(win, sel_registerName("isMiniaturized")) != 0)
                    objc_msgSend_void(win, sel_registerName("deminiaturize:"));
                objc_msgSend_void(win, sel_registerName("makeKeyAndOrderFront:"));
            }

            if (app != nint.Zero) objc_msgSend_void_bool(app, sel_registerName("activateIgnoringOtherApps:"), 1);
        }
        catch
        {
            // 原生回调里绝不把异常抛回 AppKit
        }

        return 0; // NO：已经自己处理，别让 AppKit 再去 LaunchServices 里「打开」一次
    }

    /// <summary>
    /// 强制窗口重绘一次：改完 level / collectionBehavior 后系统不一定立刻重新合成，
    /// 这里显式 displayIfNeeded 一次，等价于 Windows 侧的 ForcePresent。
    /// </summary>
    public static void Redraw(TopLevel top)
    {
        if (!TryGetNativeWindow(top, out var win)) return;
        try
        {
            objc_msgSend_void(win, sel_registerName("displayIfNeeded"));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[mac] displayIfNeeded 失败: {ex.Message}");
        }
    }

    /// <summary>NSView → 它的 NSWindow（objc 消息 <c>window</c>）。</summary>
    private static nint WindowFromView(nint view)
    {
        if (view == nint.Zero) return nint.Zero;
        try
        {
            return objc_msgSend_ptr(view, sel_registerName("window"));
        }
        catch
        {
            return nint.Zero;
        }
    }
}
