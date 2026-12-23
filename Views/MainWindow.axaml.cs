// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Linq;
using System.Threading.Tasks;
using MiHomeHub.Services;
using MiHomeHub.Controls;
using MiHomeHub.FloorPlan;
using MiHomeHub.Models;
using MiHomeHub.ViewModels;
using MiHomeHub.Services.FloorPlanAi;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.Views;

public partial class MainWindow : SurfaceWindow
{
    // 上次运行时保存的位置与大小，等到窗口显示后再生效
    private WindowPlacementStore.Placement? _savedPlacement;

    // 家屏：保存时窗口所在的那块显示器。它暂时不在了也不丢记录，临时落到别的屏只是借用。
    private string _homeSig = "";
    private PixelPoint _homePosition;
    private bool _hasHome;

    // true = 当前坐标只是家屏缺席时的临时落位，不能当成新位置写盘
    private bool _isExiled;
    private PixelPoint _exiledPosition;

    // 普通状态下的窗口边界，最大化 / 最小化时用它作为下次恢复的依据
    private PixelPoint _normalPosition;
    private Size _normalSize;
    private bool _hasNormalBounds;

    // 当前生效的 UI 缩放因子（1.0 = 设计尺寸）。窗口尺寸 / 最小尺寸 / 留白都按它换算，
    // 内容层由 XAML 里那层 LayoutTransformControl 等比缩放，见 Services/UiMetrics.cs。
    private double _uiScale = 1.0;

    // 因子是否已经按「真实屏幕」校过一次。构造阶段窗口还没显示、平台可能报不出屏幕，
    // 那时按 1.0 起步；显示后第一次校因子必须按记忆的设计尺寸重新落地，不能按新旧因子同比换算
    //（换算一次会多缩一轮，窗口越开越小）。
    private bool _uiScaleReady;

    // 窗口几何 + 留白正在一次性改写：中间态的画布尺寸不参与排版，改完按最终值算一次
    private bool _suspendCanvasSync;

    // 是否处于本窗口自己实现的「最大化」（正好铺满屏幕工作区）
    private bool _isMaximized;
    private PixelPoint _maximizedPosition;
    private Size _maximizedSize;

    // ---- 标题栏拖动 ----
    // 按下只登记，越过阈值才真的拖：单击不该还原窗口，也绝不能把按下变成系统的「标题栏按下」——
    // 那样双击的第二下会被系统当成双击标题栏自己去最大化，和本窗口「铺满工作区」叠在一起，
    // 用户看到的就是「先放大闪一下、再从小放大」。拖窗也因此自己算（系统的抓取点会错位）。
    private const double TitleDragThreshold = 4d;
    private bool _titleDragPending;
    private bool _titleDragging;
    private bool _titleDragManualMove;         // 是否由本次拖动开了 BeginManualMove
    private bool _titleDragEnding;
    private IPointer? _titleDragPointer;
    private Point _titleDragPressPoint;        // 按下时的客户区坐标（DIP，最大化时等于卡片坐标）
    private PixelPoint _titleDragPressCursor;  // 按下时的屏幕光标（物理像素）
    private PixelPoint _titleDragWindow;       // 真正开始拖时的窗口原点

    // 拖动/缩放期间位置连续变化，等变化停下（视为拖动结束）才写盘
    private IDisposable? _settleTimer;
    // 普通态边界采集也去抖：拖动时每个像素都会触发 PositionChanged，逐帧采集等于每帧枚举一次显示器
    private IDisposable? _boundsCaptureTimer;

    private DispatcherTimer? _gpuReleaseTimer;

    /// <summary>图标选择窗同一时间只开一个，防止右键双击连开两层。</summary>
    private bool _iconPickerOpen;
    private bool _deleteConfirmOpen;

    public MainWindow() : this(false) { }

    internal MainWindow(bool deferInitialContent)
    {
        _deferInitialContent = deferInitialContent;
        // 毛玻璃主题：只在偏好开着时挂原生磨砂宿主，再套整套玻璃画刷
        UseGlassBackdrop = ThemeStore.Glass;
        InitializeComponent();
        GlassBrushScope.ApplySolidDark(FloorPlanHost, ThemeStore.Glass);
        // 主窗口外观自定义：边框色 / 透明度，毛玻璃模式下还有底色 / 透明度
        ApplyWindowChrome();
        ThemeStore.ChromeChanged += ApplyWindowChrome;

        // 先挑缩放档：小屏 / 系统放大显示时整窗按档位缩，最小尺寸与默认尺寸都跟这个因子走。
        // 此刻窗口还没显示，屏幕取「记忆落点所在的屏」，取不到就按 1.0 起步，显示后再校。
        _savedPlacement = WindowPlacementStore.Load();
        var startFactor = ResolveStartFactor();
        ApplyUiScale(startFactor > 0 ? startFactor : 1.0, resize: false, applyDefaultSize: true);
        _uiScaleReady = startFactor > 0;

        RefreshSurfaceGeometry();
        // 任务栏图标要在建任务栏按钮之前就位，否则会永久空白
        WindowIconHelper.Apply(this);
        _normalSize = new Size(Width, Height);
        RestorePlacement();

        // 点击搜索胶囊以外的任意位置 → 收起搜索
        AddHandler(PointerPressedEvent, OnGlobalPointerPressed, RoutingStrategies.Tunnel);

        // 点击小爱/音乐浮层与唤出胶囊以外的空白区域 → 收起浮层
        AddHandler(PointerPressedEvent, OnOverlayOutsidePressed, RoutingStrategies.Tunnel);

        // 设备详情抽屉打开时，点侧栏导航 / 标题栏 / 面板外沿都算点到外面 → 收起抽屉
        AddHandler(PointerPressedEvent, OnDrawerOutsidePressed, RoutingStrategies.Tunnel);

        // 标题栏拖动：按下只登记，越过大阈值才搬窗口（见 _titleDragPending 上的说明）
        PointerMoved += OnTitleDragMoved;
        PointerReleased += OnTitleDragReleased;
        PointerCaptureLost += OnTitleDragCaptureLost;

        // DataContext 在窗口构造后由 App 注入，这里订阅属性变化来驱动抽屉滑入/滑出动画
        DataContextChanged += OnDataContextChanged;

        PositionChanged += (_, _) => QueueCaptureNormalBounds();
        SizeChanged += (_, _) =>
        {
            EnforceSizeLimits();
            SyncScaleCanvas();
            // 布局落地后再核一次：最大化还原时「窗口先缩、留白后恢复」，
            // 上面这拍读到的是无留白画布，比正文区大一圈，页面四边会被裁掉。
            Dispatcher.UIThread.Post(SyncScaleCanvas, DispatcherPriority.Loaded);
            QueueCaptureNormalBounds();
        };
        Opened += (_, _) =>
        {
            ApplySavedPlacement();
            // 上次 AI 生成户型中途退出 / 结果还没打开：等窗口站稳后回到编辑器把结果恢复出来
            Dispatcher.UIThread.Post(TryRecoverFloorPlanAiAfterStartup, DispatcherPriority.Background);
        };
        // 拖动结束的写盘挂在定时器上，关闭时补一次，避免最后一次变化随静默期丢掉
        Closing += OnClosing;

        // 可见且非最小化时，启用滚停回收和空闲检查；隐藏到后台时停止定时器。
        InitIdleMemoryTrimmer();
        Closed += (_, _) =>
        {
            ThemeStore.ChromeChanged -= ApplyWindowChrome;
            _releasedContentTrimTimer?.Stop();
            StopContentPark();
            DisplayWatcher.Changed -= OnDisplayChanged;
            if (_observedMainViewModel is not null)
            {
                _observedMainViewModel.PropertyChanged -= OnMainViewModelPropertyChanged;
                _observedMainViewModel.IconEditorRequested -= OnIconEditorRequested;
                _observedMainViewModel.DeleteConfirmRequested -= OnDeleteConfirmRequested;
            }
            _observedMainViewModel = null;
        };
    }

    // 托盘「退出」才真正结束进程；点关闭按钮只是收进托盘
    private bool _allowExit;

    /// <summary>主界面最近一次被收起的时刻（红点 / 关闭 / 托盘收起），供 macOS 激活巡检做抑制。</summary>
    internal DateTime LastHiddenUtc { get; private set; }

