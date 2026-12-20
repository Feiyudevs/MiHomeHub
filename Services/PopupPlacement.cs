// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.Services;

/// <summary>
/// 弹窗定位。
///  - <see cref="CenterOnScreen"/>：在「鼠标所在的那块屏」的工作区居中弹出。
///  - <see cref="PlaceAtCursor"/>：在鼠标点击处弹出（右下偏移一点，别被光标压住），并夹进所在屏工作区。
/// 参考 Zonex 的 DesktopContextMenuWindow.ShowAt：Position 是物理像素，Width/Height 是 DIP，
/// 唯一正确的换算是 px = dip × 屏缩放。
/// </summary>
internal static class PopupPlacement
{
    /// <summary>光标与弹窗边缘的间距（DIP），留出光标本身，避免正好压在标题栏上。</summary>
    private const int GapDip = 12;

    /// <summary>距屏幕工作区边缘的最小留白（DIP）。</summary>
    private const int EdgeDip = 8;

    /// <summary>锚定浮层（分区菜单 / 音量条 / 选音箱）与触发按钮之间的缝隙（DIP）。</summary>
    private const int AnchorGapDip = 4;

    /// <summary>
    /// 把浮层贴到触发按钮的矩形下方：下方放不下才翻到上方，水平默认右缘对齐按钮右缘（菜单从按钮左侧展开）。
    /// 贴桌面的分区窗是 HWND_BOTTOM + NOACTIVATE，Avalonia 的 Flyout / Popup 会被压到普通窗口之下，
    /// 所以菜单、音量条、选音箱都只能各开一个独立小窗，落点统一走这里。
    /// <para>
    /// <paramref name="insetDip"/>：窗口四周留给投影 / 圆角的透明边。卡片本体比窗口小一圈，
    /// 贴边与夹边都按卡片算，再把窗口按同样的量往外推 —— 否则卡片会被窗口边裁成直角、落点也会偏一圈。
    /// </para>
    /// </summary>
    public static void AnchorTo(Window win, PixelRect anchor, bool rightAligned = true, double insetDip = 0)
    {
        // SizeToContent 的窗口在布局跑完前 ClientSize 还是 0，算出来的高度没有意义
        win.UpdateLayout();

        var scale = win.RenderScaling <= 0 ? 1 : win.RenderScaling;
        var dipW = win.ClientSize.Width > 1 ? win.ClientSize.Width : win.Width;
        var dipH = win.ClientSize.Height > 1 ? win.ClientSize.Height : win.Bounds.Height;
        var w = (int)Math.Ceiling(Math.Max(1, dipW) * scale);
        var h = (int)Math.Ceiling(Math.Max(1, dipH) * scale);

        // 窗口里那圈透明边的物理宽度，以及卡片本体的尺寸
        var inset = (int)Math.Round(Math.Max(0, insetDip) * scale);
        var cw = Math.Max(1, w - inset * 2);
        var ch = Math.Max(1, h - inset * 2);

        var screens = ScreensOf(win);
        var screen = screens?.ScreenFromPoint(anchor.TopLeft)
                     ?? screens?.ScreenFromPoint(anchor.BottomRight)
                     ?? screens?.Primary;
        var wa = screen?.WorkingArea ?? new PixelRect(0, 0, 1920, 1080);
        var gap = (int)Math.Round(AnchorGapDip * scale);
        var edge = (int)Math.Round(EdgeDip * scale);

        // 垂直：默认下方，下方放不下翻到上方，两边都放不下就夹在工作区里（夹的是卡片，不是窗口）
        var below = anchor.Bottom + gap;
        var above = anchor.Y - gap - ch;
        int cardTop;
        if (below + ch <= wa.Bottom - edge) cardTop = below;
        else if (above >= wa.Y + edge) cardTop = above;
        else cardTop = Math.Clamp(below, wa.Y + edge, Math.Max(wa.Y + edge, wa.Bottom - ch - edge));

        // 水平：右缘对齐（音量条与菜单都是靠左展开的窄条），再夹进工作区
        var cardLeft = rightAligned ? anchor.Right - cw : anchor.X;
        cardLeft = Math.Clamp(cardLeft, wa.X + edge, Math.Max(wa.X + edge, wa.Right - cw - edge));

        win.Position = new PixelPoint(cardLeft - inset, cardTop - inset);
        DesktopLog.Write($"[popup] {win.GetType().Name} anchor={anchor} window={w}x{h} card={cw}x{ch} inset={inset} " +
                         $"scale={scale:F2} wa={wa} → ({win.Position.X},{win.Position.Y})");
    }

