// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia.Platform;

namespace MiHomeHub.Services.MacOS;

/// <summary>
/// macOS 应用图标（Dock 图标）。
///
/// <para>
/// 打成 .app 时图标来自 Info.plist 的 CFBundleIconFile，系统自己就能显示；
/// 但开发时直接跑 <c>bin/Debug/net10.0/MiHomeHub</c>（或者 <c>dotnet run</c>），
/// 进程没有 bundle，Dock 里就是一个黑底的通用「exec」图标，看起来像图标没做。
/// 这里在启动时把同一份 PNG 塞给 <c>NSApplication.sharedApplication.applicationIconImage</c>，
/// 让「直接跑可执行文件」和「双击 .app」看到的图标一致。
/// </para>
///
/// <para>
/// 只走 ObjC 运行时（和 MacOsWindowInterop 同一套 P/Invoke），不引 NuGet、不写原生代码。
/// 失败只记一行日志，绝不影响启动。
/// </para>
/// </summary>
internal static class MacOsAppIcon
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";

    /// <summary>
    /// 图标源：按 macOS 规范留好边距的 1024 图（内容 824x824 居中）。
    /// 不能用 logo-256.png —— 那是满画布的 Windows 版图形，塞进 Dock 会比旁边的系统图标大一圈。
    /// </summary>
    private const string IconUri = "avares://MiHomeHub/Assets/logo-macos-1024.png";

    /// <summary>把应用图标设成 Dock 图标。必须在 Avalonia 初始化之后调用（NSApplication 那时才存在）。</summary>
    public static void Apply()
    {
        if (!OperatingSystem.IsMacOS()) return;

        try
        {
            var app = objc_msgSend_ptr(objc_getClass("NSApplication"), sel_registerName("sharedApplication"));
            if (app == 0) return;

            // NSImage 从字节直接建，不走临时文件：initWithContentsOfFile: 是懒加载，
            // 临时文件删早了图标就成了空白。
            byte[] png;
            using (var stream = AssetLoader.Open(new Uri(IconUri)))
            using (var buffer = new MemoryStream())
            {
                stream.CopyTo(buffer);
                png = buffer.ToArray();
            }

            var data = objc_msgSend_data(objc_getClass("NSData"), sel_registerName("dataWithBytes:length:"),
                png, (nuint)png.Length);
            if (data == 0) return;

            // alloc + initWithData: 是「持有一次」的对象，交给系统后自己释放这一份
            var image = objc_msgSend_ptr(objc_getClass("NSImage"), sel_registerName("alloc"));
            image = objc_msgSend_ptr_arg(image, sel_registerName("initWithData:"), data);
            if (image == 0) return;

            objc_msgSend_obj(app, sel_registerName("setApplicationIconImage:"), image);
            objc_msgSend_void(image, sel_registerName("release"));

            DesktopLog.Write("macOS dock icon applied");
        }
        catch (Exception ex)
        {
            // 图标只是观感，失败就用系统默认的，不打断启动
            DesktopLog.Write("macOS dock icon failed: " + ex.Message);
        }
    }

    [DllImport(ObjC, EntryPoint = "sel_registerName")]
    private static extern nint sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC, EntryPoint = "objc_getClass")]
    private static extern nint objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint objc_msgSend_ptr(nint self, nint sel);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint objc_msgSend_ptr_arg(nint self, nint sel, nint arg);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint objc_msgSend_data(nint self, nint sel,
        [In] byte[] bytes, nuint length);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_obj(nint self, nint sel, nint arg);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_void(nint self, nint sel);
}
