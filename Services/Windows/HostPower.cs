// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services.Windows;

/// <summary>
/// 跑着本程序的这台机器自己是不是在用电池（笔记本、平板、一体机）。
/// 实时画面是持续收流 + 逐帧解码，靠电池硬撑会很快见底 —— 监控界面据此给一条醒目提示。
///
/// 查电源状态在 macOS 上要起一条 pmset，不能压在 UI 线程上：这里只做缓存读，
/// 真正的读取放后台线程，读完由界面自己来取。半分钟内不重复读，拔插电源最多差半分钟。
/// 读不到（台式机 / 权限受限）就当没有电池，永不提示。
/// </summary>
public static class HostPower
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);

    private static volatile bool _hasBattery;
    private static volatile bool _onBattery;
    private static volatile int _percent = -1;

    private static long _stampTicks = long.MinValue;
    private static volatile bool _busy;

    /// <summary>这台机器带电池（笔记本等）。缓存值，可能滞后半分钟。</summary>
    public static bool HasBattery => _hasBattery;

    /// <summary>此刻没插电源、在吃电池。缓存值，可能滞后半分钟。</summary>
    public static bool OnBattery => _onBattery;

    /// <summary>电池剩余百分比；读不到是 -1。</summary>
    public static int Percent => _percent;

    /// <summary>要不要提示：有电池且现在就在用电池。</summary>
    public static bool IsPowerWarning => _hasBattery && _onBattery;

    /// <summary>监控画面上的耗电提示（一短句，挂在画面角上）。</summary>
    public static string Tip => Percent >= 0
        ? $"电脑在用电池 · 剩 {Percent}%，看完请停止"
        : "电脑在用电池，看完请停止";

    /// <summary>
    /// 后台读一次（30 秒内不重复）。<paramref name="done"/> 在读完时回到调用线程上执行，
    /// 调用方可以在那时重新读 <see cref="IsPowerWarning"/> 并刷新界面。
    /// </summary>
    public static void RefreshAsync(Action? done = null)
    {
        if (_busy) return;
        if (DateTime.UtcNow.Ticks - Interlocked.Read(ref _stampTicks) < CacheFor.Ticks)
        {
            done?.Invoke();
            return;
        }

        _busy = true;
        _ = Task.Run(() =>
        {
            try
            {
                var (has, on, pct) = OperatingSystem.IsWindows() ? ReadWindows()
                    : OperatingSystem.IsMacOS() ? ReadMac()
                    : ReadLinux();
                _hasBattery = has;
                _onBattery = on;
                _percent = pct;
                Interlocked.Exchange(ref _stampTicks, DateTime.UtcNow.Ticks);
            }
            catch
            {
                _hasBattery = false;
                _onBattery = false;
                _percent = -1;
            }
            finally
            {
                _busy = false;
            }

            try { done?.Invoke(); } catch { }
        });
    }

    // ===== Windows：kernel32 的电源状态，普通权限就能读 =====

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    private static (bool has, bool on, int pct) ReadWindows()
    {
        if (!GetSystemPowerStatus(out var s)) return (false, false, -1);

        // BatteryFlag：128 = 没有电池，255 = 未知；其余（充电中 / 放电中 / 电量低）都说明有电池
        var has = s.BatteryFlag is not (128 or 255);
        var on = s.ACLineStatus == 0;
        var pct = s.BatteryLifePercent <= 100 ? s.BatteryLifePercent : -1;
        return (has, on, pct);
    }

    // ===== macOS：pmset -g batt，第一行是电源来源，第二行是电量 =====

    private static (bool has, bool on, int pct) ReadMac()
    {
        var text = Run("/usr/bin/pmset", "-g batt");
        if (string.IsNullOrWhiteSpace(text)) return (false, false, -1);

        var has = text.Contains("InternalBattery", StringComparison.OrdinalIgnoreCase);
        var on = text.Contains("'Battery Power'", StringComparison.OrdinalIgnoreCase);

        // 形如：-InternalBattery-0 (id=1234567)	82%; discharging; 4:12 remaining present: true
        var pct = -1;
        var mark = text.IndexOf('%');
        if (mark > 0)
        {
            var start = mark - 1;
            while (start >= 0 && char.IsDigit(text[start])) start--;
            var digits = text[(start + 1)..mark];
            if (int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                && n is >= 0 and <= 100)
            {
                pct = n;
            }
        }

        return (has, on, pct);
    }

    // ===== Linux：/sys/class/power_supply 里有没有 Battery =====

    private static (bool has, bool on, int pct) ReadLinux()
    {
        var root = "/sys/class/power_supply";
        if (!Directory.Exists(root)) return (false, false, -1);

        foreach (var dir in Directory.GetDirectories(root))
        {
            if (!string.Equals(ReadSys(dir, "type"), "Battery", StringComparison.OrdinalIgnoreCase)) continue;

            var on = string.Equals(ReadSys(dir, "status"), "Discharging", StringComparison.OrdinalIgnoreCase);
            var pct = -1;
            var cap = ReadSys(dir, "capacity");
            if (int.TryParse(cap, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                && n is >= 0 and <= 100)
            {
                pct = n;
            }
            return (true, on, pct);
        }

        return (false, false, -1);
    }

    private static string? ReadSys(string dir, string name)
    {
        try
        {
            var path = Path.Combine(dir, name);
            return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? Run(string file, string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(file, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p == null) return null;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);
            return output;
        }
        catch
        {
            return null;
        }
    }
}