    /// <summary>
    /// 把浮层贴在触发按钮左侧：右缘对齐按钮左缘、顶边对齐按钮顶边，面板从按钮边上「长」出来。
    /// 队列这类比按钮高得多的浮层用它 —— 贴在下方会一路盖住整张卡，贴在左侧才不挡正在看的读数。
    /// 左边放不下翻到右侧，垂直方向最后再夹进工作区。
    /// </summary>
    public static void BesideLeft(Window win, PixelRect anchor, double insetDip = 0)
    {
        win.UpdateLayout();

        var scale = win.RenderScaling <= 0 ? 1 : win.RenderScaling;
        var dipW = win.ClientSize.Width > 1 ? win.ClientSize.Width : win.Width;
        var dipH = win.ClientSize.Height > 1 ? win.ClientSize.Height : win.Bounds.Height;
        var w = (int)Math.Ceiling(Math.Max(1, dipW) * scale);
        var h = (int)Math.Ceiling(Math.Max(1, dipH) * scale);

        var inset = (int)Math.Round(Math.Max(0, insetDip) * scale);
        var cw = Math.Max(1, w - inset * 2);
        var ch = Math.Max(1, h - inset * 2);

        var screens = ScreensOf(win);
        var screen = screens?.ScreenFromPoint(anchor.TopLeft)
                     ?? screens?.ScreenFromPoint(anchor.BottomRight)
                     ?? screens?.Primary;
        var wa = screen?.WorkingArea ?? new PixelRect(0, 0, 1920, 1080);
        var gap = (int)Math.Round(AnchorGapDip * scale);
        var edge = (int)Math.Round(EdgeDip * scale);

        // 水平：先试按钮左边，左边不够宽再翻到右边，最后夹进工作区
        var cardLeft = anchor.X - gap - cw;
        if (cardLeft < wa.X + edge) cardLeft = anchor.Right + gap;
        cardLeft = Math.Clamp(cardLeft, wa.X + edge, Math.Max(wa.X + edge, wa.Right - cw - edge));

        // 垂直：顶边对齐按钮；面板比屏幕还高时也是从上沿往下排，不会顶出屏幕
        var cardTop = Math.Clamp(anchor.Y, wa.Y + edge, Math.Max(wa.Y + edge, wa.Bottom - ch - edge));

        win.Position = new PixelPoint(cardLeft - inset, cardTop - inset);
        DesktopLog.Write($"[popup] {win.GetType().Name} beside anchor={anchor} window={w}x{h} card={cw}x{ch} inset={inset} " +
                         $"scale={scale:F2} wa={wa} → ({win.Position.X},{win.Position.Y})");
    }

    /// <summary>
    /// 在「当前屏幕」工作区居中弹出。<paramref name="widthDip"/>/<paramref name="heightDip"/> 传窗口真实尺寸
    /// （Show 之前拿不到 Bounds，用 XAML 里声明的常量最稳）。
    /// <para>
    /// 挑屏顺序：显式参考点 → 鼠标位置 → 主屏。**不能**用 ScreenFromWindow：弹窗是复用实例，
    /// 第二次打开时它还在上次的位置上，会一直把新弹窗摆回旧屏。
    /// </para>
    /// </summary>
    public static bool CenterOnScreen(Window win, double widthDip, double heightDip, PixelPoint? at = null)
    {
        var screens = ScreensOf(win);
        if (screens == null) return false;

        var reference = at ?? CursorPoint() ?? WindowPoint(win);
        var screen = (reference != null ? screens.ScreenFromPoint(reference.Value) : null)
                     ?? screens.Primary;
        if (screen == null) return false;

        var scale = screen.Scaling > 0 ? screen.Scaling : win.RenderScaling;
        if (scale <= 0) scale = 1;

        var w = (int)Math.Ceiling(Math.Max(1, widthDip) * scale);
        var h = (int)Math.Ceiling(Math.Max(1, heightDip) * scale);
        var wa = screen.WorkingArea;
        var edge = (int)Math.Round(EdgeDip * scale);

        // 居中；窗口比工作区还大时贴左上，不居中（否则两侧都被挤出屏幕，标题栏都摸不到）
        var x = w >= wa.Width ? wa.X : wa.X + (wa.Width - w) / 2;
        var y = h >= wa.Height ? wa.Y : wa.Y + (wa.Height - h) / 2;

        x = Math.Clamp(x, wa.X, Math.Max(wa.X, wa.Right - w));
        y = Math.Clamp(y, wa.Y, Math.Max(wa.Y, wa.Bottom - h));

        win.Position = new PixelPoint(x, y);
        DesktopLog.Write($"[popup] {win.GetType().Name} center ref={reference} screen={wa} size={w}x{h} scale={scale:F2} → ({x},{y})");
        return true;
    }

