// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.Views;

/// <summary>
/// 托盘菜单：透明无边框窗口承载自绘卡片，比系统原生托盘菜单更贴近应用视觉。
/// 阴影靠窗口透明边距留白，边距需要大于阴影偏移 + 扩散，否则光晕会被窗口裁掉。
/// </summary>
public partial class TrayMenuWindow : Window
{
    /// <summary>窗口四周留给投影的透明边（DIP）：与菜单档一致（Themes/WindowTokens.axaml）。</summary>
    private const double ShadowMargin = 12;

    /// <summary>菜单卡宽度（DIP）。两张卡各写死宽度，窗口总宽 = 常用卡 + 间距 + 菜单卡 + 两侧阴影留白。</summary>
    private const double MenuCardWidth = 232;
    private const double QuickCardWidth = 340;
    private const double CardGap = 10;

    /// <summary>两张卡都在时的窗口宽度。</summary>
    private static double FullWidth => ShadowMargin * 2 + QuickCardWidth + CardGap + MenuCardWidth;

    /// <summary>只弹菜单卡时的窗口宽度（关掉了「托盘组件中心」）。</summary>
    private static double MenuOnlyWidth => ShadowMargin * 2 + MenuCardWidth;

    /// <summary>只弹常用设备 / 场景卡时的窗口宽度。</summary>
    private static double QuickOnlyWidth => ShadowMargin * 2 + QuickCardWidth;

    /// <summary>这次弹出展示哪些卡：托盘点击行为可以在设置里指定只弹常用卡或只弹菜单。</summary>
    private TrayMenuContent _contentMode = TrayMenuContent.Default;
    private readonly MainViewModel _vm;
    private readonly ScaleTransform _scale = new(1, 1);
    private readonly TranslateTransform _slide = new();

    // 定位锚点：媒体区在打开过程中才出现/收起时要重排窗口，得拿原锚点再贴一次
    private Screen? _screen;
    private PixelPoint _anchor;

    // 右键任务栏图标时，焦点被任务栏抢走会让窗口先失活、紧接着才收到托盘点击。
    // 收起动作挂一个小延迟：这条延迟内真等到了托盘点击就取消，用户看到的是「又弹出来」，
    // 而不是「先消失一下再重开」的那一下闪烁。
    private DispatcherTimer? _deferDismiss;

    // 音量滑条：只有真实拖动 / 键盘 / 滚轮才算用户改动，轮询回填不能被当成音量下发
    private bool _volPointerInput;
    private bool _volKeyInput;
    private bool _volWheelInput;

    // 上一次真正弹出来的时刻：同一次右键又来一条开窗消息时靠它挡掉，避免卡片当面再开一次
    private long _openedAt;

    /// <summary>
    /// 钉住后卡片左上角的位置（物理像素）。同一次运行内记住：
    /// 收起再打开、切主题重排都回到用户自己拖到的地方，而不是又跳回屏幕角落。
    /// </summary>
    private static PixelPoint? s_pinnedPos;

    /// <summary>右键菜单里动态挂上去的分组项（含分组线）标记：每次打开前按它清掉重算。</summary>
    private const string QuickMenuTag = "quick-group-entry";

    /// <summary>已经挂过「常用卡属性变化」监听：首次展开时才接，别在启动时把常用卡提前建出来。</summary>
    private bool _quickHooked;

    private static readonly Cursor MoveCursor = new(StandardCursorType.SizeAll);

    /// <summary>true = 独立面板形态：失焦不收起、可拖动、位置固定；false = 贴着托盘弹出的菜单。</summary>
    private bool _pinned;

    /// <summary>
    /// 用户把面板钉过、还没主动取消：再点菜单栏图标时直接还原成常驻面板，
    /// 而不是又退回一次性的弹层。钉住按钮取消时清零。
    /// </summary>
    private bool _preferPinned;

    public event Action? OpenMainRequested;
    public event Action? OpenCameraWallRequested;
    public event Action? ToggleDesktopWidgetsRequested;
    public event Action? OpenSettingsRequested;

    /// <summary>隐私锁定：收起菜单并立刻锁定（只在设过密码时才有这一项）。</summary>
    public event Action? LockRequested;

    public event Action? RestartRequested;
    public event Action? ExitRequested;

    public TrayMenuWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        WireVolumeSlider();
        // 页签条超出一行时滚轮横向推动：隧道阶段先接住，别让外层 ScrollViewer 当纵向滚轮处理
        QuickTabScroll.AddHandler(PointerWheelChangedEvent, OnQuickTabWheel,
            RoutingStrategies.Tunnel, handledEventsToo: true);

        // 入场动画挂在包住两张卡的那层网格上：两张卡要一起弹出来，分开挂会各动各的
        Root.RenderTransform = new TransformGroup { Children = { _scale, _slide } };
        Root.RenderTransformOrigin = new RelativePoint(1, 1, RelativeUnit.Relative);

