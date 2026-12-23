// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.Controls;

/// <summary>
/// 自绘下拉选择：触发器显示当前项，点开是玻璃浮层列表，选中项只上柔色底不改边框。
/// Options 给一组 <see cref="OptionItem"/>，SelectedValue 双向绑到调用方的状态上。
/// </summary>
public partial class OptionPicker : UserControl
{
    /// <summary>Options 若是 ObservableCollection，集合内容增删也要刷新触发器文字（房间候选每次打开都会重填）。</summary>
    private INotifyCollectionChanged? _observedOptions;

    public static readonly StyledProperty<IEnumerable?> OptionsProperty =
        AvaloniaProperty.Register<OptionPicker, IEnumerable?>(nameof(Options));

    /// <summary>
    /// 单选取值后要执行的命令，参数就是被点那一项的 Value。
    /// 详情页里「选项多就收成下拉」的行靠它直接复用分段按钮的同一条命令，
    /// 不用给每种面板再补一个「选中值 → 下发」的中转属性。
    /// </summary>
    public static readonly StyledProperty<System.Windows.Input.ICommand?> CommandProperty =
        AvaloniaProperty.Register<OptionPicker, System.Windows.Input.ICommand?>(nameof(Command));

    public static readonly StyledProperty<object?> SelectedValueProperty =
        AvaloniaProperty.Register<OptionPicker, object?>(nameof(SelectedValue),
            defaultBindingMode: BindingMode.TwoWay);

    /// <summary>顶栏档：触发器就是一枚普通顶栏胶囊（无底 / 无描边、白字），浮层选中项用醒目的主题色垫。</summary>
    public static readonly StyledProperty<bool> TopbarProperty =
        AvaloniaProperty.Register<OptionPicker, bool>(nameof(Topbar));

    public bool Topbar
    {
        get => GetValue(TopbarProperty);
        set => SetValue(TopbarProperty, value);
    }

    /// <summary>小号档：触发器和浮层一起收紧，嵌在信息卡角上这类窄处用。</summary>
    public static readonly StyledProperty<bool> CompactProperty =
        AvaloniaProperty.Register<OptionPicker, bool>(nameof(Compact));

    /// <summary>窄档：只把触发器的 112 最小宽解开，高度、字号、圆角都保持原样。</summary>
    public static readonly StyledProperty<bool> TightProperty =
        AvaloniaProperty.Register<OptionPicker, bool>(nameof(Tight));

    /// <summary>胶囊形触发器：24 高配 12 圆角，左右半圆，用在卡片角上的小控件。</summary>
    public static readonly StyledProperty<bool> PillProperty =
        AvaloniaProperty.Register<OptionPicker, bool>(nameof(Pill));

    /// <summary>无底档：触发器不画自己的底与描边，嵌在外部的分组胶囊里用（如「账号 + 添加 / 退出」合成一条）。</summary>
    public static readonly StyledProperty<bool> BareProperty =
        AvaloniaProperty.Register<OptionPicker, bool>(nameof(Bare));

    public bool Bare
    {
        get => GetValue(BareProperty);
        set => SetValue(BareProperty, value);
    }

    /// <summary>触发按钮上是否显示房间胶囊。默认显示；趋势卡这类窄胶囊只留设备名，房间留在展开列表里。</summary>
    public static readonly StyledProperty<bool> ShowMetaProperty =
        AvaloniaProperty.Register<OptionPicker, bool>(nameof(ShowMeta), defaultValue: true);

    /// <summary>
    /// 行尾副标题加强档：动作属性里同名项很多（多个「开关」「功率阈值」），
    /// 服务名是唯一能区分的一项，这一档把它做成带描边的胶囊、字重加一档。
    /// </summary>
    public static readonly StyledProperty<bool> MetaStrongProperty =
        AvaloniaProperty.Register<OptionPicker, bool>(nameof(MetaStrong));

    public bool MetaStrong
    {
        get => GetValue(MetaStrongProperty);
        set => SetValue(MetaStrongProperty, value);
    }

    /// <summary>浮层是否置顶。桌面数据卡贴在桌面最底层，普通浮层会被桌面图标层压住、点不到选项；
    /// 只有这类宿主需要打开，普通页面保持默认（不压在其他应用上）。</summary>
    public static readonly StyledProperty<bool> TopmostPopupProperty =
        AvaloniaProperty.Register<OptionPicker, bool>(nameof(TopmostPopup));

    /// <summary>玻璃档：桌面组件上的下拉。触发器与浮层的悬停 / 选中一律换成白色带透明度，
    /// 压在用户自选的彩色卡面上不发灰，也不把品牌紫糊在上面。</summary>
    public static readonly StyledProperty<bool> GlassProperty =
        AvaloniaProperty.Register<OptionPicker, bool>(nameof(Glass));

    /// <summary>多选：每行是个开关，点一下勾 / 取消，浮层不关；SelectedValue 用逗号分隔的 Value 串。</summary>
    public static readonly StyledProperty<bool> MultiProperty =
        AvaloniaProperty.Register<OptionPicker, bool>(nameof(Multi));

    /// <summary>
    /// 多选档里「点行身」单独选中的那一项（用于大数字的当前值来源），和右侧多选框勾的曲线叠加集合互不影响。
    /// 只有把 <see cref="RowPicksSingle"/> 打开的下拉才用得到它。
    /// </summary>
    public static readonly StyledProperty<object?> SingleValueProperty =
        AvaloniaProperty.Register<OptionPicker, object?>(nameof(SingleValue),
            defaultBindingMode: BindingMode.TwoWay);

    /// <summary>多选档里点行身是单选当前值来源（勾选行尾多选框才动多选）；默认关，点行身仍按单选提交整组。</summary>
    public static readonly StyledProperty<bool> RowPicksSingleProperty =
        AvaloniaProperty.Register<OptionPicker, bool>(nameof(RowPicksSingle));

    public object? SingleValue
    {
        get => GetValue(SingleValueProperty);
        set => SetValue(SingleValueProperty, value);
    }

    public bool RowPicksSingle
    {
        get => GetValue(RowPicksSingleProperty);
        set => SetValue(RowPicksSingleProperty, value);
    }

    /// <summary>多选时一个都没特别勾（= 全部默认项）触发器上显示的文字。</summary>
    public static readonly StyledProperty<string> AllLabelProperty =
        AvaloniaProperty.Register<OptionPicker, string>(nameof(AllLabel), defaultValue: "全部设备（叠加）");

