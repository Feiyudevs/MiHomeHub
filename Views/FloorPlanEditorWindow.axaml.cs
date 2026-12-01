// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MiHomeHub.Controls;
using MiHomeHub.FloorPlan;
using HA = Avalonia.Layout.HorizontalAlignment;
using VA = Avalonia.Layout.VerticalAlignment;
using MiHomeHub.Models;
using MiHomeHub.Services;
using SkiaSharp;

namespace MiHomeHub.Views;

/// <summary>
/// 户型编辑器：2D 俯视画布，支持导入底图描图、画房间 / 墙体、
/// 放家具与设备点位，保存为 JSON 并一键推给 2.5D 总览。
/// 坐标单位米；家具记录左上角，设备记录中心点（与场景模型一致）。
/// </summary>
public partial class FloorPlanEditorWindow : CustomWindow
{
    private FloorPlanDocument _doc;
    private string? _filePath;
    private Action<FloorPlanScene>? _onApply;
    private static WeakReference<FloorPlanEditorWindow>? _shared;
    private string _tool = "select";

    // ---------- 视图（逻辑像素） ----------
    private double _scale = 60;            // 像素 / 米
    private Point _pan = new(60, 60);      // 世界原点(0,0) 的像素位置
    private double _renderScale = 1;
    private bool _showGrid = true;
    private bool _fitted;

    // ---------- 拖拽状态 ----------
    private enum DragMode { None, Pan, DrawRoom, MoveItem, ResizeItem, MoveBase, DrawDoor, MoveWallVertex }
    private DragMode _drag = DragMode.None;
    private Point _lastPixel;
    private Point? _pointerMeters;   // 放置类工具的鼠标位置（画幽灵预览）
    private Point _drawFrom;
    private Point _drawTo;
    // 墙体连续画线：单击落点、段段相连，右键 / Esc 结束
    private bool _wallChain;
    private Point _wallLast;
    private Point _wallChainStart;
    private readonly List<Point> _wallChainPath = new();   // 本链已经落过的每个转角，撤销时按它后退
    private VertexDrag? _vertexDrag;                        // 按住墙体端点拖着走
    private bool _vertexPushed;
    private (string Type, int Index)? _selection;
    private (string Type, int Index, Point Start, double[] Orig)? _moving;
    private bool _movePushed;
    private (string Type, int Index, int Corner, double[] Orig)? _resizing;
    private bool _resizePushed;
    private Point? _calibA;           // 底图两点校准的第一个点（米）
    private bool _baseDragPushed;
    private bool _baseWidthGuard;

    // ---------- 底部状态提示 ----------
    private DispatcherTimer? _statusFlash;
    private bool _statusFlashing;

    // ---------- 底图 ----------
    private SKBitmap? _baseBitmap;

    // ---------- 历史 ----------
    private readonly List<string> _undoStack = new();
    private readonly List<string> _redoStack = new();
    private string? _propsBaseline;
    private bool _propsDirty;

    private static readonly SKTypeface TextFace = LoadFace();

    private static readonly (string Label, FurnitureKind Kind)[] FurnitureItems =
    {
        ("床", FurnitureKind.Bed),
        ("床头柜", FurnitureKind.Nightstand),
        ("斗柜", FurnitureKind.Dresser),
        ("沙发", FurnitureKind.Sofa),
        ("茶几", FurnitureKind.CoffeeTable),
        ("电视柜", FurnitureKind.TvCabinet),
        ("电视", FurnitureKind.Tv),
        ("地毯", FurnitureKind.Rug),
        ("餐桌", FurnitureKind.DiningTable),
        ("餐凳", FurnitureKind.Stool),
        ("椅子", FurnitureKind.Chair),
        ("橱柜", FurnitureKind.KitchenCounter),
        ("冰箱", FurnitureKind.Fridge),
        ("马桶", FurnitureKind.Toilet),
        ("洗手台", FurnitureKind.Vanity),
        ("镜面", FurnitureKind.Mirror),
        ("淋浴盘", FurnitureKind.Shower),
        ("洗衣机", FurnitureKind.WashingMachine),
        ("书桌", FurnitureKind.Desk),
        ("显示器", FurnitureKind.Monitor),
        ("书架", FurnitureKind.Bookshelf),
        ("落地灯", FurnitureKind.FloorLamp),
        ("台灯", FurnitureKind.TableLamp),
        ("吊灯", FurnitureKind.PendantLamp),
        ("挂机空调", FurnitureKind.AirConditioner),
        ("置物架", FurnitureKind.Shelf),
        ("挂画", FurnitureKind.WallArt),
        ("窗帘", FurnitureKind.Curtain)
    };

    private static readonly (string Label, DeviceIconKind Kind)[] DeviceItems =
    {
        ("灯", DeviceIconKind.Light),
        ("空调", DeviceIconKind.Ac),
        ("风扇", DeviceIconKind.Fan),
        ("摄像头", DeviceIconKind.Camera),
        ("窗帘机", DeviceIconKind.Curtain),
        ("扫地机", DeviceIconKind.Vacuum)
    };

    private static readonly (string Label, double W, double D, double H)[] FurnitureDefaults =
    {
        ("床", 1.5, 2.0, 0.55), ("床头柜", 0.4, 0.4, 0.5), ("斗柜", 0.5, 1.0, 0.8),
        ("沙发", 1.8, 0.85, 0.78), ("茶几", 0.95, 0.55, 0.38), ("电视柜", 1.45, 0.35, 0.45),
        ("电视", 1.1, 0.05, 0.62), ("地毯", 2.3, 1.75, 0.01), ("餐桌", 1.0, 0.7, 0.74),
        ("餐凳", 0.38, 0.38, 0.45), ("椅子", 0.42, 0.42, 0.48), ("橱柜", 1.75, 0.55, 0.9),
        ("冰箱", 0.5, 0.6, 1.75), ("马桶", 0.42, 0.62, 0.72), ("洗手台", 0.6, 0.5, 0.82),
        ("镜面", 0.5, 0.05, 0.9), ("淋浴盘", 0.85, 0.9, 0.06), ("洗衣机", 0.5, 0.55, 0.85),
        ("书桌", 0.85, 0.55, 0.74), ("显示器", 0.5, 0.05, 0.38), ("书架", 0.32, 1.1, 2.1),
        ("落地灯", 0.3, 0.3, 1.55), ("台灯", 0.16, 0.16, 0.3), ("吊灯", 0.36, 0.36, 0.18),
        ("挂机空调", 0.8, 0.18, 0.28), ("置物架", 1.5, 0.22, 0.04), ("挂画", 0.9, 0.04, 0.6),
        ("窗帘", 0.18, 0.06, 2.15)
    };

    private static readonly string[] FloorColors =
    {
        "#C9CED4", "#BFC5CC", "#D6D0C4", "#AAB7BD", "#8FA3B8", "#9AA8B5"
    };

    public FloorPlanEditorWindow(Action<FloorPlanScene>? onApply)
    {
        InitializeComponent();
        _onApply = onApply;
        _doc = FloorPlanDocument.LoadDefault();
        NormalizeOpeningSizes();

        BuildTypeGrids();
        RefreshPlans();
        BaseOpacitySlider.ValueChanged += (_, _) => OnBaseOpacityChanged();
        BaseWidthNum.ValueChanged += (_, _) => OnBaseWidthChanged();
        GridCheck.Checked += (_, _) => { _showGrid = true; RenderCanvas(); };
        GridCheck.Unchecked += (_, _) => { _showGrid = false; RenderCanvas(); };

        SelectTool("select");
        LoadBaseBitmap();
        UpdateStatus();
        UpdateGuide();
        ShowPalette(FurniturePalette);

        // 首帧必须主动出图：Image 没有 Source 时既看不见内容，也接不到点击（用户反馈「点画家具没反应」）
        Opened += (_, _) => FitIfNeeded(force: true);
        // 改窗尺寸只扩大可视范围：比例与平移保持不动，按新尺寸重画一张同比例的图
        CanvasHost.SizeChanged += (_, _) =>
        {
            FitIfNeeded();
            RenderCanvas();
        };
        ActualThemeVariantChanged += (_, _) => { RenderCanvas(); BuildTypeGrids(); };
        DoorWidthNum.ValueChanged += (_, _) => SyncDoorWidth();
        NormalizeWallHeights();
        NormalizeOpeningSizes();
    }

