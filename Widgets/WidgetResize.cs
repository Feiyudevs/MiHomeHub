// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Media;
using MiHomeHub.Services;
using MiHomeHub.Services.MacOS;
using Path = Avalonia.Controls.Shapes.Path;
using MiHomeHub.Services.Windows;
using MiHomeHub.Views;

namespace MiHomeHub.Widgets;

/// <summary>
/// 桌面组件四周的八个缩放热区。命名与窗口边框的八向缩放一致：
/// 四条边各一个、四个角各一个；角压在边上（和系统窗口一样，角优先）。
/// </summary>
internal enum WidgetResizeZone
{
    None = 0,

    Left,
    Right,
    Top,
    Bottom,

    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight,
}

/// <summary>热区方向的判定（枚举本体不能带成员，放成扩展方法）。</summary>
internal static class WidgetResizeZoneExtensions
{
    /// <summary>这次拖拽改不改宽度（左右两条边与四个角都改）。</summary>
    public static bool ChangesWidth(this WidgetResizeZone zone)
        => zone is WidgetResizeZone.Left or WidgetResizeZone.Right or WidgetResizeZone.TopLeft
            or WidgetResizeZone.TopRight or WidgetResizeZone.BottomLeft or WidgetResizeZone.BottomRight;

    /// <summary>这次拖拽改不改高度（上下两条边与四个角都改）。</summary>
    public static bool ChangesHeight(this WidgetResizeZone zone)
        => zone is WidgetResizeZone.Top or WidgetResizeZone.Bottom or WidgetResizeZone.TopLeft
            or WidgetResizeZone.TopRight or WidgetResizeZone.BottomLeft or WidgetResizeZone.BottomRight;

    /// <summary>右缘钉住：拖左缘 / 左上角 / 左下角时，窗口的 X 跟着手走。</summary>
    public static bool KeepsRightEdge(this WidgetResizeZone zone)
        => zone is WidgetResizeZone.Left or WidgetResizeZone.TopLeft or WidgetResizeZone.BottomLeft;

    /// <summary>下缘钉住：拖上缘 / 左上角 / 右上角时，窗口的 Y 跟着手走。</summary>
    public static bool KeepsBottomEdge(this WidgetResizeZone zone)
        => zone is WidgetResizeZone.Top or WidgetResizeZone.TopLeft or WidgetResizeZone.TopRight;

    /// <summary>是不是四个角（角上给斜向光标，边上给单向光标）。</summary>
    public static bool IsCorner(this WidgetResizeZone zone)
        => zone is WidgetResizeZone.TopLeft or WidgetResizeZone.TopRight
            or WidgetResizeZone.BottomLeft or WidgetResizeZone.BottomRight;
}

/// <summary>
/// 桌面组件「四周拖拽改尺寸」的唯一实现。
///
/// 约定：
/// ① 热区 = 贴着窗口外沿的一圈：四条边各 <see cref="EdgeBandDip"/>、四个角各
///    <see cref="CornerDip"/>×<see cref="CornerDip"/>，与肉眼看到的窗口边框完全重合 ——
///    macOS 与 Windows 的系统窗口都是这个布局，用户把指针放到边上就知道能拉；
/// ② 光标由热区条自己带（<see cref="Cursor"/>），按下与移动仍由窗口的 tunnel 处理器统一分发，
///    命中判定走 <see cref="HitZone"/> 的几何计算 —— 组件内部怎么排都不能把边吞掉；
/// ③ 缩放全程只改 <see cref="Window.Width"/>/<c>Height</c>（拖左缘 / 上缘时连同
///    <see cref="Window.Position"/> 一起挪，视觉上就是对面那条边钉住）；
/// ④ 尺寸存实例 options 的 <c>w</c>/<c>h</c>（DIP），随 widgets.json 一起落盘，
///    绝不写类型默认值（否则缩放一个实例会改掉整个类型的默认尺寸）。
/// </summary>
internal static class WidgetResize
{
    /// <summary>实例 options 里的宽度键（DIP，整数字符串）。</summary>
    public const string KeyWidth = "w";

