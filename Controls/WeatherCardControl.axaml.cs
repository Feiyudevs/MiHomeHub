// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using MiHomeHub.Services.Weather;
using Path = Avalonia.Controls.Shapes.Path;

namespace MiHomeHub.Controls;

/// <summary>
/// 天气卡（1:1 还原 Zonex 桌面天气组件 Widgets/Weather/WeatherWidgetWindow）：
/// 左侧今日实况（大字温度 + 图标描述 + 最高最低 + 降水概率），右侧「一周 / 今天细节」，
/// 一周视图是高低温平滑曲线 + 渐变带，今天视图是逐时温度曲线 + 8 项当天指标。
///
/// 数据由外部绑定注入（<see cref="Forecast"/> / <see cref="CityName"/> / <see cref="UpdatedText"/>），
/// 主程序只维护一份 Open-Meteo 预报（MainViewModel.Weather），首页数据看板与桌面天气卡共用它。
/// 布局只改文本与可见性、按实际量到的宽高重画曲线，不动宿主卡片几何（几何变化 = 玻璃重采 = 闪）。
/// </summary>
public partial class WeatherCardControl : UserControl
{
    /// <summary>一次完整预报（7 天 + 逐时 + 当天细节）。</summary>
    public static readonly StyledProperty<WeatherData.Forecast?> ForecastProperty =
        AvaloniaProperty.Register<WeatherCardControl, WeatherData.Forecast?>(nameof(Forecast));

    public WeatherData.Forecast? Forecast
    {
        get => GetValue(ForecastProperty);
        set => SetValue(ForecastProperty, value);
    }

    /// <summary>城市名（顶行左侧）。</summary>
    public static readonly StyledProperty<string> CityNameProperty =
        AvaloniaProperty.Register<WeatherCardControl, string>(nameof(CityName), "北京");

    public string CityName
    {
        get => GetValue(CityNameProperty);
        set => SetValue(CityNameProperty, value);
    }

    /// <summary>更新时间文案（顶行中部，如「12:30 更新」）。</summary>
    public static readonly StyledProperty<string> UpdatedTextProperty =
        AvaloniaProperty.Register<WeatherCardControl, string>(nameof(UpdatedText), "");

    public string UpdatedText
    {
        get => GetValue(UpdatedTextProperty);
        set => SetValue(UpdatedTextProperty, value);
    }

    /// <summary>「今天 / 一周」当前视图：true = 今天细节（默认），false = 一周。</summary>
    public static readonly StyledProperty<bool> TodayViewProperty =
        AvaloniaProperty.Register<WeatherCardControl, bool>(nameof(TodayView), true);

    public bool TodayView
    {
        get => GetValue(TodayViewProperty);
        set => SetValue(TodayViewProperty, value);
    }

    /// <summary>
    /// 紧凑版式：首页数据看板把大卡高度收在同一条线上，逐时 / 一周曲线压矮一档、指标区收上下留白。
    /// 默认 false = 桌面天气卡 400×200 的完整版式。
    /// </summary>
    public static readonly StyledProperty<bool> CompactProperty =
        AvaloniaProperty.Register<WeatherCardControl, bool>(nameof(Compact));

    public bool Compact
    {
        get => GetValue(CompactProperty);
        set => SetValue(CompactProperty, value);
    }

    /// <summary>「详细信息展示情况」选了「一直显示」：不靠鼠标移入也露出顶栏按钮、刻度与指标区。</summary>
    public static readonly StyledProperty<bool> DetailsAlwaysProperty =
        AvaloniaProperty.Register<WeatherCardControl, bool>(nameof(DetailsAlways));

    public bool DetailsAlways
    {
        get => GetValue(DetailsAlwaysProperty);
        set => SetValue(DetailsAlwaysProperty, value);
    }

    private bool DetailsVisible => _hover || DetailsAlways;

    // 7 列格子引用；构造时建好，之后只改文本 / 位置
    private readonly TextBlock?[] _dayLabel = new TextBlock[7];
    private readonly TextBlock?[] _iconLabel = new TextBlock[7];
    private readonly TextBlock?[] _popLabel = new TextBlock[7];
    private readonly TextBlock?[] _hiLabel = new TextBlock[7];
    private readonly TextBlock?[] _loLabel = new TextBlock[7];
    private readonly Ellipse?[] _hiDot = new Ellipse[7];
    private readonly Ellipse?[] _loDot = new Ellipse[7];
    private readonly Ellipse?[] _hiHalo = new Ellipse[7];
    private readonly Ellipse?[] _loHalo = new Ellipse[7];
    private Path? _hiCurve;
    private Path? _loCurve;
    private Path? _band;

    private const double DefaultColWidth = 38;
    private const double HourPlotLeft = 2, HourPlotRightPad = 4;

    // 曲线几何按版式切换：完整版（桌面 400×200）与紧凑版（首页看板）各一组；
    // 只用字段不用常量，Compact 变了就地重排、重画，不动宿主卡片几何。
    private double _hourChartHeight = 92;
    private double _weekChartHeight = 104;
    private double _hiTop = 16, _hiBottom = 46, _loTop = 60, _loBottom = 86;
    private static readonly int[] HourAxisHours = { 0, 6, 12, 18 };
    private readonly TextBlock?[] _hourAxis = new TextBlock?[4];
    private Canvas? _weekCanvas;

    private Path? _hourArea;
    private Path? _hourCurve;
    private Line? _hourNowLine;
    private Ellipse? _hourNowDot;
    private TextBlock? _hourNowLabel;

    private IReadOnlyList<WeatherData.DayForecast>? _lastDays;
    private IReadOnlyList<WeatherData.HourPoint>? _lastHours;
    private int _lastNowHour;

    // 紧凑版（首页看板）：曲线占满上半区，下面的小字（刻度 + 八项指标）平时收起，
    // 鼠标压在卡上才展开；_metricsHeight 是那排小字的自然高度。
    private double _metricsHeight = 46;
    private bool _hover;
    private bool _metricsTransitionsOn;

