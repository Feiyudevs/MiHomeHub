// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MiHomeHub.Services;

namespace MiHomeHub.Controls;

/// <summary>进入排序的方式。</summary>
public enum CardDragTrigger
{
    /// <summary>按住约 0.4 秒才起拖：整卡点击另有含义（首页弹控制窗、场景卡进编辑器）。</summary>
    LongPress,

    /// <summary>按下拖过阈值就起拖：点击只有「执行 / 打开」一种含义的小分区用。</summary>
    Drag
}

/// <summary>
/// 排序落点的接收方：页面 VM 实现一次「同一个列表内换位」。
/// <paramref name="zone"/> 是被拖列表所在分区的 Key，<paramref name="source"/> 是它绑定的集合，
/// <paramref name="from"/> / <paramref name="to"/> 是 Move 的下标（换位只在 <paramref name="source"/> 内发生）。
/// </summary>
public interface ICardReorderSink
{
    void CardReorder(object? zone, int from, int to, IList? source);
}

/// <summary>
/// 宫格卡片拖拽排序的唯一实现：首页房间、房间页设备列表、智能页场景 / 自动化、桌面分区共用这一套逻辑与落点 UI。
///
/// 用法（两段都要有）：
/// 1) 页面根容器写 <c>ctl:CardDragSort.Enabled="True"</c>，需要「直接拖」的再加 <c>Trigger="Drag"</c>；
/// 2) 每一面宫格的外层容器写 <c>ctl:CardDragSort.Zone="Key"</c> 标识它自己（Key 由接收方解释）。
///
/// 跟手的卡片是原位那张卡的截图，浮在窗口最上层的 OverlayLayer 里——不会被面板圆角裁掉，
/// 也不会盖住落点线（落点线排在它上面）；原位留一张半透明的占位，松手后占位就地落进新槽位。
///
/// 排序永远只发生在「按下时所在的那一面宫格」里——拖到别的房间 / 别的分段不会把卡片搬过去，
/// 也不会误判落点；想换房间请走左侧导航。落点提示只有一条线：插在目标卡左边还是右边
/// （多列宫格看左右，单列排列看上下）由指针压在哪半张卡决定，松手才真正换位。
/// </summary>
public sealed class CardDragSort
{
    private CardDragSort()
    {
    }

    public static readonly AttachedProperty<bool> EnabledProperty =
        AvaloniaProperty.RegisterAttached<object, Control, bool>("Enabled");

    public static readonly AttachedProperty<CardDragTrigger> TriggerProperty =
        AvaloniaProperty.RegisterAttached<object, Control, CardDragTrigger>(
            "Trigger", CardDragTrigger.LongPress);

    public static readonly AttachedProperty<object?> ZoneProperty =
        AvaloniaProperty.RegisterAttached<object, Control, object?>("Zone");

    /// <summary>已经挂上的引擎；Enabled / Trigger 变了按它重挂，模板重建时按它释放。</summary>
    private static readonly AttachedProperty<CardDragEngine?> EngineProperty =
        AvaloniaProperty.RegisterAttached<object, Control, CardDragEngine?>("Engine");

    public static void SetEnabled(Control value, bool enabled) => value.SetValue(EnabledProperty, enabled);
    public static bool GetEnabled(Control value) => value.GetValue(EnabledProperty);

    public static void SetTrigger(Control value, CardDragTrigger trigger) => value.SetValue(TriggerProperty, trigger);
    public static CardDragTrigger GetTrigger(Control value) => value.GetValue(TriggerProperty);

    public static void SetZone(Control value, object? zone) => value.SetValue(ZoneProperty, zone);
    public static object? GetZone(Control value) => value.GetValue(ZoneProperty);

    static CardDragSort()
    {
        EnabledProperty.Changed.AddClassHandler<Control>(OnSettingsChanged);
        TriggerProperty.Changed.AddClassHandler<Control>(OnSettingsChanged);
    }

    private static void OnSettingsChanged(Control host, AvaloniaPropertyChangedEventArgs e)
    {
        Stop(host);
        host.AttachedToVisualTree -= OnAttached;
        host.DetachedFromVisualTree -= OnDetached;

        if (!GetEnabled(host)) return;

        host.AttachedToVisualTree += OnAttached;
        host.DetachedFromVisualTree += OnDetached;
        if (host.GetVisualRoot() is not null) Start(host);
    }

    private static void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Control host) Start(host);
    }

    private static void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Control host) Stop(host);
    }

    private static void Start(Control host)
    {
        if (host.GetVisualRoot() is null) return;
        if (host.GetValue(EngineProperty) is not null) return;
        host.SetValue(EngineProperty, new CardDragEngine(host, GetTrigger(host)));
    }

    private static void Stop(Control host)
    {
        if (host.GetValue(EngineProperty) is not { } engine) return;
        engine.Detach();
        host.SetValue(EngineProperty, null);
    }
}

/// <summary>
/// 一次拖拽会话的引擎：发现页面里的分区、拎起卡片跟手、算落点线该画在哪张卡的哪一侧、松手提交。
/// 一个页面一个实例（挂在页面根上），分区在按下时才扫一遍，模板重建不需要重新注册。
/// </summary>
internal sealed class CardDragEngine
{
    /// <summary>长按多久进入排序（毫秒）。太短会跟点击抢，太长会让人以为没反应。</summary>
    private const int HoldMillis = 380;

    /// <summary>长按计时中指针挪超过这个距离（DIP）就放弃：那是在拖窗口 / 选区，不是要排序。</summary>
    private const double HoldSlop = 10;

    /// <summary>直接拖模式：按下后移动超过这个距离（DIP）才算拖动，否则仍是一次点击。</summary>
    private const double DragThreshold = 4;