    /// <summary>
    /// 把无边框卡片贴到主屏工作区右下角（桌面通知这类「不锚定任何控件」的浮层）。
    /// 尺寸一律取布局后的实测 ClientSize：SizeToContent 的窗口在布局跑完前量出来是 0，
    /// 按常量估算会让卡片高度一变就偏上、偏中。
    /// </summary>
    public static bool BottomRight(Window win, int marginDip = 18)
    {
        win.UpdateLayout();

        var screens = ScreensOf(win);
        if (screens == null) return false;

        var screen = screens.Primary ?? (screens.All.Count > 0 ? screens.All[0] : null);
        if (screen == null) return false;

        var scale = screen.Scaling > 0 ? screen.Scaling : win.RenderScaling;
        if (scale <= 0) scale = 1;

        var dipW = win.ClientSize.Width > 1 ? win.ClientSize.Width : win.Width;
        var dipH = win.ClientSize.Height > 1 ? win.ClientSize.Height : win.Bounds.Height;
        if (!double.IsFinite(dipW) || dipW <= 0) dipW = 342;
        if (!double.IsFinite(dipH) || dipH <= 0) dipH = 96;

        var w = (int)Math.Ceiling(dipW * scale);
        var h = (int)Math.Ceiling(dipH * scale);
        var wa = screen.WorkingArea;
        var margin = (int)Math.Round(marginDip * scale);

        // 右下角；卡片比工作区还大时夹到左上，任何情况下都不越过工作区边界
        var x = Math.Clamp(wa.Right - w - margin, wa.X, Math.Max(wa.X, wa.Right - w));
        var y = Math.Clamp(wa.Bottom - h - margin, wa.Y, Math.Max(wa.Y, wa.Bottom - h));

        win.Position = new PixelPoint(x, y);
        DesktopLog.Write($"[popup] {win.GetType().Name} bottom-right size={w}x{h} scale={scale:F2} wa={wa} → ({x},{y})");
        return true;
    }

    /// <summary>
    /// 按「哪块屏 + 哪个角 + 内缩多少」摆一扇窗：告警小窗这类用户自己选落点的弹窗用。
    /// <paramref name="screenIndex"/> -1 = 主屏，n = <c>Screens.All[n]</c>（选不中就落回主屏）；
    /// <paramref name="corner"/> 0 左上 / 1 右上 / 2 左下 / 3 右下；
    /// 偏移按选中的角往里缩，单位 DIP，窗口比工作区还大时夹到左上，不越过屏边。
    /// </summary>
    public static bool PlaceAtCorner(Window win, double widthDip, double heightDip,
        int screenIndex, int corner, double offsetXDip, double offsetYDip)
    {
        var screens = ScreensOf(win);
        if (screens == null) return false;

        var screen = screenIndex >= 0 && screenIndex < screens.All.Count
            ? screens.All[screenIndex]
            : screens.Primary ?? (screens.All.Count > 0 ? screens.All[0] : null);
        if (screen == null) return false;

        var scale = screen.Scaling > 0 ? screen.Scaling : win.RenderScaling;
        if (scale <= 0) scale = 1;

        var w = (int)Math.Ceiling(Math.Max(1, widthDip) * scale);
        var h = (int)Math.Ceiling(Math.Max(1, heightDip) * scale);
        var wa = screen.WorkingArea;
        var mx = (int)Math.Round(Math.Max(0, offsetXDip) * scale);
        var my = (int)Math.Round(Math.Max(0, offsetYDip) * scale);

        var right = corner is 1 or 3;
        var bottom = corner is 2 or 3;
        var x = right ? wa.Right - w - mx : wa.X + mx;
        var y = bottom ? wa.Bottom - h - my : wa.Y + my;
        x = Math.Clamp(x, wa.X, Math.Max(wa.X, wa.Right - w));
        y = Math.Clamp(y, wa.Y, Math.Max(wa.Y, wa.Bottom - h));

        win.Position = new PixelPoint(x, y);
        DesktopLog.Write($"[popup] {win.GetType().Name} corner screen={screenIndex} corner={corner} " +
                         $"size={w}x{h} scale={scale:F2} wa={wa} → ({x},{y})");
        return true;
    }

