// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MiHomeHub.Controls;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.MacOS;
using MiHomeHub.Widgets;
using MiHomeHub.ViewModels;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.Views;

/// <summary>
/// 分区卡片内容：标题栏（拖动 / 单击折叠 / 双击重命名）、动作区（折叠 · 菜单）、设备宫格。
/// 贴桌面窗永远不激活，所以这里所有交互都必须能只靠鼠标完成；重命名需要的键盘输入
/// 交给独立浮层（<see cref="DesktopRenameWindow"/>），不动分区窗自身的激活状态。
/// 折叠与重命名的行为对齐参考项目 Zonex：单击标题切换折叠（名称区延迟一个双击时间，给双击改名让路），
/// 双击名称弹出改名浮层，回车提交 / Esc 取消 / 失焦提交。
/// </summary>
public partial class DesktopGroupView : UserControl
{
    /// <summary>按下后移动超过这个距离（DIP）才算拖动，否则算点击。</summary>
    private const double DragThreshold = 4;

    /// <summary>
    /// 分区宫格单卡最小宽度（DIP）：与大卡的最小宽度同档（<see cref="DesktopCardSize.CardMinWidth"/>）。
    /// 空分区时宫格还没参与布局，宿主窗口按这个值推算「加一列要加多宽」；
    /// 实际宫格面板的 MinItemWidth 写在 DesktopDevicesPanel 的模板里，与这里同一个数。
    /// 分区默认宽度 440，减去左右边框与内距后正好放得下两张最小宽 200 的卡，宫格按 200 算列数。
    /// </summary>
    public static double CardMinWidth => DesktopCardSize.CardMinWidth;

    private bool _headerCompact;

    private bool _pressed;
    private bool _moved;
    private bool _pressOnName;
    private Point _pressPoint;

    // 媒体分区没有标题栏，整张卡当拖动面（设备分区仍只认标题栏）
    private bool _bodyPressed;
    private bool _bodyMoved;
    private Point _bodyPoint;

    private IDisposable? _clickTimer;

    /// <summary>macOS 原生缩放光标是否已经挂到四周热区上（挂一次就够）。</summary>
    private bool _nativeCursorsHooked;
    private DesktopZoneVm? _zone;
    private bool _contentAttached;

    // ===== 移入自动展开：悬停 300ms 展开，移出 250ms 后自动收起 =====
    private const int HoverExpandDelayMs = 300;
    private const int HoverCollapseDelayMs = 250;
    private const int HoverWatchdogMs = 80;
    /// <summary>悬停自动展开后的短窗口：这期间点标题栏不折叠，避免刚展开就被误点收起（对齐 Zonex）。</summary>
    private const int HoverExpandClickGuardMs = 600;
    private DispatcherTimer? _hoverExpandTimer;
    private DispatcherTimer? _hoverWatchdog;
    /// <summary>本次展开由悬停触发：只有它才允许移出后自动收起。</summary>
    private bool _expandedByHover;
    /// <summary>指针还在分区里时被手动折叠：抑制悬停展开，直到指针真正移出。</summary>
    private bool _hoverExpandSuppressed;
    private DateTime _pointerLeftAtUtc;
    /// <summary>上次由悬停自动展开的时刻，default = 无。</summary>
    private DateTime _hoverExpandedAtUtc;

    public DesktopGroupWindow? Host { get; set; }

    /// <summary>整张分区的底色 Border：圆角由宿主窗口的玻璃外壳统一写（和数据卡同一份 20px）。</summary>
    public Border CardSurface => Card;

    /// <summary>
    /// 宫格面板：宿主窗口要按它的实测列数/卡片行高推算「再加一项后窗口会长多高」，
    /// 从而判断该向下加行还是向宽加列。设备宫格没内容（只有场景）时取场景宫格，两面卡的宽度与行高同档。
    /// 全空（宫格未参与布局）时为 null。
    /// </summary>
    public AdaptiveGridPanel? DeviceGrid =>
        this.GetVisualDescendants().OfType<AdaptiveGridPanel>().FirstOrDefault(g => g.Children.Count > 0)
        ?? this.GetVisualDescendants().OfType<AdaptiveGridPanel>().FirstOrDefault();

