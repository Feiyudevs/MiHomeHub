// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MiHomeHub.Services;
using MiHomeHub.Services.Windows;
using MiHomeHub.Views;

namespace MiHomeHub.Controls;

/// <summary>
/// 弹窗基类：遮罩 + 居中圆角卡片（浅描边 + 投影）+ 标题栏 + 可滚动正文。
/// 调用方只提供正文内容和 Title/Subtitle，显隐挂 IsOpen，关闭挂 CloseCommand。
/// </summary>
public class DialogPopup : ContentControl
{
    /// <summary>遮罩在模板里的类名，点它即请求关闭。</summary>
    public const string MaskClass = "Mask";

    public static readonly StyledProperty<bool> IsOpenProperty =
        AvaloniaProperty.Register<DialogPopup, bool>(nameof(IsOpen));

    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<DialogPopup, string?>(nameof(Title));

    public static readonly StyledProperty<string?> SubtitleProperty =
        AvaloniaProperty.Register<DialogPopup, string?>(nameof(Subtitle));

    public static readonly StyledProperty<double> CardWidthProperty =
        AvaloniaProperty.Register<DialogPopup, double>(nameof(CardWidth), 760);

    /// <summary>
    /// 卡片宽度按宿主宽度的比例走（0 = 关，保持 CardWidth 固定值）。
    /// 主窗口放大后固定宽度会显得很小，设成 0.4~0.5 就能跟着窗口一起长；
    /// 下限仍是 CardWidth，上限是它的 1.5 倍，免得大屏上被拉成一整条。
    /// </summary>
    public static readonly StyledProperty<double> CardWidthRatioProperty =
        AvaloniaProperty.Register<DialogPopup, double>(nameof(CardWidthRatio), 0d);

    /// <summary>模板里真正生效的卡片宽度：由 <see cref="CardWidth"/> 与 <see cref="CardWidthRatio"/> 算出来。</summary>
    public static readonly StyledProperty<double> CardWidthAppliedProperty =
        AvaloniaProperty.Register<DialogPopup, double>(nameof(CardWidthApplied), 0d);

    /// <summary>卡片固定高度（双击 0/NaN 则按内容自适应，受 CardMaxHeight 限制）。设置页用固定值避免切 Tab 时尺寸跳动。</summary>
    public static readonly StyledProperty<double> CardHeightProperty =
        AvaloniaProperty.Register<DialogPopup, double>(nameof(CardHeight), double.NaN);

    public static readonly StyledProperty<double> CardMaxHeightProperty =
        AvaloniaProperty.Register<DialogPopup, double>(nameof(CardMaxHeight), 640);

    /// <summary>
    /// 卡片直接撑满宿主客户区：整窗就是这张卡片的独立窗口用，
    /// 不再居中留白、不再限高，窗口缩放 / 最大化时卡片跟着铺满。
    /// </summary>
    public static readonly StyledProperty<bool> CardStretchProperty =
        AvaloniaProperty.Register<DialogPopup, bool>(nameof(CardStretch));

    /// <summary>
    /// 遮罩圆角。铺满宿主整块客户区的独立弹窗窗体（触发条件 / 添加动作 / 定时 / 分区选择…）宿主是自绘圆角卡片时，
    /// 遮罩要跟着卡片圆角收边，否则方角会压到卡片外面。嵌在主窗口里的弹窗不用设：外层圆角裁切已经接管。
    /// </summary>
    public static readonly StyledProperty<CornerRadius> MaskCornerRadiusProperty =
        AvaloniaProperty.Register<DialogPopup, CornerRadius>(nameof(MaskCornerRadius));

    /// <summary>
    /// 正文外边距（左,上,右,下）。默认 28,18,6,26。
    /// 左/上/右是视口留白（不跟着滚）；下边距挂在滚动内容末尾，属于可滚动的内容，
    /// 滚到底才露出，给最后一张卡留呼吸，而不是把可视区截短一行。
    /// </summary>
    public static readonly StyledProperty<Thickness> ContentMarginProperty =
        AvaloniaProperty.Register<DialogPopup, Thickness>(nameof(ContentMargin), new Thickness(28, 18, 6, 26));

    public static readonly StyledProperty<ICommand?> CloseCommandProperty =
        AvaloniaProperty.Register<DialogPopup, ICommand?>(nameof(CloseCommand));

    /// <summary>标题栏右上角、关闭钮左边的动作区（放一两个动作钮）。整块靠右排，为空时不影响关闭钮的位置。</summary>
    public static readonly StyledProperty<object?> HeaderActionsProperty =
        AvaloniaProperty.Register<DialogPopup, object?>(nameof(HeaderActions));

    /// <summary>紧跟在标题右侧的控件（切换模型这类下拉）：贴着标题排，不和右上角动作钮抢位置。</summary>
    public static readonly StyledProperty<object?> HeaderLeadProperty =
        AvaloniaProperty.Register<DialogPopup, object?>(nameof(HeaderLead));

    /// <summary>
    /// 标题文字右侧的附加内容（设置页的顶部分栏页签）：和标题同一行、垂直居中，
    /// 不跟正文滚；为空时整块不占位，不影响其他弹窗。
    /// </summary>
    public static readonly StyledProperty<object?> TitleAccessoryProperty =
        AvaloniaProperty.Register<DialogPopup, object?>(nameof(TitleAccessory));

    /// <summary>
    /// 标题与正文之间的常驻条（房间页签这类筛选）：不跟着正文滚，滚到哪都在。
    /// 为空时整行高度为 0，不影响其他弹窗。
    /// </summary>
    public static readonly StyledProperty<object?> SubHeaderProperty =
        AvaloniaProperty.Register<DialogPopup, object?>(nameof(SubHeader));

    /// <summary>
    /// 正文滚动区之外的底部常驻区（保存 / 取消这类操作钮）。
    /// 正文再长也只在中间滚动，底部操作始终可见；为空时整行不占位。
    /// </summary>
    public static readonly StyledProperty<object?> FooterProperty =
        AvaloniaProperty.Register<DialogPopup, object?>(nameof(Footer));

    /// <summary>
    /// 盖在标题栏下方、铺满正文与底栏的整页浮层（对话记录这类二级页面）。
    /// 不跟正文滚动，自己管自己的滚动；为空时不占位，也不挡下面的内容。
    /// </summary>
    public static readonly StyledProperty<object?> OverlayProperty =
        AvaloniaProperty.Register<DialogPopup, object?>(nameof(Overlay));