    /// <summary>落点线两端各留的空白（DIP），别顶到卡片圆角。</summary>
    private const double BarInset = 9;

    /// <summary>落点线粗细（DIP）。</summary>
    private const double BarThickness = 3;

    /// <summary>拎起时的放大倍数：跟手的卡片比邻卡大一档，一眼看出「这张在手上」。</summary>
    private const double LiftScale = 1.035;

    /// <summary>拎起动画时长（毫秒）：从原尺寸、半透，到放大、实心。</summary>
    private const double LiftMillis = 130;

    /// <summary>原位占位卡压暗的时长（毫秒）。</summary>
    private const double DimMillis = 110;

    /// <summary>松手后跟手卡片收尾（缩小、淡出）的时长（毫秒）。</summary>
    private const double SettleMillis = 150;

    /// <summary>原位占位卡的不透明度：留住「这张从哪儿拿起来的」的位置感。</summary>
    private const double GhostHoldOpacity = 0.4;

    /// <summary>指针落到两张卡之间的缝里仍算「离得最近的那张」，超出这个距离（DIP）才认为已经出格。</summary>
    private const double OutOfGridDistance = 60;

    /// <summary>拖到可视区上下边缘这么近（DIP）就开始自动滚动，一屋子卡片多的时候才拖得到最后一位。</summary>
    private const double EdgeScrollZone = 46;

    /// <summary>自动滚动每帧走的像素（DIP）。</summary>
    private const double EdgeScrollStep = 15;

    private readonly Control _host;
    private readonly CardDragTrigger _trigger;
    private readonly List<Zone> _zones = new();

    /// <summary>当前这面宫格里可见容器的位置序（行优先）；按下与起拖时重建，用于认不出 DataContext 时兜底。</summary>
    private List<Control>? _ordered;
    private Zone? _orderedZone;

    private bool _pressed;
    private bool _dragging;
    private Zone? _fromZone;
    private int _from = -1;
    private int _to = -1;
    private Point _start;
    private Point _last;
    private IPointer? _pointer;
    private PointerPressedEventArgs? _pressArgs;
    private Window? _top;
    private IDisposable? _holdTimer;
    private DispatcherTimer? _scrollTimer;
    private ScrollViewer? _scroll;
    private Control? _container;
    private ICardReorderSink? _sink;

    // 跟手预览：卡片截图浮在窗口最上层（OverlayLayer），落点线也画在这一层、排在截图之上
    private OverlayLayer? _overlay;
    private Control? _ghost;
    private Rectangle? _bar;
    private Rectangle? _ring;
    private RenderTargetBitmap? _shot;
    private Control? _dimmed;
    private double _dimOpacity = 1;
    private Point _grab;

    // 动画：拎起（放大 + 淡入）、占位卡压暗、跟手缓动、松手收尾，全部压在一个 16ms 的 tick 里
    private readonly DispatcherTimer _anim;
    private double _ghostX;
    private double _ghostY;
    private double _ghostTx;
    private double _ghostTy;
    private bool _lifting;
    private double _liftT;
    private double _dimT = 1;
    private double _dimFrom = 1;
    private double _dimTo = 1;
    private bool _dimRestoring;
    private bool _settling;
    private double _settleT;