    public DesktopGroupView()
    {
        InitializeComponent();
        // Loaded 在整棵内容树挂上可视树之后才发，这时按名字找热区才找得到
        Loaded += (_, _) =>
        {
            EnsureNativeResizeCursors();
            UpdateHeaderExtras();
        };
        SizeChanged += (_, _) => UpdateHeaderExtras();
        DataContextChanged += (_, _) =>
        {
            if (_contentAttached) BindZone(DataContext as DesktopZoneVm);
            UpdateHeaderExtras();
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _contentAttached = true;
        EnsureNativeResizeCursors();
        BindZone(DataContext as DesktopZoneVm);
    }

    /// <summary>
    /// macOS 上 Avalonia 没有斜向缩放光标（四个角会退回十字 / 加号），
    /// 这里把分区四周的 8 条热区接管过来：清掉属主光标，指针进哪条就用哪一枚 NSCursor，
    /// 移出来恢复箭头。Windows 仍由 XAML 里的 <c>Cursor</c> 走 Avalonia 自己那套。
    /// </summary>
    private void EnsureNativeResizeCursors()
    {
        if (!OperatingSystem.IsMacOS() || _nativeCursorsHooked) return;

        var zones = new (string Name, WidgetResizeZone Zone)[]
        {
            ("ResizeGripLeft", WidgetResizeZone.Left),
            ("ResizeGrip", WidgetResizeZone.Right),
            ("ResizeGripTop", WidgetResizeZone.Top),
            ("ResizeGripBottom", WidgetResizeZone.Bottom),
            ("CornerGripTL", WidgetResizeZone.TopLeft),
            ("CornerGripTR", WidgetResizeZone.TopRight),
            ("CornerGripBL", WidgetResizeZone.BottomLeft),
            ("CornerGripBR", WidgetResizeZone.BottomRight),
        };

        var hooked = 0;
        foreach (var (name, zone) in zones)
        {
            var grip = this.FindControl<Border>(name);
            if (grip is null) continue;
            grip.Cursor = null;
            grip.PointerEntered += (_, _) => MacOsResizeCursor.Apply(zone);
            // 移动时再确认一次：Avalonia 的默认光标有可能在进入之后把它盖回去
            grip.PointerMoved += (_, _) => MacOsResizeCursor.Apply(zone);
            grip.PointerExited += (_, _) => MacOsResizeCursor.Apply(WidgetResizeZone.None);
            hooked++;
        }

        if (hooked == zones.Length) _nativeCursorsHooked = true;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ReleaseContent();
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>窗口关闭时也显式摘掉 VM 监听和内容树，避免等待下一轮布局清理。</summary>
    internal void ReleaseContent()
    {
        _contentAttached = false;
        CancelPendingClick();
        StopHoverExpandTimer();
        StopHoverWatchdog();
        _expandedByHover = false;
        _hoverExpandSuppressed = false;
        _hoverExpandedAtUtc = default;
        BindZone(null);
    }

    private void BindZone(DesktopZoneVm? zone)
    {
        if (!ReferenceEquals(_zone, zone))
        {
            if (_zone is not null) _zone.PropertyChanged -= OnZonePropertyChanged;
            UnloadZoneContent();
            _zone = zone;
            if (_zone is not null) _zone.PropertyChanged += OnZonePropertyChanged;
        }
        UpdateZoneContent();
        UpdateHeaderExtras();
    }

    private void OnZonePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or "" or nameof(DesktopZoneVm.ContentVisible) or nameof(DesktopZoneVm.Collapsed))
            UpdateZoneContent();
        else
            UpdateHeaderExtras();
    }

    /// <summary>
    /// 标题栏够宽时保留置顶图钉、置顶胶囊和加号；实测放不下才把它们收进分区菜单
    /// （菜单里一直有「置顶窗口 / 取消置顶」与「添加设备」），宽度拉回来自动恢复。
    /// </summary>
    private void UpdateHeaderExtras()
    {
        if (DataContext is not DesktopZoneVm vm) return;

        var width = Bounds.Width > 1 ? Bounds.Width : vm.Width;
        if (width <= 1) return;
        var inner = Math.Max(0, width - 28); // 标题栏 Grid 左右边距 16 + 12

        // 左侧：色条 5 + 间距 7 + 名称（最长 150）+ 计数徽标
        var nameW = Math.Min(150, MeasureHeaderText(vm.Name));
        var left = 5 + 7 + nameW + (vm.ShowCount && vm.CountText.Length > 0 ? 7 + 32 : 0);

        // 右侧常驻：锁标（可选）+ 折叠（可选）+ 菜单；额外：灯光全开全关（全屋灯光分区）+ 置顶胶囊（置顶时）+ 图钉 + 加号（仅设备分区）
        var baseRight = (vm.IsLocked ? 18 : 0) + (vm.ShowCollapse ? 26 : 0) + 24;
        var extraRight = (vm.IsTopmost ? 36 : 0) + 26 + (vm.IsDevice ? 26 : 0) + (vm.IsLights ? 92 : 0);

        var compact = inner < left + baseRight + extraRight + 8;

        // 先把显隐写一遍再走变化判断：LightsAllBar 默认是关的，灯光分区第一次量到「不挤」时
        // 如果和初始的 _headerCompact=false 相等直接 return，全开 / 全关就再也露不出来
        TopmostGroup.IsVisible = !compact;
        AddBtn.IsVisible = !compact && vm.IsDevice;
        LightsAllBar.IsVisible = !compact && vm.IsLights;

        if (_headerCompact == compact) return;
        _headerCompact = compact;
    }