    /// <summary>实例 options 里的高度键（DIP，整数字符串）。</summary>
    public const string KeyHeight = "h";

    /// <summary>
    /// 「智能布局补宽」标记（<c>wf=1</c>）：宽度是列内左右对齐算出来的，比格点宽出不超过一个呼吸位
    /// （见 <c>WidgetSmartLayout</c> 的 ②″）。读档时不能再被 <see cref="WidgetGrid.Fit"/> 拉回格点，
    /// 否则上面宽卡的宽度一重启就缩回去，又和下面并排的两张窄卡错开。
    /// 用户手动拖任意一条边缩放、或「重置组件大小」都会清掉这个标记（拖出来的尺寸本来就在格点上）。
    /// </summary>
    public const string KeyFillWidth = "wf";

    /// <summary>
    /// 四条边的热区宽度（DIP）。取 6 与系统窗口自带的缩放边同一档：
    /// 再宽就会把卡面贴边的按钮盖住，再窄就得瞄准着找。
    /// </summary>
    public const double EdgeBandDip = 6;

    /// <summary>四个角的热区边长（DIP）：比边厚一截，转角处好抓。</summary>
    public const double CornerDip = 16;

    // ───────────────── UiScale 空间转换 ─────────────────
    // 语义约定：options（widgets.json）里永远是**设计空间**的 DIP 值；
    // 窗口 Width/Height 永远是**实际空间**（设计 × UiScale.Factor）。
    // 这两个换算是仅有的两跳，别在别处再乘除。

    /// <summary>设计值 → 窗口实际值（乘全局 UI 缩放因子）。</summary>
    public static Size ToActual(Size design)
        => new(design.Width * UiScale.Factor, design.Height * UiScale.Factor);

    /// <summary>窗口实际值 → 设计值（除全局 UI 缩放因子，落盘/比较设计值前用）。</summary>
    public static Size ToDesign(Size actual)
        => UiScale.Factor > 0
            ? new Size(actual.Width / UiScale.Factor, actual.Height / UiScale.Factor)
            : actual;

    /// <summary>该实例的尺寸是否被四周的手柄改过（右键菜单「重置组件大小」只在此时出现）。</summary>
    /// <remarks>
    /// 只被智能布局补过宽（<c>wf=1</c>、且没改高度）不算「用户改过尺寸」：那是布局为了列内边缘对齐
    /// 自己算出来的，菜单里不该冒出一个「重置组件大小」让用户去手动收拾。
    /// </remarks>
    public static bool HasCustomSize(IReadOnlyDictionary<string, string>? options)
    {
        if (options == null) return false;
        if (options.ContainsKey(KeyHeight)) return true;
        bool fill = options.TryGetValue(KeyFillWidth, out var f) && f == "1";
        return options.ContainsKey(KeyWidth) && !fill;
    }

    /// <summary>
    /// 把窗口尺寸恢复成组件设计尺寸，并摘掉实例里的 <c>w</c>/<c>h</c>（落盘由 WidgetManager 统一做）。
    /// 只动几何；玻璃对账 / 抬到卡片之上由调用方按自己的流程收尾。
    /// </summary>
    public static void ResetSize(Window win, Size design, IDictionary<string, string> options)
    {
        options.Remove(KeyWidth);
        options.Remove(KeyHeight);
        options.Remove(KeyFillWidth);

        var actual = ToActual(design);
        if (win.Width > 1 && Math.Abs(win.Width - actual.Width) > 0.5) win.Width = actual.Width;
        if (win.Height > 1 && Math.Abs(win.Height - actual.Height) > 0.5) win.Height = actual.Height;

        AppLog.Info("widget",
            $"[WidgetResize] 重置尺寸 → {design.Width:0}×{design.Height:0} (×{UiScale.Factor:0.00})");
    }