    /// <summary>
    /// 浮层是否展开。收起时整层连命中也一起撤掉，不会挡住下面的输入区；
    /// 默认收起，只有真放了浮层的弹窗才需要打开。
    /// </summary>
    public static readonly StyledProperty<bool> IsOverlayOpenProperty =
        AvaloniaProperty.Register<DialogPopup, bool>(nameof(IsOverlayOpen));

    /// <summary>
    /// 标题栏按住可拖动，默认开启，不用每个弹窗再单独写一次。
    /// 独立弹窗窗体（整窗就是这张卡片，以及毛玻璃下浮出的玻璃小窗）拖的是窗口；
    /// 留在主窗口里的弹窗固定居中、不响应拖动。铺满父窗口、尺寸跟着宿主对齐的遮罩型窗体
    /// （触发条件 / 添加动作这类）仍要显式关掉，拖了会和遮罩错位。
    /// </summary>
    public static readonly StyledProperty<bool> CanDragProperty =
        AvaloniaProperty.Register<DialogPopup, bool>(nameof(CanDrag), true);

    /// <summary>
    /// 毛玻璃主题下是否允许按标题栏把弹窗浮成独立玻璃小窗，默认开启。
    /// 设备清单弹窗（全屋灯光 / 窗帘等）要从弹窗里点开主窗口的设备详情抽屉：
    /// 浮成独立小窗后会以模态盖在主窗之上，抽屉既被遮住又点不动，这类清单必须留在主窗内。
    /// </summary>
    public static readonly StyledProperty<bool> CanFloatProperty =
        AvaloniaProperty.Register<DialogPopup, bool>(nameof(CanFloat), true);

