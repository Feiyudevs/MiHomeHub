// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using MiHomeHub.Services;
using MiHomeHub.Services.Windows;
using MiHomeHub.Widgets;

namespace MiHomeHub.Controls;

/// <summary>
/// 自定义窗体基类：无边框 + 大圆角 + 自绘描边；投影可交给独立影子窗（<see cref="UseShadowHost"/>）。
///
/// 分工：
/// 1. 本类负责「窗口级」——透明分层窗、DWM 退出非客户区、清 Win32 frame 样式位、状态变化后持续自愈，
///    以及把边缘缩放热区放在卡片边缘、卡片外的透明区穿透。
/// 2. 派生窗体负责「内容级」。三层 Border 的现成实现见 <see cref="SurfaceWindow"/>（投影层 / 外形层 /
///    裁剪层 + 正文宿主），普通窗口直接继承它即可；需要特殊外观时才自己按同一分工重写。
///    投影层在传统模式（<see cref="UseShadowHost"/> = false）下是 <see cref="SurfaceWindow"/> 里的兄弟 Border，
///    Margin 走 <see cref="EffectiveShadowMargin"/>；影子窗模式（<see cref="UseShadowHost"/> = true）下客户区 == 卡片，
///    投影归零并交给独立影子窗。
///
/// 最大化（含自行实现的「铺满工作区」）时圆角必须一起归零，否则四角会露出桌面。
/// </summary>
public class CustomWindow : Window
{
    private nint _hwnd;
    private nint _oldWndProc;
    private nint _wndProcPtr;
    private DesktopNative.WndProcDelegate? _wndProcDelegate;   // ★ 必须字段持有，GC 后就是野指针
    private DispatcherTimer? _watchdog;
    private readonly List<IDisposable> _delayedRepairs = new();
    private bool _repairing;
    private bool _repairPosted;
    private bool _surfaceMaximized;
    private PixelRect? _lastNormalOuter;
    /// <summary>
    /// 自定义最大化 / 还原时钉死的外层矩形：置位后任何 WM_WINDOWPOSCHANGING 都被改写成它。
    /// Avalonia 设 Position / Width / Height 时各自会算一遍「客户区 + WS_THICKFRAME 缩放边」并真的动窗口，
    /// 一次最大化因此会依次出现「先搬位置 → 再撑大 → 再被钉回来」好几帧，用户看到的就是跳一下。
    /// 几何由 <see cref="SetSurfaceBounds"/> 一次写完，剩下的重算一律按同一矩形吞掉。
    /// </summary>
    private PixelRect? _pinnedOuter;

    // 独立影子窗：主窗客户区 == 卡片，投影由另一个顶层窗承载。
    // 几何 / Z 序 / 显隐都在本类的 WndProc 与看门狗里同步，派生窗不用管。
    private ShadowWindow? _shadowWindow;
    private nint _shadowHwnd;
    private bool _shadowRepinPending;
    private bool _shadowRepinCircuitOpen;
    private int _shadowRepinFailures;
    private bool _shadowRepinning;

    /// <summary>主窗正在入场：影子窗这次上屏先保持全透明，等卡片开始淡入时再一起亮起来。</summary>
    private bool _shadowEntrancePending;

    // ---- 主窗毛玻璃（基础版）----
    // 可选的背景磨砂宿主（Zonex.Glass.dll 实时采样 + 20px 圆角裁剪），独立顶层窗、贴在主窗正下方；
    // 影子窗顺着它再往下排：主窗 → 玻璃宿主 → 影子窗。默认不开，派生窗设 UseGlassBackdrop = true 才挂。
    private GlassBackdropHost? _glassHost;
    private bool _glassAttachTried;
    private bool _glassActive;
    // 已经按「磨砂不生效」通知过派生窗：避免每拍同步失败都重复刷一遍实色画刷
    private bool _glassInactiveNotified;
    // 磨砂挂不上时的原因（相同原因只记一次日志）与下一次自动重试时间
    private string _glassUnavailableReason = "";
    private long _nextGlassRetryAt;
    private const float GlassHostBlurDip = 32f;

    // 开合过渡动画期间卡片的视觉缩放（1 = 正常铺满窗口）与缩放锚点。
    // 玻璃宿主是独立顶层窗，卡片用 RenderTransform 缩放时窗口矩形并不变 ——
    // 宿主不跟着缩就会比缩小的卡片大一圈；动画全程按同一锚点 / 比例贴齐。
    private double _glassAnimScale = 1d;
    private double _glassAnimAnchorX = 0.5d;
    private double _glassAnimAnchorY = 0.5d;

    /// <summary>诊断开关：置位后只做首帧压框，不再自愈（见 <see cref="RepairDisabled"/>）。</summary>
    private static bool? _repairDisabled;

    /// <summary>已经记过日志的非标准 WM_GETICON wParam，避免外壳高频轮询把日志刷爆。</summary>
    private static int _loggedOddIconKind = int.MinValue;

    // 系统模态「移动 / 缩放」循环（WM_ENTERSIZEMOVE → WM_EXITSIZEMOVE）。
    // 这期间窗口矩形每帧都在变：任何对几何的改写都会变成肉眼可见的回弹，
    // chrome 修复与普通态记录也必须让路，否则拖动时每个像素都多花一次跨进程调用。
    private bool _inSizeMove;
    private bool _sizeMoveIsResize;
    private PixelRect? _sizeMoveStartOuter;

    /// <summary>卡片圆角（DIP）。必须与派生窗 Border.CornerRadius 用同一个数（卡片刻度见 Themes/WindowTokens.axaml）。</summary>
    public double SurfaceCornerRadius { get; set; } = 20d;

    /// <summary>窗口内留给投影 / 描边的透明留白（DIP）。0 表示不留白（也等于不要自绘投影）。</summary>
    public double ShadowMargin { get; set; } = 34d;

    /// <summary>
    /// 投影改由独立影子窗承载：主窗客户区就是卡片，<see cref="ShadowMargin"/> 只作为影子窗的外扩量。
    /// 默认关闭，只有主窗开启。
    /// </summary>
    public bool UseShadowHost { get; set; }

    /// <summary>
    /// 主窗是否挂一层原生毛玻璃背景（Windows 11 22000+ 且系统开启透明效果时才生效）。
    /// 开启后由派生窗在 <see cref="OnGlassBackdropChanged"/> 里决定外壳底色怎么配合。
    /// </summary>
    public bool UseGlassBackdrop { get; set; }

    /// <summary>
    /// 主窗内容真正要让出的边距：影子窗模式下为 0（客户区 == 卡片）。
    /// 还原落点、画布换算等需要「卡片相对窗口」的地方统一用它，不要直接读 <see cref="ShadowMargin"/>。
    /// </summary>
    public double ContentInset => UseShadowHost ? 0d : ShadowMargin;

    /// <summary>卡片边缘触发缩放的带宽（DIP），落在留白区里，不抢正文点击。</summary>
    public double ResizeBand { get; set; } = 8d;

    /// <summary>是否处于最大化（系统 WindowState.Maximized 或派生窗自己实现的铺满工作区）。</summary>
    public bool IsSurfaceMaximized => _surfaceMaximized || WindowState == WindowState.Maximized;

    /// <summary>
    /// 当前生效的圆角：最大化归零。
    /// macOS 例外 —— 用户反馈「全屏后圆角没了变成直角」，mac 上铺满工作区时仍然保留圆角。
    /// </summary>
    public double EffectiveCornerRadius =>
        IsSurfaceMaximized && !OperatingSystem.IsMacOS() ? 0d : SurfaceCornerRadius;

    /// <summary>
    /// 当前生效的留白：最大化归零。
    /// macOS 上也没有 DWM 那种自带阴影，留白只剩下一圈透明空隙（用户反馈「整个界面外圈有一圈看不见的外框」），
    /// 所以 macOS 直接不留白：卡片贴窗口边，缩放带也跟着贴到窗口边缘。
    /// </summary>
    public double EffectiveShadowMargin =>
        IsSurfaceMaximized || OperatingSystem.IsMacOS() || UseShadowHost ? 0d : ShadowMargin;

    public CustomWindow()
    {
        // 圆角 / 投影全部自绘，系统只需要保持「透明画布」。
        SystemDecorations = SystemDecorations.None;
        Background = Brushes.Transparent;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        // 透明背景下 ClearType 的子像素会算错（文字出现红蓝彩边），统一走灰度抗锯齿。
        RenderOptions.SetTextRenderingMode(this, TextRenderingMode.Antialias);

        // macOS 没有 Win32 命中测试，边缘缩放改走 Avalonia 指针事件（只在 macOS 上挂，
        // Windows 的 WM_NCHITTEST 路径保持原样，互不干扰）。
        if (OperatingSystem.IsMacOS())
        {
            // 指针按下走「隧道」阶段：边缘缩放必须先于子控件拿到事件。
            // 窗口顶边压在自绘标题栏上，标题栏的 PointerPressed 会 BeginMoveDrag（原生拖窗）；
            // 缩放和拖窗同时进行 → 顶边在两个位置之间狂跳（左/右/下边没有标题栏，所以没事）。
            AddHandler(PointerPressedEvent, MacOnPointerPressedTunnel, RoutingStrategies.Tunnel);
            PointerMoved += MacOnPointerMoved;
            PointerReleased += MacOnPointerReleased;
        }

        // shell 激活路径也可能让系统把样式算回来，补一次。
        Activated += (_, _) => Dispatcher.UIThread.Post(RepairNow);
    }

    /// <summary>派生窗自行实现最大化时调用；与系统 WindowState 合并判断，重复调用是空操作。</summary>
    protected void SetSurfaceMaximized(bool maximized)
    {
        if (_surfaceMaximized == maximized) return;
        _surfaceMaximized = maximized;
        // 退出最大化（还原）时窗口几何已经由 RestoreFromMaximize 一次写好，钉框到此结束：
        // 留着它会把之后正常的拖动 / 缩放也一并改回去。
        if (!maximized) _pinnedOuter = null;
        RefreshSurfaceGeometry();
        ScheduleRepair();
    }

    /// <summary>让派生窗重算内容级留白 / 圆角（构造完成、状态变化、最大化切换后调用）。</summary>
    protected void RefreshSurfaceGeometry()
    {
        OnSurfaceGeometryChanged();
        UpdateShadowChrome();
    }

    /// <summary>
    /// 立即把系统外框压干净。改窗口几何前先调一次：Avalonia 的 Width/Height 是客户区尺寸，
    /// 样式位一时没压干净的话会被自动加上 frame，外层矩形就会比工作区大一圈。
    /// </summary>
    protected void ApplyWindowChromeNow() => RepairNow();