    /// <summary>
    /// 读实例尺寸：没存过 / 存坏了都回落到组件自己的设计尺寸。
    /// 返回值是**实际空间**（设计 × 因子），直接可赋给窗口 Width/Height。
    /// </summary>
    public static Size ReadSize(IReadOnlyDictionary<string, string>? options, Size design,
        Size? minCells = null)
    {
        if (options is null || design.Width < 1 || design.Height < 1) return ToActual(design);
        var want = new Size(
            Parse(options, KeyWidth, design.Width),
            Parse(options, KeyHeight, design.Height));
        return ToActual(ClampDesign(want, design, minCells));
    }

    /// <summary>
    /// 把任意尺寸夹进该组件允许的范围（设计尺寸 ×[0.5, 3]，<paramref name="minCells"/> 可单独放宽下限）。
    /// 宽高各自连续变化，**不吸附格点、不归一成 1:1 / 2:1 / 1:2** —— 桌面组件拖拽起来是无极的。
    /// ⚠️ <paramref name="want"/> 与 <paramref name="design"/> 必须同处**实际空间**（窗口 DIP）。
    /// </summary>
    public static Size Clamp(Size want, Size design, Size? minCells = null)
        => ToActual(ClampDesign(ToDesign(want), ToDesign(design), minCells));

    /// <summary>设计空间的连续钳制（读档回放 / 落盘前用）。</summary>
    internal static Size ClampDesign(Size want, Size design, Size? minCells = null)
    {
        if (design.Width < 1 || design.Height < 1) return want;

        var minW = minCells is { Width: > 0 } c1 ? c1.Width * WidgetGrid.Unit : design.Width * WidgetGrid.MinScale;
        var minH = minCells is { Height: > 0 } c2 ? c2.Height * WidgetGrid.Unit : design.Height * WidgetGrid.MinScale;
        minW = Math.Min(minW, design.Width);
        minH = Math.Min(minH, design.Height);

        var maxW = design.Width * WidgetGrid.MaxScale;
        var maxH = design.Height * WidgetGrid.MaxScale;

        var w = double.IsFinite(want.Width) && want.Width > 0
            ? Math.Clamp(want.Width, minW, maxW)
            : design.Width;
        var h = double.IsFinite(want.Height) && want.Height > 0
            ? Math.Clamp(want.Height, minH, maxH)
            : design.Height;
        return new Size(w, h);
    }

    private static double Parse(IReadOnlyDictionary<string, string> options, string key, double fallback)
    {
        if (options.TryGetValue(key, out var raw)
            && double.TryParse(raw, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v)
            && v > 0)
            return v;
        return fallback;
    }

    /// <summary>
    /// 点落在哪个缩放热区（<paramref name="p"/> 是相对窗口的 DIP 坐标）。
    /// 四角优先于四边，和系统窗口边框的优先级一致。
    /// </summary>
    public static WidgetResizeZone HitZone(Window win, Point p)
    {
        double w = win.Bounds.Width, h = win.Bounds.Height;
        if (w <= 1 || h <= 1) return WidgetResizeZone.None;
        if (p.X < 0 || p.Y < 0 || p.X > w || p.Y > h) return WidgetResizeZone.None;

        bool nearLeft = p.X <= CornerDip;
        bool nearRight = p.X >= w - CornerDip;
        bool nearTop = p.Y <= CornerDip;
        bool nearBottom = p.Y >= h - CornerDip;

        if (nearLeft || nearRight)
        {
            if (nearTop) return nearLeft ? WidgetResizeZone.TopLeft : WidgetResizeZone.TopRight;
            if (nearBottom) return nearLeft ? WidgetResizeZone.BottomLeft : WidgetResizeZone.BottomRight;
        }

        if (p.X <= EdgeBandDip) return WidgetResizeZone.Left;
        if (p.X >= w - EdgeBandDip) return WidgetResizeZone.Right;
        if (p.Y <= EdgeBandDip) return WidgetResizeZone.Top;
        if (p.Y >= h - EdgeBandDip) return WidgetResizeZone.Bottom;
        return WidgetResizeZone.None;
    }

