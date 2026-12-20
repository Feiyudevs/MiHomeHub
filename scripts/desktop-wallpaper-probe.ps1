# MiHomeHub 桌面异常现场采样（只读，不改任何设置）
# 用法：桌面壁纸变成纯色 / 图标消失、还没点「刷新」的时候，双击或右键「使用 PowerShell 运行」
# 产出：桌面上的 MiHomeHub-desktop-probe.txt，把它发回来即可

$ErrorActionPreference = 'SilentlyContinue'
$out = Join-Path ([Environment]::GetFolderPath('Desktop')) 'MiHomeHub-desktop-probe.txt'
$sb = New-Object System.Text.StringBuilder

function W([string]$line) { [void]$sb.AppendLine($line) }

Add-Type @'
using System;
using System.Text;
using System.Collections.Generic;
using System.Runtime.InteropServices;

public static class MhProbe
{
    public delegate bool EnumProc(IntPtr h, IntPtr l);

    [DllImport("user32.dll")] public static extern IntPtr GetTopWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassNameW(IntPtr h, StringBuilder sb, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr h, StringBuilder sb, int n);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowExW(IntPtr p, IntPtr after, string cls, string title);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] public static extern IntPtr GetWindowLongPtr(IntPtr h, int idx);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int val, int size);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);

    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }

    public static string Cls(IntPtr h) { var sb = new StringBuilder(128); GetClassNameW(h, sb, 128); return sb.ToString(); }
    public static string Title(IntPtr h) { var sb = new StringBuilder(128); GetWindowTextW(h, sb, 128); return sb.ToString(); }
    public static bool Cloaked(IntPtr h) { int v; return DwmGetWindowAttribute(h, 14, out v, 4) == 0 && v != 0; }

    public static string Describe(IntPtr h, string indent)
    {
        RECT r; GetWindowRect(h, out r);
        uint pid; GetWindowThreadProcessId(h, out pid);
        long style = GetWindowLongPtr(h, -16).ToInt64();
        long ex = GetWindowLongPtr(h, -20).ToInt64();
        IntPtr owner = GetWindowLongPtr(h, -8);
        return string.Format("{0}0x{1:X} cls={2} title=\"{3}\" vis={4} iconic={5} cloaked={6} rect={7},{8},{9},{10} style=0x{11:X8} ex=0x{12:X8} owner=0x{13:X} pid={14}",
            indent, h.ToInt64(), Cls(h), Title(h), IsWindowVisible(h), IsIconic(h), Cloaked(h),
            r.L, r.T, r.R, r.B, style, ex, owner.ToInt64(), pid);
    }

    public static void DumpTree(IntPtr h, string indent, int depth, StringBuilder sb)
    {
        sb.AppendLine(Describe(h, indent));
        if (depth <= 0) return;
        for (IntPtr c = FindWindowExW(h, IntPtr.Zero, null, null); c != IntPtr.Zero; c = FindWindowExW(h, c, null, null))
            DumpTree(c, indent + "    ", depth - 1, sb);
    }

    public static string DumpAll(int maxDepth)
    {
        var sb = new StringBuilder();
        int i = 0;
        for (IntPtr w = GetTopWindow(IntPtr.Zero); w != IntPtr.Zero; w = GetWindow(w, 2))
        {
            i++;
            string cls = Cls(w);
            bool shell = cls == "Progman" || cls == "WorkerW" || cls == "SHELLDLL_DefView";
            bool mine = Title(w).Contains("MiHomeHub") || IsOwnedByShell(w);
            // 只记可见窗口 + 桌面壳窗 + MiHomeHub 的窗口（隐藏的系统窗/输入法窗不记）
            if (!shell && !mine && !IsWindowVisible(w)) continue;
            sb.Append("[" + i.ToString("000") + "] " + Describe(w, "") + Environment.NewLine);
            if (shell || mine)
                DumpTreeChildren(w, "       ", maxDepth, sb);
        }
        return sb.ToString();
    }

    static bool IsOwnedByShell(IntPtr w)
    {
        IntPtr owner = GetWindowLongPtr(w, -8);
        if (owner == IntPtr.Zero) return false;
        string c = Cls(owner);
        return c == "Progman" || c == "WorkerW" || c == "SHELLDLL_DefView";
    }

    static void DumpTreeChildren(IntPtr h, string indent, int depth, StringBuilder sb)
    {
        for (IntPtr c = FindWindowExW(h, IntPtr.Zero, null, null); c != IntPtr.Zero; c = FindWindowExW(h, c, null, null))
        {
            sb.AppendLine(Describe(c, indent));
            if (depth > 0) DumpTreeChildren(c, indent + "    ", depth - 1, sb);
        }
    }
}
'@

W ("采集时间: " + (Get-Date).ToString('yyyy-MM-dd HH:mm:ss'))
$os = Get-CimInstance Win32_OperatingSystem
W ("系统: " + $os.Caption + " " + $os.Version + " Build " + $os.BuildNumber + " / " + $env:PROCESSOR_ARCHITECTURE)
W ""

W "===== 壁纸 / 个性化注册表 ====="
function DumpKey([string]$path) {
    W ("[" + $path + "]")
    $k = Get-ItemProperty -Path $path
    if ($null -eq $k) { W "  (无)"; return }
    $k.PSObject.Properties | Where-Object { $_.Name -notlike 'PS*' } | ForEach-Object {
        $v = $_.Value
        if ($v -is [byte[]]) { $v = "byte[" + $v.Length + "]" }
        W ("  " + $_.Name + " = " + $v)
    }
}
DumpKey 'HKCU:\Control Panel\Desktop'
DumpKey 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Wallpapers'
DumpKey 'HKCU:\Control Panel\Personalization\Desktop Slideshow'
W ""

W "===== 桌面相关进程 ====="
Get-Process | Where-Object { $_.ProcessName -match 'MiHomeHub|explorer|Wallpaper|Lively|DeskScapes|TranslucentTB|StartAllBack|360|Tencent|Dock|Rainmeter' } |
    Sort-Object ProcessName | ForEach-Object { W ("  " + $_.ProcessName + " pid=" + $_.Id + " path=" + $_.Path) }
W ""

W "===== 顶层窗口 Z 序（上 → 下，1 在最上）====="
W ([MhProbe]::DumpAll(1))

[System.IO.File]::WriteAllText($out, $sb.ToString(), (New-Object System.Text.UTF8Encoding($false)))
Write-Host ("已生成: " + $out)