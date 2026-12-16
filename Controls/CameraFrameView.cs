// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace MiHomeHub.Controls;

/// <summary>
/// 摄像头画面：自己画位图，按 FrameVersion 刷新。
///
/// 用它而不是 Image，是因为同一个 WriteableBitmap 实例反复赋值不会让 Image 重绘，
/// 每帧新建位图又太费；这里每加一个版本号就主动 InvalidateVisual，画面才会真的动。
///
/// 滚轮像素缩放：滚轮往上放大、往下缩小（1–6 倍），缩放中心跟着鼠标走，倍率按帧补间；
/// 放大后按住画面拖动平移，双击回到 1 倍。平移量在画之前就夹紧，拖到边就停住，
/// 不会先画出界、下一帧再弹回来（那一下就是黑边和闪烁）。
/// 画面上的按下不再交给宿主拖窗 / 拖桌面分区：1 倍时按住什么都不发生。
/// </summary>
public class CameraFrameView : Control
{
    public static readonly StyledProperty<IImage?> FrameProperty =
        AvaloniaProperty.Register<CameraFrameView, IImage?>(nameof(Frame));

    public static readonly StyledProperty<int> FrameVersionProperty =
        AvaloniaProperty.Register<CameraFrameView, int>(nameof(FrameVersion));

    public IImage? Frame
    {
        get => GetValue(FrameProperty);
        set => SetValue(FrameProperty, value);
    }

    public int FrameVersion
    {
        get => GetValue(FrameVersionProperty);
        set => SetValue(FrameVersionProperty, value);
    }

    private const double ZoomStep = 1.2;   // 每格滚轮的缩放比
    private const double ZoomMax = 6;      // 放大上限：6 倍足够看清画面里的字
    private const double ZoomFrameMs = 16; // 补间一帧的间隔（约 60fps）

    private double _zoom = 1;
    private double _zoomTarget = 1;        // 滚轮的目标倍率，画面按帧往它靠
    private double _offsetX;   // 画面相对居中位置的平移量（DIP），缩放 >1 时才有意义
    private double _offsetY;
    private Point? _dragOrigin;
    private double _dragStartOffsetX;
    private double _dragStartOffsetY;
    private Point _zoomAnchor;             // 最近一次滚轮的鼠标位置，补间期间一直以它为缩放中心
    private DispatcherTimer? _zoomTimer;
    private Cursor? _panCursor;

    static CameraFrameView()
    {
        AffectsRender<CameraFrameView>(FrameProperty, FrameVersionProperty);
    }

    public CameraFrameView()
    {
        // 双击回 1 倍：Avalonia 没有 OnDoubleTapped 虚方法，得自己挂手势事件
        AddHandler(Gestures.DoubleTappedEvent, OnDoubleTapped);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        // 流停了（Frame 清空）就把缩放一并收掉：下次开播从 1 倍开始
        if (e.Property == FrameProperty && e.NewValue is null)
        {
            StopZoomAnimation();
            _zoom = _zoomTarget = 1;
            _offsetX = _offsetY = 0;
            Cursor = null;
            InvalidateVisual();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopZoomAnimation();
        base.OnDetachedFromVisualTree(e);
    }

    private double BaseScale(IImage frame, Size viewport)
    {
        var size = frame.Size;
        if (size.Width <= 0 || size.Height <= 0 || viewport.Width <= 0 || viewport.Height <= 0) return 0;
        return Math.Min(viewport.Width / size.Width, viewport.Height / size.Height);
    }

    /// <summary>当前倍率下画面画多大（DIP）；没有画面或还没排版时返回 false。</summary>
    private bool TryGetDrawSize(out double w, out double h)
    {
        w = h = 0;
        var frame = Frame;
        if (frame == null) return false;

        var baseScale = BaseScale(frame, Bounds.Size);
        if (baseScale <= 0) return false;

        w = frame.Size.Width * baseScale * _zoom;
        h = frame.Size.Height * baseScale * _zoom;
        return true;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var frame = Frame;
        if (frame == null) return;
        if (!TryGetDrawSize(out var w, out var h)) return;

        // 先把平移量夹紧再算落点：否则这一帧会按越界的偏移画出去（边上一闪黑边），
        // 下一帧才被弹回来，拖起来就是黑边 + 闪烁
        ClampOffsets(w, h);

        // 等比铺满（相当于 Image 的 Uniform）：留边不裁切；放大后按偏移平移
        var x = (Bounds.Width - w) / 2 - _offsetX;
        var y = (Bounds.Height - h) / 2 - _offsetY;

        context.DrawImage(frame, new Rect(0, 0, frame.Size.Width, frame.Size.Height),
            new Rect(x, y, w, h));

        if (_zoom > 1.01) DrawZoomBadge(context, (int)Math.Round(_zoom * 100));
    }

    /// <summary>平移量夹紧：放大后画面各边都不能缩进视口里露出黑边。</summary>
    private void ClampOffsets(double w, double h)
    {
        var maxX = Math.Max(0, (w - Bounds.Width) / 2);
        var maxY = Math.Max(0, (h - Bounds.Height) / 2);
        _offsetX = Math.Clamp(_offsetX, -maxX, maxX);
        _offsetY = Math.Clamp(_offsetY, -maxY, maxY);
    }

    private void DrawZoomBadge(DrawingContext context, int percent)
    {
        var text = new FormattedText($"{percent}%", System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, Typeface.Default, 11, Brushes.White);
        var pad = 7;
        var width = text.Width + pad * 2;
        // 贴底居中：左右下角分别是 LIVE 和云台方向盘，只有中间这条不挡东西
        var rect = new Rect((Bounds.Width - width) / 2,
            Bounds.Height - text.Height - pad * 2 - 8, width, text.Height + pad * 2);
        using (context.PushOpacity(0.92))
        {
            context.FillRectangle(new SolidColorBrush(Color.FromRgb(16, 17, 22)), rect);
        }
        context.DrawText(new FormattedText($"{percent}%", System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, Typeface.Default, 11,
            new SolidColorBrush(Color.FromRgb(232, 234, 240))), new Point(rect.X + pad, rect.Y + pad));
    }

    // ===== 滚轮缩放 / 拖拽平移 =====

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (Frame == null) return;
        if (Math.Abs(e.Delta.Y) < 0.001) return;   // 横向滚轮不是缩放

        // 补间还没走完时接着上次的目标继续加，连滚几下也不会丢掉中间的倍率
        var current = _zoomTimer is null ? _zoom : _zoomTarget;
        var next = Math.Clamp(current * (e.Delta.Y > 0 ? ZoomStep : 1 / ZoomStep), 1, ZoomMax);
        if (Math.Abs(next - current) < 0.001) return;

        // 缩放中心跟着鼠标：保住指针下那一点不动
        AnimateZoomTo(next, e.GetPosition(this));
        e.Handled = true;
    }