    /// <summary>热区对应的系统光标：边是单向双箭头，角是斜向双箭头。</summary>
    public static StandardCursorType CursorOf(WidgetResizeZone zone) => zone switch
    {
        WidgetResizeZone.Left or WidgetResizeZone.Right => StandardCursorType.SizeWestEast,
        WidgetResizeZone.Top or WidgetResizeZone.Bottom => StandardCursorType.SizeNorthSouth,
        WidgetResizeZone.TopLeft => StandardCursorType.TopLeftCorner,
        WidgetResizeZone.TopRight => StandardCursorType.TopRightCorner,
        WidgetResizeZone.BottomLeft => StandardCursorType.BottomLeftCorner,
        WidgetResizeZone.BottomRight => StandardCursorType.BottomRightCorner,
        _ => StandardCursorType.Arrow,
    };

    /// <summary>
    /// 把卡片包进「卡片 + 八条热区 + 四角记号」的面板，作为窗口新的 <c>Content</c>。
    ///
    /// 为什么热区是**独立控件**而不是几何判定：
    /// ① 光标形状由 Avalonia 按「指针下面的控件」自动切换，热区条自带 Cursor，边角光标就跟着走了，
    ///    不用在每个 PointerMoved 里手算一遍；
    /// ② 卡片 Border 的圆角会吃掉最外侧一小块命中（点下去收不到事件），热区条挂在卡片外面、
    ///    是窗口内容树的兄弟节点，圆角外的那一小块也能抓到 —— 这正是「贴角上看不见、拖不动」的由来。
    /// 按下仍由窗口的 tunnel 处理器统一分发（先让下拉 / 按钮拿到，再判热区）。
    /// </summary>
    public static WidgetResizeOverlay AttachOverlay(Window win, Border card)
    {
        if (win.Content is Panel { Tag: WidgetResizeOverlay existing })
            return existing;

        // 先摘父级再挂：card 还挂在窗口上时直接塞进 Panel 会抛 "The Control already has a parent."
        win.Content = null;
        var overlay = new WidgetResizeOverlay(card);
        win.Content = overlay.Host;
        return overlay;
    }
}

/// <summary>
/// 窗口四周的八条热区 + 四个角的记号。
/// 热区条本身透明、不带事件处理器：按下 / 拖动由窗口的 tunnel 处理器统一分发，
/// 这里只负责「光标形状」和「指针压到哪条边就把它淡淡点亮」的视觉反馈。
/// </summary>
internal sealed class WidgetResizeOverlay
{
    /// <summary>角记号常态浓度：指针在卡片上时露出来，告诉用户这里有四个角可以拉。</summary>
    private static readonly IBrush MarkIdleBrush = new SolidColorBrush(Colors.White, 0.32);

    /// <summary>角记号加亮浓度：指针压进这个角 = 「这里可以拖」。</summary>
    private static readonly IBrush MarkHotBrush = new SolidColorBrush(Colors.White, 0.92);


    /// <summary>窗口新的内容根：卡片 + 八条热区（四角在最后，所以角上的命中归角）。</summary>
    public Panel Host { get; }

    /// <summary>八条热区，锁定位置时统一停用（不接光标、不再点亮）。</summary>
    private readonly List<Border> _strips = new();

    internal WidgetResizeOverlay(Border card)
    {
        Host = new Panel
        {
            // 透明底才会参与命中：窗口矩形内、圆角外的四个小三角也归窗口，不然那几像素会漏给桌面
            Background = Brushes.Transparent,
            Children = { card },
        };

        foreach (var zone in new[]
                 {
                     WidgetResizeZone.Left, WidgetResizeZone.Right,
                     WidgetResizeZone.Top, WidgetResizeZone.Bottom,
                 })
        {
            var strip = CreateStrip(zone);
            _strips.Add(strip);
            Host.Children.Add(strip);
        }

        foreach (var zone in new[]
                 {
                     WidgetResizeZone.TopLeft, WidgetResizeZone.TopRight,
                     WidgetResizeZone.BottomLeft, WidgetResizeZone.BottomRight,
                 })
        {
            var strip = CreateStrip(zone);
            strip.Child = CreateMark(zone);
            _strips.Add(strip);
            Host.Children.Add(strip);
        }
    }

