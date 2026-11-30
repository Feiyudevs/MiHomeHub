using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using MiHomeHub.Controls;
using MiHomeHub.FloorPlan;
using Path = Avalonia.Controls.Shapes.Path;

namespace MiHomeHub.Views;

/// <summary>
/// 2.5D 户型总览试验窗：一套一居室静态样张 + 可点设备 + 氛围切换。
/// 渲染走 Skia 离屏位图，设备圆点 / 房间名走 Avalonia 原生浮层，避免 WebView 的 airspace 问题。
/// </summary>
public partial class FloorPlanDemoWindow : CustomWindow
{
    private static FloorPlanDemoWindow? _instance;

    private FloorPlanScene _scene = FloorPlanDocument.LoadDefault().ToScene();
    private readonly FloorPlanRenderer _renderer = new();
    private readonly DispatcherTimer _resizeTimer;
    private readonly Dictionary<string, MarkerRef> _markers = new();

    private FloorPlanRenderResult? _renderResult;
    private int _themeIndex;

    // 方位与缩放的当前值 / 目标值：角度累计不回绕，动画期间渲染中间帧
    private double _angle;
    private double _angleTarget;
    private double _zoom = 1;
    private double _zoomTarget = 1;

    // 点房间聚焦：锚点是房间中心（世界坐标），权重 0~1 插值进投影
    private RoomSpec? _focusRoom;
    private (double X, double Y)? _focusAnchor;
    private double _focusWeight;
    private double _focusWeightTarget;

    private readonly DispatcherTimer _animTimer;
    private TimeSpan _animDuration = TimeSpan.FromMilliseconds(360);
    private DateTime _animStart;
    private double _animFromAngle;
    private double _animFromZoom;
    private double _animFromWeight;

    public FloorPlanDemoWindow()
    {
        InitializeComponent();

        _animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _animTimer.Tick += OnAnimTick;

        _resizeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _resizeTimer.Tick += (_, _) =>
        {
            _resizeTimer.Stop();
            RenderScene();
        };

        Opened += (_, _) =>
        {
            UpdateThemeText();
            RenderScene();
        };
        SceneHost.SizeChanged += (_, _) =>
        {
            _resizeTimer.Stop();
            _resizeTimer.Start();
        };
        SceneHost.PointerWheelChanged += OnSceneWheel;
        SceneHost.PointerPressed += OnScenePressed;
        SceneHost.PointerReleased += OnSceneReleased;
        SceneHost.PointerMoved += OnSceneMoved;
        SceneHost.PointerExited += OnSceneLeave;
        Closed += (_, _) =>
        {
            _resizeTimer.Stop();
            _animTimer.Stop();
        };

        RefreshSurfaceGeometry();
    }

