// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Rendering;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MiHomeHub.Models;

namespace MiHomeHub.Controls;

/// <summary>
/// 首页趋势图：极简线图（平滑曲线 + 渐隐面积 + 末端光点）或柱状图（用电逐小时）。
///
/// 只负责画，不管数据从哪来：<see cref="Values"/> 传进来一串定长序列，NaN 表示这一格没有采样，
/// 曲线会把前后两个有值的点照样用曲线连过去（断档不收笔），柱子则跳过空格。
/// 纵轴按传入的有效值自动取值域（留 12% 余量），这张卡只比较自己 24 小时内的形状，不需要跨卡同轴。
/// 鼠标悬停时画出竖向指示线与读数气泡，标出该位置的时间和数值。
///
/// 数据换新（新采样、换范围、换设备）时不直接跳过去：把旧的一串按新长度重采样成起点，
/// 用短促的缓动逐帧插值到新值，曲线和柱子会从原来的形状柔和地长成新形状。
/// </summary>
public class TrendChart : Control, ICustomHitTest
{
    private const double PadL = 2, PadR = 7, PadT = 3, PadB = 1;

    /// <summary>横向辅助线的透明度：只在图上留个位置感，不跟曲线抢眼。</summary>
    private const double GridOpacity = 0.22;

    /// <summary>新旧序列之间的过渡时长：足够看清形状在变，又不会让读数看起来过时。</summary>
    private const double TransitionMs = 460;

    private int _hoverIndex = -1;

    /// <summary>
    /// 多线悬停气泡挂在窗口 OverlayLayer 上而不是画在控件里：
    /// 设备再多也按一行一台完整列出，不会被卡片或图表边界裁掉。
    /// </summary>
    private HoverTipControl? _hoverTip;

    private sealed class HoverTipControl : Control
    {
        public Action<DrawingContext>? Paint { get; set; }

        public HoverTipControl()
        {
            IsHitTestVisible = false;
            Focusable = false;
            ZIndex = 200;
        }

        public override void Render(DrawingContext context) => Paint?.Invoke(context);
    }

    /// <summary>当前真正画出来的一串（过渡中是插值结果）；null 时退回 <see cref="Values"/>。</summary>
    private IReadOnlyList<double>? _renderValues;

    private double[]? _fromValues;
    private double[]? _toValues;
    private double[]? _liveValues;
    private DispatcherTimer? _transitionTimer;
    private Stopwatch? _transitionWatch;

    /// <summary>
    /// 上次被隐藏的时刻（<see cref="Visual.IsVisibleProperty"/> 变 false）。
    /// 定时刷新时会有一拍里「先清 ChartReady 再置回」的 false→true，那不是曲线后长出来，
    /// 不能拿它播入场淡入 —— 否则每次刷新整条曲线都从全透明重新淡入一遍，
    /// 几张卡同一拍刷新，肉眼看就是所有卡一起闪。只有真隐藏过一小段时间才播。
    /// </summary>
    private long _hiddenSince;
    private const long FadeInMinHiddenMs = 120;

    public static readonly StyledProperty<IReadOnlyList<double>?> ValuesProperty =
        AvaloniaProperty.Register<TrendChart, IReadOnlyList<double>?>(nameof(Values));

    /// <summary>
    /// 多条曲线叠加（温湿度看多台设备）：两条及以上走多线模式，共用一个值域、各自配色，
    /// 底部自动排一行图例；只有一条时仍走 <see cref="Values"/> 的单线样式（渐隐填充 + 主色）。
    /// </summary>
    public static readonly StyledProperty<IReadOnlyList<TrendSeries>?> SeriesProperty =
        AvaloniaProperty.Register<TrendChart, IReadOnlyList<TrendSeries>?>(nameof(Series));

    /// <summary>多线图例文字色；为空退回悬停气泡字色。</summary>
    public static readonly StyledProperty<IBrush?> LegendForegroundProperty =
        AvaloniaProperty.Register<TrendChart, IBrush?>(nameof(LegendForeground));

    /// <summary>
    /// 变动/入场要不要做动画。桌面卡关掉：桌面组件是常驻背景，刷新时只该把数字和曲线换掉，
    /// 任何逐帧插值都会让整卡连着重绘几十帧，看着像在闪。首页看板保持默认 true（那里有入场与平滑过渡）。
    /// </summary>
    public static readonly StyledProperty<bool> AnimateProperty =
        AvaloniaProperty.Register<TrendChart, bool>(nameof(Animate), true);

    public bool Animate
    {
        get => GetValue(AnimateProperty);
        set => SetValue(AnimateProperty, value);
    }

    /// <summary>线/柱的主色。</summary>
    public static readonly StyledProperty<IBrush?> StrokeProperty =
        AvaloniaProperty.Register<TrendChart, IBrush?>(nameof(Stroke));

    /// <summary>曲线下方的渐隐填充；为空则只画线。</summary>
    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<TrendChart, IBrush?>(nameof(Fill));

    /// <summary>水平参考线颜色；为空不画网格。</summary>
    public static readonly StyledProperty<IBrush?> GridBrushProperty =
        AvaloniaProperty.Register<TrendChart, IBrush?>(nameof(GridBrush));

    /// <summary>true 画柱状（用电），false 画曲线。</summary>
    public static readonly StyledProperty<bool> IsBarsProperty =
        AvaloniaProperty.Register<TrendChart, bool>(nameof(IsBars));

    /// <summary>柱状模式下每根柱子是一天（横轴标日期），而不是一个小时（标 HH:00）。</summary>
    public static readonly StyledProperty<bool> IsDailyBarsProperty =
        AvaloniaProperty.Register<TrendChart, bool>(nameof(IsDailyBars));

    /// <summary>
    /// 点阵模式：每次测量画一个点、不连线。称重这类离散记录用它——
    /// 两天之间没有称重，用曲线连过去等于编了一段没发生过的变化。
    /// </summary>
    public static readonly StyledProperty<bool> IsDotsProperty =
        AvaloniaProperty.Register<TrendChart, bool>(nameof(IsDots));

    /// <summary>点阵背后的区间带：取这一串有效值的最低到最高，用主色淡淡铺一层。</summary>
    public static readonly StyledProperty<bool> ShowBandProperty =
        AvaloniaProperty.Register<TrendChart, bool>(nameof(ShowBand));

    /// <summary>
    /// 点阵每一格的下沿 / 上沿（体重一格横轴可能压了多次称重）：画成一段淡色短竖线，
    /// 点落在均值上。不给这两个序列就只画点。
    /// </summary>
    public static readonly StyledProperty<IReadOnlyList<double>?> LowsProperty =
        AvaloniaProperty.Register<TrendChart, IReadOnlyList<double>?>(nameof(Lows));

    public static readonly StyledProperty<IReadOnlyList<double>?> HighsProperty =
        AvaloniaProperty.Register<TrendChart, IReadOnlyList<double>?>(nameof(Highs));

    /// <summary>均值虚线：给点阵补一条「这段时间平均」的横线。</summary>
    public static readonly StyledProperty<bool> ShowMeanLineProperty =
        AvaloniaProperty.Register<TrendChart, bool>(nameof(ShowMeanLine));

    /// <summary>
    /// 外部给的参照基准（例如「上月同期日均」），画成一条横虚线；NaN 表示不画。
    /// 柱状模式下按 0 基线换算，曲线模式按当前值域换算。
    /// </summary>
    public static readonly StyledProperty<double> BaselineProperty =
        AvaloniaProperty.Register<TrendChart, double>(nameof(Baseline), double.NaN);

    /// <summary>柱状模式下高亮的那一格（当前小时）；-1 表示不高亮。</summary>
    public static readonly StyledProperty<int> HighlightIndexProperty =
        AvaloniaProperty.Register<TrendChart, int>(nameof(HighlightIndex), -1);

    /// <summary>柱状模式下逐柱配色（电网卡按用电程度分 5 档上色）：下标对应 Values，null / 越界退回主色。</summary>
    public static readonly StyledProperty<IReadOnlyList<IBrush?>?> BarBrushesProperty =
        AvaloniaProperty.Register<TrendChart, IReadOnlyList<IBrush?>?>(nameof(BarBrushes));

    /// <summary>
    /// 要重点标注的点（下标）：称重这类记录里，光脚测到身体成分的那几次会多套一圈描边，
    /// 一眼能看出哪些点带详情、哪些只是称了个体重。
    /// </summary>
    public static readonly StyledProperty<IReadOnlyList<int>?> MarkedIndicesProperty =
        AvaloniaProperty.Register<TrendChart, IReadOnlyList<int>?>(nameof(MarkedIndices));