    /// <summary>
    /// 锁定位置时把这圈热区停掉：光标不再变成双箭头，角记号也不再露；
    /// 卡片本身的命中不受影响（拖动由窗口的按下处理器另判，这里只收掉「边能拉」的暗示）。
    /// </summary>
    public void SetEnabled(bool enabled)
    {
        foreach (var strip in _strips)
        {
            strip.IsHitTestVisible = enabled;
            if (enabled) continue;

            if (strip.Child is Path corner)
            {
                corner.Opacity = 0;
                corner.Stroke = MarkIdleBrush;
            }
        }
    }

    private static Border CreateStrip(WidgetResizeZone zone)
    {
        var strip = new Border
        {
            Background = Brushes.Transparent,
            // macOS 上 Avalonia 没有斜向缩放光标，会回退成十字（加号）：那边清掉属主光标，
            // 由 PointerEntered / PointerExited 直接调 NSCursor（见 MacOsResizeCursor）。
            Cursor = OperatingSystem.IsMacOS() ? null : new Cursor(WidgetResize.CursorOf(zone)),
            Tag = zone,
            // 热区条只做光标：按下事件由窗口的 tunnel 处理器接（先让下拉 / 按钮拿到）
            IsHitTestVisible = true,
        };

        switch (zone)
        {
            case WidgetResizeZone.Left:
                strip.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
                strip.Width = WidgetResize.EdgeBandDip;
                break;
            case WidgetResizeZone.Right:
                strip.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
                strip.Width = WidgetResize.EdgeBandDip;
                break;
            case WidgetResizeZone.Top:
                strip.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top;
                strip.Height = WidgetResize.EdgeBandDip;
                break;
            case WidgetResizeZone.Bottom:
                strip.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom;
                strip.Height = WidgetResize.EdgeBandDip;
                break;
            default:
                strip.Width = WidgetResize.CornerDip;
                strip.Height = WidgetResize.CornerDip;
                strip.HorizontalAlignment = zone is WidgetResizeZone.TopLeft or WidgetResizeZone.BottomLeft
                    ? Avalonia.Layout.HorizontalAlignment.Left
                    : Avalonia.Layout.HorizontalAlignment.Right;
                strip.VerticalAlignment = zone is WidgetResizeZone.TopLeft or WidgetResizeZone.TopRight
                    ? Avalonia.Layout.VerticalAlignment.Top
                    : Avalonia.Layout.VerticalAlignment.Bottom;
                break;
        }

        // 悬停反馈只留光标：四条边不再铺任何高亮带（那条横贯卡片的白条太抢眼）；
        // 角记号只在指针真的压进这个角时才亮，其余三个角始终不显示 —— 四个角同时冒出来太吵。
        // 记号是在 CreateStrip 返回之后才挂上的，这里按热区判断，不能看 Child
        var isCorner = zone is WidgetResizeZone.TopLeft or WidgetResizeZone.TopRight
            or WidgetResizeZone.BottomLeft or WidgetResizeZone.BottomRight;
        strip.PointerEntered += (_, _) =>
        {
            if (isCorner && strip.Child is Path corner)
            {
                corner.Opacity = 1;
                corner.Stroke = MarkHotBrush;
            }

            MacOsResizeCursor.Apply(zone);
        };
        // 移动时再确认一次：Avalonia 的默认光标有可能在进入之后把它盖回去
        strip.PointerMoved += (_, _) => MacOsResizeCursor.Apply(zone);
        strip.PointerExited += (_, _) =>
        {
            if (isCorner && strip.Child is Path corner)
            {
                corner.Opacity = 0;
                corner.Stroke = MarkIdleBrush;
            }

            MacOsResizeCursor.Apply(WidgetResizeZone.None);
        };

        return strip;
    }

