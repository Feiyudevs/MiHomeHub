// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 内置解码库的落盘与加载：libde265（HEVC，LGPL）、OpenH264（H.264，BSD）
/// 与 libde265 的三个 MinGW 运行时随程序内嵌，首次用到时解到数据目录，
/// 按全路径加载，机器上不需要任何解码组件或外部 exe。
/// </summary>
internal static class CameraNative
{
    private static readonly string[] Files =
    {
        "libde265-0.dll",
        "libgcc_s_seh-1.dll",
        "libstdc++-6.dll",
        "libwinpthread-1.dll",
        "openh264.dll",
    };

    private const string Stamp = "libde265-1.0.15+openh264-2.4.1";

    private static bool _ready;

    /// <summary>
    /// 落盘要串行：监控大屏一开就是几路同时起，几个解码线程会同时进来解同一批 dll，
    /// File.Create 互相占用会直接判失败（表现就是要多点一次重试才开得起来）。
    /// 同一台机器上还可能同时开着别的 MiHomeHub 实例（共用一份数据目录），
    /// 所以除了进程内锁，再加一把本会话的命名互斥，跨进程也只让一个人写。
    /// </summary>
    private static readonly object Gate = new();
    private static readonly Mutex ExtractMutex = new(false, @"Local\Feiyu.MiHomeHub.CameraNative");

    public static string Dir => Path.Combine(AppPaths.Dir, "camera", "native");

    public static bool Ensure()
    {
        // macOS 上 HEVC / H.264 都交给系统 VideoToolbox，不需要随包的 dll，也没有要落盘的文件。
        if (OperatingSystem.IsMacOS()) return true;
        if (_ready) return true;
        lock (Gate)
        {
            if (_ready) return true;

            var ownsMutex = false;
            try
            {
                ownsMutex = ExtractMutex.WaitOne(TimeSpan.FromSeconds(10));
            }
            catch (AbandonedMutexException)
            {
                // 上一个进程写到一半退了：互斥已经归我们，接着重写一遍完整的
                ownsMutex = true;
            }
            if (!ownsMutex) return false;

            try
            {
                var dir = Dir;
                Directory.CreateDirectory(dir);
                var stampPath = Path.Combine(dir, "version.txt");
                var stampOk = File.Exists(stampPath) && File.ReadAllText(stampPath).Trim() == Stamp;

                foreach (var name in Files)
                {
                    var path = Path.Combine(dir, name);
                    if (stampOk && File.Exists(path) && new FileInfo(path).Length > 0) continue;

                    var assembly = typeof(CameraNative).Assembly;
                    using var stream = assembly.GetManifestResourceStream("MiHomeHub.camera.native." + name);
                    if (stream == null) continue; // 资源没打包进来时留给 DllImport 报错

                    // 先写临时文件再换过去：中途挂掉不会留下一份半截 dll 让下次误以为已经就绪
                    var temp = path + ".tmp";
                    using (var target = File.Create(temp)) stream.CopyTo(target);
                    File.Move(temp, path, overwrite: true);
                }

                File.WriteAllText(stampPath, Stamp);
                NativeLibrary.SetDllImportResolver(typeof(CameraNative).Assembly, Resolve);
                _ready = true;
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                ExtractMutex.ReleaseMutex();
            }
        }
    }

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!name.StartsWith("libde265", StringComparison.OrdinalIgnoreCase) &&
            !name.StartsWith("openh264", StringComparison.OrdinalIgnoreCase)) return IntPtr.Zero;
        var path = Path.Combine(Dir, name + ".dll");
        return File.Exists(path) ? NativeLibrary.Load(path) : IntPtr.Zero;
    }
}