    /// <summary>
    /// 按物理像素精确铺放窗口（自定义最大化 / 还原用）。无系统非客户区时客户区 == 外层矩形，
    /// 直接钉死外层才能保证「正好铺满工作区」，不受 Avalonia 客户区换算影响。
    /// </summary>
    protected void SetSurfaceBounds(PixelRect bounds)
    {
        // macOS 没有 Win32 外层矩形概念，用 Avalonia 的位置 + 客户区尺寸等价表达
        if (!OperatingSystem.IsWindows())
        {
            // 空矩形会把窗口塌成 0×0，之后平台按最小尺寸回弹会一路把尺寸放大
            if (bounds.Width <= 0 || bounds.Height <= 0) return;
            Position = new PixelPoint(bounds.X, bounds.Y);
            // 同样过上限闸门：外层矩形一旦离谱，平台裁帧后会被当成逻辑点读回来
            Width = Services.WindowSizeLimits.ClampWidth(bounds.Width, 1);
            Height = Services.WindowSizeLimits.ClampHeight(bounds.Height, 1);
            return;
        }

        if (_hwnd == nint.Zero) return;
        // 记成「钉死的外层矩形」：本函数之后，Avalonia 再按 Width/Height 算一遍几何时
        // 会被 WndProc 原样改回这个矩形（见 OnNativeMessage 里的 WM_WINDOWPOSCHANGING）。
        // 否则一次最大化会真的动两三次窗口：先搬位置、再撑大、最后被钉回来，
        // 用户看到的就是「先跳一下再放大」。
        _pinnedOuter = bounds;
        DesktopNative.SetWindowPos(_hwnd, nint.Zero, bounds.X, bounds.Y, bounds.Width, bounds.Height,
            DesktopNative.SWP_NOZORDER | DesktopNative.SWP_NOOWNERZORDER | DesktopNative.SWP_NOACTIVATE);
    }

    /// <summary>是否处于系统模态的移动 / 缩放循环里（用户正按住标题栏或边框拖动）。</summary>
    protected bool IsInSizeMove => _inSizeMove;

    /// <summary>
    /// 派生窗自己搬窗口（不走系统的模态移动循环）时调用：让 WndProc 从这一拍起按「用户正在拖」对待 ——
    /// 不钉几何、不做每帧 chrome 修复，松手时由 <see cref="EndManualMove"/> 补一次。
    /// 系统循环被 Avalonia 的 BeginMoveDrag 用坏之后（拖最大化窗口时抓取点会错位），拖动改由派生窗自己算。
    /// </summary>
    protected void BeginManualMove()
    {
        if (_inSizeMove) return;
        _inSizeMove = true;
        _sizeMoveIsResize = false;
        _sizeMoveStartOuter = null;
        _pinnedOuter = null;   // 用户自己动手了，之前钉的矩形作废
    }

    /// <summary>自己搬窗口结束：补上拖动期间让路的 chrome 修复，通知派生窗补记最终落位。</summary>
    protected void EndManualMove()
    {
        if (!_inSizeMove) return;
        _inSizeMove = false;
        _sizeMoveIsResize = false;
        _sizeMoveStartOuter = null;
        if (_hwnd != nint.Zero)
        {
            RememberNormalOuter(_hwnd);
            if (!_repairing && WindowChrome.NeedsStyleRepair(_hwnd, CanResize))
                WindowChrome.EnsureStyles(_hwnd, CanResize);
            RequestRepair();
        }
        // 拖动期间只让 FollowShadow 跟几何；松手补一次位置 / 显隐 / Z 序对账。
        SyncGlassHost();
        try { _glassHost?.ReassertHostBackdropBrush(); } catch { /* 重采失败最多磨砂晚一拍 */ }
        SyncShadowAfterMove();
        OnResizeInteractionChanged(false);
    }

    /// <summary>派生窗在这里把 Border 的 Margin / CornerRadius 对齐到 Effective* 值。</summary>
    protected virtual void OnSurfaceGeometryChanged() { }

    /// <summary>
    /// 用户开始 / 结束拖拽缩放（WM_ENTERSIZEMOVE / WM_EXITSIZEMOVE）。
    /// 缩放期间整窗每帧重绘，派生窗可在此临时卸掉大面积特效；纯移动不触发。
    /// </summary>
    protected virtual void OnResizeInteractionChanged(bool resizing) { }

    /// <summary>
    /// 拖边框缩放时命中的边。数值与 Win32 WM_SIZING 的 wParam（WMSZ_* 1~8）一致，
    /// macOS 自绘缩放也按同一套值传进来，派生窗只需要写一套约束逻辑。
    /// </summary>
    protected enum SurfaceResizeEdge
    {
        None = 0,
        Left = 1,
        Right = 2,
        Top = 3,
        TopLeft = 4,
        TopRight = 5,
        Bottom = 6,
        BottomLeft = 7,
        BottomRight = 8,
    }

    /// <summary>
    /// Windows 系统缩放每帧通知：<paramref name="outer"/> 是即将落下的外层窗口矩形（物理像素）。
    /// 派生窗按需改写成约束后的矩形并返回 true（如锁比例 / 限大小）。
    /// </summary>
    protected virtual bool OnSurfaceSizing(nint hwnd, ref PixelRect outer, SurfaceResizeEdge edge) => false;