    /// <summary>滚轮目标倍率按帧补间过去，倍率是连续变的，不是一格一跳。</summary>
    private void AnimateZoomTo(double target, Point anchor)
    {
        if (Frame == null) return;

        _zoomTarget = target;
        _zoomAnchor = anchor;
        if (_zoomTimer != null) return;   // 已经在动：只换目标与锚点，下一帧接着走

        _zoomTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(ZoomFrameMs), DispatcherPriority.Render, (_, _) =>
        {
            if (Frame == null)
            {
                StopZoomAnimation();
                return;
            }

            var diff = _zoomTarget - _zoom;
            if (Math.Abs(diff) <= 0.002)
            {
                ZoomAt(_zoomTarget, _zoomAnchor);
                StopZoomAnimation();
                return;
            }

            // 每帧走剩余距离的一部分：起手快、收尾慢，接近滚轮的观感
            ZoomAt(_zoom + diff * 0.35, _zoomAnchor);
        });
        _zoomTimer.Start();
    }

    private void StopZoomAnimation()
    {
        _zoomTimer?.Stop();
        _zoomTimer = null;
    }

    private void ZoomAt(double next, Point anchor)
    {
        var frame = Frame;
        var baseScale = frame == null ? 0 : BaseScale(frame, Bounds.Size);
        if (baseScale <= 0) return;

        var w = frame!.Size.Width * baseScale * next;
        var h = frame!.Size.Height * baseScale * next;
        var oldScale = baseScale * _zoom;
        // 缩放前画面的真实落点要用「旧尺寸」算：拿新尺寸去推旧位置，
        // 每次滚轮都会把鼠标下那一点推偏，看起来就是没以鼠标为中心缩放
        var oldW = frame.Size.Width * oldScale;
        var oldH = frame.Size.Height * oldScale;
        var oldX = (Bounds.Width - oldW) / 2 - _offsetX;
        var oldY = (Bounds.Height - oldH) / 2 - _offsetY;

        // 按「指针下的画面点缩放前后不动」推新偏移：
        // 画面点 = (anchor - destOld) / oldScale；新偏移让 destNew = anchor - 画面点 * newScale
        var cx = (anchor.X - oldX) / oldScale;
        var cy = (anchor.Y - oldY) / oldScale;
        var destX = anchor.X - cx * baseScale * next;
        var destY = anchor.Y - cy * baseScale * next;
        _offsetX = (Bounds.Width - w) / 2 - destX;
        _offsetY = (Bounds.Height - h) / 2 - destY;

        _zoom = next;
        ClampOffsets(w, h);   // 每补一帧都夹紧，缩放的整个过程都不会露出黑边

        if (_zoom > 1.01)
        {
            _panCursor ??= new Cursor(StandardCursorType.SizeAll);
            Cursor = _panCursor;
        }
        else
        {
            Cursor = null;
        }
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        // 1 倍时画面上的按下什么也不做（也不再拿去拖窗口 / 桌面分区，那两处已把画面排除在外）。
        // 放大后按住画面才开始平移。
        if (Frame == null || _zoom <= 1) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        StopZoomAnimation();
        _dragOrigin = e.GetPosition(this);
        _dragStartOffsetX = _offsetX;
        _dragStartOffsetY = _offsetY;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragOrigin is not { } origin) return;

        var p = e.GetPosition(this);
        _offsetX = _dragStartOffsetX + (origin.X - p.X);
        _offsetY = _dragStartOffsetY + (origin.Y - p.Y);
        // 拖出边界时立刻夹住，不让越界的偏移留到下一帧（会先露黑边再跳回来）
        if (TryGetDrawSize(out var w, out var h)) ClampOffsets(w, h);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragOrigin == null) return;
        _dragOrigin = null;
        try { e.Pointer.Capture(null); } catch { /* 指针可能已经被释放，捕获清不掉也不影响后续平移 */ }
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragOrigin = null;
    }

    private void OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Frame == null || _zoom <= 1) return;
        // 双击回到 1 倍；从当前缩放平滑过去没有意义，直接收掉
        StopZoomAnimation();
        _zoom = _zoomTarget = 1;
        _offsetX = _offsetY = 0;
        Cursor = null;
        InvalidateVisual();
        e.Handled = true;
    }
}
