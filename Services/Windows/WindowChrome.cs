// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.Services.Windows;

/// <summary>
/// 独立顶层窗口的「无系统外框」窗口 chrome（自定义窗体路线 B：大圆角 + 全自绘轮廓，不做毛玻璃）。
///
/// 两条线必须同时守住，缺一条系统窗体就会在窗口状态变化后叠回自绘圆角上：
/// 1. DWM：DONOTROUND + NCRENDERING_POLICY=DISABLED + BORDER_COLOR=NONE（管「DWM 画不画」）；
/// 2. 样式位：清 CAPTION/BORDER/DLGFRAME 与 EX 的 DLGMODALFRAME/CLIENTEDGE（管「Win32 画不画」）。
/// Avalonia 在最小化 / 还原等状态变化后会重算窗口样式，把 frame 位算回来，所以调用方需要持续自愈
/// （见 <see cref="NeedsRepair"/> + Controls.CustomWindow 的看门狗）。
///
/// ⚠️ DWMNCRP_DISABLED 是 1，不是 0（0 = USEWINDOWSTYLE，等于没关）。
/// ⚠️ FRAMECHANGED 会重算非客户区并重置描边色，所以 BORDER_COLOR=NONE 必须最后补。
/// </summary>
internal static class WindowChrome
{
    /// <summary>Win32 负责画标题栏 / 细边框 / 粗边框的样式位（DWM 属性管不到它们）。</summary>
    public const uint SystemFrameStyleMask =
        DesktopNative.WS_CAPTION | DesktopNative.WS_BORDER | DesktopNative.WS_DLGFRAME;

    /// <summary>
    /// Win32 负责画各种窗口边缘的扩展样式位。
    /// ⚠️ 不含 WS_EX_WINDOWEDGE：它是 WS_THICKFRAME 的附属位，系统在非客户区重算时会自己补回来
    /// （实测无错误、写不进去），而它只在系统绘制非客户区时才有意义 —— 本路线已把 NCRENDERING 关掉，
    /// 留着它不会有任何可见边框。把它算进「需要修」只会让看门狗永远判脏、每 500ms 空转一次 FRAMECHANGED。
    /// </summary>
    public const uint SystemFrameExStyleMask =
        DesktopNative.WS_EX_DLGMODALFRAME | DesktopNative.WS_EX_CLIENTEDGE;

    /// <summary>是否还有需要压下去的「系统窗体」痕迹；全绿时返回 false，调用方可直接空转。</summary>
    public static bool NeedsRepair(nint hwnd, bool resizable)
    {
        // 非 Windows 平台没有 Win32 样式位/DWM，永远不需要修
        if (!OperatingSystem.IsWindows()) return false;
        if (NeedsStyleRepair(hwnd, resizable)) return true;

        var ncRendering = 0;
        if (DesktopNative.DwmGetWindowAttribute(hwnd, DesktopNative.DWMWA_NCRENDERING_ENABLED,
                out ncRendering, sizeof(int)) >= 0 && ncRendering != 0)
            return true;

        return false;
    }

    /// <summary>
    /// 只看 Win32 样式位脏没脏，不碰 DWM。纯 user32、几微秒，可以在窗口消息处理里直接调用。
    /// </summary>
    public static bool NeedsStyleRepair(nint hwnd, bool resizable)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (hwnd == nint.Zero || !DesktopNative.IsWindow(hwnd)) return false;

        var style = (uint)DesktopNative.GetWindowLongPtr(hwnd, DesktopNative.GWL_STYLE);
        var ex = (uint)DesktopNative.GetWindowLongPtr(hwnd, DesktopNative.GWL_EXSTYLE);

        if ((style & SystemFrameStyleMask) != 0) return true;
        if ((ex & SystemFrameExStyleMask) != 0) return true;