    /// <summary>多选时勾了不止一项的触发器文字，{0} 是项数。</summary>
    public static readonly StyledProperty<string> MultiSummaryProperty =
        AvaloniaProperty.Register<OptionPicker, string>(nameof(MultiSummary), defaultValue: "已选 {0} 项");

    /// <summary>
    /// 多选里「一台都不勾」写回去的值。空串在本控件之外另有含义（叠加卡里空串＝全部设备），
    /// 所以全取消要用一个单独的值，由调用方按自己的口径解析。
    /// </summary>
    public static readonly StyledProperty<string> MultiNoneValueProperty =
        AvaloniaProperty.Register<OptionPicker, string>(nameof(MultiNoneValue), defaultValue: "none");

    /// <summary>多选时一台都没勾，触发器上显示的文字。</summary>
    public static readonly StyledProperty<string> NoneLabelProperty =
        AvaloniaProperty.Register<OptionPicker, string>(nameof(NoneLabel), defaultValue: "未选设备");

    public string MultiNoneValue
    {
        get => GetValue(MultiNoneValueProperty);
        set => SetValue(MultiNoneValueProperty, value);
    }

    public string NoneLabel
    {
        get => GetValue(NoneLabelProperty);
        set => SetValue(NoneLabelProperty, value);
    }

    public bool Multi
    {
        get => GetValue(MultiProperty);
        set => SetValue(MultiProperty, value);
    }

    public string AllLabel
    {
        get => GetValue(AllLabelProperty);
        set => SetValue(AllLabelProperty, value);
    }

    public string MultiSummary
    {
        get => GetValue(MultiSummaryProperty);
        set => SetValue(MultiSummaryProperty, value);
    }

    public bool Glass
    {
        get => GetValue(GlassProperty);
        set => SetValue(GlassProperty, value);
    }

    public bool Pill
    {
        get => GetValue(PillProperty);
        set => SetValue(PillProperty, value);
    }

    public bool ShowMeta
    {
        get => GetValue(ShowMetaProperty);
        set => SetValue(ShowMetaProperty, value);
    }

    public bool TopmostPopup
    {
        get => GetValue(TopmostPopupProperty);
        set => SetValue(TopmostPopupProperty, value);
    }

    public bool Compact
    {
        get => GetValue(CompactProperty);
        set => SetValue(CompactProperty, value);
    }

    public bool Tight
    {
        get => GetValue(TightProperty);
        set => SetValue(TightProperty, value);
    }

    public IEnumerable? Options
    {
        get => GetValue(OptionsProperty);
        set => SetValue(OptionsProperty, value);
    }

    public object? SelectedValue
    {
        get => GetValue(SelectedValueProperty);
        set => SetValue(SelectedValueProperty, value);
    }

    public System.Windows.Input.ICommand? Command
    {
        get => GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }

    static OptionPicker()
    {
        OptionsProperty.Changed.AddClassHandler<OptionPicker>((x, _) => x.Rebind());
        SelectedValueProperty.Changed.AddClassHandler<OptionPicker>((x, _) => x.SyncSelection());
        CompactProperty.Changed.AddClassHandler<OptionPicker>((x, _) => x.SyncCompact());
        TightProperty.Changed.AddClassHandler<OptionPicker>((x, _) => x.SyncTight());
        TopbarProperty.Changed.AddClassHandler<OptionPicker>((x, _) => x.SyncTopbar());
        MaxWidthProperty.Changed.AddClassHandler<OptionPicker>((x, _) => x.SyncTight());
        PillProperty.Changed.AddClassHandler<OptionPicker>((x, _) => x.SyncPill());
        BareProperty.Changed.AddClassHandler<OptionPicker>((x, _) => x.SyncBare());
        ShowMetaProperty.Changed.AddClassHandler<OptionPicker>((x, _) => x.SyncSelection());
        MetaStrongProperty.Changed.AddClassHandler<OptionPicker>((x, _) => x.SyncMetaStrong());
        TopmostPopupProperty.Changed.AddClassHandler<OptionPicker>((x, _) => x.SyncPopupTopmost());
        GlassProperty.Changed.AddClassHandler<OptionPicker>((x, _) => x.OnGlassChanged());
        MultiProperty.Changed.AddClassHandler<OptionPicker>((x, _) => x.SyncSelection());
        SingleValueProperty.Changed.AddClassHandler<OptionPicker>((x, _) => x.SyncSelection());
        RowPicksSingleProperty.Changed.AddClassHandler<OptionPicker>((x, _) => x.SyncSelection());
        AllLabelProperty.Changed.AddClassHandler<OptionPicker>((x, _) => x.SyncSelection());
        MultiSummaryProperty.Changed.AddClassHandler<OptionPicker>((x, _) => x.SyncSelection());
        MultiNoneValueProperty.Changed.AddClassHandler<OptionPicker>((x, _) => x.SyncSelection());
        NoneLabelProperty.Changed.AddClassHandler<OptionPicker>((x, _) => x.SyncSelection());
    }

