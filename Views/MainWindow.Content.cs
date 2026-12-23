// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.Templates;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MiHomeHub.Controls;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.Views;

public partial class MainWindow
{
    private Control? _mainContentRoot;
    private INameScope? _mainContentScope;
    private MainViewModel? _observedMainViewModel;
    private DispatcherTimer? _releasedContentTrimTimer;
    private DispatcherTimer? _contentReleaseTimer;

    /// <summary>
    /// 收进托盘 / 最小化后主界面内容的保留时长。留着是为了唤回时秒开（不重建），
    /// 超过就拆树回收内存。
    /// 2.5 秒不是随手取的：拆树后还要等 400ms 放掉抽屉/遮罩动画的引用，再跑一轮完整 GC 与
    /// 工作集收缩，加起来正好「收起到内存落地 3 秒」。以前是 60 秒，常驻态的占用要等一分钟才降。
    /// </summary>
    private static readonly TimeSpan ContentKeepAlive = TimeSpan.FromMilliseconds(2500);

    private bool _deferInitialContent;
    private bool _presentingHiddenFrame;
    private bool _changingMainContent;

    // 五个页面按需实例化：null 表示这一页还没建（首帧只建当前页，其余在首帧后空闲帧里逐个补）。
    // 这一层引用同时是「旧树是否还被保活」的开关：ReleaseMainContent 会清空它，
    // 否则窗口收起时被拆掉的旧页面会被这个数组拉住、回收不掉。
    private readonly Control?[] _pageViews = new Control?[5];
    private static readonly string[] PageHostNames =
        ["HomePageHost", "RoomsPageHost", "ScenesPageHost", "HotkeysPageHost", "ThirdPartyPageHost"];
    private DispatcherTimer? _pagePrebuildTimer;
    private int _pagePrebuildCursor;
    private int _pagePrebuildSkips;

    private bool IsMainContentLoaded => _mainContentRoot is not null;
    private T? FindMainControl<T>(string name) where T : Control => _mainContentScope?.Find<T>(name);

    // 不保存旧树中的命名控件；隐藏后只保留当前模板scope的空引用。
    private Border SearchBox => FindMainControl<Border>("SearchBox")!;
    private TextBox SearchInput => FindMainControl<TextBox>("SearchInput")!;
    private Button XiaoAiBtn => FindMainControl<Button>("XiaoAiBtn")!;
    private Button MusicBtn => FindMainControl<Button>("MusicBtn")!;
    private Button HomeChipBtn => FindMainControl<Button>("HomeChipBtn")!;
    private Button AlertInboxBtn => FindMainControl<Button>("AlertInboxBtn")!;
    private AlertCenterPanel? AlertCenterPanelView => FindMainControl<AlertCenterPanel>("AlertCenterPanelView");
    private Border? DeviceMask => FindMainControl<Border>("DeviceMask");
    private Border? DeviceMaskLight => FindMainControl<Border>("DeviceMaskLight");
    private DeviceDrawerView? DeviceDrawerView => FindMainControl<DeviceDrawerView>("DeviceDrawerView");
    private DeviceInfoPopup? DeviceInfoPopup => FindMainControl<DeviceInfoPopup>("DeviceInfoPopup");
    private VoicePanelView? VoicePanelView => FindMainControl<VoicePanelView>("VoicePanelView");
    private MusicPanelView? MusicPanelView => FindMainControl<MusicPanelView>("MusicPanelView");
    private HomePanelView? HomePanelView => FindMainControl<HomePanelView>("HomePanelView");
    private Border? FloorPlanHost => FindMainControl<Border>("FloorPlanHost");
    private FloorPlanWorkspaceView? FloorPlanWorkspace => FindMainControl<FloorPlanWorkspaceView>("FloorPlanWorkspace");

    public override void Show()
    {
        MiHomeHub.Services.DesktopLog.Write(
            $"[show] enter defer={_deferInitialContent} hidden={_presentingHiddenFrame} state={WindowState} visible={IsVisible} opacity={Opacity} size={Width}x{Height}");
        try
        {
            if (!_deferInitialContent && !_presentingHiddenFrame && WindowState != WindowState.Minimized)
                EnsureMainContent();
            // 收起之后再点开：先把卡片摆回透明 + 略小，渲染这一帧之后才淡回来。
            // 收起态必须在 Show 之前写好，否则第一帧会按展开态整块亮一下再重放。
            // macOS 不做这套：点 Dock / 托盘唤回时 AppKit 已经先把原生窗口放出来了，
            // 这时再把卡片摆回透明重放一次入场，看起来就是窗口亮一下又消失再淡入（闪一下）。
            var entrance = !OperatingSystem.IsMacOS() && !IsVisible && !_deferInitialContent && !_presentingHiddenFrame
                           && WindowState != WindowState.Minimized;
            if (entrance) QueueWindowEntrance();
            base.Show();
            MiHomeHub.Services.DesktopLog.Write(
                $"[show] after base.Show() visible={IsVisible} opacity={Opacity} contentLoaded={IsMainContentLoaded} size={Width}x{Height} pos={Position}");
        }
        catch (Exception ex)
        {
            MiHomeHub.Services.DesktopLog.Write($"[show] EXCEPTION {ex.GetType().Name}: {ex.Message}");
            throw;
        }
    }

