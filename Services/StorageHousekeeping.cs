// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Linq;
using System.Threading;

namespace MiHomeHub.Services;

/// <summary>
/// 数据目录的定期整理：日志、诊断产物、缩略图缓存都收在固定子目录，
/// 这里在启动时以及之后每 6 小时清一次过期内容，避免常驻程序把用户目录堆成垃圾场。
/// 只删本程序自己写的、可再生的文件，正式数据一律不碰。
/// </summary>
internal static class StorageHousekeeping
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    /// <summary>探针产物只用于当场排障，超过一周就没必要留着。</summary>
    private static readonly TimeSpan DiagnosticMaxAge = TimeSpan.FromDays(7);

    /// <summary>告警缩略图是云回看的缓存，留一个月或最多 300 张。</summary>
    private static readonly TimeSpan ThumbMaxAge = TimeSpan.FromDays(30);
    private const int ThumbMaxCount = 300;

    /// <summary>
    /// 旧版本散在数据根目录的日志、探针文件与死文件：升级后清掉，避免和新目录并存。
    /// 只列本程序自己写的、可再生的东西；正式数据一律不动。
    /// </summary>
    private static readonly string[] LegacyRootFiles =
    {
        "crash.log", "energy-stats.log", "energy-days.log", "desktop-debug.log",
        "bind-debug.log", "camera-events-probe.txt", "camera-events-raw.json",
        "dialog-probe.txt", "icon-probe.txt", "icon-catalog.json", "scroll-probe.log",
        "weather-city.json.bak", "editor-debug.log", "editor-debug.log.bak", "replace-debug.log",
        // 已没有代码读取的旧配置
        "scene-pins.json",
        // 旧版本把摄像头日志与探针样张放在 camera 目录
        "camera\\camera.log", "camera\\go2rtc.log", "camera\\go2rtc.pid",
        "camera\\live-probe.bmp", "camera\\audio-probe.wav",
    };

    /// <summary>旧版本把探针产物直接铺在根目录；整个目录超过一周没动过才删，避免误删刚跑完的排障现场。</summary>
    private static readonly string[] LegacyProbeDirs =
    {
        "create-probe", "env-probe", "group-probe", "ir-probe", "light-probe", "mesh-probe",
        "motion-probe", "personal-probe", "replace-probe", "room-verify", "scale-probe",
        "scene-probe", "scene-probe-clone", "scene-probe-edit", "scene-probe-enable",
        "scene-probe-order", "speaker-probe", "state-probe", "trigger-e2e", "trigger-probe",
        "trigger-test", "usage-probe",
    };

    private static int _started;

    /// <summary>启动后台整理线程；重复调用只生效一次。</summary>
    public static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        var thread = new Thread(Loop) { IsBackground = true, Name = "storage-housekeeping" };
        thread.Start();
    }

    private static void Loop()
    {
        while (true)
        {
            try { Cleanup(); }
            catch
            {
                // 整理失败不能影响程序
            }
            Thread.Sleep(Interval);
        }
    }

    private static void Cleanup()
    {
        foreach (var name in LegacyRootFiles) TryDelete(Path.Combine(AppPaths.Dir, name));

        CleanLegacyProbeDirs();
        CleanDirectory(AppPaths.DiagnosticsDir, DiagnosticMaxAge);
        TrimThumbnails();
    }

    /// <summary>旧根目录的探针目录：最后一次写入超过一周就整目录删掉。</summary>
    private static void CleanLegacyProbeDirs()
    {
        var cutoff = DateTime.UtcNow - DiagnosticMaxAge;
        foreach (var name in LegacyProbeDirs)
        {
            var dir = Path.Combine(AppPaths.Dir, name);
            try
            {
                if (!Directory.Exists(dir)) continue;
                var newest = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                    .Select(File.GetLastWriteTimeUtc)
                    .DefaultIfEmpty(DateTime.MinValue)
                    .Max();
                if (newest < cutoff) Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // 文件被占用就留到下一次
            }
        }
    }

    /// <summary>删掉目录里超过 <paramref name="maxAge"/> 的文件，再顺手清掉空目录。</summary>
    private static void CleanDirectory(string dir, TimeSpan maxAge)
    {
        if (!Directory.Exists(dir)) return;
        var cutoff = DateTime.UtcNow - maxAge;

        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file);
            }
            catch
            {
                // 单个文件被占用就跳过
            }
        }

        foreach (var sub in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories)
                     .OrderByDescending(d => d.Length))
        {
            try
            {
                // 刚建出来的空目录（例如探针正在写它）先别动，等过期了再清
                if (Directory.GetLastWriteTimeUtc(sub) >= cutoff) continue;
                if (!Directory.EnumerateFileSystemEntries(sub).Any()) Directory.Delete(sub);
            }
            catch
            {
                // 目录非空或被占用就跳过
            }
        }
    }

    /// <summary>缩略图缓存：先按时间淘汰，再按数量保留最新的。</summary>
    private static void TrimThumbnails()
    {
        var dir = Path.Combine(AppPaths.Dir, "camera", "cloud", "thumb");
        if (!Directory.Exists(dir)) return;
        var cutoff = DateTime.UtcNow - ThumbMaxAge;

        var files = Directory.EnumerateFiles(dir, "*.jpg")
            .Select(path => new FileInfo(path))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ToList();

        for (var i = 0; i < files.Count; i++)
        {
            var file = files[i];
            if (i < ThumbMaxCount && file.LastWriteTimeUtc >= cutoff) continue;
            try { file.Delete(); }
            catch
            {
                // 正被显示的缩略图删不掉就留到下一次
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 被占用就留到下一次启动再清
        }
    }
}