    public OptionPicker()
    {
        InitializeComponent();

        Pop.PlacementTarget = Trigger;
        Pop.Topmost = TopmostPopup;
        // 贴近屏幕边缘时自动挪回屏幕内 / 翻到另一侧：只收纵向，贴屏幕左缘时浮层会整块伸出屏幕被裁掉左边
        Pop.PlacementConstraintAdjustment = PopupPositionerConstraintAdjustment.SlideX
            | PopupPositionerConstraintAdjustment.SlideY
            | PopupPositionerConstraintAdjustment.FlipX
            | PopupPositionerConstraintAdjustment.FlipY;
        Trigger.Click += (_, _) => Pop.IsOpen = !Pop.IsOpen;

        // 抓屏磨砂的原料必须在浮层露面之前抓好：浮层一显示，那块画面就被它自己盖住了
        // （重复打开时窗口缓冲里还留着上一帧的浮层），照出来就是「浮层糊浮层」。
        Pop.PropertyChanged += (_, e) =>
        {
            if (e.Property != Popup.IsOpenProperty) return;
            if (e.NewValue is true) GrabFrostBackdrop();
        };

        Pop.Opened += (_, _) =>
        {
            // 上一轮关浮层后可能还替触发器占着「露面」状态，浮层重新打开就先把这个占位收回，
            // 免得指针一离开卡片，那份占位的收尾逻辑把刚开出来的浮层又合回去
            ClearRevealHold();
            Panel.MinWidth = Trigger.Bounds.Width;
            FitPanelHeight();
            Trigger.Classes.Add("open");
            // 控件自己也挂一个 .open：宿主（如首页趋势卡）靠它把「悬停才露面的触发器」在浮层开着时留住
            Classes.Set("open", true);
            SyncCardPickOpen(true);
            AttachWheelForwarder();
            AttachPressProbe();
            Diag($"open op={Opacity:F2}");
            // 先让浮层以闭合态挂上树，下一帧再翻到展开态，过渡才有得播；
            // 翻展开之前先把抓来的屏幕切一块铺成底，露面那一刻就已经是磨砂，不会先闪一帧实心色
            Dispatcher.UIThread.Post(() =>
            {
                ApplyFrostBackdrop();
                Panel.Classes.Add("open");
                UpdateScrollPadding();
                WriteLayoutDiag();
            }, DispatcherPriority.Render);
        };
        Pop.Closed += (_, _) =>
        {
            Trigger.Classes.Remove("open");
            Panel.Classes.Remove("open");
            // 本地画刷压着样式里的玻璃底：收起就交还，下一次打开重新抓、重新铺
            Panel.ClearValue(Border.BackgroundProperty);
            _frostShot = null;
            DetachWheelForwarder();
            DetachPressProbe();
            HoldRevealUntilPointerLeaves();
            StartDiagSampling();
        };

        // 行按钮在 ItemTemplate 里，挂事件路由接一次比每条模板写 Click 稳
        Panel.AddHandler(Button.ClickEvent, OnItemClick);
        Panel.AddHandler(PointerPressedEvent, OnItemPointerPressed, RoutingStrategies.Tunnel, true);

        // 多选的一键全选是个开关：没勾满就一键勾满（回到「全部设备」空串口径），
        // 已经勾满时再点一下就是全取消 —— 写 MultiNoneValue，浮层留着
        AllRow.Click += (_, _) =>
        {
            if (!Multi) return;
            SetCurrentValue(SelectedValueProperty, _multiAllOn ? MultiNoneValue : "");
        };

        ActualThemeVariantChanged += (_, _) => SyncTheme();
        SyncTheme();
        SyncCompact();
        SyncTight();
        SyncTopbar();
        SyncPill();
        SyncBare();
        SyncGlass();
        SyncMetaStrong();

        // 毛玻璃主题下任何玻璃窗口里的普通下拉都切成抓屏磨砂玻璃档
        _glassExplicit = Glass;
        SetGlassFromHost(_glassExplicit || GlassBrushScope.IsGlassHost(this));

        // 出现 / 消失纵向滚动条时，再决定要不要给右侧房间胶囊让出 14px
        Scroller.PropertyChanged += (_, e) =>
        {
            if (e.Property == ScrollViewer.ExtentProperty || e.Property == ScrollViewer.ViewportProperty)
                UpdateScrollPadding();
        };

        Rebind();
    }

    /// <summary>
    /// overlay 滚动条画在视口右缘：只有真的出现纵向滚动条时，内容右侧才留 14px 给房间胶囊；
    /// 内容不够高、没有滚动条时不留这道空白，避免卡片右侧空一截。
    /// 底部始终留 3px 缓冲：滚到底后最后一行不贴卡片底缘，圆角高亮条不会被边框 / 圆角裁掉。
    /// </summary>
    private void UpdateScrollPadding()
    {
        var hasBar = Scroller.Extent.Height > Scroller.Viewport.Height + 0.5;
        var inset = hasBar ? 14 : 0;
        List.Margin = new Thickness(0, 0, inset, 3);
        // 「全选」行不在滚动区里，右侧要补同一道让位：否则出现滚动条时它比下面每行宽出 14px，
        // 左右边缘跟列表对不齐（列表有这个内距、它没有）
        AllRow.Margin = new Thickness(0, 0, inset, 2);
    }

    /// <summary>
    /// 浮层的最大高度按屏幕可用高度再收一道。样式里给的（标准 460 / 小号 340）是「常规上限」，
    /// 设备几十台时内容会超过屏幕，这里压进屏幕内继续滚；选项不多时上限远大于内容，不会出滚动条。
    /// </summary>
    private void FitPanelHeight()
    {
        var top = TopLevel.GetTopLevel(this);
        var screen = top is Window win ? top.Screens.ScreenFromWindow(win) : null;
        screen ??= top?.Screens.Primary;
        if (screen is null) return;

        var cap = screen.WorkingArea.Height / Math.Max(1, screen.Scaling) * 0.82;
        if (cap > 40) Panel.MaxHeight = Math.Min(Panel.MaxHeight, cap);
    }