    internal void CompleteSilentStartup() => _deferInitialContent = false;

    private void UpdateMainContentLifetime()
    {
        if (_changingMainContent || _presentingHiddenFrame) return;
        // macOS 上「最小化」是把窗口收进 Dock，界面必须留着：
        // 之前这里在 WindowState==Minimized 时把整棵主界面树拆掉，可还原时
        // （原生 deminiaturize 不保证回填 Avalonia 的 WindowState）根本不会再触发
        // Show()，于是窗口回来了、主界面却是空的。现在 macOS 只在真正隐藏时才拆。
        var keepContentWhileMinimized = OperatingSystem.IsMacOS();
        if (!IsVisible || (WindowState == WindowState.Minimized && !keepContentWhileMinimized))
            ScheduleContentRelease();
        else if (!_deferInitialContent)
        {
            StopContentRelease();
            EnsureMainContent();
        }
    }

    /// <summary>
    /// 从最小化恢复前，把已经被回收的主界面内容先建回来。
    ///
    /// 最小化超过 <see cref="ContentKeepAlive"/> 后内容树会被拆掉并做一轮内存回收，
    /// 等到 WindowState 变回 Normal 才重建的话，窗口已经先回到屏幕上：用户会先看到
    /// 一块空背景，隔 200~300ms 内容才出来（「恢复时卡一下」）。这里趁系统还没把窗口
    /// 摆回屏幕先把内容建好，窗口回来时第一帧就是完整界面。
    /// </summary>
    protected override void OnRestoringFromMinimized()
    {
        if (_mainContentRoot is not null) return;
        // 静默启动 / 正在退出这类不建界面的状态不碰
        if (_deferInitialContent || _memoryTrimmersClosed) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        EnsureMainContent();
        if (sw.ElapsedMilliseconds >= 80)
            RuntimeDiagnostics.Note($"restore.prebuild content {sw.ElapsedMilliseconds}ms");
    }

    /// <summary>收起后先留着内容，过 <see cref="ContentKeepAlive"/> 再拆；期间唤回不走重建。</summary>
    private void ScheduleContentRelease()
    {
        if (_memoryTrimmersClosed || _contentReleaseTimer is not null) return;
        _contentReleaseTimer = new DispatcherTimer { Interval = ContentKeepAlive };
        _contentReleaseTimer.Tick += (_, _) =>
        {
            StopContentRelease();
            if (_memoryTrimmersClosed) return;
            // 最小化时 IsVisible 仍然是 true（窗口只是缩到任务栏，不算隐藏），
            // 只判可见性的话最小化永远走不到回收，而且 timer 已经停了、不会再来一次。
            if (IsVisible && WindowState != WindowState.Minimized) return;
            // 静默启动那种从没建过界面的情况不必再走一帧
            if (_mainContentRoot is null) return;
            ReleaseMainContent();
            // 释放时已经压过一次工作集，别让空闲整理定时器再补一轮全量 GC
            _idleTrimmed = true;
            // 树拆完再做那帧 0 透明度的 Show/Hide，专门放掉合成器里的旧画面。
            ScheduleGpuResourceRelease();
        };
        _contentReleaseTimer.Start();
    }

    private void StopContentRelease()
    {
        _contentReleaseTimer?.Stop();
        _contentReleaseTimer = null;
    }

    // 标题栏按钮按平台二选一：macOS 用左上角红绿灯，Windows 用右上角三按钮。
    // 这两组控件都在 MainWindowUiTemplate 里，模板每次重建都要重新按平台摆一次。
    internal void ApplyPlatformCaptionButtons()
    {
        var isMac = OperatingSystem.IsMacOS();
        if (FindMainControl<StackPanel>("MacLights") is { } mac) mac.IsVisible = isMac;
        if (FindMainControl<StackPanel>("WinCaptionButtons") is { } win) win.IsVisible = !isMac;
    }