    /// <summary>
    /// 把窗摆回用户上次拖到的自定义落点（物理像素）。落点按所选角落对齐：底角存的是底边，
    /// 顶角存的是顶边——下次卡片高度不一样时，贴边那一侧不动，新卡片仍从这条基准往上叠。
    /// 不限制位置：拖到哪就放回哪，哪怕压到屏幕边、跨到副屏或半截在屏外也照原样还原；
    /// 只有整扇窗已经完全不在任何一块屏里（显示器拔了 / 分辨率大变）才返回 false 回落角落摆放。</summary>
    public static bool PlaceSavedPosition(Window win, double widthDip, double heightDip)
    {
        if (AppSettingsStore.CameraAlertPosX < 0 || AppSettingsStore.CameraAlertPosY < 0) return false;

        var screens = ScreensOf(win);
        if (screens == null) return false;

        var bottom = AppSettingsStore.CameraAlertCorner is 2 or 3;
        var scaleFallback = win.RenderScaling;

        var scale = scaleFallback > 0 ? scaleFallback : 1;
        var w = (int)Math.Ceiling(Math.Max(1, widthDip) * scale);
        var h = (int)Math.Ceiling(Math.Max(1, heightDip) * scale);

        var savedX = AppSettingsStore.CameraAlertPosX;
        var savedY = AppSettingsStore.CameraAlertPosY;
        // 底边基准：存的是底边，还原成顶边；顶角基准直接就是顶边
        var originY = bottom ? savedY - h : savedY;

        var screen = NearestScreen(screens, new PixelPoint(savedX, originY)) ?? screens.Primary;
        if (screen == null) return false;

        scale = screen.Scaling > 0 ? screen.Scaling : scale;
        if (scale <= 0) scale = 1;
        // 缩放可能和拖动时不一样：宽高按屏缩放重算一次
        w = (int)Math.Ceiling(Math.Max(1, widthDip) * scale);
        h = (int)Math.Ceiling(Math.Max(1, heightDip) * scale);
        originY = bottom ? savedY - h : savedY;

        // 还和任意一块屏有交集就原样放回（贴边 / 半截在屏外 / 跨屏都不挪；屏列表为空时也不判失效）
        var visible = screens.All.Count == 0;
        foreach (var s in screens.All)
        {
            var b = s.Bounds;
            if (savedX + w > b.X && savedX < b.Right && originY + h > b.Y && originY < b.Bottom)
            {
                visible = true;
                break;
            }
        }
        if (!visible) return false;

        win.Position = new PixelPoint(savedX, originY);
        DesktopLog.Write($"[popup] {win.GetType().Name} saved ref=({savedX},{savedY}) bottom={bottom} " +
                         $"size={w}x{h} scale={scale:F2} wa={screen.WorkingArea} → ({savedX},{originY})");
        return true;
    }

    /// <summary>
    /// 把窗口位置挪离任务栏：任务栏不在工作区里，置顶的提示卡 / 告警小窗压上去会吃掉任务栏的点击。
    /// 只夹任务栏所占的那几条边（工作区相对整块屏缩进去的一侧），其余方向保持原样，
    /// 仍然允许贴屏边、跨屏或半截在屏外。
    /// </summary>
    public static PixelPoint ClearOfTaskbar(Window win, PixelPoint position, int widthPx, int heightPx)
    {
        var screens = ScreensOf(win);
        if (screens == null) return position;

        var w = Math.Max(1, widthPx);
        var h = Math.Max(1, heightPx);
        // 按窗口中心挑屏；中心落在所有屏外时取离它最近的屏
        var center = new PixelPoint(position.X + w / 2, position.Y + h / 2);
        var screen = screens.ScreenFromPoint(center) ?? NearestScreen(screens, center) ?? screens.Primary;
        return ClearOfTaskbar(screen, position, w, h);
    }

