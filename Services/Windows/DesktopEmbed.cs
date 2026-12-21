// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Media;
using MiHomeHub.Services.MacOS;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.Services.Windows;

/// <summary>桌面层核对的结果：给调用方区分日志，也方便测试断言。</summary>
internal enum DesktopBandAction
{
    /// <summary>层级本来就是对的，没动。</summary>
    None,

    /// <summary>桌面被抬到普通窗口之上，把被盖住的卡片抬回了桌面之上。</summary>
    Lifted,

    /// <summary>卡片被系统留在了普通应用窗口之上（全屏切出 / 显示桌面还原），已沉回桌面正上方。</summary>
    Sunk,

    /// <summary>桌面宿主换了（Progman ↔ WorkerW），已把卡片改挂到新宿主名下。</summary>
    Reattached,
}

/// <summary>
/// 桌面层级贴合（对齐 NoFences / Zonex 的做法）：
/// 1. WS_EX_TOOLWINDOW：不进 Alt+Tab / 任务栏
/// 2. WS_EX_NOACTIVATE：分区是桌面层，点击绝不激活 —— 否则激活会把整个 Progman 窗口集抬到普通应用之上
/// 3. GWL_HWNDPARENT → 当前真正的桌面宿主（承载 SHELLDLL_DefView 的 Progman 或 WorkerW，见 <see cref="FindDesktopHost"/>）：贴住桌面，Win+D / 显示桌面时一起让开
/// 4. HWND_BOTTOM：永远压在普通窗口之下，桌面图标之上
/// 5. 圆角：Win11 走原生合成层 / DWM，Win10 交给 Avalonia 逐像素抗锯齿（<see cref="AccentFallbackSupported"/>）
/// </summary>
internal static class DesktopEmbed
{
    // 分区窗自身 WndProc 会把所有 WM_WINDOWPOSCHANGING 的 Z 序改动压掉，
    // 只有本库主动压底（Attach/PinBottom）期间放行 —— SetWindowPos 是同步调用，WndProc 同线程，计数足够。
    [ThreadStatic] private static int _zOrderAllowDepth;

    /// <summary>
    /// explorer 起停时广播给所有顶层窗口的「桌面就绪」消息（开机启动正是撞在这段时序里）。
    /// <para>
    /// 改成惰性取值：注册窗口消息是一次 user32 调用，macOS 上没有 user32 ——
    /// 放在静态字段初始化里会让整个 DesktopEmbed 类型在 macOS 上第一次被碰到就抛
    /// TypeInitializationException。所以只在 Windows 上真正去注册，其它平台返回 0（不会被匹配到）。
    /// </para>
    /// </summary>
    public static uint ShellReadyMessage => _shellReadyMessage ??= OperatingSystem.IsWindows()
        ? DesktopNative.RegisterWindowMessageW("TaskbarCreated")
        : 0u;

    private static uint? _shellReadyMessage;

    private static bool? _systemEffects;

    /// <summary>
    /// 自持合成层的「宿主背景采样」（<c>Compositor.CreateHostBackdropBrush</c>）能不能用。
    /// <para>
    /// 它靠 <c>DWMWA_USE_HOSTBACKDROPBRUSH</c>（属性 17）给非 UWP 窗口开权限，而这个属性
    /// **从 Windows 11 Build 22000 才开始支持**（见微软 DWMWINDOWATTRIBUTE 文档）。
    /// Win10 上写进去直接失败，画刷采不到窗口背后的画面 —— 合成层画出来就是一整块纯黑，
    /// 用户看到的就是「Win10 上卡片背景纯黑、只有拖到某一档才偶尔露出壁纸」。
    /// </para>
    /// <para>
    /// 所以 Win10 不能走合成层：那里只有窗口级 DWM 模糊（<c>ACCENT_ENABLE_BLURBEHIND</c>）是稳的，
    /// 见 <see cref="ApplyAcrylic"/>。Win11 保持原来的合成层（圆角/投影/模糊都是自己画的）。
    /// </para>
    /// <para>
    /// 诊断开关 <c>MIHOMEHUB_GLASS_FALLBACK=1</c> 可在 Win11 上强制走这条回退链路，
    /// 用来核对圆角 / 浓度 / 拖动表现 —— 只验形状与流程，Win11 的 ACCENT 是另一套实现，
    /// 观感不等同 Win10。
    /// </para>
    /// </summary>
    public static bool HostBackdropSupported => _hostBackdropSupported;

    private static readonly bool _hostBackdropSupported =
        OperatingSystem.IsWindows()
        && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
        && Environment.GetEnvironmentVariable("MIHOMEHUB_GLASS_FALLBACK") is not ("1" or "true" or "on");

    /// <summary>
    /// 「窗口级 ACCENT 模糊 + RGN 圆角」这套老回退链路是否还可用：只留给 Win11 上原生玻璃宿主
    /// 挂不上时的兜底（以及 <c>MIHOMEHUB_GLASS_FALLBACK=1</c> 的诊断通道）。
    /// <para>
    /// Win10（build &lt; 22000）不走这条路，它在这代系统上有三处硬伤：
    /// ACCENT 模糊铺满整窗矩形、不吃 <c>SetWindowRgn</c> —— 卡片四角会露出方形模糊底；
    /// RGN 是 1bit 硬裁，圆角边缘全是锯齿；
    /// 为了让 RGN 生效还得剥掉 <c>NOREDIRECTIONBITMAP</c>，窗口退回重定向表面后，
    /// 内容每次重绘（读数刷新）都可能先闪一帧只剩模糊底。
    /// 这一代系统改为不挂窗口级模糊、不设区域，圆角交给 Avalonia 逐像素抗锯齿绘制。
    /// </para>
    /// </summary>
    public static bool AccentFallbackSupported =>
        OperatingSystem.IsWindows() && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

    /// <summary>
    /// 系统「透明效果」是否开着（设置 → 个性化 → 颜色 → 透明效果；Win10 是「使开始菜单、任务栏…透明」）。
    /// <para>
    /// 关掉之后 DWM 不再给任何窗口提供背后采样：窗口级 ACCENT 亚克力退化成不透明实心底，
    /// 合成层的 <c>HostBackdropBrush</c> 直接采成**纯黑** —— 桌面组件背后那块黑卡片就是这么来的。
    /// 这种状态下磨砂本来就无从谈起（系统层面不给），组件应当安静地退回一张实心卡，
    /// 而不是挂一个采不到背景的玻璃宿主。
    /// </para>
    /// </summary>
    public static bool SystemEffectsEnabled
    {
        get
        {
            if (_systemEffects is { } cached) return cached;
            var on = DetectSystemEffects();
            _systemEffects = on;
            return on;
        }
    }