    private void EnsureMainContent()
    {
        if (_mainContentRoot is not null || _changingMainContent || _memoryTrimmersClosed) return;
        _releasedContentTrimTimer?.Stop();
        if (!Resources.TryGetResource("MainWindowUiTemplate", ActualThemeVariant, out var resource)
            || resource is not DataTemplate template) return;
        _changingMainContent = true;
        MiHomeHub.Services.RuntimeDiagnostics.Phase("content.build");
        var buildSw = System.Diagnostics.Stopwatch.StartNew();
        long loadMs = 0, attachMs = 0;
        try
        {
            var built = TemplateContent.Load(template.Content)
                ?? throw new InvalidOperationException("Main window content could not be constructed.");
            loadMs = buildSw.ElapsedMilliseconds;
            var root = built.Result;
            root.DataContext = DataContext;
            _mainContentRoot = root;
            _mainContentScope = built.NameScope;
            SurfaceContentHost.Content = root;
            attachMs = buildSw.ElapsedMilliseconds;
            // 开屏只付当前页的钱：没选中的三页留空，首帧之后再由 SchedulePagePrebuild 补
            EnsurePage(Vm?.SelectedNavIndex ?? 0);
            WireNavSlider();
            WireRoomReorder();
            WireFloorPlanWorkspace();
            WirePageTopFade();
            ApplyPlatformCaptionButtons();
            ApplyTitleBarCompact(UiScaleCanvas.Width);
            MiHomeHub.Services.DesktopLog.Write("[content] main content tree built");
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_mainContentRoot, root) || Vm is not { } vm) return;
                if (vm.IsDrawerOpen) AnimateDeviceDrawer(true);
                if (vm.IsHomeOpen) { AlignHomePanel(); HomePanelView?.Animate(true); }
                if (vm.IsVoiceOpen) { AlignVoicePanel(); VoicePanelView?.Animate(true); }
                if (vm.IsMusicOpen) { AlignMusicPanel(); MusicPanelView?.Animate(true); }
                SchedulePagePrebuild(vm.SelectedNavIndex);
            }, DispatcherPriority.Loaded);
        }
        catch (Exception ex)
        {
            MiHomeHub.Services.DesktopLog.Write($"[content] EXCEPTION {ex.GetType().Name}: {ex.Message}");
            throw;
        }
        finally
        {
            _changingMainContent = false;
            MiHomeHub.Services.RuntimeDiagnostics.Phase("idle");
            // load / attach 分开记：首帧前的大头到底是实例化整棵树，还是绑上视觉树那一拍
            if (buildSw.ElapsedMilliseconds > 200)
                MiHomeHub.Services.RuntimeDiagnostics.Note(
                    $"content.build {buildSw.ElapsedMilliseconds}ms load={loadMs} attach={attachMs - loadMs}");
        }
    }

    /// <summary>
    /// 建第 <paramref name="index"/> 页并塞进它的宿主，已经建过就直接返回。
    /// 开屏只建当前页；另外三页由 <see cref="SchedulePagePrebuild"/> 在首帧之后逐页补上。
    /// </summary>
    internal void EnsurePage(int index)
    {
        if (index < 0 || index >= _pageViews.Length) return;
        if (_pageViews[index] is not null) return;
        if (_mainContentScope is null) return;
        if (FindMainControl<ContentControl>(PageHostNames[index]) is not { } host) return;

        Control page = index switch
        {
            0 => new HomeView(),
            1 => new RoomsView(),
            2 => new ScenesView(),
            3 => new HotkeysView(),
            _ => new ThirdPartyView(),
        };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _pageViews[index] = page;
        host.Content = page;
        // 每页多少钱单独记一笔：以后要判断「开屏慢」是首页本身贵还是这层调度没排好，直接看这条
        if (sw.ElapsedMilliseconds >= 40)
            RuntimeDiagnostics.Note($"page.build {index} {sw.ElapsedMilliseconds}ms");
    }

    /// <summary>
    /// 首帧之后把还没建的页面补上：每次定时器只建一页，建完立刻把控制权交回消息循环。
    /// 这样既不会让开屏背四页的成本，也不会在用户第一次切页时才现建、卡那一下。
    /// 没有先建当前页（用户已经切走）时优先建离开的那页，避免来回切还空白。
    /// </summary>
    private void SchedulePagePrebuild(int current)
    {
        _pagePrebuildCursor = Math.Clamp(current, 0, _pageViews.Length - 1);
        _pagePrebuildSkips = 0;
        _pagePrebuildTimer ??= new DispatcherTimer(DispatcherPriority.Background)
        {
            // 650ms 起跳：躲开开屏最忙的那一段（首屏布局 + 桌面卡落位）；
            // 每页建完隔这么久再建下一页，中间够消息循环把布局和输入处理完。
            Interval = TimeSpan.FromMilliseconds(650),
        };
        _pagePrebuildTimer.Tick -= OnPagePrebuildTick;
        _pagePrebuildTimer.Tick += OnPagePrebuildTick;
        _pagePrebuildTimer.Start();
    }

    private void StopPagePrebuild()
    {
        _pagePrebuildTimer?.Stop();
        _pagePrebuildTimer = null;
    }

    private void OnPagePrebuildTick(object? sender, EventArgs e)
    {
        // 树被拆了（收进托盘）/ 窗口被关掉：没必要再建
        if (_mainContentRoot is null || _memoryTrimmersClosed)
        {
            StopPagePrebuild();
            return;
        }
        // 首拉还没收尾（设备/场景/读数正在回填，布局最忙）时先让路：
        // 预建是为了「切过去不卡」，不该反过来把开屏这一下拖出一次长卡顿。
        // 最多让路 20 次（约 13 秒），之后不管加载状态都补建，别让页面一直缺着。
        if (Vm is { SyncPending: true } && _pagePrebuildSkips < 20)
        {
            _pagePrebuildSkips++;
            return;
        }
        _pagePrebuildSkips = 0;
        for (var step = 0; step < _pageViews.Length; step++)
        {
            var index = (_pagePrebuildCursor + step) % _pageViews.Length;
            if (_pageViews[index] is not null) continue;
            EnsurePage(index);
            _pagePrebuildCursor = index + 1;
            return;
        }
        StopPagePrebuild();
    }

    private void ReleaseMainContent()
    {
        if (_mainContentRoot is not { } root || _changingMainContent) return;
        _changingMainContent = true;
        try
        {
            _searchOpen = false;
            if (FocusManager?.GetFocusedElement() is Avalonia.Visual focused && IsWithin(focused, root))
                FocusManager.ClearFocus();
            // Popup拥有独立顶层；先关闭，避免PlacementTarget把旧主界面保活。
            foreach (var control in root.GetVisualDescendants().OfType<Control>().Prepend(root).ToArray())
            {
                if (control.ContextMenu is { IsOpen: true } menu) menu.Close();
                control.ContextFlyout?.Hide();
                if (control is ComboBox combo) combo.IsDropDownOpen = false;
                if (control is Button button) button.Flyout?.Hide();
            }
            StopPagePrebuild();
            Array.Clear(_pageViews, 0, _pageViews.Length);
            _mainContentRoot = null;
            _mainContentScope = null;
            SurfaceContentHost.Content = null;
            UnwireNavSlider();
            UnwireRoomReorder();
            UnwirePageTopFade();
            if (Vm is { } vm)
            {
                vm.CloseOverlaysCommand.Execute(null);
                vm.SearchText = string.Empty;
            }
            foreach (var items in root.GetVisualDescendants().OfType<ItemsControl>().ToArray())
                items.ItemsSource = null;
            root.DataContext = null;
            RequestReleasedContentTrim();
        }
        finally { _changingMainContent = false; }
    }

    private void RequestReleasedContentTrim()
    {
        if (_memoryTrimmersClosed) return;
        // 抽屉/遮罩最多约300ms才释放动画引用，等它们结束后再收旧树（留一点余量）。
        _releasedContentTrimTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _releasedContentTrimTimer.Tick -= OnReleasedContentTrim;
        _releasedContentTrimTimer.Tick += OnReleasedContentTrim;
        _releasedContentTrimTimer.Stop();
        _releasedContentTrimTimer.Start();
    }

    private void OnReleasedContentTrim(object? sender, EventArgs e)
    {
        _releasedContentTrimTimer?.Stop();
        // 前面这 400ms 已经把抽屉/遮罩的动画引用放掉了，这里不再叠加延迟：
        // 拆树(2.5s) + 400ms ≈ 2.9 秒开始回收，GC 跑完正好落在 3 秒上下。
        if (!IsMainContentLoaded) MemoryTrimmer.TrimReleasedUi(delayMilliseconds: 0);
    }

    private void OnMainViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!IsMainContentLoaded) return;
        // 更新提示条占一大截标题栏：出现 / 收起都会改变整排能不能放下，按新阈值重新收放胶囊
        if (e.PropertyName == nameof(MainViewModel.IsUpdateBannerVisible))
        {
            ApplyTitleBarCompact(UiScaleCanvas.Width);
            return;
        }
        // 入口被隐藏时顺带退出 3D 户型工作区，避免停在已隐藏入口打开的页面里
        if (e.PropertyName == nameof(MainViewModel.DeveloperMode) && Vm?.DeveloperEntriesVisible != true)
        {
            CloseFloorPlan();
            return;
        }
        // 登录 / 切号 / 退出：关掉 3D Home 并按当前账号目录重建总览与编辑器，别让上个账号的方案留在窗口里
        if (e.PropertyName == nameof(MainViewModel.AccountSessionVersion))
        {
            CloseFloorPlan();
            FloorPlanWorkspace?.ResetForAccountChange();
            return;
        }
        // 切页（含键盘 1/2/3）：滑块滑过去，同时让新页里的列表卡片逐张移入
        if (e.PropertyName == nameof(MainViewModel.SelectedNavIndex))
        {
            // 侧栏换页就是离开户型工作区：先把它收起来，再让新页进场
            CloseFloorPlan();
            var navStarted = Vm?.NavSwitchStartedAtMs ?? Environment.TickCount64;
            var navIndex = Vm?.SelectedNavIndex ?? 0;
            // 目标页要是还没建（用户比空闲预建更快地切过去），就在这一拍同步建出来：
            // 早于 Carousel 重新布局，不会看到一帧空白页。
            EnsurePage(navIndex);
            // 入场动画必须在卡片上屏之前挂好：Layout 优先级（高于 Render）先把新页的
            // 容器实例化、布局跑完，Render 再动手，于是这一帧还没有「亮着的卡片」，
            // 也就不会出现「整页设备先闪一下、再从头淡入」的观感。
            Dispatcher.UIThread.Post(() =>
            {
                // 快捷键页不该留着展开的搜索框（离开时也不该把关键词带回去）
                if (Vm?.SelectedNavIndex == 3 && _searchOpen) SetSearchOpen(false);
                var renderAt = Environment.TickCount64;
                var toRender = renderAt - navStarted;
                var sliderStarted = renderAt;
                SyncNavSlider(true);
                var sliderMs = Environment.TickCount64 - sliderStarted;
                var enterStarted = Environment.TickCount64;
                PlayPageEnter(Vm?.SelectedNavIndex ?? 0);
                var enterMs = Environment.TickCount64 - enterStarted;
                // 排到 Background：这一拍已经过完 Render 回调，量到的是「切页这一下」的大致耗时
                Dispatcher.UIThread.Post(() =>
                {
                    var total = Environment.TickCount64 - navStarted;
                    if (total >= 80)
                        RuntimeDiagnostics.Note($"nav {navIndex}: total={total}ms layout={toRender}ms slider={sliderMs}ms enter={enterMs}ms");
                }, DispatcherPriority.Background);
            }, DispatcherPriority.Render);
            return;
        }
        if (e.PropertyName is not (nameof(MainViewModel.IsDrawerOpen)
            or nameof(MainViewModel.IsVoiceOpen) or nameof(MainViewModel.IsMusicOpen)
            or nameof(MainViewModel.IsHomeOpen))) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsMainContentLoaded || Vm is not { } vm) return;
            if (e.PropertyName == nameof(MainViewModel.IsDrawerOpen)) AnimateDeviceDrawer(vm.IsDrawerOpen);
            if (e.PropertyName == nameof(MainViewModel.IsHomeOpen))
            {
                if (vm.IsHomeOpen) AlignHomePanel();
                HomePanelView?.Animate(vm.IsHomeOpen);
            }
            if (e.PropertyName == nameof(MainViewModel.IsVoiceOpen))
            {
                if (vm.IsVoiceOpen) AlignVoicePanel();
                VoicePanelView?.Animate(vm.IsVoiceOpen);
            }
            if (e.PropertyName == nameof(MainViewModel.IsMusicOpen))
            {
                if (vm.IsMusicOpen) AlignMusicPanel();
                MusicPanelView?.Animate(vm.IsMusicOpen);
            }
        });
    }

    // ================= 侧栏选中滑块 =================
    // 一块共享的浅紫底随选中行上下位移（位移/宽高过渡写在 Border.NavSlider.ready 样式里）。
    // 滑块铺在导航行下层：位置按当前 .on 行的实际边界算，行本身底色透明（见 ControlStyles 的 NavRow.on）。
    private Control? _navSliderHost;
    private Canvas? _navSliderLayer;
    private Border? _navSliderIndicator;
    private ScrollViewer? _navRoomsScroll;
    private Rect? _navSliderRect;
    private bool _navSliderReady;

    private void WireNavSlider()
    {
        _navSliderLayer = FindMainControl<Canvas>("NavSliderLayer");
        _navSliderIndicator = FindMainControl<Border>("NavSlider");
        _navRoomsScroll = FindMainControl<ScrollViewer>("NavRoomsScroll");
        if (_navSliderLayer?.Parent is not Control host) return;
        _navSliderHost = host;
        host.LayoutUpdated += OnNavSliderLayoutUpdated;
        // 点房间时 SelectedNavIndex 可能一直是 1，属性不变，靠点击补一次；
        // Button 会在自己的 PointerReleased 里把事件标记已处理，所以这里必须 handledEventsToo: true 才能收到
        host.AddHandler(PointerReleasedEvent, OnNavHostPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        if (_navRoomsScroll is { } scroll) scroll.ScrollChanged += OnNavRoomsScrollChanged;
        Dispatcher.UIThread.Post(() => SyncNavSlider(false), DispatcherPriority.Loaded);
    }

    private void UnwireNavSlider()
    {
        if (_navSliderHost is { } host)
        {
            host.LayoutUpdated -= OnNavSliderLayoutUpdated;
            host.RemoveHandler(PointerReleasedEvent, OnNavHostPointerReleased);
        }
        if (_navRoomsScroll is { } scroll) scroll.ScrollChanged -= OnNavRoomsScrollChanged;
        _navSliderHost = null;
        _navSliderLayer = null;
        _navSliderIndicator = null;
        _navRoomsScroll = null;
        _navSliderRect = null;
        _navSliderReady = false;
        _pendingEnterIndex = null;
        _lastEnterIndex = -1;
    }

    private void OnNavSliderLayoutUpdated(object? sender, EventArgs e)
    {
        SyncNavSlider(false);
        // 房间切换后卡片容器可能还没实例化，挂起等这一轮布局完再补动画
        if (_pendingEnterIndex is { } index) PlayPageEnter(index);
    }

    private void OnNavRoomsScrollChanged(object? sender, ScrollChangedEventArgs e) => SyncNavSlider(false);

    private void OnNavHostPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var isRoomClick = IsRoomRowSource(e.Source);
        Dispatcher.UIThread.Post(() =>
        {
            SyncNavSlider(true);
            // 已经停在房间页时再点别的房间，SelectedNavIndex 不变，这里补一次卡片入场
            if (isRoomClick) PlayPageEnter(Vm?.SelectedNavIndex ?? 1);
        }, DispatcherPriority.Background);
    }

    /// <summary>把滑块对到当前选中行；animate=false 用于布局/滚动这类跟随刷新（不走过渡，避免拖影）。</summary>
    private void SyncNavSlider(bool animate)
    {
        if (_navSliderLayer is not { } layer || _navSliderIndicator is not { } indicator) return;

        var row = FindSelectedNavRow(layer);
        if (row is null || !IsNavRowFullyVisible(row, layer)
            || row.TranslatePoint(new Point(0, 0), layer) is not { } origin)
        {
            _navSliderRect = null;
            indicator.IsVisible = false;
            return;
        }

        // 行模板里的底色 Border 内缩 10,3：滑块贴住这块底，而不是整行外框
        var rect = new Rect(origin.X + 10, origin.Y + 3,
            Math.Max(0, row.Bounds.Width - 20), Math.Max(0, row.Bounds.Height - 6));
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            _navSliderRect = null;
            indicator.IsVisible = false;
            return;
        }
        if (_navSliderRect == rect && indicator.IsVisible) return;

        _navSliderRect = rect;
        if (!animate) indicator.Classes.Set("ready", false);
        Canvas.SetLeft(indicator, rect.X);
        Canvas.SetTop(indicator, rect.Y);
        indicator.Width = rect.Width;
        indicator.Height = rect.Height;
        indicator.IsVisible = true;

        // 首帧/跟随刷新：先落位，再挂上过渡，保证后续切行才做位移动画
        if (!_navSliderReady || !animate)
        {
            _navSliderReady = true;
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_navSliderIndicator, indicator)) indicator.Classes.Set("ready", true);
            }, DispatcherPriority.Render);
        }
    }

    private static Button? FindSelectedNavRow(Visual layer) =>
        layer.Parent is not Visual host
            ? null
            : host.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Classes.Contains("NavRow") && b.Classes.Contains("on"));

    /// <summary>选中的房间被滚出房间列表视口时藏起滑块，避免它跑到标题/顶部行上。</summary>
    private bool IsNavRowFullyVisible(Button row, Visual layer)
    {
        if (_navRoomsScroll is not { } scroll) return true;
        if (!row.GetVisualAncestors().Contains(scroll)) return true;
        if (scroll.TranslatePoint(new Point(0, 0), layer) is not { } viewport) return false;
        if (row.TranslatePoint(new Point(0, 0), layer) is not { } origin) return false;
        return origin.Y >= viewport.Y - 0.5
            && origin.Y + row.Bounds.Height <= viewport.Y + scroll.Bounds.Height + 0.5;
    }

    private static bool IsRoomRowSource(object? source) =>
        source is Visual visual
        && visual.GetSelfAndVisualAncestors().OfType<Button>()
            .Any(b => b.DataContext is RoomChip);

    // ================= 侧栏房间拖拽排序 =================
    // 长按房间行上下拖动，或按住悬停时在行左缘浮出的六点抓手直接拖；拖动中有一张跟着指针的浮卡
    // 和一条落点横线，松手才换位并把顺序写回 app.json（实现在 Controls/NavReorderDrag）。
    private NavReorderDrag? _roomReorder;

    private void WireRoomReorder()
    {
        var items = FindMainControl<ItemsControl>("NavRoomsItems");
        var scroll = FindMainControl<ScrollViewer>("NavRoomsScroll");
        var layer = FindMainControl<Canvas>("NavDragLayer");
        var ghost = FindMainControl<Border>("NavDragGhost");
        var ghostLabel = FindMainControl<TextBlock>("NavDragGhostLabel");
        var bar = FindMainControl<Border>("NavDropBar");
        if (items is null || scroll is null || layer is null || ghost is null
            || ghostLabel is null || bar is null || Vm is not { } vm) return;

        _roomReorder = new NavReorderDrag(items, scroll, layer, ghost, ghostLabel, bar,
            vm.MoveRoom, vm.SaveRoomOrder);
    }

    private void UnwireRoomReorder() => _roomReorder = null;

    // ================= 顶部渐隐（只淡出内容） =================
    // 渐隐只能用蒙版挂在 Carousel 上：面板左上角的环境光晕在顶端本来就亮，任何「同色带子
    // 盖在内容上沿」的做法都会把光晕压出一条暗带，看着就像左上角被裁掉一块。
    // 蒙版让内容走离屏渲染，滚动时会贵一点，所以只在页面真的滚起来、有东西跨过面板上沿时
    // 才挂上；静止和拖窗口时（OnResizeInteractionChanged 也会临时摘掉）完全不挂。
    private Carousel? _pageFadeHost;
    private ScrollViewer? _pageFadeScroll;
    private int _pageFadeIndex = -1;
    private double _pageFadeHeight;

    /// <summary>顶部渐隐的高度，与正文的上内距等高。</summary>
    private const double PageFadeHeight = 24d;

    private void WirePageTopFade()
    {
        if (PageCarousel is not { } carousel) return;
        _pageFadeHost = carousel;
        carousel.SelectionChanged += OnPageCarouselSelectionChanged;
        SyncPageTopFade();
    }

    private void UnwirePageTopFade()
    {
        if (_pageFadeHost is { } carousel)
        {
            carousel.SelectionChanged -= OnPageCarouselSelectionChanged;
            carousel.OpacityMask = null;
        }
        _pageFadeHost = null;
        _pageFadeScroll = null;
        _pageFadeIndex = -1;
    }

    /// <summary>切页后按新页自己的滚动位置重算（别的页可能还停在半路）。页容器可能还没实例化，排到下一轮再取。</summary>
    private void OnPageCarouselSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        _pageFadeScroll = null;
        _pageFadeIndex = -1;
        Dispatcher.UIThread.Post(SyncPageTopFade, DispatcherPriority.Background);
    }

    /// <summary>页面滚动：只有当前页那个视口说话算数，页里嵌套的小滚动区不算。</summary>
    private void OnPageScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer scroll) return;
        // 页容器没实例化时按容器找不到，退一步看它是不是这页最外层的滚动区（上面没有别的滚动区）
        var isPageScroll = ReferenceEquals(scroll, PageScroll())
            || (PageCarousel is { } carousel
                && scroll.GetVisualAncestors().Contains(carousel)
                && !scroll.GetVisualAncestors().OfType<ScrollViewer>().Any());
        if (!isPageScroll) return;
        SyncPageTopFade(scroll.Offset.Y);
    }

    /// <summary>当前页的滚动视口；页容器会随切页重建，取不到就现找一次。</summary>
    private ScrollViewer? PageScroll()
    {
        if (PageCarousel is not { } carousel || carousel.SelectedIndex < 0) return null;
        if (_pageFadeIndex == carousel.SelectedIndex && _pageFadeScroll is { } cached) return cached;
        var page = carousel.ContainerFromIndex(carousel.SelectedIndex);
        // 容器通常是包着页面的一层包装；个别情况下 Item 本身就是那个 ScrollViewer，
        // 所以按「自己 + 子树」取第一个，避免正好把自己跳过去。
        _pageFadeScroll = page?.GetSelfAndVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        _pageFadeIndex = carousel.SelectedIndex;
        return _pageFadeScroll;
    }

    private void SyncPageTopFade() => SyncPageTopFade(PageScroll()?.Offset.Y ?? 0d);

    /// <summary>
    /// 滚动量超过正文的上内距，才有卡片跨过面板上沿、需要淡出；这时给 Carousel 挂上蒙版。
    /// 蒙版尺寸跟着视口高度走（绝对坐标的渐变端点 + 相对偏移的色标，同 DialogPopup 的滚动渐隐），
    /// 高度变了就重建一次。
    /// </summary>
    private void SyncPageTopFade(double offsetY)
    {
        if (_pageFadeHost is not { } carousel) return;
        var height = carousel.Bounds.Height;
        if (offsetY <= 20d || height <= PageFadeHeight + 1)
        {
            if (carousel.OpacityMask is not null) carousel.OpacityMask = null;
            return;
        }
        if (carousel.OpacityMask is null || Math.Abs(_pageFadeHeight - height) > 0.5)
        {
            carousel.OpacityMask = BuildPageFadeMask(height);
            _pageFadeHeight = height;
        }
    }

    private static IBrush BuildPageFadeMask(double height)
    {
        var fade = Math.Min(PageFadeHeight, height / 3);
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Absolute),
            EndPoint = new RelativePoint(0, height, RelativeUnit.Absolute),
        };
        brush.GradientStops.Add(new GradientStop(Colors.Transparent, 0));
        brush.GradientStops.Add(new GradientStop(Colors.White, fade / height));
        brush.GradientStops.Add(new GradientStop(Colors.White, 1));
        return brush;
    }


    // ================= 切页入场：列表卡片逐张移入 =================
    private Carousel? PageCarousel => FindMainControl<Carousel>("PageCarousel");

    // 房间切换后卡片容器可能还没实例化，先记下页索引，等下一轮 LayoutUpdated 再播
    private int? _pendingEnterIndex;

    // 同一次切页可能被「渲染前」与「LayoutUpdated 补播」各叫一次：短窗口内重放会让
    // 动画从头抖一下，这里只认第一次。
    private int _lastEnterIndex = -1;
    private long _lastEnterAt;

    /// <summary>
    /// 切页/切房间后让该页各列表里的卡片轻轻上浮淡入（最多错开 10 张，避免长列表拖太久）。
    /// 设备这类可回收列表自己管入场（<see cref="RecyclingItemsControl.BeginEnterReveal"/>）：
    /// 这一帧之后才实例化的容器也会在准备阶段就归零，不会先亮一次再重放。
    /// </summary>
    private void PlayPageEnter(int index)
    {
        // 页容器还没实例化：挂起，等这一轮布局完成再补播（否则这一次切页就彻底没有入场动画）
        if (PageCarousel?.ContainerFromIndex(index) is not Control page)
        {
            _pendingEnterIndex = index;
            return;
        }

        var now = Environment.TickCount64;
        if (_lastEnterIndex == index && now - _lastEnterAt < 200) return;

        var seen = new HashSet<Control>();
        var order = 0;
        var handled = 0;
        var unrealized = false;
        foreach (var items in page.GetVisualDescendants().OfType<ItemsControl>())
        {
            // 收起的房间、没展开的「已隐藏」区不上屏，不参与入场，
            // 也别把它们算成「容器没拿到」，否则补播会一直挂着。
            if (items.ItemCount == 0 || !items.IsEffectivelyVisible) continue;

            // 列表自己接管：已上屏的容器当场归零，后到的容器在准备时归零
            if (items is RecyclingItemsControl recycling && recycling.BeginEnterReveal())
            {
                handled++;
                continue;
            }

            var count = items.ItemCount;
            for (var i = 0; i < count; i++)
            {
                if (items.ContainerFromIndex(i) is not Control card)
                {
                    unrealized = true;
                    continue;
                }
                if (!card.IsVisible) continue;
                if (!seen.Add(card)) continue;
                PlayCardEnter(card, Math.Min(order++, 10) * 30);
            }
        }

        // 一张都没拿到但列表里有数据：说明容器还没实例化，挂起，别让动画落空。
        // 只在真的播到了东西时才记下这次切页，挂起状态下的补播不能被去重挡掉。
        if (handled > 0 || seen.Count > 0)
        {
            _lastEnterIndex = index;
            _lastEnterAt = now;
        }
        _pendingEnterIndex = handled == 0 && seen.Count == 0 && unrealized ? index : null;
    }

    private static void PlayCardEnter(Control card, int delayMs) => CardReveal.Play(card, delayMs);

}