    public CardDragEngine(Control host, CardDragTrigger trigger)
    {
        _host = host;
        _trigger = trigger;

        _anim = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _anim.Tick += OnAnimTick;

        host.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel);
        host.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel);
        host.AddHandler(InputElement.PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel);
        host.AddHandler(InputElement.PointerCaptureLostEvent, OnCaptureLost, RoutingStrategies.Tunnel);

        host.AttachedToVisualTree += OnHostAttached;
        HookTopLevel();
    }

    /// <summary>
    /// 跟着窗口的激活状态走：切到别的窗口时按住的键多半已经松了却收不到抬起事件，
    /// 不收拾就会把指针捕获和「正在拖」的状态带回来——「切出去再切回来什么都拖不动」就是这么来的。
    /// </summary>
    private void HookTopLevel()
    {
        var window = TopLevel.GetTopLevel(_host) as Window;
        if (ReferenceEquals(window, _top)) return;

        if (_top is not null) _top.Deactivated -= OnTopDeactivated;
        _top = window;
        if (_top is not null) _top.Deactivated += OnTopDeactivated;
    }

    private void OnHostAttached(object? sender, VisualTreeAttachmentEventArgs e) => HookTopLevel();

    private void OnTopDeactivated(object? sender, EventArgs e)
    {
        Reset();
    }

    public void Detach()
    {
        Reset();
        _host.AttachedToVisualTree -= OnHostAttached;
        if (_top is not null)
        {
            _top.Deactivated -= OnTopDeactivated;
            _top = null;
        }
        _host.RemoveHandler(InputElement.PointerPressedEvent, OnPressed);
        _host.RemoveHandler(InputElement.PointerMovedEvent, OnMoved);
        _host.RemoveHandler(InputElement.PointerReleasedEvent, OnReleased);
        _host.RemoveHandler(InputElement.PointerCaptureLostEvent, OnCaptureLost);
    }

    // ───────── 指针 ─────────

    // 三个入口都兜一层异常：拖拽这条路上任何一步炸了，都不能把会话状态留在半路
    // （残态留下的典型症状就是「拖过一次就再也拖不动」）。
    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        try { Press(e); }
        catch (Exception ex) { Fault("press", ex); }
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        try { Move(e); }
        catch (Exception ex) { Fault("move", ex); }
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        try { Release(e); }
        catch (Exception ex) { Fault("release", ex); }
    }

    private void Fault(string stage, Exception ex)
    {
        RuntimeDiagnostics.Note($"drag {stage} 出错：{ex.GetType().Name} {ex.Message}");
        try { Reset(); }
        catch (Exception) { /* 复位再炸就交给下一轮按下时的 Reset */ }
    }

    private void Press(PointerPressedEventArgs e)
    {
        // 上一次要是被别处打断过（窗口失焦、收尾异常），残态在这次按下时清掉
        if (_dragging || _pressed || _container is not null) Reset();
        CancelHold();

        // 指针要是还挂在宿主上（上一轮没把捕获还回去），这一下之后每次按下都只会发给宿主，
        // 按哪儿都认不出卡片——看起来就是「拖过一次再也拖不动」。这里当场兜住。
        if (ReferenceEquals(e.Source, _host) && ReferenceEquals(e.Pointer.Captured, _host))
        {
            RuntimeDiagnostics.Note("drag: 上一轮的指针捕获没还回去，这里补放");
            e.Pointer.Capture(null);
        }

        if (!e.GetCurrentPoint(_host).Properties.IsLeftButtonPressed) return;

        // 命中按几何位置算，不依赖 e.Source：捕获异常、按在卡片留白上都照样能认出宫格
        var p = e.GetPosition(_host);
        _zones.Clear();
        _zones.AddRange(CollectZones());
        var zone = ZoneAt(_zones, p);
        if (zone is null || (zone.Items is null && zone.Board is null))
        {
            // 按在页面空白、组头或不可拖的分段上是常事，只有确实压在某个分区里才值得记一条
            if (PressedInsideZone(e))
                RuntimeDiagnostics.Note($"drag: 按下处没认出宫格 at={p.X:F0},{p.Y:F0} zones={_zones.Count}");
            return;
        }

        if (!TryHit(zone, p, false, out var index, out _) || index < 0)
        {
            // 按在卡片区里却没认出是哪一张：容器与数据脱了钩才会这样，记一条好定位
            if (InsideGrid(zone, p))
                RuntimeDiagnostics.Note(
                    $"drag miss zone={zone.Key} at={p.X:F0},{p.Y:F0} items={zone.Items.ItemCount}");
            return;
        }

        var container = ContainerAt(zone, index);
        if (container is null)
        {
            RuntimeDiagnostics.Note($"drag: 认到第 {index} 张却拿不到它的容器 zone={zone.Key}");
            return;
        }

        // 整张卡本身就是一个按钮（或被按钮包住）时照拖；只有压在卡内的小按钮（电源、「更多」）上才让给它
        var card = FindCard(container);
        if (e.Source is Visual source && source.FindAncestorOfType<Button>() is { } hitButton)
        {
            var whole = ReferenceEquals(hitButton, card) || ReferenceEquals(hitButton, container);
            var hitArea = hitButton.Bounds.Width * hitButton.Bounds.Height;
            var cardArea = Math.Max(1, container.Bounds.Width * container.Bounds.Height);
            if (!whole && hitArea < cardArea * 0.5)
            {
                RuntimeDiagnostics.Note($"drag: 按在卡内小按钮上（{hitButton.Classes}），这次交给它");
                return;
            }
        }

        _pressed = true;
        _fromZone = zone;
        _from = index;
        _to = index;
        _start = p;
        _last = p;
        _pointer = e.Pointer;
        _pressArgs = e;
        _container = container;
        _sink = null;

        if (_trigger == CardDragTrigger.Drag) return;

        _holdTimer = DispatcherTimer.RunOnce(() =>
        {
            _holdTimer = null;
            if (!_pressed) return;

            // 按住这几百毫秒里可能已经松手（或窗口被切走）：那就不该起拖，
            // 否则会对着一个已经抬起的指针抢捕获，之后整页都收不到正常的按下。
            if (_pressArgs is { } args && !args.GetCurrentPoint(_host).Properties.IsLeftButtonPressed)
            {
                RuntimeDiagnostics.Note("drag: 长按到点时指针已经松开，取消这一次");
                Reset();
                return;
            }

            try { BeginDrag(); }
            catch (Exception ex) { Fault("begin", ex); }
        }, TimeSpan.FromMilliseconds(HoldMillis));
    }

    /// <summary>这次按下是不是落在某个声明了 Zone 的容器里（用于区分「分区没认出来」和「本来就按在分区外」）。</summary>
    private static bool PressedInsideZone(PointerPressedEventArgs e)
    {
        for (Visual? v = e.Source as Visual; v is not null; v = v.GetVisualParent())
            if (v is Control c && c.GetValue(CardDragSort.ZoneProperty) is not null) return true;
        return false;
    }

    private void Move(PointerEventArgs e)
    {
        if (_pressed && !_dragging)
        {
            var p0 = e.GetPosition(_host);
            var threshold = _trigger == CardDragTrigger.Drag ? DragThreshold : HoldSlop;
            if (Math.Abs(p0.X - _start.X) > threshold || Math.Abs(p0.Y - _start.Y) > threshold)
            {
                if (_trigger == CardDragTrigger.Drag) BeginDrag();
                // 长按还没到点就滑走了：这一次是普通按压 / 拖动，不进排序
                else CancelHold();
            }

            if (!_dragging) return;
        }

        if (!_dragging) return;
        if (!e.GetCurrentPoint(_host).Properties.IsLeftButtonPressed)
        {
            Finish(commit: true);
            return;
        }

        _last = e.GetPosition(_host);
        Follow();
        UpdateDrop();
    }

    private void Release(PointerReleasedEventArgs e)
    {
        if (!_dragging)
        {
            CancelHold();
            _pressed = false;
            return;
        }

        // 拎起之后这一下就不再算点击：否则松手会弹控制窗 / 进编辑器
        e.Handled = true;
        Finish(commit: true);
    }

    private void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_dragging) return;
        // 我们自己接管捕获时，卡片按钮会收到一次「捕获丢失」；那不是打断
        if (ReferenceEquals(e.Pointer.Captured, _host)) return;
        // 拖动中捕获被抢（切窗、弹窗）：不提交，跟手的卡片直接消失
        Finish(commit: false);
    }

    // ───────── 拖起来 ─────────

    private void BeginDrag()
    {
        CancelHold();
        _pressed = false;

        var zone = _fromZone;
        if (_container is not { } container || zone is null) { Reset(); return; }

        // 按住这几百毫秒里列表可能刚被整组重建过：容器换人了就按「同一张卡」在新容器里找回自己，
        // 找不回来才放弃——否则一次后台刷新就会让下一次长按彻底失灵。
        if (IndexOf(zone, container) < 0)
        {
            _zones.Clear();
            _zones.AddRange(CollectZones());
            var rebuilt = _zones.FirstOrDefault(z => Equals(z.Key, zone.Key));
            if (rebuilt is null || ContainerFor(rebuilt, container.DataContext) is not { } again)
            {
                Reset();
                return;
            }

            zone = rebuilt;
            container = again;
            _fromZone = zone;
            _container = container;
            _from = IndexOf(zone, container);
            if (_from < 0) { Reset(); return; }
        }

        _dragging = true;
        HideBar();
        CloseTip(container);
        StartGhost(container);
        Follow();

        try { _pointer?.Capture(_host); }
        catch (Exception) { /* 捕获失败也能拖：宿主是页面根，指针还在页面里就收得到事件 */ }

        _scroll = _host.GetVisualAncestors().OfType<ScrollViewer>().FirstOrDefault();
        if (_scroll is not null)
        {
            _scrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _scrollTimer.Tick += OnScrollTick;
            _scrollTimer.Start();
        }
    }

    /// <summary>
    /// 把卡片截一张图浮到窗口最上层：截在图里就跟面板的裁剪、宫格的层级彻底无关了，
    /// 拖到面板边缘、侧栏上方也完整看得见；原位那张卡压暗成占位。
    /// </summary>
    private void StartGhost(Control container)
    {
        _overlay = OverlayLayer.GetOverlayLayer(_host);
        var size = container.Bounds.Size;
        if (_overlay is null)
        {
            // 没有浮层就没有跟手卡片和落点线；排序本身照常，记一条便于定位是哪个页面
            RuntimeDiagnostics.Note("drag: 这个页面没有浮层，只排序不跟手");
            return;
        }

        if (size.Width < 1 || size.Height < 1) return;

        _dimmed = container;
        _dimOpacity = container.Opacity;
        _dimFrom = container.Opacity;
        _dimTo = _dimOpacity * GhostHoldOpacity;
        _dimT = 0;
        _dimRestoring = false;

        if (Shot(container, size) is { } shot)
        {
            _shot = shot;
            _ghost = new Image
            {
                Source = shot,
                Stretch = Stretch.Fill,
                Width = size.Width,
                Height = size.Height,
                IsHitTestVisible = false,
                RenderTransformOrigin = RelativePoint.Center,
                RenderTransform = new ScaleTransform(1, 1),
                Opacity = 0.55,
                ZIndex = 5
            };
        }
        else
        {
            // 截不下图（极少见）：退成一块同尺寸的薄底，至少跟手看得见
            _ghost = new Border
            {
                Width = size.Width,
                Height = size.Height,
                CornerRadius = new CornerRadius(18),
                Background = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x59, 0x8B, 0x7C, 0xFF)),
                BorderThickness = new Thickness(1),
                IsHitTestVisible = false,
                RenderTransformOrigin = RelativePoint.Center,
                RenderTransform = new ScaleTransform(1, 1),
                Opacity = 0.55,
                ZIndex = 5
            };
        }

        _overlay.Children.Add(_ghost);

        // 落点线排在截图之上：卡片压在目标位上时线也照样看得见
        _bar = new Rectangle { IsHitTestVisible = false, ZIndex = 6 };
        _bar.Classes.Add("CardDropBar");
        _overlay.Children.Add(_bar);

        // 原位那张占位卡套一圈虚线：拖拽源始终有个记号，和跟手的卡片分得开
        _ring = new Rectangle { IsHitTestVisible = false, ZIndex = 4, Opacity = 0 };
        _ring.Classes.Add("CardDragRing");
        _ring.Transitions = new Transitions
        {
            new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(160) }
        };
        _overlay.Children.Add(_ring);

        // 抓取点：指针压在卡片里的哪个位置（换到浮层坐标，滚页面时也不脱节）
        _grab = new Point(size.Width / 2, size.Height / 2);
        if (_host.TranslatePoint(_last, _overlay) is { } pointer &&
            container.TranslatePoint(default, _overlay) is { } at)
            _grab = pointer - at;

        // 跟手卡片先落在指针下（不能从 0,0 飞过来），之后交给缓动
        _ghostX = _ghostTx = (_host.TranslatePoint(_last, _overlay) ?? default).X - _grab.X;
        _ghostY = _ghostTy = (_host.TranslatePoint(_last, _overlay) ?? default).Y - _grab.Y;
        Canvas.SetLeft(_ghost, _ghostX);
        Canvas.SetTop(_ghost, _ghostY);

        UpdateRing();
        _ring.Opacity = 1;

        // 拎起：从原尺寸、半透淡入到放大、实心
        _liftT = 0;
        _lifting = true;
        _anim.Start();
    }

    /// <summary>缓动：三次方收尾，起步快、落点稳。</summary>
    private static double Ease(double t) => 1 - Math.Pow(1 - Math.Clamp(t, 0, 1), 3);

    /// <summary>一个 16ms 的 tick 处理四件事：拎起放大、占位卡压暗、跟手缓动、松手收尾。</summary>
    private void OnAnimTick(object? sender, EventArgs e)
    {
        const double step = 16;

        if (_lifting)
        {
            _liftT = Math.Min(1, _liftT + step / LiftMillis);
            var k = Ease(_liftT);

            if (_ghost?.RenderTransform is ScaleTransform scale)
            {
                var s = 1 + (LiftScale - 1) * k;
                scale.ScaleX = s;
                scale.ScaleY = s;
            }
            if (_ghost is not null) _ghost.Opacity = 0.55 + 0.45 * k;
            if (_liftT >= 1) _lifting = false;
        }

        if (_dimmed is not null && _dimT < 1)
        {
            _dimT = Math.Min(1, _dimT + step / DimMillis);
            _dimmed.Opacity = _dimFrom + (_dimTo - _dimFrom) * Ease(_dimT);

            // 压暗阶段到位后占位卡要留到拖拽结束（虚线框还得跟着它），只有「淡回原样」这一步做完才放开
            if (_dimT >= 1 && _dimRestoring)
            {
                _dimmed = null;
                _dimOpacity = 1;
                _dimRestoring = false;
            }
        }

        // 跟手：往指针给的目标位置追，指针抖一下也不会让卡片跳
        if (_dragging && !_settling && _ghost is not null)
        {
            _ghostX += (_ghostTx - _ghostX) * 0.55;
            _ghostY += (_ghostTy - _ghostY) * 0.55;
            if (Math.Abs(_ghostTx - _ghostX) < 0.25) _ghostX = _ghostTx;
            if (Math.Abs(_ghostTy - _ghostY) < 0.25) _ghostY = _ghostTy;
            Canvas.SetLeft(_ghost, _ghostX);
            Canvas.SetTop(_ghost, _ghostY);
        }

        // 松手：跟手卡片缩回原尺寸并淡出，宫格同时把其它卡滑到新位置
        if (_settling && _ghost is not null)
        {
            _settleT = Math.Min(1, _settleT + step / SettleMillis);
            var k = Ease(_settleT);
            _ghost.Opacity = 1 - k;
            if (_ghost.RenderTransform is ScaleTransform settling)
            {
                var s = LiftScale - (LiftScale - 1) * k;
                settling.ScaleX = s;
                settling.ScaleY = s;
            }
            if (_settleT >= 1)
            {
                _settling = false;
                RemoveGhost();
            }
        }

        if (!_dragging && !_settling && !_lifting && _dimT >= 1) _anim.Stop();
    }

    /// <summary>截一张卡片当前的样子；截不下来就退化成只有落点线，排序照常。</summary>
    private RenderTargetBitmap? Shot(Control container, Size size)
    {
        var scale = TopLevel.GetTopLevel(_host)?.RenderScaling ?? 1;
        if (scale <= 0) scale = 1;

        try
        {
            var shot = new RenderTargetBitmap(
                new PixelSize(Math.Max(1, (int)Math.Ceiling(size.Width * scale)),
                              Math.Max(1, (int)Math.Ceiling(size.Height * scale))),
                new Vector(96 * scale, 96 * scale));
            shot.Render(container);
            return shot;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>跟手：只更新目标位置，实际位移由 16ms 的 tick 缓动追上去。</summary>
    private void Follow()
    {
        if (_ghost is null || _overlay is null) return;
        if (_host.TranslatePoint(_last, _overlay) is not { } pointer) return;
        _ghostTx = pointer.X - _grab.X;
        _ghostTy = pointer.Y - _grab.Y;

        // 自动滚动、换行重排都会让原位那张占位卡挪窝，虚线框跟着它走
        UpdateRing();
    }

    /// <summary>原位占位卡上的虚线框：位置与大小都跟着那张卡自己走。</summary>
    private void UpdateRing()
    {
        if (_ring is not { } ring || _overlay is not { } overlay || _dimmed is not { } source)
        {
            if (_ring is not null) _ring.IsVisible = false;
            return;
        }

        var size = source.Bounds.Size;
        if (size.Width < 1 || size.Height < 1 ||
            source.TranslatePoint(default, overlay) is not { } pos)
        {
            ring.IsVisible = false;
            return;
        }

        ring.Width = size.Width;
        ring.Height = size.Height;
        Canvas.SetLeft(ring, pos.X);
        Canvas.SetTop(ring, pos.Y);
        ring.IsVisible = true;
    }

    /// <summary>拖到可视区上下边缘时自动滚动：一屋子卡片多到要滚几屏时也拖得到最后一位。</summary>
    private void OnScrollTick(object? sender, EventArgs e)
    {
        if (!_dragging || _scroll is not { } scroll) return;

        // 指针位置要换到滚动容器自己的坐标里比：宿主是内容本身，它的高度随房间数变化
        if (_host.TranslatePoint(_last, scroll) is not { } p) return;

        double dir = 0;
        if (p.Y < EdgeScrollZone) dir = -1;
        else if (scroll.Viewport.Height > 0 && p.Y > scroll.Viewport.Height - EdgeScrollZone) dir = 1;
        if (dir == 0) return;

        var max = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
        var next = Math.Clamp(scroll.Offset.Y + dir * EdgeScrollStep, 0, max);
        var shift = next - scroll.Offset.Y;
        if (Math.Abs(shift) < 0.01) return;

        scroll.Offset = new Vector(scroll.Offset.X, next);

        // 内容滚上去了，指针在同一处对应的内容坐标也跟着变；起拖点一起挪，落点才不会漂
        _last = new Point(_last.X, _last.Y + shift);
        _start = new Point(_start.X, _start.Y + shift);
        Follow();
        UpdateDrop();
    }

    // ───────── 落点 ─────────

    /// <summary>
    /// 落点只在这面宫格里算：按指针最近的那张卡，再看指针压在卡中线的哪一侧决定插在它左边还是右边
    /// （单列排列的宫格换成上下判断）。拖到别的房间 / 分段一律不算——卡片不会跨列表搬。
    /// </summary>
    private void UpdateDrop()
    {
        _sink ??= ResolveSink();

        if (_fromZone is not { } zone || (zone.Items is null && zone.Board is null) ||
            !TryHit(zone, _last, true, out var index, out var rect))
        {
            _to = -1;
            HideBar();
            return;
        }

        // 指针停在哪张卡上就把那张卡的提示关掉，拖拽时才不会冒出「点击卡片编辑」的小气泡
        CloseTip(ContainerAt(zone, index));

        var before = MultiColumn(zone)
            ? _last.X < rect.Center.X
            : _last.Y < rect.Center.Y;

        var insert = before ? index : index + 1;
        _to = Math.Clamp(insert > _from ? insert - 1 : insert, 0, Math.Max(0, Count(zone) - 1));

        // 落点就是原位也照画：不然在这个位置悬停时屏幕上什么都没有，看不出会插在哪
        ShowBar(zone, index, before);
    }

    /// <summary>落点线：贴在目标卡将要让位的那条边上，多列画竖线、单列画横线。</summary>
    private void ShowBar(Zone zone, int index, bool before)
    {
        if (_bar is not { } bar || _overlay is not { } overlay) return;

        if (ContainerAt(zone, index) is not { } container ||
            container.TranslatePoint(default, overlay) is not { } pos)
        {
            HideBar();
            return;
        }

        var r = new Rect(pos, container.Bounds.Size);
        var size = overlay.Bounds.Size;
        double x, y;

        if (MultiColumn(zone))
        {
            bar.Classes.Remove("h");
            if (!bar.Classes.Contains("v")) bar.Classes.Add("v");
            bar.Width = BarThickness;
            bar.Height = Math.Max(14, r.Height - BarInset * 2);

            x = (before ? r.X : r.Right) - BarThickness / 2;
            if (size.Width > BarThickness) x = Math.Clamp(x, 1, size.Width - BarThickness - 1);
            y = r.Y + BarInset;
        }
        else
        {
            bar.Classes.Remove("v");
            if (!bar.Classes.Contains("h")) bar.Classes.Add("h");
            bar.Width = Math.Max(14, r.Width - BarInset * 2);
            bar.Height = BarThickness;

            y = (before ? r.Y : r.Bottom) - BarThickness / 2;
            if (size.Height > BarThickness) y = Math.Clamp(y, 1, size.Height - BarThickness - 1);
            x = r.X + BarInset;
        }

        // 第一次出现直接摆到位，之后的移动与显隐都交给过渡：线是滑过去的，不是「跳」过去的
        if (bar.Transitions is null)
        {
            Canvas.SetLeft(bar, x);
            Canvas.SetTop(bar, y);
            bar.Opacity = 0;
            bar.Transitions = new Transitions
            {
                new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(90) },
                new DoubleTransition
                {
                    Property = Canvas.LeftProperty,
                    Duration = TimeSpan.FromMilliseconds(110),
                    Easing = new CubicEaseOut()
                },
                new DoubleTransition
                {
                    Property = Canvas.TopProperty,
                    Duration = TimeSpan.FromMilliseconds(110),
                    Easing = new CubicEaseOut()
                }
            };
        }
        else
        {
            Canvas.SetLeft(bar, x);
            Canvas.SetTop(bar, y);
        }

        bar.IsVisible = true;
        bar.Opacity = 1;
    }

    private void HideBar()
    {
        if (_bar is null) return;
        // 淡出而不是直接消失：落点换来换去时时线不会闪
        _bar.Opacity = 0;
    }

    /// <summary>关掉这张卡上已经弹出的悬停提示（拖拽期间不该有气泡挡着）。</summary>
    private static void CloseTip(Control? card)
    {
        if (card is null) return;

        if (ToolTip.GetIsOpen(card)) ToolTip.SetIsOpen(card, false);
        foreach (var control in card.GetVisualDescendants().OfType<Control>())
            if (ToolTip.GetIsOpen(control))
                ToolTip.SetIsOpen(control, false);
    }

    // ───────── 松手 ─────────

    private void Finish(bool commit)
    {
        var zone = _fromZone;
        var from = _from;
        var to = _to;
        var source = zone?.Items?.ItemsSource as IList;

        try
        {
            ReleasePointer();
            HideBar();

            if (commit && zone is not null && (source is not null || zone.Board is not null) &&
                from >= 0 && to >= 0 && to != from)
                _sink?.CardReorder(zone.Key, from, to, source);
        }
        catch (Exception ex)
        {
            // 落点写回失败也不能把拖拽状态留在半路：下一轮要能照常拖
            RuntimeDiagnostics.Note($"drag drop 失败：{ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            EndSession();
        }
    }

    /// <summary>收尾：撤掉落点线与虚线框、占位卡淡回不透明、跟手卡片缩小淡出，会话状态立刻清零。</summary>
    private void EndSession()
    {
        if (_bar is not null) _overlay?.Children.Remove(_bar);
        _bar = null;

        if (_ring is not null) _overlay?.Children.Remove(_ring);
        _ring = null;

        // 占位卡淡回原样（不是一下跳回），跟手卡片缩回原尺寸并淡出——宫格同时把其它卡滑到新位置
        if (_dimmed is not null)
        {
            _dimFrom = _dimmed.Opacity;
            _dimTo = _dimOpacity;
            _dimT = 0;
            _dimRestoring = true;
            _anim.Start();
        }

        if (_ghost is not null)
        {
            _settling = true;
            _settleT = 0;
            _anim.Start();
        }
        else
        {
            _overlay = null;
        }

        ClearSession();
    }

    /// <summary>撤掉跟手卡片与截图；浮层引用等到没有残留元素再放开。</summary>
    private void RemoveGhost()
    {
        if (_ghost is not null) _overlay?.Children.Remove(_ghost);
        _ghost = null;

        _shot?.Dispose();
        _shot = null;

        if (_bar is null && _ring is null) _overlay = null;
    }

    // ───────── 状态 ─────────

    private void CancelHold()
    {
        _pressed = false;
        _pressArgs = null;
        _holdTimer?.Dispose();
        _holdTimer = null;
    }

    /// <summary>把指针捕获还回去；先落 _dragging，捕获丢失的同步回调就不会被当成打断。</summary>
    private void ReleasePointer()
    {
        var pointer = _pointer;
        _pointer = null;
        _dragging = false;

        // 还捕获失败时指针仍挂在宿主上：下一次按下会认出来并补放（见 Press）
        try { pointer?.Capture(null); }
        catch (Exception ex) { RuntimeDiagnostics.Note($"drag 释放捕获失败：{ex.GetType().Name}"); }

        _scrollTimer?.Stop();
        _scrollTimer = null;
        _scroll = null;
    }

    private void ClearSession()
    {
        _pressed = false;
        _dragging = false;
        _fromZone = null;
        _from = -1;
        _to = -1;
        _container = null;
        _ordered = null;
        _orderedZone = null;
    }

    /// <summary>彻底复位（切窗口、出错、重新按下）：动画、浮层、指针捕获一起清掉，不留过渡残影。</summary>
    private void Reset()
    {
        CancelHold();
        ReleasePointer();

        _anim.Stop();
        _lifting = false;
        _settling = false;
        _liftT = 0;
        _settleT = 0;

        if (_ghost is not null) RemoveGhost();
        else
        {
            _shot?.Dispose();
            _shot = null;
        }

        if (_bar is not null) _overlay?.Children.Remove(_bar);
        _bar = null;

        if (_ring is not null) _overlay?.Children.Remove(_ring);
        _ring = null;

        if (_dimmed is not null) _dimmed.Opacity = _dimOpacity;
        _dimmed = null;
        _dimOpacity = 1;
        _dimT = 1;
        _dimRestoring = false;

        _overlay = null;
        ClearSession();
    }

    // ───────── 分区发现 ─────────

    private IEnumerable<Zone> CollectZones()
    {
        foreach (var control in _host.GetVisualDescendants().OfType<Control>())
        {
            if (control.GetValue(CardDragSort.ZoneProperty) is not { } key) continue;

            // 数据看板的卡片直接铺在面板里（不是 ItemsControl）：按面板自己的排序取可见卡片
            if (control is TrendCardPanel board)
            {
                if (!board.IsEffectivelyVisible || board.OrderedVisibleChildren().Count < 2) continue;
                yield return new Zone { Root = control, Key = key, Board = board };
                continue;
            }

            var items = control.GetVisualDescendants().OfType<ItemsControl>()
                .FirstOrDefault(x => x.IsEffectivelyVisible && x.ItemCount > 0);
            if (items is null) continue;

            yield return new Zone { Root = control, Key = key, Items = items };
        }
    }

    /// <summary>这个点落在哪一面宫格里：按几何范围找最里面那一面（不依赖事件源，捕获异常时也认得出来）。</summary>
    private Zone? ZoneAt(List<Zone> zones, Point p)
    {
        Zone? best = null;
        var bestArea = double.MaxValue;

        foreach (var zone in zones)
        {
            if (zone.Root.TranslatePoint(default, _host) is not { } pos) continue;
            var r = new Rect(pos, zone.Root.Bounds.Size);
            if (!r.Contains(p)) continue;

            var area = r.Width * r.Height;
            if (area >= bestArea) continue;
            bestArea = area;
            best = zone;
        }

        return best;
    }

    private static Panel? Grid(Zone zone)
    {
        if (zone.Board is not null) return zone.Board;
        return zone.Items?.GetVisualDescendants().OfType<Panel>()
            .FirstOrDefault(p => p is AdaptiveGridPanel or VirtualizingAdaptiveGridPanel);
    }

    private static bool MultiColumn(Zone zone)
    {
        var grid = Grid(zone);
        if (grid is null) return false;

        double? top = null;
        foreach (var child in grid.Children.OfType<Control>())
        {
            if (!child.IsEffectivelyVisible) continue;
            if (child.TranslatePoint(default, grid) is not { } pos) continue;
            if (top is null) { top = pos.Y; continue; }
            if (Math.Abs(pos.Y - top.Value) < 0.5) return true;
        }
        return false;
    }

    private static int Count(Zone zone)
    {
        if (zone.Board is not null) return zone.Board.OrderedVisibleChildren().Count;
        if (zone.Items is null) return 0;
        if (zone.Items.ItemsSource is ICollection collection) return collection.Count;
        return zone.Items.ItemCount;
    }

    /// <summary>
    /// 容器在数据集合里的下标：先按 <c>DataContext</c> 认；认不出来（虚拟化回收过的容器会被清成 null）时
    /// 按它在宫格里的可见位置推算——同一批可见卡是连续的一段，用还认得出的邻居反推这段的起点。
    /// </summary>
    private int IndexOf(Zone zone, Control container)
    {
        if (zone.Board is not null)
        {
            var boardChildren = zone.Board.OrderedVisibleChildren();
            for (var i = 0; i < boardChildren.Count; i++)
                if (ReferenceEquals(boardChildren[i], container)) return i;
            return -1;
        }
        if (zone.Items is not { } items) return -1;

        if (container.DataContext is { } data)
        {
            if (items.ItemsSource is IList list)
            {
                var at = list.IndexOf(data);
                if (at >= 0) return at;
            }

            for (var i = 0; i < items.ItemCount; i++)
                if (ReferenceEquals(items.Items[i], data))
                    return i;
        }

        var ordered = Ordered(zone);
        var pos = ordered.IndexOf(container);
        if (pos < 0) return -1;

        // 这一段可见容器的绝对起点：拿同批里 DataContext 还在的卡，用它的绝对下标减去它的位次
        for (var k = 0; k < ordered.Count; k++)
        {
            if (ordered[k].DataContext is not { } neighbour) continue;

            var absolute = -1;
            if (items.ItemsSource is IList items2 && items2.IndexOf(neighbour) is var hit && hit >= 0)
                absolute = hit;
            else
                for (var i = 0; i < items.ItemCount; i++)
                    if (ReferenceEquals(items.Items[i], neighbour)) { absolute = i; break; }

            if (absolute < 0) continue;
            var baseIndex = absolute - k;
            if (baseIndex < 0) continue;
            return baseIndex + pos;
        }

        return -1;
    }

    /// <summary>这面宫格里可见的容器，按宫格里的位置排（行优先）；一段会话里缓存，按下与起拖时重建。</summary>
    private List<Control> Ordered(Zone zone)
    {
        if (ReferenceEquals(_orderedZone, zone) && _ordered is not null) return _ordered;

        var list = new List<Control>();
        if (zone.Board is not null)
        {
            list.AddRange(zone.Board.OrderedVisibleChildren());
        }
        else if (Grid(zone) is { } grid)
        {
            foreach (var child in grid.Children.OfType<Control>())
                if (child.IsEffectivelyVisible) list.Add(child);

            list.Sort((a, b) =>
            {
                var pa = a.TranslatePoint(default, grid) ?? default;
                var pb = b.TranslatePoint(default, grid) ?? default;
                var byRow = pa.Y.CompareTo(pb.Y);
                return byRow != 0 ? byRow : pa.X.CompareTo(pb.X);
            });
        }

        _orderedZone = zone;
        _ordered = list;
        return list;
    }

    private Control? ContainerAt(Zone zone, int index)
    {
        if (index < 0 || Grid(zone) is not { } grid) return null;
        if (zone.Board is not null)
        {
            var ordered = zone.Board.OrderedVisibleChildren();
            return index < ordered.Count ? ordered[index] : null;
        }
        foreach (var child in grid.Children.OfType<Control>())
        {
            if (!child.IsEffectivelyVisible) continue;
            if (IndexOf(zone, child) == index) return child;
        }
        return null;
    }

    /// <summary>同一份数据现在挂在哪个容器上：列表被整组重建后按 DataContext 找回来。</summary>
    private static Control? ContainerFor(Zone zone, object? data)
    {
        if (data is null) return null;
        // 数据看板的卡片容器共用同一个 DataContext（主 VM），只能按容器引用认，认不出就让本次拖拽放弃
        if (zone.Board is not null)
            return data is Control direct && zone.Board.Children.Contains(direct) ? direct : null;
        if (Grid(zone) is not { } grid) return null;
        foreach (var child in grid.Children.OfType<Control>())
            if (ReferenceEquals(child.DataContext, data))
                return child;
        return null;
    }

    /// <summary>指针落在哪一格里：命中矩形优先；拖动中指针会短暂滑出宫格，这时按最近的一张算。</summary>
    private bool TryHit(Zone zone, Point p, bool loose, out int index, out Rect rect)
    {
        index = -1;
        rect = default;
        if (Grid(zone) is not { } grid) return false;

        var nearest = double.MaxValue;
        foreach (var child in grid.Children.OfType<Control>())
        {
            if (!child.IsEffectivelyVisible) continue;
            if (child.TranslatePoint(default, _host) is not { } pos) continue;

            var indexOfChild = IndexOf(zone, child);
            if (indexOfChild < 0) continue;

            var r = new Rect(pos, child.Bounds.Size);
            if (r.Contains(p))
            {
                index = indexOfChild;
                rect = r;
                return true;
            }

            if (!loose) continue;

            var d = DistanceToRect(r, p);
            if (d < nearest)
            {
                nearest = d;
                index = indexOfChild;
                rect = r;
            }
        }

        return loose && index >= 0 && nearest < OutOfGridDistance * OutOfGridDistance;
    }

    /// <summary>这个点是不是落在这一面宫格的卡片区域里（用来区分「按在空档」和「卡片认不出来」）。</summary>
    private bool InsideGrid(Zone zone, Point p)
    {
        if (Grid(zone) is not { } grid) return false;
        if (grid.TranslatePoint(default, _host) is not { } pos) return false;
        return new Rect(pos, grid.Bounds.Size).Contains(p);
    }

    private static double DistanceToRect(Rect r, Point p)
    {
        var dx = Math.Max(Math.Max(r.X - p.X, 0), p.X - r.Right);
        var dy = Math.Max(Math.Max(r.Y - p.Y, 0), p.Y - r.Bottom);
        return dx * dx + dy * dy;
    }

    /// <summary>容器里的那张卡：优先认 DevCard 按钮，退而求其次认容器本身。</summary>
    private static Control FindCard(Control container) =>
        container.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.Classes.Contains("DevCard")) ?? container;

    /// <summary>落点接收方就是页面 DataContext（首页 / 智能页是主 VM，桌面分区是分区 VM）。</summary>
    private ICardReorderSink? ResolveSink()
    {
        for (Visual? v = _host; v is not null; v = v.GetVisualParent())
            if (v is Control { DataContext: ICardReorderSink sink })
                return sink;
        return null;
    }

    private sealed class Zone
    {
        public required Control Root { get; init; }
        public object? Key { get; init; }
        public ItemsControl? Items { get; init; }
        /// <summary>卡片直接铺在自适应面板里的分区（首页数据看板）：下标由面板按 Order 排出的可见卡片序列给出。</summary>
        public TrendCardPanel? Board { get; init; }
    }
}