    private double MeasureHeaderText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var typeface = new Typeface(TitleText.FontFamily, TitleText.FontStyle, TitleText.FontWeight);
        var formatted = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            typeface, TitleText.FontSize, Brushes.White);
        return formatted.Width;
    }

    private void UpdateZoneContent()
    {
        // 媒体 / 监控 / 空调卡展开时仍由卡面承担拖动；折叠后留下同一标题壳，才能再次展开。
        Header.IsVisible = _zone is { } zone && (((!zone.IsMedia && !zone.IsAc && !zone.IsCamera) || zone.Collapsed));
        if (_zone is not { ContentVisible: true } activeZone)
        {
            // 设备分区的内容树留着：折叠时窗口已经裁到标题栏，展开时直接复用这面宫格，
            // 不用重建（重建设备卡就是展开那一下卡顿的主因）。媒体 / 空调 / 监控折叠后仍卸载，
            // 否则播放器与摄像头画面会在收起状态下继续跑。
            if (_zone is DesktopGroupVm && ZoneContentHost.Child is not null) return;
            if (_zone is DesktopLightsVm && ZoneContentHost.Child is not null) return;
            UnloadZoneContent();
            return;
        }
        if (ZoneContentHost.Child is not null) return;

        // 监控卡：内容铺满整块高度（画面随卡片四角拉大而变大）；其它分区仍按内容自然高度顶对齐
        ZoneContentHost.VerticalAlignment = activeZone.IsCamera
            ? Avalonia.Layout.VerticalAlignment.Stretch
            : Avalonia.Layout.VerticalAlignment.Top;

        // 设备分区（设备卡 + 场景卡）套一层纵向滚动：手拉过高度之后窗口不再随内容长高，
        // 卡片一多就顶出卡面被 ClipToBounds 裁掉，后面的设备永远看不到（也滑不到）。
        // 没定高时窗口仍由 SizeToContent=Height 按内容撑高、量的是无限高约束，这层滚动条形同虚设。
        Control? content = activeZone switch
        {
            DesktopGroupVm => Scrollable(new DesktopDevicesPanel()),
            DesktopLightsVm => Scrollable(new DesktopLightsPanel()),
            DesktopMediaVm => new DesktopMediaPanel(),
            DesktopAcVm => new DesktopAcPanel(),
            // 监控分区：画面走内置解码（macOS 用 VideoToolbox），两端同一套面板
            DesktopCameraVm => new DesktopCameraPanel(),
            _ => null
        };
        if (content is null) return;
        content.DataContext = activeZone;
        ZoneContentHost.Child = content;
    }

    /// <summary>
    /// 给分区内容套一层纵向滚动条：滚动条只在内容真的放不下时出现（全局样式是 8px 胶囊、悬停才亮）。
    /// 横向一律关掉 —— 分区宽度由用户自己拉，卡片宫格会按宽度重排列数，不该出现左右滑。
    /// </summary>
    private static ScrollViewer Scrollable(Control child) => new()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        // 滚到最底时最后一行卡片不贴着卡面被切一半
        Padding = new Thickness(0, 0, 0, 2),
        Content = child,
    };

    private void UnloadZoneContent()
    {
        if (ZoneContentHost.Child is not { } content) return;

        var controls = content.GetVisualDescendants().OfType<Control>().Prepend(content).ToArray();
        ZoneContentHost.Child = null;
        foreach (var control in controls)
        {
            // 关闭独立 Popup，并清掉 ItemsControl 对设备/场景集合及生成容器的引用。
            control.ContextMenu?.Close();
            if (control is ItemsControl items) items.ItemsSource = null;
        }
        content.DataContext = null;

        // 这里不再顺手做一次全量 GC：关闭 / 解散分区后 250ms 突然压 LOH 会暂停所有托管线程，
        // 表现为鼠标顿几帧到半秒。内容树已经断开，交给 CLR 在后台按需回收即可。
    }

    /// <summary>被「加号」重复唤出时闪一下，让用户看清分区在哪。</summary>
    public void Flash()
    {
        Card.Opacity = 0.35;
        Card.Transitions = new Transitions
        {
            new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(220), Easing = new CubicEaseOut() }
        };
        Dispatcher.UIThread.Post(() => Card.Opacity = 1, DispatcherPriority.Render);
    }

    // ================= 标题栏：拖动 / 点击折叠 / 双击改名 =================

    private void OnHeaderPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (DataContext is not DesktopZoneVm vm) return;

        // 重命名浮层开着：这一下只用来让浮层失焦提交，不要再折叠 / 拖动
        if (DesktopHost.IsRenaming(vm)) return;

        // 标题栏上的按钮（折叠 / ⋯）各自处理，不进拖动
        if (IsOnHeaderButton(e.Source)) return;

        // 双击名称：进入内联重命名（先撤掉等待中的单击折叠，否则改名时窗口会先收起来）
        if (e.ClickCount >= 2 && IsPressOnTitleText(e))
        {
            CancelPendingClick();
            BeginRename();
            e.Handled = true;
            return;
        }

        // 两端同一套：按下只记起点，过阈值才算拖动（贴桌面的窗不抢焦点，
        // 按下就 Capture 会让 PointerReleased 收不到，单击折叠就永远不触发）。
        _pressOnName = IsPressOnTitleText(e);
        _pressPoint = e.GetPosition(this);
        _moved = false;
        _pressed = true;

        e.Handled = true;
    }

    private void OnHeaderMoved(object? sender, PointerEventArgs e)
    {
        if (!_pressed) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        // 锁定位置：只保留点击折叠 / 双击改名，不再把按下变成拖动。
        // 手已经明显移动过就记成拖动，松手时别再当成一次单击把分区折叠掉。
        if (_zone?.IsLocked == true)
        {
            var lockedPoint = e.GetPosition(this);
            if (Math.Abs(lockedPoint.X - _pressPoint.X) >= DragThreshold
                || Math.Abs(lockedPoint.Y - _pressPoint.Y) >= DragThreshold)
                _moved = true;
            return;
        }

        if (!_moved)
        {
            var p = e.GetPosition(this);
            if (Math.Abs(p.X - _pressPoint.X) < DragThreshold && Math.Abs(p.Y - _pressPoint.Y) < DragThreshold)
                return;
            _moved = true;
            // 先记下光标与窗口原点，再捕获：之后每一帧按屏幕光标位移推窗口
            Host?.BeginDrag();
            if (sender is Control c) e.Pointer.Capture(c);
        }

        Host?.UpdateDrag();
        e.Handled = true;
    }

    private void OnHeaderReleased(object? sender, PointerReleasedEventArgs e)
    {
        // 先把状态取出来再放捕获：Capture(null) 会同步触发 PointerCaptureLost，
        // 那个处理器会把 _pressed 清掉，顺序错了这里就会以为「没按下过」而直接 return。
        var wasPressed = _pressed;
        var moved = _moved;
        _pressed = false;
        _moved = false;

        e.Pointer.Capture(null);
        if (!wasPressed) return;

        Host?.EndDrag();
        if (moved) return;   // 拖过就不算点击

        HandleTitlePureClick();
        e.Handled = true;
    }

    private void OnHeaderCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _pressed = false;
        Host?.EndDrag();
    }

    // ================= 卡面拖动（只给没有标题栏的媒体分区用） =================
    // 媒体卡整张就是拖动面：按下落在按钮上时按钮自己吃掉事件，落到卡面空白/文字上才算拖动。
    // 这里刻意不做「点击折叠 / 双击改名」—— 没有标题栏就没有这两个动作。

    /// <summary>鼠标移入分区：折叠时按设置安排自动展开，并交给 VM 补一拍设备状态。</summary>
    private void OnZonePointerEntered(object? sender, PointerEventArgs e)
    {
        if (DataContext is not DesktopZoneVm vm) return;

        if (AppSettingsStore.HoverExpandEnabled && vm.Collapsed && !_hoverExpandSuppressed)
            StartHoverExpandTimer();

        // 即使不自动展开，也要用看门狗在「指针移出」时解除手动折叠抑制
        StartHoverWatchdog();
        vm.OnPointerEnteredZone();
    }

    /// <summary>折叠分区被悬停满 300ms 后自动展开；划过不触发。</summary>
    private void StartHoverExpandTimer()
    {
        if (!AppSettingsStore.HoverExpandEnabled || _hoverExpandSuppressed) return;
        if (DataContext is not DesktopZoneVm { Collapsed: true }) return;
        // 拖动 / 拉伸分区时按在卡片上会触发 PointerEntered，300ms 后不能自己弹开
        if (Host?.IsManipulating == true)
        {
            StopHoverExpandTimer();
            return;
        }
        if (_hoverExpandTimer is { IsEnabled: true }) return;
        _hoverExpandTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(HoverExpandDelayMs) };
        _hoverExpandTimer.Tick += OnHoverExpandTick;
        _hoverExpandTimer.Start();
    }

    private void StopHoverExpandTimer()
    {
        if (_hoverExpandTimer is not { } timer) return;
        timer.Stop();
        timer.Tick -= OnHoverExpandTick;
        _hoverExpandTimer = null;
    }

    private void OnHoverExpandTick(object? sender, EventArgs e)
    {
        StopHoverExpandTimer();
        // 双重保险：计时器排队后才开始的拖动，也不能在 tick 这一刻把它弹开
        if (Host?.IsManipulating == true) return;
        if (!AppSettingsStore.HoverExpandEnabled || _hoverExpandSuppressed) return;
        if (DataContext is not DesktopZoneVm { Collapsed: true } vm) return;
        if (!IsCursorInsideZone()) return;

        vm.Collapsed = false;
        _expandedByHover = true;
        _hoverExpandedAtUtc = DateTime.UtcNow;
        _pointerLeftAtUtc = default;
        StartHoverWatchdog();
    }

    /// <summary>
    /// 贴桌面窗是 NOACTIVATE，PointerExited 不一定可靠；
    /// 用 80ms 看门狗按系统光标位置判断指针是否还在分区窗口矩形内。
    /// </summary>
    private void StartHoverWatchdog()
    {
        if (!AppSettingsStore.HoverExpandEnabled) return;
        if (_hoverWatchdog is { IsEnabled: true }) return;
        _hoverWatchdog ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(HoverWatchdogMs) };
        _hoverWatchdog.Tick += OnHoverWatchdogTick;
        _hoverWatchdog.Start();
    }

    private void StopHoverWatchdog()
    {
        if (_hoverWatchdog is not { } timer) return;
        timer.Stop();
        timer.Tick -= OnHoverWatchdogTick;
        _hoverWatchdog = null;
        _pointerLeftAtUtc = default;
    }

    private void OnHoverWatchdogTick(object? sender, EventArgs e)
    {
        if (!AppSettingsStore.HoverExpandEnabled || (!_expandedByHover && !_hoverExpandSuppressed))
        {
            StopHoverWatchdog();
            return;
        }

        // 分区菜单是贴在窗口外的独立浮层：光标移到菜单上不算移出，菜单关掉后再重新计收起延时
        if (DataContext is DesktopZoneVm zone && DesktopHost.IsMenuOpenFor(zone))
        {
            _pointerLeftAtUtc = default;
            return;
        }

        if (IsCursorInsideZone())
        {
            _pointerLeftAtUtc = default;
            return;
        }

        var now = DateTime.UtcNow;
        if (_pointerLeftAtUtc == default)
        {
            _pointerLeftAtUtc = now;
            return;
        }
        if ((now - _pointerLeftAtUtc).TotalMilliseconds < HoverCollapseDelayMs) return;

        // 正在拖动 / 拉伸：先别收起，等手松开后由下一轮看门狗再判
        if (Host?.IsManipulating == true)
        {
            _pointerLeftAtUtc = default;
            return;
        }

        // 指针已真正移出：解除手动折叠抑制，下次移入照常展开
        _hoverExpandSuppressed = false;
        StopHoverWatchdog();
        if (!_expandedByHover) return;

        _expandedByHover = false;
        _hoverExpandedAtUtc = default;
        if (DataContext is DesktopZoneVm { Collapsed: false } vm)
            vm.Collapsed = true;
    }

    /// <summary>指针是否落在本分区窗口矩形内（物理像素）。</summary>
    private bool IsCursorInsideZone()
    {
        // 光标位置跨平台：Windows 走 GetCursorPos，macOS 走 CGEvent（CursorPosition 已封装）
        if (!CursorPosition.TryGet(out var pt)) return false;

        // macOS：没有 GetWindowRect —— 用宿主窗口的屏幕位置 + 客户区尺寸自己拼出矩形。
        // 单位统一按逻辑点（DIP）：macOS 上 Window.Position、ClientSize、CursorPosition 都是逻辑点，
        // 再乘一次 RenderScaling 会把矩形放大一倍（Retina 屏上），光标判定就永远不准。
        if (OperatingSystem.IsMacOS())
        {
            // Position 是 Window 的属性（TopLevel 上没有），这里直接取宿主分区窗
            if (TopLevel.GetTopLevel(this) is not Window win) return false;

            var size = win.ClientSize;
            var left = win.Position.X;
            var upper = win.Position.Y;
            return pt.X >= left && pt.X < left + (int)Math.Round(size.Width)
                   && pt.Y >= upper && pt.Y < upper + (int)Math.Round(size.Height);
        }

        var h = Host?.Handle ?? nint.Zero;
        if (h == nint.Zero) return false;
        if (!DesktopNative.GetWindowRect(h, out var rect)) return false;
        return pt.X >= rect.Left && pt.X < rect.Right
               && pt.Y >= rect.Top && pt.Y < rect.Bottom;
    }

    /// <summary>
    /// 手动折叠且指针仍停在分区里：抑制悬停展开，避免 300ms 后自己又弹开。
    /// 抑制由看门狗在指针真正移出后解除。
    /// </summary>
    private void SuppressHoverExpandAfterManualCollapse()
    {
        _expandedByHover = false;
        _hoverExpandedAtUtc = default;
        _pointerLeftAtUtc = default;
        StopHoverExpandTimer();

        // 开关已关：看门狗不会跑，抑制标记必须当场清掉，
        // 否则以后重新开启「移入自动展开」时这块分区会一直不响应
        if (!AppSettingsStore.HoverExpandEnabled)
        {
            _hoverExpandSuppressed = false;
            StopHoverWatchdog();
            return;
        }

        if (IsCursorInsideZone())
        {
            _hoverExpandSuppressed = true;
            StartHoverWatchdog();
        }
        else
        {
            _hoverExpandSuppressed = false;
            StopHoverWatchdog();
        }
    }

    /// <summary>
    /// 悬停刚自动展开的 600ms 内，忽略标题栏 / 收起按钮的折叠点击：
    /// 鼠标移入即展开、紧接着点一下又把刚展开的分区关掉，体验上像误触。
    /// 只拦「折叠」方向，窗口过期或分区本来就是折叠态时不拦。
    /// </summary>
    private bool IsHoverExpandClickGuarded(DesktopZoneVm vm)
        => !vm.Collapsed
           && _hoverExpandedAtUtc != default
           && (DateTime.UtcNow - _hoverExpandedAtUtc).TotalMilliseconds < HoverExpandClickGuardMs;

    /// <summary>所有用户主动折叠入口共用这一条，保证抑制与点击保护不漏。</summary>
    private void ToggleCollapseFromUser(DesktopZoneVm vm)
    {
        if (IsHoverExpandClickGuarded(vm)) return;
        if (!vm.Collapsed) SuppressHoverExpandAfterManualCollapse();
        vm.Collapsed = !vm.Collapsed;
    }

    private void OnBodyPressed(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);

        // 分区、媒体、空调、监控和数据卡一样：整块组件的空白处都能右键开自己的菜单。
        // 只避开按钮 / 开关 / 滑杆这类真正有自身右键语义的控件；设备卡上的「从分区移除」
        // 还是走它自己的 ContextMenu，不抢。
        if (point.Properties.PointerUpdateKind == PointerUpdateKind.RightButtonPressed)
        {
            if (DataContext is DesktopZoneVm zone && !IsInteractiveSource(e.Source as Visual))
            {
                e.Handled = true;
                if (CursorPosition.TryGet(out var p))
                    DesktopHost.OpenGroupMenu(zone, new PixelRect(p.X, p.Y, 1, 1));
            }
            return;
        }

        if (!point.Properties.IsLeftButtonPressed) return;
        if (DataContext is not DesktopZoneVm vm || (!vm.IsMedia && !vm.IsAc && !vm.IsCamera)) return;
        if (IsOnHeaderButton(e.Source)) return;
        // 监控画面上的按住只归画面自己（放大后平移）：不再拖着整块分区走
        if (IsCameraSurface(e.Source as Visual)) return;

        _bodyPressed = true;
        _bodyMoved = false;
        _bodyPoint = e.GetPosition(this);

        // 和标题栏同一套：过阈值才算拖动
        e.Handled = true;
    }

    /// <summary>右键落在按钮 / 开关 / 滑杆 / 输入框上时交给控件自己处理，空白处才开分区菜单。</summary>
    internal static bool IsInteractiveSource(Visual? source)
    {
        for (var visual = source; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is Button or ToggleButton or Slider or TextBox or OptionPicker) return true;
            if (visual is DesktopGroupView) break;
        }
        return false;
    }

    /// <summary>按下落在监控画面里：这一下只服务于画面自己的缩放平移，不算拖动分区。</summary>
    private static bool IsCameraSurface(Visual? source)
    {
        for (var visual = source; visual is not null and not DesktopGroupView; visual = visual.GetVisualParent())
        {
            if (visual is CameraFrameView) return true;
        }
        return false;
    }

    private void OnBodyMoved(object? sender, PointerEventArgs e)
    {
        if (!_bodyPressed) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _bodyPressed = false;
            Host?.EndDrag();
            return;
        }
        // 锁定位置：整张卡面不再跟手（媒体 / 空调 / 监控分区都吃这条）
        if (_zone?.IsLocked == true) return;

        if (!_bodyMoved)
        {
            var p = e.GetPosition(this);
            if (Math.Abs(p.X - _bodyPoint.X) < DragThreshold && Math.Abs(p.Y - _bodyPoint.Y) < DragThreshold)
                return;
            _bodyMoved = true;
            Host?.BeginDrag();
            if (sender is Control c) e.Pointer.Capture(c);
        }

        Host?.UpdateDrag();
        e.Handled = true;
    }

    private void OnBodyReleased(object? sender, PointerReleasedEventArgs e)
    {
        var wasPressed = _bodyPressed;
        _bodyPressed = false;
        _bodyMoved = false;
        e.Pointer.Capture(null);
        if (wasPressed) Host?.EndDrag();
    }

    private void OnBodyCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _bodyPressed = false;
        _bodyMoved = false;
        Host?.EndDrag();
    }

    /// <summary>标题纯点击 → 展开/收起。名称区延迟一个双击时间（双击可取消），空白区立即。</summary>
    private void HandleTitlePureClick()
    {
        if (DataContext is not DesktopZoneVm vm) return;
        if (DesktopHost.IsRenaming(vm)) return;

        if (_pressOnName) ScheduleToggle();
        else ToggleCollapseFromUser(vm);
    }

    private void ScheduleToggle()
    {
        CancelPendingClick();
        // 两端都读系统设置里的双击间隔：Windows 是 GetDoubleClickTime，
        // macOS 是 [NSEvent doubleClickInterval]（读不到才退回 500ms）。
        var ms = OperatingSystem.IsMacOS()
            ? MacOsWindowInterop.DoubleClickIntervalMs()
            : (int)DesktopNative.GetDoubleClickTime();
        if (ms <= 0) ms = 500;
        var target = DataContext as DesktopZoneVm;
        _clickTimer = DispatcherTimer.RunOnce(() =>
        {
            _clickTimer = null;
            if (target == null || DesktopHost.IsRenaming(target)) return;
            ToggleCollapseFromUser(target);
        }, TimeSpan.FromMilliseconds(ms));
    }

    private void CancelPendingClick()
    {
        _clickTimer?.Dispose();
        _clickTimer = null;
    }

    private void OnCollapseClick(object? sender, RoutedEventArgs e)
    {
        CancelPendingClick();
        if (DataContext is DesktopZoneVm vm) ToggleCollapseFromUser(vm);
    }

    /// <summary>标题栏「＋」：把设备加进这个分区（媒体分区没有这个按钮，换音箱走卡片里那一行）。</summary>
    private void OnAddDeviceClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is DesktopGroupVm g) g.AddDeviceCommand.Execute(null);
    }

    /// <summary>标题栏图钉：这块分区浮到所有窗口之上 / 放回桌面层（层级切换在宿主窗口里做）。</summary>
    private void OnPinClick(object? sender, RoutedEventArgs e)
    {
        CancelPendingClick();
        if (DataContext is DesktopZoneVm vm) vm.IsTopmost = !vm.IsTopmost;
    }

    private static bool IsOnHeaderButton(object? source)
    {
        for (var v = source as Visual; v != null; v = v.GetVisualParent())
        {
            if (v is Button) return true;
            if (v is DesktopGroupView) break;
        }
        return false;
    }

    /// <summary>按下点是否真的落在标题文字上（按几何判定，不靠命中元素 —— 文字块不参与命中测试）。</summary>
    private bool IsPressOnTitleText(PointerPressedEventArgs e)
    {
        var p = e.GetPosition(TitleNameHost);
        var t = TitleText.Bounds;
        var hit = TitleText.IsVisible && p.X >= t.X && p.X <= t.Right && p.Y >= t.Y && p.Y <= t.Bottom;
        return hit;
    }

    // ================= 全屋灯光分区：全开 / 全关 =================

