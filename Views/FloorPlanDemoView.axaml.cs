using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MiHomeHub.Controls;
using MiHomeHub.FloorPlan;
using MiHomeHub.Services;
using Path = Avalonia.Controls.Shapes.Path;

namespace MiHomeHub.Views;

/// <summary>
/// 2.5D 户型总览：一套静态样张 + 可点设备 + 氛围切换。
/// 渲染走 Skia 离屏位图，设备圆点 / 房间名走 Avalonia 原生浮层，避免 WebView 的 airspace 问题。
/// 它现在是主界面里的一屏（不是独立窗口），进退与「编辑户型」都交给外层的户型工作区。
/// </summary>
public partial class FloorPlanDemoView : UserControl
{
    private FloorPlanScene _scene = FloorPlanDocument.LoadDefault().ToScene();

    // 当前方案：null 表示「默认户型」（%APPDATA%\Feiyu\MiHomeHub\floorplan.json），
    // 否则是方案目录里那个 json 的文件名。选中记进 app.json，下次启动、点「编辑」都还是这套。
    private string? _planName;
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

    // ---------------------------------------------------------------------
    // 拖拽旋转：横向位移连续换算成方位角，跟手转；松手带着甩动速度滑一小段，
    // 再顺着惯性慢慢收进最近的正方位，不会一撒手就急停。
    // 拖动中会经过 45° 这类中间角，那时有一组墙正好与视线平行、看着变细，
    // 这是 2:1 等距投影的固有现象；适屏与立面选取已经做过旋转不变处理，
    // 所以中间角只会「变薄」，不会再出现整栋房子胀缩、滑动、翻面。
    // ---------------------------------------------------------------------
    private const double RotateDegPerPixel = 0.38;   // 横向滑 1000px 约转 380°
    private const double RotateStartThreshold = 8;   // 和「点一下」的容差同一档
    private const double RotateVelocityProjectionMs = 80;   // 松手时按这段时间把甩动速度折成「还会多转的角度」
    private const double RotateVelocityMax = 0.5;    // deg/ms，甩得再快也封顶，免得一下转过头
    private bool _rotatePending;                     // 已按下，还没判断是点击还是拖
    private bool _rotating;
    private Point _rotateOrigin;
    private double _rotateStartTarget;

    // 松手缓冲：拖动时逐帧记角速度，松手接着这个速度滑一段，再慢慢收进最近的正方位
    private DateTime _rotateSampleAt;
    private double _rotateSampleAngle;
    private double _rotateVelocity;                  // deg/ms，正负与 _angle 同向
    private bool _settling;                          // 松手后的滑停动画（走轻量重绘）
    private double _settleSlope;                     // 滑停曲线的归一化初速（0~3）

    // 拖动期间的轻浮层：只挪已有圆点和标签，不重建控件、不画光晕，帧率才跟得上手
    private bool _lightOverlay;
    private readonly List<(Border Pill, FloorPlanRoomLabel Label)> _labelRefs = new();

    // 触屏：单指 = 左键（拖动旋转 / 点房间聚焦，天然可用）；双指捏合 = 缩放。
    // 第二根手指按下时取消单指旋转，按两指间距比例换算缩放；捏合结束后剩下的那根手指不再触发旋转。
    private readonly Dictionary<int, Point> _touches = new();
    private bool _pinching;
    private double _pinchStartDistance;
    private double _pinchStartZoom;

    /// <summary>点左上角「返回」：由外层决定退回哪一页。</summary>
    public event EventHandler? BackRequested;

    /// <summary>点顶栏「编辑户型」：外层把户型编辑器那一页推上来。</summary>
    public event EventHandler? EditRequested;

    /// <summary>当前是否铺着 3D 画布（预览位原地切换，不换页）。</summary>
    private bool _web3DOn;

    /// <summary>网页真实背景是否已经露出来（遮罩开始淡出）。加载中只铺网页底色，不叠暗角。</summary>
    private bool _webLoaded;

    /// <summary>
    /// 按 did 批量下发开关：点设备圆点时调用；一个点位可以绑多台真机。
    /// 为空表示当前环境接不到真机，圆点只切换画面状态。
    /// </summary>
    public Func<IReadOnlyList<string>, bool, Task<bool>>? DevicePowerController
    {
        get => _devicePowerController;
        set
        {
            _devicePowerController = value;
            if (_web3DView is not null) _web3DView.DevicePowerController = value;
        }
    }

    private Func<IReadOnlyList<string>, bool, Task<bool>>? _devicePowerController;

    /// <summary>回读真机当前开关态：打开 / 切回预览时把圆点对齐到设备实际状态。</summary>
    public Func<string, bool?>? DevicePowerState
    {
        get => _devicePowerState;
        set
        {
            _devicePowerState = value;
            if (_web3DView is not null) _web3DView.DevicePowerState = value;
        }
    }

    private Func<string, bool?>? _devicePowerState;

    private FloorPlanWebView? _web3DView;

    /// <summary>回读某一路窗帘电机的开合度 0–100；did + siid。</summary>
    public Func<string, int, int?>? CurtainPositionProvider { get; set; }

    /// <summary>按帘层下发窗帘电机：一个帘层可以有多台电机，动作 0 停 / 1 开 / 2 关。</summary>
    public Func<IReadOnlyList<CurtainMotorRef>, CurtainMotorAction, Task<bool>>? CurtainMotorController
    {
        get => _curtainMotorController;
        set
        {
            _curtainMotorController = value;
            if (_web3DView is not null) _web3DView.CurtainMotorController = value;
        }
    }

    private Func<IReadOnlyList<CurtainMotorRef>, CurtainMotorAction, Task<bool>>? _curtainMotorController;

    /// <summary>正在下发指令的点位：连点时忽略后一次，避免开关来回打架。</summary>
    private readonly HashSet<string> _pendingToggles = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingCurtains = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _curtainSyncTimer;
    private readonly DispatcherTimer _curtainAnimTimer;
    private DeviceSpec? _curtainPopupDevice;
    private bool _curtainAnimating;
    private int _curtainActionVersion;

    /// <summary>指令保护窗口：云端 current-position 常常十几秒还停在旧值，期间不拿旧值反推 UI。</summary>
    private const int CurtainCommandMaxMs = 60_000;

    /// <summary>
    /// 最短保护：MainViewModel 对窗帘有 20 秒本地乐观位置，
    /// 这段里回读的 100/0 可能只是本地值，24 秒后再认真机。
    /// </summary>
    private const int CurtainCommandHoldMs = 24_000;

    /// <summary>开 / 关动画时长：整段行程约 6 秒，暂停可随时打断。</summary>
    private const int CurtainAnimationMs = 6_000;