    public void ExitApplication()
    {
        _allowExit = true;
        // 录像还要补 moov：退出前先把抽屉、桌面监控卡和每扇独立窗上的录像一起收尾
        (DataContext as MainViewModel)?.StopCameraForShutdown();
        DesktopHost.StopAllCameraRecordings();
        // 先收大屏再收单路窗：反过来的话，单路窗关闭会让大屏那格以为「窗关了」又接一路流
        CameraWallHost.StopAllForShutdown();
        CameraPlayerHost.StopAllForShutdown();
        CameraReviewHost.StopAllForShutdown();
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Shutdown();
            // 兜底：万一某个窗口的关闭处理又把退出拦住了，进程也得真的结束，
            // 否则用户在 Dock 里点「退出」看着像没反应，只能强杀。
            DispatcherTimer.RunOnce(() => Environment.Exit(0), TimeSpan.FromMilliseconds(2500));
        }
    }

    /// <summary>
    /// 允许系统级退出（macOS Dock 退出 / ⌘Q / lifetime 关闭）把窗口真正关掉。
    /// 不放行的话，「关窗收进托盘」会把这次程序化关闭 cancel 掉，
    /// 系统收到「用户取消」(-128)，用户看着像点退出没反应。
    /// </summary>
    internal void AllowSystemShutdown()
    {
        _allowExit = true;
        _memoryTrimmersClosed = true;
        StopAutomaticMemoryTrimmers();
        _gpuReleaseTimer?.Stop();
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        DesktopLog.Write($"[closing] reason={e.CloseReason} programmatic={e.IsProgrammatic} allowExit={_allowExit}");
        // 去抖中的采集先落地，否则最后 120ms 内的挪动会丢
        _boundsCaptureTimer?.Dispose();
        _boundsCaptureTimer = null;
        CaptureNormalBounds();
        Persist();
        if (_allowExit)
        {
            _memoryTrimmersClosed = true;
            StopAutomaticMemoryTrimmers();
            _gpuReleaseTimer?.Stop();
            return;
        }
        // 系统级的「退出」（macOS：Dock 图标右键 → 退出；也包括程序自己 Shutdown）走的是
        // 程序化关闭，不该被「关窗收进托盘」这条用户交互规则拦下来：
        // 拦下来等于应用拒绝退出，用户只能强杀进程。
        //
        // 判据必须看 CloseReason，不能看 e.IsProgrammatic：自绘标题栏的叉走的是 Close()，
        // Avalonia 给它打的同样也是 programmatic=true（只是 CloseReason 为 WindowClosing），
        // 按 IsProgrammatic 放行就等于「点叉直接退出」——主窗口一没，挂在它句柄上的托盘图标
        // 也跟着被系统回收，剩下的独立画面窗还在跑，变成一个没有入口的僵尸进程。
        if (e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown)
        {
            _allowExit = true;
            _memoryTrimmersClosed = true;
            StopAutomaticMemoryTrimmers();
            _gpuReleaseTimer?.Stop();
            return;
        }
        // 关闭即退出：托盘菜单窗口还挂在 lifetime 上，只关主窗不会结束进程，统一走退出
        if (!AppSettingsStore.CloseToTray || MiHomeHub.App.TrayUnavailable)
        {
            e.Cancel = true;
            Dispatcher.UIThread.Post(ExitApplication);
            return;
        }
        e.Cancel = true;
        // 和系统窗体一样先缩小淡出，动画结束再真正收进托盘
        PlayWindowExit();
        Vm?.PausePolling();
        // 内容不在这里拆：见 UpdateMainContentLifetime / ContentParkDelay。
        // 立刻拆树 + 立即压工作集会跑两轮压缩 GC，正好卡在用户点托盘图标的时候；
        // 延迟到 ContentParkDelay 之后再由 ScheduleContentPark 停靠并排回收，那时再接 GPU 那一帧。
    }

    // ======== 隐藏后进托盘的 GPU 纹理释放（参考 Feido ReleaseRenderCacheAsync） ========
    /// <summary>
    /// 安排 GPU 纹理释放：窗口收进托盘（已 Hide、不可见）后等几秒，无感回收 Avalonia 合成纹理。
    /// 通过临时 Opacity=0 + ShowInTaskbar=false 地 Show 一帧再 Hide，用户完全无感，
    /// 但能强制合成器释放该窗口的 GPU 纹理。需真机验证显存是否回落、有无副作用；
    /// 若无效或有害，注释掉 OnClosing 中对本方法的调用即可。
    /// </summary>
    private void ScheduleGpuResourceRelease()
    {
        // 这一帧「0 透明度 Show + Hide」只为放掉 Windows 合成器里的 D3D 纹理。
        // macOS 上 Show() 会把窗口重新 order front 并把应用拉到前台，紧接着 800ms 的
        // 前台巡检就把它当成「点了 Dock 图标」，刚收起的主界面 4~7 秒后自己弹回来。
        if (OperatingSystem.IsMacOS()) return;
        _gpuReleaseTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _gpuReleaseTimer.Tick -= OnGpuReleaseTick;
        _gpuReleaseTimer.Tick += OnGpuReleaseTick;
        _gpuReleaseTimer.Stop();
        _gpuReleaseTimer.Start();
    }

    private void OnGpuReleaseTick(object? sender, EventArgs e)
    {
        _gpuReleaseTimer?.Stop();
        // 仅在确已收进托盘（不可见）时做一次无感回收
        if (IsVisible) return;
        var prevOpacity = Opacity;
        var prevTaskbar = ShowInTaskbar;
        _presentingHiddenFrame = true;
        try
        {
            Opacity = 0;
            ShowInTaskbar = false;
            Show();
            InvalidateVisual();
            Hide();
        }
        catch
        {
            // 无感回收失败不影响托盘常驻
        }
        finally
        {
            if (IsVisible) Hide();
            Opacity = prevOpacity;
            ShowInTaskbar = prevTaskbar;
            _presentingHiddenFrame = false;
        }
    }

    /// <summary>尺寸可在显示前设置；位置需等窗口真正显示后再设，见 <see cref="ApplySavedPlacement"/>。</summary>
    private void RestorePlacement()
    {
        if (_savedPlacement is null) return;
        ApplyDesignSize();
    }

    /// <summary>
    /// 按记忆里的**设计尺寸**（没有记忆就按默认设计基准）落地窗口尺寸：
    /// 实际尺寸 = 设计 × 当前因子，再夹进上下限。window.json 存的永远是设计口径，
    /// 这样换到别的缩放档再换回来也不会一会儿大一会儿小。
    /// </summary>
    private void ApplyDesignSize()
    {
        var designW = _savedPlacement is { Width: > 0 } p ? p.Width : DefaultDesignWidth;
        var designH = _savedPlacement is { Height: > 0 } q ? q.Height : DefaultDesignHeight;
        var f = _uiScale > 0 ? _uiScale : 1.0;
        Width = WindowSizeLimits.ClampWidth(designW * f, MinWidth);
        Height = WindowSizeLimits.ClampHeight(designH * f, MinHeight);
        _normalSize = new Size(Width, Height);
    }

    /// <summary>
    /// 默认窗口尺寸的设计口径：Windows 的窗口就是卡片（投影在影子窗里）；
    /// macOS 没有那圈投影留白，沿用整块 1280×800 设计版面。
    /// </summary>
    private static double DefaultDesignWidth =>
        OperatingSystem.IsMacOS() ? UiMetrics.DesignWindowWidth : UiMetrics.DesignCardWidth;

    private static double DefaultDesignHeight =>
        OperatingSystem.IsMacOS() ? UiMetrics.DesignWindowHeight : UiMetrics.DesignCardHeight;

    private void ApplySavedPlacement()
    {
        DisplayWatcher.Attach(this);
        DisplayWatcher.Changed -= OnDisplayChanged;
        DisplayWatcher.Changed += OnDisplayChanged;

        if (_savedPlacement is { } saved)
        {
            _homeSig = saved.ScreenSig;
            _homePosition = new PixelPoint(saved.X, saved.Y);
            _hasHome = true;

            // 旧版坐标是「外框左上角」，新版窗口左上角就是卡片：把落点补回那圈 34 DIP 留白，
            // 升级后卡片停在原来的位置，而不是整体向左上跳一格。
            // 旧留白在 ApplyUiScale 里按界面缩放因子缩过，再乘屏幕 DPI 才是物理偏移。
            if (saved.NeedsOriginShift)
            {
                saved.NeedsOriginShift = false;
                var anchorScreen = Screens.ScreenFromPoint(_homePosition) ?? Screens.Primary;
                var screenScale = anchorScreen?.Scaling ?? 1d;
                if (screenScale <= 0) screenScale = 1d;
                var layoutScale = saved.Scale > 0 ? saved.Scale : _uiScale;
                var offset = (int)Math.Round(UiMetrics.DesignShadowMargin * layoutScale * screenScale);
                _homePosition = new PixelPoint(_homePosition.X + offset, _homePosition.Y + offset);
            }
        }

        // 窗口真正显示后才拿得到它落在哪块屏：先按那块屏校一次因子，
        // 再按最终尺寸落位，最后把窗口夹进工作区 —— 顺序反了会用旧尺寸算落点，贴边的窗口会露出屏幕。
        FitUiToScreen();
        PlaceByHomeScreen();
        ClampIntoWorkArea();
        CaptureNormalBounds();
    }

    /// <summary>
    /// 家屏在 → 用保存的坐标；家屏被关掉/拔掉 → 等比搬到还在用的那块屏，
    /// 保存的坐标与签名都不动，等这块屏重新插上或下次开机回来时再落回原位。
    /// </summary>
    private void PlaceByHomeScreen()
    {
        if (!_hasHome) return;

        var saved = _homePosition;
        var home = MonitorLayout.FindBySignature(_homeSig)
                   // 老数据没记签名：坐标仍落在某块屏上，就当场把那块屏认作家
                   ?? (_homeSig.Length == 0 ? MonitorLayout.Holding(saved, Width, Height) : null);

        if (home is { } liveHome)
        {
            _isExiled = false;
            MoveTo(MonitorLayout.PlaceOnHome(saved, Width, Height, liveHome));
            return;
        }

        var target = MonitorLayout.Fallback();
        if (target is null) return;
        _isExiled = true;
        MoveTo(MonitorLayout.MoveOnto(saved, Width, Height, MonitorLayout.BoundsOf(_homeSig), target.Value));
        DesktopLog.Write($"[monitor] 主窗借用 {_homeSig} → {target.Value.Signature} pos={_exiledPosition}");
    }

    /// <summary>屏幕变化：家屏回来了就落回原位，家屏没了就搬到备用屏；最大化时按当前屏重铺工作区。</summary>
    private void OnDisplayChanged()
    {
        if (!_hasHome) return;
        if (_isMaximized)
        {
            MaximizeToWorkArea();
            return;
        }
        // 从大屏挪到小屏（或反过来）先换缩放档，再按新尺寸落位，否则先落位会被旧尺寸顶出屏幕
        FitUiToScreen();
        PlaceByHomeScreen();
        ClampIntoWorkArea();
        Persist();
    }

    // ======== 小屏自适应缩放（Services/UiMetrics.cs 的落地部分） ========

    /// <summary>构造阶段挑因子：优先记忆落点所在的屏，其次主屏。返回 0 = 平台还没就绪、拿不到屏幕。</summary>
    private double ResolveStartFactor()
    {
        try
        {
            var anchor = _savedPlacement is { } p ? new PixelPoint(p.X, p.Y) : default;
            var screen = (_savedPlacement is not null ? Screens.ScreenFromPoint(anchor) : null)
                         ?? Screens.Primary;
            if (screen is null) return 0d;
            var work = screen.WorkingArea;
            if (work.Width <= 0 || work.Height <= 0) return 0d;
            var scaling = screen.Scaling <= 0 ? 1 : screen.Scaling;
            return UiMetrics.Resolve(work.Width / scaling, work.Height / scaling);
        }
        catch
        {
            // 构造阶段平台还没就绪：Opened 时 FitUiToScreen 会补上
            return 0d;
        }
    }

    /// <summary>
    /// 换缩放档：缩放层 + 最小尺寸 + 留白 / 圆角 + 窗口尺寸一起换，四者必须同一因子，否则会互相错位。
    /// </summary>
    /// <param name="resize">true = 按新旧因子同比换算当前窗口尺寸（换屏热切换用）。</param>
    /// <param name="applyDefaultSize">true = 窗口还没落地，先把尺寸设成「设计基准 × 因子」。</param>
    private void ApplyUiScale(double factor, bool resize, bool applyDefaultSize = false)
    {
        factor = UiMetrics.Snap(factor);
        var old = _uiScale > 0 ? _uiScale : 1.0;
        _uiScale = factor;
        UiMetrics.Set(factor);

        // ⚠️ 换**新实例**而不是改 ScaleX：LayoutTransformControl 只监听属性变更，
        // 直接改 transform 内部字段不会触发重新测量，内容会停在旧大小（Zonex 踩过）。
        UiScaleHost.LayoutTransform = new ScaleTransform(factor, factor);

        // 留白与圆角按同一因子：投影圈跟着变小，窗口外沿的透明空隙与拖拽命中带才对得上
        ShadowMargin = UiMetrics.DesignShadowMargin * factor;
        // macOS 不留白（EffectiveShadowMargin 恒为 0），圆角就是卡片本身的观感，不跟着缩
        SurfaceCornerRadius = OperatingSystem.IsMacOS()
            ? UiMetrics.DesignCornerRadius
            : UiMetrics.DesignCornerRadius * factor;

        // 最小尺寸是「正文」口径：只有内容还带透明留白时才把留白补在外面。
        // 影子窗模式下 EffectiveShadowMargin == 0，窗口本身就是卡片，不再加 pad。
        var pad = EffectiveShadowMargin * 2;
        MinWidth = UiMetrics.DesignMinWidth * factor + pad;
        MinHeight = UiMetrics.DesignMinHeight * factor + pad;
        RefreshSurfaceGeometry();

        if (applyDefaultSize)
        {
            Width = WindowSizeLimits.ClampWidth(DefaultDesignWidth * factor, MinWidth);
            Height = WindowSizeLimits.ClampHeight(DefaultDesignHeight * factor, MinHeight);
            _normalSize = new Size(Width, Height);
        }
        else if (resize && Math.Abs(old - factor) > 0.001 && !_isMaximized)
        {
            // 窗口尺寸按新旧因子同比换算：设计尺寸不变，所以反复换屏也不会累积漂移
            var w = WindowSizeLimits.ClampWidth(Width / old * factor, MinWidth);
            var h = WindowSizeLimits.ClampHeight(Height / old * factor, MinHeight);
            Width = w;
            Height = h;
            _normalSize = new Size(w, h);
        }

        SyncScaleCanvas();
    }

    /// <summary>
    /// 缩放画布尺寸 = 窗口客户区 ÷ 因子。内容永远按设计坐标排版（1280 宽的面板就是 1280），
    /// 缩放层负责把它落到实际像素；窗口放大多少，设计画布就跟着宽多少，卡片列数照原来的规则重排。
    /// </summary>
    private void SyncScaleCanvas()
    {
        // 最大化 / 还原正在一次性改写几何：中间态的尺寸不算，改完由调用方补一次
        if (_suspendCanvasSync) return;
        var f = _uiScale > 0 ? _uiScale : 1.0;
        if (UiScaleCanvas is null) return;
        // 客户区比 Bounds 更贴近当前几何：还原 / 拖拽后的补算不会被上一帧的布局值拖住
        var width = ClientSize.Width > 1 ? ClientSize.Width : (Bounds.Width > 1 ? Bounds.Width : Width);
        var height = ClientSize.Height > 1 ? ClientSize.Height : (Bounds.Height > 1 ? Bounds.Height : Height);
        var inset = EffectiveShadowMargin;
        if (width <= inset * 2 + 1 || height <= inset * 2 + 1) return;
        var canvasWidth = (width - inset * 2) / f;
        var canvasHeight = (height - inset * 2) / f;
        if (Math.Abs(UiScaleCanvas.Width - canvasWidth) > 0.5) UiScaleCanvas.Width = canvasWidth;
        if (Math.Abs(UiScaleCanvas.Height - canvasHeight) > 0.5) UiScaleCanvas.Height = canvasHeight;
        ApplyTitleBarCompact(canvasWidth);
    }

    // 标题栏在「文字展开」形态下整排大约要 1090 设计像素（开发模式两枚胶囊、音箱胶囊、家庭名、刷新与搜索都在时）；
    // 画布窄过阈值就切紧凑形态（见 MainWindowStyles 的 Grid.TitleBar.compact）：胶囊只留图标，
    // 把空间让给最右侧的窗口按钮，关闭按钮不会再被挤出窗口。搜索框展开（32 → 252）和更新提示条
    // 出现时还会再占一截，阈值跟着放宽，宽窗口下遇到这两种情况也同样提前让位。
    private const double TitleBarCompactBaseWidth = 1180d;
    private const double TitleBarSearchExtraWidth = 220d;
    private const double TitleBarBannerExtraWidth = 350d;

    /// <summary>
    /// 按画布宽度（设计坐标，已除掉 UI 缩放因子）切换标题栏紧凑形态：
    /// 只改样式类与 ViewModel 上的可见性开关，胶囊里的文字 / 徽标由样式和绑定自行收放。
    /// </summary>
    private void ApplyTitleBarCompact(double canvasWidth)
    {
        if (double.IsNaN(canvasWidth) || canvasWidth <= 1) return;
        var limit = TitleBarCompactBaseWidth
                    + (_searchOpen ? TitleBarSearchExtraWidth : 0d)
                    + (Vm?.IsUpdateBannerVisible == true ? TitleBarBannerExtraWidth : 0d);
        var compact = canvasWidth < limit;
        if (Vm is { } vm && vm.TitleBarCompact != compact) vm.TitleBarCompact = compact;
        FindMainControl<Grid>("TitleBar")?.Classes.Set("compact", compact);
    }

    /// <summary>
    /// 按当前所在屏重挑缩放档。工作区无效（热插拔瞬态）直接跳过，
    /// 绝不在这种时候写几何 —— 那会把窗口塌成 0×0。
    /// </summary>
    private void FitUiToScreen()
    {
        var screen = Screens.ScreenFromWindow(this)
                     ?? Screens.ScreenFromPoint(Position)
                     ?? Screens.Primary;
        if (screen is null) return;
        var work = screen.WorkingArea;
        if (work.Width <= 0 || work.Height <= 0) return;
        var scaling = screen.Scaling <= 0 ? 1 : screen.Scaling;
        var workWidth = work.Width / scaling;
        var workHeight = work.Height / scaling;

        var factor = UiMetrics.Resolve(workWidth, workHeight);
        if (Math.Abs(factor - _uiScale) > 0.001)
        {
            if (_uiScaleReady)
            {
                // 正常换档：窗口尺寸按新旧因子同比换算，设计尺寸不变
                ApplyUiScale(factor, resize: true);
            }
            else
            {
                // 首次拿到真实屏幕：构造时窗口尺寸还是「设计 × 1.0」，不能同比换算（会多缩一轮），
                // 先换档，再按记忆的设计尺寸重新落地
                ApplyUiScale(factor, resize: false);
                ApplyDesignSize();
            }
        }
        _uiScaleReady = true;
    }

    /// <summary>
    /// 把窗口夹进当前屏的工作区：放不下时宁可让窗口比设计尺寸矮一点（纵向有滚动兜底），
    /// 也不能让窗口伸出工作区 —— 伸出去那截会掉到屏幕外，连底部的滚动条都看不见。
    /// 位置只往上 / 往右拉，保留「贴边探出去一点」的老摆放习惯。
    /// </summary>
    private void ClampIntoWorkArea()
    {
        if (_isMaximized) return;
        var screen = Screens.ScreenFromWindow(this)
                     ?? Screens.ScreenFromPoint(Position)
                     ?? Screens.Primary;
        if (screen is null) return;
        var work = screen.WorkingArea;
        if (work.Width <= 0 || work.Height <= 0) return;
        var scaling = screen.Scaling <= 0 ? 1 : screen.Scaling;
        var workWidth = work.Width / scaling;
        var workHeight = work.Height / scaling;
        const double Edge = 8;

        var w = WindowSizeLimits.ClampWidth(Math.Min(Width, workWidth - Edge * 2), MinWidth);
        var h = WindowSizeLimits.ClampHeight(Math.Min(Height, workHeight - Edge * 2), MinHeight);
        if (Math.Abs(Width - w) > 0.5 || Math.Abs(Height - h) > 0.5)
        {
            Width = w;
            Height = h;
            _normalSize = new Size(w, h);
        }

        // 标题条要够得着：窗口底边掉到工作区下面时整体往上提回来（Position 是物理像素，Height 是 DIP）
        var heightPx = (int)Math.Round(Height * scaling);
        var bottomPx = Position.Y + heightPx;
        var visiblePx = Math.Min(bottomPx, work.Bottom) - Math.Max(Position.Y, work.Y);
        if (visiblePx < Math.Min(160, heightPx))
        {
            var y = work.Bottom - heightPx;
            if (y < work.Y) y = work.Y;
            if (y != Position.Y) Position = new PixelPoint(Position.X, y);
        }
    }

    /// <summary>记下落点再改坐标：CaptureNormalBounds 靠这个值区分「程序搬的」和「用户拖的」。</summary>
    private void MoveTo(PixelPoint position)
    {
        _exiledPosition = position;
        if (Position != position) Position = position;
    }

    /// <summary>
    /// 画布尺寸跟着窗口几何一起写完，别等下一拍 <see cref="SyncScaleCanvas"/> 补。
    /// 不这样写的话，窗口变大的那一帧是按「新客户区 + 旧画布」排出来的：内容还是普通窗口那么大，
    /// LayoutTransformControl 把它往左上角一摆，下一帧才长满 —— 用户看到的就是
    /// 「先把窗口挪到左上角、停一下、再放大」。硬算这个尺寸不依赖 <c>Bounds</c>，所以同步就能定下来。
    /// </summary>
    private void SetCanvasFor(double windowWidth, double windowHeight, double inset)
    {
        var f = _uiScale > 0 ? _uiScale : 1.0;
        var width = (windowWidth - inset * 2) / f;
        var height = (windowHeight - inset * 2) / f;
        if (width <= 1 || height <= 1) return;
        UiScaleCanvas.Width = width;
        UiScaleCanvas.Height = height;
        ApplyTitleBarCompact(width);
    }

    /// <summary>
    /// 系统最大化会把无边框窗口撑到工作区之外（右侧、底部溢出屏幕导致内容被裁切），
    /// 所以改为自己算边界：正好铺满当前屏幕的工作区。
    /// </summary>
    private void MaximizeToWorkArea()
    {
        var screen = Screens.ScreenFromWindow(this)
                     ?? Screens.ScreenFromPoint(Position)
                     ?? Screens.Primary;
        if (screen is null) return;

        var work = screen.WorkingArea;
        // 工作区为空（屏幕对象刚失效 / 显示器热插拔的瞬态）时不能往下走：
        // 一旦把尺寸设成 0，窗口会塌成 0×0，随后平台按最小尺寸回弹，
        // 每弹一次就把最小尺寸加到窗口上（实测 1668 → 2648 → 3628 … 一路涨到几万），
        // 最后 backing store 分配失败把进程带走 —— 也就是「点绿键进全屏就闪退」。
        if (work.Width <= 0 || work.Height <= 0)
        {
            CrashLog.Write("window-maximize", new InvalidOperationException(
                $"工作区无效，已放弃放大：{work}"));
            return;
        }
        var scaling = screen.Scaling <= 0 ? 1 : screen.Scaling;

        // 还有没落盘的普通边界就补上，最大化本身不记录；此后到退出最大化前不再写
        if (_settleTimer is not null) Persist();
        _isMaximized = true;
        // 放大同样是「撤留白 + 撑满工作区」两件事：中间态的画布尺寸不算，最后按工作区排一次版
        _suspendCanvasSync = true;
        try
        {
            // 先把最重的页面内容摘掉：撑满整屏的那一帧只画外壳，能立刻出来
            BeginTransitionCover();
            // 先把系统外框压干净，再算边界：否则 Width 会被按「客户区 + frame」换算，外层溢出工作区
            ApplyWindowChromeNow();
            // 先撤掉投影留白与圆角，再铺满工作区；否则窗口矩形里会留一圈透明边、四角露出桌面
            SetSurfaceMaximized(true);
            _maximizedPosition = work.Position;
            var maxW = WindowSizeLimits.ClampWidth(work.Width / scaling, MinWidth);
            var maxH = WindowSizeLimits.ClampHeight(work.Height / scaling, MinHeight);
            _maximizedSize = new Size(maxW, maxH);
            // 外层矩形按物理像素一次写完（搬位置 + 撑大是同一次 SetWindowPos，不会出现
            // 「先跳到左上角、再放大」）。之后同步 Position / Width / Height 只是让 Avalonia 的记录对上，
            // 它们各自算出的几何会被 WM_WINDOWPOSCHANGING 改回这个矩形，不再真的动窗口。
            SetSurfaceBounds(work);
            Position = _maximizedPosition;
            Width = _maximizedSize.Width;
            Height = _maximizedSize.Height;
            // 画布同一次写完：这样铺满工作区的第一帧就是最终版面，不会先缩在左上角再长满
            SetCanvasFor(_maximizedSize.Width, _maximizedSize.Height, 0);
        }
        finally
        {
            _suspendCanvasSync = false;
            // 画布已经跟着几何写死了：这里不能再 SyncScaleCanvas —— 它读 Bounds，
            // 而 Bounds 要等这一轮布局才更新，此刻还是旧尺寸，会把刚写好的画布改回去。
            // 收尾由 OnSurfaceGeometryChanged 里那条 Background 的同步来做（那时 Bounds 已就位）。
        }
        // 平台把窗口帧读回来时偶尔会把物理像素当逻辑点（尺寸凭空放大）。
        // 下一拍核对一次，尺寸不对就钉回工作区，避免用户看到「窗口突然撑爆」。
        ScheduleUncover();
        Dispatcher.UIThread.Post(ReassertMaximizedBounds, DispatcherPriority.Background);
    }

    /// <summary>放大后复核尺寸：被平台读歪了就钉回工作区尺寸。</summary>
    private void ReassertMaximizedBounds()
    {
        if (!_isMaximized || _maximizedSize.Width <= 0) return;
        if (Math.Abs(Width - _maximizedSize.Width) <= 2 && Math.Abs(Height - _maximizedSize.Height) <= 2) return;
        var w = WindowSizeLimits.ClampWidth(_maximizedSize.Width, MinWidth);
        var h = WindowSizeLimits.ClampHeight(_maximizedSize.Height, MinHeight);
        CrashLog.Write("window-maximize", new InvalidOperationException(
            $"放大后尺寸被读歪，已钉回：{Width}x{Height} → {w}x{h}"));
        Width = w;
        Height = h;
    }

    /// <summary>
    /// 窗口是否还停在铺满工作区的那圈边界上。系统还原、贴边分屏等不经过本窗口的退出方式
    /// 只会改变几何，所以以几何为准，避免 _isMaximized 卡住后普通边界再也不更新。
    /// 2 DIP 容差是设备像素取整误差。
    /// </summary>
    private bool IsOnMaximizedBounds()
    {
        if (Position == _maximizedPosition && Math.Abs(Width - _maximizedSize.Width) <= 2
            && Math.Abs(Height - _maximizedSize.Height) <= 2) return true;

        // 修改系统缩放后，同一个工作区的 DIP 尺寸会变化。仍铺满时保留还原前的普通边界。
        if (!UseShadowHost || Screens.ScreenFromWindow(this) is not { } screen) return false;
        var work = screen.WorkingArea;
        if (screen.Scaling <= 0 || work.Width <= 0 || work.Height <= 0 || Position != work.Position
            || Math.Abs(Width - work.Width / screen.Scaling) > 2
            || Math.Abs(Height - work.Height / screen.Scaling) > 2) return false;
        _maximizedPosition = Position;
        _maximizedSize = new Size(Width, Height);
        return true;
    }

    /// <summary>
    /// 还原到普通尺寸。
    /// <paramref name="grabPoint"/> 非空表示「用户正按着标题栏拖」：还原落点不再用记忆里的旧位置，
    /// 而是把同一处标题栏送到光标底下。否则窗口会先跳回上次的普通位置，鼠标还留在原处，
    /// 拖起来就是隔空拽（用户反馈「最大化时拖窗口会瞬间缩小，但它不在鼠标位置」）。
    /// </summary>
    private void RestoreFromMaximize(Point? grabPoint = null)
    {
        // 还原是「缩回 + 搬回 + 撤留白」三件事，中间态的画布尺寸不算数：
        // 不然内容会先按「全屏、无留白」排一遍版，隔一帧再按「普通、有留白」排一遍，
        // 用户看到的就是缩小的那一下抖一下 / 卡一下。这里只按最终几何排一次。
        _suspendCanvasSync = true;
        var canvasWritten = false;
        try
        {
            // 同上：还原这一帧也先把页面内容摘掉，外壳先到位
            BeginTransitionCover();
            // 先压干净外框，避免 Width/Height 被按「客户区 + frame」换算成溢出的外层矩形
            ApplyWindowChromeNow();
            _isMaximized = false;
            if (_hasNormalBounds)
            {
                // 还原用的普通边界同样要夹上限：它可能来自当年跑飞的那次拖拽
                var restoreW = WindowSizeLimits.ClampWidth(_normalSize.Width, MinWidth);
                var restoreH = WindowSizeLimits.ClampHeight(_normalSize.Height, MinHeight);
                // 落点所在的屏决定换算比例：拖动还原看光标落在哪块屏，其它路径看记忆位置。
                // macOS 的落位单位是逻辑点（Screen.Scaling 恒为 1），拿不到屏时也不能退回
                // 窗口的 RenderScaling（Retina 上是 2），否则尺寸会被放大一倍。
                var anchor = grabPoint is { } grab ? this.PointToScreen(grab) : _normalPosition;
                var scale = Screens.ScreenFromPoint(anchor)?.Scaling
                            ?? (OperatingSystem.IsMacOS() ? 1 : RenderScaling);
                if (scale <= 0) scale = 1;
                var origin = grabPoint is { } point ? GrabRestoreOrigin(point, restoreW, scale) : _normalPosition;
                // 同样是「缩回 + 搬回」一次写完：分两步会让窗口先缩在原地、再跳回原位。
                SetSurfaceBounds(new PixelRect(origin, new PixelSize(
                    (int)Math.Round(_normalSize.Width * scale),
                    (int)Math.Round(_normalSize.Height * scale))));
                Position = origin;
                Width = restoreW;
                Height = restoreH;
                // 同理：画布跟几何一次写完，缩回去的第一帧就是最终版面
                SetCanvasFor(restoreW, restoreH, ContentInset);
                canvasWritten = true;
            }
            // 尺寸先回到普通边界再放回留白，避免还原瞬间卡片被工作区裁一圈
            SetSurfaceMaximized(false);
        }
        finally
        {
            _suspendCanvasSync = false;
            // 画布尺寸已经跟着几何写死了就别再同步：此刻 Bounds 还没回来，
            // SyncScaleCanvas 会拿旧尺寸把刚写好的画布又改回去，中间帧照样缩在左上角。
            if (!canvasWritten) SyncScaleCanvas();
        }
        // 同样复核一次：还原后尺寸被平台读歪的话钉回普通边界
        ScheduleUncover();
        if (_hasNormalBounds)
            Dispatcher.UIThread.Post(() =>
            {
                if (_isMaximized) return;
                var w = WindowSizeLimits.ClampWidth(_normalSize.Width, MinWidth);
                var h = WindowSizeLimits.ClampHeight(_normalSize.Height, MinHeight);
                if (Math.Abs(Width - w) <= 2 && Math.Abs(Height - h) <= 2) return;
                Width = w;
                Height = h;
            }, DispatcherPriority.Background);
    }

    /// <summary>
    /// 放大 / 还原时先让「撑满整屏」这一帧变便宜：把最重的页面内容（Carousel 里那一整页卡片）
    /// 摘掉，窗口立刻就能按新尺寸出一帧（外壳：标题栏、侧栏、面板底色），
    /// 下一拍再挂回去，卡片随后一次画完。
    /// 这台机器整窗重画要 0.3~0.5 秒，不这么做的话，新尺寸的帧出来之前屏幕上一直是
    /// 旧尺寸的那一帧贴在左上角 —— 用户看到的就是「先挪到左上角、停一下、再放大」。
    /// </summary>
    private void BeginTransitionCover()
    {
        if (_transitionCovered || PageCarousel is not { } carousel) return;
        _transitionCovered = true;
        carousel.IsVisible = false;
    }

    /// <summary>把 <see cref="BeginTransitionCover"/> 摘掉的页面挂回去（排在下一轮消息循环，让外壳先出帧）。</summary>
    private void ScheduleUncover()
    {
        if (!_transitionCovered) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_transitionCovered) return;
            _transitionCovered = false;
            if (PageCarousel is { } carousel) carousel.IsVisible = true;
        }, DispatcherPriority.Background);
    }

    private bool _transitionCovered;

    /// <summary>
    /// 按光标在最大化卡片上的位置，算出还原后的窗口原点：横向按光标在卡片宽度上的比例落到
    /// 还原后的卡片上，纵向保持同样的标题栏抓取高度，并补上只有普通态才有的投影留白
    /// （留白是客户区里的一圈透明边，不补偿的话标题栏会落在光标上方一截，还是隔空）。
    /// </summary>
    private PixelPoint GrabRestoreOrigin(Point grab, double restoreWidth, double scale)
    {
        var cursor = this.PointToScreen(grab);
        // 最大化时留白为 0，光标在窗口里的坐标就等于在卡片上的坐标
        var maxWidth = _maximizedSize.Width > 0 ? _maximizedSize.Width : Width;
        var fraction = maxWidth > 0.5 ? Math.Clamp(grab.X / maxWidth, 0d, 1d) : 0.5;
        // 此刻 _surfaceMaximized 还没撤，EffectiveShadowMargin 仍是 0，按声明值直接取。
        // 影子窗模式下内容没有留白，还原落点就是卡片左上角。
        var margin = ContentInset;
        var cardWidth = Math.Max(1d, restoreWidth - margin * 2);
        return new PixelPoint(
            cursor.X - (int)Math.Round((margin + fraction * cardWidth) * scale),
            cursor.Y - (int)Math.Round((margin + grab.Y) * scale));
    }

    /// <summary>
    /// 外壳三层（投影 / 卡片 / 裁剪）的留白与圆角由 <see cref="SurfaceWindow"/> 统一同步，
    /// 这里只补一件主窗专属的事：留白一变，内容画布就得重算（画布 = 客户区 − 两侧留白）。
    ///
    /// 之前只在 SizeChanged 里同步，而还原最大化时窗口尺寸与留白是分两步写的
    /// （SetSurfaceBounds 的 WM_SIZE 是同步回来的，那一刻留白还是最大化的 0），
    /// 结果画布按「客户区 − 0」算大一整圈，内容被居中裁掉四周 —— 用户看到的就是
    /// 「最大化再恢复后标题栏跑出卡片、右边和下边被切掉」。排到布局之后补一次。
    /// </summary>
    protected override void OnSurfaceGeometryChanged()
    {
        base.OnSurfaceGeometryChanged();
        RefreshGlassBackdrop();
        Dispatcher.UIThread.Post(SyncScaleCanvas, DispatcherPriority.Background);
    }

    /// <summary>GPU 回收那一下 0 透明度 Show/Hide 不是给用户看的，别把玻璃宿主也带出来闪一帧。</summary>
    protected override bool GlassBackdropBlocked => _presentingHiddenFrame;

    /// <summary>设置里切换毛玻璃主题后由 VM 调用：按已保存的偏好开关原生磨砂宿主。</summary>
    public void ApplyGlassMode()
    {
        SetGlassBackdrop(ThemeStore.Glass);
        ApplyWindowChrome();
    }

    /// <summary>
    /// 主窗口外观自定义：边框色 / 透明度；毛玻璃底色 / 透明度只在毛玻璃主题下生效。
    /// 颜色留空（跟随主题）时取当前主题自带的默认色，但透明度仍按滑杆存的值走，
    /// 所以默认色块下单独调透明度也生效。
    /// </summary>
    private void ApplyWindowChrome()
    {
        var borderHex = string.IsNullOrWhiteSpace(ThemeStore.MainBorderHex)
            ? ThemeStore.DefaultBorderHex
            : ThemeStore.MainBorderHex;
        ShellBorderBrush = Color.TryParse(borderHex, out var borderColor)
            ? new SolidColorBrush(borderColor, Math.Clamp(ThemeStore.MainBorderOpacity / 100.0, 0, 1))
            : null;

        // 实色主题不收自定义底色：直接回落主题 BgBrush；
        // 毛玻璃模式下只有磨砂宿主真的生效才用半透明底色，挂不上（系统透明效果关 / 合成层失败）
        // 时也必须回落实色，否则外壳透出桌面、内容面板却是实底，整窗背景会裂成两块。
        var bgHex = string.IsNullOrWhiteSpace(ThemeStore.GlassBgHex)
            ? ThemeStore.DefaultGlassBgHex
            : ThemeStore.GlassBgHex;
        ShellBackground = ThemeStore.Glass && IsGlassBackdropActive && Color.TryParse(bgHex, out var bgColor)
            ? new SolidColorBrush(bgColor, Math.Clamp(ThemeStore.GlassBgOpacity / 100.0, 0, 1))
            : null;
    }

    /// <summary>毛玻璃开关变化时，户型工作区（3D 总览 / 户型编辑）挂上深色实底，整页不走玻璃。</summary>
    protected override void OnGlassBackdropChanged(bool active)
    {
        base.OnGlassBackdropChanged(active);
        if (FloorPlanHost is { } host) GlassBrushScope.ApplySolidDark(host, active && ThemeStore.Glass);
        ApplyWindowChrome();
        if (!active && ThemeStore.Glass && DataContext is MainViewModel vm)
        {
            vm.Log(GlassUnavailableReason == "系统透明效果未开"
                ? "系统「透明效果」未开启，毛玻璃暂不可用，已回退深色"
                : "毛玻璃暂时不可用，已回退深色");
        }
    }

    private IBrush? _resizePageMask;
    private bool _resizeLite;

    /// <summary>
    /// 拖边框改尺寸时整窗每帧都要重绘，先卸掉页面顶部的渐变 OpacityMask（Skia 会为它建一整块离屏图层再合成）。
    /// 投影已经由独立影子窗承载，不再参与主窗重绘；影子窗保持可见，松手后只补记最终落位。
    /// 纯移动不触发（移动不重排内容，卸了反而白闪一下）。
    /// </summary>
    protected override void OnResizeInteractionChanged(bool resizing)
    {
        // 投影层由基类负责临时摘掉 / 补回，这里只管主窗自己的页面蒙版
        base.OnResizeInteractionChanged(resizing);
        if (resizing)
        {
            if (_resizeLite) return;
            _resizeLite = true;
            if (PageCarousel is { } liteCarousel)
            {
                _resizePageMask = liteCarousel.OpacityMask;
                liteCarousel.OpacityMask = null;
            }
            return;
        }

        if (_resizeLite)
        {
            _resizeLite = false;
            // 不还原旧蒙版：窗口尺寸变了，蒙版的渐变端点是按旧高度拼的。由它按当前滚动位置重挂一次。
            _resizePageMask = null;
            SyncPageTopFade();
        }
        // 纯移动也会走到这里：拖动期间的分帧事件被跳过，松手后必须补记最终落位，否则下次启动回旧位置。
        QueueCaptureNormalBounds();
    }

    /// <summary>
    /// 窗体入场：卡片从小放大，影子窗同节奏一起亮起来。
    /// 只动窗体（卡片透明度 / 缩放），里面的页面另有各自的入场动画。
    /// 收起态当场摆好，淡入排到这一帧渲染之前 —— 先 Show 再归零的话第一帧会整块亮一遍。
    /// </summary>
    private void QueueWindowEntrance()
    {
        SnapSurfaceToEnter();
        PrepareShadowEntrance();
        // 玻璃宿主不收起：收起会让窗口先以实色缩小 / 淡入，落定后再突然变回毛玻璃；
        // PlaySurfaceEntrance 会让宿主跟着卡片同一缩放一起放大（见 SurfaceWindow）。
        Dispatcher.UIThread.Post(() =>
        {
            PlaySurfaceEntrance();
            PlayShadowEntrance();
        }, DispatcherPriority.Render);
    }

    // ================= 窗体收起动画（关窗进托盘 / 最小化） =================

    /// <summary>收起动画时长，与 SurfaceWindow / ShadowWindow 的入场同一个数。</summary>
    private static readonly TimeSpan WindowExitDuration = TimeSpan.FromMilliseconds(190);

    private IDisposable? _windowShrinkTimer;
    private bool _windowShrinking;

    /// <summary>收进托盘：先像系统窗体那样缩小淡出，动画结束再真正 Hide。</summary>
    private void PlayWindowExit() => PlayWindowShrink(Hide);

    /// <summary>最小化：同样先缩小淡出，动画结束再真的收到任务栏。</summary>
    private void PlayWindowMinimize() => PlayWindowShrink(() => WindowState = WindowState.Minimized);

    /// <summary>
    /// 窗口「收起来」的统一动画：卡片缩小淡出、影子跟着缩。
    /// 这期间窗口还看得见，点托盘 / 重复启动唤回会走 <see cref="CancelWindowShrink"/> 把这次收起撤掉。
    /// </summary>
    private void PlayWindowShrink(Action finish)
    {
        if (_windowShrinking || _presentingHiddenFrame) return;
        if (!IsVisible)
        {
            finish();
            return;
        }

        _windowShrinking = true;
        // 收起动画期间玻璃宿主跟着卡片一起缩小（见 SurfaceWindow），不切回实色
        // 先把「动画播完再收」排上，动画本身出任何岔子都不会让窗口滞留
        _windowShrinkTimer = DispatcherTimer.RunOnce(() =>
        {
            _windowShrinkTimer = null;
            if (!_windowShrinking) return;
            _windowShrinking = false;
            finish();
        }, WindowExitDuration);
        PlaySurfaceExit();
        PlayShadowExit();
    }

    /// <summary>取消正在播的收起动画：用户刚把窗口叫回来，别把播完的动画真的收掉。</summary>
    internal void CancelWindowShrink()
    {
        if (!_windowShrinking) return;
        _windowShrinking = false;
        _windowShrinkTimer?.Dispose();
        _windowShrinkTimer = null;
        // 从当前的缩小态弹回原尺寸；直接落回终值会显得硬切
        PlaySurfaceEntrance();
        PlayShadowEntrance();
        Vm?.ResumePolling();
    }

    /// <summary>最小化按钮 / Win+↓ / 任务栏菜单：先播收起动画，结束再真正最小化。</summary>
    protected override bool OnMinimizeRequested()
    {
        if (!IsVisible || WindowState == WindowState.Minimized) return false;
        PlayWindowMinimize();
        return true;
    }

    /// <summary>系统（Win+↑、贴边）发起的最大化同样会溢出屏幕，转成自己实现的铺满工作区。</summary>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        // 从最小化恢复：同样先摆回收起态，等这一帧渲染前再淡回来。
        // 必须赶在基类处理 WindowState 之前 —— 基类在同一步里就会把影子窗叫上屏。
        // macOS 不走这套：原生窗口已经由 AppKit / 托盘唤回放回屏幕上，再摆回收起态重放
        // 入场会让刚出来的窗口闪一下（亮→透明→淡入）；恢复时保持终态直接显示即可。
        var restoring = change.Property == WindowStateProperty
                        && change.GetOldValue<WindowState>() == WindowState.Minimized
                        && change.GetNewValue<WindowState>() == WindowState.Normal
                        && IsVisible && !_presentingHiddenFrame
                        && !OperatingSystem.IsMacOS();
        if (restoring) QueueWindowEntrance();

        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty || change.Property == WindowStateProperty)
        {
            UpdateMainContentLifetime();
            UpdateAutomaticMemoryTrimmerActivity();
        }
        // 收进托盘（Hide）后不再轮询；从托盘 Show 回来要恢复。
        // 之前只处理了「最小化」这条路径，Hide→Show 时 WindowState 没有变化，轮询会一直停着。
        if (change.Property == IsVisibleProperty)
        {
            // GPU 纹理回收会临时 Show/Hide 一帧，不能把它当成用户唤出/收起
            if (_presentingHiddenFrame) return;
            if (IsVisible && WindowState != WindowState.Minimized) Vm?.ResumePolling();
            else if (!IsVisible)
            {
                // 记下收起时刻：macOS 的「激活即唤回」要避开用户刚关窗的那几秒
                LastHiddenUtc = DateTime.UtcNow;
                Vm?.PausePolling();
                // 收起动画把卡片缩到了 0：窗口看不见时复位，之后任何路径再显示都不会是空白
                _windowShrinking = false;
                ResetSurfaceEntrance();
            }
        }
        if (change.Property == WindowStateProperty)
        {
            // 最小化到任务栏：内容也先留着，恢复时不用重建（见 UpdateMainContentLifetime）
            if (WindowState == WindowState.Minimized)
            {
                Vm?.PausePolling();
                // 收起动画已经把卡片缩到透明：这里复位，恢复时任何路径都不会是空白
                _windowShrinking = false;
                ResetSurfaceEntrance();
                return;
            }
            // 从最小化恢复：重启状态轮询
            Vm?.ResumePolling();
            if (WindowState != WindowState.Maximized) return;

            if (OperatingSystem.IsMacOS())
            {
                // macOS：自己把窗口帧铺到工作区后，系统会认为窗口已经「zoom」，
                // Avalonia 随即把 WindowState 报成 Maximized。
                // 这时绝不能反手设回 Normal —— 原生窗口会被 unzoom 成 0×0，
                // 接着平台按最小尺寸回弹，每回弹一次就把最小尺寸加到窗口上
                // （实测 1668 → 2648 → 3628 … 一路涨到上万），
                // 最后 backing store 分配失败，进程直接闪退（用户报「点绿键进全屏就闪退」）。
                // 这里只认下这个状态：铺满工作区本来就是我们想要的效果。
                Dispatcher.UIThread.Post(() =>
                {
                    if (WindowState != WindowState.Maximized) return;
                    if (!_isMaximized)
                    {
                        // 只有当窗口确实铺满了某块屏的工作区时才认下这个「最大化」状态；
                        // 否则是还原之后平台残留的旧状态，认下会把窗口又拽回去铺满。
                        var zoomed = false;
                        foreach (var s in Screens.All)
                        {
                            var work = s.WorkingArea;
                            if (work.Width <= 0 || work.Height <= 0) continue;
                            if (Math.Abs(Width - work.Width) <= 2 && Math.Abs(Height - work.Height) <= 2)
                            {
                                zoomed = true;
                                break;
                            }
                        }
                        if (!zoomed) return;
                        CaptureNormalBounds();
                        _isMaximized = true;
                        _maximizedPosition = Position;
                        _maximizedSize = new Size(Width, Height);
                    }
                    ReassertMaximizedBounds();
                }, DispatcherPriority.Background);
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (WindowState != WindowState.Maximized) return;
                WindowState = WindowState.Normal;
                MaximizeToWorkArea();
            }, DispatcherPriority.Background);
        }
    }

    /// <summary>
    /// 尺寸的兜底闸门：任何路径（拖边、平台回读、还原）把窗口撑得超过上限时，
    /// 立刻拉回上限。macOS 上超大的窗口帧会被 AppKit 裁一轮、再被 Avalonia 当成逻辑点读回来，
    /// 一来一回就放大一轮，最后 backing store 分配失败把进程带走（用户报「点绿键进全屏就闪退」）。
    /// </summary>
    private void EnforceSizeLimits()
    {
        if (double.IsNaN(Width) || double.IsNaN(Height)) return;
        if (Width <= WindowSizeLimits.MaxExtent && Height <= WindowSizeLimits.MaxExtent) return;

        var w = WindowSizeLimits.ClampWidth(Width, MinWidth);
        var h = WindowSizeLimits.ClampHeight(Height, MinHeight);
        CrashLog.Write("window-size", new InvalidOperationException(
            $"窗口尺寸超出上限，已拉回：{Width}x{Height} → {w}x{h}"));
        Width = w;
        Height = h;
    }

    /// <summary>
    /// 尺寸 / 位置变化的采集不逐帧做：去抖到变化停下 120ms 再算一次。
    /// 拖动时每帧都会触发事件，逐次采集会让 UI 线程在每一帧枚举一遍显示器（EnumDisplayMonitors + DPI 查询）。
    /// 最大化的正常路径由 <see cref="ToggleMaximize"/> 同步采集，不依赖这里。
    /// </summary>
    private void QueueCaptureNormalBounds()
    {
        if (IsInSizeMove)
        {
            // 拖起来了：把之前排下的那次也撤掉，别在拖动中途去枚举显示器
            _boundsCaptureTimer?.Dispose();
            _boundsCaptureTimer = null;
            return;
        }
        _boundsCaptureTimer?.Dispose();
        _boundsCaptureTimer = DispatcherTimer.RunOnce(() =>
        {
            _boundsCaptureTimer = null;
            // 静默期里用户开始拖了：这次采集作废，松手后 EndManualMove 会重新排一次
            if (IsInSizeMove) return;
            CaptureNormalBounds();
        }, TimeSpan.FromMilliseconds(120));
    }

    private void CaptureNormalBounds()
    {
        if (WindowState != WindowState.Normal) return;
        if (_isMaximized && IsOnMaximizedBounds()) return;
        if (double.IsNaN(Width) || Width <= 0 || double.IsNaN(Height) || Height <= 0) return;
        // 离谱的尺寸不进「普通边界」：否则它会被还原时原样写回平台，继续滚雪球
        if (!WindowSizeLimits.IsSane(Width, Height)) return;
        // 系统贴边或换屏退出自定义最大化时也要恢复圆角和投影。
        if (_isMaximized)
        {
            _isMaximized = false;
            SetSurfaceMaximized(false);
        }
        // 借用别的屏期间用户自己挪了窗口 = 重新安家，此后这个位置就是它的家，照旧写盘
        if (_isExiled && Position != _exiledPosition) _isExiled = false;
        _normalPosition = Position;
        _normalSize = new Size(Width, Height);
        _hasNormalBounds = true;
        if (!_isExiled)
        {
            _homePosition = _normalPosition;
            _homeSig = MonitorLayout.SignatureAt(_normalPosition, Width, Height);
            _hasHome = true;
        }
        QueuePersist();
    }

    /// <summary>位置/尺寸变化不停写盘，只在下一次变化前静默 300ms（拖动结束）时写一次。</summary>
    private void QueuePersist()
    {
        _settleTimer?.Dispose();
        _settleTimer = DispatcherTimer.RunOnce(() =>
        {
            _settleTimer = null;
            Persist();
        }, TimeSpan.FromMilliseconds(300));
    }

    private void Persist()
    {
        _settleTimer?.Dispose();
        _settleTimer = null;
        if (_isMaximized || !_hasNormalBounds) return;
        // 因子还没按真实屏幕校过时不落盘：那一刻的尺寸还是「设计 × 1.0」，按设计口径存会把值写歪
        if (!_uiScaleReady) return;
        // 借用别的屏期间写的仍是家屏坐标，尺寸按当下的记。
        // 尺寸按**设计口径**落盘（÷ 缩放因子）：下次换了缩放档，窗口按新档还原，不会越记越小。
        var f = _uiScale > 0 ? _uiScale : 1.0;
        WindowPlacementStore.Save(_homePosition.X, _homePosition.Y,
            _normalSize.Width / f, _normalSize.Height / f, _homeSig, f);
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2)
        {
            EndTitleDrag();
            ToggleMaximize();
            return;
        }
        // 只是登记「可能要拖」：不还原、不发任何系统标题栏消息，
        // 系统那边的标题栏双击语义（自己去最大化）就不会插进来。
        _titleDragPending = true;
        _titleDragging = false;
        _titleDragPointer = e.Pointer;
        _titleDragPressPoint = e.GetPosition(this);
        // 此刻窗口还没动，按下点的屏幕坐标就是光标的屏幕坐标（多屏负坐标也算得对）
        _titleDragPressCursor = this.PointToScreen(_titleDragPressPoint);
        e.Pointer.Capture(this);
    }

    private void OnTitleDragMoved(object? sender, PointerEventArgs e)
    {
        if (!_titleDragPending && !_titleDragging) return;

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            EndTitleDrag();
            return;
        }

        var point = e.GetPosition(this);
        if (_titleDragPending)
        {
            if (Math.Abs(point.X - _titleDragPressPoint.X) < TitleDragThreshold &&
                Math.Abs(point.Y - _titleDragPressPoint.Y) < TitleDragThreshold)
                return;

            // 真的开始拖了才接管：最大化先按光标位置还原（标题栏落到鼠标下面），再自己搬窗口
            if (_isMaximized) RestoreFromMaximize(_titleDragPressPoint);
            BeginManualMove();
            _titleDragManualMove = true;
            _titleDragPending = false;
            _titleDragging = true;
            _titleDragWindow = Position;
        }

        // 位移取屏幕光标的差值：窗口跟着自己的移动换客户区原点，用客户区坐标算会越拖越歪
        if (!CursorPosition.TryGet(out var cursor)) return;
        var x = _titleDragWindow.X + cursor.X - _titleDragPressCursor.X;
        var y = _titleDragWindow.Y + cursor.Y - _titleDragPressCursor.Y;
        if (Position.X != x || Position.Y != y) Position = new PixelPoint(x, y);
        e.Handled = true;
    }

    private void OnTitleDragReleased(object? sender, PointerReleasedEventArgs e)
    {
        // EndTitleDrag 里的 EndManualMove 会走 OnResizeInteractionChanged(false)，
        // 那条路径已经补记最终落位，这里不用再排一次采集。
        if (_titleDragPending || _titleDragging) EndTitleDrag();
    }

    private void OnTitleDragCaptureLost(object? sender, PointerCaptureLostEventArgs e) => EndTitleDrag();

    private void EndTitleDrag()
    {
        // 释放指针捕获会同步抬 PointerCaptureLost，这里再进来一次就会把收尾做两遍
        if (_titleDragEnding) return;
        _titleDragEnding = true;
        try
        {
            _titleDragPending = false;
            _titleDragging = false;
            var pointer = _titleDragPointer;
            _titleDragPointer = null;
            pointer?.Capture(null);
            // 拖动期间按「用户正在拖」对待，结束要补一次 chrome 修复并通知派生逻辑补记落位
            if (_titleDragManualMove)
            {
                _titleDragManualMove = false;
                EndManualMove();
            }
        }
        finally
        {
            _titleDragEnding = false;
        }
    }

    private void OnMinClick(object? sender, RoutedEventArgs e) => PlayWindowMinimize();

    private void OnMaxClick(object? sender, RoutedEventArgs e) => ToggleMaximize();

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    // ---------- macOS 红绿灯 ----------
    // 红：把窗口收起来但应用继续活着（原生 mac 的语义：点红点只是关掉这一扇窗，
    // 菜单栏图标还在，程序不退出）。这里直接 Hide + 停轮询，不走 Close：
    // Close 会触发 OnClosing 的「关闭时收进托盘」分支，行为取决于那个设置；
    // 而原生红点就是「隐藏这一扇窗」，与设置无关。
    private void OnMacCloseClick(object? sender, RoutedEventArgs e)
    {
        // 托盘没建起来时 Hide 等于把唯一入口藏掉（Dock 图标也找不到窗口）；
        // 这种降级状态下红点按「关闭应用」处理，Windows 的关闭按钮同样走退出。
        if (MiHomeHub.App.TrayUnavailable)
        {
            ExitApplication();
            return;
        }
        Hide();
        Vm?.PausePolling();
        // 同样不立刻拆树，交给 ContentParkDelay 后的延迟停靠与回收
    }

    // 黄：最小化到 Dock。macOS 上 WindowState=Minimized 会真的把 NSWindow
    // 收进 Dock（原生 miniaturize），点 Dock 图标能还原。
    private void OnMacMinClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    // 绿：铺满工作区。Avalonia 的 macOS 后端把 WindowState.FullScreen 只当状态位，
    // 不改窗口尺寸（实测 bounds 不变），所以这里用「铺满工作区」这一档，
    // 行为上等同原生 mac 里「不支持全屏的窗口按绿键放大」。
    private void OnMacZoomClick(object? sender, RoutedEventArgs e) => ToggleMaximize();

    internal void ToggleMaximize()
    {
        if (_isMaximized)
        {
            RestoreFromMaximize();
            return;
        }
        CaptureNormalBounds();
        MaximizeToWorkArea();
    }

    private void OnGotoHome(object? sender, RoutedEventArgs e)
    {
        CloseFloorPlan();
        if (Vm != null) Vm.SelectedNavIndex = 0;
    }

    private void OnGotoScenes(object? sender, RoutedEventArgs e)
    {
        CloseFloorPlan();
        if (Vm != null) Vm.SelectedNavIndex = 2;
    }

    private void OnGotoHotkeys(object? sender, RoutedEventArgs e)
    {
        CloseFloorPlan();
        if (Vm != null) Vm.SelectedNavIndex = 3;
    }

    private void OnGotoThirdParty(object? sender, RoutedEventArgs e)
    {
        if (Vm != null) Vm.SelectedNavIndex = 4;
    }

    private void OnGotoSettings(object? sender, RoutedEventArgs e)
    {
        Vm?.OpenSettingsCommand.Execute(null);
    }

    private void OnOpenFloorPlan(object? sender, RoutedEventArgs e)
    {
        OpenFloorPlan(FloorPlanPage.Overview);
    }

    // ================= 户型工作区（主界面内换页，不再另开窗口） =================

    /// <summary>进入户型工作区的指定页；同时把手上的浮层收掉，免得盖在画布上。</summary>
    internal void OpenFloorPlan(FloorPlanPage page)
    {
        // 3D Home 是开发模式入口：入口隐藏时即便有别的路径触发也不进
        if (Vm?.DeveloperEntriesVisible != true) return;
        if (FloorPlanHost is not { } host || FloorPlanWorkspace is not { } workspace) return;
        Vm?.DismissHome3DNewDot();
        Vm?.CloseOverlaysCommand.Execute(null);
        host.IsVisible = true;
        // 3D 里的灯 / 设备圆点读的是设备缓存：进页先补一拍真机回读，
        // 免得刚落地的那一屏还是上一次轮询的旧状态。
        Vm?.RequestZoneRefresh(includeMetrics: false);
        workspace.Open(page);
    }

    /// <summary>收起户型工作区，回到进门前那一页（侧栏选中项没动过，内容自然还在）。</summary>
    private void CloseFloorPlan()
    {
        if (FloorPlanHost is not { } host) return;
        if (!host.IsVisible) return;
        host.IsVisible = false;
        // 两页的离屏缓存（3D 画布 / 编辑器帧缓存）先收起来，再收一次工作集，
        // 否则关掉户型后任务管理器里的内存会一直停在打开时的高位。
        FloorPlanWorkspace?.ReleaseCaches();
        // 延迟一小会儿再做后台回收：让刚释放的大位图先从终结器队列里走完，压工作集才压得下去。
        MemoryTrimmer.TrimReleasedUi(delayMilliseconds: 400);
        Vm?.CloseOverlaysCommand.Execute(null);
        _mainContentRoot?.Focus();
    }

    internal bool IsFloorPlanOpen => FloorPlanHost?.IsVisible == true;

    /// <summary>
    /// 上次退出时 AI 生成户型还没走完 / 结果还没打开：启动后自动回到编辑器，
    /// 由编辑器把上次的任务恢复出来（已完成直接打开，被打断的询问是否继续）。
    /// </summary>
    private void TryRecoverFloorPlanAiAfterStartup()
    {
        try
        {
            // 未登录没有账号方案目录，不去恢复上个会话的户型生成任务
            if (Vm?.IsLoggedIn != true || !AccountScopedData.HasAccount) return;
            if (FloorPlanJobStore.Default.Load() is null) return;
            if (IsFloorPlanOpen)
            {
                if (FloorPlanWorkspace is { Current: not FloorPlanPage.Editor } workspace)
                    workspace.Open(FloorPlanPage.Editor);
                return;
            }
            if (Vm?.DeveloperEntriesVisible != true) return;
            OpenFloorPlan(FloorPlanPage.Editor);
        }
        catch
        {
            /* 恢复入口失败不拦启动；用户手动进编辑器时还会再查一次任务 */
        }
    }

    /// <summary>内容树每次重建都要重挂一次：工作区随模板一起是新的实例。</summary>
    private void WireFloorPlanWorkspace()
    {
        if (FloorPlanWorkspace is { } workspace)
        {
            // 内容树重建后重新挂上「户型页保持深色实底」的覆盖（毛玻璃主题下也走实色）
            if (FloorPlanHost is { } host) GlassBrushScope.ApplySolidDark(host, ThemeStore.Glass);
            workspace.CloseRequested -= OnFloorPlanCloseRequested;
            workspace.CloseRequested += OnFloorPlanCloseRequested;

            // 户型页不自己拿 MijiaClient：设备清单、开关下发、状态回读都从主视图模型走
            workspace.DeviceListProvider = () => Vm?.AllDeviceList ?? Array.Empty<MijiaDevice>();
            workspace.DevicePowerController = (dids, on) =>
                Vm?.SetDevicesPowerAsync(dids, on) ?? Task.FromResult(false);
            workspace.DevicePowerState = did => Vm?.GetDevicePowerState(did);
            workspace.LitRoomNames = () => Vm?.GetLitRoomNames() ?? Array.Empty<string>();
            workspace.CurtainPositionProvider = (did, siid) => Vm?.GetCurtainPosition(did, siid);
            workspace.CurtainMotorController = (motors, action) =>
                Vm?.SetCurtainMotorsAsync(motors, action) ?? Task.FromResult(false);
            workspace.DeviceControlProvider = device =>
                Vm?.BuildFloorPlanControl(device.Icon, device.BoundDids, device.PanelItems);
            workspace.DeviceControlRefresher = device =>
                Vm?.RefreshFloorPlanControlAsync(device) ?? Task.CompletedTask;
            workspace.DeviceControlController = (dids, action, number, flag, text) =>
                Vm?.ApplyFloorPlanControlAsync(dids, action, number, flag, text) ?? Task.FromResult(false);
        }
    }

    private void OnFloorPlanCloseRequested(object? sender, EventArgs e) => CloseFloorPlan();

    /// <summary>点侧栏房间行：哪怕点的就是当前这间，也要先退出户型工作区。</summary>
    private void OnRoomNavClick(object? sender, RoutedEventArgs e) => CloseFloorPlan();

    private void OnGotoRooms(object? sender, RoutedEventArgs e)
    {
        Vm?.ShowAllDevices();
    }

    private bool _searchOpen;

    // 事件从窗口往下隧穿，子控件把点击标为已处理也照样收到
    private void OnGlobalPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_searchOpen || SearchBox.IsPointerOver) return;
        SetSearchOpen(false);
    }

    /// <summary>
    /// 点击浮层与唤出胶囊以外的空白区域收起标题栏浮层（小爱 / 音乐）。
    /// 音箱下拉是独立 Popup（TopLevel 不是本窗口），在其中的选择不算“点外部”。
    /// </summary>
    private void OnOverlayOutsidePressed(object? sender, PointerPressedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (!vm.IsVoiceOpen && !vm.IsMusicOpen && !vm.IsHomeOpen && !vm.IsAlertCenterOpen) return;
        if (e.Source is not Visual src) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (TopLevel.GetTopLevel(src) != this) return;
        if (IsPopupLayerPress(src)) return;
        if (vm.IsAlertCenterOpen && !IsWithin(src, AlertInboxBtn) && !IsWithin(src, AlertCenterPanelView))
            vm.IsAlertCenterOpen = false;
        if (IsWithin(src, HomeChipBtn) || IsWithin(src, HomePanelView)) return;
        if (IsWithin(src, XiaoAiBtn) || IsWithin(src, VoicePanelView)) return;
        if (IsWithin(src, MusicBtn) || IsWithin(src, MusicPanelView)) return;
        if (IsWithin(src, AlertInboxBtn) || IsWithin(src, AlertCenterPanelView)) return;
        // 面板里的下拉浮层展开时，点空白收起它的那一下会落在窗口自己的 LightDismissOverlayLayer 上；
        // 这一击只收浮层，不能顺带把整块面板收掉
        if (IsPopupLayerPress(src)) return;
        // 音乐浮层里点开的音量卡挂在独立浮层宿主上，视觉父链不通到面板；
        // 按在它上面（尤其拖滑条）不能算“点了外面”，否则整块浮层会被收掉。
        if (MusicPanelView?.HitTestVolumePopup(this, e.GetPosition(this)) == true) return;
        vm.IsVoiceOpen = false;
        vm.IsMusicOpen = false;
        vm.IsHomeOpen = false;
    }

    private static bool IsWithin(Visual src, Visual? container)
    {
        if (container == null) return false;
        for (Visual? v = src; v != null; v = v.GetVisualParent())
            if (v == container) return true;
        return false;
    }

    /// <summary>
    /// 设备详情抽屉打开时，点侧栏导航行、标题栏按钮或面板留白都算「点了别处」，把抽屉收起。
    /// 抽屉本体和它自己唤出的「编辑信息」弹窗不算外面，照常操作。
    /// 遮罩上的按下交给遮罩自己的 PointerReleased（从统计清单点开的要退回清单那层，
    /// 这里再调一次 CloseOverlays 会把清单一起收掉），所以整块跳过。
    /// </summary>
    private void OnDrawerOutsidePressed(object? sender, PointerPressedEventArgs e)
    {
        if (Vm is not { IsDrawerOpen: true } vm) return;
        if (e.Source is not Visual src) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        // 抽屉里弹出的右键菜单 / 下拉浮层挂在独立 TopLevel 上，按在其中不算点外面
        if (TopLevel.GetTopLevel(src) != this) return;
        // 气泡遮罩收起时会把这一击补投到窗口上（来源是窗口本身，不是某个控件），
        // 这种补投不能当成「点了别处」
        if (ReferenceEquals(src, this)) return;
        if (IsWithin(src, DeviceDrawerView)) return;
        if (IsWithin(src, DeviceInfoPopup)) return;
        if (IsWithin(src, DeviceMask) || IsWithin(src, DeviceMaskLight)) return;
        // 抽屉里的下拉浮层展开时，再点触发器 / 点空白收起浮层的那一下命中的是窗口的
        // LightDismissOverlayLayer（浮层宿主本身也挂在 OverlayLayer 里），不是抽屉里的控件；
        // 这一击只该把下拉收起来，不能顺手把整个设备详情抽屉关掉
        if (IsPopupLayerPress(src)) return;
        // 模态弹窗盖在抽屉之上（根层 ZIndex 200）：按在弹窗里是在操作弹窗，不能算「点抽屉外面」——
        // 否则这一击会先走 CloseOverlays，把抽屉连同弹窗自己一起关掉。
        if (IsWithinDialogPopup(src)) return;
        RuntimeDiagnostics.Note($"outside press closes drawer: src={src.GetType().Name}");
        vm.CloseOverlaysCommand.Execute(null);
    }

    /// <summary>这一下按的是不是浮层自己的关闭层 / 浮层宿主（下拉菜单、右键菜单这类临时浮层）。</summary>
    private static bool IsPopupLayerPress(Visual src)
    {
        for (Visual? v = src; v != null; v = v.GetVisualParent())
            if (v is LightDismissOverlayLayer || v is OverlayPopupHost) return true;
        return false;
    }

    /// <summary>这一下按的是不是某个模态弹窗（DialogPopup）里的东西。</summary>
    private static bool IsWithinDialogPopup(Visual src)
    {
        for (Visual? v = src; v != null; v = v.GetVisualParent())
            if (v is DialogPopup) return true;
        return false;
    }

    private void OnSearchBoxPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (_searchOpen)
        {
            SearchInput.Focus();
            return;
        }
        e.Handled = true; // 展开动作不能顺带触发标题栏拖动
        SetSearchOpen(true);
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true; // 不让窗口级 Escape 顺手关掉其他浮层
        SetSearchOpen(false);
    }

    /// <summary>清空钮：只清关键词，输入框保持展开（方便立刻改词重搜）。</summary>
    private void OnSearchClearClick(object? sender, RoutedEventArgs e)
    {
        if (FindMainControl<TextBox>("SearchInput") is not { } input) return;
        input.Text = string.Empty;
        input.Focus();
    }

    private void OnSearchLostFocus(object? sender, RoutedEventArgs e)
    {
        // 焦点还在搜索胶囊上（点击胶囊内空白）或还有关键词时保持展开
        Dispatcher.UIThread.Post(() =>
        {
            if (!_searchOpen) return;
            if (SearchInput.IsKeyboardFocusWithin || SearchBox.IsPointerOver) return;
            if (!string.IsNullOrEmpty(SearchInput.Text)) return;
            SetSearchOpen(false);
        }, DispatcherPriority.Background);
    }

    private void SetSearchOpen(bool open)
    {
        if (_searchOpen == open) return;
        _searchOpen = open;
        SearchBox.Classes.Set("open", open);
        ApplyTitleBarCompact(UiScaleCanvas.Width);
        if (open)
        {
            SearchInput.Focus();
            return;
        }
        // 收起即清空关键词，避免看不见的过滤还在生效
        SearchInput.Text = string.Empty;
        if (SearchInput.IsKeyboardFocusWithin) SearchBox.Focus();
    }

    /// <summary>按下遮罩时详情里是否有气泡开着：这一击只算「退回气泡层」，松手不再关详情。</summary>
    private bool _maskClickLayered;

    /// <summary>这一击是从遮罩自己按下的。别的层（弹窗遮罩等）刚收掉时，抬起可能落到这里，
    /// 那不是点遮罩，不能把详情一起关掉。</summary>
    private bool _maskClickPressed;

    /// <summary>遮罩按下先记下当时的层级：分层关闭按「按下时」算，不能等松手再看。</summary>
    private void OnMaskPress(object? sender, PointerPressedEventArgs e)
    {
        _maskClickPressed = true;
        _maskClickLayered = Vm is { IsDrawerOpen: true } vm &&
                            (vm.IsDrawerPopoverOpen || vm.IsDrawerPopoverRecent);
    }

    private void OnMaskClick(object? sender, PointerReleasedEventArgs e)
    {
        if (!_maskClickPressed) return;
        _maskClickPressed = false;
        if (_maskClickLayered)
        {
            _maskClickLayered = false;
            return;
        }
        // 按下时没走遮罩（气泡盖住了）也要按「刚刚收过气泡」算，别在同一击里把详情一起关掉
        if (Vm is { IsDrawerOpen: true } vm && (vm.IsDrawerPopoverOpen || vm.IsDrawerPopoverRecent)) return;
        Vm?.CloseOverlaysCommand.Execute(null);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        // 搜索框里的按键不能被当成快捷键，但 Escape 仍用于关闭抽屉。
        bool typing = e.Source is TextBox;
        if (e.Key == Key.Escape)
        {
            // 户型工作区里按 Esc 等同于左上角「返回」：先退一页，退到最外面再收起整个工作区
            if (IsFloorPlanOpen && FloorPlanWorkspace is { } workspace)
            {
                workspace.GoBack();
                e.Handled = true;
                return;
            }
            Vm?.CloseOverlaysCommand.Execute(null);
            return;
        }
        // Ctrl+K 打开 AI 助手：带修饰键，放在「纯按键」判断之前；开发模式入口未开启时不响应
        if (e.Key == Key.K && e.KeyModifiers == KeyModifiers.Control)
        {
            if (Vm?.DeveloperEntriesVisible != true) return;
            e.Handled = true;
            Vm.OpenAiChatCommand.Execute(null);
            return;
        }
        if (typing || e.KeyModifiers != KeyModifiers.None) return;

        switch (e.Key)
        {
            case Key.D1 or Key.NumPad1: if (Vm != null) Vm.SelectedNavIndex = 0; break;
            case Key.D2 or Key.NumPad2: if (Vm != null) Vm.SelectedNavIndex = 1; break;
            case Key.D3 or Key.NumPad3: if (Vm != null) Vm.SelectedNavIndex = 2; break;
            case Key.D4 or Key.NumPad4: Vm?.OpenSettingsCommand.Execute(null); break;
            case Key.T: Vm?.ToggleThemeCommand.Execute(null); break;
        }
    }

    // ================= 设备详情抽屉：右→左滑入动画 + 遮罩淡入淡出 =================

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_observedMainViewModel is not null)
        {
            _observedMainViewModel.PropertyChanged -= OnMainViewModelPropertyChanged;
            _observedMainViewModel.IconEditorRequested -= OnIconEditorRequested;
            _observedMainViewModel.DeleteConfirmRequested -= OnDeleteConfirmRequested;
        }
        _observedMainViewModel = DataContext as MainViewModel;
        if (_observedMainViewModel is not null)
        {
            _observedMainViewModel.PropertyChanged += OnMainViewModelPropertyChanged;
            _observedMainViewModel.IconEditorRequested += OnIconEditorRequested;
            _observedMainViewModel.DeleteConfirmRequested += OnDeleteConfirmRequested;
        }
        if (_mainContentRoot is not null) _mainContentRoot.DataContext = DataContext;
        ApplyTitleBarCompact(UiScaleCanvas.Width);
    }

    /// <summary>房间 / 场景要换图标时弹出选择窗；解析与落盘都在弹窗视图模型里完成。</summary>
    private async void OnIconEditorRequested(object? sender, CustomIconTarget target)
    {
        // 场景详情已经独立成窗时，弹窗要挂在那个窗上，主窗口不抢（否则会把主程序拽到前面）
        if (target.FromEditor &&
            _observedMainViewModel is { IsSceneEditorOpen: true, IsSceneEditorInline: false })
            return;

        if (_iconPickerOpen) return;
        _iconPickerOpen = true;
        try
        {
            var window = new IconPickerWindow(target);
            await window.ShowDialog(this);
        }
        catch (Exception ex)
        {
            Vm?.Log("[IconPicker] 打开图标选择窗失败：" + ex.Message);
        }
        finally
        {
            _iconPickerOpen = false;
        }
    }

    /// <summary>场景 / 自动化卡右键删除：先弹强确认弹窗，勾选「我已知晓」并确认后才真正删除。</summary>
    private async void OnDeleteConfirmRequested(object? sender, ConfirmDeleteRequest request)
    {
        if (_deleteConfirmOpen) return;
        _deleteConfirmOpen = true;
        try
        {
            if (await ConfirmDeleteWindow.AskAsync(this, request.Confirm))
                await request.Execute();
        }
        catch (Exception ex)
        {
            Vm?.Log("[ConfirmDelete] 删除失败：" + ex.Message);
        }
        finally
        {
            _deleteConfirmOpen = false;
        }
    }

    /// <summary>
    /// 小爱浮层左沿对齐唤出的胶囊按钮；靠右放不下时夹在窗口右边距内。
    /// </summary>
    private void AlignVoicePanel()
    {
        var panel = VoicePanelView;
        if (CapsulePanelLeft(XiaoAiBtn, panel, panel?.CardWidth ?? 344) is double x) panel?.AlignToButton(x);
    }

    /// <summary>音乐浮层同上：两个浮层同宽同手感，共用一套夹取。</summary>
    private void AlignMusicPanel()
    {
        var panel = MusicPanelView;
        if (CapsulePanelLeft(MusicBtn, panel, panel?.CardWidth ?? 344) is double x) panel?.AlignToButton(x);
    }

    /// <summary>我的家庭浮层同上：左沿对齐家庭胶囊，同宽同位。</summary>
    private void AlignHomePanel()
    {
        var panel = HomePanelView;
        if (CapsulePanelLeft(HomeChipBtn, panel, panel?.CardWidth ?? 344) is double x) panel?.AlignToButton(x);
    }

    /// <summary>
    /// 把卡片左沿落到锚点按钮左沿。<paramref name="host"/> 是铺满整窗的宿主 UserControl
    /// （所以只能拿它当坐标系，宽度必须用 <paramref name="cardWidth"/>，不能用 host.Bounds.Width）。
    /// </summary>
    private double? CapsulePanelLeft(Control? anchor, Control? host, double cardWidth)
    {
        if (anchor == null || host == null) return null;
        var pt = anchor.TranslatePoint(new Point(0, 0), host);
        if (pt is null) return null;

        const double edge = 12;
        // Bounds 是含投影留白的窗口矩形，正文可见宽度要减掉两侧留白
        var visibleWidth = Bounds.Width - EffectiveShadowMargin * 2;
        var maxLeft = visibleWidth - edge - cardWidth;
        return Math.Clamp(pt.Value.X, edge, Math.Max(edge, maxLeft));
    }

    /// <summary>
    /// 抽屉从右侧滑入（X 正方向出屏），两层遮罩做淡入淡出动画（打开淡入、关闭淡出）。
    /// 动画用完整关键帧（0%→100%）保证可靠；关闭动画结束后再统一隐藏，避免遮罩残留挡点击。
    /// </summary>
    private void AnimateDeviceDrawer(bool open)
    {
        var mask = DeviceMask;
        var maskLight = DeviceMaskLight;
        if (mask == null || maskLight == null) return;

        var duration = TimeSpan.FromMilliseconds(open ? 300 : 230);
        var ease = new CubicEaseOut();

        mask.IsVisible = true;
        maskLight.IsVisible = true;

        var maskAnim = FadeAnimation(open ? 0 : 1, open ? 1 : 0, duration, ease);
        var maskLightAnim = FadeAnimation(open ? 0 : 1, open ? 1 : 0, duration, ease);

        _ = maskAnim.RunAsync(mask).ContinueWith(_ =>
            Dispatcher.UIThread.Post(() =>
            {
                if (!open)
                {
                    mask.IsVisible = false;
                    maskLight.IsVisible = false;
                }
            }));
        _ = maskLightAnim.RunAsync(maskLight);

        // 抽屉本身的滑入 / 滑出动画交给子控件处理
        DeviceDrawerView?.Animate(open);
    }

    /// <summary>构造一个透明度关键帧动画（0% 起、100% 止，FillMode.Forward 保持终值）。</summary>
    private static Animation FadeAnimation(double from, double to, TimeSpan duration, Easing ease)
    {
        var anim = new Animation
        {
            Duration = duration,
            Easing = ease,
            FillMode = FillMode.Forward
        };
        anim.Children.Add(new KeyFrame
        {
            Cue = new Cue(0d),
            Setters = { new Setter(OpacityProperty, from) }
        });
        anim.Children.Add(new KeyFrame
        {
            Cue = new Cue(1d),
            Setters = { new Setter(OpacityProperty, to) }
        });
        return anim;
    }
}