    /// <summary>角记号：两条短线拼成的「L」，朝窗口内侧收口（与系统窗口角的选中记号同一画法）。</summary>
    private static Path CreateMark(WidgetResizeZone zone)
    {
        var data = zone switch
        {
            WidgetResizeZone.TopLeft => "M 1,11 L 1,1 L 11,1",
            WidgetResizeZone.TopRight => "M 1,1 L 11,1 L 11,11",
            WidgetResizeZone.BottomLeft => "M 1,1 L 1,11 L 11,11",
            _ => "M 11,1 L 11,11 L 1,11",
        };

        var isLeft = zone is WidgetResizeZone.TopLeft or WidgetResizeZone.BottomLeft;
        var isTop = zone is WidgetResizeZone.TopLeft or WidgetResizeZone.TopRight;

        return new Path
        {
            Data = Geometry.Parse(data),
            Stroke = MarkIdleBrush,
            StrokeThickness = 1.4,
            StrokeLineCap = PenLineCap.Round,
            Width = 12,
            Height = 12,
            Margin = isLeft
                ? (isTop ? new Thickness(4, 4, 0, 0) : new Thickness(4, 0, 0, 4))
                : (isTop ? new Thickness(0, 4, 4, 0) : new Thickness(0, 0, 4, 4)),
            HorizontalAlignment = isLeft
                ? Avalonia.Layout.HorizontalAlignment.Left
                : Avalonia.Layout.HorizontalAlignment.Right,
            VerticalAlignment = isTop
                ? Avalonia.Layout.VerticalAlignment.Top
                : Avalonia.Layout.VerticalAlignment.Bottom,
            // 纯视觉：命中由外层热区条负责，别让记号自己再挡一层
            IsHitTestVisible = false,
            Opacity = 0,
        };
    }
}

/// <summary>
/// 一次八向缩放的会话：按下时记「起始鼠标位置 + 起始尺寸 + 起始窗口位置」，
/// 移动时按光标位移换算 DIP 尺寸，拖左 / 上边时把窗口位置一起挪（对面那条边钉住），
/// 松手时交给调用方落盘。
///
/// ⭐ 尺寸写的是 <see cref="Window.Width"/>/<c>Height</c>（DIP），拖左 / 上边时同步写
/// <see cref="Window.Position"/>；Windows 侧卡片 WndProc 在 <c>WM_WINDOWPOSCHANGING</c> 里
/// 已经把新矩形同帧推给玻璃宿主，所以拖动过程中不会出现「卡片变大、玻璃还停在旧矩形」的错位。
/// </summary>
internal sealed class WidgetResizeSession
{
    private readonly Window _win;
    private readonly WidgetResizeZone _zone;
    private readonly Action _live;
    private readonly PixelPoint _startMouse;
    private readonly PixelPoint _startPos;
    private readonly double _startW;
    private readonly double _startH;
    private readonly double _scale;
    private readonly Size _min;
    private readonly Size _max;

    private double _w;
    private double _h;

    private WidgetResizeSession(Window win, WidgetResizeZone zone, Size min, Size max, Action live)
    {
        _win = win;
        _zone = zone;
        _min = min;
        _max = max;
        _live = live;
        _startMouse = CursorPosition.TryGet(out var cp) ? cp : default;
        _startPos = win.Position;

        // 窗口与拖拽全程在**实际空间**（DIP）
        _startW = win.Width > 1 ? win.Width : min.Width;
        _startH = win.Height > 1 ? win.Height : min.Height;
        _w = _startW;
        _h = _startH;

        // 单位换算：Windows 的光标与窗口位置都是物理像素、尺寸是 DIP，要除以 DPI 缩放；
        // macOS 三者全是「点」，系数为 1（乘除会把速度搞错一倍）。
        double scaling = win.RenderScaling > 0 ? win.RenderScaling : 1.0;
        _scale = OperatingSystem.IsWindows() ? scaling : 1.0;
    }

