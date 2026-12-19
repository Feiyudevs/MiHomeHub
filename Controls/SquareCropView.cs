// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace MiHomeHub.Controls;

/// <summary>
/// 正方形裁切框：图片按短边铺满框内，框里看到的就是最终会裁出的那一块。
/// 按住拖动移动图片、滚轮（或外部滑杆改 ZoomMultiplier）缩放；
/// 选区变化通过 <see cref="CropChanged"/> 通知上层，用 <see cref="GetCropRect"/> 取原图像素选区。
/// </summary>
public sealed class SquareCropView : Control
{
    public const double MinZoom = 1;
    public const double MaxZoom = 8;

    public static readonly StyledProperty<IImage?> SourceProperty =
        AvaloniaProperty.Register<SquareCropView, IImage?>(nameof(Source));

    public static readonly StyledProperty<double> ZoomMultiplierProperty =
        AvaloniaProperty.Register<SquareCropView, double>(nameof(ZoomMultiplier), MinZoom,
            defaultBindingMode: BindingMode.TwoWay,
            coerce: (_, v) => double.IsFinite(v) ? Math.Clamp(v, MinZoom, MaxZoom) : MinZoom);

    /// <summary>裁切框描边。</summary>
    public static readonly StyledProperty<IBrush?> FrameBrushProperty =
        AvaloniaProperty.Register<SquareCropView, IBrush?>(nameof(FrameBrush));

    /// <summary>图片没盖住时露出的底色（正常缩放范围内不会露出来）。</summary>
    public static readonly StyledProperty<IBrush?> BackdropBrushProperty =
        AvaloniaProperty.Register<SquareCropView, IBrush?>(nameof(BackdropBrush));

    public static readonly DirectProperty<SquareCropView, string> ZoomLabelProperty =
        AvaloniaProperty.RegisterDirect<SquareCropView, string>(nameof(ZoomLabel), o => o.ZoomLabel);

    private string _zoomLabel = "1.0×";

    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly Cursor DragCursor = new(StandardCursorType.SizeAll);

    private double _centerX;
    private double _centerY;
    private bool _dragging;
    private Point _lastPoint;

    static SquareCropView()
    {
        AffectsRender<SquareCropView>(SourceProperty, FrameBrushProperty, BackdropBrushProperty);
    }

    public SquareCropView()
    {
        ClipToBounds = true;
        Cursor = HandCursor;
    }

    /// <summary>拖动或缩放后触发；此时 GetCropRect() 已是新的选区。</summary>
    public event EventHandler? CropChanged;

    public IImage? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    /// <summary>相对「刚好铺满」的放大倍数：1 = 铺满（裁切框取满短边），最大 8 倍。</summary>
    public double ZoomMultiplier
    {
        get => GetValue(ZoomMultiplierProperty);
        set => SetValue(ZoomMultiplierProperty, value);
    }

    public IBrush? FrameBrush
    {
        get => GetValue(FrameBrushProperty);
        set => SetValue(FrameBrushProperty, value);
    }

    /// <summary>缩放倍数的显示文本，滑杆右侧直接绑它。</summary>
    public string ZoomLabel => _zoomLabel;

    public IBrush? BackdropBrush
    {
        get => GetValue(BackdropBrushProperty);
        set => SetValue(BackdropBrushProperty, value);
    }

    private int SourceWidth => Source is { } s ? (int)Math.Round(s.Size.Width) : 0;
    private int SourceHeight => Source is { } s ? (int)Math.Round(s.Size.Height) : 0;

    private double Side => Math.Min(Bounds.Width, Bounds.Height);

    private Rect FrameRect
    {
        get
        {
            var b = new Rect(Bounds.Size);
            var side = Side;
            return new Rect((b.Width - side) / 2, (b.Height - side) / 2, side, side);
        }
    }

    /// <summary>原图像素 → 控件像素的倍数。</summary>
    private double Scale
    {
        get
        {
            var shortSide = Math.Min(SourceWidth, SourceHeight);
            return Side <= 0 || shortSide <= 0 ? 0 : Side / shortSide * ZoomMultiplier;
        }
    }

    /// <summary>裁切框对应的原图边长（原图像素）；缩放越大框住的范围越小。</summary>
    private double CropSide
    {
        get
        {
            var shortSide = Math.Min(SourceWidth, SourceHeight);
            return shortSide <= 0 ? 0 : shortSide / ZoomMultiplier;
        }
    }