    public FloorPlanDemoView()
    {
        InitializeComponent();

        RestoreSavedPlan();
        RestoreTogglePrefs();

        _ceilingHeight = AppSettingsStore.FloorPlanCeiling;
        CeilSlider.Value = _ceilingHeight;
        CeilValueText.Text = $"{_ceilingHeight:0.00} m";
        _ceilingReady = true;

        _ceilTimer.Tick += (_, _) =>
        {
            _ceilTimer.Stop();
            _web3DView?.SetCeilingHeight(_ceilingHeight);
        };

        _animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _animTimer.Tick += OnAnimTick;

        _resizeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _resizeTimer.Tick += (_, _) =>
        {
            _resizeTimer.Stop();
            RenderScene();
        };

        // 窗帘开合度不是布尔量：后台轮询回填后，这里按固定节奏把 2.5D 帘面跟上，
        // 只在数值真的变了时重绘，拖动旋转期间不插队。
        _curtainSyncTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        _curtainSyncTimer.Tick += (_, _) => OnCurtainSyncTick();

        // 本地开合动画：33ms 一帧，帘子从当前开合度滑到目标值；真实电机继续在后台走。
        _curtainAnimTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _curtainAnimTimer.Tick += (_, _) => OnCurtainAnimationTick();

        // 变成可见的一页时再出图：隐藏期间尺寸是 0，画出来只会是一张空图
        Loaded += (_, _) =>
        {
            UpdateThemeText();
            _curtainSyncTimer.Start();
            if (AppSettingsStore.FloorPlanWeb3D)
            {
                // 上次留着 3D 画布：等布局把尺寸跑出来再铺回去
                RestoreWeb3DIfPreferred();
            }
            else
            {
                RenderScene();
            }
            StartCurtainAnimation();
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
        SceneHost.PointerCaptureLost += OnSceneCaptureLost;
        Unloaded += (_, _) =>
        {
            _curtainSyncTimer.Stop();
            _curtainAnimTimer.Stop();
            // 离开这一页就收回 3D 画布，免得原生子窗口压在别的页面上
            SetWeb3D(false, render: false);
            ReleaseRenderCache();
        };
    }

    /// <summary>
    /// 页面卸载 / 收起工作区：把当前 2.5D 大图和离屏缓存还给系统，
    /// 下次显示由 Refresh() / Loaded 按新尺寸重渲染。
    /// </summary>
    public void ReleaseRenderCache()
    {
        _resizeTimer.Stop();
        _animTimer.Stop();
        SceneImage.Source = null;   // 先摘掉引用，再释放它背后轮换的位图
        _renderResult = null;
        _renderer.ReleaseCaches();
    }

    /// <summary>每次切回本页都补一次：位置变了要重画，动画计时器也得在跑。</summary>
    public void Refresh()
    {
        UpdateThemeText();
        if (SyncBoundDeviceStates()) RefreshGlows();   // 切回来先对齐真机当前开关态
        RestoreWeb3DIfPreferred();
        RenderScene();
    }

    /// <summary>
    /// 偏好是 3D、但画布还没铺上（首次进页或被卸载收回过）：等布局把尺寸跑出来再铺回去。
    /// WebView2 是原生子窗口，拿 0 尺寸初始化会闪一下。
    /// </summary>
    private void RestoreWeb3DIfPreferred()
    {
        if (_web3DOn || !AppSettingsStore.FloorPlanWeb3D) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (IsEffectivelyVisible) SetWeb3D(true);
        }, DispatcherPriority.Loaded);
    }

    /// <summary>弹窗 / 拖动都要挂在真正的窗口上（本页只是窗口里的一屏）。</summary>
    private Window? HostWindow => TopLevel.GetTopLevel(this) as Window;

    private void OnBackPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        BackRequested?.Invoke(this, EventArgs.Empty);
    }

    private void RenderScene()
    {
        // 3D 画布正盖着 2.5D 位图：只维护顶栏那条背景，别花几百毫秒去画看不见的图
        if (_web3DOn)
        {
            UpdateTopBleed();
            return;
        }

        if (!RenderImage())
        {
            return;
        }

        BuildOverlay();
    }

    /// <summary>
    /// 只重画 Skia 位图，不碰 Avalonia 浮层。拖动旋转每帧都走这条轻路径：
    /// 浮层 30+ 个控件每帧重建会把手感拖成幻灯，点位另外用 SyncOverlayPositions 平移。
    /// </summary>
    private bool RenderImage() => RenderPose(_angle, SceneImage);

    /// <summary>按指定方位渲一张图，写进 target（SceneImage 或淡入层）。</summary>
    private bool RenderPose(double angle, Image target)
    {
        if (SceneHost.Bounds.Width < 80 || SceneHost.Bounds.Height < 80)
        {
            return false;
        }

        try
        {
            var scaling = VisualRoot?.RenderScaling ?? 1;
            var renderScale = Math.Clamp(scaling <= 0 ? 1d : scaling, 1d, 1.5d);
            // 拖动旋转 / 捏合时走降采样的快速出图：磨砂底图按 1/3 分辨率算，
            // 玻璃墙的模糊全程都在，帧率也还跟得上手；松手后的 RenderScene() 再出全分辨率版本。
            var result = _renderer.Render(
                _scene,
                SceneHost.Bounds.Size,
                renderScale,
                FloorPlanThemes.All[_themeIndex],
                angle,
                _zoom,
                _focusAnchor,
                _focusWeight,
                fast: _rotating || _pinching || _settling || _curtainAnimating,
                hideDoors: _hideDoors);

            _renderResult = result;
            target.Source = result.Image;
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            StatusText.Text = "渲染失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>拖动中的一帧：先出位图，再把圆点 / 房间标签挪到新投影位置。</summary>
    private void RenderRotatingFrame()
    {
        if (!RenderImage())
        {
            return;
        }

        SyncOverlayPositions();
    }

    /// <summary>只平移已有浮层元素；数量对不上（可见性中途变化）就退回完整重建。</summary>
    private void SyncOverlayPositions()
    {
        if (_renderResult is not { } result)
        {
            return;
        }

        var projector = result.Projector;
        foreach (var device in _scene.Devices)
        {
            if (!_markers.TryGetValue(device.Id, out var marker))
            {
                continue;
            }

            var position = projector.ProjectLogical(device.X, device.Y, MarkerZ(device));
            Canvas.SetLeft(marker.Root, position.X - 15);
            Canvas.SetTop(marker.Root, position.Y - 15);
        }

        if (result.RoomLabels.Count != _labelRefs.Count)
        {
            if (_showLabels)
            {
                BuildOverlay();   // 标签数量对不上（可见性中途变了），重建一版再继续
            }

            return;
        }

        if (!_showLabels)
        {
            return;
        }

        for (var i = 0; i < _labelRefs.Count; i++)
        {
            var label = result.RoomLabels[i];
            var (pill, _) = _labelRefs[i];
            Canvas.SetLeft(pill, label.Position.X - pill.DesiredSize.Width / 2);
            Canvas.SetTop(pill, label.Position.Y - pill.DesiredSize.Height / 2);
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
        GlowCanvas.IsVisible = !_lightOverlay;
        _markers.Clear();
        _labelRefs.Clear();

        // 聚焦房间的高亮描边：随聚焦权重淡入淡出
        if (!_lightOverlay && _focusRoom is { } focused && _focusWeight > 0.01)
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

        // 鼠标划过地板不再点亮整块房间：只有点房间名才聚焦，画面保持干净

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
                // 房间名是唯一的聚焦入口：点地板不选房间，只有点这块标签才会聚焦
                IsHitTestVisible = true,
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            var room = label.Room;
            if (room is not null)
            {
                pill.PointerPressed += (_, ev) =>
                {
                    ev.Handled = true;   // 别让这一下继续传给画布去转视角
                    if (ReferenceEquals(room, _focusRoom)) UnfocusRoom();
                    else FocusRoom(room);
                };
                ToolTip.SetTip(pill, $"点一下聚焦「{label.Name}」");
            }
            else
            {
                pill.IsHitTestVisible = false;   // 自由房间名只是文字，不拦截旋转 / 拖动
            }
            pill.Measure(Size.Infinity);
            Canvas.SetLeft(pill, label.Position.X - pill.DesiredSize.Width / 2);
            Canvas.SetTop(pill, label.Position.Y - pill.DesiredSize.Height / 2);
            OverlayCanvas.Children.Add(pill);
            _labelRefs.Add((pill, label));
        }

        if (_showDevices)
        {
            if (!_lightOverlay)
            {
                RefreshGlows();   // 灯光暖光池的椭圆不随旋转变形，拖动期间先收起
            }

            foreach (var device in _scene.Devices)
            {
                var position = result.Projector.ProjectLogical(device.X, device.Y, MarkerZ(device));
                var marker = CreateMarker(device);
                Canvas.SetLeft(marker.Root, position.X - 15);
                Canvas.SetTop(marker.Root, position.Y - 15);
                OverlayCanvas.Children.Add(marker.Root);
                _markers[device.Id] = marker;
            }
        }

        UpdateStatus();
    }

    /// <summary>点位图标与顶栏同一套 24 网格几何，整体 0.75 缩放：视觉最大约 15px，圆底托四周留 7.5px。</summary>
    private const double MarkerIconScale = 0.75;

    private MarkerRef CreateMarker(DeviceSpec device)
    {
        var icon = new Path
        {
            Width = 24,
            Height = 24,
            Stretch = Stretch.None,
            StrokeThickness = 1.8,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            Data = PreviewIcons.ForDevice(device.Icon),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            RenderTransform = new ScaleTransform(MarkerIconScale, MarkerIconScale),
            // 不设原点会按控件左上角缩放，图标会在圆点里整体偏左上，必须绕自身中心缩
            RenderTransformOrigin = RelativePoint.Center,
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

        // 双层窗帘在点位右上角挂一枚「2」角标，一眼能和单层窗帘区分开
        if (device.CurtainLayers.Count > 1)
        {
            grid.Children.Add(new Border
            {
                Width = 13,
                Height = 13,
                CornerRadius = new CornerRadius(6.5),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
                Margin = new Thickness(0, 1, 1, 0),
                Background = new SolidColorBrush(Color.Parse("#CC8E83F0")),
                BorderBrush = new SolidColorBrush(Color.Parse("#66FFFFFF")),
                BorderThickness = new Thickness(1),
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = "2",
                    FontSize = 8,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = Brushes.White,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
                }
            });
        }

        var bound = device.BoundDids is { Count: > 0 };
        var root = new Border
        {
            Child = grid,
            Cursor = new Cursor(bound ? StandardCursorType.Hand : StandardCursorType.Arrow)
        };
        root.Classes.Add("Marker");
        if (bound)
        {
            root.PointerPressed += (_, e) =>
            {
                e.Handled = true;
                if (device.CurtainLayers.Count > 1) ShowCurtainPopup(device, root);
                else ToggleDevice(device);
            };
        }
        else
        {
            // 未绑定真机：点位只是平面上的类型标识，点了没有任何动作；
            // 仍吃掉按下事件，避免点在图标上被画布当成空白处去转视角 / 取消聚焦。
            root.PointerPressed += (_, e) => e.Handled = true;
        }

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
        var bound = device.BoundDids is { Count: > 0 };
        // 没绑真机时点位没有名称：提示里退回类型名，读起来不空一截
        var displayName = string.IsNullOrWhiteSpace(device.Name) ? DeviceKindText(device.Icon) : device.Name;

        if (!bound)
        {
            // 未绑定真机：纯展示的占位图标，压暗一档、不带开关状态点，也不换强调色；
            // 点它不会有任何动作（点击处理在 CreateMarker 里已经拦掉）。
            marker.Root.Opacity = 0.55;
            marker.Dot.IsVisible = false;
            marker.Icon.Stroke = new SolidColorBrush(Color.Parse("#66FFFFFF"));
            marker.Root.BorderBrush = new SolidColorBrush(Color.Parse("#1FFFFFFF"));
            marker.Root.Background = new SolidColorBrush(Color.Parse("#40101824"));
            ToolTip.SetTip(marker.Root, $"{displayName} · 未绑定真机");
            return;
        }

        marker.Root.Opacity = 1;
        marker.Dot.IsVisible = true;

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

        if (device.CurtainLayers.Count > 0)
        {
            var layers = string.Join(" / ", device.CurtainLayers.Select(layer =>
            {
                var role = layer.Role == CurtainLayerRole.Sheer ? "纱帘" : "布帘";
                if (!layer.HasMotors) return $"{role} 未绑定";
                return layer.OpenPercent > 0 ? $"{role} {layer.OpenPercent}%" : $"{role} 关";
            }));
            ToolTip.SetTip(marker.Root, $"{displayName} · {layers}");
            return;
        }

        ToolTip.SetTip(marker.Root, $"{displayName} · {(on ? "开" : "关")} · 已绑定 {device.BoundDids!.Count} 台真机");
    }

    private static string DeviceKindText(DeviceIconKind kind) => kind switch
    {
        DeviceIconKind.Light => "灯",
        DeviceIconKind.Ac => "空调",
        DeviceIconKind.Curtain => "窗帘",
        DeviceIconKind.Camera => "摄像头",
        DeviceIconKind.BathHeater => "浴霸",
        DeviceIconKind.Fan => "风扇",
        DeviceIconKind.Switch => "开关",
        DeviceIconKind.Speaker => "音箱",
        DeviceIconKind.Sensor => "传感器",
        DeviceIconKind.Vacuum => "扫地机",
        _ => "设备"
    };

    private async void ToggleDevice(DeviceSpec device)
    {
        var bound = device.BoundDids ?? new List<string>();
        var displayName = string.IsNullOrWhiteSpace(device.Name) ? DeviceKindText(device.Icon) : device.Name;

        // 没绑真机的点位是纯展示：没有真实开关可下发，点它不切换任何状态
        if (bound.Count == 0)
        {
            StatusText.Text = $"「{displayName}」未绑定真机，不能控制";
            return;
        }

        // 上一次指令还没回：这次点按直接忽略，等结果回来再看圆点状态
        if (!_pendingToggles.Add(device.Id)) return;

        var target = ComputeToggleTarget(device);
        var singleLayer = device.CurtainLayers.Count == 1 ? device.CurtainLayers[0] : null;
        var singleBefore = singleLayer is null
            ? default
            : (
                OpenPercent: singleLayer.OpenPercent,
                TargetPercent: singleLayer.TargetPercent,
                IsOpen: singleLayer.IsOpen,
                CommandStartPercent: singleLayer.CommandStartPercent,
                CommandTarget: singleLayer.CommandTarget,
                CommandStartedMs: singleLayer.CommandStartedMs,
                CommandUntilMs: singleLayer.CommandUntilMs);

        device.IsOn = target;
        if (singleLayer is not null)
        {
            // 单层窗帘也走同一套本地动画和保护窗口，点圆点不要先跳过去再被云端拉回
            var now = Environment.TickCount64;
            singleLayer.CommandStartPercent = singleLayer.OpenPercent;
            singleLayer.CommandTarget = target ? 100 : 0;
            singleLayer.CommandStartedMs = now;
            singleLayer.CommandUntilMs = now + CurtainCommandMaxMs;
            singleLayer.TargetPercent = singleLayer.CommandTarget;
            singleLayer.IsOpen = target;
            StartCurtainAnimation();
            ApplyCurtainVisual(device);
        }
        else
        {
            ApplyDeviceVisual(device);
        }

        if (DevicePowerController is not { } controller)
        {
            device.IsOn = !target;
            if (singleLayer is not null)
            {
                singleLayer.OpenPercent = singleBefore.OpenPercent;
                singleLayer.TargetPercent = singleBefore.TargetPercent;
                singleLayer.IsOpen = singleBefore.IsOpen;
                singleLayer.CommandStartPercent = singleBefore.CommandStartPercent;
                singleLayer.CommandTarget = singleBefore.CommandTarget;
                singleLayer.CommandStartedMs = singleBefore.CommandStartedMs;
                singleLayer.CommandUntilMs = singleBefore.CommandUntilMs;
                ApplyCurtainVisual(device);
            }
            else
            {
                ApplyDeviceVisual(device);
            }
            StatusText.Text = "还没连上真机控制，先在编辑器里确认账号已登录";
            _pendingToggles.Remove(device.Id);
            return;
        }

        StatusText.Text = $"正在下发：{displayName} → {(target ? "开" : "关")}（{bound.Count} 台）";
        try
        {
            var ok = await controller(bound, target);

            // 不管成功还是部分失败，都按真机实际状态回填圆点，避免一台没执行成功就永远翻不回来
            SyncBoundDeviceStates();
            if (singleLayer is not null) ApplyCurtainVisual(device);
            else ApplyDeviceVisual(device);
            StatusText.Text = ok
                ? $"「{displayName}」已{(target ? "开" : "关")} · {bound.Count} 台真机"
                : $"「{displayName}」有设备未执行成功（可能离线），已按实际状态刷新";
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            SyncBoundDeviceStates();
            if (singleLayer is not null) ApplyCurtainVisual(device);
            else ApplyDeviceVisual(device);
            StatusText.Text = $"「{displayName}」控制失败：{ex.Message}";
        }
        finally
        {
            _pendingToggles.Remove(device.Id);
        }
    }

    /// <summary>双层窗帘的控制卡：布帘 / 纱帘两行，各自开、停、关，底部整帘全开全关。</summary>
    private void ShowCurtainPopup(DeviceSpec device, Control anchor)
    {
        _curtainPopupDevice = device;
        CurtainPopup.PlacementTarget = anchor;
        CurtainPopup.IsOpen = false;
        BuildCurtainPopup(device);
        CurtainPopup.IsOpen = true;
    }

    private void BuildCurtainPopup(DeviceSpec device)
    {
        CurtainPopupStack.Children.Clear();
        var displayName = string.IsNullOrWhiteSpace(device.Name) ? DeviceKindText(device.Icon) : device.Name;

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(new TextBlock
        {
            Text = displayName,
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#EEF1F6")),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis
        });
        var chip = new Border
        {
            Height = 18,
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(7, 0, 7, 0),
            Background = new SolidColorBrush(Color.Parse("#2E8E83F0")),
            BorderBrush = new SolidColorBrush(Color.Parse("#558E83F0")),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = "双层",
                FontSize = 9.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = new SolidColorBrush(Color.Parse("#C9C1FF")),
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            }
        };
        Grid.SetColumn(chip, 1);
        header.Children.Add(chip);
        CurtainPopupStack.Children.Add(header);

        CurtainPopupStack.Children.Add(new Border
        {
            Height = 1,
            Background = new SolidColorBrush(Color.Parse("#16FFFFFF"))
        });

        foreach (var layer in device.CurtainLayers)
            CurtainPopupStack.Children.Add(BuildCurtainPopupRow(device, layer));

        var footer = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            ColumnSpacing = 8
        };
        var allOpen = BuildPopupButton("全部打开", "open", () => _ = SendCurtainActionAsync(device, null, CurtainMotorAction.Open));
        var allClose = BuildPopupButton("全部关闭", "close", () => _ = SendCurtainActionAsync(device, null, CurtainMotorAction.Close));
        Grid.SetColumn(allOpen, 0);
        Grid.SetColumn(allClose, 1);
        footer.Children.Add(allOpen);
        footer.Children.Add(allClose);
        CurtainPopupStack.Children.Add(footer);
    }

    private Control BuildCurtainPopupRow(DeviceSpec device, CurtainLayerSpec layer)
    {
        var isSheer = layer.Role == CurtainLayerRole.Sheer;
        var role = isSheer ? "纱帘" : "布帘";
        var shown = layer.TargetPercent;
        var state = layer.HasMotors
            ? shown > 0 ? $"{shown}%" : "已合上"
            : "未绑定";

        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 8
        };
        row.Children.Add(new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(7),
            Background = new SolidColorBrush(Color.Parse(isSheer ? "#1A6FC7FF" : "#1A8E83F0")),
            Child = new TextBlock
            {
                Text = isSheer ? "纱" : "布",
                FontSize = 10,
                FontWeight = FontWeight.SemiBold,
                Foreground = new SolidColorBrush(Color.Parse(isSheer ? "#8FD6FF" : "#B9B0FF")),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            }
        });

        var text = new StackPanel { Spacing = 1, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = role,
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.Parse("#EEF1F6"))
        });
        text.Children.Add(new TextBlock
        {
            Text = state,
            FontSize = 9.5,
            Foreground = new SolidColorBrush(Color.Parse("#99A1B3"))
        });
        Grid.SetColumn(text, 1);
        row.Children.Add(text);

        var actions = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        actions.Children.Add(BuildLayerButton("开", "open", layer.HasMotors,
            () => _ = SendCurtainActionAsync(device, layer, CurtainMotorAction.Open)));
        actions.Children.Add(BuildLayerButton("停", "pause", layer.HasMotors,
            () => _ = SendCurtainActionAsync(device, layer, CurtainMotorAction.Pause)));
        actions.Children.Add(BuildLayerButton("关", "close", layer.HasMotors,
            () => _ = SendCurtainActionAsync(device, layer, CurtainMotorAction.Close)));
        Grid.SetColumn(actions, 2);
        row.Children.Add(actions);

        return row;
    }

    private Control BuildLayerButton(string text, string kind, bool enabled, Action click)
    {
        var color = kind switch
        {
            "open" => "#8FD6B0",
            "close" => "#FF9B8A",
            _ => "#C9CFDB"
        };
        var label = new TextBlock
        {
            Text = text,
            FontSize = 10,
            Foreground = new SolidColorBrush(Color.Parse(enabled ? color : "#55FFFFFF")),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        var button = new Border
        {
            Width = 28,
            Height = 24,
            CornerRadius = new CornerRadius(7),
            Background = new SolidColorBrush(Color.Parse("#0CFFFFFF")),
            BorderBrush = new SolidColorBrush(Color.Parse("#14FFFFFF")),
            BorderThickness = new Thickness(1),
            Opacity = enabled ? 1 : 0.45,
            Cursor = new Cursor(enabled ? StandardCursorType.Hand : StandardCursorType.Arrow),
            Child = label
        };
        if (enabled)
        {
            button.PointerEntered += (_, _) => button.Background = new SolidColorBrush(Color.Parse("#1CFFFFFF"));
            button.PointerExited += (_, _) => button.Background = new SolidColorBrush(Color.Parse("#0CFFFFFF"));
            button.PointerPressed += (_, e) =>
            {
                e.Handled = true;
                click();
            };
        }

        return button;
    }

    private Control BuildPopupButton(string text, string kind, Action click)
    {
        var color = kind == "open" ? "#8FD6B0" : "#FF9B8A";
        var button = new Border
        {
            Height = 30,
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.Parse("#0CFFFFFF")),
            BorderBrush = new SolidColorBrush(Color.Parse("#16FFFFFF")),
            BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 10.5,
                Foreground = new SolidColorBrush(Color.Parse(color)),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            }
        };
        button.PointerEntered += (_, _) => button.Background = new SolidColorBrush(Color.Parse("#1CFFFFFF"));
        button.PointerExited += (_, _) => button.Background = new SolidColorBrush(Color.Parse("#0CFFFFFF"));
        button.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            click();
        };
        return button;
    }

    /// <summary>当前每个窗帘点位的逐层开合度，3D 页面初始化和 900ms 同步共用。</summary>
    private IReadOnlyDictionary<string, Dictionary<string, int>> BuildCurtainStates()
    {
        var curtains = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        foreach (var device in _scene.Devices)
        {
            if (device.CurtainLayers.Count == 0) continue;
            var layers = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var layer in device.CurtainLayers)
            {
                var role = layer.Role == CurtainLayerRole.Sheer ? "Sheer" : "Blackout";
                layers[role] = Math.Clamp(layer.OpenPercent, 0, 100);
            }
            if (layers.Count > 0) curtains[device.Id] = layers;
        }
        return curtains;
    }

    /// <summary>
    /// 3D 控制卡传进来的帘层动作：找到同一台设备 / 同一层，走 2.5D 自己的
    /// SendCurtainActionAsync，开合度、暂停保护和弹窗状态就不会各算一套。
    /// </summary>
    private async Task OnWebCurtainActionRequested(
        string deviceId,
        string? role,
        CurtainMotorAction action)
    {
        var device = _scene.Devices.FirstOrDefault(d => d.Id == deviceId);
        if (device is null || device.CurtainLayers.Count == 0) return;

        CurtainLayerSpec? layer = null;
        if (!string.IsNullOrWhiteSpace(role))
        {
            layer = device.CurtainLayers.FirstOrDefault(l =>
                string.Equals(l.Role.ToString(), role, StringComparison.OrdinalIgnoreCase));
            if (layer is null) return;
        }

        await SendCurtainActionAsync(device, layer, action);
    }

    /// <summary>
    /// 下发一个帘层（layer 为 null = 整帘全部层）。开 / 关按 6 秒本地动画走，
    /// 暂停随时打断、停在当前画面；指令回包只做校准，不把画面瞬间拉回旧值。
    /// </summary>
    private async Task SendCurtainActionAsync(
        DeviceSpec device,
        CurtainLayerSpec? layer,
        CurtainMotorAction action)
    {
        var displayName = string.IsNullOrWhiteSpace(device.Name) ? DeviceKindText(device.Icon) : device.Name;
        var targets = layer is null
            ? device.CurtainLayers.Where(l => l.HasMotors).ToList()
            : new List<CurtainLayerSpec> { layer };
        var motors = targets.SelectMany(l => l.Motors).ToList();
        if (motors.Count == 0)
        {
            StatusText.Text = $"「{displayName}」还没有绑定窗帘电机";
            return;
        }

        var key = layer is null ? $"{device.Id}:all" : $"{device.Id}:{layer.Role}";
        // 暂停不排队：正在开 / 关时也要能立刻打断
        var tracked = action != CurtainMotorAction.Pause && _pendingCurtains.Add(key);
        if (action != CurtainMotorAction.Pause && !tracked) return;
        var actionVersion = ++_curtainActionVersion;

        var snapshot = targets.Select(l => (
            Layer: l,
            l.OpenPercent,
            l.TargetPercent,
            l.IsOpen,
            l.CommandStartPercent,
            l.CommandTarget,
            l.CommandStartedMs,
            l.CommandUntilMs,
            l.PauseHoldUntilMs)).ToList();

        if (action == CurtainMotorAction.Pause)
        {
            // 暂停：动画立刻停在当前画面位置；旧的开 / 关回包由 actionVersion 丢弃
            var now = Environment.TickCount64;
            foreach (var target in targets)
            {
                target.TargetPercent = target.OpenPercent;
                target.IsOpen = target.OpenPercent > 0;
                target.CommandTarget = -1;
                target.CommandUntilMs = 0;
                target.PauseHoldUntilMs = now + CurtainCommandHoldMs;
            }
            device.IsOn = device.CurtainLayers.Any(l => l.IsOpen);
            ApplyCurtainVisual(device);
            if (CurtainPopup.IsOpen) BuildCurtainPopup(device);
        }
        else
        {
            var now = Environment.TickCount64;
            var targetPercent = action == CurtainMotorAction.Open ? 100 : 0;
            foreach (var target in targets)
            {
                target.CommandStartPercent = target.OpenPercent;
                target.CommandTarget = targetPercent;
                target.CommandStartedMs = now;
                target.CommandUntilMs = now + CurtainCommandMaxMs;
                target.PauseHoldUntilMs = 0;
                target.TargetPercent = targetPercent;
                target.IsOpen = targetPercent > 0;
            }
            device.IsOn = device.CurtainLayers.Any(l => l.IsOpen);
            StartCurtainAnimation();
            ApplyCurtainVisual(device);
            if (CurtainPopup.IsOpen) BuildCurtainPopup(device);
        }

        if (CurtainMotorController is not { } controller)
        {
            // 暂停即使没连上控制，也保留停在当前画面；开 / 关则回滚乐观状态
            if (action != CurtainMotorAction.Pause)
            {
                foreach (var s in snapshot)
                {
                    s.Layer.OpenPercent = s.OpenPercent;
                    s.Layer.TargetPercent = s.TargetPercent;
                    s.Layer.IsOpen = s.IsOpen;
                    s.Layer.CommandStartPercent = s.CommandStartPercent;
                    s.Layer.CommandTarget = s.CommandTarget;
                    s.Layer.CommandStartedMs = s.CommandStartedMs;
                    s.Layer.CommandUntilMs = s.CommandUntilMs;
                    s.Layer.PauseHoldUntilMs = s.PauseHoldUntilMs;
                }
                device.IsOn = device.CurtainLayers.Any(l => l.IsOpen);
                ApplyCurtainVisual(device);
            }
            StatusText.Text = "还没连上真机控制，先在编辑器里确认账号已登录";
            if (tracked) _pendingCurtains.Remove(key);
            return;
        }

        var layerName = layer is null
            ? "整帘"
            : layer.Role == CurtainLayerRole.Sheer ? "纱帘" : "布帘";
        var actionName = action switch
        {
            CurtainMotorAction.Open => "打开",
            CurtainMotorAction.Close => "关闭",
            _ => "暂停"
        };
        StatusText.Text = $"正在下发：{displayName} · {layerName} → {actionName}";

        try
        {
            var ok = await controller(motors, action);
            // 等回包期间用户又点了暂停 / 开 / 关：这次回包已经过期，不能覆盖新状态
            if (actionVersion != _curtainActionVersion) return;

            SyncBoundDeviceStates();
            ApplyCurtainVisual(device);
            if (CurtainPopup.IsOpen) BuildCurtainPopup(device);
            StatusText.Text = ok
                ? $"「{displayName}」{layerName}已{actionName}"
                : $"「{displayName}」{layerName}有电机未执行成功，已按实际状态刷新";
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            if (actionVersion != _curtainActionVersion) return;
            SyncBoundDeviceStates();
            ApplyCurtainVisual(device);
            if (CurtainPopup.IsOpen) BuildCurtainPopup(device);
            StatusText.Text = $"「{displayName}」{layerName}控制失败：{ex.Message}";
        }
        finally
        {
            if (tracked) _pendingCurtains.Remove(key);
        }
    }

    private bool ComputeToggleTarget(DeviceSpec device)
    {
        if (device.BoundDids is { Count: > 0 } && DevicePowerState is { } read)
        {
            var known = false;
            var anyOn = false;
            foreach (var did in device.BoundDids)
            {
                if (read(did) is not bool on) continue;
                known = true;
                anyOn |= on;
            }
            if (known) return !anyOn;
        }
        return !device.IsOn;
    }

    /// <summary>圆点、光晕、位图三处一起跟着开关态换，避免出现只亮一半的中间态。</summary>
    private void ApplyDeviceVisual(DeviceSpec device)
    {
        if (_markers.TryGetValue(device.Id, out var marker)) UpdateMarker(marker);
        RefreshGlows();
        RenderScene();
    }

    /// <summary>
    /// 窗帘状态变化只重画位图和圆心：点位没挪，浮层不能重建，
    /// 否则正开着的窗帘弹层会失去锚点。
    /// </summary>
    private void ApplyCurtainVisual(DeviceSpec device)
    {
        if (_markers.TryGetValue(device.Id, out var marker)) UpdateMarker(marker);
        RenderImage();
    }

    /// <summary>
    /// 用真机当前状态校正圆点与帘层：打开预览、切回本页、编辑器推来新方案时调一次；
    /// 页面在前台时由 900ms 定时器持续对齐。返回是否有开合度变化。
    /// </summary>
    public bool SyncBoundDeviceStates()
    {
        var changed = false;
        foreach (var device in _scene.Devices)
        {
            // 窗帘点位按帘层读：布帘 / 纱帘各自一台（或几台）电机，各自开合度。
            if (device.CurtainLayers.Count > 0)
            {
                var anyOpen = false;
                foreach (var layer in device.CurtainLayers)
                {
                    var positions = new List<int>();
                    bool? anyOn = null;
                    foreach (var motor in layer.Motors)
                    {
                        if (CurtainPositionProvider?.Invoke(motor.Did, motor.Siid) is int pos)
                        {
                            positions.Add(pos);
                        }
                        else if (DevicePowerState?.Invoke(motor.Did) is bool on)
                        {
                            anyOn = (anyOn ?? false) || on;
                        }
                    }

                    int? target = positions.Count > 0
                        ? (int)Math.Round(positions.Average())
                        : anyOn is bool state ? state ? 100 : 0 : null;
                    if (target is int value && ApplyObservedCurtainPosition(layer, value))
                    {
                        changed = true;
                    }

                    anyOpen |= layer.IsOpen;
                }

                if (device.IsOn != anyOpen)
                {
                    device.IsOn = anyOpen;
                    changed = true;
                }

                continue;
            }

            var bound = device.BoundDids;
            if (bound is not { Count: > 0 }) continue;

            if (DevicePowerState is { } read)
            {
                bool? known = null;
                foreach (var did in bound)
                {
                    if (read(did) is not bool on) continue;
                    known = (known ?? false) || on;
                }
                if (known is bool state && state != device.IsOn)
                {
                    device.IsOn = state;
                    changed = true;
                }
            }
        }

        return changed;
    }

    /// <summary>
    /// 把一次真机回读落到目标值上。刚下发开 / 关后的保护窗口内，
    /// 如果读到的是指令前的旧位置（开帘仍读 0、关帘仍读 100），直接忽略，
    /// 避免云端晚到时把刚打开的帘子又拉回去。
    /// </summary>
    private bool ApplyObservedCurtainPosition(CurtainLayerSpec layer, int value)
    {
        var now = Environment.TickCount64;
        // 暂停后的保护：旧开 / 关的乐观位置可能晚到，别把刚停下的帘子重新拉走
        if (layer.PauseHoldUntilMs > now) return false;
        if (layer.PauseHoldUntilMs != 0) layer.PauseHoldUntilMs = 0;

        var commandActive = layer.CommandTarget >= 0 && layer.CommandUntilMs > now;
        if (commandActive)
        {
            // 前 24 秒不把任何回读当真：本地刚乐观回填的 100/0 和云端旧值长得一样
            if (now - layer.CommandStartedMs < CurtainCommandHoldMs)
            {
                return false;
            }

            var stale = layer.CommandTarget == 100
                ? value <= layer.CommandStartPercent + 1
                : value >= layer.CommandStartPercent - 1;
            if (stale)
            {
                // 云端还没跟上：保留本地指令目标，UI 不回跳
                return false;
            }

            if (Math.Abs(value - layer.CommandTarget) <= 2)
            {
                layer.CommandTarget = -1;
                layer.CommandUntilMs = 0;
            }
            else
            {
                // 真机已经在动但还没到终点：继续以指令目标为准，最多再等一小段
                layer.CommandUntilMs = Math.Min(
                    layer.CommandStartedMs + CurtainCommandMaxMs,
                    Math.Max(layer.CommandUntilMs, now + 8_000));
                return false;
            }
        }
        else
        {
            if (layer.CommandTarget >= 0)
            {
                layer.CommandTarget = -1;
                layer.CommandUntilMs = 0;
            }

            if (layer.TargetPercent == value && layer.OpenPercent == value)
            {
                return false;
            }
        }

        var changed = layer.TargetPercent != value;
        layer.TargetPercent = value;
        var open = layer.TargetPercent > 0;
        if (layer.IsOpen != open)
        {
            layer.IsOpen = open;
            changed = true;
        }

        if (changed || layer.OpenPercent != layer.TargetPercent) StartCurtainAnimation();
        return changed;
    }

    /// <summary>有帘层没到位时启动 33ms 动画定时器。</summary>
    private void StartCurtainAnimation()
    {
        if (!IsEffectivelyVisible) return;
        if (_curtainAnimTimer.IsEnabled) return;
        if (!_scene.Devices.SelectMany(d => d.CurtainLayers).Any(l => l.OpenPercent != l.TargetPercent)) return;
        _curtainAnimTimer.Start();
    }

    /// <summary>帘面从当前开合度滑向目标值；动画本身不重建成浮层，保住弹窗锚点。</summary>
    private void OnCurtainAnimationTick()
    {
        if (!IsEffectivelyVisible)
        {
            _curtainAnimTimer.Stop();
            return;
        }

        // 旋转 / 缩放的帧优先，帘子动画让路；松手后的同步 tick 会重新拉起来
        if (_rotating || _pinching || _settling)
        {
            _curtainAnimTimer.Stop();
            _curtainAnimating = false;
            return;
        }

        var changed = false;
        var moving = false;
        var now = Environment.TickCount64;
        foreach (var layer in _scene.Devices.SelectMany(d => d.CurtainLayers))
        {
            var target = layer.TargetPercent;
            var diff = target - layer.OpenPercent;
            if (diff == 0)
            {
                layer.AnimationStartMs = 0;
                continue;
            }

            if (layer.AnimationStartMs <= 0)
            {
                layer.AnimationFromPercent = layer.OpenPercent;
                layer.AnimationStartMs = now;
            }

            var t = Math.Clamp((now - layer.AnimationStartMs) / (double)CurtainAnimationMs, 0, 1);
            // 平滑起步、平滑收尾，但整段仍按 6 秒走完
            var eased = t * t * (3 - 2 * t);
            var value = (int)Math.Round(layer.AnimationFromPercent + (target - layer.AnimationFromPercent) * eased);
            if (t >= 1) value = target;

            if (value != layer.OpenPercent)
            {
                layer.OpenPercent = value;
                changed = true;
            }

            if (layer.OpenPercent != target) moving = true;
        }

        if (!changed && !moving)
        {
            var wasAnimating = _curtainAnimating;
            _curtainAnimating = false;
            _curtainAnimTimer.Stop();
            if (wasAnimating) RenderImage();
            return;
        }

        _curtainAnimating = true;
        if (changed) RenderImage();

        if (!moving)
        {
            _curtainAnimating = false;
            _curtainAnimTimer.Stop();
            // 最后一帧出全分辨率，并把弹层里的百分比补到新值
            RenderImage();
            if (CurtainPopup.IsOpen && _curtainPopupDevice is { } popupDevice)
            {
                BuildCurtainPopup(popupDevice);
            }
        }
    }

    /// <summary>定时把窗帘开合度同步到 2.5D；只在数值变化时重绘。</summary>
    private void OnCurtainSyncTick()
    {
        if (!IsEffectivelyVisible) return;
        if (_rotating || _settling || _lightOverlay) return;
        var changed = SyncBoundDeviceStates();
        // 3D 正开着：不管这次有没有变化，都把开关态和逐层开合度推过去。
        // 开合度是 3D 控制卡“暂停”后能停在原位的依据，不能只在状态变化时发。
        if (_web3DOn && _web3DView is not null)
        {
            var states = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var device in _scene.Devices)
            {
                if (device.BoundDids.Count == 0 && device.CurtainLayers.Count == 0) continue;
                states[device.Id] = device.IsOn;
            }
            _web3DView.PushStates(states);
            _web3DView.PushCurtainStates(BuildCurtainStates());
        }

        if (!changed)
        {
            StartCurtainAnimation();
            return;
        }

        foreach (var marker in _markers.Values) UpdateMarker(marker);
        if (CurtainPopup.IsOpen && _curtainPopupDevice is { } popupDevice) BuildCurtainPopup(popupDevice);
        // 只重画 Skia 位图：窗帘开合变化不动点位位置，重建成浮层会把弹窗锚点一起拆掉
        RenderImage();
    }

    /// <summary>
    /// 设备圆点的投影高度：设备自带的 Z 常常按真实层高给（灯 2.4m），
    /// 但 2.5D 是剖切到层高的视图，照原值画就会飘在墙顶上方。
    /// 统一收到层高最高处，圆点贴着墙顶走。
    /// </summary>
    private double MarkerZ(DeviceSpec device) =>
        _scene.WallHeight > 0.2 ? Math.Min(device.Z, _scene.WallHeight) : device.Z;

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
                        projector.ProjectLogical(device.X, device.Y, MarkerZ(device)),
                        160, 110, Color.Parse("#6FC7FF"), 0.30);
                    break;
                case DeviceIconKind.Camera:
                    AddGlowEllipse(
                        projector.ProjectLogical(device.X, device.Y, MarkerZ(device)),
                        80, 80, Color.Parse("#FF7A6B"), 0.18);
                    break;
                case DeviceIconKind.BathHeater:
                    AddGlowEllipse(
                        projector.ProjectLogical(device.X, device.Y, MarkerZ(device)),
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

    /// <summary>
    /// 顶部那条透明压板：铺在最底层，空白处按住就拖窗口、双击最大化；
    /// 返回胶囊 / 顶栏按钮画在它上一层，点它们不会被拖拽吃掉，也不会冒泡成「开始拖拽旋转」。
    /// </summary>
    private void OnDragBarPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2)
        {
            ToggleHostMaximize();
            return;
        }
        HostWindow?.BeginMoveDrag(e);
    }

    // ================= 窗口按钮（工作区盖住了主界面标题栏，这三颗在这里补回来） =================
    // 图标、尺寸、间距和主界面标题栏完全一致，走同一套 Button.WinBtn。

    private void OnMinClick(object? sender, RoutedEventArgs e)
    {
        if (HostWindow is { } window) window.WindowState = WindowState.Minimized;
    }

    private void OnMaxClick(object? sender, RoutedEventArgs e) => ToggleHostMaximize();

    // 这一颗「关闭」当返回用：退出预览、回到进入前的那一屏，不直接关软件
    private void OnCloseClick(object? sender, RoutedEventArgs e)
        => BackRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>最大化和主界面走同一套（自行铺满工作区）。</summary>
    private void ToggleHostMaximize()
    {
        if (HostWindow is MainWindow main) main.ToggleMaximize();
    }

    private void OnThemePressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _themeIndex = (_themeIndex + 1) % FloorPlanThemes.All.Count;
        UpdateThemeText();
        RenderScene();
        // 网页只有昼 / 夜两套：夜晚主题给 night，其余都给 day
        _web3DView?.SetNight(_themeIndex == 0);
    }

    private void OnToggleDevicesPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _showDevices = !_showDevices;
        SetToggleState(DevicesToggleBtn, _showDevices);
        SaveTogglePrefs();
        BuildOverlay();
        _web3DView?.SetDevicesVisible(_showDevices);
    }

    private void OnToggleLabelsPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _showLabels = !_showLabels;
        SetToggleState(LabelsToggleBtn, _showLabels);
        SaveTogglePrefs();
        BuildOverlay();
        _web3DView?.SetLabelsVisible(_showLabels);
    }

    /// <summary>墙体模糊：玻璃墙 / 门扇是否做磨砂，关掉后是干净平整的半透明面。</summary>
    private void OnToggleBlurPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        var on = !_scene.WallBlur;
        _wallBlur = on;
        _scene.WallBlur = on;
        AppSettingsStore.SetFloorPlanWallBlur(on);
        SetToggleState(BlurToggleBtn, on);
        RenderScene();
        StatusText.Text = on ? "墙体模糊已打开" : "墙体模糊已关闭";
    }

    /// <summary>显示门：选中时门扇装在门洞上；取消后把门扇收掉，门洞敞开，一眼能看进房间。</summary>
    private void OnToggleDoorsPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _hideDoors = !_hideDoors;
        SetToggleState(DoorsToggleBtn, !_hideDoors);
        SaveTogglePrefs();
        RenderScene();
        _web3DView?.SetDoorsVisible(!_hideDoors);
        StatusText.Text = _hideDoors ? "已隐藏门扇 · 门洞敞开" : "已显示门扇";
    }

    /// <summary>顶栏四个开关落进 app.json：下次打开总览还是这套看法。</summary>
    private void SaveTogglePrefs()
    {
        AppSettingsStore.SetFloorPlanToggles(_showDevices, _showLabels, !_hideDoors);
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

    /// <summary>换一个方位看全屋：从当前方位往前走一档 90°，走缓动。</summary>
    private void OnOrientPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _angleTarget = (Math.Floor(_angleTarget / 90) + 1) * 90;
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
        _settling = false;
        _lightOverlay = false;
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

            _settling = false;
            _lightOverlay = false;
            RenderScene();
            return;
        }

        // 松手滑停走「起步接住甩动、末段放慢」的曲线，其它缓动仍是原来的两端慢
        var k = _settling ? EaseOutWithSlope(t, _settleSlope) : EaseCubicInOut(t);
        _angle = Lerp(_animFromAngle, _angleTarget, k);
        _zoom = Lerp(_animFromZoom, _zoomTarget, k);
        _focusWeight = Lerp(_animFromWeight, _focusWeightTarget, k);

        if (_settling)
        {
            UpdateThemeText();
            RenderRotatingFrame();   // 滑停期间只重画位图 + 挪浮层，停稳再补完整磨砂
        }
        else
        {
            RenderScene();
        }
    }

    /// <summary>归一化滑停曲线：起步斜率接住松手时的甩动速度，末段自然放慢落到目标。</summary>
    private static double EaseOutWithSlope(double t, double slope)
    {
        var u = 1 - t;
        return slope * t * u * u + t * t * (3 - 2 * t);
    }

    private static double EaseCubicInOut(double t) =>
        t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;

    private static double Lerp(double a, double b, double k) => a + (b - a) * k;

    // ---------------------------------------------------------------------
    // 房间聚焦：只有点房间名标签才聚焦，点地板只负责取消聚焦，不再整块高亮
    // ---------------------------------------------------------------------

    // 顶部显示开关：设备控制圆点 / 房间名标签
    private bool _pressPending;
    private Point _pressOrigin;

    private bool _showDevices = true;
    private bool _showLabels = true;

    // 隐藏门扇：纯看图的开关，不写进方案；切方案、进编辑器再回来都保持当前选择
    private bool _hideDoors;

    // 墙体模糊：总览顶栏说了算，记进 app.json，下次打开还是这个状态
    private bool _wallBlur = true;

    // 3D 层高：墙体 / 家具按这个高度归一化，记进 app.json
    private double _ceilingHeight = 2.7;
    private bool _ceilingReady;
    private readonly DispatcherTimer _ceilTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };

    /// <summary>层高按钮：打开小滑杆；只影响 3D，2.5D 仍是 1.05m 的剖切视图。</summary>
    private void OnCeilPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        CeilValueText.Text = $"{_ceilingHeight:0.00} m";
        CeilPopup.IsOpen = !CeilPopup.IsOpen;
    }

    private void OnCeilValueChanged(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_ceilingReady) return;

        var value = Math.Round(CeilSlider.Value / 0.05) * 0.05;
        CeilValueText.Text = $"{value:0.00} m";
        if (Math.Abs(value - _ceilingHeight) < 0.001) return;

        _ceilingHeight = value;
        AppSettingsStore.SetFloorPlanCeiling(value);

        // 拖滑杆时按下去就重建太浪费，停手 180ms 再让 3D 重算一次
        _ceilTimer.Stop();
        _ceilTimer.Start();
    }

    private void OnSceneMoved(object? sender, PointerEventArgs e)
    {
        var pos = e.GetPosition(SceneHost);
        if (_touches.TryGetValue(e.Pointer.Id, out _))
        {
            _touches[e.Pointer.Id] = pos;
        }

        if (_pinching)
        {
            ApplyPinch();
            return;
        }

        if (_rotatePending)
        {
            if (!_rotating && Math.Abs(pos.X - _rotateOrigin.X) >= RotateStartThreshold)
            {
                BeginRotate();
            }

            if (_rotating)
            {
                DragRotate(pos);
                return;
            }
        }
    }

    private void OnScenePressed(object? sender, PointerPressedEventArgs e)
    {
        var touch = e.Pointer.Type == PointerType.Touch; // 鼠标 / 触控板笔势不走捏合分支
        var pos = e.GetPosition(SceneHost);

        if (touch)
        {
            _touches[e.Pointer.Id] = pos;
            if (_touches.Count >= 2)
            {
                BeginPinch();
                e.Pointer.Capture(SceneHost);
                e.Handled = true;
                return;
            }
        }

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        // 一次按下同时起两种手势：没越过阈值＝点一下（取消聚焦），越过了＝拖拽转视角
        _pressPending = true;
        _pressOrigin = pos;

        _rotatePending = true;
        _rotating = false;
        _rotateOrigin = pos;
        _rotateStartTarget = _angleTarget;

        // 抓住指针：拖到窗口外也继续转，松手事件一定回到 SceneHost
        e.Pointer.Capture(SceneHost);
        e.Handled = true;
    }

    /// <summary>越过阈值：停掉还在跑的缓动，切成跟手模式，浮层降到轻量。</summary>
    private void BeginRotate()
    {
        _rotating = true;
        _pressPending = false;      // 这一下不再可能算点击
        _animTimer.Stop();
        _settling = false;

        // 从「画面上正在显示的方位」起转：上一段缓动被打断时不能跳到它的终点
        _angleTarget = _angle;
        _rotateStartTarget = _angle;
        _rotateVelocity = 0;
        _rotateSampleAt = DateTime.UtcNow;
        _rotateSampleAngle = _angle;

        SceneHost.Cursor = new Cursor(StandardCursorType.SizeAll);
        // 光晕 / 高亮 / 暖光池是给静止画面配的装饰：拖动时每帧重投影代价高、还闪，
        // 先重建一版只含标签与圆点的浮层，松手再补回完整版。
        _lightOverlay = true;
        BuildOverlay();
    }

    /// <summary>
    /// 连续跟手旋转：横向位移直接换算成方位角增量，每帧重画位图并同步浮层。
    /// 同时按相邻两帧的角度差记下角速度，松手后交给 FinishRotate 滑停。
    /// </summary>
    private void DragRotate(Point pos)
    {
        // 往右拖，户型逆时针转（方位角增大）
        var next = _rotateStartTarget + (pos.X - _rotateOrigin.X) * RotateDegPerPixel;

        // 指针事件有时一帧来好几个，间隔太短的先攒着，隔 4ms 以上再算一次速度
        var now = DateTime.UtcNow;
        var dt = (now - _rotateSampleAt).TotalMilliseconds;
        if (dt >= 4)
        {
            var instant = (next - _rotateSampleAngle) / dt;
            _rotateVelocity = _rotateVelocity * 0.55 + instant * 0.45;
            _rotateSampleAt = now;
            _rotateSampleAngle = next;
        }

        _angle = _angleTarget = next;
        UpdateThemeText();
        RenderRotatingFrame();
    }

    /// <summary>第二根手指落下：取消单指旋转 / 点击，按当前两指间距与缩放起算。</summary>
    private void BeginPinch()
    {
        _pinching = true;
        _rotatePending = false;
        _pressPending = false;
        _animTimer.Stop();
        _settling = false;
        _angle = _angleTarget;
        _zoom = _zoomTarget;
        _lightOverlay = false;
        SceneHost.Cursor = Cursor.Default;

        _pinchStartDistance = Math.Max(1, TouchDistance());
        _pinchStartZoom = _zoomTarget;
    }

    /// <summary>捏合中：间距比例直接换算缩放，跟手不缓动，位图与浮层同步刷新。</summary>
    private void ApplyPinch()
    {
        var distance = TouchDistance();
        if (distance <= 1 || _pinchStartDistance <= 1)
        {
            return;
        }

        _zoomTarget = _zoom = Math.Clamp(_pinchStartZoom * distance / _pinchStartDistance, 1d, 2.6d);
        UpdateThemeText();
        RenderRotatingFrame();
    }

    private double TouchDistance()
    {
        if (_touches.Count < 2)
        {
            return 0;
        }

        var pts = _touches.Values.ToArray();
        var dx = pts[0].X - pts[1].X;
        var dy = pts[0].Y - pts[1].Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private void OnSceneReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_touches.Remove(e.Pointer.Id) && _pinching)
        {
            // 捏合结束：不到两根手指就停，剩下的手指也不再当旋转（_rotatePending 已清）；
            // 补一帧完整渲染，把拖动期间省掉的光晕 / 聚焦描边加回来
            if (_touches.Count < 2)
            {
                _pinching = false;
                RenderScene();
            }

            e.Pointer.Capture(null);
            e.Handled = true;
            return;
        }

        var wasRotating = _rotating;
        var wasPress = _pressPending;

        _rotatePending = false;
        _rotating = false;
        _pressPending = false;
        e.Pointer.Capture(null);
        SceneHost.Cursor = Cursor.Default;

        if (wasRotating)
        {
            FinishRotate();
            return;
        }

        if (!wasPress)
        {
            return;   // 这记抬起不是从本画面起的按下（捕获被系统收回等），别顺手改聚焦
        }

        var delta = e.GetPosition(SceneHost) - _pressOrigin;
        if (Math.Abs(delta.X) > 8 || Math.Abs(delta.Y) > 8) return;   // 晃了一下，不算点击

        // 点地板 / 空白：不聚焦、不高亮，只把已经聚焦的房间放回去
        if (_focusRoom is not null)
        {
            UnfocusRoom();
        }
    }

    /// <summary>
    /// 松手缓冲：先按甩动速度往前多转一段，再顺着惯性慢慢收进最近的正方位。
    /// 中间角度只是拖动时的即时反馈，2:1 等距投影停在正方位才最规整，墙也最完整。
    /// </summary>
    private void FinishRotate()
    {
        // 松手前已经停住不放的，残留速度按停顿时间衰减掉，不能一撒手又飞出去
        var idle = Math.Max(0, (DateTime.UtcNow - _rotateSampleAt).TotalMilliseconds);
        var velocity = Math.Clamp(
            _rotateVelocity * Math.Exp(-idle / 80.0),
            -RotateVelocityMax,
            RotateVelocityMax);

        // 落点 = 当前角度 + 惯性还会多转的一段，再吸到最近的正方位
        var snapped = Math.Round(
            (_angle + velocity * RotateVelocityProjectionMs) / 90,
            MidpointRounding.AwayFromZero) * 90;
        var distance = Math.Abs(snapped - _angle);

        if (distance < 0.5)
        {
            _settling = false;
            _lightOverlay = false;
            _angle = _angleTarget = snapped;
            UpdateThemeText();
            RenderScene();   // 补回悬停光晕 / 聚焦描边 / 灯光暖光池
            return;
        }

        // 只有速度朝着落点时才接惯性；反向甩动就从静止慢慢回正
        var speed = Math.Clamp(Math.Sign(snapped - _angle) * velocity, 0, RotateVelocityMax);
        var durationMs = Math.Clamp(5.0 * distance / Math.Max(speed, 0.10), 480, 1150);

        _angleTarget = snapped;
        UpdateThemeText();
        AnimateTo(TimeSpan.FromMilliseconds(durationMs));

        _settleSlope = Math.Clamp(speed * durationMs / distance, 0, 3);
        _settling = true;
        _lightOverlay = true;
    }

    private void OnSceneCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_touches.Remove(e.Pointer.Id) && _pinching && _touches.Count < 2)
        {
            _pinching = false;
        }

        if (!_rotatePending)
        {
            return;
        }

        var wasRotating = _rotating;
        _rotatePending = false;
        _rotating = false;
        _pressPending = false;
        SceneHost.Cursor = Cursor.Default;

        if (wasRotating)
        {
            FinishRotate();   // 同样收回到正方位，不留一个斜着的半截角度
            return;
        }

        _lightOverlay = false;
        RenderScene();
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
        // 未绑定真机的灯不参与批量开合：没有真实开关可下发，保持关闭，避免预览里亮起一片不存在的灯。
        var boundLights = lights.Where(d => d.BoundDids is { Count: > 0 }).ToList();
        var turnOn = boundLights.Any(d => !d.IsOn);
        foreach (var light in lights)
        {
            light.IsOn = light.BoundDids is { Count: > 0 } && turnOn;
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

    private void OnEditPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        // 编辑器现在是同一个工作区里的另一页：由外层把它推上来，返回时还回到这里
        EditRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnWeb3DPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        SetWeb3D(!_web3DOn);
        // 立方体是用户主动选的视图：记进偏好，下次打开总览默认还是这个状态
        // （页面卸载时被动收回的那次不写盘，不能把用户的选择抹掉）
        AppSettingsStore.SetFloorPlanWeb3D(_web3DOn);
    }

    /// <summary>
    /// 立方体开关：3D 画布直接铺在 2.5D 预览上（顶部让出顶栏），再点一次收回。
    /// </summary>
    private void SetWeb3D(bool on, bool render = true)
    {
        if (_web3DOn == on) return;
        _web3DOn = on;

        SetToggleState(Web3DBtn, on);
        SceneImage.IsVisible = !on;
        GlowCanvas.IsVisible = !on;
        OverlayCanvas.IsVisible = !on;

        if (on)
        {
            // 网页从遮罩开始加载：顶部让位区先只铺网页纯底色，等真实背景露出来再叠暗角
            _webLoaded = false;
            TopBleedImage.IsVisible = false;
            TopBleedImage.Opacity = 0;
            TopFade.IsVisible = false;
            UpdateTopBleed(animateBase: false);

            var web = EnsureWeb3D();
            web.SetNight(_themeIndex == 0);
            web.SetDevicesVisible(_showDevices);
            web.SetLabelsVisible(_showLabels);
            web.SetDoorsVisible(!_hideDoors);
            web.SetCeilingHeight(_ceilingHeight);
            web.OpenPlan(CurrentPlanName);
            web.IsVisible = true;
            // WebView2 原生子窗口挂上来的那一下，顶栏空白处容易留一两像素的旧像素，
            // 加载稳定后整块重绘两帧把它刷掉
            _ = RepaintAfterWebAsync();
        }
        else
        {
            if (_web3DView is not null) _web3DView.IsVisible = false;
            TopFade.IsVisible = true;
            TopBleedBase.IsVisible = false;
            TopBleedImage.IsVisible = false;
            TopBleedImage.Opacity = 0;
            if (render)
            {
                // 3D 期间换过方案时 2.5D 位图没跟着重绘：收回立方体时一次性补齐
                RenderScene();
                RefreshGlows();
            }
        }
    }

    private void OnWebLoading()
    {
        if (!_web3DOn) return;
        // 遮罩是瞬间顶满的：暗角立刻收起，只留网页底色，接缝处才不会闪一条深边
        _webLoaded = false;
        TopBleedImage.IsVisible = false;
        TopBleedImage.Opacity = 0;
        UpdateTopBleed(animateBase: false);
    }

    private void OnWebLoaded()
    {
        if (!_web3DOn) return;
        // 遮罩开始淡出：把暗角按同样的节奏叠回来，和网页真实背景一起显出来
        _webLoaded = true;
        // 遮罩开始淡出：底色从加载色过渡到真实 body 色，暗角同步淡入
        UpdateTopBleed(animateBase: true);
    }

    /// <summary>
    /// 把 3D 网页自己的夜色续到 96px 顶栏让位区：底色先铺满（加载中也对得上），
    /// 真实背景出来后叠上暗角。窗口尺寸 / 昼夜 / 方案切换都会重画这一条。
    /// </summary>
    private void UpdateTopBleed(bool animateBase = true)
    {
        if (!_web3DOn)
        {
            TopBleedBase.IsVisible = false;
            TopBleedImage.IsVisible = false;
            return;
        }

        var width = SceneHost.Bounds.Width;
        var height = SceneHost.Bounds.Height;
        if (width < 80 || height < FloorPlanWebBackdrop.TopInset + 80)
        {
            return;
        }

        var night = _themeIndex == 0;
        // 夜景加载遮罩是 #04060B，真实 body 顶边是 #010204；两者要跟着遮罩淡出一起换，
        // 否则顶栏底色和网页首行会差出一条线。白天两者都是 #31538B，不用动。
        var baseColor = night
            ? Color.Parse(_webLoaded ? "#010204" : "#04060B")
            : Color.Parse("#31538B");
        SetTopBleedBase(baseColor, animateBase && _webLoaded);
        TopBleedBase.IsVisible = true;

        if (!_webLoaded)
        {
            return;
        }

        var scaling = VisualRoot?.RenderScaling ?? 1;
        TopBleedImage.Source = FloorPlanWebBackdrop.Render(
            width, height - FloorPlanWebBackdrop.TopInset, night, scaling);
        TopBleedImage.IsVisible = true;
        if (TopBleedImage.Opacity < 1)
        {
            TopBleedImage.Opacity = 1;
        }
    }

    /// <summary>
    /// 顶栏底色单独一层：昼夜切换时按网页 body 的 0.45s 节奏过渡；
    /// 进入 3D / 加载遮罩顶上时直接换色，免得淡变过程中和页面的瞬间换色错拍。
    /// </summary>
    private void SetTopBleedBase(Color color, bool animate)
    {
        if (!animate)
        {
            var transitions = TopBleedBase.Transitions;
            TopBleedBase.Transitions = null;
            TopBleedBase.Background = new SolidColorBrush(color);
            TopBleedBase.Transitions = transitions;
            return;
        }

        TopBleedBase.Background = new SolidColorBrush(color);
    }

    /// <summary>
    /// 3D 画布按需创建：WebView2 子窗口一挂上视觉树就会初始化，
    /// 所以等真要显示时才建，免得页面刚打开就拿着空目录去初始化。
    /// </summary>
    private async Task RepaintAfterWebAsync()
    {
        await Task.Delay(1200);
        RepaintHard();

        await Task.Delay(1600);
        RepaintHard();
    }

    /// <summary>
    /// 3D 加载完把整块窗口连同原生子窗口一起重画一次：
    /// WebView2 挂上/收起时合成层会留下几个像素的旧像素，只刷 Avalonia 自己不够，
    /// 得让系统把子窗口也一起重画。
    /// </summary>
    private void RepaintHard()
    {
        if (_web3DView?.IsVisible != true) return;
        SceneHost.InvalidateVisual();
        InvalidateVisual();

        if (!OperatingSystem.IsWindows()) return;
        var handle = TopLevel.GetTopLevel(this)?.TryGetPlatformHandle();
        if (handle is null || handle.Handle == IntPtr.Zero) return;
        // RDW_INVALIDATE | RDW_ALLCHILDREN | RDW_UPDATENOW；不带 ERASE，免得闪一下
        RedrawWindow(handle.Handle, IntPtr.Zero, IntPtr.Zero, 0x0181);
    }

    [DllImport("user32.dll")]
    private static extern bool RedrawWindow(IntPtr hWnd, IntPtr update, IntPtr region, uint flags);

    private FloorPlanWebView EnsureWeb3D()
    {
        if (_web3DView is not null) return _web3DView;

        var view = new FloorPlanWebView
        {
            IsVisible = false,
            // 顶部让出顶栏那一整条（胶囊底边约 90，WebView2 是原生子窗口，会盖住它下沿抢点击）
            Margin = new Thickness(0, 96, 0, 0)
        };
        view.DevicePowerController = DevicePowerController;
        view.DevicePowerState = DevicePowerState;
        view.CurtainMotorController = CurtainMotorController;
        view.CurtainActionRequested = OnWebCurtainActionRequested;
        view.CurtainStateProvider = BuildCurtainStates;
        view.ViewLoading += (_, _) => OnWebLoading();
        view.ViewLoaded += (_, _) => OnWebLoaded();
        // 紧贴 2.5D 画面之上、设备点/房间名覆盖层之下
        SceneHost.Children.Insert(1, view);
        _web3DView = view;
        return view;
    }

    /// <summary>顶栏「方案」：弹出已保存方案列表，点一条就把当前视图原地换成那套户型。</summary>
    private void OnPlanSwitchPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        BuildPlanMenu();
        PlanPopup.IsOpen = PlanPopup.IsOpen != true;
    }

    private void BuildPlanMenu()
    {
        PlanPopupStack.Children.Clear();
        PlanPopupStack.Children.Add(PlanRow("默认户型", null));
        foreach (var (name, _) in FloorPlanDocument.ListPlans())
        {
            PlanPopupStack.Children.Add(PlanRow(name, name));
        }
    }

    private Control PlanRow(string label, string? planName)
    {
        var current = string.Equals(planName ?? "", _planName ?? "", StringComparison.Ordinal);
        var row = new Border
        {
            Padding = new Thickness(10, 7, 10, 7),
            CornerRadius = new CornerRadius(8),
            Cursor = new Cursor(StandardCursorType.Hand),
            Background = current ? new SolidColorBrush(Color.Parse("#2AA78BFA")) : Brushes.Transparent,
            Child = new TextBlock
            {
                Text = label,
                FontSize = 12.5,
                Foreground = current
                    ? new SolidColorBrush(Color.Parse("#FFEDE6FF"))
                    : new SolidColorBrush(Color.Parse("#D2FFFFFF"))
            }
        };
        row.PointerPressed += (_, ev) =>
        {
            ev.Handled = true;
            PlanPopup.IsOpen = false;
            SwitchPlan(planName);
        };
        return row;
    }

    /// <summary>
    /// 换方案：读 json → 转场景 → 沿用当前的模糊开关 → 原地重渲染。
    /// 视角（方位、缩放）保持不动，换方案只是把「房子」换掉，不该顺带把相机归零。
    /// </summary>
    private void SwitchPlan(string? planName)
    {
        try
        {
            var doc = planName is null
                ? FloorPlanDocument.LoadDefault()
                : FloorPlanDocument.Load(FloorPlanDocument.PlanPath(planName));
            _planName = planName;
            AppSettingsStore.SetFloorPlanPlan(planName ?? "");

            var scene = doc.ToScene();
            // 模糊是「怎么看」，不属于方案本身，切方案不该把它重置
            scene.WallBlur = _scene.WallBlur;
            // 3D 画布开着时由 ApplySceneCore 把新户型热推给网页；2.5D 位图原地重绘
            ApplySceneCore(scene, keepView: true);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"切换方案失败：{ex.Message}");
        }
    }

    /// <summary>当前看的是哪套方案（null = 默认户型）。编辑器进来时按它对齐。</summary>
    public string? CurrentPlanName => _planName;

    /// <summary>
    /// 编辑器那边换了方案：只更新「当前方案」这个身份与记忆，不动画面——
    /// 场景内容由 ApplyScene 同步，这里只保证下次启动、点「编辑」还是同一套。
    /// </summary>
    public void UsePlanName(string? planName)
    {
        var name = string.IsNullOrWhiteSpace(planName) ? null : planName.Trim();
        if (string.Equals(name, _planName, StringComparison.Ordinal)) return;
        _planName = name;
        AppSettingsStore.SetFloorPlanPlan(name ?? "");
    }

    /// <summary>启动时恢复上次选的方案；方案文件被删了就把记忆清回「默认户型」。</summary>
    private void RestoreSavedPlan()
    {
        var saved = AppSettingsStore.FloorPlanPlan;
        if (saved.Length == 0) return;

        var path = FloorPlanDocument.PlanPath(saved);
        if (!System.IO.File.Exists(path))
        {
            AppSettingsStore.SetFloorPlanPlan("");
            return;
        }
        try
        {
            _scene = FloorPlanDocument.Load(path).ToScene();
            _planName = saved;
        }
        catch
        {
            // 文件坏了就当没选过，回落默认户型
            AppSettingsStore.SetFloorPlanPlan("");
        }
    }

    /// <summary>启动时恢复顶栏四个开关：设备圆点、房间名、显示门、墙体模糊。</summary>
    private void RestoreTogglePrefs()
    {
        _showDevices = AppSettingsStore.FloorPlanShowDevices;
        _showLabels = AppSettingsStore.FloorPlanShowLabels;
        _hideDoors = !AppSettingsStore.FloorPlanShowDoors;
        // 没选过就跟随方案文件里的值
        _wallBlur = AppSettingsStore.FloorPlanWallBlur ?? _scene.WallBlur;
        _scene.WallBlur = _wallBlur;

        SetToggleState(DevicesToggleBtn, _showDevices);
        SetToggleState(LabelsToggleBtn, _showLabels);
        SetToggleState(DoorsToggleBtn, !_hideDoors);
        SetToggleState(BlurToggleBtn, _wallBlur);
    }

    /// <summary>编辑器点「2.5D 预览」推进来的场景：整体重置视角、浮层与灯光并重渲染。</summary>
    public void ApplyScene(FloorPlanScene scene) => ApplySceneCore(scene);

    /// <summary>
    /// 静默同步：编辑器里保存 / 自动保存时用这条，只把内容记下。
    /// 本页在后台，位图看不见也不该当场重绘，等切回来由 AdoptScene + Refresh 统一补一帧；
    /// 机位保留，不会被一次保存打回默认角度。
    /// </summary>
    public void ApplySceneIfOpen(FloorPlanScene scene)
        => ApplySceneCore(scene, keepView: true, render: false, notifyWeb: false);

    /// <summary>
    /// 从编辑器退回预览时接管最新内容：换数据、留机位，出图交给紧接着的一次 Refresh()。
    /// 3D 画布开着时直接热推给网页，不用等收回 2.5D。
    /// </summary>
    public void AdoptScene(FloorPlanScene scene)
        => ApplySceneCore(scene, keepView: true, render: false);

    /// <summary>
    /// 只换内容、不动窗口层级：切换方案、编辑器同步时走这条，总览开着就静默跟着换，
    /// 不能顺手把它 Show / Activate 出来。
    /// render=false 表示这一趟只记内容，出图交给调用方随后的一次 Refresh()；
    /// notifyWeb=false 表示 3D 画布那边先不推，等真正回到预览时再一次性热更新。
    /// </summary>
    private void ApplySceneCore(
        FloorPlanScene scene,
        bool keepView = false,
        bool render = true,
        bool notifyWeb = true)
    {
        // 墙体模糊是「怎么看」，由总览顶栏那个开关说了算（记在偏好里），不被方案文件里的旧值顶掉
        scene.WallBlur = _wallBlur;
        _scene = scene;
        _markers.Clear();
        CurtainPopup.IsOpen = false;
        _curtainPopupDevice = null;
        _curtainAnimTimer.Stop();
        _curtainAnimating = false;
        _curtainActionVersion++;
        _focusRoom = null;
        _focusAnchor = null;
        _focusWeight = 0;
        _focusWeightTarget = 0;
        if (!keepView)
        {
            _angle = 0;
            _angleTarget = 0;
            _zoom = 1;
            _zoomTarget = 1;
        }

        // 新方案进来时可能正拖着上一套：手势状态一起清掉，浮层恢复完整版
        _rotatePending = false;
        _rotating = false;
        _pressPending = false;
        _animTimer.Stop();
        _lightOverlay = false;

        // 开关状态：顶栏四个开关都是「看图偏好」，换方案保持用户自己的选择
        SetToggleState(DevicesToggleBtn, _showDevices);
        SetToggleState(LabelsToggleBtn, _showLabels);
        SetToggleState(DoorsToggleBtn, !_hideDoors);
        SetToggleState(BlurToggleBtn, _wallBlur);

        SyncBoundDeviceStates();
        UpdateStatus();
        UpdateThemeText();

        // 3D 网页画布正盖在 2.5D 位图上：新内容直接热推给网页重建，
        // 位图这会儿看不见，等收回到 2.5D 时再补一版。
        if (_web3DOn)
        {
            if (notifyWeb) _web3DView?.PushScene(scene);
            return;
        }

        // 这一趟只记内容：位图 / 浮层留给随后的一次 Refresh() 统一出图，避免同一帧连画两遍
        if (!render) return;

        BuildOverlay();
        RefreshGlows();
        RenderScene();
    }

    private sealed class MarkerRef
    {
        public required DeviceSpec Device { get; init; }
        public required Border Root { get; init; }
        public required Path Icon { get; init; }
        public required Ellipse Dot { get; init; }
    }
}