    public bool IsOpen
    {
        get => GetValue(IsOpenProperty);
        set => SetValue(IsOpenProperty, value);
    }

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string? Subtitle
    {
        get => GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    public double CardWidth
    {
        get => GetValue(CardWidthProperty);
        set => SetValue(CardWidthProperty, value);
    }

    public double CardWidthRatio
    {
        get => GetValue(CardWidthRatioProperty);
        set => SetValue(CardWidthRatioProperty, value);
    }

    public double CardWidthApplied
    {
        get => GetValue(CardWidthAppliedProperty);
        set => SetValue(CardWidthAppliedProperty, value);
    }

    public double CardHeight
    {
        get => GetValue(CardHeightProperty);
        set => SetValue(CardHeightProperty, value);
    }

    public double CardMaxHeight
    {
        get => GetValue(CardMaxHeightProperty);
        set => SetValue(CardMaxHeightProperty, value);
    }

    public bool CardStretch
    {
        get => GetValue(CardStretchProperty);
        set => SetValue(CardStretchProperty, value);
    }

    public Thickness ContentMargin
    {
        get => GetValue(ContentMarginProperty);
        set => SetValue(ContentMarginProperty, value);
    }

    public CornerRadius MaskCornerRadius
    {
        get => GetValue(MaskCornerRadiusProperty);
        set => SetValue(MaskCornerRadiusProperty, value);
    }

    public ICommand? CloseCommand
    {
        get => GetValue(CloseCommandProperty);
        set => SetValue(CloseCommandProperty, value);
    }

    public object? HeaderActions
    {
        get => GetValue(HeaderActionsProperty);
        set => SetValue(HeaderActionsProperty, value);
    }

public object? TitleAccessory
    {
        get => GetValue(TitleAccessoryProperty);
        set => SetValue(TitleAccessoryProperty, value);
    }

    public object? HeaderLead
    {
        get => GetValue(HeaderLeadProperty);
        set => SetValue(HeaderLeadProperty, value);
    }

    public object? SubHeader
    {
        get => GetValue(SubHeaderProperty);
        set => SetValue(SubHeaderProperty, value);
    }

    public object? Footer
    {
        get => GetValue(FooterProperty);
        set => SetValue(FooterProperty, value);
    }

    public object? Overlay
    {
        get => GetValue(OverlayProperty);
        set => SetValue(OverlayProperty, value);
    }

    public bool IsOverlayOpen
    {
        get => GetValue(IsOverlayOpenProperty);
        set => SetValue(IsOverlayOpenProperty, value);
    }

    public bool CanDrag
    {
        get => GetValue(CanDragProperty);
        set => SetValue(CanDragProperty, value);
    }

    public bool CanFloat
    {
        get => GetValue(CanFloatProperty);
        set => SetValue(CanFloatProperty, value);
    }

    static DialogPopup()
    {
        // 运行中改了 CanDrag 就顺手把标题栏的手型光标换过来
        CanDragProperty.Changed.AddClassHandler<DialogPopup>((popup, _) => popup.UpdateHeaderCursor());
        CardStretchProperty.Changed.AddClassHandler<DialogPopup>((popup, _) => popup.ApplyCardStretch());
    }

    /// <summary>模板里的标题栏，拖动与手型光标都挂在它上面。</summary>
    private Control? _header;

    /// <summary>模板里的卡片本体：嵌在主窗口里时拖的是它，不是窗口。</summary>
    private Border? _card;

    /// <summary>模板根布局：负责按内容量卡片自然高度并把上限夹在排版阶段。</summary>
    private DialogLayer? _layer;

    /// <summary>模板里的正文滚动区：每次打开都回到顶部，不留上次的滚动位置。</summary>
    private ScrollViewer? _scroll;

// ---------- 毛玻璃主题：弹窗卡片用抓屏磨砂底（同桌面组件下拉菜单 / OptionPicker 的 Glass 做法） ----------
    private ScreenFrost.Shot? _frostShot;
    private bool _frostPending;
    private bool _frostShown;
    private Window? _glassHostWindow;

    // ---------- 毛玻璃主题：可拖动弹窗浮成独立玻璃小窗（原生磨砂实时跟手，主窗模态禁用） ----------
    private GlassDialogWindow? _floatWindow;
    private Control? _floatHolder;
    private Panel? _floatParent;
    private ContentControl? _floatContentOwner;
    private int _floatIndex;
    private bool _floatMode;
    private bool _floatTransition;
    private bool _floatFailed;
    private double _floatMaxHeight = 640;

    /// <summary>
    /// 宿主窗自己挂着原生实时磨砂（毛玻璃主题下的独立窗）：卡片直接用窗口的玻璃画刷底，
    /// 不再另抓一张静态屏铺底（不然一动窗口磨砂就停在原地）。
    /// 主窗口虽然也挂了原生磨砂，但它磨的是桌面、内容是不透明的另一层，
    /// 弹窗盖在主窗口内容上必须走抓屏磨砂，否则卡片半透明会直接透出下面没糊掉的正文。
    /// </summary>
    private bool HostHasNativeGlass =>
        ThemeStore.Glass
        && TopLevel.GetTopLevel(this) is SurfaceWindow { UseGlassBackdrop: true } host
        && host is not MainWindow;

    /// <summary>
    /// 弹窗露面之前抓一块它将要盖住的屏幕画面（此刻主窗还在屏幕上，弹窗尚未渲染出来）。
    /// 必须在打开瞬间同步抓，等弹窗画出来再抓就照到自己了。
    /// </summary>
    private void GrabFrostBackdrop()
    {
        _frostShot = null;
        _frostPending = false;
        // 独立玻璃小窗自带原生磨砂宿主，不再抓屏（移动时由系统实时采样背后画面）
        if (_floatMode) return;
        if (HostHasNativeGlass) return;
        if (!ThemeStore.Glass || !ScreenFrost.Available) return;
        // 嵌在主窗里的户型编辑页等非主界面页面保持暗色实底，不套抓屏磨砂
        if (TopLevel.GetTopLevel(this) is MainWindow && !GlassBrushScope.IsMainGlassHost(this)) return;
        if (!this.IsAttachedToVisualTree())
        {
            _frostPending = true;
            return;
        }
        var top = TopLevel.GetTopLevel(this);
        if (top is not Visual topVisual)
        {
            _frostPending = true;
            return;
        }

        var scale = top.RenderScaling;
        var origin = topVisual.PointToScreen(new Point(0, 0));
        var size = top.ClientSize;
        var area = new PixelRect(
            origin.X, origin.Y,
            (int)Math.Ceiling(Math.Max(1, size.Width) * scale),
            (int)Math.Ceiling(Math.Max(1, size.Height) * scale));
        _frostShot = ScreenFrost.Grab(area);
    }

    /// <summary>
    /// 普通弹窗窗口（定时 / 快捷键 / 添加动作等直接继承 Window 的模态层）不走 SurfaceWindow，
    /// 不会自动挂玻璃画刷；这里在窗口自己的 Resources 上套一份同款玻璃调色板，
    /// 否则内部卡片 / 输入框仍是应用级深色实底，只有外层卡片透出抓屏磨砂。
    /// </summary>
    private void SyncDialogHostGlass()
    {
        var win = TopLevel.GetTopLevel(this) as Window;
        var supports = win is not null && win is not MainWindow && win is not SurfaceWindow;
        if (_glassHostWindow is not null && (!supports || !ReferenceEquals(_glassHostWindow, win) || !ThemeStore.Glass))
        {
            GlassBrushScope.Apply(_glassHostWindow, false);
            _glassHostWindow = null;
        }
        if (ThemeStore.Glass && supports && win is not null)
        {
            _glassHostWindow = win;
            GlassBrushScope.Apply(win, true);
        }
    }

    /// <summary>等卡片排版量出真实位置，再切出那块像素做模糊铺成卡片底。</summary>
    private void QueueFrostApply(int tries = 0)
    {
        if (_floatMode) return;
        if (HostHasNativeGlass)
        {
            if (_card is not null) _card.Opacity = 1;
            return;
        }
        if (TopLevel.GetTopLevel(this) is MainWindow && !GlassBrushScope.IsMainGlassHost(this)) return;
        // 磨砂底铺好之前先把卡片藏起来：第一帧就画默认深色底会看到一次闪黑
        if (_card is not null && ThemeStore.Glass && !_frostShown)
            _card.Opacity = 0;
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsOpen || _card is null || _floatMode) return;
            if (HostHasNativeGlass)
            {
                _card.Opacity = 1;
                return;
            }
            if (ThemeStore.Glass && _frostShot is not null && _card.Bounds.Width >= 2 && _card.Bounds.Height >= 2)
            {
                // 弹窗面积大，磨砂压深比下拉菜单略重一点，保证正文白字能读清；
                // 独立普通窗里的弹窗（场景编辑等）背后直接是桌面，压得更深，避免亮色壁纸把整张卡染成紫色
                var dim = TopLevel.GetTopLevel(this) is MainWindow ? 0.52 : 0.74;
                var brush = ScreenFrost.Slice(_frostShot, _card, dim: dim,
                    tint: Color.FromRgb(0x0E, 0x12, 0x1D));
                if (brush is not null) _card.Background = brush;
                else _card.Background = new SolidColorBrush(ScreenFrost.SolidFallback);
                _card.Opacity = 1;
                _frostShown = true;
                return;
            }

            if (ThemeStore.Glass && _frostShot is null && !_frostPending && _card.Bounds.Width >= 2 && _card.Bounds.Height >= 2)
            {
                // 抓不到屏（远程桌面 / 截屏不可用）：退回不透明深底，别留一块透出正文的透明板
                _card.Background = new SolidColorBrush(ScreenFrost.SolidFallback);
                _card.Opacity = 1;
                _frostShown = true;
                return;
            }

            if (_frostPending)
            {
                if (tries < 4)
                {
                    GrabFrostBackdrop();
                    QueueFrostApply(tries + 1);
                }
                else
                {
                    _card.Opacity = 1;
                    _frostShown = true;
                }
                return;
            }

            if (_card.Bounds.Width < 2 || _card.Bounds.Height < 2)
            {
                if (tries < 4) QueueFrostApply(tries + 1);
                else
                {
                    _card.Opacity = 1;
                    _frostShown = true;
                }
                return;
            }
        }, DispatcherPriority.Render);
    }

    /// <summary>交还样式里的主题底（PopupBgBrush），擦掉抓屏磨砂的本地画刷。</summary>
    private void ClearFrost()
    {
        _frostShot = null;
        _frostPending = false;
        _frostShown = false;
        if (_card is null) return;
        _card.ClearValue(Border.BackgroundProperty);
        _card.Opacity = 1;
    }

    private void OnThemeStoreChanged()
    {
        SyncDialogHostGlass();
        _floatFailed = false;
        if (!ThemeStore.Glass)
        {
            // 切回深色 / 浅色：独立小窗立刻卸掉磨砂回实色，下一拍把弹窗视图搬回主窗继续显示
            if (_floatWindow is { } win)
            {
                try { win.SetGlassBackdrop(false); } catch { /* 窗口正在关闭时忽略 */ }
                Dispatcher.UIThread.Post(() =>
                {
                    if (!ThemeStore.Glass) CleanupFloat();
                }, DispatcherPriority.Render);
            }
            ClearFrost();
            return;
        }

        // 嵌在主窗里的弹窗遇到切到毛玻璃：下一拍浮成独立玻璃小窗，避免在主题资源更新中途搬动可视树
        if (IsOpen && !_floatMode && CanFloat)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (ThemeStore.Glass && IsOpen && !_floatMode)
                {
                    if (CanDrag)
                    {
                        Opacity = 0;
                        RequestFloat();
                        return;
                    }
                    if (_frostShot is null) GrabFrostBackdrop();
                    QueueFrostApply();
                }
            }, DispatcherPriority.Normal);
        }
    }

    /// <summary>浮窗请求已投递、还没执行：防止同一拍里反复投递。</summary>
    private bool _floatQueued;

    private static readonly System.Reflection.FieldInfo? LayoutRunningField =
        typeof(Avalonia.Layout.LayoutManager).GetField("_running",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

    private static readonly System.Reflection.PropertyInfo? LayoutManagerProperty =
        typeof(Avalonia.Layout.ILayoutRoot).GetProperty("LayoutManager",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);

    /// <summary>
    /// 窗口的 LayoutManager 此刻是否正在跑一轮布局。Avalonia 的 ExecuteLayoutPass 有重入保护：
    /// 正在布局时再调 UpdateLayout 会直接空转、队列原样留着，「冲队列」就成了假动作。
    /// 搬动可视树前后都要先确认不在这时，否则旧窗口的队列还捏着已经被搬走的控件，
    /// 下一轮布局在 ExecuteArrangePass 收尾时抛 "Attempt to call InvalidateArrange on wrong LayoutManager"，
    /// 整轮布局被打断，窗口就停在半排版错位状态。
    /// </summary>
    private static bool IsLayoutRunning(TopLevel? root)
    {
        if (root is null) return false;
        try
        {
            var manager = LayoutManagerProperty?.GetValue(root);
            if (manager is null)
            {
                var prop = root.GetType().GetProperty("LayoutManager",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                manager = prop?.GetValue(root);
            }
            return manager is not null && LayoutRunningField?.GetValue(manager) is true;
        }
        catch
        {
            return false; /* 取不到内部状态时按未运行处理，后面的 UpdateLayout 仍会尽力冲队列 */
        }
    }

    /// <summary>把窗口挂起的布局队列全部跑完（调用前需确认 IsLayoutRunning 为 false）。</summary>
    private static void FlushLayout(TopLevel root)
    {
        try { root.UpdateLayout(); }
        catch { /* 窗口已关闭 / 不在屏幕上 / 旧布局异常都不能拦住搬窗 */ }
    }

    /// <summary>
    /// 请求把弹窗浮进独立玻璃小窗。搬窗一律推迟到 Dispatcher 回调里做，不在绑定 / 属性变更的调用栈里当场搬：
    /// 那一刻可能正夹在某次布局过程中，UpdateLayout 会空转，旧窗口队列冲不干净就换窗，必然偶发错位。
    /// </summary>
    private void RequestFloat()
    {
        if (_floatQueued) return;
        _floatQueued = true;
        Dispatcher.UIThread.Post(DrainFloatRequest, DispatcherPriority.Normal);
    }

    /// <summary>本轮调度里（渲染之前）真正决定浮窗还是留在主窗内抓屏磨砂。</summary>
    private void DrainFloatRequest()
    {
        _floatQueued = false;
        if (!IsOpen || _floatMode) return;
        if (!this.IsAttachedToVisualTree()) return;

        if (ThemeStore.Glass && CanDrag && CanFloat && TryStartFloatSafely()) return;

        if (!IsOpen || _floatMode) return;
        // 没浮起来（或本来就不该浮）：按主窗内抓屏磨砂 / 实色底照常显示
        Opacity = 1;
        if (_floatWindow is null && ThemeStore.Glass)
        {
            if (_frostShot is null) GrabFrostBackdrop();
            QueueFrostApply();
        }
    }

    private bool TryStartFloatSafely()
    {
        try { return TryStartFloat(); }
        catch { return false; /* 极端的搬窗异常：退回主窗内抓屏磨砂兜底 */ }
    }

    /// <summary>
    /// 毛玻璃下把可拖动的主窗弹窗搬进一扇独立玻璃小窗：只搬弹窗自身这一实例，
    /// 移动时背后是真实桌面磨砂；卡片由外壳充当，看起来仍是一张圆角弹窗。
    /// </summary>
    private bool TryStartFloat()
    {
        if (_floatTransition || _floatWindow is not null || _floatMode || _floatFailed) return false;
        if (!IsOpen || !CanDrag || !CanFloat || !ThemeStore.Glass || !GlassBrushScope.IsSupported) return false;
        if (!this.IsAttachedToVisualTree()) return false;
        if (TopLevel.GetTopLevel(this) is not MainWindow main) return false;
        if (!GlassBrushScope.IsMainGlassHost(this)) return false;
        if (DataContext is not { } vm) return false;

        // 万一这次调用落在某轮布局进行中（UpdateLayout 会空转），就再等一拍，绝不带着旧队列换窗
        if (IsLayoutRunning(main))
        {
            RequestFloat();
            return true;
        }

        // 优先搬走包着它的整棵懒加载宿主（DeferredView，里面就是这张弹窗对应的完整视图）：
        // 只搬 DialogPopup 会脱离外层 UserControl，样式里的 .RoomTab / .StatPill、$parent[UserControl] 绑定和资源一起丢掉。
        Control holder = this;
        var visualParent = this.GetVisualParent();
        Panel? panel = null;
        ContentControl? contentOwner = null;
        var index = -1;
        if (this.GetVisualAncestors().OfType<DeferredView>().FirstOrDefault() is { } deferred
            && deferred.GetVisualParent() is Panel deferredParent)
        {
            holder = deferred;
            panel = deferredParent;
            index = deferredParent.Children.IndexOf(deferred);
            if (index < 0) return false;
        }
        else if (visualParent is Panel p)
        {
            panel = p;
            index = p.Children.IndexOf(this);
            if (index < 0) return false;
        }
        else if (visualParent is ContentPresenter cp
                 && cp.TemplatedParent is ContentControl owner
                 && ReferenceEquals(owner.Content, this))
        {
            contentOwner = owner;
        }
        else return false;

        _floatTransition = true;
        try
        {
            // 第一步：搬窗前先把主窗挂起的布局队列冲干净（DeferredView 刚建好 / 内容刚变更时，
            // 主窗的 LayoutManager 还排着这棵子树）
            FlushLayout(main);

            var maxHeight = CardMaxHeight;
            try
            {
                if (main.Screens.ScreenFromWindow(main) is { } screen && main.RenderScaling > 0)
                    maxHeight = Math.Min(maxHeight, screen.WorkingArea.Height / main.RenderScaling - 56);
            }
            catch
            {
                /* 取不到屏幕信息时沿用 CardMaxHeight */
            }
            _floatMaxHeight = Math.Max(240, maxHeight);

            ClearFrost();
            _floatHolder = holder;
            _floatParent = panel;
            _floatContentOwner = contentOwner;
            _floatIndex = index;
            _floatMode = true;

            // 搬出主窗后会丢掉继承来的 DataContext：必须在摘除之前显式留一份，
            // 否则摘除的瞬间继承值变空，IsOpen 绑定被写成 false，会当场触发 CleanupFloat 与再次搬入的递归
            holder.DataContext = vm;
            if (panel is not null) panel.Children.RemoveAt(index);
            else if (contentOwner is not null) contentOwner.Content = null;

            // 第二步（关键）：子树摘离之后、挂进新窗之前，再把主窗队列冲一遍。
            // 第一次冲完到摘离之间以及摘离本身都可能产生晚到的失效（LayoutUpdated 回调、
            // 滚动区自适应、动画帧、刚投递的 Loaded 回调等），仍登记在主窗队列里并指向这棵子树。
            // 不冲干净就挂进新窗，主窗下一轮布局会在它 VisualRoot 已换成新窗之后处理它，
            // Avalonia 在 ExecuteArrangePass 收尾时直接抛 "wrong LayoutManager"，整轮布局被打断，
            // 窗口停在半排版错位、内容偏移被裁切的状态，且队列状态损坏后异常会持续。
            // 这一遍里已经摘离的节点全部按「未挂树」被安全丢弃，不会再有指向它的残留项。
            FlushLayout(main);

            Classes.Set("floating", true);
            Opacity = 1;
            ApplyCardSize();
            UpdateHeaderCursor();

            var win = new GlassDialogWindow { DataContext = vm };
            win.SurfaceContent = holder;
            win.Closed += (_, _) => OnFloatWindowClosed(win);
            win.KeyDown += (_, e) =>
            {
                if (e.Key != Key.Escape || !IsOpen) return;
                if (CloseCommand is { } command && command.CanExecute(null))
                {
                    command.Execute(null);
                    e.Handled = true;
                }
            };
            _floatWindow = win;
            GlassDialogWindow.Register(win);

            var owner = GlassDialogWindow.PickOwner(main);
            try
            {
                var showing = win.ShowDialog(owner);
                // ShowDialog 同步跑完首轮布局，返回时窗口尺寸已定稿：这里塌了说明内容没量出尺寸
                //（跨窗搬树后模板 / 绑定没跟上）。不能把模态锁在空壳上：立刻退回主窗内显示，并关掉空窗。
                if (IsFloatWindowCollapsed(win))
                {
                    RuntimeDiagnostics.Note($"glass-float collapsed size={win.ClientSize} card={_card?.Bounds.Size}");
                    AbortFloatWindow(win);
                    return false;
                }
                // 首帧之后再核对一次：个别绑定晚一拍才出尺寸，真塌了同样退回主窗
                Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(_floatWindow, win) && win.IsVisible && IsFloatWindowCollapsed(win))
                    {
                        RuntimeDiagnostics.Note($"glass-float collapsed late size={win.ClientSize}");
                        AbortFloatWindow(win);
                    }
                }, DispatcherPriority.Background);
                showing.ContinueWith(
                    t => RuntimeDiagnostics.Note($"glass-float show-dialog faulted: {t.Exception?.GetBaseException().Message}"),
                    System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
                return true;
            }
            catch (Exception ex)
            {
                // 宿主关系建立失败（主窗关闭等）：原样搬回主窗、关掉没露面的小窗解除模态，退回抓屏磨砂
                RuntimeDiagnostics.Note($"glass-float failed: {ex.GetType().Name}: {ex.Message}");
                AbortFloatWindow(win);
                return false;
            }
        }
        finally
        {
            _floatTransition = false;
        }
    }

    /// <summary>浮窗尺寸塌到窗口最小尺寸附近（内容没量出尺寸）：判定为没浮起来，要退回主窗。</summary>
    private static bool IsFloatWindowCollapsed(GlassDialogWindow win) =>
        win.SurfaceContent is null || win.ClientSize.Width < 120 || win.ClientSize.Height < 80;

    /// <summary>
    /// 撤回浮窗：把弹窗视图放回主窗原来的位置、收起浮窗状态，并关掉那扇小窗 ——
    /// 以模态打开的小窗只有关掉才会解除对主窗的禁用，绝不留「主窗点不动 + 空壳小窗关不掉」的死局。
    /// 异常回滚与尺寸塌缩都走这里，之后按主窗内抓屏磨砂继续显示。
    /// </summary>
    private void AbortFloatWindow(GlassDialogWindow win)
    {
        // 这一次浮窗没成功（异常 / 尺寸塌了）：本次打开期间不再反复尝试，老实留在主窗里走抓屏磨砂
        _floatFailed = true;
        GlassDialogWindow.Unregister(win);
        if (ReferenceEquals(_floatWindow, win)) _floatWindow = null;
        if (IsLayoutRunning(win))
        {
            // 极小概率小窗正在排版：等这一轮排完再搬回主窗，期间保持浮窗态不变
            Dispatcher.UIThread.Post(() => FinishAbortFloatWindow(win), DispatcherPriority.Loaded);
            return;
        }
        FinishAbortFloatWindow(win);
    }

    private void FinishAbortFloatWindow(GlassDialogWindow win)
    {
        UnfloatToMain(win);
        if (IsOpen && !_floatTransition)
        {
            GrabFrostBackdrop();
            QueueFrostApply();
        }
    }

    /// <summary>
    /// 撤掉浮窗状态并把视图放回主窗原位置、关掉小窗。搬回主窗之前同样要先把小窗的布局队列冲干净 ——
    /// 摘离后再冲一遍，保证小窗的 LayoutManager 不再持有这棵子树，否则下一轮小窗布局会抛同样的错。
    /// </summary>
    private void UnfloatToMain(GlassDialogWindow? win)
    {
        RestoreHolderFromFloat(win);
        Classes.Remove("floating");
        _floatMode = false;
        _floatHolder = null;
        _floatParent = null;
        _floatContentOwner = null;
        if (win is not null)
        {
            try
            {
                // 关窗会走 HandleClosed 解绑 Owner 并把主窗重新启用
                if (win.IsVisible) win.Close();
            }
            catch
            {
                /* 窗口还没上屏或已随宿主关闭，模态随之释放 */
            }
        }
        ApplyCardSize();
        UpdateHeaderCursor();
    }

    /// <summary>把搬进独立小窗的弹窗放回主窗原来的位置。</summary>
    private void RestoreHolderFromFloat(GlassDialogWindow? win)
    {
        var holder = _floatHolder;
        var parent = _floatParent;
        var contentOwner = _floatContentOwner;
        if (holder is null) return;
        if (win is not null)
        {
            FlushLayout(win);
            try { win.SurfaceContent = null; }
            catch { /* 小窗已先关闭 */ }
            FlushLayout(win);
        }
        try
        {
            if (parent is not null && !parent.Children.Contains(holder))
            {
                var at = Math.Clamp(_floatIndex, 0, parent.Children.Count);
                parent.Children.Insert(at, holder);
            }
            else if (contentOwner is not null && !ReferenceEquals(contentOwner.Content, holder))
            {
                contentOwner.Content = holder;
            }
            holder.ClearValue(DataContextProperty);
        }
        catch
        {
            /* 主窗内容树已重建时旧容器不可用，视图随窗口回收即可 */
        }
    }

    /// <summary>用户关闭 / 切回实色主题：搬回主窗并关掉独立小窗。</summary>
    private void CleanupFloat()
    {
        if (_floatTransition) return;
        var win = _floatWindow;
        if (win is null && !_floatMode) return;
        _floatWindow = null;
        if (win is not null) GlassDialogWindow.Unregister(win);
        if (win is not null && IsLayoutRunning(win))
        {
            // 极小概率小窗正在排版：等这一轮排完再搬（期间 _floatMode 保持 true，不会重复浮窗）
            Dispatcher.UIThread.Post(() => UnfloatToMain(win), DispatcherPriority.Loaded);
            return;
        }
        UnfloatToMain(win);
    }

    /// <summary>独立小窗被外部关掉（Alt+F4、随主窗关闭）：搬回视图并同步把弹窗状态关掉。</summary>
    private void OnFloatWindowClosed(GlassDialogWindow win)
    {
        GlassDialogWindow.Unregister(win);
        if (!ReferenceEquals(_floatWindow, win)) return;
        _floatWindow = null;
        // 先同步走关闭命令把开关放下：IsOpen 变 false 会走 OnPropertyChanged(false) → CleanupFloat 完成搬回，
        // 不会在搬回主窗挂载的瞬间又因为 IsOpen 仍为 true 被再次浮成新窗
        if (IsOpen) CloseCommand?.Execute(null);
        if (!_floatMode) return;
        // 宿主没提供关闭命令 / 命令没同步收掉状态：照旧搬回并清掉浮窗状态
        UnfloatToMain(win);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ThemeStore.Changed -= OnThemeStoreChanged;
        ThemeStore.Changed += OnThemeStoreChanged;
        SyncDialogHostGlass();
        if (IsOpen && !_floatMode)
        {
            // 会浮成独立玻璃小窗的弹窗先藏住自己：等本轮调度里 RequestFloat 真正执行（渲染之前），
            // 避免先在主窗里闪一帧实色卡片再搬进玻璃小窗
            if (ThemeStore.Glass && CanDrag && CanFloat
                && TopLevel.GetTopLevel(this) is MainWindow
                && GlassBrushScope.IsMainGlassHost(this))
                Opacity = 0;

            // 不能在自己 OnAttachedToVisualTree 里当场搬走：父级挂载循环还没走完子级，
            // 会把模板子树错标回主窗体，之后指针坐标换算出错（点击全部失效）；也避免夹在布局过程中搬树
            RequestFloat();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ThemeStore.Changed -= OnThemeStoreChanged;
        if (_glassHostWindow is { } win)
        {
            GlassBrushScope.Apply(win, false);
            _glassHostWindow = null;
        }
    }

    /// <summary>滚动区里装正文的那层：底部留白挂在它身上，留白算进滚动范围，跟着内容一起滚。</summary>
    private ContentPresenter? _body;

    /// <summary>
    /// 宿主是不是主窗口：主窗口里的弹窗（设置、数据看板编辑、设备清单…）固定居中、不可拖动，
    /// 拖它也不该把整个软件挪走；其余都是独立弹窗窗体（含毛玻璃浮出的 GlassDialogWindow，
    /// 整窗就是这张卡片），拖标题栏等于拖窗口。
    /// </summary>
    private static bool IsMainWindowHost(Window win) =>
        Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
        && ReferenceEquals(win, desktop.MainWindow);

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        SyncDialogHostGlass();

        if (e.NameScope.Find<Border>("DialogCard") is { } card)
        {
            _card = card;
            // 标题栏自带 20 的上边距：指针压在卡片顶边这几像素时落在标题栏外，
            // 也按标题栏算拖动，整条顶部都能拖窗
            card.PointerPressed -= OnHeaderPressed;
            card.PointerPressed += OnHeaderPressed;
        }

        if (e.NameScope.Find<DialogLayer>("DialogLayer") is { } layer)
            _layer = layer;

if (e.NameScope.Find<ContentPresenter>("DialogBody") is { } body)
            _body = body;

        // 独立窗口用：卡片铺满客户区，先于任何尺寸计算生效
        ApplyCardStretch();

        if (e.NameScope.Find<ScrollViewer>("DialogScroll") is { } scroll)
        {
            _scroll = scroll;

            // 列表滚到边界时，贴在视口边上的那一行会被硬切成半张卡（底边一道直口）。
            // 给滚动区挂一条上下渐隐的透明度蒙版：还有内容没露出来，那一侧的边缘就淡到透明，
            // 卡片像滚进卡片底/顶部一样消失；滚到尽头那侧蒙版自动撤掉，末行完整显示。
            scroll.ScrollChanged -= OnScrollChanged;
            scroll.ScrollChanged += OnScrollChanged;
        }

ApplyContentMargin();

        // 模板里的标题栏（Panel 名为 DialogHeader）负责拖动独立窗体窗口
        if (e.NameScope.Find<Control>("DialogHeader") is { } header)
        {
            _header = header;
            header.PointerPressed -= OnHeaderPressed;
            header.PointerPressed += OnHeaderPressed;
            UpdateHeaderCursor();
        }

        ApplyCardSize();

        if (IsOpen && ThemeStore.Glass && !_floatMode)
        {
            if (_frostShot is null && !_frostPending) GrabFrostBackdrop();
            QueueFrostApply();
        }
    }

    /// <summary>
    /// 把正文外边距拆开用：左/上/右仍是滚动区外面的固定留白，下边距挪到滚动内容末尾。
    /// 下边距要是压在滚动区外面（截短视口），滚到底最后一张卡还是贴边、被视口切掉半张；
    /// 挂在内容上它就属于滚动范围，滚到底自然露出一段空白，末行完整。
    /// </summary>
    private void ApplyContentMargin()
    {
        var margin = ContentMargin;

        if (_scroll is not null)
            _scroll.Margin = new Thickness(margin.Left, margin.Top, margin.Right, 0);

        // 右侧 16 是给滚动条腾的位置（滚动区右外距只有 6，条贴在卡片内侧）
        if (_body is not null)
            _body.Margin = new Thickness(0, 0, 16, margin.Bottom);
    }

    /// <summary>
    /// 卡片尺寸：宽度按 CardWidthRatio 跟宿主一起长（比例关掉时就是固定 CardWidth）；
    /// 最高高度取 CardMaxHeight，但不超过宿主高度（上下各留 12 给投影和呼吸）。
    /// 正文按内容撑开，窗口够高时不必再压一条滚动条；窗口被拖小时卡片跟着收，
    /// 不会上下两头被裁掉、标题栏和按钮跑出可视区。
    /// </summary>
    private void ApplyCardSize()
    {
// 整窗即一张卡片的独立窗口：卡片撑满客户区，不参与居中和限高
        if (CardStretch) return;

        var ratio = CardWidthRatio;

        // 独立玻璃小窗：卡片就是整扇窗，用固定 CardWidth，高度按内容撑开（有固定高度才锁死）
        if (_floatMode)
        {
            var floatWidth = CardWidth;
            if (Math.Abs(CardWidthApplied - floatWidth) > 0.5)
                CardWidthApplied = floatWidth;
            if (_card is null) return;

            var floatMax = Math.Max(240, _floatMaxHeight);
            if (_layer is not null) _layer.MaxCardHeight = floatMax;
            _card.Height = double.IsNaN(CardHeight) ? double.NaN : Math.Min(CardHeight, floatMax);
            return;
        }

        // 宽度：宿主宽 × 比例，夹在 [CardWidth, CardWidth × 1.5]
        var width = CardWidth;
        if (ratio > 0 && Bounds.Width > 0)
            width = Math.Clamp(Bounds.Width * ratio, CardWidth, CardWidth * 1.5);
        if (Math.Abs(CardWidthApplied - width) > 0.5)
            CardWidthApplied = width;

        if (_card is null) return;

        var max = CardMaxHeight;
        var host = Bounds.Height;

        // 宿主比窗口还高（窗口被拖到比内容区还小）时按窗口里真正露得出来的那段算，
        // 否则卡片下半截会落到窗口外，正文怎么滚都露不出最后一行
        if (TopLevel.GetTopLevel(this) is { } top && top.ClientSize.Height > 0)
        {
            var offsetY = this.TranslatePoint(new Point(0, 0), top)?.Y ?? 0;
            var visible = top.ClientSize.Height - offsetY;
            if (visible > 0) host = host > 0 ? Math.Min(host, visible) : visible;
        }

        if (host > 0)
        {
            // 跟着宿主一起放大：大窗里正文能一次多显示几行，不必挤在一条小滚动条里
            if (ratio > 0) max = Math.Max(max, host * 0.72);
            max = Math.Min(max, Math.Max(240, host - 24));
        }

        // 上限交给 DialogLayer 在排版阶段夹：卡片自身挂 MaxHeight 会把测量约束一起压到上限，
        // * 行就会把内容不多的卡片也撑满，下面留一大块空白
        if (_layer is not null) _layer.MaxCardHeight = max;

        // 固定高度的弹窗（CardHeight 给了值）只靠上限收不回来：Height 与上限
        // 同时存在时按 Height 排，卡片照样顶出宿主，被外层圆角面板一刀切掉底部圆角和底距。
        // 这里把高度本身也钉在可用范围里；没给 CardHeight（自适应）就交回模板绑定。
        _card.Height = double.IsNaN(CardHeight) ? double.NaN : Math.Min(CardHeight, max);
    }

    /// <summary>
    /// 卡片撑满宿主：宽高交给宿主排（模板里的固定宽高与限高一律让位），
    /// 供整窗即一张卡片的独立窗口做最大化 / 自由缩放。
    /// </summary>
    private void ApplyCardStretch()
    {
        if (_card is null || !CardStretch) return;

        _card.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        _card.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
        _card.Width = double.NaN;
        _card.Height = double.NaN;
        _card.MaxWidth = double.PositiveInfinity;
        _card.MaxHeight = double.PositiveInfinity;
        if (_layer is not null) _layer.MaxCardHeight = double.PositiveInfinity;
    }

    private void UpdateHeaderCursor()
    {
        if (_header is null) return;
        // 留在主窗里的弹窗固定居中、不响应拖动，不给移动光标；独立窗体窗口才显示
        var draggable = CanDrag && TopLevel.GetTopLevel(this) is not MainWindow;
        _header.Cursor = draggable ? new Cursor(StandardCursorType.SizeAll) : Cursor.Default;
    }

    private void OnHeaderPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!CanDrag) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (TopLevel.GetTopLevel(this) is not Window win) return;
        // 留在主窗内的弹窗不可拖动
        if (IsMainWindowHost(win)) return;

        // 标题栏上压着按钮（关闭 / 动作钮）时让按钮自己吃这次点击，不要变成拖动
        if (e.Source is Visual source &&
            (source is Button || source.GetVisualAncestors().OfType<Button>().Any())) return;

        // 从卡片外框上来时只认标题栏这一横条（含上边距），正文区域照常点
        if (!ReferenceEquals(sender, _header))
        {
            if (_header is null || _card is null) return;
            var bottom = _header.TranslatePoint(new Point(0, _header.Bounds.Height), _card)?.Y;
            if (bottom is not { } bandBottom || e.GetPosition(_card).Y > bandBottom) return;
        }

        win.BeginMoveDrag(e);
        e.Handled = true;
    }

