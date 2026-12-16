// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Styling;

namespace MiHomeHub.Controls;

/// <summary>
/// 大圆角窗体基类：外壳（投影 + 大圆角卡片 + 1px 描边 + 圆角裁剪）由本类自绘，派生窗只写里面的内容。
///
/// 用法：正文照常直接写在窗口标签里，不需要自己再包一层壳。
/// <code>
/// &lt;ctl:SurfaceWindow x:Class="..." SurfaceCornerRadius="20" ShadowMargin="34" UseShadowHost="True"&gt;
///     &lt;Grid&gt; … &lt;/Grid&gt;
/// &lt;/ctl:SurfaceWindow&gt;
/// </code>
///
/// 三层分工沿用主窗原来那套，不要合并：
/// 1. <c>SurfaceShadow</c>：只画投影，不参与命中；影子窗模式（<see cref="CustomWindow.UseShadowHost"/>）下
///    由独立影子窗 <see cref="ShadowWindow"/> 承载，这一层隐藏；
/// 2. <c>RootSurface</c>：背景 + 1px 描边，<b>不能</b>开 ClipToBounds —— 圆角裁剪是 1 位掩膜、不带抗锯齿，
///    会把描边和圆角边的抗锯齿一起切成硬台阶；
/// 3. <c>SurfaceClip</c>：圆角比外层小 1（正好落在描边内侧），ClipToBounds 只裁内容，
///    切出来的台阶盖在同色背景上，看不见。
///
/// 窗口级行为（透明分层窗、DWM 清框、缩放热区、最大化圆角归零）仍由 <see cref="CustomWindow"/> 负责。
/// </summary>
public class SurfaceWindow : CustomWindow
{
    private readonly Grid _shell = new();
    private readonly Border _shadow = new();
    private readonly Border _surface = new();
    private readonly Border _clip = new();
    private readonly ContentPresenter _contentHost = new();
    private bool _movingContent;

    private BoxShadows _shellShadow = BoxShadows.Parse(DefaultShadow);
    private IBrush? _shellBackground;
    private string? _shellBackgroundKey;
    private IBrush? _shellBorderBrush;

    // 与 Themes/WindowTokens.axaml 的 WindowCardShadow 同一个数（C# 侧读不到 DynamicResource，靠这条注释对齐）
    private const string DefaultShadow = "0 8 24 0 #4D11182B";
    private const string DarkBackground = "#07080C";
    private const string DarkWindowLine = "#15FFFFFF";
    private const string LightBackground = "#E6EAF1";
    private const string LightWindowLine = "#260F172A";

    public SurfaceWindow()
    {
        _shadow.IsHitTestVisible = false;
        _shadow.BoxShadow = _shellShadow;

        _surface.BorderThickness = new Thickness(1);
        _surface.Child = _clip;

        _clip.ClipToBounds = true;
        _clip.Child = _contentHost;

        _contentHost.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        _contentHost.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
        _contentHost.HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        _contentHost.VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Stretch;

        _shell.Children.Add(_shadow);
        _shell.Children.Add(_surface);

        // 窗口自己的 Content 永远保留为外壳本身，派生窗写进来的正文由下面的拦截搬进内容宿主
        base.Content = _shell;

        ApplyShellBrushes();
        ActualThemeVariantChanged += (_, _) => ApplyShellBrushes();
    }

    // ---------------------------------------------------------------------
    // 外壳可调项（派生窗需要不同投影 / 底色时改这几个，不必再复制一份壳）
    // ---------------------------------------------------------------------

    /// <summary>投影。默认与主窗原样式一致（0 8 24 0 #4D11182B）。</summary>
    public BoxShadows ShellShadow
    {
        get => _shellShadow;
        set
        {
            _shellShadow = value;
            _shadow.BoxShadow = value;
        }
    }

    /// <summary>卡片底色。null = 跟随主题 <c>BgBrush</c>。</summary>
    public IBrush? ShellBackground
    {
        get => _shellBackground;
        set
        {
            _shellBackground = value;
            ApplyShellBrushes();
        }
    }

    /// <summary>
    /// 卡片底色的主题键（如安装界面要用的 <c>CardSolidBrush</c>）：给了就以它为准，主题切换时重新取。
    /// XAML 里没法给这个普通属性绑 DynamicResource，所以走「给键名、由本类去查」这条路。
    /// </summary>
    public string? ShellBackgroundKey
    {
        get => _shellBackgroundKey;
        set
        {
            _shellBackgroundKey = value;
            ApplyShellBrushes();
        }
    }

    /// <summary>卡片描边。null = 跟随主题 <c>WindowLineBrush</c>。</summary>
    public IBrush? ShellBorderBrush
    {
        get => _shellBorderBrush;
        set
        {
            _shellBorderBrush = value;
            ApplyShellBrushes();
        }
    }