    /// <summary>
    /// macOS 自绘缩放的约束钩子：<paramref name="width"/> / <paramref name="height"/> 是客户区尺寸（DIP），
    /// <paramref name="x"/> / <paramref name="y"/> 是窗口原点。改写后返回 true。
    /// </summary>
    protected virtual bool OnMacSurfaceSizing(ref double width, ref double height, ref double x, ref double y,
        SurfaceResizeEdge edge) => false;

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        AttachChrome();
        AttachGlassHost();
        AttachShadowHost();
        if (UseShadowHost && OperatingSystem.IsWindows() && _shadowWindow is null)
            DispatcherTimer.RunOnce(() =>
            {
                if (_hwnd != nint.Zero && IsVisible && _shadowWindow is null) AttachShadowHost();
            }, TimeSpan.FromMilliseconds(250));
    }

    /// <summary>
    /// macOS 上的边缘缩放：没有 Win32 命中测试可用，改用 Avalonia 自己的指针事件算。
    /// 与 Windows 版 HitTest 的几何一致（留白 + 带宽），只是坐标系从屏幕换成客户区。
    /// </summary>
    private enum MacResizeEdge { None, Left, Right, Top, Bottom, TopLeft, TopRight, BottomLeft, BottomRight }

    private bool _macResizing;
    private MacResizeEdge _macEdge = MacResizeEdge.None;
    private Point _macPressPoint;          // 按下时的客户区坐标（DIP）
    private PixelPoint _macPressCursor;    // 按下时的系统光标位置（屏幕逻辑点）
    private bool _macHasPressCursor;       // 是否拿到了系统光标位置
    private PixelPoint _macResizeOrigin;   // 按下时的窗口原点（macOS 上是逻辑点）
    private PixelPoint _macAppliedOrigin;  // 上一次拖拽真正写进去的窗口原点
    private double _macResizeStartWidth;
    private double _macResizeStartHeight;

    private void MacOnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!OperatingSystem.IsMacOS()) return;
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed) return;
        var edge = MacResolveEdge(e.GetPosition(this));
        if (edge == MacResizeEdge.None) return;

        _macEdge = edge;
        _macResizing = true;
        // 基准是「按下的那一点」，不是窗口原点：增量必须是这一次的位移，
        // 否则第一次动鼠标就会把尺寸改成「起点尺寸 + 指针在窗口里的偏移」，窗口当场跳一下。
        _macPressPoint = e.GetPosition(this);
        _macResizeOrigin = Position;
        _macAppliedOrigin = Position;
        _macResizeStartWidth = Width;
        _macResizeStartHeight = Height;
        // 系统光标位置：拖拽过程中窗口自己会移动，只有屏幕坐标的差值是稳的。
        _macHasPressCursor = Services.MacOS.MacOsCursor.TryGet(out _macPressCursor);
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    /// <summary>
    /// 隧道阶段的按下处理：只在指针落在窗口边缘的缩放带里才接管，
    /// 其它位置一律放行给子控件（标题栏拖动、按钮点击都靠它）。
    /// </summary>
    private void MacOnPointerPressedTunnel(object? sender, PointerPressedEventArgs e)
    {
        if (!OperatingSystem.IsMacOS()) return;
        if (e.Handled) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (MacResolveEdge(e.GetPosition(this)) == MacResizeEdge.None) return;
        MacOnPointerPressed(sender, e);
    }

    private void MacOnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_macResizing || _macEdge == MacResizeEdge.None)
        {
            // 不在拖拽时也要跟手：指针压到窗口四边就该换成可拖动的光标
            // （用户反馈「四边拖动的时候鼠标并没有变成可拖动样式」）。
            UpdateMacEdgeCursor(e.GetPosition(this));
            return;
        }

        // 位移量不能直接取客户区坐标之差：拖左边 / 上边时窗口自己也在移动，
        // 客户区原点跟着走，指针的相对坐标会跟着反向漂移 —— 越拖越离谱（用户反馈「疯狂抖动」）。
        // 指针在屏幕上的位置才是稳的：系统光标之差就是这一次的真实位移。
        double dx, dy;
        if (_macHasPressCursor && Services.MacOS.MacOsCursor.TryGet(out var cursor))
        {
            dx = cursor.X - _macPressCursor.X;
            dy = cursor.Y - _macPressCursor.Y;
        }
        else
        {
            // 拿不到系统光标（理论上不会发生）时的兜底：客户区差 + 窗口原点变化量。
            var current = e.GetPosition(this);
            dx = (current.X - _macPressPoint.X) + (_macAppliedOrigin.X - _macResizeOrigin.X);
            dy = (current.Y - _macPressPoint.Y) + (_macAppliedOrigin.Y - _macResizeOrigin.Y);
        }

        var minWidth = MinWidth > 0 ? MinWidth : 1;
        var minHeight = MinHeight > 0 ? MinHeight : 1;
        var width = _macResizeStartWidth;
        var height = _macResizeStartHeight;
        var x = (double)_macResizeOrigin.X;
        var y = (double)_macResizeOrigin.Y;

        // 左 / 上边缘：边缘跟手移动，窗口向那一侧让位 —— 宽度变小、起点右移。
        if (_macEdge is MacResizeEdge.Left or MacResizeEdge.TopLeft or MacResizeEdge.BottomLeft)
        {
            width = Math.Max(minWidth, _macResizeStartWidth - dx);
            x = _macResizeOrigin.X + (_macResizeStartWidth - width);
        }
        // 右 / 下边缘：宽度随指针方向变大。
        if (_macEdge is MacResizeEdge.Right or MacResizeEdge.TopRight or MacResizeEdge.BottomRight)
            width = Math.Max(minWidth, _macResizeStartWidth + dx);
        if (_macEdge is MacResizeEdge.Top or MacResizeEdge.TopLeft or MacResizeEdge.TopRight)
        {
            height = Math.Max(minHeight, _macResizeStartHeight - dy);
            y = _macResizeOrigin.Y + (_macResizeStartHeight - height);
        }
        if (_macEdge is MacResizeEdge.Bottom or MacResizeEdge.BottomLeft or MacResizeEdge.BottomRight)
            height = Math.Max(minHeight, _macResizeStartHeight + dy);

        // 上限闸门：窗口一旦被撑到远超屏幕的大小，平台会裁帧、Avalonia 再把物理像素
        // 当逻辑点读回来，尺寸一轮轮放大，最后分配 backing store 失败把进程带走。
        width = Services.WindowSizeLimits.ClampWidth(width, minWidth);
        height = Services.WindowSizeLimits.ClampHeight(height, minHeight);

        // 派生窗约束（如迷你窗锁 16:9、夹上下限）：返回的可能是把宽度改写成比例后的结果，
        // 原点也一起改好让对边保持不动。
        var macEdge = _macEdge switch
        {
            MacResizeEdge.Left => SurfaceResizeEdge.Left,
            MacResizeEdge.Right => SurfaceResizeEdge.Right,
            MacResizeEdge.Top => SurfaceResizeEdge.Top,
            MacResizeEdge.Bottom => SurfaceResizeEdge.Bottom,
            MacResizeEdge.TopLeft => SurfaceResizeEdge.TopLeft,
            MacResizeEdge.TopRight => SurfaceResizeEdge.TopRight,
            MacResizeEdge.BottomLeft => SurfaceResizeEdge.BottomLeft,
            MacResizeEdge.BottomRight => SurfaceResizeEdge.BottomRight,
            _ => SurfaceResizeEdge.None,
        };
        OnMacSurfaceSizing(ref width, ref height, ref x, ref y, macEdge);

        Width = width;
        Height = height;
        var appliedX = (int)Math.Round(x);
        var appliedY = (int)Math.Round(y);
        Position = new PixelPoint(appliedX, appliedY);
        _macAppliedOrigin = new PixelPoint(appliedX, appliedY);
        e.Handled = true;
    }

    private void MacOnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_macResizing) return;
        _macResizing = false;
        _macEdge = MacResizeEdge.None;
        e.Pointer.Capture(null);
        OnResizeInteractionChanged(false);
    }

    private StandardCursorType? _macEdgeCursorType;

    /// <summary>
    /// 按命中的边给出对应的缩放光标。macOS 没有 Win32 的 WM_SETCURSOR，
    /// 指针形状得自己换，否则用户完全看不出「这里可以拖」。
    /// </summary>
    private void UpdateMacEdgeCursor(Point point)
    {
        var edge = MacResolveEdge(point);
        StandardCursorType? wanted = edge switch
        {
            MacResizeEdge.Left or MacResizeEdge.Right => StandardCursorType.SizeWestEast,
            MacResizeEdge.Top or MacResizeEdge.Bottom => StandardCursorType.SizeNorthSouth,
            MacResizeEdge.TopLeft or MacResizeEdge.TopRight
                or MacResizeEdge.BottomLeft or MacResizeEdge.BottomRight => StandardCursorType.SizeAll,
            _ => null,
        };

        if (wanted is null)
        {
            if (_macEdgeCursorType is not null)
            {
                _macEdgeCursorType = null;
                Cursor = null;
            }
            return;
        }

        if (_macEdgeCursorType == wanted.Value) return;
        _macEdgeCursorType = wanted.Value;
        Cursor = new Cursor(wanted.Value);
    }

    /// <summary>按留白 + 带宽判定指针落在哪条边；与 Windows 版 HitTest 的几何一致。</summary>
    private MacResizeEdge MacResolveEdge(Point point)
    {
        var margin = EffectiveShadowMargin;
        var band = Math.Max(ResizeBand, 1d);
        var client = ClientSize;
        if (client.Width <= 0 || client.Height <= 0) return MacResizeEdge.None;
        // 最大化时没有边缘可拖（卡片铺满工作区）。
        if (IsSurfaceMaximized) return MacResizeEdge.None;

        // 卡片是放在客户区里的（RootSurface 的 Margin = margin），
        // 缩放带要贴着卡片边缘，和 Windows 版 HitTest 的几何完全一致：
        //   左边缘在 margin 处，右边缘在 client.Width - margin 处，
        //   带宽 band 骑在边缘上（边缘 -band ~ 边缘 +band）。
        // 之前写成「0 ~ margin+band」整条留白都算边，位置和 Windows 版对不上。
        // macOS 上去掉留白后 margin = 0，缩放带自然落到窗口四边（客户区 0 ~ band）。
        var left = margin;
        var right = client.Width - margin;
        var top = margin;
        var bottom = client.Height - margin;

        var nearLeft = point.X >= left - band && point.X <= left + band;
        var nearRight = point.X >= right - band && point.X <= right + band;
        var nearTop = point.Y >= top - band && point.Y <= top + band;
        var nearBottom = point.Y >= bottom - band && point.Y <= bottom + band;

        if (nearLeft && nearTop) return MacResizeEdge.TopLeft;
        if (nearRight && nearTop) return MacResizeEdge.TopRight;
        if (nearLeft && nearBottom) return MacResizeEdge.BottomLeft;
        if (nearRight && nearBottom) return MacResizeEdge.BottomRight;
        if (nearLeft) return MacResizeEdge.Left;
        if (nearRight) return MacResizeEdge.Right;
        if (nearTop) return MacResizeEdge.Top;
        if (nearBottom) return MacResizeEdge.Bottom;
        return MacResizeEdge.None;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == WindowStateProperty)
        {
            var previous = change.GetOldValue<WindowState>();
            RefreshSurfaceGeometry();
            ScheduleRepair();
            // 必须先 ScheduleRepair（它会清掉所有延时任务），再挂恢复钉框。
            if (previous == WindowState.Minimized && WindowState == WindowState.Normal)
                ScheduleRestorePin();
        }
        else if (change.Property == IsVisibleProperty && IsVisible)
        {
            Dispatcher.UIThread.Post(RepairNow);
        }

        if (change.Property == IsVisibleProperty || change.Property == WindowStateProperty)
            UpdateShadowVisibility();

        // 主窗毛玻璃宿主是独立顶层窗，显隐必须自己跟着主窗走，否则主窗收起/最小化后
        // 桌面上会留下一块空白磨砂。显隐切换后补一次几何/采样同步。
        if (change.Property == IsVisibleProperty)
        {
            if (IsVisible) Dispatcher.UIThread.Post(RetryOrSyncGlassHost, DispatcherPriority.Background);
            else HideGlassHost();
        }
        else if (change.Property == WindowStateProperty)
        {
            if (WindowState == WindowState.Minimized) HideGlassHost();
            else Dispatcher.UIThread.Post(RetryOrSyncGlassHost, DispatcherPriority.Background);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        DisposeGlassHost();
        DetachShadowHost();
        DetachChrome();
        base.OnClosed(e);
    }

    private void AttachChrome()
    {
        // macOS 不走 Win32 窗口子类化：系统外框在 macOS 上本来就是隐藏的（SystemDecorations=None），
        // 圆角与描边由派生窗的 Border 自绘，边缘缩放走指针事件。
        if (!OperatingSystem.IsWindows())
        {
            RefreshSurfaceGeometry();
            return;
        }

        if (_hwnd == nint.Zero)
            _hwnd = TryGetPlatformHandle()?.Handle ?? nint.Zero;
        if (_hwnd == nint.Zero) return;

        InstallWndProc();
        WindowChrome.EnsureClean(_hwnd, CanResize);
        if (RepairDisabled)
        {
            // 诊断模式：只压这一帧，之后不再碰 DWM。用来在少数机器上做 A/B：
            // 关掉自愈以后「点托盘整机卡死」消失，就说明问题出在这条 DWM 自愈链上。
            DesktopLog.Write("chrome repair disabled（no-chrome-repair.off / MIHOMEHUB_NO_CHROME_REPAIR）");
        }
        else
        {
            StartWatchdog();
        }
        RefreshSurfaceGeometry();
    }

    private void DetachChrome()
    {
        _watchdog?.Stop();
        _watchdog = null;

        foreach (var repair in _delayedRepairs) repair.Dispose();
        _delayedRepairs.Clear();

        // 先摘链再放委托引用（顺序反了窗口下次收消息就是野指针）。
        RestoreWndProc();
        _wndProcDelegate = null;
        _hwnd = nint.Zero;
    }

    /// <summary>
    /// 状态变化后多档兜底：0ms（下一轮 Dispatcher，Avalonia 重算样式正好在这之后）+ 60/300/900ms。
    /// 这里绝不 cloak —— 「藏一下窗口」本身就是一次可见闪烁。
    /// </summary>
    private void ScheduleRepair()
    {
        if (_hwnd == nint.Zero) return;

        Dispatcher.UIThread.Post(RepairNow, DispatcherPriority.Background);

        foreach (var repair in _delayedRepairs) repair.Dispose();
        _delayedRepairs.Clear();
        foreach (var delay in new[] { 60, 300, 900 })
            _delayedRepairs.Add(DispatcherTimer.RunOnce(RepairNow, TimeSpan.FromMilliseconds(delay)));
    }

    private void StartWatchdog()
    {
        _watchdog ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _watchdog.Tick -= OnWatchdogTick;
        _watchdog.Tick += OnWatchdogTick;
        _watchdog.Start();
    }

    private void OnWatchdogTick(object? sender, EventArgs e)
    {
        EnsureWndProc();   // Avalonia 可能在状态变化时重装 WndProc，重新接上
        // 收进托盘 / 最小化时连 DWM 查询都不要做：这条看门狗是每 500ms 一次的后台动作，
        // 窗口不可见时它唯一的作用就是在坏掉的 DWM 上反复试探。
        if (!IsVisible || WindowState == WindowState.Minimized) return;
        RepairNow();
        SyncShadowAfterMove();
        // 毛玻璃宿主每拍对账：owner 组 / Z 序 / 几何被系统改过时 500ms 内自愈
        //（启动阶段主窗的任务栏属性切换会把宿主留在旧的 owned 组里，只靠事件可能等不到下一次同步）。
        if (UseGlassBackdrop)
        {
            if (_glassHost is not null) SyncGlassHost();
            else TryRetryGlassHost();
        }
    }

    /// <summary>
    /// 诊断用：完全关掉窗框自愈（环境变量 MIHOMEHUB_NO_CHROME_REPAIR=1，或数据目录放一个
    /// no-chrome-repair.off）。只在极少数机器上「点托盘就整机卡死」时用来做 A/B 定位，
    /// 关掉后状态变化仍可能让系统外框短暂露出来，不能当常规配置。
    /// </summary>
    private static bool RepairDisabled
    {
        get
        {
            if (_repairDisabled is { } known) return known;

            var disabled = Environment.GetEnvironmentVariable("MIHOMEHUB_NO_CHROME_REPAIR") is "1" or "true" or "on";
            if (!disabled)
            {
                try { disabled = File.Exists(Path.Combine(AppPaths.Dir, "no-chrome-repair.off")); }
                catch { /* 读不到数据目录就当没开 */ }
            }

            _repairDisabled = disabled;
            return disabled;
        }
    }

    /// <summary>
    /// 把「压一遍窗口外框」排到本轮消息处理完之后再做。
    ///
    /// ⚠️ 绝不能在 WndProc 里直接同步调 DWM：WM_SIZE / WM_WINDOWPOSCHANGED 本身就是 DWM
    /// 合成流程发过来的，此时再回调 DwmGetWindowAttribute / DwmSetWindowAttribute，
    /// 就是在 DWM 握着这个窗口的合成锁时反向等它。绝大多数机器上锁早放开了，几微秒就返回；
    /// 但个别机器（DWM 被第三方任务栏/美化工具挂过钩子、远程桌面或虚拟机里的软件合成、
    /// 老显卡驱动）上锁会一直握到这次合成结束 —— 界面线程就卡在这里，
    /// 而 DWM 又在等界面线程，整台机器的画面一起停住（用户看到的就是「点一下托盘整机卡死」）。
    /// </summary>
    private void RequestRepair()
    {
        if (RepairDisabled || _repairPosted) return;
        _repairPosted = true;
        Dispatcher.UIThread.Post(() =>
        {
            _repairPosted = false;
            RepairNow();
        }, DispatcherPriority.Background);
    }

    private void RepairNow()
    {
        if (RepairDisabled) return;
        if (_hwnd == nint.Zero || _repairing) return;
        // 收进托盘 / 最小化时不做任何 DWM 调用：看不见的窗口没有外框要修，
        // 这时候去调 DWM 只会把风险留在后台（重新显示时 OnPropertyChanged / Activated 会补一次）。
        if (!IsVisible || WindowState == WindowState.Minimized) return;
        // 用户正拖着窗口：DWM 修复每帧都做的话，拖起来就是一顿一顿的，松手后补一次即可。
        if (_inSizeMove) return;
        if (!DesktopNative.IsWindow(_hwnd)) return;
        if (!WindowChrome.NeedsRepair(_hwnd, CanResize)) return; // 全绿 → 空操作

        _repairing = true;
        RuntimeDiagnostics.Phase("chrome.repair");
        try
        {
            WindowChrome.EnsureClean(_hwnd, CanResize);
            // 外框清理会带 FRAMECHANGED，DWM 可能顺手停掉宿主背景采样，补重申一次。
            if (_glassHost is not null) _glassHost.ReassertHostBackdropBrush();
        }
        finally
        {
            _repairing = false;
            RuntimeDiagnostics.Phase("idle");
        }
    }

    private void InstallWndProc()
    {
        if (_hwnd == nint.Zero || _wndProcDelegate != null) return;

        _wndProcDelegate = OnNativeMessage;
        _wndProcPtr = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate);
        _oldWndProc = DesktopNative.GetWindowLongPtr(_hwnd, DesktopNative.GWL_WNDPROC);
        DesktopNative.SetWindowLongPtr(_hwnd, DesktopNative.GWL_WNDPROC, _wndProcPtr);
    }

    /// <summary>Avalonia 若重装过 WndProc，原样接回去；避免链到自己无限递归。</summary>
    private void EnsureWndProc()
    {
        if (_hwnd == nint.Zero || _wndProcDelegate == null) return;
        var current = DesktopNative.GetWindowLongPtr(_hwnd, DesktopNative.GWL_WNDPROC);
        if (current == _wndProcPtr || current == nint.Zero) return;
        _oldWndProc = current;
        DesktopNative.SetWindowLongPtr(_hwnd, DesktopNative.GWL_WNDPROC, _wndProcPtr);
    }

    private void RestoreWndProc()
    {
        if (_hwnd != nint.Zero && _oldWndProc != nint.Zero && _wndProcDelegate != null)
        {
            var current = DesktopNative.GetWindowLongPtr(_hwnd, DesktopNative.GWL_WNDPROC);
            if (current == _wndProcPtr)
                DesktopNative.SetWindowLongPtr(_hwnd, DesktopNative.GWL_WNDPROC, _oldWndProc);
        }
        _oldWndProc = nint.Zero;
        _wndProcPtr = nint.Zero;
    }

    /// <summary>
    /// 系统 / 任务栏 / 快捷键要把最小化的窗口还原之前调用，此时窗口还在最小化态、尚未回到屏幕。
    /// 派生窗可以借这一拍把「最小化后已回收的界面内容」先准备好 —— 等到 WindowState 变回
    /// Normal 才做就晚了：窗口已经回到屏幕上，用户会先看到一块空背景，隔一会儿内容才出来。
    /// </summary>
    protected virtual void OnRestoringFromMinimized() { }

    /// <summary>
    /// 这一条消息是不是「从最小化恢复」的开始。判据是窗口此刻仍处于最小化态：
    /// 任务栏 / 系统菜单走 WM_SYSCOMMAND(SC_RESTORE)，ShowWindow 还原时先来 WM_SHOWWINDOW、
    /// WM_WINDOWPOSCHANGING，最后才 WM_SIZE(SIZE_RESTORED)。
    /// </summary>
    private bool IsRestoreFromMinimizedMessage(uint uMsg, nint wParam)
    {
        if (_hwnd == nint.Zero || !DesktopNative.IsIconic(_hwnd)) return false;
        return uMsg switch
        {
            DesktopNative.WM_SYSCOMMAND => ((int)wParam & DesktopNative.SC_MASK) == DesktopNative.SC_RESTORE,
            DesktopNative.WM_WINDOWPOSCHANGING => true,
            DesktopNative.WM_SHOWWINDOW => wParam != nint.Zero,
            // SIZE_MINIMIZED = 1 是正在最小化；其余才是还原
            DesktopNative.WM_SIZE => (int)wParam != 1,
            _ => false,
        };
    }

    private nint OnNativeMessage(nint hWnd, uint uMsg, nint wParam, nint lParam)
    {
        // 从最小化恢复：在交给系统真正还原之前先通知派生窗准备（主窗在这里把最小化后回收的
        // 界面内容重建回来），窗口回到屏幕的第一帧就带着完整界面，不会先出一块空背景再卡一下。
        if (IsRestoreFromMinimizedMessage(uMsg, wParam))
        {
            try { OnRestoringFromMinimized(); }
            catch
            {
                // 准备失败也必须放行系统恢复，绝不能让窗口卡在最小化状态
            }
        }

        // 系统模态移动 / 缩放循环的起点：记下进入时的外层矩形，用来区分「纯移动」与「改尺寸」。
        if (uMsg == DesktopNative.WM_ENTERSIZEMOVE)
        {
            _inSizeMove = true;
            _sizeMoveIsResize = false;
            _pinnedOuter = null;   // 用户自己动手了，之前钉的矩形作废
            _sizeMoveStartOuter = DesktopNative.GetWindowRect(hWnd, out var entering)
                ? new PixelRect(entering.Left, entering.Top, entering.Right - entering.Left, entering.Bottom - entering.Top)
                : null;
        }

        // 显示器 / 缩放变了，钉死的物理矩形不再对应当前工作区，交给重新最大化去算
        if (uMsg == DesktopNative.WM_DISPLAYCHANGE || uMsg == DesktopNative.WM_DPICHANGED ||
            uMsg == DesktopNative.WM_SYSCOMMAND)
            _pinnedOuter = null;

        // 最小化是唯一一个「用户明确要求把窗口收起来」的系统命令：先问派生窗要不要自己播收起动画，
        // 它接管时窗口和影子一起缩，动画结束才真正最小化；不接管就先把影子藏掉，
        // 避免影子窗单独留在桌面上。
        if (uMsg == DesktopNative.WM_SYSCOMMAND
            && ((int)wParam & DesktopNative.SC_MASK) == DesktopNative.SC_MINIMIZE)
        {
            if (OnMinimizeRequested()) return 0;
            HideShadow();
        }

        // 拖拽期间系统每帧都在提交新矩形：这里只负责判断「开始改尺寸了」，绝不改写几何。
        // 一旦回写尺寸，拖边框时就会看到窗口和自己的边框抢方向，表现为回弹 / 抖动。
        if (uMsg == DesktopNative.WM_WINDOWPOSCHANGING && _inSizeMove)
        {
            var proposed = Marshal.PtrToStructure<DesktopNative.WINDOWPOS>(lParam);
            if (_sizeMoveStartOuter is { } start && proposed.cx > 0 && proposed.cy > 0)
            {
                if (!_sizeMoveIsResize && (proposed.cx != start.Width || proposed.cy != start.Height))
                {
                    _sizeMoveIsResize = true;
                    OnResizeInteractionChanged(true);
                }
            }
        }
        // 自定义最大化 / 还原：几何由 SetSurfaceBounds 一次写完，之后 Avalonia 按
        // Position / Width / Height 各自再算一遍的结果全部改回这同一个矩形。
        // 不这么做的话，一次最大化在系统里会依次变成「搬到左上角（旧尺寸）→ 撑大 → 钉回来」，
        // 每步都是一次真实的 SetWindowPos，用户看到窗口先跳一下再放大。
        if (uMsg == DesktopNative.WM_WINDOWPOSCHANGING && !_inSizeMove && _surfaceMaximized &&
            _pinnedOuter is { } pinned)
        {
            var pos = Marshal.PtrToStructure<DesktopNative.WINDOWPOS>(lParam);
            if (pos.x != pinned.X || pos.y != pinned.Y || pos.cx != pinned.Width || pos.cy != pinned.Height)
            {
                pos.x = pinned.X;
                pos.y = pinned.Y;
                pos.cx = pinned.Width;
                pos.cy = pinned.Height;
                pos.flags &= ~(DesktopNative.SWP_NOSIZE | DesktopNative.SWP_NOMOVE);
                Marshal.StructureToPtr(pos, lParam, false);
            }
        }

        // 从最小化恢复的瞬间，系统/Avalonia 提交的是「客户区 + 7px 缩放边」的放大矩形，
        // 放行后再去纠正就会看到窗口先弹大、再缩回（抖动一下）。
        // 窗口此刻还处在最小化态，直接在 WM_WINDOWPOSCHANGING 里把矩形改成记忆里的普通态矩形。
        // 首次显示同理：Avalonia 会把 Width/Height 按 WS_THICKFRAME 换算成外层（每次都多加 14），
        // 这里按声明尺寸纠回去，否则启动一次胖一圈。
        if (uMsg == DesktopNative.WM_WINDOWPOSCHANGING && !_inSizeMove && !IsSurfaceMaximized)
        {
            var pos = Marshal.PtrToStructure<DesktopNative.WINDOWPOS>(lParam);
            if (DesktopNative.IsIconic(hWnd) && _lastNormalOuter is { } restore)
            {
                pos.x = restore.X;
                pos.y = restore.Y;
                pos.cx = restore.Width;
                pos.cy = restore.Height;
                pos.flags &= ~(DesktopNative.SWP_NOSIZE | DesktopNative.SWP_NOMOVE);
                Marshal.StructureToPtr(pos, lParam, false);
            }
            else if (_lastNormalOuter is { } known && pos.cx > 0 && pos.cy > 0)
            {
                // 「记忆尺寸 + 缩放边」就是 Avalonia 换算后的结果，改回记忆尺寸即可；
                // 这条不依赖窗口是否还在最小化态，托盘唤起那条路径（先置 Normal 再 Show）也走它。
                var pad = FramePad(hWnd);
                if (pos.cx == known.Width + pad.X && pos.cy == known.Height + pad.Y)
                {
                    pos.cx = known.Width;
                    pos.cy = known.Height;
                    pos.flags &= ~DesktopNative.SWP_NOSIZE;
                    Marshal.StructureToPtr(pos, lParam, false);
                }
            }
            else if (_lastNormalOuter is null)
            {
                var wantedCx = Math.Round(Width * DpiScale(hWnd));
                var wantedCy = Math.Round(Height * DpiScale(hWnd));
                if (wantedCx > 0 && wantedCy > 0 && (pos.cx != wantedCx || pos.cy != wantedCy))
                {
                    pos.cx = (int)wantedCx;
                    pos.cy = (int)wantedCy;
                    pos.flags &= ~DesktopNative.SWP_NOSIZE;
                    Marshal.StructureToPtr(pos, lParam, false);
                }
            }
        }

        if (uMsg == DesktopNative.WM_NCHITTEST)
        {
            if (HitTest(hWnd, lParam) is int hit)
                return new nint(hit);
        }

        // 系统拖边框缩放：派生窗可按需改写这一帧的外层矩形（锁比例、夹上下限），
        // 必须在交给 Avalonia / DefWindowProc 之前写完，否则窗口会先按原矩形缩一下再被拉回。
        if (uMsg == DesktopNative.WM_SIZING && lParam != nint.Zero)
        {
            var sizing = Marshal.PtrToStructure<DesktopNative.RECT>(lParam);
            var bounds = new PixelRect(sizing.Left, sizing.Top, sizing.Right - sizing.Left, sizing.Bottom - sizing.Top);
            if (OnSurfaceSizing(hWnd, ref bounds, (SurfaceResizeEdge)(int)wParam))
            {
                sizing.Left = bounds.X;
                sizing.Top = bounds.Y;
                sizing.Right = bounds.X + bounds.Width;
                sizing.Bottom = bounds.Y + bounds.Height;
                Marshal.StructureToPtr(sizing, lParam, false);
            }
        }

        // Avalonia 11.3.9 的 WindowImpl.AppWndProc 把 WM_GETICON 的 wParam 直接当 Icons 枚举，
        // 0/1/2 之外的值会落进 LoadIcon 里的 `_ => throw new NotImplementedException()`。
        // 这条消息是别的进程同步 SendMessage 过来的（任务栏 / 托盘 / Alt+Tab / 外壳美化工具），
        // 异常一旦从窗口过程窜出去，进程当场被带走，对方的界面线程也一起被拖住几十秒 ——
        // 用户看到的就是「点一下托盘，整台电脑卡半分钟，然后程序自己没了」。
        // 这里自己回图标句柄，永远不让这条消息落到 Avalonia 那边。
        if (uMsg == DesktopNative.WM_GETICON)
        {
            var kind = (int)wParam;
            if (kind is < 0 or > 2 && _loggedOddIconKind != kind)
            {
                _loggedOddIconKind = kind;
                RuntimeDiagnostics.Note($"wm-geticon 非标准 wparam={kind}（已自行应答，未交给 Avalonia）");
            }
            return WindowIcons.Get(large: kind == 1);
        }

        // 影子窗按最终 WINDOWPOS（含上面钉框 / 纠缩放边的结果）同帧搬过去。
        // 必须在 CallWindowProc 之前：放行主窗后再搬，DWM 已经按旧位置合成过一帧。
        if (uMsg == DesktopNative.WM_WINDOWPOSCHANGING && lParam != nint.Zero)
        {
            // 留白随最大化 / 还原变化：先同步给宿主，拖动跟随与本次几何用同一份内收矩形
            _glassHost?.SetInsetDip(EffectiveShadowMargin);
            _glassHost?.FollowOwnerMove(lParam);
            FollowShadow(lParam);
        }

        var result = _oldWndProc != nint.Zero
            ? DesktopNative.CallWindowProcW(_oldWndProc, hWnd, uMsg, wParam, lParam)
            : DesktopNative.DefWindowProcW(hWnd, uMsg, wParam, lParam);

        // 修完再交回给 Avalonia / 系统：Avalonia 自己的 WM_SIZE 处理也会重算样式位，
        // 顺序反了等于我们清完它又加回来。这里放在消息处理之后，保证我们是「最后一步」。
        // SetWindowPos(FRAMECHANGED) 只修样式，修完下轮检查全绿，不会递归。
        if (uMsg == DesktopNative.WM_SIZE || uMsg == DesktopNative.WM_WINDOWPOSCHANGED)
        {
            // 主窗几何已经落定：先让玻璃宿主对齐，再让影子窗对账（影子窗挂在玻璃宿主下面）。
            SyncGlassHost();
            SyncShadowAfterMove();
            // 这两个消息在拖拽 / 缩放时每帧都来，而且它们本身就是 DWM 合成流程发出来的。
            // 样式位是纯 user32 的几微秒操作，就地压掉 —— Avalonia 刚在 WM_SIZE 里把 CAPTION/BORDER
            // 算回来，晚一帧清就会看到系统标题栏闪一下；DWM 那一半只投递（RequestRepair），
            // 绝不在消息里反向调合成器。拖拽期间整体跳过，松手时补一次。
            if (!_inSizeMove)
            {
                if (!_repairing && WindowChrome.NeedsStyleRepair(hWnd, CanResize))
                    WindowChrome.EnsureStyles(hWnd, CanResize);
                RequestRepair();
                RememberNormalOuter(hWnd);
            }
        }

        // 松手：把拖拽期间让路的 chrome 修复补上，再记最终的普通态矩形。
        if (uMsg == DesktopNative.WM_EXITSIZEMOVE)
        {
            _inSizeMove = false;
            _sizeMoveIsResize = false;
            _sizeMoveStartOuter = null;
            RememberNormalOuter(hWnd);
            if (!_repairing && WindowChrome.NeedsStyleRepair(hWnd, CanResize))
                WindowChrome.EnsureStyles(hWnd, CanResize);
            RequestRepair();
            SyncGlassHost();
            try { _glassHost?.ReassertHostBackdropBrush(); } catch { /* 重采失败最多磨砂晚一拍 */ }
            SyncShadowAfterMove();
            // 松手一律通知一次：缩放要解冻内容，纯移动也要让派生窗补记最终落位。
            OnResizeInteractionChanged(false);
        }

        if (uMsg == DesktopNative.WM_SHOWWINDOW)
        {
            if (wParam == nint.Zero)
            {
                HideGlassHost();
                HideShadow();
            }
            else
            {
                Dispatcher.UIThread.Post(SyncGlassHost, DispatcherPriority.Background);
                SyncShadowAfterMove();
            }
        }

        // 主窗被激活后，别的顶层窗可能被提到它下面/上面；合帧校验一次 Z 序。
        // 拖拽期间不要重挂：影子窗每帧改 Z 序会让 DWM 反复重排，肉眼就是闪。
        if (uMsg == DesktopNative.WM_ACTIVATE && ((int)wParam & 0xFFFF) != 0 && !_inSizeMove)
        {
            // 熔断只针对某一段连续失败；重新激活说明 Z 序环境变了，给它一次新的机会。
            ResetShadowRepinGuard();
            RequestShadowRepin();
            // 激活/失活后系统可能停掉宿主背景采样，重写一次 DWM 属性把它接回来。
            try { _glassHost?.ReassertHostBackdropBrush(); } catch { /* 重采失败最多磨砂晚一拍 */ }
            // 被别的软件压住后再点回主窗：系统只把主窗提到最上，无 owner 链的玻璃宿主可能仍在对方之下，
            // 透明主窗重叠区就会透出上面的软件；激活时立刻把宿主重新钉回主窗正下方。
            try { _glassHost?.RepinAfterOwnerActivate(); } catch { /* 重钉失败由后续同步兜底 */ }
        }

        if (uMsg == DesktopNative.WM_DPICHANGED || uMsg == DesktopNative.WM_DISPLAYCHANGE)
        {
            ResetShadowRepinGuard();
            Dispatcher.UIThread.Post(SyncShadowAfterMove, DispatcherPriority.Background);
        }

        return result;
    }

    /// <summary>记下普通态（非最大化、非最小化）的外层矩形，供从最小化恢复时钉回去。</summary>
    private void RememberNormalOuter(nint hwnd)
    {
        if (_surfaceMaximized || WindowState != WindowState.Normal) return;
        if (!DesktopNative.GetWindowRect(hwnd, out var rect)) return;
        // 最小化瞬间可能先收到一个 -32000 的矩形，别把它当成普通态尺寸记下来。
        if (rect.Right - rect.Left <= 0 || rect.Bottom - rect.Top <= 0) return;
        if (rect.Left <= -10000 || rect.Top <= -10000) return;
        _lastNormalOuter = new PixelRect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
    }

    /// <summary>
    /// 从最小化恢复时，Avalonia 按「记下的尺寸 + WS_THICKFRAME 的缩放边」重算外层矩形。
    /// 这个缩放边即使我们关掉非客户区绘制、清掉 CAPTION/BORDER，系统照样留 7px，
    /// 于是每恢复一次外层就胖 14px，反复最小化会一直变大。
    /// 这里用最小化前记下的外层矩形钉回去，尺寸保持不变。
    /// </summary>
    private void ScheduleRestorePin()
    {
        // 自定义最大化时最小化再恢复，交给派生窗自己的「铺满工作区」逻辑，别把窗口钉回普通尺寸。
        if (_hwnd == nint.Zero || IsSurfaceMaximized || _lastNormalOuter is not { } rect) return;

        Dispatcher.UIThread.Post(() => SetSurfaceBounds(rect), DispatcherPriority.Background);
        // 晚一档再钉一次：Avalonia 可能在自己的状态恢复流程里又改一次尺寸。
        _delayedRepairs.Add(DispatcherTimer.RunOnce(() => SetSurfaceBounds(rect), TimeSpan.FromMilliseconds(160)));
    }

    // ---------------------------------------------------------------------
    // 主窗毛玻璃宿主（基础版：只挂一层原生磨砂，背景色由派生窗配合）
    // ---------------------------------------------------------------------

    /// <summary>
    /// 玻璃主题是否生效（派生窗据此套 / 摘玻璃画刷）：只在「毛玻璃不可用 / 合成层建不起来 /
    /// 用户关掉毛玻璃」时变回 false。最小化、收进托盘、开合动画这些临时收起宿主的状态**不会**
    /// 切回实色 —— 否则窗口在动画里会先闪成一块实底、等动画结束才变回毛玻璃。
    /// </summary>
    protected virtual void OnGlassBackdropChanged(bool active) { }

    /// <summary>派生窗临时不想让玻璃上屏时返回 true（如 GPU 回收那一下透明 Show/Hide）。</summary>
    protected virtual bool GlassBackdropBlocked => false;

    /// <summary>主窗几何 / 圆角变化后补一次玻璃宿主对账（对外只读状态，不创建宿主）。</summary>
    protected void RefreshGlassBackdrop() => SyncGlassHost();

    /// <summary>玻璃主题当前是否生效（派生窗据此决定要不要套 / 重刷玻璃画刷）。</summary>
    protected bool IsGlassBackdropActive => _glassActive;

    /// <summary>
    /// 开合过渡动画期间同步卡片的视觉缩放：卡片用 RenderTransform 缩放时窗口矩形不变，
    /// 玻璃宿主作为独立顶层窗按同一锚点 / 比例贴齐，缩小的卡片外面就不会露出一圈原尺寸的磨砂。
    /// 动画结束后传 scale = 1 即回到整窗矩形。
    /// </summary>
    protected void SetGlassBackdropScale(double scale, double anchorX, double anchorY, bool force = false)
    {
        scale = Math.Clamp(scale, 0.1d, 1.5d);
        anchorX = Math.Clamp(anchorX, 0d, 1d);
        anchorY = Math.Clamp(anchorY, 0d, 1d);
        var unchanged = Math.Abs(scale - _glassAnimScale) < 0.00005
                        && Math.Abs(anchorX - _glassAnimAnchorX) < 0.00005
                        && Math.Abs(anchorY - _glassAnimAnchorY) < 0.00005;
        _glassAnimScale = scale;
        _glassAnimAnchorX = anchorX;
        _glassAnimAnchorY = anchorY;
        if (_glassHost is null || (unchanged && !force)) return;
        SyncGlassHost();
    }

    /// <summary>
    /// 入场 / 收起动画落定后补两拍对账：系统随后还会补几拍样式 / 激活消息（任务栏属性、Avalonia 的
    /// Show 收尾），DWM 可能在这些拍里把刚建立的宿主采样停掉或把 owner 组改掉；
    /// 补两次对账 + 重申采样兜住「启动后能看穿但不模糊」。
    /// </summary>
    protected void WarmUpGlassBackdrop()
    {
        if (_glassHost is null || !UseGlassBackdrop) return;
        foreach (var delay in new[] { 120, 400 })
            DispatcherTimer.RunOnce(() =>
            {
                if (_glassHost is null || !UseGlassBackdrop) return;
                if (!IsVisible || WindowState == WindowState.Minimized) return;
                SyncGlassHost();
                try { _glassHost?.ReassertHostBackdropBrush(); } catch { /* 重采失败最多磨砂晚一拍 */ }
            }, TimeSpan.FromMilliseconds(delay));
    }

    /// <summary>
    /// 显示前先把玻璃宿主内容压住（宿主照常挂在窗口底下采背景），等首帧布局落稳再调
    /// <see cref="PrimeGlassHostForShow"/> 与卡片同一拍亮出 —— 否则窗口先上屏、磨砂晚一两帧
    /// 才挂上，打开时看起来就连闪几下。用完记得关掉。
    /// </summary>
    protected bool HoldGlassHostOnShow { get; set; }

    /// <summary>
    /// 首帧就位后放行磨砂内容：只打开合成层内容，不重摆几何、不重采背景，
    /// 所以磨砂和卡片能在同一个合成帧里一起出现。
    /// </summary>
    protected void PrimeGlassHostForShow()
    {
        if (_glassHost is null && UseGlassBackdrop && !_glassAttachTried) AttachGlassHost();
        if (_glassHost is null) return;
        try { _glassHost.PrimeForShow(_hwnd); } catch { /* 打不开内容时下一次同步会补开 */ }
    }

    /// <summary>运行时开关毛玻璃：关闭释放宿主并回到实色，开启则重新建宿主贴上主窗。</summary>
    public void SetGlassBackdrop(bool enabled)
    {
        if (!enabled)
        {
            UseGlassBackdrop = false;
            DisposeGlassHost();
            _glassAttachTried = false;
            SetGlassActive(false);
            return;
        }

        UseGlassBackdrop = true;
        if (_glassHost is not null)
        {
            SyncGlassHost();
            return;
        }
        _glassAttachTried = false;
        AttachGlassHost();
    }

    private void AttachGlassHost()
    {
        if (!UseGlassBackdrop || _glassAttachTried || !OperatingSystem.IsWindows()) return;
        if (_hwnd == nint.Zero) return;
        _glassAttachTried = true;

        if (!GlassBackdropHost.Available || !DesktopEmbed.HostBackdropSupported || !DesktopEmbed.SystemEffectsEnabled)
        {
            LogGlassUnavailable(!GlassBackdropHost.Available
                ? "玻璃组件缺失"
                : !DesktopEmbed.HostBackdropSupported
                    ? "系统版本不支持"
                    : "系统透明效果未开");
            // 派生窗可能已经预套了玻璃画刷（独立窗第一帧优化），这里必须退回实色，免得能看穿却不模糊
            SetGlassActive(false);
            return;
        }

        try
        {
            // 外扩 0：宿主与主窗等大，圆角由合成层裁；投影交给现有的影子窗，宿主不再画投影。
            _glassHost = new GlassBackdropHost(0, GlassHostBlurDip, hookOwner: false)
            {
                ApplyGlobalAppearance = false,
            };
            _glassUnavailableReason = "";
            _glassHost.SetShadow(0f, 0f, 0f);
            if (HoldGlassHostOnShow && _glassHost.SeatBehind(_hwnd, DpiScale(_hwnd), EffectiveCornerRadius))
            {
                _glassHost.HoldContentUntilPrime();
                SetGlassActive(true);
                // 宿主已摆好并采上背景，内容被压着：等 PrimeGlassHostForShow 再亮
                return;
            }
            _glassHost.EnsureContentVisible();
            SyncGlassHost();
        }
        catch (Exception ex)
        {
            try { _glassHost?.Dispose(); } catch { /* 构造半途失败的宿主直接丢掉 */ }
            _glassHost = null;
            LogGlassUnavailable($"合成层初始化失败：{ex.Message}");
            SetGlassActive(false);
        }
    }

    private void DisposeGlassHost()
    {
        SetGlassActive(false);
        try { _glassHost?.Dispose(); } catch { /* 关窗阶段宿主可能已随进程回收 */ }
        _glassHost = null;
        // 宿主销毁后影子窗重新直接挂回主窗下面
        if (_hwnd != nint.Zero) RequestShadowRepin();
    }

    private void HideGlassHost()
    {
        // 只收宿主窗口、不摘玻璃画刷：最小化 / 收进托盘 / 开合动画里宿主都会临时收起，
        // 画刷跟着切回实色就会在动画里看到「背景先变实底、恢复后才变回毛玻璃」。
        try { _glassHost?.Hide(); } catch { /* 宿主已销毁时无可隐藏 */ }
    }

    private void SetGlassActive(bool active)
    {
        if (active)
        {
            _glassInactiveNotified = false;
            if (_glassActive) return;
            _glassActive = true;
            try { OnGlassBackdropChanged(true); } catch { /* 派生窗换底色失败不影响窗口 */ }
            return;
        }
        // 从未生效过也要通知一次：独立窗 / 主窗可能早已预套了玻璃画刷或半透明底色，挂不上宿主时必须退回实色
        if (!_glassActive && _glassInactiveNotified) return;
        _glassActive = false;
        _glassInactiveNotified = true;
        try { OnGlassBackdropChanged(false); } catch { /* 派生窗换底色失败不影响窗口 */ }
    }

    /// <summary>磨砂当前挂不上的原因；生效中为空串。</summary>
    protected string GlassUnavailableReason => _glassUnavailableReason;

    /// <summary>窗口重新露出时：宿主还在就直接同步，之前没挂上就立刻重试一次，不用等看门狗下一拍。</summary>
    private void RetryOrSyncGlassHost()
    {
        if (UseGlassBackdrop && _glassHost is null)
        {
            _nextGlassRetryAt = 0;
            TryRetryGlassHost();
        }
        else
        {
            SyncGlassHost();
        }
    }

    /// <summary>磨砂当前挂不上的原因：相同原因只写一条日志，避免看门狗重试时刷屏。</summary>
    private void LogGlassUnavailable(string reason)
    {
        if (_glassUnavailableReason == reason) return;
        _glassUnavailableReason = reason;
        DesktopLog.Write($"[glass] 主窗磨砂不可用（{reason}），保持实色背景");
        RuntimeDiagnostics.Note($"[glass] 主窗磨砂不可用（{reason}），回退实色背景");
    }

    /// <summary>
    /// 磨砂宿主没挂上时的低频自愈：用户重新打开系统「透明效果」、或启动时合成层临时挂不上，
    /// 不用重启应用，几秒内自动把宿主补上、换回毛玻璃。
    /// </summary>
    private void TryRetryGlassHost()
    {
        if (!UseGlassBackdrop || !OperatingSystem.IsWindows()) return;
        if (_hwnd == nint.Zero) _hwnd = TryGetPlatformHandle()?.Handle ?? nint.Zero;
        if (_hwnd == nint.Zero) return;
        if (!GlassBackdropHost.Available || !DesktopEmbed.HostBackdropSupported) return;
        var now = Environment.TickCount64;
        if (now < _nextGlassRetryAt) return;
        _nextGlassRetryAt = now + 3000;
        DesktopEmbed.RefreshSystemEffects();
        if (!DesktopEmbed.SystemEffectsEnabled)
        {
            LogGlassUnavailable("系统透明效果未开");
            return;
        }
        _glassAttachTried = false;
        AttachGlassHost();
    }

    /// <summary>让玻璃宿主贴着主窗当前矩形（含显隐 / 最小化 / 披风判断）。</summary>
    private void SyncGlassHost()
    {
        if (_glassHost is null || _hwnd == nint.Zero) return;

        if (GlassBackdropBlocked || !IsVisible || WindowState == WindowState.Minimized
            || DesktopNative.IsIconic(_hwnd) || !DesktopNative.IsWindowVisible(_hwnd))
        {
            HideGlassHost();
            return;
        }
        // 披风（虚拟桌面切换 / 显示桌面）时主窗实际不可见，宿主也得收起来。
        if (DesktopNative.DwmGetWindowAttribute(_hwnd, 14 /* DWMWA_CLOAKED */, out var cloaked, sizeof(int)) == 0
            && cloaked != 0)
        {
            HideGlassHost();
            return;
        }
        if (!DesktopNative.GetWindowRect(_hwnd, out var r) || r.Right <= r.Left || r.Bottom <= r.Top) return;

        // 开合过渡动画期间卡片做了缩放：宿主按同一锚点 / 比例缩小，圆角同步按比例缩，
        // 否则宿主停在原尺寸，卡片周围会露出一圈固定大小的磨砂。
        int hx = r.Left, hy = r.Top, hw = r.Right - r.Left, hh = r.Bottom - r.Top;
        // 窗口自画投影留白（UseShadowHost=false）：卡片本体缩在留白内侧，磨砂宿主只贴卡片那块，
        // 不然四周那圈透明边也会被糊成一圈方角磨砂。宿主各条跟随路径（拖动 / Z 重钉）共用同一份内收值。
        var surfaceMargin = EffectiveShadowMargin;
        _glassHost.SetInsetDip(surfaceMargin);
        if (surfaceMargin > 0)
        {
            var m = (int)Math.Round(surfaceMargin * DpiScale(_hwnd));
            hx += m;
            hy += m;
            hw -= m * 2;
            hh -= m * 2;
        }
        var radiusDip = EffectiveCornerRadius;
        if (Math.Abs(_glassAnimScale - 1d) > 0.0005)
        {
            var s = _glassAnimScale;
            hx = hx + (int)Math.Round(hw * _glassAnimAnchorX * (1d - s));
            hy = hy + (int)Math.Round(hh * _glassAnimAnchorY * (1d - s));
            hw = (int)Math.Round(hw * s);
            hh = (int)Math.Round(hh * s);
            radiusDip *= s;
        }
        if (hw < 2 || hh < 2) { HideGlassHost(); return; }

        bool ok;
        try
        {
            ok = _glassHost.Sync(_hwnd, hx, hy, hw, hh,
                DpiScale(_hwnd), (int)Math.Round(radiusDip), 0u);
        }
        catch
        {
            ok = false;
        }
        if (!ok)
        {
            HideGlassHost();
            // 合成层建不起来（DLL / 驱动异常）：玻璃画刷退回实色，免得窗口能看穿却不模糊
            LogGlassUnavailable("合成层同步失败");
            SetGlassActive(false);
            return;
        }
        _glassUnavailableReason = "";
        SetGlassActive(true);
        // 宿主必须紧贴主窗正下方：被系统或别的窗口翻到上面时（只剩一块模糊盖住内容）立刻重钉。
        if (!_glassHost.IsDirectlyBelowOwner)
        {
            _glassHost.RepinAfterOwnerActivate();
            _glassHost.ReassertHostBackdropBrush();
        }
        // 玻璃宿主刚插到主窗下面，影子窗的位置跟着往下挪一格。
        RequestShadowRepin();
    }

    // ---------------------------------------------------------------------
    // 独立影子窗：几何同帧跟随、Z 序守卫、显隐同步
    // ---------------------------------------------------------------------

    private void AttachShadowHost()
    {
        if (!UseShadowHost || !OperatingSystem.IsWindows() || _shadowWindow is not null) return;
        if (_hwnd == nint.Zero) return;

        var cardW = ClientSize.Width > 1 ? ClientSize.Width : Width;
        var cardH = ClientSize.Height > 1 ? ClientSize.Height : Height;
        var margin = ShadowMargin;
        if (cardW <= 1 || cardH <= 1 || margin <= 0) return;

        var shadow = new ShadowWindow();
        shadow.SetChrome(margin, SurfaceCornerRadius);
        shadow.Width = cardW + margin * 2;
        shadow.Height = cardH + margin * 2;
        if (TryGetShadowRect(out var x, out var y, out _, out _))
            shadow.Position = new PixelPoint(x, y);

        try { shadow.Show(); }
        catch
        {
            try { shadow.Close(); } catch { /* 平台没起来 */ }
            return;
        }
        _shadowWindow = shadow;
        _shadowHwnd = shadow.TryGetPlatformHandle()?.Handle ?? nint.Zero;
        if (_shadowHwnd == nint.Zero)
        {
            shadow.Close();
            _shadowWindow = null;
            return;
        }

        shadow.ScalingChanged += OnShadowScalingChanged;
        SyncShadowGeometry(force: true);
        RepinShadowNow();
        UpdateShadowVisibility();
    }

    private void DetachShadowHost()
    {
        var shadow = _shadowWindow;
        _shadowWindow = null;
        _shadowHwnd = nint.Zero;
        _shadowRepinPending = false;
        _shadowRepinCircuitOpen = false;
        _shadowRepinFailures = 0;
        if (shadow is null) return;
        shadow.ScalingChanged -= OnShadowScalingChanged;
        try { shadow.Close(); } catch { /* 关闭阶段窗口可能已经不可用 */ }
    }

    private void OnShadowScalingChanged(object? sender, EventArgs e)
    {
        // 影子窗口也会独立收到 DPI 变化，等平台处理完建议矩形再按主窗客户区校正。
        Dispatcher.UIThread.Post(SyncShadowAfterMove, DispatcherPriority.Background);
    }

    private void UpdateShadowChrome()
    {
        if (!UseShadowHost || !OperatingSystem.IsWindows()) return;
        UpdateShadowVisibility();
    }

    private void UpdateShadowVisibility()
    {
        if (!UseShadowHost || !OperatingSystem.IsWindows() || _shadowWindow is null) return;
        var show = IsVisible && WindowState != WindowState.Minimized && !IsSurfaceMaximized
                   && !DesktopNative.IsIconic(_hwnd);
        if (show) ShowShadow();
        else HideShadow();
    }

    private void ShowShadow()
    {
        if (_shadowWindow is null || _shadowHwnd == nint.Zero) return;
        if (!_shadowWindow.IsVisible)
        {
            // 先把 Avalonia 侧的尺寸 / 位置摆到目标值，再 Show：否则隐藏期间换过缩放档，
            // Show 的第一帧会按旧 Width/Height 出一帧，随后才被 SetWindowPos 纠正。
            if (TryGetShadowRect(out var x, out var y, out var width, out var height))
            {
                var scale = DpiScale(_shadowHwnd != nint.Zero ? _shadowHwnd : _hwnd);
                _shadowWindow.Width = width / scale;
                _shadowWindow.Height = height / scale;
                _shadowWindow.Position = new PixelPoint(x, y);
            }
            try { _shadowWindow.Show(); }
            catch { return; }
            _shadowHwnd = _shadowWindow.TryGetPlatformHandle()?.Handle ?? nint.Zero;
            if (_shadowHwnd == nint.Zero) return;
            ResetShadowRepinGuard();
        }
        SyncShadowGeometry(force: true);
        RepinShadowNow();
        ApplyShadowEntranceShade();
    }

    /// <summary>
    /// 系统最小化的统一入口（最小化按钮之外还有 Win+↓、任务栏右键、Alt+空格菜单）。
    /// 默认返回 false，交给系统立刻最小化；派生窗如果想先播一段收起动画，
    /// 就在这里排好「动画结束再 WindowState = Minimized」并返回 true，拦下系统的即时收起。
    /// </summary>
    protected virtual bool OnMinimizeRequested() => false;

    private void HideShadow()
    {
        // 窗口已经收起：这一次入场没机会再淡进来，别把「待淡入」留到下一次显示
        _shadowEntrancePending = false;
        if (_shadowWindow is { IsVisible: true })
        {
            try { _shadowWindow.Hide(); } catch { /* 关闭阶段 */ }
            // 收起动画把影子缩到了别处；复位成正常值，下次不播动画地显示也不会缺投影
            _shadowWindow.SnapToShown();
        }
        ResetShadowRepinGuard();
    }

    /// <summary>
    /// 主窗入场前调用：影子窗这次上屏先保持全透明、缩小一圈，否则卡片还没亮起来，
    /// 桌面上就先浮出一圈投影。之后由 <see cref="PlayShadowEntrance"/> 跟卡片一起放大淡入。
    /// </summary>
    protected void PrepareShadowEntrance()
    {
        if (!UseShadowHost || !OperatingSystem.IsWindows()) return;
        _shadowEntrancePending = true;
        // 首次显示时影子窗还没建（OnOpened 里才挂），交给 ShowShadow 上屏时归零
        _shadowWindow?.SnapToEnter();
    }

    /// <summary>影子跟主窗卡片同节奏放大淡入；影子没上屏就作废这次准备。</summary>
    protected void PlayShadowEntrance()
    {
        _shadowEntrancePending = false;
        if (_shadowWindow is { IsVisible: true } shadow) shadow.PlayEntrance();
    }

    /// <summary>影子跟主窗卡片同节奏缩小淡出（主窗收起动画的另一半）。</summary>
    protected void PlayShadowExit()
    {
        _shadowEntrancePending = false;
        if (_shadowWindow is { IsVisible: true } shadow) shadow.PlayExit();
    }

    /// <summary>影子窗每次上屏时对一次入场状态：要淡入就先归零，否则直接满不透明。</summary>
    private void ApplyShadowEntranceShade()
    {
        if (_shadowWindow is not { } shadow) return;
        if (_shadowEntrancePending) shadow.SnapToEnter();
        else shadow.SnapToShown();
    }

    /// <summary>按主窗当前客户区（物理像素）反推影子窗外框；留白按主窗 DPI 换成像素。</summary>
    private bool TryGetShadowRect(out int x, out int y, out int width, out int height)
    {
        x = y = width = height = 0;
        if (_hwnd == nint.Zero) return false;
        if (!DesktopNative.GetClientRect(_hwnd, out var client)) return false;
        var origin = new DesktopNative.POINT();
        if (!DesktopNative.ClientToScreen(_hwnd, ref origin)) return false;
        var m = (int)Math.Round(ShadowMargin * DpiScale(_hwnd));
        x = origin.X - m;
        y = origin.Y - m;
        width = client.Right - client.Left + m * 2;
        height = client.Bottom - client.Top + m * 2;
        return width > 0 && height > 0;
    }

    private void SyncShadowGeometry(bool force = false)
    {
        if (_shadowHwnd == nint.Zero || _shadowWindow is null || !_shadowWindow.IsVisible) return;
        if (IsSurfaceMaximized || !IsVisible || WindowState == WindowState.Minimized) return;
        if (!TryGetShadowRect(out var x, out var y, out var width, out var height)) return;
        // 跨屏时两扇窗可能暂时处在不同 DPI。留白与外框共用同一个取整后的物理像素值。
        var ownerScale = DpiScale(_hwnd);
        var shadowScale = _shadowWindow.RenderScaling;
        if (shadowScale <= 0) shadowScale = ownerScale;
        var ratio = ownerScale / shadowScale;
        _shadowWindow.SetChrome(Math.Round(ShadowMargin * ownerScale) / shadowScale,
            SurfaceCornerRadius * ratio, ratio);
        if (!force
            && DesktopNative.GetWindowRect(_shadowHwnd, out var current)
            && current.Left == x && current.Top == y
            && current.Right - current.Left == width
            && current.Bottom - current.Top == height)
            return;
        DesktopNative.SetWindowPos(_shadowHwnd, nint.Zero, x, y, width, height,
            DesktopNative.SWP_NOZORDER | DesktopNative.SWP_NOOWNERZORDER
            | DesktopNative.SWP_NOACTIVATE | DesktopNative.SWP_NOSENDCHANGING);
    }

    /// <summary>主窗几何真正落定后对账一次：显隐、位置、Z 序。</summary>
    private void SyncShadowAfterMove()
    {
        if (!UseShadowHost || !OperatingSystem.IsWindows() || _shadowWindow is null) return;
        // 拖拽 / 缩放循环里 FollowShadow 已经按每个 WINDOWPOS 同帧搬过影子。
        // 这里再对账会重复 SetWindowPos；更不能重挂 Z 序，否则分层窗每帧重新排序会闪。
        // 松手后 WM_EXITSIZEMOVE / EndManualMove 会补一次完整对账。
        if (_inSizeMove) return;
        if (!IsVisible || WindowState == WindowState.Minimized || IsSurfaceMaximized
            || DesktopNative.IsIconic(_hwnd))
        {
            HideShadow();
            return;
        }
        if (!_shadowWindow.IsVisible) ShowShadow();
        else
        {
            if (_shadowHwnd != nint.Zero && DesktopNative.IsWindowVisible(_hwnd)
                && (!DesktopNative.IsWindowVisible(_shadowHwnd) || DesktopNative.IsIconic(_shadowHwnd)))
            {
                DesktopNative.ShowWindow(_shadowHwnd, DesktopNative.SW_SHOWNOACTIVATE);
                ResetShadowRepinGuard();
            }
            SyncShadowGeometry();
            RequestShadowRepin();
        }
    }

    /// <summary>
    /// WM_WINDOWPOSCHANGING：在放行主窗之前，按「即将生效」的外框把影子窗搬到同位。
    /// 这样两者在同一条消息里完成几何更新，DWM 同一帧合成，不会出现肉眼可见的一帧错位。
    /// </summary>
    private void FollowShadow(nint lParam)
    {
        if (!UseShadowHost || _shadowHwnd == nint.Zero || _shadowWindow is null
            || !_shadowWindow.IsVisible || lParam == nint.Zero)
            return;
        if (IsSurfaceMaximized || !IsVisible || DesktopNative.IsIconic(_hwnd)) return;

        var pos = Marshal.PtrToStructure<DesktopNative.WINDOWPOS>(lParam);
        var x = pos.x;
        var y = pos.y;
        var cx = pos.cx;
        var cy = pos.cy;
        if ((pos.flags & (DesktopNative.SWP_NOMOVE | DesktopNative.SWP_NOSIZE)) != 0)
        {
            if (!DesktopNative.GetWindowRect(_hwnd, out var current)) return;
            if ((pos.flags & DesktopNative.SWP_NOMOVE) != 0)
            {
                x = current.Left;
                y = current.Top;
            }
            if ((pos.flags & DesktopNative.SWP_NOSIZE) != 0)
            {
                cx = current.Right - current.Left;
                cy = current.Bottom - current.Top;
            }
        }
        if (cx <= 0 || cy <= 0) return;

        // 从当前主窗实测四边非客户区，避免按系统 DPI 估算跨屏后的缩放边。
        var origin = new DesktopNative.POINT();
        if (!DesktopNative.GetWindowRect(_hwnd, out var outer)
            || !DesktopNative.GetClientRect(_hwnd, out var client)
            || !DesktopNative.ClientToScreen(_hwnd, ref origin)) return;
        var cardX = x + (origin.X - outer.Left);
        var cardY = y + (origin.Y - outer.Top);
        var cardW = cx - (outer.Right - outer.Left) + (client.Right - client.Left);
        var cardH = cy - (outer.Bottom - outer.Top) + (client.Bottom - client.Top);
        if (cardW <= 0 || cardH <= 0) return;

        var m = (int)Math.Round(ShadowMargin * DpiScale(_hwnd));
        var sx = cardX - m;
        var sy = cardY - m;
        var sw = cardW + m * 2;
        var sh = cardH + m * 2;
        if (DesktopNative.GetWindowRect(_shadowHwnd, out var shadow)
            && shadow.Left == sx && shadow.Top == sy
            && shadow.Right - shadow.Left == sw
            && shadow.Bottom - shadow.Top == sh)
            return;
        DesktopNative.SetWindowPos(_shadowHwnd, nint.Zero, sx, sy, sw, sh,
            DesktopNative.SWP_NOZORDER | DesktopNative.SWP_NOOWNERZORDER
            | DesktopNative.SWP_NOACTIVATE | DesktopNative.SWP_NOSENDCHANGING);
    }

    /// <summary>把影子窗插到锚点正下方：有玻璃宿主时挂在它下面，否则直接挂主窗下面。</summary>
    private nint ShadowAnchor =>
        _glassHost is { IsShown: true } glass && glass.WindowHandle != nint.Zero ? glass.WindowHandle : _hwnd;

    /// <summary>把影子窗插到主窗正下方；不要用 owned 窗口（系统强制 owned 在 owner 上方）。</summary>
    private void RepinShadowNow()
    {
        if (_shadowRepinning || _hwnd == nint.Zero || _shadowHwnd == nint.Zero) return;
        _shadowRepinning = true;
        try
        {
            DesktopNative.SetWindowPos(_shadowHwnd, ShadowAnchor, 0, 0, 0, 0,
                DesktopNative.SWP_NOMOVE | DesktopNative.SWP_NOSIZE
                | DesktopNative.SWP_NOACTIVATE | DesktopNative.SWP_NOOWNERZORDER
                | DesktopNative.SWP_NOSENDCHANGING);
        }
        finally
        {
            _shadowRepinning = false;
        }
    }

    private bool IsShadowDirectlyBelow()
    {
        if (_hwnd == nint.Zero || _shadowHwnd == nint.Zero) return false;
        return DesktopNative.GetWindow(ShadowAnchor, DesktopNative.GW_HWNDNEXT) == _shadowHwnd;
    }

    /// <summary>Z 序校验合帧到下一轮 Dispatcher，连续 3 次没落到正下方就熔断，避免每帧空转。</summary>
    private void RequestShadowRepin()
    {
        if (!UseShadowHost || _shadowHwnd == nint.Zero || _shadowWindow is null
            || !_shadowWindow.IsVisible || _shadowRepinPending || _shadowRepinCircuitOpen)
            return;

        _shadowRepinPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _shadowRepinPending = false;
            if (_shadowHwnd == nint.Zero || _shadowWindow is null || !_shadowWindow.IsVisible) return;
            if (IsShadowDirectlyBelow())
            {
                _shadowRepinFailures = 0;
                return;
            }
            RepinShadowNow();
            if (IsShadowDirectlyBelow())
            {
                _shadowRepinFailures = 0;
                return;
            }
            if (++_shadowRepinFailures < 3) return;
            _shadowRepinCircuitOpen = true;
            DesktopLog.Write("[shadow] Z 序守卫熔断：连续 3 次落位未达成，停止自动重挂");
        }, DispatcherPriority.Background);
    }

    private void ResetShadowRepinGuard()
    {
        _shadowRepinFailures = 0;
        _shadowRepinCircuitOpen = false;
    }

    private static double DpiScale(nint hwnd)
    {
        var dpi = DesktopNative.GetDpiForWindow(hwnd);
        return dpi >= 96 ? dpi / 96.0 : 1.0;
    }

    /// <summary>
    /// 当前样式下「客户区 → 外层」要多出的像素。清掉 CAPTION/BORDER 后仍保留 WS_THICKFRAME（缩放依赖它），
    /// 系统照样按每边 7px 的缩放边换算，96 DPI 下合计 14。
    /// </summary>
    private static (int X, int Y) FramePad(nint hwnd)
    {
        var style = (uint)DesktopNative.GetWindowLongPtr(hwnd, DesktopNative.GWL_STYLE);
        var exStyle = (uint)DesktopNative.GetWindowLongPtr(hwnd, DesktopNative.GWL_EXSTYLE);
        var r = new DesktopNative.RECT { Left = 0, Top = 0, Right = 1, Bottom = 1 };
        if (!DesktopNative.AdjustWindowRectEx(ref r, style, false, exStyle)) return (0, 0);
        return (r.Right - r.Left - 1, r.Bottom - r.Top - 1);
    }

    /// <summary>
    /// 命中测试：卡片内 → 默认（HTCLIENT）；卡片边缘带宽内 → 缩放；最大化 → 不改写。
    /// 影子窗模式下卡片就是客户区，边缘带宽直接落在窗口边上。
    /// </summary>
    private int? HitTest(nint hwnd, nint lParam)
    {
        // 影子窗模式下 EffectiveShadowMargin == 0，但边缘仍然要能拖大小：
        // 不能再用 margin <= 0 判断，只排除最大化。
        if (IsSurfaceMaximized || ResizeBand <= 0d) return null;
        var margin = EffectiveShadowMargin;

        // 卡片是放在客户区里的，客户区相对外层还差一圈缩放边（WS_THICKFRAME 的 7px），
        // 所以命中区要从客户区原点算，不能直接用窗口外框。
        if (!DesktopNative.GetClientRect(hwnd, out var client)) return null;
        var origin = new DesktopNative.POINT();
        if (!DesktopNative.ClientToScreen(hwnd, ref origin)) return null;

        var scale = DpiScale(hwnd);

        var l = (long)lParam;
        var x = unchecked((short)(l & 0xFFFF));
        var y = unchecked((short)((l >> 16) & 0xFFFF));

        var m = margin * scale;
        var band = ResizeBand * scale;

        var left = origin.X + m;
        var top = origin.Y + m;
        var right = origin.X + client.Right - m;
        var bottom = origin.Y + client.Bottom - m;

        var nearLeft = x >= left - band && x <= left + band;
        var nearRight = x >= right - band && x <= right + band;
        var nearTop = y >= top - band && y <= top + band;
        var nearBottom = y >= bottom - band && y <= bottom + band;

        if (nearLeft && nearTop) return DesktopNative.HTTOPLEFT;
        if (nearRight && nearTop) return DesktopNative.HTTOPRIGHT;
        if (nearLeft && nearBottom) return DesktopNative.HTBOTTOMLEFT;
        if (nearRight && nearBottom) return DesktopNative.HTBOTTOMRIGHT;
        if (nearLeft) return DesktopNative.HTLEFT;
        if (nearRight) return DesktopNative.HTRIGHT;
        if (nearTop) return DesktopNative.HTTOP;
        if (nearBottom) return DesktopNative.HTBOTTOM;

        var insideCard = x > left + band && x < right - band && y > top + band && y < bottom - band;
        return insideCard ? null : DesktopNative.HTTRANSPARENT;
    }
}