        // 缩放依赖 WS_THICKFRAME；它本身不画 frame，只是 SC_SIZE 的前置条件。
        var hasThickFrame = (style & DesktopNative.WS_THICKFRAME) != 0;
        return resizable != hasThickFrame;
    }

    /// <summary>
    /// 只压 Win32 样式位：不调 DWM、不做 FRAMECHANGED，几微秒就能返回。
    ///
    /// 之所以单独拆出来：`WM_SIZE` / `WM_WINDOWPOSCHANGED` 里必须**当场**把 CAPTION/BORDER 位清掉，
    /// 否则这一帧的渲染会先看到系统标题栏（Background 优先级的补投递比渲染晚）；
    /// 但同一时刻**绝不能**顺手调 DWM —— 这两个消息就是 DWM 合成流程发过来的，反向调它会互等。
    /// </summary>
    /// <returns>样式位是否真的被改过（调用方据此决定要不要 FRAMECHANGED）。</returns>
    public static bool EnsureStyles(nint hwnd, bool resizable)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (hwnd == nint.Zero || !DesktopNative.IsWindow(hwnd)) return false;

        var style = (uint)DesktopNative.GetWindowLongPtr(hwnd, DesktopNative.GWL_STYLE);
        var ex = (uint)DesktopNative.GetWindowLongPtr(hwnd, DesktopNative.GWL_EXSTYLE);

        var nextStyle = style & ~SystemFrameStyleMask;
        if (resizable) nextStyle |= DesktopNative.WS_THICKFRAME;
        else nextStyle &= ~DesktopNative.WS_THICKFRAME;
        // WS_SYSMENU / MINIMIZEBOX / MAXIMIZEBOX 保留：它们不画 frame，只管 Alt+Space 系统菜单与任务栏行为。

        var styleChanged = nextStyle != style;
        if (styleChanged)
            DesktopNative.SetWindowLongPtr(hwnd, DesktopNative.GWL_STYLE, (nint)nextStyle);

        var nextEx = ex & ~SystemFrameExStyleMask;
        var exChanged = nextEx != ex;
        if (exChanged)
            DesktopNative.SetWindowLongPtr(hwnd, DesktopNative.GWL_EXSTYLE, (nint)nextEx);

        return styleChanged || exChanged;
    }

    /// <summary>
    /// 把窗口压回「无系统外框」。幂等：状态已经正确时只会重写 DWM 属性，不会触发 FRAMECHANGED。
    /// 必须与 <see cref="NeedsRepair"/> 搭配调用，后者为 false 时不要进这里，避免高频空转。
    /// ⚠️ 只能在窗口消息处理**之外**调用（DWM 调用会跨进程）。
    /// </summary>
    public static void EnsureClean(nint hwnd, bool resizable)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (hwnd == nint.Zero || !DesktopNative.IsWindow(hwnd)) return;

        var styleChanged = EnsureStyles(hwnd, resizable);

        // DWM 线：圆角交给我们画，非客户区不渲染，过渡动画关掉（否则最大化/还原会看到 DWM 快照缩放）。
        var corner = DesktopNative.DWMWCP_DONOTROUND;
        DesktopNative.DwmSetWindowAttribute(hwnd, DesktopNative.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        var ncPolicy = DesktopNative.DWMNCRP_DISABLED;
        DesktopNative.DwmSetWindowAttribute(hwnd, DesktopNative.DWMWA_NCRENDERING_POLICY, ref ncPolicy, sizeof(int));
        var transitionsDisabled = 1;
        DesktopNative.DwmSetWindowAttribute(hwnd, DesktopNative.DWMWA_TRANSITIONS_FORCEDISABLED,
            ref transitionsDisabled, sizeof(int));

        // 改过样式位必须让系统重算非客户区；这一步会把描边色重置回系统默认，所以描边最后补。
        if (styleChanged)
            DesktopNative.SetWindowPos(hwnd, nint.Zero, 0, 0, 0, 0,
                DesktopNative.SWP_NOMOVE | DesktopNative.SWP_NOSIZE | DesktopNative.SWP_NOZORDER
                | DesktopNative.SWP_NOOWNERZORDER | DesktopNative.SWP_NOACTIVATE
                | DesktopNative.SWP_FRAMECHANGED);

        var noBorder = unchecked((int)0xFFFFFFFE); // DWMWA_COLOR_NONE
        DesktopNative.DwmSetWindowAttribute(hwnd, DesktopNative.DWMWA_BORDER_COLOR, ref noBorder, sizeof(int));
    }

    /// <summary>
    /// 独立窗体的「去脏边」：把 DWM 那圈系统描边关掉；自绘整张卡片的弹窗顺手收回系统圆角。
    ///
    /// <para>
    /// 这些窗口要么是 <c>SystemDecorations=None</c>（圆角、投影、描边全由 Avalonia 画），要么是
    /// <c>ExtendClientAreaToDecorationsHint</c>（系统外框还在、只是被内容盖住），它们从来没走过
    /// <see cref="EnsureClean"/>，<c>DWMWA_BORDER_COLOR</c> 就停在系统默认值 ——
    /// Win11 拿壁纸去饱和调出 1px 灰边，壁纸越鲜艳这圈越脏，窗边看起来像糊了一条灰线。
    /// </para>
    ///
    /// <para>
    /// 只有自绘卡片窗才收 <c>DWMWCP_ROUND</c>：ROUND 本身会顺带要一圈系统阴影（贴桌面的小卡片上很显脏），
    /// 而它的圆角本来就在透明留白里、收不收都一样；独立画面窗要靠 ROUND 收那 8 DIP 圆角，动了会变直角。
    /// </para>
    /// </summary>
    /// <param name="selfDrawn">整张卡片自绘（<c>SystemDecorations=None</c>）时传 true。</param>
    public static void ApplyStandaloneChrome(nint hwnd, bool selfDrawn)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (hwnd == nint.Zero || !DesktopNative.IsWindow(hwnd)) return;

        if (selfDrawn)
        {
            var corner = DesktopNative.DWMWCP_DONOTROUND;
            DesktopNative.DwmSetWindowAttribute(hwnd, DesktopNative.DWMWA_WINDOW_CORNER_PREFERENCE,
                ref corner, sizeof(int));
        }

        // 描边一律不要：这圈线由 DWM 拿壁纸去饱和合成，给它什么颜色出来都是发灰的脏边
        // （给它主窗的 WindowLineBrush 也一样）。所有独立窗的「窗口边」都改由自绘 1px 线来画：
        // 弹窗画在卡片上，画面窗画在窗口最外层。
        var noBorder = DesktopNative.DWMWA_COLOR_NONE;
        DesktopNative.DwmSetWindowAttribute(hwnd, DesktopNative.DWMWA_BORDER_COLOR, ref noBorder, sizeof(int));
    }

    /// <summary>
    /// 描边色会被 <c>SetWindowPos(SWP_FRAMECHANGED)</c> 重算非客户区时重置回系统默认，
    /// 而 Avalonia 在换状态（最大化 / 最小化还原 / 扩展客户区重排）时可能来这么一次。
    /// 所以统一排到本轮消息处理之后再补，绝不在 <c>WM_SIZE</c> 的调用栈里反向调 DWM。
    /// </summary>
    public static void RequestStandaloneChrome(nint hwnd, bool selfDrawn)
    {
        if (!OperatingSystem.IsWindows() || hwnd == nint.Zero) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => ApplyStandaloneChrome(hwnd, selfDrawn),
            Avalonia.Threading.DispatcherPriority.Background);
    }
}
