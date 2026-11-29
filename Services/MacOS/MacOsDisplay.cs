// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using MiHomeHub.Services;

namespace MiHomeHub.Services.MacOS;

/// <summary>
/// macOS 显示器枚举（CoreGraphics）。
/// 对应 Windows 侧的 EnumDisplayMonitors：拿边界、是否主屏、缩放，
/// 给 MonitorLayout 算「家屏签名」和落位用。
/// </summary>
internal static class MacOsDisplay
{
    /// <summary>一次最多枚举多少块屏（实际能接的屏远少于这个数）。</summary>
    private const uint MaxDisplays = 32;

    /// <summary>上次记下的枚举结果，用来判断「屏配置变了」才写日志（All() 调用很频繁）。</summary>
    private static string _lastLayout = "";

    /// <summary>当前接在系统上的显示器；枚举不到时返回空表，调用方按「没有屏信息」处理。</summary>
    public static List<MonitorInfo> All()
    {
        var list = new List<MonitorInfo>();
        if (!OperatingSystem.IsMacOS()) return list;
        try
        {
            var displays = new uint[MaxDisplays];

            // 在线列表（所有连着的屏，含当前没窗口的副屏）优先；
            // 活动列表只给「有窗口或主屏」的屏，多屏机器上常只剩主屏 → 落位会算错。
            uint count;
            var rc = CGGetOnlineDisplayList(MaxDisplays, displays, out count);
            if (rc != 0 || count == 0)
            {
                displays = new uint[MaxDisplays];
                rc = CGGetActiveDisplayList(MaxDisplays, displays, out count);
                if (rc == 0 && count > 0)
                    DesktopLog.Write($"[display] online list unavailable, fell back to active count={count}");
            }

            // 还是一块都没有（进程刚起、还没接上窗口服务器）→ 至少把主屏带上。
            if (count == 0)
            {
                var main = CGMainDisplayID();
                if (main != 0)
                {
                    displays[0] = main;
                    count = 1;
                    DesktopLog.Write("[display] fallback to CGMainDisplayID");
                }
            }

            for (var i = 0; i < count; i++)
            {
                var display = displays[i];
                try
                {
                    var bounds = CGDisplayBounds(display);
                    if (bounds.Width <= 0 || bounds.Height <= 0)
                    {
                        DesktopLog.Write($"[display] id={display} skipped, bounds=({bounds.X:0},{bounds.Y:0} {bounds.Width:0}x{bounds.Height:0})");
                        continue;
                    }

                    // 坐标单位：macOS 上一律用「逻辑点」，不是物理像素。
                    // Avalonia 的 macOS 后端（Screen.Bounds / WorkingArea / Window.Position）
                    // 全都是逻辑点，Screen.Scaling 恒为 1；MonitorLayout 的落位算式要跟它对齐，
                    // 否则 Retina 屏上卡片会差一个缩放倍数（实测：Position 设 1400 → 窗口落在 1400 点）。
                    // Windows 侧是物理像素，两边单位不同但各自内部自洽。
                    var rect = new PixelRect(
                        (int)Math.Round(bounds.X),
                        (int)Math.Round(bounds.Y),
                        Math.Max(1, (int)Math.Round(bounds.Width)),
                        Math.Max(1, (int)Math.Round(bounds.Height)));

                    list.Add(new MonitorInfo(
                        DeviceNameOf(display, i),
                        rect,
                        WorkAreaOf(rect),
                        CGDisplayIsMain(display),
                        1)); // 缩放：1 点 = 1 DIP，与 Avalonia 的 Screen.Scaling 一致
                }
                catch (Exception ex)
                {
                    DesktopLog.Write($"[display] id={display} failed: {ex.GetType().Name}: {ex.Message}");
                }
            }

            // 屏配置变了才写一次日志（All() 在拖动/落位时被反复调用）
            var layout = string.Join("; ", list.Select(m => $"{m.DeviceName}@{m.Bounds} work={m.WorkArea}"));
            if (layout != _lastLayout)
            {
                _lastLayout = layout;
                DesktopLog.Write($"[display] {list.Count} screen(s): {layout}");
            }
        }
        catch
        {
            // 互操作失败只影响这次的落位判断，窗口仍按保存的坐标显示
        }
        return list;
    }

    /// <summary>
    /// 显示器标识：用公开的单位号/厂商/型号/序列号拼一个稳定串（同一块屏插拔前后不变）。
    /// 注：CGDisplayCreateUUIDFromDisplayID 是私有符号，公开头文件里没有，运行时找不到入口点，
    /// 所以这里不用它，改用公开的 CGDisplayUnitNumber 等。
    /// </summary>
    private static string DeviceNameOf(uint display, int index)
    {
        try
        {
            var unit = CGDisplayUnitNumber(display);
            var serial = CGDisplaySerialNumber(display);
            var vendor = CGDisplayVendorNumber(display);
            var model = CGDisplayModelNumber(display);
            if (unit == 0 && serial == 0 && vendor == 0 && model == 0) return $"Display{index + 1}";
            return $"d{unit}-v{vendor}-m{model}-s{serial}";
        }
        catch
        {
            // 拿不到名字就用序号，不影响落位
        }
        return $"Display{index + 1}";
    }