    /// <summary>线末端是否画当前读数光点。</summary>
    public static readonly StyledProperty<bool> ShowEndDotProperty =
        AvaloniaProperty.Register<TrendChart, bool>(nameof(ShowEndDot), true);

    /// <summary>线宽（DIP）。</summary>
    public static readonly StyledProperty<double> ThicknessProperty =
        AvaloniaProperty.Register<TrendChart, double>(nameof(Thickness), 1.8);

    /// <summary>悬停气泡里的数值单位（℃ / % / W）。</summary>
    public static readonly StyledProperty<string> UnitTextProperty =
        AvaloniaProperty.Register<TrendChart, string>(nameof(UnitText), "");

    /// <summary>曲线横轴每格多少分钟，用来把悬停位置换算成时间；柱状模式按整点算，忽略它。</summary>
    public static readonly StyledProperty<double> TimeStepMinutesProperty =
        AvaloniaProperty.Register<TrendChart, double>(nameof(TimeStepMinutes), 5);

    /// <summary>
    /// 直接给每个点配一段横轴文字（体重按真实称重日期），给值时优先于按格倒推的时间。
    /// 只影响悬停气泡，不画横轴刻度。
    /// </summary>
    public static readonly StyledProperty<IReadOnlyList<string>?> XLabelsProperty =
        AvaloniaProperty.Register<TrendChart, IReadOnlyList<string>?>(nameof(XLabels));

    /// <summary>悬停气泡的底色 / 字色，由主题传入。</summary>
    public static readonly StyledProperty<IBrush?> TipBackgroundProperty =
        AvaloniaProperty.Register<TrendChart, IBrush?>(nameof(TipBackground));

    public static readonly StyledProperty<IBrush?> TipForegroundProperty =
        AvaloniaProperty.Register<TrendChart, IBrush?>(nameof(TipForeground));

    static TrendChart()
    {
        AffectsRender<TrendChart>(ValuesProperty, StrokeProperty, FillProperty, GridBrushProperty,
            IsBarsProperty, HighlightIndexProperty, ShowEndDotProperty, ThicknessProperty,
            UnitTextProperty, TimeStepMinutesProperty, XLabelsProperty, TipBackgroundProperty, TipForegroundProperty,
            IsDailyBarsProperty, IsDotsProperty, ShowBandProperty, ShowMeanLineProperty, BaselineProperty,
            LowsProperty, HighsProperty, MarkedIndicesProperty, SeriesProperty, LegendForegroundProperty,
            BarBrushesProperty);
    }

    /// <summary>序列换新时开一段过渡；卡片里后长出来的图也淡入，不整块突然亮起。</summary>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == SeriesProperty)
        {
            InvalidateVisual();
            if (_hoverIndex >= 0) UpdateHoverTip();
            return;
        }

        if (change.Property == TipBackgroundProperty || change.Property == TipForegroundProperty)
        {
            if (_hoverIndex >= 0) UpdateHoverTip();
            return;
        }

        if (change.Property == ValuesProperty)
        {
            if (!Animate)
            {
                // 只换数据：直接落到终值，一次重绘，不跑逐帧插值
                ResetTransition();
                _renderValues = change.GetNewValue<IReadOnlyList<double>?>();
                InvalidateVisual();
                return;
            }
            BeginTransition(change.GetOldValue<IReadOnlyList<double>?>(), change.GetNewValue<IReadOnlyList<double>?>());
        }
        else if (change.Property == Visual.IsVisibleProperty)
        {
            if (!change.GetNewValue<bool>())
            {
                // 隐藏时记下时刻，并顺手把没跑完的过渡收口（别在不可见时还在逐帧插值）
                _hiddenSince = Environment.TickCount64;
                FinishTransition();
                HideHoverTip();
                return;
            }

            // 同一拍里的 false→true（刷新先清后置）隐藏时长近乎 0，不当作入场。
            var hiddenFor = _hiddenSince == 0 ? long.MaxValue : Environment.TickCount64 - _hiddenSince;
            _hiddenSince = 0;
            if (Animate && hiddenFor >= FadeInMinHiddenMs) BeginFadeIn();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        // 离开页面就把没跑完的过渡收口到终值，回来时看到的是最新数据而不是半截
        FinishTransition();
        HideHoverTip();
    }

    public IReadOnlyList<double>? Values
    {
        get => GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public IReadOnlyList<TrendSeries>? Series
    {
        get => GetValue(SeriesProperty);
        set => SetValue(SeriesProperty, value);
    }

    public IBrush? LegendForeground
    {
        get => GetValue(LegendForegroundProperty);
        set => SetValue(LegendForegroundProperty, value);
    }

    public IBrush? Stroke
    {
        get => GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public IBrush? Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public IBrush? GridBrush
    {
        get => GetValue(GridBrushProperty);
        set => SetValue(GridBrushProperty, value);
    }

    public bool IsBars
    {
        get => GetValue(IsBarsProperty);
        set => SetValue(IsBarsProperty, value);
    }

    public bool IsDailyBars
    {
        get => GetValue(IsDailyBarsProperty);
        set => SetValue(IsDailyBarsProperty, value);
    }

    public bool IsDots
    {
        get => GetValue(IsDotsProperty);
        set => SetValue(IsDotsProperty, value);
    }

    public bool ShowBand
    {
        get => GetValue(ShowBandProperty);
        set => SetValue(ShowBandProperty, value);
    }

    public IReadOnlyList<double>? Lows
    {
        get => GetValue(LowsProperty);
        set => SetValue(LowsProperty, value);
    }

    public IReadOnlyList<double>? Highs
    {
        get => GetValue(HighsProperty);
        set => SetValue(HighsProperty, value);
    }

    public bool ShowMeanLine
    {
        get => GetValue(ShowMeanLineProperty);
        set => SetValue(ShowMeanLineProperty, value);
    }

    public IReadOnlyList<int>? MarkedIndices
    {
        get => GetValue(MarkedIndicesProperty);
        set => SetValue(MarkedIndicesProperty, value);
    }

    public double Baseline
    {
        get => GetValue(BaselineProperty);
        set => SetValue(BaselineProperty, value);
    }

    public int HighlightIndex
    {
        get => GetValue(HighlightIndexProperty);
        set => SetValue(HighlightIndexProperty, value);
    }

    public IReadOnlyList<IBrush?>? BarBrushes
    {
        get => GetValue(BarBrushesProperty);
        set => SetValue(BarBrushesProperty, value);
    }

    public bool ShowEndDot
    {
        get => GetValue(ShowEndDotProperty);
        set => SetValue(ShowEndDotProperty, value);
    }

    public double Thickness
    {
        get => GetValue(ThicknessProperty);
        set => SetValue(ThicknessProperty, value);
    }

    public string UnitText
    {
        get => GetValue(UnitTextProperty);
        set => SetValue(UnitTextProperty, value);
    }

    public double TimeStepMinutes
    {
        get => GetValue(TimeStepMinutesProperty);
        set => SetValue(TimeStepMinutesProperty, value);
    }

    public IReadOnlyList<string>? XLabels
    {
        get => GetValue(XLabelsProperty);
        set => SetValue(XLabelsProperty, value);
    }

    public IBrush? TipBackground
    {
        get => GetValue(TipBackgroundProperty);
        set => SetValue(TipBackgroundProperty, value);
    }

    public IBrush? TipForeground
    {
        get => GetValue(TipForegroundProperty);
        set => SetValue(TipForegroundProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width < 8 || height < 8) return;

        // 多台设备的温湿度曲线叠加：共用值域 + 各自配色 + 底部图例
        if (!IsBars && !IsDots && Series is { Count: >= 2 } multi)
        {
            RenderMulti(context, multi, width, height);
            return;
        }

        var values = _renderValues ?? Values;
        if (values is null || values.Count < 2) return;
        if (Stroke is not { } stroke) return;

        DrawGrid(context, width, height, IsBars ? 1 : 2);
        DrawBaseline(context, values, stroke, width, height);

        if (IsDots) DrawDots(context, values, stroke, width, height);
        else if (IsBars)
        {
            DrawBars(context, values, stroke, width, height);
            DrawYearDividers(context, width, height, values.Count);
        }
        else DrawCurve(context, values, stroke, width, height);

        if (_hoverIndex >= 0) DrawHover(context, values, stroke, width, height);
    }

    /// <summary>当前该按几格算悬停：多线取最长的序列，单线取 Values。</summary>
    private int ActiveCount()
    {
        if (!IsBars && !IsDots && Series is { Count: >= 2 } multi)
        {
            var max = 0;
            foreach (var s in multi) max = Math.Max(max, s.Values.Count);
            return max;
        }
        return Values?.Count ?? 0;
    }

    /// <summary>
    /// 整块画布都算命中区：没有柱子的那几天、曲线两头的空处也都要能悬停出读数。
    /// 默认命中只认画出来的内容，空白格常常落不到这个控件上，0 度的日子就老是点不出来。
    /// </summary>
    public bool HitTest(Point point) => new Rect(Bounds.Size).Contains(point);

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var count = ActiveCount();
        if (count < 2) return;
        var plotW = Bounds.Width - PadL - PadR;
        if (plotW <= 0) return;

        var p = e.GetPosition(this);
        int idx;
        if (IsBars)
        {
            // 柱子从左边第一像素起铺满整宽、每根等宽带固定间隙：按槽位找最近的一根，
            // 不能拿曲线那套等分点算，否则鼠标压着柱心算出来的是隔壁格
            var (barW, gap) = BarLayout(Bounds.Width, count);
            if (barW <= 0) return;
            idx = (int)Math.Round((p.X - barW / 2) / (barW + gap));
        }
        else
        {
            idx = (int)Math.Round((p.X - PadL) / plotW * (count - 1));
        }
        idx = Math.Clamp(idx, 0, count - 1);
        if (idx != _hoverIndex)
        {
            _hoverIndex = idx;
            InvalidateVisual();
            UpdateHoverTip();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hoverIndex != -1)
        {
            _hoverIndex = -1;
            InvalidateVisual();
            HideHoverTip();
        }
    }

    /// <summary>卡片里后长出来的曲线淡入：不透明度 0→1，不整块突然亮起。</summary>
    private void BeginFadeIn()
    {
        Opacity = 0;
        var fade = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(300),
            Easing = new CubicEaseOut(),
            FillMode = FillMode.Forward,
        };
        fade.Children.Add(new KeyFrame
        {
            Cue = new Cue(0d),
            Setters = { new Setter(Visual.OpacityProperty, 0d) }
        });
        fade.Children.Add(new KeyFrame
        {
            Cue = new Cue(1d),
            Setters = { new Setter(Visual.OpacityProperty, 1d) }
        });
        _ = fade.RunAsync(this);
    }

