// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace MiHomeHub.Controls;

/// <summary>
/// 窗帘开合的可视化：一扇窗、两片对开的纱帘，<see cref="Position"/> 是开合度
/// （0 全关、100 全开）。数值变化时帘子自己滑过去；折痕按固定间距跟着帘边走，
/// 不会因为帘宽变化整排重排而跳动。开合度只负责展示，控制仍走详情页的打开 / 暂停 / 关闭。
/// </summary>
public sealed class CurtainVisual : Control
{
    /// <summary>开合度 0–100（可带小数），超出自动夹紧。</summary>
    public static readonly StyledProperty<double> PositionProperty =
        AvaloniaProperty.Register<CurtainVisual, double>(nameof(Position));

    /// <summary>每帧追当前值的比例：大跳变约 0.3 秒贴合，连续小步更新时跟手不拖尾。</summary>
    private const double FollowRate = 0.24;

    private double _shown;
    private bool _ready;
    private bool _paletteReady;
    private DispatcherTimer? _timer;

    private IBrush _backdrop = Brushes.Transparent;
    private IBrush _frame = Brushes.Transparent;
    private IBrush _frameHi = Brushes.Transparent;
    private IBrush _glass = Brushes.Transparent;
    private IBrush _glassLight = Brushes.Transparent;
    private IBrush _rod = Brushes.Transparent;
    private IBrush _sill = Brushes.Transparent;
    private IBrush _sillShade = Brushes.Transparent;
    private IBrush _panel = Brushes.Transparent;
    private IPen _sashPen = new Pen(Brushes.Transparent);
    private IPen _pleatLight = new Pen(Brushes.Transparent);
    private IPen _pleatShade = new Pen(Brushes.Transparent);
    private IPen _hemPen = new Pen(Brushes.Transparent);
    private IPen _gatherPen = new Pen(Brushes.Transparent);
    private IPen _rodPen = new Pen(Brushes.Transparent, 2.6);
    private IPen _edgePen = new Pen(Brushes.Transparent, 2.4);

    static CurtainVisual()
    {
        AffectsRender<CurtainVisual>(PositionProperty);
        PositionProperty.Changed.AddClassHandler<CurtainVisual>((c, _) => c.OnPositionChanged());
    }

    /// <summary>开合度 0–100，可带小数。</summary>
    public double Position
    {
        get => GetValue(PositionProperty);
        set => SetValue(PositionProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _shown = Clamp(Position);
        _ready = true;
        SyncPalette();
        ActualThemeVariantChanged += OnThemeVariantChanged;
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ActualThemeVariantChanged -= OnThemeVariantChanged;
        _timer?.Stop();
        _timer = null;
        _ready = false;
    }

    private void OnThemeVariantChanged(object? sender, EventArgs e)
    {
        SyncPalette();
        InvalidateVisual();
    }

    private void OnPositionChanged()
    {
        var target = Clamp(Position);
        if (!_ready)
        {
            _shown = target;
            return;
        }
        if (Math.Abs(target - _shown) < 0.05) return;

        _timer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(16),
            DispatcherPriority.Render, (_, _) => Tick());
        if (!_timer.IsEnabled) _timer.Start();
    }

    private void Tick()
    {
        var target = Clamp(Position);
        var diff = target - _shown;
        if (Math.Abs(diff) <= 0.05)
        {
            _shown = target;
            _timer?.Stop();
            InvalidateVisual();
            return;
        }
        _shown += diff * FollowRate;
        InvalidateVisual();
    }