    /// <summary>
    /// 工作区 = 显示器可见区域（去掉菜单栏、Dock、系统保留区）。
    /// CGDisplayBounds 是整屏；用 AppKit 的 NSScreen.visibleFrame 取真实可见区，
    /// 再按主屏高度把 AppKit 的左下原点坐标转成 CoreGraphics/Avalonia 的左上原点。
    /// 拿不到 NSScreen 时退回整屏，至少不会让窗口落到屏幕外。
    /// </summary>
    private static PixelRect WorkAreaOf(PixelRect bounds)
    {
        var full = new PixelRect(bounds.X, bounds.Y, Math.Max(1, bounds.Width), Math.Max(1, bounds.Height));

        try
        {
            EnsureAppKit();
            var screenClass = objc_getClass("NSScreen");
            if (screenClass == IntPtr.Zero) return full;

            var screens = Send(screenClass, sel_registerName("screens"));
            var main = Send(screenClass, sel_registerName("mainScreen"));
            if (screens == IntPtr.Zero || main == IntPtr.Zero) return full;

            var count = SendNUInt(screens, sel_registerName("count"));
            var mainFrame = RectOf(main, "frame");
            var mainTop = mainFrame.Y + mainFrame.Height;

            for (nuint i = 0; i < count; i++)
            {
                var screen = Send(screens, sel_registerName("objectAtIndex:"), (UIntPtr)i);
                if (screen == IntPtr.Zero) continue;
                var frame = RectOf(screen, "frame");

                // AppKit 的 frame 是左下原点；转成左上后应和 CGDisplayBounds 对齐
                var frameTop = mainTop - (frame.Y + frame.Height);
                if (Math.Abs(frame.X - bounds.X) > 1 || Math.Abs(frameTop - bounds.Y) > 1
                    || Math.Abs(frame.Width - bounds.Width) > 1 || Math.Abs(frame.Height - bounds.Height) > 1)
                    continue;

                var visible = RectOf(screen, "visibleFrame");
                var work = new PixelRect(
                    (int)Math.Round(visible.X),
                    (int)Math.Round(mainTop - (visible.Y + visible.Height)),
                    Math.Max(1, (int)Math.Round(visible.Width)),
                    Math.Max(1, (int)Math.Round(visible.Height)));

                // 只接受落在整屏范围内的结果，避免异常坐标把卡片推走
                var left = Math.Max(work.X, full.X);
                var top = Math.Max(work.Y, full.Y);
                var right = Math.Min(work.Right, full.Right);
                var bottom = Math.Min(work.Bottom, full.Bottom);
                if (right - left < 160 || bottom - top < 120) return full;
                return new PixelRect(left, top, right - left, bottom - top);
            }
        }
        catch
        {
            // AppKit 不可用（极老系统/非主线程）就退回整屏
        }
        return full;
    }

    private static CGRect RectOf(IntPtr obj, string selector)
    {
        var sel = sel_registerName(selector);
        // x86_64 的大结构返回值走 objc_msgSend_stret；arm64 直接走 objc_msgSend。
        if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
        {
            SendRectStret(out var rect, obj, sel);
            return rect;
        }
        return SendRect(obj, sel);
    }

    /// <summary>CoreGraphics 的矩形（4 个 double）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct CGRect
    {
        public double X;
        public double Y;
        public double Width;
        public double Height;
    }


    private const string ObjC = "/usr/lib/libobjc.A.dylib";

    [DllImport("/usr/lib/libdl.dylib", EntryPoint = "dlopen")]
    private static extern IntPtr dlopen(string path, int mode);

    private static bool _appKitLoaded;

    private static void EnsureAppKit()
    {
        if (_appKitLoaded) return;
        try { dlopen("/System/Library/Frameworks/AppKit.framework/AppKit", 2); }
        catch { }
        _appKitLoaded = true;
    }

    [DllImport(ObjC)]
    private static extern IntPtr objc_getClass(string name);

    [DllImport(ObjC)]
    private static extern IntPtr sel_registerName(string name);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr receiver, IntPtr selector, UIntPtr arg);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nuint SendNUInt(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend_stret")]
    private static extern void SendRectStret(out CGRect result, IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern CGRect SendRect(IntPtr receiver, IntPtr selector);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern int CGGetActiveDisplayList(uint maxDisplays, uint[] activeDisplays, out uint displayCount);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern int CGGetOnlineDisplayList(uint maxDisplays, uint[] activeDisplays, out uint displayCount);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern uint CGMainDisplayID();

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern CGRect CGDisplayBounds(uint display);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool CGDisplayIsMain(uint display);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern uint CGDisplayUnitNumber(uint display);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern uint CGDisplaySerialNumber(uint display);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern uint CGDisplayVendorNumber(uint display);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern uint CGDisplayModelNumber(uint display);

}