    /// <summary>临时布局诊断：定位列表滚不到底时 extent / viewport / 各行高的偏差。</summary>
    private void WriteLayoutDiag()
    {
        try
        {
            var panel = List.ItemsPanelRoot as Panel;
            var heights = panel?.Children.Select(c => c.Bounds.Height) ?? Enumerable.Empty<double>();
            var line = $"extent={Scroller.Extent.Height:F1} viewport={Scroller.Viewport.Height:F1} " +
                       $"listH={List.Bounds.Height:F1} scrollerH={Scroller.Bounds.Height:F1} " +
                       $"panelH={Panel.Bounds.Height:F1} items={panel?.Children.Count ?? 0} " +
                       $"heights=[{string.Join(",", heights.Select(h => h.ToString("F1")))}]";
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "optpicker-diag.log"), line + "\n");
        }
        catch { }
    }

    /// <summary>
    /// 小号档的类要挂在触发器与浮层上，而不是挂在控件自己身上：
    /// 控件自己的 Styles 只覆盖子树，选择器以自身类型打头（如 OptionPicker.compact）匹配不到自己。
    /// 关键尺寸同时写成局部值——局部值一定压过样式，不指望选择器链一路都对得上。
    /// </summary>
    private void SyncCompact()
    {
        Trigger.Classes.Set("mini", Compact);
        Panel.Classes.Set("mini", Compact);

        if (!Compact) return;

        Trigger.MinWidth = 0;
        Trigger.Height = 24;
        Trigger.Padding = new Thickness(8, 0, 6, 0);
        Cur.FontSize = 10.5;
        RoomTx.FontSize = 9.5;
        Chev.Margin = new Thickness(6, 0, 0, 0);
        // 行内的字号靠继承：浮层挂 11，列表项自己不再写死字号
        Panel.SetValue(TextBlock.FontSizeProperty, 11d);
        Panel.Padding = new Thickness(4);
    }

    /// <summary>窄档：只解开触发器的 112 最小宽，高度和字号仍按标准档。</summary>
    private void SyncTight()
    {
        // 紧贴底栏的模型下拉和旁边的胶囊按钮同排：挂上同一档淡描边，别因为深色升降档没描边而显得缺一块
        Trigger.Classes.Set("bar", Tight);
        if (Tight)
        {
            Trigger.MinWidth = 0;
            return;
        }

        if (!Compact)
        {
            // 宿主用 MaxWidth 把下拉压得比标准胶囊（112）还窄时，最小宽跟着收：
            // 否则触发器照 112 排，右对齐后会从左侧顶出控件边界
            var cap = MaxWidth;
            if (!double.IsNaN(cap) && !double.IsInfinity(cap) && cap > 0 && cap < 112)
                Trigger.MinWidth = cap;
            else
                Trigger.ClearValue(Layoutable.MinWidthProperty);
        }
    }

    /// <summary>顶栏档：类挂在触发器和浮层上，覆盖掉玻璃档的灰底选中，触发文字跟顶栏按钮同一档亮白。</summary>
    private void SyncTopbar()
    {
        Trigger.Classes.Set("topbar", Topbar);
        Panel.Classes.Set("topbar", Topbar);
    }

    /// <summary>胶囊形：类挂在触发器上，圆角在模板里的 Border 上，只能靠样式改。</summary>
    private void SyncPill()
    {
        Trigger.Classes.Set("pill", Pill);
        if (!Pill) return;

        // 样式里的 /template/ 选择器万一没命中（模板还没套上时），这里直接给本地值兜底
        foreach (var border in Trigger.GetVisualDescendants().OfType<Border>())
            if (border.Name is "Bd" or "Hov") border.CornerRadius = new CornerRadius(12);
    }

    /// <summary>
    /// 无底档：类挂在触发器上，把底色 / 描边交给外面那枚分组胶囊；
    /// 触发器撑满宿主给的宽度，文字仍可截断、箭头永远贴右。
    /// </summary>
    private void SyncBare()
    {
        Trigger.Classes.Set("bare", Bare);
    }

    /// <summary>
    /// 玻璃档的类同样挂在触发器和浮层上：悬停底、选中底、箭头浓淡都在这两处生效，
    /// 挂控件自身匹配不到自己的样式（同 Compact / Pill 的理由）。
    /// </summary>
    private void SyncGlass()
    {
        // 触发器胶囊只在主界面 / 桌面组件上切玻璃胶囊；独立玻璃浮窗（如小爱管家）里的下拉保持普通实底胶囊，
        // 只有弹出面板走抓屏磨砂
        var triggerGlass = _glassExplicit || (ThemeStore.Glass && GlassBrushScope.IsMainGlassHost(this));
        Trigger.Classes.Set("glass", triggerGlass);
        Panel.Classes.Set("glass", Glass);
    }

    /// <summary>XAML / 调用方显式指定的 Glass=True（桌面组件用）；主题切到毛玻璃时普通下拉临时也走玻璃档。</summary>
    private bool _glassExplicit;

    /// <summary>控件自己按宿主环境重算 Glass 时置位：这段赋值不算「显式指定」，不能改写 <see cref="_glassExplicit"/>。</summary>
    private bool _syncingGlass;

    /// <summary>
    /// XAML / 调用方给 Glass 赋值（构造返回后才会发生，不能只在构造函数里读一次，否则
    /// 显式 Glass=True 会被后面挂树时的宿主判断重置成 false，玻璃档整体失效、文字退回实色蓝灰）。
    /// </summary>
    private void OnGlassChanged()
    {
        if (!_syncingGlass) _glassExplicit = Glass;
        SyncGlass();
    }

    /// <summary>内部按宿主环境重算 Glass（主题切换 / 挂树），结果同时刷新触发器与浮层上的玻璃类。</summary>
    private void SetGlassFromHost(bool value)
    {
        _syncingGlass = true;
        try
        {
            Glass = value;
        }
        finally
        {
            _syncingGlass = false;
        }
        SyncGlass();
    }

    private void OnThemeStoreChanged()
    {
        SetGlassFromHost(_glassExplicit || GlassBrushScope.IsGlassHost(this));
        // 浮层还开着时切回深 / 浅色：本地磨砂底交还样式里的实色底，别留着上一档的玻璃
        if (!Glass && Pop.IsOpen)
        {
            Panel.ClearValue(Border.BackgroundProperty);
            _frostShot = null;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ThemeStore.Changed -= OnThemeStoreChanged;
        ThemeStore.Changed += OnThemeStoreChanged;
        SetGlassFromHost(_glassExplicit || GlassBrushScope.IsGlassHost(this));
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ThemeStore.Changed -= OnThemeStoreChanged;
    }

    /// <summary>
    /// 强副标题的类同样挂在触发器与浮层上，而不是控件自己身上：
    /// 控件自己的 Styles 只覆盖子树，以自身类型打头的选择器匹配不到自己（同 Compact / Pill）。
    /// </summary>
    private void SyncMetaStrong()
    {
        Trigger.Classes.Set("meta-strong", MetaStrong);
        Panel.Classes.Set("meta-strong", MetaStrong);
    }

    // ---------- 抓屏磨砂：玻璃档浮层的底不是一层固定色，而是「它盖住的那块画面」糊出来的 ----------

    /// <summary>浮层露面之前抓到的那一块屏幕像素（物理像素，未模糊）。</summary>
    private ScreenFrost.Shot? _frostShot;

    /// <summary>
    /// 抓一块「浮层将要盖住」的屏幕底图。范围以触发器为中心上下各留 380 DIP：
    /// 浮层默认贴下方展开、贴屏幕底部时向上翻，两种落点都要包进来。
    /// 抓不到就正常返回，浮层退回样式里的那层半透明玻璃底 —— 不留空白，也不影响开合。
    /// </summary>
    private void GrabFrostBackdrop()
    {
        _frostShot = null;
        if (!Glass) return;

        // 没有抓屏能力（macOS）：露面前就把固定实心底铺好，别等布局帧（浮层是半透明面板，等不起）
        if (!ScreenFrost.Available)
        {
            Panel.Background = new SolidColorBrush(ScreenFrost.SolidFallback);
            return;
        }

        var top = TopLevel.GetTopLevel(this);
        if (top is null || Trigger.Bounds.Width < 2) return;

        var scale = top.RenderScaling;
        var origin = Trigger.PointToScreen(new Point(0, 0));
        // 横向：浮层右缘对齐触发器，但宽度随内容长出来（长设备名反向往左扩），所以左侧要多留
        const double padLeft = 280;
        const double padRight = 40;
        // 纵向：浮层最高 300 DIP（mini 188），上下各 380 覆盖「往下展开」与「贴底向上翻」
        const double verticalSpan = 380;

        _frostShot = ScreenFrost.Grab(new PixelRect(
            (int)Math.Round(origin.X - padLeft * scale),
            (int)Math.Round(origin.Y - verticalSpan * scale),
            (int)Math.Round((Trigger.Bounds.Width + padLeft + padRight) * scale),
            (int)Math.Round((Trigger.Bounds.Height + verticalSpan * 2) * scale)));
    }

    /// <summary>
    /// 从抓好的像素里切出浮层那一块，模糊 + 压暗后铺成底。
    /// 浮层落到抓取范围之外、或抓图整个失败时什么都不做，保留原来的玻璃底。
    /// </summary>
    private void ApplyFrostBackdrop()
    {
        if (!Glass || Panel.Bounds.Width < 2 || Panel.Bounds.Height < 2) return;

        // 没有抓屏能力（macOS）：玻璃档浮层退回固定实心底，别留一层半透明透出壁纸
        if (!ScreenFrost.Available)
        {
            Panel.Background = new SolidColorBrush(ScreenFrost.SolidFallback);
            return;
        }

        var brush = ScreenFrost.Slice(_frostShot, Panel, dim: 0.42, tint: Color.FromRgb(0x0F, 0x14, 0x22));
        if (brush is null)
        {
            // 抓图失败（远程桌面 / 抓取区没覆盖到浮层）：同样退回实心底
            Panel.Background = new SolidColorBrush(ScreenFrost.SolidFallback);
            return;
        }
        Panel.Background = brush;
    }

    private void SyncTheme()
    {        if (ActualThemeVariant == ThemeVariant.Light) Panel.Classes.Add("light");
        else Panel.Classes.Remove("light");
    }

    private void SyncPopupTopmost()
    {
        if (Pop is not null) Pop.Topmost = TopmostPopup;
    }

    private void Rebind()
    {
        if (_observedOptions is not null)
            _observedOptions.CollectionChanged -= OnOptionsCollectionChanged;
        _observedOptions = Options as INotifyCollectionChanged;
        if (_observedOptions is not null)
            _observedOptions.CollectionChanged += OnOptionsCollectionChanged;

        List.ItemsSource = Options;
        SyncSelection();
    }

    private void OnOptionsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => SyncSelection();

    private void SyncSelection()
    {
        // 多选档的类挂在浮层上：一开就是好几行同时勾着，选中底要收成淡色（见 axaml）。
        // 不能挂控件自身——以自身类型打头的选择器匹配不到自己（同 Compact / Pill）
        Panel.Classes.Set("multi", Multi);
        HintRow.IsVisible = Multi && RowPicksSingle;

        if (Multi)
        {
            SyncMultiSelection();
            return;
        }

        AllRow.IsVisible = false;
        string? current = null;
        string? meta = null;
        if (Options is IEnumerable items)
        {
            foreach (var raw in items)
            {
                if (raw is not IPickOption option) continue;
                option.ShowCheck = false;
                option.IsPrimary = false;
                option.IsSelected = Equals(option.Value, SelectedValue);
                if (option.IsSelected)
                {
                    current = option.TriggerLabel;
                    meta = option.Meta;
                }
            }
        }

        Cur.Text = current ?? "选择";
        // 触发器上的房间标注跟着选中项走，排在名称后面；趋势卡可关掉，房间只留在展开列表里
        RoomTx.Text = meta ?? "";
        Room.IsVisible = ShowMeta && !string.IsNullOrEmpty(meta);
    }

    /// <summary>
    /// 多选：SelectedValue 是逗号分隔的 Value 串，空串 = 全部默认项（见 <see cref="MiHomeHub.Models.OptionItem.IsDefaultOn"/>），
    /// <see cref="MultiNoneValue"/> = 一台都不勾（全选再点一下）。
    /// 触发器只报口径：全选就说 AllLabel，一台不勾说 NoneLabel，勾一台报设备名，多台报「叠加 N 台」。
    /// </summary>
    private void SyncMultiSelection()
    {
        var chosen = new List<IPickOption>();
        var all = new List<IPickOption>();
        var explicitPick = false;
        var none = false;

        if (Options is IEnumerable items)
            foreach (var item in items)
                if (item is IPickOption option) all.Add(option);

        // 行身单选出来的「当前值来源」：只标这一项，按曲线勾选仍看右侧多选框
        IPickOption? primaryOption = null;
        if (RowPicksSingle)
        {
            var primaryKey = PickValueOf(SingleValue);
            if (primaryKey.Length > 0)
                primaryOption = all.FirstOrDefault(o => PickValueOf(o) == primaryKey);
        }
        foreach (var option in all) option.IsPrimary = ReferenceEquals(option, primaryOption);

        var total = all.Count;
        if (total > 0)
        {
            var raw = SelectedValue as string ?? SelectedValue?.ToString() ?? "";
            // 全取消是个独立口径：空串在调用方那边另有含义，别把两者混成同一个状态
            none = raw.Length > 0 && raw.Trim() == MultiNoneValue;

            HashSet<string>? picked = null;
            if (raw.Length > 0 && !none)
            {
                picked = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToHashSet(StringComparer.Ordinal);
                explicitPick = picked.Count > 0;
            }

            foreach (var option in all)
            {
                var value = PickValueOf(option);
                option.IsSelected = none ? false
                    : picked is null ? option.IsDefaultOn
                    : picked.Contains(value);
                // 选项多于一项才摆多选框：只有一台设备时没有「选哪几台」可言
                option.ShowCheck = total > 1;
                if (option.IsSelected) chosen.Add(option);
            }

            // 「全选」勾不勾，看当前勾到的这一组是不是就等于默认那组（全部设备叠加）。
            // 手动勾成同一组也算（ToggleMulti 会把它归一回空串），不能只看显式/默认两种口径
            var on = chosen.Select(PickValueOf).ToHashSet(StringComparer.Ordinal);
            var onByDefault = all.Where(o => o.IsDefaultOn).Select(PickValueOf).ToHashSet(StringComparer.Ordinal);
            _multiAllOn = !none && on.Count > 0 && on.SetEquals(onByDefault);
        }
        else
        {
            _multiAllOn = false;
        }

        // 一键全选行：和列表项同一套行样式；当前就是全部叠加时勾上
        AllRow.IsVisible = total > 1;
        AllRow.Classes.Set("is-on", _multiAllOn);

        // 全取消：卡上就是「一台都不叠」，触发器照实说，不报成「全部设备」
        if (none)
        {
            Cur.Text = NoneLabel;
            RoomTx.Text = "";
            Room.IsVisible = false;
            return;
        }

        // 点行身单独选了当前值来源：触发器显示这一项；曲线叠加的勾选仍由右侧多选框决定
        if (primaryOption is not null)
        {
            ShowChosen(primaryOption);
            return;
        }

        // 只有一台设备时「全部叠加」就是它本身，直接报它的名字，不用一句笼统的全选
        if (!explicitPick && total == 1 && chosen.Count == 1)
        {
            ShowChosen(chosen[0]);
            return;
        }

        if (chosen.Count == 0)
            Cur.Text = AllLabel;
        else if (chosen.Count == 1)
        {
            ShowChosen(chosen[0]);
            return;
        }
        else
            Cur.Text = string.Format(MultiSummary, chosen.Count);

        RoomTx.Text = "";
        Room.IsVisible = false;
    }

    /// <summary>当前是不是「全部设备叠加」：全选行据此决定这一下是勾满还是全取消。</summary>
    private bool _multiAllOn;

    private void ShowChosen(IPickOption option)
    {
        Cur.Text = option.TriggerLabel;
        RoomTx.Text = option.Meta ?? "";
        Room.IsVisible = ShowMeta && !string.IsNullOrEmpty(option.Meta);
    }

    private static string PickValueOf(IPickOption option) =>
        option.Value as string ?? option.Value?.ToString() ?? "";

    private static string PickValueOf(object? raw) =>
        raw as string ?? raw?.ToString() ?? "";

    private void OnItemClick(object? sender, RoutedEventArgs args)
    {
        // 「全选」行有自己的 Click，别让它落进单行提交 / 关闭浮层那条路
        if (IsInAllRow(args.Source as Visual)) return;

        // Click 的 Source 在不同模板下可能是文字/内容层，不一定是按钮本身；
        // 往上找带 IPickOption 的那个按钮，避免菜单关了却没写回选中值。
        if (ItemButtonOf(args.Source as Visual) is { Tag: IPickOption option })
        {
            if (DataContext is SpecPropVm vm) vm.Arm();
            // 多选每点一下就是一个开关：写回新的逗号串，浮层留着继续勾。
            // 点行尾多选框才算多选开关；点行身表示单选这一项，写回它的值后收起。
            // 按下时已经翻过一次（桌面浮层收不到 Click 的兜底），这里把同一行紧跟的 Click 吃掉，别翻回去
            if (Multi)
            {
                if (IsInCheck(args.Source as Visual))
                {
                    if (ReferenceEquals(option, _multiPressed) &&
                        (DateTime.UtcNow - _multiPressedAt).TotalMilliseconds < 500)
                    {
                        _multiPressed = null;
                        return;
                    }
                    ToggleMulti(option);
                    return;
                }
                if (RowPicksSingle)
                    SetCurrentValue(SingleValueProperty, option.Value);
                else
                    CommitPick(option);
                Pop.IsOpen = false;
                return;
            }
            CommitPick(option);
        }
        Pop.IsOpen = false;
    }

    /// <summary>这一下是不是点在行尾多选框上（含它周围那圈透明热区）。</summary>
    private static bool IsInCheck(Visual? source)
    {
        for (var visual = source; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is Border b && (b.Classes.Contains("Check") || b.Classes.Contains("CheckHit")))
                return true;
            if (visual is Button) return false;
            if (visual is TopLevel) break;
        }
        return false;
    }

    /// <summary>
    /// 单选取值：写回 SelectedValue，并在真正变了以后执行 Command。
    /// 详情页里「选项多就收成下拉」的那些行靠这个直接复用分段按钮的同一个命令；
    /// 按下与 Click 两条路都会走到这里，值没变就不重复下发。
    /// </summary>
    private void CommitPick(IPickOption option)
    {
        var changed = !Equals(GetValue(SelectedValueProperty), option.Value);
        SetCurrentValue(SelectedValueProperty, option.Value);
        if (!changed) return;
        if (Command is { } command && command.CanExecute(option.Value))
            command.Execute(option.Value);
    }

    /// <summary>按下就落选：桌面浮层压在桌面上时，按钮的 Click 偶发收不到；
    /// 直接按指针命中的行提交，菜单随即可关闭（多选除外，它要留在场上接着勾）。</summary>
    private void OnItemPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(Panel).Properties.IsLeftButtonPressed) return;
        if (ItemButtonOf(e.Source as Visual) is not { Tag: IPickOption option }) return;

        if (DataContext is SpecPropVm vm) vm.Arm();
        if (Multi)
        {
            if (IsInCheck(e.Source as Visual))
            {
                _multiPressed = option;
                _multiPressedAt = DateTime.UtcNow;
                ToggleMulti(option);
            }
            else
            {
                // 点行身：多选下拉里单独挑「当前值来源」，不动右侧勾选的曲线叠加集合
                if (RowPicksSingle)
                    SetCurrentValue(SingleValueProperty, option.Value);
                else
                    CommitPick(option);
                Pop.IsOpen = false;
            }
            e.Handled = true;
            return;
        }
        CommitPick(option);
        Pop.IsOpen = false;
        e.Handled = true;
    }

    /// <summary>多选里按下过的那一行（同一行紧跟的 Click 要吞掉，避免一次点击翻两次）。</summary>
    private IPickOption? _multiPressed;

    private DateTime _multiPressedAt;

    private bool IsInAllRow(Visual? source)
    {
        for (var visual = source; visual is not null; visual = visual.GetVisualParent())
        {
            if (ReferenceEquals(visual, AllRow)) return true;
            if (visual is TopLevel) break;
        }
        return false;
    }

    /// <summary>
    /// 多选里点了一行：把当前勾选集合翻转这一项。
    /// 结果正好等于「全部默认项」时回写空串，让口径回到默认（以后新增设备也会自动跟进来）；
    /// 一项都不剩就是全取消，写 <see cref="MultiNoneValue"/>，别强行回落成「全部叠加」。
    /// </summary>
    private void ToggleMulti(IPickOption option)
    {
        var all = new List<IPickOption>();
        var defaults = new HashSet<string>(StringComparer.Ordinal);
        var checkedValues = new HashSet<string>(StringComparer.Ordinal);
        if (Options is IEnumerable items)
        {
            foreach (var raw in items)
            {
                if (raw is not IPickOption o) continue;
                all.Add(o);
                var value = PickValueOf(o);
                if (o.IsDefaultOn) defaults.Add(value);
                if (o.IsSelected) checkedValues.Add(value);
            }
        }

        var hit = PickValueOf(option);
        if (!checkedValues.Remove(hit)) checkedValues.Add(hit);
        if (checkedValues.Count == 0)
        {
            SetCurrentValue(SelectedValueProperty, MultiNoneValue);
            return;
        }

        var joined = string.Join(",", all.Select(PickValueOf).Where(checkedValues.Contains));
        var isDefault = checkedValues.Count == defaults.Count && checkedValues.SetEquals(defaults);
        SetCurrentValue(SelectedValueProperty, isDefault ? "" : joined);
    }

    private static Button? ItemButtonOf(Visual? source)
    {
        for (var visual = source; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is Button { Tag: IPickOption }) return (Button)visual;
            // 浮层的根是 TopLevel：往上走到这里就说明已经出了本控件所在的模板。
            if (visual is TopLevel) break;
        }
        return null;
    }

    /// <summary>宿主窗口收起时（如托盘菜单）跟着关掉浮层，Popup 不会随窗口 Hide 一起消失。</summary>
    public void CloseDropDown()
    {
        Pop.IsOpen = false;
        // 宿主窗口都要收起来了，不再替触发器占位，直接交还悬停状态
        ClearRevealHold();
        DropReveal();
    }

    /// <summary>桌面卡是贴桌面的特殊窗口，按钮自己的 Click 常被窗口层的拖动命中判定吃掉；
    /// 由宿主在命中下拉区域时直接开合，绕开这条丢失的点击链。</summary>
    public void ToggleDropDown() => Pop.IsOpen = !Pop.IsOpen;

    /// <summary>浮层开着期间记下的按下点（顶层坐标），用来判断「收起它的那一下点在哪儿」。</summary>
    private Point? _hostPressPoint;

    private DateTime _hostPressAt;

    private TopLevel? _pressRoot;

    private void AttachPressProbe()
    {
        DetachPressProbe();
        _pressRoot = TopLevel.GetTopLevel(this);
        _pressRoot?.AddHandler(PointerPressedEvent, OnHostPointerPressed, RoutingStrategies.Tunnel, true);
    }

    private void DetachPressProbe()
    {
        // 只摘监听：按下点还要留给关浮层时判断点在哪儿
        _pressRoot?.RemoveHandler(PointerPressedEvent, OnHostPointerPressed);
    }

    private void OnHostPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_pressRoot is null) return;
        _hostPressPoint = e.GetPosition(_pressRoot);
        _hostPressAt = DateTime.UtcNow;
    }

    /// <summary>关浮层后仍替触发器占着「露面」状态的宿主（等指针离开它再交还）。</summary>
    private Control? _revealHold;

    /// <summary>占位期间挂指针移动兜底的顶层。</summary>
    private TopLevel? _revealHoldRoot;

    /// <summary>
    /// 关掉浮层后，把「触发器保持露面」的类留到指针真的离开宿主为止，而不是当场摘。
    /// <para>
    /// 点空白取消的那一下先被 LightDismiss 的透明层吃掉：光标明明还压在卡片上，
    /// 卡片这一帧的 <c>:pointerover</c> 却是空的（悬停挂在那层透明层上），要等下一次重画
    /// 才算回卡片。若关浮层时当场摘类，两枚胶囊会先淡出、下一帧再淡回 —— 就是那一下「闪」。
    /// </para>
    /// <para>
    /// 所以判断不看悬停状态（刚关时它是过期的），只看坐标：收起它的那一下点在宿主卡片上，
    /// 就把类留着，交给 <c>PointerExited</c> / 后续指针移动的位置来收尾；点在卡片外则照常淡出。
    /// </para>
    /// </summary>
    private void HoldRevealUntilPointerLeaves()
    {
        var host = FindRevealHost();
        var press = _hostPressPoint;
        var fresh = press is not null && (DateTime.UtcNow - _hostPressAt).TotalMilliseconds < 800;

        if (host is null || !fresh || !HitHost(host, press!.Value, _pressRoot))
        {
            Diag($"drop host={(host is null ? "null" : "ok")} press={(press is null ? "-" : "ok")} fresh={fresh}");
            DropReveal();
            return;
        }

        ClearRevealHold();
        _revealHold = host;
        host.PointerExited += OnRevealHostPointerExited;
        _revealHoldRoot = TopLevel.GetTopLevel(host);
        _revealHoldRoot?.AddHandler(PointerMovedEvent, OnRevealHostPointerMoved, RoutingStrategies.Tunnel, true);
        Diag($"hold size={host.Bounds.Size}");
    }

    private void OnRevealHostPointerMoved(object? sender, PointerEventArgs e)
    {
        var host = _revealHold;
        if (host is null) return;

        var root = _revealHoldRoot ?? TopLevel.GetTopLevel(host);
        if (root is null) return;

        if (!HitHost(host, e.GetPosition(root), root)) ReleaseRevealHold("move-out");
    }

    private void OnRevealHostPointerExited(object? sender, PointerEventArgs e) => ReleaseRevealHold("host-exit");

    /// <summary>指针已不在宿主的卡片上：占位到期，把「露面」类摘掉，两枚胶囊正常淡出。</summary>
    private void ReleaseRevealHold(string reason)
    {
        ClearRevealHold();
        Diag($"release {reason}");
        DropReveal();
    }

    /// <summary>只拆占位用的监听，不动已经挂上的类（浮层重开、窗口收起时用）。</summary>
    private void ClearRevealHold()
    {
        if (_revealHold is not null)
            _revealHold.PointerExited -= OnRevealHostPointerExited;
        _revealHoldRoot?.RemoveHandler(PointerMovedEvent, OnRevealHostPointerMoved);
        _revealHold = null;
        _revealHoldRoot = null;
    }

    private void DropReveal()
    {
        Classes.Set("open", false);
        SyncCardPickOpen(false);
    }

    /// <summary>点（顶层坐标）是否落在宿主矩形里；宿主可能在滚动区 / 变换里，用 TranslatePoint 换算。</summary>
    private static bool HitHost(Control host, Point point, TopLevel? root)
    {
        root ??= TopLevel.GetTopLevel(host);
        if (root is null) return false;

        var origin = host.TranslatePoint(new Point(0, 0), root);
        if (origin is null) return false;
        return new Rect(origin.Value, host.Bounds.Size).Contains(point);
    }

    /// <summary>
    /// 谁在替触发器挡住「平时不露面」：首页趋势卡是整张 Border（两个下拉要一起留在场上），
    /// 桌面数据卡是同级的 UserControl。规律一样：先找挂着 TrendCard 的 Border，
    /// 找不到就退回最近的 UserControl 祖先。
    /// </summary>
    private Control? FindRevealHost()
    {
        var ancestors = this.GetVisualAncestors().ToList();
        Control? card = ancestors.OfType<Border>().FirstOrDefault(b => b.Classes.Contains("TrendCard"));
        if (card is not null) return card;
        return ancestors.OfType<UserControl>().FirstOrDefault();
    }

    // ---------- 临时诊断：定位「点空白收起时胶囊闪一下」（定位完删掉） ----------
    private DispatcherTimer? _diagTimer;
    private DateTime _diagStart;

    private void Diag(string text)
    {
        try
        {
            var card = this.GetVisualAncestors().OfType<Border>()
                .FirstOrDefault(b => b.Classes.Contains("TrendCard"));
            var ops = card is null
                ? "-"
                : string.Join("|", card.GetVisualDescendants().OfType<OptionPicker>()
                    .Select(p => $"{p.Opacity:F2}{(p.Classes.Contains("open") ? "*" : "")}"));
            var line = $"[{DateTime.Now:mm:ss.fff}] {text} op={Opacity:F2} ops=[{ops}] " +
                       $"card={(card is null ? "-" : string.Join("|", card.Classes))} " +
                       $"cardOver={(card?.IsPointerOver.ToString() ?? "-")}";
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "pick-reveal.log"), line + "\n");
        }
        catch { }
    }

    private void StartDiagSampling()
    {
        _diagTimer?.Stop();
        _diagStart = DateTime.UtcNow;
        _diagTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(10), DispatcherPriority.Background, (_, _) =>
        {
            var ms = (DateTime.UtcNow - _diagStart).TotalMilliseconds;
            Diag($"t={ms:F0}ms");
            if (ms > 420) _diagTimer?.Stop();
        });
        _diagTimer.Start();
    }

    /// <summary>
    /// 首页趋势卡同一张卡上有两个下拉（设备来源 + 时间范围）。浮层一开，卡片就收不到 :pointerover，
    /// 旁边那个触发器会跟着消失；这里给整张卡挂一个 .pick-open，让两个触发器一起留在场上。
    /// 关掉时先看卡里还有没有别的浮层开着，最后一个小号才摘类。
    /// </summary>
    private void SyncCardPickOpen(bool open)
    {
        var card = this.GetVisualAncestors().OfType<Border>()
            .FirstOrDefault(b => b.Classes.Contains("TrendCard") || b.Classes.Contains("AirCard"));
        if (card is null) return;

        if (open)
        {
            card.Classes.Add("pick-open");
            return;
        }

        if (card.GetVisualDescendants().OfType<OptionPicker>()
                .Any(p => !ReferenceEquals(p, this) && p.Classes.Contains("open")))
            return;
        card.Classes.Remove("pick-open");
    }

    /// <summary>浮层打开期间挂到所在窗口上的滚轮拦截宿主。</summary>
    private TopLevel? _wheelHost;

    /// <summary>
    /// Windows 上 Popup 收不到滚轮（AvaloniaUI/Avalonia#16646）：滚轮按光标坐标命中的是浮层底下那层，
    /// 于是滚下拉时背后的内容（侧边栏、设备列表）跟着滚。这里在窗口的隧道阶段先拦一道：
    /// 光标压在浮层卡片上就把滚轮量转给浮层列表，并标记 Handled 挡住背后。
    /// </summary>
    private void AttachWheelForwarder()
    {
        if (_wheelHost != null) return;
        _wheelHost = TopLevel.GetTopLevel(this);
        _wheelHost?.AddHandler(PointerWheelChangedEvent, OnPreviewWheel, RoutingStrategies.Tunnel, true);
    }

    private void DetachWheelForwarder()
    {
        if (_wheelHost == null) return;
        _wheelHost.RemoveHandler(PointerWheelChangedEvent, OnPreviewWheel);
        _wheelHost = null;
    }

    private void OnPreviewWheel(object? sender, PointerWheelEventArgs e)
    {
        var host = TopLevel.GetTopLevel(Panel);
        if (!Pop.IsOpen || _wheelHost == null || host == null) return;

        // 光标的屏幕像素坐标 vs 浮层卡片的屏幕像素矩形（各自从所在 TopLevel 换算，跨窗口也成立）
        var cursor = _wheelHost.PointToScreen(e.GetPosition(_wheelHost));
        var origin = host.PointToScreen(Panel.Bounds.Position);
        var scale = host.RenderScaling;
        var card = new Rect(origin.X, origin.Y, Panel.Bounds.Width * scale, Panel.Bounds.Height * scale);
        if (!card.Contains(new Point(cursor.X, cursor.Y))) return;

        // 一步滚一格选项；到顶/到底就地夹住，不把空白滚出来
        var offset = Scroller.Offset;
        var y = Math.Clamp(offset.Y - e.Delta.Y * 34, 0, Math.Max(0, Scroller.Extent.Height - Scroller.Viewport.Height));
        Scroller.Offset = new Vector(offset.X, y);
        e.Handled = true;
    }
}