private void OnLightsAllOnClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is DesktopLightsVm vm)
            vm.TurnAllOnCommand.Execute(null);
    }

    private void OnLightsAllOffClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is DesktopLightsVm vm)
            vm.TurnAllOffCommand.Execute(null);
    }

    // ================= 重命名 =================

    /// <summary>
    /// 标题双击 / 菜单「重命名」：在名称原来的位置弹一个独立输入浮层。
    /// 分区窗绝不能为了拿键盘焦点激活自己 —— 它挂在 Progman 名下，激活会把整个桌面窗口集
    /// （包括其它桌面组件的窗口）抬到普通软件之上。
    /// </summary>
    public void BeginRename()
    {
        if (DataContext is not DesktopZoneVm vm || !vm.CanRename) return;
        CancelPendingClick();
        if (TitleAnchor() is { } anchor) DesktopHost.OpenRename(vm, anchor);
    }

    /// <summary>名称文字当前的屏幕矩形（物理像素）：浮层据此盖在原位。</summary>
    private PixelRect? TitleAnchor()
    {
        if (!TitleText.IsVisible || TitleText.Bounds.Width < 1) return null;

        var topLeft = TitleText.PointToScreen(new Point(0, 0));
        var bottomRight = TitleText.PointToScreen(
            new Point(TitleText.Bounds.Width, TitleText.Bounds.Height));

        var w = bottomRight.X - topLeft.X;
        var h = bottomRight.Y - topLeft.Y;
        if (w < 1 || h < 1) return null;

        return new PixelRect(topLeft, new PixelSize(w, h));
    }

    // ================= 左右缘宽度拉伸 =================

    /// <summary>锁定位置时四周都不接拉伸手势（热区已隐藏，这里再兜一层）。</summary>
    private bool IsResizeLocked => DataContext is DesktopZoneVm { IsLocked: true };

    private void OnResizePressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsResizeLocked) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Host?.BeginResize(fromLeft: false);
        if (sender is Control c) e.Pointer.Capture(c);
        e.Handled = true;
    }

    private void OnResizeMoved(object? sender, PointerEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Host?.UpdateResize();
        e.Handled = true;
    }

    private void OnResizeReleased(object? sender, PointerReleasedEventArgs e)
    {
        Host?.EndResize();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnResizeCaptureLost(object? sender, PointerCaptureLostEventArgs e) => Host?.EndResize();

    private void OnResizeLeftPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsResizeLocked) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Host?.BeginResize(fromLeft: true);
        if (sender is Control c) e.Pointer.Capture(c);
        e.Handled = true;
    }

    private void OnResizeLeftMoved(object? sender, PointerEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Host?.UpdateResize();
        e.Handled = true;
    }

    private void OnResizeLeftReleased(object? sender, PointerReleasedEventArgs e)
    {
        Host?.EndResize();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnResizeLeftCaptureLost(object? sender, PointerCaptureLostEventArgs e) => Host?.EndResize();

    // ================= 上下缘高度拉伸 =================

    private void OnHeightTopPressed(object? sender, PointerPressedEventArgs e)
        => BeginHeightResize(sender, e, fromTop: true);

    private void OnHeightBottomPressed(object? sender, PointerPressedEventArgs e)
        => BeginHeightResize(sender, e, fromTop: false);

    /// <summary>
    /// 按住上 / 下缘：只改高度（拖上缘时下缘钉住、窗口 Y 一起挪），宽度不动。
    /// 监控卡与折叠态没有高度可拖，宿主那边会直接忽略。
    /// </summary>
    private void BeginHeightResize(object? sender, PointerPressedEventArgs e, bool fromTop)
    {
        if (IsResizeLocked) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (sender is not Control c) return;
        Host?.BeginHeightResize(fromTop);
        e.Pointer.Capture(c);
        e.Handled = true;
    }

    private void OnHeightMoved(object? sender, PointerEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Host?.UpdateCornerResize();
        e.Handled = true;
    }

    private void OnHeightReleased(object? sender, PointerReleasedEventArgs e)
    {
        Host?.EndCornerResize();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnHeightCaptureLost(object? sender, PointerCaptureLostEventArgs e) => Host?.EndCornerResize();

    // ================= 四角拉伸（宽高一起改，无固定比例） =================

    private void OnCornerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsResizeLocked) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (sender is not Control c) return;
        // Tag 是 "TL" / "TR" / "BL" / "BR"：左边看末位 L（左上、左下都不是以 L 开头），
        // 上边看首位 T。用 Contains 判两位，以后再调标签顺序也不会把左半边判成右边，
        // 那样窗口不改 X、只在右缘长出宽高，指针就在角上「不跟手」。
        var tag = c.Tag as string ?? "";
        Host?.BeginCornerResize(fromLeft: tag.Contains('L'), fromTop: tag.Contains('T'));
        e.Pointer.Capture(c);
        e.Handled = true;
    }

    private void OnCornerMoved(object? sender, PointerEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Host?.UpdateCornerResize();
        e.Handled = true;
    }

    private void OnCornerReleased(object? sender, PointerReleasedEventArgs e)
    {
        Host?.EndCornerResize();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnCornerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => Host?.EndCornerResize();

    // ================= 分区菜单 =================

    /// <summary>
    /// ⋯ 菜单：贴桌面窗拿不到键盘焦点，浮层（Flyout）在 HWND_BOTTOM 的宿主上会被压到普通窗口之下，
    /// 所以开一个独立的小窗。这里把按钮的「屏幕矩形」整个传过去，菜单才能判断下方够不够放。
    /// </summary>
    private void OnMenuClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not DesktopZoneVm vm) return;
        if (sender is not Control anchor) return;

        var topLeft = anchor.PointToScreen(new Point(0, 0));
        var bottomRight = anchor.PointToScreen(new Point(anchor.Bounds.Width, anchor.Bounds.Height));
        var rect = new PixelRect(
            topLeft.X,
            topLeft.Y,
            Math.Max(1, (int)Math.Round((double)(bottomRight.X - topLeft.X))),
            Math.Max(1, (int)Math.Round((double)(bottomRight.Y - topLeft.Y))));

        DesktopHost.OpenGroupMenu(vm, rect);
    }
}