    /// <summary>当前裁切框在原图里的像素选区（正方形）。</summary>
    public Rect GetCropRect()
    {
        var side = CropSide;
        if (side <= 0) return default;
        return new Rect(_centerX - side / 2, _centerY - side / 2, side, side);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SourceProperty)
        {
            ResetView();
        }
        else if (change.Property == ZoomMultiplierProperty)
        {
            // 滑杆或滚轮改了缩放：中心不动，只把范围收回到图内
            ClampCenter();
            SetAndRaise(ZoomLabelProperty, ref _zoomLabel, $"{ZoomMultiplier:0.0}×");
            InvalidateVisual();
            RaiseCropChanged();
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var result = base.ArrangeOverride(finalSize);
        // 控件尺寸变化后重绘一次，保证图片按新的边长铺满
        InvalidateVisual();
        return result;
    }

    private void ResetView()
    {
        var width = SourceWidth;
        var height = SourceHeight;
        _centerX = width / 2d;
        _centerY = height / 2d;
        if (Math.Abs(ZoomMultiplier - MinZoom) > 0.0001)
            SetCurrentValue(ZoomMultiplierProperty, MinZoom);
        ClampCenter();
        InvalidateVisual();
        RaiseCropChanged();
    }

    private void ClampCenter()
    {
        var width = SourceWidth;
        var height = SourceHeight;
        if (width <= 0 || height <= 0)
        {
            _centerX = 0;
            _centerY = 0;
            return;
        }

        var half = CropSide / 2;
        _centerX = Math.Clamp(_centerX, half, width - half);
        _centerY = Math.Clamp(_centerY, half, height - half);
    }

    public override void Render(DrawingContext context)
    {
        var side = Side;
        if (side <= 0) return;

        var frame = FrameRect;
        const double radius = 16;
        var backdrop = BackdropBrush ?? Brushes.Black;

        using (context.PushClip(new RoundedRect(frame, radius)))
        {
            context.FillRectangle(backdrop, frame);
            if (Source is { } source && SourceWidth > 0 && SourceHeight > 0)
            {
                var scale = Scale;
                var destX = frame.X + frame.Width / 2 - _centerX * scale;
                var destY = frame.Y + frame.Height / 2 - _centerY * scale;
                using (context.PushRenderOptions(new RenderOptions
                       {
                           BitmapInterpolationMode = BitmapInterpolationMode.HighQuality,
                       }))
                {
                    context.DrawImage(source, new Rect(0, 0, SourceWidth, SourceHeight),
                        new Rect(destX, destY, SourceWidth * scale, SourceHeight * scale));
                }
            }
        }

        var pen = new Pen(FrameBrush ?? Brushes.White, 1.2);
        context.DrawRectangle(null, pen, new RoundedRect(frame.Deflate(0.6), radius));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (Source is null) return;
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed) return;

        _dragging = true;
        _lastPoint = point.Position;
        Cursor = DragCursor;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_dragging || Source is null) return;

        var pos = e.GetPosition(this);
        var scale = Scale;
        if (scale <= 0) return;

        _centerX -= (pos.X - _lastPoint.X) / scale;
        _centerY -= (pos.Y - _lastPoint.Y) / scale;
        _lastPoint = pos;
        ClampCenter();
        InvalidateVisual();
        RaiseCropChanged();
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragging) return;
        _dragging = false;
        Cursor = HandCursor;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragging = false;
        Cursor = HandCursor;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (Source is null) return;

        var oldZoom = ZoomMultiplier;
        var factor = Math.Pow(1.15, Math.Clamp(e.Delta.Y, -3, 3));
        var newZoom = Math.Clamp(oldZoom * factor, MinZoom, MaxZoom);
        if (Math.Abs(newZoom - oldZoom) < 0.0001)
        {
            e.Handled = true;
            return;
        }

        var scale = Scale;
        var frame = FrameRect;
        var pos = e.GetPosition(this);
        if (scale <= 0 || frame.Width <= 0)
        {
            SetCurrentValue(ZoomMultiplierProperty, newZoom);
            e.Handled = true;
            return;
        }

        // 让鼠标下的那一点在缩放前后停在原位，不会缩放时画面乱跑
        var offsetX = pos.X - (frame.X + frame.Width / 2);
        var offsetY = pos.Y - (frame.Y + frame.Height / 2);
        var anchorX = _centerX + offsetX / scale;
        var anchorY = _centerY + offsetY / scale;
        var newScale = Side / Math.Min(SourceWidth, SourceHeight) * newZoom;
        _centerX = anchorX - offsetX / newScale;
        _centerY = anchorY - offsetY / newScale;

        SetCurrentValue(ZoomMultiplierProperty, newZoom);
        e.Handled = true;
    }

    private void RaiseCropChanged() => CropChanged?.Invoke(this, EventArgs.Empty);
}