    /// <summary>
    /// 系统透明效果开关变化（<c>WM_DWMCOMPOSITIONCHANGED</c>）后重新探测。
    /// 用户改完设置不必重启，组件会按新状态重打一次外观。
    /// </summary>
    public static void RefreshSystemEffects() => _systemEffects = null;

    private static bool DetectSystemEffects()
    {
        // macOS / Linux：磨砂走各自那一套（NSVisualEffectView），这里不做判断
        if (!OperatingSystem.IsWindows()) return true;

        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            // 键不存在（精简版 / 老系统）按「开着」处理：宁可多试一次磨砂，
            // 也不要让用户莫名其妙失去毛玻璃
            if (key?.GetValue("EnableTransparency") is int value) return value != 0;
            return true;
        }
        catch
        {
            return true;
        }
    }

    public static bool ZOrderChangeAllowed => _zOrderAllowDepth > 0;

    internal static IDisposable AllowZOrderChange() => new ZOrderScope();

    private sealed class ZOrderScope : IDisposable
    {
        public ZOrderScope() => _zOrderAllowDepth++;
        public void Dispose() => _zOrderAllowDepth--;
    }

    /// <summary>把窗口贴到桌面层；返回是否成功拿到 Progman。</summary>
    public static bool Attach(nint hwnd)
    {
        // macOS 没有 HWND / Progman 这套概念：贴桌面靠 NSWindow.setLevel(kCGDesktopWindowLevel)，
        // 由分区窗那边（DesktopGroupWindow.AttachDesktopMac）调用 MacOsWindowInterop 完成。
        // 这里直接返回 false，绝不碰 DesktopNative（那些是 user32 导出，macOS 上会 DllNotFound）。
        if (OperatingSystem.IsMacOS()) return false;

        if (hwnd == nint.Zero || !DesktopNative.IsWindow(hwnd)) return false;
        try
        {
            var ex = (nint)(uint)DesktopNative.GetWindowLongPtr(hwnd, DesktopNative.GWL_EXSTYLE);
            var exStyle = (uint)ex | DesktopNative.WS_EX_TOOLWINDOW | DesktopNative.WS_EX_NOACTIVATE;
            exStyle &= ~(DesktopNative.WS_EX_TOPMOST
                         | DesktopNative.WS_EX_APPWINDOW
                         | DesktopNative.WS_EX_DLGMODALFRAME
                         | DesktopNative.WS_EX_NOREDIRECTIONBITMAP);
            DesktopNative.SetWindowLongPtr(hwnd, DesktopNative.GWL_EXSTYLE, (nint)exStyle);

            var st = (uint)DesktopNative.GetWindowLongPtr(hwnd, DesktopNative.GWL_STYLE);
            st &= ~(DesktopNative.WS_CAPTION | DesktopNative.WS_THICKFRAME | DesktopNative.WS_SYSMENU
                    | DesktopNative.WS_MINIMIZEBOX | DesktopNative.WS_MAXIMIZEBOX
                    | DesktopNative.WS_BORDER | DesktopNative.WS_DLGFRAME);
            DesktopNative.SetWindowLongPtr(hwnd, DesktopNative.GWL_STYLE, (nint)st);

            var host = FindDesktopHost();
            if (host != nint.Zero)
                DesktopNative.SetWindowLongPtr(hwnd, DesktopNative.GWL_HWNDPARENT, host);

            using (AllowZOrderChange())
                DesktopNative.SetWindowPos(hwnd, DesktopNative.HWND_BOTTOM, 0, 0, 0, 0,
                    DesktopNative.SWP_NOSIZE | DesktopNative.SWP_NOMOVE | DesktopNative.SWP_NOACTIVATE
                    | DesktopNative.SWP_SHOWWINDOW | DesktopNative.SWP_NOSENDCHANGING
                    | DesktopNative.SWP_NOOWNERZORDER);

            // 不再动 NOREDIRECTIONBITMAP：Avalonia 透明窗本来靠它走合成层逐像素上屏，
            // 剥掉只会让窗口退回重定向表面，内容重绘时闪出底下一帧（Win10 已不用 RGN，留着原样）
            return host != nint.Zero;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[desktop] Attach 失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 「显示桌面」（Win+D / 任务栏右下角按钮）之后的兜底：Win10 会把桌面窗整体抬到普通窗口最上面，
    /// 贴桌面的卡片会被这块抬起来的桌面完整盖住 —— 用户看到的就是「组件全没了」。
    /// <para>
    /// 从 Z 序最上面往下扫一遍，两个方向都核对：
    /// 卡片排在桌面壳之下（被抬起后的桌面盖住）→ 按原顺序插回外壳正上方；
    /// 卡片下面还压着普通应用窗口（全屏 Alt+Tab 切出 / 显示桌面还原后桌面带被留在普通窗口带最上面）
    /// → 整组沉回外壳正上方。
    /// 位置本来就贴着桌面带的卡片不会命中任何分支，平时开关窗口、点最小化零操作、不闪。
    /// </para>
    /// </summary>
    public static DesktopBandAction SettleDesktopBand(IReadOnlyList<nint> cards)
    {
        if (OperatingSystem.IsMacOS() || cards.Count == 0) return DesktopBandAction.None;

        // 图钉置顶的卡片本来就在桌面之上，混进来只会把非置顶卡片一起带进置顶带
        var pending = new HashSet<nint>();
        foreach (var h in cards)
        {
            if (h == nint.Zero || !DesktopNative.IsWindow(h)) continue;
            // 正在隐藏 / 已经收起的那一扇不参与：SWP_SHOWWINDOW 会把它又亮出来
            if (!DesktopNative.IsWindowVisible(h)) continue;
            var ex = (uint)DesktopNative.GetWindowLongPtr(h, DesktopNative.GWL_EXSTYLE);
            if ((ex & DesktopNative.WS_EX_TOPMOST) != 0) continue;
            pending.Add(h);
        }
        if (pending.Count == 0) return DesktopBandAction.None;

        // 桌面壳只认真的在屏上的那一扇（后面判断 owner 是不是桌面层也要用它）
        var shell = FindDesktopHost();
        if (shell == nint.Zero) return DesktopBandAction.None;

        // 桌面宿主换了（Win10 任务视图 / 幻灯片壁纸 / 动态壁纸软件会把 SHELLDLL_DefView
        // 从 Progman 挪到顶层 WorkerW）：卡片还挂在旧宿主名下就先改挂到新宿主，
        // 否则对 owner 组的任何 Z 序调整都会把只剩纯色底的 Progman 抬到 WorkerW 之上，盖掉壁纸和图标。
        var reattached = false;
        foreach (var h in pending)
        {
            var owner = DesktopNative.GetWindowLongPtr(h, DesktopNative.GWL_HWNDPARENT);
            if (owner == shell) continue;
            DesktopNative.SetWindowLongPtr(h, DesktopNative.GWL_HWNDPARENT, shell);
            using (AllowZOrderChange())
                DesktopNative.SetWindowPos(h, DesktopNative.HWND_BOTTOM, 0, 0, 0, 0,
                    DesktopNative.SWP_NOSIZE | DesktopNative.SWP_NOMOVE | DesktopNative.SWP_NOACTIVATE
                    | DesktopNative.SWP_NOOWNERZORDER | DesktopNative.SWP_NOSENDCHANGING);
            reattached = true;
        }

        // 宿主已不是 Progman 时，若空的 Progman 被抬到了宿主之上，把它压回宿主正下方，恢复壁纸与图标
        SinkStaleProgman(shell);

        var above = new List<nint>();   // 卡片，位于外壳之上（上 → 下）
        var below = new List<nint>();   // 卡片，位于外壳之下（被桌面盖住）
        var shellSeen = false;
        // 卡片上面出现过普通应用窗口，而它下面（仍在外壳之上）又压着别的普通应用窗口：
        // 说明整条桌面带被留在了普通窗口带最上面（全屏 Alt+Tab 切出 / 显示桌面还原时
        // 桌面壳短暂抬上去又落回底部，卡片没跟着回去），要沉回桌面正上方。
        var floating = false;

        for (var w = DesktopNative.GetTopWindow(nint.Zero); w != nint.Zero;
             w = DesktopNative.GetWindow(w, DesktopNative.GW_HWNDNEXT))
        {
            if (w == shell)
            {
                shellSeen = true;
                continue;
            }

            // 别的桌面壳窗（图标 / 壁纸 WorkerW）：不是锚点，也不参与判断
            if (IsShellDesktopWindow(w)) continue;

            if (!shellSeen)
            {
                if (pending.Contains(w))
                {
                    above.Add(w);
                    continue;
                }
                // 桌面组件自己人（玻璃宿主 / 阴影 / 同属桌面层的窗口）夹在中间不算隔着应用窗口
                if (IsDesktopLayerWindow(w, shell)) continue;
                if (above.Count > 0 && IsForeignAppWindow(w, shell)) floating = true;
                continue;
            }

            if (pending.Contains(w)) below.Add(w);
        }

        // 被抬起来的桌面盖住了：整组抬回桌面正上方，卡片之间的叠放顺序保持不变
        if (below.Count > 0)
        {
            var band = new List<nint>(above.Count + below.Count);
            band.AddRange(above);
            band.AddRange(below);
            InsertAboveShell(band, shell);
            return reattached ? DesktopBandAction.Reattached : DesktopBandAction.Lifted;
        }

        // 浮在了普通应用之上：整组沉回桌面正上方（位置本来就对的卡片不会命中，零操作不闪）
        if (floating)
        {
            InsertAboveShell(above, shell);
            return reattached ? DesktopBandAction.Reattached : DesktopBandAction.Sunk;
        }

        return reattached ? DesktopBandAction.Reattached : DesktopBandAction.None;
    }

    /// <summary>
    /// 挡在桌面层之上的普通应用窗口：可见、有面积、没最小化、没被 DWM 隐藏、不在置顶带，
    /// 也不是桌面壳或桌面组件自己人。用来判断卡片是不是被留在了普通窗口带最上面。
    /// </summary>
    private static bool IsForeignAppWindow(nint w, nint shell)
    {
        if (IsShellDesktopWindow(w) || IsDesktopLayerWindow(w, shell)) return false;

        var ex = (uint)DesktopNative.GetWindowLongPtr(w, DesktopNative.GWL_EXSTYLE);
        // 置顶带永远压在普通窗口带上面，不算「卡片浮在它上面」
        if ((ex & DesktopNative.WS_EX_TOPMOST) != 0) return false;
        if (!DesktopNative.IsWindowVisible(w)) return false;
        // 最小化窗口不占屏幕，卡片在它上面不算压在应用之上
        if (DesktopNative.IsIconic(w)) return false;
        // UWP 后台应用 / 被系统藏起来的窗口仍是 WS_VISIBLE，但 DWM 不合成，不能算压着它
        if (DesktopNative.DwmGetWindowAttribute(w, 14 /* DWMWA_CLOAKED */, out var cloaked, sizeof(int)) == 0
            && cloaked != 0) return false;
        // 完全落在屏幕外的窗口（Electron 的 ComputerUsePipHostWindow 这类常驻辅助窗就是
        // WS_VISIBLE 但停在虚拟桌面下方的屏外）：用户根本看不到它，不能算卡片压在应用之上，
        // 否则每轮巡检都会误判成 floating，反复整组重排卡片，拖动豆包主窗时组件就跟着闪。
        if (!HasOnScreenArea(w)) return false;
        return HasArea(w);
    }

    /// <summary>窗口矩形是否与虚拟桌面（所有显示器拼起来的范围）有交集。</summary>
    private static bool HasOnScreenArea(nint w)
    {
        if (!DesktopNative.GetWindowRect(w, out var r)) return false;
        var (vx, vy, vw, vh) = VirtualScreen();
        return r.Right > vx && r.Left < vx + vw && r.Bottom > vy && r.Top < vy + vh;
    }

    /// <summary>
    /// 桌面壳抢到前台时立刻回调（<c>EVENT_SYSTEM_FOREGROUND</c>）。
    /// <para>
    /// Win10 上点一下桌面就会激活 Progman，激活会把整条桌面带抬到卡片之上 —— 卡片被壁纸盖住，
    /// 要等 150ms 的兜底巡检才抬回来，用户看到的就是「点一下桌面，组件闪一下」。
    /// 这个钩子比巡检早得多：激活一发生就回调，抬回动作跟着同一轮输入完成，基本赶在合成之前。
    /// </para>
    /// <para>回调在装钩子的线程（UI 线程）上执行，可以直接做 SetWindowPos。</para>
    /// </summary>
    public static void WatchShellActivation(Action onShellForeground)
    {
        if (OperatingSystem.IsMacOS()) return;

        _onShellForeground = onShellForeground;
        if (_foregroundHook != nint.Zero) return;

        try
        {
            _foregroundProc = OnForegroundChanged;
            _foregroundHook = DesktopNative.SetWinEventHook(
                DesktopNative.EVENT_SYSTEM_FOREGROUND, DesktopNative.EVENT_SYSTEM_FOREGROUND,
                nint.Zero, _foregroundProc, 0, 0,
                DesktopNative.WINEVENT_OUTOFCONTEXT | DesktopNative.WINEVENT_SKIPOWNPROCESS);
        }
        catch
        {
            // 钩子装不上只是少一层即时兜底，150ms 巡检仍然在
            _foregroundHook = nint.Zero;
        }

        DesktopLog.Write(_foregroundHook == nint.Zero
            ? "foreground hook install → failed"
            : "foreground hook install → ok");
    }

    private static nint _foregroundHook;
    private static DesktopNative.WinEventProc? _foregroundProc;
    private static Action? _onShellForeground;

    private static void OnForegroundChanged(nint hook, uint eventType, nint hwnd,
        int idObject, int idChild, uint thread, uint time)
    {
        if (hwnd == nint.Zero || _onShellForeground is not { } callback) return;

        // 只认桌面壳（Progman / 图标与壁纸 WorkerW）；别的程序抢前台跟卡片层级无关
        if (!IsShellDesktopWindow(hwnd)) return;

        try { callback(); }
        catch (Exception ex) { Debug.WriteLine($"[desktop] 前台变化后抬回桌面带失败: {ex.Message}"); }
    }

    /// <summary>
    /// 当前真正承载桌面图标（<c>SHELLDLL_DefView</c>）的顶层窗口，找不到返回 0。
    /// <para>
    /// 通常是 <c>Progman</c>；但 Win10 在任务视图（Win+Tab）、幻灯片 / 聚焦壁纸、动态壁纸软件接管桌面时，
    /// Explorer 会把 <c>SHELLDLL_DefView</c> 迁到顶层 <c>WorkerW</c> 下，此时 Progman 只是一层空壳，
    /// 屏幕上只剩它的纯色底。桌面组件必须挂在真正的宿主名下：owned 窗始终被系统要求压在 owner 之上，
    /// 挂在空壳 Progman 名下再一调 SetWindowPos，整组会把 Progman 抬到 WorkerW 之上，
    /// 壁纸和桌面图标被纯色底整体盖住 —— 用户反馈的「Win10 壁纸被改变、刷新桌面才恢复」。
    /// </para>
    /// </summary>
    public static nint FindDesktopHost()
    {
        if (OperatingSystem.IsMacOS()) return nint.Zero;

        for (var w = DesktopNative.GetTopWindow(nint.Zero); w != nint.Zero;
             w = DesktopNative.GetWindow(w, DesktopNative.GW_HWNDNEXT))
        {
            if (!IsShellDesktopWindow(w) || !DesktopNative.IsWindowVisible(w) || !HasArea(w)) continue;
            if (HostsDesktopView(w)) return w;
        }

        // 枚举不到（explorer 正重启 / 结构不认识）：退回 Progman，再不行用最上面的可见壳窗
        var progman = DesktopNative.FindWindowW("Progman", null);
        return progman != nint.Zero ? progman : FindTopShellWindow();
    }

    /// <summary>这扇顶层壳窗下面有没有可见的 SHELLDLL_DefView（含挂在子 WorkerW 下的结构）。</summary>
    private static bool HostsDesktopView(nint w)
    {
        if (HasVisibleDefView(w)) return true;

        for (var c = DesktopNative.FindWindowExW(w, nint.Zero, "WorkerW", null); c != nint.Zero;
             c = DesktopNative.FindWindowExW(w, c, "WorkerW", null))
        {
            if (HasVisibleDefView(c)) return true;
        }
        return false;

        static bool HasVisibleDefView(nint parent)
        {
            var v = DesktopNative.FindWindowExW(parent, nint.Zero, "SHELLDLL_DefView", null);
            return v != nint.Zero && DesktopNative.IsWindowVisible(v);
        }
    }

    /// <summary>某个句柄是不是桌面壳窗口（Progman / WorkerW / SHELLDLL_DefView 及其子窗）。</summary>
    public static bool IsDesktopShellHandle(nint w) => w != nint.Zero && IsShellDesktopWindow(w);

    /// <summary>
    /// 宿主已经换成 WorkerW 时，空的 Progman 只剩一层纯色底：一旦它排在宿主之上，
    /// 整块壁纸和桌面图标都会被盖住。把它压回宿主正下方（已在下方则不动）。
    /// </summary>
    private static void SinkStaleProgman(nint host)
    {
        var progman = DesktopNative.FindWindowW("Progman", null);
        if (progman == nint.Zero || progman == host) return;
        if (!DesktopNative.IsWindowVisible(progman)) return;

        for (var w = DesktopNative.GetWindow(host, DesktopNative.GW_HWNDPREV); w != nint.Zero;
             w = DesktopNative.GetWindow(w, DesktopNative.GW_HWNDPREV))
        {
            if (w == progman) return;   // 已经压在宿主下面
        }

        DesktopNative.SetWindowPos(progman, host, 0, 0, 0, 0,
            DesktopNative.SWP_NOSIZE | DesktopNative.SWP_NOMOVE | DesktopNative.SWP_NOACTIVATE
            | DesktopNative.SWP_NOOWNERZORDER | DesktopNative.SWP_NOSENDCHANGING);
    }

    /// <summary>
    /// 最上面那扇**真的在屏上**的桌面壳窗（Progman / 图标 WorkerW / 壁纸 WorkerW）。找不到返回 0。
    /// <para>
    /// 只认可见且非空的壳窗：不少程序（截图 / 录屏 / 输入法 / 远控工具）会随手建一批隐藏的
    /// <c>WorkerW</c> 顶层窗，其中一扇恰好排在普通软件上面。拿它当桌面壳，整条普通窗口都会被当成
    /// 「桌面之下」，卡片一旦被抬到它上面就再也落不回来，一直浮在普通窗口之上。
    /// </para>
    /// </summary>
    private static nint FindTopShellWindow()
    {
        for (var w = DesktopNative.GetTopWindow(nint.Zero); w != nint.Zero;
             w = DesktopNative.GetWindow(w, DesktopNative.GW_HWNDNEXT))
        {
            if (!IsShellDesktopWindow(w)) continue;
            if (DesktopNative.IsWindowVisible(w) && HasArea(w)) return w;
        }

        // 一扇可见的壳窗都枚举不到（explorer 正重启等异常时序）：退回 Progman，别再往上找隐藏窗
        return DesktopNative.FindWindowW("Progman", null);
    }

    /// <summary>窗口有没有实际面积（0×0 的壳窗不可能是盖住桌面的那一扇）。</summary>
    private static bool HasArea(nint w)
        => DesktopNative.GetWindowRect(w, out var r) && r.Right > r.Left && r.Bottom > r.Top;

    /// <summary>Z 序上紧贴桌面之上；<paramref name="band"/> 按「上 → 下」给，插入后顺序不变。</summary>
    private static void InsertAboveShell(IReadOnlyList<nint> band, nint shell)
    {
        if (band.Count == 0) return;

        // 锚点 = 桌面壳正上方那个「不是桌面层自己人」的窗口：中间夹着的玻璃宿主 / 阴影 / 已在带里的卡片
        // 都跳过去，否则会把这批卡片插进桌面层的中间（宿主就又跑到卡片上方去了）。
        // 找不到这样的窗口 = 桌面已经占着普通窗口带最上面（显示桌面），此时 0 即 HWND_TOP，插在最上头；
        // 锚点落在置顶带上时也改从非置顶层最上方插，否则卡片会被带进置顶带（之后一直浮在所有窗口之上）。
        var members = new HashSet<nint>(band);
        var anchor = DesktopNative.GetWindow(shell, DesktopNative.GW_HWNDPREV);
        while (anchor != nint.Zero
               && (members.Contains(anchor) || IsDesktopLayerWindow(anchor, shell)
                   || IsShellDesktopWindow(anchor)))
            anchor = DesktopNative.GetWindow(anchor, DesktopNative.GW_HWNDPREV);
        if (anchor != nint.Zero
            && ((uint)DesktopNative.GetWindowLongPtr(anchor, DesktopNative.GWL_EXSTYLE)
                & DesktopNative.WS_EX_TOPMOST) != 0)
            anchor = DesktopNative.HWND_TOP;

        using (AllowZOrderChange())
        {
            foreach (var h in band)
            {
                DesktopNative.SetWindowPos(h, anchor, 0, 0, 0, 0,
                    DesktopNative.SWP_NOSIZE | DesktopNative.SWP_NOMOVE | DesktopNative.SWP_NOACTIVATE
                    | DesktopNative.SWP_NOOWNERZORDER | DesktopNative.SWP_SHOWWINDOW);
                anchor = h;
            }
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetPropW(nint hWnd, string lpString, nint hData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetPropW(nint hWnd, string lpString);

    /// <summary>给桌面层自己的辅助窗（如对齐辅助线）打标记，桌面层巡检把它当自己人。</summary>
    public static void MarkDesktopLayerWindow(nint hwnd)
    {
        if (hwnd != nint.Zero) SetPropW(hwnd, "MiHomeHubDesktopLayer", (nint)1);
    }

    /// <summary>这扇窗是不是桌面层自己人（玻璃宿主 / 挂在桌面壳下的组件窗）。</summary>
    /// 挑锚点时这些不能算普通窗口 —— 玻璃宿主本来就紧贴自己那张卡的下方，
    /// 拿它当锚点会把卡片插进桌面层的中间。任务栏不在此列：它必须压在卡片之上。
    /// </summary>
    private static bool IsDesktopLayerWindow(nint w, nint shell)
    {
        // 对齐辅助线等自己人窗口：不是卡片，但绝不能当普通应用窗口（否则拖动时巡检会误判卡片浮起、整组沉底）
        if (GetPropW(w, "MiHomeHubDesktopLayer") != nint.Zero) return true;
        var sb = new StringBuilder(64);
        if (DesktopNative.GetClassNameW(w, sb, sb.Capacity) > 0 && sb.ToString() == "ZonexGlassBackdrop")
            return true;

        var owner = DesktopNative.GetWindowLongPtr(w, DesktopNative.GWL_HWNDPARENT);
        return owner != nint.Zero && (owner == shell || IsShellDesktopWindow(owner));
    }

    /// <summary>这个顶层窗是不是桌面外壳（Progman / 图标所在的 WorkerW / SHELLDLL_DefView）。</summary>
    private static bool IsShellDesktopWindow(nint w)
    {
        var sb = new StringBuilder(64);
        if (DesktopNative.GetClassNameW(w, sb, sb.Capacity) > 0 && IsShellClass(sb)) return true;

        // SHELLDLL_DefView 挂在 Progman / WorkerW 下面：顶层枚举碰到的是壳窗，
        // 传进来的若是子窗，再按根窗判一次。
        var root = DesktopNative.GetAncestor(w, DesktopNative.GA_ROOT);
        if (root == nint.Zero || root == w) return false;
        sb.Clear();
        return DesktopNative.GetClassNameW(root, sb, sb.Capacity) > 0 && IsShellClass(sb);

        static bool IsShellClass(StringBuilder name) =>
            name.ToString() is "Progman" or "WorkerW" or "SHELLDLL_DefView";
    }

    /// <summary>压回桌面底（不改尺寸/位置/激活态）。</summary>
    public static void PinBottom(nint hwnd)
    {
        // macOS：贴壁纸层不是「压 Z 序」，而是把窗口 level 设成 kCGDesktopWindowLevel（见 MacOsWindowInterop）
        if (OperatingSystem.IsMacOS()) return;

        if (hwnd == nint.Zero) return;
        using (AllowZOrderChange())
            DesktopNative.SetWindowPos(hwnd, DesktopNative.HWND_BOTTOM, 0, 0, 0, 0,
                DesktopNative.SWP_NOSIZE | DesktopNative.SWP_NOMOVE | DesktopNative.SWP_NOACTIVATE
                | DesktopNative.SWP_NOOWNERZORDER);
    }

    /// <summary>
    /// 把 <paramref name="hwnd"/> 放到 <paramref name="above"/> 的正下方 —— 只在桌面层内部调顺序。
    /// 不摘 Progman 从属、不进 topmost、不激活：不会浮到普通软件之上，只是让被压在下面的组件翻上来。
    /// 分区展开时用来把挡路的其它组件按到自己下面。
    /// </summary>
    public static void PlaceBelow(nint hwnd, nint above)
    {
        if (hwnd == nint.Zero || above == nint.Zero) return;
        if (!DesktopNative.IsWindow(hwnd) || !DesktopNative.IsWindow(above)) return;
        using (AllowZOrderChange())
            DesktopNative.SetWindowPos(hwnd, above, 0, 0, 0, 0,
                DesktopNative.SWP_NOSIZE | DesktopNative.SWP_NOMOVE | DesktopNative.SWP_NOACTIVATE
                | DesktopNative.SWP_NOOWNERZORDER | DesktopNative.SWP_NOSENDCHANGING);
    }

    /// <summary>
    /// 把 <paramref name="hwnd"/> 插到 <paramref name="belowAnchor"/> 的正上方（只在桌面层内部调序，不进 topmost）。
    /// 对齐辅助线覆盖层用它压在桌面组件之上、普通窗口之下。
    /// </summary>
    public static void PlaceAbove(nint hwnd, nint belowAnchor)
    {
        if (OperatingSystem.IsMacOS()) return;
        if (hwnd == nint.Zero || belowAnchor == nint.Zero) return;
        if (!DesktopNative.IsWindow(hwnd) || !DesktopNative.IsWindow(belowAnchor)) return;
        using (AllowZOrderChange())
            DesktopNative.SetWindowPos(hwnd, belowAnchor, 0, 0, 0, 0,
                DesktopNative.SWP_NOSIZE | DesktopNative.SWP_NOMOVE | DesktopNative.SWP_NOACTIVATE
                | DesktopNative.SWP_NOOWNERZORDER | DesktopNative.SWP_NOSENDCHANGING);
    }

    /// <summary>确保 WS_EX_NOACTIVATE 在位（Avalonia 合成时会重置 ExStyle）。返回是否真的改过。</summary>
    public static bool EnsureNoActivate(nint hwnd)
    {
        // macOS：等价物是 ShowActivated=false + 在窗口类上替换 canBecomeKeyWindow/MainWindow 实现
        // （MacOsWindowInterop.MakeNonActivating，按实例标记返回 NO、不动 isa），分区窗创建时就已经设好，这里无事可做
        if (OperatingSystem.IsMacOS()) return false;

        if (hwnd == nint.Zero) return false;
        var ex = (uint)DesktopNative.GetWindowLongPtr(hwnd, DesktopNative.GWL_EXSTYLE);
        var next = ex | DesktopNative.WS_EX_NOACTIVATE | DesktopNative.WS_EX_TOOLWINDOW;
        next &= ~DesktopNative.WS_EX_APPWINDOW;
        if (next == ex) return false;
        DesktopNative.SetWindowLongPtr(hwnd, DesktopNative.GWL_EXSTYLE, (nint)next);
        return true;
    }

    /// <summary>
    /// 置顶（标题栏图钉）：先摘掉 Progman 从属 —— owner 链会把窗口钉在桌面层，
    /// 带着 WS_EX_TOPMOST 也抬不到普通软件之上；摘掉后再进 topmost 带。
    /// NOACTIVATE / TOOLWINDOW 保留：图钉只改层级，不抢焦点、不进 Alt+Tab。
    /// </summary>
    public static void PinTop(nint hwnd)
    {
        // macOS：置顶 = level 抬到 kCGFloatingWindowLevel（MacOsWindowInterop.SetFloatingLevel）
        if (OperatingSystem.IsMacOS()) return;

        if (hwnd == nint.Zero || !DesktopNative.IsWindow(hwnd)) return;

        DesktopNative.SetWindowLongPtr(hwnd, DesktopNative.GWL_HWNDPARENT, nint.Zero);

        var ex = (uint)DesktopNative.GetWindowLongPtr(hwnd, DesktopNative.GWL_EXSTYLE);
        DesktopNative.SetWindowLongPtr(hwnd, DesktopNative.GWL_EXSTYLE,
            (nint)(ex | DesktopNative.WS_EX_TOPMOST | DesktopNative.WS_EX_NOACTIVATE
                       | DesktopNative.WS_EX_TOOLWINDOW));

        // 改过 owner 必须再走一次 SetWindowPos，层级链才会真正重挂
        using (AllowZOrderChange())
            DesktopNative.SetWindowPos(hwnd, DesktopNative.HWND_TOPMOST, 0, 0, 0, 0,
                DesktopNative.SWP_NOSIZE | DesktopNative.SWP_NOMOVE | DesktopNative.SWP_NOACTIVATE
                | DesktopNative.SWP_FRAMECHANGED | DesktopNative.SWP_NOSENDCHANGING);
    }

    /// <summary>补回 WS_EX_TOPMOST（Avalonia 合成会重置 ExStyle，掉一次就被普通窗口盖住）。返回是否真的改过。</summary>
    public static bool EnsureTopmost(nint hwnd)
    {
        // macOS：level 是窗口自己的属性，不会被系统重置；这里保持为空实现
        if (OperatingSystem.IsMacOS()) return false;

        if (hwnd == nint.Zero || !DesktopNative.IsWindow(hwnd)) return false;
        var ex = (uint)DesktopNative.GetWindowLongPtr(hwnd, DesktopNative.GWL_EXSTYLE);
        if ((ex & DesktopNative.WS_EX_TOPMOST) != 0) return false;
        DesktopNative.SetWindowLongPtr(hwnd, DesktopNative.GWL_EXSTYLE,
            (nint)(ex | DesktopNative.WS_EX_TOPMOST | DesktopNative.WS_EX_NOACTIVATE
                       | DesktopNative.WS_EX_TOOLWINDOW));
        using (AllowZOrderChange())
            DesktopNative.SetWindowPos(hwnd, DesktopNative.HWND_TOPMOST, 0, 0, 0, 0,
                DesktopNative.SWP_NOSIZE | DesktopNative.SWP_NOMOVE | DesktopNative.SWP_NOACTIVATE
                | DesktopNative.SWP_NOSENDCHANGING);
        return true;
    }

    public static void StripNoRedirection(nint hwnd)
    {
        // macOS 没有 NOREDIRECTIONBITMAP 这回事（Avalonia 走的是自己的渲染路径）
        if (OperatingSystem.IsMacOS()) return;

        if (hwnd == nint.Zero) return;
        var ex = (uint)DesktopNative.GetWindowLongPtr(hwnd, DesktopNative.GWL_EXSTYLE);
        if ((ex & DesktopNative.WS_EX_NOREDIRECTIONBITMAP) == 0) return;
        DesktopNative.SetWindowLongPtr(hwnd, DesktopNative.GWL_EXSTYLE, (nint)(ex & ~DesktopNative.WS_EX_NOREDIRECTIONBITMAP));
    }

    /// <summary>DWM Cloak：窗口仍是「已显示」，但合成层不画，改样式期间不闪。</summary>
    public static void SetCloaked(nint hwnd, bool cloaked)
    {
        // macOS：没有 DWM Cloak；改外观时靠 Avalonia 自己重绘，不存在「已显示但没画」的中间态
        if (OperatingSystem.IsMacOS()) return;

        if (hwnd == nint.Zero) return;
        var v = cloaked ? 1 : 0;
        try { DesktopNative.DwmSetWindowAttribute(hwnd, DesktopNative.DWMWA_CLOAK, ref v, sizeof(int)); }
        catch { }
    }

    /// <summary>
    /// 圆角裁切：radiusDip ≤ 0 表示恢复整窗矩形。
    /// 这是分区窗的主路径 —— RGN 能连 ACCENT 磨砂一起裁掉（角部直接露壁纸），
    /// 而 DWM 圆角（ROUND + thickframe）虽然也裁得住，但必然带一层约 20px 的系统阴影，桌面小部件上很显脏。
    /// </summary>
    public static void RoundCorners(nint hwnd, int radiusDip)
    {
        // macOS：圆角不用窗口区域（RGN）裁，而是 XAML 里直接写 CornerRadius —— 交给 Avalonia 合成器画，
        // 角上不会漏出壁纸，也没有 Windows 那种「圆角自带系统阴影」的副作用
        if (OperatingSystem.IsMacOS()) return;

        if (hwnd == nint.Zero || !DesktopNative.IsWindow(hwnd)) return;

        if (radiusDip <= 0)
        {
            DesktopNative.SetWindowRgn(hwnd, nint.Zero, false);
            return;
        }

        // 只有真要设区域时才需要把 NOREDIRECTIONBITMAP 清掉（Avalonia 合成层不吃 RGN）
        StripNoRedirection(hwnd);

        if (!DesktopNative.GetWindowRect(hwnd, out var r)) return;
        var w = r.Right - r.Left;
        var h = r.Bottom - r.Top;
        if (w <= 0 || h <= 0) return;

        // CornerRadius 是 DIP，Region 要物理像素
        double scale = 1.0;
        try
        {
            var dpi = DesktopNative.GetDpiForWindow(hwnd);
            if (dpi >= 96) scale = dpi / 96.0;
        }
        catch { }

        var rad = Math.Max(2, (int)Math.Round(radiusDip * scale));
        rad = Math.Min(rad, Math.Min(w, h) / 2);

        var rgn = DesktopNative.CreateRoundRectRgn(0, 0, w + 1, h + 1, rad * 2, rad * 2);
        if (rgn == nint.Zero) return;
        // 成功后 Region 所有权归系统，不能再 DeleteObject
        if (DesktopNative.SetWindowRgn(hwnd, rgn, true) == 0)
            DesktopNative.DeleteObject(rgn);
    }

    /// <summary>关闭 Win11 的系统阴影 / 描边（ROUND 状态渲染过的阴影会粘滞，这里先把阴影侧全部关死）。</summary>
    public static void SuppressSystemShadow(nint hwnd)
    {
        // macOS 没有系统阴影这套东西：卡片阴影由 XAML 的 BoxShadow 自己画，形状可控
        if (OperatingSystem.IsMacOS()) return;

        if (hwnd == nint.Zero) return;
        var nc = DesktopNative.DWMNCRP_DISABLED;
        DesktopNative.DwmSetWindowAttribute(hwnd, DesktopNative.DWMWA_NCRENDERING_POLICY, ref nc, sizeof(int));
        var none = unchecked((int)0xFFFFFFFE); // DWMWA_COLOR_NONE
        DesktopNative.DwmSetWindowAttribute(hwnd, DesktopNative.DWMWA_BORDER_COLOR, ref none, sizeof(int));
        var margins = default(DesktopNative.MARGINS);
        DesktopNative.DwmExtendFrameIntoClientArea(hwnd, ref margins);
    }

    /// <summary>关闭 Win11 的系统圆角/描边（会跟 RGN 打架，露出一圈亮边）。</summary>
    public static void KillSystemFrame(nint hwnd)
    {
        // macOS：系统没有窗口圆角/描边概念，SystemDecorations=None 已经够了
        if (OperatingSystem.IsMacOS()) return;

        if (hwnd == nint.Zero) return;
        var corner = DesktopNative.DWMWCP_DONOTROUND;
        DesktopNative.DwmSetWindowAttribute(hwnd, DesktopNative.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        SuppressSystemShadow(hwnd);
    }

    /// <summary>
    /// 拖动 / 拉伸期间是否改用「降载」路径（摘掉磨砂与投影、宿主窗口原地不动，松手再补回来）。
    ///
    /// 桌面组件每跟手一帧都要把玻璃宿主 SetWindowPos 一次，而宿主带 HostBackdropBrush：
    /// 每挪一次 DWM 就丢掉旧采样、重采背景并把高斯模糊 + 两层投影重跑一遍。Win11 的合成链路
    /// 吃得下这份开销，Win10 上同样的链路就成了肉眼可见的发涩 / 掉帧（同为拖拽，普通窗口不带
    /// 这层玻璃，所以「拖别的没事」）。这里只在 Win10（无 DWMWCP_ROUND 的那一代合成器）降载。
    ///
    /// 环境变量 <c>MIHOMEHUB_DRAG_LITE=1/0</c> 可强制开关：Win11 上复现、或在 Win10 上关掉验证对照。
    /// </summary>
    public static bool DragLite
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("MIHOMEHUB_DRAG_LITE");
            if (env is "1" or "true" or "on") return true;
            if (env is "0" or "false" or "off") return false;
            return !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);
        }
    }

    /// <summary>
    /// 让 DWM 收角。这是「窗口级 ACCENT 磨砂 + 圆角」唯一有效的组合：
    /// RGN 能裁住 Avalonia 的内容，却裁不住 DWM 铺满窗口矩形的模糊（实测 rgnComplexity=3 仍在，
    /// 四角依旧是方的），只有 DWM 的窗口形状会连磨砂一起裁。
    /// 系统阴影另行用 SuppressSystemShadow 关掉；Win10（无 DWMWCP_ROUND）返回 false 由调用方回退 RGN。
    /// </summary>
    public static bool RoundByDwm(nint hwnd)
    {
        // macOS：没有 DWM 圆角；圆角由 XAML CornerRadius 负责，这里如实返回「没做」
        if (OperatingSystem.IsMacOS()) return false;

        if (hwnd == nint.Zero || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return false;
        var corner = DesktopNative.DWMWCP_ROUND;
        return DesktopNative.DwmSetWindowAttribute(hwnd, DesktopNative.DWMWA_WINDOW_CORNER_PREFERENCE,
            ref corner, sizeof(int)) == 0;
    }

    /// <summary>
    /// 窗口级亚克力磨砂（ACCENT blur-behind）。与 Avalonia 合成模式无关，
    /// 是分层透明窗上唯一可靠的「毛玻璃」路径。
    /// <para>
    /// Win10 只走 <c>ACCENT_ENABLE_BLURBEHIND</c>（老的高斯模糊档）：
    /// 亚克力档 <c>ACRYLICBLURBEHIND</c> 在 Win10 上有一处老毛病 —— 窗口被拉伸 / 缩放之后
    /// DWM 那张缓存纹理不再按新矩形更新，整块底色直接变纯黑，要等窗口最大化（或系统重建
    /// 一次表面）才回来，跟用户反馈的「不拖到最大就是纯黑」完全对得上；模糊档没有这层缓存，
    /// 跟着窗口矩形实时重算，拖动、缩放全程都在。
    /// </para>
    /// </summary>
    public static bool ApplyAcrylic(nint hwnd, Color tint, double tintOpacity)
    {
        // macOS 没有 ACCENT blur-behind：磨砂改用 Avalonia 的 TransparencyLevelHint = AcrylicBlur
        // （macOS 后端映射成 NSVisualEffectView 的 Blur 模式），色调仍由 XAML 里的 Background 决定。
        // 这里返回 false，表示「这一层没做」，调用方不要再指望它出效果。
        if (OperatingSystem.IsMacOS() || !AccentFallbackSupported) return false;

        if (hwnd == nint.Zero) return false;
        try
        {
            // GradientColor 是 AABBGGRR（与 0xAARRGGBB 相反）
            var a = (byte)Math.Clamp((int)Math.Round(255 * tintOpacity), 0, 255);
            var color = (uint)((a << 24) | (tint.B << 16) | (tint.G << 8) | tint.R);
            // Win10：模糊档（GradientColor 在这一档不参与着色，底色仍由卡面自己那层半透明画刷压）
            if (!HostBackdropSupported)
                return ApplyAccent(hwnd, DesktopNative.ACCENT_ENABLE_BLURBEHIND, color);
            return ApplyAccent(hwnd, DesktopNative.ACCENT_ENABLE_ACRYLICBLURBEHIND, color)
                   || ApplyAccent(hwnd, DesktopNative.ACCENT_ENABLE_BLURBEHIND, color);
        }
        catch
        {
            return false;
        }
    }

    public static void ClearAcrylic(nint hwnd)
    {
        // macOS：磨砂是 Avalonia 的 TransparencyLevelHint，撤掉靠把 hint 改回 Transparent（分区窗那边做）
        if (OperatingSystem.IsMacOS()) return;

        if (hwnd == nint.Zero) return;
        try { ApplyAccent(hwnd, 0, 0); } catch { }
    }

    private static bool ApplyAccent(nint hwnd, int state, uint gradient)
    {
        var accent = new DesktopNative.AccentPolicy
        {
            AccentState = state,
            AccentFlags = 0,
            GradientColor = unchecked((int)gradient)
        };

        var size = System.Runtime.InteropServices.Marshal.SizeOf<DesktopNative.AccentPolicy>();
        var data = new DesktopNative.WindowCompositionAttributeData
        {
            Attribute = DesktopNative.WCA_ACCENT_POLICY,
            SizeOfData = size,
            Data = System.Runtime.InteropServices.Marshal.AllocHGlobal(size)
        };
        try
        {
            System.Runtime.InteropServices.Marshal.StructureToPtr(accent, data.Data, false);
            return DesktopNative.SetWindowCompositionAttribute(hwnd, ref data);
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(data.Data);
        }
    }

    /// <summary>
    /// 主动要一帧：贴桌面窗用 IsVisible 隐藏后重新显示，Avalonia 认为内容没变就不再 present，
    /// 于是 Win32 查什么都是「已显示」、屏上却一像素没有。1px 抖动拿一次真 WM_SIZE。
    /// </summary>
    public static void ForcePresent(nint hwnd)
    {
        // macOS：Avalonia 每次内容变化都会自己 present，没有「已显示但屏上一像素没有」这个毛病
        if (OperatingSystem.IsMacOS()) return;

        if (hwnd == nint.Zero || !DesktopNative.IsWindow(hwnd)) return;
        DesktopNative.InvalidateRect(hwnd, nint.Zero, false);
        if (!DesktopNative.GetWindowRect(hwnd, out var r)) return;
        var w = Math.Max(1, r.Right - r.Left);
        var h = Math.Max(1, r.Bottom - r.Top);
        const uint flags = DesktopNative.SWP_NOMOVE | DesktopNative.SWP_NOZORDER
                           | DesktopNative.SWP_NOACTIVATE | DesktopNative.SWP_NOSENDCHANGING;
        DesktopNative.SetWindowPos(hwnd, nint.Zero, 0, 0, w, Math.Max(1, h - 1), flags);
        DesktopNative.SetWindowPos(hwnd, nint.Zero, 0, 0, w, h, flags);
    }

    /// <summary>
    /// 把刚生成的这一帧推出去，**不动窗口尺寸**。
    /// <para>
    /// 与 <see cref="ForcePresent"/> 的区别：那个靠「高度 -1px 再还原」拿一帧真 WM_SIZE，
    /// 开机 settle 阶段用户看不见，用来救「已显示但屏上一像素没有」；但把它用在拖滑杆这种
    /// 连续变更上，窗口每次都会真缩 1px 再弹回，内容跟着重排 —— 肉眼就是整块分区在抖。
    /// 这里改成标记 frame 无效 + 等 DWM 合成，几何不动，画面不跳。
    /// </para>
    /// </summary>
    public static void NudgePresent(nint hwnd)
    {
        // macOS：同上，Avalonia 自己管合成调度
        if (OperatingSystem.IsMacOS()) return;

        if (hwnd == nint.Zero || !DesktopNative.IsWindow(hwnd)) return;
        DesktopNative.RedrawWindow(hwnd, nint.Zero, nint.Zero,
            DesktopNative.RDW_INVALIDATE | DesktopNative.RDW_FRAME
            | DesktopNative.RDW_ALLCHILDREN | DesktopNative.RDW_UPDATENOW);

        // 默认不再 DwmFlush：它会同步等合成器出下一帧，合成器一旦被拖住就变成无界等待，
        // 而这段代码是在窗口消息触发的路径上跑的（切主题、改外观、推帧都走它）。
        // 不 flush 只是晚一个刷新周期上屏（约 16ms），不会少画。要复现旧行为设 MIHOMEHUB_DWMFLUSH=1。
        if (FlushOnPresent)
        {
            try { DesktopNative.DwmFlush(); } catch { }
        }
    }

    /// <summary>是否在推帧后同步等合成器（旧行为）。默认关。</summary>
    public static readonly bool FlushOnPresent =
        Environment.GetEnvironmentVariable("MIHOMEHUB_DWMFLUSH") is "1" or "true" or "on";

    /// <summary>虚拟桌面矩形（多屏按逻辑坐标拼接）。</summary>
    public static (int X, int Y, int Width, int Height) VirtualScreen()
    {
        // macOS：没有 GetSystemMetrics，用 MacOsDisplay.All() 的各屏 Bounds 求并集
        // （MacOsDisplay 按 CGDisplay 的全局坐标给 Bounds，和 Avalonia 的屏幕坐标系一致）
        if (OperatingSystem.IsMacOS())
        {
            var screens = MacOsDisplay.All();
            if (screens.Count == 0) return (0, 0, 1, 1);

            int minX = int.MaxValue, minY = int.MaxValue;
            int maxX = int.MinValue, maxY = int.MinValue;
            foreach (var screen in screens)
            {
                var b = screen.Bounds;
                minX = Math.Min(minX, b.X);
                minY = Math.Min(minY, b.Y);
                maxX = Math.Max(maxX, b.X + b.Width);
                maxY = Math.Max(maxY, b.Y + b.Height);
            }

            return (minX, minY, Math.Max(1, maxX - minX), Math.Max(1, maxY - minY));
        }

        return (DesktopNative.GetSystemMetrics(DesktopNative.SM_XVIRTUALSCREEN),
            DesktopNative.GetSystemMetrics(DesktopNative.SM_YVIRTUALSCREEN),
            Math.Max(1, DesktopNative.GetSystemMetrics(DesktopNative.SM_CXVIRTUALSCREEN)),
            Math.Max(1, DesktopNative.GetSystemMetrics(DesktopNative.SM_CYVIRTUALSCREEN)));
    }
}
