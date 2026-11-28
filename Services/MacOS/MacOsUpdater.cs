// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace MiHomeHub.Services.MacOS;

/// <summary>
/// macOS 端的更新安装：下载到的产物是 <c>.dmg</c>（不是 Windows 的 .exe 安装器），
/// 这里负责挂载镜像、把新的 MiHomeHub.app 换到当前运行位置，再重新拉起应用。
/// 没有就地替换的权限时（应用装在只读位置、或不是 .app 方式运行）退化为
/// 「打开镜像让用户手动拖拽」，不硬失败。
/// </summary>
internal static class MacOsUpdater
{
    /// <summary>从当前进程路径反推 .app 包目录；便携运行（bin/ 下的裸可执行文件）返回 false。</summary>
    public static bool TryGetRunningBundle(out string bundlePath)
    {
        bundlePath = string.Empty;
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return false;

            var macOsDir = Path.GetDirectoryName(exe);           // …/MiHomeHub.app/Contents/MacOS
            if (macOsDir is null) return false;
            var contents = Path.GetDirectoryName(macOsDir);      // …/MiHomeHub.app/Contents
            if (contents is null ||
                !string.Equals(Path.GetFileName(contents), "Contents", StringComparison.Ordinal))
                return false;
            var bundle = Path.GetDirectoryName(contents);         // …/MiHomeHub.app
            if (bundle is null || !bundle.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                return false;

            bundlePath = bundle;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>挂载 dmg 并把新版本换到当前位置；返回给用户看的一句话结果。</summary>
    public static string InstallFromDmg(string dmgPath)
    {
        if (!File.Exists(dmgPath))
            throw new FileNotFoundException("安装包不存在", dmgPath);

        var mount = MountDmg(dmgPath);
        if (mount is null)
        {
            OpenDmg(dmgPath);
            return "无法挂载磁盘映像，已打开镜像，请手动把 MiHomeHub 拖进「应用程序」";
        }

        try
        {
            var newApp = Directory.GetDirectories(mount, "*.app").FirstOrDefault();
            if (newApp is null)
            {
                OpenDmg(dmgPath);
                return "镜像里没有找到 .app，已打开镜像，请手动把 MiHomeHub 拖进「应用程序」";
            }

            if (!TryGetRunningBundle(out var bundle))
            {
                OpenDmg(dmgPath);
                return "当前不是 .app 方式运行，已打开镜像，请手动把 MiHomeHub 拖进「应用程序」";
            }

            var parent = Path.GetDirectoryName(bundle);
            if (parent is null || !IsWritable(parent))
            {
                OpenDmg(dmgPath);
                return "没有写入当前安装目录的权限，已打开镜像，请手动把 MiHomeHub 拖进「应用程序」";
            }

            // 正在运行的 app 不能就地覆盖（可执行文件被占用），先把旧的挪开再放新的。
            var backup = bundle + ".old-" + DateTime.Now.ToString("yyyyMMddHHmmss");
            if (!Run("/bin/mv", bundle, backup))
            {
                OpenDmg(dmgPath);
                return "替换旧版本失败，已打开镜像，请手动把 MiHomeHub 拖进「应用程序」";
            }

            if (!Run("/usr/bin/ditto", newApp, bundle))
            {
                // ditto 失败可能已经建出半个 bundle：必须先清掉，否则下面的 mv
                // 会把旧版本塞进这个残缺目录里（变成 bundle/MiHomeHub.app.old-*），
                // 用户看到的是一个坏掉的 app，回滚等于没做。
                Run("/bin/rm", "-rf", bundle);
                Run("/bin/mv", backup, bundle);   // 回滚到旧版本
                OpenDmg(dmgPath);
                return "写入新版本失败，已回滚到旧版本；镜像已打开，请手动安装";
            }

            ScheduleCleanup(backup);
            ScheduleRelaunch(bundle);
            return "正在替换为新版本并重新启动…";
        }
        finally
        {
            Detach(mount);
        }
    }

    // ─────────────────────────────── 内部实现 ───────────────────────────────

    /// <summary>
    /// 挂载到自己的临时目录，而不是让 hdiutil 自动挑 /Volumes：
    /// 自动挂载点通常带空格，从输出里反解路径并不可靠；固定 mountpoint 后路径就是已知值。
    /// 注意 hdiutil 的 <c>-mountrandom</c> 也必须带一个目录参数，原来的单参数写法会把 dmg 路径当成目录、直接失败。
    /// </summary>
    private static string? MountDmg(string dmgPath)
    {
        var mount = Path.Combine(Path.GetTempPath(), "MiHomeHub-dmg-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(mount);
        }
        catch
        {
            return null;
        }

        if (!Run("/usr/bin/hdiutil", "attach", "-nobrowse", "-readonly", "-mountpoint", mount, dmgPath))
        {
            TryDeleteDirectory(mount);
            return null;
        }

        return mount;
    }

    private static void Detach(string mount)
    {
        // 正常卸载；失败（比如镜像里的 app 还被占用）再用 -force 兜底。
        if (!Run("/usr/bin/hdiutil", "detach", mount))
            Run("/usr/bin/hdiutil", "detach", "-force", mount);
        TryDeleteDirectory(mount);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
            // 临时目录删不掉不影响升级，系统重启会清理 /tmp
        }
    }

    /// <summary>打开镜像，交给用户手动拖拽（兜底路径，失败也不抛）。</summary>
    private static void OpenDmg(string dmgPath) => Spawn("/usr/bin/open", dmgPath);

    /// <summary>目录是否可写（能创建临时文件才算）。</summary>
    private static bool IsWritable(string directory)
    {
        try
        {
            var probe = Path.Combine(directory, ".mihomehub-write-test-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>旧副本延后删除：正在运行的进程还占着里面的可执行文件。</summary>
    private static void ScheduleCleanup(string backup)
    {
        Spawn("/bin/sh", "-c", "/bin/sleep 60; /bin/rm -rf " + Quote(backup));
    }

    /// <summary>等旧进程退出后再拉起新版本（替换时旧进程还在跑）。</summary>
    private static void ScheduleRelaunch(string bundle)
    {
        var pid = Environment.ProcessId;
        var script = $"while /bin/kill -0 {pid} 2>/dev/null; do /bin/sleep 0.5; done; /usr/bin/open {Quote(bundle)}";
        Spawn("/bin/sh", "-c", script);
    }

    /// <summary>
    /// 用 ArgumentList 逐项传参，不拼 Arguments 字符串：
    /// .NET 在 macOS 上不会解析单引号，拼进 Arguments 的引号会原样传给子进程（路径变成 <c>'/Applications/…'</c>），
    /// mv / ditto / open 全部找不到文件。
    /// </summary>
    private static void Spawn(string file, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = file,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            using var p = Process.Start(psi);
            p?.Dispose();
        }
        catch
        {
            // 拉起失败不影响主流程：用户还能手动打开新版本
        }
    }

    /// <summary>执行外部命令；成功返回 true。</summary>
    private static bool Run(string file, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = file,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);

            using var p = Process.Start(psi);
            if (p is null) return false;

            // 两边都异步读干净：只读 stdout 再读 stderr 时，子进程把 stderr 缓冲写满就会卡住，
            // 这里的 ReadToEnd 永远等不到退出；也没有超时兜底。
            var stdoutTask = p.StandardOutput.ReadToEndAsync();
            var stderrTask = p.StandardError.ReadToEndAsync();
            var exited = p.WaitForExit(180_000);
            if (!exited)
            {
                try { p.Kill(entireProcessTree: true); } catch { /* 已经退出/无权限 */ }
            }
            try { Task.WaitAll(new[] { stdoutTask, stderrTask }, TimeSpan.FromSeconds(5)); } catch { }
            return exited && p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>只给 shell 脚本正文用的引号（不是 ProcessStartInfo 参数引号）。</summary>
    private static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";
}