    public static void ShowDemo(Window? owner)
    {
        if (_instance is { IsVisible: true } existing)
        {
            if (existing.WindowState == Avalonia.Controls.WindowState.Minimized)
            {
                existing.WindowState = Avalonia.Controls.WindowState.Normal;
            }

            existing.Activate();
            return;
        }

        var window = new FloorPlanDemoWindow();
        _instance = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_instance, window))
            {
                _instance = null;
            }
        };

        if (owner is not null)
        {
            window.Show(owner);
        }
        else
        {
            window.Show();
        }

        window.Activate();
    }

    protected override void OnSurfaceGeometryChanged()
    {
        if (SurfaceShadow is null || RootSurface is null || SurfaceClip is null)
        {
            return;
        }

        var margin = new Thickness(EffectiveShadowMargin);
        var radius = new CornerRadius(EffectiveCornerRadius);
        var innerRadius = new CornerRadius(Math.Max(0d, EffectiveCornerRadius - 1d));

        SurfaceShadow.Margin = margin;
        SurfaceShadow.CornerRadius = radius;
        SurfaceShadow.IsVisible = EffectiveShadowMargin > 0;

        RootSurface.Margin = margin;
        RootSurface.CornerRadius = radius;
        SurfaceClip.CornerRadius = innerRadius;
    }

    private void RenderScene()
    {
        if (SceneHost.Bounds.Width < 80 || SceneHost.Bounds.Height < 80)
        {
            return;
        }

        try
        {
            var renderScale = Math.Clamp(RenderScaling <= 0 ? 1d : RenderScaling, 1d, 1.5d);
            var result = _renderer.Render(
                _scene,
                SceneHost.Bounds.Size,
                renderScale,
                FloorPlanThemes.All[_themeIndex],
                _angle,
                _zoom,
                _focusAnchor,
                _focusWeight);

            _renderResult = result;
            SceneImage.Source = result.Image;
            BuildOverlay();
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            StatusText.Text = "渲染失败：" + ex.Message;
        }
    }

    private void BuildOverlay()
    {
        if (_renderResult is not { } result)
        {
            return;
        }

        OverlayCanvas.Children.Clear();
        GlowCanvas.Children.Clear();
        _markers.Clear();

        // 聚焦房间的高亮描边：随聚焦权重淡入淡出
        if (_focusRoom is { } focused && _focusWeight > 0.01)
        {
            var points = new Avalonia.Points();
            foreach (var q in focused.Polygon)
            {
                points.Add(result.Projector.ProjectLogical(q.X, q.Y, 0.02));
            }

            var highlight = new Polygon
            {
                Points = points,
                Fill = new SolidColorBrush(Color.FromArgb(0x2E, 0xFF, 0xC4, 0x6B)),
                Stroke = new SolidColorBrush(Color.Parse("#99FFC46B")),
                StrokeThickness = 1.6,
                Opacity = _focusWeight,
                IsHitTestVisible = false
            };
            OverlayCanvas.Children.Add(highlight);
        }

        // 悬停光晕：只在房间中心浮一团轻微白光，不再整块填充房间
        if (_hoverRoom is { } hovered && !ReferenceEquals(hovered, _focusRoom))
        {
            var hoverPts = hovered.Polygon
                .Select(q => result.Projector.ProjectLogical(q.X, q.Y, 0))
                .ToArray();
            var hx = hoverPts.Average(p => p.X);
            var hy = hoverPts.Average(p => p.Y);
            var hoverRadius = hoverPts.Max(p => Math.Sqrt(Math.Pow(p.X - hx, 2) + Math.Pow(p.Y - hy, 2)));
            AddGlowEllipse(new Point(hx, hy), hoverRadius * 2.1, hoverRadius * 1.75, Colors.White, 0.17);
        }

        foreach (var label in result.RoomLabels)
        {
            if (!_showLabels)
            {
                break;
            }

            var text = new TextBlock
            {
                Text = label.Name,
                FontSize = 10.5,
                Foreground = new SolidColorBrush(Color.Parse("#CCFFFFFF"))
            };
            var pill = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#4D0B1119")),
                BorderBrush = new SolidColorBrush(Color.Parse("#1AFFFFFF")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(6, 2),
                Child = text,
                IsHitTestVisible = false
            };
            pill.Measure(Size.Infinity);
            Canvas.SetLeft(pill, label.Position.X - pill.DesiredSize.Width / 2);
            Canvas.SetTop(pill, label.Position.Y - pill.DesiredSize.Height / 2);
            OverlayCanvas.Children.Add(pill);
        }

        if (_showDevices)
        {
            RefreshGlows();

            foreach (var device in _scene.Devices)
            {
                var position = result.Projector.ProjectLogical(device.X, device.Y, device.Z);
                var marker = CreateMarker(device);
                Canvas.SetLeft(marker.Root, position.X - 15);
                Canvas.SetTop(marker.Root, position.Y - 15);
                OverlayCanvas.Children.Add(marker.Root);
                _markers[device.Id] = marker;
            }
        }

        UpdateStatus();
    }

    private MarkerRef CreateMarker(DeviceSpec device)
    {
        var icon = new Path
        {
            Width = 14,
            Height = 14,
            Stretch = Avalonia.Media.Stretch.Uniform,
            StrokeThickness = 1.5,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            Data = StreamGeometry.Parse(DeviceIconPath(device.Icon)),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        var dot = new Ellipse
        {
            Width = 5,
            Height = 5,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 4, 4),
            IsHitTestVisible = false
        };
        var grid = new Grid();
        grid.Children.Add(icon);
        grid.Children.Add(dot);

        var root = new Border { Child = grid };
        root.Classes.Add("Marker");
        root.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            ToggleDevice(device);
        };

        var marker = new MarkerRef
        {
            Device = device,
            Root = root,
            Icon = icon,
            Dot = dot
        };
        UpdateMarker(marker);
        return marker;
    }

    private static void UpdateMarker(MarkerRef marker)
    {
        var device = marker.Device;
        var on = device.IsOn;
        var accent = device.Icon switch
        {
            DeviceIconKind.Light => Color.Parse("#FFC46B"),
            DeviceIconKind.Ac => Color.Parse("#6FC7FF"),
            DeviceIconKind.Camera => Color.Parse("#FF7A6B"),
            DeviceIconKind.BathHeater => Color.Parse("#FF9B6B"),
            _ => Color.Parse("#8FD6B0")
        };

        marker.Icon.Stroke = new SolidColorBrush(on ? accent : Color.Parse("#99FFFFFF"));
        marker.Dot.Fill = new SolidColorBrush(on ? accent : Color.Parse("#44FFFFFF"));
        marker.Root.BorderBrush = new SolidColorBrush(
            on
                ? Color.FromArgb(0x66, accent.R, accent.G, accent.B)
                : Color.Parse("#33FFFFFF"));
        marker.Root.Background = new SolidColorBrush(
            on ? Color.FromArgb(0x40, 0x1A, 0x17, 0x10) : Color.Parse("#66101824"));

        ToolTip.SetTip(marker.Root, $"{device.Name} · {(on ? "开" : "关")}");
    }

    private void ToggleDevice(DeviceSpec device)
    {
        device.IsOn = !device.IsOn;
        if (_markers.TryGetValue(device.Id, out var marker))
        {
            UpdateMarker(marker);
        }

        RefreshGlows();
        UpdateStatus();
        RenderScene(); // 灯光暖光池画在 Skia 层，开合要重渲染
    }

    private void RefreshGlows()
    {
        GlowCanvas.Children.Clear();
        if (_renderResult is not { } result)
        {
            return;
        }

        var projector = result.Projector;
        foreach (var device in _scene.Devices)
        {
            if (!device.IsOn)
            {
                continue;
            }

            switch (device.Icon)
            {
                case DeviceIconKind.Ac:
                    AddGlowEllipse(
                        projector.ProjectLogical(device.X, device.Y, device.Z),
                        160, 110, Color.Parse("#6FC7FF"), 0.30);
                    break;
                case DeviceIconKind.Camera:
                    AddGlowEllipse(
                        projector.ProjectLogical(device.X, device.Y, device.Z),
                        80, 80, Color.Parse("#FF7A6B"), 0.18);
                    break;
                case DeviceIconKind.BathHeater:
                    AddGlowEllipse(
                        projector.ProjectLogical(device.X, device.Y, device.Z),
                        150, 100, Color.Parse("#FF9B6B"), 0.24);
                    break;
            }
        }
    }

    private void AddGlowEllipse(
        Point center,
        double width,
        double height,
        Color color,
        double strength)
    {
        var brush = new RadialGradientBrush
        {
            Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.5, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative)
        };
        brush.GradientStops.Add(new GradientStop(
            Color.FromArgb((byte)(255 * strength), color.R, color.G, color.B), 0));
        brush.GradientStops.Add(new GradientStop(
            Color.FromArgb((byte)(70 * strength), color.R, color.G, color.B), 0.55));
        brush.GradientStops.Add(new GradientStop(
            Color.FromArgb(0, color.R, color.G, color.B), 1));

        var ellipse = new Ellipse
        {
            Width = width,
            Height = height,
            Fill = brush,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(ellipse, center.X - width / 2);
        Canvas.SetTop(ellipse, center.Y - height / 2);
        GlowCanvas.Children.Add(ellipse);
    }

    private void UpdateStatus()
    {
        var lights = _scene.Devices.Count(d => d.Icon == DeviceIconKind.Light && d.IsOn);
        var acs = _scene.Devices.Where(d => d.Icon == DeviceIconKind.Ac).ToArray();
        var curtains = _scene.Devices.Where(d => d.Icon == DeviceIconKind.Curtain).ToArray();
        var bathHeaters = _scene.Devices.Where(d => d.Icon == DeviceIconKind.BathHeater).ToArray();
        var acText = acs.Length == 0
            ? "空调 0"
            : acs.Any(d => d.IsOn) ? $"空调 {acs.Count(d => d.IsOn)} 开" : "空调关";
        var curtainText = curtains.Any(d => d.IsOn) ? "窗帘开" : "窗帘合";
        var heaterText = bathHeaters.Length == 0
            ? null
            : bathHeaters.Any(d => d.IsOn) ? "浴霸开" : "浴霸关";
        StatusText.Text = string.IsNullOrEmpty(heaterText)
            ? $"{lights} 盏灯亮着 · {acText} · {curtainText}"
            : $"{lights} 盏灯亮着 · {acText} · {curtainText} · {heaterText}";
    }

    private void UpdateThemeText()
    {
        var angle = ((int)Math.Round(_angleTarget) % 360 + 360) % 360;
        var zoom = _zoomTarget > 1.01 ? $" · {Math.Round(_zoomTarget * 100):0}%" : string.Empty;
        // 未命名的过道/飘窗区不显示 id
        var roomText = _focusRoom is { } fr && !string.Equals(fr.Name, fr.Id, StringComparison.Ordinal)
            ? $" · {fr.Name}"
            : string.Empty;
        SubtitleText.Text = $"{FloorPlanThemes.All[_themeIndex].Name} · {_scene.Name} · 116㎡ · {angle}°{zoom}{roomText}";
    }

    private static string DeviceIconPath(DeviceIconKind kind) => kind switch
    {
        DeviceIconKind.Light =>
            "M12,3 A6,6 0 0 0 8,14 L8,16 H16 L16,14 A6,6 0 0 0 12,3 Z M9,19 H15 M10,21 H14",
        DeviceIconKind.Ac =>
            "M12,3 V21 M4,7.5 L20,16.5 M20,7.5 L4,16.5 M9,4 L12,6 L15,4 M9,20 L12,18 L15,20 M4,10 L6,12 L4,14 M20,10 L18,12 L20,14",
        DeviceIconKind.Curtain =>
            "M4,4 H20 V20 H4 Z M12,4 V20 M7,4 C6,8 6,16 7,20 M17,4 C18,8 18,16 17,20",
        DeviceIconKind.Camera =>
            "M4,7 H8 L10,5 H14 L16,7 H20 V19 H4 Z M12,9 A3.2,3.2 0 1 0 12.01,9",
        DeviceIconKind.BathHeater =>
            "M4,5 H20 V10 H4 Z M7,13 V17 M12,13 V19 M17,13 V17 M7,10 V12 M12,10 V12 M17,10 V12",
        _ => "M4,12 H20"
    };

    private void OnDragBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            WindowState = WindowState == Avalonia.Controls.WindowState.Maximized
                ? Avalonia.Controls.WindowState.Normal
                : Avalonia.Controls.WindowState.Maximized;
            return;
        }

        BeginMoveDrag(e);
    }

    private void OnThemePressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _themeIndex = (_themeIndex + 1) % FloorPlanThemes.All.Count;
        UpdateThemeText();
        RenderScene();
    }

    private void OnToggleDevicesPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _showDevices = !_showDevices;
        SetToggleState(DevicesToggleBtn, _showDevices);
        BuildOverlay();
    }

    private void OnToggleLabelsPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _showLabels = !_showLabels;
        SetToggleState(LabelsToggleBtn, _showLabels);
        BuildOverlay();
    }

    private static void SetToggleState(Border button, bool on)
    {
        if (on)
        {
            button.Classes.Add("on");
        }
        else
        {
            button.Classes.Remove("on");
        }
    }

    /// <summary>换一个方位看全屋：0/90/180/270 四个固定机位，带缓动过渡。</summary>
    private void OnOrientPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _angleTarget += 90;
        UpdateThemeText();
        AnimateTo();
    }

    private void OnZoomInPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        ZoomBy(1.22);
    }

    private void OnZoomOutPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        ZoomBy(1 / 1.22);
    }

    private void OnSceneWheel(object? sender, PointerWheelEventArgs e)
    {
        if (Math.Abs(e.Delta.Y) < 0.01)
        {
            return;
        }

        e.Handled = true;
        ZoomBy(e.Delta.Y > 0 ? 1.09 : 1 / 1.09, TimeSpan.FromMilliseconds(200));
    }

    private void ZoomBy(double factor, TimeSpan? duration = null)
    {
        var next = Math.Clamp(_zoomTarget * factor, 1d, 2.6d);
        if (Math.Abs(next - _zoomTarget) < 0.001)
        {
            return;
        }

        _zoomTarget = next;
        UpdateThemeText();
        AnimateTo(duration);
    }

    // ---------------------------------------------------------------------
    // 缓动动画：角度 / 缩放 / 聚焦权重逐帧插值，每帧重渲染
    // ---------------------------------------------------------------------

    private void AnimateTo(TimeSpan? duration = null)
    {
        _animFromAngle = _angle;
        _animFromZoom = _zoom;
        _animFromWeight = _focusWeight;
        _animDuration = duration ?? TimeSpan.FromMilliseconds(360);
        _animStart = DateTime.UtcNow;
        _animTimer.Stop();
        _animTimer.Start();
    }

    private void OnAnimTick(object? sender, EventArgs e)
    {
        var t = (DateTime.UtcNow - _animStart) / _animDuration;
        if (t >= 1)
        {
            _animTimer.Stop();
            _angle = _angleTarget;
            _zoom = _zoomTarget;
            _focusWeight = _focusWeightTarget;
            // 取消聚焦的动画结束后才丢锚点，动画期间投影还要靠它算位移
            if (_focusRoom is null && _focusWeightTarget == 0)
            {
                _focusAnchor = null;
            }
        }
        else
        {
            var k = EaseCubicInOut(t);
            _angle = Lerp(_animFromAngle, _angleTarget, k);
            _zoom = Lerp(_animFromZoom, _zoomTarget, k);
            _focusWeight = Lerp(_animFromWeight, _focusWeightTarget, k);
        }

        RenderScene();
    }

    private static double EaseCubicInOut(double t) =>
        t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;

    private static double Lerp(double a, double b, double k) => a + (b - a) * k;

    // ---------------------------------------------------------------------
    // 点房间聚焦：点空房间把该房间缓动推到画面中心，再点一次或点空白还原
    // ---------------------------------------------------------------------

    // 悬停高亮：轻微玻璃光晕标出当前所在房间
    private RoomSpec? _hoverRoom;

    // 顶部显示开关：设备控制圆点 / 房间名标签
    private bool _pressPending;
    private Point _pressOrigin;
    private RoomSpec? _pressRoom;

    private bool _showDevices = true;
    private bool _showLabels = true;

    private void OnSceneMoved(object? sender, PointerEventArgs e)
    {
        RoomSpec? hit = null;
        if (_renderResult is { } result)
        {
            hit = HitRoom(result, e.GetPosition(SceneHost));
        }

        if (!ReferenceEquals(hit, _hoverRoom))
        {
            _hoverRoom = hit;
            SceneHost.Cursor = hit is null
                ? Cursor.Default
                : new Cursor(StandardCursorType.Hand);
            BuildOverlay();
        }
    }

    private void OnSceneLeave(object? sender, PointerEventArgs e)
    {
        if (_hoverRoom is not null)
        {
            _hoverRoom = null;
            SceneHost.Cursor = Cursor.Default;
            BuildOverlay();
        }
    }

    private void OnScenePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        RoomSpec? hit = null;
        if (_renderResult is { } result)
        {
            hit = HitRoom(result, e.GetPosition(SceneHost));
        }

        if (hit is null)
        {
            if (_focusRoom is not null)
            {
                e.Handled = true;
                UnfocusRoom();
            }

            return;
        }

        e.Handled = true;
        // 只记录按下位置：真的“点一下”才切换房间，拖动看角度不触发聚焦
        _pressPending = true;
        _pressOrigin = e.GetPosition(SceneHost);
        _pressRoom = hit;
    }

    /// <summary>抬起时若几乎没移动，才把按下的房间聚焦/取消聚焦。</summary>
    private void OnSceneReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_pressPending) return;
        _pressPending = false;
        var room = _pressRoom;
        _pressRoom = null;
        if (room is null) return;

        var delta = e.GetPosition(SceneHost) - _pressOrigin;
        if (Math.Abs(delta.X) > 8 || Math.Abs(delta.Y) > 8) return;   // 拖拽旋转：忽略

        if (ReferenceEquals(room, _focusRoom))
        {
            UnfocusRoom();
        }
        else
        {
            FocusRoom(room);
        }
    }

    private RoomSpec? HitRoom(FloorPlanRenderResult result, Point pos)
    {
        foreach (var room in _scene.Rooms)
        {
            var pts = room.Polygon
                .Select(q => result.Projector.ProjectLogical(q.X, q.Y, 0))
                .ToArray();
            if (ContainsPoint(pts, pos))
            {
                return room;
            }
        }

        return null;
    }

    private static bool ContainsPoint(Point[] pts, Point p)
    {
        var inside = false;
        for (int i = 0, j = pts.Length - 1; i < pts.Length; j = i++)
        {
            var pi = pts[i];
            var pj = pts[j];
            if ((pi.Y > p.Y) != (pj.Y > p.Y) &&
                p.X < (pj.X - pi.X) * (p.Y - pi.Y) / (pj.Y - pi.Y) + pi.X)
            {
                inside = !inside;
            }
        }

        return inside;
    }

    private void FocusRoom(RoomSpec room)
    {
        _focusRoom = room;
        _focusAnchor = (room.Polygon.Average(q => q.X), room.Polygon.Average(q => q.Y));
        _focusWeightTarget = 1;
        _zoomTarget = Math.Max(_zoomTarget, 1.8);
        UpdateThemeText();
        AnimateTo();
    }

    private void UnfocusRoom()
    {
        _focusRoom = null;
        _focusWeightTarget = 0;
        _zoomTarget = 1;
        UpdateThemeText();
        AnimateTo();
    }

    private void OnLightsPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        var lights = _scene.Devices.Where(d => d.Icon == DeviceIconKind.Light).ToList();
        var turnOn = lights.Any(d => !d.IsOn);
        foreach (var light in lights)
        {
            light.IsOn = turnOn;
            if (_markers.TryGetValue(light.Id, out var marker))
            {
                UpdateMarker(marker);
            }
        }

        if (_showDevices)
        {
            RefreshGlows();
        }
        UpdateStatus();
        RenderScene(); // 灯光暖光池画在 Skia 层，开合要重渲染
    }

    private void OnMinPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        WindowState = Avalonia.Controls.WindowState.Minimized;
    }

    private void OnEditPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        FloorPlanEditorWindow.ShowEditor(this, ApplyScene);
    }

    /// <summary>编辑器推送新场景：整体重置视角、浮层与灯光并重渲染。</summary>
    public void ApplyScene(FloorPlanScene scene)
    {
        _scene = scene;
        _markers.Clear();
        _focusRoom = null;
        _focusAnchor = null;
        _focusWeight = 0;
        _focusWeightTarget = 0;
        _angle = 0;
        _angleTarget = 0;
        _zoom = 1;
        _zoomTarget = 1;
        BuildOverlay();
        RefreshGlows();
        UpdateStatus();
        UpdateThemeText();
        RenderScene();
        Activate();
    }

    private void OnClosePressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        Close();
    }

    private sealed class MarkerRef
    {
        public required DeviceSpec Device { get; init; }
        public required Border Root { get; init; }
        public required Path Icon { get; init; }
        public required Ellipse Dot { get; init; }
    }
}
