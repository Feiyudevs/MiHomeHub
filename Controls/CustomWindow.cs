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

namespace MiHomeHub.Controls;

/// <summary>
/// 自定义窗体基类：无边框 + 大圆角 + 自绘描边 / 投影（文档路线 B，不含毛玻璃与系统投影）。
///
/// 分工：
/// 1. 本类负责「窗口级」——透明分层窗、DWM 退出非客户区、清 Win32 frame 样式位、状态变化后持续自愈，
///    以及把影子留白区的鼠标命中改成「圆角卡片边缘缩放 / 留白穿透」。
/// 2. 派生窗体负责「内容级」——三层 Border：
///    投影层（兄弟 Border，BoxShadow，IsHitTestVisible=False）、
///    外形层（Background + BorderThickness 描边 + CornerRadius，⚠️ 不要开 ClipToBounds：
///    圆角裁剪是 1 位掩膜不带抗锯齿，会把描边和圆角边切成硬台阶）、
///    裁剪层（CornerRadius 比外形层小一个描边宽度，ClipToBounds 只裁子内容，台阶落在同色背景上看不见）。
///    派生窗在 <see cref="OnSurfaceGeometryChanged"/> 里把三层的 Margin / CornerRadius 跟着
///    <see cref="EffectiveShadowMargin"/> / <see cref="EffectiveCornerRadius"/> 更新。
///
/// 最大化（含自行实现的「铺满工作区」）时留白与圆角必须一起归零，否则四角会露出桌面。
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

    /// <summary>卡片圆角（DIP）。必须与派生窗 Border.CornerRadius 用同一个数。</summary>
    public double SurfaceCornerRadius { get; set; } = 20d;

    /// <summary>窗口内留给投影 / 描边的透明留白（DIP）。0 表示不留白（也等于不要自绘投影）。</summary>
    public double ShadowMargin { get; set; } = 34d;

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
    public double EffectiveShadowMargin => IsSurfaceMaximized || OperatingSystem.IsMacOS() ? 0d : ShadowMargin;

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
    protected void RefreshSurfaceGeometry() => OnSurfaceGeometryChanged();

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
        OnResizeInteractionChanged(false);
    }

    /// <summary>派生窗在这里把 Border 的 Margin / CornerRadius 对齐到 Effective* 值。</summary>
    protected virtual void OnSurfaceGeometryChanged() { }

    /// <summary>
    /// 用户开始 / 结束拖拽缩放（WM_ENTERSIZEMOVE / WM_EXITSIZEMOVE）。
    /// 缩放期间整窗每帧重绘，派生窗可在此临时卸掉大面积特效；纯移动不触发。
    /// </summary>
    protected virtual void OnResizeInteractionChanged(bool resizing) { }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        AttachChrome();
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
    }

    protected override void OnClosed(EventArgs e)
    {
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
        try { WindowChrome.EnsureClean(_hwnd, CanResize); }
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

    private nint OnNativeMessage(nint hWnd, uint uMsg, nint wParam, nint lParam)
    {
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

        var result = _oldWndProc != nint.Zero
            ? DesktopNative.CallWindowProcW(_oldWndProc, hWnd, uMsg, wParam, lParam)
            : DesktopNative.DefWindowProcW(hWnd, uMsg, wParam, lParam);

        // 修完再交回给 Avalonia / 系统：Avalonia 自己的 WM_SIZE 处理也会重算样式位，
        // 顺序反了等于我们清完它又加回来。这里放在消息处理之后，保证我们是「最后一步」。
        // SetWindowPos(FRAMECHANGED) 只修样式，修完下轮检查全绿，不会递归。
        if (uMsg == DesktopNative.WM_SIZE || uMsg == DesktopNative.WM_WINDOWPOSCHANGED)
        {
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
            // 松手一律通知一次：缩放要解冻内容，纯移动也要让派生窗补记最终落位。
            OnResizeInteractionChanged(false);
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
    /// 命中测试：卡片内 → 默认（HTCLIENT）；卡片边缘带宽内 → 缩放；影子留白其余区域 → 穿透（HTTRANSPARENT）。
    /// 最大化（留白为 0）时整窗都交给客户端，不做任何改写。
    /// </summary>
    private int? HitTest(nint hwnd, nint lParam)
    {
        var margin = EffectiveShadowMargin;
        if (margin <= 0d || ResizeBand <= 0d) return null;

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
