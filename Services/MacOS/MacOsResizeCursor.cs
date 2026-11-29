// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using MiHomeHub.Widgets;

namespace MiHomeHub.Services.MacOS;

/// <summary>
/// macOS 的八向缩放光标。
///
/// 为什么不能直接用 Avalonia 的 <c>StandardCursorType</c>：
/// Avalonia 的 macOS 原生层（libAvaloniaNative 的 CursorFactory）只认横向
/// <c>resizeLeftRightCursor</code> 与纵向 <c>resizeUpDownCursor</code>，
/// <c>TopLeftCorner</c> / <c>TopRightCorner</c> 这类斜向没有对应系统光标，回退出来就是十字（加号）。
/// 这里直接问 AppKit 的 <c>NSCursor</c>：横、纵用公开的，斜向用 AppKit 自带的私有选择器
/// <c>_windowResizeNorthWestSouthEastCursor</code> / <c>_windowResizeNorthEastSouthWestCursor</code>
/// （就是系统窗口四角的那枚斜向双箭头，和 Windows 的观感一致）。
/// 取不到时逐级回落，最后用箭头，绝不把十字光标露出来。
/// </summary>
internal static class MacOsResizeCursor
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";

    [DllImport(ObjC, EntryPoint = "objc_getClass")]
    private static extern nint objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC, EntryPoint = "sel_registerName")]
    private static extern nint sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint objc_msgSend(nint self, nint sel);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool objc_msgSend_bool(nint self, nint sel, nint arg);

    private static readonly Dictionary<WidgetResizeZone, nint> Cache = new();

    /// <summary>按热区切换指针形状；<see cref="WidgetResizeZone.None"/> 恢复箭头。</summary>
    public static void Apply(WidgetResizeZone zone)
    {
        if (!OperatingSystem.IsMacOS()) return;
        try
        {
            var cursor = Resolve(zone);
            if (cursor == 0) return;
            objc_msgSend(cursor, sel_registerName("set"));
        }
        catch
        {
            // 光标只是提示：原生调用出任何问题都不该带崩交互
        }
    }

    private static nint Resolve(WidgetResizeZone zone)
    {
        if (Cache.TryGetValue(zone, out var cached)) return cached;

        nint cursor = 0;
        var cls = objc_getClass("NSCursor");
        if (cls != 0)
        {
            foreach (var selector in Selectors(zone))
            {
                var sel = sel_registerName(selector);
                if (sel == 0 || !Responds(cls, sel)) continue;
                cursor = objc_msgSend(cls, sel);
                if (cursor != 0) break;
            }
        }

        Cache[zone] = cursor;
        return cursor;
    }

    private static bool Responds(nint cls, nint sel)
    {
        try
        {
            return objc_msgSend_bool(cls, sel_registerName("respondsToSelector:"), sel);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>每个热区的候选选择器：先精确的，再逐级回落到一定能用的那个。</summary>
    private static IEnumerable<string> Selectors(WidgetResizeZone zone)
    {
        switch (zone)
        {
            case WidgetResizeZone.Left:
            case WidgetResizeZone.Right:
                yield return "resizeLeftRightCursor";
                break;
            case WidgetResizeZone.Top:
            case WidgetResizeZone.Bottom:
                yield return "resizeUpDownCursor";
                break;
            case WidgetResizeZone.TopLeft:
            case WidgetResizeZone.BottomRight:
                // 左上-右下这条对角线
                yield return "_windowResizeNorthWestSouthEastCursor";
                break;
            case WidgetResizeZone.TopRight:
            case WidgetResizeZone.BottomLeft:
                // 右上-左下这条对角线
                yield return "_windowResizeNorthEastSouthWestCursor";
                break;
            default:
                break;
        }

        yield return "arrowCursor";
    }
}