    private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2)
        {
            e.Handled = true;
            ToggleMaximize();
            return;
        }
        BeginMoveDrag(e);
    }

    private void OnMinPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        WindowState = Avalonia.Controls.WindowState.Minimized;
    }

    // ---------- 最大化 / 还原 ----------
    private bool _isMaximized;
    private bool _hasNormalBounds;
    private PixelPoint _normalPosition;
    private Size _normalSize;
    private PixelPoint _maximizedPosition;
    private Size _maximizedSize;

    private void OnMaxPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        ToggleMaximize();
    }

    private void ToggleMaximize()
    {
        if (_isMaximized) RestoreFromMaximize();
        else MaximizeToWorkArea();
    }

    /// <summary>
    /// 自行铺满工作区：系统 WindowState.Maximized 在无边框自绘窗上会把窗口撑出屏幕，
    /// 这里按工作区物理像素钉死尺寸，并同时收掉投影留白与圆角。
    /// </summary>
    private void MaximizeToWorkArea()
    {
        var screen = Screens.ScreenFromWindow(this)
                     ?? Screens.ScreenFromPoint(Position)
                     ?? Screens.Primary;
        if (screen is null) return;
        var work = screen.WorkingArea;
        if (work.Width <= 0 || work.Height <= 0) return;
        var scale = screen.Scaling <= 0 ? 1 : screen.Scaling;

        _normalPosition = Position;
        _normalSize = new Size(Width, Height);
        _hasNormalBounds = true;

        _isMaximized = true;
        ApplyWindowChromeNow();
        SetSurfaceMaximized(true);
        _maximizedPosition = work.Position;
        _maximizedSize = new Size(
            WindowSizeLimits.ClampWidth(work.Width / scale, MinWidth),
            WindowSizeLimits.ClampHeight(work.Height / scale, MinHeight));
        Position = _maximizedPosition;
        Width = _maximizedSize.Width;
        Height = _maximizedSize.Height;
        SetSurfaceBounds(work);
        Dispatcher.UIThread.Post(RenderCanvas, DispatcherPriority.Background);
    }

    private void RestoreFromMaximize()
    {
        ApplyWindowChromeNow();
        _isMaximized = false;
        if (_hasNormalBounds)
        {
            var w = WindowSizeLimits.ClampWidth(_normalSize.Width, MinWidth);
            var h = WindowSizeLimits.ClampHeight(_normalSize.Height, MinHeight);
            Position = _normalPosition;
            Width = w;
            Height = h;
            var scale = Screens.ScreenFromPoint(_normalPosition)?.Scaling ?? RenderScaling;
            if (scale <= 0) scale = 1;
            SetSurfaceBounds(new PixelRect(_normalPosition, new PixelSize(
                (int)Math.Round(w * scale), (int)Math.Round(h * scale))));
        }
        SetSurfaceMaximized(false);
        Dispatcher.UIThread.Post(RenderCanvas, DispatcherPriority.Background);
    }

    /// <summary>跟随最大化状态调整内容级留白与圆角（投影层与裁切层必须同步）。</summary>
    protected override void OnSurfaceGeometryChanged()
    {
        if (SurfaceShadow is null || RootSurface is null || SurfaceClip is null) return;
        var margin = new Thickness(EffectiveShadowMargin);
        var radius = new CornerRadius(EffectiveCornerRadius);
        var inner = new CornerRadius(Math.Max(0d, EffectiveCornerRadius - 1d));
        SurfaceShadow.Margin = margin;
        SurfaceShadow.CornerRadius = radius;
        SurfaceShadow.IsVisible = EffectiveShadowMargin > 0;
        RootSurface.Margin = margin;
        RootSurface.CornerRadius = radius;
        SurfaceClip.CornerRadius = inner;
    }

    private void OnClosePressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        Close();
    }

    /// <summary>打开编辑器；onApply 在点「2.5D 预览」时收到最新场景。</summary>
    public static void ShowEditor(Window? owner, Action<FloorPlanScene>? onApply = null)
    {
        // 复用已开的编辑器：再次点「编辑户型」只把它还原到前台，不另开一扇可能藏在后面的窗口
        FloorPlanEditorWindow? existing = null;
        _shared?.TryGetTarget(out existing);
        if (existing is not null)
        {
            if (onApply is not null) existing._onApply = onApply;
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Show();
            existing.Activate();
            return;
        }

        var win = new FloorPlanEditorWindow(onApply);
        _shared = new WeakReference<FloorPlanEditorWindow>(win);
        win.Closed += (_, _) => _shared = null;
        if (owner is not null) win.Show(owner);
        else win.Show();
    }

    // ================= 左侧面板 =================

    private FurnitureKind _furnitureKind = FurnitureKind.Bed;
    private DeviceIconKind _deviceIcon = DeviceIconKind.Light;
    private MijiaDevice? _pickedDevice;   // 从「我的设备」里挑中的真实设备
    private bool _doorMain = true;
    private bool _doorIsWindow;
    private bool _doorHingeAtEnd;
    private int _doorSide = 1;
    private FloorPlanDocument.WallDto? _selOpeningWall;
    private FloorPlanDocument.OpeningDto? _selOpening;
    private double _doorWidthMain = 1.0;
    private double _doorWidthInner = 0.82;
    private double _doorWidthWindow = 1.2;
    private bool _doorWidthGuard;
    // 门窗在墙上按住拖拽：起点 / 当前点到墙上的投影
    private FloorPlanDocument.WallDto? _doorDragWall;
    private double _doorDragA;
    private double _doorDragB;

    private FurnitureKind CurrentFurnitureKind => _furnitureKind;
    private DeviceIconKind CurrentDeviceKind => _deviceIcon;

    /// <summary>左侧面板的类型列表：竖排一行一个，名称在左、图标在右。</summary>
    private void BuildTypeGrids()
    {
        FurnitureGrid.Children.Clear();
        foreach (var (label, kind) in FurnitureItems)
        {
            FurnitureGrid.Children.Add(CreateTile(
                PlanIconRenderer.CreateFurniture(kind.ToString(), 40, IsLightTheme), label,
                kind == _furnitureKind,
                () =>
                {
                    _furnitureKind = kind;
                    _pickedDevice = null;
                    BuildTypeGrids();
                    SelectTool("furniture");
                }));
        }

        DeviceGrid.Children.Clear();
        var devices = DeviceCacheStore.Load();
        if (devices is { Count: > 0 })
        {
            // 只按「能一键开关」的常用品类分组，且每组只展示一台代表设备：
            // 灯不分吸顶 / 台灯，同类的第 2、3 台不再重复占列表
            var groups = new (string Name, Func<MijiaDevice, bool> Match)[]
            {
                ("灯具", d => d.IsLight),
                ("空调", d => d.IsAc),
                ("风扇", d => d.IsFan),
                ("摄像头", d => d.IsCamera),
                ("窗帘", d => d.IsCurtain),
                ("扫地机", IsRobotVacuum)
            };

            foreach (var group in groups)
            {
                var items = devices.Where(group.Match).ToList();
                if (items.Count == 0) continue;
                var device = items.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d.Name)) ?? items[0];
                var kind = DeviceKindOf(device);

                DeviceGrid.Children.Add(new TextBlock
                {
                    Classes = { "GroupLabel" },
                    Text = group.Name
                });
                DeviceGrid.Children.Add(CreateTile(
                    PlanIconRenderer.CreateDevice(kind.ToString(), 40, IsLightTheme),
                    group.Name,
                    _pickedDevice?.Did == device.Did,
                    () =>
                    {
                        _pickedDevice = device;
                        _deviceIcon = kind;
                        BuildTypeGrids();
                        SelectTool("device");
                    },
                    $"{device.Name} · {device.RoomName}"));
            }
        }

        // 没有登录/缓存时的兜底：给五个通用类型，仍可摆位
        if (DeviceGrid.Children.Count == 0)
        {
            foreach (var (label, kind) in DeviceItems)
            {
                DeviceGrid.Children.Add(CreateTile(
                    PlanIconRenderer.CreateDevice(kind.ToString(), 40, IsLightTheme), label,
                    _pickedDevice is null && kind == _deviceIcon,
                    () =>
                    {
                        _pickedDevice = null;
                        _deviceIcon = kind;
                        BuildTypeGrids();
                        SelectTool("device");
                    }));
            }
        }
    }

    private static bool IsRobotVacuum(MijiaDevice d)
    {
        var cat = (d.CategoryName ?? "").ToLowerInvariant();
        var name = (d.Name ?? "");
        return cat.Contains("vacuum") || cat.Contains("cleaner") || cat.Contains("robot")
               || name.Contains("扫地") || name.Contains("扫拖") || name.Contains("吸尘");
    }

    /// <summary>真实设备落到平面图用的图标大类。</summary>
    private static DeviceIconKind DeviceKindOf(MijiaDevice d)
    {
        if (d.IsLight) return DeviceIconKind.Light;
        if (d.IsAc) return DeviceIconKind.Ac;
        if (d.IsCurtain) return DeviceIconKind.Curtain;
        if (d.IsCamera) return DeviceIconKind.Camera;
        if (d.IsFan) return DeviceIconKind.Fan;
        if (IsRobotVacuum(d)) return DeviceIconKind.Vacuum;
        if (d.CategoryName == "bath-heater") return DeviceIconKind.BathHeater;
        if (d.CategoryName is "outlet" or "smart-outlet" or "switch" or "multi-switch" or "switch-button" or "scene-switch")
            return DeviceIconKind.Switch;
        if (d.CategoryName.Contains("speaker") || d.CategoryName.Contains("voice-assistant"))
            return DeviceIconKind.Speaker;
        if (d.CategoryName.Contains("sensor") || d.CategoryName.Contains("lock"))
            return DeviceIconKind.Sensor;
        return DeviceIconKind.Appliance;
    }

    private static double DeviceZOf(DeviceIconKind kind) => kind switch
    {
        DeviceIconKind.Light => 2.4,
        DeviceIconKind.Ac => 2.3,
        DeviceIconKind.Curtain => 1.9,
        DeviceIconKind.Camera => 2.3,
        DeviceIconKind.Speaker => 1.1,
        DeviceIconKind.Switch => 1.3,
        DeviceIconKind.Sensor => 1.2,
        DeviceIconKind.BathHeater => 2.1,
        DeviceIconKind.Vacuum => 0.12,
        _ => 2.4
    };

    private Border CreateTile(SKBitmap bitmap, string label, bool selected, Action onClick, string? tip = null)
    {
        var image = new Image
        {
            Source = ToAvaloniaBitmap(bitmap),
            Width = 28,
            Height = 28,
            Stretch = Stretch.Uniform,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        var text = new TextBlock
        {
            Text = label,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };

        var stack = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 0,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        stack.Children.Add(image);
        stack.Children.Add(text);

        var tile = new Border { Classes = { "Tile" }, Child = stack };
        if (selected) tile.Classes.Add("on");
        tile.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            onClick();
        };
        ToolTip.SetTip(tile, tip ?? label);
        return tile;
    }

    private static Bitmap ToAvaloniaBitmap(SKBitmap bitmap)
    {
        using var stream = new MemoryStream();
        using (var image = SKImage.FromBitmap(bitmap))
        using (var data = image.Encode(SKEncodedImageFormat.Png, 100))
        {
            data?.SaveTo(stream);
        }
        stream.Position = 0;
        return new Bitmap(stream);
    }

    private bool IsLightTheme => Application.Current?.ActualThemeVariant == ThemeVariant.Light;

    private void OnToolSelect(object? s, PointerPressedEventArgs e)
    {
        SelectTool("select");
        ClosePalettes();
    }

    private void OnToolRoom(object? s, PointerPressedEventArgs e)
    {
        SelectTool("room");
        ClosePalettes();
    }

    private void OnToolWall(object? s, PointerPressedEventArgs e)
    {
        SelectTool("wall");
        ClosePalettes();
    }

    private void OnToolFurniture(object? s, PointerPressedEventArgs e)
    {
        SelectTool("furniture");
        TogglePalette(FurniturePalette);
    }

    private void OnToolDevice(object? s, PointerPressedEventArgs e)
    {
        SelectTool("device");
        TogglePalette(DevicePalette);
    }

    private void OnToolDoor(object? s, PointerPressedEventArgs e)
    {
        SelectTool("door");
        TogglePalette(DoorPalette);
    }

    // ---------- 底部状态提示 ----------
    private void UpdateGuide()
    {
        if (StepHintText is null) return;  // 初始化前调用直接跳过
        DocTitleText.Text = $"{_doc.Name} · {_doc.Width:0.#}×{_doc.Depth:0.#} m";
        if (_statusFlashing) return;       // 临时消息展示中，等定时回到引导提示

        // 画墙模式下顶部已经有警示胶囊讲同一件事，这里留空，避免两处提示重复
        var text = _tool switch
        {
            "wall" => "",
            "door" => "把大门 / 室内门 / 窗户点到墙上，门会自动在墙上开洞并显示开启弧。",
            "furniture" => "从左侧家具库选一件放到画布；选中后拖四角可改宽深，右侧面板也能直接改数值。",
            "device" => "从左侧设备库选设备放到平面，右侧面板可选择所属房间，灯光类可勾选开启。",
            "room" => "在画布拖出一个范围，自动围成房间区域。",
            "select" => "左键点中物件可直接拖动，拖四角可改家具宽深；Delete 删除选中。",
            _ => GuessNextHint()
        };

        StepHintText.Text = text;
        StepHintText.Foreground = BrushOf("Text3Brush", "#99A1B3");
        if (StepHintChip is not null)
            StepHintChip.IsVisible = !string.IsNullOrEmpty(text);
    }

    /// <summary>按当前户型内容推断下一步该做什么，给一句兜底提示。</summary>
    private string GuessNextHint()
    {
        var hasDoor = _doc.Walls.Any(w => (w.Openings ?? new List<FloorPlanDocument.OpeningDto>())
            .Any(o => string.Equals(o.Kind, "Door", StringComparison.OrdinalIgnoreCase)));
        if (_baseBitmap is null && _doc.Walls.Count == 0)
            return "可先导入户型图作底图校准比例后照着描，没有底图也可以直接画墙。";
        if (_doc.Walls.Count == 0)
            return "单击落点连续画墙：点起点→点转角自动连线，靠近端点 / 交叉点吸附封口，右键 / Esc 结束。";
        if (!hasDoor)
            return "把大门 / 室内门点到墙上，门会自动在墙上开洞并显示开启弧。";
        if (_doc.Furniture.Count == 0)
            return "从家具库选一件放到画布；选中后拖四角可改宽深。";
        if (_doc.Devices.Count == 0)
            return "放置设备点位，右侧可选择所属房间，灯光类可勾选开启。";
        return "布局满意后点保存，2.5D 总览即时同步；也可打开 2.5D 预览检查。";
    }

    // ---------- 底图校准 / 拖动 ----------
    private void OnStartCalib(object? s, PointerPressedEventArgs e)
    {
        _calibA = null;
        SelectTool("calibrate");
        ClosePalettes();
        UpdateStatus("两点校准：先点底图上一段已知长度的起点，再点终点");
    }

    private void OnStartMoveBase(object? s, PointerPressedEventArgs e)
    {
        if (_baseBitmap is null)
        {
            UpdateStatus("先导入底图再拖动位置");
            return;
        }
        SelectTool("movebase");
        ClosePalettes();
        UpdateStatus("拖动底图：在画布上按住左键移动底图，右键仍是平移视图");
    }

    private void OnBaseWidthChanged()
    {
        if (_baseWidthGuard || _baseBitmap is null) return;
        var meters = (double)(BaseWidthNum.Value ?? (decimal)Math.Max(0.5, _doc.Width));
        if (meters < 0.5) return;
        if (Math.Abs(_doc.BaseImageScale - meters / _baseBitmap.Width) < 1e-6) return;
        PushHistory();
        _doc.BaseImageScale = meters / _baseBitmap.Width;
        RenderCanvas();
    }

    /// <summary>底图缩放变化时，保持第一个校准点不动。</summary>
    private void SetBaseScaleAnchored(Point anchorMeters, double newScale)
    {
        var old = Math.Max(1e-6, _doc.BaseImageScale);
        var k = newScale / old;
        _doc.BaseImageOffsetX = anchorMeters.X - (anchorMeters.X - _doc.BaseImageOffsetX) * k;
        _doc.BaseImageOffsetY = anchorMeters.Y - (anchorMeters.Y - _doc.BaseImageOffsetY) * k;
        _doc.BaseImageScale = newScale;
    }

    private async void CompleteCalibrationAsync(Point a, Point b)
    {
        var current = Math.Sqrt(Math.Pow(b.X - a.X, 2) + Math.Pow(b.Y - a.Y, 2));
        if (current < 0.05)
        {
            UpdateStatus("两点太近，重新点一次");
            _calibA = null;
            return;
        }
        var input = await PromptAsync("校准底图比例", "这段距离实际多少米？", $"{current:0.00}");
        var real = 0.0;
        try { real = double.Parse((input ?? "").Trim(), System.Globalization.CultureInfo.InvariantCulture); }
        catch { real = 0; }
        if (real <= 0.05)
        {
            UpdateStatus("已取消校准");
            _calibA = null;
            return;
        }
        PushHistory();
        var imgPixels = current / Math.Max(1e-6, _doc.BaseImageScale);
        SetBaseScaleAnchored(a, real / Math.Max(1, imgPixels));
        _calibA = null;
        SelectTool("select");
        SyncBaseWidthNum();
        RenderCanvas();
        UpdateStatus($"底图已按 {real:0.00} m 校准，比例 1:{1 / _doc.BaseImageScale:0.#}（像素→米）");
    }

    private void SyncBaseWidthNum()
    {
        if (_baseBitmap is null) return;
        _baseWidthGuard = true;
        BaseWidthNum.Value = (decimal)Math.Clamp(_baseBitmap.Width * _doc.BaseImageScale, 0.5, 200);
        _baseWidthGuard = false;
    }

    private void OnToggleBasePanel(object? s, PointerPressedEventArgs e)
        => TogglePalette(BaseImagePalette, BaseImageBtn);

    private void OnTogglePlanPanel(object? s, PointerPressedEventArgs e)
        => TogglePalette(PlanPalette, PlanBtn);

    private void OnPaletteClose(object? s, PointerPressedEventArgs e)
    {
        e.Handled = true;
        ClosePalettes();
    }

    private Border[] Palettes => [FurniturePalette, DevicePalette, DoorPalette, BaseImagePalette, PlanPalette];

    /// <summary>
    /// 侧栏常驻：一次只显示一块，再点同一个按钮也保持展开。
    /// 侧栏列宽固定，所以切换面板不会牵动画布尺寸，画面不会跳动。
    /// </summary>
    private void TogglePalette(Border palette, Border? trigger = null)
    {
        ShowPalette(palette);
        if (trigger is not null) SetToolOn(trigger, true);
    }

    /// <summary>只切换「哪一块显示」，永远保持有一块可见。</summary>
    private void ShowPalette(Border palette)
    {
        foreach (var p in Palettes) p.IsVisible = ReferenceEquals(p, palette);
        SetToolOn(BaseImageBtn, ReferenceEquals(palette, BaseImagePalette));
        SetToolOn(PlanBtn, ReferenceEquals(palette, PlanPalette));
    }

    /// <summary>侧栏常驻后不再收起；保留空实现，旧调用点照旧可用。</summary>
    private void ClosePalettes()
    {
    }

    private void OnDoorMain(object? s, PointerPressedEventArgs e)
    {
        _doorMain = true;
        _doorIsWindow = false;
        UpdateDoorButtons();
        SelectTool("door");
    }

    private void OnDoorInner(object? s, PointerPressedEventArgs e)
    {
        _doorMain = false;
        _doorIsWindow = false;
        UpdateDoorButtons();
        SelectTool("door");
    }

    private void OnDoorWindow(object? s, PointerPressedEventArgs e)
    {
        _doorMain = false;
        _doorIsWindow = true;
        UpdateDoorButtons();
        SelectTool("door");
    }

    private void UpdateDoorButtons()
    {
        SetToolOn(DoorMain, _doorMain);
        SetToolOn(DoorInner, !_doorMain && !_doorIsWindow);
        SetToolOn(DoorWindow, _doorIsWindow);
        SyncDoorWidthNum();
    }

    /// <summary>当前门窗类型的宽度（数值框是唯一入口，三种类型各自记住自己的值）。</summary>
    private double CurrentDoorWidth => Math.Min(DoorKindMax,
        _doorIsWindow ? _doorWidthWindow : _doorMain ? _doorWidthMain : _doorWidthInner);

    /// <summary>按类型给的宽度上限：大门 1.2m、室内门 1.0m、窗 2.2m。</summary>
    private double DoorKindMax => _doorIsWindow ? 2.2 : _doorMain ? 1.2 : 1.0;

    private void SyncDoorWidth()
    {
        if (_doorWidthGuard) return;
        var raw = DoorWidthNum.Value is { } v ? (double)v : 0.9;
        var value = Math.Clamp(raw, 0.4, DoorKindMax);
        if (_doorIsWindow) _doorWidthWindow = value;
        else if (_doorMain) _doorWidthMain = value;
        else _doorWidthInner = value;
        DoorWidthLabel.Text = $"宽度 {value:0.00} m";
        if (Math.Abs(raw - value) > 0.001)
        {
            _doorWidthGuard = true;
            DoorWidthNum.Value = (decimal)value;
            _doorWidthGuard = false;
        }
    }

    private void SyncDoorWidthNum()
    {
        _doorWidthGuard = true;
        DoorWidthNum.Maximum = (decimal)DoorKindMax;
        var w = Math.Clamp(CurrentDoorWidth, 0.4, DoorKindMax);
        DoorWidthNum.Value = (decimal)w;
        DoorWidthLabel.Text = $"宽度 {w:0.00} m";
        _doorWidthGuard = false;
    }

    private void SelectTool(string tool)
    {
        if (tool != "wall") EndWallChain();
        _tool = tool;
        SetToolOn(ToolSelect, tool == "select");
        SetToolOn(ToolRoom, tool == "room");
        SetToolOn(ToolWall, tool == "wall");
        SetToolOn(ToolFurniture, tool == "furniture");
        SetToolOn(ToolDevice, tool == "device");
        SetToolOn(ToolDoor, tool == "door");
        WallHintBar.IsVisible = tool == "wall";
        CanvasHost.Cursor = tool is "furniture" or "device" or "door" or "calibrate" or "movebase"
            ? new Cursor(StandardCursorType.Cross)
            : Cursor.Default;
        if (tool != "calibrate") _calibA = null;
        UpdateStatus();
    }

    private static void SetToolOn(Border btn, bool on)
    {
        if (on) btn.Classes.Add("on");
        else btn.Classes.Remove("on");
    }

    // ================= 文件操作 =================

    /// <summary>保存：已有方案就地覆盖；没命名过就先起名字存成方案。保存后立刻推给 2.5D 并刷新方案列表。</summary>
    private async void OnSave(object? s, PointerPressedEventArgs e)
    {
        if (_filePath is null)
        {
            await SaveAsNewPlanAsync();
            return;
        }
        await SaveToAsync(_filePath);
    }

    private async void OnSaveAs(object? s, PointerPressedEventArgs e)
    {
        await SaveAsNewPlanAsync();
    }

    private async System.Threading.Tasks.Task SaveAsNewPlanAsync()
    {
        var name = await PromptAsync("保存为新方案", "方案名称", string.IsNullOrWhiteSpace(_doc.Name) ? "新户型" : _doc.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        try
        {
            _doc.Name = name;
            _filePath = _doc.SaveAsPlan(name);
            RefreshPlans();
            PushToPreview();
            UpdateStatus($"已保存方案：{name}");
        }
        catch (Exception ex)
        {
            UpdateStatus($"保存失败：{ex.Message}");
        }
    }

    /// <summary>单个输入框的小弹窗。</summary>
    private async System.Threading.Tasks.Task<string?> PromptAsync(string title, string label, string initial)
    {
        var tcs = new System.Threading.Tasks.TaskCompletionSource<string?>();
        var dlg = new Window
        {
            Title = title,
            Width = 340,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false
        };
        var box = new TextBox { Text = initial, Watermark = label };
        var ok = new Button { Content = "确定", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        var cancel = new Button { Content = "取消", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        var buttons = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        var panel = new StackPanel { Spacing = 10, Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = label });
        panel.Children.Add(box);
        panel.Children.Add(buttons);
        dlg.Content = panel;

        ok.Click += (_, _) => { tcs.TrySetResult(box.Text); dlg.Close(); };
        cancel.Click += (_, _) => { tcs.TrySetResult(null); dlg.Close(); };
        box.KeyDown += (_, ev) =>
        {
            if (ev.Key == Key.Enter) { tcs.TrySetResult(box.Text); dlg.Close(); }
        };
        dlg.Closed += (_, _) => tcs.TrySetResult(null);
        await dlg.ShowDialog(this);
        return await tcs.Task;
    }

    /// <summary>我的方案列表：点一行就切换过去。</summary>
    private void RefreshPlans()
    {
        PlanList.Children.Clear();
        var plans = FloorPlanDocument.ListPlans();
        if (plans.Count == 0)
        {
            PlanList.Children.Add(new TextBlock
            {
                Text = "还没有保存过方案",
                FontSize = 11.5,
                Foreground = BrushOf("Text3Brush", "#646C7E"),
                Margin = new Thickness(2, 2, 0, 2)
            });
            return;
        }

        foreach (var (name, path) in plans)
        {
            var isCurrent = string.Equals(path, _filePath, StringComparison.OrdinalIgnoreCase);
            var label = new TextBlock
            {
                Text = name,
                FontSize = 12.5,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Foreground = BrushOf(isCurrent ? "AccentBrush" : "TextBrush", isCurrent ? "#83F0FF" : "#EEF1F6"),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var row = new Border
            {
                Height = 32,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 0, 8, 0),
                Background = BrushOf(isCurrent ? "AccentSoftBrush" : "FieldBgBrush", "#00000000"),
                BorderBrush = BrushOf(isCurrent ? "AccentBrush" : "LineBrush", "#12FFFFFF"),
                BorderThickness = new Thickness(1),
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            row.Child = label;
            row.PointerPressed += (_, e) =>
            {
                e.Handled = true;
                LoadPlan(path);
            };
            PlanList.Children.Add(row);
        }
    }

    private void LoadPlan(string path)
    {
        try
        {
            PushHistory();
            _doc = FloorPlanDocument.Load(path);
            _filePath = path;
            NormalizeWallHeights();
            NormalizeOpeningSizes();
            ClearSelection();
            LoadBaseBitmap();
            FitIfNeeded(force: true);
            RefreshPlans();
            PushToPreview();
            UpdateStatus($"已切换到方案：{_doc.Name}");
        }
        catch (Exception ex)
        {
            UpdateStatus($"打开方案失败：{ex.Message}");
        }
    }

    /// <summary>保存/切换后立刻让 2.5D 总览生效。</summary>
    private void PushToPreview()
    {
        try
        {
            _onApply?.Invoke(_doc.ToScene());
        }
        catch { }
    }

    private async System.Threading.Tasks.Task SaveToAsync(string path)
    {
        try
        {
            _doc.Save(path);
            _filePath = path;
            RefreshPlans();
            PushToPreview();   // 点保存即生效：写盘后立刻同步 2.5D
            UpdateStatus($"已保存：{_doc.Name}");
        }
        catch (Exception ex)
        {
            UpdateStatus($"保存失败：{ex.Message}");
        }
        await System.Threading.Tasks.Task.CompletedTask;
    }

    private async void OnOpenFile(object? s, PointerPressedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "打开户型文件",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("户型 JSON") { Patterns = ["*.json"] }]
        });
        var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            PushHistory();
            _doc = FloorPlanDocument.Load(path);
            _filePath = path;
            NormalizeWallHeights();
            NormalizeOpeningSizes();
            ClearSelection();
            LoadBaseBitmap();
            FitIfNeeded(force: true);
            RenderCanvas();
            UpdateStatus($"已打开：{path}");
        }
        catch (Exception ex)
        {
            UpdateStatus($"打开失败：{ex.Message}");
        }
    }

    private void OnNewBlank(object? s, PointerPressedEventArgs e)
    {
        PushHistory();
        _doc = FloorPlanDocument.CreateBlank();
        _doc.Name = "未命名户型";
        NormalizeWallHeights();
        NormalizeOpeningSizes();
        _filePath = null;
        RefreshPlans();
        ClearSelection();
        _baseBitmap?.Dispose();
        _baseBitmap = null;
        BaseOpacitySlider.Value = 0.45;
        FitIfNeeded(force: true);
        RenderCanvas();
        UpdateStatus("已新建空白户型");
    }

    // ================= 底图 =================

    private async void OnImportBaseImage(object? s, PointerPressedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择描图底图",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("图片") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp", "*.webp"] }
            ]
        });
        var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (string.IsNullOrEmpty(path)) return;

        try
        {
            var bmp = SKBitmap.Decode(path);
            if (bmp is null)
            {
                UpdateStatus("底图解析失败");
                return;
            }
            PushHistory();
            _baseBitmap?.Dispose();
            _baseBitmap = bmp;
            _doc.BaseImage = path;
            _doc.BaseImageScale = _doc.Width / Math.Max(1, bmp.Width);
            _doc.BaseImageOffsetX = 0;
            _doc.BaseImageOffsetY = 0;
            BaseOpacitySlider.Value = Math.Clamp(_doc.BaseImageOpacity, 0.1, 1);
            SyncBaseWidthNum();
            RenderCanvas();
            UpdateStatus("底图已导入：先用「两点校准」按图上已知尺寸定比例，再用「拖动底图」对齐位置");
        }
        catch (Exception ex)
        {
            UpdateStatus($"导入失败：{ex.Message}");
        }
    }

    private void LoadBaseBitmap()
    {
        _baseBitmap?.Dispose();
        _baseBitmap = null;
        var path = _doc.BaseImage;
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (!Path.IsPathRooted(path))
            {
                var alt = Path.Combine(AppPaths.Dir, path);
                if (File.Exists(alt)) path = alt;
            }
            if (File.Exists(path)) _baseBitmap = SKBitmap.Decode(path);
        }
        catch { }
        BaseOpacitySlider.Value = Math.Clamp(_doc.BaseImageOpacity, 0.1, 1);
        SyncBaseWidthNum();
    }

    private void OnBaseOpacityChanged()
    {
        _doc.BaseImageOpacity = BaseOpacitySlider.Value;
        BaseOpacityLabel.Text = $"底图透明度 {(int)(_doc.BaseImageOpacity * 100)}%";
        RenderCanvas();
    }

    private void OnClearBaseImage(object? s, PointerPressedEventArgs e)
    {
        if (_doc.BaseImage is null && _baseBitmap is null) return;
        PushHistory();
        _baseBitmap?.Dispose();
        _baseBitmap = null;
        _doc.BaseImage = null;
        RenderCanvas();
        UpdateStatus("底图已清除");
    }

    // ================= 户型设置 =================

    /// <summary>双击标题栏上的户型名，直接改名。</summary>
    private async void OnRenameDoc(object? s, TappedEventArgs e)
    {
        var input = await PromptAsync("重命名户型", "户型名称",
            string.IsNullOrWhiteSpace(_doc.Name) ? "新户型" : _doc.Name);
        if (input is null) return;
        var name = input.Trim();
        if (name.Length == 0 || name == _doc.Name) return;
        PushHistory();
        _doc.Name = name;
        MarkPropsDirty();
        RefreshPlans();
        UpdateStatus($"已重命名为「{name}」");
    }

    private void OnSceneSettings(object? s, PointerPressedEventArgs e)
    {
        var dlg = new Window
        {
            Title = "户型设置",
            Width = 320,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Padding = new Thickness(16)
        };
        var name = new TextBox { Text = _doc.Name, Watermark = "户型名称" };
        var subtitle = new TextBox { Text = _doc.Subtitle, Watermark = "副标题（面积等）" };
        var w = Num(_doc.Width, 1, 200, 0.5, "0.0");
        var d = Num(_doc.Depth, 1, 200, 0.5, "0.0");
        var ok = new Button { Content = "确定", Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HA.Right };

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = "名称", Foreground = BrushOf("Text2Brush","#99A1B3") });
        panel.Children.Add(name);
        panel.Children.Add(new TextBlock { Text = "副标题", Foreground = BrushOf("Text2Brush","#99A1B3") });
        panel.Children.Add(subtitle);
        panel.Children.Add(new TextBlock { Text = "宽度（米）", Foreground = BrushOf("Text2Brush","#99A1B3") });
        panel.Children.Add(w);
        panel.Children.Add(new TextBlock { Text = "深度（米）", Foreground = BrushOf("Text2Brush","#99A1B3") });
        panel.Children.Add(d);
        panel.Children.Add(ok);
        dlg.Content = panel;
        ok.Click += (_, _) =>
        {
            PushHistory();
            _doc.Name = name.Text ?? "";
            _doc.Subtitle = subtitle.Text ?? "";
            _doc.Width = (double)(w.Value ?? (decimal)_doc.Width);
            _doc.Depth = (double)(d.Value ?? (decimal)_doc.Depth);
            FitIfNeeded(force: true);
            RenderCanvas();
            dlg.Close();
        };
        dlg.Show(this);
    }

    // ================= 撤销 / 重做 =================

    private void OnUndo(object? s, PointerPressedEventArgs e) => Undo();
    private void OnRedo(object? s, PointerPressedEventArgs e) => Redo();

    private void PushHistory()
    {
        _undoStack.Add(_doc.ToJson());
        if (_undoStack.Count > 60) _undoStack.RemoveAt(0);
        _redoStack.Clear();
    }

    private void Undo()
    {
        if (_undoStack.Count == 0) return;
        _redoStack.Add(_doc.ToJson());
        _doc = FloorPlanDocument.FromJson(_undoStack[^1]);
        _undoStack.RemoveAt(_undoStack.Count - 1);
        NormalizeWallHeights();
        NormalizeOpeningSizes();
        ClearSelection();
        LoadBaseBitmap();
        var chainBack = StepBackWallChainAfterUndo();
        RenderCanvas();
        UpdateStatus(chainBack ? "已撤销，端点退到上一处转角" : "已撤销");
    }

    /// <summary>
    /// 撤销时画墙的半成品状态也要跟着退：端点退到上一段墙的终点，
    /// 已经退到这条链的起点就说明这次起笔白点了，直接取消。
    /// </summary>
    private bool StepBackWallChainAfterUndo()
    {
        if (!_wallChain) return false;
        if (_wallChainPath.Count > 1)
        {
            _wallChainPath.RemoveAt(_wallChainPath.Count - 1);
            _wallLast = _wallChainPath[^1];
            return true;
        }

        _wallChain = false;
        _wallChainPath.Clear();
        return false;
    }

    private void Redo()
    {
        if (_redoStack.Count == 0) return;
        _undoStack.Add(_doc.ToJson());
        _doc = FloorPlanDocument.FromJson(_redoStack[^1]);
        _redoStack.RemoveAt(_redoStack.Count - 1);
        NormalizeWallHeights();
        NormalizeOpeningSizes();
        ClearSelection();
        LoadBaseBitmap();
        RenderCanvas();
        UpdateStatus("已重做");
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            // Ctrl+Shift+Z 与 Ctrl+Y 都算重做
            if (e.Key == Key.Z && e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                Redo();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Z)
            {
                Undo();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Y)
            {
                Redo();
                e.Handled = true;
                return;
            }
        }
        if (e.Key == Key.Escape && _tool is "furniture" or "device" or "door")
        {
            // 选好家具/设备还没放：Esc 直接退出放置状态，画布不再跟着鼠标飘预览
            _pointerMeters = null;
            SelectTool("select");
            RenderCanvas();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && _drag == DragMode.DrawDoor)
        {
            _doorDragWall = null;
            _drag = DragMode.None;
            RenderCanvas();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && _wallChain)
        {
            EndWallChain();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Delete && _selection is { } sel)
        {
            PushHistory();
            DeleteItem(sel);
            ClearSelection();
            RenderCanvas();
            UpdateStatus("已删除");
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    // ================= 视图与坐标 =================

    private Point PixelToMeters(Point p) => new((p.X - _pan.X) / _scale, (p.Y - _pan.Y) / _scale);

    private static double Snap(double v) => Math.Round(v * 10) / 10;

    /// <summary>
    /// 连续画墙的落点吸附：只吸「已有墙的端点 / 横纵墙交叉点 / 本链起点」，
    /// 容差按屏幕像素算；吸不到就原样返回鼠标点——点哪里就从哪里画。
    /// </summary>
    private Point SnapChainPoint(Point m)
    {
        var tol = 10 / _scale;
        Point best = m;
        var bestD = tol;

        void Consider(double x, double y)
        {
            var d = Math.Sqrt((x - m.X) * (x - m.X) + (y - m.Y) * (y - m.Y));
            if (d < bestD) { bestD = d; best = new Point(x, y); }
        }

        if (_wallChain) Consider(_wallChainStart.X, _wallChainStart.Y);
        foreach (var w in _doc.Walls)
        {
            var lo = Math.Min(w.From, w.To);
            var hi = Math.Max(w.From, w.To);
            if (w.AlongX) { Consider(lo, w.At); Consider(hi, w.At); }
            else { Consider(w.At, lo); Consider(w.At, hi); }

            // 落在已有墙线上（T 字接头）：把鼠标投影到墙线，点击即封口，不留缝
            var (qx, qy) = w.AlongX
                ? (Math.Clamp(m.X, lo, hi), w.At)
                : (w.At, Math.Clamp(m.Y, lo, hi));
            var d2 = Math.Sqrt((qx - m.X) * (qx - m.X) + (qy - m.Y) * (qy - m.Y));
            if (d2 < tol * 0.7 && d2 < bestD) { bestD = d2; best = new Point(qx, qy); }
        }
        // 横墙 × 纵墙的交叉点：封口用
        foreach (var h in _doc.Walls)
        {
            if (!h.AlongX) continue;
            var hlo = Math.Min(h.From, h.To);
            var hhi = Math.Max(h.From, h.To);
            foreach (var v in _doc.Walls)
            {
                if (v.AlongX) continue;
                var vlo = Math.Min(v.From, v.To);
                var vhi = Math.Max(v.From, v.To);
                if (v.At >= hlo - 0.02 && v.At <= hhi + 0.02 && h.At >= vlo - 0.02 && h.At <= vhi + 0.02)
                    Consider(v.At, h.At);
            }
        }
        return best;
    }

    /// <summary>
    /// 斜向落点是否要拆成转角：偏离主线不足 22 屏幕像素时只取投影点，
    /// 不再另外补一小段垂直墙——否则画完就会看到"多出来一截"。
    /// </summary>
    private (Point End, bool Corner) ChainEndpoint(Point target)
    {
        var dx = target.X - _wallLast.X;
        var dy = target.Y - _wallLast.Y;
        var along = Math.Abs(dx) >= Math.Abs(dy);
        var minorPx = Math.Min(Math.Abs(dx), Math.Abs(dy)) * _scale;
        var end = along ? new Point(target.X, _wallLast.Y) : new Point(_wallLast.X, target.Y);
        return (end, minorPx > 22);
    }

    /// <summary>从链上当前点向目标点落一段墙：保持横平竖直，明显斜向的目标才拆成 L 形两段。</summary>
    private void CommitWallTo(Point target)
    {
        var dx = target.X - _wallLast.X;
        var dy = target.Y - _wallLast.Y;
        if (Math.Abs(dx) < 0.05 && Math.Abs(dy) < 0.05)
        {
            EndWallChain();
            return;
        }
        PushHistory();
        var (end, corner) = ChainEndpoint(target);
        var stub = Math.Abs(end.X - target.X) + Math.Abs(end.Y - target.Y);
        if (corner && stub >= 0.05)
        {
            AddWallSegment(_wallLast, end);
            AddWallSegment(end, target);
            _wallLast = target;
        }
        else
        {
            AddWallSegment(_wallLast, end);
            _wallLast = end;
        }
        _wallChainPath.Add(_wallLast);
        MergeWalls();
        ClearSelection();
        RenderCanvas();
        UpdateStatus("已落一段墙");
    }

    /// <summary>所有方案统一的墙体高度，取值与 2.5D 样张（ZiJing C2）的剖切高度一致。</summary>
    private const double UnifiedWallHeight = 1.05;

    /// <summary>把当前方案的每一段墙都压到统一高度，避免不同方案切换时 2.5D 视野忽高忽低。</summary>
    private void NormalizeWallHeights()
    {
        _doc.WallHeight = UnifiedWallHeight;
        foreach (var w in _doc.Walls) w.Height = UnifiedWallHeight;
    }

    /// <summary>
    /// 老方案里可能存着比类型上限还宽的门窗（早期可以随便拖），
    /// 打开/撤销时按「大门 1.2 / 室内门 1.0 / 窗 2.2」把洞口居中收到上限内。
    /// </summary>
    private void NormalizeOpeningSizes()
    {
        foreach (var wall in _doc.Walls)
        {
            var lo = Math.Min(wall.From, wall.To);
            var hi = Math.Max(wall.From, wall.To);
            foreach (var op in wall.Openings)
            {
                var isWin = string.Equals(op.Kind, "Window", StringComparison.OrdinalIgnoreCase);
                var limit = isWin ? 2.2 : 1.2;
                var from = Math.Min(op.From, op.To);
                var to = Math.Max(op.From, op.To);
                if (to - from <= limit + 0.001) continue;
                var width = Math.Min(limit, Math.Max(0.35, hi - lo - 0.1));
                var center = (from + to) / 2;
                from = Math.Clamp(center - width / 2, lo + 0.05, hi - 0.05 - width);
                op.From = Math.Round(from, 3);
                op.To = Math.Round(from + width, 3);
            }
        }
    }

    private void AddWallSegment(Point a, Point b)
    {
        if (Math.Abs(a.X - b.X) >= Math.Abs(a.Y - b.Y))
        {
            if (Math.Abs(a.X - b.X) < 0.05) return;
            _doc.Walls.Add(new FloorPlanDocument.WallDto
            {
                AlongX = true,
                At = Math.Round(a.Y, 2),
                From = Math.Round(Math.Min(a.X, b.X), 2),
                To = Math.Round(Math.Max(a.X, b.X), 2),
                Height = UnifiedWallHeight
            });
        }
        else
        {
            if (Math.Abs(a.Y - b.Y) < 0.05) return;
            _doc.Walls.Add(new FloorPlanDocument.WallDto
            {
                AlongX = false,
                At = Math.Round(a.X, 2),
                From = Math.Round(Math.Min(a.Y, b.Y), 2),
                To = Math.Round(Math.Max(a.Y, b.Y), 2),
                Height = UnifiedWallHeight
            });
        }
    }

    private void EndWallChain()
    {
        if (!_wallChain) return;
        _wallChain = false;
        _wallChainPath.Clear();
        RenderCanvas();
        UpdateStatus("本段墙体已结束；再单击可开始新的一段");
    }

    /// <summary>把同一槽线上相接或重叠的墙体并成一段，门洞随之汇总。</summary>
    private int MergeWalls()
    {
        var merged = 0;
        var changed = true;
        while (changed)
        {
            changed = false;
            for (var i = 0; i < _doc.Walls.Count && !changed; i++)
            {
                for (var j = i + 1; j < _doc.Walls.Count; j++)
                {
                    var a = _doc.Walls[i];
                    var b = _doc.Walls[j];
                    if (a.AlongX != b.AlongX) continue;
                    if (Math.Abs(a.At - b.At) > 0.03) continue;

                    var alo = Math.Min(a.From, a.To);
                    var ahi = Math.Max(a.From, a.To);
                    var blo = Math.Min(b.From, b.To);
                    var bhi = Math.Max(b.From, b.To);
                    if (bhi < alo - 0.1 || blo > ahi + 0.1) continue;

                    a.From = Math.Min(alo, blo);
                    a.To = Math.Max(ahi, bhi);
                    a.At = Math.Round((a.At + b.At) / 2, 3);
                    a.Thickness = Math.Max(a.Thickness, b.Thickness);
                    a.Height = UnifiedWallHeight;
                    foreach (var op in b.Openings)
                    {
                        if (!a.Openings.Any(o => Math.Abs(o.From - op.From) < 0.02 && Math.Abs(o.To - op.To) < 0.02))
                            a.Openings.Add(op);
                    }
                    a.Openings = a.Openings.OrderBy(o => o.From).ToList();
                    _doc.Walls.RemoveAt(j);
                    merged++;
                    changed = true;
                    break;
                }
            }
        }
        return merged;
    }

    private (double X0, double Y0, double X1, double Y1) ContentBounds()
    {
        double x0 = _doc.MinX, y0 = _doc.MinY, x1 = _doc.MinX + _doc.Width, y1 = _doc.MinY + _doc.Depth;
        var any = false;
        void Ext(double x, double y)
        {
            if (!any) { x0 = x; y0 = y; x1 = x; y1 = y; any = true; }
            else { x0 = Math.Min(x0, x); y0 = Math.Min(y0, y); x1 = Math.Max(x1, x); y1 = Math.Max(y1, y); }
        }
        foreach (var r in _doc.Rooms)
            foreach (var p in r.Polygon) Ext(p.X, p.Y);
        foreach (var w in _doc.Walls)
        {
            if (w.AlongX) { Ext(w.From, w.At); Ext(w.To, w.At); }
            else { Ext(w.At, w.From); Ext(w.At, w.To); }
        }
        foreach (var f in _doc.Furniture) { Ext(f.X, f.Y); Ext(f.X + f.W, f.Y + f.D); }
        foreach (var dv in _doc.Devices) { Ext(dv.X - 1, dv.Y - 1); Ext(dv.X + 1, dv.Y + 1); }
        // 始终并入户型声明边界
        Ext(_doc.MinX, _doc.MinY);
        Ext(_doc.MinX + _doc.Width, _doc.MinY + _doc.Depth);
        return (x0, y0, x1, y1);
    }

    private void FitIfNeeded(bool force = false)
    {
        if (!force && _fitted) return;
        var b = CanvasHost.Bounds;
        if (b.Width < 10 || b.Height < 10) return;
        var (x0, y0, x1, y1) = ContentBounds();
        var pad = 1.2;
        var w = Math.Max(1, x1 - x0) + pad * 2;
        var h = Math.Max(1, y1 - y0) + pad * 2;
        _scale = Math.Clamp(Math.Min(b.Width / w, b.Height / h), 15, 220);
        _pan = new Point(
            (b.Width - w * _scale) / 2 - (x0 - pad) * _scale,
            (b.Height - h * _scale) / 2 - (y0 - pad) * _scale);
        _fitted = true;
        RenderCanvas();
    }

    // ================= 画布渲染 =================

    // ---------- 主题刷子（属性面板跟随明暗主题） ----------

    private IBrush BrushOf(string key, string fallback)
    {
        if (this.TryFindResource(key, out var local) && local is IBrush lb) return lb;
        if (Application.Current is { } app && app.TryFindResource(key, out var global) && global is IBrush gb) return gb;
        return new SolidColorBrush(Color.Parse(fallback));
    }
    // ---------- 画布配色：跟随应用明暗主题 ----------

    private sealed record CanvasPalette(
        SKColor Background,
        SKColor GridMinor,
        SKColor GridMajor,
        SKColor GridAxis,
        SKColor Boundary,
        SKColor RoomStroke,
        SKColor WallGlass,
        SKColor WallGlassLine,
        SKColor WallSolid,
        SKColor WallSolidLine,
        SKColor FurnFill,
        SKColor FurnStroke,
        SKColor FurnLabel,
        SKColor DeviceOff,
        SKColor DeviceOn,
        SKColor DeviceLine,
        SKColor DeviceLabel,
        SKColor RoomLabel,
        SKColor Selection,
        SKColor Preview,
        SKColor WallStroke,
        SKColor OpeningDoor,
        SKColor OpeningWindow);

    private static readonly CanvasPalette DarkPalette = new(
        new SKColor(0x0C, 0x10, 0x16),
        new SKColor(0xC8, 0xD4, 0xE4, 0x0E),
        new SKColor(0xC8, 0xD4, 0xE4, 0x18),
        new SKColor(0xC8, 0xD4, 0xE4, 0x30),
        new SKColor(0x3A, 0x4C, 0x60),
        new SKColor(0xFF, 0xFF, 0xFF, 0x55),
        new SKColor(0xA8, 0xC6, 0xE0, 0x66),
        new SKColor(0xFF, 0xFF, 0xFF, 0x44),
        new SKColor(0x4E, 0x5B, 0x68, 0xE0),
        new SKColor(0x20, 0x28, 0x33),
        new SKColor(0xB9, 0xC2, 0xCC, 0x8C),
        new SKColor(0xE6, 0xEE, 0xF6, 0x66),
        new SKColor(0x10, 0x18, 0x24, 0x99),
        new SKColor(0x5A, 0x7A, 0x9C, 0xD8),
        new SKColor(0xFF, 0xC4, 0x6B, 0xE0),
        new SKColor(0xFF, 0xFF, 0xFF, 0x88),
        new SKColor(0x10, 0x18, 0x24),      // 设备字形：深字压在浅底上
        new SKColor(0xC8, 0xEA, 0xF0, 0xFA),
        new SKColor(0xFF, 0x6F, 0xD8),      // 选中框：亮品红，和家具/设备的蓝色拉开
        new SKColor(0x66, 0xB3, 0xFF, 0xB4),
        new SKColor(0xC2, 0xD2, 0xE4, 0xD0),
        new SKColor(0x5B, 0xC8, 0xFF),      // 门：亮青蓝
        new SKColor(0x6F, 0xE3, 0xB4));     // 窗：亮翡翠绿

    private static readonly CanvasPalette LightPalette = new(
        new SKColor(0xF4, 0xF7, 0xFB),
        new SKColor(0x1A, 0x24, 0x33, 0x0C),
        new SKColor(0x1A, 0x24, 0x33, 0x16),
        new SKColor(0x1A, 0x24, 0x33, 0x2E),
        new SKColor(0xC2, 0xCB, 0xD8),
        new SKColor(0x1A, 0x24, 0x33, 0x33),
        new SKColor(0x7C, 0x9C, 0xBE, 0x7A),
        new SKColor(0x0F, 0x17, 0x2A, 0x2E),
        new SKColor(0x93, 0x9E, 0xAC, 0xE0),
        new SKColor(0x6E, 0x7A, 0x8A),
        new SKColor(0xFF, 0xFF, 0xFF, 0xF0),
        new SKColor(0x50, 0x5E, 0x70, 0x40),
        new SKColor(0x33, 0x3D, 0x4B, 0xCC),
        new SKColor(0x74, 0x88, 0xA4, 0xE0),
        new SKColor(0xE0, 0x98, 0x44, 0xFF),
        new SKColor(0xFF, 0xFF, 0xFF, 0xEE),
        new SKColor(0x1A, 0x24, 0x33),
        new SKColor(0x1E, 0x2A, 0x38, 0xE6),
        new SKColor(0xC2, 0x2A, 0x8F),      // 选中框：深品红
        new SKColor(0x3D, 0x82, 0xE0, 0xB4),
        new SKColor(0x2E, 0x3E, 0x52, 0xCC),
        new SKColor(0x1D, 0x7C, 0xD0),      // 门：深青蓝
        new SKColor(0x11, 0x8F, 0x6E));     // 窗：深翡翠绿

    private CanvasPalette Palette =>
        Application.Current?.ActualThemeVariant == ThemeVariant.Light ? LightPalette : DarkPalette;

    // ---------- 画布渲染 ----------

    private DispatcherTimer? _renderTimer;

    /// <summary>滚轮 / 拖动期间的合并渲染：16ms 内的连续事件只画一帧，缩放平移不再卡顿。</summary>
    private void RequestRender()
    {
        if (_renderTimer is { IsEnabled: true }) return;
        if (_renderTimer is null)
        {
            _renderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _renderTimer.Tick += (_, _) =>
            {
                _renderTimer?.Stop();
                RenderCanvas();
            };
        }
        _renderTimer.Start();
    }

    private void RenderCanvas()
    {
        try { RenderCanvasCore(); }
        catch (Exception ex) { EditorLog($"RenderCanvas 失败：{ex}"); }
    }

    private static void EditorLog(string msg)
    {
        try
        {
            var dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Feiyu", "MiHomeHub");
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "editor-debug.log"), $"{DateTime.Now:HH:mm:ss.fff} {msg}{Environment.NewLine}");
        }
        catch { }
    }

    private void RenderCanvasCore()
    {
        var bounds = CanvasHost.Bounds;
        if (bounds.Width < 10 || bounds.Height < 10) return;
        _renderScale = VisualRoot?.RenderScaling ?? 1;
        var pw = Math.Clamp((int)(bounds.Width * _renderScale), 16, 2600);
        var ph = Math.Clamp((int)(bounds.Height * _renderScale), 16, 2600);

        using var surface = SKSurface.Create(new SKImageInfo(pw, ph, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (surface is null) return;
        var canvas = surface.Canvas;
        var pal = Palette;
        canvas.Clear(pal.Background);

        float S = (float)_scale;
        float PX(float meters) => (float)((_pan.X + meters * _scale) * _renderScale);
        float PY(float meters) => (float)((_pan.Y + meters * _scale) * _renderScale);
        float SL(float meters) => meters * S * (float)_renderScale;

        DrawBaseImage(canvas, PX, PY, SL);
        if (_showGrid) DrawGrid(canvas, PX, PY, SL, pal);

        // 户型声明边界（虚线）
        using var dashPaint = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.5f,
            Color = pal.Boundary,
            PathEffect = SKPathEffect.CreateDash([6, 5], 0)
        };
        canvas.DrawRect(PX((float)_doc.MinX), PY((float)_doc.MinY),
            SL((float)_doc.Width), SL((float)_doc.Depth), dashPaint);

        // ---------- 地板（只有墙、还没建房间时，把墙围出的封闭区域铺成地板） ----------
        if (_doc.Rooms.All(r => r.Polygon.Count < 3))
        {
            foreach (var region in FloorPlanDocument.WallEnclosedRegions(_doc.Walls))
            {
                if (region.Length < 3) continue;
                using var floorPath = new SKPath();
                floorPath.MoveTo(PX((float)region[0].X), PY((float)region[0].Y));
                for (var i = 1; i < region.Length; i++)
                    floorPath.LineTo(PX((float)region[i].X), PY((float)region[i].Y));
                floorPath.Close();

                using (var floorPaint = new SKPaint
                       {
                           IsAntialias = true,
                           // 压暗一档：这块只是「这里已经有地面了」的底，不该抢墙线和家具
                           Color = IsLightTheme
                               ? new SKColor(0xC6, 0xBC, 0xAA, 0x4E)
                               : new SKColor(0x8A, 0x82, 0x74, 0x46)
                       })
                {
                    canvas.DrawPath(floorPath, floorPaint);
                }

                // 木纹：横向板缝，让这块地板看起来是地面而不是一块白斑
                canvas.Save();
                canvas.ClipPath(floorPath, SKClipOperation.Intersect, true);
                using (var grain = new SKPaint
                       {
                           IsAntialias = true,
                           Style = SKPaintStyle.Stroke,
                           StrokeWidth = 1f,
                           Color = new SKColor(0, 0, 0, 14)
                       })
                {
                    var gy0 = region.Min(p => p.Y);
                    var gy1 = region.Max(p => p.Y);
                    for (var gy = gy0 + 0.42; gy < gy1; gy += 0.42)
                    {
                        canvas.DrawLine(PX((float)region.Min(p => p.X)), PY((float)gy),
                            PX((float)region.Max(p => p.X)), PY((float)gy), grain);
                    }
                }

                canvas.Restore();
            }
        }

        // ---------- 房间 ----------
        foreach (var room in _doc.Rooms)
        {
            if (room.Polygon.Count < 3) continue;
            var fill = FloorPlanDocument.HexToColor(room.FloorColor) ?? new SKColor(0xC9, 0xCE, 0xD4);
            using var path = new SKPath();
            path.MoveTo(PX((float)room.Polygon[0].X), PY((float)room.Polygon[0].Y));
            for (var i = 1; i < room.Polygon.Count; i++)
                path.LineTo(PX((float)room.Polygon[i].X), PY((float)room.Polygon[i].Y));
            path.Close();

            using (var fillPaint = new SKPaint { Color = fill.WithAlpha(130) })
                canvas.DrawPath(path, fillPaint);
            using (var stroke = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.4f,
                Color = pal.RoomStroke
            })
                canvas.DrawPath(path, stroke);
        }

        // ---------- 墙体（带门洞：开口处断开并画门弧） ----------
        Func<double, float> wpx = m => PX((float)m);
        Func<double, float> wpy = m => PY((float)m);
        Func<double, float> wsl = m => SL((float)m);
        foreach (var wall in _doc.Walls)
            DrawWall(canvas, wall, pal, wpx, wpy, wsl);

        // ---------- 家具 ----------
        foreach (var f in _doc.Furniture)
        {
            // 家具自己带朝向：先按旋转角把画布转一下，再用「未旋转」的宽深画图标，
            // 这样 0/90/180/270 四档都是真正的转向（靠背、床头会跟着换边）
            var rot = NormalizeRotation(f.Rotation);
            var localW = rot is 90 or 270 ? f.D : f.W;
            var localH = rot is 90 or 270 ? f.W : f.D;
            var cx = PX((float)(f.X + f.W / 2));
            var cy = PY((float)(f.Y + f.D / 2));
            var w = Math.Max(2, SL((float)localW));
            var h = Math.Max(2, SL((float)localH));

            canvas.Save();
            canvas.Translate(cx, cy);
            if (rot != 0) canvas.RotateDegrees((float)rot);
            DrawFurnitureShape(canvas, f.Kind, -w / 2, -h / 2, w, h, pal);
            canvas.Restore();

            // 只有放得开的大件才标字：小件到处都是短字会糊成一团
            if (Math.Min(w, h) >= 34 * (float)_renderScale)
                DrawLabel(canvas, KindShortName(f.Kind), cx, cy, 11, pal.FurnLabel);
        }

        // ---------- 设备 ----------
        foreach (var dv in _doc.Devices)
        {
            var cx = PX((float)dv.X);
            var cy = PY((float)dv.Y);
            var r = Math.Max(5, SL(0.22f));
            using (var paint = new SKPaint { Color = dv.IsOn ? pal.DeviceOn : pal.DeviceOff })
                canvas.DrawCircle(cx, cy, r, paint);
            using (var stroke = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.4f,
                Color = pal.DeviceLine
            })
                canvas.DrawCircle(cx, cy, r, stroke);
            DrawLabel(canvas, DeviceGlyph(dv.Icon), cx, cy, 10, pal.DeviceLabel);
        }

        // ---------- 底图两点校准的临时线 ----------
        if (_calibA is { } ca)
        {
            var ax = PX((float)ca.X);
            var ay = PY((float)ca.Y);
            using (var dot = new SKPaint { Color = pal.Preview, IsAntialias = true })
                canvas.DrawCircle(ax, ay, 5 * (float)_renderScale, dot);
            if (_pointerMeters is { } cp)
            {
                var bx = PX((float)cp.X);
                var by = PY((float)cp.Y);
                using var line = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 2f * (float)_renderScale,
                    Color = pal.Preview,
                    IsAntialias = true,
                    PathEffect = SKPathEffect.CreateDash([8, 5], 0)
                };
                canvas.DrawLine(ax, ay, bx, by, line);
            }
        }

        // ---------- 选中高亮 ----------
        if (_selection is { } sel)
        {
            var (rx, ry, rw, rh) = SelectionRect(sel);
            if (rw > 0 && rh > 0 && sel.Type != "opening")
            {
                using var selPaint = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 2,
                    Color = pal.Selection
                };
                canvas.DrawRect(rx, ry, rw, rh, selPaint);
                if (sel.Type == "furniture")
                {
                    // 四角手柄：家具专用，拖它改宽深
                    var hs = 9 * (float)_renderScale;
                    foreach (var (hx, hy) in new[]
                             {
                                 (rx, ry), (rx + rw, ry), (rx, ry + rh), (rx + rw, ry + rh)
                             })
                    {
                        using var handle = new SKPaint { Color = pal.Selection, IsAntialias = true };
                        canvas.DrawRoundRect(hx - hs / 2, hy - hs / 2, hs, hs, 2.5f, 2.5f, handle);
                        using var ring = new SKPaint
                        {
                            Style = SKPaintStyle.Stroke,
                            StrokeWidth = 1.5f * (float)_renderScale,
                            Color = pal.Background.WithAlpha(0xCC),
                            IsAntialias = true
                        };
                        canvas.DrawRoundRect(hx - hs / 2, hy - hs / 2, hs, hs, 2.5f, 2.5f, ring);
                    }
                }
            }
            else if (sel.Type == "opening" && _selOpeningWall is { } sw && _selOpening is { } so)
            {
                // 门窗选中不走虚线框：让门窗自己发光，一眼看出选中的是门还是窗
                var f0 = Math.Min(so.From, so.To);
                var t0 = Math.Max(so.From, so.To);
                var isWin = string.Equals(so.Kind, "Window", StringComparison.OrdinalIgnoreCase);
                var glowColor = isWin ? pal.OpeningWindow : pal.OpeningDoor;
                var rs = (float)_renderScale;
                using (var halo = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 16 * rs,
                    Color = glowColor.WithAlpha(0x3C),
                    IsAntialias = true,
                    StrokeCap = SKStrokeCap.Round
                })
                {
                    if (sw.AlongX)
                        canvas.DrawLine(PX((float)f0), PY((float)sw.At), PX((float)t0), PY((float)sw.At), halo);
                    else
                        canvas.DrawLine(PX((float)sw.At), PY((float)f0), PX((float)sw.At), PY((float)t0), halo);
                }
                DrawOpeningGhost(canvas, sw, f0, t0, glowColor, PX, PY, SL);
                if (!isWin)
                    DrawDoorGlyph(canvas, sw, f0, t0, so.HingeAtEnd, so.Side == 0 ? 1 : so.Side,
                        glowColor, (x) => PX((float)x), (x) => PY((float)x), (x) => SL((float)x));
            }
        }

        // ---------- 放置幽灵预览（跟着鼠标走，松手前就能看到落点） ----------
        if (_pointerMeters is { } pm)
        {
            if (_tool == "furniture")
            {
                var idx = Array.FindIndex(FurnitureItems, i => i.Kind == _furnitureKind);
                var (label, fw, fd, _) = idx >= 0 ? FurnitureDefaults[idx] : ("家具", 0.5, 0.5, 0.5);
                (fw, fd) = FitFurnitureSize(fw, fd, pm);
                var (gx0, gy0) = SnapFurniturePlacement(pm.X - fw / 2, pm.Y - fd / 2, fw, fd);
                var gx = PX((float)gx0);
                var gy = PY((float)gy0);
                var gw = Math.Max(2, SL((float)fw));
                var gh = Math.Max(2, SL((float)fd));
                var rr = Math.Min(Math.Min(gw, gh) * 0.24f, 14 * (float)_renderScale);
                using (var fill = new SKPaint { Color = pal.FurnFill.WithAlpha(0x88) })
                    canvas.DrawRoundRect(gx, gy, gw, gh, rr, rr, fill);
                using (var dash = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1.4f,
                    Color = pal.Preview,
                    PathEffect = SKPathEffect.CreateDash([6, 4], 0)
                })
                    canvas.DrawRoundRect(gx, gy, gw, gh, rr, rr, dash);
                DrawLabel(canvas, label, gx + gw / 2, gy + gh / 2, 11, pal.FurnLabel);
            }
            else if (_tool == "device")
            {
                var cx = PX((float)pm.X);
                var cy = PY((float)pm.Y);
                var r = Math.Max(5, SL(0.22f));
                using (var glow = new SKPaint { Color = pal.DeviceOn.WithAlpha(0x44) })
                    canvas.DrawCircle(cx, cy, r * 1.8f, glow);
                using (var fill = new SKPaint { Color = pal.DeviceOff.WithAlpha(0xDD) })
                    canvas.DrawCircle(cx, cy, r, fill);
                using (var dash = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1.4f,
                    Color = pal.Preview,
                    PathEffect = SKPathEffect.CreateDash([5, 3], 0)
                })
                    canvas.DrawCircle(cx, cy, r, dash);
            }
            else if (_tool == "door" && _drag != DragMode.DrawDoor && FindWallForDoor(pm) is { } doorHit)
            {
                var dw = doorHit.Wall;
                var lo = Math.Min(dw.From, dw.To);
                var hi = Math.Max(dw.From, dw.To);
                if (hi - lo >= 0.1)
                {
                    // 墙短于门窗宽度时把预览自动缩到墙内，避免夹取越界导致整帧预览画不出来
                    var width = Math.Min(CurrentDoorWidth, Math.Max(0.12, hi - lo - 0.04));
                    var from = Math.Clamp(doorHit.At - width / 2, lo + 0.02, hi - 0.02 - width);
                    var ghostColor = _doorIsWindow ? pal.OpeningWindow : pal.OpeningDoor;
                    DrawOpeningGhost(canvas, dw, from, from + width, ghostColor, PX, PY, SL);
                    if (!_doorIsWindow)
                    {
                        var (hEnd, sd) = DoorDirectionFor(dw, from, from + width, pm);
                        DrawDoorGlyph(canvas, dw, from, from + width, hEnd, sd, ghostColor,
                            (x) => PX((float)x), (x) => PY((float)x), (x) => SL((float)x));
                    }
                }
            }
        }

        // ---------- 绘制预览 ----------
        if (_drag == DragMode.DrawRoom)
        {
            var (fx, fy) = (_drawFrom.X, _drawFrom.Y);
            var (tx, ty) = (_drawTo.X, _drawTo.Y);
            using var preview = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.6f,
                Color = pal.Preview,
                PathEffect = SKPathEffect.CreateDash([7, 5], 0)
            };
            canvas.DrawRect(
                PX((float)Math.Min(fx, tx)), PY((float)Math.Min(fy, ty)),
                SL((float)Math.Abs(tx - fx)), SL((float)Math.Abs(ty - fy)), preview);
        }

        // ---------- 门窗在墙上拖拽预览 ----------
        if (_drag == DragMode.DrawDoor && _doorDragWall is { } dragWall)
        {
            var lo = Math.Min(_doorDragA, _doorDragB);
            var hi = Math.Max(_doorDragA, _doorDragB);
            if (hi - lo >= 0.05)
            {
                var ghostColor = _doorIsWindow ? pal.OpeningWindow : pal.OpeningDoor;
                DrawOpeningGhost(canvas, dragWall, lo, hi, ghostColor, PX, PY, SL);
                if (!_doorIsWindow)
                    DrawDoorGlyph(canvas, dragWall, lo, hi, _doorHingeAtEnd, _doorSide, ghostColor,
                        (x) => PX((float)x), (x) => PY((float)x), (x) => SL((float)x));
            }
        }

        // ---------- 墙体连续画线：实线预览，段段相连 ----------
        if (_wallChain)
        {
            var pm2 = _pointerMeters ?? _wallLast;
            var target = SnapChainPoint(pm2);
            var dx = target.X - _wallLast.X;
            var dy = target.Y - _wallLast.Y;
            using var chainPaint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 3f * (float)_renderScale,
                Color = pal.Preview,
                IsAntialias = true,
                StrokeCap = SKStrokeCap.Round,
                StrokeJoin = SKStrokeJoin.Round
            };
            void ChainLine(Point a, Point b) =>
                canvas.DrawLine(PX((float)a.X), PY((float)a.Y), PX((float)b.X), PY((float)b.Y), chainPaint);
            var (end, corner) = ChainEndpoint(target);
            var stub = Math.Abs(end.X - target.X) + Math.Abs(end.Y - target.Y);
            ChainLine(_wallLast, end);
            if (corner && stub >= 0.05) ChainLine(end, target);
            // 落点圆点：起点 / 当前吸附点
            using var node = new SKPaint { Color = pal.Preview, IsAntialias = true };
            canvas.DrawCircle(PX((float)_wallChainStart.X), PY((float)_wallChainStart.Y), 4f * (float)_renderScale, node);
            canvas.DrawCircle(PX((float)_wallLast.X), PY((float)_wallLast.Y), 4f * (float)_renderScale, node);
            canvas.DrawCircle(PX((float)target.X), PY((float)target.Y), 3.5f * (float)_renderScale, node);

            // 吸附标识：鼠标附近有端点 / 交叉点 / 起点时，画一圈高亮环并标「吸附」，
            // 点下去就并到那个点上，转角不会留缝。
            var snapDist = Math.Sqrt(Math.Pow(target.X - pm2.X, 2) + Math.Pow(target.Y - pm2.Y, 2));
            if (snapDist > 0.004)
            {
                var sx = PX((float)target.X);
                var sy = PY((float)target.Y);
                var rr = 9f * (float)_renderScale;
                using (var halo = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 2.2f * (float)_renderScale,
                    Color = pal.Preview,
                    IsAntialias = true
                })
                    canvas.DrawCircle(sx, sy, rr, halo);
                using (var dot = new SKPaint { Color = pal.Preview, IsAntialias = true })
                    canvas.DrawCircle(sx, sy, 3f * (float)_renderScale, dot);
                DrawLabel(canvas, "吸附", sx + 26 * (float)_renderScale, sy - 12 * (float)_renderScale,
                    Math.Max(9f, 10f * (float)_renderScale), pal.Preview);
            }
        }

        // ---------- 画墙工具空闲态：鼠标带一个圆形端点，示意「从这里可以起笔」 ----------
        if (_tool == "wall" && !_wallChain && _pointerMeters is { } idle)
        {
            var rs = (float)_renderScale;
            var snap = SnapChainPoint(idle);
            var moved = Math.Sqrt(Math.Pow(snap.X - idle.X, 2) + Math.Pow(snap.Y - idle.Y, 2));
            var snapped = moved > 0.004;
            var cx = PX((float)snap.X);
            var cy = PY((float)snap.Y);
            var rr = (snapped ? 8f : 6f) * rs;
            using (var ringFill = new SKPaint { Color = pal.Preview.WithAlpha(0x26), IsAntialias = true })
                canvas.DrawCircle(cx, cy, rr, ringFill);
            using (var ring = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.6f * rs,
                Color = pal.Preview,
                IsAntialias = true
            })
                canvas.DrawCircle(cx, cy, rr, ring);
            using (var dot = new SKPaint { Color = pal.Preview, IsAntialias = true })
                canvas.DrawCircle(cx, cy, 2.2f * rs, dot);
            if (snapped)
                DrawLabel(canvas, "吸附", cx + 26 * rs, cy - 12 * rs, Math.Max(9f, 10f * rs), pal.Preview);
        }

        var bitmap = CreateBitmapFast(surface, pw, ph);
        if (bitmap is not null)
        {
            var old = EditorImage.Source;
            EditorImage.Source = bitmap;
            // 位图按设备像素生成，显示尺寸钉回画布的逻辑尺寸：1:1 贴合，窗口再大也不会被拉伸变形
            EditorImage.Width = bounds.Width;
            EditorImage.Height = bounds.Height;
            if (old is IDisposable od && !ReferenceEquals(old, bitmap)) od.Dispose();
        }
    }

    private void DrawBaseImage(SKCanvas canvas, Func<float, float> px, Func<float, float> py, Func<float, float> sl)
    {
        if (_baseBitmap is null || _doc.BaseImageOpacity <= 0.01) return;
        var w = (float)(_baseBitmap.Width * _doc.BaseImageScale);
        var h = (float)(_baseBitmap.Height * _doc.BaseImageScale);
        var x = px((float)_doc.BaseImageOffsetX);
        var y = py((float)_doc.BaseImageOffsetY);
        using var paint = new SKPaint
        {
            Color = new SKColor(255, 255, 255, (byte)(_doc.BaseImageOpacity * 255))
        };
        canvas.DrawBitmap(_baseBitmap, new SKRect(x, y, x + sl(w), y + sl(h)), paint);
    }

    private void DrawGrid(SKCanvas canvas, Func<float, float> px, Func<float, float> py, Func<float, float> sl, CanvasPalette pal)
    {
        var step = 0.5;
        if (step * _scale < 14) step = 1;
        if (step * _scale < 14) step = 2;
        var b = CanvasHost.Bounds;
        var left = PixelToMeters(new Point(0, 0)).X;
        var right = PixelToMeters(new Point(b.Width, 0)).X;
        var top = PixelToMeters(new Point(0, 0)).Y;
        var bottom = PixelToMeters(new Point(0, b.Height)).Y;

        // 网格一律用低不透明度画：压住存在感但不抢底图
        var hasBase = _baseBitmap is not null;
        var k = hasBase ? 0.45f : 1f;
        SKColor Fade(SKColor c) => new(c.Red, c.Green, c.Blue,
            (byte)Math.Clamp((int)Math.Round(c.Alpha * k), 0, 255));

        using var minor = new SKPaint { Color = Fade(pal.GridMinor), StrokeWidth = 1f, IsAntialias = true };
        using var major = new SKPaint { Color = Fade(pal.GridMajor), StrokeWidth = 1f, IsAntialias = true };
        using var axis = new SKPaint { Color = Fade(pal.GridAxis), StrokeWidth = 1.2f, IsAntialias = true };

        for (var x = Math.Floor(left / step) * step; x <= right; x += step)
        {
            var paint = x == 0 ? axis : Math.Abs(x % (step * 2)) < 0.001 ? major : minor;
            canvas.DrawLine(px((float)x), 0, px((float)x), (float)(b.Height * _renderScale), paint);
        }
        for (var y = Math.Floor(top / step) * step; y <= bottom; y += step)
        {
            var paint = y == 0 ? axis : Math.Abs(y % (step * 2)) < 0.001 ? major : minor;
            canvas.DrawLine(0, py((float)y), (float)(b.Width * _renderScale), py((float)y), paint);
        }
    }

    private static string KindShortName(string kind) => kind switch
    {
        "Bed" => "床", "Nightstand" => "柜", "Dresser" => "柜", "Sofa" => "沙发",
        "CoffeeTable" => "几", "TvCabinet" => "柜", "Tv" => "电视", "Rug" => "毯",
        "DiningTable" => "桌", "Stool" => "凳", "Chair" => "椅", "KitchenCounter" => "厨",
        "Fridge" => "冰", "Toilet" => "厕", "Vanity" => "洗", "Mirror" => "镜",
        "Shower" => "淋", "WashingMachine" => "洗", "Desk" => "桌", "Monitor" => "屏",
        "Bookshelf" => "架", "Plant" => "植", "FloorLamp" => "灯", "TableLamp" => "灯",
        "PendantLamp" => "灯", "AirConditioner" => "空调", "Shelf" => "架",
        "WallArt" => "画", "Curtain" => "帘", _ => ""
    };

    private static string DeviceGlyph(string icon) => icon switch
    {
        "Light" => "灯", "Ac" => "空", "Curtain" => "帘", "Camera" => "摄",
        "BathHeater" => "浴", "Fan" => "风", "Switch" => "开", "Speaker" => "音",
        "Sensor" => "感", "Appliance" => "电", _ => "•"
    };
    private static readonly Dictionary<float, SKFont> LabelFonts = new();

    private static SKFont LabelFont(float size)
    {
        // 每帧几十个标签，字体对象复用后不再反复分配
        var key = MathF.Max(8f, MathF.Round(size));
        if (LabelFonts.TryGetValue(key, out var f)) return f;
        var font = new SKFont(TextFace, key);
        LabelFonts[key] = font;
        return font;
    }

    private static void DrawLabel(SKCanvas canvas, string text, float x, float y, float size, SKColor color)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var font = LabelFont(size);
        using var paint = new SKPaint { Color = color, IsAntialias = true };
        canvas.DrawText(text, x, y + size * 0.35f, SKTextAlign.Center, font, paint);
    }


    private static Bitmap? CreateBitmapFast(SKSurface surface, int pixelWidth, int pixelHeight)
    {
        try
        {
            using var pixmap = surface.PeekPixels();
            if (pixmap is null || pixmap.BytesPerPixel != 4 || pixmap.ColorType != SKColorType.Bgra8888)
                return null;
            var writeable = new WriteableBitmap(
                new PixelSize(pixelWidth, pixelHeight),
                new Vector(96, 96),
                Avalonia.Platform.PixelFormat.Bgra8888,
                Avalonia.Platform.AlphaFormat.Premul);
            using var frame = writeable.Lock();
            if (frame.RowBytes != pixmap.RowBytes)
            {
                writeable.Dispose();
                return null;
            }
            var byteCount = (long)pixmap.RowBytes * pixelHeight;
            var buffer = new byte[byteCount];
            Marshal.Copy(pixmap.GetPixels(), buffer, 0, (int)byteCount);
            Marshal.Copy(buffer, 0, frame.Address, (int)byteCount);
            return writeable;
        }
        catch
        {
            return null;
        }
    }

    private static SKTypeface LoadFace()
    {
        try
        {
            return SKTypeface.FromFamilyName("Microsoft YaHei UI")
                ?? SKTypeface.FromFamilyName("Microsoft YaHei")
                ?? SKTypeface.Default;
        }
        catch
        {
            return SKTypeface.Default;
        }
    }

    // ================= 画布交互 =================


    // ---------- 门：放在最近的墙上 ----------
    /// <summary>找鼠标附近最近的一段墙，返回墙与吸附点（沿墙方向坐标）。</summary>
    private (FloorPlanDocument.WallDto Wall, double At)? FindWallForDoor(Point m)
    {
        FloorPlanDocument.WallDto? best = null;
        double bestDist = 0.45;
        double bestAt = 0;
        foreach (var w in _doc.Walls)
        {
            var lo = Math.Min(w.From, w.To);
            var hi = Math.Max(w.From, w.To);
            double dist, at;
            if (w.AlongX)
            {
                at = Math.Clamp(m.X, lo, hi);
                dist = Math.Abs(m.Y - w.At);
            }
            else
            {
                at = Math.Clamp(m.Y, lo, hi);
                dist = Math.Abs(m.X - w.At);
            }
            if (at <= lo + 0.05 || at >= hi - 0.05) continue;
            if (dist < bestDist) { bestDist = dist; best = w; bestAt = at; }
        }
        return best is null ? null : (best, bestAt);
    }

    private void PlaceDoor(Point m)
    {
        var hit = FindWallForDoor(m);
        if (hit is null)
        {
            UpdateStatus("门窗要放在墙上：先对准一段墙体再点");
            return;
        }
        var wall = hit.Value.Wall;
        AddOpening(wall, hit.Value.At, CurrentDoorWidth);
    }

    /// <summary>在墙上按住拖一段：起点先吸到墙线，拖动过程实时预览，松手按拖出的跨度开门窗。</summary>
    /// <summary>门扇朝向跟着鼠标：鼠标落在洞口前半 → 合页放远端；鼠标在墙的哪一侧 → 门扇往哪一侧开。</summary>
    private (bool HingeAtEnd, int Side) DoorDirectionFor(FloorPlanDocument.WallDto wall, double from, double to, Point m)
    {
        // 单击落位时洞口宽度为 0，用整段墙的中点判断鼠标在左半还是右半
        var lo = Math.Min(wall.From, wall.To);
        var hi = Math.Max(wall.From, wall.To);
        var center = to - from > 0.05 ? (from + to) / 2 : (lo + hi) / 2;
        var along = wall.AlongX ? m.X : m.Y;
        var normal = wall.AlongX ? m.Y : m.X;
        var hingeAtEnd = along < center;
        var offset = normal - wall.At;
        var side = Math.Abs(offset) < 0.02 ? _doorSide : offset > 0 ? 1 : -1;
        return (hingeAtEnd, side);
    }

    private void BeginDoorDrag(Point m, Point pixel)
    {
        var hit = FindWallForDoor(m);
        if (hit is null)
        {
            UpdateStatus("门窗要放在墙上：先对准一段墙体再点或拖");
            return;
        }
        _doorDragWall = hit.Value.Wall;
        _doorDragA = hit.Value.At;
        _doorDragB = hit.Value.At;
        (_doorHingeAtEnd, _doorSide) = DoorDirectionFor(hit.Value.Wall, hit.Value.At, hit.Value.At, m);
        _drag = DragMode.DrawDoor;
        UpdateStatus("在墙上拖一段来定门窗宽度，松手落位");
        RenderCanvas();
    }

    private void UpdateDoorDrag(Point m)
    {
        if (_doorDragWall is not { } wall) return;
        var lo = Math.Min(wall.From, wall.To);
        var hi = Math.Max(wall.From, wall.To);
        var at = wall.AlongX ? Math.Clamp(m.X, lo, hi) : Math.Clamp(m.Y, lo, hi);
        _doorDragB = at;
        var a = Math.Min(_doorDragA, _doorDragB);
        var b = Math.Max(_doorDragA, _doorDragB);
        (_doorHingeAtEnd, _doorSide) = DoorDirectionFor(wall, a, b, m);
        RequestRender();
    }

    private void CommitDoorDrag()
    {
        var wall = _doorDragWall;
        _doorDragWall = null;
        _drag = DragMode.None;
        if (wall is null) { RenderCanvas(); return; }

        var a = Math.Min(_doorDragA, _doorDragB);
        var b = Math.Max(_doorDragA, _doorDragB);
        if (b - a < 0.3)
        {
            // 只点了一下：按当前类型宽度居中
            AddOpening(wall, _doorDragA, CurrentDoorWidth, _doorHingeAtEnd, _doorSide);
            return;
        }
        AddOpening(wall, (a + b) / 2, b - a, _doorHingeAtEnd, _doorSide);
    }

    /// <summary>在墙的 at 位置放一段指定宽度的门窗；越界会被夹回墙内，重叠则拒绝。</summary>
    private void AddOpening(FloorPlanDocument.WallDto wall, double at, double width,
        bool? hingeAtEnd = null, int? side = null)
    {
        var lo = Math.Min(wall.From, wall.To);
        var hi = Math.Max(wall.From, wall.To);
        // 门窗不能贴到墙头，否则 2.5D 上会切到转角
        if (hi - lo < 0.35)
        {
            UpdateStatus("这段墙太短，放不下门窗");
            return;
        }
        var kindMax = _doorIsWindow ? 2.2 : _doorMain ? 1.2 : 1.0;
        width = Math.Clamp(width, 0.35, Math.Max(0.35, Math.Min(kindMax, hi - lo - 0.1)));
        var from = Math.Clamp(at - width / 2, lo + 0.05, hi - 0.05 - width);
        var to = from + width;

        foreach (var op in wall.Openings)
        {
            if (to > op.From + 0.02 && from < op.To - 0.02)
            {
                UpdateStatus("这段墙上已经有门/窗了");
                return;
            }
        }

        PushHistory();
        wall.Openings.Add(new FloorPlanDocument.OpeningDto
        {
            From = Math.Round(from, 3),
            To = Math.Round(to, 3),
            Sill = _doorIsWindow ? 0.9 : 0,
            Top = _doorIsWindow ? 2.1 : _doorMain ? 2.1 : 2.05,
            Kind = _doorIsWindow ? "Window" : "Door",
            HingeAtEnd = hingeAtEnd ?? _doorHingeAtEnd,
            Side = side ?? _doorSide
        });
        wall.Openings = wall.Openings.OrderBy(o => o.From).ToList();
        // 落位后直接选中这扇门/窗，方便马上微调宽度和开启方向
        _selection = ("opening", 0);
        _selOpeningWall = wall;
        _selOpening = wall.Openings.FirstOrDefault(o => Math.Abs(o.From - Math.Round(from, 3)) < 0.001);
        BuildProps();
        RenderCanvas();
        UpdateStatus(_doorIsWindow ? "已放置窗户" : _doorMain ? "已放置大门" : "已放置室内门");
    }

    /// <summary>按家具类型画俯视图形状：床带枕头、沙发带扶手靠背、洁具带盆腔、灯具是圆……不再一律圆角块。</summary>
    /// <summary>把任意角度收成 0 / 90 / 180 / 270 四档，保证顺时针旋转永远只有四种朝向。</summary>
    private static double NormalizeRotation(double deg)
    {
        var step = (int)Math.Round(deg / 90d) % 4;
        if (step < 0) step += 4;
        return step * 90d;
    }

    private void DrawFurnitureShape(SKCanvas canvas, string kind, float x, float y, float w, float h, CanvasPalette pal)
    {
        var rs = (float)_renderScale;
        using var fill = new SKPaint { Color = pal.FurnFill, IsAntialias = true };
        using var stroke = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.2f * rs,
            Color = pal.FurnStroke,
            IsAntialias = true
        };
        void RR(float rx, float ry, float rw, float rh, float rad)
        {
            canvas.DrawRoundRect(rx, ry, rw, rh, rad, rad, fill);
            canvas.DrawRoundRect(rx, ry, rw, rh, rad, rad, stroke);
        }
        void EL(float cx, float cy, float rx, float ry)
        {
            canvas.DrawOval(cx, cy, rx, ry, fill);
            canvas.DrawOval(cx, cy, rx, ry, stroke);
        }
        void LN(float x1, float y1, float x2, float y2) => canvas.DrawLine(x1, y1, x2, y2, stroke);
        void CI(float cx, float cy, float r)
        {
            canvas.DrawCircle(cx, cy, r, fill);
            canvas.DrawCircle(cx, cy, r, stroke);
        }
        var m = Math.Min(w, h);
        var vertical = h >= w;

        switch (kind)
        {
            case "Bed":
                RR(x, y, w, h, 3 * rs);
                if (vertical)
                {
                    RR(x + w * 0.08f, y + h * 0.05f, w * 0.36f, h * 0.10f, 2 * rs);
                    RR(x + w * 0.56f, y + h * 0.05f, w * 0.36f, h * 0.10f, 2 * rs);
                    LN(x + w * 0.04f, y + h * 0.26f, x + w * 0.96f, y + h * 0.26f);
                }
                else
                {
                    RR(x + w * 0.05f, y + h * 0.08f, w * 0.10f, h * 0.36f, 2 * rs);
                    RR(x + w * 0.05f, y + h * 0.56f, w * 0.10f, h * 0.36f, 2 * rs);
                    LN(x + w * 0.26f, y + h * 0.04f, x + w * 0.26f, y + h * 0.96f);
                }
                break;
            case "Sofa":
                RR(x, y, w, h, 4 * rs);
                if (vertical)
                {
                    RR(x, y, w * 0.22f, h, 4 * rs);
                    LN(x + w * 0.22f, y + h * 0.1f, x + w * 0.92f, y + h * 0.1f);
                    LN(x + w * 0.22f, y + h * 0.9f, x + w * 0.92f, y + h * 0.9f);
                }
                else
                {
                    RR(x, y, w, h * 0.24f, 4 * rs);
                    RR(x, y + h * 0.24f, w * 0.12f, h * 0.76f, 3 * rs);
                    RR(x + w * 0.88f, y + h * 0.24f, w * 0.12f, h * 0.76f, 3 * rs);
                }
                break;
            case "DiningTable":
                // 餐桌是长条桌：画圆角矩形，别画成椭圆
                RR(x, y, w, h, Math.Min(3 * rs, m * 0.08f));
                break;
            case "CoffeeTable":
                RR(x, y, w, h, m * 0.35f);
                break;
            case "Chair":
                RR(x, y, w, h, 3 * rs);
                LN(x + w * 0.1f, y + h * 0.22f, x + w * 0.9f, y + h * 0.22f);
                break;
            case "Stool":
                CI(x + w / 2, y + h / 2, m / 2);
                break;
            case "Toilet":
                RR(x + w * 0.08f, y, w * 0.84f, h * 0.26f, 2 * rs);
                EL(x + w / 2, y + h * 0.62f, w * 0.42f, h * 0.36f);
                break;
            case "Vanity":
                RR(x, y, w, h, 2 * rs);
                CI(x + w / 2, y + h * 0.55f, m * 0.26f);
                break;
            case "Shower":
                RR(x, y, w, h, 2 * rs);
                CI(x + w / 2, y + h / 2, m * 0.07f);
                LN(x + w * 0.12f, y + h * 0.12f, x + w * 0.3f, y + h * 0.3f);
                break;
            case "WashingMachine":
                RR(x, y, w, h, 2 * rs);
                CI(x + w / 2, y + h / 2, m * 0.3f);
                break;
            case "Fridge":
                RR(x, y, w, h, 2 * rs);
                LN(x + w * 0.08f, y + h * 0.32f, x + w * 0.92f, y + h * 0.32f);
                break;
            case "KitchenCounter":
                RR(x, y, w, h, 2 * rs);
                CI(x + w * 0.22f, y + h * 0.5f, m * 0.24f);
                CI(x + w * 0.68f, y + h * 0.35f, m * 0.12f);
                CI(x + w * 0.84f, y + h * 0.65f, m * 0.12f);
                break;
            case "Bookshelf":
            case "Shelf":
                RR(x, y, w, h, 2 * rs);
                if (vertical)
                {
                    LN(x + w * 0.33f, y + h * 0.06f, x + w * 0.33f, y + h * 0.94f);
                    LN(x + w * 0.66f, y + h * 0.06f, x + w * 0.66f, y + h * 0.94f);
                }
                else
                {
                    LN(x + w * 0.06f, y + h * 0.5f, x + w * 0.94f, y + h * 0.5f);
                }
                break;
            case "Rug":
                RR(x, y, w, h, m * 0.12f);
                canvas.DrawRoundRect(x + 4 * rs, y + 4 * rs, w - 8 * rs, h - 8 * rs, m * 0.08f, m * 0.08f, stroke);
                break;
            case "FloorLamp":
            case "TableLamp":
            case "PendantLamp":
                CI(x + w / 2, y + h / 2, m / 2);
                canvas.DrawCircle(x + w / 2, y + h / 2, m * 0.2f, stroke);
                break;
            case "Plant":
                CI(x + w / 2, y + h / 2, m / 2);
                canvas.DrawCircle(x + w / 2, y + h / 2, m * 0.26f, stroke);
                break;
            case "AirConditioner":
                RR(x, y, w, h, m / 2);
                LN(x + w * 0.1f, y + h * 0.65f, x + w * 0.9f, y + h * 0.65f);
                break;
            case "Tv":
            case "Monitor":
            case "Mirror":
            case "WallArt":
            case "Curtain":
                RR(x, y, w, h, 1 * rs);
                break;
            default:
                RR(x, y, w, h, 3 * rs);
                break;
        }
    }

    /// <summary>门窗落位预览：在墙上压一条半透明色带，两端画竖线标出宽度。</summary>
    private void DrawOpeningGhost(SKCanvas canvas, FloorPlanDocument.WallDto wall, double from, double to, SKColor color,
        Func<float, float> PX, Func<float, float> PY, Func<float, float> SL)
    {
        var rs = (float)_renderScale;
        double lo = Math.Min(from, to), hi = Math.Max(from, to);
        float x, y, w, h;
        if (wall.AlongX)
        {
            x = PX((float)lo);
            y = PY((float)wall.At) - 5 * rs;
            w = SL((float)(hi - lo));
            h = 10 * rs;
        }
        else
        {
            x = PX((float)wall.At) - 5 * rs;
            y = PY((float)lo);
            w = 10 * rs;
            h = SL((float)(hi - lo));
        }
        using (var fill = new SKPaint { Color = color.WithAlpha(0x38), IsAntialias = true })
            canvas.DrawRect(x, y, Math.Max(2, w), Math.Max(2, h), fill);
        using var bar = new SKPaint { Color = color, StrokeWidth = 2.4f * rs, IsAntialias = true, StrokeCap = SKStrokeCap.Round };
        if (wall.AlongX)
        {
            canvas.DrawLine(x, y, x, y + h, bar);
            canvas.DrawLine(x + w, y, x + w, y + h, bar);
        }
        else
        {
            canvas.DrawLine(x, y, x + w, y, bar);
            canvas.DrawLine(x, y + h, x + w, y + h, bar);
        }
    }

    /// <summary>
    /// 门的门扇 + 开启弧：合页可在洞口任一端，门扇朝墙任一侧打开。
    /// 2D 平画显示用，落地后的方向也可以再改。
    /// </summary>
    private void DrawDoorGlyph(SKCanvas canvas, FloorPlanDocument.WallDto wall, double f, double t,
        bool hingeAtEnd, int side, SKColor color,
        Func<double, float> px, Func<double, float> py, Func<double, float> sl)
    {
        var rs = (float)_renderScale;
        var span = t - f;
        if (span < 0.12) return;
        side = side < 0 ? -1 : 1;
        var hinge = hingeAtEnd ? t : f;
        var other = hingeAtEnd ? f : t;
        double hx, hy, ox, oy, lx, ly;
        if (wall.AlongX)
        {
            hx = hinge; hy = wall.At;
            ox = other; oy = wall.At;
            lx = hinge; ly = wall.At + side * span;
        }
        else
        {
            hx = wall.At; hy = hinge;
            ox = wall.At; oy = other;
            lx = wall.At + side * span; ly = hinge;
        }

        var hpx = px(hx);
        var hpy = py(hy);
        using (var leaf = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeWidth = Math.Max(1.6f, 2.6f * rs),
            Color = color,
            IsAntialias = true,
            StrokeCap = SKStrokeCap.Round
        })
            canvas.DrawLine(hpx, hpy, px(lx), py(ly), leaf);

        var a0 = Math.Atan2(oy - hy, ox - hx);
        var a1 = Math.Atan2(ly - hy, lx - hx);
        var sweep = a1 - a0;
        while (sweep > Math.PI) sweep -= Math.PI * 2;
        while (sweep < -Math.PI) sweep += Math.PI * 2;
        var r = sl(span);
        var rect = new SKRect(hpx - r, hpy - r, hpx + r, hpy + r);
        using var arc = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeWidth = Math.Max(1.2f, 1.6f * rs),
            Color = color.WithAlpha(0xB0),
            IsAntialias = true
        };
        canvas.DrawArc(rect, (float)(a0 * 180 / Math.PI), (float)(sweep * 180 / Math.PI), false, arc);
    }

    private void DrawWall(SKCanvas canvas, FloorPlanDocument.WallDto wall, CanvasPalette pal,
        Func<double, float> px, Func<double, float> py, Func<double, float> sl)
    {
        var a = Math.Min(wall.From, wall.To);
        var b = Math.Max(wall.From, wall.To);

        var ops = (wall.Openings ?? new List<FloorPlanDocument.OpeningDto>())
            .OrderBy(o => Math.Min(o.From, o.To))
            .ToList();

        double cursor = a;
        foreach (var op in ops)
        {
            double f = Math.Max(a, Math.Min(op.From, op.To));
            double t = Math.Min(b, Math.Max(op.From, op.To));
            if (t <= cursor) continue;
            if (f > cursor) DrawWallSpan(canvas, wall, cursor, f, pal, px, py, sl);
            cursor = Math.Max(cursor, t);
        }
        if (cursor < b) DrawWallSpan(canvas, wall, cursor, b, pal, px, py, sl);

        // 门洞：门扇线 + 开启弧
        foreach (var op in ops)
        {
            if (!string.Equals(op.Kind, "Door", StringComparison.OrdinalIgnoreCase)) continue;
            double f = Math.Max(a, Math.Min(op.From, op.To));
            double t = Math.Min(b, Math.Max(op.From, op.To));
            if (t - f < 0.15) continue;
            // 门洞再用同色淡带 + 两端短横线压一遍，保证一眼能认出这里开了门
            DrawOpeningGhost(canvas, wall, f, t, pal.OpeningDoor.WithAlpha(0xC0), (x) => px(x), (x) => py(x), (x) => sl(x));
            DrawDoorGlyph(canvas, wall, f, t, op.HingeAtEnd, op.Side == 0 ? 1 : op.Side,
                pal.OpeningDoor, px, py, sl);
        }
        // 窗洞：两条平行细线表示玻璃面，中间一条横线表示窗框
        foreach (var op in ops)
        {
            if (!string.Equals(op.Kind, "Window", StringComparison.OrdinalIgnoreCase)) continue;
            double f = Math.Max(a, Math.Min(op.From, op.To));
            double t = Math.Min(b, Math.Max(op.From, op.To));
            if (t - f < 0.1) continue;
            var rs = (float)_renderScale;
            DrawOpeningGhost(canvas, wall, f, t, pal.OpeningWindow.WithAlpha(0xC0),
                (x) => px(x), (x) => py(x), (x) => sl(x));
            using var glass = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = Math.Max(1.6f, 2.2f * rs),
                Color = pal.OpeningWindow,
                IsAntialias = true
            };
            if (wall.AlongX)
            {
                var y = py(wall.At);
                canvas.DrawLine(px(f), y - 3 * rs, px(t), y - 3 * rs, glass);
                canvas.DrawLine(px(f), y + 3 * rs, px(t), y + 3 * rs, glass);
                canvas.DrawLine(px(f), y, px(t), y, glass);
            }
            else
            {
                var x = px(wall.At);
                canvas.DrawLine(x - 3 * rs, py(f), x - 3 * rs, py(t), glass);
                canvas.DrawLine(x + 3 * rs, py(f), x + 3 * rs, py(t), glass);
                canvas.DrawLine(x, py(f), x, py(t), glass);
            }
        }
    }

    private void DrawWallSpan(SKCanvas canvas, FloorPlanDocument.WallDto wall, double s0, double s1,
        CanvasPalette pal, Func<double, float> px, Func<double, float> py, Func<double, float> sl)
    {
        if (s1 - s0 <= 0.001) return;
        // 编辑器里墙体一律画成单线：厚度只留给 2.5D 渲染，避免和底图对不齐
        using var paint = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeWidth = Math.Max(2f, 3f * (float)_renderScale),
            Color = pal.WallStroke,
            IsAntialias = true,
            StrokeCap = SKStrokeCap.Round
        };
        if (wall.AlongX)
            canvas.DrawLine(px(s0), py(wall.At), px(s1), py(wall.At), paint);
        else
            canvas.DrawLine(px(wall.At), py(s0), px(wall.At), py(s1), paint);
    }

    /// <summary>一段墙的两个端点（米）。</summary>
    private static (Point A, Point B) WallEnds(FloorPlanDocument.WallDto w) =>
        w.AlongX
            ? (new Point(w.From, w.At), new Point(w.To, w.At))
            : (new Point(w.At, w.From), new Point(w.At, w.To));

    private static bool NearPoint(Point a, Point b) =>
        Math.Abs(a.X - b.X) < 0.02 && Math.Abs(a.Y - b.Y) < 0.02;

    /// <summary>
    /// 按住墙体端点：拖这个拐角往前走，挂在它上面的每一段墙都跟着调。
    /// 只会沿横或竖走（取拖动的主方向），拐角相连的横墙改长度、竖墙整体平移，反之亦然。
    /// </summary>
    private sealed class VertexDrag
    {
        public Point Origin;
        public readonly List<(FloorPlanDocument.WallDto Wall, bool AtFrom, bool AlongX, double At, double From, double To)> Movers = new();
    }

    /// <summary>鼠标附近 10 px 内有没有墙体端点，有就把挂在它上面的墙都收集起来。</summary>
    private VertexDrag? HitWallVertex(Point m)
    {
        var tol = 10 / _scale;
        var bestD = tol;
        var found = false;
        var best = default(Point);
        foreach (var w in _doc.Walls)
        {
            var (a, b) = WallEnds(w);
            foreach (var q in new[] { a, b })
            {
                var d = Math.Sqrt((q.X - m.X) * (q.X - m.X) + (q.Y - m.Y) * (q.Y - m.Y));
                if (d >= bestD) continue;
                bestD = d;
                best = q;
                found = true;
            }
        }

        if (!found) return null;

        var drag = new VertexDrag { Origin = best };
        foreach (var w in _doc.Walls)
        {
            var (a, b) = WallEnds(w);
            if (NearPoint(a, best)) drag.Movers.Add((w, true, w.AlongX, w.At, w.From, w.To));
            else if (NearPoint(b, best)) drag.Movers.Add((w, false, w.AlongX, w.At, w.From, w.To));
        }

        return drag.Movers.Count == 0 ? null : drag;
    }

    /// <summary>端点拖动落点约束：只沿一个方向，优先吸到同一条线上的其它墙角，其次按 5 cm 网格。</summary>
    private Point ConstrainVertexMove(Point origin, Point m)
    {
        var dx = m.X - origin.X;
        var dy = m.Y - origin.Y;
        var horizontal = Math.Abs(dx) >= Math.Abs(dy);
        var free = horizontal ? origin.X + dx : origin.Y + dy;
        var fixedPos = horizontal ? origin.Y : origin.X;
        var tol = 10 / _scale;

        var best = free;
        var bestD = tol;
        foreach (var w in _doc.Walls)
        {
            var (a, b) = WallEnds(w);
            foreach (var q in new[] { a, b })
            {
                if (NearPoint(q, origin)) continue;   // 自己这个端点不参与吸附，否则起步有死区
                if (Math.Abs((horizontal ? q.Y : q.X) - fixedPos) > 0.20) continue;
                var v = horizontal ? q.X : q.Y;
                var d = Math.Abs(v - free);
                if (d < bestD)
                {
                    bestD = d;
                    best = v;
                }
            }
        }

        if (bestD >= tol) best = Math.Round(free / 0.05) * 0.05;
        return horizontal
            ? new Point(Math.Round(best, 3), Math.Round(origin.Y, 3))
            : new Point(Math.Round(origin.X, 3), Math.Round(best, 3));
    }

    /// <summary>按抓取时的原始几何整体重算，不会因为多次拖动把墙越拉越长。</summary>
    private void ApplyVertexMove(VertexDrag vd, Point target)
    {
        var dx = target.X - vd.Origin.X;
        var dy = target.Y - vd.Origin.Y;
        if (Math.Abs(dx) < 1e-4 && Math.Abs(dy) < 1e-4) return;

        // 先算一遍：任何一段被拖成 5 cm 以下、或者被拖到翻面，就整次不动，免得拖出退化墙
        foreach (var mover in vd.Movers)
        {
            var (_, from, to) = VertexMoveValues(mover, dx, dy);
            var len = to - from;
            var origLen = mover.To - mover.From;
            if (Math.Abs(len) < 0.05) return;
            if (origLen * len < 0) return;   // 不允许越过另一头翻面（门洞位置会跟着错）
        }

        foreach (var mover in vd.Movers)
        {
            var (at, from, to) = VertexMoveValues(mover, dx, dy);
            mover.Wall.At = Math.Round(at, 3);
            mover.Wall.From = Math.Round(from, 3);
            mover.Wall.To = Math.Round(to, 3);
        }
    }

    private static (double At, double From, double To) VertexMoveValues(
        (FloorPlanDocument.WallDto Wall, bool AtFrom, bool AlongX, double At, double From, double To) mover,
        double dx, double dy)
    {
        if (mover.AlongX)
        {
            // 横墙：端点沿 X 伸缩，Y 方向整体平移
            var at = mover.At + dy;
            var from = mover.AtFrom ? mover.From + dx : mover.From;
            var to = mover.AtFrom ? mover.To : mover.To + dx;
            return (at, from, to);
        }

        // 竖墙：端点沿 Y 伸缩，X 方向整体平移
        var vat = mover.At + dx;
        var vfrom = mover.AtFrom ? mover.From + dy : mover.From;
        var vto = mover.AtFrom ? mover.To : mover.To + dy;
        return (vat, vfrom, vto);
    }

    /// <summary>删掉长度几乎为 0 的墙（端点被拖到重合时会留下残段）。</summary>
    private void DropDegenerateWalls()
    {
        for (var i = _doc.Walls.Count - 1; i >= 0; i--)
        {
            var w = _doc.Walls[i];
            if (Math.Abs(w.To - w.From) >= 0.05) continue;
            _doc.Walls.RemoveAt(i);
        }
    }

    /// <summary>拖完端点后：合并同线墙体、丢掉残段、刷新选择与状态。</summary>
    private void FinishVertexDrag()
    {
        DropDegenerateWalls();
        MergeWalls();
        ClearSelection();
        RenderCanvas();
        UpdateStatus("墙体端点已移动");
    }

    private void OnCanvasPressed(object? sender, PointerPressedEventArgs e)
    {
        // 侧栏已改成不挡画布的竖向面板：放置家具 / 设备 / 门窗时保持展开，方便连续换下一个
        if (_tool is not ("furniture" or "device" or "door")) ClosePalettes();
        var p = e.GetPosition(CanvasHost);
        var props = e.GetCurrentPoint(CanvasHost).Properties;
        e.Pointer.Capture(CanvasHost);

        if (props.IsRightButtonPressed || props.IsMiddleButtonPressed)
        {
            // 画墙链进行中：右键 = 结束本段，不抢去平移
            if (props.IsRightButtonPressed && _wallChain)
            {
                EndWallChain();
                return;
            }
            if (props.IsRightButtonPressed && _tool is "furniture" or "device" or "door")
            {
                // 右键 = 取消这次放置，回到选择模式（不弹门窗面板，也不会开始平移）
                _pointerMeters = null;
                SelectTool("select");
                RenderCanvas();
                return;
            }
            _doorDragWall = null;
            _drag = DragMode.Pan;
            _lastPixel = p;
            return;
        }

        var m = PixelToMeters(p);
        var sm = new Point(Snap(m.X), Snap(m.Y));

        switch (_tool)
        {
            case "select":
            {
                // 按住墙体端点 = 拖这个拐角（横平竖直），挂在它上面的墙一起跟着走
                if (HitWallVertex(m) is { } vtx)
                {
                    _vertexDrag = vtx;
                    _vertexPushed = false;
                    _moving = null;
                    _selection = null;
                    _drag = DragMode.MoveWallVertex;
                    ClearSelection();
                    RenderCanvas();
                    UpdateStatus("按住端点拖动：只会沿横 / 竖移动，松开即落位");
                    break;
                }

                // 再判角点手柄：选中家具后拖四角改宽深
                var handle = HitSelectionHandle(p);
                if (handle >= 0 && _selection is { Type: "furniture" } selHandle
                    && selHandle.Index < _doc.Furniture.Count)
                {
                    var f0 = _doc.Furniture[selHandle.Index];
                    _resizing = (selHandle.Type, selHandle.Index, handle, [f0.X, f0.Y, f0.W, f0.D]);
                    _resizePushed = false;
                    _drag = DragMode.ResizeItem;
                    break;
                }

                // 门窗优先：点中墙上的洞口就选中它，属性面板里可以改宽度与开启方向
                if (HitOpening(m) is { } opHit)
                {
                    _selection = ("opening", 0);
                    _selOpeningWall = opHit.Wall;
                    _selOpening = opHit.Op;
                    _moving = null;
                    _drag = DragMode.None;
                    BuildProps();
                    RenderCanvas();
                    break;
                }

                var hit = HitTest(sm);
                _selection = hit;
                BuildProps();
                if (hit is { } hitVal)
                {
                    _moving = (hitVal.Type, hitVal.Index, sm, SnapshotItem(hitVal));
                    _movePushed = false;
                    _drag = DragMode.MoveItem;
                }
                else
                {
                    _moving = null;
                    _drag = DragMode.None;
                }
                RenderCanvas();
                break;
            }
            case "room":
                _drag = DragMode.DrawRoom;
                _drawFrom = sm;
                _drawTo = sm;
                RenderCanvas();
                break;
            case "wall":
            {
                // 单击落点连续画线：第一下精确从鼠标位置起笔，之后段段相连
                if (!_wallChain)
                {
                    _wallChain = true;
                    _wallLast = new Point(Math.Round(m.X, 2), Math.Round(m.Y, 2));
                    _wallChainStart = _wallLast;
                    _wallChainPath.Clear();
                    _wallChainPath.Add(_wallLast);
                    _pointerMeters = m;
                    RenderCanvas();
                    UpdateStatus("起点已落，继续单击下一处转角");
                }
                else
                {
                    CommitWallTo(SnapChainPoint(m));
                }
                break;
            }
            case "furniture":
                PlaceFurniture(m);
                break;
            case "device":
                PlaceDevice(m);
                break;
            case "door":
                // 点一下 = 按设定宽度居中开门；按住拖 = 在墙上拖出一段门窗
                BeginDoorDrag(m, p);
                break;
            case "movebase":
                _drag = DragMode.MoveBase;
                _lastPixel = p;
                _baseDragPushed = false;
                break;
            case "calibrate":
                if (_calibA is null)
                {
                    _calibA = m;
                    _pointerMeters = m;
                    UpdateStatus($"校准起点 ({m.X:0.00}, {m.Y:0.00}) 已取，再点这段长度的终点");
                }
                else
                {
                    CompleteCalibrationAsync(_calibA.Value, m);
                }
                RenderCanvas();
                break;
        }
    }

    /// <summary>选中框四角手柄命中：按设备像素判断，返回 0=左上 1=右上 2=左下 3=右下。</summary>
    private int HitSelectionHandle(Point logicalP)
    {
        if (_selection is not { } sel) return -1;
        var (rx, ry, rw, rh) = SelectionRect(sel);
        if (rw <= 0 || rh <= 0) return -1;
        var dx = logicalP.X * _renderScale;
        var dy = logicalP.Y * _renderScale;
        var tol = 10 * _renderScale;
        var corners = new (float X, float Y)[] { (rx, ry), (rx + rw, ry), (rx, ry + rh), (rx + rw, ry + rh) };
        for (var i = 0; i < corners.Length; i++)
            if (Math.Abs(dx - corners[i].X) <= tol && Math.Abs(dy - corners[i].Y) <= tol) return i;
        return -1;
    }

    private void OnCanvasMoved(object? sender, PointerEventArgs e)
    {
        var p = e.GetPosition(CanvasHost);
        if (_tool is "furniture" or "device" or "door" or "calibrate" || _wallChain)
        {
            _pointerMeters = PixelToMeters(p);
            RequestRender();
        }

        // 悬在墙体端点上时换光标，提示这里可以按住拖动
        if (_tool == "select" && _drag == DragMode.None)
        {
            var overVertex = HitWallVertex(PixelToMeters(p)) is not null;
            CanvasHost.Cursor = overVertex ? new Cursor(StandardCursorType.SizeAll) : Cursor.Default;
        }
        switch (_drag)
        {
            case DragMode.Pan:
            {
                var delta = p - _lastPixel;
                _pan = new Point(_pan.X + delta.X, _pan.Y + delta.Y);
                _lastPixel = p;
                RequestRender();
                break;
            }
            case DragMode.DrawRoom:
            {
                var mp = PixelToMeters(p);
                _drawTo = new Point(Snap(mp.X), Snap(mp.Y));
                RequestRender();
                break;
            }
            case DragMode.MoveItem when _moving is { } mv:
            {
                var m = PixelToMeters(p);
                // 家具 / 设备拖动不做 0.1m 网格吸附：跟着鼠标无级走，只保留 1mm 精度防抖
                var dx = Math.Round(m.X - mv.Start.X, 3);
                var dy = Math.Round(m.Y - mv.Start.Y, 3);
                if (Math.Abs(dx) < 0.0005 && Math.Abs(dy) < 0.0005) break;
                if (!_movePushed) { PushHistory(); _movePushed = true; }
                ApplyItemDelta(mv.Type, mv.Index, mv.Orig, dx, dy);
                RequestRender();
                break;
            }
            case DragMode.ResizeItem when _resizing is { } rs:
            {
                var m = PixelToMeters(p);
                if (!_resizePushed) { PushHistory(); _resizePushed = true; }
                ResizeFurniture(rs.Index, rs.Corner, rs.Orig, Math.Round(m.X, 3), Math.Round(m.Y, 3));
                RequestRender();
                break;
            }
            case DragMode.MoveBase:
            {
                var delta = p - _lastPixel;
                _lastPixel = p;
                if (!_baseDragPushed) { PushHistory(); _baseDragPushed = true; }
                _doc.BaseImageOffsetX += delta.X / _scale;
                _doc.BaseImageOffsetY += delta.Y / _scale;
                RenderCanvas();
                break;
            }
            case DragMode.MoveWallVertex when _vertexDrag is { } vd:
            {
                var m = PixelToMeters(p);
                var target = ConstrainVertexMove(vd.Origin, m);
                if (Math.Abs(target.X - vd.Origin.X) < 1e-4 && Math.Abs(target.Y - vd.Origin.Y) < 1e-4) break;
                if (!_vertexPushed) { PushHistory(); _vertexPushed = true; }
                ApplyVertexMove(vd, target);
                RequestRender();
                break;
            }
            case DragMode.DrawDoor:
                UpdateDoorDrag(PixelToMeters(p));
                break;
        }
    }

    /// <summary>拖四角改家具宽深：对角保持不动，最小 5cm。</summary>
    private void ResizeFurniture(int index, int corner, double[] orig, double mx, double my)
    {
        if (index < 0 || index >= _doc.Furniture.Count) return;
        var f = _doc.Furniture[index];
        var ox = orig[0];
        var oy = orig[1];
        var ow = Math.Max(0.05, orig[2]);
        var od = Math.Max(0.05, orig[3]);
        var right = ox + ow;
        var bottom = oy + od;

        switch (corner)
        {
            case 0: // 左上
                f.X = Math.Min(mx, right - 0.05);
                f.Y = Math.Min(my, bottom - 0.05);
                f.W = right - f.X;
                f.D = bottom - f.Y;
                break;
            case 1: // 右上
                f.X = ox;
                f.Y = Math.Min(my, bottom - 0.05);
                f.W = Math.Max(0.05, mx - ox);
                f.D = bottom - f.Y;
                break;
            case 2: // 左下
                f.X = Math.Min(mx, right - 0.05);
                f.Y = oy;
                f.W = right - f.X;
                f.D = Math.Max(0.05, my - oy);
                break;
            default: // 右下
                f.X = ox;
                f.Y = oy;
                f.W = Math.Max(0.05, mx - ox);
                f.D = Math.Max(0.05, my - oy);
                break;
        }
    }

    private void OnCanvasReleased(object? sender, PointerReleasedEventArgs e)
    {
        switch (_drag)
        {
            case DragMode.DrawRoom:
            {
                var (fx, fy) = (_drawFrom.X, _drawFrom.Y);
                var (tx, ty) = (_drawTo.X, _drawTo.Y);
                var x0 = Math.Min(fx, tx);
                var y0 = Math.Min(fy, ty);
                var x1 = Math.Max(fx, tx);
                var y1 = Math.Max(fy, ty);
                if (x1 - x0 >= 0.8 && y1 - y0 >= 0.8) AddRoom(x0, y0, x1, y1);
                _drag = DragMode.None;
                RenderCanvas();
                break;
            }
            case DragMode.MoveItem:
                if (_moving is { Type: "wall" })
                {
                    MergeWalls();
                }
                _moving = null;
                _drag = DragMode.None;
                if (_selection is { Type: "wall" } selWall && selWall.Index >= _doc.Walls.Count)
                    _selection = null;
                if (_movePushed)
                {
                    BuildProps();
                    UpdateStatus();
                }
                break;
            case DragMode.ResizeItem:
                _resizing = null;
                _drag = DragMode.None;
                if (_resizePushed)
                {
                    BuildProps();
                    UpdateStatus("家具尺寸已更新");
                }
                break;
            case DragMode.MoveBase:
                _drag = DragMode.None;
                if (_baseDragPushed)
                {
                    SyncBaseWidthNum();
                    UpdateStatus();
                }
                break;
            case DragMode.MoveWallVertex:
                _drag = DragMode.None;
                _vertexDrag = null;
                if (_vertexPushed) FinishVertexDrag();
                break;
            case DragMode.DrawDoor:
                CommitDoorDrag();
                break;
            default:
                _drag = DragMode.None;
                break;
        }
        UpdateStatus();
        e.Pointer.Capture(null);
    }

    private void OnCanvasWheel(object? sender, PointerWheelEventArgs e)
    {
        var p = e.GetPosition(CanvasHost);
        var before = PixelToMeters(p);
        _scale = Math.Clamp(_scale * (e.Delta.Y > 0 ? 1.15 : 1 / 1.15), 15, 400);
        var pixelX = p.X;
        var pixelY = p.Y;
        _pan = new Point(pixelX - before.X * _scale, pixelY - before.Y * _scale);
        RequestRender();
        e.Handled = true;
    }

    private void OnCanvasLeave(object? sender, PointerEventArgs e)
    {
        if (_pointerMeters is not null)
        {
            _pointerMeters = null;
            RenderCanvas();
        }
        if (_drag == DragMode.DrawRoom)
        {
            _drag = DragMode.None;
            RenderCanvas();
        }
    }

    // ================= 命中与编辑 =================

    /// <summary>点选门窗：命中墙线上的洞口范围即视为选中（优先级高于墙本身）。</summary>
    private (FloorPlanDocument.WallDto Wall, FloorPlanDocument.OpeningDto Op)? HitOpening(Point m)
    {
        var tol = 12 / _scale;
        foreach (var w in _doc.Walls)
        {
            var normal = w.AlongX ? m.Y : m.X;
            if (Math.Abs(normal - w.At) > 0.12) continue;
            var along = w.AlongX ? m.X : m.Y;
            foreach (var op in w.Openings)
            {
                var f = Math.Min(op.From, op.To);
                var t = Math.Max(op.From, op.To);
                if (along >= f - tol && along <= t + tol) return (w, op);
            }
        }
        return null;
    }

    private (string Type, int Index)? HitTest(Point m)
    {
        // 命中优先级：设备 > 家具 > 墙 > 房间
        for (var i = _doc.Devices.Count - 1; i >= 0; i--)
        {
            var d = _doc.Devices[i];
            if (Math.Abs(m.X - d.X) <= 0.3 && Math.Abs(m.Y - d.Y) <= 0.3)
                return ("device", i);
        }
        for (var i = _doc.Furniture.Count - 1; i >= 0; i--)
        {
            var f = _doc.Furniture[i];
            if (m.X >= f.X && m.X <= f.X + f.W && m.Y >= f.Y && m.Y <= f.Y + f.D)
                return ("furniture", i);
        }
        for (var i = _doc.Walls.Count - 1; i >= 0; i--)
        {
            var w = _doc.Walls[i];
            var half = Math.Max(0.15, w.Thickness / 2 + 0.05);
            if (w.AlongX)
            {
                if (Math.Abs(m.Y - w.At) <= half && m.X >= Math.Min(w.From, w.To) - 0.05 && m.X <= Math.Max(w.From, w.To) + 0.05)
                    return ("wall", i);
            }
            else
            {
                if (Math.Abs(m.X - w.At) <= half && m.Y >= Math.Min(w.From, w.To) - 0.05 && m.Y <= Math.Max(w.From, w.To) + 0.05)
                    return ("wall", i);
            }
        }
        for (var i = _doc.Rooms.Count - 1; i >= 0; i--)
        {
            if (PointInPolygon(m, _doc.Rooms[i].Polygon))
                return ("room", i);
        }
        return null;
    }

    private static bool PointInPolygon(Point p, IReadOnlyList<FloorPlanDocument.PointDto> poly)
    {
        var inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var pi = poly[i];
            var pj = poly[j];
            if ((pi.Y > p.Y) != (pj.Y > p.Y) &&
                p.X < (pj.X - pi.X) * (p.Y - pi.Y) / (pj.Y - pi.Y) + pi.X)
                inside = !inside;
        }
        return inside;
    }

    private double[] SnapshotItem((string Type, int Index) sel) => sel.Type switch
    {
        "furniture" => [_doc.Furniture[sel.Index].X, _doc.Furniture[sel.Index].Y],
        "device" => [_doc.Devices[sel.Index].X, _doc.Devices[sel.Index].Y],
        "wall" => [_doc.Walls[sel.Index].At, _doc.Walls[sel.Index].From, _doc.Walls[sel.Index].To],
        "room" => _doc.Rooms[sel.Index].Polygon.SelectMany(p => new[] { p.X, p.Y }).ToArray(),
        _ => []
    };

    private void ApplyItemDelta(string type, int index, double[] orig, double dx, double dy)
    {
        switch (type)
        {
            case "furniture" when index < _doc.Furniture.Count:
                _doc.Furniture[index].X = orig[0] + dx;
                _doc.Furniture[index].Y = orig[1] + dy;
                break;
            case "device" when index < _doc.Devices.Count:
                _doc.Devices[index].X = orig[0] + dx;
                _doc.Devices[index].Y = orig[1] + dy;
                break;
            case "wall" when index < _doc.Walls.Count:
                var w = _doc.Walls[index];
                if (w.AlongX) w.At = orig[0] + dy;
                else w.At = orig[0] + dx;
                w.From = orig[1] + (w.AlongX ? dx : dy);
                w.To = orig[2] + (w.AlongX ? dx : dy);
                break;
            case "room" when index < _doc.Rooms.Count:
            {
                var poly = _doc.Rooms[index].Polygon;
                for (var i = 0; i * 2 + 1 < orig.Length && i < poly.Count; i++)
                {
                    poly[i].X = orig[i * 2] + dx;
                    poly[i].Y = orig[i * 2 + 1] + dy;
                }
                break;
            }
        }
    }

    private void DeleteItem((string Type, int Index) sel)
    {
        switch (sel.Type)
        {
            case "room" when sel.Index < _doc.Rooms.Count: _doc.Rooms.RemoveAt(sel.Index); break;
            case "wall" when sel.Index < _doc.Walls.Count: _doc.Walls.RemoveAt(sel.Index); break;
            case "furniture" when sel.Index < _doc.Furniture.Count: _doc.Furniture.RemoveAt(sel.Index); break;
            case "device" when sel.Index < _doc.Devices.Count: _doc.Devices.RemoveAt(sel.Index); break;
            case "opening":
                if (_selOpeningWall is { } ow && _selOpening is { } op) ow.Openings.Remove(op);
                break;
        }
    }

    private void AddRoom(double x0, double y0, double x1, double y1)
    {
        PushHistory();
        var n = _doc.Rooms.Count + 1;
        var room = new FloorPlanDocument.RoomDto
        {
            Id = $"room{n}_{DateTime.Now:HHmmss}",
            Name = $"房间{n}",
            FloorColor = FloorColors[(n - 1) % FloorColors.Length],
            Pattern = "Wood"
        };
        room.Polygon.Add(new FloorPlanDocument.PointDto(x0, y0));
        room.Polygon.Add(new FloorPlanDocument.PointDto(x1, y0));
        room.Polygon.Add(new FloorPlanDocument.PointDto(x1, y1));
        room.Polygon.Add(new FloorPlanDocument.PointDto(x0, y1));
        _doc.Rooms.Add(room);
        _selection = ("room", _doc.Rooms.Count - 1);
        BuildProps();
        UpdateStatus();
    }

    /// <summary>点周围最近的四面墙围出的空间（还没画房间时用它判断家具该多大）。</summary>
    private (double X0, double Y0, double X1, double Y1)? EstimateWallBox(Point p)
    {
        var left = double.MinValue;
        var right = double.MaxValue;
        var top = double.MinValue;
        var bottom = double.MaxValue;
        var hasL = false;
        var hasR = false;
        var hasT = false;
        var hasB = false;
        foreach (var wall in _doc.Walls)
        {
            var lo = Math.Min(wall.From, wall.To);
            var hi = Math.Max(wall.From, wall.To);
            if (wall.AlongX)
            {
                if (p.X < lo - 0.05 || p.X > hi + 0.05) continue;
                if (wall.At < p.Y - 0.05 && wall.At > top) { top = wall.At; hasT = true; }
                if (wall.At > p.Y + 0.05 && wall.At < bottom) { bottom = wall.At; hasB = true; }
            }
            else
            {
                if (p.Y < lo - 0.05 || p.Y > hi + 0.05) continue;
                if (wall.At < p.X - 0.05 && wall.At > left) { left = wall.At; hasL = true; }
                if (wall.At > p.X + 0.05 && wall.At < right) { right = wall.At; hasR = true; }
            }
        }
        if (!hasL || !hasR || !hasT || !hasB) return null;
        if (right - left < 0.3 || bottom - top < 0.3) return null;
        if (right - left > 12 || bottom - top > 12) return null;
        return (left, top, right, bottom);
    }

    /// <summary>家具比房间还大时等比缩小到房间内（留 10% 边距），小房间也能看出落位。</summary>
    private (double W, double D) FitFurnitureSize(double w, double d, Point at)
    {
        foreach (var room in _doc.Rooms)
        {
            if (room.Polygon.Count < 3 || !PointInPolygon(at, room.Polygon)) continue;
            var x0 = room.Polygon.Min(p => p.X);
            var y0 = room.Polygon.Min(p => p.Y);
            var rw = room.Polygon.Max(p => p.X) - x0;
            var rd = room.Polygon.Max(p => p.Y) - y0;
            if (rw < 0.3 || rd < 0.3) return (w, d);
            var k = Math.Min(1, Math.Min(rw * 0.9 / w, rd * 0.9 / d));
            if (k < 1) return (Math.Max(0.25, Math.Round(w * k, 2)), Math.Max(0.25, Math.Round(d * k, 2)));
            return (w, d);
        }
        if (EstimateWallBox(at) is { } box)
        {
            var bw = box.X1 - box.X0;
            var bd = box.Y1 - box.Y0;
            var k = Math.Min(1, Math.Min(bw * 0.82 / w, bd * 0.82 / d));
            if (k < 1) return (Math.Max(0.25, Math.Round(w * k, 2)), Math.Max(0.25, Math.Round(d * k, 2)));
        }
        return (w, d);
    }

    /// <summary>放置家具时贴边吸附：左右边靠近墙线 / 房间边 / 已有家具边就贴上去。</summary>
    private Point SnapFurniturePlacement(double x, double y, double w, double d)
    {
        var tol = 7 / _scale;
        var xs = new List<double>();
        var ys = new List<double>();
        foreach (var wall in _doc.Walls)
        {
            if (wall.AlongX) ys.Add(wall.At);
            else xs.Add(wall.At);
        }
        foreach (var room in _doc.Rooms)
        {
            if (room.Polygon.Count == 0) continue;
            xs.Add(room.Polygon.Min(p => p.X));
            xs.Add(room.Polygon.Max(p => p.X));
            ys.Add(room.Polygon.Min(p => p.Y));
            ys.Add(room.Polygon.Max(p => p.Y));
        }
        foreach (var f in _doc.Furniture)
        {
            xs.Add(f.X);
            xs.Add(f.X + f.W);
            ys.Add(f.Y);
            ys.Add(f.Y + f.D);
        }

        double SnapAxis(double a, double b, List<double> lines)
        {
            var bestA = a;
            var bestB = b;
            var dA = tol;
            var dB = tol;
            foreach (var c in lines)
            {
                var da = Math.Abs(c - a);
                if (da < dA) { dA = da; bestA = c; }
                var db = Math.Abs(c - b);
                if (db < dB) { dB = db; bestB = c; }
            }
            if (dA <= dB) bestB = bestA + (b - a);
            else bestA = bestB - (b - a);
            return bestA;
        }

        var nx = SnapAxis(x, x + w, xs);
        var ny = SnapAxis(y, y + d, ys);
        return new Point(nx, ny);
    }

    private void PlaceFurniture(Point m)
    {
        var kind = CurrentFurnitureKind;
        var idx = Array.FindIndex(FurnitureItems, i => i.Kind == kind);
        var (label, w, d, h) = idx >= 0 ? FurnitureDefaults[idx] : ("", 0.5, 0.5, 0.5);
        (w, d) = FitFurnitureSize(w, d, m);
        PushHistory();
        var (px0, py0) = SnapFurniturePlacement(m.X - w / 2, m.Y - d / 2, w, d);
        var dto = new FloorPlanDocument.FurnitureDto
        {
            Kind = kind.ToString(),
            X = Math.Round(px0, 3),
            Y = Math.Round(py0, 3),
            W = w, D = d, H = h
        };
        _doc.Furniture.Add(dto);
        _selection = ("furniture", _doc.Furniture.Count - 1);
        SelectTool("select");     // 放下就回到选择/移动模式，可直接拖动
        BuildProps();
        RenderCanvas();
        UpdateStatus($"已放置「{label}」· 可直接拖动调整位置");
    }

    private void PlaceDevice(Point m)
    {
        var kind = CurrentDeviceKind;
        var roomId = "";
        foreach (var room in _doc.Rooms)
        {
            if (PointInPolygon(m, room.Polygon))
            {
                roomId = room.Id;
                break;
            }
        }
        PushHistory();
        var z = DeviceZOf(kind);

        string id;
        string name;
        if (_pickedDevice is { } device)
        {
            // 真实设备：did 直接落到点位 id 上，之后接控制按钮就是这台机器
            id = string.IsNullOrWhiteSpace(device.Did) ? $"dev_{DateTime.Now:HHmmss}" : device.Did;
            name = string.IsNullOrWhiteSpace(device.Name) ? "设备" : device.Name;
            if (_doc.Devices.Any(d => d.Id == id))
            {
                UpdateStatus($"「{name}」已经在平面图上了");
                return;
            }
        }
        else
        {
            var label = DeviceItems.First(i => i.Kind == kind).Label;
            var n = _doc.Devices.Count(d => d.Icon == kind.ToString()) + 1;
            id = $"{kind}{n}_{DateTime.Now:HHmmss}";
            name = $"{label}{n}";
        }

        var dto = new FloorPlanDocument.DeviceDto
        {
            Id = id,
            Name = name,
            Icon = kind.ToString(),
            X = Math.Round(m.X, 3),
            Y = Math.Round(m.Y, 3),
            Z = z,
            RoomId = roomId,
            IsOn = false
        };
        _doc.Devices.Add(dto);
        _selection = ("device", _doc.Devices.Count - 1);
        SelectTool("select");     // 放下就回到选择/移动模式，可直接拖动
        BuildProps();
        RenderCanvas();
        UpdateStatus($"已放置设备「{dto.Name}」· 可直接拖动调整位置");
    }

    private (float X, float Y, float W, float H) SelectionRect((string Type, int Index) sel) => sel.Type switch
    {
        "room" when sel.Index < _doc.Rooms.Count => RectOf(_doc.Rooms[sel.Index].Polygon),
        "wall" when sel.Index < _doc.Walls.Count =>
            _doc.Walls[sel.Index].AlongX
                ? Rect(
                    (float)Math.Min(_doc.Walls[sel.Index].From, _doc.Walls[sel.Index].To),
                    (float)(_doc.Walls[sel.Index].At - 0.08),
                    (float)Math.Abs(_doc.Walls[sel.Index].To - _doc.Walls[sel.Index].From),
                    0.16f)
                : Rect(
                    (float)(_doc.Walls[sel.Index].At - 0.08),
                    (float)Math.Min(_doc.Walls[sel.Index].From, _doc.Walls[sel.Index].To),
                    0.16f,
                    (float)Math.Abs(_doc.Walls[sel.Index].To - _doc.Walls[sel.Index].From)),
        "opening" when _selOpeningWall is { } ow && _selOpening is { } oq =>
            ow.AlongX
                ? Rect((float)Math.Min(oq.From, oq.To), (float)(ow.At - 0.1),
                    (float)Math.Abs(oq.To - oq.From), 0.2f)
                : Rect((float)(ow.At - 0.1), (float)Math.Min(oq.From, oq.To),
                    0.2f, (float)Math.Abs(oq.To - oq.From)),
        "furniture" when sel.Index < _doc.Furniture.Count =>
            Rect((float)_doc.Furniture[sel.Index].X, (float)_doc.Furniture[sel.Index].Y,
                (float)_doc.Furniture[sel.Index].W, (float)_doc.Furniture[sel.Index].D),
        "device" when sel.Index < _doc.Devices.Count =>
            Rect((float)(_doc.Devices[sel.Index].X - 0.3), (float)(_doc.Devices[sel.Index].Y - 0.3), 0.6f, 0.6f),
        _ => (0, 0, 0, 0)
    };

    private (float, float, float, float) RectOf(IReadOnlyList<FloorPlanDocument.PointDto> poly)
    {
        if (poly.Count == 0) return (0, 0, 0, 0);
        var x0 = poly.Min(p => p.X);
        var y0 = poly.Min(p => p.Y);
        return Rect((float)x0, (float)y0, (float)(poly.Max(p => p.X) - x0), (float)(poly.Max(p => p.Y) - y0));
    }

    private (float, float, float, float) Rect(float x, float y, float w, float h)
    {
        if (w <= 0 || h <= 0) return (0, 0, 0, 0);
        return ((float)((_pan.X + x * _scale) * _renderScale),
                (float)((_pan.Y + y * _scale) * _renderScale),
                (float)(w * _scale * _renderScale),
                (float)(h * _scale * _renderScale));
    }

    private void ClearSelection()
    {
        _selection = null;
        _selOpeningWall = null;
        _selOpening = null;
        _moving = null;
        BuildProps();
    }

    // ================= 属性面板 =================

    private void MarkPropsDirty()
    {
        if (!_propsDirty && _propsBaseline is not null)
        {
            _undoStack.Add(_propsBaseline);
            if (_undoStack.Count > 60) _undoStack.RemoveAt(0);
            _redoStack.Clear();
        }
        _propsDirty = true;
    }

    private NumericUpDown Num(double value, double min, double max, double step, string format)
    {
        var num = new NumericUpDown
        {
            Value = (decimal)value,
            Minimum = (decimal)min,
            Maximum = (decimal)max,
            Increment = (decimal)step,
            FormatString = format,
            Height = 30
        };
        return num;
    }

    private StackPanel Field(string label, Control control)
    {
        var sp = new StackPanel { Spacing = 3 };
        sp.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = BrushOf("Text3Brush","#99A1B3"),
            FontSize = 11.5
        });
        sp.Children.Add(control);
        return sp;
    }

    private Border DelButton(string text)
    {
        var border = new Border
        {
            Height = 30,
            CornerRadius = new CornerRadius(15),
            Background = new SolidColorBrush(Color.Parse("#3D94383B")),
            BorderBrush = new SolidColorBrush(Color.Parse("#7794383B")),
            BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.Hand),
            Padding = new Thickness(12, 0, 12, 0),
            Margin = new Thickness(0, 4, 0, 0)
        };
        border.Child = new TextBlock
        {
            Text = text,
            VerticalAlignment = VA.Center,
            HorizontalAlignment = HA.Center,
            Foreground = BrushOf("DangerBrush","#FF5A5A")
        };
        return border;
    }

    private void BuildProps()
    {
        _propsBaseline = _doc.ToJson();
        _propsDirty = false;
        PropsStack.Children.Clear();
        PropsPanel.IsVisible = _selection is not null;
        if (_selection is not { } sel) return;

        switch (sel.Type)
        {
            case "room" when sel.Index < _doc.Rooms.Count:
            {
                var room = _doc.Rooms[sel.Index];
                PropsStack.Children.Add(new TextBlock
                {
                    Text = "房间属性",
                    Foreground = BrushOf("TextBrush","#EEF1F6"),
                    FontSize = 14,
                    FontWeight = FontWeight.SemiBold
                });

                var name = new TextBox { Text = room.Name };
                name.TextChanged += (_, _) => { MarkPropsDirty(); room.Name = name.Text ?? ""; RenderCanvas(); };
                PropsStack.Children.Add(Field("名称", name));

                var pattern = new ComboBox
                {
                    ItemsSource = new[] { "木地板", "瓷砖", "地毯" },
                    SelectedIndex = room.Pattern switch { "Tile" => 1, "Carpet" => 2, _ => 0 },
                    HorizontalAlignment = HA.Stretch
                };
                pattern.SelectionChanged += (_, _) =>
                {
                    MarkPropsDirty();
                    room.Pattern = pattern.SelectedIndex switch { 1 => "Tile", 2 => "Carpet", _ => "Wood" };
                    RenderCanvas();
                };
                PropsStack.Children.Add(Field("地面材质", pattern));

                var swatchRow = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
                foreach (var hex in FloorColors)
                {
                    var sw = new Border { Classes = { "Swatch" }, Background = new SolidColorBrush(Color.Parse(hex)) };
                    if (string.Equals(room.FloorColor, hex, StringComparison.OrdinalIgnoreCase))
                        sw.Classes.Add("sel");
                    sw.PointerPressed += (_, _) =>
                    {
                        MarkPropsDirty();
                        room.FloorColor = hex;
                        BuildProps();
                        RenderCanvas();
                    };
                    swatchRow.Children.Add(sw);
                }
                PropsStack.Children.Add(Field("地面颜色", swatchRow));

                var del = DelButton("删除房间");
                del.PointerPressed += (_, _) =>
                {
                    PushHistory();
                    DeleteItem(sel);
                    ClearSelection();
                    RenderCanvas();
                    UpdateStatus("已删除房间");
                };
                PropsStack.Children.Add(del);
                break;
            }
            case "wall" when sel.Index < _doc.Walls.Count:
            {
                var wall = _doc.Walls[sel.Index];
                PropsStack.Children.Add(new TextBlock
                {
                    Text = wall.AlongX ? "墙体属性（横向）" : "墙体属性（纵向）",
                    Foreground = BrushOf("TextBrush","#EEF1F6"),
                    FontSize = 14,
                    FontWeight = FontWeight.SemiBold
                });

                PropsStack.Children.Add(new TextBlock
                {
                    Text = $"高度 1.05 m（所有方案统一，与 2.5D 样张一致）",
                    Foreground = BrushOf("Text2Brush", "#99A1B3"),
                    FontSize = 11.5,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    Margin = new Thickness(0, -2, 0, 6)
                });
                PropsStack.Children.Add(new TextBlock
                {
                    Text = "编辑器里墙按单线绘制，厚度只在 2.5D 渲染时生效，不在这里调。",
                    Foreground = BrushOf("Text2Brush", "#99A1B3"),
                    FontSize = 11.5,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    Margin = new Thickness(0, -2, 0, 6)
                });

                var startNum = Num(wall.AlongX ? Math.Min(wall.From, wall.To) : Math.Min(wall.From, wall.To), -30, 40, 0.05, "0.00");
                startNum.ValueChanged += (_, _) => { MarkPropsDirty(); wall.From = (double)(startNum.Value ?? (decimal)wall.From); RenderCanvas(); };
                PropsStack.Children.Add(Field(wall.AlongX ? "起点 X（米）" : "起点 Y（米）", startNum));

                var endNum = Num(wall.AlongX ? Math.Max(wall.From, wall.To) : Math.Max(wall.From, wall.To), -30, 40, 0.05, "0.00");
                endNum.ValueChanged += (_, _) => { MarkPropsDirty(); wall.To = (double)(endNum.Value ?? (decimal)wall.To); RenderCanvas(); };
                PropsStack.Children.Add(Field(wall.AlongX ? "终点 X（米）" : "终点 Y（米）", endNum));

                var atNum = Num(wall.At, -30, 40, 0.05, "0.00");
                atNum.ValueChanged += (_, _) => { MarkPropsDirty(); wall.At = (double)(atNum.Value ?? (decimal)wall.At); RenderCanvas(); };
                PropsStack.Children.Add(Field(wall.AlongX ? "所在 Y 线" : "所在 X 线", atNum));

                var mergeBtn = new Border
                {
                    Height = 32,
                    CornerRadius = new CornerRadius(8),
                    Background = BrushOf("FieldBgBrush", "#00000000"),
                    BorderBrush = BrushOf("LineBrush", "#22FFFFFF"),
                    BorderThickness = new Thickness(1),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Child = new TextBlock
                    {
                        Text = "并入相邻墙体",
                        FontSize = 12.5,
                        HorizontalAlignment = HA.Center,
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                        Foreground = BrushOf("Text2Brush", "#99A1B3")
                    }
                };
                mergeBtn.PointerPressed += (_, _) =>
                {
                    PushHistory();
                    var n = MergeWalls();
                    ClearSelection();
                    RenderCanvas();
                    UpdateStatus(n > 0 ? $"已合并 {n} 段墙体" : "没有可合并的相邻墙体");
                };
                PropsStack.Children.Add(mergeBtn);

                var material = new ComboBox
                {
                    ItemsSource = new[] { "玻璃", "实体" },
                    SelectedIndex = string.Equals(wall.Material, "Solid", StringComparison.OrdinalIgnoreCase) ? 1 : 0,
                    HorizontalAlignment = HA.Stretch
                };
                material.SelectionChanged += (_, _) =>
                {
                    MarkPropsDirty();
                    wall.Material = material.SelectedIndex == 1 ? "Solid" : "Glass";
                    RenderCanvas();
                };
                PropsStack.Children.Add(Field("材质", material));

                var del = DelButton("删除墙体");
                del.PointerPressed += (_, _) =>
                {
                    PushHistory();
                    DeleteItem(sel);
                    ClearSelection();
                    RenderCanvas();
                    UpdateStatus("已删除墙体");
                };
                PropsStack.Children.Add(del);
                break;
            }
            case "opening" when _selOpeningWall is { } ow && _selOpening is { } op:
            {
                var isWindow = string.Equals(op.Kind, "Window", StringComparison.OrdinalIgnoreCase);
                PropsStack.Children.Add(new TextBlock
                {
                    Text = isWindow ? "窗户属性" : "门属性",
                    Foreground = BrushOf("TextBrush","#EEF1F6"),
                    FontSize = 14,
                    FontWeight = FontWeight.SemiBold
                });

                var wallLo = Math.Min(ow.From, ow.To);
                var wallHi = Math.Max(ow.From, ow.To);
                var maxWidth = Math.Max(0.3, Math.Min(isWindow ? 2.2 : 1.2, wallHi - wallLo - 0.1));
                var widthNum = Num(Math.Abs(op.To - op.From), 0.2, maxWidth, 0.05, "0.00");
                widthNum.ValueChanged += (_, _) =>
                {
                    var w = (double)(widthNum.Value ?? (decimal)Math.Abs(op.To - op.From));
                    var center = (op.From + op.To) / 2;
                    w = Math.Clamp(w, 0.2, maxWidth);
                    var from = Math.Clamp(center - w / 2, wallLo + 0.02, wallHi - 0.02 - w);
                    MarkPropsDirty();
                    op.From = Math.Round(from, 3);
                    op.To = Math.Round(from + w, 3);
                    RenderCanvas();
                };
                PropsStack.Children.Add(Field("宽度（米）", widthNum));

                if (!isWindow)
                {
                    var dirRow = new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        Spacing = 6,
                        Margin = new Thickness(0, 2, 0, 0)
                    };
                    foreach (var (label, hingeEnd, sd) in new[]
                             {
                                 ("左下", false, 1), ("左上", false, -1), ("右下", true, 1), ("右上", true, -1)
                             })
                    {
                        var on = op.HingeAtEnd == hingeEnd && (op.Side == 0 ? 1 : op.Side) == sd;
                        var chip = new Border
                        {
                            Height = 28,
                            Padding = new Thickness(9, 0, 9, 0),
                            CornerRadius = new CornerRadius(8),
                            Cursor = new Cursor(StandardCursorType.Hand),
                            Background = on
                                ? BrushOf("AccentSoftBrush", "#332E74C0")
                                : BrushOf("FieldBgBrush", "#00000000"),
                            BorderBrush = BrushOf("LineBrush", "#22FFFFFF"),
                            BorderThickness = new Thickness(1)
                        };
                        chip.Child = new TextBlock
                        {
                            Text = label,
                            FontSize = 11.5,
                            VerticalAlignment = VA.Center,
                            HorizontalAlignment = HA.Center,
                            Foreground = BrushOf(on ? "TextBrush" : "Text2Brush", on ? "#EEF1F6" : "#99A1B3")
                        };
                        chip.PointerPressed += (_, _) =>
                        {
                            MarkPropsDirty();
                            op.HingeAtEnd = hingeEnd;
                            op.Side = sd;
                            BuildProps();
                            RenderCanvas();
                            UpdateStatus("门的开启方向已更新");
                        };
                        dirRow.Children.Add(chip);
                    }
                    PropsStack.Children.Add(Field("开启方向", dirRow));
                    PropsStack.Children.Add(new TextBlock
                    {
                        Text = "拖放门窗时方向会跟着鼠标走，落位后也可以在这里改。",
                        Foreground = BrushOf("Text2Brush", "#99A1B3"),
                        FontSize = 11.5,
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                        Margin = new Thickness(0, -2, 0, 4)
                    });
                }

                var del = DelButton(isWindow ? "删除窗户" : "删除门");
                del.PointerPressed += (_, _) =>
                {
                    PushHistory();
                    DeleteItem(sel);
                    ClearSelection();
                    RenderCanvas();
                    UpdateStatus(isWindow ? "已删除窗户" : "已删除门");
                };
                PropsStack.Children.Add(del);
                break;
            }
            case "furniture" when sel.Index < _doc.Furniture.Count:
            {
                var f = _doc.Furniture[sel.Index];
                PropsStack.Children.Add(new TextBlock
                {
                    Text = $"家具 · {KindShortName(f.Kind)}",
                    Foreground = BrushOf("TextBrush","#EEF1F6"),
                    FontSize = 14,
                    FontWeight = FontWeight.SemiBold
                });

                var w = Num(f.W, 0.05, 10, 0.05, "0.00");
                w.ValueChanged += (_, _) => { MarkPropsDirty(); f.W = (double)(w.Value ?? (decimal)f.W); RenderCanvas(); };
                PropsStack.Children.Add(Field("宽 W（米）", w));
                var d = Num(f.D, 0.05, 10, 0.05, "0.00");
                d.ValueChanged += (_, _) => { MarkPropsDirty(); f.D = (double)(d.Value ?? (decimal)f.D); RenderCanvas(); };
                PropsStack.Children.Add(Field("深 D（米）", d));
                var h = Num(f.H, 0, 4, 0.05, "0.00");
                h.ValueChanged += (_, _) => { MarkPropsDirty(); f.H = (double)(h.Value ?? (decimal)f.H); };
                PropsStack.Children.Add(Field("高 H（米）", h));
                var z = Num(f.Z, 0, 3, 0.05, "0.00");
                z.ValueChanged += (_, _) => { MarkPropsDirty(); f.Z = (double)(z.Value ?? (decimal)f.Z); };
                PropsStack.Children.Add(Field("离地 Z（米）", z));

                var rot = new Border
                {
                    Height = 30,
                    CornerRadius = new CornerRadius(15),
                    Background = BrushOf("FieldBgBrush","#0AFFFFFF"),
                    BorderBrush = BrushOf("LineBrush","#12FFFFFF"),
                    BorderThickness = new Thickness(1),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Padding = new Thickness(12, 0, 12, 0)
                };
                rot.Child = new TextBlock
                {
                    Text = $"顺时针旋转 90° · 当前 {NormalizeRotation(f.Rotation):0}°",
                    VerticalAlignment = VA.Center,
                    HorizontalAlignment = HA.Center,
                    Foreground = BrushOf("TextBrush","#EEF1F6")
                };
                rot.PointerPressed += (_, _) =>
                {
                    MarkPropsDirty();
                    var cx = f.X + f.W / 2;
                    var cy = f.Y + f.D / 2;
                    // 顺时针走四档（0/90/180/270）：每点一次转 90°，占位也跟着转
                    f.Rotation = NormalizeRotation(f.Rotation + 90);
                    (f.W, f.D) = (f.D, f.W);
                    f.X = cx - f.W / 2;
                    f.Y = cy - f.D / 2;
                    rot.Child = new TextBlock
                    {
                        Text = $"顺时针旋转 90° · 当前 {f.Rotation:0}°",
                        VerticalAlignment = VA.Center,
                        HorizontalAlignment = HA.Center,
                        Foreground = BrushOf("TextBrush","#EEF1F6")
                    };
                    RenderCanvas();
                };
                PropsStack.Children.Add(Field("旋转", rot));

                var del = DelButton("删除家具");
                del.PointerPressed += (_, _) =>
                {
                    PushHistory();
                    DeleteItem(sel);
                    ClearSelection();
                    RenderCanvas();
                    UpdateStatus("已删除家具");
                };
                PropsStack.Children.Add(del);
                break;
            }
            case "device" when sel.Index < _doc.Devices.Count:
            {
                var dv = _doc.Devices[sel.Index];
                PropsStack.Children.Add(new TextBlock
                {
                    Text = "设备点位",
                    Foreground = BrushOf("TextBrush","#EEF1F6"),
                    FontSize = 14,
                    FontWeight = FontWeight.SemiBold
                });

                var name = new TextBox { Text = dv.Name };
                name.TextChanged += (_, _) => { MarkPropsDirty(); dv.Name = name.Text ?? ""; };
                PropsStack.Children.Add(Field("名称", name));

                var icon = new ComboBox
                {
                    ItemsSource = DeviceItems.Select(i => i.Label).ToArray(),
                    SelectedIndex = DeviceItems.ToList().FindIndex(i => i.Kind.ToString() == dv.Icon),
                    HorizontalAlignment = HA.Stretch
                };
                icon.SelectionChanged += (_, _) =>
                {
                    if (icon.SelectedIndex < 0) return;
                    MarkPropsDirty();
                    dv.Icon = DeviceItems[icon.SelectedIndex].Kind.ToString();
                    RenderCanvas();
                };
                PropsStack.Children.Add(Field("类型", icon));

                var rooms = _doc.Rooms.Select(r => string.IsNullOrEmpty(r.Name) ? r.Id : $"{r.Name}").ToList();
                var roomIds = _doc.Rooms.Select(r => r.Id).ToList();
                rooms.Insert(0, "未指定");
                roomIds.Insert(0, "");
                var roomBox = new ComboBox
                {
                    ItemsSource = rooms,
                    HorizontalAlignment = HA.Stretch
                };
                var cur = roomIds.IndexOf(dv.RoomId);
                roomBox.SelectedIndex = cur >= 0 ? cur : 0;
                roomBox.SelectionChanged += (_, _) =>
                {
                    if (roomBox.SelectedIndex < 0) return;
                    MarkPropsDirty();
                    dv.RoomId = roomIds[roomBox.SelectedIndex];
                };
                PropsStack.Children.Add(Field("所属房间", roomBox));

                var isOn = new CheckBox { Content = "设备开启（灯光为暖光）", IsChecked = dv.IsOn };
                isOn.Checked += (_, _) => { MarkPropsDirty(); dv.IsOn = true; };
                isOn.Unchecked += (_, _) => { MarkPropsDirty(); dv.IsOn = false; };
                PropsStack.Children.Add(isOn);

                var del = DelButton("删除设备");
                del.PointerPressed += (_, _) =>
                {
                    PushHistory();
                    DeleteItem(sel);
                    ClearSelection();
                    RenderCanvas();
                    UpdateStatus("已删除设备");
                };
                PropsStack.Children.Add(del);
                break;
            }
        }
    }

    // ================= 状态与预览 =================

    private void OnPreviewScene(object? s, PointerPressedEventArgs e) => PreviewScene();

    private void PreviewScene()
    {
        if (_onApply is null)
        {
            UpdateStatus("未连接 2.5D 总览窗口");
            return;
        }
        try
        {
            _onApply(_doc.ToScene());
            UpdateStatus("已推送到 2.5D 总览");
        }
        catch (Exception ex)
        {
            UpdateStatus($"推送失败：{ex.Message}");
        }
    }

    private void UpdateStatus(string? custom = null)
    {
        UpdateGuide();
        if (custom is not null)
        {
            // 临时消息占用底部状态条提示位，几秒后回到当前操作提示
            if (StepHintText is not null)
            {
                StepHintText.Text = custom;
                StepHintText.Foreground = BrushOf("TextBrush", "#EEF1F6");
                if (StepHintChip is not null) StepHintChip.IsVisible = true;
                _statusFlashing = true;
                _statusFlash?.Stop();
                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
                _statusFlash = timer;
                timer.Tick += (_, _) => { timer.Stop(); _statusFlashing = false; UpdateGuide(); };
                timer.Start();
            }
            return;
        }
    }
}