    private static double Clamp(double value) => Math.Clamp(value, 0, 100);

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w < 40 || h < 50) return;
        if (!_paletteReady) SyncPalette();

        const double radius = 14;
        using (context.PushClip(new RoundedRect(new Rect(0, 0, w, h), radius)))
        {
            context.DrawRectangle(_backdrop, null, new Rect(0, 0, w, h));

            // 窗洞：左右留出帘子收起来的位置，下面留窗台
            var win = new Rect(20, 22, w - 40, h - 22 - 17);
            if (win.Width < 20 || win.Height < 20) return;

            var outer = win.Inflate(3.5);
            context.DrawRectangle(_frame, null, outer, 5, 5);
            context.DrawRectangle(_glass, null, win);
            // 斜向的一层天光，玻璃不至于是死板的纯色块
            context.DrawRectangle(_glassLight, null, win);

            // 窗棂：一竖一横，能被帘子遮住，也能在完全打开时看出是扇窗
            var sashX = win.Center.X;
            var sashY = win.Top + win.Height * 0.54;
            context.DrawLine(_sashPen, new Point(sashX, win.Top), new Point(sashX, win.Bottom));
            context.DrawLine(_sashPen, new Point(win.Left, sashY), new Point(win.Right, sashY));
            // 内侧一圈压边，窗框有厚度
            context.DrawRectangle(null, _sashPen, win, 0, 0);

            // 窗台：比窗洞略宽，下面压一道淡影
            var sill = new Rect(win.Left - 5, win.Bottom + 2, win.Width + 10, 5.5);
            context.DrawRectangle(_sillShade, null,
                new Rect(win.Left - 7, sill.Bottom, win.Width + 14, 8), 3, 3);
            context.DrawRectangle(_sill, null, sill, 2.5, 2.5);

            // 窗帘杆：贴顶一根细杆，两端是小圆头
            var rodY = 12.5;
            context.DrawLine(_rodPen, new Point(12, rodY), new Point(w - 12, rodY));
            context.DrawEllipse(_frameHi, null, new Point(12, rodY), 3.6, 3.6);
            context.DrawEllipse(_frameHi, null, new Point(w - 12, rodY), 3.6, 3.6);

            // 两片帘：完全关闭时在中线合拢，完全打开时各自收成一小束
            var open = _shown / 100.0;
            var panelTop = rodY + 2;
            var panelBottom = h - 3.5;
            var half = (win.Right - win.Left) / 2 + 3;
            var gathered = Math.Min(22, half * 0.24);
            var panelW = gathered + (1 - open) * (half - gathered);

            var leftX = win.Left - 4;
            var rightX = win.Right + 4 - panelW;
            DrawPanel(context, new Rect(leftX, panelTop, panelW, panelBottom - panelTop), innerOnRight: true);
            DrawPanel(context, new Rect(rightX, panelTop, panelW, panelBottom - panelTop), innerOnRight: false);
        }
    }

    private void DrawPanel(DrawingContext context, Rect rect, bool innerOnRight)
    {
        if (rect.Width <= 0.5 || rect.Height <= 0.5) return;

        using (context.PushClip(new RoundedRect(rect, 2.5)))
        {
            context.DrawRectangle(_panel, null, rect, 2.5, 2.5);

            // 折痕贴着靠窗中线那一侧、按固定间距排，随帘边一起平移、从外侧帘边滑出去。
            // 不按当前帘宽重新等分：宽度每过几像素就整排重算一次，折痕会一起跳一下。
            const double pleatGap = 9.0;
            var edge = innerOnRight ? rect.Right : rect.Left;
            var direction = innerOnRight ? -1.0 : 1.0;
            var limit = innerOnRight ? rect.Left : rect.Right;
            var shade = true;
            for (var x = edge + direction * (pleatGap * 0.5);
                 direction < 0 ? x > limit : x < limit;
                 x += direction * pleatGap)
            {
                context.DrawLine(shade ? _pleatShade : _pleatLight,
                    new Point(x, rect.Top + 3), new Point(x, rect.Bottom - 2));
                shade = !shade;
            }

            // 顶部收褶处压深一点，底部留一道卷边
            context.DrawLine(_gatherPen, new Point(rect.Left + 1, rect.Top + 4.5),
                new Point(rect.Right - 1, rect.Top + 4.5));
            context.DrawLine(_hemPen, new Point(rect.Left + 1, rect.Bottom - 1.2),
                new Point(rect.Right - 1, rect.Bottom - 1.2));

            // 靠窗中线那一侧加一道内阴影，两片合拢时有前后层次
            var edgeX = innerOnRight ? rect.Right - 0.8 : rect.Left + 0.8;
            context.DrawLine(_edgePen,
                new Point(edgeX, rect.Top + 2), new Point(edgeX, rect.Bottom - 1));
        }
    }

    private void SyncPalette()
    {
        _paletteReady = true;
        var light = ActualThemeVariant == ThemeVariant.Light;

        if (light)
        {
            _backdrop = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse("#EEF1F7"), 0),
                    new GradientStop(Color.Parse("#DCE3EE"), 1),
                },
            };
            _frame = new SolidColorBrush(Color.Parse("#C6CFDE"));
            _frameHi = new SolidColorBrush(Color.Parse("#B4BECE"));
            _glass = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse("#CFE0F5"), 0),
                    new GradientStop(Color.Parse("#A8C0DE"), 1),
                },
            };
            _glassLight = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.15),
                    new GradientStop(Color.FromArgb(0x40, 255, 255, 255), 0.5),
                    new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.85),
                },
            };
            _rod = new SolidColorBrush(Color.Parse("#AEB9C9"));
            _sill = new SolidColorBrush(Color.Parse("#D5DCE7"));
            _sillShade = new SolidColorBrush(Color.FromArgb(0x1F, 0x4A, 0x55, 0x68));
            _panel = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0xD8, 0xFF, 0xFF, 0xFF), 0),
                    new GradientStop(Color.FromArgb(0xA8, 0xFF, 0xFF, 0xFF), 0.6),
                    new GradientStop(Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF), 1),
                },
            };
            _sashPen = new Pen(new SolidColorBrush(Color.FromArgb(0x8C, 0xC6, 0xCF, 0xDE)), 1.4);
            _pleatLight = new Pen(new SolidColorBrush(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF)), 1.2);
            _pleatShade = new Pen(new SolidColorBrush(Color.FromArgb(0x22, 0x59, 0x6A, 0x82)), 1.6);
            _hemPen = new Pen(new SolidColorBrush(Color.FromArgb(0x33, 0x59, 0x6A, 0x82)), 1.2);
            _gatherPen = new Pen(new SolidColorBrush(Color.FromArgb(0x3D, 0x59, 0x6A, 0x82)), 1.1);
            _rodPen = new Pen(_rod, 2.6);
            _edgePen = new Pen(_gatherPen.Brush, 2.4);
        }
        else
        {
            _backdrop = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse("#1D2433"), 0),
                    new GradientStop(Color.Parse("#0F141D"), 1),
                },
            };
            _frame = new SolidColorBrush(Color.Parse("#2B3344"));
            _frameHi = new SolidColorBrush(Color.Parse("#465168"));
            _glass = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse("#2B3A58"), 0),
                    new GradientStop(Color.Parse("#151D2B"), 1),
                },
            };
            _glassLight = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0, 0x9F, 0xC2, 0xF0), 0.12),
                    new GradientStop(Color.FromArgb(0x24, 0x9F, 0xC2, 0xF0), 0.48),
                    new GradientStop(Color.FromArgb(0, 0x9F, 0xC2, 0xF0), 0.82),
                },
            };
            _rod = new SolidColorBrush(Color.Parse("#39445A"));
            _sill = new SolidColorBrush(Color.Parse("#333C50"));
            _sillShade = new SolidColorBrush(Color.FromArgb(0x52, 0x00, 0x00, 0x00));
            _panel = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0x46, 0xF4, 0xF0, 0xE6), 0),
                    new GradientStop(Color.FromArgb(0x2A, 0xF4, 0xF0, 0xE6), 0.6),
                    new GradientStop(Color.FromArgb(0x40, 0xF4, 0xF0, 0xE6), 1),
                },
            };
            _sashPen = new Pen(new SolidColorBrush(Color.FromArgb(0x9E, 0x2B, 0x33, 0x44)), 1.4);
            _pleatLight = new Pen(new SolidColorBrush(Color.FromArgb(0x3A, 0xFF, 0xFC, 0xF2)), 1.2);
            _pleatShade = new Pen(new SolidColorBrush(Color.FromArgb(0x26, 0x00, 0x00, 0x00)), 1.6);
            _hemPen = new Pen(new SolidColorBrush(Color.FromArgb(0x3D, 0x00, 0x00, 0x00)), 1.2);
            _gatherPen = new Pen(new SolidColorBrush(Color.FromArgb(0x45, 0x00, 0x00, 0x00)), 1.1);
            _rodPen = new Pen(_rod, 2.6);
            _edgePen = new Pen(_gatherPen.Brush, 2.4);
        }
    }
}