    private static PixelPoint ClearOfTaskbar(Screen? screen, PixelPoint position, int widthPx, int heightPx)
    {
        if (screen == null) return position;
        var b = screen.Bounds;
        var wa = screen.WorkingArea;

        var x = position.X;
        var y = position.Y;
        // 工作区比整屏缩进去的那条边 = 任务栏所在边；只夹这一侧，别把用户故意拖出屏的半截拽回来
        if (wa.X > b.X && x < wa.X) x = wa.X;
        if (wa.Right < b.Right && x + widthPx > wa.Right) x = wa.Right - widthPx;
        if (wa.Y > b.Y && y < wa.Y) y = wa.Y;
        if (wa.Bottom < b.Bottom && y + heightPx > wa.Bottom) y = wa.Bottom - heightPx;
        return new PixelPoint(x, y);
    }

    /// <summary>
    /// 已经上屏的窗口按真实外框（含缩放边 / 透明投影留白）挪离任务栏，返回是否挪过。
    /// Windows 上自绘窗体仍保留 WS_THICKFRAME，外框会比客户区大一圈（每边约 7px），
    /// 只按客户区尺寸算落点仍会压到任务栏；所以这里直接读系统窗口矩形。
    /// </summary>
    public static bool EnsureOffTaskbar(Window win)
    {
        if (!PlatformInfo.IsWindows) return false;
        var hwnd = win.TryGetPlatformHandle()?.Handle ?? nint.Zero;
        if (hwnd == nint.Zero || !DesktopNative.GetWindowRect(hwnd, out var r)) return false;

        var w = r.Right - r.Left;
        var h = r.Bottom - r.Top;
        if (w <= 0 || h <= 0) return false;

        var pos = new PixelPoint(r.Left, r.Top);
        var screens = ScreensOf(win);
        if (screens == null) return false;
        var center = new PixelPoint(pos.X + w / 2, pos.Y + h / 2);
        var screen = screens.ScreenFromPoint(center) ?? NearestScreen(screens, center) ?? screens.Primary;
        var next = ClearOfTaskbar(screen, pos, w, h);
        if (next == pos) return false;

        win.Position = next;
        DesktopLog.Write($"[popup] {win.GetType().Name} 挪离任务栏 {pos} → {next} size={w}x{h}");
        return true;
    }

    /// <summary>离点最近的一块屏：点在所有屏外（半截拖出屏幕 / 负坐标）时也不会直接判成「没屏」。</summary>
    private static Screen? NearestScreen(Screens screens, PixelPoint point)
    {
        var hit = screens.ScreenFromPoint(point);
        if (hit != null) return hit;

        Screen? best = null;
        long bestDist = long.MaxValue;
        foreach (var s in screens.All)
        {
            var b = s.Bounds;
            long dx = point.X < b.X ? b.X - point.X : point.X >= b.Right ? point.X - b.Right + 1 : 0;
            long dy = point.Y < b.Y ? b.Y - point.Y : point.Y >= b.Bottom ? point.Y - b.Bottom + 1 : 0;
            var d = dx * dx + dy * dy;
            if (d < bestDist)
            {
                bestDist = d;
                best = s;
            }
        }
        return best ?? screens.Primary;
    }

    /// <summary>
    /// 按用户选的屏幕挑工作区：<paramref name="screenIndex"/> -1 = 主屏，n = <c>Screens.All[n]</c>（选不中落回主屏）。
    /// 提示卡和小窗都按这一份口径落位，屏幕选同一块时两者贴的就是同一角。
    /// </summary>
    public static (PixelRect WorkArea, double Scale) CornerWorkArea(Window win, int screenIndex)
    {
        var screens = ScreensOf(win);
        var screen = screenIndex >= 0 && screens is { } s && screenIndex < s.All.Count
            ? s.All[screenIndex]
            : screens?.Primary ?? (screens is { All.Count: > 0 } ? screens.All[0] : null);
        var scale = screen is { Scaling: > 0 } ? screen.Scaling : win.RenderScaling;
        return (screen?.WorkingArea ?? new PixelRect(0, 0, 1920, 1080), scale > 0 ? scale : 1);
    }

    /// <summary>
    /// 点落在哪块屏就取哪块屏的工作区与缩放：窗已经被用户拖到另一块屏时，
    /// 叠放边界（后面几扇往哪边排、排不排得下）要按它现在待的那块屏算，不能还按设置里选的那块。
    /// </summary>
    public static (PixelRect WorkArea, double Scale) WorkAreaAt(Window win, PixelPoint point)
    {
        var screens = ScreensOf(win);
        // 自定义落点不再夹回屏内：窗可能半截在屏外，位置点落在所有屏外时取最近的那块屏
        var screen = screens is null ? null : NearestScreen(screens, point);
        var scale = screen is { Scaling: > 0 } ? screen.Scaling : win.RenderScaling;
        return (screen?.WorkingArea ?? new PixelRect(0, 0, 1920, 1080), scale > 0 ? scale : 1);
    }