    /// <summary>开始一次缩放；热区为空或上下限不合法时返回 null（调用方按「拖整卡」处理）。</summary>
    public static WidgetResizeSession? Begin(Window win, WidgetResizeZone zone, Size min, Size max,
        Action live)
    {
        if (zone == WidgetResizeZone.None) return null;
        if (min.Width < 1 || min.Height < 1) return null;
        if (max.Width < min.Width || max.Height < min.Height) return null;
        return new WidgetResizeSession(win, zone, min, max, live);
    }

    /// <summary>当前尺寸（DIP），松手时落盘用。</summary>
    public Size Size => new(_w, _h);

    /// <summary>
    /// 指针移动：按光标位移改窗口尺寸。拖左 / 上边时右缘 / 下缘钉住，
    /// 宽度（高度）的变化量反推新的窗口位置。
    /// </summary>
    public void Apply()
    {
        if (!CursorPosition.TryGet(out var cp)) return;

        double dx = (cp.X - _startMouse.X) / _scale;
        double dy = (cp.Y - _startMouse.Y) / _scale;

        double w = _zone.ChangesWidth()
            ? (_zone.KeepsRightEdge() ? _startW - dx : _startW + dx)
            : _startW;
        double h = _zone.ChangesHeight()
            ? (_zone.KeepsBottomEdge() ? _startH - dy : _startH + dy)
            : _startH;

        w = Math.Clamp(w, _min.Width, _max.Width);
        h = Math.Clamp(h, _min.Height, _max.Height);

        int x = _startPos.X;
        int y = _startPos.Y;
        if (_zone.KeepsRightEdge()) x = _startPos.X + (int)Math.Round((_startW - w) * _scale);
        if (_zone.KeepsBottomEdge()) y = _startPos.Y + (int)Math.Round((_startH - h) * _scale);

        // 对齐辅助线：把跟着手走的那几条边吸附到其它组件的边上（吸附量写回位置与宽高）
        if (_win is IDesktopWindow desktop)
        {
            var rect = new AlignRectPx(x, y, w * _scale, h * _scale);
            var snapped = DesktopAlignGuide.ApplyResize(desktop, rect, EdgesOf(_zone));
            w = Math.Clamp(snapped.W / _scale, _min.Width, _max.Width);
            h = Math.Clamp(snapped.H / _scale, _min.Height, _max.Height);
            x = (int)Math.Round(snapped.X);
            y = (int)Math.Round(snapped.Y);
        }

        bool sizeChanged = Math.Abs(w - _w) > 0.5 || Math.Abs(h - _h) > 0.5;
        var pos = new PixelPoint(x, y);
        bool posChanged = _win.Position != pos;

        _w = w;
        _h = h;

        if (Math.Abs(_win.Width - w) > 0.5) _win.Width = w;
        if (Math.Abs(_win.Height - h) > 0.5) _win.Height = h;
        if (posChanged) _win.Position = pos;

        if (!sizeChanged && !posChanged) return;
        try { _live(); } catch { }
    }

    /// <summary>缩放热区对应的「跟着手走」的边：左边 / 右边 / 上边 / 下边。</summary>
    private static AlignEdges EdgesOf(WidgetResizeZone zone)
    {
        var edges = AlignEdges.None;
        if (zone is WidgetResizeZone.Left or WidgetResizeZone.TopLeft or WidgetResizeZone.BottomLeft)
            edges |= AlignEdges.Left;
        if (zone is WidgetResizeZone.Right or WidgetResizeZone.TopRight or WidgetResizeZone.BottomRight)
            edges |= AlignEdges.Right;
        if (zone is WidgetResizeZone.Top or WidgetResizeZone.TopLeft or WidgetResizeZone.TopRight)
            edges |= AlignEdges.Top;
        if (zone is WidgetResizeZone.Bottom or WidgetResizeZone.BottomLeft or WidgetResizeZone.BottomRight)
            edges |= AlignEdges.Bottom;
        return edges;
    }
}