/// <summary>正文滚到底：聊天这类不断往下追加内容的弹窗用，追一条就贴到底。</summary>
    public void ScrollBodyToEnd()
    {
        if (_scroll is null) return;
        Dispatcher.UIThread.Post(() => _scroll?.ScrollToEnd(), DispatcherPriority.Background);
    }

    /// <summary>
    /// 当场把正文滚到底（先补一轮布局拿准滚动范围）。
    /// 窗口首帧亮出前要先滚好，不然第一帧停在顶部、下一拍再跳到底，看着就是闪一下。
    /// </summary>
    public void ScrollBodyToEndNow()
    {
        if (_scroll is null) return;
        UpdateLayout();
        _scroll.ScrollToEnd();
    }
    /// <summary>正文滚回顶部：布局还没跑完时先记下，等这一轮排完再补一次。</summary>
    private void ResetScroll()
    {
        if (_scroll is null) return;

        _scroll.Offset = default;
        Dispatcher.UIThread.Post(
            () =>
            {
                if (_scroll is not null) _scroll.Offset = default;
                // 刚排完版视口尺寸才准，这时再算一次渐隐（内容没变时不会触发 ScrollChanged）
                UpdateScrollFade();
            },
            DispatcherPriority.Loaded);
    }

    /// <summary>上下渐隐带的高度：一行卡片的一半多一点，够把「硬切」糊成「滚进去」。</summary>
    private const double ScrollFadeSize = 26;

    /// <summary>上一次算出来的蒙版状态，避免每次滚动都重建画刷。</summary>
    private (bool Top, bool Bottom, double Viewport) _scrollFadeState;

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e) => UpdateScrollFade();

    /// <summary>
    /// 只在「那一侧还藏着内容」时给那侧边缘加渐隐：滚到顶就不淡顶部，滚到底就不淡底部，
    /// 所以最后一排能整张露出来，中间滚动时上下都是柔和过渡而不是刀口。
    /// </summary>
    private void UpdateScrollFade()
    {
        if (_scroll is null) return;

        var viewport = _scroll.Viewport.Height;
        var extent = _scroll.Extent.Height;

        // 正文宿主撑到视口高：内容不满一屏时，VerticalAlignment=Center 的空态才真的居中，
        // 而不是被 ScrollViewer 按内容高度贴到顶上。内容更高时最小高度不起作用，照旧滚动。
        // 必须扣掉正文自己的上下外边距：视口高度已包含那段留白，直接当最小高度会让内容每排版一次长一截，
        // 卡片又按内容量高时就成了无限布局循环。
        if (_body is not null && viewport > 0)
        {
            var bodyMin = Math.Max(0, viewport - _body.Margin.Top - _body.Margin.Bottom);
            if (Math.Abs(_body.MinHeight - bodyMin) > 0.5)
                _body.MinHeight = bodyMin;
        }

        if (viewport <= 0 || extent <= 0) return;

        var hasTop = _scroll.Offset.Y > 0.5;

        // 末尾那段底部留白不算「还有内容没露出来」：只差这点空白时不给底部加渐隐，
        // 否则已经能看到最后一张卡了，它还会被蒙一层白的
        var gap = _body?.Margin.Bottom ?? 0;
        var hasBottom = _scroll.Offset.Y + viewport < extent - gap - 0.5;

        if (!hasTop && !hasBottom)
        {
            if (_scroll.OpacityMask is not null) _scroll.OpacityMask = null;
            _scrollFadeState = default;
            return;
        }

        var state = (hasTop, hasBottom, Math.Round(viewport, 1));
        if (state == _scrollFadeState) return;
        _scrollFadeState = state;

        var fade = Math.Min(ScrollFadeSize, viewport / 3);
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Absolute),
            EndPoint = new RelativePoint(0, viewport, RelativeUnit.Absolute),
        };

        if (hasTop)
        {
            brush.GradientStops.Add(new GradientStop(Colors.Transparent, 0));
            brush.GradientStops.Add(new GradientStop(Colors.White, fade / viewport));
        }
        else
        {
            brush.GradientStops.Add(new GradientStop(Colors.White, 0));
        }

        if (hasBottom)
        {
            brush.GradientStops.Add(new GradientStop(Colors.White, 1 - fade / viewport));
            brush.GradientStops.Add(new GradientStop(Colors.Transparent, 1));
        }
        else
        {
            brush.GradientStops.Add(new GradientStop(Colors.White, 1));
        }

        _scroll.OpacityMask = brush;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == IsOpenProperty)
        {
            if (change.GetNewValue<bool>())
            {
                SyncDialogHostGlass();

                // 毛玻璃下可拖动弹窗浮成独立玻璃小窗（原生实时磨砂）。
                // 搬窗统一走 RequestFloat 投递到本轮调度里（渲染之前）执行，不在绑定回调里当场搬：
                // 先藏住自己，避免先画一帧嵌在主窗里的实色卡片
                if (ThemeStore.Glass && CanDrag && CanFloat && !_floatMode && this.IsAttachedToVisualTree()
                    && TopLevel.GetTopLevel(this) is MainWindow
                    && GlassBrushScope.IsMainGlassHost(this))
                {
                    ClearFrost();
                    Opacity = 0;
                    RequestFloat();
                }
                else if (_floatWindow is null && !_floatMode)
                {
                    // 抓屏磨砂要赶在弹窗渲染出来之前抓（此刻屏幕上还是弹窗后面的画面）
                    GrabFrostBackdrop();
                    QueueFrostApply();
                }
                // 弹窗一直挂在树上，滚动区会把上次关闭时的位置留着，
                // 再打开就从半截开始（首行被切）。每次打开都回到顶部。
                ResetScroll();
            }
            else
            {
                // 关掉就把毛玻璃底交还给主题，下次打开仍是居中的位置
                _floatFailed = false;
                CleanupFloat();
                ClearFrost();
                Opacity = 1;
            }
        }
        else if (change.Property == BoundsProperty && _card is not null)
        {
            // 宿主尺寸变了：卡片的宽度上限跟着收放
            ApplyCardSize();
        }
        else if (change.Property == CardMaxHeightProperty
                 || change.Property == CardHeightProperty
                 || change.Property == CardWidthProperty
                 || change.Property == CardWidthRatioProperty)
        {
            ApplyCardSize();
        }
        else if (change.Property == ContentMarginProperty)
        {
            ApplyContentMargin();
        }
    }

    /// <summary>
    /// 这一次按下是不是落在遮罩上。关闭放在抬起做：按下就关的话，弹窗瞬间隐藏，
    /// 紧接着的抬起会落到它下面那层（详情遮罩等）上，一次点击连带把后面的层也关掉。
    /// 抬起时弹窗还亮着，事件只走到自己这里，下面那层收不到。
    /// </summary>
    private bool _maskPressed;

    /// <summary>
    /// 点遮罩关闭。用「按下记、抬起关」：按下判一次是不是遮罩，抬起才真正关。
    /// 拖标题栏时按下不在遮罩上，松手落到遮罩也不会误关窗口。
    /// </summary>
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        _maskPressed = e.Source is Control { Classes: not null } source && source.Classes.Contains(MaskClass);
        if (_maskPressed) e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_maskPressed) return;
        _maskPressed = false;
        e.Handled = true;
        Close();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _maskPressed = false;
    }

    /// <summary>走宿主给的关闭命令，让遮罩点击与右上角按钮落在同一个出口。</summary>
    public void Close() => CloseCommand?.Execute(null);

    /// <summary>
    /// 正文滚回顶部。独立弹窗窗体被复用（字段缓存、下次直接 Show）时 IsOpen 不会翻，
    /// 宿主在每次打开 / 切换分类后主动调一次。
    /// </summary>
    public void ScrollToTop() => ResetScroll();
}