    /// <summary>
    /// 把固定尺寸的弹窗夹进「当前屏幕」工作区（单位 DIP），返回收敛后的 (宽, 高)。
    /// 小屏、或 125%/150% 缩放把 1080p 折成几百 DIP 时，固定的 956×736 会顶出工作区，
    /// 卡片底部（以及滚动区最后几行）就被屏幕边缘切掉 —— 这种弹窗先过这一道再定位。
    /// </summary>
    public static (double Width, double Height) FitToWorkArea(
        Window win, double widthDip, double heightDip, PixelPoint? at = null)
    {
        var screens = ScreensOf(win);
        if (screens == null) return (widthDip, heightDip);

        // 挑屏口径与 CenterOnScreen 一致：显式参考点 → 光标 → 主窗口
        var reference = at ?? CursorPoint() ?? WindowPoint(win);
        var screen = (reference != null ? screens.ScreenFromPoint(reference.Value) : null)
                     ?? screens.Primary;
        if (screen == null) return (widthDip, heightDip);

        var scale = screen.Scaling > 0 ? screen.Scaling : win.RenderScaling;
        if (scale <= 0) scale = 1;

        var wa = screen.WorkingArea;
        var maxW = wa.Width / scale - EdgeDip * 2;
        var maxH = wa.Height / scale - EdgeDip * 2;

        return (Math.Max(360, Math.Min(widthDip, maxW)),
                Math.Max(320, Math.Min(heightDip, maxH)));
    }

    /// <summary>
    /// 把窗口摆到鼠标处。多屏时按光标所在屏；右下放不下翻到左上方，再夹住。
    /// </summary>
    public static bool PlaceAtCursor(Window win, double widthDip, double heightDip)
    {
        var point = CursorPoint();
        if (point == null) return false;

        var screens = ScreensOf(win);
        if (screens == null) return false;

        var screen = screens.ScreenFromPoint(point.Value) ?? screens.Primary;
        if (screen == null) return false;

        var scale = screen.Scaling > 0 ? screen.Scaling : win.RenderScaling;
        if (scale <= 0) scale = 1;

        var w = (int)Math.Ceiling(Math.Max(1, widthDip) * scale);
        var h = (int)Math.Ceiling(Math.Max(1, heightDip) * scale);
        var gap = (int)Math.Round(GapDip * scale);
        var edge = (int)Math.Round(EdgeDip * scale);

        var wa = screen.WorkingArea;

        // 默认落在光标右下方；右边/下面放不下就翻到左上方，两边都不够就夹进工作区
        var x = point.Value.X + gap;
        if (x + w > wa.Right - edge) x = point.Value.X - gap - w;

        var y = point.Value.Y + gap;
        if (y + h > wa.Bottom - edge) y = point.Value.Y - gap - h;

        x = Math.Clamp(x, wa.X + edge, Math.Max(wa.X + edge, wa.Right - w - edge));
        y = Math.Clamp(y, wa.Y + edge, Math.Max(wa.Y + edge, wa.Bottom - h - edge));

        win.Position = new PixelPoint(x, y);
        DesktopLog.Write($"[popup] {win.GetType().Name} cursor={point} size={w}x{h} scale={scale:F2} wa={wa} → ({x},{y})");
        return true;
    }

    /// <summary>光标位置：Windows 走 user32，macOS 走 CoreGraphics。</summary>
    private static PixelPoint? CursorPoint()
        => CursorPosition.TryGet(out var p) ? p : null;

    /// <summary>光标取不到时的兜底：主窗口所在位置。</summary>
    private static PixelPoint? WindowPoint(Window win)
    {
        if (win.IsVisible) return win.Position;
        return MainWindowPoint();
    }

    private static PixelPoint? MainWindowPoint()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            && desktop.MainWindow is { } main)
            return main.Position;
        return null;
    }

    /// <summary>Show 之前窗口自己的 Screens 还没就绪：先退到主窗口，再退到任意一个已开窗（托盘后主窗可能已关）。</summary>
    private static Screens? ScreensOf(Window win)
    {
        if (win.Screens != null) return win.Screens;

        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (desktop.MainWindow?.Screens is { } mainScreens) return mainScreens;

            foreach (var w in desktop.Windows)
            {
                if (w.Screens is { } s) return s;
            }
        }

        return null;
    }
}