        // 入场只做「轻轻一亮」。原来是从 0.94 弹到 1：622px 宽的卡片贴右下角缩放，
        // 左边一路扫过去 37px，看着就像整块面板在抖一下；现在缩到 0.985 / 5px，
        // 只是给个方向暗示，不再有那种大范围位移。
        var ease = new CubicEaseOut();
        Root.Transitions = new Transitions
        {
            new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(130), Easing = ease }
        };
        _scale.Transitions = new Transitions
        {
            new DoubleTransition { Property = ScaleTransform.ScaleXProperty, Duration = TimeSpan.FromMilliseconds(160), Easing = ease },
            new DoubleTransition { Property = ScaleTransform.ScaleYProperty, Duration = TimeSpan.FromMilliseconds(160), Easing = ease }
        };
        _slide.Transitions = new Transitions
        {
            new DoubleTransition { Property = TranslateTransform.YProperty, Duration = TimeSpan.FromMilliseconds(160), Easing = ease }
        };
        Root.Opacity = 0;
        Deactivated += (_, _) =>
        {
            // 独立面板形态就是不该跟着焦点跑：用户点主界面、点别的应用，它还留在原地当遥控器
            if (_pinned) return;
            // 「添加设备」弹窗就是从这张卡上点开的：它抢走焦点不算用户切走，菜单留在原地，
            // 弹窗里勾选设备时常用卡能当场跟着变
            if (DesktopHost.IsPickerOpen) return;
            ScheduleDismiss();
        };
        // 拖动结束后把新位置记下来：下次从菜单里叫出来还在老地方
        PositionChanged += (_, e) =>
        {
            if (!_pinned) return;
            var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
            var scaling = screen is { Scaling: > 0 } s ? s.Scaling : 1;
            var margin = (int)Math.Round(ShadowMargin * scaling);
            s_pinnedPos = new PixelPoint(e.Point.X + margin, e.Point.Y + margin);
        };
        DesktopHost.PickerClosed += OnPickerClosed;
        _vm.PropertyChanged += OnViewModelPropertyChanged;
        // 卡片一收起就把正在托盘里播的监控停掉：没人看着的画面不该继续解码、继续占会话
        PropertyChanged += OnWindowPropertyChanged;
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != IsVisibleProperty || IsVisible) return;
        _vm.Quick?.StopAllMonitors();
    }

    /// <summary>弹窗关掉后把焦点收回来：菜单已经失活过，再没人点它就永远收不起来了。</summary>
    private void OnPickerClosed()
    {
        if (!IsVisible) return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(OnPickerClosed);
            return;
        }
        Activate();
    }

    /// <summary>
    /// 音箱区 / 组件中心开关在菜单开着时变化。
    /// <b>只有「用户亲手改的那个开关」才当场重排</b>：音箱数据晚到一步不再动窗口尺寸——
    /// 卡片弹出后再改高度，无论怎么合并都会让整块面板往上挪一下，用户看到的就是「抖」。
    /// 数据晚到的情况留着下次弹出时按新内容量，代价只是这一次少画一块。
    /// </summary>
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.ShowTrayQuick)) return;
        if (!IsVisible || _screen is null) return;
        // 同步收尾可能在线程池回来，窗口尺寸/位置只能在 UI 线程改
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnViewModelPropertyChanged(sender, e));
            return;
        }

        ApplyQuickLayout();
        // 只弹常用卡时先把真实布局跑一遍，拖出 ScrollViewer 的内容高度，再按它定窗口高度
        if (QuickCard.IsVisible && !Card.IsVisible) UpdateLayout();
        FitToContent();
        if (_pinned) ClampPinned();
        else if (_screen is not null) PlaceNear(_screen, _anchor);
    }

    /// <summary>
    /// 按内容的真实尺寸量一次窗口高度。以前这里写死常量（300 / 加媒体区 94），
    /// 只要标题行、菜单项、下拉某个尺寸微变，卡片就会短一截，最后一项「退出」被甩到卡片外面的透明区域里。
    /// 现在高度跟着量出来的内容走，宽固定、只有高自由，文案折行也能算进去。
    /// 左边的常用卡不参与定高：它的高度直接钉成菜单卡量出来的值（与菜单同高），
    /// 设备再多也只在卡内滚动，不会把两张卡一起顶高。
    /// </summary>
    /// <returns>高度确实变了才返回 true，调用方据此决定要不要重新贴边。</returns>
    private bool FitToContent()
    {
        var showQuick = QuickCard.IsVisible;
        var showMenu = Card.IsVisible;

        double bodyH;
        if (showMenu)
        {
            // 菜单卡的实测高度当基准（只弹菜单时就是窗口高度，两张卡都在时常用卡钉成同高）
            Card.IsVisible = true;
            Card.Measure(new Size(MenuCardWidth, double.PositiveInfinity));
            var menuH = Math.Ceiling(Card.DesiredSize.Height);
            Card.IsVisible = showMenu;
            if (!(menuH > 0) || double.IsInfinity(menuH)) return false;
            if (showQuick) QuickCard.Height = menuH;
            bodyH = menuH;
        }
        else if (showQuick)
        {
            bodyH = QuickOnlyBodyHeight();
            QuickCard.Height = bodyH;
        }
        else
        {
            return false;
        }

        var target = bodyH + ShadowMargin * 2;
        if (Math.Abs(target - Height) < 0.5) return false;
        Height = target;
        return true;
    }

    private const double QuickMinBodyHeight = 180;
    private const double QuickMaxBodyHeight = 560;

    /// <summary>
    /// 只弹常用卡时卡片要的高度：按已排好的 ScrollViewer 量（卡片头 + 列表全部内容），
    /// 内容多了封顶后卡内滚动。
    /// <para>
    /// 不能对卡片直接 <c>Measure(∞)</c>：卡片内部是星号行，窗口还没显示 / 刚变可见时
    /// 星号行量出来是 0，高度会算成最小值（卡片短一截、下面几项被窗口裁掉）。
    /// 没布局过就先按上限摆出来，<see cref="Open"/> / <see cref="RefitQuickOnlyHeight"/> 在真实布局后再收回来。
    /// </para>
    /// </summary>
    private double QuickOnlyBodyHeight()
    {
        if (_vm.Quick.IsEmpty) return QuickMinBodyHeight;
        if (QuickCard.Bounds.Height > 0
            && QuickItemScroll.Bounds.Height > 0
            && QuickItemScroll.Extent.Height > 0)
        {
            var header = QuickCard.Bounds.Height - QuickItemScroll.Bounds.Height;
            if (header >= 0)
                return Math.Clamp(Math.Ceiling(header + QuickItemScroll.Extent.Height),
                    QuickMinBodyHeight, QuickMaxBodyHeight);
        }
        return QuickMaxBodyHeight;
    }

    /// <summary>只弹常用卡时，内容变化（设备加载完 / 切分组 / 切单双列 / 增删项）后按真实布局重算高度。</summary>
    private void RefitQuickOnlyHeight()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(RefitQuickOnlyHeight);
            return;
        }
        if (!IsVisible) return;
        // 两张卡一起弹时常用卡固定跟菜单卡同高，卡内自己滚动，不需要改窗口高度
        if (!QuickCard.IsVisible || Card.IsVisible) return;

        UpdateLayout();
        if (!FitToContent()) return;
        if (_pinned) ClampPinned();
        else if (_screen is not null) PlaceNear(_screen, _anchor);
        else if (_anchor != default) PlaceNear(Screens.ScreenFromWindow(this) ?? Screens.Primary, _anchor);
    }

    /// <summary>
    /// 按「托盘组件中心」开关决定左边那张卡（连同间距）出不出现、窗口该多宽，
    /// 并刷新菜单项文案。开关从设置页改时菜单可能正开着，所以两边都走这一处。
    /// </summary>
    private void ApplyQuickLayout()
    {
        EnsureQuickHooks();
        var showQuick = _contentMode switch
        {
            TrayMenuContent.QuickOnly => true,
            TrayMenuContent.MenuOnly => false,
            _ => _vm.ShowTrayQuick
        };
        var showMenu = _contentMode != TrayMenuContent.QuickOnly;
        QuickCard.IsVisible = showQuick;
        QuickGap.IsVisible = showQuick && showMenu;
        Card.IsVisible = showMenu;
        Width = showQuick && showMenu ? FullWidth : showQuick ? QuickOnlyWidth : MenuOnlyWidth;
        QuickText.Text = _vm.ShowTrayQuick ? "隐藏托盘组件中心" : "显示托盘组件中心";
    }

    /// <summary>
    /// 托盘右键：<b>每次右键都把菜单摆出来</b>，已经开着就重新贴边、叫到前面，不收起。
    /// 以前这里是开 / 关切换，叠加「点别处就收起」和 280ms 防抖，
    /// 连续右键时会先被失活收掉、再被防抖挡掉，用户看到的就是菜单闪一下又没了。
    /// </summary>
    public void ToggleNearAnchor(Screen? screen, PixelPoint anchor, TrayMenuContent content = TrayMenuContent.Default)
    {
        // 真右键到了：刚才那次「失活」不算用户切走
        CancelDeferredDismiss();

        if (IsVisible)
        {
            // 已经摆着：只换位置、抬到最前，卡片留在原地，不再重放入场动画
            var modeChanged = _contentMode != content;
            _contentMode = content;
            if (modeChanged)
            {
                ApplyQuickLayout();
                if (QuickCard.IsVisible && !Card.IsVisible) UpdateLayout();
                FitToContent();
            }
            if (screen is not null)
            {
                // 位置没变就别再写一次；入场动画还没演完也别动它——
                // 右键偶尔会补发第二条消息，动画中途重新贴边就是那一下「抖」
                var moved = modeChanged || anchor != _anchor || !ReferenceEquals(screen, _screen);
                var settling = Environment.TickCount64 - _openedAt < 600;
                _screen = screen;
                _anchor = anchor;
                if (moved && !settling) PlaceNear(screen, anchor);
            }
            Activate();
            _openedAt = Environment.TickCount64;
            return;
        }

        // 同一次右键偶尔会来两条开窗消息（托盘区重绘、溢出区收起都会补发），挡掉后到的那条
        if (Environment.TickCount64 - _openedAt < 120) return;
        _contentMode = content;
        Open(screen, anchor);
    }

    /// <summary>延迟收起：等一小会儿看是不是托盘右键带出来的失活，是就当场取消。</summary>
    private void ScheduleDismiss()
    {
        _deferDismiss ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _deferDismiss.Tick -= OnDeferDismissTick;
        _deferDismiss.Tick += OnDeferDismissTick;
        _deferDismiss.Stop();
        _deferDismiss.Start();
    }

    private void OnDeferDismissTick(object? sender, EventArgs e)
    {
        _deferDismiss?.Stop();
        Dismiss();
    }

    private void CancelDeferredDismiss() => _deferDismiss?.Stop();

    /// <summary>
    /// 快捷键唤出：只负责弹出。已经开着时叫到前面，不做「再按一次收起」的反向操作，
    /// 免得用户按快捷键本来想打开，结果把正开着的菜单关掉。
    /// </summary>
    public void ShowNearAnchor(Screen? screen, PixelPoint anchor)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ShowNearAnchor(screen, anchor));
            return;
        }

        if (IsVisible)
        {
            Activate();
            return;
        }

        CancelDeferredDismiss();
        _openedAt = 0;
        _contentMode = TrayMenuContent.Default;
        Open(screen, anchor);
    }

    /// <summary>
    /// macOS 菜单栏图标点击：同一枚图标就是开 / 关，弹在图标正下方。
    /// 这里不走 <see cref="ToggleNearAnchor"/> 的 280ms 防抖——那只为 Windows 托盘一条点击重复投递准备，
    /// 状态栏 action 每次都是真点击，被挡掉就会变成「点一下没反应」。
    /// </summary>
    public void ToggleAtCursor(TrayMenuContent content = TrayMenuContent.Default)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ToggleAtCursor(content));
            return;
        }

        if (IsVisible)
        {
            Dismiss();
            return;
        }

        // 钉过就一直按钉住的样子回来：用户把它摆到桌角当遥控器，就不该每次又从菜单栏重新弹一次
        if (_preferPinned)
        {
            _contentMode = TrayMenuContent.Default;
            ShowPinned(Screens.ScreenFromWindow(this) ?? Screens.Primary);
            return;
        }

        var anchor = CursorPosition();
        var screen = Screens.ScreenFromPoint(anchor) ?? Screens.Primary;
        if (screen is null) return;

        // 菜单栏图标在 WorkingArea 上方，PlaceNear 会按「上方那条边」把卡片挂到图标下面
        CancelDeferredDismiss();
        _openedAt = 0;
        _contentMode = content;
        Open(screen, anchor);
    }

    private void Open(Screen? screen, PixelPoint anchor)
    {
        if (screen is null) return;
        _screen = screen;
        _anchor = anchor;
        // 贴着托盘弹出的一律是弹层语义：上一次钉住过，这次右键也得恢复「点别处就收起」
        _pinned = false;
        UpdatePinVisual();
        // 先刷文案（「显示/隐藏桌面组件」这类字宽不同），再按内容定高度，最后才贴边
        RefreshDesktopEntry();
        ApplyQuickLayout();
        FitToContent();
        DesktopLog.Write($"[traymenu] height={Height} media={_vm.TrayMediaSlot}");
        PlaceNear(screen, anchor);
        // 收起态必须在 Show 之前定好：上一次关闭时卡片停在展开态，
        // 先 Show 再归零的话，第一帧会按满尺寸画一遍，紧接着又缩回去重放一遍入场——看着像开了两次
        SnapToCollapsed();
        RuntimeDiagnostics.Phase("traymenu.show");
        Show();
        RuntimeDiagnostics.Phase("traymenu.activate");
        ActivateWindow();
        if (QuickCard.IsVisible && !Card.IsVisible)
        {
            // 刚显示出来才知道内容真实高度（Show 前星号行量不出来），这里收回到内容高度并重新贴边
            UpdateLayout();
            if (FitToContent()) PlaceNear(screen, anchor);
        }
        RuntimeDiagnostics.Phase("idle");
        _openedAt = Environment.TickCount64;
        Dispatcher.UIThread.Post(PlayAppear, DispatcherPriority.Render);
    }

    /// <summary>菜单项按此刻桌面上的真实状态显示：看得见就是「隐藏」，看不见就是「显示」。</summary>
    private void RefreshDesktopEntry()
    {
        // 总开关关着时桌面上没有分区，点它就是重新打开
        var visible = DesktopHost.WidgetsVisible;
        DesktopText.Text = visible ? "隐藏桌面组件" : "显示桌面组件";
    }

    /// <summary>
    /// 把卡片拨回收起态（透明度 0、缩放 0.94、下沉 8）。这一步要关掉过渡再写值，
    /// 否则从上次的展开值插值过去，归零这件事本身就成了一次看得见的「收起」动画。
    /// </summary>
    private void SnapToCollapsed()
    {
        var cardTransitions = Root.Transitions;
        var scaleTransitions = _scale.Transitions;
        var slideTransitions = _slide.Transitions;
        Root.Transitions = null;
        _scale.Transitions = null;
        _slide.Transitions = null;

        Root.Opacity = 0;
        _scale.ScaleX = _scale.ScaleY = 0.985;
        _slide.Y = 5;

        Root.Transitions = cardTransitions;
        _scale.Transitions = scaleTransitions;
        _slide.Transitions = slideTransitions;
    }

    /// <summary>入场：只在窗口确实还在显示时展开，期间被收起就不用再动画了。</summary>
    private void PlayAppear()
    {
        if (!IsVisible) return;
        Root.Opacity = 1;
        _scale.ScaleX = _scale.ScaleY = 1;
        _slide.Y = 0;
    }

    private void Dismiss()
    {
        if (!IsVisible) return;
        CancelDeferredDismiss();
        // 正在输入分组名就收起菜单：当成取消，别让下一次打开还挂着半截输入行
        if (_vm.Quick.IsEditingGroup) _vm.Quick.CancelGroupEditCommand.Execute(null);
        // 窗口 Hide 不会带走 Popup：下拉开着时先把它一起收起，否则会留在桌面上
        SpeakerPicker.CloseDropDown();
        // 收起时滑条可能正被拖着：清掉输入标记，下次轮询回填不会被当成用户改音量
        _volPointerInput = _volKeyInput = _volWheelInput = false;
        // 悬停胶囊跟着窗口收起：下次展开时不要还亮在上次那一项上
        MenuPill.Reset();
        Hide();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key != Key.Escape) return;
        // 输入分组名时 Esc 只退出编辑，不把整块菜单收起
        if (_vm.Quick.IsEditingGroup)
        {
            _vm.Quick.CancelGroupEditCommand.Execute(null);
            e.Handled = true;
            return;
        }
        Dismiss();
    }

    // ===== 托盘常用卡：分组页签、重命名输入行与右键归组 =====

    private void EnsureQuickHooks()
    {
        if (_quickHooked) return;
        _quickHooked = true;
        _vm.Quick.PropertyChanged += OnQuickPropertyChanged;
        // 设备列表加载完 / 切分组 / 增删常用项都会换 ShownItems，只弹常用卡时窗口高度得跟着变
        _vm.Quick.ShownItems.CollectionChanged += OnQuickContentChanged;
        _vm.Quick.ShownScenes.CollectionChanged += OnQuickContentChanged;
    }

    private void OnQuickContentChanged(object? sender, NotifyCollectionChangedEventArgs e) => ScheduleQuickRefit();

    /// <summary>等这一轮数据更新和布局都落完，再按真实内容重算窗口高度。</summary>
    private void ScheduleQuickRefit()
    {
        if (!IsVisible) return;
        Dispatcher.UIThread.Post(RefitQuickOnlyHeight, DispatcherPriority.Loaded);
    }

    /// <summary>输入行一出现就把焦点送进文本框并全选，直接打字就能覆盖默认名。</summary>
    private void OnQuickPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TrayQuickVm.IsTwoColumn)
            or nameof(TrayQuickVm.IsEmpty)
            or nameof(TrayQuickVm.HasGroups)
            or nameof(TrayQuickVm.IsEditingGroup))
            ScheduleQuickRefit();
        if (e.PropertyName != nameof(TrayQuickVm.IsEditingGroup)) return;
        if (!_vm.Quick.IsEditingGroup || !IsVisible) return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnQuickPropertyChanged(sender, e));
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            GroupNameBox.Focus();
            GroupNameBox.SelectAll();
        }, DispatcherPriority.Input);
    }

    private void OnGroupNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _vm.Quick.CommitGroupEditCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _vm.Quick.CancelGroupEditCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>双击分组页签直接进重命名；「全部」页签不支持改名。</summary>
    private void OnQuickTabDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: TrayGroupTabVm tab } && tab.CanManage)
        {
            tab.RenameCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>页签超出一行时鼠标滚轮横向推动，不额外画一条占地方的滚动条。</summary>
    private void OnQuickTabWheel(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not ScrollViewer scroll) return;
        var overflow = scroll.Extent.Width - scroll.Viewport.Width;
        if (overflow <= 0) return;
        var delta = e.Delta.Y != 0 ? e.Delta.Y : e.Delta.X;
        if (delta == 0) return;
        var next = Math.Clamp(scroll.Offset.X - delta * 44, 0, overflow);
        scroll.Offset = new Vector(next, scroll.Offset.Y);
        e.Handled = true;
    }

    /// <summary>
    /// 常用项右键菜单每次打开时按当前分组重建「移到分组」那几项：
    /// 列出其余分组 + 已分组时的「移出分组」+「新建分组并移入…」，点完即时生效。
    /// </summary>
    private void OnQuickItemMenuOpening(object? sender, CancelEventArgs e)
    {
        if (sender is not ContextMenu menu) return;

        for (var i = menu.Items.Count - 1; i >= 0; i--)
        {
            if (menu.Items[i] is Control control && Equals(control.Tag, QuickMenuTag))
                menu.Items.RemoveAt(i);
        }

        var target = menu.PlacementTarget?.DataContext;
        string key;
        var isScene = false;
        switch (target)
        {
            case MijiaDevice device:
                key = device.CardKey;
                break;
            case TrayMonitorVm monitor:
                key = monitor.Device.CardKey;
                break;
            case SceneCardItem scene:
                key = scene.Scene.SceneId;
                isScene = true;
                break;
            default:
                return;
        }
        if (string.IsNullOrEmpty(key)) return;

        var quick = _vm.Quick;
        var current = isScene ? quick.SceneGroupId(key) : quick.DeviceGroupId(key);
        var hasEntry = false;

        void AddEntry(string header, Action action)
        {
            if (!hasEntry)
            {
                var separator = new Separator { Tag = QuickMenuTag };
                if (FindTheme("CardMenuSeparator") is { } sepTheme) separator.Theme = sepTheme;
                menu.Items.Add(separator);
                hasEntry = true;
            }
            var item = new MenuItem { Header = header, Tag = QuickMenuTag };
            if (FindTheme("CardMenuItem") is { } itemTheme) item.Theme = itemTheme;
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }

        foreach (var tab in quick.GroupTabs)
        {
            if (string.Equals(tab.Id, current, StringComparison.Ordinal)) continue;
            var groupId = tab.Id;
            AddEntry($"移到「{tab.Name}」", () =>
            {
                if (isScene) quick.AssignScene(key, groupId);
                else quick.AssignDevice(key, groupId);
            });
        }

        if (!string.IsNullOrEmpty(current))
        {
            AddEntry("移出分组", () =>
            {
                if (isScene) quick.AssignScene(key, null);
                else quick.AssignDevice(key, null);
            });
        }

        AddEntry("新建分组并移入…", () =>
        {
            if (isScene) quick.BeginAddGroupAssigningScene(key);
            else quick.BeginAddGroupAssigningDevice(key);
        });
    }

    private ControlTheme? FindTheme(string key) =>
        this.TryFindResource(key, ActualThemeVariant, out var value) ? value as ControlTheme : null;

    /// <summary>
    /// 菜单只该隐藏、不该关闭：窗口一旦被真正关掉（Alt+F4、系统菜单），
    /// 之后再 Show 会抛「Cannot re-show a closed window」，右键菜单就永远出不来了。
    /// 应用退出（lifetime 关闭）时放行。
    /// </summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown) return;
        e.Cancel = true;
        Dismiss();
    }

    private void OnOpenMainClick(object? sender, RoutedEventArgs e)
    {
        Dismiss();
        OpenMainRequested?.Invoke();
    }

    private void OnOpenCameraWallClick(object? sender, RoutedEventArgs e)
    {
        Dismiss();
        OpenCameraWallRequested?.Invoke();
    }

    private void OnOpenSettingsClick(object? sender, RoutedEventArgs e)
    {
        Dismiss();
        OpenSettingsRequested?.Invoke();
    }

    /// <summary>「锁定」：菜单先收起，锁定动作排到下一拍再走（菜单本身也要被藏起来）。</summary>
    private void OnLockClick(object? sender, RoutedEventArgs e)
    {
        Dismiss();
        Dispatcher.UIThread.Post(() => LockRequested?.Invoke(), DispatcherPriority.Background);
    }

    private void OnToggleDesktopClick(object? sender, RoutedEventArgs e)
    {
        // 钉住的面板是常驻遥控器：切桌面组件、切主题都留在原地，用户能连着点
        if (!_pinned) Dismiss();
        ToggleDesktopWidgetsRequested?.Invoke();
    }

    /// <summary>
    /// 「托盘组件中心」开关：菜单不收起，卡片当场出现 / 消失，
    /// 这样用户能直接看到这一下点出来的效果，下次右键就是新的样子。
    /// </summary>
    private void OnToggleQuickClick(object? sender, RoutedEventArgs e)
    {
        _vm.ShowTrayQuick = !_vm.ShowTrayQuick;
        ApplyQuickLayout();
        FitToContent();
        if (_pinned) ClampPinned();
        else if (_screen is not null) PlaceNear(_screen, _anchor);
    }

    private void OnRestartClick(object? sender, RoutedEventArgs e)
    {
        Dismiss();
        RestartRequested?.Invoke();
    }

    private void OnExitClick(object? sender, RoutedEventArgs e)
    {
        Dismiss();
        ExitRequested?.Invoke();
    }

    /// <summary>
    /// 贴着任务栏朝向展开：底栏时卡片落在托盘上方、右边缘靠近图标；
    /// 任务栏在其它边时按对应方向避开。最后统一收进工作区内。
    /// </summary>
    private void PlaceNear(Screen? screen, PixelPoint anchor)
    {
        if (screen is null) return;

        var scaling = screen.Scaling <= 0 ? 1 : screen.Scaling;
        var work = screen.WorkingArea;

        int cardW = (int)Math.Round((Width - ShadowMargin * 2) * scaling);
        int cardH = (int)Math.Round((Height - ShadowMargin * 2) * scaling);
        int margin = (int)Math.Round(ShadowMargin * scaling);
        int gap = (int)Math.Round(10 * scaling);

        int x, y;
        var origin = new RelativePoint(1, 1, RelativeUnit.Relative);

        if (anchor.X < work.X)
        {
            x = work.X + gap;
            y = anchor.Y - cardH / 2;
            origin = new RelativePoint(0, 0.5, RelativeUnit.Relative);
        }
        else if (anchor.X >= work.Right)
        {
            x = work.Right - gap - cardW;
            y = anchor.Y - cardH / 2;
            origin = new RelativePoint(1, 0.5, RelativeUnit.Relative);
        }
        else if (anchor.Y < work.Y)
        {
            x = anchor.X + (int)Math.Round(16 * scaling) - cardW;
            y = work.Y + gap;
            origin = new RelativePoint(1, 0, RelativeUnit.Relative);
        }
        else
        {
            var bottom = anchor.Y >= work.Bottom ? work.Bottom - gap : anchor.Y - gap;
            x = anchor.X + (int)Math.Round(16 * scaling) - cardW;
            y = bottom - cardH;
        }

        x = Math.Clamp(x, work.X + gap, Math.Max(work.X + gap, work.Right - gap - cardW));
        y = Math.Clamp(y, work.Y + gap, Math.Max(work.Y + gap, work.Bottom - gap - cardH));

        Root.RenderTransformOrigin = origin;
        Position = new PixelPoint(x - margin, y - margin);
    }

    // ===== 独立面板（钉住）形态 =====

    /// <summary>当前是不是独立面板形态：失焦不收起、位置可拖动。</summary>
    public bool IsPinned => _pinned;

    /// <summary>
    /// 按独立面板展示：位置优先用上次拖到的地方，没有就落在工作区右上角。
    /// 不贴托盘、不跟焦点走，高度按内容量一次。
    /// </summary>
    public void ShowPinned(Screen? screen)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ShowPinned(screen));
            return;
        }

        screen ??= Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null) return;

        _pinned = true;
        _screen = screen;
        UpdatePinVisual();
        // 与弹层同一个顺序：先刷文案，再按内容定高，最后才落位，避免第一帧尺寸不对
        RefreshDesktopEntry();
        ApplyQuickLayout();
        FitToContent();

        var work = screen.WorkingArea;
        var scaling = screen.Scaling <= 0 ? 1 : screen.Scaling;
        var cardW = (int)Math.Round((Width - ShadowMargin * 2) * scaling);
        var cardH = (int)Math.Round((Height - ShadowMargin * 2) * scaling);
        var margin = (int)Math.Round(ShadowMargin * scaling);
        var gap = (int)Math.Round(14 * scaling);

        var target = s_pinnedPos;
        if (target is null || !FitsOnAnyScreen(target.Value, cardW, cardH))
            target = new PixelPoint(work.Right - gap - cardW, work.Y + gap);

        Position = new PixelPoint(target.Value.X - margin, target.Value.Y - margin);
        SnapToCollapsed();
        Show();
        ActivateWindow();
        Dispatcher.UIThread.Post(PlayAppear, DispatcherPriority.Render);
        ClampPinned();
        if (QuickCard.IsVisible && !Card.IsVisible)
        {
            UpdateLayout();
            if (FitToContent()) ClampPinned();
        }
        DesktopLog.Write($"[quickcenter] pinned at {target.Value.X},{target.Value.Y} size={Width}x{Height}");
    }

    /// <summary>
    /// 把托盘菜单叫到最前。Windows 上从托盘图标唤出时系统常把前台锁住，
    /// 只调 Activate 可能不生效——窗口拿不到焦点，鼠标滚轮消息也会发给别的窗口（列表滚不动）。
    /// </summary>
    private void ActivateWindow()
    {
        Activate();
        if (!OperatingSystem.IsWindows()) return;
        var hwnd = TryGetPlatformHandle()?.Handle ?? nint.Zero;
        if (hwnd != nint.Zero) Services.Windows.ForegroundFullScreen.TryTakeForeground(hwnd);
    }

    /// <summary>钉住按钮：弹层就地转成独立面板（不换位置），再点一次收回托盘入口。</summary>
    private void OnPinClick(object? sender, RoutedEventArgs e)
    {
        if (_pinned)
        {
            _pinned = false;
            _preferPinned = false;
            UpdatePinVisual();
            Dismiss();
            return;
        }

        _pinned = true;
        _preferPinned = true;
        s_pinnedPos = PinnedCardPosition();
        UpdatePinVisual();
        Activate();
        DesktopLog.Write("[quickcenter] popup → pinned in place");
    }

    /// <summary>钉住按钮的提示与光标：钉住后才把标题行变成拖动把手。</summary>
    private void UpdatePinVisual()
    {
        ToolTip.SetTip(PinBtn, _pinned ? "取消钉住，收回托盘菜单" : "钉住为独立面板，切走也不收起");
        PinBtn.Classes.Set("on", _pinned);
        MenuTitle.Cursor = _pinned ? MoveCursor : null;
        QuickTitle.Cursor = MenuTitle.Cursor;
    }

    /// <summary>独立面板的拖动把手：两张卡的标题行，按住就能挪窗口。</summary>
    private void OnHeaderDragPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_pinned) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        BeginMoveDrag(e);
    }

    /// <summary>卡片左上角（物理像素）：位置统一记卡片本体，阴影外边距不参与。</summary>
    private PixelPoint PinnedCardPosition()
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        var scaling = screen is { Scaling: > 0 } s ? s.Scaling : 1;
        var margin = (int)Math.Round(ShadowMargin * scaling);
        return new PixelPoint(Position.X + margin, Position.Y + margin);
    }

    /// <summary>内容尺寸变了（媒体区出现、常用卡开关）后把面板按回工作区，别让卡片探出去。</summary>
    private void ClampPinned()
    {
        var screen = Screens.ScreenFromWindow(this) ?? _screen ?? Screens.Primary;
        if (screen is null) return;

        var work = screen.WorkingArea;
        var scaling = screen.Scaling <= 0 ? 1 : screen.Scaling;
        var cardW = (int)Math.Round((Width - ShadowMargin * 2) * scaling);
        var cardH = (int)Math.Round((Height - ShadowMargin * 2) * scaling);
        var margin = (int)Math.Round(ShadowMargin * scaling);

        var card = PinnedCardPosition();
        var x = Math.Clamp(card.X, work.X + margin, Math.Max(work.X + margin, work.Right - margin - cardW));
        var y = Math.Clamp(card.Y, work.Y + margin, Math.Max(work.Y + margin, work.Bottom - margin - cardH));
        if (x != card.X || y != card.Y) Position = new PixelPoint(x - margin, y - margin);
        s_pinnedPos = new PixelPoint(x, y);
    }

    /// <summary>上次的位置是否还落在某块屏幕里：拔掉外接屏后别把面板开回看不见的地方。</summary>
    private bool FitsOnAnyScreen(PixelPoint card, int width, int height)
    {
        foreach (var screen in Screens.All)
        {
            var work = screen.WorkingArea;
            var overlapW = Math.Min(card.X + width, work.Right) - Math.Max(card.X, work.X);
            var overlapH = Math.Min(card.Y + height, work.Bottom) - Math.Max(card.Y, work.Y);
            if (overlapW > width / 2 && overlapH > height / 2) return true;
        }
        return false;
    }

    /// <summary>
    /// 媒体卡里的音量条：滑杆双向绑当前音箱的 SpeakerVolume，
    /// 只有真实拖动 / 键盘 / 滚轮引起的值变化才下发（轮询回填不算），
    /// 提交走主视图模型那条 600ms 节流，与主界面音乐浮层、桌面媒体卡同一条路径。
    /// </summary>
    private void WireVolumeSlider()
    {
        var slider = TrayVolSlider;
        slider.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(slider).Properties.IsLeftButtonPressed) _volPointerInput = true;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        slider.AddHandler(PointerReleasedEvent, (_, _) => _volPointerInput = false,
            RoutingStrategies.Bubble, handledEventsToo: true);
        slider.AddHandler(PointerCaptureLostEvent, (_, _) => _volPointerInput = false,
            RoutingStrategies.Direct, handledEventsToo: true);
        slider.AddHandler(Thumb.DragCompletedEvent, (_, _) => _volPointerInput = false,
            RoutingStrategies.Bubble, handledEventsToo: true);
        slider.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown)
                _volKeyInput = true;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        slider.AddHandler(KeyUpEvent, (_, _) => _volKeyInput = false,
            RoutingStrategies.Bubble, handledEventsToo: true);
        slider.AddHandler(PointerWheelChangedEvent, (_, _) =>
        {
            _volWheelInput = true;
            Dispatcher.UIThread.Post(() => _volWheelInput = false);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        slider.PropertyChanged += (_, e) =>
        {
            if (e.Property != Slider.ValueProperty) return;
            if ((_volPointerInput || _volKeyInput || _volWheelInput) && _vm.MediaSpeaker is { } device)
                _vm.ScheduleSpeakerVolumeCommit(device);
        };
    }

    /// <summary>当前鼠标位置（物理像素）。跨平台：Windows 走 user32，macOS 走 CoreGraphics。</summary>
    public static PixelPoint CursorPosition()
    {
        // 全限定名：本类里已有一个同名成员 CursorPosition，裸写会解析成方法组
        return MiHomeHub.Services.Windows.CursorPosition.TryGet(out var p) ? p : default;
    }
}