    /// <summary>
    /// 新序列到了：以「当前画面上那一串」为起点，重采样到新长度后逐帧插值过去。
    /// 起点用重采样而不是要求等长——换范围、换设备时点数会差很多，这样也能顺着过渡。
    /// </summary>
    private void BeginTransition(IReadOnlyList<double>? oldValues, IReadOnlyList<double>? newValues)
    {
        var basis = _renderValues ?? oldValues;

        // 新数据为空 / 点太少：没东西可画，直接换掉
        if (newValues is null || newValues.Count < 2)
        {
            ResetTransition();
            _renderValues = newValues;
            return;
        }

        // 第一次上数据没有「从哪来」：直接落下，卡片的入场动画会盖住这一下
        if (basis is null || basis.Count < 2 || !HasAnyValid(basis))
        {
            ResetTransition();
            _renderValues = newValues;
            return;
        }

        var target = Snapshot(newValues);
        var from = ResampleTo(basis, target.Length);

        // 数据没变（定时刷新的常态）：不播动画，免得每隔几秒轻轻抖一下
        if (ValuesEqual(from, target))
        {
            ResetTransition();
            _renderValues = newValues;
            return;
        }

        _fromValues = from;
        _toValues = target;
        _liveValues = new double[target.Length];
        Array.Copy(from, _liveValues, from.Length);
        _renderValues = _liveValues;
        _transitionWatch = Stopwatch.StartNew();

        if (_transitionTimer is null)
        {
            _transitionTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16),
                DispatcherPriority.Render, (_, _) => TickTransition());
        }
        _transitionTimer.Start();
        InvalidateVisual();
    }

    private void TickTransition()
    {
        if (_transitionWatch is null || _fromValues is null || _toValues is null || _liveValues is null)
        {
            StopTimer();
            return;
        }

        var raw = Math.Min(1.0, _transitionWatch.Elapsed.TotalMilliseconds / TransitionMs);
        // 前段快、后段绵长：先让形状从旧态快速脱离，再慢慢落到新值，收尾不突然停住
        var eased = 1 - Math.Pow(1 - raw, 4);

        var count = _liveValues.Length;
        for (var i = 0; i < count; i++)
        {
            var a = _fromValues[i];
            var b = _toValues[i];
            if (double.IsNaN(a) || double.IsNaN(b))
            {
                _liveValues[i] = b;
                continue;
            }
            _liveValues[i] = a + (b - a) * eased;
        }

        InvalidateVisual();
        if (raw >= 1) FinishTransition();
    }

    /// <summary>把过渡收口到终值：不留下半截曲线，也不会让旧序列一直压在画面上。</summary>
    private void FinishTransition()
    {
        if (_toValues is not null)
        {
            _liveValues = null;
            _renderValues = _toValues;
        }
        ResetTransition();
    }

    /// <summary>丢掉过渡状态但不改当前画面：数据直接换掉、或没有过渡可跑时用。</summary>
    private void ResetTransition()
    {
        _fromValues = null;
        _toValues = null;
        _liveValues = null;
        _transitionWatch = null;
        StopTimer();
    }

    private void StopTimer() => _transitionTimer?.Stop();

    private static double[] Snapshot(IReadOnlyList<double> values)
    {
        var result = new double[values.Count];
        for (var i = 0; i < values.Count; i++) result[i] = values[i];
        return result;
    }

    /// <summary>把旧序列按相对位置线性重采样到新长度；断档（NaN）尽量用相邻的有效值接上。</summary>
    private static double[] ResampleTo(IReadOnlyList<double> source, int count)
    {
        var result = new double[count];
        if (count == 0) return result;
        if (source.Count == 0)
        {
            Array.Fill(result, double.NaN);
            return result;
        }
        if (source.Count == 1)
        {
            Array.Fill(result, source[0]);
            return result;
        }

        for (var i = 0; i < count; i++)
        {
            var pos = (double)i * (source.Count - 1) / (count - 1);
            var low = (int)Math.Floor(pos);
            var high = Math.Min(source.Count - 1, low + 1);
            var fraction = pos - low;

            var a = source[low];
            var b = source[high];
            if (double.IsNaN(a)) result[i] = b;
            else if (double.IsNaN(b)) result[i] = a;
            else result[i] = a + (b - a) * fraction;
        }
        return result;
    }

    private static bool ValuesEqual(double[] a, double[] b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
        {
            if (double.IsNaN(a[i]) && double.IsNaN(b[i])) continue;
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    private static bool HasAnyValid(IReadOnlyList<double> values)
    {
        foreach (var v in values)
            if (!double.IsNaN(v)) return true;
        return false;
    }

    private void DrawGrid(DrawingContext context, double width, double height, int lines)
    {
        if (GridBrush is not { } grid) return;
        var pen = new Pen(grid, 1);
        // 辅助线只留个位置感：压到两成出头，不让它跟曲线和柱子抢眼
        using var _ = context.PushOpacity(GridOpacity);
        for (var i = 1; i <= lines; i++)
        {
            var y = Math.Round(height * i / (lines + 1)) + 0.5;
            context.DrawLine(pen, new Point(0, y), new Point(width, y));
        }
    }

    private void DrawCurve(DrawingContext context, IReadOnlyList<double> values, IBrush stroke,
        double width, double height)
    {
        var (min, max) = Range(values);
        if (double.IsNaN(min)) return;
        Pad(ref min, ref max);

        const double padL = PadL, padR = PadR, padT = PadT, padB = PadB;
        var plotW = width - padL - padR;
        var plotH = height - padT - padB;

        double X(int i) => padL + plotW * i / (values.Count - 1);
        double Y(double v) => padT + plotH * (1 - (v - min) / (max - min));

        var pen = new Pen(stroke, Thickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        var bottom = padT + plotH;

        // 有值的点按顺序串成一条：中间断档既不收笔、也不硬拉折线，照样按曲线连过去
        var runs = new List<List<Point>>();
        var run = new List<Point>();
        for (var i = 0; i < values.Count; i++)
        {
            var v = values[i];
            if (double.IsNaN(v))
            {
                if (run.Count > 0)
                {
                    runs.Add(run);
                    run = new List<Point>();
                }
                continue;
            }
            run.Add(new Point(X(i), Y(v)));
        }
        if (run.Count > 0) runs.Add(run);
        if (runs.Count == 0) return;

        // 一天一个点的曲线不磨皮：一天的尖峰会被前后低值平掉一半，最高那天就永远够不到
        // 值域顶端；半小时/5 分钟的密集采样才需要这一步把锯齿抹顺。段与段照样接成一条，
        // 跨断档的那一段仍交给贝塞尔去画
        // 磨皮半径按像素折算成横轴上一格多少点：窗口宽度、采样密度变了，手感还是同一档
        var stepPx = plotW / Math.Max(1, values.Count - 1);
        var shape = new List<Point>(values.Count);
        foreach (var r in runs) shape.AddRange(IsDailyBars ? r : Soften(r, stepPx));

        if (Fill is { } fill)
        {
            var area = new StreamGeometry();
            using (var ctx = area.Open())
            {
                ctx.BeginFigure(shape[0], true);
                AppendSmooth(ctx, shape);
                ctx.LineTo(new Point(shape[^1].X, bottom));
                ctx.LineTo(new Point(shape[0].X, bottom));
                ctx.EndFigure(true);
            }
            context.DrawGeometry(fill, null, area);
        }

        var line = new StreamGeometry();
        using (var ctx = line.Open())
        {
            ctx.BeginFigure(shape[0], false);
            AppendSmooth(ctx, shape);
            ctx.EndFigure(false);
        }
        context.DrawGeometry(null, pen, line);

        if (!ShowEndDot) return;
        // 末端当前读数：外圈淡光 + 实心圆点，落屏后是这条线的「现在」
        var end = shape[^1];
        if (TryColor(stroke) is { } color)
        {
            context.DrawEllipse(new SolidColorBrush(Color.FromArgb(36, color.R, color.G, color.B)),
                null, end, 6.5, 6.5);
        }
        context.DrawEllipse(stroke, null, end, 3, 3);
    }

    /// <summary>柱状图的槽位：柱宽与柱间距。柱子从左边第一像素铺满整宽，画柱和悬停定位共用这一套。</summary>
    private static (double BarW, double Gap) BarLayout(double width, int count)
    {
        if (count <= 0) return (0, 0);
        if (count == 1) return (width, 0);
        // 柱子多（半年 / 全年逐日）时先收窄柱间距，至少给每根柱留 2px，间距最低收到 0，
        // 不然上百根柱子按固定 3px 间距排过去会把柱宽算成负数，整张图直接空白
        const double gap = 3.0;
        var minBarW = 2.0;
        var usable = width - minBarW * count;
        var gapNow = usable <= 0 ? 0 : Math.Min(gap, usable / (count - 1));
        if (gapNow < 0) gapNow = 0;
        var barW = (width - gapNow * (count - 1)) / count;
        return (barW, gapNow);
    }

    /// <summary>第 idx 根柱子的中心横坐标：悬停光点与指示线钉在这里，不能拿曲线的等分点。</summary>
    private static double BarCenterX(double width, int count, int idx)
    {
        var (barW, gap) = BarLayout(width, count);
        return idx * (barW + gap) + barW / 2;
    }

    private void DrawBars(DrawingContext context, IReadOnlyList<double> values, IBrush stroke,
        double width, double height)
    {
        var (_, max) = Range(values);
        if (double.IsNaN(max) || max <= 0) return;

        var (barW, gap) = BarLayout(width, values.Count);
        if (barW <= 0) return;

        var baseBrush = TryColor(stroke) is { } c
            ? new SolidColorBrush(Color.FromArgb(82, c.R, c.G, c.B))
            : stroke;
        var focus = HighlightIndex;
        var plotH = height - 1;

        for (var i = 0; i < values.Count; i++)
        {
            var v = values[i];
            if (double.IsNaN(v) || v <= 0) continue;
            var barH = Math.Max(2, plotH * v / max);
            var x = i * (barW + gap);
            var top = height - barH;
            var r = Math.Min(3.0, Math.Min(barW / 2, barH / 2));

            // 柱顶两角做成小圆角，底边保持平齐贴着基线
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(new Point(x, height), true);
                ctx.LineTo(new Point(x, top + r));
                ctx.QuadraticBezierTo(new Point(x, top), new Point(x + r, top));
                ctx.LineTo(new Point(x + barW - r, top));
                ctx.QuadraticBezierTo(new Point(x + barW, top), new Point(x + barW, top + r));
                ctx.LineTo(new Point(x + barW, height));
                ctx.EndFigure(true);
            }
            context.DrawGeometry(BarBrushAt(i) ?? (i == focus ? stroke : baseBrush), null, geo);
        }
    }

    /// <summary>逐柱指定的颜色（电网卡 5 档用电配色）；没配就返回 null，交给主色逻辑。</summary>
    private IBrush? BarBrushAt(int index)
        => BarBrushes is { } brushes && index >= 0 && index < brushes.Count ? brushes[index] : null;

    /// <summary>年份分隔虚线：XLabels 以「yyyy年…」开头时，相邻两格跨年就在交界处画一条竖虚线。</summary>
    private void DrawYearDividers(DrawingContext context, double width, double height, int count)
    {
        if (XLabels is not { Count: > 0 } labels || count < 2) return;
        if (GridBrush is not { } grid) return;
        var (barW, gap) = BarLayout(width, count);
        if (barW <= 0) return;
        IBrush brush = grid;
        if (TryColor(grid) is { } c)
            brush = new SolidColorBrush(Color.FromArgb(190, c.R, c.G, c.B));
        var pen = new Pen(brush, 1, dashStyle: new DashStyle(new double[] { 4, 3 }, 0));
        for (var i = 1; i < count && i < labels.Count; i++)
        {
            var prev = YearOfLabel(labels[i - 1]);
            var cur = YearOfLabel(labels[i]);
            if (prev == 0 || cur == 0 || prev == cur) continue;
            var x = Math.Round(i * (barW + gap) - gap / 2) + 0.5;
            context.DrawLine(pen, new Point(x, 0), new Point(x, height));
        }
    }

    private static int YearOfLabel(string? label)
    {
        if (string.IsNullOrEmpty(label)) return 0;
        var idx = label.IndexOf('年');
        if (idx <= 0) return 0;
        return int.TryParse(label.AsSpan(0, idx), out var year) ? year : 0;
    }

    /// <summary>
    /// 参照基准线（例如「上月同期日均」）：一条横虚线，回答「比它高还是低」。
    /// 柱子从 0 起算，所以柱状模式按 0 到最大值换算；曲线按当前值域换算。
    /// </summary>
    private void DrawBaseline(DrawingContext context, IReadOnlyList<double> values, IBrush stroke,
        double width, double height)
    {
        var value = Baseline;
        if (double.IsNaN(value)) return;

        double y;
        if (IsBars)
        {
            var (_, max) = Range(values);
            if (double.IsNaN(max) || max <= 0 || value <= 0) return;
            y = height - Math.Min(1, value / max) * (height - 1);
        }
        else
        {
            var (min, max) = Range(values);
            if (double.IsNaN(min)) return;
            Pad(ref min, ref max);
            var plotH = height - PadT - PadB;
            y = PadT + plotH * (1 - (value - min) / (max - min));
        }

        y = Math.Round(y) + 0.5;
        var brush = TryColor(stroke) is { } c
            ? new SolidColorBrush(Color.FromArgb(96, c.R, c.G, c.B))
            : GridBrush ?? stroke;
        var pen = new Pen(brush, 1, dashStyle: new DashStyle(new double[] { 4, 3 }, 0));
        context.DrawLine(pen, new Point(PadL, y), new Point(width - PadR, y));
    }

    /// <summary>
    /// 点阵：每次测量画一个点。背后可以铺一条「最低到最高」的区间带、画一条均值虚线，
    /// 但绝不把点连成线——没称重的日子没有数据，连起来就是一段编出来的变化。
    /// </summary>
    private void DrawDots(DrawingContext context, IReadOnlyList<double> values, IBrush stroke,
        double width, double height)
    {
        var (rawMin, rawMax) = Range(values);
        if (double.IsNaN(rawMin)) return;

        // 每格的上下沿也要进值域：周内极值比均值高一点，值域不带上就会被切出画布
        rawMin = Widen(rawMin, Lows, lower: true);
        rawMax = Widen(rawMax, Highs, lower: false);

        var min = rawMin;
        var max = rawMax;
        Pad(ref min, ref max);

        var plotW = width - PadL - PadR;
        var plotH = height - PadT - PadB;
        if (plotW <= 0 || plotH <= 0) return;

        double X(int i) => PadL + plotW * i / (values.Count - 1);
        double Y(double v) => PadT + plotH * (1 - (v - min) / (max - min));

        var color = TryColor(stroke);

        // 区间带：这一串读数落在的范围，只铺一层底色，不跟点抢眼
        if (ShowBand && color is { } bandColor && rawMax - rawMin > 1e-9)
        {
            var top = Y(rawMax);
            var bottom = Y(rawMin);
            var bandH = Math.Max(1, bottom - top);
            var rect = new Rect(PadL - 1, top, plotW + 2, bandH);
            FillRoundRect(context,
                new SolidColorBrush(Color.FromArgb(30, bandColor.R, bandColor.G, bandColor.B)), rect,
                Math.Min(5.0, bandH / 2));
        }

        // 均值虚线：这段时间的平均水平，压得比点更淡
        if (ShowMeanLine && color is { } meanColor)
        {
            var mean = Mean(values);
            if (!double.IsNaN(mean))
            {
                var y = Math.Round(Y(mean)) + 0.5;
                var pen = new Pen(new SolidColorBrush(Color.FromArgb(72, meanColor.R, meanColor.G, meanColor.B)),
                    1, dashStyle: new DashStyle(new double[] { 4, 3 }, 0));
                context.DrawLine(pen, new Point(PadL, y), new Point(width - PadR, y));
            }
        }

        for (var i = 0; i < values.Count; i++)
        {
            var v = values[i];
            if (double.IsNaN(v)) continue;
            var p = new Point(X(i), Y(v));

            // 这一格里从最低到最高的那段竖线：一格压了多次称重时，波动不该被均值吃掉
            var low = At(Lows, i);
            var high = At(Highs, i);
            if (color is { } whisker && !double.IsNaN(low) && !double.IsNaN(high) && high - low > 1e-9)
            {
                var pen = new Pen(new SolidColorBrush(Color.FromArgb(64, whisker.R, whisker.G, whisker.B)),
                    2.5, lineCap: PenLineCap.Round);
                context.DrawLine(pen, new Point(p.X, Y(high)), new Point(p.X, Y(low)));
            }

            if (color is { } glow)
                context.DrawEllipse(new SolidColorBrush(Color.FromArgb(30, glow.R, glow.G, glow.B)),
                    null, p, 6, 6);
            context.DrawEllipse(stroke, null, p, 3, 3);

            // 带身体成分的那几次多套一圈：只加一圈细描边，不放大点、不换色，
            // 免得曲线看起来像有两套量级。
            if (color is { } markColor && IsMarked(i))
            {
                context.DrawEllipse(null,
                    new Pen(new SolidColorBrush(Color.FromArgb(150, markColor.R, markColor.G, markColor.B)), 1.2),
                    p, 5.6, 5.6);
            }
        }
    }

    private bool IsMarked(int index)
    {
        var marked = MarkedIndices;
        if (marked is null || marked.Count == 0) return false;
        for (var i = 0; i < marked.Count; i++)
            if (marked[i] == index) return true;
        return false;
    }

    private static double At(IReadOnlyList<double>? series, int index) =>
        series is { } list && index >= 0 && index < list.Count ? list[index] : double.NaN;

    /// <summary>把值域撑到边缘序列的极值：<paramref name="lower"/> 取更小，否则取更大。</summary>
    private static double Widen(double value, IReadOnlyList<double>? series, bool lower)
    {
        if (series is null) return value;
        foreach (var v in series)
        {
            if (double.IsNaN(v)) continue;
            if (lower ? v < value : v > value) value = v;
        }
        return value;
    }

    /// <summary>
    /// 曲线的横向磨皮半径（像素）。温湿度这类传感器上报得稀，几分钟一格、值还是一级级跳，
    /// 只把折角圆一下就还是一段段台阶；按像素定半径能把「不动几格、再跳一级」揉成缓一点的起伏，
    /// 而且换窗口宽度、换采样密度时手感一致。
    /// </summary>
    private const double SoftenSigmaPx = 3.2;

    /// <summary>
    /// 横向高斯磨皮：半径按像素折算成横轴一格多少点，采样越密磨得越宽、越稀越接近原样。
    /// 只动 Y、X 原样保留（横轴位置不能错位），两端按边界值延拓，所以起点终点与断档两侧都不被拖走；
    /// 一段里点很少时自动收窄半径，免得把真实的几个起伏抹成一条直线。
    /// </summary>
    private static List<Point> Soften(IReadOnlyList<Point> pts, double stepPx)
    {
        var n = pts.Count;
        if (n < 3) return new List<Point>(pts);

        var sigma = Math.Min(SoftenSigmaPx / Math.Max(stepPx, 0.5), n / 5.0);
        if (sigma < 0.4) return new List<Point>(pts);

        var radius = (int)Math.Ceiling(sigma * 2.6);
        var weights = new double[radius + 1];
        for (var k = 0; k <= radius; k++)
            weights[k] = Math.Exp(-(k * k) / (2 * sigma * sigma));

        var res = new List<Point>(n);
        for (var i = 0; i < n; i++)
        {
            var sum = weights[0] * pts[i].Y;
            var weight = weights[0];
            for (var k = 1; k <= radius; k++)
            {
                var w = weights[k];
                sum += w * (pts[Math.Clamp(i - k, 0, n - 1)].Y + pts[Math.Clamp(i + k, 0, n - 1)].Y);
                weight += 2 * w;
            }
            res.Add(new Point(pts[i].X, sum / weight));
        }
        return res;
    }

    /// <summary>
    /// Catmull-Rom 转三次贝塞尔：视觉上是顺滑的曲线，又不会像样条那样在极值处过冲。
    /// 断档会让相邻两点横向拉得很开，手柄长度因此限在一段的三分之一出头，
    /// 免得跨空白时鼓出一个明显的大包——正常密集采样时这个上限不会生效。
    /// </summary>
    private static void AppendSmooth(StreamGeometryContext ctx, IReadOnlyList<Point> pts)
    {
        for (var i = 0; i < pts.Count - 1; i++)
        {
            var p0 = i > 0 ? pts[i - 1] : pts[i];
            var p1 = pts[i];
            var p2 = pts[i + 1];
            var p3 = i + 2 < pts.Count ? pts[i + 2] : p2;

            var c1 = new Point(p1.X + (p2.X - p0.X) / 6, p1.Y + (p2.Y - p0.Y) / 6);
            var c2 = new Point(p2.X - (p3.X - p1.X) / 6, p2.Y - (p3.Y - p1.Y) / 6);

            var limit = Distance(p1, p2) * 0.45;
            c1 = ClampHandle(p1, c1, limit);
            c2 = ClampHandle(p2, c2, limit);

            ctx.CubicBezierTo(c1, c2, p2);
        }
    }

    /// <summary>把贝塞尔手柄缩短到 <paramref name="limit"/> 以内，方向不变。</summary>
    private static Point ClampHandle(Point origin, Point handle, double limit)
    {
        var dx = handle.X - origin.X;
        var dy = handle.Y - origin.Y;
        var len = Math.Sqrt(dx * dx + dy * dy);
        if (len <= limit || len < 1e-6) return handle;

        var k = limit / len;
        return new Point(origin.X + dx * k, origin.Y + dy * k);
    }

    private static double Distance(Point a, Point b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>多线叠加：共用值域画几条曲线，底部给图例留一条带子。</summary>
    private void RenderMulti(DrawingContext context, IReadOnlyList<TrendSeries> series, double width, double height)
    {
        var count = 0;
        foreach (var s in series) count = Math.Max(count, s.Values.Count);
        if (count < 2) return;

        var legend = LayoutLegend(series, width);
        // 图例最多占四成高度：设备特别多时宁可先只画曲线，别把图挤没
        var legendH = legend.Rows.Count > 0 && legend.Height <= height * 0.4 ? legend.Height : 0;
        var areaH = height - legendH;
        if (areaH < 12)
        {
            areaH = height;
            legendH = 0;
        }

        DrawGrid(context, width, areaH, 2);
        DrawMultiCurves(context, series, count, width, areaH);
        // 图例先画，悬停气泡压在最上层，别让图例文字穿过气泡
        if (legendH > 0) DrawLegend(context, legend, width, areaH);
        if (_hoverIndex >= 0) DrawHoverMulti(context, series, count, width, areaH, height);
    }

    private static (double Min, double Max) MultiRange(IReadOnlyList<TrendSeries> series)
    {
        var min = double.MaxValue;
        var max = double.MinValue;
        foreach (var s in series)
        {
            foreach (var v in s.Values)
            {
                if (double.IsNaN(v)) continue;
                if (v < min) min = v;
                if (v > max) max = v;
            }
        }
        return min == double.MaxValue ? (double.NaN, double.NaN) : (min, max);
    }

    private void DrawMultiCurves(DrawingContext context, IReadOnlyList<TrendSeries> series, int count,
        double width, double areaH)
    {
        var (min, max) = MultiRange(series);
        if (double.IsNaN(min)) return;
        Pad(ref min, ref max);

        var plotW = width - PadL - PadR;
        var plotH = areaH - PadT - PadB;
        if (plotW <= 0 || plotH <= 0) return;

        double X(int i) => PadL + plotW * i / (count - 1);
        double Y(double v) => PadT + plotH * (1 - (v - min) / (max - min));
        var stepPx = plotW / Math.Max(1, count - 1);

        foreach (var line in series)
        {
            if (line.Stroke is not { } stroke) continue;
            var values = line.Values;
            if (values.Count < 2) continue;

            var runs = new List<List<Point>>();
            var run = new List<Point>();
            for (var i = 0; i < values.Count && i < count; i++)
            {
                var v = values[i];
                if (double.IsNaN(v))
                {
                    if (run.Count > 0)
                    {
                        runs.Add(run);
                        run = new List<Point>();
                    }
                    continue;
                }
                run.Add(new Point(X(i), Y(v)));
            }
            if (run.Count > 0) runs.Add(run);
            if (runs.Count == 0) continue;

            var shape = new List<Point>(values.Count);
            foreach (var r in runs) shape.AddRange(Soften(r, stepPx));
            if (shape.Count == 0) continue;

            var pen = new Pen(stroke, Thickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(shape[0], false);
                AppendSmooth(ctx, shape);
                ctx.EndFigure(false);
            }
            context.DrawGeometry(null, pen, geo);

            if (!ShowEndDot) continue;
            var end = shape[^1];
            if (TryColor(stroke) is { } color)
            {
                context.DrawEllipse(new SolidColorBrush(Color.FromArgb(32, color.R, color.G, color.B)),
                    null, end, 4.8, 4.8);
            }
            context.DrawEllipse(stroke, null, end, 2.5, 2.5);
        }
    }

    private const double LegendFontSize = 10.5;
    private const double LegendRowHeight = 16;
    private const double LegendDot = 6;
    private const double LegendDotGap = 4.5;
    private const double LegendItemGap = 12;
    private const double LegendTopPad = 3;

    private sealed record LegendItem(string Name, IBrush Brush, FormattedText Text, double Width);

    private sealed record LegendRow(IReadOnlyList<LegendItem> Items, double Width);

    private sealed record LegendLayout(IReadOnlyList<LegendRow> Rows, double Height, IBrush Foreground);

    private LegendLayout LayoutLegend(IReadOnlyList<TrendSeries> series, double width)
    {
        var fg = LegendForeground ?? TipForeground ?? Brushes.Gray;
        var typeface = new Typeface(FontFamily.Default);
        var maxW = Math.Max(40, width - 8);
        var dotW = LegendDot + LegendDotGap;

        var entries = new List<(string Name, IBrush Brush, double FullW, double MinW)>();
        foreach (var s in series)
        {
            if (string.IsNullOrWhiteSpace(s.Name)) continue;
            var full = MeasureLegendText(s.Name, fg, typeface);
            var minW = MeasureLegendText(MinLegendLabel(s.Name), fg, typeface).Width;
            entries.Add((s.Name, s.Stroke ?? fg, full.Width, Math.Min(full.Width, minW)));
        }

        var rows = new List<LegendRow>();
        if (entries.Count > 0)
        {
            var gap = LegendItemGap;
            var minTotal = entries.Count * dotW + (entries.Count - 1) * gap + entries.Sum(e => e.MinW);
            if (minTotal <= maxW)
            {
                // 一排排得下（或缩掉部分字后能排下）：按需均摊可用文字宽度，长名字压成省略号，
                // 每项至少保留两个字，不会把某一项整段吞掉或挤出画面
                var textBudget = maxW - entries.Count * dotW - (entries.Count - 1) * gap;
                var alloc = AllocateLegendText(
                    entries.Select(e => e.FullW).ToArray(),
                    entries.Select(e => e.MinW).ToArray(),
                    Math.Max(0, textBudget));
                var items = new List<LegendItem>(entries.Count);
                var rowW = 0.0;
                for (var i = 0; i < entries.Count; i++)
                {
                    var text = FitLegendText(entries[i].Name, alloc[i], fg, typeface);
                    var itemW = dotW + text.Width;
                    items.Add(new LegendItem(entries[i].Name, entries[i].Brush, text, itemW));
                    rowW += itemW + (i > 0 ? gap : 0);
                }
                rows.Add(new LegendRow(items, rowW));
            }
            else
            {
                // 设备太多：分成多排，每一项仍按行宽截断，至少保留一两个字
                var row = new List<LegendItem>();
                var rowW = 0.0;
                foreach (var e in entries)
                {
                    var text = FitLegendText(e.Name, Math.Max(0, maxW - dotW), fg, typeface);
                    var itemW = dotW + text.Width;
                    var addW = row.Count == 0 ? itemW : LegendItemGap + itemW;
                    if (row.Count > 0 && rowW + addW > maxW)
                    {
                        rows.Add(new LegendRow(row, rowW));
                        row = new List<LegendItem>();
                        rowW = 0;
                        addW = itemW;
                    }
                    row.Add(new LegendItem(e.Name, e.Brush, text, itemW));
                    rowW += addW;
                }
                if (row.Count > 0) rows.Add(new LegendRow(row, rowW));
            }
        }

        var height = rows.Count == 0 ? 0 : LegendTopPad + rows.Count * LegendRowHeight;
        return new LegendLayout(rows, height, fg);
    }

    /// <summary>悬停辅助竖虚线：比网格线明显一档，深浅主题都看得清。</summary>
    private Pen HoverGuidePen(IBrush? fallback)
    {
        var c = TryColor(LegendForeground)
            ?? TryColor(TipForeground)
            ?? TryColor(fallback)
            ?? Colors.Gray;
        return new Pen(new SolidColorBrush(Color.FromArgb(110, c.R, c.G, c.B)), 1,
            dashStyle: new DashStyle(new double[] { 3, 3 }, 0));
    }

    /// <summary>气泡放在指针旁边：偏左就放右边、偏右就放左边，放不下再翻到另一侧。</summary>
    private static double TooltipLeft(double anchorX, double tw, double width)
    {
        const double offset = 12;
        var preferRight = anchorX < width / 2;
        var left = preferRight ? anchorX + offset : anchorX - offset - tw;
        if (left < 0 || left + tw > width)
            left = preferRight ? anchorX - offset - tw : anchorX + offset;
        return Math.Clamp(left, 0, Math.Max(0, width - tw));
    }

    private static FormattedText MeasureLegendText(string text, IBrush fg, Typeface typeface) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, LegendFontSize, fg);

    /// <summary>图例最少留的字：最多两个字再加省略号；短名字本来就不长就直接全留。</summary>
    private static string MinLegendLabel(string name) =>
        name.Length <= 2 ? name : name[..2] + "…";

    /// <summary>把一条图例文字压进 maxWidth：放不下时截断并补省略号，但至少保留两个字。</summary>
    private static FormattedText FitLegendText(string name, double maxWidth, IBrush fg, Typeface typeface)
    {
        var full = MeasureLegendText(name, fg, typeface);
        if (full.Width <= maxWidth + 0.01 || name.Length <= 2) return full;

        var keep = 2;
        for (var k = name.Length - 1; k > 2; k--)
        {
            if (MeasureLegendText(name[..k] + "…", fg, typeface).Width <= maxWidth)
            {
                keep = k;
                break;
            }
        }
        return MeasureLegendText(name[..keep] + "…", fg, typeface);
    }

    /// <summary>把可用文字宽度均摊给各条图例：短名字按原宽拿走，剩下的再均给长名字。</summary>
    private static double[] AllocateLegendText(double[] fullW, double[] minW, double budget)
    {
        var n = fullW.Length;
        var alloc = new double[n];
        var remaining = budget;
        var open = new List<int>(n);
        for (var i = 0; i < n; i++) open.Add(i);

        while (open.Count > 0)
        {
            var share = remaining / open.Count;
            var satisfied = new List<int>();
            foreach (var i in open)
                if (fullW[i] <= share) satisfied.Add(i);

            if (satisfied.Count == 0)
            {
                foreach (var i in open) alloc[i] = Math.Max(minW[i], share);
                break;
            }

            foreach (var i in satisfied)
            {
                alloc[i] = fullW[i];
                remaining -= fullW[i];
            }
            open.RemoveAll(i => satisfied.Contains(i));
        }

        for (var i = 0; i < n; i++) alloc[i] = Math.Max(alloc[i], minW[i]);
        return alloc;
    }

    private static void DrawLegend(DrawingContext context, LegendLayout legend, double width, double top)
    {
        for (var r = 0; r < legend.Rows.Count; r++)
        {
            var row = legend.Rows[r];
            var x = Math.Max(0, (width - row.Width) / 2);
            var rowTop = top + LegendTopPad + r * LegendRowHeight;
            var cy = rowTop + LegendRowHeight / 2;
            foreach (var item in row.Items)
            {
                context.DrawEllipse(item.Brush, null, new Point(x + LegendDot / 2, cy), LegendDot / 2, LegendDot / 2);
                context.DrawText(item.Text, new Point(x + LegendDot + LegendDotGap, cy - item.Text.Height / 2));
                x += item.Width + LegendItemGap;
            }
        }
    }

    private void DrawHoverMulti(DrawingContext context, IReadOnlyList<TrendSeries> series, int count,
        double width, double areaH, double totalH)
    {
        var idx = _hoverIndex;
        if (idx < 0 || idx >= count) return;
        var plotW = width - PadL - PadR;
        var plotH = areaH - PadT - PadB;
        if (plotW <= 0 || plotH <= 0) return;

        var (min, max) = MultiRange(series);
        if (double.IsNaN(min)) return;
        Pad(ref min, ref max);

        var x = PadL + plotW * idx / (count - 1);
        var guidePen = HoverGuidePen(series[0].Stroke);

        var points = new List<(double Y, IBrush Brush)>();
        foreach (var s in series)
        {
            var v = idx < s.Values.Count ? s.Values[idx] : double.NaN;
            if (double.IsNaN(v)) continue;
            var y = PadT + plotH * (1 - (v - min) / (max - min));
            var brush = s.Stroke ?? Brushes.Gray;
            // 每条线从自己的落点往左右拉一条同色辅助虚线，方便横向对刻度看数值
            if (TryColor(brush) is { } c)
            {
                var hpen = new Pen(new SolidColorBrush(Color.FromArgb(74, c.R, c.G, c.B)),
                    1, dashStyle: new DashStyle(new double[] { 3, 3 }, 0));
                context.DrawLine(hpen, new Point(PadL, y), new Point(width - PadR, y));
            }
            points.Add((y, brush));
        }
        context.DrawLine(guidePen, new Point(x, PadT), new Point(x, PadT + plotH));
        foreach (var (y, brush) in points)
        {
            if (TryColor(brush) is { } c)
            {
                context.DrawEllipse(new SolidColorBrush(Color.FromArgb(45, c.R, c.G, c.B)),
                    null, new Point(x, y), 5.5, 5.5);
            }
            context.DrawEllipse(brush, null, new Point(x, y), 2.6, 2.6);
        }
        // 读数气泡不画在这里：统一挂到窗口 OverlayLayer（见 UpdateHoverTip），不被卡片边界裁掉
    }

    /// <summary>
    /// 按当前悬停位置刷新多线读数气泡：一行一台完整列出，挂在窗口最上层
    /// （OverlayLayer），可以超出卡片范围，只约束在窗口内。
    /// </summary>
    private void UpdateHoverTip()
    {
        var idx = _hoverIndex;
        if (idx < 0 || !IsVisible || IsBars || IsDots || Series is not { Count: >= 2 } multi)
        {
            HideHoverTip();
            return;
        }

        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width < 8 || height < 8) { HideHoverTip(); return; }

        var count = 0;
        foreach (var s in multi) count = Math.Max(count, s.Values.Count);
        if (count < 2 || idx >= count) { HideHoverTip(); return; }

        var legend = LayoutLegend(multi, width);
        var legendH = legend.Rows.Count > 0 && legend.Height <= height * 0.4 ? legend.Height : 0;
        var areaH = height - legendH;
        if (areaH < 12) areaH = height;
        var plotW = width - PadL - PadR;
        var plotH = areaH - PadT - PadB;
        if (plotW <= 0 || plotH <= 0) { HideHoverTip(); return; }

        var (min, max) = MultiRange(multi);
        if (double.IsNaN(min)) { HideHoverTip(); return; }
        Pad(ref min, ref max);

        var entries = new List<(string Name, double Value, IBrush Brush)>();
        var anchorY = PadT + plotH / 2;
        foreach (var s in multi)
        {
            var v = idx < s.Values.Count ? s.Values[idx] : double.NaN;
            if (double.IsNaN(v)) continue;
            var y = PadT + plotH * (1 - (v - min) / (max - min));
            anchorY = Math.Min(anchorY, y);
            entries.Add((s.Name, v, s.Stroke ?? Brushes.Gray));
        }
        entries.Sort((a, b) => b.Value.CompareTo(a.Value));

        var x = PadL + plotW * idx / (count - 1);
        var fg = TipForeground ?? Brushes.White;
        var typeface = new Typeface(FontFamily.Default);
        var timeFt = new FormattedText($"{TimeLabel(idx, count)}" + (entries.Count == 0 ? "  无采样" : ""),
            CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, 10.5, fg);
        var lineH = Math.Max(13.0, timeFt.Height + 1);
        const double padX = 8, padY = 5, dotW = 9;
        var rows = new List<FormattedText>(entries.Count);
        var contentW = timeFt.Width;
        foreach (var e in entries)
        {
            var ft = new FormattedText($"{e.Name}  {ValueLabel(e.Value)}", CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, typeface, 10.5, fg);
            rows.Add(ft);
            contentW = Math.Max(contentW, ft.Width + dotW);
        }
        var tw = contentW + padX * 2;
        var th = padY * 2 + timeFt.Height + (rows.Count > 0 ? rows.Count * lineH + 2 : 0);

        var overlay = OverlayLayer.GetOverlayLayer(this);
        if (overlay is null) { HideHoverTip(); return; }

        if (_hoverTip is null)
            _hoverTip = new HoverTipControl();
        _hoverTip.Width = tw;
        _hoverTip.Height = th;
        _hoverTip.Paint = ctx => PaintHoverTip(ctx, tw, th, timeFt, lineH, rows, entries);
        if (!ReferenceEquals(_hoverTip.Parent, overlay))
            overlay.Children.Add(_hoverTip);

        // 位置：贴在辅助竖线旁边，优先放在最高落点上方，窗口里放不下就翻到另一侧
        var origin = this.TranslatePoint(new Point(0, 0), overlay) ?? default;
        var overlayW = overlay.Bounds.Width > 0 ? overlay.Bounds.Width : width;
        var overlayH = overlay.Bounds.Height > 0 ? overlay.Bounds.Height : height;
        const double margin = 6, gap = 12;
        var ax = origin.X + x;
        var ay = origin.Y + anchorY;

        var left = ax + gap;
        if (left + tw > overlayW - margin) left = ax - gap - tw;
        left = Math.Clamp(left, margin, Math.Max(margin, overlayW - tw - margin));

        var top = ay - th - 10;
        if (top < margin) top = ay + 10;
        top = Math.Clamp(top, margin, Math.Max(margin, overlayH - th - margin));

        Canvas.SetLeft(_hoverTip, left);
        Canvas.SetTop(_hoverTip, top);
        _hoverTip.IsVisible = true;
        _hoverTip.InvalidateVisual();
    }

    private void HideHoverTip()
    {
        if (_hoverTip is null) return;
        if (_hoverTip.Parent is OverlayLayer overlay) overlay.Children.Remove(_hoverTip);
        _hoverTip.Paint = null;
    }

    private void PaintHoverTip(DrawingContext context, double tw, double th, FormattedText timeFt, double lineH,
        List<FormattedText> rows, List<(string Name, double Value, IBrush Brush)> entries)
    {
        const double padX = 8, padY = 5, dotW = 9, dotR = 2.6;
        DrawTooltipBox(context, new Rect(0, 0, tw, th), 8);
        context.DrawText(timeFt, new Point(padX, padY));
        var y = padY + timeFt.Height + 2;
        for (var i = 0; i < rows.Count; i++)
        {
            var text = rows[i];
            context.DrawEllipse(entries[i].Brush, null, new Point(padX + dotR, y + text.Height / 2), dotR, dotR);
            context.DrawText(text, new Point(padX + dotW, y));
            y += lineH;
        }
    }

    /// <summary>悬停读数：竖向虚线 + 落点光点 + 一枚跟着位置走的小气泡（时间 + 数值）。</summary>
    private void DrawHover(DrawingContext context, IReadOnlyList<double> values, IBrush stroke,
        double width, double height)
    {
        var idx = _hoverIndex;
        if (idx < 0 || idx >= values.Count) return;
        var plotW = width - PadL - PadR;
        var plotH = height - PadT - PadB;
        if (plotW <= 0 || plotH <= 0) return;

        var x = IsBars
            ? BarCenterX(width, values.Count, idx)
            : PadL + plotW * idx / (values.Count - 1);
        var v = values[idx];
        // 柱子图里没数据的日子也按 0 参与悬停：不画柱子，但光点落在基线上，读数直接写 0
        var shown = IsBars && double.IsNaN(v) ? 0 : v;
        var y = double.NaN;

        if (IsBars)
        {
            var (_, max) = Range(values);
            if (!double.IsNaN(max) && max > 0 && shown > 0)
                y = height - Math.Max(2, (height - 1) * shown / max);
            else
                y = height - 2.5; // 这一格没有柱子（0 或没记录）：落点钉在基线上（留半个点高不裁切），一眼看出是哪一天
        }
        else
        {
            var (min, max) = Range(values);
            if (!double.IsNaN(min))
            {
                // 和点阵用同一套值域：带上下沿时极值也参与换算，悬停落点才不会偏
                if (IsDots)
                {
                    min = Widen(min, Lows, lower: true);
                    max = Widen(max, Highs, lower: false);
                }
                Pad(ref min, ref max);
                if (!double.IsNaN(v)) y = PadT + plotH * (1 - (v - min) / (max - min));
            }
        }

        // 柱状模式悬停时用这一格自己的颜色（如果有），和柱子保持一致
        var markBrush = IsBars && BarBrushAt(idx) is { } barBrush ? barBrush : stroke;
        var guidePen = HoverGuidePen(markBrush);
        context.DrawLine(guidePen, new Point(x, PadT), new Point(x, PadT + plotH));

        if (!double.IsNaN(y))
        {
            if (TryColor(markBrush) is { } hc)
            {
                var hpen = new Pen(new SolidColorBrush(Color.FromArgb(74, hc.R, hc.G, hc.B)),
                    1, dashStyle: new DashStyle(new double[] { 3, 3 }, 0));
                context.DrawLine(hpen, new Point(PadL, y), new Point(width - PadR, y));
            }
            if (TryColor(markBrush) is { } c)
                context.DrawEllipse(new SolidColorBrush(Color.FromArgb(45, c.R, c.G, c.B)),
                    null, new Point(x, y), 5.5, 5.5);
            context.DrawEllipse(markBrush, null, new Point(x, y), 2.6, 2.6);
        }

        var text = IsBars
            ? $"{TimeLabel(idx, values.Count)}  {ValueLabel(shown)}"
            : double.IsNaN(v)
                ? $"{TimeLabel(idx, values.Count)}  无采样"
                : $"{TimeLabel(idx, values.Count)}  {ValueLabel(v)}";
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default), 10.5, TipForeground ?? Brushes.White);

        var tw = ft.Width + 14;
        var th = ft.Height + 8;
        var left = TooltipLeft(x, tw, width);
        var top = double.IsNaN(y) ? PadT : y - th - 8;
        if (top < 0) top = (double.IsNaN(y) ? PadT : y + 8);
        top = Math.Clamp(top, 0, Math.Max(0, height - th));

        var rect = new Rect(left, top, tw, th);
        DrawTooltipBox(context, rect, 8);
        context.DrawText(ft, new Point(left + 7, top + 4));
    }

    /// <summary>横轴标签：给了每个点的文字就直接用（体重按真实称重日期），否则按天/整点/最后一格倒推。</summary>
    private string TimeLabel(int idx, int count)
    {
        if (XLabels is { Count: > 0 } labels && idx >= 0 && idx < labels.Count
            && !string.IsNullOrEmpty(labels[idx]))
            return labels[idx];
        // 按天的历史：最后一格是今天，往前一天一格
        if (IsDailyBars)
            return $"{DateTime.Today.AddDays(idx - (count - 1)):M/d}";
        if (IsBars) return $"{idx:00}:00";
        var minutes = Math.Max(0, TimeStepMinutes) * (count - 1 - idx);
        var t = DateTime.Now.AddMinutes(-minutes);
        return $"{t:HH:mm}";
    }

    private string ValueLabel(double v)
    {
        var unit = UnitText ?? "";
        if (unit == "W")
            return v >= 1000 ? $"{v / 1000:0.##} kW" : $"{v:0} W";
        if (unit == "%") return $"{v:0}{unit}";
        // 用水按吨：一格通常只有几升到几十升，小数点后留三位才看得出差别
        if (unit is "吨" or "m³") return $"{v:0.###}{unit}";
        // 用电（电网 / 用电卡按天合计）与电网数据同口径，保留两位小数
        if (unit == "度") return $"{v:0.00}{unit}";
        if (Math.Abs(v) < 1) return $"{v:0.###}{unit}";
        return $"{v:0.#}{unit}";
    }

    private static void FillRoundRect(DrawingContext ctx, IBrush brush, Rect rect, double r)
    {
        ctx.DrawGeometry(brush, null, RoundRectGeometry(rect, r));
    }

    private static StreamGeometry RoundRectGeometry(Rect rect, double r)
    {
        r = Math.Min(r, Math.Min(rect.Width, rect.Height) / 2);
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            g.BeginFigure(new Point(rect.X + r, rect.Y), true);
            g.LineTo(new Point(rect.Right - r, rect.Y));
            g.QuadraticBezierTo(new Point(rect.Right, rect.Y), new Point(rect.Right, rect.Y + r));
            g.LineTo(new Point(rect.Right, rect.Bottom - r));
            g.QuadraticBezierTo(new Point(rect.Right, rect.Bottom), new Point(rect.Right - r, rect.Bottom));
            g.LineTo(new Point(rect.X + r, rect.Bottom));
            g.QuadraticBezierTo(new Point(rect.X, rect.Bottom), new Point(rect.X, rect.Bottom - r));
            g.LineTo(new Point(rect.X, rect.Y + r));
            g.QuadraticBezierTo(new Point(rect.X, rect.Y), new Point(rect.X + r, rect.Y));
            g.EndFigure(true);
        }
        return geo;
    }

    /// <summary>
    /// 悬停气泡：弹层底色压成不透明（玻璃主题的卡面色只有 7% 白，直接抽掉透明度会变成纯白底），
    /// 再补一圈细描边和一点落影，叠在曲线上或浅色卡上都能看清边界；四角固定圆角，不会出现直角方块。
    /// </summary>
    private void DrawTooltipBox(DrawingContext ctx, Rect rect, double radius)
    {
        var bg = OpaqueBrush(TipBackground ?? DefaultTipBg);
        var fg = TryColor(TipForeground);
        var borderColor = fg is { } c
            ? Color.FromArgb(38, c.R, c.G, c.B)
            : Color.FromArgb(38, 255, 255, 255);

        // 两档淡落影，贴着底边往下压一点，浅色白底上也能看出气泡轮廓
        ctx.DrawGeometry(new SolidColorBrush(Color.FromArgb(22, 0, 0, 0)), null,
            RoundRectGeometry(new Rect(rect.X, rect.Y + 2.5, rect.Width, rect.Height), radius));
        ctx.DrawGeometry(new SolidColorBrush(Color.FromArgb(16, 0, 0, 0)), null,
            RoundRectGeometry(new Rect(rect.X, rect.Y + 1, rect.Width, rect.Height), radius));

        ctx.DrawGeometry(bg, new Pen(new SolidColorBrush(borderColor), 1), RoundRectGeometry(rect, radius));
    }

    private static IBrush OpaqueBrush(IBrush source)
    {
        if (source is ISolidColorBrush s)
        {
            var c = s.Color;
            return new SolidColorBrush(Color.FromArgb(255, c.R, c.G, c.B));
        }
        return new SolidColorBrush(Color.FromRgb(22, 26, 36));
    }

    private static readonly IBrush DefaultTipBg = new SolidColorBrush(Color.FromArgb(235, 22, 26, 36));

    private static (double Min, double Max) Range(IReadOnlyList<double> values)
    {
        var min = double.MaxValue;
        var max = double.MinValue;
        foreach (var v in values)
        {
            if (double.IsNaN(v)) continue;
            if (v < min) min = v;
            if (v > max) max = v;
        }
        return min == double.MaxValue ? (double.NaN, double.NaN) : (min, max);
    }

    /// <summary>有效值的平均；一个有效值都没有时返回 NaN。</summary>
    private static double Mean(IReadOnlyList<double> values)
    {
        var sum = 0.0;
        var count = 0;
        foreach (var v in values)
        {
            if (double.IsNaN(v)) continue;
            sum += v;
            count++;
        }
        return count == 0 ? double.NaN : sum / count;
    }

    private static void Pad(ref double min, ref double max)
    {
        var range = max - min;
        if (range < 1e-6)
        {
            // 一整天读数不动（比如恒定 24℃）：给一条平线留出上下空间，别贴边
            var mid = (max + min) / 2;
            min = mid - (Math.Abs(mid) > 0 ? Math.Abs(mid) * 0.08 : 1);
            max = mid + (Math.Abs(mid) > 0 ? Math.Abs(mid) * 0.08 : 1);
            range = max - min;
        }
        var pad = range * 0.12;
        min -= pad;
        max += pad;
    }

    private static Color? TryColor(IBrush? brush) => brush switch
    {
        ISolidColorBrush solid => solid.Color,
        IGradientBrush gradient when gradient.GradientStops.Count > 0 => gradient.GradientStops[0].Color,
        _ => null
    };
}
