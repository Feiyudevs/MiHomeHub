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
    /// 标题栏按住可拖动，默认开启，不用每个弹窗再单独写一次。
    /// 独立弹窗窗体（整窗就是这张卡片）拖的是窗口；嵌在主窗口里的弹窗拖的是卡片本身，
    /// 主窗口不动。铺满父窗口、尺寸跟着宿主对齐的遮罩型窗体（触发条件 / 添加动作这类）
    /// 仍要显式关掉，拖了会和遮罩错位。
    /// </summary>
    public static readonly StyledProperty<bool> CanDragProperty =
        AvaloniaProperty.Register<DialogPopup, bool>(nameof(CanDrag), true);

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

    public bool CanDrag
    {
        get => GetValue(CanDragProperty);
        set => SetValue(CanDragProperty, value);
    }

    static DialogPopup()
    {
        // 运行中改了 CanDrag 就顺手把标题栏的手型光标换过来
        CanDragProperty.Changed.AddClassHandler<DialogPopup>((popup, _) => popup.UpdateHeaderCursor());
    }

    /// <summary>模板里的标题栏，拖动与手型光标都挂在它上面。</summary>
    private Control? _header;

    /// <summary>模板里的卡片本体：嵌在主窗口里时拖的是它，不是窗口。</summary>
    private Border? _card;

    /// <summary>模板里的正文滚动区：每次打开都回到顶部，不留上次的滚动位置。</summary>
    private ScrollViewer? _scroll;

    /// <summary>滚动区里装正文的那层：底部留白挂在它身上，留白算进滚动范围，跟着内容一起滚。</summary>
    private ContentPresenter? _body;

    /// <summary>拖卡片时记下按下位置和当时的位移，移动量按差值算，不会越拖越飘。</summary>
    private Point _pressPoint;
    private Vector _pressOffset;
    private bool _draggingCard;

    /// <summary>
    /// 宿主是不是主窗口：主窗口里的弹窗（设置、数据看板编辑、场景编辑…）只拖卡片自己，
    /// 卡片跟着遮罩一起居中摆着，拖它不该把整个软件挪走；
    /// 其余都是独立弹窗窗体（整窗就是这张卡片），拖标题栏等于拖窗口。
    /// </summary>
    private static bool IsMainWindowHost(Window win) =>
        Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
        && ReferenceEquals(win, desktop.MainWindow);

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);

        if (e.NameScope.Find<Border>("DialogCard") is { } card)
            _card = card;

        if (e.NameScope.Find<ContentPresenter>("DialogBody") is { } body)
            _body = body;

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

        // 模板里的标题栏（Panel 名为 DialogHeader）负责拖动
        if (e.NameScope.Find<Control>("DialogHeader") is { } header)
        {
            _header = header;
            header.PointerPressed -= OnHeaderPressed;
            header.PointerPressed += OnHeaderPressed;
            header.PointerMoved -= OnHeaderMoved;
            header.PointerMoved += OnHeaderMoved;
            header.PointerReleased -= OnHeaderReleased;
            header.PointerReleased += OnHeaderReleased;
            header.PointerCaptureLost -= OnHeaderCaptureLost;
            header.PointerCaptureLost += OnHeaderCaptureLost;
            UpdateHeaderCursor();
        }

        ApplyCardSize();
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
        var ratio = CardWidthRatio;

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

        _card.MaxHeight = max;

        // 固定高度的弹窗（CardHeight 给了值）只靠 MaxHeight 收不回来：Height 与 MaxHeight
        // 同时存在时按 Height 排，卡片照样顶出宿主，被外层圆角面板一刀切掉底部圆角和底距。
        // 这里把高度本身也钉在可用范围里；没给 CardHeight（自适应）就交回模板绑定。
        _card.Height = double.IsNaN(CardHeight) ? double.NaN : Math.Min(CardHeight, max);
    }

    private void UpdateHeaderCursor()
    {
        if (_header is null) return;
        _header.Cursor = CanDrag ? new Cursor(StandardCursorType.SizeAll) : Cursor.Default;
    }

    private void OnHeaderPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!CanDrag) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (TopLevel.GetTopLevel(this) is not Window win) return;

        // 标题栏上压着按钮（关闭 / 动作钮）时让按钮自己吃这次点击，不要变成拖动
        if (e.Source is Visual source &&
            (source is Button || source.GetVisualAncestors().OfType<Button>().Any())) return;

        if (IsMainWindowHost(win))
        {
            if (_card is null) return;
            _draggingCard = true;
            _pressPoint = e.GetPosition(this);
            _pressOffset = CurrentCardOffset();
            e.Pointer.Capture(_header);
        }
        else
        {
            win.BeginMoveDrag(e);
        }

        e.Handled = true;
    }

    private void OnHeaderMoved(object? sender, PointerEventArgs e)
    {
        if (!_draggingCard || _card is null) return;

        var offset = ClampCardOffset(_pressOffset + (e.GetPosition(this) - _pressPoint));
        _card.RenderTransform = new TranslateTransform(offset.X, offset.Y);
        e.Handled = true;
    }

    private void OnHeaderReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_draggingCard) return;
        _draggingCard = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnHeaderCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _draggingCard = false;

    private Vector CurrentCardOffset() =>
        _card?.RenderTransform is TranslateTransform t ? new Vector(t.X, t.Y) : default;

    /// <summary>卡片拖出去也不能离开弹窗外壳：左沿不出左边、右沿不出右边，上下同理。</summary>
    private Vector ClampCardOffset(Vector offset)
    {
        if (_card is null) return offset;

        var card = _card.Bounds;
        var area = Bounds;

        var x = offset.X;
        var y = offset.Y;
        if (card.Width <= area.Width) x = Math.Clamp(x, -card.X, area.Width - card.Right);
        if (card.Height <= area.Height) y = Math.Clamp(y, -card.Y, area.Height - card.Bottom);
        return new Vector(x, y);
    }

    private void ResetCardOffset()
    {
        _draggingCard = false;
        if (_card is not null) _card.RenderTransform = null;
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
                // 弹窗一直挂在树上，滚动区会把上次关闭时的位置留着，
                // 再打开就从半截开始（首行被切）。每次打开都回到顶部。
                ResetScroll();
            }
            else
            {
                // 关掉就把位移清掉，下次打开仍是居中的位置
                ResetCardOffset();
            }
        }
        else if (change.Property == BoundsProperty && _card is not null)
        {
            // 宿主尺寸变了：卡片的宽度上限跟着收放，挪过的卡片也收回弹窗范围内
            ApplyCardSize();
            if (CurrentCardOffset() != default)
            {
                var offset = ClampCardOffset(CurrentCardOffset());
                _card.RenderTransform = new TranslateTransform(offset.X, offset.Y);
            }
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