    /// <summary>正文宿主（圆角裁剪之内的那个 ContentPresenter）。</summary>
    protected ContentPresenter SurfaceContentHost => _contentHost;

    /// <summary>正文（等价于窗口 Content；XAML 里直接写在窗口标签里的内容最终都落在这里）。</summary>
    public Control? SurfaceContent
    {
        get => _contentHost.Content as Control;
        set => _contentHost.Content = value;
    }

    /// <summary>投影层，供派生窗在特殊场景下临时隐藏。</summary>
    protected Border SurfaceShadow => _shadow;

    /// <summary>卡片本体（背景 + 描边），也是 WebView 等外设诊断日志里的“卡片”。</summary>
    protected Border RootSurface => _surface;

    /// <summary>圆角裁剪层。</summary>
    protected Border SurfaceClip => _clip;

    /// <summary>WebView 诊断日志用：卡片本体（跨类访问走这里，不再按名字找控件）。</summary>
    internal Border CardSurface => _surface;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        // XAML 里写在窗口标签里的正文会被赋给 Window.Content：搬进外壳内的内容宿主，
        // 再把 Content 还原成外壳。派生窗因此完全不用感知外壳，正文照常直接写。
        if (change.Property != ContentProperty || _movingContent) return;
        var value = change.GetNewValue<object?>();
        if (value is null || ReferenceEquals(value, _shell)) return;