    // 尺寸自适应：卡片被压得很小的时候，放不下的那部分先换一种排法，实在排不下就整块收起来，
    // 绝不让字被卡边切掉。0 = 八项指标四列；1 = 同一批指标改两列四行；2 = 指标收起；
    // 3 = 右侧曲线也收起；4 = 只剩城市 / 温度 / 天气。
    // 判据全用控件自己的宽高（卡面内距在外面），阈值按每格「指标名 + 读数」量出来的放不下点定：
    // 四列要每格五十多像素才排得开，一般得 420 宽以上的卡；两列三百多宽的卡就够。
    private const double MetricsFullWidth = 380;
    private const double MetricsFullHeight = 112;
    private const double MetricsFlowWidth = 264;
    private const double MetricsFlowHeight = 126;
    private const double ChartMinWidth = 224;
    private const double ChartMinHeight = 86;
    private const double CompactMinWidth = 196;
    private const double CompactMinHeight = 72;
    private int _density = -1;
    private bool _metricsNarrow;
    private bool _hasPop;

    // 卡面不自己铺底：文字与曲线全部跟着主题走。三档文字取 DskText* 主题资源（和旁边几张
    // 数据卡同一套），温度曲线保留天气卡自己的暖 / 冷两级——深色档用 Zonex 原色，
    // 浅色档换成饱和度高一点的同色相，压在白卡面上才不糊。
    private IBrush _textMain = new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
    private IBrush _textSub = new SolidColorBrush(Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF));
    private IBrush _textThird = new SolidColorBrush(Color.FromArgb(0x94, 0xFF, 0xFF, 0xFF));
    private IBrush _switchFill = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
    private bool _lightTheme;
    private Color _hi1, _hi2, _lo1, _lo2, _hiText, _loText;

    public WeatherCardControl()
    {
        InitializeComponent();
        BuildListRows();
        BuildTodayChart();

        // 先按自然高度量一遍指标区：紧凑版收起 / 展开就是在这两个高度之间走过渡。
        // 量完把高度还原成自动：大卡里指标区必须按实际内容占位，写死高度会把最后一行挤出卡面。
        if (MetricsGrid is not null)
        {
            MetricsGrid.Height = double.NaN;
            MetricsGrid.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var h = MetricsGrid.DesiredSize.Height;
            if (h > 1) _metricsHeight = Math.Ceiling(h);
            MetricsGrid.Height = double.NaN;
        }

        // 悬停判定挂在真正吃鼠标的那层：RootCard 有透明底，:pointerover 本来就走它
        if (RootCard is not null)
        {
            RootCard.PointerEntered += (_, _) => SetHover(true);
            RootCard.PointerExited += (_, _) => SetHover(false);
        }

        // 首帧量到真实尺寸后按剩余空间决定露哪几块，之后桌面卡拉小 / 拉大都会跟着换档
        SizeChanged += (_, e) => ApplyDensity(e.NewSize);

        RebuildPalette();
        ApplyPlaceholder();
        ApplyView();
        ApplyDetailMode();
        ActualThemeVariantChanged += (_, _) => RebuildPalette();
        AttachedToVisualTree += (_, _) => RebuildPalette();
    }

    /// <summary>鼠标进出卡片：紧凑版据此收起 / 展开下半部分的小字。</summary>
    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        SetHover(true);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        SetHover(false);
    }

    private void SetHover(bool on)
    {
        if (_hover == on) return;
        _hover = on;
        if (Compact) ApplyMetricsState(DetailsVisible);
    }

    private void ApplyDetailMode()
    {
        if (RootCard is not null) RootCard.Classes.Set("detail-always", DetailsAlways);
        if (Compact && MetricsGrid is not null && _density < 2) ApplyMetricsState(DetailsVisible);
    }

    /// <summary>
    /// 按当前可用宽高换档：卡片被拖得很小时，每隔一档就整块收起一块内容，
    /// 而不是让 Grid 把里面的字挤到卡边外、被圆角裁掉半截。
    /// 档位只看控件宽高，不读内容，不会因为收了一块又反推回上一档（无来回抖动）。
    /// </summary>
    private void ApplyDensity(Size size)
    {
        if (size.Width < 1 || size.Height < 1) return;

        var level = 0;
        if (size.Width < MetricsFullWidth)
        {
            // 四列排不开：够宽够高就改成两列四行（八项一项不少），否则整块收起
            level = size.Width >= MetricsFlowWidth && size.Height >= MetricsFlowHeight ? 1 : 2;
        }
        else if (size.Height < MetricsFullHeight)
        {
            // 宽度够、卡片却压得很矮：两行指标一样会顶到卡边，直接收起
            level = 2;
        }
        if (size.Width < ChartMinWidth || size.Height < ChartMinHeight) level = 3;
        if (size.Width < CompactMinWidth || size.Height < CompactMinHeight) level = 4;

        if (level == _density) return;
        _density = level;
        ApplyDensityVisuals();
    }

    private void ApplyDensityVisuals()
    {
        ApplyMetricsFlow(_density == 1);

        // 八项指标：放不下四列、又不够宽高排两列时整块收起，曲线顺势吃掉这块高度。
        if (MetricsGrid is not null)
        {
            bool show = _density < 2;
            MetricsGrid.IsVisible = show;
            if (show)
            {
                if (Compact) ApplyMetricsState(DetailsVisible);
                else
                {
                    MetricsGrid.Height = double.NaN;
                    MetricsGrid.Opacity = 1;
                }
            }
        }

        // 逐时刻度：曲线区太窄时四档字会叠在一起，跟着右侧面板一起收；
        // 两列指标那一档曲线只剩一条窄带，刻度与「逐时」小字也一并收起，把高度全让给曲线
        for (var k = 0; k < _hourAxis.Length; k++)
            if (_hourAxis[k] is { } axis) axis.IsVisible = _density != 1 && _density < 3;
        if (TxtHourCaption is not null) TxtHourCaption.IsVisible = _density != 1;

        // 右侧面板（逐时 / 一周）：再窄下去曲线和 7 列标签只剩一条缝，整块不画
        ApplyViewVisibility();

        // 左侧次要两行：卡片再矮下去只留温度与天气，保持一眼能读
        if (TxtHiLo is not null) TxtHiLo.IsVisible = _density < 4;
        if (TxtPop is not null) TxtPop.IsVisible = _hasPop && _density < 4;

        // 顶行同理：右侧面板收起后「今天 / 一周」已无处可切，跟着收；最后连更新时间也收，
        // 只留齿轮（换城市）
        if (TxtUpdated is not null) TxtUpdated.IsVisible = _density < 4;
        if (ViewSwitch is not null) ViewSwitch.IsVisible = _density < 3;

        if (TodayView) DrawTodayChart(); else DrawWeekChart();
    }

    /// <summary>
    /// 八项指标的排列：宽的时候四列两行（名称 + 读数并排），窄的时候两列四行。
    /// 只改行列定义与每格的落位，文本和显隐都不动；换完顺手把紧凑版展开要用的自然高度重算一遍。
    /// </summary>
    private void ApplyMetricsFlow(bool narrow)
    {
        if (MetricsGrid is null || _metricsNarrow == narrow) return;
        _metricsNarrow = narrow;

        MetricsGrid.ColumnDefinitions = ColumnDefinitions.Parse(narrow ? "*,*" : "1*,1*,1.45*,1*");
        MetricsGrid.RowDefinitions = RowDefinitions.Parse(narrow ? "Auto,Auto,Auto,Auto" : "Auto,Auto");
        MetricsGrid.RowSpacing = narrow ? 5 : 8;
        MetricsGrid.ColumnSpacing = narrow ? 10 : 8;

        var perRow = narrow ? 2 : 4;
        for (var i = 0; i < MetricsGrid.Children.Count; i++)
        {
            var cell = MetricsGrid.Children[i];
            Grid.SetRow(cell, i / perRow);
            Grid.SetColumn(cell, i % perRow);
        }

        // 行数变了，_metricsHeight（紧凑版悬停展开的目标高度）跟着变；
        // 量尺寸放到下一拍，避免在布局过程里再触发一次测量。
        if (MetricsGrid.IsVisible)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (MetricsGrid is null || _metricsNarrow != narrow || !MetricsGrid.IsVisible) return;
                var width = MetricsGrid.Bounds.Width > 1 ? MetricsGrid.Bounds.Width : double.PositiveInfinity;
                var height = MetricsGrid.Height;
                MetricsGrid.Height = double.NaN;
                MetricsGrid.Measure(new Size(width, double.PositiveInfinity));
                if (MetricsGrid.DesiredSize.Height > 1)
                    _metricsHeight = Math.Ceiling(MetricsGrid.DesiredSize.Height);
                MetricsGrid.Height = height;
                if (Compact) ApplyMetricsState(DetailsVisible);
            });
        }
    }

    /// <summary>高度 / 透明度的过渡只挂一次：先落到收起态再挂，避免第一次从自动高度插值。</summary>
    private void EnsureMetricsTransitions()
    {
        if (_metricsTransitionsOn || MetricsGrid is null) return;
        _metricsTransitionsOn = true;
        MetricsGrid.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = HeightProperty,
                Duration = TimeSpan.FromSeconds(0.22),
                Easing = new CubicEaseOut(),
            },
            new DoubleTransition
            {
                Property = OpacityProperty,
                Duration = TimeSpan.FromSeconds(0.18),
                Easing = new CubicEaseOut(),
            },
        };
    }

    private void ApplyMetricsState(bool show)
    {
        if (MetricsGrid is null) return;
        MetricsGrid.Height = show ? _metricsHeight : 0;
        MetricsGrid.Opacity = show ? 1 : 0;
    }

    static WeatherCardControl()
    {
        ForecastProperty.Changed.AddClassHandler<WeatherCardControl>((c, _) => c.ApplyForecast());
        CityNameProperty.Changed.AddClassHandler<WeatherCardControl>((c, _) => c.ApplyTexts());
        UpdatedTextProperty.Changed.AddClassHandler<WeatherCardControl>((c, _) => c.ApplyTexts());
        TodayViewProperty.Changed.AddClassHandler<WeatherCardControl>((c, _) => c.ApplyView());
        CompactProperty.Changed.AddClassHandler<WeatherCardControl>((c, _) => c.ApplyCompact());
        DetailsAlwaysProperty.Changed.AddClassHandler<WeatherCardControl>((c, _) => c.ApplyDetailMode());
    }

    /// <summary>
    /// 切换完整 / 紧凑版式：曲线区的高度与绘图上下界一起换，随后按新几何重画。
    /// 文字、切换状态、宿主卡片的尺寸都不动。
    /// </summary>
    private void ApplyCompact()
    {
        var compact = Compact;
        if (RootCard is not null) RootCard.Classes.Set("compact", compact);

        _hourChartHeight = compact ? 46 : 92;

        _weekChartHeight = compact ? 56 : 104;
        // 看板紧凑版一周曲线的三条温度带；大卡按实际高度等比摊开（见 DrawWeekChart）
        _hiTop = 16;
        _hiBottom = 28;
        _loTop = 32;
        _loBottom = 40;

        // 曲线行始终吃满剩下的高度：桌面卡拉大拉小都跟着缩放，看板上指标区平时收起、
        // 鼠标移入展开，Canvas 量出新高就重画，曲线跟着一起收 / 放。
        if (TodayPanel is not null && TodayPanel.RowDefinitions.Count > 0)
            TodayPanel.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
        if (TodayPanel is not null)
            TodayPanel.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
        if (HourCanvas is not null) HourCanvas.Height = double.NaN;
        if (MetricsGrid is not null && !compact)
        {
            MetricsGrid.Height = double.NaN;
            MetricsGrid.Opacity = 1;
            MetricsGrid.Transitions = null;
            _metricsTransitionsOn = false;
        }
        if (compact)
        {
            ApplyMetricsState(DetailsVisible);
            EnsureMetricsTransitions();
        }
        // 版式切换不改变「放不放得下」的判定，指标区的显隐仍按当前档位来
        if (MetricsGrid is not null) MetricsGrid.IsVisible = _density < 2;

        // 一周视图同理：曲线那一行在大卡里吃满剩余高度，看板上仍是固定的一档。
        if (ListGrid is not null)
        {
            if (ListGrid.RowDefinitions.Count > 2)
                ListGrid.RowDefinitions[2].Height = compact
                    ? new GridLength(_weekChartHeight)
                    : new GridLength(1, GridUnitType.Star);
            ListGrid.VerticalAlignment = compact
                ? Avalonia.Layout.VerticalAlignment.Center
                : Avalonia.Layout.VerticalAlignment.Stretch;
        }
        if (_weekCanvas is not null) _weekCanvas.Height = compact ? _weekChartHeight : double.NaN;

        for (var k = 0; k < _hourAxis.Length; k++)
            if (_hourAxis[k] is { } axis) Canvas.SetTop(axis, _hourChartHeight - 13);

        // 一周列表的星期 / 图标两行在紧凑版里也收一点间距，给曲线和下方的降水概率腾地方
        for (var i = 0; i < 7; i++)
        {
            if (_dayLabel[i] is { } day) day.Margin = new Thickness(0, 0, 0, compact ? 2 : 4);
            if (_iconLabel[i] is { } icon) icon.Margin = new Thickness(0, 0, 0, compact ? 2 : 5);
        }

        DrawTodayChart();
        DrawWeekChart();
    }

    /// <summary>
    /// 按当前主题重取卡面上的颜色：三档文字 / 开关底取主题资源（和旁边几张数据卡同一套），
    /// 温度曲线保留天气卡自己的暖（高）/ 冷（低）两级。浅色档把两级压深一档，
    /// 压在纸白卡面上才读得出，深色档就是 Zonex 原来那套。
    /// </summary>
    private void RebuildPalette()
    {
        bool light = ActualThemeVariant == ThemeVariant.Light;
        _lightTheme = light;

        _textMain = Res("DskTextBrush", light ? Color.Parse("#FF0B1220") : Color.Parse("#FFFFFFFF"));
        _textSub = Res("DskText2Brush", light ? Color.Parse("#FF3A4457") : Color.Parse("#B3FFFFFF"));
        _textThird = Res("DskText3Brush", light ? Color.Parse("#FF5A6478") : Color.Parse("#94FFFFFF"));
        _switchFill = Res("DskSwitchBrush", light ? Color.Parse("#FFE7EBF3") : Color.Parse("#33FFFFFF"));

        if (light)
        {
            _hi1 = Color.Parse("#FFE8892F");
            _hi2 = Color.Parse("#FFE2601F");
            _lo1 = Color.Parse("#FF5E96D8");
            _lo2 = Color.Parse("#FF3C79C4");
            _hiText = Color.Parse("#FFB4691A");
            _loText = Color.Parse("#FF3A6FAE");
        }
        else
        {
            _hi1 = Color.Parse("#FFFFC978");
            _hi2 = Color.Parse("#FFFF8A5F");
            _lo1 = Color.Parse("#FFA7C6F5");
            _lo2 = Color.Parse("#FF63A9E8");
            _hiText = Color.Parse("#FFFFDDAB");
            _loText = Color.Parse("#FFC2DCF8");
        }

        ApplyPalette();
        ApplyView();
    }

    /// <summary>把调色板刷到已经建好的元素上（曲线、圆点、光晕、7 列文字、逐时图）。</summary>
    private void ApplyPalette()
    {
        bool light = _lightTheme;
        var dotHi = light ? _hi2 : Colors.White;
        var dotLo = light ? _lo2 : Colors.White;
        byte hiA = light ? (byte)0xFF : (byte)0xF0;
        byte loA = light ? (byte)0xFF : (byte)0xE8;
        var hiTextBrush = new SolidColorBrush(_hiText);
        var loTextBrush = new SolidColorBrush(_loText);

        if (_band is not null)
        {
            _band.Fill = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(light ? A(_hi1, 0x38) : Color.FromArgb(0x6E, 0xFF, 0xB2, 0x5E), 0),
                    new GradientStop(light ? A(_hi2, 0x24) : Color.FromArgb(0x4A, 0xFF, 0xBC, 0x74), 0.32),
                    new GradientStop(light ? A(_hi2, 0x10) : Color.FromArgb(0x22, 0xFF, 0xCA, 0x94), 0.66),
                    new GradientStop(A(_hi2, 0x00), 1),
                },
            };
        }
        if (_hiCurve is not null) _hiCurve.Stroke = HGrad(A(_hi1, hiA), A(_hi2, hiA));
        if (_loCurve is not null) _loCurve.Stroke = HGrad(A(_lo1, loA), A(_lo2, loA));

        for (int i = 0; i < 7; i++)
        {
            if (_dayLabel[i] is { } day) day.Foreground = i == 0 ? _textMain : _textSub;
            if (_iconLabel[i] is { } icon) icon.Foreground = _textMain;
            if (_popLabel[i] is { } pop) pop.Foreground = _textThird;
            if (_hiLabel[i] is { } hiL) hiL.Foreground = hiTextBrush;
            if (_loLabel[i] is { } loL) loL.Foreground = loTextBrush;
            if (_hiDot[i] is { } hd) hd.Fill = new SolidColorBrush(dotHi);
            if (_loDot[i] is { } ld) ld.Fill = new SolidColorBrush(dotLo);
            if (_hiHalo[i] is { } hh) hh.Fill = new SolidColorBrush(A(_hi1, light ? (byte)0x2E : (byte)0x38));
            if (_loHalo[i] is { } hl) hl.Fill = new SolidColorBrush(A(_lo1, light ? (byte)0x28 : (byte)0x30));
        }

        if (_hourArea is not null)
        {
            _hourArea.Fill = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(light ? A(_hi1, 0x33) : Color.FromArgb(0x4A, 0xFF, 0xC0, 0x78), 0),
                    new GradientStop(light ? A(_hi1, 0x10) : Color.FromArgb(0x12, 0xFF, 0xC0, 0x78), 0.7),
                    new GradientStop(A(_hi1, 0x00), 1),
                },
            };
        }
        if (_hourCurve is not null) _hourCurve.Stroke = HGrad(A(_hi1, hiA), A(_hi2, hiA));
        if (_hourNowLine is not null)
            _hourNowLine.Stroke = new SolidColorBrush(A(ColorOf(_textSub, Colors.White), 0x59));
        if (_hourNowDot is not null) _hourNowDot.Fill = new SolidColorBrush(dotHi);
        if (_hourNowLabel is not null) _hourNowLabel.Foreground = hiTextBrush;
        for (int k = 0; k < _hourAxis.Length; k++)
            if (_hourAxis[k] is { } axis) axis.Foreground = _textThird;
    }

    private static Color A(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);

    private static Color ColorOf(IBrush brush, Color fallback)
        => brush is ISolidColorBrush s ? s.Color : fallback;

    /// <summary>取主题资源作画刷（先看桌面卡窗口里覆盖过的那份，再回落到全局）；取不到用兜底色。</summary>
    private IBrush Res(string key, Color fallback)
    {
        var variant = ActualThemeVariant;
        if (TryGetResource(key, variant, out var local) && local is IBrush localBrush) return localBrush;
        if (Application.Current?.TryGetResource(key, variant ?? ThemeVariant.Dark, out var global) == true
            && global is IBrush globalBrush)
            return globalBrush;
        return new SolidColorBrush(fallback);
    }

    /// <summary>7 列 + 温度曲线一次性建好，之后只写文本、挪 Canvas 子元素位置。</summary>
    private void BuildListRows()
    {
        var hCenter = Avalonia.Layout.HorizontalAlignment.Center;
        var vCenter = Avalonia.Layout.VerticalAlignment.Center;

        var canvas = new Canvas
        {
            IsHitTestVisible = false,
            Height = double.NaN,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
        };
        Grid.SetRow(canvas, 2);
        Grid.SetColumnSpan(canvas, 7);
        ListGrid.Children.Add(canvas);
        _weekCanvas = canvas;
        canvas.SizeChanged += (_, _) => DrawWeekChart();

        _band = new Path { IsVisible = false };
        canvas.Children.Add(_band);

        _hiCurve = MakeCurve(Brushes.Transparent);
        _loCurve = MakeCurve(Brushes.Transparent);
        canvas.Children.Add(_hiCurve);
        canvas.Children.Add(_loCurve);

        for (int i = 0; i < 7; i++)
        {
            var day = new TextBlock { FontSize = 10.5, Foreground = _textSub, HorizontalAlignment = hCenter, VerticalAlignment = vCenter };
            var icon = new TextBlock { FontSize = 13, Foreground = _textMain, HorizontalAlignment = hCenter, VerticalAlignment = vCenter };
            var pop = new TextBlock
            {
                FontSize = 9.5,
                Foreground = _textThird,
                HorizontalAlignment = hCenter,
                VerticalAlignment = vCenter,
                Height = 13,
            };

            Grid.SetColumn(day, i); Grid.SetRow(day, 0);
            Grid.SetColumn(icon, i); Grid.SetRow(icon, 1);
            Grid.SetColumn(pop, i); Grid.SetRow(pop, 3);
            day.Margin = new Thickness(0, 0, 0, 4);
            icon.Margin = new Thickness(0, 0, 0, 5);
            ListGrid.Children.Add(day);
            ListGrid.Children.Add(icon);
            ListGrid.Children.Add(pop);

            var hi = new TextBlock
            {
                FontSize = 10.5,
                FontWeight = FontWeight.Medium,
                Foreground = _textMain,
                Width = DefaultColWidth,
                TextAlignment = TextAlignment.Center,
                IsVisible = false,
            };
            var lo = new TextBlock
            {
                FontSize = 10.5,
                Foreground = _textSub,
                Width = DefaultColWidth,
                TextAlignment = TextAlignment.Center,
                IsVisible = false,
            };
            var hiDot = new Ellipse { Width = 5, Height = 5, Fill = _textMain, IsVisible = false };
            var loDot = new Ellipse { Width = 5, Height = 5, Fill = _textSub, IsVisible = false };
            var hiHalo = new Ellipse { Width = 11, Height = 11, Fill = Brushes.Transparent, IsVisible = false };
            var loHalo = new Ellipse { Width = 11, Height = 11, Fill = Brushes.Transparent, IsVisible = false };
            canvas.Children.Add(hi);
            canvas.Children.Add(lo);
            canvas.Children.Add(hiHalo);
            canvas.Children.Add(loHalo);
            canvas.Children.Add(hiDot);
            canvas.Children.Add(loDot);

            _dayLabel[i] = day;
            _iconLabel[i] = icon;
            _popLabel[i] = pop;
            _hiLabel[i] = hi;
            _loLabel[i] = lo;
            _hiDot[i] = hiDot;
            _loDot[i] = loDot;
            _hiHalo[i] = hiHalo;
            _loHalo[i] = loHalo;
        }
    }

    private void OnTabTodayClick(object? sender, RoutedEventArgs e)
    {
        if (!HoverBarVisible) return;   // 平时整组是淡出的，别让看不见的按钮吃到点击
        TodayView = true;
    }

    private void OnTabWeekClick(object? sender, RoutedEventArgs e)
    {
        if (!HoverBarVisible) return;
        TodayView = false;
    }

    /// <summary>桌面嵌入宿主按按钮几何位置直接切换视图，绕过可能退化成整卡的 Click 来源。</summary>
    public void SelectView(bool today) => TodayView = today;

    /// <summary>
    /// 右上角的设置（齿轮）：只把「想换城市」抛给宿主，不自己决定开哪一种城市窗。
    /// 首页数据看板开内嵌的城市弹窗，桌面卡开独立小窗（都不必叫起主界面）。
    /// </summary>
    public event EventHandler? ChangeCityRequested;

    private void OnCityButtonClick(object? sender, RoutedEventArgs e)
    {
        if (!HoverBarVisible) return;
        ChangeCityRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 顶行右侧那一组当前是否可见：看不见时按钮一律不吃点击。
    /// 门槛取 0.01 而不是「淡入过半」——鼠标压上去就点、赶在 0.16s 过渡跑完之前点，
    /// 过半判定会把这一下吃掉，表现成「点了没反应」。
    /// </summary>
    private bool HoverBarVisible => HoverBar?.Opacity > 0.01;

    private void ApplyView()
    {
        ApplyViewVisibility();
        SetTabVisual(TabToday, TxtTabToday, TodayView);
        SetTabVisual(TabWeek, TxtTabWeek, !TodayView);
        if (TodayView) DrawTodayChart(); else DrawWeekChart();
    }

    /// <summary>「今天 / 一周」谁露脸；卡片小到右侧放不下时两块都不露（见 <see cref="ApplyDensity"/>）。</summary>
    private void ApplyViewVisibility()
    {
        bool fits = _density < 3;
        if (ListGrid is not null) ListGrid.IsVisible = !TodayView && fits;
        if (TodayPanel is not null) TodayPanel.IsVisible = TodayView && fits;
    }

    private void SetTabVisual(Button tab, TextBlock text, bool active)
    {
        tab.Background = active ? _switchFill : Brushes.Transparent;
        text.Foreground = active ? _textMain : _textThird;
    }

    private void BuildTodayChart()
    {
        if (HourCanvas is null) return;

        _hourArea = new Path { IsVisible = false };
        HourCanvas.Children.Add(_hourArea);

        _hourCurve = MakeCurve(Brushes.Transparent);
        HourCanvas.Children.Add(_hourCurve);

        _hourNowLine = new Line
        {
            StrokeThickness = 1,
            StrokeDashArray = new AvaloniaList<double> { 2, 3 },
            IsVisible = false,
        };
        HourCanvas.Children.Add(_hourNowLine);

        _hourNowDot = new Ellipse
        {
            Width = 6,
            Height = 6,
            IsVisible = false,
        };
        HourCanvas.Children.Add(_hourNowDot);

        _hourNowLabel = new TextBlock
        {
            Width = 34,
            FontSize = 9.5,
            FontWeight = FontWeight.Medium,
            TextAlignment = TextAlignment.Center,
            IsVisible = false,
        };
        HourCanvas.Children.Add(_hourNowLabel);

        for (int k = 0; k < HourAxisHours.Length; k++)
        {
            int h = HourAxisHours[k];
            var tb = new TextBlock
            {
                Text = $"{h}时",
                FontSize = 9,
            };
            tb.Classes.Add("HourAxis");
            Canvas.SetTop(tb, _hourChartHeight - 13);
            HourCanvas.Children.Add(tb);
            _hourAxis[k] = tb;
        }

        HourCanvas.SizeChanged += (_, _) => DrawTodayChart();
    }

    private double WeekChartWidth
        => _weekCanvas is { } c && c.Bounds.Width > 1 ? c.Bounds.Width : 7 * DefaultColWidth;

    private double HourChartWidth
        => HourCanvas is { } c && c.Bounds.Width > 1 ? c.Bounds.Width : 266;

    private static double HourPlotWidthOf(double chartWidth)
        => Math.Max(1, chartWidth - HourPlotLeft - HourPlotRightPad);

    private void ApplyTexts()
    {
        SetText(TxtCity, CityName);
        SetText(TxtUpdated, UpdatedText);
    }

    /// <summary>绑定数据变了：重铺整张卡（文本 + 一周曲线 + 今天细节）。</summary>
    private void ApplyForecast()
    {
        ApplyTexts();
        var f = Forecast;
        if (f is null)
        {
            ApplyPlaceholder();
            return;
        }

        SetText(TxtTemp, $"{Math.Round(f.CurrentTemp)}°");
        SetText(TxtIcon, WeatherData.Icon(f.CurrentCode));
        SetText(TxtDesc, WeatherData.Describe(f.CurrentCode));

        var day0 = f.Days.Count > 0 ? f.Days[0] : null;
        SetText(TxtHiLo, day0 is null ? "" : $"↑{FormatTemp(day0.Tmax)}  ↓{FormatTemp(day0.Tmin)}");
        bool showPop = day0 is { Pop: > 0 };
        _hasPop = showPop;
        TxtPop.IsVisible = showPop && _density < 4;
        if (showPop) SetText(TxtPop, $"降水概率 {day0!.Pop}%");

        for (int i = 0; i < 7 && i < f.Days.Count; i++)
        {
            var d = f.Days[i];
            SetRow(_dayLabel[i], i == 0 ? "今天" : WeekdayOf(d.Date));
            if (_dayLabel[i] is { } dl) dl.Foreground = i == 0 ? _textMain : _textSub;
            SetRow(_iconLabel[i], WeatherData.Icon(d.Code));
            SetRow(_popLabel[i], d.Pop > 0 ? $"{d.Pop}%" : "");
        }
        for (int i = f.Days.Count; i < 7; i++)
        {
            SetRow(_dayLabel[i], "");
            SetRow(_iconLabel[i], "");
            SetRow(_popLabel[i], "");
        }

        ApplyChart(f.Days);
        ApplyToday(f);
    }

    private void ApplyToday(WeatherData.Forecast f)
    {
        ApplyTodayChart(f.Hours, f.CurrentHour);

        var d = f.Today;
        if (d is null) { ResetTodayMetrics(); return; }

        SetText(TxtFeels, Fmt(d.FeelsLike, "°"));
        SetText(TxtHumidity, Fmt(d.Humidity, "%"));
        // 风向并进读数本身（「西南 11 km/h」），指标名只留一个「风」：
        // 指标名那一列是 Auto 宽，带上「· 西南」会把后面的读数挤到卡边外
        var speed = Fmt(d.WindKmh, " km/h");
        var dir = WeatherData.WindDirText(d.WindDeg);
        SetText(TxtWind, speed == "--" || dir.Length == 0 ? speed : $"{dir} {speed}");
        SetText(TxtWindLabel, "风");
        SetText(TxtUv, Fmt(d.Uv, "", "0.#"));
        SetText(TxtPrecip, Fmt(d.PrecipMm, " mm", "0.#"));
        SetText(TxtCloud, Fmt(d.Cloud, "%"));
        SetText(TxtSunrise, d.Sunrise.Length > 0 ? d.Sunrise : "--");
        SetText(TxtSunset, d.Sunset.Length > 0 ? d.Sunset : "--");
    }

    private void ResetTodayMetrics()
    {
        SetText(TxtFeels, "--");
        SetText(TxtHumidity, "--");
        SetText(TxtWind, "--");
        SetText(TxtWindLabel, "风");
        SetText(TxtUv, "--");
        SetText(TxtPrecip, "--");
        SetText(TxtCloud, "--");
        SetText(TxtSunrise, "--");
        SetText(TxtSunset, "--");
    }

    private void ApplyTodayChart(IReadOnlyList<WeatherData.HourPoint> hours, int nowHour)
    {
        _lastHours = hours;
        _lastNowHour = nowHour;
        DrawTodayChart();
    }

    private void DrawTodayChart()
    {
        var hours = _lastHours;
        if (hours is null) { HideTodayChart(); return; }

        int n = Math.Min(24, hours.Count);
        if (n < 2) { HideTodayChart(); return; }

        double hourW = HourChartWidth;
        double plotW = HourPlotWidthOf(hourW);

        // 曲线高度跟着版面走：桌面卡拉大拉小、看板上指标收起展开都会变，
        // 顶部留一档给「逐时」小字，底部留一档给刻度字；两列指标那一档这两行都收了，不加留白。
        double chartH = HourCanvas is { } hc && hc.Bounds.Height > 1 ? hc.Bounds.Height : _hourChartHeight;
        bool tight = _density == 1;
        double plotTop = tight ? 4 : Compact ? 14 : 16;
        double plotBottom = Math.Max(plotTop + 10, chartH - (tight ? 4 : Compact ? 13 : 16));

        double min = double.MaxValue, max = double.MinValue;
        for (int i = 0; i < n; i++)
        {
            min = Math.Min(min, hours[i].Temp);
            max = Math.Max(max, hours[i].Temp);
        }
        double range = max - min;
        if (range < 1) range = 1;

        var pts = new List<Point>(n);
        for (int i = 0; i < n; i++)
        {
            double x = HourPlotLeft + (double)i / (n - 1) * plotW;
            double y = plotBottom - Norm(hours[i].Temp, min, range) * (plotBottom - plotTop);
            pts.Add(new Point(x, y));
        }

        if (_hourArea is not null)
        {
            _hourArea.Data = BuildAreaGeometry(pts, plotBottom);
            _hourArea.IsVisible = true;
        }
        if (_hourCurve is not null)
        {
            _hourCurve.Data = BuildSmoothGeometry(pts);
            _hourCurve.IsVisible = true;
        }

        for (int k = 0; k < _hourAxis.Length; k++)
        {
            if (_hourAxis[k] is not { } tb) continue;
            int h = HourAxisHours[k];
            Canvas.SetLeft(tb, HourPlotLeft + h / 24.0 * plotW - (h == 0 ? 0 : 9));
            Canvas.SetTop(tb, chartH - 13);
        }

        int idx = -1;
        for (int i = 0; i < n; i++)
        {
            if (hours[i].Hour == _lastNowHour) { idx = i; break; }
        }
        if (idx < 0 || _hourNowLine is null || _hourNowDot is null || _hourNowLabel is null)
        {
            if (_hourNowLine is not null) _hourNowLine.IsVisible = false;
            if (_hourNowDot is not null) _hourNowDot.IsVisible = false;
            if (_hourNowLabel is not null) _hourNowLabel.IsVisible = false;
            return;
        }

        var p = pts[idx];
        _hourNowLine.StartPoint = new Point(p.X, plotTop - 6);
        _hourNowLine.EndPoint = new Point(p.X, plotBottom);
        _hourNowLine.IsVisible = true;

        Canvas.SetLeft(_hourNowDot, p.X - 3);
        Canvas.SetTop(_hourNowDot, p.Y - 3);
        _hourNowDot.IsVisible = true;

        _hourNowLabel.Text = FormatTemp(hours[idx].Temp);
        Canvas.SetLeft(_hourNowLabel, Math.Clamp(p.X - 17, 0, hourW - 34));
        Canvas.SetTop(_hourNowLabel, p.Y - 17 >= 10 ? p.Y - 17 : p.Y + 6);
        _hourNowLabel.IsVisible = true;
    }

    private void HideTodayChart()
    {
        _lastHours = null;
        if (_hourArea is not null) { _hourArea.Data = null; _hourArea.IsVisible = false; }
        if (_hourCurve is not null) { _hourCurve.Data = null; _hourCurve.IsVisible = false; }
        if (_hourNowLine is not null) _hourNowLine.IsVisible = false;
        if (_hourNowDot is not null) _hourNowDot.IsVisible = false;
        if (_hourNowLabel is not null) _hourNowLabel.IsVisible = false;
    }

    private Geometry? BuildAreaGeometry(IReadOnlyList<Point> pts, double baseY)
    {
        if (pts.Count < 2) return null;
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            var last = pts[pts.Count - 1];
            ctx.BeginFigure(new Point(pts[0].X, baseY), true);
            ctx.LineTo(pts[0]);
            AppendSmooth(ctx, pts);
            ctx.LineTo(new Point(last.X, baseY));
            ctx.EndFigure(true);
        }
        return geo;
    }

    private static string Fmt(double v, string suffix = "", string format = "0")
        => double.IsNaN(v) || double.IsInfinity(v)
            ? "--"
            : v.ToString(format, CultureInfo.InvariantCulture) + suffix;

    private static LinearGradientBrush HGrad(Color left, Color right) => new()
    {
        StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
        GradientStops = { new GradientStop(left, 0), new GradientStop(right, 1) },
    };

    private static Path MakeCurve(IBrush stroke) => new()
    {
        Stroke = stroke,
        StrokeThickness = 2,
        StrokeLineCap = PenLineCap.Round,
        StrokeJoin = PenLineJoin.Round,
        IsVisible = false,
    };

    private void ApplyChart(IReadOnlyList<WeatherData.DayForecast> days)
    {
        _lastDays = days;
        DrawWeekChart();
    }

    private void DrawWeekChart()
    {
        var days = _lastDays;
        int n = days is null ? 0 : Math.Min(7, days.Count);
        if (n == 0) { HideChart(); return; }

        double cellW = WeekChartWidth / 7.0;

        // 曲线高度跟着版面走：大卡拉高拉矮时三条温度带按原比例摊开（上留白 16、下留白 18，
        // 高 / 中缝 / 低 30:14:26），看板紧凑版仍是固定那组数。
        double chartH = _weekCanvas is { } wc && wc.Bounds.Height > 1 ? wc.Bounds.Height : _weekChartHeight;
        double hiTop, hiBottom, loTop, loBottom;
        if (Compact)
        {
            hiTop = _hiTop;
            hiBottom = _hiBottom;
            loTop = _loTop;
            loBottom = _loBottom;
        }
        else
        {
            double avail = Math.Max(14, chartH - 34);
            hiTop = 16;
            hiBottom = hiTop + avail * 30 / 70;
            loTop = hiBottom + avail * 14 / 70;
            loBottom = loTop + avail * 26 / 70;
        }

        double gmin = double.MaxValue, gmax = double.MinValue;
        for (int i = 0; i < n; i++)
        {
            gmin = Math.Min(gmin, days![i].Tmin);
            gmax = Math.Max(gmax, days![i].Tmax);
        }
        double range = gmax - gmin;
        if (range < 0.5) range = 0.5;

        var hiPts = new List<Point>(n);
        var loPts = new List<Point>(n);
        for (int i = 0; i < n; i++)
        {
            var d = days![i];
            double x = cellW / 2 + i * cellW;
            double hiY = hiTop + (1 - Norm(d.Tmax, gmin, range)) * (hiBottom - hiTop);
            double loY = loTop + (1 - Norm(d.Tmin, gmin, range)) * (loBottom - loTop);
            hiPts.Add(new Point(x, hiY));
            loPts.Add(new Point(x, loY));

            SetChartLabel(_hiLabel[i], FormatTemp(d.Tmax), x, hiY - 14, cellW);
            SetChartLabel(_loLabel[i], FormatTemp(d.Tmin), x, loY + 2, cellW);
            SetDot(_hiDot[i], x, hiY);
            SetDot(_loDot[i], x, loY);
            SetHalo(_hiHalo[i], x, hiY);
            SetHalo(_loHalo[i], x, loY);
        }
        for (int i = n; i < 7; i++) ClearChartCell(i);

        bool showCurves = n >= 2;
        if (_hiCurve is not null)
        {
            _hiCurve.IsVisible = showCurves;
            _hiCurve.Data = showCurves ? BuildSmoothGeometry(hiPts) : null;
        }
        if (_loCurve is not null)
        {
            _loCurve.IsVisible = showCurves;
            _loCurve.Data = showCurves ? BuildSmoothGeometry(loPts) : null;
        }
        if (_band is not null)
        {
            _band.IsVisible = showCurves;
            _band.Data = showCurves ? BuildBandGeometry(hiPts, loPts) : null;
        }
    }

    private void HideChart()
    {
        _lastDays = null;
        if (_hiCurve is not null) { _hiCurve.IsVisible = false; _hiCurve.Data = null; }
        if (_loCurve is not null) { _loCurve.IsVisible = false; _loCurve.Data = null; }
        if (_band is not null) { _band.IsVisible = false; _band.Data = null; }
        for (int i = 0; i < 7; i++) ClearChartCell(i);
    }

    private void ClearChartCell(int i)
    {
        if (_hiLabel[i] is { } hi) { hi.Text = ""; hi.IsVisible = false; }
        if (_loLabel[i] is { } lo) { lo.Text = ""; lo.IsVisible = false; }
        if (_hiDot[i] is { } hd) hd.IsVisible = false;
        if (_loDot[i] is { } ld) ld.IsVisible = false;
        if (_hiHalo[i] is { } hh) hh.IsVisible = false;
        if (_loHalo[i] is { } hl) hl.IsVisible = false;
    }

    private static double Norm(double v, double min, double range)
        => Math.Clamp((v - min) / range, 0, 1);

    private static void SetChartLabel(TextBlock? tb, string text, double centerX, double top, double cellW)
    {
        if (tb is null) return;
        if (tb.Text != text) tb.Text = text;
        tb.IsVisible = text.Length > 0;
        if (Math.Abs(tb.Width - cellW) > 0.5 || double.IsNaN(tb.Width)) tb.Width = cellW;
        Canvas.SetLeft(tb, centerX - cellW / 2);
        Canvas.SetTop(tb, top);
    }

    private static void SetDot(Ellipse? dot, double x, double y)
    {
        if (dot is null) return;
        dot.IsVisible = true;
        Canvas.SetLeft(dot, x - 2.5);
        Canvas.SetTop(dot, y - 2.5);
    }

    private static void SetHalo(Ellipse? halo, double x, double y)
    {
        if (halo is null) return;
        halo.IsVisible = true;
        Canvas.SetLeft(halo, x - 5.5);
        Canvas.SetTop(halo, y - 5.5);
    }

    private static Geometry? BuildSmoothGeometry(IReadOnlyList<Point> pts)
    {
        if (pts.Count < 2) return null;
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(pts[0], false);
            AppendSmooth(ctx, pts);
            ctx.EndFigure(false);
        }
        return geo;
    }

    private static Geometry? BuildBandGeometry(IReadOnlyList<Point> hiPts, IReadOnlyList<Point> loPts)
    {
        if (hiPts.Count < 2) return null;
        var revLo = new List<Point>(loPts.Count);
        for (int i = loPts.Count - 1; i >= 0; i--) revLo.Add(loPts[i]);

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(hiPts[0], true);
            AppendSmooth(ctx, hiPts);
            ctx.LineTo(revLo[0]);
            AppendSmooth(ctx, revLo);
            ctx.EndFigure(true);
        }
        return geo;
    }

    private static void AppendSmooth(StreamGeometryContext ctx, IReadOnlyList<Point> pts)
    {
        for (int i = 0; i + 1 < pts.Count; i++)
        {
            var p0 = i > 0 ? pts[i - 1] : pts[i];
            var p1 = pts[i];
            var p2 = pts[i + 1];
            var p3 = i + 2 < pts.Count ? pts[i + 2] : p2;
            var c1 = new Point(p1.X + (p2.X - p0.X) / 6, p1.Y + (p2.Y - p0.Y) / 6);
            var c2 = new Point(p2.X - (p3.X - p1.X) / 6, p2.Y - (p3.Y - p1.Y) / 6);
            ctx.CubicBezierTo(c1, c2, p2);
        }
    }

    private void ApplyPlaceholder()
    {
        ApplyTexts();
        SetText(TxtTemp, "--°");
        SetText(TxtIcon, "");
        SetText(TxtDesc, "暂无数据");
        SetText(TxtHiLo, "");
        _hasPop = false;
        TxtPop.IsVisible = false;
        for (int i = 0; i < 7; i++)
        {
            SetRow(_dayLabel[i], "");
            SetRow(_iconLabel[i], "");
            SetRow(_popLabel[i], "");
        }
        HideChart();
        ResetTodayMetrics();
        HideTodayChart();
    }

    private static string FormatTemp(double t) => $"{Math.Round(t)}°";

    private static string WeekdayOf(string date)
    {
        if (DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var dt))
            return "周" + "日一二三四五六"[(int)dt.DayOfWeek];
        return date;
    }

    private static void SetText(TextBlock tb, string text)
    {
        if (tb.Text != text) tb.Text = text;
    }

    private static void SetRow(TextBlock? tb, string text)
    {
        if (tb is not null && tb.Text != text) tb.Text = text;
    }
}