        _movingContent = true;
        try
        {
            // 顺序不能反：先把 Content 还原成外壳（正文此时从窗口的逻辑子级上摘下来），
            // 再挂进内容宿主 —— 反过来先挂宿主、再摘窗口，摘除会把刚挂好的逻辑父级清成 null。
            SetCurrentValue(ContentProperty, _shell);
            _contentHost.Content = value;
        }
        finally
        {
            _movingContent = false;
        }
    }

    /// <summary>投影留白 / 圆角随窗口状态（普通 ↔ 最大化）同步到三层壳上。</summary>
    protected override void OnSurfaceGeometryChanged()
    {
        var margin = new Thickness(EffectiveShadowMargin);
        var radius = new CornerRadius(EffectiveCornerRadius);
        // 内容裁剪层比外轮廓小一个描边宽度：1 位裁剪掩膜的硬台阶落在描边内侧的同色背景上，看不见
        var innerRadius = new CornerRadius(Math.Max(0d, EffectiveCornerRadius - 1d));

        _shadow.Margin = margin;
        _shadow.CornerRadius = radius;
        _shadow.IsVisible = EffectiveShadowMargin > 0;

        _surface.Margin = margin;
        _surface.CornerRadius = radius;
        _clip.CornerRadius = innerRadius;
    }

    /// <summary>
    /// 拖边框改尺寸时整窗每帧重绘，投影层先摘掉，松手补回（影子窗模式下 EffectiveShadowMargin 为 0，本来就隐藏）。
    /// 派生窗若还有别的重特效要在这期间卸掉，重写时记得调用基类。
    /// </summary>
    protected override void OnResizeInteractionChanged(bool resizing)
        => _shadow.IsVisible = !resizing && EffectiveShadowMargin > 0;

    // ---------------------------------------------------------------------
    // 窗体入场 / 收起：整块卡片从小放大、从大缩小，跟系统窗体的过渡一个手感
    // ---------------------------------------------------------------------

    /// <summary>
    /// 入场起点缩放。往 1 之外明显收一圈，才看得出「从小到大展开」；
    /// 贴着 1 只会读成一次淡入。
    /// </summary>
    private const double EntranceScaleFrom = 0.88;

    /// <summary>收起时缩到的比例：和入场起点对称，缩回去的过程才看得出方向。</summary>
    private const double ExitScaleTo = 0.86;

    /// <summary>入场 / 收起时长。与影子窗 <see cref="ShadowWindow"/> 那一半保持同一个数。</summary>
    private static readonly TimeSpan EntranceDuration = TimeSpan.FromMilliseconds(190);

    private ScaleTransform? _entranceScale;

    /// <summary>
    /// 把卡片摆回「入场前」：全透明、缩小一圈。必须在 Show 之前调用 ——
    /// 先 Show 再归零的话，第一帧会按展开态整块亮一遍，紧接着又收回去重放。
    /// 最大化时只淡入不缩放：窗口已经铺满工作区，缩一下会先露出一圈桌面。
    /// </summary>
    protected void SnapSurfaceToEnter()
        => WriteSurfaceEntrance(0d, IsSurfaceMaximized ? 1d : EntranceScaleFrom, animate: false);

    /// <summary>入场：从小放大到原尺寸（最大化时只淡入）。</summary>
    protected void PlaySurfaceEntrance() => WriteSurfaceEntrance(1d, 1d, animate: true);

    /// <summary>收起：缩小并淡出，动画结束后窗口才真正隐藏。</summary>
    protected void PlaySurfaceExit()
        => WriteSurfaceEntrance(0d, IsSurfaceMaximized ? 1d : ExitScaleTo, animate: true);

    /// <summary>直接落回「正常可显示」的终值（窗口已经隐藏、或收起动画被取消时用）。</summary>
    protected void ResetSurfaceEntrance() => WriteSurfaceEntrance(1d, 1d, animate: false);

    /// <summary>
    /// 写卡片的不透明度与缩放。<paramref name="animate"/> = false 时要先摘掉过渡再写：
    /// 否则「归零 / 复位」这一下本身会被补间成一次看得见的动画。
    /// </summary>
    private void WriteSurfaceEntrance(double opacity, double scaleValue, bool animate)
    {
        var scale = EnsureEntranceScale();
        // 每次开合都按当前屏幕重算锚点：显示器 / 任务栏位置变了也照样往任务栏方向收
        _surface.RenderTransformOrigin = TaskbarAnchorFor(this);
        var cardTransitions = _surface.Transitions;
        var scaleTransitions = scale.Transitions;
        if (!animate)
        {
            _surface.Transitions = null;
            scale.Transitions = null;
        }
        _surface.Opacity = opacity;
        scale.ScaleX = scale.ScaleY = scaleValue;
        if (!animate)
        {
            _surface.Transitions = cardTransitions;
            scale.Transitions = scaleTransitions;
        }
    }

    /// <summary>
    /// 缩放锚点：贴到任务栏所在的那条边。缩小 = 往任务栏方向收，展开 = 从任务栏那边长出来，
    /// 和系统最小化 / 还原的走向一致。判断不出任务栏在哪一侧时退回中心。
    /// </summary>
    internal static RelativePoint TaskbarAnchorFor(Window window)
    {
        var x = 0.5;
        var y = 0.5;
        try
        {
            if (window.Screens.ScreenFromWindow(window) is { } screen)
            {
                var full = screen.Bounds;
                var work = screen.WorkingArea;
                if (work.Bottom < full.Bottom) y = 1d;          // 任务栏在下
                else if (work.Y > full.Y) y = 0d;               // 任务栏在上
                else if (work.X > full.X) x = 0d;               // 任务栏在左
                else if (work.Right < full.Right) x = 1d;       // 任务栏在右
            }
        }
        catch
        {
            /* 窗口还没拿到平台句柄 / 正在最小化时取不到屏幕信息，退回中心锚点，不影响开合 */
        }
        return new RelativePoint(x, y, RelativeUnit.Relative);
    }

    /// <summary>过渡只在第一次入场时挂一次，之后每次靠「改值 → 过渡自动补间」。</summary>
    private ScaleTransform EnsureEntranceScale()
    {
        if (_entranceScale is { } ready) return ready;

        var ease = new CubicEaseOut();
        var scale = new ScaleTransform(1, 1);
        _entranceScale = scale;
        _surface.RenderTransform = scale;
        // 锚点由 WriteSurfaceEntrance 按任务栏位置每次重设，这里只给个初值
        _surface.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
        _surface.Transitions = new Transitions
        {
            new DoubleTransition { Property = Visual.OpacityProperty, Duration = EntranceDuration, Easing = ease },
        };
        scale.Transitions = new Transitions
        {
            new DoubleTransition { Property = ScaleTransform.ScaleXProperty, Duration = EntranceDuration, Easing = ease },
            new DoubleTransition { Property = ScaleTransform.ScaleYProperty, Duration = EntranceDuration, Easing = ease },
        };
        return scale;
    }

    // ---------------------------------------------------------------------
    // 主题刷子：代码里建的控件没有 XAML 的 DynamicResource，按当前主题取一次，
    // 主题切换时由 ActualThemeVariantChanged 重取（必须带 ThemeVariant 查，
    // 不带的话只按 ThemeVariant.Default 找，深 / 浅色字典里的键一个都命中不了）。
    // ---------------------------------------------------------------------

    private void ApplyShellBrushes()
    {
        _surface.Background = _shellBackground
                              ?? ThemeBrush(_shellBackgroundKey ?? "BgBrush", DarkBackground, LightBackground);
        _surface.BorderBrush = _shellBorderBrush ?? ThemeBrush("WindowLineBrush", DarkWindowLine, LightWindowLine);
    }

    private IBrush ThemeBrush(string key, string darkFallback, string lightFallback)
    {
        var variant = ActualThemeVariant;
        if (this.TryFindResource(key, variant, out var local) && local is IBrush localBrush) return localBrush;
        if (Application.Current is { } app && app.TryGetResource(key, variant, out var global) && global is IBrush globalBrush)
            return globalBrush;
        var fallback = variant == ThemeVariant.Light ? lightFallback : darkFallback;
        return new SolidColorBrush(Color.Parse(fallback));
    }
}