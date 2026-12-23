// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Controls;
using MiHomeHub.Converters;
using MiHomeHub.FloorPlan;
using HA = Avalonia.Layout.HorizontalAlignment;
using VA = Avalonia.Layout.VerticalAlignment;
using APath = Avalonia.Controls.Shapes.Path;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.FloorPlanAi;
using MiHomeHub.ViewModels;
using SkiaSharp;

namespace MiHomeHub.Views;

/// <summary>
/// 户型编辑器：2D 俯视画布，支持导入底图描图、画房间 / 墙体、
/// 放家具与设备点位，保存为 JSON 并一键推给 3D 总览。
/// 坐标单位米；家具记录左上角，设备记录中心点（与场景模型一致）。
/// 它现在是主界面里的一屏（不是独立窗口），返回 / 预览都交给外层的户型工作区。
/// </summary>
public partial class FloorPlanEditorView : UserControl, IFloorPlanAiHost
{
    private FloorPlanDocument _doc;
    private string? _filePath;
    private string _tool = "select";
    /// <summary>用户自己缩放过 / 平移过：再打开时保留他的位置；没动过就每次重新居中适应窗口。</summary>
    private bool _userAdjustedView;

    /// <summary>保存 / 切方案后的静默同步：总览已经打开才跟着换，不主动切页。</summary>
    public Action<FloorPlanScene>? SceneCommitted { get; set; }

    /// <summary>
    /// 真实设备清单（来自主界面的完整列表）：设备属性里的「绑定真机」用它列候选。
    /// 没接上时退回本地 devices.json 缓存，冷启动没加载完也能先绑。
    /// </summary>
    public Func<IReadOnlyList<MijiaDevice>>? DeviceListProvider { get; set; }

    /// <summary>实时预览窗和 3D 总览共用同一套真机控制入口：点位开关、回读、窗帘开合。</summary>
    public Func<IReadOnlyList<string>, bool, Task<bool>>? DevicePowerController { get; set; }
    public Func<string, bool?>? DevicePowerState { get; set; }
    public Func<string, int, int?>? CurtainPositionProvider { get; set; }
    public Func<IReadOnlyList<CurtainMotorRef>, CurtainMotorAction, Task<bool>>? CurtainMotorController { get; set; }

    /// <summary>控制器快捷面板描述 / 回读 / 下发：编辑器的独立实时预览窗用。</summary>
    public Func<FloorPlanDocument.DeviceDto, FloorPlanDeviceControl?>? DeviceControlProvider { get; set; }
    public Func<FloorPlanDocument.DeviceDto, Task>? DeviceControlRefresher { get; set; }
    public Func<IReadOnlyList<string>, string, double, bool, string?, Task<bool>>? DeviceControlController { get; set; }

    /// <summary>右侧绑定卡里正在展开「快捷面板」自定义区的控制器 Id，以及属性弹窗当前对应的控制器与候选。</summary>
    private string? _panelEditorDeviceId;
    private FloorPlanDocument.DeviceDto? _panelPropDialogDevice;
    private List<(string Key, string Label, string KindLabel, int Siid, int Piid)> _panelPropDialogCaps = new();
    private List<SpecPropertyDef> _panelPropDialogProps = new();
    private readonly HashSet<(int Siid, int Piid)> _panelPropDialogSelected = new();

    /// <summary>点左上角「返回」：由外层决定退回哪一页。</summary>
    public event EventHandler? BackRequested;

    // ---------- 视图（逻辑像素） ----------
    private double _scale = 60;            // 像素 / 米
    private Point _pan = new(60, 60);      // 世界原点(0,0) 的像素位置
    private double _renderScale = 1;
    private TopLevel? _scalingRoot;         // 监听系统缩放变化，换了比例立刻按新 DPI 重出画布

    // ---------- 帧缓存：尺寸不变时复用同一块渲染目标 ----------
    // 以前每帧新建 SKSurface + WriteableBitmap + 大 byte[]，高 DPI 下每秒要分配上 GB，
    // GC 一抖中键拖动就发黏；复用后每帧只做一次像素拷贝。
    private SKSurface? _frameSurface;
    private int _framePixelWidth;
    private int _framePixelHeight;
    // 两张位图轮换：Source 引用每次都会变，画面一定重新上屏，也不产生每帧分配
    private readonly WriteableBitmap?[] _frameBitmaps = new WriteableBitmap?[2];
    private int _frameBitmapIndex;

    // ---------- 平移跟手：中键拖动只移动已画好的画面，停手 / 拖远再补一帧 ----------
    private readonly TranslateTransform _panTransform = new();
    private Point _panVisual;                // 相对上一帧的累积视觉位移（逻辑像素）
    private DispatcherTimer? _panCommitTimer;

    // 光标对象复用：鼠标每移动一下就做一次命中检测，不必每次都 new
    private static readonly Cursor CursorHand = new(StandardCursorType.Hand);
    private static readonly Cursor CursorSizeAll = new(StandardCursorType.SizeAll);
    private static readonly Cursor CursorSizeWestEast = new(StandardCursorType.SizeWestEast);
    private static readonly Cursor CursorSizeNorthSouth = new(StandardCursorType.SizeNorthSouth);
    private static readonly Cursor CursorCross = new(StandardCursorType.Cross);
    private bool _showGrid = true;
    /// <summary>画布显示开关：家具 / 设备 / 房间名画不画。只控制这一屏的显示，不动户型数据。</summary>
    private bool _showFurnitureLayer = true;
    private bool _showDeviceLayer = true;
    private bool _showLabelLayer = true;
    private bool _syncingChecks;   // 回写工具栏开关时不要反过来改方案
    private bool _fitted;

    // ---------- 拖拽状态 ----------
    private enum DragMode { None, Pan, DrawRoom, DrawRoomArea, MoveRoomArea, ResizeRoomArea, MoveItem, ResizeItem, RotateItem, MoveBase, DrawDoor, MoveWallVertex, MoveWall, SplitRoom, MoveOpening, ResizeOpening, BandSelect, MoveItems, RotateGroup, BindController }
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
    private readonly HashSet<string> _autoRoomSuppressed = new();  // 手动删掉的自动房间，不再被重新分出来
    private VertexDrag? _vertexDrag;                        // 按住墙体端点拖着走
    private bool _vertexPushed;
    /// <summary>多选集合：家具 / 控制器可以 Ctrl / Shift 单击加减，也能在空白处拖一块框选。</summary>
    private readonly List<(string Type, int Index)> _selected = new();
    private (string Type, int Index)? _selPrimary;

    /// <summary>
    /// 当前单选的那一项：多选时返回 null，四角手柄、旋转钮、单件属性面板这些只对单件生效的入口
    /// 就自然跳过。赋值等于「重置成只选这一项」（null = 全清）。
    /// </summary>
    private (string Type, int Index)? _selection
    {
        get => _selPrimary;
        set
        {
            _selPrimary = value;
            _selected.Clear();
            if (value is { } only) _selected.Add(only);
        }
    }

    private (string Type, int Index, Point Start, double[] Orig)? _moving;
    private bool _movePushed;

    // ---------- 多选：框选 / 整组拖动 / 整组旋转 ----------
    private Point _bandFrom;
    private Point _bandTo;
    private bool _bandAdditive;
    private (Point Start, List<(string Type, int Index, double[] Orig)> Items)? _groupMoving;
    private bool _groupMovePushed;
    private (string Type, int Index)? _groupGrabItem;   // 整组拖动是按在哪一项上起手的（没拖动就退回单选这一项）
    private (double CX, double CY, double StartPointer,
             List<(string Type, int Index, double X, double Y, double Angle)> Items)? _groupRotating;
    private bool _groupRotatePushed;
    /// <summary>这次拖动是「按住 Alt」起的：真拖起来的时候才复制一份，Alt + 单击只是选中。</summary>
    private bool _altDrag;
    private (string Type, int Index, int Corner, double[] Orig)? _resizing;
    private bool _resizePushed;
    private (int Index, double StartAngle, double StartPointerAngle)? _rotating;   // 拖旋转圆点：绕家具中心转
    private bool _rotatePushed;
    // 拖控制器上方的绑定圆点：拖到哪件家具上松手就绑到哪件
    private int _bindDragDevice = -1;
    private int _bindDragTarget = -1;
    private Point _bindDragPointer;
    private Point? _calibA;           // 底图尺寸比例校准的第一个点（米）
    private bool _baseDragPushed;
    private double _defaultScale = 60;   // 恢复默认视图用的比例（适应窗口时的缩放）

    // ---------- 底部状态提示 ----------
    private DispatcherTimer? _statusFlash;
    private bool _statusFlashing;

    // ---------- 底图 ----------
    private SKBitmap? _baseBitmap;

    // ---------- 历史 ----------
    private readonly List<string> _undoStack = new();
    private readonly List<string> _redoStack = new();
    private string? _nudgeSessionKey;     // 连续方向键微调合并成一步撤销
    private DateTime _nudgeLastAt;
    private IDisposable? _nudgePropsRefresh;
    private readonly List<(string Type, string Id, int Index)> _objectClipboard = new();
    private string? _propsBaseline;
    private bool _propsDirty;
    private bool _propSync;              // 面板里两个尺寸框互锁时的防回环
    private bool _furnitureRatioLock;    // 家具等比缩放开关（面板里改宽 / 深时另一边跟着变）

    // ---------- 实时保存 ----------
    private IDisposable? _autoSaveDebounce;   // 防抖：停手一小会儿才落盘
    private string? _autoSavePath;            // 当前文档落盘路径；null = 新建后还没起过名字
    private string? _lastSavedJson;           // 上次落盘的内容，没改就不重复写盘
    private bool _autoSaving;                 // 落盘中，避免重入
    private bool _dragTouched;                // 本次拖动确实改过内容：松手后要补一次保存

    // ---------- 独立实时预览窗 ----------
    private FloorPlanLivePreviewWindow? _livePreviewWindow;
    private IDisposable? _livePreviewThrottle;
    private string? _lastLivePreviewJson;
    /// <summary>实时预览刷新节的节拍：拖动时约 8 次/秒，够跟手又不至于把 3D 重建压爆。</summary>
    private static readonly TimeSpan LivePreviewInterval = TimeSpan.FromMilliseconds(120);

    /// <summary>停手多久后自动落盘。够短，切页 / 关窗都来不及丢内容；够长，连续拖动只写一次。</summary>
    private static readonly TimeSpan AutoSaveDelay = TimeSpan.FromMilliseconds(700);

    private static readonly SKTypeface TextFace = LoadFace();

    private static readonly (string Label, FurnitureKind Kind)[] FurnitureItems =
    {
        ("床", FurnitureKind.Bed),
        ("床头柜", FurnitureKind.Nightstand),
        ("斗柜", FurnitureKind.Dresser),
        ("衣柜", FurnitureKind.Wardrobe),
        ("餐边柜", FurnitureKind.Sideboard),
        ("鞋柜", FurnitureKind.ShoeCabinet),
        ("沙发", FurnitureKind.Sofa),
        ("懒人沙发", FurnitureKind.BeanBag),
        ("茶几", FurnitureKind.CoffeeTable),
        ("电视柜", FurnitureKind.TvCabinet),
        ("电视", FurnitureKind.Tv),
        ("地毯", FurnitureKind.Rug),
        ("餐桌", FurnitureKind.DiningTable),
        ("圆餐桌", FurnitureKind.RoundDiningTable),
        ("餐凳", FurnitureKind.Stool),
        ("电竞椅", FurnitureKind.Chair),
        ("橱柜", FurnitureKind.KitchenCounter),
        ("吊柜", FurnitureKind.WallCabinet),
        ("镜柜", FurnitureKind.MirrorCabinet),
        ("风管机", FurnitureKind.CeilingAc),
        ("灯带", FurnitureKind.LightStrip),
        ("洗碗机", FurnitureKind.Dishwasher),
        ("桌面洗碗机", FurnitureKind.CountertopDishwasher),
        ("洗烘套装", FurnitureKind.WasherDryerStack),
        ("蹲便器", FurnitureKind.SquatToilet),
        ("花洒", FurnitureKind.ShowerHead),
        ("冰箱", FurnitureKind.Fridge),
        ("马桶", FurnitureKind.Toilet),
        ("洗手台", FurnitureKind.Vanity),
        ("洗衣机", FurnitureKind.WashingMachine),
        ("书桌", FurnitureKind.Desk),
        ("电脑桌", FurnitureKind.ComputerDesk),
        ("电脑主机", FurnitureKind.PcCase),
        ("显示器", FurnitureKind.Monitor),
        ("书架", FurnitureKind.Bookshelf),
        ("洞洞板", FurnitureKind.Pegboard),
        ("落地灯", FurnitureKind.FloorLamp),
        ("台灯", FurnitureKind.TableLamp),
        ("吊灯", FurnitureKind.PendantLamp),
        ("吸顶灯", FurnitureKind.CeilingLamp),
        ("挂式空调", FurnitureKind.AirConditioner),
        ("立式空调", FurnitureKind.AirConditionerFloor),
        ("岛台", FurnitureKind.KitchenIsland),
        ("浴室柜", FurnitureKind.BathroomVanity),
        ("燃气热水器", FurnitureKind.GasWaterHeater),
        ("电热水器", FurnitureKind.ElectricWaterHeater),
        ("油烟机", FurnitureKind.RangeHood),
        ("空气净化器", FurnitureKind.AirPurifier),
        ("扫地机基站", FurnitureKind.RobotVacuum),
        ("矩形", FurnitureKind.Box),
        ("圆柱", FurnitureKind.Cylinder),
        ("圆球", FurnitureKind.Sphere),
        ("圆盘", FurnitureKind.Disc),
        ("窗帘", FurnitureKind.Curtain),
        ("绿植", FurnitureKind.Plant)
    };

    // 设备类型按场景分组：找灯、找影音设备各在各的组里，不用从一长条里翻
    private static readonly (string Group, (string Label, DeviceIconKind Kind, bool DoubleCurtain)[] Items)[] DeviceGroups =
    {
        ("照明", [("灯", DeviceIconKind.Light, false)]),
        ("环境", [("空调", DeviceIconKind.Ac, false), ("风扇", DeviceIconKind.Fan, false),
                  ("空气净化器", DeviceIconKind.AirPurifier, false), ("浴霸", DeviceIconKind.BathHeater, false),
                  ("热水器", DeviceIconKind.WaterHeater, false)]),
        ("影音", [("电视", DeviceIconKind.Tv, false), ("投影仪", DeviceIconKind.Projector, false),
                  ("幕布", DeviceIconKind.Screen, false), ("电脑", DeviceIconKind.Computer, false),
                  ("音箱", DeviceIconKind.Speaker, false)]),
        ("窗帘", [("窗帘", DeviceIconKind.Curtain, false), ("双层窗帘", DeviceIconKind.Curtain, true)]),
        ("清洁", [("扫地机", DeviceIconKind.Vacuum, false), ("洗衣机", DeviceIconKind.Washer, false),
                  ("晾衣架", DeviceIconKind.Airer, false)]),
        ("安防", [("摄像头", DeviceIconKind.Camera, false), ("传感器", DeviceIconKind.Sensor, false),
                  ("门锁", DeviceIconKind.Lock, false)]),
        ("通用开关", [("开关", DeviceIconKind.Switch, false), ("插座", DeviceIconKind.Socket, false),
                      ("电器", DeviceIconKind.Appliance, false)])
    };

    private static readonly (string Label, DeviceIconKind Kind, bool DoubleCurtain)[] DeviceItems =
        DeviceGroups.SelectMany(g => g.Items).ToArray();

    private static readonly (string Label, double W, double D, double H)[] FurnitureDefaults =
    {
        ("床", 1.5, 2.0, 0.55), ("床头柜", 0.4, 0.4, 0.5), ("斗柜", 0.5, 1.0, 0.8),
        ("衣柜", 1.6, 0.6, 2.0),
        ("餐边柜", 1.2, 0.4, 2.1), ("鞋柜", 1.0, 0.35, 2.1),
        ("沙发", 1.8, 0.85, 0.78), ("懒人沙发", 0.9, 0.9, 0.72), ("茶几", 0.95, 0.55, 0.38), ("电视柜", 1.45, 0.35, 0.38),
        ("电视", 1.1, 0.05, 0.62), ("地毯", 2.3, 1.75, 0.01), ("餐桌", 1.0, 0.7, 0.74),
        ("圆餐桌", 1.1, 1.1, 0.74),
        ("餐凳", 0.38, 0.38, 0.45), ("电竞椅", 0.58, 0.58, 1.05), ("橱柜", 1.75, 0.55, 0.9),
        ("吊柜", 1.75, 0.35, 0.7),
        ("镜柜", 0.8, 0.14, 0.75),
        ("风管机", 1.8, 0.45, 0.25),
        ("灯带", 1.2, 0.06, 0.03),
        ("洗碗机", 0.6, 0.55, 0.82),
        ("桌面洗碗机", 0.45, 0.42, 0.44),
        ("洗烘套装", 0.6, 0.62, 1.75),
        ("蹲便器", 0.45, 0.6, 0.18),
        ("花洒", 0.3, 0.08, 0.2),
        ("冰箱", 0.5, 0.6, 1.75), ("马桶", 0.40, 0.66, 0.52), ("洗手台", 0.6, 0.5, 0.82),
        ("洗衣机", 0.5, 0.55, 0.85),
        ("书桌", 0.85, 0.55, 0.74), ("电脑桌", 1.5, 0.7, 0.75), ("电脑主机", 0.45, 0.32, 0.50), ("显示器", 0.5, 0.05, 0.38), ("书架", 0.32, 1.1, 2.1),
        ("洞洞板", 0.9, 0.04, 0.9),
        ("落地灯", 0.3, 0.3, 1.55), ("台灯", 0.16, 0.16, 0.3), ("吊灯", 0.36, 0.36, 0.18),
        ("吸顶灯", 0.4, 0.4, 0.07),
        ("挂式空调", 0.8, 0.18, 0.28), ("立式空调", 0.42, 0.38, 1.78),
        ("岛台", 2.2, 0.8, 0.9), ("浴室柜", 0.9, 0.5, 0.85),
        ("燃气热水器", 0.36, 0.16, 0.58), ("电热水器", 0.7, 0.3, 0.32),
        ("油烟机", 0.9, 0.5, 0.65), ("空气净化器", 0.28, 0.28, 0.62),
        ("扫地机基站", 0.36, 0.42, 0.58),
        ("矩形", 0.6, 0.4, 0.5), ("圆柱", 0.4, 0.4, 0.6),
        ("圆球", 0.4, 0.4, 0.4), ("圆盘", 0.5, 0.5, 0.05),
        ("窗帘", 1.6, 0.1, 2.4), ("绿植", 0.35, 0.35, 0.85)
    };

    /// <summary>家具库分组：按房间 / 用途归类，同组内一行三列，找起来不用一路扫到底。</summary>
    private static readonly (string Name, FurnitureKind[] Kinds)[] FurnitureGroups =
    {
        ("卧室", [FurnitureKind.Bed, FurnitureKind.Nightstand, FurnitureKind.Dresser, FurnitureKind.Wardrobe]),
        ("客厅", [FurnitureKind.Sofa, FurnitureKind.BeanBag, FurnitureKind.CoffeeTable, FurnitureKind.TvCabinet, FurnitureKind.Tv, FurnitureKind.Rug]),
        ("玄关", [FurnitureKind.ShoeCabinet]),
        ("餐厅", [FurnitureKind.DiningTable, FurnitureKind.RoundDiningTable, FurnitureKind.Sideboard,
                     FurnitureKind.KitchenIsland, FurnitureKind.Stool, FurnitureKind.Chair]),
        ("厨房", [FurnitureKind.KitchenCounter, FurnitureKind.WallCabinet]),
        ("卫浴", [FurnitureKind.Toilet, FurnitureKind.SquatToilet, FurnitureKind.Vanity, FurnitureKind.BathroomVanity,
                     FurnitureKind.MirrorCabinet, FurnitureKind.ShowerHead]),
        ("书房", [FurnitureKind.Desk, FurnitureKind.ComputerDesk, FurnitureKind.PcCase, FurnitureKind.Monitor,
                     FurnitureKind.Bookshelf, FurnitureKind.Pegboard]),
        ("软装", [FurnitureKind.Curtain, FurnitureKind.Plant]),
        ("通用", [FurnitureKind.Box, FurnitureKind.Cylinder, FurnitureKind.Sphere, FurnitureKind.Disc])
    };

    /// <summary>
    /// 家电库分组：冰箱、洗烘、油烟机、空调与热水器这些插电的东西单独一页，
    /// 和家具按房间分的列表分开找，免得在「厨房」里还要翻冰箱。
    /// </summary>
    private static readonly (string Name, FurnitureKind[] Kinds)[] ApplianceGroups =
    {
        ("厨房电器", [FurnitureKind.Fridge, FurnitureKind.RangeHood, FurnitureKind.Dishwasher,
                      FurnitureKind.CountertopDishwasher]),
        ("清洁洗护", [FurnitureKind.WashingMachine, FurnitureKind.WasherDryerStack, FurnitureKind.RobotVacuum]),
        ("空气与温度", [FurnitureKind.AirPurifier, FurnitureKind.CeilingAc, FurnitureKind.AirConditioner,
                        FurnitureKind.AirConditionerFloor]),
        ("热水", [FurnitureKind.GasWaterHeater, FurnitureKind.ElectricWaterHeater]),
        ("灯具", [FurnitureKind.FloorLamp, FurnitureKind.TableLamp, FurnitureKind.PendantLamp,
                  FurnitureKind.CeilingLamp, FurnitureKind.LightStrip])
    };

    private static readonly string[] FloorColors =
    {
        "#BCC4CF", "#B9C1CC", "#C2C9D2", "#AAB7BD", "#8FA3B8", "#9AA8B5"
    };

    // ---------- 快捷键的平台差异：macOS 用 ⌘（Meta），主删除键是 ⌫（Backspace） ----------
    private static readonly bool IsMacPlatform = PlatformInfo.IsMacOS;
    /// <summary>快捷键 / 文案里的主修饰键名：Windows 是 Ctrl，macOS 是 Cmd。</summary>
    private static string PrimaryModifierName => IsMacPlatform ? "Cmd" : "Ctrl";
    /// <summary>主修饰键是否按下：Windows 只认 Ctrl；macOS 认 Cmd，也兼容 Ctrl。</summary>
    private static bool HasPrimaryModifier(KeyModifiers mods)
        => (mods & KeyModifiers.Control) != 0 || (IsMacPlatform && (mods & KeyModifiers.Meta) != 0);

    public FloorPlanEditorView()
    {
        InitializeComponent();
        Focusable = true;
        HookWindowKeyDown();
        if (IsMacPlatform)
        {
            // macOS 的快捷键习惯用 ⌘ / Option，提示文案跟着换，别让用户按 Ctrl
            ToolTip.SetTip(UndoBtn, "撤销（Cmd+Z）");
            ToolTip.SetTip(RedoBtn, "重做（Cmd+Shift+Z）");
            KeyHintAltDup.Text = "Option 拖动 = 复制";
            KeyHintUndo.Text = "Cmd+Z 撤销";
        }
        // 右侧操作面板跟着窗口剩余高度展开：两张卡（属性 / 操作）的总高度不能超过状态栏上方的可用空间，
        // 小屏放不下时按规则压缩各自高度、各自滚动，绝不允许溢出到状态栏下面。
        // 每次布局完都校准一次（内容增减 / 面板显隐 / 窗口缩放都会走到，数值没变就不动手，不会来回抖）
        PropsColumn.LayoutUpdated += (_, _) => UpdatePropsPanelLimits();
        // 中键平移期间靠它直接挪画面，Avalonia 合成器移动现成纹理，不等 CPU 重绘
        EditorImage.RenderTransform = _panTransform;
        // 打开的就是「3D 总览里当前选中的那一套」：预览看的是哪套，点「编辑」进来编的就是哪套；
        // 没选过方案（空）才回到默认户型。默认户型（floorplan.json）编辑直接回写它，
        // 3D 总览读到的永远是最新版本。
        var activePlan = AppSettingsStore.FloorPlanPlan;
        var activePath = activePlan.Length == 0 ? null : FloorPlanDocument.PlanPath(activePlan);
        if (activePath is not null && File.Exists(activePath))
        {
            try
            {
                _doc = FloorPlanDocument.Load(activePath);
                _filePath = activePath;
                _autoSavePath = activePath;
            }
            catch
            {
                _doc = FloorPlanDocument.LoadDefault();
                _autoSavePath = FloorPlanDocument.DefaultPath;
            }
        }
        else
        {
            if (activePlan.Length > 0) AppSettingsStore.SetFloorPlanPlan("");   // 方案文件没了，记忆清回默认户型
            _doc = FloorPlanDocument.LoadDefault();
            _autoSavePath = FloorPlanDocument.DefaultPath;
        }
        TrimRoomAreasToInterior();
        _lastSavedJson = _doc.ToJson();
        // 旧版从设备库摆出来的点位会顺手带上代表设备的名字；现在没绑定真机就先留空，
        // 绑定时再自动用真实设备的名称。只清自动名，手动改过的保留。
        if (NormalizeDeviceNames()) ScheduleAutoSave();
        NormalizeOpeningSizes();
        SyncDoorToneDefaultsFromDoc();

        BuildTypeGrids();
        BuildRoomList();
        RefreshPlans();
        HealPlanFileName();
        BaseOpacitySlider.ValueChanged += (_, _) => OnBaseOpacityChanged();

        // 输入框弹窗的遮罩 / 右上角关闭都从这里走同一个出口
        InputDialog.CloseCommand = new RelayCommand(() => FinishInput(null));
        PanelPropDialog.CloseCommand = new RelayCommand(ClosePanelPropDialog);

        // 画布显示开关：沿用上次的选择，打开编辑器就是上次那一屏的样子
        _showGrid = AppSettingsStore.FloorPlanEditorShowGrid;
        _showFurnitureLayer = AppSettingsStore.FloorPlanEditorShowFurniture;
        _showDeviceLayer = AppSettingsStore.FloorPlanEditorShowDevices;
        _showLabelLayer = AppSettingsStore.FloorPlanEditorShowLabels;
        SyncLayerChips();

        SelectTool("select");
        LoadBaseBitmap();
        UpdateStatus();
        UpdateGuide();
        ShowPalette(FurniturePalette);
        // 打开时画布是选择态：家具库先摆着看，步骤胶囊不假装正在放置
        _step = "";
        UpdateStepVisuals();

        // 首帧必须主动出图：Image 没有 Source 时既看不见内容，也接不到点击（用户反馈「点画家具没反应」）。
        // 上屏时布局可能还没跑完（CanvasHost.Bounds 还是 0），当帧出图会被直接跳过、之后也没人再补，
        // 页面就停在空白画布上。交给 EnsureViewReady 等布局好了再居中出图。
        Loaded += (_, _) =>
        {
            EnsureViewReady();
            SyncObjectListWidth();   // 折叠胶囊和下面的缩放条对齐宽度
            Focus();
            // 上次 AI 生成户型中途退出 / 结果还没载入：进编辑器就把结果找回来
            Dispatcher.UIThread.Post(() => _ = CheckAiRecoveryAsync(), DispatcherPriority.Loaded);
        };
        // 改窗尺寸时：用户没动过视图就重新适应窗口（户型始终居中），动过的只按新尺寸重画、保持比例与位置
        CanvasHost.SizeChanged += (_, _) =>
        {
            if (!FitIfNeeded(force: !_userAdjustedView)) RenderCanvas();
        };
        // 离开可视树（切页 / 关窗）时把帧缓存还给系统，回来重画时再按新尺寸建
        DetachedFromVisualTree += (_, _) =>
        {
            FloorPlanAiBridge.Detach(this);
            ReleaseFrameCache();
            ThemeStore.Changed -= OnThemeStoreChanged;
        };
        AttachedToVisualTree += (_, _) =>
        {
            FloorPlanAiBridge.Attach(this);
            ThemeStore.Changed -= OnThemeStoreChanged;
            ThemeStore.Changed += OnThemeStoreChanged;
            UpdateThemeButton();
        };
        UpdateThemeButton();
        ActualThemeVariantChanged += (_, _) =>
        {
            // RenderCanvas 只换画布配色；代码里搭出来的面板拿的是「建的时候」那一份画刷，
            // 不重建的话切到浅色后属性面板、对象列表、房间清单还是深色字，压在白卡上看不清。
            RenderCanvas();
            BuildTypeGrids();
            BuildRoomList();
            RefreshObjectList(force: true);
            BuildProps();
            UpdateGuide();
        };
        DoorWidthNum.ValueChanged += (_, _) => SyncDoorWidth();
        NormalizeWallHeights();
        NormalizeOpeningSizes();
        UpdateHistoryButtons();   // 刚打开时没有历史，撤销 / 重做先灰着
    }

    /// <summary>弹窗要挂在真正的窗口上（本页只是窗口里的一屏）。</summary>
    private Window? HostWindow => TopLevel.GetTopLevel(this) as Window;

    private void OnBackPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        BackRequested?.Invoke(this, EventArgs.Empty);
    }

    // ================= 窗口（工作区盖住了主界面标题栏，拖拽与三颗按钮在这里补回来） =================

    /// <summary>顶栏空白处按住就拖窗口；双击最大化 / 还原，和主界面标题栏一致。</summary>
    private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2)
        {
            e.Handled = true;
            ToggleHostMaximize();
            return;
        }
        HostWindow?.BeginMoveDrag(e);
    }

    // 顶栏三颗窗口按钮复用主界面的 Button.WinBtn，走 Click（不再是 Border + PointerPressed）
    private void OnMinClick(object? sender, RoutedEventArgs e)
    {
        if (HostWindow is { } window) window.WindowState = WindowState.Minimized;
    }

    private void OnMaxClick(object? sender, RoutedEventArgs e) => ToggleHostMaximize();

    // 这一颗「关闭」当返回用：退回进入编辑器前的那一屏，不直接关软件
    private void OnCloseClick(object? sender, RoutedEventArgs e)
        => BackRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>最大化和主界面走同一套（自行铺满工作区），不在页面里另算一套尺寸。</summary>
    private void ToggleHostMaximize()
    {
        if (HostWindow is MainWindow main) main.ToggleMaximize();
    }

    // 窗口拖拽 / 最小化 / 最大化 / 关闭都已取消：本页嵌在主界面内容区里，
    // 窗口级的操作交给主窗口标题栏，页面级的进退交给左上角「返回」（OnBackPressed）。

    // ================= 左侧面板 =================

    private FurnitureKind _furnitureKind = FurnitureKind.Bed;
    private bool _furnitureChosen;        // 进页面时家具库不预选，点过任意一件才生效
    private bool _applianceTab;           // 家具家电面板顶部：false = 家具列表，true = 家电列表
    private bool _placeFlipped;           // 放置前是否翻到反面：R 键翻转，落下来就带着这个朝向
    private DeviceIconKind _deviceIcon = DeviceIconKind.Light;
    private bool _deviceChosen;           // 设备库同样不预选：点过一件才算带上了这一件
    private bool _deviceDoubleCurtain;    // 设备库选的是「双层窗帘」而不是单层窗帘
    private bool _doorMain = true;
    private bool _doorIsWindow;
    private string _doorToneMain = "White";     // 新放大门 / 室内门沿用上一次选过的门扇颜色
    private string _doorToneInner = "White";
    private string _windowStyle = FloorPlanDocument.OpeningDto.WindowStyleNormal;   // 放置窗户时用的窗型：普通窗 / 落地窗 / 飘窗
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

    // 已经落位的门窗再拖：整体沿墙平移（MoveOpening）或拖两端改宽度（ResizeOpening）
    private FloorPlanDocument.WallDto? _opDragWall;
    private FloorPlanDocument.OpeningDto? _opDragOp;
    private bool _opDragEnd;        // 拖的是 To 端（true）还是 From 端（false）
    private double _opDragFixed;    // 拖边时不动的那一端
    private double _opDragGrab;     // 平移时鼠标落在洞口内的偏移
    private double _opDragWidth;    // 开始拖时的宽度
    private bool _opDragPushed;
    private Point _opDragStartPixel; // 按下时的像素位置：走够 3px 才算开始拖，单击不会误挪

    // 按住墙身整面平移：只会沿墙的法线方向挪，两端挂着的垂直墙跟着伸缩
    private WallDrag? _wallDrag;
    private bool _wallPushed;

    // 拖动 / 缩放家具时吸上了哪条参考线（垂直线的 At 是米制 X，水平线的 At 是米制 Y）
    private readonly List<(bool Vertical, double At)> _snapGuides = [];

    private FurnitureKind CurrentFurnitureKind => _furnitureKind;
    private DeviceIconKind CurrentDeviceKind => _deviceIcon;

    /// <summary>左侧面板的类型网格：家具按房间分组、设备一整组，都是三列等宽，图标在上、名称在下。</summary>
    private void BuildTypeGrids()
    {
        RefreshFurnitureTabs();
        FurnitureGrid.Children.Clear();
        foreach (var (groupName, kinds) in _applianceTab ? ApplianceGroups : FurnitureGroups)
        {
            FurnitureGrid.Children.Add(new TextBlock { Classes = { "TileGroup" }, Text = groupName });

            var row = new Avalonia.Controls.Primitives.UniformGrid { Columns = 3 };
            foreach (var kind in kinds)
            {
                var label = LabelOf(kind);
                row.Children.Add(CreateTile(
                    PlanIconRenderer.CreateFurniture(kind.ToString(), 40, IsLightTheme), label,
                    kind == _furnitureKind && _furnitureChosen,
                    () =>
                    {
                        _furnitureKind = kind;
                        _furnitureChosen = true;
                        _placeFlipped = false;
                        BuildTypeGrids();
                        SelectTool("furniture");
                    }, vertical: true, showTip: false,
                    onDrop: m =>
                    {
                        _furnitureKind = kind;
                        _furnitureChosen = true;
                        _placeFlipped = false;
                        BuildTypeGrids();
                        SelectTool("furniture");
                        PlaceFurnitureAt(kind, m);
                    }));
            }
            FurnitureGrid.Children.Add(row);
        }

        DeviceGrid.Children.Clear();

        // 设备库只放「类型」：放置出来的是通用点位，不自动带任何真机。
        // 真机由属性面板的「真实设备」卡片显式绑定——按类型分组时拿某台真机当代表，
        // 用户以为在摆通用灯，实际却绑定了那台机器，总览里就会冒出莫名其妙的「已绑定」。
        // 类型按使用场景分组，找设备不用再从一长条里翻。
        var first = true;
        foreach (var (group, items) in DeviceGroups)
        {
            DeviceGrid.Children.Add(new TextBlock
            {
                Classes = { "GroupLabel" },
                Text = group,
                Margin = first ? new Thickness(0) : new Thickness(0, 8, 0, 0)
            });
            first = false;

            // 和家具库同一套网格：三列等宽，图标在上、名称在下，图标之间不再一高一低。
            var deviceRow = new Avalonia.Controls.Primitives.UniformGrid { Columns = 3 };
            foreach (var (label, kind, doubleCurtain) in items)
            {
                deviceRow.Children.Add(CreateTile(
                    PlanIconRenderer.CreateDevice(kind.ToString(), 40, IsLightTheme), label,
                    _deviceChosen && _deviceIcon == kind && _deviceDoubleCurtain == doubleCurtain,
                    () =>
                    {
                        _deviceIcon = kind;
                        _deviceChosen = true;
                        _deviceDoubleCurtain = doubleCurtain;
                        BuildTypeGrids();
                        SelectTool("device");
                    }, vertical: true,
                    onDrop: m =>
                    {
                        _deviceIcon = kind;
                        _deviceChosen = true;
                        _deviceDoubleCurtain = doubleCurtain;
                        BuildTypeGrids();
                        SelectTool("device");
                        PlaceDeviceAt(kind, doubleCurtain, m);
                    }));
            }
            DeviceGrid.Children.Add(deviceRow);
        }
    }

    /// <summary>家具类型的中文名（取不到时退回枚举名）。</summary>
    private static string LabelOf(FurnitureKind kind)
    {
        var hit = Array.Find(FurnitureItems, i => i.Kind == kind);
        return hit.Label ?? kind.ToString();
    }

    // ---------- 家具家电面板：顶部分段切两套列表 ----------

    private void OnFurnitureTabFurniture(object? s, PointerPressedEventArgs e) => SetFurnitureTab(false);

    private void OnFurnitureTabAppliance(object? s, PointerPressedEventArgs e) => SetFurnitureTab(true);

    private void SetFurnitureTab(bool appliance)
    {
        if (_applianceTab == appliance) return;
        _applianceTab = appliance;
        // 切列表时把没落位的选中收掉，免得上一个列表里还亮着一项
        _furnitureChosen = false;
        BuildTypeGrids();
        UpdateStatus(appliance ? "家电列表：冰箱、洗烘、油烟机、空调与热水器" : "家具列表：床柜桌椅、灯具与通用体块");
    }

    private void RefreshFurnitureTabs()
    {
        if (FurnitureTabBtn is null || ApplianceTabBtn is null) return;
        FurnitureTabBtn.Classes.Set("accent", !_applianceTab);
        ApplianceTabBtn.Classes.Set("accent", _applianceTab);
    }

    // ================= 左侧常驻房间清单 =================

    private string? _roomDragName;
    /// <summary>当前在房间步骤里点中的房间名：在图上拖框划出的区域都归它。</summary>
    private string? _roomAreaName;
    /// <summary>非房间页点中房间名胶囊后要显示 / 可拖拽的那一间；null = 全部收起。</summary>
    private string? _areaRevealName;
    /// <summary>拖动房间名经过画布时实时识别出的预览区域（虚线 + 浅色底）。</summary>
    private List<List<FloorPlanDocument.PointDto>>? _roomDragPreviewAreas;
    private string? _roomDragPreviewName;
    private Point _roomPreviewAt;
    /// <summary>这一帧画出来的房间名胶囊命中框（米），点击时直接用，和画面严格一致。</summary>
    private readonly List<(string Name, double CX, double CY, double W, double H)> _roomChipHits = new();
    // 正在拖动 / 调整的房间区域
    private int _areaDragIndex = -1;
    /// <summary>0 = 整体移动，1 = 拖边，2 = 拖角。</summary>
    private int _areaHandleKind;
    private int _areaHandleIndex;
    private List<FloorPlanDocument.PointDto> _areaOrigPoints = new();
    private Point _areaDragStart;
    private bool _areaDragPushed;
    private bool _roomDragging;
    private Point _roomDragStart;
    private Border? _roomDragSource;
    private Border? _roomDragGhost;

    /// <summary>
    /// 本账号的房间清单：设备缓存里带回来的房间名 + 主界面排过序的房间，
    /// 顺序沿用主界面侧栏拖过的顺序。拖一行到平面图上，就把这个房间名落在落点。
    /// </summary>
    private List<string> LoadAccountRooms()
    {
        var names = new List<string>();

        void Add(string? raw)
        {
            var name = (raw ?? "").Trim();
            if (name.Length == 0 || name == "未分配房间" || name == "共享设备") return;
            if (!names.Contains(name)) names.Add(name);
        }

        if (DeviceCacheStore.Load() is { } devices)
        {
            foreach (var d in devices) Add(d.RoomName);
        }

        // 主界面侧栏里排过序的房间（包括暂时没有设备的房间）也一并列出来
        foreach (var n in AppSettingsStore.RoomOrder) Add(n);

        var order = AppSettingsStore.RoomOrder;
        if (order.Length == 0) return names;

        var rank = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < order.Length; i++)
            if (!rank.ContainsKey(order[i])) rank[order[i]] = i;

        return names.OrderBy(n => rank.TryGetValue(n, out var r) ? r : int.MaxValue).ToList();
    }

    private void BuildRoomList()
    {
        if (RoomListStack is null) return;
        RoomListStack.Children.Clear();

        var rooms = LoadAccountRooms();
        if (rooms.Count == 0)
        {
            RoomListStack.Children.Add(new TextBlock
            {
                Text = "还没有读到房间：登录米家后这里会列出账号里的所有房间；点一个房间再在平面图上拖框，就能划出它对应的区域。",
                FontSize = 11,
                LineHeight = 17,
                TextWrapping = TextWrapping.Wrap,
                Foreground = BrushOf("Text2Brush", "#99A1B3"),
                Margin = new Thickness(6, 4, 6, 4)
            });
            return;
        }

        foreach (var name in rooms) RoomListStack.Children.Add(CreateRoomRow(name));
    }

    private Border CreateRoomRow(string name)
    {
        var row = new Border();
        row.Classes.Add("RoomRow");

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto") };
        grid.Children.Add(CreateRoomIcon(name));

        var text = new TextBlock
        {
            Text = name,
            FontSize = 12.5,
            VerticalAlignment = VA.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = BrushOf("TextBrush", "#EEF1F6")
        };
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        // 已经分配了区域的房间：行尾一枚和平面图 / 胶囊同色的小圆点
        var style = _doc.FindRoomStyle(name);
        var assigned = style is not null && _doc.RoomAreas.Any(a =>
            string.Equals((a.Name ?? "").Trim(), name, StringComparison.Ordinal));
        var dotColor = RoomColorOf(name);
        var dot = new Border
        {
            Width = 9,
            Height = 9,
            CornerRadius = new CornerRadius(4.5),
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VA.Center,
            IsVisible = assigned,
            Background = new SolidColorBrush(Color.FromRgb(dotColor.Red, dotColor.Green, dotColor.Blue)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1)
        };
        Grid.SetColumn(dot, 2);
        grid.Children.Add(dot);
        if (style is not null && !string.IsNullOrWhiteSpace(style.DisplayName)
            && !string.Equals(style.DisplayName.Trim(), name, StringComparison.Ordinal))
        {
            ToolTip.SetTip(dot, $"3D 显示：{style.DisplayName.Trim()}");
        }

        var grip = new TextBlock
        {
            Text = "⋮⋮",
            FontSize = 10,
            VerticalAlignment = VA.Center,
            Foreground = BrushOf("Text3Brush", "#99A1B3"),
            Margin = new Thickness(6, 0, 0, 0)
        };
        Grid.SetColumn(grip, 3);
        grid.Children.Add(grip);

        row.Child = grid;
        row.Tag = name;
        if (string.Equals(_roomAreaName, name, StringComparison.Ordinal)) row.Classes.Add("on");
        ToolTip.SetTip(row, $"点一下划「{name}」的区域；按住拖到图上自动识别，可多次拖入补齐角落");
        row.PointerPressed += (_, e) => BeginRoomDrag(row, name, e);
        row.PointerMoved += UpdateRoomDrag;
        row.PointerReleased += EndRoomDrag;
        row.PointerCaptureLost += (_, _) => CleanupRoomDrag();
        return row;
    }

    /// <summary>
    /// 房间行左侧的小图标：和侧栏房间图标共用同一套 key —— 玻璃模式取 Assets/Nav 的多色 SVG，
    /// 细线模式取线稿；用户给这个房间设过自定义图时优先显示那张。
    /// </summary>
    private Control CreateRoomIcon(string name)
    {
        var slot = new Panel
        {
            Width = 18,
            Height = 18,
            VerticalAlignment = VA.Center,
            Margin = new Thickness(0, 0, 9, 0)
        };

        var custom = CustomIconStore.Get(CustomIconStore.RoomScope, name);
        if (custom is not null)
        {
            var customImage = new Image
            {
                Width = 18,
                Height = 18,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HA.Center,
                VerticalAlignment = VA.Center,
                Source = custom.Image
            };
            RenderOptions.SetBitmapInterpolationMode(customImage, BitmapInterpolationMode.MediumQuality);
            slot.Children.Add(customImage);
            return slot;
        }

        var key = RoomChip.ResolveIcon(name);
        if (IconStyleStore.Glass)
        {
            var svg = new Image
            {
                Width = 18,
                Height = 18,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HA.Center,
                VerticalAlignment = VA.Center,
                Source = RoomSvg.Convert(key, typeof(IImage), null, CultureInfo.InvariantCulture) as IImage
            };
            RenderOptions.SetBitmapInterpolationMode(svg, BitmapInterpolationMode.MediumQuality);
            slot.Children.Add(svg);
            return slot;
        }

        slot.Children.Add(new Viewbox
        {
            Width = 16,
            Height = 16,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HA.Center,
            VerticalAlignment = VA.Center,
            Child = new Panel
            {
                Width = 24,
                Height = 24,
                Children =
                {
                    new APath
                    {
                        Width = 24,
                        Height = 24,
                        Stretch = Stretch.None,
                        Data = NavIcons.LineFor(key),
                        Stroke = BrushOf("Text2Brush", "#C7CDDA"),
                        StrokeThickness = 1.4,
                        StrokeLineCap = PenLineCap.Round,
                        StrokeJoin = PenLineJoin.Round
                    }
                }
            }
        });
        return slot;
    }

    private static readonly NavSvgConverter RoomSvg = new();

    private void OnIconStyleChanged(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(BuildRoomList);

    private void OnCustomIconChanged(object? sender, CustomIconChangedEventArgs e)
    {
        if (e.Scope == CustomIconStore.RoomScope) Dispatcher.UIThread.Post(BuildRoomList);
    }

    private void BeginRoomDrag(Border row, string name, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) return;
        _roomDragSource = row;
        _roomDragName = name;
        _roomDragging = false;
        _roomDragStart = e.GetPosition(DragLayer);
        e.Pointer.Capture(row);
        e.Handled = true;
    }

    private void UpdateRoomDrag(object? sender, PointerEventArgs e)
    {
        if (_roomDragName is null) return;
        var p = e.GetPosition(DragLayer);
        if (!_roomDragging)
        {
            if (Math.Abs(p.X - _roomDragStart.X) < 5 && Math.Abs(p.Y - _roomDragStart.Y) < 5) return;
            _roomDragging = true;
            _roomDragSource?.SetValue(Border.BackgroundProperty, Brushes.Transparent);

            var ghostText = new TextBlock
            {
                Text = _roomDragName,
                FontSize = 12,
                Foreground = BrushOf("TextBrush", "#EEF1F6"),
                VerticalAlignment = VA.Center
            };
            _roomDragGhost = new Border
            {
                Height = 32,
                CornerRadius = new CornerRadius(16),
                Padding = new Thickness(13, 0, 13, 0),
                Background = BrushOf("CardSolidBrush", "#F2141728"),
                BorderBrush = BrushOf("AccentBrush", "#7C5CFC"),
                BorderThickness = new Thickness(1),
                BoxShadow = BoxShadows.Parse("0 10 24 0 #4A02040A"),
                Child = ghostText,
                IsHitTestVisible = false
            };
            DragLayer.Children.Add(_roomDragGhost);
        }

        if (_roomDragGhost is { } ghost)
        {
            Canvas.SetLeft(ghost, p.X + 14);
            Canvas.SetTop(ghost, p.Y - 16);
        }

        UpdateRoomDragPreview(e, _roomDragName);
    }

    /// <summary>
    /// 拖动房间行经过画布时，实时把「大概会识别成哪块区域」画出来：
    /// 虚线边框 + 轻色彩底，松手前就能看出范围合不合理。
    /// </summary>
    private void UpdateRoomDragPreview(PointerEventArgs e, string name)
    {
        var p = e.GetPosition(CanvasHost);
        var bounds = CanvasHost.Bounds;
        if (p.X < 0 || p.Y < 0 || p.X > bounds.Width || p.Y > bounds.Height)
        {
            if (_roomDragPreviewAreas is not null)
            {
                _roomDragPreviewAreas = null;
                _roomDragPreviewName = null;
                RenderCanvas();
            }
            return;
        }

        var m = PixelToMeters(p);
        // 每挪一小步才重算一次：识别要跑网格漫水，不能跟着每个像素白跑
        if (_roomDragPreviewAreas is not null
            && string.Equals(_roomDragPreviewName, name, StringComparison.Ordinal)
            && Math.Abs(m.X - _roomPreviewAt.X) < 0.12
            && Math.Abs(m.Y - _roomPreviewAt.Y) < 0.12)
        {
            return;
        }

        _roomDragPreviewName = name;
        _roomPreviewAt = m;
        _roomDragPreviewAreas = ComputeRoomRegionPolygons(name, m);
        RenderCanvas();
    }

    private void EndRoomDrag(object? sender, PointerReleasedEventArgs e)
    {
        if (_roomDragName is not { } name)
        {
            CleanupRoomDrag();
            return;
        }

        var wasDragging = _roomDragging;
        var p = e.GetPosition(CanvasHost);
        CleanupRoomDrag();
        if (!wasDragging)
        {
            SetRoomAreaName(name);
            SelectTool("roomarea");
            UpdateStatus($"在图上拖框划出「{name}」的区域；拖边可调整，连续拖多块可拼不规则形状");
            return;
        }

        var bounds = CanvasHost.Bounds;
        if (p.X < 0 || p.Y < 0 || p.X > bounds.Width || p.Y > bounds.Height)
        {
            UpdateStatus("把房间名拖到右边的平面图上再松手");
            return;
        }

        // 拖到平面图上：按墙体和相邻房间自动划出一块区域，之后可拖边 / 拖角微调
        PlaceRoomAreaAuto(name, PixelToMeters(p));
    }

    private void CleanupRoomDrag()
    {
        if (_roomDragGhost is { } ghost)
        {
            DragLayer.Children.Remove(ghost);
            _roomDragGhost = null;
        }

        _roomDragSource?.ClearValue(Border.BackgroundProperty);
        _roomDragSource = null;
        _roomDragName = null;
        _roomDragging = false;
        if (_roomDragPreviewAreas is not null)
        {
            _roomDragPreviewAreas = null;
            _roomDragPreviewName = null;
            RenderCanvas();
        }
    }

    /// <summary>「房间」步骤页（左侧房间清单常驻的那一页）：只有这一页铺满全部房间底色、藏起家具和控制器。</summary>
    private bool IsRoomPage => RoomRail is { IsVisible: true };

    /// <summary>画布上实际要不要画家具：房间页临时收起，不改用户自己的显示开关。</summary>
    private bool ShowFurnitureOnCanvas => _showFurnitureLayer && !IsRoomPage;

    /// <summary>画布上实际要不要画控制器：房间页临时收起，切回其他页自动恢复。</summary>
    private bool ShowDevicesOnCanvas => _showDeviceLayer && !IsRoomPage;

    /// <summary>房间配色：已分配就用存的颜色，还没落位时按下一个未使用色预览，落位后颜色不变。</summary>
    private SKColor RoomColorOf(string name)
    {
        var style = _doc.FindRoomStyle(name);
        if (style is not null && !string.IsNullOrWhiteSpace(style.Color)
            && SKColor.TryParse(style.Color, out var stored))
        {
            return stored;
        }

        var used = new HashSet<string>(
            _doc.RoomStyles.Select(s => (s.Color ?? "").Trim()).Where(c => c.Length > 0),
            StringComparer.OrdinalIgnoreCase);
        foreach (var hex in FloorPlanDocument.RoomColorPalette)
        {
            if (used.Contains(hex)) continue;
            if (SKColor.TryParse(hex, out var color)) return color;
        }
        return SKColor.Parse("#6E8BFF");
    }

    /// <summary>房间名胶囊的落点：有同名文字标签就沿用它的位置，否则放在最大一块区域的中心。</summary>
    private (double X, double Y) RoomChipAnchor(string name, int mainIndex)
    {
        var label = _doc.RoomLabels.FirstOrDefault(l =>
            string.Equals((l.Text ?? "").Trim(), name, StringComparison.Ordinal));
        if (label is not null) return (label.X, label.Y);
        return AreaCenter(_doc.RoomAreas[mainIndex]);
    }

    /// <summary>同一房间的所有区域（按第一次出现的顺序）：主块取面积最大的那一块，用来放房间名胶囊。</summary>
    private List<(string Name, List<int> Indices, int Main)> RoomAreaGroups()
    {
        var groups = new List<(string Name, List<int> Indices, int Main)>();
        for (var i = 0; i < _doc.RoomAreas.Count; i++)
        {
            var area = _doc.RoomAreas[i];
            var name = (area.Name ?? "").Trim();
            if (name.Length == 0 || AreaPolygon(area).Count < 3) continue;
            var found = groups.FindIndex(g => string.Equals(g.Name, name, StringComparison.Ordinal));
            if (found < 0)
            {
                groups.Add((name, new List<int> { i }, i));
                continue;
            }

            var group = groups[found];
            group.Indices.Add(i);
            var main = _doc.RoomAreas[group.Main];
            if (AreaAbs(area) > AreaAbs(main)) group = (group.Name, group.Indices, i);
            groups[found] = group;
        }
        return groups;
    }

    private static List<FloorPlanDocument.PointDto> ClonePoints(IReadOnlyList<FloorPlanDocument.PointDto> pts) =>
        pts.Select(p => new FloorPlanDocument.PointDto(p.X, p.Y)).ToList();

    private static List<FloorPlanDocument.PointDto> RectPolygon(double x, double y, double w, double h) => new()
    {
        new(x, y), new(x + w, y), new(x + w, y + h), new(x, y + h)
    };

    private static List<FloorPlanDocument.PointDto> AreaPolygon(FloorPlanDocument.RoomAreaDto area)
    {
        var pts = area.Outline();
        return pts;
    }

    private static double AreaAbs(FloorPlanDocument.RoomAreaDto area) => PolygonAreaAbs(area.Outline());

    private static void SetAreaPolygon(FloorPlanDocument.RoomAreaDto area, List<FloorPlanDocument.PointDto> pts)
    {
        area.Points = pts;
        area.Normalize();
    }

    private (double X, double Y) AreaCenter(FloorPlanDocument.RoomAreaDto area)
    {
        var pts = area.Outline();
        if (pts.Count < 3) return (area.X + area.W / 2, area.Y + area.H / 2);
        double twice = 0, sx = 0, sy = 0;
        for (var i = 0; i < pts.Count; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % pts.Count];
            var cross = a.X * b.Y - b.X * a.Y;
            twice += cross;
            sx += (a.X + b.X) * cross;
            sy += (a.Y + b.Y) * cross;
        }
        if (Math.Abs(twice) > 1e-6)
        {
            var cx = sx / (3 * twice);
            var cy = sy / (3 * twice);
            if (PointInPolygon(new Point(cx, cy), pts)) return (cx, cy);
        }
        return (area.X + area.W / 2, area.Y + area.H / 2);
    }

    /// <summary>把账号里的房间名当成一段文字落到平面图上：不绑定区域，同一块地面可以放多个。</summary>
    private void PlaceRoomName(string name, Point m)
    {
        PushHistory();
        EnsureLayerVisible("label");   // 房间名层关着的话先打开，放下去能立刻看到
        var label = new FloorPlanDocument.RoomLabelDto
        {
            Id = $"rlabel_{DateTime.Now:HHmmssfff}_{_doc.RoomLabels.Count + 1}",
            Text = name,
            X = Math.Round(m.X, 3),
            Y = Math.Round(m.Y, 3)
        };
        _doc.RoomLabels.Add(label);
        _selection = ("label", _doc.RoomLabels.Count - 1);
        _selOpeningWall = null;
        _selOpening = null;
        _moving = null;
        BuildProps();
        RenderCanvas();
        UpdateStatus($"已把「{name}」放到平面图上 · 可继续拖、可重复放");
    }

    /// <summary>点中房间行：记住当前要划区域的房间，并把选中态亮出来。</summary>
    private void SetRoomAreaName(string name)
    {
        if (!string.Equals(_roomAreaName, name, StringComparison.Ordinal)) ClearSelection();
        _roomAreaName = name;
        if (RoomListStack is null) return;
        foreach (var child in RoomListStack.Children.OfType<Border>())
        {
            if (child.Tag is not string rowName) continue;
            if (string.Equals(rowName, name, StringComparison.Ordinal))
                child.Classes.Add("on");
            else
                child.Classes.Remove("on");
        }
    }

    /// <summary>按户型坐标找最上层（最后画的）房间区域。</summary>
    private int HitRoomArea(Point m)
    {
        for (var i = _doc.RoomAreas.Count - 1; i >= 0; i--)
        {
            var pts = AreaPolygon(_doc.RoomAreas[i]);
            if (pts.Count >= 3 && PointInPolygon(m, pts)) return i;
        }
        return -1;
    }

    /// <summary>点开的那间房：只判它各块的边 / 角手柄，内部让给家具和控制器。</summary>
    private bool HitRevealedRoomAreaHandle(Point m, string name, out int index, out int kind, out int handleIndex)
    {
        index = -1;
        kind = 0;
        handleIndex = 0;
        for (var i = _doc.RoomAreas.Count - 1; i >= 0; i--)
        {
            if (!string.Equals((_doc.RoomAreas[i].Name ?? "").Trim(), name, StringComparison.Ordinal)) continue;
            if (!HitRoomAreaHandle(m, i, out var k, out var h)) continue;
            index = i;
            kind = k;
            handleIndex = h;
            return true;
        }
        return false;
    }

    /// <summary>把画出来的矩形记为当前房间的一块区域；同一房间可多次划，拼出不规则形状。超出围墙的部分自动裁掉。</summary>
    private void AddRoomArea(double x0, double y0, double x1, double y1)
    {
        if (string.IsNullOrWhiteSpace(_roomAreaName)) return;
        var rect = RectPolygon(x0, y0, x1 - x0, y1 - y0);
        var parts = ClipPolygonToInterior(rect);
        if (parts.Count == 0)
        {
            UpdateStatus("围墙之外不能选择，请在围墙内的空间划区域");
            return;
        }

        PushHistory();
        _doc.EnsureRoomStyle(_roomAreaName);
        var firstIndex = _doc.RoomAreas.Count;
        foreach (var poly in parts)
        {
            var area = new FloorPlanDocument.RoomAreaDto
            {
                Id = $"rarea_{DateTime.Now:HHmmssfff}_{_doc.RoomAreas.Count + 1}",
                Name = _roomAreaName,
                Points = ClonePoints(poly)
            };
            area.Normalize();
            _doc.RoomAreas.Add(area);
        }

        var focus = MergeSameRoomAreas(firstIndex, out var mergedAny);
        _selection = ("area", focus);
        _selOpeningWall = null;
        _selOpening = null;
        _moving = null;
        BuildRoomList();
        BuildProps();
        RenderCanvas();
        var roomName = _roomAreaName;
        UpdateStatus(mergedAny
            ? $"已划出「{roomName}」的围墙内区域并和原有区域自动合并"
            : parts.Count > 1
                ? $"已划出「{roomName}」的围墙内区域（{parts.Count} 块），拖边或拖角可调整"
                : $"已划出「{roomName}」的一块区域 · 拖边或拖角可调整，可继续划下一块");
    }

    /// <summary>
    /// 把房间行拖到平面图上：按落点所在墙体围出的范围自动划一块区域；
    /// 开放式连通空间没有围墙时，用相邻房间名 / 已划区域取中点，先粗略分到各自房间，再交给手动拖边微调。
    /// </summary>
    private void PlaceRoomAreaAuto(string name, Point drop)
    {
        var hit = HitRoomArea(drop);
        if (hit >= 0)
        {
            var existing = _doc.RoomAreas[hit];
            if (string.Equals(existing.Name.Trim(), name.Trim(), StringComparison.Ordinal))
            {
                _selection = ("area", hit);
                _selOpeningWall = null;
                _selOpening = null;
                _moving = null;
                BuildProps();
                RenderCanvas();
                UpdateStatus($"这里已经是「{name}」的区域 · 拖边或拖角可调整");
            }
            else
            {
                UpdateStatus($"这块已经是「{existing.Name}」的区域，换个位置再拖入");
            }
            return;
        }

        var polys = ComputeRoomRegionPolygons(name, drop);
        if (polys.Count == 0)
        {
            var interiors = InteriorRegions();
            UpdateStatus(interiors.Count > 0 && FindInteriorRegion(drop, interiors) is null
                ? "围墙之外不能选择，请拖到围墙内的空间"
                : "这里没识别出可用区域，换个墙内的位置再拖入");
            return;
        }

        PushHistory();
        _doc.EnsureRoomStyle(name);
        var firstIndex = _doc.RoomAreas.Count;
        foreach (var poly in polys)
        {
            var area = new FloorPlanDocument.RoomAreaDto
            {
                Id = $"rarea_{DateTime.Now:HHmmssfff}_{_doc.RoomAreas.Count + 1}",
                Name = name,
                Points = ClonePoints(poly)
            };
            area.Normalize();
            _doc.RoomAreas.Add(area);
        }

        var focus = MergeSameRoomAreas(firstIndex, out var mergedAny);
        _roomAreaName = name;
        _selection = ("area", focus);
        _selOpeningWall = null;
        _selOpening = null;
        _moving = null;
        BuildRoomList();
        BuildProps();
        RenderCanvas();
        var blocks = Math.Max(1, polys.Count);
        UpdateStatus(mergedAny
            ? $"已划出「{name}」区域，和原有区域自动连成一体"
            : blocks > 1
                ? $"已划出「{name}」区域（{blocks} 块），拖边 / 角可微调"
                : $"已划出「{name}」区域，拖边 / 角可调整，可再次拖入补齐角落");
    }

    /// <summary>户型里所有墙、房间、标签、区域的外框范围；用于开放空间找不到边墙时兜底。</summary>
    private (double X0, double Y0, double X1, double Y1) PlanExtents(Point drop)
    {
        var x0 = double.MaxValue;
        var y0 = double.MaxValue;
        var x1 = double.MinValue;
        var y1 = double.MinValue;
        void Add(double x, double y)
        {
            if (x < x0) x0 = x;
            if (x > x1) x1 = x;
            if (y < y0) y0 = y;
            if (y > y1) y1 = y;
        }

        foreach (var w in _doc.Walls)
        {
            if (w.AlongX) { Add(w.From, w.At); Add(w.To, w.At); }
            else { Add(w.At, w.From); Add(w.At, w.To); }
        }
        foreach (var room in _doc.Rooms)
            foreach (var p in room.Polygon) Add(p.X, p.Y);
        foreach (var label in _doc.RoomLabels) Add(label.X, label.Y);
        foreach (var area in _doc.RoomAreas) { Add(area.X, area.Y); Add(area.X + area.W, area.Y + area.H); }

        if (x0 == double.MaxValue) return (drop.X - 3, drop.Y - 3, drop.X + 3, drop.Y + 3);
        if (drop.X < x0 || drop.X > x1) { x0 = Math.Min(x0, drop.X - 1); x1 = Math.Max(x1, drop.X + 1); }
        if (drop.Y < y0 || drop.Y > y1) { y0 = Math.Min(y0, drop.Y - 1); y1 = Math.Max(y1, drop.Y + 1); }
        return (x0, y0, x1, y1);
    }

    private double NearestWallX(double px, double py, bool right, double fallback)
    {
        var best = fallback;
        foreach (var w in _doc.Walls)
        {
            if (w.AlongX) continue;
            var lo = Math.Min(w.From, w.To);
            var hi = Math.Max(w.From, w.To);
            if (py < lo - 0.03 || py > hi + 0.03) continue;
            if (right) { if (w.At > px + 0.03 && w.At < best) best = w.At; }
            else { if (w.At < px - 0.03 && w.At > best) best = w.At; }
        }
        return best;
    }

    private double NearestWallY(double px, double py, bool down, double fallback)
    {
        var best = fallback;
        foreach (var w in _doc.Walls)
        {
            if (!w.AlongX) continue;
            var lo = Math.Min(w.From, w.To);
            var hi = Math.Max(w.From, w.To);
            if (px < lo - 0.03 || px > hi + 0.03) continue;
            if (down) { if (w.At > py + 0.03 && w.At < best) best = w.At; }
            else { if (w.At < py - 0.03 && w.At > best) best = w.At; }
        }
        return best;
    }

    /// <summary>
    /// 旧数据里可能已有划到围墙外的房间区域：加载时把墙外部分裁掉，整块都在墙外的直接移除。
    /// </summary>
    private void TrimRoomAreasToInterior()
    {
        if (_doc.RoomAreas.Count == 0) return;
        if (InteriorRegions().Count == 0) return;
        var changed = false;
        var next = new List<FloorPlanDocument.RoomAreaDto>();
        foreach (var area in _doc.RoomAreas)
        {
            var poly = AreaPolygon(area);
            if (poly.Count < 3) continue;
            if (IsPolygonInsideInterior(poly))
            {
                next.Add(area);
                continue;
            }
            var parts = ClipPolygonToInterior(poly);
            changed = true;
            for (var p = 0; p < parts.Count; p++)
            {
                var clone = new FloorPlanDocument.RoomAreaDto
                {
                    Id = p == 0 ? area.Id : $"rarea_{DateTime.Now:HHmmssfff}_{next.Count + 1}",
                    Name = area.Name,
                    Points = ClonePoints(parts[p])
                };
                clone.Normalize();
                next.Add(clone);
            }
        }
        if (!changed) return;
        _doc.RoomAreas.Clear();
        _doc.RoomAreas.AddRange(next);
        foreach (var area in _doc.RoomAreas) _doc.EnsureRoomStyle(area.Name);
    }

    /// <summary>
    /// 围墙围出来的全部室内区域；还没画封闭围墙时退回房间多边形。用于把房间范围限制在墙内。
    /// </summary>
    private List<FloorPlanDocument.PointDto[]> InteriorRegions()
    {
        var wallRegions = FloorPlanDocument.WallEnclosedRegions(_doc.Walls, 0.5);
        if (wallRegions.Count > 0) return wallRegions;
        var roomRegions = new List<FloorPlanDocument.PointDto[]>();
        foreach (var room in _doc.Rooms)
        {
            if (room.Polygon is { Count: >= 3 })
                roomRegions.Add(room.Polygon.ToArray());
        }
        return roomRegions;
    }

    private static FloorPlanDocument.PointDto[]? FindInteriorRegion(
        Point p,
        IReadOnlyList<FloorPlanDocument.PointDto[]> regions)
    {
        FloorPlanDocument.PointDto[]? best = null;
        var bestArea = double.MaxValue;
        foreach (var region in regions)
        {
            if (region.Length < 3 || !PointInPolygon(p, region)) continue;
            var area = PolygonAreaAbs(region);
            if (area >= bestArea) continue;
            bestArea = area;
            best = region;
        }
        return best;
    }

    private static bool MaskHasAny(RoomMask mask)
    {
        for (var i = 0; i < mask.NX; i++)
        for (var j = 0; j < mask.NY; j++)
            if (mask.Bits[i, j]) return true;
        return false;
    }

    /// <summary>只保留落在指定围墙区域内的栅格，墙外空间直接剔掉。</summary>
    private static void ClipMaskToRegion(RoomMask mask, IReadOnlyList<FloorPlanDocument.PointDto> region)
    {
        if (region.Count < 3) return;
        var rx0 = region.Min(p => p.X);
        var y0 = region.Min(p => p.Y);
        var rx1 = region.Max(p => p.X);
        var ry1 = region.Max(p => p.Y);
        for (var i = 0; i < mask.NX; i++)
        for (var j = 0; j < mask.NY; j++)
        {
            if (!mask.Bits[i, j]) continue;
            var x = mask.X0 + (i + 0.5) * mask.Cell;
            var y = mask.Y0 + (j + 0.5) * mask.Cell;
            if (x < rx0 || x > rx1 || y < y0 || y > ry1 || !PointInPolygon(new Point(x, y), region))
                mask.Bits[i, j] = false;
        }
    }

    private static bool MaskInsideRegion(RoomMask mask, IReadOnlyList<FloorPlanDocument.PointDto> region)
    {
        if (region.Count < 3) return false;
        var rx0 = region.Min(p => p.X);
        var y0 = region.Min(p => p.Y);
        var rx1 = region.Max(p => p.X);
        var ry1 = region.Max(p => p.Y);
        for (var i = 0; i < mask.NX; i++)
        for (var j = 0; j < mask.NY; j++)
        {
            if (!mask.Bits[i, j]) continue;
            var x = mask.X0 + (i + 0.5) * mask.Cell;
            var y = mask.Y0 + (j + 0.5) * mask.Cell;
            if (x < rx0 || x > rx1 || y < y0 || y > ry1 || !PointInPolygon(new Point(x, y), region))
                return false;
        }
        return true;
    }

    private static bool BoundsOverlap(
        IReadOnlyList<FloorPlanDocument.PointDto> a,
        IReadOnlyList<FloorPlanDocument.PointDto> b)
    {
        var ax0 = a.Min(p => p.X);
        var ay0 = a.Min(p => p.Y);
        var ax1 = a.Max(p => p.X);
        var ay1 = a.Max(p => p.Y);
        var bx0 = b.Min(p => p.X);
        var by0 = b.Min(p => p.Y);
        var bx1 = b.Max(p => p.X);
        var by1 = b.Max(p => p.Y);
        return ax0 <= bx1 && ax1 >= bx0 && ay0 <= by1 && ay1 >= by0;
    }

    private static List<List<FloorPlanDocument.PointDto>> ClipPolygonToRegion(
        List<FloorPlanDocument.PointDto> poly,
        IReadOnlyList<FloorPlanDocument.PointDto> region)
    {
        var mask = RasterizeRoomPolygon(poly);
        ClipMaskToRegion(mask, region);
        if (!MaskHasAny(mask)) return new List<List<FloorPlanDocument.PointDto>>();
        var reference = poly.Concat(region).ToList();
        return ExtractRoomMaskPolygons(mask, reference);
    }

    /// <summary>按室内围墙裁一个多边形；跨到围墙外的部分直接裁掉。</summary>
    private List<List<FloorPlanDocument.PointDto>> ClipPolygonToInterior(List<FloorPlanDocument.PointDto> poly)
    {
        var regions = InteriorRegions();
        if (regions.Count == 0) return new List<List<FloorPlanDocument.PointDto>> { poly };
        var result = new List<List<FloorPlanDocument.PointDto>>();
        foreach (var region in regions)
        {
            if (!BoundsOverlap(poly, region)) continue;
            result.AddRange(ClipPolygonToRegion(poly, region));
        }
        return result;
    }

    /// <summary>这块范围是否完整落在某一个围墙封闭区域内，不能越过围墙。</summary>
    private bool IsPolygonInsideInterior(IReadOnlyList<FloorPlanDocument.PointDto> poly)
    {
        var regions = InteriorRegions();
        if (regions.Count == 0) return true;
        var px1 = poly.Max(p => p.X);
        var py1 = poly.Max(p => p.Y);
        foreach (var region in regions)
        {
            if (region.Length < 3) continue;
            if (region.Min(p => p.X) > px1 + 0.03 || region.Max(p => p.X) < poly.Min(p => p.X) - 0.03) continue;
            if (region.Min(p => p.Y) > py1 + 0.03 || region.Max(p => p.Y) < poly.Min(p => p.Y) - 0.03) continue;
            var mask = RasterizeRoomPolygon(poly);
            if (MaskInsideRegion(mask, region)) return true;
        }
        return false;
    }

    /// <summary>
    /// 把落点所在的房间识别成整体轮廓多边形：墙围出的封闭区域（门洞不连通）优先，
    /// 有同名房间多边形就直接用多边形；L 型、转角都是一个完整多边形，不再切成碎条。
    /// 落点在围墙之外时直接返回空，不会选出墙外空间。
    /// </summary>
    private List<List<FloorPlanDocument.PointDto>> ComputeRoomRegionPolygons(string name, Point drop)
    {
        var key = (name ?? "").Trim();
        if (key.Length == 0) return new List<List<FloorPlanDocument.PointDto>>();

        var interiors = InteriorRegions();
        var allowedRegion = interiors.Count == 0 ? null : FindInteriorRegion(drop, interiors);
        if (interiors.Count > 0 && allowedRegion is null)
            return new List<List<FloorPlanDocument.PointDto>>();

        // 1) 户型里本来就有同名房间多边形：这是最准的边界
        var named = _doc.Rooms
            .Where(r => r.Polygon.Count >= 3 && string.Equals((r.Name ?? "").Trim(), key, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var hitNamed = named.FirstOrDefault(r => PointInPolygon(drop, r.Polygon));
        if (hitNamed is not null)
        {
            var mask = RasterizeRoomPolygon(hitNamed.Polygon);
            SubtractOtherRoomAreas(mask, key);
            if (allowedRegion is not null) ClipMaskToRegion(mask, allowedRegion);
            var reference = allowedRegion is null
                ? hitNamed.Polygon
                : hitNamed.Polygon.Concat(allowedRegion).ToList();
            var polys = ExtractRoomMaskPolygons(mask, reference);
            if (polys.Count > 0) return polys;
        }

        // 2) 墙体围出来的封闭区域：按落点找到那一间，门洞算墙、不跨房间
        var regions = FloorPlanDocument.WallEnclosedRegions(_doc.Walls, 0.5);
        var boundary = regions
            .Where(p => p.Length >= 3 && PointInPolygon(drop, p))
            .OrderBy(PolygonAreaAbs)
            .FirstOrDefault();
        if (boundary is not null)
        {
            var mask = RasterizeRoomPolygon(boundary);
            SubtractOtherRoomAreas(mask, key);
            PartitionOpenRegion(mask, key, drop, boundary);
            var polys = ExtractRoomMaskPolygons(mask, boundary);
            if (polys.Count > 0) return polys;
        }

        // 3) 落点在一块已有房间多边形里（常见是整层地面）：按多边形裁，再按相邻房间名分开
        var containing = _doc.Rooms
            .Where(r => r.Polygon.Count >= 3 && PointInPolygon(drop, r.Polygon))
            .OrderBy(r => PolygonAreaAbs(r.Polygon))
            .FirstOrDefault();
        if (containing is not null)
        {
            var mask = RasterizeRoomPolygon(containing.Polygon);
            SubtractOtherRoomAreas(mask, key);
            if (allowedRegion is not null) ClipMaskToRegion(mask, allowedRegion);
            PartitionOpenRegion(mask, key, drop, allowedRegion is null ? containing.Polygon : allowedRegion.ToList());
            var reference = allowedRegion is null
                ? containing.Polygon
                : containing.Polygon.Concat(allowedRegion).ToList();
            var polys = ExtractRoomMaskPolygons(mask, reference);
            if (polys.Count > 0) return polys;
        }

        // 4) 兜底：还是按最近四面墙给一个起始矩形，之后可以手动拖；同样不能超出围墙
        var rect = ComputeAutoRoomArea(key, drop);
        var rectPoly = RectPolygon(rect.X, rect.Y, rect.W, rect.H);
        if (allowedRegion is null) return new List<List<FloorPlanDocument.PointDto>> { rectPoly };
        return ClipPolygonToRegion(rectPoly, allowedRegion);
    }

    /// <summary>房型栅格：0.05 m 一格，够贴墙又不至于算得太慢。</summary>
    private sealed class RoomMask
    {
        public double X0;
        public double Y0;
        public double Cell;
        public int NX;
        public int NY;
        public bool[,] Bits = new bool[0, 0];
    }

    private static RoomMask RasterizeRoomPolygon(IReadOnlyList<FloorPlanDocument.PointDto> polygon)
    {
        var x0 = polygon.Min(p => p.X);
        var y0 = polygon.Min(p => p.Y);
        var x1 = polygon.Max(p => p.X);
        var y1 = polygon.Max(p => p.Y);
        // 超大方案自动放粗格子，避免一次识别就分配出几百万格的数组
        var cell = Math.Max(0.05, Math.Max(x1 - x0, y1 - y0) / 1600.0);
        var nx = Math.Max(1, (int)Math.Ceiling((x1 - x0) / cell));
        var ny = Math.Max(1, (int)Math.Ceiling((y1 - y0) / cell));
        var mask = new RoomMask
        {
            X0 = x0, Y0 = y0, Cell = cell, NX = nx, NY = ny,
            Bits = new bool[nx, ny]
        };
        for (var i = 0; i < nx; i++)
        for (var j = 0; j < ny; j++)
        {
            var p = new Point(x0 + (i + 0.5) * cell, y0 + (j + 0.5) * cell);
            mask.Bits[i, j] = PointInPolygon(p, polygon);
        }
        return mask;
    }

    /// <summary>别的房间已经分走的区域先抠掉：同房间的旧区域保留，方便继续拼。</summary>
    private void SubtractOtherRoomAreas(RoomMask mask, string key)
    {
        var others = new List<(FloorPlanDocument.RoomAreaDto Area, List<FloorPlanDocument.PointDto> Points)>();
        foreach (var area in _doc.RoomAreas)
        {
            if (string.Equals((area.Name ?? "").Trim(), key, StringComparison.Ordinal)) continue;
            var pts = AreaPolygon(area);
            if (pts.Count < 3) continue;
            others.Add((area, pts));
        }
        if (others.Count == 0) return;

        for (var i = 0; i < mask.NX; i++)
        for (var j = 0; j < mask.NY; j++)
        {
            if (!mask.Bits[i, j]) continue;
            var x = mask.X0 + (i + 0.5) * mask.Cell;
            var y = mask.Y0 + (j + 0.5) * mask.Cell;
            foreach (var (area, pts) in others)
            {
                if (x < area.X - 0.02 || x > area.X + area.W + 0.02) continue;
                if (y < area.Y - 0.02 || y > area.Y + area.H + 0.02) continue;
                if (PointInPolygon(new Point(x, y), pts))
                {
                    mask.Bits[i, j] = false;
                    break;
                }
            }
        }
    }

    /// <summary>
    /// 开放式空间（一整个大区域没有内墙）按落点与相邻房间参考点的横竖中线切开，只切出横平竖直的矩形范围，
    /// 不会出现斜边或斜角；独立一间关着门的房间不会被切。
    /// </summary>
    private void PartitionOpenRegion(RoomMask mask, string key, Point drop, IReadOnlyList<FloorPlanDocument.PointDto> boundary)
    {
        var others = new Dictionary<string, List<Point>>(StringComparer.Ordinal);

        void AddOther(string name, double x, double y)
        {
            var room = (name ?? "").Trim();
            if (room.Length == 0 || string.Equals(room, key, StringComparison.Ordinal)) return;
            if (!PointInPolygon(new Point(x, y), boundary)) return;
            if (!others.TryGetValue(room, out var list))
            {
                list = new List<Point>();
                others[room] = list;
            }
            if (list.All(p => Math.Abs(p.X - x) > 0.04 || Math.Abs(p.Y - y) > 0.04))
                list.Add(new Point(x, y));
        }

        foreach (var area in _doc.RoomAreas)
        {
            var name = (area.Name ?? "").Trim();
            if (string.Equals(name, key, StringComparison.Ordinal)) continue;
            var center = AreaCenter(area);
            AddOther(name, center.X, center.Y);
        }

        foreach (var label in _doc.RoomLabels)
        {
            var text = (label.Text ?? "").Trim();
            if (string.Equals(text, key, StringComparison.Ordinal)) continue;
            AddOther(text, label.X, label.Y);
        }

        foreach (var room in _doc.Rooms)
        {
            if (room.Polygon.Count < 3) continue;
            var name = (room.Name ?? "").Trim();
            if (name.Length == 0 || string.Equals(name, key, StringComparison.Ordinal)) continue;
            var cx = room.Polygon.Average(p => p.X);
            var cy = room.Polygon.Average(p => p.Y);
            AddOther(name, cx, cy);
        }

        if (others.Count == 0) return;

        // 每个其他房间参考点在 x / y 方向各压一条横竖中线：交点范围始终是横平竖直的矩形
        var x0 = mask.X0;
        var x1 = mask.X0 + mask.NX * mask.Cell;
        var y0 = mask.Y0;
        var y1 = mask.Y0 + mask.NY * mask.Cell;
        foreach (var anchors in others.Values)
        {
            foreach (var q in anchors)
            {
                if (q.X < drop.X - 0.05) x0 = Math.Max(x0, (q.X + drop.X) / 2);
                else if (q.X > drop.X + 0.05) x1 = Math.Min(x1, (q.X + drop.X) / 2);
                if (q.Y < drop.Y - 0.05) y0 = Math.Max(y0, (q.Y + drop.Y) / 2);
                else if (q.Y > drop.Y + 0.05) y1 = Math.Min(y1, (q.Y + drop.Y) / 2);
            }
        }
        if (x1 - x0 < 0.1 || y1 - y0 < 0.1) return;

        for (var i = 0; i < mask.NX; i++)
        for (var j = 0; j < mask.NY; j++)
        {
            if (!mask.Bits[i, j]) continue;
            var x = mask.X0 + (i + 0.5) * mask.Cell;
            var y = mask.Y0 + (j + 0.5) * mask.Cell;
            if (x < x0 || x > x1 || y < y0 || y > y1) mask.Bits[i, j] = false;
        }
    }

    /// <summary>
    /// 从栅格掩码里沿着边界走出一整圈轮廓多边形（不再按行切碎条）：
    /// 有多块互不相连的只留各自的外轮廓；只做共线合并与横竖边吸附，不做会把台阶收成斜边的简化，
    /// 保证每个角都是 90° 直角。
    /// </summary>
    private static List<List<FloorPlanDocument.PointDto>> ExtractRoomMaskPolygons(
        RoomMask mask,
        IReadOnlyList<FloorPlanDocument.PointDto>? reference = null)
    {
        var result = new List<List<FloorPlanDocument.PointDto>>();
        if (mask.NX <= 0 || mask.NY <= 0) return result;

        var starts = new Dictionary<(int X, int Y), List<(int X, int Y)>>();
        void Edge((int X, int Y) from, (int X, int Y) to)
        {
            if (!starts.TryGetValue(from, out var list))
            {
                list = new List<(int X, int Y)>();
                starts[from] = list;
            }
            list.Add(to);
        }

        for (var i = 0; i < mask.NX; i++)
        for (var j = 0; j < mask.NY; j++)
        {
            if (!mask.Bits[i, j]) continue;
            if (j == 0 || !mask.Bits[i, j - 1]) Edge((i, j), (i + 1, j));
            if (i == mask.NX - 1 || !mask.Bits[i + 1, j]) Edge((i + 1, j), (i + 1, j + 1));
            if (j == mask.NY - 1 || !mask.Bits[i, j + 1]) Edge((i + 1, j + 1), (i, j + 1));
            if (i == 0 || !mask.Bits[i - 1, j]) Edge((i, j + 1), (i, j));
        }

        static int TurnPriority((int Dx, int Dy) inDir, (int Dx, int Dy) outDir)
        {
            // 屏幕坐标 y 向下：右转 = (-dy, dx)；贴着填充块右侧走，分叉口也不会串到另一块
            if (outDir == (-inDir.Dy, inDir.Dx)) return 0;
            if (outDir == inDir) return 1;
            if (outDir == (inDir.Dy, -inDir.Dx)) return 2;
            return 3;
        }

        var used = new HashSet<((int X, int Y) From, (int X, int Y) To)>();
        foreach (var kv in starts.OrderBy(k => k.Key.X).ThenBy(k => k.Key.Y))
        {
            foreach (var firstTo in kv.Value.ToList())
            {
                var start = kv.Key;
                if (used.Contains((start, firstTo))) continue;
                var loop = new List<(int X, int Y)>();
                var current = start;
                var next = firstTo;
                while (true)
                {
                    if (!used.Add((current, next))) break;
                    loop.Add(current);
                    var dir = (next.X - current.X, next.Y - current.Y);
                    current = next;
                    if (current == start) break;
                    if (!starts.TryGetValue(current, out var outs)) break;
                    (int X, int Y)? chosen = null;
                    var best = int.MaxValue;
                    foreach (var candidate in outs)
                    {
                        if (used.Contains((current, candidate))) continue;
                        var outDir = (candidate.X - current.X, candidate.Y - current.Y);
                        var priority = TurnPriority(dir, outDir);
                        if (priority >= best) continue;
                        best = priority;
                        chosen = candidate;
                    }
                    if (chosen is null) break;
                    next = chosen.Value;
                }
                if (loop.Count < 4) continue;

                var pts = new List<FloorPlanDocument.PointDto>(loop.Count);
                foreach (var (ix, iy) in loop)
                {
                    pts.Add(new FloorPlanDocument.PointDto(
                        Math.Round(mask.X0 + ix * mask.Cell, 3),
                        Math.Round(mask.Y0 + iy * mask.Cell, 3)));
                }
                pts = CleanCollinear(pts);
                if (pts.Count < 3) continue;
                // 只留外轮廓（逆时针为洞，先跳过；房间分区几乎不会出现洞）
                if (PolygonAreaAbs(pts) < 0.05) continue;
                if (PolygonSignedArea(pts) < 0) continue;

                pts = CleanCollinear(pts);
                if (reference is not null)
                {
                    var snapped = SnapPolygonToReference(pts, reference, 0.09);
                    if (IsValidAreaPolygon(snapped)) pts = snapped;
                    else pts = CleanCollinear(pts);
                }
                if (!IsValidAreaPolygon(pts)) continue;
                result.Add(pts);
            }
        }
        return result;
    }

    private static double PolygonSignedArea(IReadOnlyList<FloorPlanDocument.PointDto> poly)
    {
        double sum = 0;
        for (var i = 0; i < poly.Count; i++)
        {
            var a = poly[i];
            var b = poly[(i + 1) % poly.Count];
            sum += a.X * b.Y - b.X * a.Y;
        }
        return sum / 2;
    }

    /// <summary>去掉连续重复点和同向共线的中间点（矩形只留四个角）。</summary>
    private static List<FloorPlanDocument.PointDto> CleanCollinear(IReadOnlyList<FloorPlanDocument.PointDto> poly)
    {
        var res = new List<FloorPlanDocument.PointDto>();
        foreach (var p in poly)
        {
            if (res.Count > 0 && Math.Abs(res[^1].X - p.X) < 1e-4 && Math.Abs(res[^1].Y - p.Y) < 1e-4) continue;
            res.Add(new FloorPlanDocument.PointDto(p.X, p.Y));
        }
        if (res.Count > 1 && Math.Abs(res[0].X - res[^1].X) < 1e-4 && Math.Abs(res[0].Y - res[^1].Y) < 1e-4)
            res.RemoveAt(res.Count - 1);

        var changed = true;
        while (changed && res.Count >= 3)
        {
            changed = false;
            var n = res.Count;
            for (var i = 0; i < n; i++)
            {
                var prev = res[(i - 1 + n) % n];
                var cur = res[i];
                var next = res[(i + 1) % n];
                var ax = cur.X - prev.X;
                var ay = cur.Y - prev.Y;
                var bx = next.X - cur.X;
                var by = next.Y - cur.Y;
                var cross = ax * by - ay * bx;
                var dot = ax * bx + ay * by;
                if (Math.Abs(cross) < 1e-6 && dot >= 0)
                {
                    res.RemoveAt(i);
                    changed = true;
                    break;
                }
            }
        }
        return res;
    }

    /// <summary>
    /// 把横平竖直轮廓的每条水平边 / 竖边整体吸到参考多边形的墙线坐标上；
    /// 移动的是整条边而不是单个顶点，吸附后仍然保持 90° 直角。
    /// </summary>
    private static List<FloorPlanDocument.PointDto> SnapPolygonToReference(
        List<FloorPlanDocument.PointDto> poly,
        IReadOnlyList<FloorPlanDocument.PointDto> reference,
        double tol)
    {
        var xs = reference.Select(p => p.X).ToArray();
        var ys = reference.Select(p => p.Y).ToArray();
        var pts = poly.Select(p => new FloorPlanDocument.PointDto(p.X, p.Y)).ToList();
        var n = pts.Count;
        for (var i = 0; i < n; i++)
        {
            var j = (i + 1) % n;
            var a = pts[i];
            var b = pts[j];
            if (Math.Abs(a.Y - b.Y) < 0.012)
            {
                var y = a.Y;
                var best = tol;
                foreach (var ry in ys)
                {
                    var d = Math.Abs(ry - y);
                    if (d >= best) continue;
                    best = d;
                    y = ry;
                }
                if (best < tol - 1e-9)
                {
                    pts[i].Y = Math.Round(y, 3);
                    pts[j].Y = Math.Round(y, 3);
                }
            }
            else if (Math.Abs(a.X - b.X) < 0.012)
            {
                var x = a.X;
                var best = tol;
                foreach (var rx in xs)
                {
                    var d = Math.Abs(rx - x);
                    if (d >= best) continue;
                    best = d;
                    x = rx;
                }
                if (best < tol - 1e-9)
                {
                    pts[i].X = Math.Round(x, 3);
                    pts[j].X = Math.Round(x, 3);
                }
            }
        }
        return CleanCollinear(pts);
    }

    private static double PolygonAreaAbs(IReadOnlyList<FloorPlanDocument.PointDto> polygon)
    {
        double sum = 0;
        for (var i = 0; i < polygon.Count; i++)
        {
            var a = polygon[i];
            var b = polygon[(i + 1) % polygon.Count];
            sum += a.X * b.Y - b.X * a.Y;
        }
        return Math.Abs(sum) / 2;
    }

    /// <summary>按墙体 + 相邻房间粗略分出一块初始区域。</summary>
    private (double X, double Y, double W, double H) ComputeAutoRoomArea(string name, Point drop)
    {
        var (ex0, ey0, ex1, ey1) = PlanExtents(drop);
        var wallX0 = NearestWallX(drop.X, drop.Y, false, ex0);
        var wallX1 = NearestWallX(drop.X, drop.Y, true, ex1);
        var wallY0 = NearestWallY(drop.X, drop.Y, false, ey0);
        var wallY1 = NearestWallY(drop.X, drop.Y, true, ey1);
        if (wallX0 >= wallX1) { wallX0 = ex0; wallX1 = ex1; }
        if (wallY0 >= wallY1) { wallY0 = ey0; wallY1 = ey1; }

        var x0 = wallX0;
        var x1 = wallX1;
        var y0 = wallY0;
        var y1 = wallY1;
        var nameKey = name.Trim();

        // 开放连通空间：落点所在大框内，收集其他房间的参考点，按两两中点先分出大致范围。
        var refs = new List<Point>();
        void AddRef(double x, double y)
        {
            if (x < wallX0 - 0.3 || x > wallX1 + 0.3 || y < wallY0 - 0.3 || y > wallY1 + 0.3) return;
            refs.Add(new Point(x, y));
        }

        foreach (var label in _doc.RoomLabels)
        {
            var text = (label.Text ?? "").Trim();
            if (text.Length == 0 || string.Equals(text, nameKey, StringComparison.Ordinal)) continue;
            AddRef(label.X, label.Y);
        }
        foreach (var room in _doc.Rooms)
        {
            var roomName = (room.Name ?? "").Trim();
            if (roomName.Length == 0 || string.Equals(roomName, nameKey, StringComparison.Ordinal) || room.Polygon.Count < 2) continue;
            var rx0 = room.Polygon.Min(p => p.X);
            var rx1 = room.Polygon.Max(p => p.X);
            var ry0 = room.Polygon.Min(p => p.Y);
            var ry1 = room.Polygon.Max(p => p.Y);
            AddRef((rx0 + rx1) / 2, (ry0 + ry1) / 2);
        }
        foreach (var area in _doc.RoomAreas)
        {
            if (string.Equals((area.Name ?? "").Trim(), nameKey, StringComparison.Ordinal)) continue;
            AddRef(area.X + area.W / 2, area.Y + area.H / 2);
        }

        foreach (var q in refs)
        {
            if (q.X < drop.X - 0.05) x0 = Math.Max(x0, (q.X + drop.X) / 2);
            if (q.X > drop.X + 0.05) x1 = Math.Min(x1, (q.X + drop.X) / 2);
            if (q.Y < drop.Y - 0.05) y0 = Math.Max(y0, (q.Y + drop.Y) / 2);
            if (q.Y > drop.Y + 0.05) y1 = Math.Min(y1, (q.Y + drop.Y) / 2);
        }

        // 不和已经划好的其他房间区域重叠：压到边就收边
        foreach (var area in _doc.RoomAreas)
        {
            if (string.Equals((area.Name ?? "").Trim(), nameKey, StringComparison.Ordinal)) continue;
            var ax1 = area.X + area.W;
            var ay1 = area.Y + area.H;
            if (ay1 > y0 + 0.02 && area.Y < y1 - 0.02)
            {
                if (ax1 <= drop.X + 0.05) x0 = Math.Max(x0, ax1);
                else if (area.X >= drop.X - 0.05) x1 = Math.Min(x1, area.X);
            }
            if (ax1 > x0 + 0.02 && area.X < x1 - 0.02)
            {
                if (ay1 <= drop.Y + 0.05) y0 = Math.Max(y0, ay1);
                else if (area.Y >= drop.Y - 0.05) y1 = Math.Min(y1, area.Y);
            }
        }

        x0 = Math.Clamp(x0, wallX0, wallX1);
        x1 = Math.Clamp(x1, wallX0, wallX1);
        y0 = Math.Clamp(y0, wallY0, wallY1);
        y1 = Math.Clamp(y1, wallY0, wallY1);

        // 别缩成一小条：给一个能继续拖动的起始大小
        const double minSide = 0.7;
        if (x1 - x0 < minSide)
        {
            x0 = Math.Clamp(drop.X - minSide / 2, wallX0, wallX1);
            x1 = Math.Min(wallX1, x0 + minSide);
            x0 = Math.Max(wallX0, x1 - minSide);
        }
        if (y1 - y0 < minSide)
        {
            y0 = Math.Clamp(drop.Y - minSide / 2, wallY0, wallY1);
            y1 = Math.Min(wallY1, y0 + minSide);
            y0 = Math.Max(wallY0, y1 - minSide);
        }
        if (x1 - x0 < 0.2) { x0 = drop.X - 0.4; x1 = drop.X + 0.4; }
        if (y1 - y0 < 0.2) { y0 = drop.Y - 0.4; y1 = drop.Y + 0.4; }

        return (Math.Round(x0, 2), Math.Round(y0, 2), Math.Round(x1 - x0, 2), Math.Round(y1 - y0, 2));
    }

    /// <summary>拖某一条竖边时，找最近的墙线 / 区域边作为吸附目标（返回需要偏移的距离）。</summary>
    private double? SnapDeltaX(double edgeX, double y0, double y1, double tol, int ignoreArea)
    {
        double? best = null;
        void Consider(double line)
        {
            var d = line - edgeX;
            if (Math.Abs(d) > tol) return;
            if (best is null || Math.Abs(d) < Math.Abs(best.Value)) best = d;
        }

        foreach (var w in _doc.Walls)
        {
            if (w.AlongX) continue;
            var lo = Math.Min(w.From, w.To);
            var hi = Math.Max(w.From, w.To);
            if (hi < y0 - 0.05 || lo > y1 + 0.05) continue;
            Consider(w.At);
        }
        for (var i = 0; i < _doc.RoomAreas.Count; i++)
        {
            if (i == ignoreArea) continue;
            var a = _doc.RoomAreas[i];
            if (a.Y + a.H < y0 - 0.6 || a.Y > y1 + 0.6) continue;
            Consider(a.X);
            Consider(a.X + a.W);
        }
        return best;
    }

    /// <summary>拖某一条横边时，找最近的墙线 / 区域边作为吸附目标。</summary>
    private double? SnapDeltaY(double edgeY, double x0, double x1, double tol, int ignoreArea)
    {
        double? best = null;
        void Consider(double line)
        {
            var d = line - edgeY;
            if (Math.Abs(d) > tol) return;
            if (best is null || Math.Abs(d) < Math.Abs(best.Value)) best = d;
        }

        foreach (var w in _doc.Walls)
        {
            if (!w.AlongX) continue;
            var lo = Math.Min(w.From, w.To);
            var hi = Math.Max(w.From, w.To);
            if (hi < x0 - 0.05 || lo > x1 + 0.05) continue;
            Consider(w.At);
        }
        for (var i = 0; i < _doc.RoomAreas.Count; i++)
        {
            if (i == ignoreArea) continue;
            var a = _doc.RoomAreas[i];
            if (a.X + a.W < x0 - 0.6 || a.X > x1 + 0.6) continue;
            Consider(a.Y);
            Consider(a.Y + a.H);
        }
        return best;
    }

    private static double PointToSegmentDistance(Point p, FloorPlanDocument.PointDto a, FloorPlanDocument.PointDto b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var len2 = dx * dx + dy * dy;
        if (len2 < 1e-9) return Math.Sqrt((p.X - a.X) * (p.X - a.X) + (p.Y - a.Y) * (p.Y - a.Y));
        var t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2, 0, 1);
        var qx = a.X + dx * t;
        var qy = a.Y + dy * t;
        return Math.Sqrt((p.X - qx) * (p.X - qx) + (p.Y - qy) * (p.Y - qy));
    }

    /// <summary>选中区域上，指针压在哪个角点 / 哪条边上（kind：0 无，1 边，2 角；handleIndex 是点或边序号）。</summary>
    private bool HitRoomAreaHandle(Point m, int idx, out int kind, out int handleIndex)
    {
        kind = 0;
        handleIndex = 0;
        if (idx < 0 || idx >= _doc.RoomAreas.Count) return false;
        var pts = AreaPolygon(_doc.RoomAreas[idx]);
        var n = pts.Count;
        if (n < 3) return false;

        var vertexTol = Math.Clamp(10 / _scale, 0.09, 0.26);
        var bestVertex = -1;
        var bestDist = vertexTol;
        for (var i = 0; i < n; i++)
        {
            var d = Math.Sqrt((m.X - pts[i].X) * (m.X - pts[i].X) + (m.Y - pts[i].Y) * (m.Y - pts[i].Y));
            if (d > bestDist) continue;
            bestDist = d;
            bestVertex = i;
        }
        if (bestVertex >= 0)
        {
            kind = 2;
            handleIndex = bestVertex;
            return true;
        }

        var edgeTol = Math.Clamp(8 / _scale, 0.07, 0.22);
        var bestEdge = -1;
        var bestEdgeDist = edgeTol;
        for (var i = 0; i < n; i++)
        {
            var d = PointToSegmentDistance(m, pts[i], pts[(i + 1) % n]);
            if (d > bestEdgeDist) continue;
            bestEdgeDist = d;
            bestEdge = i;
        }
        if (bestEdge >= 0)
        {
            kind = 1;
            handleIndex = bestEdge;
            return true;
        }
        return false;
    }

    private void BeginRoomAreaDrag(int idx, Point m, int kind, int handleIndex)
    {
        if (idx < 0 || idx >= _doc.RoomAreas.Count) return;
        _selection = ("area", idx);
        _selOpeningWall = null;
        _selOpening = null;
        _moving = null;
        _areaDragIndex = idx;
        _areaHandleKind = kind;
        _areaHandleIndex = handleIndex;
        var a = _doc.RoomAreas[idx];
        _areaOrigPoints = ClonePoints(AreaPolygon(a));
        _areaDragStart = m;
        _areaDragPushed = false;
        _drag = kind == 0 ? DragMode.MoveRoomArea : DragMode.ResizeRoomArea;
        _roomAreaName = (a.Name ?? "").Trim();
        HighlightRoomRow(_roomAreaName);
        BuildProps();
        RenderCanvas();
        UpdateStatus(kind == 0
            ? "拖动这块区域，靠近墙会自动吸附"
            : kind == 2
                ? "拖动角点调整区域，靠近墙会自动吸附"
                : "拖动边调整区域，靠近墙会自动吸附");
    }

    private static bool SegmentsIntersect(Point a, Point b, Point c, Point d)
    {
        static double Cross(Point p, Point q, Point r) =>
            (q.X - p.X) * (r.Y - p.Y) - (q.Y - p.Y) * (r.X - p.X);
        static bool OnSegment(Point p, Point q, Point r) =>
            r.X >= Math.Min(p.X, q.X) - 1e-9 && r.X <= Math.Max(p.X, q.X) + 1e-9 &&
            r.Y >= Math.Min(p.Y, q.Y) - 1e-9 && r.Y <= Math.Max(p.Y, q.Y) + 1e-9;
        var d1 = Cross(a, b, c);
        var d2 = Cross(a, b, d);
        var d3 = Cross(c, d, a);
        var d4 = Cross(c, d, b);
        if (((d1 > 1e-9 && d2 < -1e-9) || (d1 < -1e-9 && d2 > 1e-9))
            && ((d3 > 1e-9 && d4 < -1e-9) || (d3 < -1e-9 && d4 > 1e-9))) return true;
        if (Math.Abs(d1) < 1e-9 && OnSegment(a, b, c)) return true;
        if (Math.Abs(d2) < 1e-9 && OnSegment(a, b, d)) return true;
        if (Math.Abs(d3) < 1e-9 && OnSegment(c, d, a)) return true;
        if (Math.Abs(d4) < 1e-9 && OnSegment(c, d, b)) return true;
        return false;
    }

    /// <summary>区域多边形是否横平竖直：每条边只能是水平或竖直，不允许斜边。</summary>
    private static bool IsOrthogonalPolygon(IReadOnlyList<FloorPlanDocument.PointDto> pts)
    {
        var n = pts.Count;
        if (n < 3) return false;
        for (var i = 0; i < n; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % n];
            if (Math.Abs(a.X - b.X) > 0.012 && Math.Abs(a.Y - b.Y) > 0.012) return false;
        }
        return true;
    }

    /// <summary>区域多边形是否仍然合法：面积够大、横平竖直、边不交叉、不塌成一条线。</summary>
    private static bool IsValidAreaPolygon(IReadOnlyList<FloorPlanDocument.PointDto> pts)
    {
        var n = pts.Count;
        if (n < 3 || PolygonAreaAbs(pts) < 0.05) return false;
        if (!IsOrthogonalPolygon(pts)) return false;
        for (var i = 0; i < n; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % n];
            if (Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y) < 0.02) return false;
        }
        for (var i = 0; i < n; i++)
        {
            var a = new Point(pts[i].X, pts[i].Y);
            var b = new Point(pts[(i + 1) % n].X, pts[(i + 1) % n].Y);
            for (var j = i + 2; j < n; j++)
            {
                if (i == 0 && j == n - 1) continue;
                var c = new Point(pts[j].X, pts[j].Y);
                var d = new Point(pts[(j + 1) % n].X, pts[(j + 1) % n].Y);
                if (SegmentsIntersect(a, b, c, d)) return false;
            }
        }
        return true;
    }

    /// <summary>拖动横平竖直区域的边 / 角后算出新的区域多边形；拖坏了（自交、面积太小）就返回 null 不更新。</summary>
    private List<FloorPlanDocument.PointDto>? ComputeResizedAreaPolygon(Point m, double tol)
    {
        var orig = _areaOrigPoints;
        var n = orig.Count;
        if (n < 3) return null;
        var pts = ClonePoints(orig);
        var dx = m.X - _areaDragStart.X;
        var dy = m.Y - _areaDragStart.Y;

        if (_areaHandleKind == 2)
        {
            var cur = ((_areaHandleIndex % n) + n) % n;
            var prev = (cur - 1 + n) % n;
            var next = (cur + 1) % n;
            var curP = orig[cur];
            var prevP = orig[prev];
            var nextP = orig[next];
            var prevH = Math.Abs(prevP.Y - curP.Y) < 0.02;
            var prevV = Math.Abs(prevP.X - curP.X) < 0.02;
            var nextH = Math.Abs(nextP.Y - curP.Y) < 0.02;
            var nextV = Math.Abs(nextP.X - curP.X) < 0.02;

            var nx = curP.X + dx;
            var ny = curP.Y + dy;
            var yLo = Math.Min(Math.Min(prevP.Y, nextP.Y), ny) - 0.01;
            var yHi = Math.Max(Math.Max(prevP.Y, nextP.Y), ny) + 0.01;
            if ((prevV || nextV) && SnapDeltaX(nx, yLo, yHi, tol, _areaDragIndex) is double sdx) nx += sdx;
            var xLo = Math.Min(Math.Min(prevP.X, nextP.X), nx) - 0.01;
            var xHi = Math.Max(Math.Max(prevP.X, nextP.X), nx) + 0.01;
            if ((prevH || nextH) && SnapDeltaY(ny, xLo, xHi, tol, _areaDragIndex) is double sdy) ny += sdy;

            pts[cur].X = Math.Round(nx, 3);
            pts[cur].Y = Math.Round(ny, 3);
            if (prevV) pts[prev].X = Math.Round(nx, 3);
            else if (prevH) pts[prev].Y = Math.Round(ny, 3);
            if (nextV) pts[next].X = Math.Round(nx, 3);
            else if (nextH) pts[next].Y = Math.Round(ny, 3);
        }
        else if (_areaHandleKind == 1)
        {
            var e = ((_areaHandleIndex % n) + n) % n;
            var i1 = (e + 1) % n;
            var a = orig[e];
            var b = orig[i1];
            if (Math.Abs(a.Y - b.Y) < 0.02)
            {
                var y = a.Y + dy;
                if (SnapDeltaY(y, Math.Min(a.X, b.X), Math.Max(a.X, b.X), tol, _areaDragIndex) is double sd) y += sd;
                pts[e].Y = Math.Round(y, 3);
                pts[i1].Y = Math.Round(y, 3);
            }
            else if (Math.Abs(a.X - b.X) < 0.02)
            {
                var x = a.X + dx;
                if (SnapDeltaX(x, Math.Min(a.Y, b.Y), Math.Max(a.Y, b.Y), tol, _areaDragIndex) is double sd) x += sd;
                pts[e].X = Math.Round(x, 3);
                pts[i1].X = Math.Round(x, 3);
            }
            else
            {
                // 区域只允许横平竖直，斜边不再参与拖拽
                return null;
            }
        }

        pts = CleanCollinear(pts);
        return IsValidAreaPolygon(pts) ? pts : null;
    }

    /// <summary>同房间的区域挨在一起（重叠或贴边）就自动并成一个整体轮廓多边形。</summary>
    private int MergeSameRoomAreas(int focus, out bool mergedAny)
    {
        mergedAny = false;
        var names = _doc.RoomAreas
            .Select(a => (a.Name ?? "").Trim())
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        foreach (var name in names)
        {
            var indices = new List<int>();
            for (var i = 0; i < _doc.RoomAreas.Count; i++)
            {
                if (string.Equals((_doc.RoomAreas[i].Name ?? "").Trim(), name, StringComparison.Ordinal))
                    indices.Add(i);
            }
            if (indices.Count < 2) continue;
            var polys = new List<List<FloorPlanDocument.PointDto>>();
            foreach (var i in indices)
            {
                var p = AreaPolygon(_doc.RoomAreas[i]);
                if (p.Count >= 3) polys.Add(ClonePoints(p));
            }
            if (polys.Count < 2) continue;
            var union = UnionPolygons(polys);
            if (union.Count == 0 || union.Count >= indices.Count) continue;

            var sorted = indices.OrderBy(x => x).ToList();
            var keepIndex = sorted[0];
            var keepId = _doc.RoomAreas[keepIndex].Id;
            int MapIndex(int value)
            {
                if (sorted.Contains(value)) return keepIndex;
                var shift = sorted.Count(r => r < value);
                return value - shift;
            }

            var newFocus = MapIndex(focus);
            (string Type, int Index)? newSel = null;
            if (_selection is { } sel)
            {
                newSel = sel.Type == "area" ? (sel.Type, MapIndex(sel.Index)) : sel;
            }

            for (var k = sorted.Count - 1; k >= 0; k--) _doc.RoomAreas.RemoveAt(sorted[k]);
            for (var k = 0; k < union.Count; k++)
            {
                var dto = new FloorPlanDocument.RoomAreaDto
                {
                    Id = k == 0 ? keepId : $"rarea_{DateTime.Now:HHmmssfff}_{_doc.RoomAreas.Count + 1 + k}",
                    Name = name,
                    Points = union[k]
                };
                dto.Normalize();
                _doc.RoomAreas.Insert(keepIndex + k, dto);
            }

            focus = Math.Clamp(newFocus, 0, Math.Max(0, _doc.RoomAreas.Count - 1));
            if (newSel is { } ns) _selection = (ns.Type, ns.Index);
            mergedAny = true;
        }
        return focus;
    }

    /// <summary>
    /// 同房间多块多边形的并集：按所有顶点坐标压网格，格心落在任一块里就算被占，
    /// 再沿占用格子边界走圈，得到整体轮廓（L 型 / 并排 / 重叠都合成一个多边形）。
    /// </summary>
    private static List<List<FloorPlanDocument.PointDto>> UnionPolygons(List<List<FloorPlanDocument.PointDto>> polys)
    {
        var xs = polys.SelectMany(p => p.Select(q => Math.Round(q.X, 3))).Distinct().OrderBy(x => x).ToList();
        var ys = polys.SelectMany(p => p.Select(q => Math.Round(q.Y, 3))).Distinct().OrderBy(y => y).ToList();
        if (xs.Count < 2 || ys.Count < 2) return new List<List<FloorPlanDocument.PointDto>>();
        var nx = xs.Count - 1;
        var ny = ys.Count - 1;
        var bits = new bool[nx, ny];
        for (var i = 0; i < nx; i++)
        for (var j = 0; j < ny; j++)
        {
            var pt = new Point((xs[i] + xs[i + 1]) / 2, (ys[j] + ys[j + 1]) / 2);
            foreach (var poly in polys)
            {
                if (!PointInPolygon(pt, poly)) continue;
                bits[i, j] = true;
                break;
            }
        }

        var loops = TraceFilledLoops(bits, nx, ny);
        var result = new List<List<FloorPlanDocument.PointDto>>();
        foreach (var loop in loops)
        {
            var pts = loop.Select(p => new FloorPlanDocument.PointDto(xs[p.X], ys[p.Y])).ToList();
            pts = CleanCollinear(pts);
            if (pts.Count < 3 || PolygonSignedArea(pts) <= 0) continue;
            result.Add(pts);
        }
        return result;
    }

    /// <summary>沿布尔栅格（填充块在右侧）走出一圈圈边界顶点，格子索引坐标。</summary>
    private static List<List<(int X, int Y)>> TraceFilledLoops(bool[,] bits, int nx, int ny)
    {
        var loops = new List<List<(int X, int Y)>>();
        var starts = new Dictionary<(int X, int Y), List<(int X, int Y)>>();
        void Edge((int X, int Y) from, (int X, int Y) to)
        {
            if (!starts.TryGetValue(from, out var list))
            {
                list = new List<(int X, int Y)>();
                starts[from] = list;
            }
            list.Add(to);
        }

        for (var i = 0; i < nx; i++)
        for (var j = 0; j < ny; j++)
        {
            if (!bits[i, j]) continue;
            if (j == 0 || !bits[i, j - 1]) Edge((i, j), (i + 1, j));
            if (i == nx - 1 || !bits[i + 1, j]) Edge((i + 1, j), (i + 1, j + 1));
            if (j == ny - 1 || !bits[i, j + 1]) Edge((i + 1, j + 1), (i, j + 1));
            if (i == 0 || !bits[i - 1, j]) Edge((i, j + 1), (i, j));
        }

        static int TurnPriority((int Dx, int Dy) inDir, (int Dx, int Dy) outDir)
        {
            if (outDir == (-inDir.Dy, inDir.Dx)) return 0;
            if (outDir == inDir) return 1;
            if (outDir == (inDir.Dy, -inDir.Dx)) return 2;
            return 3;
        }

        var used = new HashSet<((int X, int Y) From, (int X, int Y) To)>();
        foreach (var kv in starts.OrderBy(k => k.Key.X).ThenBy(k => k.Key.Y))
        {
            foreach (var firstTo in kv.Value.ToList())
            {
                var start = kv.Key;
                if (used.Contains((start, firstTo))) continue;
                var loop = new List<(int X, int Y)>();
                var current = start;
                var next = firstTo;
                while (true)
                {
                    if (!used.Add((current, next))) break;
                    loop.Add(current);
                    var dir = (next.X - current.X, next.Y - current.Y);
                    current = next;
                    if (current == start) break;
                    if (!starts.TryGetValue(current, out var outs)) break;
                    (int X, int Y)? chosen = null;
                    var best = int.MaxValue;
                    foreach (var candidate in outs)
                    {
                        if (used.Contains((current, candidate))) continue;
                        var priority = TurnPriority(dir, (candidate.X - current.X, candidate.Y - current.Y));
                        if (priority >= best) continue;
                        best = priority;
                        chosen = candidate;
                    }
                    if (chosen is null) break;
                    next = chosen.Value;
                }
                if (loop.Count >= 4) loops.Add(loop);
            }
        }
        return loops;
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
        // 影音 / 环境 / 通用设备：按真实安装高度摆，3D 里不会吊在半空或者埋进地板
        DeviceIconKind.Projector => 2.55,
        DeviceIconKind.Screen => 2.2,
        DeviceIconKind.Tv => 1.15,
        DeviceIconKind.Computer => 0.78,
        DeviceIconKind.AirPurifier => 0.05,
        DeviceIconKind.Socket => 0.35,
        DeviceIconKind.Appliance => 0.4,
        // 热水器挂墙、晾衣架吊阳台顶、洗衣机和门锁按落地 / 门高摆
        DeviceIconKind.WaterHeater => 1.75,
        DeviceIconKind.Airer => 2.25,
        DeviceIconKind.Washer => 0.45,
        DeviceIconKind.Lock => 1.25,
        _ => 2.4
    };

    private Border CreateTile(SKBitmap bitmap, string label, bool selected, Action onClick,
        string? tip = null, bool vertical = false, bool showTip = true,
        Action<Point>? onDrop = null)
    {
        var image = new Image
        {
            Source = ToAvaloniaBitmap(bitmap),
            Width = vertical ? 26 : 28,
            Height = vertical ? 26 : 28,
            Stretch = Stretch.Uniform,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
        };
        var text = new TextBlock
        {
            Text = label,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
        };

        var stack = new StackPanel
        {
            Orientation = vertical ? Avalonia.Layout.Orientation.Vertical : Avalonia.Layout.Orientation.Horizontal,
            Spacing = vertical ? 3 : 0,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
        };
        stack.Children.Add(image);
        stack.Children.Add(text);

        // 注意：Classes.Add("Tile v") 会被当成一个带空格的类名，样式完全匹配不上（选中/悬停都失效），
        // 必须逐个添加，一个类一个字符串。
        var tile = new Border { Child = stack };
        tile.Classes.Add("Tile");
        if (vertical) tile.Classes.Add("v");
        if (selected) tile.Classes.Add("on");
        if (onDrop is not null)
        {
            // 点一下 = 选中这一件；按住不动 0.3 秒再拖 = 直接把这一件拖到图上松手放下。
            tile.PointerPressed += (_, e) => BeginTileDrag(tile, label, onDrop, e);
            tile.PointerMoved += UpdateTileDrag;
            tile.PointerReleased += (_, e) => EndTileDrag(tile, onClick, e);
            tile.PointerCaptureLost += (_, _) => CleanupTileDrag();
            if (showTip) ToolTip.SetTip(tile, $"{tip ?? label} · 点一下选中，按住拖到图上直接放");
            return tile;
        }
        tile.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            onClick();
        };
        if (showTip) ToolTip.SetTip(tile, tip ?? label);
        return tile;
    }

    // ---------- 家具库 / 设备库：长按拖到图上直接放置 ----------

    private Border? _tileDragSource;
    private Border? _tileDragGhost;
    private string? _tileDragLabel;
    private Point _tileDragStart;
    private bool _tileDragArmed;    // 长按够了，或者已经明显拖动起来
    private bool _tileDragMoving;
    private Action<Point>? _tileDrop;
    private DispatcherTimer? _tileHoldTimer;

    private void BeginTileDrag(Border tile, string label, Action<Point> onDrop, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(tile).Properties.IsLeftButtonPressed) return;
        CleanupTileDrag();

        _tileDragSource = tile;
        _tileDragLabel = label;
        _tileDrop = onDrop;
        _tileDragStart = e.GetPosition(DragLayer);
        _tileDragArmed = false;
        _tileDragMoving = false;
        e.Pointer.Capture(tile);
        e.Handled = true;

        // 长按判定：按住 0.3 秒不松手就进入可拖状态，之后一动就跟着指针走
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_tileDragSource is null) return;
            _tileDragArmed = true;
            if (_tileDragGhost is null) CreateTileGhost(tile);
        };
        _tileHoldTimer = timer;
        timer.Start();
    }

    private void CreateTileGhost(Border source)
    {
        var chip = new Border
        {
            Height = 30,
            CornerRadius = new CornerRadius(15),
            Padding = new Thickness(10, 0, 12, 0),
            Background = BrushOf("CardSolidBrush", "#F21A2230"),
            BorderBrush = BrushOf("AccentBrush", "#7C5CFC"),
            BorderThickness = new Thickness(1),
            BoxShadow = BoxShadows.Parse("0 10 24 0 #4A02040A"),
            Opacity = 0.92,
            IsHitTestVisible = false,
            Child = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VA.Center,
                Children =
                {
                    new TextBlock
                    {
                        Text = _tileDragLabel,
                        FontSize = 12,
                        Foreground = BrushOf("TextBrush", "#EEF1F6"),
                        VerticalAlignment = VA.Center
                    }
                }
            }
        };
        _tileDragGhost = chip;
        DragLayer.Children.Add(chip);
        Canvas.SetLeft(chip, _tileDragStart.X + 14);
        Canvas.SetTop(chip, _tileDragStart.Y - 15);
    }

    private void UpdateTileDrag(object? sender, PointerEventArgs e)
    {
        if (_tileDragSource is null) return;
        var p = e.GetPosition(DragLayer);
        if (!_tileDragArmed)
        {
            // 还没长按够，但已经明显拖开：直接算拖拽（鼠标用户不必真的等半秒）
            if (Math.Abs(p.X - _tileDragStart.X) < 9 && Math.Abs(p.Y - _tileDragStart.Y) < 9) return;
            _tileDragArmed = true;
            _tileHoldTimer?.Stop();
        }
        if (_tileDragGhost is null && _tileDragSource is { } src) CreateTileGhost(src);
        _tileDragMoving = true;
        if (_tileDragGhost is { } ghost)
        {
            Canvas.SetLeft(ghost, p.X + 14);
            Canvas.SetTop(ghost, p.Y - 15);
        }
    }

    private void EndTileDrag(Border tile, Action onClick, PointerReleasedEventArgs e)
    {
        var label = _tileDragLabel;
        var drop = _tileDrop;
        var wasMoving = _tileDragMoving;
        var armed = _tileDragArmed;
        CleanupTileDrag();
        if (label is null) return;

        if (!wasMoving)
        {
            // 抬起前没真的拖出去：就当成点选
            onClick();
            if (armed) UpdateStatus($"按住「{label}」拖到右边的平面图上，松手就放在那里");
            return;
        }

        var p = e.GetPosition(CanvasHost);
        var bounds = CanvasHost.Bounds;
        if (p.X < 0 || p.Y < 0 || p.X > bounds.Width || p.Y > bounds.Height)
        {
            UpdateStatus($"把「{label}」拖到右边的平面图上再松手");
            return;
        }
        drop?.Invoke(PixelToMeters(p));
    }

    private void CleanupTileDrag()
    {
        _tileHoldTimer?.Stop();
        _tileHoldTimer = null;
        if (_tileDragGhost is { } ghost)
        {
            DragLayer.Children.Remove(ghost);
            _tileDragGhost = null;
        }
        _tileDragSource = null;
        _tileDragLabel = null;
        _tileDrop = null;
        _tileDragArmed = false;
        _tileDragMoving = false;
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

    private void OnToolWall(object? s, PointerPressedEventArgs e)
    {
        SelectTool("wall");
        ClosePalettes();
    }

    private void OnToolFurniture(object? s, PointerPressedEventArgs e)
    {
        SelectTool("furniture");
        EnsureLayerVisible("furniture");   // 要放家具时先把家具层打开，免得放下去看不见
        TogglePalette(FurniturePalette);
    }

    private void OnToolDevice(object? s, PointerPressedEventArgs e)
    {
        // 只是翻看控制器列表：不立刻切进放置模式，选好具体控制器、鼠标移到画布上再出现放置预览
        EnsureLayerVisible("device");
        ShowPalette(DevicePalette);
    }

    // ---------- 工具栏「隐藏」下拉菜单：勾选即把对应一类从画布上藏起来 ----------
    private bool _syncingLayerChecks;
    private long _hidePopupClosedTick;

    private void OnToggleHideMenu(object? s, PointerPressedEventArgs e)
    {
        e.Handled = true;
        if (HidePopup.IsOpen)
        {
            HidePopup.IsOpen = false;
            return;
        }
        // 弹层开着时点按钮本身，会先被这次点击按「点外面」收掉；这半秒内别再把它弹回来
        if (Environment.TickCount64 - _hidePopupClosedTick < 260) return;
        HidePopup.IsOpen = true;
        SetToolOn(HideBtn, true);
    }

    private void OnHidePopupClosed(object? s, EventArgs e)
    {
        _hidePopupClosedTick = Environment.TickCount64;
        SetToolOn(HideBtn, HasAnyHiddenLayer);
    }

    private void OnHideFurnitureToggled(object? s, RoutedEventArgs e)
        => ApplyHideCheck("furniture", HideFurnitureCheck.IsChecked == true);

    private void OnHideLabelToggled(object? s, RoutedEventArgs e)
        => ApplyHideCheck("label", HideLabelCheck.IsChecked == true);

    private void OnHideDeviceToggled(object? s, RoutedEventArgs e)
        => ApplyHideCheck("device", HideDeviceCheck.IsChecked == true);

    private void OnHideGridToggled(object? s, RoutedEventArgs e)
        => ApplyHideCheck("grid", HideGridCheck.IsChecked == true);

    private void ApplyHideCheck(string layer, bool hidden)
    {
        if (_syncingLayerChecks) return;
        SetLayerVisible(layer, !hidden);
    }

    private bool HasAnyHiddenLayer => !_showGrid || !_showFurnitureLayer || !_showLabelLayer || !_showDeviceLayer;

    /// <summary>
    /// 点开 / 关掉某一层的显示。只改这一屏画不画，不碰户型数据；
    /// 关掉时顺手摘掉落在这一层的选中项，免得留一个看不见的选中框。
    /// </summary>
    private void SetLayerVisible(string layer, bool visible, bool persist = true)
    {
        // 这里必须显式记「真的变了没有」：以前直接把赋值表达式当结果用，
        // 隐藏时赋值返回 false，函数提前 return，画布和开关都要等下一次点别的按钮才补上。
        var changed = false;
        switch (layer)
        {
            case "furniture" when _showFurnitureLayer != visible:
                _showFurnitureLayer = visible;
                changed = true;
                break;
            case "device" when _showDeviceLayer != visible:
                _showDeviceLayer = visible;
                changed = true;
                break;
            case "label" when _showLabelLayer != visible:
                _showLabelLayer = visible;
                changed = true;
                break;
            case "grid" when _showGrid != visible:
                _showGrid = visible;
                changed = true;
                break;
        }
        if (!changed) return;

        if (!visible && _selected.RemoveAll(s => string.Equals(s.Type, layer, StringComparison.Ordinal)) > 0)
        {
            _selPrimary = _selected.Count == 1 ? _selected[0] : null;
            _selOpeningWall = null;
            _selOpening = null;
            _moving = null;
            BuildProps();
        }

        SyncLayerChips();
        if (persist)
        {
            if (layer == "grid")
                AppSettingsStore.SetFloorPlanEditorGrid(_showGrid);
            else
                AppSettingsStore.SetFloorPlanEditorLayers(_showFurnitureLayer, _showDeviceLayer, _showLabelLayer);
        }
        RenderCanvas();
    }

    /// <summary>三颗勾选项一律跟字段对齐：初始化、点勾选、自动打开都走这里。
    /// 勾上 = 这一类从画布上藏起来。</summary>
    private void SyncLayerChips()
    {
        _syncingLayerChecks = true;
        HideGridCheck.IsChecked = !_showGrid;
        HideFurnitureCheck.IsChecked = !_showFurnitureLayer;
        HideLabelCheck.IsChecked = !_showLabelLayer;
        HideDeviceCheck.IsChecked = !_showDeviceLayer;
        _syncingLayerChecks = false;
        // 弹层开着、或者有东西被藏起来时，按钮描边转主色，提醒「画布现在不全」
        SetToolOn(HideBtn, HidePopup.IsOpen || HasAnyHiddenLayer);
    }

    /// <summary>马上要用到这一层（放置 / 从列表选中 / 拖房间名）时，先把开关打亮。</summary>
    private void EnsureLayerVisible(string layer)
    {
        switch (layer)
        {
            case "furniture" when !_showFurnitureLayer: SetLayerVisible("furniture", true); break;
            case "device" when !_showDeviceLayer: SetLayerVisible("device", true); break;
            case "label" when !_showLabelLayer: SetLayerVisible("label", true); break;
        }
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
        DocTitleText.Text = _doc.Name;
        if (_statusFlashing) return;       // 临时消息展示中，等定时回到引导提示

        // 画墙模式下顶部已经有警示胶囊讲同一件事，这里留空，避免两处提示重复
        var text = _tool switch
        {
            "wall" => "",
            "door" => "把大门 / 室内门 / 窗户点到墙上，门会自动在墙上开洞并显示开启弧。",
            "furniture" => "从顶部「家具」步骤选一件放到画布；R 键翻转正面 / 反面（不改宽深），放完可连续点击，右键 / 选择结束。",
            "device" => "从顶部「控制器」步骤选控制器放到平面；可连续点击添加多个，右键 / 选择结束。",
            "select" => "点中物件可拖动：按住墙身整面平移、拖两端圆点拉长 / 缩短，拖到别的墙上会自动吸附合并；家具拖四角改宽深，Delete 删除。",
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
            return "第一步先导入户型底图，第二步用尺寸比例校准定好比例，再照着描墙；也可以点顶部「AI 生成」用一张户型图直接出骨架，或直接画。";
        if (_doc.Walls.Count == 0)
            return "单击落点连续画墙：点起点→点转角自动连线，靠近端点 / 交叉点吸附封口，右键 / Esc 结束。";
        if (!hasDoor)
            return "把大门 / 室内门点到墙上，门会自动在墙上开洞并显示开启弧。";
        if (_doc.Furniture.Count == 0)
            return "从顶部「家具」步骤选一件放到画布；选中后拖四角可改宽深。";
        if (_doc.Devices.Count == 0)
            return "从顶部「控制器」步骤点控制器放到平面，可连续点击放多个；右侧可选择所属房间和绑定设备。";
        return "改动会自动保存并同步到 3D；点左上角返回就能看效果。";
    }

    // ---------- 底图校准 / 拖动 ----------
    private void OnStartCalib(object? s, PointerPressedEventArgs e)
    {
        if (_baseBitmap is null)
        {
            UpdateStatus("请先在第一步导入底图，再做尺寸比例校准");
            return;
        }
        if (!_doc.BaseImageVisible) SetBaseVisible(true);
        _calibA = null;
        SelectTool("calibrate");
        ClosePalettes();
        UpdateStatus("尺寸比例校准：在底图上任意选一段你知道实际长度的直线，点起点和终点，再输入这段实际毫米数");
    }

    private void OnStartMoveBase(object? s, PointerPressedEventArgs e)
    {
        if (_baseBitmap is null)
        {
            UpdateStatus("先导入底图再拖动位置");
            return;
        }
        if (!_doc.BaseImageVisible) SetBaseVisible(true);
        SelectTool("movebase");
        ClosePalettes();
        UpdateStatus("拖动底图：在画布上按住左键或按方向键移动底图，右键仍是平移视图");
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

    /// <summary>
    /// 底图比例被重新校准时，把已经画好的户型内容（墙 / 房间 / 家具 / 设备 / 文字标签）
    /// 围绕锚点一起按同一比例缩放，保证描好的图和底图仍然对齐；竖向尺寸（层高、窗台、设备标高）不动。
    /// </summary>
    private void ScalePlanAround(Point anchor, double k)
    {
        if (Math.Abs(k - 1) < 1e-6) return;

        double SX(double x) => anchor.X + (x - anchor.X) * k;
        double SY(double y) => anchor.Y + (y - anchor.Y) * k;

        // 户型边界（3D 视野 / 底座范围）
        _doc.MinX = SX(_doc.MinX);
        _doc.MinY = SY(_doc.MinY);
        _doc.Width *= k;
        _doc.Depth *= k;

        foreach (var wall in _doc.Walls)
        {
            wall.Thickness *= k;
            if (wall.AlongX)
            {
                wall.At = SY(wall.At);
                wall.From = SX(wall.From);
                wall.To = SX(wall.To);
            }
            else
            {
                wall.At = SX(wall.At);
                wall.From = SY(wall.From);
                wall.To = SY(wall.To);
            }

            wall.Openings ??= new();
            foreach (var op in wall.Openings)
            {
                op.From = wall.AlongX ? SX(op.From) : SY(op.From);
                op.To = wall.AlongX ? SX(op.To) : SY(op.To);
                // Sill / Top 是离地高度，属于竖向尺寸，不随平面比例缩放
            }
        }

        foreach (var room in _doc.Rooms)
        {
            foreach (var p in room.Polygon)
            {
                p.X = SX(p.X);
                p.Y = SY(p.Y);
            }
            if (room.LabelX is { } lx) room.LabelX = SX(lx);
            if (room.LabelY is { } ly) room.LabelY = SY(ly);
        }

        foreach (var f in _doc.Furniture)
        {
            f.X = SX(f.X);
            f.Y = SY(f.Y);
            f.W *= k;
            f.D *= k;
            // H 是家具高度、Z 是离地高度，竖向尺寸不动
        }

        foreach (var d in _doc.Devices)
        {
            d.X = SX(d.X);
            d.Y = SY(d.Y);
            // Z 是安装高度，不动
        }

        foreach (var label in _doc.RoomLabels)
        {
            label.X = SX(label.X);
            label.Y = SY(label.Y);
        }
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
        var oldScale = Math.Max(1e-6, _doc.BaseImageScale);
        var imgPixels = current / oldScale;
        var input = await PromptAsync("尺寸比例校准", $"图上这一段约 {imgPixels:0} 像素，实际多少毫米？", $"{current * 1000:0}",
            numeric: true, min: 50, max: 1_000_000);
        var real = 0.0;
        try { real = double.Parse((input ?? "").Trim(), System.Globalization.CultureInfo.InvariantCulture) / 1000.0; }
        catch { real = 0; }
        if (real < 0.05)
        {
            UpdateStatus("已取消校准");
            _calibA = null;
            return;
        }
        PushHistory();
        var newScale = real / Math.Max(1, imgPixels);
        SetBaseScaleAnchored(a, newScale);
        // 底图按新比例缩放的同时，已经描好的墙 / 房间 / 家具 / 设备围绕校准点同比例缩放，保持对齐
        ScalePlanAround(a, newScale / oldScale);
        _calibA = null;
        SelectTool("select");
        SyncBaseControls();     // 校准后铺满基准跟着变，缩放手感保持一致
        RenderCanvas();
        UpdateStatus($"尺寸比例已校准：1 像素 ≈ {_doc.BaseImageScale * 1000:0.#} 毫米");
    }

    private void OnToggleBaseVisible(object? s, PointerPressedEventArgs e)
    {
        e.Handled = true;
        if (_baseBitmap is null) return;
        SetBaseVisible(!_doc.BaseImageVisible);
    }

    private void SetBaseVisible(bool visible)
    {
        if (_doc.BaseImageVisible == visible) return;
        PushHistory();
        _doc.BaseImageVisible = visible;
        SyncBaseEye();
        RenderCanvas();
        ScheduleAutoSave();
        UpdateStatus(visible ? "底图已显示" : "底图已隐藏，图片和校准都还在");
    }

    private void SyncBaseEye()
    {
        if (BaseImageEyeOn is null || BaseImageEyeOff is null || BaseImageEyeBtn is null) return;
        BaseImageEyeBtn.IsVisible = _baseBitmap is not null;
        BaseImageEyeOn.IsVisible = _doc.BaseImageVisible;
        BaseImageEyeOff.IsVisible = !_doc.BaseImageVisible;
        ToolTip.SetTip(BaseImageEyeBtn, _doc.BaseImageVisible ? "隐藏底图" : "显示底图");
    }

    private void OnToggleBasePanel(object? s, PointerPressedEventArgs e)
        => TogglePalette(BaseImagePalette, BaseImageBtn);

    private void OnTogglePlanPanel(object? s, PointerPressedEventArgs e)
    {
        e.Handled = true;
        // 点按钮外部时 Popup 会先被 light-dismiss 关掉，再走到这里；
        // 用刚关闭的时间戳认一下，避免「按一下又弹开」。
        var justClosed = (DateTime.UtcNow - _planPopupClosedAt).TotalMilliseconds < 250;
        if (PlanPopup.IsOpen || justClosed)
        {
            PlanPopup.IsOpen = false;
            return;
        }

        RefreshPlans();
        PlanPopup.PlacementTarget = PlanBtn;
        PlanPopup.IsOpen = true;
        SetToolOn(PlanBtn, true);
    }

    private DateTime _planPopupClosedAt = DateTime.MinValue;

    private void OnPlanPopupClosed(object? s, EventArgs e)
    {
        _planPopupClosedAt = DateTime.UtcNow;
        SetToolOn(PlanBtn, false);
    }

    private void OnPaletteClose(object? s, PointerPressedEventArgs e)
    {
        e.Handled = true;
        ClosePalettes();
    }

    private Control[] Palettes => [RoomRail, FurniturePalette, DevicePalette, DoorPalette, BaseImagePalette];

    // ---------- 顶部步骤：底图 / 房间 这类只换左侧内容页，不切绘制工具 ----------
    // 翻看一下素材不会把画布从「选择」带进放置模式
    private void OnStepRoom(object? s, PointerPressedEventArgs e) => ShowPalette(RoomRail);

    /// <summary>
    /// 侧栏常驻：一次只显示一页，再点同一个步骤也保持展开。
    /// 侧栏列宽固定，所以切换内容页不会牵动画布尺寸，画面不会跳动。
    /// </summary>
    private void TogglePalette(Control palette, Border? trigger = null)
    {
        ShowPalette(palette);
        if (trigger is not null) SetToolOn(trigger, true);
    }

    /// <summary>只切换「哪一页显示」，永远保持有一页可见；步骤胶囊严格单选，只亮当前这一步。</summary>
    private void ShowPalette(Control palette)
    {
        var wasRoom = IsRoomPage;
        foreach (var p in Palettes) p.IsVisible = ReferenceEquals(p, palette);

        // 底图 / 房间 / 控制器 是「看资料」的一步：画布回到选择态，免得上一步的放置模式还挂着
        if (palette == BaseImagePalette || palette == RoomRail || palette == DevicePalette)
        {
            if (_tool != "select") SelectTool("select");
        }

        _step = StepOf(palette);
        UpdateStepVisuals();

        // 房间页铺满全部房间底色、藏起家具和控制器；切走时这些临时状态一并收起
        var isRoom = IsRoomPage;
        if (isRoom != wasRoom)
        {
            _areaRevealName = null;
            if (isRoom)
            {
                // 家具 / 控制器已经收起，别留一圈看不见对象的选中框
                if (_selection is { Type: "furniture" or "device" }) _selection = null;
                _selected.Clear();
            }
            if (!isRoom)
            {
                if (_selection is { Type: "area" }) _selection = null;
                _roomDragPreviewAreas = null;
                _roomDragPreviewName = null;
            }
            BuildProps();
            RenderCanvas();
            UpdateStatus(isRoom
                ? "房间分配：家具和控制器已临时收起 · 把左侧房间拖到平面图上，点房间名胶囊可再调范围"
                : "已恢复家具与控制器显示");
        }
    }

    private string StepOf(Control palette)
    {
        if (ReferenceEquals(palette, BaseImagePalette)) return "base";
        if (ReferenceEquals(palette, DoorPalette)) return "door";
        if (ReferenceEquals(palette, FurniturePalette)) return "furniture";
        if (ReferenceEquals(palette, RoomRail)) return "room";
        if (ReferenceEquals(palette, DevicePalette)) return "device";
        return _step;
    }

    /// <summary>当前步骤："" 表示选择态；底图 / 墙体 / 门窗 / 家具 / 房间 / 设备 各是一步，单选。</summary>
    private string _step = "furniture";

    /// <summary>六颗步骤胶囊，同一时刻只亮一颗 —— 步骤是单选，不是多选。</summary>
    private void UpdateStepVisuals()
    {
        SetToolOn(BaseImageBtn, _step == "base");
        SetToolOn(ToolWall, _step == "wall");
        SetToolOn(ToolDoor, _step == "door");
        SetToolOn(ToolFurniture, _step == "furniture");
        SetToolOn(ToolRoom, _step == "room");
        SetToolOn(ToolDevice, _step == "device");
        SetToolOn(ToolSelect, _step.Length == 0 && _tool == "select");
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

    /// <summary>窗型：普通窗（窗台抬高一截）。点这颗顺带切到窗户工具，接着就能上墙。</summary>
    private void OnWindowNormal(object? s, PointerPressedEventArgs e) => ChooseWindowStyle(FloorPlanDocument.OpeningDto.WindowStyleNormal);

    /// <summary>窗型：落地窗（窗台到地）。</summary>
    private void OnWindowFloor(object? s, PointerPressedEventArgs e) => ChooseWindowStyle(FloorPlanDocument.OpeningDto.WindowStyleFloor);

    /// <summary>窗型：飘窗（窗台往墙外挑出一段）。</summary>
    private void OnWindowBay(object? s, PointerPressedEventArgs e) => ChooseWindowStyle(FloorPlanDocument.OpeningDto.WindowStyleBay);

    /// <summary>选窗型：切到窗户工具并记住这个窗型，下一次上墙就按它落位。</summary>
    private void ChooseWindowStyle(string style)
    {
        _doorMain = false;
        _doorIsWindow = true;
        _windowStyle = style;
        UpdateDoorButtons();
        SelectTool("door");
    }

    private void UpdateDoorButtons()
    {
        SetToolOn(DoorMain, _doorMain);
        SetToolOn(DoorInner, !_doorMain && !_doorIsWindow);
        SetToolOn(DoorWindow, _doorIsWindow);
        if (WindowNormal is not null && WindowFloor is not null && WindowBay is not null)
        {
            // 只有正在放窗户时才亮窗型；切回大门 / 室内门时三颗都归常态
            WindowNormal.Classes.Set("accent", _doorIsWindow && _windowStyle == FloorPlanDocument.OpeningDto.WindowStyleNormal);
            WindowFloor.Classes.Set("accent", _doorIsWindow && _windowStyle == FloorPlanDocument.OpeningDto.WindowStyleFloor);
            WindowBay.Classes.Set("accent", _doorIsWindow && _windowStyle == FloorPlanDocument.OpeningDto.WindowStyleBay);
        }
        SyncDoorWidthNum();
        RefreshDoorColorButtons();
    }

    private static readonly (string Label, string Tone, string Swatch)[] DoorToneChoices =
    {
        ("白色", "White", "#E8EDF3"),
        ("黑色", "Black", "#1B1F25"),
        ("棕色", "Brown", "#C8A388"),
        ("灰色", "Gray", "#9AA0A8")
    };

    private static string DoorToneLabel(string tone) => tone switch
    {
        "Black" => "黑色",
        "Brown" => "棕色",
        "Gray" => "灰色",
        _ => "白色"
    };

    /// <summary>门窗面板里的门扇颜色：大门 / 室内门各选各的，作用于当前这一类的全部门，也作为新放门的默认色。</summary>
    private void OnDoorColorWhite(object? s, PointerPressedEventArgs e) => ApplyDoorToneToCurrentKind("White");

    private void OnDoorColorBlack(object? s, PointerPressedEventArgs e) => ApplyDoorToneToCurrentKind("Black");

    private void OnDoorColorBrown(object? s, PointerPressedEventArgs e) => ApplyDoorToneToCurrentKind("Brown");

    private void OnDoorColorGray(object? s, PointerPressedEventArgs e) => ApplyDoorToneToCurrentKind("Gray");

    private void ApplyDoorToneToCurrentKind(string tone)
    {
        if (_doorIsWindow) return;

        var main = _doorMain;
        var label = main ? "大门" : "室内门";
        var category = main
            ? FloorPlanDocument.OpeningDto.CategoryMainDoor
            : FloorPlanDocument.OpeningDto.CategoryInnerDoor;
        if (main) _doorToneMain = tone;
        else _doorToneInner = tone;

        var targets = _doc.Walls.SelectMany(w => w.Openings)
            .Where(o => string.Equals(o.Kind, "Door", StringComparison.OrdinalIgnoreCase)
                        && o.ResolveCategory() == category)
            .ToList();
        var needsWrite = targets.Any(o => !string.Equals(o.Tone, tone, StringComparison.OrdinalIgnoreCase));
        var mainFlagChanged = main && _doc.DarkMainDoor != (tone == "Black");
        if (!needsWrite && !mainFlagChanged)
        {
            RefreshDoorColorButtons();
            return;
        }

        MarkPropsDirty();
        if (main)
        {
            MaterializeLegacyMainDoorTones();
            _doc.DarkMainDoor = tone == "Black";
        }
        foreach (var o in targets) o.Tone = tone;
        RefreshDoorColorButtons();
        BuildProps();
        RenderCanvas();
        UpdateStatus(targets.Count > 0
            ? $"{label}已改为{DoorToneLabel(tone)}（{targets.Count} 扇，3D 生效）"
            : $"新放的{label}将用{DoorToneLabel(tone)}（3D 生效）");
    }

    /// <summary>把没写过 Tone 的老大门按当前 DarkMainDoor 落成明确颜色，避免改其中一扇时把其他门带跑。</summary>
    private void MaterializeLegacyMainDoorTones()
    {
        foreach (var o in _doc.Walls.SelectMany(w => w.Openings))
        {
            if (!string.Equals(o.Kind, "Door", StringComparison.OrdinalIgnoreCase)) continue;
            if (o.ResolveCategory() != FloorPlanDocument.OpeningDto.CategoryMainDoor) continue;
            if (string.IsNullOrWhiteSpace(o.Tone)) o.Tone = _doc.DarkMainDoor ? "Black" : "White";
        }
    }

    /// <summary>切方案 / 撤销重做后，按方案里已有的门同步门窗面板的默认颜色（老方案大门仍认 DarkMainDoor）。</summary>
    private void SyncDoorToneDefaultsFromDoc()
    {
        var openings = _doc.Walls.SelectMany(w => w.Openings).ToList();
        var main = openings.FirstOrDefault(o => o.ResolveCategory() == FloorPlanDocument.OpeningDto.CategoryMainDoor);
        _doorToneMain = main is not null
            ? main.ResolveDoorTone(_doc.DarkMainDoor)
            : (_doc.DarkMainDoor ? "Black" : "White");
        var inner = openings.FirstOrDefault(o => o.ResolveCategory() == FloorPlanDocument.OpeningDto.CategoryInnerDoor);
        _doorToneInner = inner is not null ? inner.ResolveDoorTone(_doc.DarkMainDoor) : "White";
        RefreshDoorColorButtons();
    }

    private void RefreshDoorColorButtons()
    {
        if (DoorColorSection is null || DoorColorLabel is null || DoorColorWhite is null || DoorColorBlack is null
            || DoorColorBrown is null || DoorColorGray is null)
        {
            return;
        }

        DoorColorSection.IsVisible = !_doorIsWindow;
        DoorColorLabel.Text = _doorMain ? "大门颜色 · 3D 里的门扇" : "室内门颜色 · 3D 里的门扇";
        var tone = _doorMain ? _doorToneMain : _doorToneInner;
        DoorColorWhite.Classes.Set("accent", tone == "White");
        DoorColorBlack.Classes.Set("accent", tone == "Black");
        DoorColorBrown.Classes.Set("accent", tone == "Brown");
        DoorColorGray.Classes.Set("accent", tone == "Gray");
    }

    /// <summary>右栏门扇配色：每扇门（大门 / 室内门）都能单独选白 / 黑 / 棕 / 灰，点一下立刻在 3D 生效。</summary>
    private Control BuildDoorTonePicker(FloorPlanDocument.OpeningDto op)
    {
        var wrap = new StackPanel { Spacing = 4 };
        var row = new Avalonia.Controls.Primitives.UniformGrid { Columns = 4 };
        var current = op.ResolveDoorTone(_doc.DarkMainDoor);
        var isMain = op.ResolveCategory() == FloorPlanDocument.OpeningDto.CategoryMainDoor;
        var opLabel = isMain ? "大门" : "室内门";
        foreach (var (label, tone, swatch) in DoorToneChoices)
        {
            var inner = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 4,
                HorizontalAlignment = HA.Center,
                VerticalAlignment = VA.Center
            };
            inner.Children.Add(new Border
            {
                Width = 10,
                Height = 10,
                CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(Color.Parse(swatch)),
                BorderBrush = new SolidColorBrush(Color.Parse("#33000000")),
                BorderThickness = new Thickness(1)
            });
            inner.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 11,
                VerticalAlignment = VA.Center
            });
            var chip = new Border
            {
                Height = 26,
                CornerRadius = new CornerRadius(13),
                Margin = new Thickness(0, 0, 4, 0),
                Child = inner
            };
            chip.Classes.Add("OptionChip");
            if (current == tone) chip.Classes.Add("on");
            chip.PointerPressed += (_, _) =>
            {
                if (op.ResolveDoorTone(_doc.DarkMainDoor) == tone) return;
                MarkPropsDirty();
                if (isMain) MaterializeLegacyMainDoorTones();
                op.Tone = tone;
                if (isMain)
                {
                    _doc.DarkMainDoor = tone == "Black";
                    _doorToneMain = tone;
                }
                else
                {
                    _doorToneInner = tone;
                }
                RefreshDoorColorButtons();
                BuildProps();
                RenderCanvas();
                UpdateStatus($"{opLabel}颜色已改为{label}（3D 生效）");
            };
            row.Children.Add(chip);
        }
        wrap.Children.Add(Field("门扇颜色 · 3D", row));
        return wrap;
    }

    /// <summary>窗户属性里的窗型：普通窗 / 落地窗 / 飘窗，点一下立刻改洞口标高与窗型。</summary>
    private Control WindowStylePicker(FloorPlanDocument.OpeningDto op)
    {
        var row = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 6
        };

        var current = op.ResolveWindowStyle();
        foreach (var (label, style) in new[]
                 {
                     ("普通窗", FloorPlanDocument.OpeningDto.WindowStyleNormal),
                     ("落地窗", FloorPlanDocument.OpeningDto.WindowStyleFloor),
                     ("飘窗", FloorPlanDocument.OpeningDto.WindowStyleBay)
                 })
        {
            var on = current == style;
            var chip = new Border
            {
                Height = 30,
                Padding = new Thickness(10, 0, 10, 0),
                CornerRadius = new CornerRadius(15),
                Child = new TextBlock
                {
                    Text = label,
                    FontSize = 11.5,
                    HorizontalAlignment = HA.Center,
                    VerticalAlignment = VA.Center
                }
            };
            chip.Classes.Add("OptionChip");
            if (on) chip.Classes.Add("on");
            chip.PointerPressed += (_, _) =>
            {
                if (op.ResolveWindowStyle() == style) return;
                MarkPropsDirty();
                SetWindowStyle(op, style);
                BuildProps();
                RenderCanvas();
                UpdateStatus($"已改为{label}");
            };
            row.Children.Add(chip);
        }

        return row;
    }

    /// <summary>当前门窗类型的宽度（数值框是唯一入口，三种类型各自记住自己的值）。</summary>
    private double CurrentDoorWidth => Math.Min(DoorKindMax,
        _doorIsWindow ? _doorWidthWindow : _doorMain ? _doorWidthMain : _doorWidthInner);

    /// <summary>普通窗窗台：默认 900；层高偏矮（比如样张的 1.05 m 剖切）时按墙高收一档，别让整扇窗顶出墙。</summary>
    private double NormalWindowSill => Math.Round(Math.Min(0.9, Math.Max(0.3, _wallHeight * 0.4)), 3);

    /// <summary>普通窗窗顶：默认 2100；层高偏矮时同样往回收，墙顶下留 200 收口。</summary>
    private double NormalWindowTop => Math.Round(Math.Min(2.1, Math.Max(0.45, _wallHeight - 0.2)), 3);

    /// <summary>落地窗窗顶：从地面起到层高下 250 收口。</summary>
    private double FloorWindowTop => Math.Round(Math.Max(0.45, _wallHeight - 0.25), 3);

    /// <summary>飘窗窗台：比普通窗矮一档，正好当坐台；层高偏矮时同样往回收。</summary>
    private double BayWindowSill => Math.Round(Math.Min(NormalWindowSill, Math.Max(0.3, _wallHeight * 0.2)), 3);

    /// <summary>切换窗型：飘窗窗台矮一档并往墙外挑，落地窗窗台压到 0，普通窗回到默认窗台；窗顶跟着窗型取。</summary>
    private void SetWindowStyle(FloorPlanDocument.OpeningDto op, string style)
    {
        op.WindowStyle = style;
        op.Sill = style switch
        {
            FloorPlanDocument.OpeningDto.WindowStyleFloor => 0,
            FloorPlanDocument.OpeningDto.WindowStyleBay => BayWindowSill,
            _ => NormalWindowSill
        };
        op.Top = style == FloorPlanDocument.OpeningDto.WindowStyleNormal ? NormalWindowTop : FloorWindowTop;
    }

    /// <summary>窗户不做 2.2m 的固定上限：输入框只给一个足够大的量程，真正落位仍以墙长为界。</summary>
    private const double WindowWidthMax = 50;

    /// <summary>按类型给的宽度上限：大门 1.2m、室内门 1.0m、窗户不设固定上限。</summary>
    private double DoorKindMax => _doorIsWindow ? WindowWidthMax : _doorMain ? 1.2 : 1.0;

    private void SyncDoorWidth()
    {
        if (_doorWidthGuard) return;
        var raw = DoorWidthNum.Value is { } v ? (double)v : 900;   // 界面单位：毫米
        var value = Math.Clamp(raw / 1000.0, 0.4, DoorKindMax);
        if (_doorIsWindow) _doorWidthWindow = value;
        else if (_doorMain) _doorWidthMain = value;
        else _doorWidthInner = value;
        DoorWidthLabel.Text = $"宽度 {value * 1000:0} mm";
        if (Math.Abs(raw - value * 1000) > 0.5)
        {
            _doorWidthGuard = true;
            DoorWidthNum.Value = (decimal)(value * 1000);
            _doorWidthGuard = false;
        }
    }

    private void SyncDoorWidthNum()
    {
        _doorWidthGuard = true;
        DoorWidthNum.Maximum = (decimal)(DoorKindMax * 1000);
        var w = Math.Clamp(CurrentDoorWidth, 0.4, DoorKindMax);
        DoorWidthNum.Value = (decimal)(w * 1000);
        DoorWidthLabel.Text = $"宽度 {w * 1000:0} mm";
        _doorWidthGuard = false;
    }

    private void SelectTool(string tool)
    {
        if (tool != "wall") EndWallChain();
        // 换工具时清掉旧鼠标位置：放置类工具的幽灵预览只在鼠标真正移到画布上之后才出现
        if (tool != _tool) _pointerMeters = null;
        _tool = tool;
        // 步骤跟着工具走：放置类工具对应各自的步骤，选择 / 校准等回到「无线头」状态
        _step = tool switch
        {
            "base" => "base",
            "wall" => "wall",
            "door" => "door",
            "furniture" => "furniture",
            "room" => "room",
            "device" => "device",
            "select" => "",
            _ => _step
        };
        UpdateStepVisuals();
        WallHintBar.IsVisible = tool == "wall";
        CalibHintBar.IsVisible = tool == "calibrate";
        if (tool == "calibrate") CalibHintText.Text = "在底图上点起点，再点终点";
        CanvasHost.Cursor = tool is "furniture" or "device" or "door" or "calibrate" or "movebase" or "split" or "roomarea"
            ? new Cursor(StandardCursorType.Cross)
            : Cursor.Default;
        if (tool != "calibrate") _calibA = null;
        UpdateStatus();
        // 换工具后把焦点留在编辑器上，接着按方向键 / 快捷键就能直接生效
        if (TopLevel.GetTopLevel(this) is not null) Focus();
    }

    private static void SetToolOn(Border btn, bool on)
    {
        if (on) btn.Classes.Add("on");
        else btn.Classes.Remove("on");
    }

    // ================= 文件操作 =================

    /// <summary>保存：已有方案就地覆盖；没命名过就先起名字存成方案。保存后立刻推给 3D 并刷新方案列表。</summary>
    private void OnSave(object? s, PointerPressedEventArgs e) => SaveCurrent();

    private void SaveCurrent()
    {
        if (_filePath is null)
        {
            _ = SaveAsNewPlanAsync();
            return;
        }
        _ = SaveToAsync(_filePath);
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
            _autoSavePath = _filePath;
            _lastSavedJson = _doc.ToJson();
            CancelAutoSave();
            RefreshPlans();
            RememberPlan();     // 存成新方案即成为「当前这套」，预览下次打开也是它
            PushToPreview();
            UpdateStatus($"已保存方案：{name}");
            SetSaveState("已保存");
        }
        catch (Exception ex)
        {
            UpdateStatus($"保存失败：{ex.Message}");
        }
    }

    // ================= 通用输入弹窗 =================
    // 尺寸比例校准 / 重命名 / 另存方案共用编辑页里的 DialogPopup，
    // 不再为每次输入单开一扇系统小窗；同一时刻只会有一次输入，上一张没关就直接当取消。

    private TaskCompletionSource<string?>? _inputTcs;
    private bool _inputNumeric;
    private double _inputMin;
    private double _inputMax;

    /// <summary>单个输入框的小弹窗：返回 null 表示取消。</summary>
    private Task<string?> PromptAsync(string title, string label, string initial,
        bool numeric = false, double min = 0, double max = 0)
    {
        _inputTcs?.TrySetResult(null);
        _inputTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _inputNumeric = numeric;
        _inputMin = min;
        _inputMax = max;

        InputDialog.Title = title;
        InputLabel.Text = label;
        InputBox.Text = initial;
        InputError.IsVisible = false;
        InputDialog.IsOpen = true;

        // 等弹窗真正上屏再抢焦点，否则焦点会被打开它的那次点击吃回去
        Dispatcher.UIThread.Post(() =>
        {
            InputBox.Focus();
            InputBox.SelectAll();
        }, DispatcherPriority.Input);

        return _inputTcs.Task;
    }

    private void OnInputConfirm(object? sender, RoutedEventArgs e) => ConfirmInput();

    private void OnInputCancel(object? sender, RoutedEventArgs e) => FinishInput(null);

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ConfirmInput();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            FinishInput(null);
            e.Handled = true;
        }
    }

    private void ConfirmInput()
    {
        var text = (InputBox.Text ?? "").Trim();
        if (_inputNumeric)
        {
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
                value < _inputMin || value > _inputMax)
            {
                ShowInputError($"请输入 {_inputMin:0.##} ~ {_inputMax:0.##} 之间的数字");
                return;
            }

            text = value.ToString("0.##", CultureInfo.InvariantCulture);
        }
        else if (text.Length == 0)
        {
            ShowInputError("不能为空");
            return;
        }

        FinishInput(text);
    }

    private void ShowInputError(string message)
    {
        InputError.Text = message;
        InputError.IsVisible = true;
        InputBox.Focus();
    }

    private void FinishInput(string? result)
    {
        if (!InputDialog.IsOpen && _inputTcs is null) return;
        InputDialog.IsOpen = false;
        var tcs = _inputTcs;
        _inputTcs = null;
        tcs?.TrySetResult(result);
    }

    /// <summary>我的方案列表：默认户型排最前，点一行就切换过去，右端的叉弹强确认弹窗，确认后才删。</summary>
    private void RefreshPlans()
    {
        PlanList.Children.Clear();
        var plans = FloorPlanDocument.ListPlans();
        PlanList.Children.Add(DefaultPlanRow(IsDefaultPlanActive));

        if (plans.Count == 0)
        {
            PlanList.Children.Add(new TextBlock
            {
                Text = "还没有另存过方案",
                FontSize = 11.5,
                Foreground = BrushOf("Text3Brush", "#646C7E"),
                Margin = new Thickness(10, 2, 0, 2)
            });
        }
        else foreach (var (name, path) in plans)
        {
            var isCurrent = string.Equals(path, _filePath, StringComparison.OrdinalIgnoreCase);
            var label = new TextBlock
            {
                Text = name,
                FontSize = 12.5,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            // 删除入口只露一枚叉：鼠标进到这一行才显示，平时不抢方案名的位置
            var xIcon = new APath
            {
                Data = Geometry.Parse("M6.5,6.5 L17.5,17.5 M17.5,6.5 L6.5,17.5"),
                Width = 24,
                Height = 24,
                Stretch = Stretch.None,
                StrokeThickness = 2,
                StrokeLineCap = PenLineCap.Round
            };
            var deleteHit = new Border
            {
                Child = new Viewbox
                {
                    Width = 15,
                    Height = 15,
                    Stretch = Stretch.Uniform,
                    Child = new Panel { Width = 24, Height = 24, Children = { xIcon } }
                },
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            deleteHit.Classes.Add("PlanDelete");
            ToolTip.SetTip(deleteHit, "删除方案");
            // 点叉先弹强确认弹窗，勾选确认后才真的删文件
            deleteHit.PointerPressed += async (_, e) =>
            {
                e.Handled = true;
                PlanPopup.IsOpen = false;
                await ConfirmAndDeletePlanAsync(path, name);
            };

            // 复制副本入口：和删除叉一起只在鼠标进到行里才露出来
            var copyIcon = new APath
            {
                Data = Geometry.Parse("M9,9 H19 V19 H9 Z M5,15 V5 H15"),
                Width = 24,
                Height = 24,
                Stretch = Stretch.None,
                StrokeThickness = 2,
                StrokeLineCap = PenLineCap.Round,
                StrokeJoin = PenLineJoin.Round
            };
            var copyHit = new Border
            {
                Child = new Viewbox
                {
                    Width = 15,
                    Height = 15,
                    Stretch = Stretch.Uniform,
                    Child = new Panel { Width = 24, Height = 24, Children = { copyIcon } }
                },
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            copyHit.Classes.Add("PlanDup");
            ToolTip.SetTip(copyHit, "复制副本");
            copyHit.PointerPressed += (_, e) =>
            {
                e.Handled = true;
                DuplicatePlan(path, name);
            };

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
            grid.Children.Add(label);
            Grid.SetColumn(copyHit, 1);
            grid.Children.Add(copyHit);
            Grid.SetColumn(deleteHit, 2);
            grid.Children.Add(deleteHit);

            var row = new Border { Child = grid };
            row.Classes.Add("PlanRow");
            if (isCurrent) row.Classes.Add("on");
            row.PointerPressed += (_, e) =>
            {
                e.Handled = true;
                PlanPopup.IsOpen = false;   // 选完就收起下拉，画布立刻回到手边
                LoadPlan(path);
            };
            PlanList.Children.Add(row);
        }

        // 新建方案垫在清单末尾，和已有方案隔一条细线，点一下直接开一套空白户型
        PlanList.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(4, 4),
            Background = new SolidColorBrush(Color.Parse("#1FFFFFFF"))
        });
        PlanList.Children.Add(NewPlanRow());

        FitPlanPopupWidth(plans.Select(p => p.Name).Prepend("默认户型"));
        UpdatePlanHint();
    }

    /// <summary>
    /// 还没有自己的户型方案、又在编辑默认户型时，画布底部浮一条弱提醒引导创建方案；
    /// 已经另存过方案、正在新建空白户型或用户点掉过提醒都不显示。
    /// </summary>
    private void UpdatePlanHint()
    {
        if (PlanHintBar is null) return;
        PlanHintBar.IsVisible =
            IsDefaultPlanActive &&
            !AppSettingsStore.FloorPlanPlanHintDismissed &&
            FloorPlanDocument.ListPlans().Count == 0;
    }

    private async void OnCreatePlanFromHint(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        await SaveAsNewPlanAsync();
    }

    private void OnDismissPlanHint(object? sender, RoutedEventArgs e)
    {
        AppSettingsStore.SetFloorPlanPlanHintDismissed(true);
        UpdatePlanHint();
    }

    /// <summary>当前编辑的是不是「默认户型」（floorplan.json）；新建的未命名空白方案不算。</summary>
    private bool IsDefaultPlanActive =>
        _filePath is null &&
        _autoSavePath is not null &&
        string.Equals(Path.GetFullPath(_autoSavePath), Path.GetFullPath(FloorPlanDocument.DefaultPath),
            StringComparison.OrdinalIgnoreCase);

    /// <summary>默认户型行：点一行切回默认户型，右端的还原图标一键恢复出厂样板间。</summary>
    private Control DefaultPlanRow(bool isCurrent)
    {
        var label = new TextBlock
        {
            Text = "默认户型",
            FontSize = 12.5,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var resetIcon = new APath
        {
            Data = Geometry.Parse("M4.8,12 A7.2,7.2 0 1 0 12,4.8 A7.8,7.8 0 0 0 6.6,7 L4,9.4 M4,4.4 V9.4 H9"),
            Width = 24,
            Height = 24,
            Stretch = Stretch.None,
            StrokeThickness = 2,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round
        };
        var resetHit = new Border
        {
            Child = new Viewbox
            {
                Width = 15,
                Height = 15,
                Stretch = Stretch.Uniform,
                Child = new Panel { Width = 24, Height = 24, Children = { resetIcon } }
            },
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        resetHit.Classes.Add("PlanReset");
        ToolTip.SetTip(resetHit, "恢复出厂默认户型");
        resetHit.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            PlanPopup.IsOpen = false;
            RestoreDefaultPlan();
        };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        grid.Children.Add(label);
        Grid.SetColumn(resetHit, 1);
        grid.Children.Add(resetHit);

        var row = new Border { Child = grid };
        row.Classes.Add("PlanRow");
        if (isCurrent) row.Classes.Add("on");
        row.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            PlanPopup.IsOpen = false;
            LoadDefaultPlan();
        };
        return row;
    }

    /// <summary>把默认户型恢复成最初出厂的样板间，并切到默认户型；另存的方案不受影响。</summary>
    private void RestoreDefaultPlan()
    {
        try
        {
            FlushAutoSave();     // 当前是别的方案就先写完；是默认户型也没关系，下面会被出厂内容覆盖
            CancelAutoSave();    // 别让排队中的自动保存把旧内容又写回去
            FloorPlanDocument.ResetDefault();
            LoadDefaultPlan();
            UpdateStatus("已恢复默认户型为出厂状态");
        }
        catch (Exception ex)
        {
            UpdateStatus($"恢复默认户型失败：{ex.Message}");
            RefreshPlans();
        }
    }

    /// <summary>方案下拉里的「新建方案」：加号 + 文字一行，和普通方案行同一档字色，点完直接开一套空白户型（不改动就不落盘）。</summary>
    private Control NewPlanRow()
    {
        var plus = new APath
        {
            Data = Geometry.Parse("M12,5 L12,19 M5,12 L19,12"),
            Width = 24,
            Height = 24,
            Stretch = Stretch.None,
            StrokeThickness = 2.2,
            StrokeLineCap = PenLineCap.Round,
            Stroke = BrushOf("Text2Brush", "#99A1B3")
        };
        var row = new Border();
        row.Classes.Add("PlanRow");
        row.Child = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 7,
            Children =
            {
                new Viewbox
                {
                    Width = 15,
                    Height = 15,
                    Stretch = Stretch.Uniform,
                    Child = new Panel { Width = 24, Height = 24, Children = { plus } }
                },
                new TextBlock
                {
                    Text = "新建方案",
                    FontSize = 12.5,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
                }
            }
        };
        row.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            PlanPopup.IsOpen = false;
            StartNewBlankPlan();
        };
        return row;
    }

    /// <summary>方案下拉按最长名字收放：名字短就窄一点，最长封顶 300，超出交给文字省略。</summary>
    private void FitPlanPopupWidth(IEnumerable<string> names)
    {
        const double labelFontSize = 12.5;
        var fontFamily = Avalonia.Controls.Documents.TextElement.GetFontFamily(PlanList) ?? FontFamily.Default;
        var typeface = new Typeface(fontFamily);
        var widest = 0d;
        foreach (var name in names)
        {
            var ft = new FormattedText(name ?? string.Empty, CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, typeface, labelFontSize, Brushes.Black);
            if (ft.Width > widest) widest = ft.Width;
        }

        // 行内留白 10+3、行描边 2、右侧复制位 26 + 删除位 26、卡片左右内边距 16，另留 4 给当前方案加粗
        var desired = widest + 10 + 3 + 2 + 52 + 16 + 4;
        PlanPopupCard.Width = Math.Clamp(desired, PlanPopupCard.MinWidth, PlanPopupCard.MaxWidth);
    }

    /// <summary>删除方案前先弹强确认弹窗：写明是哪一个方案、删掉会怎样，勾选确认后才删文件。</summary>
    private async Task ConfirmAndDeletePlanAsync(string path, string name)
    {
        if (HostWindow is not { } owner) return;

        var confirm = new ConfirmDeleteVm("删除户型方案", name, "本机保存的户型方案", new[]
        {
            "方案里的房间、家具、设备点位和绑定会一并删除",
            "正在编辑这套方案时会切回默认户型；删除后无法恢复"
        });
        if (await ConfirmDeleteWindow.AskAsync(owner, confirm))
            DeletePlan(path, name);
    }

    /// <summary>直接给某个方案生成一份副本（原名 副本），并切到副本上继续编辑。</summary>
    private void DuplicatePlan(string path, string name)
    {
        try
        {
            FlushAutoSave();     // 复制前先把当前方案的待写改动落盘，副本跟着是最新的
            var copyName = FloorPlanDocument.UniqueCopyPlanName(name);
            var doc = FloorPlanDocument.Load(path);
            var copyPath = doc.SaveAsPlan(copyName);
            LoadPlan(copyPath);
            UpdateStatus($"已复制方案：{copyName}");
        }
        catch (Exception ex)
        {
            UpdateStatus($"复制方案失败：{ex.Message}");
            RefreshPlans();
        }
    }

    private void DeletePlan(string path, string name)
    {
        try
        {
            // 删的是当前这套：先切回默认户型（顺带把待写内容落盘），再把文件删掉，
            // 否则自动保存会立刻把刚删的方案又写回来。
            if (string.Equals(path, _filePath, StringComparison.OrdinalIgnoreCase))
            {
                LoadDefaultPlan();
                if (string.Equals(path, _filePath, StringComparison.OrdinalIgnoreCase))
                {
                    UpdateStatus("切回默认户型失败，方案没有删除");
                    RefreshPlans();
                    return;
                }
            }

            FloorPlanDocument.RetirePlan(path);
            if (string.Equals(AppSettingsStore.FloorPlanPlan, name, StringComparison.Ordinal))
                AppSettingsStore.SetFloorPlanPlan("");

            RefreshPlans();
            UpdateStatus($"已删除方案「{name}」");
        }
        catch (Exception ex)
        {
            UpdateStatus($"删除方案失败：{ex.Message}");
            RefreshPlans();
        }
    }

    private void LoadPlan(string path)
    {
        try
        {
            FlushAutoSave();     // 切方案前先把还没落盘的那次写完
            PushHistory();
            _doc = FloorPlanDocument.Load(path);
            _filePath = path;
            _autoSavePath = path;
            TrimRoomAreasToInterior();
            NormalizeWallHeights();
            NormalizeOpeningSizes();
            SyncDoorToneDefaultsFromDoc();
            SyncViewChecks();
            _lastSavedJson = _doc.ToJson();
            HealPlanFileName();   // 老方案只改了 JSON 里的名字：切过来时顺手把文件名对齐
            CancelAutoSave();    // 刚载入的内容已经和文件一致，不用回写
            ClearSelection();
            LoadBaseBitmap();
            FitIfNeeded(force: true);
            RefreshPlans();
            BuildRoomList();
            RememberPlan();
            // 只是换方案：总览这一页已经建好就跟着换，没建好不主动跳过去（要预览点左上角「返回」）
            SceneCommitted?.Invoke(_doc.ToScene());
            UpdateStatus($"已切换到方案：{_doc.Name}");
        }
        catch (Exception ex)
        {
            UpdateStatus($"打开方案失败：{ex.Message}");
        }
    }

    /// <summary>切回「默认户型」：和 <see cref="LoadPlan"/> 同一条路，只是文件换成 floorplan.json。</summary>
    private void LoadDefaultPlan()
    {
        try
        {
            FlushAutoSave();
            PushHistory();
            _doc = FloorPlanDocument.LoadDefault();
            _filePath = null;
            _autoSavePath = FloorPlanDocument.DefaultPath;
            TrimRoomAreasToInterior();
            NormalizeWallHeights();
            NormalizeOpeningSizes();
            SyncDoorToneDefaultsFromDoc();
            SyncViewChecks();
            _lastSavedJson = _doc.ToJson();
            CancelAutoSave();
            ClearSelection();
            LoadBaseBitmap();
            FitIfNeeded(force: true);
            RefreshPlans();
            BuildRoomList();
            RememberPlan();
            SceneCommitted?.Invoke(_doc.ToScene());
            UpdateStatus("已切换到方案：默认户型");
        }
        catch (Exception ex)
        {
            UpdateStatus($"打开方案失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 当前编辑器里这套方案叫什么（方案目录里的文件名）；默认户型、还没存盘的空白户型都算 null。
    /// 只有方案目录里的文件才算「可被总览选中的方案」——随便打开的外来 json 不参与这套对齐。
    /// </summary>
    public string? CurrentPlanName
    {
        get
        {
            if (_filePath is null) return null;
            var dir = System.IO.Path.GetFullPath(FloorPlanDocument.PlansDir) + System.IO.Path.DirectorySeparatorChar;
            var full = System.IO.Path.GetFullPath(_filePath);
            return full.StartsWith(dir, StringComparison.OrdinalIgnoreCase)
                ? System.IO.Path.GetFileNameWithoutExtension(full)
                : null;
        }
    }

    /// <summary>把当前这套记进偏好：下次启动、点「编辑」都还是同一套。</summary>
    private void RememberPlan() => AppSettingsStore.SetFloorPlanPlan(CurrentPlanName ?? "");

    /// <summary>这个路径是不是方案目录里的文件（默认户型 floorplan.json、外来 json 都不算）。</summary>
    private static bool IsPlanFilePath(string path)
    {
        var dir = System.IO.Path.GetFullPath(FloorPlanDocument.PlansDir) + System.IO.Path.DirectorySeparatorChar;
        return System.IO.Path.GetFullPath(path).StartsWith(dir, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 方案名就是文件名：改名后把文件一起挪到新名字，下拉清单（按文件名列出）才不会还挂着旧名。
    /// 返回 false 表示已有同名方案，文件没动，调用方把名字回滚。
    /// </summary>
    private bool RenamePlanFileTo(string newName)
    {
        if (_filePath is null || !IsPlanFilePath(_filePath)) return true;   // 默认户型 / 外来 json：没有方案文件可改

        var oldPath = _filePath;
        var newPath = FloorPlanDocument.PlanPath(newName);
        var planName = System.IO.Path.GetFileNameWithoutExtension(newPath);
        if (string.Equals(newPath, oldPath, StringComparison.OrdinalIgnoreCase)) return true;
        if (File.Exists(newPath))
        {
            UpdateStatus($"已有同名方案「{planName}」，换个名字再试");
            return false;
        }

        try
        {
            CancelAutoSave();          // 先停掉防抖，别让还在排队的那次自动保存写回旧路径
            File.Move(oldPath, newPath);
            _filePath = newPath;
            _autoSavePath = newPath;
            _doc.Name = planName;      // 文件名会滤掉非法字符，标题跟着用同一份名字
            _doc.Save(newPath);        // 新文件里写的也是新名字
            _lastSavedJson = _doc.ToJson();
            RememberPlan();
            RefreshPlans();
            PushToPreview();           // 总览那边同步方案身份，下次点编辑还是这一套
            return true;
        }
        catch (Exception ex)
        {
            UpdateStatus($"重命名方案失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 老版本改名只写了 JSON 里的 Name、没改文件名，下拉就停在旧名上。
    /// 打开时把文件对回户型名；已经有同名方案就反过来认文件名，保证标题和下拉是同一个名字。
    /// </summary>
    private void HealPlanFileName()
    {
        if (_filePath is null || !IsPlanFilePath(_filePath)) return;

        // 名字是空的（很老的文件）：直接认文件名，别拿空名去拼一个「户型.json」
        if (string.IsNullOrWhiteSpace(_doc.Name))
        {
            _doc.Name = System.IO.Path.GetFileNameWithoutExtension(_filePath);
            try { _doc.Save(_filePath); } catch { }
            _lastSavedJson = _doc.ToJson();
            return;
        }

        var want = FloorPlanDocument.PlanPath(_doc.Name);
        if (string.Equals(want, _filePath, StringComparison.OrdinalIgnoreCase)) return;

        if (!File.Exists(want))
        {
            try
            {
                File.Move(_filePath, want);
                _filePath = want;
                _autoSavePath = want;
                RememberPlan();
                RefreshPlans();
                return;
            }
            catch { /* 挪不动就退回认文件名 */ }
        }

        _doc.Name = System.IO.Path.GetFileNameWithoutExtension(_filePath);
        try { _doc.Save(_filePath); } catch { /* 写不进去也不影响下次打开再对齐 */ }
        _lastSavedJson = _doc.ToJson();
    }

    /// <summary>
    /// 进编辑器前按总览当前选的方案对齐：同一套就不动（保留画布位置），
    /// 不同就原地换过去——不能出现「预览看 A、点编辑进去是 B」。
    /// </summary>
    public void SyncToPlan(string? planName)
    {
        var name = string.IsNullOrWhiteSpace(planName) ? null : planName.Trim();
        var want = name is null ? null : FloorPlanDocument.PlanPath(name);
        if (string.Equals(want, _filePath, StringComparison.OrdinalIgnoreCase))
        {
            UpdatePlanHint();   // 每次进编辑器都按最新方案列表刷新弱提醒（可能在总览里删过方案）
            return;
        }
        if (want is null)
        {
            LoadDefaultPlan();
            return;
        }
        if (!File.Exists(want)) return;   // 方案文件不在了：维持现状，别把人清空
        LoadPlan(want);
    }

    /// <summary>
    /// 退回预览前调用：把还没到点的那次自动保存当场补齐（不重复推预览，避免多画一遍），
    /// 再把最新场景交出去，预览切回来就能直接出最新一版，不用等那 700ms 防抖。
    /// </summary>
    public FloorPlanScene CommitScene()
    {
        if (_autoSaveDebounce is not null)
        {
            CancelAutoSave();
            AutoSaveNow(push: false);
        }
        return _doc.ToScene();
    }

    /// <summary>保存 / 切换方案后静默同步给 3D 总览（不切页、不抢焦点）。</summary>
    private void PushToPreview()
    {
        try
        {
            SceneCommitted?.Invoke(_doc.ToScene());
        }
        catch { }
    }

    /// <summary>
    /// 3D 视图的显示开关不在这里改，编辑器只负责把场景推给总览。
    /// </summary>
    private void SyncViewChecks()
    {
    }

    private async System.Threading.Tasks.Task SaveToAsync(string path)
    {
        CancelAutoSave();
        try
        {
            var json = _doc.ToJson();
            _doc.Save(path);
            _filePath = path;
            _autoSavePath = path;
            _lastSavedJson = json;
            RefreshPlans();
            RememberPlan();
            PushToPreview();   // 点保存即生效：写盘后立刻同步 3D
            UpdateStatus($"已保存：{_doc.Name}");
            SetSaveState("已保存");
        }
        catch (Exception ex)
        {
            SetSaveState("保存失败", failed: true);
            UpdateStatus($"保存失败：{ex.Message}");
        }
        await System.Threading.Tasks.Task.CompletedTask;
    }

    // ================= 实时保存（防抖） =================

    /// <summary>
    /// 每次改动只是「排个队」：停手 700ms 才真正写盘，连续画墙 / 拖家具只落一次。
    /// 拖动过程中不落盘（避免把手抖的中间态写进文件），松手时再排一次。
    /// </summary>
    private void ScheduleAutoSave()
    {
        _autoSaveDebounce?.Dispose();
        SetSaveState("保存中…");
        _autoSaveDebounce = DispatcherTimer.RunOnce(() =>
        {
            _autoSaveDebounce = null;
            if (_drag != DragMode.None) return;   // 松手时 OnCanvasReleased 会重排
            AutoSaveNow();
        }, AutoSaveDelay);
        ScheduleLivePreview();
    }

    // ================= 顶栏主题切换 =================

    /// <summary>工作区盖住了主界面标题栏，顶栏补一颗和主界面一致的三档主题钮。</summary>
    private void OnThemeClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.ToggleThemeCommand.Execute(null);
        UpdateThemeButton();
    }

    private void OnThemeStoreChanged() => UpdateThemeButton();

    private void UpdateThemeButton()
    {
        if (ThemeIconMoon is null) return;
        // 毛玻璃和深色共用深色变体，图标得看 ThemeStore.Mode，不能只看 ActualThemeVariant
        ThemeIconMoon.IsVisible = ThemeStore.Mode == ThemeMode.Dark;
        ThemeIconSun.IsVisible = ThemeStore.Mode == ThemeMode.Light;
        ThemeIconGlass.IsVisible = ThemeStore.Mode == ThemeMode.Glass;
    }

    // ================= 独立实时预览窗 =================

    private void OnToggleLivePreview(object? sender, PointerPressedEventArgs e)
    {
        if (_livePreviewWindow is { IsVisible: true })
        {
            CloseLivePreview();
            UpdateStatus("已关闭实时预览窗口");
            return;
        }

        try
        {
            var win = new FloorPlanLivePreviewWindow();
            win.Initialize(
                CurrentPlanName,
                _doc.ToScene(),
                DevicePowerController,
                DevicePowerState,
                CurtainPositionProvider,
                CurtainMotorController,
                DeviceControlProvider,
                DeviceControlRefresher,
                DeviceControlController);
            win.Closed += (_, _) =>
            {
                if (!ReferenceEquals(_livePreviewWindow, win)) return;
                _livePreviewWindow = null;
                _livePreviewThrottle?.Dispose();
                _livePreviewThrottle = null;
                RefreshLivePreviewButton();
            };
            _livePreviewWindow = win;
            _lastLivePreviewJson = _doc.ToJson();
            if (HostWindow is { } owner) win.Show(owner);
            else win.Show();
            RefreshLivePreviewButton();
            UpdateStatus("已打开实时预览窗口：编辑时会同步刷新 3D");
        }
        catch (Exception ex)
        {
            CloseLivePreview();
            UpdateStatus($"实时预览打开失败：{ex.Message}");
        }
    }

    /// <summary>离开编辑器 / 收起工作区时把独立预览窗一起关掉。</summary>
    public void CloseLivePreview()
    {
        _livePreviewThrottle?.Dispose();
        _livePreviewThrottle = null;
        var win = _livePreviewWindow;
        _livePreviewWindow = null;
        if (win is not null)
        {
            try { win.Close(); } catch { }
        }
        RefreshLivePreviewButton();
    }

    private void RefreshLivePreviewButton()
    {
        if (LivePreviewBtn is null) return;
        LivePreviewBtn.Classes.Set("on", _livePreviewWindow is { IsVisible: true });
    }

    /// <summary>文档有改动就排一次节流刷新；挂在每次重绘 / 拖动上，空闲时 JSON 比较一下就不推。</summary>
    private void ScheduleLivePreview()
    {
        if (_livePreviewWindow is not { IsVisible: true }) return;
        if (_livePreviewThrottle is not null) return;
        _livePreviewThrottle = DispatcherTimer.RunOnce(() =>
        {
            _livePreviewThrottle = null;
            FlushLivePreview();
        }, LivePreviewInterval);
    }

    private void FlushLivePreview()
    {
        if (_livePreviewWindow is not { IsVisible: true }) return;
        try
        {
            var json = _doc.ToJson();
            if (string.Equals(json, _lastLivePreviewJson, StringComparison.Ordinal)) return;
            _lastLivePreviewJson = json;
            _livePreviewWindow.UpdateScene(_doc.ToScene());
        }
        catch { }
    }

    private bool _discardForAccountReset;

    /// <summary>切号 / 退出前由工作区调用：停掉自动保存，避免移除控件时把旧账号的文档又写回磁盘。</summary>
    public void DiscardForAccountReset()
    {
        _discardForAccountReset = true;
        CancelAutoSave();
        CloseLivePreview();
    }

    /// <summary>取消还没落地的防抖（换方案 / 手动保存前用，避免旧内容晚一步盖掉新文件）。</summary>
    private void CancelAutoSave()
    {
        _autoSaveDebounce?.Dispose();
        _autoSaveDebounce = null;
    }

    /// <summary>马上落盘：切方案、离开编辑器、关窗时把还没到点的那次补齐。</summary>
    private void FlushAutoSave()
    {
        if (_discardForAccountReset)
        {
            CancelAutoSave();
            return;
        }
        if (_autoSaveDebounce is null) return;
        CancelAutoSave();
        AutoSaveNow();
    }

    private void AutoSaveNow(bool push = true)
    {
        if (_discardForAccountReset || _autoSaving) return;
        var json = _doc.ToJson();
        if (string.Equals(json, _lastSavedJson, StringComparison.Ordinal))
        {
            SetSaveState("已保存");
            return;
        }

        var path = _autoSavePath;
        var created = false;
        if (path is null)
        {
            // 新建的空白户型第一次落盘自动存成方案，绝不覆盖默认户型
            path = UniquePlanPath(_doc.Name);
            created = true;
            // 方案名就是文件名：避重名时加了「 2」，标题也跟着叫这个名字，
            // 不然下拉里挂着另一个名字，看着像改名没生效
            var planName = System.IO.Path.GetFileNameWithoutExtension(path);
            if (!string.Equals(planName, _doc.Name, StringComparison.Ordinal))
            {
                _doc.Name = planName;
                json = _doc.ToJson();
            }
        }

        try
        {
            _autoSaving = true;
            _doc.Save(path);
            _autoSavePath = path;
            _lastSavedJson = json;
            if (created)
            {
                _filePath = path;       // 自动建过方案后，工具栏「保存」直接覆盖它，不再反复弹起名框
                RefreshPlans();
                RememberPlan();         // 空白户型第一次落盘就有了身份，总览也跟着它
            }
            SetSaveState("已自动保存");
            if (push) PushToPreview();   // 编辑器里改完，3D 总览看到的也是这一版
        }
        catch (Exception ex)
        {
            SetSaveState("保存失败", failed: true);
            UpdateStatus($"自动保存失败：{ex.Message}");
        }
        finally
        {
            _autoSaving = false;
        }
    }

    /// <summary>自动建方案时避开重名：未命名户型、未命名户型 2 …</summary>
    private static string UniquePlanPath(string? name)
    {
        var baseName = string.IsNullOrWhiteSpace(name) ? "未命名户型" : name.Trim();
        var path = FloorPlanDocument.PlanPath(baseName);
        for (var i = 2; File.Exists(path); i++)
            path = FloorPlanDocument.PlanPath($"{baseName} {i}");
        return path;
    }

    /// <summary>底部状态条右侧的保存状态：保存中 / 已自动保存 / 保存失败。</summary>
    private void SetSaveState(string text, bool failed = false)
    {
        if (AutoSaveHint is null) return;
        AutoSaveHint.Text = text;
        AutoSaveHint.Foreground = failed
            ? BrushOf("DangerBrush", "#FF5A5A")
            : BrushOf("Text3Brush", "#99A1B3");
    }

    /// <summary>关窗 / 收起工作区前，把还没到点的那次改动补写进文件。</summary>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        FlushAutoSave();
        CloseLivePreview();
        IconStyleStore.Changed -= OnIconStyleChanged;
        CustomIconStore.Changed -= OnCustomIconChanged;
        if (_scalingRoot is not null)
        {
            _scalingRoot.ScalingChanged -= OnTopLevelScalingChanged;
            _scalingRoot = null;
        }
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // 系统缩放改了要马上按新比例重画：位图像素尺寸和鼠标坐标都靠它对齐
        _scalingRoot = TopLevel.GetTopLevel(this);
        if (_scalingRoot is not null)
        {
            _scalingRoot.ScalingChanged -= OnTopLevelScalingChanged;
            _scalingRoot.ScalingChanged += OnTopLevelScalingChanged;
        }
        // 图标风格 / 房间自定义图变了，房间清单里的图标跟着换，不用重开编辑器
        IconStyleStore.Changed -= OnIconStyleChanged;
        IconStyleStore.Changed += OnIconStyleChanged;
        CustomIconStore.Changed -= OnCustomIconChanged;
        CustomIconStore.Changed += OnCustomIconChanged;
    }

    private void OnTopLevelScalingChanged(object? sender, EventArgs e)
    {
        // 比例变了以后旧帧的 DPI / 像素尺寸都过期：清掉帧缓存按新比例重画一帧
        ReleaseFrameCache();
        RenderCanvas();
    }

    private void OnNewBlank(object? s, PointerPressedEventArgs e) => StartNewBlankPlan();

    /// <summary>
    /// 预览的方案下拉里点「新建方案」：本地先开一套空白户型，不立刻落盘；
    /// 真有改动时再自动保存成方案，什么都没改就退出不会多出一个空方案。
    /// </summary>
    public void NewBlankPlan() => StartNewBlankPlan();

    private void StartNewBlankPlan()
    {
        FlushAutoSave();         // 新建前把当前这份写完，不丢刚才的改动
        PushHistory();
        _doc = FloorPlanDocument.CreateBlank();
        _doc.Name = "未命名户型";
        NormalizeWallHeights();
        NormalizeOpeningSizes();
        SyncDoorToneDefaultsFromDoc();
        SyncViewChecks();
        _filePath = null;
        _autoSavePath = null;              // 没名字：第一次改动时自动存成「未命名户型」方案
        CancelAutoSave();
        RefreshPlans();
        ClearSelection();
        _baseBitmap?.Dispose();
        _baseBitmap = null;
        BaseOpacitySlider.Value = 0.45;
        LoadBaseBitmap();           // 先铺一张底图兜底，选图阶段取消也有东西可描
        // 兜底底图会补 BaseImageScale，这一下不算用户改动，放到后面再记基线
        _lastSavedJson = _doc.ToJson();
        FitIfNeeded(force: true);
        RenderCanvas();

        // 新建户型直接从第一步「底图」开始：左侧切到底图页，底图自动沿用上次那张，
        // 不再弹文件选择框；想换图再点「导入底图…」。
        ShowPalette(BaseImagePalette);
        UpdateStatus(_baseBitmap is not null
            ? "已新建方案：改动后自动保存，已带上一次的底图，可以直接描墙"
            : "已新建方案：改动后自动保存，先导入一张底图，再开始描墙");
    }

    /// <summary>新建后还没落盘、也没改过任何东西：返回预览时不要把它当成一套新方案。</summary>
    public bool IsUntouchedNewPlan =>
        _filePath is null &&
        _autoSavePath is null &&
        string.Equals(_doc.ToJson(), _lastSavedJson, StringComparison.Ordinal);

    // ================= 底图 =================

    private async void OnImportBaseImage(object? s, PointerPressedEventArgs e)
        => await PickBaseImageAsync();

    /// <summary>弹出选图并把它当成描图底图；新建户型的自动引导也走这一条。</summary>
    private async Task PickBaseImageAsync()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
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
            _doc.UseRecentBaseImage = true;
            _doc.BaseImageVisible = true;
            _doc.BaseImageScale = _doc.Width / Math.Max(1, bmp.Width);
            _doc.BaseImageRotation = 0;
            _doc.BaseImageOffsetX = 0;
            _doc.BaseImageOffsetY = 0;
            FloorPlanBaseImageStore.Set(path);   // 记住这张：以后新建户型可以先从「上次的底图」取回
            BaseOpacitySlider.Value = Math.Clamp(_doc.BaseImageOpacity, 0.1, 1);
            SyncBaseControls();
            SyncBaseEye();
            RenderCanvas();
            UpdateStatus("底图已导入：先摆正（旋转 / 缩放），再做「尺寸比例校准」");
        }
        catch (Exception ex)
        {
            UpdateStatus($"导入失败：{ex.Message}");
        }
    }

// ================= AI 户型助手（侧边栏） =================

    private readonly FloorPlanJobStore _aiJobStore = FloorPlanJobStore.Default;
    private bool _aiBusy;
    private bool _aiRecoveryChecked;
    private bool _aiChatStarted;
    private CancellationTokenSource? _aiGenCts;
    private readonly List<Bitmap> _aiChatPreviews = new();

    private sealed class AiRunCard
    {
        private readonly FloorPlanEditorView _owner;
        private readonly AiFlowLoader _loader;
        private readonly StackPanel _steps = new() { Spacing = 7 };
        private readonly TextBlock _streamText;
        private readonly TextBlock _errorText;
        private readonly Button _cancelButton;
        private (Panel Indicator, TextBlock Text)? _active;
        private string _stream = "";

        public Border Bubble { get; }

        public AiRunCard(FloorPlanEditorView owner)
        {
            _owner = owner;
            _loader = new AiFlowLoader { Width = 164, Height = 48, HorizontalAlignment = HA.Center };
            _streamText = new TextBlock
            {
                FontSize = 11.5,
                LineHeight = 17,
                TextWrapping = TextWrapping.Wrap,
                IsVisible = false,
            };
            _streamText.Bind(TextBlock.ForegroundProperty, owner.GetResourceObservable("Text2Brush"));
            _errorText = new TextBlock
            {
                FontSize = 12,
                LineHeight = 18,
                TextWrapping = TextWrapping.Wrap,
                IsVisible = false,
            };
            _errorText.Bind(TextBlock.ForegroundProperty, owner.GetResourceObservable("DangerBrush"));

            _cancelButton = new Button
            {
                Content = "取消",
                Height = 30,
                FontSize = 12,
                HorizontalAlignment = HA.Left,
            };
            _cancelButton.Classes.Add("BtnGhost");
            _cancelButton.Click += (_, _) =>
            {
                _cancelButton.IsEnabled = false;
                _cancelButton.Content = "正在取消…";
                _owner._aiGenCts?.Cancel();
            };

            var content = new StackPanel { Spacing = 9 };
            content.Children.Add(_loader);
            content.Children.Add(_steps);
            content.Children.Add(_streamText);
            content.Children.Add(_errorText);
            content.Children.Add(_cancelButton);

            Bubble = new Border
            {
                HorizontalAlignment = HA.Left,
                MaxWidth = 286,
                CornerRadius = new CornerRadius(12, 12, 12, 4),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(11, 10, 11, 11),
                Child = content,
            };
            Bubble.Bind(Border.BackgroundProperty, owner.GetResourceObservable("SearchBgBrush"));
            Bubble.Bind(Border.BorderBrushProperty, owner.GetResourceObservable("LineBrush"));
        }

        public void Step(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            CompleteActive();

            var indicator = new Panel { Width = 12, Height = 12, VerticalAlignment = VA.Top, Margin = new Thickness(0, 3, 0, 0) };
            var spinner = new LoadingSpinner { Size = 11, HorizontalAlignment = HA.Center, VerticalAlignment = VA.Center };
            spinner.Bind(LoadingSpinner.StrokeProperty, _owner.GetResourceObservable("AccentBrush"));
            indicator.Children.Add(spinner);

            var label = new TextBlock
            {
                Text = text,
                FontSize = 12,
                LineHeight = 18,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VA.Center,
            };
            label.Bind(TextBlock.ForegroundProperty, _owner.GetResourceObservable("TextBrush"));

            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 7 };
            Grid.SetColumn(indicator, 0);
            Grid.SetColumn(label, 1);
            row.Children.Add(indicator);
            row.Children.Add(label);
            _steps.Children.Add(row);
            _active = (indicator, label);
            _owner.ScrollAiChatToEnd();
        }

        private void CompleteActive()
        {
            if (_active is not { } active) return;
            _active = null;
            active.Indicator.Children.Clear();
            var tick = new TextBlock
            {
                Text = "✓",
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                HorizontalAlignment = HA.Center,
                VerticalAlignment = VA.Center,
            };
            tick.Bind(TextBlock.ForegroundProperty, _owner.GetResourceObservable("AccentBrush"));
            active.Indicator.Children.Add(tick);
            active.Text.Bind(TextBlock.ForegroundProperty, _owner.GetResourceObservable("Text2Brush"));
        }

        private void FailActive()
        {
            if (_active is not { } active) return;
            _active = null;
            active.Indicator.Children.Clear();
            var mark = new TextBlock
            {
                Text = "!",
                FontSize = 12,
                FontWeight = FontWeight.Bold,
                HorizontalAlignment = HA.Center,
                VerticalAlignment = VA.Center,
            };
            mark.Bind(TextBlock.ForegroundProperty, _owner.GetResourceObservable("DangerBrush"));
            active.Indicator.Children.Add(mark);
            active.Text.Bind(TextBlock.ForegroundProperty, _owner.GetResourceObservable("DangerBrush"));
        }

        public void AppendStream(string piece)
        {
            if (string.IsNullOrEmpty(piece)) return;
            _stream += piece;
            var text = _stream.Trim();
            _streamText.Text = text;
            _streamText.IsVisible = text.Length > 0;
            _owner.ScrollAiChatToEnd();
        }

        public void CompleteAll()
        {
            CompleteActive();
            _loader.IsVisible = false;
            _cancelButton.IsVisible = false;
            _owner.ScrollAiChatToEnd();
        }

        public void MarkCanceled()
        {
            CompleteActive();
            _loader.IsVisible = false;
            _cancelButton.IsVisible = false;
            _errorText.Bind(TextBlock.ForegroundProperty, _owner.GetResourceObservable("Text2Brush"));
            _errorText.Text = "已取消";
            _errorText.IsVisible = true;
            _owner.ScrollAiChatToEnd();
        }

        public void Fail(string message)
        {
            FailActive();
            _loader.IsVisible = false;
            _cancelButton.IsVisible = false;
            _errorText.Text = string.IsNullOrWhiteSpace(message) ? "生成失败" : message;
            _errorText.IsVisible = true;
            _owner.ScrollAiChatToEnd();
        }
    }

    private void OnAiGenerateFloorPlan(object? s, PointerPressedEventArgs e)
    {
        e.Handled = true;
        // AI 对话改到 AI 小爱管家窗口里操作（两窗通信）：带上「3D Home」标签直接进入户型助手
        if (DataContext is MainViewModel vm) vm.OpenFloorPlanAiChat();
        else UpdateStatus("AI 小管家打不开：请返回后重新进入户型编辑器再试");
    }

    // ===== IFloorPlanAiHost：把编辑器里的方案交给 AI 小爱管家读写 =====

    FloorPlanDocument? IFloorPlanAiHost.CurrentDocument => _doc;

    string IFloorPlanAiHost.ApplyDraft(FloorPlanDraft draft) => ApplyAiDraftToCurrent(draft);

    /// <summary>AI 生成期间临时记下原方案，失败 / 取消时切回去；成功时清掉。</summary>
    private string? _aiGenPrevPlanPath;

    string IFloorPlanAiHost.BeginGeneratedPlan()
    {
        FlushAutoSave();     // 先把原方案的待写改动落盘，切走不丢
        _aiGenPrevPlanPath = _filePath;
        var name = UniquePlanName("AI 户型");
        var blank = FloorPlanDocument.CreateBlank();
        blank.Name = name;
        var path = blank.SaveAsPlan(name);
        LoadPlan(path);
        UpdateStatus("已新建方案，AI 正在识别户型图…");
        return path;
    }

    string? IFloorPlanAiHost.CompleteGeneratedPlan(string planPath, FloorPlanDraft draft)
    {
        if (!File.Exists(planPath)) return null;
        // 生成期间用户切到别处了：把新方案切回来再写结果
        if (!string.Equals(_filePath, planPath, StringComparison.OrdinalIgnoreCase)) LoadPlan(planPath);
        ApplyAiDraftToCurrent(draft);
        var want = string.IsNullOrWhiteSpace(draft.Name) ? "AI 户型" : draft.Name.Trim();
        if (want.Length > 24) want = want[..24];
        want = FloorPlanDocument.SanitizeFileName(want);
        // 新方案一开始的临时名（AI 户型 / AI 户型 2…）只在撞名时加序号；换成模型起的名字
        var target = want;
        var currentName = System.IO.Path.GetFileNameWithoutExtension(_filePath ?? "");
        for (var i = 2; !string.Equals(target, currentName, StringComparison.OrdinalIgnoreCase)
                        && File.Exists(FloorPlanDocument.PlanPath(target)); i++)
            target = $"{want} {i}";
        if (!string.Equals(target, currentName, StringComparison.OrdinalIgnoreCase))
            RenamePlanFileTo(target);
        _aiGenPrevPlanPath = null;
        RefreshPlans();
        UpdateStatus($"AI 户型已生成：{_doc.Name}");
        return _doc.Name;
    }

    void IFloorPlanAiHost.AbortGeneratedPlan(string planPath)
    {
        if (string.Equals(_filePath, planPath, StringComparison.OrdinalIgnoreCase))
        {
            // 当前就是刚建的空方案：删掉空文件并切回原方案
            CancelAutoSave();
            try { if (File.Exists(planPath)) File.Delete(planPath); } catch { /* 删不掉就留在列表里，不影响原方案 */ }
            var prev = _aiGenPrevPlanPath;
            _aiGenPrevPlanPath = null;
            if (!string.IsNullOrEmpty(prev) && File.Exists(prev)) LoadPlan(prev);
            else LoadDefaultPlan();
            RefreshPlans();
            UpdateStatus("AI 生成未完成，已回到原方案");
            return;
        }
        // 已经切到别的方案了：只把空的新方案删掉
        _aiGenPrevPlanPath = null;
        try { if (File.Exists(planPath)) File.Delete(planPath); } catch { /* 删不掉不影响当前方案 */ }
    }

    /// <summary>给新建的 AI 方案起一个不撞名的名字：AI 户型、AI 户型 2…</summary>
    private static string UniquePlanName(string baseName)
    {
        var name = baseName;
        for (var i = 2; File.Exists(FloorPlanDocument.PlanPath(name)); i++)
            name = $"{baseName} {i}";
        return name;
    }

    private void OnAiSidebarCollapseClick(object? s, PointerPressedEventArgs e)
    {
        e.Handled = true;
        HideAiSidebar();
    }

    private void OpenAiSidebar(bool welcome = true)
    {
        AiSidebar.IsVisible = true;
        if (AiGenTopChevron is not null) AiGenTopChevron.Data = Geo("FpChevronUp");
        if (welcome) EnsureAiWelcome();
    }

    private void HideAiSidebar()
    {
        AiSidebar.IsVisible = false;
        if (AiGenTopChevron is not null) AiGenTopChevron.Data = Geo("FpChevronDown");
    }

    private void EnsureAiWelcome()
    {
        if (AiChatStack.Children.Count > 0) return;
        AddAiActionMessage("发一张户型图，我来生成可编辑的户型；生成后可以直接在这里告诉我要怎么改。",
            ("选户型图", true, PickAiImageAsync));
    }

    private async void OnAiSidebarPickClick(object? s, RoutedEventArgs e) => await PickAiImageAsync();

    private async void OnAiSidebarSendClick(object? s, RoutedEventArgs e) => await SendAiSidebarInputAsync();

    private void OnAiSidebarNewClick(object? s, RoutedEventArgs e) => ResetAiChat();

    private void ResetAiChat()
    {
        if (_aiBusy) return;
        AiChatStack.Children.Clear();
        foreach (var bmp in _aiChatPreviews) bmp.Dispose();
        _aiChatPreviews.Clear();
        _aiChatStarted = false;
        EnsureAiWelcome();
        AiSidebarInput.Text = "";
        AiSidebarInput.Focus();
    }

    private async void OnAiSidebarInputKeyDown(object? s, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await SendAiSidebarInputAsync();
    }

    private bool EnsureAiReady(out string error)
    {
        error = "";
        if (!AiConfigStore.IsFeatureEnabled(AiFeatures.FloorPlanAi))
        {
            error = "「AI 生成户型」已在设置里关掉，打开后可以再用。";
            return false;
        }
        if (!AiConfigStore.IsConfigured)
        {
            error = "还没配置 AI 服务：请先到「设置 → AI 小爱管家」配置服务商和模型。";
            return false;
        }
        return true;
    }

    private bool EnsureAiVisionReady(out string error)
    {
        if (!EnsureAiReady(out error)) return false;
        var model = AiConfigStore.Current.Model;
        if (AiVision.Supports(model)) return true;
        error = $"当前模型「{model}」不支持图片识别，请换一个支持视觉的模型（如 deepseek-flash、qwen3-vl-plus）。";
        return false;
    }

    /// <summary>选一张户型图：先作为用户消息贴进对话，当前方案已有内容就先在对话里确认会另存为新方案。</summary>
    private async Task PickAiImageAsync()
    {
        if (_aiBusy) return;
        OpenAiSidebar();
        if (!EnsureAiVisionReady(out var error))
        {
            _aiChatStarted = true;
            AddAiAssistantMessage(error, isError: true);
            return;
        }
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择户型图",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("图片") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp", "*.webp"] }
            ]
        });
        var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (string.IsNullOrEmpty(path)) return;

        AiImage image;
        Bitmap preview;
        try
        {
            (image, preview) = AiImageCodec.Load(path);
        }
        catch (Exception ex)
        {
            _aiChatStarted = true;
            AddAiAssistantMessage($"图片打不开：{ex.Message}", isError: true);
            return;
        }

        _aiChatStarted = true;
        _aiChatPreviews.Add(preview);
        AddAiUserMessage("按这张户型图生成", preview);

        var hasContent = _doc.Walls.Count > 0 || _doc.Furniture.Count > 0 || _doc.Devices.Count > 0;
        if (hasContent)
        {
            AddAiActionMessage(
                $"当前方案「{_doc.Name}」已有内容：AI 生成的结果会另存为新方案并打开，不会改动当前方案。",
                ("取消", false, () => Task.CompletedTask),
                ("开始生成", true, () => RunAiGenerateAsync(image, path)));
        }
        else
        {
            await RunAiGenerateAsync(image, path);
        }
    }

    /// <summary>在侧边栏里跑一次识别生成：进度步骤逐条追加，成功 / 失败都在同一条消息里收尾。</summary>
    private async Task RunAiGenerateAsync(AiImage image, string path)
    {
        if (_aiBusy) return;
        try
        {
            _aiJobStore.Begin(path);
        }
        catch
        {
            /* 任务文件写不下去不拦本次生成，只是退出后没法恢复 */
        }

        _aiBusy = true;
        _aiGenCts = new CancellationTokenSource();
        SetAiSidebarBusy(true, "生成中");
        var card = AddAiRunCard();
        UpdateAiStatus("AI 正在识别户型图…");
        try
        {
            var result = await FloorPlanGenerator.GenerateAsync(
                image,
                progress => Dispatcher.UIThread.Post(() =>
                {
                    if (_aiBusy) card.Step(progress);
                }),
                _aiGenCts.Token,
                _aiJobStore,
                onDelta: text => Dispatcher.UIThread.Post(() => card.AppendStream(text)));

            if (result.Ok && !string.IsNullOrEmpty(result.PlanPath))
            {
                card.CompleteAll();
                LoadPlan(result.PlanPath);
                _aiJobStore.Clear();
                UpdateStatus($"AI 户型已生成：{result.PlanName}");
                AddAiAssistantMessage($"已生成并打开新方案「{result.PlanName}」。接下来可以直接告诉我怎么改，比如移动墙、加门改窗或改房间名。");
            }
            else if (string.Equals(result.Error, "已取消", StringComparison.Ordinal))
            {
                card.MarkCanceled();
                UpdateStatus("已取消 AI 生成");
                AddAiAssistantMessage("已取消本次生成。");
            }
            else
            {
                card.Fail(result.Error ?? "生成失败");
                UpdateStatus("AI 生成失败");
            }
        }
        catch (Exception ex)
        {
            card.Fail($"生成失败：{ex.Message}");
            UpdateStatus("AI 生成失败");
        }
        finally
        {
            _aiBusy = false;
            _aiGenCts?.Dispose();
            _aiGenCts = null;
            SetAiSidebarBusy(false, "就绪");
        }
    }

    /// <summary>把输入框里的话发给 AI，在当前户型上继续修改。</summary>
    private async Task SendAiSidebarInputAsync()
    {
        if (_aiBusy) return;
        var text = (AiSidebarInput.Text ?? "").Trim();
        if (text.Length == 0) return;
        OpenAiSidebar();
        _aiChatStarted = true;
        if (_doc.Walls.Count == 0)
        {
            AddAiUserMessage(text, null);
            AddAiAssistantMessage("当前方案还是空的，先发一张户型图或手动画墙后再让我改。", isError: true);
            return;
        }
        if (!EnsureAiReady(out var configError))
        {
            AddAiUserMessage(text, null);
            AddAiAssistantMessage(configError, isError: true);
            return;
        }
        AiSidebarInput.Text = "";
        AddAiUserMessage(text, null);
        await RunAiModifyAsync(text);
    }

    /// <summary>在当前户型上跑一次对话修改：校验通过后写回当前文档并保留撤销记录。</summary>
    private async Task RunAiModifyAsync(string instruction)
    {
        if (_aiBusy) return;
        _aiBusy = true;
        _aiGenCts = new CancellationTokenSource();
        SetAiSidebarBusy(true, "修改中");
        var card = AddAiRunCard();
        UpdateAiStatus("AI 正在理解修改要求…");
        try
        {
            var result = await FloorPlanGenerator.ModifyAsync(
                _doc,
                instruction,
                progress => Dispatcher.UIThread.Post(() =>
                {
                    if (_aiBusy) card.Step(progress);
                }),
                _aiGenCts.Token,
                onDelta: text => Dispatcher.UIThread.Post(() => card.AppendStream(text)));

            if (result.Ok && result.Draft is not null)
            {
                card.CompleteAll();
                var summary = ApplyAiDraftToCurrent(result.Draft);
                UpdateStatus("AI 已修改当前方案");
                AddAiAssistantMessage(summary);
            }
            else if (string.Equals(result.Error, "已取消", StringComparison.Ordinal))
            {
                card.MarkCanceled();
                UpdateStatus("已取消 AI 修改");
                AddAiAssistantMessage("已取消本次修改。");
            }
            else
            {
                card.Fail(result.Error ?? "修改失败");
                UpdateStatus("AI 修改失败");
            }
        }
        catch (Exception ex)
        {
            card.Fail($"修改失败：{ex.Message}");
            UpdateStatus("AI 修改失败");
        }
        finally
        {
            _aiBusy = false;
            _aiGenCts?.Dispose();
            _aiGenCts = null;
            SetAiSidebarBusy(false, "就绪");
        }
    }

    /// <summary>把 AI 改好的草稿写回当前方案：保留家具设备与方案名，可 Ctrl+Z 撤销。</summary>
    private string ApplyAiDraftToCurrent(FloorPlanDraft draft)
    {
        FlushAutoSave();
        PushHistory();
        var (removedFurniture, removedDevices) = draft.ApplyTo(_doc);
        NormalizeWallHeights();
        NormalizeOpeningSizes();
        TrimRoomAreasToInterior();
        SyncDoorToneDefaultsFromDoc();
        SyncViewChecks();
        ClearSelection();
        FitIfNeeded(force: true);
        BuildRoomList();
        RefreshObjectList(force: true);
        RenderCanvas();
        AutoSaveNow();

        var names = _doc.Rooms
            .Select(r => (r.Name ?? "").Trim())
            .Where(n => n.Length > 0)
            .Take(6)
            .ToList();
        var rooms = names.Count > 0
            ? $"{_doc.Rooms.Count} 个房间（{string.Join("、", names)}）"
            : $"{_doc.Rooms.Count} 个房间";
        var summary = $"已更新当前方案：{_doc.Walls.Count} 面墙、{rooms}。";
        if (removedFurniture + removedDevices > 0)
            summary += $"新户型范围外的 {removedFurniture + removedDevices} 件家具 / 设备已移除。";
        summary += $"家具和设备点位保持不动；不满意可以按 {PrimaryModifierName}+Z 撤销。";
        return summary;
    }

    private void UpdateAiStatus(string text)
    {
        if (AiSidebarStatus is not null) AiSidebarStatus.Text = text;
    }

    private void SetAiSidebarBusy(bool busy, string status)
    {
        UpdateAiStatus(status);
        if (AiSidebarInput is not null) AiSidebarInput.IsEnabled = !busy;
        if (AiSidebarSendBtn is not null) AiSidebarSendBtn.IsEnabled = !busy;
        if (AiSidebarPickBtn is not null) AiSidebarPickBtn.IsEnabled = !busy;
        if (AiSidebarNewBtn is not null) AiSidebarNewBtn.IsEnabled = !busy;
    }

    private AiRunCard AddAiRunCard()
    {
        var card = new AiRunCard(this);
        AiChatStack.Children.Add(card.Bubble);
        ScrollAiChatToEnd();
        return card;
    }

    private void AddAiUserMessage(string text, Bitmap? preview)
    {
        var stack = new StackPanel { Spacing = 6 };
        if (preview is not null)
        {
            var frame = new Border
            {
                CornerRadius = new CornerRadius(8),
                ClipToBounds = true,
                HorizontalAlignment = HA.Left,
                Child = new Image
                {
                    Source = preview,
                    Width = 232,
                    Height = 128,
                    Stretch = Stretch.UniformToFill,
                },
            };
            stack.Children.Add(frame);
        }
        if (!string.IsNullOrWhiteSpace(text))
        {
            stack.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = 12.5,
                LineHeight = 19,
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.White,
            });
        }

        var bubble = new Border
        {
            HorizontalAlignment = HA.Right,
            MaxWidth = 262,
            CornerRadius = new CornerRadius(12, 12, 4, 12),
            Padding = new Thickness(11, 9, 11, 9),
            Child = stack,
        };
        bubble.Bind(Border.BackgroundProperty, this.GetResourceObservable("MsgUserBgBrush"));
        AiChatStack.Children.Add(bubble);
        ScrollAiChatToEnd();
    }

    private void AddAiAssistantMessage(string text, bool isError = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var body = new AiMessageText
        {
            Text = text,
            BodyFontSize = 12.5,
            ForegroundResourceKey = isError ? "DangerBrush" : "TextBrush",
        };
        var bubble = new Border
        {
            HorizontalAlignment = HA.Left,
            MaxWidth = 286,
            CornerRadius = new CornerRadius(12, 12, 12, 4),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(11, 9, 11, 10),
            Child = body,
        };
        bubble.Bind(Border.BackgroundProperty, this.GetResourceObservable("SearchBgBrush"));
        bubble.Bind(Border.BorderBrushProperty, this.GetResourceObservable("LineBrush"));
        AiChatStack.Children.Add(bubble);
        ScrollAiChatToEnd();
    }

    private void AddAiActionMessage(string text, params (string Label, bool Primary, Func<Task> Action)[] actions)
    {
        var content = new StackPanel { Spacing = 9 };
        content.Children.Add(new AiMessageText { Text = text, BodyFontSize = 12.5 });
        var row = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8 };
        content.Children.Add(row);
        foreach (var act in actions)
        {
            var button = new Button
            {
                Content = act.Label,
                Height = 30,
                FontSize = 12,
                Padding = new Thickness(12, 0, 12, 0),
                MinWidth = 64,
            };
            button.Classes.Add(act.Primary ? "BtnPrimary" : "BtnGhost");
            var captured = act;
            button.Click += async (_, _) =>
            {
                row.IsVisible = false;
                await captured.Action();
            };
            row.Children.Add(button);
        }

        var bubble = new Border
        {
            HorizontalAlignment = HA.Left,
            MaxWidth = 286,
            CornerRadius = new CornerRadius(12, 12, 12, 4),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(11, 9, 11, 10),
            Child = content,
        };
        bubble.Bind(Border.BackgroundProperty, this.GetResourceObservable("SearchBgBrush"));
        bubble.Bind(Border.BorderBrushProperty, this.GetResourceObservable("LineBrush"));
        AiChatStack.Children.Add(bubble);
        ScrollAiChatToEnd();
    }

    private void ScrollAiChatToEnd()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (AiSidebar.IsVisible) AiChatScroll.ScrollToEnd();
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// 启动 / 进入编辑器时检查上次没走完的 AI 任务：
    /// 结果已拿到（方案文件或校验过的草稿还在）就直接恢复打开；只留着户型图的就问要不要继续生成。
    /// </summary>
    private Task CheckAiRecoveryAsync(bool force = false)
    {
        if (_aiBusy || (_aiRecoveryChecked && !force)) return Task.CompletedTask;
        _aiRecoveryChecked = true;
        var job = _aiJobStore.Load();
        if (job is null) return Task.CompletedTask;

        FloorPlanGenResult? recovered = null;
        try
        {
            recovered = FloorPlanGenerator.RecoverCompleted(_aiJobStore);
        }
        catch (Exception ex)
        {
            UpdateStatus($"恢复上次 AI 生成失败：{ex.Message}");
        }

        if (recovered is { Ok: true } && !string.IsNullOrEmpty(recovered.PlanPath))
        {
            var name = recovered.PlanName ?? "AI 户型";
            LoadPlan(recovered.PlanPath);
            _aiJobStore.Clear();
            UpdateStatus($"已恢复上次 AI 生成的方案：{name}");
            return Task.CompletedTask;
        }

        // 只留着户型图、还没拿到结果的旧任务：编辑器里不再弹 AI 对话，直接清掉，改由小爱管家重新发起
        _aiJobStore.Clear();
        return Task.CompletedTask;
    }

    private void LoadBaseBitmap()
    {
        _baseBitmap?.Dispose();
        _baseBitmap = null;
        var path = _doc.BaseImage;
        if (string.IsNullOrEmpty(path))
        {
            // 没自己的底图就沿用最近一次选过的那张，不用每次手动挑
            if (_doc.UseRecentBaseImage) LoadRecentBaseBitmap();
            BaseOpacitySlider.Value = Math.Clamp(_doc.BaseImageOpacity, 0.1, 1);
            SyncBaseControls();
            SyncBaseEye();
            return;
        }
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
        SyncBaseControls();
        SyncBaseEye();
    }

    /// <summary>加载「上次选过的底图」；首次使用按户型宽度铺满，之后保留用户校准过的比例。</summary>
    private bool LoadRecentBaseBitmap()
    {
        var path = FloorPlanBaseImageStore.LastPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
        try
        {
            var bmp = SKBitmap.Decode(path);
            if (bmp is null) return false;
            _baseBitmap = bmp;
            if (Math.Abs(_doc.BaseImageScale - 1) < 1e-9 && bmp.Width > 0)
                _doc.BaseImageScale = _doc.Width / bmp.Width;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void OnBaseOpacityChanged()
    {
        var changed = Math.Abs(_doc.BaseImageOpacity - BaseOpacitySlider.Value) > 1e-6;
        _doc.BaseImageOpacity = BaseOpacitySlider.Value;
        BaseOpacityLabel.Text = $"{(int)(_doc.BaseImageOpacity * 100)}%";
        RenderCanvas();
        if (changed) ScheduleAutoSave();   // 透明度也属于户型设置，拖完自动存
    }

    /// <summary>底图旋转按 45° 一档：显示和存档都对齐到整档，避免出现 -30.8° 这种半成品角度。</summary>
    private static int NormalizeBaseRotation(double deg)
        => (int)(Math.Round(deg / 45.0, MidpointRounding.AwayFromZero) * 45);

    /// <summary>
    /// 底图旋转 / 缩放文案对齐当前户型：缩放以「按户型宽度铺满」为 100%，
    /// 这样校准前后显示的比例不会跳。
    /// </summary>
    private void SyncBaseControls()
    {
        var rot = NormalizeBaseRotation(_doc.BaseImageRotation);
        if (Math.Abs(_doc.BaseImageRotation - rot) > 1e-9) _doc.BaseImageRotation = rot;
        BaseRotationLabel.Text = $"旋转 {rot}°";

        var fit = FitBaseScale();
        var zoom = fit > 0 ? Math.Clamp(Math.Round(_doc.BaseImageScale / fit * 100), 10, 300) : 100;
        BaseZoomLabel.Text = $"缩放 {zoom:0}%";
    }

    /// <summary>底图按户型宽度铺满时的比例（米 / 像素）。</summary>
    private double FitBaseScale()
        => _baseBitmap is null ? 0 : _doc.Width / Math.Max(1, _baseBitmap.Width);

    private void OnRotateBaseLeft(object? s, PointerPressedEventArgs e) => RotateBase(-45);

    private void OnRotateBaseRight(object? s, PointerPressedEventArgs e) => RotateBase(45);

    private void RotateBase(int delta)
    {
        if (_baseBitmap is null)
        {
            UpdateStatus("先导入底图再旋转");
            return;
        }

        var next = NormalizeBaseRotation(_doc.BaseImageRotation) + delta;
        // 角度是圆的：180° 和 -180° 是同一个方向，转到头就绕回去
        while (next > 180) next -= 360;
        while (next < -180) next += 360;
        if (next == NormalizeBaseRotation(_doc.BaseImageRotation)) return;

        PushHistory();
        _doc.BaseImageRotation = next;
        BaseRotationLabel.Text = $"旋转 {next}°";
        RenderCanvas();
        ScheduleAutoSave();
        UpdateStatus($"底图旋转 {next}°");
    }

    private void OnZoomBaseOut(object? s, PointerPressedEventArgs e) => ZoomBase(-10);

    private void OnZoomBaseIn(object? s, PointerPressedEventArgs e) => ZoomBase(10);

    private void ZoomBase(int deltaPercent)
    {
        if (_baseBitmap is null)
        {
            UpdateStatus("先导入底图再缩放");
            return;
        }
        var fit = FitBaseScale();
        if (fit <= 0) return;

        var pct = (int)Math.Round(_doc.BaseImageScale / fit * 100);
        var next = Math.Clamp(pct + deltaPercent, 10, 300);
        if (next == pct) return;

        var newScale = fit * next / 100.0;
        PushHistory();

        // 以图片中心为锚点缩放：连点加减，底图不会整体跑偏
        var cx = _doc.BaseImageOffsetX + _doc.BaseImageScale * _baseBitmap.Width / 2;
        var cy = _doc.BaseImageOffsetY + _doc.BaseImageScale * _baseBitmap.Height / 2;
        _doc.BaseImageScale = newScale;
        _doc.BaseImageOffsetX = cx - newScale * _baseBitmap.Width / 2;
        _doc.BaseImageOffsetY = cy - newScale * _baseBitmap.Height / 2;

        BaseZoomLabel.Text = $"缩放 {next}%";
        RenderCanvas();
        ScheduleAutoSave();
        UpdateStatus($"底图缩放 {next}%");
    }

    private void OnClearBaseImage(object? s, PointerPressedEventArgs e)
    {
        var hasCustom = !string.IsNullOrEmpty(_doc.BaseImage);
        if (!hasCustom && (!_doc.UseRecentBaseImage || _baseBitmap is null)) return;
        PushHistory();
        _baseBitmap?.Dispose();
        _baseBitmap = null;
        _doc.BaseImage = null;
        _doc.UseRecentBaseImage = false;
        _doc.BaseImageVisible = true;
        SyncBaseEye();
        BaseOpacitySlider.Value = Math.Clamp(_doc.BaseImageOpacity, 0.1, 1);
        SyncBaseControls();
        RenderCanvas();
        UpdateStatus("底图已清除");
    }

    /// <summary>一键换回最近一次选过的那张底图（清掉当前户型自己导入的）。</summary>
    private void OnUseRecentBaseImage(object? s, PointerPressedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(FloorPlanBaseImageStore.LastPath) ||
            !File.Exists(FloorPlanBaseImageStore.LastPath))
        {
            UpdateStatus("还没导入过底图：先点「导入底图…」选一张，之后就会记住它");
            return;
        }

        PushHistory();
        _doc.BaseImage = null;
        _doc.UseRecentBaseImage = true;
        _doc.BaseImageVisible = true;
        _doc.BaseImageScale = 1;      // 重新按户型宽度铺满
        _doc.BaseImageRotation = 0;
        _doc.BaseImageOffsetX = 0;
        _doc.BaseImageOffsetY = 0;
        LoadBaseBitmap();
        RenderCanvas();
        UpdateStatus("已换回上次用的那张底图");
    }

    // ================= 户型设置 =================

    /// <summary>点标题栏上的铅笔图标：直接弹出改名输入框。</summary>
    private async void OnRenameDocPressed(object? s, PointerPressedEventArgs e)
    {
        e.Handled = true;
        var oldName = _doc.Name;
        var input = await PromptAsync("重命名户型", "户型名称",
            string.IsNullOrWhiteSpace(oldName) ? "新户型" : oldName);
        if (input is null) return;
        var name = input.Trim();
        if (name.Length == 0 || name == oldName) return;
        PushHistory();
        _doc.Name = name;
        if (!RenamePlanFileTo(name))
        {
            _doc.Name = oldName;   // 名字没改成：标题跟着回滚，别和下拉里的方案名对不上
            UpdateGuide();
            return;
        }
        MarkPropsDirty();
        UpdateGuide();
        UpdateStatus($"已重命名为「{_doc.Name}」");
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
        var w = Num(_doc.Width * 1000, 1000, 200000, 50, "0");
        var d = Num(_doc.Depth * 1000, 1000, 200000, 50, "0");
        var ok = new Button { Content = "确定", Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HA.Right };

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = "名称", Foreground = BrushOf("Text2Brush","#99A1B3") });
        panel.Children.Add(name);
        panel.Children.Add(new TextBlock { Text = "副标题", Foreground = BrushOf("Text2Brush","#99A1B3") });
        panel.Children.Add(subtitle);
        panel.Children.Add(new TextBlock { Text = "宽度（毫米）", Foreground = BrushOf("Text2Brush","#99A1B3") });
        panel.Children.Add(w);
        panel.Children.Add(new TextBlock { Text = "深度（毫米）", Foreground = BrushOf("Text2Brush","#99A1B3") });
        panel.Children.Add(d);
        panel.Children.Add(ok);
        dlg.Content = panel;
        ok.Click += (_, _) =>
        {
            var oldName = _doc.Name;
            var newName = (name.Text ?? "").Trim();
            if (newName.Length == 0) newName = oldName;   // 名字留空就当没改
            PushHistory();
            _doc.Name = newName;
            if (!RenamePlanFileTo(newName))
            {
                _doc.Name = oldName;
                return;   // 留在弹窗里，换个名字再点确定
            }
            _doc.Subtitle = subtitle.Text ?? "";
            _doc.Width = (double)(w.Value ?? (decimal)(_doc.Width * 1000)) / 1000.0;
            _doc.Depth = (double)(d.Value ?? (decimal)(_doc.Depth * 1000)) / 1000.0;
            FitIfNeeded(force: true);
            RenderCanvas();
            UpdateGuide();
            dlg.Close();
        };
        if (HostWindow is { } host) dlg.Show(host);
    }

    // ================= 撤销 / 重做 =================

    private void OnUndo(object? s, PointerPressedEventArgs e) => Undo();
    private void OnRedo(object? s, PointerPressedEventArgs e) => Redo();

    /// <summary>历史栈为空时把撤销 / 重做按钮置灰禁用，避免点了没反应。</summary>
    private void UpdateHistoryButtons()
    {
        UndoBtn.IsEnabled = _undoStack.Count > 0;
        RedoBtn.IsEnabled = _redoStack.Count > 0;
    }

    private void PushHistory(string? snapshot = null)
    {
        _undoStack.Add(snapshot ?? _doc.ToJson());
        if (_undoStack.Count > 60) _undoStack.RemoveAt(0);
        _redoStack.Clear();
        if (_drag != DragMode.None) _dragTouched = true;
        UpdateHistoryButtons();
        ScheduleAutoSave();   // 每次改动都排一次自动保存
    }

    private void Undo()
    {
        if (_undoStack.Count == 0) return;
        _nudgeSessionKey = null;
        _redoStack.Add(_doc.ToJson());
        _doc = FloorPlanDocument.FromJson(_undoStack[^1]);
        _undoStack.RemoveAt(_undoStack.Count - 1);
        NormalizeWallHeights();
        NormalizeOpeningSizes();
        SyncDoorToneDefaultsFromDoc();
        SyncViewChecks();
        HealPlanFileName();   // 撤销 / 重做可能把名字退回去：文件名跟着回到同一个名字
        ClearSelection();
        BuildRoomList();
        LoadBaseBitmap();
        var chainBack = StepBackWallChainAfterUndo();
        RenderCanvas();
        UpdateHistoryButtons();
        ScheduleAutoSave();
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
        _nudgeSessionKey = null;
        _undoStack.Add(_doc.ToJson());
        _doc = FloorPlanDocument.FromJson(_redoStack[^1]);
        _redoStack.RemoveAt(_redoStack.Count - 1);
        NormalizeWallHeights();
        NormalizeOpeningSizes();
        SyncDoorToneDefaultsFromDoc();
        SyncViewChecks();
        HealPlanFileName();   // 重做把名字改回去时，文件名也跟着对齐
        ClearSelection();
        BuildRoomList();
        LoadBaseBitmap();
        RenderCanvas();
        UpdateHistoryButtons();
        ScheduleAutoSave();
        UpdateStatus("已重做");
    }

    private TopLevel? _keyHookTop;

    /// <summary>
    /// 把按键处理挂到窗口的隧道阶段兜底：点击工具栏 / 弹窗关掉后焦点可能跑出编辑器
    /// （macOS 上尤其明显），这时冒泡的 OnKeyDown 根本收不到；焦点本来就在编辑器里时
    /// 隧道阶段直接放行，照旧走 OnKeyDown，不会重复触发。
    /// </summary>
    private void HookWindowKeyDown()
    {
        AttachedToVisualTree += (_, _) =>
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null || ReferenceEquals(top, _keyHookTop)) return;
            _keyHookTop?.RemoveHandler(InputElement.KeyDownEvent, OnTopLevelKeyDown);
            _keyHookTop = top;
            top.AddHandler(InputElement.KeyDownEvent, OnTopLevelKeyDown, RoutingStrategies.Tunnel);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _keyHookTop?.RemoveHandler(InputElement.KeyDownEvent, OnTopLevelKeyDown);
            _keyHookTop = null;
        };
    }

    private void OnTopLevelKeyDown(object? sender, KeyEventArgs e)
    {
        if (!IsVisible || !IsEffectivelyVisible) return;
        // 编辑器的弹窗开着时按键归弹窗自己处理（回车确认 / Esc 取消 / 输入文字）
        if (InputDialog.IsOpen || PanelPropDialog.IsOpen) return;
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        // 焦点在编辑器子树里（含输入框）：交给常规冒泡的 OnKeyDown，那边会按是否在打字区分
        if (focused is Visual visual && (ReferenceEquals(visual, this) || this.IsVisualAncestorOf(visual))) return;
        if (focused is TextBox or NumericUpDown or ComboBox) return;
        HandleEditorKey(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (HandleEditorKey(e)) return;
        base.OnKeyDown(e);
    }

    private bool HandleEditorKey(KeyEventArgs e)
    {
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        var typing = focused is TextBox or NumericUpDown or ComboBox;

        if (!typing)
        {
            // 方向键微调：选中什么挪什么（家具 / 控制器 / 房间名 / 房间 / 区域 / 墙 / 门窗，底图拖动模式下挪底图）
            if (IsArrowKey(e.Key) && TryNudgeSelection(e.Key, e.KeyModifiers))
            {
                e.Handled = true;
                return true;
            }

            if (HasPrimaryModifier(e.KeyModifiers))
            {
                // 主修饰键 + Shift + Z 与主修饰键 + Y 都算重做（Windows 是 Ctrl，macOS 是 Cmd）
                if (e.Key == Key.Z && e.KeyModifiers.HasFlag(KeyModifiers.Shift))
                {
                    Redo();
                    e.Handled = true;
                    return true;
                }
                if (e.Key == Key.Z)
                {
                    Undo();
                    e.Handled = true;
                    return true;
                }
                if (e.Key == Key.Y)
                {
                    Redo();
                    e.Handled = true;
                    return true;
                }
                if (e.Key == Key.C)
                {
                    CopySelection();
                    e.Handled = true;
                    return true;
                }
                if (e.Key == Key.V)
                {
                    PasteClipboard();
                    e.Handled = true;
                    return true;
                }
                if (e.Key == Key.D)
                {
                    DuplicateSelection();
                    e.Handled = true;
                    return true;
                }
                if (e.Key == Key.A)
                {
                    SelectAllItems();
                    e.Handled = true;
                    return true;
                }
                if (e.Key == Key.S)
                {
                    SaveCurrent();
                    e.Handled = true;
                    return true;
                }
                if (e.Key is Key.D0 or Key.NumPad0)
                {
                    ResetViewToFit();
                    e.Handled = true;
                    return true;
                }
            }
            if (e.Key is Key.OemPlus or Key.Add)
            {
                ZoomBy(1.25);
                e.Handled = true;
                return true;
            }
            if (e.Key is Key.OemMinus or Key.Subtract)
            {
                ZoomBy(1 / 1.25);
                e.Handled = true;
                return true;
            }
        }
        if (e.Key == Key.Escape && _tool is "furniture" or "device" or "door" or "roomarea")
        {
            // 选好家具/设备还没放：Esc 直接退出放置状态，画布不再跟着鼠标飘预览
            _pointerMeters = null;
            SelectTool("select");
            RenderCanvas();
            e.Handled = true;
            return true;
        }
        if (e.Key == Key.Escape && _drag == DragMode.DrawDoor)
        {
            _doorDragWall = null;
            _drag = DragMode.None;
            RenderCanvas();
            e.Handled = true;
            return true;
        }
        if (e.Key == Key.Escape && _wallChain)
        {
            EndWallChain();
            e.Handled = true;
            return true;
        }
        if (e.Key == Key.R && !HasPrimaryModifier(e.KeyModifiers) && !typing)
        {
            // 输入框里按 R 是打字，不抢
            if (_tool == "furniture" && _furnitureChosen)
            {
                _placeFlipped = !_placeFlipped;
                RenderCanvas();
                UpdateStatus(_placeFlipped
                    ? "放置朝向：反面（宽深不变，再按 R 翻回正面）"
                    : "放置朝向：正面（宽深不变）");
                e.Handled = true;
                return true;
            }
            if (_selection is { Type: "furniture", Index: var rotIndex }
                && rotIndex >= 0 && rotIndex < _doc.Furniture.Count)
            {
                var target = _doc.Furniture[rotIndex];
                MarkPropsDirty();
                target.Flipped = !target.Flipped;
                BuildProps();
                RenderCanvas();
                UpdateStatus(target.Flipped
                    ? "家具已翻到反面；宽深没有变化"
                    : "家具已翻回正面；宽深没有变化");
                e.Handled = true;
                return true;
            }
        }
        // macOS 键盘上的 delete 键发的是 Backspace（前向删除才是 Delete），两个都认
        var deletePressed = e.Key == Key.Delete || (IsMacPlatform && e.Key == Key.Back);
        if (deletePressed && _selected.Count > 0 && !typing)
        {
            var count = _selected.Count;
            PushHistory();
            var removed = DeleteSelectedItems();
            ClearSelection();
            RefreshObjectList();
            RenderCanvas();
            UpdateStatus(count > 1 ? $"已删除 {removed} 项" : "已删除");
            e.Handled = true;
            return true;
        }
        return false;
    }

    private static bool IsArrowKey(Key key) =>
        key is Key.Left or Key.Right or Key.Up or Key.Down;

    private static string NudgeStatusText(double step) =>
        $"已微调 {step * 100:0.##} cm（Shift 1 cm · {PrimaryModifierName} 50 cm）";

    /// <summary>
    /// 方向键微调选中项：家具 / 控制器 / 房间名 / 房间多边形 / 房间区域 / 墙体 / 门窗，
    /// 没选中时在「拖动底图」工具下挪底图。方向键 5 cm、Shift 1 cm、Ctrl / Cmd 50 cm；
    /// 连续按同一组对象并进同一步撤销。
    /// </summary>
    private bool TryNudgeSelection(Key key, KeyModifiers mods)
    {
        if (_drag != DragMode.None) return false;
        var step = mods.HasFlag(KeyModifiers.Shift) ? 0.01
            : HasPrimaryModifier(mods) ? 0.5 : 0.05;
        var (dx, dy) = key switch
        {
            Key.Left => (-step, 0.0),
            Key.Right => (step, 0.0),
            Key.Up => (0.0, -step),
            Key.Down => (0.0, step),
            _ => (0.0, 0.0)
        };
        if (dx == 0 && dy == 0) return false;

        // 没选中东西：底图拖动工具下，方向键挪底图
        if (_selected.Count == 0)
        {
            if (_tool != "movebase") return false;
            const string baseSig = "base|movebase";
            var nowBase = DateTime.UtcNow;
            var continuingBase = string.Equals(_nudgeSessionKey, baseSig, StringComparison.Ordinal)
                                 && (nowBase - _nudgeLastAt).TotalMilliseconds < 900;
            if (!continuingBase)
            {
                PushHistory();
                _nudgeSessionKey = baseSig;
            }
            _nudgeLastAt = nowBase;
            _doc.BaseImageOffsetX = Math.Round(_doc.BaseImageOffsetX + dx, 3);
            _doc.BaseImageOffsetY = Math.Round(_doc.BaseImageOffsetY + dy, 3);
            RenderCanvas();
            ScheduleAutoSave();
            UpdateStatus(NudgeStatusText(step));
            return true;
        }

        PruneSelection();
        var items = _selected.ToList();
        if (items.Count == 0) return false;

        var sig = _tool + "|" + string.Join(",", items.Select(s => $"{s.Type}{s.Index}"));
        var now = DateTime.UtcNow;
        var continuing = string.Equals(_nudgeSessionKey, sig, StringComparison.Ordinal)
                         && (now - _nudgeLastAt).TotalMilliseconds < 900;
        var snapshot = continuing ? null : _doc.ToJson();
        var pushed = false;
        var changed = false;
        var hint = "";

        void Commit()
        {
            if (pushed) return;
            pushed = true;
            _nudgeSessionKey = sig;
            if (!continuing) PushHistory(snapshot);
        }

        foreach (var item in items)
        {
            if (!SelectionAlive(item)) continue;
            switch (item.Type)
            {
                case "furniture" or "device" or "label" or "room":
                {
                    var orig = SnapshotItem(item);
                    if (orig.Length < 2) break;
                    Commit();
                    ApplyItemDelta(item.Type, item.Index, orig, dx, dy);
                    changed = true;
                    break;
                }
                case "area" when item.Index >= 0 && item.Index < _doc.RoomAreas.Count:
                {
                    var area = _doc.RoomAreas[item.Index];
                    var orig = ClonePoints(AreaPolygon(area));
                    if (orig.Count < 3) break;
                    var moved = orig.Select(q => new FloorPlanDocument.PointDto(
                        Math.Round(q.X + dx, 3), Math.Round(q.Y + dy, 3))).ToList();
                    if (!IsPolygonInsideInterior(moved))
                    {
                        hint = "房间区域已经贴到围墙边，再挪就出界了";
                        break;
                    }
                    Commit();
                    SetAreaPolygon(area, moved);
                    changed = true;
                    break;
                }
                case "wall" when item.Index >= 0 && item.Index < _doc.Walls.Count:
                {
                    var wall = _doc.Walls[item.Index];
                    var offset = wall.AlongX ? dy : dx;
                    if (Math.Abs(offset) < 1e-9)
                    {
                        hint = "墙体只沿垂直于墙面的方向微调";
                        break;
                    }
                    var drag = BuildWallDrag(item.Index);
                    if (!ApplyWallMove(drag, offset))
                    {
                        hint = "墙再挪就会把相连的墙挤塌，已停在原地";
                        break;
                    }
                    Commit();
                    changed = true;
                    break;
                }
                case "opening" when _selOpeningWall is { } ow && _selOpening is { } op:
                {
                    var delta = ow.AlongX ? dx : dy;
                    if (Math.Abs(delta) < 1e-9)
                    {
                        hint = "门窗只沿墙面方向微调";
                        break;
                    }
                    var lo = Math.Min(op.From, op.To);
                    var width = Math.Abs(op.To - op.From);
                    var from = ClampOpeningSpan(ow, op, lo + delta, width);
                    if (Math.Abs(from - lo) < 5e-4)
                    {
                        hint = "门窗已经顶到墙头或旁边的门窗，挪不动了";
                        break;
                    }
                    Commit();
                    var keepOrder = op.From <= op.To;
                    op.From = Math.Round(keepOrder ? from : from + width, 3);
                    op.To = Math.Round(keepOrder ? from + width : from, 3);
                    AfterOpeningEdited(op, widthChanged: false);
                    changed = true;
                    break;
                }
            }
        }

        if (changed)
        {
            _nudgeLastAt = now;
            RenderCanvas();
            ScheduleNudgePropsRefresh();
            ScheduleAutoSave();
            UpdateStatus(NudgeStatusText(step));
            return true;
        }
        if (hint.Length > 0)
        {
            UpdateStatus(hint);
            return true;
        }
        return false;
    }

    /// <summary>微调停手后再重建属性面板：连续按键期间不反复拆装控件。</summary>
    private void ScheduleNudgePropsRefresh()
    {
        _nudgePropsRefresh?.Dispose();
        _nudgePropsRefresh = DispatcherTimer.RunOnce(() =>
        {
            _nudgePropsRefresh = null;
            if (_drag == DragMode.None) BuildProps();
        }, TimeSpan.FromMilliseconds(160));
    }

    // ================= 常用快捷键：复制 / 粘贴 / 全选 =================

    private string ItemIdOf((string Type, int Index) item) => item.Type switch
    {
        "furniture" when item.Index >= 0 && item.Index < _doc.Furniture.Count => _doc.Furniture[item.Index].Id,
        "device" when item.Index >= 0 && item.Index < _doc.Devices.Count => _doc.Devices[item.Index].Id,
        "label" when item.Index >= 0 && item.Index < _doc.RoomLabels.Count => _doc.RoomLabels[item.Index].Id,
        _ => ""
    };

    private void CopySelection()
    {
        PruneSelection();
        _objectClipboard.Clear();
        foreach (var item in _selected)
        {
            if (item.Type is not ("furniture" or "device" or "label")) continue;
            var id = ItemIdOf(item);
            if (string.IsNullOrEmpty(id)) continue;
            _objectClipboard.Add((item.Type, id, item.Index));
        }
        UpdateStatus(_objectClipboard.Count > 0
            ? $"已复制 {_objectClipboard.Count} 项（{PrimaryModifierName}+V 粘贴）"
            : "当前没有可复制的项（家具 / 控制器 / 房间名）");
    }

    private void PasteClipboard()
    {
        if (_objectClipboard.Count == 0)
        {
            UpdateStatus($"剪贴板是空的：先选中再按 {PrimaryModifierName}+C");
            return;
        }
        var sources = new List<(string Type, int Index)>();
        foreach (var (type, id, fallbackIndex) in _objectClipboard)
        {
            var idx = type switch
            {
                "furniture" => _doc.Furniture.FindIndex(f => string.Equals(f.Id, id, StringComparison.Ordinal)),
                "device" => _doc.Devices.FindIndex(d => string.Equals(d.Id, id, StringComparison.Ordinal)),
                "label" => _doc.RoomLabels.FindIndex(l => string.Equals(l.Id, id, StringComparison.Ordinal)),
                _ => -1
            };
            if (idx < 0) idx = fallbackIndex;   // 没 Id 的老对象按原下标兜底
            var alive = type switch
            {
                "furniture" => idx >= 0 && idx < _doc.Furniture.Count
                               && (string.IsNullOrEmpty(id) || _doc.Furniture[idx].Id == id),
                "device" => idx >= 0 && idx < _doc.Devices.Count
                            && (string.IsNullOrEmpty(id) || _doc.Devices[idx].Id == id),
                "label" => idx >= 0 && idx < _doc.RoomLabels.Count
                           && (string.IsNullOrEmpty(id) || _doc.RoomLabels[idx].Id == id),
                _ => false
            };
            if (alive) sources.Add((type, idx));
        }
        if (sources.Count == 0)
        {
            UpdateStatus("复制的对象已经不在方案里了");
            return;
        }
        DuplicateSources(sources, 0.2, "已粘贴");
    }

    private void DuplicateSelection()
    {
        PruneSelection();
        var sources = _selected.Where(s => s.Type is "furniture" or "device" or "label").ToList();
        if (sources.Count == 0)
        {
            UpdateStatus("当前选中的对象不能复制（支持家具 / 控制器 / 房间名）");
            return;
        }
        DuplicateSources(sources, 0.2, "已复制");
    }

    /// <summary>复制若干项并往右下错开一点，复制品立刻成为新的选中项。</summary>
    private void DuplicateSources(List<(string Type, int Index)> sources, double offset, string verb)
    {
        // 控制器挂在被选中的家具上时，家具复制会把它一起带走，不用再单独复制一遍
        var furnIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in sources)
            if (s.Type == "furniture" && s.Index >= 0 && s.Index < _doc.Furniture.Count
                && !string.IsNullOrEmpty(_doc.Furniture[s.Index].Id))
                furnIds.Add(_doc.Furniture[s.Index].Id);
        if (furnIds.Count > 0)
        {
            sources = sources.Where(s => !(s.Type == "device"
                                           && s.Index >= 0 && s.Index < _doc.Devices.Count
                                           && _doc.Devices[s.Index].HostFurnitureId is { Length: > 0 } hid
                                           && furnIds.Contains(hid))).ToList();
        }

        // 复制整组时给复制品分配一套新的分组 Id，别和原件混在同一组里
        Dictionary<string, string>? groupMap = null;
        var groupIds = sources
            .Where(s => s.Type == "furniture" && s.Index >= 0 && s.Index < _doc.Furniture.Count)
            .Select(s => (_doc.Furniture[s.Index].GroupId ?? "").Trim())
            .Where(g => g.Length > 0)
            .GroupBy(g => g, StringComparer.Ordinal)
            .Where(g => g.Count() >= 2)
            .Select(g => g.Key)
            .ToList();
        if (groupIds.Count > 0)
        {
            groupMap = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var gid in groupIds) groupMap[gid] = _doc.NewFurnitureGroupId();
        }

        var created = new List<(string Type, int Index)>();
        string? snapshot = null;
        foreach (var s in sources)
        {
            if (!SelectionAlive(s)) continue;
            snapshot ??= _doc.ToJson();
            var dup = DuplicateItemCore(s, groupMap);
            if (dup == s) continue;
            if (offset != 0)
            {
                var orig = SnapshotItem(dup);
                if (orig.Length >= 2) ApplyItemDelta(dup.Type, dup.Index, orig, offset, offset);
            }
            created.Add(dup);
        }
        if (created.Count == 0)
        {
            UpdateStatus("当前选中的对象不能复制");
            return;
        }
        PushHistory(snapshot);
        _selected.Clear();
        _selected.AddRange(created);
        _selPrimary = _selected.Count == 1 ? _selected[0] : null;
        _nudgeSessionKey = null;
        BuildProps();
        RefreshObjectList();
        RenderCanvas();
        ScheduleAutoSave();
        UpdateStatus($"{verb} {created.Count} 项（偏移 20 cm）");
    }

    private void SelectAllItems()
    {
        _selection = null;
        _selOpeningWall = null;
        _selOpening = null;
        _nudgeSessionKey = null;
        if (_showFurnitureLayer)
            for (var i = 0; i < _doc.Furniture.Count; i++) _selected.Add(("furniture", i));
        if (_showDeviceLayer)
            for (var i = 0; i < _doc.Devices.Count; i++) _selected.Add(("device", i));
        if (_showLabelLayer)
            for (var i = 0; i < _doc.RoomLabels.Count; i++) _selected.Add(("label", i));
        _selPrimary = _selected.Count == 1 ? _selected[0] : null;
        BuildProps();
        RefreshObjectList();
        RenderCanvas();
        UpdateStatus(_selected.Count > 0 ? $"已全选 {_selected.Count} 项" : "画布上没有可选对象");
    }

    // ================= 视图与坐标 =================

    private Point PixelToMeters(Point p) => new((p.X - _pan.X) / _scale, (p.Y - _pan.Y) / _scale);

    private static double Snap(double v) => Math.Round(v * 10) / 10;

    /// <summary>
    /// 连续画墙的落点吸附：只吸「已有墙的端点 / 横纵墙交叉点 / 本链起点」，
    /// 容差按屏幕像素算；吸不到就原样返回鼠标点——点哪里就从哪里画。
    /// <paramref name="snapped"/> 表示这个落点是不是吸到已有墙上去的。
    /// </summary>
    private Point SnapChainPoint(Point m, out bool snapped)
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
        snapped = Math.Abs(best.X - m.X) > 1e-6 || Math.Abs(best.Y - m.Y) > 1e-6;
        return best;
    }

    /// <summary>
    /// 斜向落点是否要拆成转角：普通落点偏离主线不足 22 屏幕像素时只取投影点，
    /// 不再另外补一小段垂直墙——否则画完就会看到"多出来一截"。
    /// 吸到已有墙上的落点本身就是对方的墙角 / 墙线，只要两段都够长就按转角落，保证严丝合缝。
    /// </summary>
    private (Point End, bool Corner) ChainEndpoint(Point target, bool snapped)
    {
        var dx = target.X - _wallLast.X;
        var dy = target.Y - _wallLast.Y;
        var along = Math.Abs(dx) >= Math.Abs(dy);
        var minor = Math.Min(Math.Abs(dx), Math.Abs(dy));
        var end = along ? new Point(target.X, _wallLast.Y) : new Point(_wallLast.X, target.Y);
        return (end, snapped ? minor >= 0.05 : minor * _scale > 22);
    }

    /// <summary>从链上当前点向目标点落一段墙：保持横平竖直，明显斜向的目标才拆成 L 形两段。</summary>
    private void CommitWallTo(Point target, bool snapped)
    {
        var dx = target.X - _wallLast.X;
        var dy = target.Y - _wallLast.Y;
        if (Math.Abs(dx) < 0.05 && Math.Abs(dy) < 0.05)
        {
            EndWallChain();
            return;
        }
        PushHistory();
        var (end, corner) = ChainEndpoint(target, snapped);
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
        NormalizeWallNetwork();
        // 交叉处收掉冒头后，链尾跟着落到真实的墙端点上，下一段不会从空中起笔
        _wallLast = SnapChainTail(_wallLast);
        if (_wallChainPath.Count > 0) _wallChainPath[^1] = _wallLast;
        ClearSelection();
        RenderCanvas();
        UpdateStatus("已落一段墙");
    }

    /// <summary>
    /// 链尾落到真实的墙端点上：先看 12 cm 内最近的端点；
    /// 冒头刚被收掉时墙端会退到接头处，这时再认同一条线上 30 cm 内最近的端点。
    /// </summary>
    private Point SnapChainTail(Point p)
    {
        var best = NearestWallEndpoint(p, 0.12);
        if (Math.Abs(best.X - p.X) > 1e-6 || Math.Abs(best.Y - p.Y) > 1e-6) return best;

        var bestD = 0.30;
        foreach (var w in _doc.Walls)
        {
            var (a, b) = WallEnds(w);
            foreach (var q in new[] { a, b })
            {
                var sameLine = w.AlongX ? Math.Abs(q.Y - p.Y) < 0.02 : Math.Abs(q.X - p.X) < 0.02;
                if (!sameLine) continue;
                var d = Math.Sqrt((q.X - p.X) * (q.X - p.X) + (q.Y - p.Y) * (q.Y - p.Y));
                if (d >= bestD) continue;
                bestD = d;
                best = q;
            }
        }
        return best;
    }

    /// <summary>层高的默认值：取值与 3D 样张（ZiJing C2）的剖切高度一致。</summary>
    private const double DefaultWallHeight = 1.05;

    /// <summary>当前方案的层高：读档时按第一面墙统一，编辑器里不再单独提供修改入口。</summary>
    private double _wallHeight = DefaultWallHeight;

    /// <summary>
    /// 把当前方案的每一段墙都压到同一个层高。老文件里每面墙可能各存各的高度，
    /// 以第一面墙为准统一，避免同一个方案里出现高低墙。
    /// </summary>
    private void NormalizeWallHeights()
    {
        var h = _doc.Walls.Count > 0 ? _doc.Walls[0].Height : _doc.WallHeight;
        if (h < 0.4 || h > 8)
        {
            h = DefaultWallHeight;
        }

        _wallHeight = h;
        _doc.WallHeight = h;
        foreach (var w in _doc.Walls) w.Height = h;
        NormalizeCabinetHeights();
        // 老方案里家具常常正好摆在墙中线上：2D 看不出来，3D 里就是半个墙厚的穿模
        var nudged = false;
        foreach (var f in _doc.Furniture)
        {
            nudged |= PushFurnitureOutOfWalls(f);
        }
        if (nudged)
        {
            ScheduleAutoSave();
        }
    }

    /// <summary>到顶柜：衣柜、书架、餐边柜、鞋柜这类应该贴着层高的柜子，高度不做 2 米出头的死数字。</summary>
    private static bool IsFullHeightCabinet(string? kind) => FloorPlanDocument.IsFullHeightCabinet(kind);

    /// <summary>
    /// 到顶柜的高度对齐层高。老方案里衣柜存的是 2.0、书架 2.1，层高只有 1.05 时
    /// 会顶出墙一大截，3D 里就是一根竖着的白柱子 —— 柜子没做进墙里，看着像渲染错乱。
    /// </summary>
    private void NormalizeCabinetHeights()
    {
        var h = Math.Round(_wallHeight, 2);
        var changed = false;
        foreach (var f in _doc.Furniture)
        {
            if (!IsFullHeightCabinet(f.Kind))
            {
                continue;
            }

            // 餐边柜、鞋柜的定义就是做到顶：矮过层高也一律拉回来；
            // 衣柜、书架仍只压不拉，尊重手动改矮过的柜子
            var stretch = f.Kind is nameof(FurnitureKind.Sideboard) or nameof(FurnitureKind.ShoeCabinet);
            if (f.H > h + 0.005 || (stretch && Math.Abs(f.H - h) > 0.005))
            {
                f.H = h;
                changed = true;
            }

            // 到顶柜从地面起：离地高度不为 0 的话柜子会悬空
            if (f.Z > 0.005)
            {
                f.Z = 0;
                changed = true;
            }
        }

        // 打开老方案时这里会真的改到数据，顺手落盘一次，别让 2D 和 3D 各存一份高度
        if (changed)
        {
            ScheduleAutoSave();
        }
    }

    /// <summary>
    /// 老方案里可能存着比类型上限还宽的门窗（早期可以随便拖），
    /// 打开/撤销时把门居中收到 1.2m 内；窗户不设上限，多宽的洞口都保留。
    /// </summary>
    private void NormalizeOpeningSizes()
    {
        foreach (var wall in _doc.Walls)
        {
            var lo = Math.Min(wall.From, wall.To);
            var hi = Math.Max(wall.From, wall.To);
            foreach (var op in wall.Openings)
            {
                // 老方案只有 Kind：读档时把大门 / 室内门 / 窗户的大类补上，之后同步只认同类
                op.Category ??= op.ResolveCategory();
                var isWin = string.Equals(op.Kind, "Window", StringComparison.OrdinalIgnoreCase);
                // 老方案没写窗型：按窗台标高回推，压到 0 的窗户就是落地窗
                if (isWin)
                {
                    op.WindowStyle ??= op.ResolveWindowStyle();
                    continue;   // 窗户不限宽，只受墙长约束
                }
                const double limit = 1.2;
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
                Height = _wallHeight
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
                Height = _wallHeight
            });
        }
    }

    private void EndWallChain()
    {
        if (!_wallChain) return;
        _wallChain = false;
        _wallChainPath.Clear();
        // 收笔时再收一次口：把这一段越过头多出来的小冒头切掉、同线墙并起来
        NormalizeWallNetwork();
        var rooms = SyncAutoRooms();
        RenderCanvas();
        UpdateStatus(rooms > 0
            ? $"本段墙体已结束，按墙围出 {rooms} 块地面；再单击可开始新的一段"
            : "本段墙体已结束；再单击可开始新的一段");
    }

    /// <summary>回到本链起点：点下去就把轮廓收口，并结束这一段。</summary>
    private void CloseWallChain()
    {
        if (!_wallChain) return;
        PushHistory();
        if (Math.Abs(_wallLast.X - _wallChainStart.X) + Math.Abs(_wallLast.Y - _wallChainStart.Y) >= 0.05)
            AddWallSegment(_wallLast, _wallChainStart);
        NormalizeWallNetwork();
        _wallChain = false;
        _wallChainPath.Clear();
        ClearSelection();
        var rooms = SyncAutoRooms();
        RenderCanvas();
        UpdateStatus(rooms > 0
            ? $"轮廓已闭合，按墙围出 {rooms} 块地面"
            : "轮廓已闭合；再单击可开始新的一段");
    }

    /// <summary>落点是否已经吸回本链起点（吸附过就是精确相等）。</summary>
    private bool NearChainStart(Point p) =>
        Math.Abs(p.X - _wallChainStart.X) < 0.02 && Math.Abs(p.Y - _wallChainStart.Y) < 0.02;

    /// <summary>
    /// 墙体画完后按围出来的封闭区域分房间：已经有房间覆盖的区域跳过，
    /// 手动删掉的自动房间也记在案上不再补回来。
    /// </summary>
    private int SyncAutoRooms()
    {
        var regions = FloorPlanDocument.WallEnclosedRegions(_doc.Walls);
        if (regions.Count == 0) return 0;
        var added = 0;
        foreach (var region in regions)
        {
            if (region.Length < 3) continue;
            var probe = RepresentativePoint(region);
            var key = $"{Math.Round(probe.X, 1):0.0}|{Math.Round(probe.Y, 1):0.0}";
            if (_autoRoomSuppressed.Contains(key)) continue;
            if (_doc.Rooms.Any(r => r.Polygon.Count >= 3 && PointInPolygon(probe, r.Polygon))) continue;

            var n = _doc.Rooms.Count + 1;
            var room = new FloorPlanDocument.RoomDto
            {
                Id = $"auto_{DateTime.Now:HHmmss}_{n}",
                // 内部只当地面区域用：不显示名字、不参与任何房间交互
                Name = "",
                ShowLabel = false,
                Pattern = "Wood",
                // 所有区域同一个地面色，铺出来是整片连续地面，看不出「分了几个房间」
                FloorColor = FloorColors[0]
            };
            room.Polygon.AddRange(region.Select(p => new FloorPlanDocument.PointDto(Math.Round(p.X, 3), Math.Round(p.Y, 3))));
            _doc.Rooms.Add(room);
            added++;
        }

        return added;
    }

    /// <summary>房间名落点：拖进来时记的位置优先，老房间仍用区域重心。</summary>
    private static Point RoomLabelPoint(FloorPlanDocument.RoomDto room) =>
        room.LabelX is { } x && room.LabelY is { } y
            ? new Point(x, y)
            : RepresentativePoint(room.Polygon);

    /// <summary>多边形里的一个代表点：优先面积重心，落在凹口外时退回外接框中心 / 顶点均值。</summary>
    private static Point RepresentativePoint(IReadOnlyList<FloorPlanDocument.PointDto> poly)
    {
        double a = 0, cx = 0, cy = 0;
        for (var i = 0; i < poly.Count; i++)
        {
            var p = poly[i];
            var q = poly[(i + 1) % poly.Count];
            var cross = p.X * q.Y - q.X * p.Y;
            a += cross;
            cx += (p.X + q.X) * cross;
            cy += (p.Y + q.Y) * cross;
        }

        if (Math.Abs(a) > 1e-6)
        {
            var c = new Point(cx / (3 * a), cy / (3 * a));
            if (PointInPolygon(c, poly)) return c;
        }

        var center = new Point((poly.Min(p => p.X) + poly.Max(p => p.X)) / 2,
            (poly.Min(p => p.Y) + poly.Max(p => p.Y)) / 2);
        if (PointInPolygon(center, poly)) return center;
        return new Point(poly.Average(p => p.X), poly.Average(p => p.Y));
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

                    // 只是端点相碰、而且这个点上还挂着垂直墙：这是 T / 十字接口，不能把两段共线墙并回去，
                    // 否则刚在交叉处切开的节点又会被抹平，端点就再也拉不动了。
                    var shared = double.NaN;
                    if (Math.Abs(bhi - alo) < 0.005) shared = alo;
                    else if (Math.Abs(ahi - blo) < 0.005) shared = ahi;
                    if (!double.IsNaN(shared))
                    {
                        var jx = a.AlongX ? shared : a.At;
                        var jy = a.AlongX ? a.At : shared;
                        if (HasPerpendicularWallAt(jx, jy, a, b)) continue;
                    }

                    a.From = Math.Min(alo, blo);
                    a.To = Math.Max(ahi, bhi);
                    a.At = Math.Round((a.At + b.At) / 2, 3);
                    a.Thickness = Math.Max(a.Thickness, b.Thickness);
                    a.Height = _wallHeight;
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

    /// <summary>
    /// 墙体网络的收口：先把垂直相交的墙在交点处切开（T 形 / 十字都变成共享端点），
    /// 再把同线相接或重叠的墙并成一段，最后收掉越过接头的小冒头。
    /// 切开后再并共线墙时，接口上的垂直墙会被保留。
    /// 门洞跨过切点时宁可这一刀不切，避免把一扇门切成两半。
    /// </summary>
    private int NormalizeWallNetwork()
    {
        DropDegenerateWalls();
        var split = SplitWallIntersections();
        var merged = MergeWalls();
        var stubs = TrimWallStubs();
        // 冒头收掉后，接口两侧可能又变成可以直接并起来的共线墙
        if (stubs > 0) merged += MergeWalls();
        DropDegenerateWalls();
        return split + merged + stubs;
    }

    /// <summary>
    /// 收掉交叉处多出来的「冒头」：一段很短、一头挂在接头上、另一头悬空，
    /// 而接头另一侧正好有同线墙体接过去的墙段——这是画墙 / 拖端点时越过接头多戳出来的一小截。
    /// 成心做的短墙（另一侧没有同线墙接续）不动，带门窗洞口的也不动。
    /// </summary>
    private int TrimWallStubs()
    {
        const double maxStub = 0.25;
        var trimmed = 0;
        for (var i = _doc.Walls.Count - 1; i >= 0; i--)
        {
            var w = _doc.Walls[i];
            if (Math.Abs(w.To - w.From) > maxStub) continue;
            if (w.Openings.Count > 0) continue;
            var (a, b) = WallEnds(w);
            var aJoined = IsWallPointJoined(w, a);
            var bJoined = IsWallPointJoined(w, b);
            if (aJoined == bJoined) continue;   // 两头都接头或两头都悬空：不是冒头
            if (!HasCollinearEndAt(w, aJoined ? a : b)) continue;
            _doc.Walls.RemoveAt(i);
            trimmed++;
        }
        return trimmed;
    }

    /// <summary>这个点上有没有别的墙接过来：端点重合，或者另一方向的墙身正好穿过。</summary>
    private bool IsWallPointJoined(FloorPlanDocument.WallDto self, Point p)
    {
        foreach (var w in _doc.Walls)
        {
            if (ReferenceEquals(w, self)) continue;
            var (s, e) = WallEnds(w);
            if (NearPoint(s, p) || NearPoint(e, p)) return true;
            var lo = Math.Min(w.From, w.To);
            var hi = Math.Max(w.From, w.To);
            var perp = w.AlongX ? Math.Abs(p.Y - w.At) : Math.Abs(p.X - w.At);
            var along = w.AlongX ? p.X : p.Y;
            if (perp < 0.02 && along >= lo - 0.02 && along <= hi + 0.02) return true;
        }
        return false;
    }

    /// <summary>p 点上有没有一段和 w 同线的别的墙收在这一点：说明这截是越过接头继续出去的。</summary>
    private bool HasCollinearEndAt(FloorPlanDocument.WallDto w, Point p)
    {
        foreach (var other in _doc.Walls)
        {
            if (ReferenceEquals(other, w) || other.AlongX != w.AlongX) continue;
            if (Math.Abs(other.At - w.At) > 0.02) continue;
            var (s, e) = WallEnds(other);
            if (NearPoint(s, p) || NearPoint(e, p)) return true;
        }
        return false;
    }

    /// <summary>这个交点（米）上有没有除了 a、b 以外的垂直墙端点。</summary>
    private bool HasPerpendicularWallAt(double x, double y,
        FloorPlanDocument.WallDto a, FloorPlanDocument.WallDto b)
    {
        var p = new Point(x, y);
        foreach (var w in _doc.Walls)
        {
            if (ReferenceEquals(w, a) || ReferenceEquals(w, b)) continue;
            if (w.AlongX == a.AlongX) continue;
            var (s, e) = WallEnds(w);
            if (NearPoint(s, p) || NearPoint(e, p)) return true;
        }
        return false;
    }

    /// <summary>把所有垂直墙的交叉点收集起来，一次性切分。返回新增的墙段数。</summary>
    private int SplitWallIntersections()
    {
        var cuts = new Dictionary<FloorPlanDocument.WallDto, List<double>>();
        void AddCut(FloorPlanDocument.WallDto w, double at)
        {
            if (!cuts.TryGetValue(w, out var list)) cuts[w] = list = new List<double>();
            list.Add(at);
        }

        for (var i = 0; i < _doc.Walls.Count; i++)
        {
            var a = _doc.Walls[i];
            for (var j = i + 1; j < _doc.Walls.Count; j++)
            {
                var b = _doc.Walls[j];
                if (a.AlongX == b.AlongX) continue;
                var h = a.AlongX ? a : b;
                var v = a.AlongX ? b : a;
                var hlo = Math.Min(h.From, h.To);
                var hhi = Math.Max(h.From, h.To);
                var vlo = Math.Min(v.From, v.To);
                var vhi = Math.Max(v.From, v.To);
                if (v.At < hlo - 0.015 || v.At > hhi + 0.015) continue;
                if (h.At < vlo - 0.015 || h.At > vhi + 0.015) continue;

                // 已经顶在端点上就不切；只有真的穿进墙身才需要一刀。
                if (v.At > hlo + 0.02 && v.At < hhi - 0.02) AddCut(h, v.At);
                if (h.At > vlo + 0.02 && h.At < vhi - 0.02) AddCut(v, h.At);
            }
        }

        if (cuts.Count == 0) return 0;

        var rebuilt = new List<FloorPlanDocument.WallDto>(_doc.Walls.Count + cuts.Count);
        var added = 0;
        foreach (var wall in _doc.Walls)
        {
            if (!cuts.TryGetValue(wall, out var list))
            {
                rebuilt.Add(wall);
                continue;
            }

            var parts = SplitWallAt(wall, list);
            if (parts.Count <= 1)
            {
                rebuilt.Add(wall);
                continue;
            }
            rebuilt.AddRange(parts);
            added += parts.Count - 1;
        }

        _doc.Walls.Clear();
        _doc.Walls.AddRange(rebuilt);
        return added;
    }

    /// <summary>
    /// 按若干坐标切一段墙。切口落在门洞里就跳过；两边不足 10 cm 的短尾巴直接收掉，
    /// 这样拖过头一点也会自动停在交叉处，不会留一截小尾巴。
    /// </summary>
    private List<FloorPlanDocument.WallDto> SplitWallAt(
        FloorPlanDocument.WallDto wall, List<double> rawCuts)
    {
        var lo = Math.Min(wall.From, wall.To);
        var hi = Math.Max(wall.From, wall.To);
        var valid = rawCuts
            .Where(c => c > lo + 0.02 && c < hi - 0.02)
            .Where(c => !wall.Openings.Any(op =>
            {
                var of = Math.Min(op.From, op.To);
                var ot = Math.Max(op.From, op.To);
                return c > of + 0.01 && c < ot - 0.01;
            }))
            .Select(c => Math.Round(c, 3))
            .Distinct()
            .OrderBy(c => c)
            .ToList();
        if (valid.Count == 0) return new List<FloorPlanDocument.WallDto> { wall };

        var bounds = new List<double> { lo };
        bounds.AddRange(valid);
        bounds.Add(hi);

        var parts = new List<FloorPlanDocument.WallDto>(bounds.Count - 1);
        var reversed = wall.From > wall.To;
        for (var i = 0; i < bounds.Count - 1; i++)
        {
            var a = bounds[i];
            var b = bounds[i + 1];
            if (b - a < 0.01) continue;
            // 收口：只收两端不足 10 cm 的小尾巴，中间段再短也是结构的一部分。
            if ((i == 0 || i == bounds.Count - 2) && b - a < 0.10) continue;

            var seg = new FloorPlanDocument.WallDto
            {
                AlongX = wall.AlongX,
                At = wall.At,
                Thickness = wall.Thickness,
                Height = wall.Height,
                Material = wall.Material,
                From = reversed ? b : a,
                To = reversed ? a : b
            };

            foreach (var op in wall.Openings)
            {
                var of = Math.Min(op.From, op.To);
                var ot = Math.Max(op.From, op.To);
                if (of < a - 0.001 || ot > b + 0.001) continue;
                seg.Openings.Add(new FloorPlanDocument.OpeningDto
                {
                    From = reversed ? op.To : op.From,
                    To = reversed ? op.From : op.To,
                    Sill = op.Sill,
                    Top = op.Top,
                    Kind = op.Kind,
                    HingeAtEnd = reversed ? !op.HingeAtEnd : op.HingeAtEnd,
                    Side = op.Side,
                    WindowStyle = op.WindowStyle,
                    Category = op.Category,
                    HasCurtain = op.HasCurtain,
                    CurtainFullWall = op.CurtainFullWall,
                    Tone = op.Tone
                });
            }

            parts.Add(seg);
        }

        return parts.Count >= 2 ? parts : new List<FloorPlanDocument.WallDto> { wall };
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
            // 飘窗挑出墙面：挑出去的那段也算进内容范围，适应窗口时不会被裁掉
            foreach (var op in w.Openings)
            {
                if (!string.Equals(op.Kind, "Window", StringComparison.OrdinalIgnoreCase)) continue;
                if (op.ResolveWindowStyle() != FloorPlanDocument.OpeningDto.WindowStyleBay) continue;
                var d = FloorPlanDocument.OpeningDto.BayDepth;
                var lo = Math.Min(op.From, op.To);
                var hi = Math.Max(op.From, op.To);
                if (w.AlongX) { Ext(lo, w.At - d); Ext(hi, w.At + d); }
                else { Ext(w.At - d, lo); Ext(w.At + d, hi); }
            }
        }
        foreach (var f in _doc.Furniture) { Ext(f.X, f.Y); Ext(f.X + f.W, f.Y + f.D); }
        foreach (var dv in _doc.Devices) { Ext(dv.X - 1, dv.Y - 1); Ext(dv.X + 1, dv.Y + 1); }
        // 始终并入户型声明边界
        Ext(_doc.MinX, _doc.MinY);
        Ext(_doc.MinX + _doc.Width, _doc.MinY + _doc.Depth);
        return (x0, y0, x1, y1);
    }

    /// <summary>
    /// 按当前画布尺寸把户型居中铺满。返回是否真的出了这一帧：
    /// 画布还没布局完（改窗 / 刚上屏）时什么都不做，等下一帧或 SizeChanged 再来。
    /// </summary>
    private bool FitIfNeeded(bool force = false)
    {
        if (!force && _fitted) return false;
        var b = CanvasHost.Bounds;
        if (b.Width < 10 || b.Height < 10) return false;
        ResetPanVisual();   // 重新定位前丢掉未提交的平移
        var (x0, y0, x1, y1) = ContentBounds();
        var pad = 1.2;
        var w = Math.Max(1, x1 - x0) + pad * 2;
        var h = Math.Max(1, y1 - y0) + pad * 2;
        _scale = Math.Clamp(Math.Min(b.Width / w, b.Height / h), 15, 220);
        _pan = new Point(
            (b.Width - w * _scale) / 2 - (x0 - pad) * _scale,
            (b.Height - h * _scale) / 2 - (y0 - pad) * _scale);
        _defaultScale = _scale;
        _fitted = true;
        _userAdjustedView = false;   // 已经是默认视图，之后改窗继续跟着居中
        RefreshZoomLabel();
        RenderCanvas();
        return true;
    }

    /// <summary>
    /// 页面露出来时收拾画布：布局还没跑完就等下一帧再试；用户没动过视图，
    /// 或者当前机位已经把户型甩出屏幕（看着就是一片空白）时，重新居中适应窗口。
    /// </summary>
    private void EnsureViewReady(int attempt = 0)
    {
        var b = CanvasHost.Bounds;
        if (b.Width < 10 || b.Height < 10)
        {
            // Loaded 早于首次布局，这时候出图会被跳过；贴到布局后再来一次，别停在空白帧上
            if (attempt < 8)
                Dispatcher.UIThread.Post(() => EnsureViewReady(attempt + 1), DispatcherPriority.Loaded);
            return;
        }
        if (!_userAdjustedView || !ViewShowsContent())
        {
            FitIfNeeded(force: true);
            return;
        }
        RenderCanvas();
    }

    /// <summary>当前机位里还能看到户型吗：完全甩出去就是一片空白，得重新居中。</summary>
    private bool ViewShowsContent()
    {
        var b = CanvasHost.Bounds;
        if (b.Width < 10 || b.Height < 10) return false;
        if (!(_scale > 0) || double.IsNaN(_scale) || double.IsInfinity(_scale)) return false;
        var (x0, y0, x1, y1) = ContentBounds();
        var left = _pan.X + x0 * _scale;
        var top = _pan.Y + y0 * _scale;
        var right = _pan.X + x1 * _scale;
        var bottom = _pan.Y + y1 * _scale;
        var visibleW = Math.Max(0, Math.Min(b.Width, right) - Math.Max(0, left));
        var visibleH = Math.Max(0, Math.Min(b.Height, bottom) - Math.Max(0, top));
        // 画面上至少露出 50×50 像素的户型才算看得见，否则和空白没区别
        return visibleW * visibleH >= 2500;
    }

    // ---------- 画布缩放 ----------

    private void OnZoomIn(object? s, PointerPressedEventArgs e) => ZoomBy(1.25);

    private void OnZoomOut(object? s, PointerPressedEventArgs e) => ZoomBy(1 / 1.25);

    /// <summary>一键恢复默认：缩放和平移都回到「适应窗口」的初始视图。</summary>
    private void OnZoomReset(object? s, PointerPressedEventArgs e) => ResetViewToFit();

    private void ResetViewToFit()
    {
        _fitted = false;
        FitIfNeeded(force: true);
        UpdateStatus("视图已恢复默认（适应窗口）");
    }

    /// <summary>按按钮缩放：以画布中心为锚点放大 / 缩小，和滚轮缩放手感一致。</summary>
    private void ZoomBy(double factor)
    {
        var b = CanvasHost.Bounds;
        if (b.Width < 10 || b.Height < 10) return;
        ResetPanVisual();
        var center = new Point(b.Width / 2, b.Height / 2);
        var before = PixelToMeters(center);
        _scale = Math.Clamp(_scale * factor, 15, 400);
        _pan = new Point(center.X - before.X * _scale, center.Y - before.Y * _scale);
        _userAdjustedView = true;
        RefreshZoomLabel();
        RenderCanvas();
    }

    /// <summary>百分比按「默认视图」算 100%，放大缩小一眼能看出偏了多少。</summary>
    private void RefreshZoomLabel()
    {
        if (ZoomPercentText is null) return;
        var pct = _defaultScale > 1 ? _scale / _defaultScale * 100 : 100;
        ZoomPercentText.Text = $"{pct:0}%";
    }

    // ================= 画布渲染 =================

    // ---------- 主题刷子（属性面板跟随明暗主题） ----------

    private IBrush BrushOf(string key, string fallback)
    {
        // 必须带具体主题去查：Avalonia 11.3 不带 ThemeVariant 的 TryFindResource 只按
        // ThemeVariant.Default 找，Dark / Light 主题字典里的键一个都命中不了，代码里建的
        // 控件就会全部落到深色兜底值上——浅色主题下白字压白卡，看不见。
        var variant = ThemeStore.CurrentVariant;
        if (this.TryFindResource(key, variant, out var local) && local is IBrush lb) return lb;
        if (Application.Current is { } app && app.TryGetResource(key, variant, out var global) && global is IBrush gb) return gb;
        return new SolidColorBrush(Color.Parse(fallback));
    }

    /// <summary>从页面资源里取一枚图标几何（24 网格、已居中）。</summary>
    private Geometry? Geo(string key)
        => this.TryFindResource(key, out var local) && local is Geometry g ? g : null;

    /// <summary>按图标规范造线稿图标：24 网格、1.8 描边，只整体缩放到目标尺寸，不再单独改线宽。</summary>
    private Control Icon(string key, double size, IBrush stroke) => new Viewbox
    {
        Width = size,
        Height = size,
        VerticalAlignment = VA.Center,
        Child = new Avalonia.Controls.Shapes.Path
        {
            Data = Geo(key),
            Width = 24,
            Height = 24,
            Stretch = Stretch.None,
            Stroke = stroke,
            StrokeThickness = 1.8,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            Fill = null
        }
    };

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
        SKColor OpeningWindow,
        SKColor Divider);

    private static readonly CanvasPalette DarkPalette = new(
        new SKColor(0x15, 0x18, 0x24),      // 画布地面：收蓝后的淡蓝灰底
        new SKColor(0x8F, 0x9B, 0xFF, 0x10),
        new SKColor(0x8F, 0x9B, 0xFF, 0x1C),
        new SKColor(0x8F, 0x9B, 0xFF, 0x38),
        new SKColor(0x3A, 0x42, 0x70),
        new SKColor(0x8F, 0x9B, 0xFF, 0x3D),
        new SKColor(0x6F, 0x7C, 0xFF, 0x50),
        new SKColor(0xB4, 0xBC, 0xE6, 0x50),
        new SKColor(0x2A, 0x31, 0x50),
        new SKColor(0x17, 0x1C, 0x38),
        new SKColor(0x30, 0x3A, 0x5E, 0xE6),
        new SKColor(0x8F, 0x9B, 0xFF, 0x55),
        new SKColor(0xC9, 0xCF, 0xFF, 0xB4),
        new SKColor(0x77, 0x81, 0xB4, 0xF0),
        new SKColor(0xA7, 0x8B, 0xFF, 0xFF),
        new SKColor(0xFF, 0xFF, 0xFF, 0x88),
        new SKColor(0x10, 0x14, 0x2A),      // 设备字形：深字压在亮色设备底上
        new SKColor(0xD6, 0xDA, 0xFF, 0xFA),
        new SKColor(0xD5, 0x7B, 0xFF),      // 选中框：亮紫，和蓝紫家具拉开
        new SKColor(0x7C, 0x8C, 0xFF, 0xB4),
        new SKColor(0xB4, 0xBC, 0xE6, 0xD0),
        new SKColor(0x8F, 0x9B, 0xFF),      // 门：淡蓝紫
        new SKColor(0x5B, 0x7C, 0xFA),      // 窗：蓝紫
        new SKColor(0x6E, 0x78, 0xC8, 0xC8)); // 房间虚线分界：比墙淡一档的蓝紫

    private static readonly CanvasPalette LightPalette = new(
        new SKColor(0xEF, 0xF0, 0xF6),      // 画布地面：淡蓝灰
        new SKColor(0x3F, 0x46, 0x80, 0x0E),
        new SKColor(0x3F, 0x46, 0x80, 0x16),
        new SKColor(0x3F, 0x46, 0x80, 0x2E),
        new SKColor(0xB9, 0xBE, 0xDC),
        new SKColor(0x5A, 0x62, 0xA0, 0x33),
        new SKColor(0x87, 0x92, 0xE0, 0x66),
        new SKColor(0x4A, 0x52, 0x80, 0x44),
        new SKColor(0xC9, 0xCD, 0xE4),
        new SKColor(0x4A, 0x50, 0x78),
        new SKColor(0xFF, 0xFF, 0xFF, 0xF0),
        new SKColor(0x6B, 0x74, 0xA8, 0x50),
        new SKColor(0x2A, 0x31, 0x50, 0xCC),
        new SKColor(0x9D, 0xA7, 0xD3, 0xFF),   // 关：提亮一档，深字压得住（浅色下不能再用深底配深字）
        new SKColor(0xA4, 0x97, 0xFF, 0xFF),   // 开：亮紫底，和深色主题一样走「亮底深字」
        new SKColor(0xFF, 0xFF, 0xFF, 0xEE),
        new SKColor(0x1A, 0x1F, 0x3D),
        new SKColor(0x2A, 0x31, 0x50, 0xE6),
        new SKColor(0x7C, 0x3A, 0xED),      // 选中框：深紫
        new SKColor(0x4F, 0x6B, 0xE0, 0xB4),
        new SKColor(0x4A, 0x50, 0x78, 0xCC),
        new SKColor(0x4B, 0x5B, 0xD0),      // 门：深蓝紫
        new SKColor(0x3E, 0x5F, 0xE0),      // 窗：蓝紫
        new SKColor(0x6B, 0x74, 0xB8, 0xB4)); // 房间虚线分界：浅色主题加深，压在浅地板上也看得清

    private CanvasPalette Palette =>
        Application.Current?.ActualThemeVariant == ThemeVariant.Light ? LightPalette : DarkPalette;

    // ---------- 画布渲染 ----------

    private DispatcherTimer? _renderTimer;

    /// <summary>滚轮 / 拖动期间的合并渲染：16ms 内的连续事件只画一帧，缩放平移不再卡顿。</summary>
    private void RequestRender()
    {
        // 中键平移中画面由 RenderTransform 跟手，不再排队全量重绘；停手由 CommitPanVisual 补帧
        if (_drag == DragMode.Pan) return;
        ScheduleLivePreview();
        if (_renderTimer is { IsEnabled: true }) return;
        if (_renderTimer is null)
        {
            _renderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _renderTimer.Tick += (_, _) =>
            {
                _renderTimer?.Stop();
                // 平移中这一帧作废：位移由 RenderTransform 负责，重绘会和视觉偏移叠成双份
                if (_drag == DragMode.Pan) return;
                RenderCanvas();
            };
        }
        _renderTimer.Start();
    }

    // ---------- 中键平移：画面跟手，停手再补真内容 ----------

    /// <summary>一次最多拖出这么远（逻辑像素）就把位移并回真实坐标补一帧，避免边缘露太多背景。</summary>
    private const double PanCommitDistance = 160;

    /// <summary>停手这么久补一帧：松手前露出的边缘也能补齐。</summary>
    private static readonly TimeSpan PanCommitIdle = TimeSpan.FromMilliseconds(140);

    /// <summary>拖动只改变换：UI 线程零绘制，鼠标移到哪画面就到哪。</summary>
    private void PanVisualFollow(double dx, double dy)
    {
        _panVisual = new Point(_panVisual.X + dx, _panVisual.Y + dy);
        _panTransform.X = _panVisual.X;
        _panTransform.Y = _panVisual.Y;

        if (Math.Abs(_panVisual.X) >= PanCommitDistance || Math.Abs(_panVisual.Y) >= PanCommitDistance)
        {
            CommitPanVisual();
            return;
        }

        if (_panCommitTimer is null)
        {
            _panCommitTimer = new DispatcherTimer { Interval = PanCommitIdle };
            _panCommitTimer.Tick += (_, _) => CommitPanVisual();
        }
        _panCommitTimer.Stop();
        _panCommitTimer.Start();
    }

    /// <summary>把视觉位移并回 _pan 并重画一帧：画面位置不变，拖出来的边缘补上内容。</summary>
    private void CommitPanVisual()
    {
        _panCommitTimer?.Stop();
        if (_panVisual.X == 0 && _panVisual.Y == 0) return;
        ResetPanVisual();
        RenderCanvas();
    }

    /// <summary>丢掉未提交的视觉位移（不重绘）：接下来会按新的 _pan 重新出图。</summary>
    private void ResetPanVisual()
    {
        _panCommitTimer?.Stop();
        _panVisual = default;
        _panTransform.X = 0;
        _panTransform.Y = 0;
    }

    /// <summary>离开页面时释放画布帧缓存（表面 + 两张轮换位图），不留给 GC 慢慢收。</summary>
    private void ReleaseFrameCache()
    {
        ResetPanVisual();
        EditorImage.Source = null;
        _frameSurface?.Dispose();
        _frameSurface = null;
        _framePixelWidth = 0;
        _framePixelHeight = 0;
        foreach (var b in _frameBitmaps) b?.Dispose();
        _frameBitmaps[0] = null;
        _frameBitmaps[1] = null;
        _frameBitmapIndex = 0;
    }

    /// <summary>外层收起户型工作区时调用：画布大图先还掉，下次显示按新尺寸重画。</summary>
    public void ReleaseViewCache() => ReleaseFrameCache();

    /// <summary>重新露出来时按当前尺寸补一帧（缓存被释放过 / 切页回来都走这里）。</summary>
    public void RefreshView() => EnsureViewReady();

    private void RenderCanvas()
    {
        // 平移中任何被动重绘都先丢掉未提交的视觉位移：否则旧偏移 + 新画面会叠成双份
        if (_drag == DragMode.Pan && (_panVisual.X != 0 || _panVisual.Y != 0)) ResetPanVisual();
        // 选中项已经失效（下标越界）时先摘掉再画，避免一帧没画完整就抛异常、画面停住不刷新
        if (_selection is { } staleSel && !SelectionAlive(staleSel)) _selection = null;
        if (_selected.Count > 1) PruneSelection();
        RefreshDoorColorButtons();
        RefreshObjectList();
        try { RenderCanvasCore(); }
        catch (Exception ex) { EditorLog($"RenderCanvas 失败：{ex}"); }
        ScheduleLivePreview();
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
        // 渲染坐标 = 逻辑像素 × 有效比例。位图长边封顶 2600，封顶时按实际比例落笔，
        // 不能还用系统缩放比，否则绘制坐标和像素画布对不上，鼠标点哪画出来都会偏。
        const double maxPixels = 2600;
        var scale = VisualRoot?.RenderScaling ?? 1;
        if (bounds.Width * scale > maxPixels || bounds.Height * scale > maxPixels)
            scale = Math.Min(maxPixels / bounds.Width, maxPixels / bounds.Height);
        _renderScale = scale;
        var pw = Math.Clamp((int)(bounds.Width * scale), 16, (int)maxPixels);
        var ph = Math.Clamp((int)(bounds.Height * scale), 16, (int)maxPixels);

        // 尺寸不变就复用上一帧的画布：省掉每帧新建几十 MB 的 Skia 表面
        if (_frameSurface is null || _framePixelWidth != pw || _framePixelHeight != ph)
        {
            _frameSurface?.Dispose();
            _frameSurface = SKSurface.Create(new SKImageInfo(pw, ph, SKColorType.Bgra8888, SKAlphaType.Premul));
            _framePixelWidth = pw;
            _framePixelHeight = ph;
        }
        var surface = _frameSurface;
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

        // ---------- 地板：永远按墙围出的封闭区域铺，墙挪了地板立刻跟着变 ----------
        var floorRegions = FloorPlanDocument.WallEnclosedRegions(_doc.Walls);
        if (floorRegions.Count > 0)
        {
            foreach (var region in floorRegions)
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
                           // 地板跟蓝紫极光同一支冷调：比画布地面亮一档，看得出「这块是地面」
                           Color = IsLightTheme
                               ? new SKColor(0xC9, 0xCD, 0xE4, 0x60)
                               : new SKColor(0x25, 0x2C, 0x4C, 0x5A)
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
        else
        {
            // ---------- 还没画墙、只有房间框：退回按房间铺地面 ----------
            foreach (var room in _doc.Rooms)
            {
                if (room.Polygon.Count < 3) continue;
                using var path = new SKPath();
                path.MoveTo(PX((float)room.Polygon[0].X), PY((float)room.Polygon[0].Y));
                for (var i = 1; i < room.Polygon.Count; i++)
                    path.LineTo(PX((float)room.Polygon[i].X), PY((float)room.Polygon[i].Y));
                path.Close();
                using var fillPaint = new SKPaint
                {
                    Color = IsLightTheme
                        ? new SKColor(0xD9, 0xDD, 0xF2, 0xC8)
                        : new SKColor(0x1B, 0x21, 0x40, 0xB8),
                    IsAntialias = true
                };
                canvas.DrawPath(path, fillPaint);
            }
        }

        // ---------- 墙体（带门洞：开口处断开并画门弧） ----------
        Func<double, float> wpx = m => PX((float)m);
        Func<double, float> wpy = m => PY((float)m);
        Func<double, float> wsl = m => SL((float)m);
        foreach (var wall in _doc.Walls)
            DrawWall(canvas, wall, pal, wpx, wpy, wsl);

        // ---------- 房间区域：房间页铺满每个房间的颜色；其他页只画点开的那一间 ----------
        if (_doc.RoomAreas.Count > 0)
        {
            var rsA = (float)_renderScale;
            var roomPage = IsRoomPage;
            var reveal = roomPage ? null : _areaRevealName;

            foreach (var area in _doc.RoomAreas)
            {
                var pts = AreaPolygon(area);
                if (pts.Count < 3) continue;
                var areaName = (area.Name ?? "").Trim();
                var selectedArea = _selection is { Type: "area" } sa && sa.Index is var ai
                                   && ai >= 0 && ai < _doc.RoomAreas.Count
                                   && ReferenceEquals(_doc.RoomAreas[ai], area);
                var sameRoom = reveal is not null && string.Equals(areaName, reveal, StringComparison.Ordinal);
                if (!roomPage && !selectedArea && !sameRoom) continue;

                using var areaPath = new SKPath();
                areaPath.MoveTo(PX((float)pts[0].X), PY((float)pts[0].Y));
                for (var pi = 1; pi < pts.Count; pi++)
                    areaPath.LineTo(PX((float)pts[pi].X), PY((float)pts[pi].Y));
                areaPath.Close();

                var color = RoomColorOf(areaName);
                var active = selectedArea || sameRoom;
                using var fill = new SKPaint
                {
                    Color = color.WithAlpha((byte)(active ? (roomPage ? 0x64 : 0x46) : (IsLightTheme ? 0x2E : 0x3A))),
                    IsAntialias = true
                };
                using var border = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = (active ? 2.2f : 1.4f) * rsA,
                    Color = color.WithAlpha((byte)(active ? 0xE6 : 0xA6)),
                    IsAntialias = true,
                    PathEffect = SKPathEffect.CreateDash([5 * rsA, 4 * rsA], 0)
                };
                canvas.DrawPath(areaPath, fill);
                canvas.DrawPath(areaPath, border);
            }
        }

        // ---------- 家具 ----------
        if (ShowFurnitureOnCanvas)
        // 先画柜子再画别的：嵌入式电器落在柜子里，压在柜体和柜门上，
        // 不用再给柜子单独算「这一截不出门」。
        foreach (var f in _doc.Furniture
                     .OrderBy(f => f.Kind is "KitchenCounter" or "WallCabinet" or "KitchenIsland" ? 0 : 1))
        {
            // 家具自己带朝向：先把本地宽深按「正面 / 反面」算好，再把画布转到对应方位。
            // W / D 是世界包围盒，翻转只换门 / 靠背所在的一面，不交换宽深；
            // 面板里加的旋转角（Angle）在这个基础上继续转，和 3D 里的姿态一致。
            var orient = FurnitureOrientation.Of(f.Kind, f.W, f.D, f.Flipped);
            var localW = orient.Width;
            var localH = orient.Depth;
            var cx = PX((float)(f.X + f.W / 2));
            var cy = PY((float)(f.Y + f.D / 2));
            var w = Math.Max(2, SL((float)localW));
            var h = Math.Max(2, SL((float)localH));

            canvas.Save();
            canvas.Translate(cx, cy);
            var totalAngle = orient.Angle + f.Angle;
            if (Math.Abs(totalAngle) > 0.01) canvas.RotateDegrees((float)totalAngle);
            DrawFurnitureShape(canvas, f.Kind, -w / 2, -h / 2, w, h, pal, localW, localH, f);
            canvas.Restore();

            // 只有放得开的大件才标字：小件到处都是短字会糊成一团
            if (Math.Min(w, h) >= 34 * (float)_renderScale)
                DrawLabel(canvas, KindShortName(f.Kind), cx, cy, 11 * (float)_renderScale, pal.FurnLabel);
        }

        // ---------- 控制器 ----------
        if (ShowDevicesOnCanvas)
        {
            // 家具与挂靠在它旁边的控制器之间画一条虚线，先画线再画圆点，关系一眼可见
            foreach (var dv in _doc.Devices)
            {
                var host = _doc.HostOf(dv);
                if (host is null) continue;
                using var linkPaint = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1.3f,
                    IsAntialias = true,
                    Color = pal.DeviceLine.WithAlpha(0xB0),
                    PathEffect = SKPathEffect.CreateDash([4, 3], 0)
                };
                canvas.DrawLine(
                    PX((float)(host.X + host.W / 2)), PY((float)(host.Y + host.D / 2)),
                    PX((float)dv.X), PY((float)dv.Y), linkPaint);
            }
        }
        if (ShowDevicesOnCanvas)
        foreach (var dv in _doc.Devices)
        {
            var cx = PX((float)dv.X);
            var cy = PY((float)dv.Y);
            var r = Math.Max(5, SL(0.22f));
            var rs = (float)_renderScale;
            using (var paint = new SKPaint { Color = dv.IsOn ? pal.DeviceOn : pal.DeviceOff, IsAntialias = true })
                canvas.DrawCircle(cx, cy, r, paint);
            using (var stroke = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 3f * rs,
                Color = pal.DeviceLine,
                IsAntialias = true
            })
                canvas.DrawCircle(cx, cy, r, stroke);
            // 字形跟着圆点大小缩放：放大画布时字也跟着变大，字重加粗一档，小圆点里也看得清
            DrawLabel(canvas, DeviceGlyph(dv.Icon), cx, cy, Math.Clamp(r * 1.05f, 7f, 28f), pal.DeviceLabel, bold: true);

            // 已绑定真机的点位加一圈暖色环：编辑时一眼看出哪些圆点会真的发指令
            if (dv.BoundDids is { Count: > 0 })
            {
                using var link = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 3f * rs,
                    IsAntialias = true,
                    Color = pal.DeviceOn.WithAlpha(0x8C)
                };
                canvas.DrawCircle(cx, cy, r + 4.5f * rs, link);
            }
        }

        // ---------- 选中房间区域的拖拽手柄：压在家具和控制器上方，每个角和每条边中点都能拖 ----------
        if (_selection is { Type: "area", Index: var areaSel } && areaSel >= 0 && areaSel < _doc.RoomAreas.Count
            && (IsRoomPage || string.Equals((_doc.RoomAreas[areaSel].Name ?? "").Trim(), _areaRevealName, StringComparison.Ordinal)))
        {
            var sa = _doc.RoomAreas[areaSel];
            var saPts = AreaPolygon(sa);
            if (saPts.Count >= 3)
            {
                var hs = 4.2f * (float)_renderScale;
                var areaColor = RoomColorOf(sa.Name);
                using var hFill = new SKPaint { Color = areaColor.WithAlpha(0xF5), IsAntialias = true };
                using var hEdge = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1.2f * (float)_renderScale,
                    Color = new SKColor(0x12, 0x16, 0x1E, 0xD0),
                    IsAntialias = true
                };
                void DrawHandle(float hx, float hy)
                {
                    var hr = new SKRect(hx - hs, hy - hs, hx + hs, hy + hs);
                    canvas.DrawRect(hr, hFill);
                    canvas.DrawRect(hr, hEdge);
                }
                var screenPts = new List<(float X, float Y)>(saPts.Count);
                foreach (var p in saPts)
                    screenPts.Add((PX((float)p.X), PY((float)p.Y)));
                for (var i = 0; i < screenPts.Count; i++)
                {
                    DrawHandle(screenPts[i].X, screenPts[i].Y);
                    var a = screenPts[i];
                    var b = screenPts[(i + 1) % screenPts.Count];
                    if (MathF.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y)) >= 26 * (float)_renderScale)
                        DrawHandle((a.X + b.X) / 2, (a.Y + b.Y) / 2);
                }
            }
        }

        // ---------- 拖房间经过画布：实时画出大概识别到的范围 ----------
        if (_roomDragPreviewAreas is { Count: > 0 } dragPreview && _roomDragPreviewName is { } dragPreviewName)
        {
            var rsP = (float)_renderScale;
            var previewColor = RoomColorOf(dragPreviewName);
            foreach (var pts in dragPreview)
            {
                if (pts.Count < 3) continue;
                using var path = new SKPath();
                path.MoveTo(PX((float)pts[0].X), PY((float)pts[0].Y));
                for (var pi = 1; pi < pts.Count; pi++)
                    path.LineTo(PX((float)pts[pi].X), PY((float)pts[pi].Y));
                path.Close();
                using var fill = new SKPaint
                {
                    Color = previewColor.WithAlpha(0x2E),
                    IsAntialias = true
                };
                using var border = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 2f * rsP,
                    Color = previewColor.WithAlpha(0xD8),
                    IsAntialias = true,
                    PathEffect = SKPathEffect.CreateDash([6 * rsP, 4 * rsP], 0)
                };
                canvas.DrawPath(path, fill);
                canvas.DrawPath(path, border);
            }
        }

        // ---------- 房间名胶囊：压在最上层，名称在家具上也点得中 ----------
        _roomChipHits.Clear();
        if (_showLabelLayer)
        {
            var rsC = (float)_renderScale;
            var metersPerPixel = Math.Max(1e-6, _scale * _renderScale);
            foreach (var group in RoomAreaGroups())
            {
                var anchor = RoomChipAnchor(group.Name, group.Main);
                var cx = PX((float)anchor.X);
                var cy = PY((float)anchor.Y);
                var text = group.Name;
                var chipFont = LabelFont(11.5f * rsC);
                var textWidth = chipFont.MeasureText(text);
                var w = textWidth + 18 * rsC;
                var h = 22 * rsC;
                var chip = new SKRect(cx - w / 2, cy - h / 2, cx + w / 2, cy + h / 2);
                var color = RoomColorOf(text);
                var selected = _selection is { Type: "area", Index: var chipSel }
                               && chipSel >= 0 && chipSel < _doc.RoomAreas.Count
                               && string.Equals((_doc.RoomAreas[chipSel].Name ?? "").Trim(), text, StringComparison.Ordinal);

                using (var shadow = new SKPaint
                       {
                           Color = new SKColor(0, 0, 0, IsLightTheme ? (byte)0x22 : (byte)0x4A),
                           IsAntialias = true
                       })
                {
                    var shadowRect = new SKRect(chip.Left, chip.Top + 2 * rsC, chip.Right, chip.Bottom + 2 * rsC);
                    canvas.DrawRoundRect(shadowRect, h / 2, h / 2, shadow);
                }

                using (var bg = new SKPaint { Color = color.WithAlpha(0xF0), IsAntialias = true })
                    canvas.DrawRoundRect(chip, h / 2, h / 2, bg);

                if (selected)
                {
                    using var ring = new SKPaint
                    {
                        Style = SKPaintStyle.Stroke,
                        StrokeWidth = 2f * rsC,
                        Color = new SKColor(0xFF, 0xFF, 0xFF, 0xE6),
                        IsAntialias = true
                    };
                    canvas.DrawRoundRect(chip, h / 2, h / 2, ring);
                }

                var luma = (0.2126 * color.Red + 0.7152 * color.Green + 0.0722 * color.Blue) / 255.0;
                var textColor = luma > 0.62
                    ? new SKColor(0x10, 0x14, 0x1C)
                    : new SKColor(0xFF, 0xFF, 0xFF);
                DrawLabel(canvas, text, cx, cy, 11.5f * rsC, textColor, bold: true);

                _roomChipHits.Add((text, anchor.X, anchor.Y,
                    w / metersPerPixel, h / metersPerPixel));
            }
        }

        // ---------- 底图尺寸比例校准的临时线 ----------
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
        if (_selected.Count > 1)
        {
            // 多选：每一项套一圈虚线，外面再套一个整组外框 + 整组旋转圆点
            var rs = (float)_renderScale;
            using (var itemFrame = new SKPaint
                   {
                       Style = SKPaintStyle.Stroke,
                       StrokeWidth = 2.2f * rs,
                       Color = pal.Selection.WithAlpha(0xB4),
                       IsAntialias = true,
                       PathEffect = SKPathEffect.CreateDash([6 * rs, 4 * rs], 0)
                   })
            {
                foreach (var item in _selected)
                {
                    if (ItemBoundsMeters(item) is not { } ib) continue;
                    canvas.DrawRect(PX((float)ib.X0), PY((float)ib.Y0),
                        SL((float)(ib.X1 - ib.X0)), SL((float)(ib.Y1 - ib.Y0)), itemFrame);
                }
            }

            if (SelectionBoundsMeters() is { } gb)
            {
                using (var groupFrame = new SKPaint
                       {
                           Style = SKPaintStyle.Stroke,
                           StrokeWidth = 2f * rs,
                           Color = pal.Selection,
                           IsAntialias = true
                       })
                {
                    canvas.DrawRect(PX((float)gb.X0), PY((float)gb.Y0),
                        SL((float)(gb.X1 - gb.X0)), SL((float)(gb.Y1 - gb.Y0)), groupFrame);
                }

                if (GroupRotateKnobPixel() is { } knob)
                {
                    var stemX = PX((float)((gb.X0 + gb.X1) / 2));
                    var stemY = PY((float)gb.Y0);
                    using (var stem = new SKPaint
                           {
                               Style = SKPaintStyle.Stroke,
                               StrokeWidth = 1.4f * rs,
                               Color = pal.Selection.WithAlpha(0xAA),
                               IsAntialias = true
                           })
                        canvas.DrawLine(stemX, stemY, knob.X, knob.Y, stem);
                    using (var dotFill = new SKPaint { Color = pal.Background, IsAntialias = true })
                        canvas.DrawCircle(knob.X, knob.Y, 6.5f * rs, dotFill);
                    using (var dot = new SKPaint
                           {
                               Style = SKPaintStyle.Stroke,
                               StrokeWidth = 2f * rs,
                               Color = pal.Selection,
                               IsAntialias = true
                           })
                        canvas.DrawCircle(knob.X, knob.Y, 6.5f * rs, dot);
                }

                DrawLabel(canvas, $"{_selected.Count} 项",
                    PX((float)gb.X0) + 3 * rs, PY((float)gb.Y0) - 5 * rs,
                    Math.Max(10f, 10.5f * rs), pal.Selection);
            }
        }
        else if (_selection is { } sel)
        {
            var (rx, ry, rw, rh) = SelectionRect(sel);
            // 房间的高亮在房间层按多边形轮廓画过了，这里不再套外接矩形
            if (rw > 0 && rh > 0 && sel.Type != "opening" && sel.Type != "room" && sel.Type != "label")
            {
                using var selPaint = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 2.6f * (float)_renderScale,
                    Color = pal.Selection,
                    IsAntialias = true
                };
                var furnitureSelected = sel.Type == "furniture"
                                        && sel.Index >= 0 && sel.Index < _doc.Furniture.Count;
                var turned = furnitureSelected && IsTurned(_doc.Furniture[sel.Index]);
                // 家具和控制器不套正方形选框：家具靠四角手柄和旋转圆点提示，控制器靠上方绑定圆点提示
                if (sel.Type is not ("furniture" or "device"))
                {
                    if (turned)
                    {
                        // 转过角度：选框跟着家具一起斜过来（四角顺序 左上 → 右上 → 右下 → 左下）
                        var corners = FurnitureCorners(_doc.Furniture[sel.Index]);
                        using var quad = new SKPath();
                        quad.MoveTo(PX((float)corners[0].X), PY((float)corners[0].Y));
                        quad.LineTo(PX((float)corners[1].X), PY((float)corners[1].Y));
                        quad.LineTo(PX((float)corners[3].X), PY((float)corners[3].Y));
                        quad.LineTo(PX((float)corners[2].X), PY((float)corners[2].Y));
                        quad.Close();
                        canvas.DrawPath(quad, selPaint);
                    }
                    else
                    {
                        canvas.DrawRect(rx, ry, rw, rh, selPaint);
                    }
                }
                if (furnitureSelected)
                {
                    var f = _doc.Furniture[sel.Index];
                    // 四角手柄：家具专用，拖它改宽深（按住 Shift 等比）；转过之后手柄挂在斜角上
                    var hs = 9 * (float)_renderScale;
                    var handles = IsTurned(f)
                        ? FurnitureCorners(f).Select(c => (PX((float)c.X), PY((float)c.Y))).ToArray()
                        : new[] { (rx, ry), (rx + rw, ry), (rx, ry + rh), (rx + rw, ry + rh) };
                    foreach (var (hx, hy) in handles)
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

                    // 旋转圆点：挂在本地上方那条边外面，拖它任意角度旋转，按住 Shift 吸附 15°
                    var orient = FurnitureOrientation.Of(f.Kind, f.W, f.D, f.Flipped);
                    var knob = FurnitureRotateKnob(f);
                    var topMid = FurnitureLocalToWorld(f, 0, -orient.Depth / 2);
                    var kx = PX((float)knob.X);
                    var ky = PY((float)knob.Y);
                    using (var stem = new SKPaint
                           {
                               Style = SKPaintStyle.Stroke,
                               StrokeWidth = 1.4f * (float)_renderScale,
                               Color = pal.Selection.WithAlpha(0xAA),
                               IsAntialias = true
                           })
                        canvas.DrawLine(PX((float)topMid.X), PY((float)topMid.Y), kx, ky, stem);
                    using (var dotFill = new SKPaint { Color = pal.Background, IsAntialias = true })
                        canvas.DrawCircle(kx, ky, 6.5f * (float)_renderScale, dotFill);
                    using (var dot = new SKPaint
                           {
                               Style = SKPaintStyle.Stroke,
                               StrokeWidth = 2f * (float)_renderScale,
                               Color = pal.Selection,
                               IsAntialias = true
                           })
                        canvas.DrawCircle(kx, ky, 6.5f * (float)_renderScale, dot);

                    // 正面箭头：家具的门 / 靠背 / 屏幕朝哪边，一眼看出来
                    DrawFurnitureFrontArrow(canvas, f, pal, PX, PY, SL);
                }
                else if (sel.Type == "wall" && sel.Index >= 0 && sel.Index < _doc.Walls.Count)
                {
                    // 墙两端的大圆点：提示这里可以按住拉长 / 缩短
                    var wall = _doc.Walls[sel.Index];
                    var (ea, eb) = WallEnds(wall);
                    var hs = 12 * (float)_renderScale;
                    foreach (var q in new[] { ea, eb })
                    {
                        var hx = PX((float)q.X);
                        var hy = PY((float)q.Y);
                        using (var knob = new SKPaint { Color = pal.Background, IsAntialias = true })
                            canvas.DrawCircle(hx, hy, hs / 2, knob);
                        using (var dot = new SKPaint { Color = pal.Selection, IsAntialias = true })
                            canvas.DrawCircle(hx, hy, hs / 2 - 2 * (float)_renderScale, dot);
                        using (var ring = new SKPaint
                               {
                                   Style = SKPaintStyle.Stroke,
                                   StrokeWidth = 1.5f * (float)_renderScale,
                                   Color = pal.Selection,
                                   IsAntialias = true
                               })
                            canvas.DrawCircle(hx, hy, hs / 2, ring);
                    }

                    var len = Math.Abs(wall.To - wall.From);
                    var mid = (wall.From + wall.To) / 2;
                    var lx = wall.AlongX ? PX((float)mid) : PX((float)wall.At) + 20 * (float)_renderScale;
                    var ly = wall.AlongX ? PY((float)wall.At) - 20 * (float)_renderScale : PY((float)mid);
                    DrawLabel(canvas, $"{len * 1000:0} mm", lx, ly,
                        Math.Max(10f, 11f * (float)_renderScale), pal.Selection);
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

                // 两端手柄 + 宽度读数：看到手柄就知道这里可以拖宽，拖洞内则是挪位置
                var hs = 9f * rs;
                foreach (var along in new[] { f0, t0 })
                {
                    var hx = sw.AlongX ? PX((float)along) : PX((float)sw.At);
                    var hy = sw.AlongX ? PY((float)sw.At) : PY((float)along);
                    using (var knob = new SKPaint { Color = glowColor, IsAntialias = true })
                        canvas.DrawRoundRect(hx - hs / 2, hy - hs / 2, hs, hs, 2.5f, 2.5f, knob);
                    using (var ring = new SKPaint
                           {
                               Style = SKPaintStyle.Stroke,
                               StrokeWidth = 1.5f * rs,
                               Color = pal.Background.WithAlpha(0xCC),
                               IsAntialias = true
                           })
                        canvas.DrawRoundRect(hx - hs / 2, hy - hs / 2, hs, hs, 2.5f, 2.5f, ring);
                }

                var midAlong = (f0 + t0) / 2;
                var labelX = sw.AlongX ? PX((float)midAlong) : PX((float)sw.At) + 18 * rs;
                var labelY = sw.AlongX ? PY((float)sw.At) - 16 * rs : PY((float)midAlong);
                DrawLabel(canvas, $"{(t0 - f0) * 1000:0} mm", labelX, labelY, Math.Max(10f, 11f * rs), glowColor);
            }
        }

        // ---------- 控制器绑定圆点：选中控制器时挂在它上方，拖到家具上松手即可绑定 ----------
        if (_showDeviceLayer && _selected.Count == 1
            && _selection is { Type: "device", Index: var bindSelIdx }
            && bindSelIdx >= 0 && bindSelIdx < _doc.Devices.Count)
        {
            var rs = (float)_renderScale;
            var dv = _doc.Devices[bindSelIdx];
            var dcx = PX((float)dv.X);
            var dcy = PY((float)dv.Y);
            var bindDragging = _drag == DragMode.BindController && _bindDragDevice == bindSelIdx;

            // 拖拽中：落点那件家具高亮一圈，一眼看出会绑给谁
            if (bindDragging && _bindDragTarget >= 0 && _bindDragTarget < _doc.Furniture.Count)
            {
                var tf = _doc.Furniture[_bindDragTarget];
                var tc = FurnitureCorners(tf);
                using var quad = new SKPath();
                quad.MoveTo(PX((float)tc[0].X), PY((float)tc[0].Y));
                quad.LineTo(PX((float)tc[1].X), PY((float)tc[1].Y));
                quad.LineTo(PX((float)tc[3].X), PY((float)tc[3].Y));
                quad.LineTo(PX((float)tc[2].X), PY((float)tc[2].Y));
                quad.Close();
                using var fill = new SKPaint { Color = pal.Selection.WithAlpha(0x26), IsAntialias = true };
                canvas.DrawPath(quad, fill);
                using var frame = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 2.4f * rs,
                    Color = pal.Selection,
                    IsAntialias = true
                };
                canvas.DrawPath(quad, frame);
            }

            if (ControllerBindDotPixel() is { } kdot)
            {
                if (bindDragging)
                {
                    using var line = new SKPaint
                    {
                        Style = SKPaintStyle.Stroke,
                        StrokeWidth = 1.6f * rs,
                        Color = pal.Selection,
                        IsAntialias = true,
                        PathEffect = SKPathEffect.CreateDash([5 * rs, 4 * rs], 0)
                    };
                    canvas.DrawLine(dcx, dcy,
                        (float)(_bindDragPointer.X * _renderScale),
                        (float)(_bindDragPointer.Y * _renderScale), line);
                }
                else
                {
                    using var stem = new SKPaint
                    {
                        Style = SKPaintStyle.Stroke,
                        StrokeWidth = 1.4f * rs,
                        Color = pal.Selection.WithAlpha(0xAA),
                        IsAntialias = true
                    };
                    canvas.DrawLine(dcx, dcy, kdot.X, kdot.Y, stem);
                }

                using var dotBg = new SKPaint { Color = pal.Background, IsAntialias = true };
                canvas.DrawCircle(kdot.X, kdot.Y, 7f * rs, dotBg);
                using var dotRing = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 2.6f * rs,
                    Color = pal.Selection,
                    IsAntialias = true
                };
                canvas.DrawCircle(kdot.X, kdot.Y, 7f * rs, dotRing);
                using var dotCore = new SKPaint { Color = pal.Selection, IsAntialias = true };
                canvas.DrawCircle(kdot.X, kdot.Y, 2.6f * rs, dotCore);
            }
        }

        // ---------- 吸附参考线：拖动 / 缩放时贴上的那条边，用虚线贯通整屏 ----------
        if (_snapGuides.Count > 0)
        {
            using var guide = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.2f * (float)_renderScale,
                Color = pal.Preview,
                IsAntialias = true,
                PathEffect = SKPathEffect.CreateDash([7, 5], 0)
            };
            foreach (var (vertical, at) in _snapGuides)
            {
                if (vertical) canvas.DrawLine(PX((float)at), 0, PX((float)at), ph, guide);
                else canvas.DrawLine(0, PY((float)at), pw, PY((float)at), guide);
            }
        }

        // ---------- 框选矩形：空白处按住拖出来的那块 ----------
        if (_drag == DragMode.BandSelect)
        {
            var rs = (float)_renderScale;
            var bx = PX((float)Math.Min(_bandFrom.X, _bandTo.X));
            var by = PY((float)Math.Min(_bandFrom.Y, _bandTo.Y));
            var bw = SL((float)Math.Abs(_bandTo.X - _bandFrom.X));
            var bh = SL((float)Math.Abs(_bandTo.Y - _bandFrom.Y));
            using (var fill = new SKPaint { Color = pal.Selection.WithAlpha(0x1E), IsAntialias = true })
                canvas.DrawRect(bx, by, bw, bh, fill);
            using var stroke = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.4f * rs,
                Color = pal.Selection,
                IsAntialias = true,
                PathEffect = SKPathEffect.CreateDash([6 * rs, 4 * rs], 0)
            };
            canvas.DrawRect(bx, by, bw, bh, stroke);
        }

        // ---------- 放置幽灵预览（跟着鼠标走，松手前就能看到落点） ----------
        if (_pointerMeters is { } pm)
        {
            if (_showFurnitureLayer && _tool == "furniture" && _furnitureChosen)
            {
                var idx = Array.FindIndex(FurnitureItems, i => i.Kind == _furnitureKind);
                var (label, fw, fd, _) = idx >= 0 ? FurnitureDefaults[idx] : ("家具", 0.5, 0.5, 0.5);
                (fw, fd) = FitFurnitureSize(fw, fd, pm);
                var (gx0, gy0, _, _) = SnapFurnitureEdges(pm.X - fw / 2, pm.Y - fd / 2, fw, fd);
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
                DrawLabel(canvas, label, gx + gw / 2, gy + gh / 2, 11 * (float)_renderScale, pal.FurnLabel);
                DrawFurnitureFrontArrow(canvas,
                    new FloorPlanDocument.FurnitureDto
                    {
                        Kind = _furnitureKind.ToString(),
                        X = gx0, Y = gy0, W = fw, D = fd, Flipped = _placeFlipped
                    },
                    pal, PX, PY, SL);
            }
            else if (_showDeviceLayer && _tool == "device")
            {
                var cx = PX((float)pm.X);
                var cy = PY((float)pm.Y);
                var r = Math.Max(5, SL(0.22f));
                var rs = (float)_renderScale;
                using (var glow = new SKPaint { Color = pal.DeviceOn.WithAlpha(0x44), IsAntialias = true })
                    canvas.DrawCircle(cx, cy, r * 1.8f, glow);
                using (var fill = new SKPaint { Color = pal.DeviceOff.WithAlpha(0xDD), IsAntialias = true })
                    canvas.DrawCircle(cx, cy, r, fill);
                using (var dash = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 3f * rs,
                    Color = pal.Preview,
                    IsAntialias = true,
                    PathEffect = SKPathEffect.CreateDash([5 * rs, 3 * rs], 0)
                })
                    canvas.DrawCircle(cx, cy, r, dash);
            }
            else if (_tool == "door" && _drag != DragMode.DrawDoor && FindWallForDoor(pm) is { } doorHit)
            {
                var dw = doorHit.Wall;
                var lo = Math.Min(dw.From, dw.To);
                var hi = Math.Max(dw.From, dw.To);
                // 墙比门窗还短时不画预览：夹取区间会反向（min > max）整帧都渲染不出来
                if (hi - lo >= 0.2)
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
        if (_drag == DragMode.DrawRoom || _drag == DragMode.DrawRoomArea)
        {
            SKPath? roomAreaClip = null;
            if (_drag == DragMode.DrawRoomArea)
            {
                var interiors = InteriorRegions();
                if (interiors.Count > 0)
                {
                    roomAreaClip = new SKPath();
                    foreach (var region in interiors)
                    {
                        if (region.Length < 3) continue;
                        roomAreaClip.MoveTo(PX((float)region[0].X), PY((float)region[0].Y));
                        for (var i = 1; i < region.Length; i++)
                            roomAreaClip.LineTo(PX((float)region[i].X), PY((float)region[i].Y));
                        roomAreaClip.Close();
                    }
                    // 预览也只画围墙内的部分，墙外拖不出去
                    canvas.Save();
                    canvas.ClipPath(roomAreaClip, SKClipOperation.Intersect, true);
                }
            }

            var (fx, fy) = (_drawFrom.X, _drawFrom.Y);
            var (tx, ty) = (_drawTo.X, _drawTo.Y);
            using var previewFill = new SKPaint
            {
                Style = SKPaintStyle.Fill,
                Color = new SKColor(0xF5, 0xB2, 0x4A, 0x3A),
                IsAntialias = true
            };
            canvas.DrawRect(
                PX((float)Math.Min(fx, tx)), PY((float)Math.Min(fy, ty)),
                SL((float)Math.Abs(tx - fx)), SL((float)Math.Abs(ty - fy)), previewFill);
            using var preview = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.6f,
                Color = _drag == DragMode.DrawRoomArea ? new SKColor(0xF5, 0xB2, 0x4A) : pal.Preview,
                PathEffect = SKPathEffect.CreateDash([7, 5], 0)
            };
            canvas.DrawRect(
                PX((float)Math.Min(fx, tx)), PY((float)Math.Min(fy, ty)),
                SL((float)Math.Abs(tx - fx)), SL((float)Math.Abs(ty - fy)), preview);

            if (roomAreaClip is not null)
            {
                canvas.Restore();
                roomAreaClip.Dispose();
            }
        }

        // ---------- 分割房间预览：拉出来的那条线本身就是将来的虚线分界 ----------
        if (_drag == DragMode.SplitRoom)
        {
            var (fx, fy) = (_drawFrom.X, _drawFrom.Y);
            var (tx, ty) = (_drawTo.X, _drawTo.Y);
            var horizontal = Math.Abs(tx - fx) >= Math.Abs(ty - fy);
            var at = horizontal ? (fy + ty) / 2 : (fx + tx) / 2;
            using var preview = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 2f * (float)_renderScale,
                Color = pal.Divider,
                PathEffect = SKPathEffect.CreateDash([8 * (float)_renderScale, 5 * (float)_renderScale], 0),
                IsAntialias = true
            };
            if (horizontal)
                canvas.DrawLine(PX((float)Math.Min(fx, tx)), PY((float)at), PX((float)Math.Max(fx, tx)), PY((float)at), preview);
            else
                canvas.DrawLine(PX((float)at), PY((float)Math.Min(fy, ty)), PX((float)at), PY((float)Math.Max(fy, ty)), preview);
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
            var target = SnapChainPoint(pm2, out var snapC);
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
            var (end, corner) = ChainEndpoint(target, snapC);
            var stub = Math.Abs(end.X - target.X) + Math.Abs(end.Y - target.Y);
            ChainLine(_wallLast, end);
            if (corner && stub >= 0.05) ChainLine(end, target);
            // 落点圆点：起点 / 当前吸附点
            using var node = new SKPaint { Color = pal.Preview, IsAntialias = true };
            canvas.DrawCircle(PX((float)_wallChainStart.X), PY((float)_wallChainStart.Y), 4f * (float)_renderScale, node);
            canvas.DrawCircle(PX((float)_wallLast.X), PY((float)_wallLast.Y), 4f * (float)_renderScale, node);
            canvas.DrawCircle(PX((float)target.X), PY((float)target.Y), 3.5f * (float)_renderScale, node);

            // 吸附标识：鼠标附近有端点 / 交叉点 / 起点时，画一圈高亮环并标「吸附」，
            // 点下去就并到那个点上，转角不会留缝；吸回起点时改标「点击闭合」。
            var rsChain = (float)_renderScale;
            var snapDist = Math.Sqrt(Math.Pow(target.X - pm2.X, 2) + Math.Pow(target.Y - pm2.Y, 2));
            var closing = NearChainStart(target) && _wallChainPath.Count >= 2;
            if (closing)
            {
                var cx0 = PX((float)_wallChainStart.X);
                var cy0 = PY((float)_wallChainStart.Y);
                using (var glow = new SKPaint { Color = pal.OpeningWindow.WithAlpha(0x33), IsAntialias = true })
                    canvas.DrawCircle(cx0, cy0, 11f * rsChain, glow);
                using (var halo = new SKPaint
                       {
                           Style = SKPaintStyle.Stroke,
                           StrokeWidth = 2.4f * rsChain,
                           Color = pal.OpeningWindow,
                           IsAntialias = true
                       })
                    canvas.DrawCircle(cx0, cy0, 11f * rsChain, halo);
                DrawLabel(canvas, "点击闭合", cx0 + 28 * rsChain, cy0 - 14 * rsChain,
                    Math.Max(9f, 10f * rsChain), pal.OpeningWindow);
            }
            else if (snapDist > 0.004)
            {
                var sx = PX((float)target.X);
                var sy = PY((float)target.Y);
                var rr = 9f * rsChain;
                using (var halo = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 2.2f * rsChain,
                    Color = pal.Preview,
                    IsAntialias = true
                })
                    canvas.DrawCircle(sx, sy, rr, halo);
                using (var dot = new SKPaint { Color = pal.Preview, IsAntialias = true })
                    canvas.DrawCircle(sx, sy, 3f * rsChain, dot);
                DrawLabel(canvas, "吸附", sx + 26 * rsChain, sy - 12 * rsChain,
                    Math.Max(9f, 10f * rsChain), pal.Preview);
            }
        }

        // ---------- 画墙工具空闲态：鼠标带一个圆形端点，示意「从这里可以起笔」 ----------
        if (_tool == "wall" && !_wallChain && _pointerMeters is { } idle)
        {
            var rs = (float)_renderScale;
            var snap = SnapChainPoint(idle, out var snapped);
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

        // ---------- 房间名文字：纯标签，放到最后，压在墙和家具上面都看得清 ----------
        if (_showLabelLayer)
        {
            // 已经划成房间区域的名字改由彩色胶囊显示，旧文字标签先收起，避免同一名字叠两层
            var assignedNames = new HashSet<string>(
                _doc.RoomAreas.Where(a => a.W > 0.01 && a.H > 0.01)
                    .Select(a => (a.Name ?? "").Trim()).Where(n => n.Length > 0),
                StringComparer.Ordinal);
            for (var li = 0; li < _doc.RoomLabels.Count; li++)
            {
                var label = _doc.RoomLabels[li];
                if (string.IsNullOrWhiteSpace(label.Text)) continue;
                if (assignedNames.Contains(label.Text.Trim())) continue;
                var lx = PX((float)label.X);
                var ly = PY((float)label.Y);
                var picked = _selection is { Type: "label", Index: var labelIndex } && labelIndex == li;
                // 字号按渲染比例换算成设备像素：位图按 RenderScaling 生成再缩回逻辑尺寸，
                // 之前这里的字号和投影偏移没乘比例，系统缩放 ≠100% 时字被缩糊、投影叠成重影
                var rsLabel = (float)_renderScale;
                var size = (picked ? 14f : 13f) * rsLabel;

                if (picked)
                {
                    var font = LabelFont(size);
                    var textWidth = font.MeasureText(label.Text);
                    using var box = new SKPaint
                    {
                        Color = pal.Selection.WithAlpha(0x2E),
                        IsAntialias = true,
                        Style = SKPaintStyle.Fill
                    };
                    canvas.DrawRoundRect(lx - textWidth / 2 - 7 * rsLabel, ly - size * 0.95f,
                        textWidth + 14 * rsLabel, size * 1.9f, 7 * rsLabel, 7 * rsLabel, box);
                }

                var textColor = picked ? pal.Selection : pal.RoomLabel;
                DrawLabel(canvas, label.Text, lx, ly, size, textColor);
            }
        }

        PresentFrame(surface, pw, ph, bounds.Size);
    }

    /// <summary>
    /// 把这一帧像素直接写进轮换的两张 WriteableBitmap：
    /// 尺寸不变时没有每帧分配，Source 引用每次切换，画面一定重新上屏。
    /// </summary>
    private void PresentFrame(SKSurface surface, int pixelWidth, int pixelHeight, Size logicalSize)
    {
        using var pixmap = surface.PeekPixels();
        if (pixmap is null || pixmap.BytesPerPixel != 4 || pixmap.ColorType != SKColorType.Bgra8888) return;

        // 当前要写的那张位图不存在 / 尺寸变了就重建；另一张等轮到它时再按新尺寸重建
        var slot = 1 - _frameBitmapIndex;
        var target = _frameBitmaps[slot];
        if (target is null
            || target.PixelSize.Width != pixelWidth
            || target.PixelSize.Height != pixelHeight)
        {
            if (ReferenceEquals(EditorImage.Source, target)) EditorImage.Source = null;
            target?.Dispose();
            // 位图按设备像素生成，但 DPI 必须固定 96（= 一个像素当一个 DIP 用），
            // 由 Image 的 Stretch=Fill 统一缩放到画布逻辑尺寸。
            // 原因：Avalonia 的 Image 把 sourceRect 按位图像素直接交给 Skia，而 sourceRect 又是
            // 按 DIP（Size = 像素 × 96 / DPI）算的；DPI 标成 144 时只取到左上 2/3，
            // Stretch=None 时又完全不缩放 —— 两者都会让系统缩放 ≠100% 时鼠标位置和画面对不上。
            target = new WriteableBitmap(
                new PixelSize(pixelWidth, pixelHeight),
                new Vector(96, 96),
                Avalonia.Platform.PixelFormat.Bgra8888,
                Avalonia.Platform.AlphaFormat.Premul);
            _frameBitmaps[slot] = target;
        }

        using (var frame = target.Lock())
        {
            var rowBytes = pixmap.RowBytes;
            if (frame.RowBytes == rowBytes)
            {
                var byteCount = (long)rowBytes * pixelHeight;
                unsafe
                {
                    Buffer.MemoryCopy((void*)pixmap.GetPixels(), (void*)frame.Address, byteCount, byteCount);
                }
            }
            else
            {
                // 行距不一致时逐行拷（个别缩放比下会出现），免得整张画面错位
                unsafe
                {
                    for (var y = 0; y < pixelHeight; y++)
                    {
                        Buffer.MemoryCopy(
                            (byte*)pixmap.GetPixels() + (long)y * rowBytes,
                            (byte*)frame.Address + (long)y * frame.RowBytes,
                            frame.RowBytes,
                            rowBytes);
                    }
                }
            }
        }

        _frameBitmapIndex = slot;
        // 位图按设备像素生成，显示尺寸钉回画布的逻辑尺寸：1:1 贴合，窗口再大也不会被拉伸变形
        EditorImage.Width = logicalSize.Width;
        EditorImage.Height = logicalSize.Height;
        EditorImage.Source = target;
    }

    private void DrawBaseImage(SKCanvas canvas, Func<float, float> px, Func<float, float> py, Func<float, float> sl)
    {
        if (_baseBitmap is null || !_doc.BaseImageVisible || _doc.BaseImageOpacity <= 0.01) return;
        var w = (float)(_baseBitmap.Width * _doc.BaseImageScale);
        var h = (float)(_baseBitmap.Height * _doc.BaseImageScale);
        var x = px((float)_doc.BaseImageOffsetX);
        var y = py((float)_doc.BaseImageOffsetY);
        var wPx = sl(w);
        var hPx = sl(h);
        using var paint = new SKPaint
        {
            Color = new SKColor(255, 255, 255, (byte)(_doc.BaseImageOpacity * 255))
        };
        var rot = (float)_doc.BaseImageRotation;
        if (Math.Abs(rot) > 0.01)
        {
            // 绕图片中心转：旋转后的图仍盖在原来的位置上，方便对上斜拍的户型图
            canvas.Save();
            canvas.RotateDegrees(rot, x + wPx / 2f, y + hPx / 2f);
            canvas.DrawBitmap(_baseBitmap, new SKRect(x, y, x + wPx, y + hPx), paint);
            canvas.Restore();
            return;
        }
        canvas.DrawBitmap(_baseBitmap, new SKRect(x, y, x + wPx, y + hPx), paint);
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
        "Bed" => "床", "Nightstand" => "柜", "Dresser" => "柜", "Wardrobe" => "衣柜", "Sofa" => "沙发",
        "Sideboard" => "餐柜", "ShoeCabinet" => "鞋柜",
        "CoffeeTable" => "几", "TvCabinet" => "柜", "Tv" => "电视", "Rug" => "毯",
        "DiningTable" => "桌", "RoundDiningTable" => "圆桌", "Stool" => "凳", "Chair" => "椅", "KitchenCounter" => "厨",
        "Fridge" => "冰", "Toilet" => "厕", "Vanity" => "洗", "Mirror" => "镜",
        "Shower" => "淋", "WashingMachine" => "洗", "Desk" => "桌", "Monitor" => "屏",
        "Bookshelf" => "架", "Plant" => "植", "FloorLamp" => "灯", "TableLamp" => "灯",
        "PendantLamp" => "灯", "AirConditioner" => "空调", "AirConditionerFloor" => "空调", "Shelf" => "架",
        "WallArt" => "画", "Curtain" => "帘",
        "CeilingLamp" => "灯",
        "KitchenIsland" => "岛", "BathroomVanity" => "浴", "GasWaterHeater" => "热",
        "ElectricWaterHeater" => "热", "RangeHood" => "烟", "AirPurifier" => "净",
        "WallCabinet" => "吊",
        "MirrorCabinet" => "镜", "CeilingAc" => "风", "LightStrip" => "带",
        "WasherDryerStack" => "洗烘", "Dishwasher" => "碗", "CountertopDishwasher" => "碗",
        "SquatToilet" => "蹲", "ShowerHead" => "淋",
        "Pegboard" => "洞", "RobotVacuum" => "扫", "ComputerDesk" => "脑", "BeanBag" => "懒", "PcCase" => "主",
        "Box" => "方", "Cylinder" => "柱", "Sphere" => "球", "Disc" => "圆", _ => ""
    };

    private static string DeviceGlyph(string icon) => icon switch
    {
        "Light" => "灯", "Ac" => "空", "Curtain" => "帘", "Camera" => "摄",
        "BathHeater" => "浴", "Fan" => "风", "Switch" => "开", "Speaker" => "音",
        "Sensor" => "感", "Appliance" => "电", "Projector" => "投", "Screen" => "幕",
        "Computer" => "脑", "Tv" => "视", "AirPurifier" => "净", "Socket" => "插",
        "Vacuum" => "扫", "WaterHeater" => "热", "Airer" => "晾", "Washer" => "洗", "Lock" => "锁",
        _ => "•"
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

    private static void DrawLabel(SKCanvas canvas, string text, float x, float y, float size, SKColor color, bool bold = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var font = LabelFont(size);
        // 每次绘制都显式设定字重，避免复用的字体对象把粗体状态带给后面的普通标签
        font.Embolden = bold;
        using var paint = new SKPaint { Color = color, IsAntialias = true };
        canvas.DrawText(text, x, y + size * 0.35f, SKTextAlign.Center, font, paint);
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
        // 门窗不能贴到墙头，否则 3D 上会切到转角
        if (hi - lo < 0.35)
        {
            UpdateStatus("这段墙太短，放不下门窗");
            return;
        }
        var kindMax = _doorIsWindow ? WindowWidthMax : _doorMain ? 1.2 : 1.0;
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
        var bay = _doorIsWindow && _windowStyle == FloorPlanDocument.OpeningDto.WindowStyleBay;
        var floor = _doorIsWindow && _windowStyle == FloorPlanDocument.OpeningDto.WindowStyleFloor;
        wall.Openings.Add(new FloorPlanDocument.OpeningDto
        {
            From = Math.Round(from, 3),
            To = Math.Round(to, 3),
            Sill = _doorIsWindow ? (floor ? 0 : bay ? BayWindowSill : NormalWindowSill) : 0,
            Top = _doorIsWindow
                ? (_windowStyle == FloorPlanDocument.OpeningDto.WindowStyleNormal ? NormalWindowTop : FloorWindowTop)
                : _doorMain ? 2.1 : 2.05,
            Kind = _doorIsWindow ? "Window" : "Door",
            Category = _doorIsWindow
                ? FloorPlanDocument.OpeningDto.CategoryWindow
                : _doorMain
                    ? FloorPlanDocument.OpeningDto.CategoryMainDoor
                    : FloorPlanDocument.OpeningDto.CategoryInnerDoor,
            WindowStyle = _doorIsWindow ? _windowStyle : null,
            HingeAtEnd = hingeAtEnd ?? _doorHingeAtEnd,
            Side = side ?? _doorSide,
            // 新放的窗默认带帘：属性里那枚勾默认就是选上的
            HasCurtain = _doorIsWindow ? true : null,
            Tone = _doorIsWindow ? null : (_doorMain ? _doorToneMain : _doorToneInner)
        });
        wall.Openings = wall.Openings.OrderBy(o => o.From).ToList();
        // 落位后直接选中这扇门/窗，方便马上微调宽度和开启方向
        _selection = ("opening", 0);
        _selOpeningWall = wall;
        _selOpening = wall.Openings.FirstOrDefault(o => Math.Abs(o.From - Math.Round(from, 3)) < 0.001);
        BuildProps();
        RenderCanvas();
        UpdateStatus(_doorIsWindow
            ? (_windowStyle switch
            {
                FloorPlanDocument.OpeningDto.WindowStyleFloor => "已放置落地窗",
                FloorPlanDocument.OpeningDto.WindowStyleBay => "已放置飘窗",
                _ => "已放置普通窗"
            })
            : _doorMain ? "已放置大门" : "已放置室内门");
    }

    // ---------- 已落位门窗：沿墙拖动改位置 / 拖两端改宽度 ----------

    /// <summary>门窗大类的宽度上限：大门 1.2m、室内门 1.0m；窗户不设上限，只受墙长约束。</summary>
    private static double MaxWidthFor(FloorPlanDocument.OpeningDto op) => op.ResolveCategory() switch
    {
        FloorPlanDocument.OpeningDto.CategoryWindow => double.PositiveInfinity,
        FloorPlanDocument.OpeningDto.CategoryMainDoor => 1.2,
        _ => 1.0
    };

    private static string CategoryLabel(FloorPlanDocument.OpeningDto op) => op.ResolveCategory() switch
    {
        FloorPlanDocument.OpeningDto.CategoryWindow => "窗户",
        FloorPlanDocument.OpeningDto.CategoryMainDoor => "大门",
        _ => "室内门"
    };

    /// <summary>点中门窗时判断抓的是哪一端：-1 起点端、1 终点端、0 洞内（整体平移）。</summary>
    private int OpeningEdgeAt(FloorPlanDocument.WallDto wall, FloorPlanDocument.OpeningDto op, Point m)
    {
        var tol = 11 / Math.Max(1, _scale);
        var along = wall.AlongX ? m.X : m.Y;
        var f = Math.Min(op.From, op.To);
        var t = Math.Max(op.From, op.To);
        var dF = Math.Abs(along - f);
        var dT = Math.Abs(along - t);
        if (Math.Min(dF, dT) > tol) return 0;
        return dF <= dT ? -1 : 1;
    }

    /// <summary>开始拖这扇门窗：抓在两端 = 改宽度，抓在洞内 = 沿墙平移。</summary>
    private void BeginOpeningDrag(FloorPlanDocument.WallDto wall, FloorPlanDocument.OpeningDto op, Point m, Point pixel)
    {
        var f = Math.Min(op.From, op.To);
        var t = Math.Max(op.From, op.To);
        _opDragWall = wall;
        _opDragOp = op;
        _opDragPushed = false;
        _opDragStartPixel = pixel;
        _opDragWidth = t - f;
        var edge = OpeningEdgeAt(wall, op, m);
        if (edge != 0)
        {
            _opDragEnd = edge > 0;
            _opDragFixed = edge > 0 ? f : t;
            _drag = DragMode.ResizeOpening;
            CanvasHost.Cursor = new Cursor(wall.AlongX ? StandardCursorType.SizeWestEast : StandardCursorType.SizeNorthSouth);
            var maxWidth = MaxWidthFor(op);
            UpdateStatus(double.IsInfinity(maxWidth)
                ? $"拖两端改宽度（{CategoryLabel(op)}不限宽，墙有多长就能拉多长），拖洞内是挪位置"
                : $"拖两端改宽度（{CategoryLabel(op)}最宽 {maxWidth * 1000:0} mm），拖洞内是挪位置");
        }
        else
        {
            var along = wall.AlongX ? m.X : m.Y;
            _opDragGrab = Math.Clamp(along - f, 0, Math.Max(0, t - f));
            _drag = DragMode.MoveOpening;
            CanvasHost.Cursor = new Cursor(StandardCursorType.SizeAll);
            UpdateStatus("沿墙拖动这扇门窗改位置；拖两端可以改宽度");
        }
    }

    /// <summary>走够 3px 才算真的开始拖：单击门窗只是选中，不会把洞口挪歪。</summary>
    private bool PastOpeningDragSlop(Point pixel) =>
        _opDragPushed ||
        Math.Abs(pixel.X - _opDragStartPixel.X) + Math.Abs(pixel.Y - _opDragStartPixel.Y) >= 3;

    /// <summary>
    /// 给一段 width 宽的洞口找合法起点：夹在墙内、避开同一面墙上的其他门窗，
    /// 首选位置被占就推到邻居另一侧。
    /// </summary>
    private static double ClampOpeningSpan(FloorPlanDocument.WallDto wall, FloorPlanDocument.OpeningDto self,
        double desiredFrom, double width)
    {
        var lo = Math.Min(wall.From, wall.To) + 0.05;
        var hi = Math.Max(wall.From, wall.To) - 0.05;
        var maxFrom = Math.Max(lo, hi - width);
        var from = Math.Clamp(desiredFrom, lo, maxFrom);

        var others = wall.Openings
            .Where(o => !ReferenceEquals(o, self))
            .Select(o => (F: Math.Min(o.From, o.To), T: Math.Max(o.From, o.To)))
            .OrderBy(o => o.F)
            .ToList();

        for (var pass = 0; pass < 2; pass++)
        {
            foreach (var o in others)
            {
                if (from + width <= o.F - 0.02 || from >= o.T + 0.02) continue;
                from = desiredFrom + width / 2 < (o.F + o.T) / 2 ? o.F - 0.02 - width : o.T + 0.02;
            }

            from = Math.Clamp(from, lo, maxFrom);
        }

        return from;
    }

    /// <summary>以洞口中心为锚改一扇门窗的宽度，自动夹进墙内、避开邻居；返回是否有变化。</summary>
    private bool SetOpeningWidth(FloorPlanDocument.WallDto wall, FloorPlanDocument.OpeningDto op, double width)
    {
        var lo = Math.Min(wall.From, wall.To) + 0.05;
        var hi = Math.Max(wall.From, wall.To) - 0.05;
        var f = Math.Min(op.From, op.To);
        var t = Math.Max(op.From, op.To);
        // 上限取「类别上限」和「当前已经更宽」里的大者：拖窄的手感不会被旧尺寸卡住
        var cap = Math.Max(MaxWidthFor(op), t - f);
        width = Math.Clamp(width, 0.35, Math.Max(0.35, Math.Min(cap, hi - lo)));
        var from = ClampOpeningSpan(wall, op, (f + t) / 2 - width / 2, width);
        if (Math.Abs(from - f) < 5e-4 && Math.Abs(width - (t - f)) < 5e-4) return false;

        var keepOrder = op.From <= op.To;
        op.From = Math.Round(keepOrder ? from : from + width, 3);
        op.To = Math.Round(keepOrder ? from + width : from, 3);
        return true;
    }

    /// <summary>沿墙平移：保持宽度不变，鼠标抓点跟着走，贴到墙头或邻居就停。</summary>
    private bool DragOpeningAlongWall(Point m)
    {
        if (_opDragWall is not { } wall || _opDragOp is not { } op) return false;
        var lo = Math.Min(wall.From, wall.To) + 0.05;
        var hi = Math.Max(wall.From, wall.To) - 0.05;
        var width = Math.Min(_opDragWidth, Math.Max(0.35, hi - lo));
        var along = wall.AlongX ? m.X : m.Y;
        var from = ClampOpeningSpan(wall, op, Math.Round(along - _opDragGrab, 3), width);
        var f = Math.Min(op.From, op.To);
        if (Math.Abs(from - f) < 5e-4) return false;

        if (!_opDragPushed)
        {
            PushHistory();
            _opDragPushed = true;
        }

        var keepOrder = op.From <= op.To;
        op.From = Math.Round(keepOrder ? from : from + width, 3);
        op.To = Math.Round(keepOrder ? from + width : from, 3);
        AfterOpeningEdited(op, widthChanged: false);
        return true;
    }

    /// <summary>拖两端改宽：另一端钉住，只让被拖的那一端在墙内、邻居之间伸缩。</summary>
    private bool ResizeOpeningEdge(Point m)
    {
        if (_opDragWall is not { } wall || _opDragOp is not { } op) return false;
        var lo = Math.Min(wall.From, wall.To) + 0.05;
        var hi = Math.Max(wall.From, wall.To) - 0.05;
        var along = wall.AlongX ? m.X : m.Y;
        const double minWidth = 0.35;

        // 同墙邻居限制：只夹朝自己这一侧的邻居，拖到头就停，不会压到别的门窗
        var leftLimit = lo;
        var rightLimit = hi;
        foreach (var o in wall.Openings)
        {
            if (ReferenceEquals(o, op)) continue;
            var of = Math.Min(o.From, o.To);
            var ot = Math.Max(o.From, o.To);
            if (ot <= _opDragFixed + 0.001) leftLimit = Math.Max(leftLimit, ot + 0.02);
            else if (of >= _opDragFixed - 0.001) rightLimit = Math.Min(rightLimit, of - 0.02);
        }

        var maxWidth = Math.Max(minWidth, Math.Max(_opDragWidth, MaxWidthFor(op)));
        double newFrom, newTo;
        if (_opDragEnd)
        {
            var lower = _opDragFixed + minWidth;
            var upper = Math.Max(lower, Math.Min(rightLimit, _opDragFixed + maxWidth));
            newTo = Math.Clamp(along, lower, upper);
            newFrom = _opDragFixed;
        }
        else
        {
            var upper = _opDragFixed - minWidth;
            var lower = Math.Min(upper, Math.Max(leftLimit, _opDragFixed - maxWidth));
            newFrom = Math.Clamp(along, lower, upper);
            newTo = _opDragFixed;
        }

        newFrom = Math.Round(newFrom, 3);
        newTo = Math.Round(newTo, 3);
        if (Math.Abs(newFrom - Math.Min(op.From, op.To)) < 5e-4 &&
            Math.Abs(newTo - Math.Max(op.From, op.To)) < 5e-4) return false;

        if (!_opDragPushed)
        {
            PushHistory();
            _opDragPushed = true;
        }

        var keepOrder = op.From <= op.To;
        op.From = keepOrder ? newFrom : newTo;
        op.To = keepOrder ? newTo : newFrom;
        AfterOpeningEdited(op, widthChanged: true);
        return true;
    }

    /// <summary>改完一扇门窗后的收尾：记住这一类门窗的宽度；只有真的改了宽度才按开关同步到同类。</summary>
    private void AfterOpeningEdited(FloorPlanDocument.OpeningDto op, bool widthChanged)
    {
        RememberOpeningWidth(op);
        if (widthChanged && _doc.LinkOpeningWidth) SyncOpeningWidthToSameKind(op, pushHistory: false);
    }

    /// <summary>把这次改出的宽度记成这类门窗的落位宽度，下次放置直接沿用。</summary>
    private void RememberOpeningWidth(FloorPlanDocument.OpeningDto op)
    {
        var w = Math.Abs(op.To - op.From);
        switch (op.ResolveCategory())
        {
            case FloorPlanDocument.OpeningDto.CategoryWindow: _doorWidthWindow = w; break;
            case FloorPlanDocument.OpeningDto.CategoryMainDoor: _doorWidthMain = w; break;
            default: _doorWidthInner = w; break;
        }

        SyncDoorWidthNum();
    }

    /// <summary>
    /// 把这一扇门窗的宽度对齐到所有同类：大门只同步大门、室内门只同步室内门、窗户只同步窗户。
    /// 每扇门在自己的墙上居中收放，放不下就按墙和邻居夹短，不会互相压洞。
    /// </summary>
    private int SyncOpeningWidthToSameKind(FloorPlanDocument.OpeningDto source, bool pushHistory = true)
    {
        var category = source.ResolveCategory();
        var width = Math.Clamp(Math.Abs(source.To - source.From), 0.35, MaxWidthFor(source));

        var targets = new List<(FloorPlanDocument.WallDto Wall, FloorPlanDocument.OpeningDto Op, double Width)>();
        foreach (var wall in _doc.Walls)
        {
            var lo = Math.Min(wall.From, wall.To) + 0.05;
            var hi = Math.Max(wall.From, wall.To) - 0.05;
            foreach (var op in wall.Openings)
            {
                if (ReferenceEquals(op, source) || op.ResolveCategory() != category) continue;
                var target = Math.Clamp(width, 0.35, Math.Max(0.35, hi - lo));
                if (Math.Abs(target - Math.Abs(op.To - op.From)) < 5e-4) continue;
                targets.Add((wall, op, target));
            }
        }

        if (targets.Count == 0) return 0;
        if (pushHistory) PushHistory();

        var changed = 0;
        foreach (var (wall, op, target) in targets)
        {
            if (SetOpeningWidth(wall, op, target)) changed++;
        }

        return changed;
    }

    /// <summary>家具绕中心的实际旋转角（度，顺时针）：默认正面朝向 + 面板里加的旋转角。</summary>
    private static double FurnitureAngle(FloorPlanDocument.FurnitureDto f) =>
        FurnitureOrientation.Of(f.Kind, f.W, f.D, f.Flipped).Angle + f.Angle;

    /// <summary>家具本地坐标（未旋转，中心为原点）→ 世界坐标（米）。</summary>
    private static (double X, double Y) FurnitureLocalToWorld(FloorPlanDocument.FurnitureDto f, double u, double v)
    {
        var a = FurnitureAngle(f) * Math.PI / 180;
        var cos = Math.Cos(a);
        var sin = Math.Sin(a);
        var cx = f.X + f.W / 2;
        var cy = f.Y + f.D / 2;
        return (cx + u * cos - v * sin, cy + u * sin + v * cos);
    }

    /// <summary>世界坐标（米）→ 家具本地坐标（未旋转，中心为原点）。</summary>
    private static (double U, double V) FurnitureWorldToLocal(FloorPlanDocument.FurnitureDto f, double x, double y)
    {
        var a = -FurnitureAngle(f) * Math.PI / 180;
        var cos = Math.Cos(a);
        var sin = Math.Sin(a);
        var dx = x - (f.X + f.W / 2);
        var dy = y - (f.Y + f.D / 2);
        return (dx * cos - dy * sin, dx * sin + dy * cos);
    }

    /// <summary>家具四个角的世界坐标：左上 / 右上 / 左下 / 右下（按本地坐标顺序）。</summary>
    private static (double X, double Y)[] FurnitureCorners(FloorPlanDocument.FurnitureDto f)
    {
        var orient = FurnitureOrientation.Of(f.Kind, f.W, f.D, f.Flipped);
        var hw = orient.Width / 2;
        var hd = orient.Depth / 2;
        return
        [
            FurnitureLocalToWorld(f, -hw, -hd),
            FurnitureLocalToWorld(f, hw, -hd),
            FurnitureLocalToWorld(f, -hw, hd),
            FurnitureLocalToWorld(f, hw, hd)
        ];
    }

    /// <summary>选中家具时旋转圆点挂在本地上方多少米。</summary>
    private const double RotateKnobOffset = 0.26;

    /// <summary>旋转圆点的世界坐标：挂在本地上方那条边的正中间。</summary>
    private static (double X, double Y) FurnitureRotateKnob(FloorPlanDocument.FurnitureDto f)
    {
        var orient = FurnitureOrientation.Of(f.Kind, f.W, f.D, f.Flipped);
        return FurnitureLocalToWorld(f, 0, -(orient.Depth / 2 + RotateKnobOffset));
    }

    /// <summary>家具是否转过角度：转过之后吸附、包围盒这些按轴对齐的算法都不再适用。</summary>
    private static bool IsTurned(FloorPlanDocument.FurnitureDto f) => Math.Abs(f.Angle) > 0.05;

    /// <summary>选中家具时在正面画一个小箭头，标明门 / 靠背 / 屏幕朝向哪一面。</summary>
    private static void DrawFurnitureFrontArrow(SKCanvas canvas, FloorPlanDocument.FurnitureDto f,
        CanvasPalette pal, Func<float, float> px, Func<float, float> py, Func<float, float> sl)
    {
        var orient = FurnitureOrientation.Of(f.Kind, f.W, f.D, f.Flipped);
        // 正面就是本地 +V 那一侧；转过角度之后箭头跟着家具一起转，不能再用世界方位算
        var hd = orient.Depth / 2;
        var (tx, ty) = FurnitureLocalToWorld(f, 0, hd + 0.04);
        var (b1x, b1y) = FurnitureLocalToWorld(f, -0.10, hd - 0.18);
        var (b2x, b2y) = FurnitureLocalToWorld(f, 0.10, hd - 0.18);

        using var path = new SKPath();
        path.MoveTo(px((float)tx), py((float)ty));
        path.LineTo(px((float)b1x), py((float)b1y));
        path.LineTo(px((float)b2x), py((float)b2y));
        path.Close();
        using var fill = new SKPaint { Color = pal.Selection.WithAlpha(0xB8), IsAntialias = true };
        canvas.DrawPath(path, fill);
    }

    /// <summary>按家具类型画俯视图形状：床带枕头、沙发带扶手靠背、洁具带盆腔、灯具是圆……不再一律圆角块。</summary>
    private void DrawFurnitureShape(SKCanvas canvas, string kind, float x, float y, float w, float h, CanvasPalette pal,
        double worldW = 0.5, double worldH = 0.5, FloorPlanDocument.FurnitureDto? dto = null)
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

        // 门叶按宽度分：每 0.55 m 一扇，宽度变了就加 / 减门，不把单扇门拉长。
        // 门缝画成垂直短线（垂直于正面），把手在正面边缘留一个小凸点。
        int LeafCount(double length, double perLeaf, int min, int max) =>
            Math.Clamp((int)Math.Round(length / perLeaf), min, max);
        void FrontDoors(int leaves, float frontY)
        {
            for (var i = 1; i < leaves; i++)
            {
                var sx = x + w * i / leaves;
                LN(sx, y + h * 0.06f, sx, frontY - h * 0.04f);
            }
            for (var i = 0; i < leaves; i++)
            {
                var hx = x + w * (i + 0.5f) / leaves;
                LN(hx, frontY - h * 0.02f, hx, frontY + h * 0.05f);
            }
        }
        void DrawerFronts(int count)
        {
            for (var i = 1; i < count; i++)
                LN(x + w * 0.05f, y + h * i / count, x + w * 0.95f, y + h * i / count);
            for (var i = 0; i < count; i++)
            {
                var hy = y + h * (i + 0.72f) / count;
                LN(x + w * 0.38f, hy, x + w * 0.62f, hy);
            }
        }

        switch (kind)
        {
            case "Bed":
                RR(x, y, w, h, 3 * rs);
                // 床头永远在本地 v=0 那边（画布上方）；换向由旋转画布完成，不因宽高比改边
                RR(x + w * 0.08f, y + h * 0.05f, w * 0.36f, h * 0.10f, 2 * rs);
                RR(x + w * 0.56f, y + h * 0.05f, w * 0.36f, h * 0.10f, 2 * rs);
                LN(x + w * 0.04f, y + h * 0.26f, x + w * 0.96f, y + h * 0.26f);
                break;
            case "Sofa":
                RR(x, y, w, h, 4 * rs);
                // 靠背永远在上方（本地后侧），扶手在左右
                RR(x, y, w, h * 0.24f, 4 * rs);
                RR(x, y + h * 0.24f, w * 0.12f, h * 0.76f, 3 * rs);
                RR(x + w * 0.88f, y + h * 0.24f, w * 0.12f, h * 0.76f, 3 * rs);
                break;
            case "BeanBag":
                // 懒人沙发：一团没棱角的圆豆袋，靠背一侧压一条弧线
                EL(x + w / 2, y + h / 2, w * 0.46f, h * 0.44f);
                EL(x + w / 2, y + h * 0.34f, w * 0.3f, h * 0.2f);
                break;
            case "PcCase":
                // 电脑主机：窄机箱，侧板画一块玻璃窗，里面两道风扇环
                RR(x, y, w, h, 2 * rs);
                RR(x + w * 0.16f, y + h * 0.16f, w * 0.68f, h * 0.68f, 1.5f * rs);
                CI(x + w * 0.44f, y + h * 0.36f, m * 0.12f);
                CI(x + w * 0.44f, y + h * 0.64f, m * 0.12f);
                break;
            case "DiningTable":
                // 餐桌是长条桌：画圆角矩形，别画成椭圆
                RR(x, y, w, h, Math.Min(3 * rs, m * 0.08f));
                break;
            case "RoundDiningTable":
                // 圆餐桌：圆台面 + 四把餐椅沿桌沿围坐
                CI(x + w / 2, y + h / 2, m / 2);
                for (var i = 0; i < 4; i++)
                {
                    var a = Math.PI / 4 + i * Math.PI / 2;
                    CI(
                        x + w / 2 + (float)Math.Cos(a) * m * 0.66f,
                        y + h / 2 + (float)Math.Sin(a) * m * 0.66f,
                        m * 0.12f);
                }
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
            case "KitchenIsland":
                // 岛台：外挑台面 + 坐人那侧镂空，只画台面边和背侧门叶
                RR(x, y, w, h, 2 * rs);
                RR(x + w * 0.04f, y + h * 0.08f, w * 0.92f, h * 0.62f, 1 * rs);
                FrontDoors(LeafCount(worldW, 0.6, 1, 6), y + h * 0.92f);
                break;
            case "BathroomVanity":
                RR(x, y, w, h, 2 * rs);
                EL(x + w / 2, y + h * 0.45f, w * 0.3f, h * 0.24f);
                LN(x + w * 0.08f, y + h * 0.78f, x + w * 0.92f, y + h * 0.78f);
                break;
            case "GasWaterHeater":
                RR(x, y, w, h, 2 * rs);
                LN(x + w * 0.1f, y + h * 0.3f, x + w * 0.9f, y + h * 0.3f);
                CI(x + w * 0.72f, y + h * 0.66f, m * 0.1f);
                break;
            case "ElectricWaterHeater":
                // 横桶：俯视是一条两头圆的胶囊
                RR(x, y, w, h, h / 2);
                LN(x + w * 0.3f, y + h * 0.15f, x + w * 0.3f, y + h * 0.85f);
                LN(x + w * 0.7f, y + h * 0.15f, x + w * 0.7f, y + h * 0.85f);
                break;
            case "RangeHood":
                RR(x, y, w, h, 2 * rs);
                RR(x + w * 0.22f, y + h * 0.28f, w * 0.56f, h * 0.44f, 1 * rs);
                break;
            case "AirPurifier":
                RR(x, y, w, h, m * 0.3f);
                CI(x + w / 2, y + h * 0.3f, m * 0.16f);
                break;
            case "Cylinder":
            case "Sphere":
            case "Disc":
                CI(x + w / 2, y + h / 2, m / 2);
                break;
            case "Vanity":
                RR(x, y, w, h, 2 * rs);
                // 洗手台正面在下沿：一扇柜门 + 把手
                FrontDoors(1, y + h);
                CI(x + w / 2, y + h * 0.55f, m * 0.26f);
                break;
            case "Shower":
                RR(x, y, w, h, 2 * rs);
                CI(x + w / 2, y + h / 2, m * 0.07f);
                LN(x + w * 0.12f, y + h * 0.12f, x + w * 0.3f, y + h * 0.3f);
                break;
            case "WashingMachine":
                RR(x, y, w, h, 2 * rs);
                CI(x + w / 2, y + h * 0.45f, m * 0.3f);
                // 下沿是正面：画控制条，换向时跟着转到新的一面
                LN(x + w * 0.12f, y + h * 0.9f, x + w * 0.88f, y + h * 0.9f);
                break;
            case "WasherDryerStack":
                // 上下两台叠放：两个同心的圆舱门，从俯视图上直接读成洗烘套装
                RR(x, y, w, h, 2 * rs);
                EL(x + w / 2, y + h * 0.3f, w * 0.26f, h * 0.18f);
                EL(x + w / 2, y + h * 0.7f, w * 0.26f, h * 0.18f);
                LN(x + w * 0.2f, y + h * 0.5f, x + w * 0.8f, y + h * 0.5f);
                break;
            case "Dishwasher":
                // 嵌入式：门板和柜门齐平，画一道控制条 + 内腔
                RR(x, y, w, h, 2 * rs);
                LN(x + w * 0.08f, y + h * 0.2f, x + w * 0.92f, y + h * 0.2f);
                RR(x + w * 0.14f, y + h * 0.34f, w * 0.72f, h * 0.44f, 2 * rs);
                break;
            case "CountertopDishwasher":
                RR(x, y, w, h, 5 * rs);
                CI(x + w / 2, y + h * 0.55f, m * 0.24f);
                LN(x + w * 0.18f, y + h * 0.22f, x + w * 0.82f, y + h * 0.22f);
                break;
            case "MirrorCabinet":
                RR(x, y, w, h, 1.5f * rs);
                // 镜面：一条斜向高光
                LN(x + w * 0.18f, y + h * 0.86f, x + w * 0.52f, y + h * 0.14f);
                LN(x + w * 0.42f, y + h * 0.86f, x + w * 0.76f, y + h * 0.14f);
                break;
            case "CeilingAc":
                RR(x, y, w, h, 2 * rs);
                // 风管机底面：几道出风格栅
                LN(x + w * 0.06f, y + h * 0.32f, x + w * 0.94f, y + h * 0.32f);
                LN(x + w * 0.06f, y + h * 0.5f, x + w * 0.94f, y + h * 0.5f);
                LN(x + w * 0.06f, y + h * 0.68f, x + w * 0.94f, y + h * 0.68f);
                break;
            case "LightStrip":
                // 灯带：细长一条，中间压一道亮线
                RR(x, y, w, h, h / 2);
                LN(x + w * 0.06f, y + h / 2, x + w * 0.94f, y + h / 2);
                break;
            case "SquatToilet":
                RR(x, y, w, h, 3 * rs);
                EL(x + w / 2, y + h * 0.62f, w * 0.26f, h * 0.24f);
                break;
            case "Pegboard":
            {
                // 洞洞板：薄板 + 满板小孔；黑色板面压深底，开了边框灯带就沿板边勾一圈暖光
                RR(x, y, w, h, 2 * rs);
                var dark = dto?.DarkBoard == true;
                if (dark)
                {
                    using var darkFill = new SKPaint { Color = new SKColor(0x26, 0x2A, 0x33, 0xF0), IsAntialias = true };
                    canvas.DrawRoundRect(x + rs, y + rs, Math.Max(1f, w - 2 * rs), Math.Max(1f, h - 2 * rs),
                        2 * rs, 2 * rs, darkFill);
                    canvas.DrawRoundRect(x, y, w, h, 2 * rs, 2 * rs, stroke);
                }
                if (h > 12 * rs && w > 12 * rs)
                {
                    var cols = Math.Clamp((int)Math.Round(w / (9 * rs)), 3, 10);
                    var rows = Math.Clamp((int)Math.Round(h / (9 * rs)), 3, 10);
                    var holeColor = dark ? new SKColor(0x9A, 0xA3, 0xB5, 0xAA) : pal.FurnStroke.WithAlpha(0x99);
                    using var hole = new SKPaint { Color = holeColor, IsAntialias = true };
                    for (var i = 1; i < cols; i++)
                    for (var j = 1; j < rows; j++)
                        canvas.DrawCircle(x + w * i / cols, y + h * j / rows, Math.Max(0.8f, 1.2f * rs), hole);
                }
                if (dto?.EdgeLight == true)
                {
                    using var glow = new SKPaint
                    {
                        Style = SKPaintStyle.Stroke,
                        StrokeWidth = Math.Max(1.4f, 1.9f * rs),
                        Color = new SKColor(0xF2, 0xB4, 0x5E, 0xE6),
                        IsAntialias = true
                    };
                    canvas.DrawRoundRect(x + 1.5f * rs, y + 1.5f * rs,
                        Math.Max(1f, w - 3 * rs), Math.Max(1f, h - 3 * rs), 2 * rs, 2 * rs, glow);
                }
                break;
            }
            case "ShowerHead":
                CI(x + w / 2, y + h * 0.5f, m * 0.28f);
                CI(x + w / 2, y + h * 0.5f, m * 0.1f);
                break;
            case "Fridge":
                // 十字门冰箱：正面十字门缝，无把手
                RR(x, y, w, h, 2 * rs);
                LN(x + w * 0.08f, y + h * 0.42f, x + w * 0.92f, y + h * 0.42f);
                LN(x + w * 0.5f, y + h * 0.06f, x + w * 0.5f, y + h * 0.94f);
                break;
            case "KitchenCounter":
            case "WallCabinet":
            {
                // 一字型台面：柜门按宽度分叶；水槽 / 灶眼按「左 / 中 / 右」摆在台面上。
                RR(x, y, w, h, 0);

                var leaves = LeafCount(worldW, 0.6, 1, 6);
                for (var i = 1; i < leaves; i++)
                {
                    var sx = x + w * i / leaves;
                    LN(sx, y + h - 9 * rs, sx, y + h - 2 * rs);
                }

                // 水槽 / 灶眼：0 左、1 中、2 右，-1 不放；吊柜不摆这些
                void Fixture(int at, bool sink)
                {
                    if (at < 0) return;
                    var fx = x + w * (at == 0 ? 0.22f : at == 1 ? 0.5f : 0.78f);
                    var fy = y + h * 0.52f;
                    var r = Math.Max(2.5f, Math.Min(h, w) * 0.3f);
                    if (sink)
                    {
                        CI(fx, fy, r);
                    }
                    else
                    {
                        var g = Math.Max(2f, r * 0.52f);
                        CI(fx - r * 0.55f, fy, g);
                        CI(fx + r * 0.55f, fy, g);
                    }
                }
                if (kind == "KitchenCounter")
                {
                    Fixture(dto?.SinkAt ?? 1, true);
                    Fixture(dto?.StoveAt ?? -1, false);
                }
                break;
            }
            case "Bookshelf":
            case "Shelf":
                RR(x, y, w, h, 0);
                // 开放格：正面在下沿，书格随宽度增减
                var bays = LeafCount(worldW, 0.45, 1, 5);
                for (var i = 1; i < bays; i++)
                {
                    var bx = x + w * i / bays;
                    LN(bx, y + h * 0.08f, bx, y + h * 0.90f);
                }
                LN(x + w * 0.05f, y + h * 0.90f, x + w * 0.95f, y + h * 0.90f);
                break;
            case "Wardrobe":
                RR(x, y, w, h, 0);
                // 正面（门面）在本地下方：门叶随宽度增减，换向只转画布
                FrontDoors(LeafCount(worldW, 0.55, 1, 6), y + h);
                break;
            case "Sideboard":
                // 餐边柜：和衣柜同样是门面柜，门叶按宽度分，比衣柜密一档
                RR(x, y, w, h, 0);
                FrontDoors(LeafCount(worldW, 0.5, 1, 6), y + h);
                break;
            case "ShoeCabinet":
                // 鞋柜：薄柜，进深浅，门叶更窄
                RR(x, y, w, h, 0);
                FrontDoors(LeafCount(worldW, 0.45, 1, 4), y + h);
                break;
            case "TvCabinet":
                // 电视柜：直角柜体，正面门缝；宽度变了门叶数量跟着变
                RR(x, y, w, h, 0);
                FrontDoors(LeafCount(worldW, 0.7, 1, 4), y + h);
                break;
            case "Nightstand":
                // 床头柜：直角小块，一道抽屉缝
                RR(x, y, w, h, 0);
                DrawerFronts(1);
                break;
            case "Dresser":
                // 斗柜：直角柜体，三道抽屉
                RR(x, y, w, h, 0);
                DrawerFronts(3);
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
            case "CeilingLamp":
                // 吸顶灯：贴顶薄盘，圆形画圆盘、方形画圆角方盘，盘面内圈一道发光边
                if (dto is { SquareLamp: true })
                {
                    RR(x + w * 0.08f, y + h * 0.08f, w * 0.84f, h * 0.84f, m * 0.12f);
                    RR(x + w * 0.22f, y + h * 0.22f, w * 0.56f, h * 0.56f, m * 0.08f);
                }
                else
                {
                    CI(x + w / 2, y + h / 2, m * 0.42f);
                    canvas.DrawCircle(x + w / 2, y + h / 2, m * 0.22f, stroke);
                }
                break;
            case "Plant":
                CI(x + w / 2, y + h / 2, m / 2);
                canvas.DrawCircle(x + w / 2, y + h / 2, m * 0.26f, stroke);
                break;
            case "AirConditioner":
                RR(x, y, w, h, m / 2);
                LN(x + w * 0.1f, y + h * 0.65f, x + w * 0.9f, y + h * 0.65f);
                break;
            case "AirConditionerFloor":
                // 立式空调：俯视是一块窄长方，沿长边画几道格栅，和挂机的扁条分开
                RR(x, y, w, h, 2 * rs);
                if (vertical)
                {
                    LN(x + w * 0.5f, y + h * 0.12f, x + w * 0.5f, y + h * 0.88f);
                    LN(x + w * 0.22f, y + h * 0.3f, x + w * 0.78f, y + h * 0.3f);
                    LN(x + w * 0.22f, y + h * 0.5f, x + w * 0.78f, y + h * 0.5f);
                    LN(x + w * 0.22f, y + h * 0.7f, x + w * 0.78f, y + h * 0.7f);
                }
                else
                {
                    LN(x + w * 0.12f, y + h * 0.5f, x + w * 0.88f, y + h * 0.5f);
                    LN(x + w * 0.3f, y + h * 0.22f, x + w * 0.3f, y + h * 0.78f);
                    LN(x + w * 0.5f, y + h * 0.22f, x + w * 0.5f, y + h * 0.78f);
                    LN(x + w * 0.7f, y + h * 0.22f, x + w * 0.7f, y + h * 0.78f);
                }
                break;
            case "RobotVacuum":
                // 扫地机基站：方底座 + 靠墙那道充电条，扫地机画成停在中间的圆盘
                RR(x, y, w, h, 2.5f * rs);
                RR(x + w * 0.08f, y + h * 0.06f, w * 0.84f, h * 0.16f, 1.5f * rs);
                CI(x + w * 0.5f, y + h * 0.62f, m * 0.28f);
                CI(x + w * 0.5f, y + h * 0.62f, m * 0.08f);
                break;
            case "Tv":
            case "Monitor":
            case "Mirror":
            case "WallArt":
            case "Curtain":
                RR(x, y, w, h, 1 * rs);
                break;
            case "ComputerDesk":
                // 电脑桌：薄桌面 + 两侧升降立柱，中间一道横梁，无抽屉
                RR(x, y, w, h, 2 * rs);
                RR(x + w * 0.06f, y + h * 0.1f, w * 0.12f, h * 0.8f, 1 * rs);
                RR(x + w * 0.82f, y + h * 0.1f, w * 0.12f, h * 0.8f, 1 * rs);
                LN(x + w * 0.18f, y + h * 0.5f, x + w * 0.82f, y + h * 0.5f);
                break;
            default:
                RR(x, y, w, h, 3 * rs);
                break;
        }
    }

    /// <summary>飘窗：窗洞外侧挑出的三面玻璃，平面画成从墙线向外的矩形，双线表示玻璃。</summary>
    private void DrawBayWindowGlyph(SKCanvas canvas, FloorPlanDocument.WallDto wall, double f, double t, int sign,
        SKColor color, Func<double, float> px, Func<double, float> py)
    {
        if (t - f < 0.12) return;
        var rs = (float)_renderScale;
        var depth = FloorPlanDocument.OpeningDto.BayDepth;

        void ThreeSides(double d, float width)
        {
            var at = wall.At + sign * d;
            using var paint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = width,
                Color = color,
                IsAntialias = true,
                StrokeCap = SKStrokeCap.Round
            };
            if (wall.AlongX)
            {
                canvas.DrawLine(px(f), py(wall.At), px(f), py(at), paint);
                canvas.DrawLine(px(f), py(at), px(t), py(at), paint);
                canvas.DrawLine(px(t), py(at), px(t), py(wall.At), paint);
            }
            else
            {
                canvas.DrawLine(px(wall.At), py(f), px(at), py(f), paint);
                canvas.DrawLine(px(at), py(f), px(at), py(t), paint);
                canvas.DrawLine(px(at), py(t), px(wall.At), py(t), paint);
            }
        }

        ThreeSides(depth, Math.Max(1.8f, 2.2f * rs));
        ThreeSides(depth - 0.06, Math.Max(1f, 1.2f * rs));
    }

    /// <summary>
    /// 飘窗往墙外挑的方向：先看墙两侧哪边是屋里，往屋外挑；
    /// 两侧都算不清（还没画房间、或正好落在两间房之间）时朝远离户型中心的一侧。
    /// </summary>
    private int BayOutwardSign(FloorPlanDocument.WallDto wall, double mid)
    {
        const double probe = 0.25;
        var alongX = wall.AlongX;
        var posIn = PointInAnyRoom(alongX ? mid : wall.At + probe, alongX ? wall.At + probe : mid);
        var negIn = PointInAnyRoom(alongX ? mid : wall.At - probe, alongX ? wall.At - probe : mid);
        if (posIn != negIn) return posIn ? -1 : 1;

        var (x0, y0, x1, y1) = ContentBounds();
        return alongX
            ? (wall.At >= (y0 + y1) / 2 ? 1 : -1)
            : (wall.At >= (x0 + x1) / 2 ? 1 : -1);
    }

    private bool PointInAnyRoom(double x, double y)
    {
        var p = new Point(x, y);
        foreach (var room in _doc.Rooms)
        {
            if (room.Polygon.Count >= 3 && PointInPolygon(p, room.Polygon)) return true;
        }

        return false;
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
            if (op.ResolveWindowStyle() == FloorPlanDocument.OpeningDto.WindowStyleBay)
            {
                DrawBayWindowGlyph(canvas, wall, f, t, BayOutwardSign(wall, (f + t) / 2), pal.OpeningWindow, px, py);
                continue;
            }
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
        // 编辑器里墙体一律画成单线：厚度只留给 3D 渲染，避免和底图对不齐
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

    /// <summary>tol 米内最近的墙体端点；找不到就返回原点。</summary>
    private Point NearestWallEndpoint(Point p, double tol)
    {
        var best = p;
        var bestD = tol;
        foreach (var w in _doc.Walls)
        {
            var (a, b) = WallEnds(w);
            foreach (var q in new[] { a, b })
            {
                var d = Math.Sqrt((q.X - p.X) * (q.X - p.X) + (q.Y - p.Y) * (q.Y - p.Y));
                if (d >= bestD) continue;
                bestD = d;
                best = q;
            }
        }
        return best;
    }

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

    /// <summary>鼠标附近 12 px 内有没有墙体端点，有就把挂在它上面的墙都收集起来。</summary>
    private VertexDrag? HitWallVertex(Point m)
    {
        // 半径按屏幕像素折算后收进 4~30 cm：缩得很小时不会一点就把几十厘米外的墙角拽走
        var tol = Math.Clamp(12 / _scale, 0.04, 0.30);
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

        if (drag.Movers.Count == 0) return null;
        return drag;
    }

    /// <summary>
    /// 端点拖动落点约束。优先级：别的墙角（横竖两个方向一起对上去，把拐角真正接严）
    /// → 同一线上别的墙角 → 别的墙身中线（拖出 T 形接口）→ 5 cm 网格。
    /// 拖到墙身上时，松手后会在这面墙上切一刀，两段墙就真正接上了。
    /// </summary>
    private Point ConstrainVertexMove(VertexDrag vd, Point m)
    {
        var origin = vd.Origin;
        var dx = m.X - origin.X;
        var dy = m.Y - origin.Y;
        var horizontal = Math.Abs(dx) >= Math.Abs(dy);
        var free = horizontal ? origin.X + dx : origin.Y + dy;
        var fixedPos = horizontal ? origin.Y : origin.X;
        // 吸附半径按屏幕像素折算，缩放后手感一致；再收进 4~30 cm，太小吸不住、太大会抢
        var tol = Math.Clamp(12 / _scale, 0.04, 0.30);

        bool IsMover(FloorPlanDocument.WallDto w) => vd.Movers.Any(mv => ReferenceEquals(mv.Wall, w));

        // 拐角吸附：鼠标压在别的墙角上，两个方向一起对过去。
        // 两端差几厘米的墙也能重新接严，不会只沿一条线滑到附近却永远差一点。
        var corner = default(Point?);
        var cornerD = tol;
        foreach (var w in _doc.Walls)
        {
            if (IsMover(w)) continue;
            var (a, b) = WallEnds(w);
            foreach (var q in new[] { a, b })
            {
                if (NearPoint(q, origin)) continue;
                var d = Math.Sqrt((q.X - m.X) * (q.X - m.X) + (q.Y - m.Y) * (q.Y - m.Y));
                if (d >= cornerD) continue;
                cornerD = d;
                corner = q;
            }
        }
        if (corner is { } c) return new Point(Math.Round(c.X, 3), Math.Round(c.Y, 3));

        var best = free;
        var bestD = tol;
        foreach (var w in _doc.Walls)
        {
            var (a, b) = WallEnds(w);
            foreach (var q in new[] { a, b })
            {
                if (NearPoint(q, origin)) continue;   // 自己这个端点不参与吸附，否则起步有死区
                if (Math.Abs((horizontal ? q.Y : q.X) - fixedPos) > tol) continue;
                var v = horizontal ? q.X : q.Y;
                var d = Math.Abs(v - free);
                if (d < bestD)
                {
                    bestD = d;
                    best = v;
                }
            }
        }

        // 墙身吸附：横着拖时吸到竖墙的 X 中线，竖着拖时吸到横墙的 Y 中线。
        // 只看固定坐标落在对方墙段范围内的墙，避免吸到延长线以外。
        foreach (var w in _doc.Walls)
        {
            if (IsMover(w)) continue;                      // 跟着这个角一起动的墙不参与
            if (horizontal == w.AlongX) continue;          // 只吸垂直墙的墙身
            var lo = Math.Min(w.From, w.To);
            var hi = Math.Max(w.From, w.To);
            if (fixedPos < lo - 0.02 || fixedPos > hi + 0.02) continue;
            var v = w.At;
            var d = Math.Abs(v - free);
            if (d < bestD)
            {
                bestD = d;
                best = v;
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

    /// <summary>拖完端点后：按交叉点切分、合并同线墙体、丢掉残段、刷新选择与状态。</summary>
    private void FinishVertexDrag()
    {
        var n = NormalizeWallNetwork();
        ClearSelection();
        RenderCanvas();
        UpdateStatus(n > 0
            ? "墙体端点已移动，交叉处已自动吸附合并"
            : "墙体端点已移动");
    }

    /// <summary>
    /// 按住墙身整面平移时抓住的几何：墙本身按法线方向整体挪，接在它两端、和它垂直的墙
    /// 跟着伸缩（接头不动，房间在这一侧变大或变小）。同向的墙不跟着走，免得把整条墙链拖散。
    /// </summary>
    private sealed class WallDrag
    {
        public Point Origin;
        public FloorPlanDocument.WallDto Wall = null!;
        public bool AlongX;
        public double At0;
        public double Lo;
        public double Hi;
        public readonly List<(FloorPlanDocument.WallDto Wall, bool AtFrom, bool AlongX, double At, double From, double To)> Movers = new();
        // 原先压在这面墙上的地面顶点：墙挪到哪，地板就跟到哪，房间不会留一条缝
        public readonly List<(FloorPlanDocument.RoomDto Room, List<FloorPlanDocument.PointDto> Poly)> Floors = new();
    }

    /// <summary>这个地面顶点是不是压在这条墙线上（含墙段范围）。</summary>
    private static bool PointOnWallLine(FloorPlanDocument.PointDto p, bool alongX,
        double at, double lo, double hi, double tol = 0.03)
    {
        var perp = alongX ? p.Y : p.X;
        var along = alongX ? p.X : p.Y;
        return Math.Abs(perp - at) <= tol && along >= lo - tol && along <= hi + tol;
    }

    /// <summary>墙身平移时地面的抓取余量：老方案里地板边缘和墙线差着十几厘米的，也跟着一次拉齐。</summary>
    private const double FloorStick = 0.45;

    /// <summary>
    /// 把压在这条墙线上的整条地板边搬到新墙线。只搬「两个端点都在这条线上」的边：
    /// 只挪一个顶点会把方形地面拉成斜的，斜切角就是这么来的。
    /// </summary>
    private static void PullFloorEdgeToWallLine(FloorPlanDocument.RoomDto room,
        List<FloorPlanDocument.PointDto> original, bool alongX,
        double oldAt, double newAt, double lo, double hi)
    {
        var n = original.Count;
        if (n < 3 || room.Polygon.Count != n) return;
        var v = Math.Round(newAt, 3);
        for (var i = 0; i < n; i++)
        {
            var j = (i + 1) % n;
            if (!PointOnWallLine(original[i], alongX, oldAt, lo, hi, FloorStick)) continue;
            if (!PointOnWallLine(original[j], alongX, oldAt, lo, hi, FloorStick)) continue;
            if (alongX)
            {
                room.Polygon[i].Y = v;
                room.Polygon[j].Y = v;
            }
            else
            {
                room.Polygon[i].X = v;
                room.Polygon[j].X = v;
            }
        }
    }

    private WallDrag BuildWallDrag(int index)
    {
        var wall = _doc.Walls[index];
        var drag = new WallDrag
        {
            Wall = wall,
            AlongX = wall.AlongX,
            At0 = wall.At,
            Lo = Math.Min(wall.From, wall.To),
            Hi = Math.Max(wall.From, wall.To)
        };
        var (ea, eb) = WallEnds(wall);
        foreach (var w in _doc.Walls)
        {
            if (ReferenceEquals(w, wall)) continue;
            if (w.AlongX == wall.AlongX) continue;   // 同向的墙不动，只带垂直的墙
            var (a, b) = WallEnds(w);
            if (NearPoint(a, ea) || NearPoint(a, eb))
                drag.Movers.Add((w, true, w.AlongX, w.At, w.From, w.To));
            else if (NearPoint(b, ea) || NearPoint(b, eb))
                drag.Movers.Add((w, false, w.AlongX, w.At, w.From, w.To));
        }

        foreach (var room in _doc.Rooms)
        {
            if (room.Polygon.Count < 3) continue;
            if (!room.Polygon.Any(p => PointOnWallLine(p, drag.AlongX, drag.At0, drag.Lo, drag.Hi, FloorStick))) continue;
            drag.Floors.Add((room, room.Polygon.Select(p => new FloorPlanDocument.PointDto(p.X, p.Y)).ToList()));
        }
        return drag;
    }

    private void BeginWallDrag(int index, Point m)
    {
        var drag = BuildWallDrag(index);
        drag.Origin = m;

        _wallDrag = drag;
        _wallPushed = false;
        _moving = null;
        _selOpeningWall = null;
        _selOpening = null;
        _drag = DragMode.MoveWall;
        RenderCanvas();
    }

    /// <summary>
    /// 墙身平移的落点约束。位移只取垂直于墙面的分量；能吸上别的平行墙中线或墙角就吸上去，
    /// 吸不上按 5 cm 网格走，保证墙永远是正的、和网格对得上。
    /// </summary>
    private double ConstrainWallMove(WallDrag drag, Point m)
    {
        var tol = Math.Clamp(14 / _scale, 0.04, 0.35);
        var offset = drag.AlongX ? m.Y - drag.Origin.Y : m.X - drag.Origin.X;
        var target = drag.At0 + offset;
        var lo = Math.Min(drag.Wall.From, drag.Wall.To);
        var hi = Math.Max(drag.Wall.From, drag.Wall.To);
        var (ea, eb) = WallEnds(drag.Wall);

        var best = target;
        var bestD = tol;

        // 平行墙的中线：两段墙沿线有重叠才算，免得吸到隔壁房间那条平行墙上去
        foreach (var w in _doc.Walls)
        {
            if (ReferenceEquals(w, drag.Wall)) continue;
            if (w.AlongX != drag.AlongX) continue;
            var wLo = Math.Min(w.From, w.To);
            var wHi = Math.Max(w.From, w.To);
            if (Math.Max(lo, wLo) > Math.Min(hi, wHi) + 0.05) continue;
            var d = Math.Abs(w.At - target);
            if (d >= bestD) continue;
            bestD = d;
            best = w.At;
        }

        // 墙角 / 别的墙端点所在的横竖线也对齐，拖到房间外沿上能贴严
        foreach (var w in _doc.Walls)
        {
            var (a, b) = WallEnds(w);
            foreach (var q in new[] { a, b })
            {
                if (ReferenceEquals(w, drag.Wall)) continue;
                if (NearPoint(q, ea) || NearPoint(q, eb)) continue;   // 自己两头的端点跟着一起走，不参与吸附
                var v = drag.AlongX ? q.Y : q.X;
                var d = Math.Abs(v - target);
                if (d >= bestD) continue;
                bestD = d;
                best = v;
            }
        }

        if (bestD >= tol) best = Math.Round(target / 0.05) * 0.05;
        return Math.Round(best - drag.At0, 3);
    }

    /// <summary>按抓取时的原始几何整体重算；任何一面跟着伸缩的墙被压到 5 cm 以下或翻面，就整次不动。</summary>
    private bool ApplyWallMove(WallDrag drag, double offset)
    {
        if (Math.Abs(offset) < 1e-4) return false;
        var dx = drag.AlongX ? 0 : offset;
        var dy = drag.AlongX ? offset : 0;

        foreach (var mover in drag.Movers)
        {
            var (_, from, to) = VertexMoveValues(mover, dx, dy);
            if (Math.Abs(to - from) < 0.05) return false;
            if ((mover.To - mover.From) * (to - from) < 0) return false;
        }

        drag.Wall.At = Math.Round(drag.At0 + offset, 3);
        foreach (var mover in drag.Movers)
        {
            var (at, from, to) = VertexMoveValues(mover, dx, dy);
            mover.Wall.At = Math.Round(at, 3);
            mover.Wall.From = Math.Round(from, 3);
            mover.Wall.To = Math.Round(to, 3);
        }

        // 贴在这面墙上的地面跟着墙走：整条地板边一起搬到新墙线，地板始终填到墙边
        var target = Math.Round(drag.At0 + offset, 3);
        foreach (var (room, original) in drag.Floors)
            PullFloorEdgeToWallLine(room, original, drag.AlongX, drag.At0, target, drag.Lo, drag.Hi);
        return true;
    }

    /// <summary>墙线整体挪到 newAt 时，压在原墙线上的地面边一起挪过去（属性面板改「所在线」也走这里）。</summary>
    private void PullFloorToWallLine(FloorPlanDocument.WallDto wall, double oldAt, double newAt)
    {
        var lo = Math.Min(wall.From, wall.To);
        var hi = Math.Max(wall.From, wall.To);
        foreach (var room in _doc.Rooms)
        {
            if (room.Polygon.Count < 3) continue;
            var original = room.Polygon.Select(p => new FloorPlanDocument.PointDto(p.X, p.Y)).ToList();
            PullFloorEdgeToWallLine(room, original, wall.AlongX, oldAt, newAt, lo, hi);
        }
    }

    /// <summary>拖完墙身：交叉处切分合并、丢掉残段，再按原对象把选择重挂回去。</summary>
    private void FinishWallMove()
    {
        var wall = _wallDrag?.Wall;
        var n = NormalizeWallNetwork();
        var index = wall is null ? -1 : _doc.Walls.IndexOf(wall);
        if (index >= 0)
        {
            _selection = ("wall", index);
            BuildProps();
        }
        else
        {
            ClearSelection();
        }
        RenderCanvas();
        UpdateStatus(n > 0 ? "墙体已移动，接口处已自动吸附合并" : "墙体已移动");
    }

    private void OnCanvasPressed(object? sender, PointerPressedEventArgs e)
    {
        // 点画布就把键盘焦点收回编辑器：之前若停在属性输入框，打字态会把快捷键和方向键全挡掉
        Focus();
        // 上一次平移的视觉位移还没落回真实坐标时先补一帧，保证这一下点中的是眼睛看到的位置
        CommitPanVisual();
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
            if (props.IsRightButtonPressed && _tool is "furniture" or "device" or "door" or "roomarea")
            {
                // 右键 = 取消这次放置，回到选择模式（不弹门窗面板，也不会开始平移）
                _pointerMeters = null;
                SelectTool("select");
                RenderCanvas();
                return;
            }
            _doorDragWall = null;
            _pointerMeters = null;   // 平移期间不跟鼠标，别把幽灵预览钉在旧位置
            _drag = DragMode.Pan;
            _lastPixel = p;
            return;
        }

        var m = PixelToMeters(p);
        var sm = new Point(Snap(m.X), Snap(m.Y));

        // 点房间名胶囊 = 亮出这一间的范围：压在家具 / 控制器上也优先响应，不会被下面的对象抢走
        if (_tool is "select" or "roomarea")
        {
            var chipHit = HitRoomChip(m);
            if (chipHit is not null)
            {
                e.Pointer.Capture(null);
                RevealRoomArea(chipHit);
                return;
            }
        }

        switch (_tool)
        {
            case "roomarea":
            {
                if (string.IsNullOrWhiteSpace(_roomAreaName))
                {
                    SelectTool("select");
                    break;
                }
                // 已有区域：按住边 / 角调整大小，按住内部移动；都不命中才继续拖新区域
                var insideHit = HitRoomArea(m);
                var editIdx = insideHit;
                if (editIdx < 0 && _selection is { Type: "area", Index: var selArea }) editIdx = selArea;
                if (editIdx >= 0 && editIdx < _doc.RoomAreas.Count)
                {
                    var onHandle = HitRoomAreaHandle(m, editIdx, out var hk, out var hi);
                    if (onHandle || insideHit >= 0)
                    {
                        BeginRoomAreaDrag(editIdx, m, onHandle ? hk : 0, onHandle ? hi : 0);
                        break;
                    }
                }
                _drawFrom = sm;
                _drawTo = sm;
                _drag = DragMode.DrawRoomArea;
                _moving = null;
                break;
            }
            case "select":
            {
                // 已经点开某一间房的范围：压到边 / 角手柄才拖区域；手柄压在家具或控制器上时让给家具 / 控制器
                if (_areaRevealName is { } revealName
                    && HitTest(m) is not { Type: "furniture" or "device" }
                    && HitRevealedRoomAreaHandle(m, revealName, out var revealArea, out var revealKind, out var revealHandle))
                {
                    BeginRoomAreaDrag(revealArea, m, revealKind, revealHandle);
                    break;
                }

                // 房间分配页：家具和控制器都收起了，画布上直接编辑区域（拖边 / 角改范围，拖内部挪整块）
                if (IsRoomPage)
                {
                    var areaEdited = false;
                    for (var i = _doc.RoomAreas.Count - 1; i >= 0; i--)
                    {
                        if (!HitRoomAreaHandle(m, i, out var roomKind, out var roomHandle)) continue;
                        BeginRoomAreaDrag(i, m, roomKind, roomHandle);
                        areaEdited = true;
                        break;
                    }
                    if (!areaEdited)
                    {
                        var roomHit = HitRoomArea(m);
                        if (roomHit >= 0)
                        {
                            BeginRoomAreaDrag(roomHit, m, 0, 0);
                            areaEdited = true;
                        }
                    }
                    if (areaEdited) break;
                }

                // 选中控制器上方的绑定圆点：按住拖到家具上松手即可绑定
                if (HitControllerBindDot(p) && _selection is { Type: "device", Index: var bindDevice }
                    && bindDevice >= 0 && bindDevice < _doc.Devices.Count)
                {
                    _bindDragDevice = bindDevice;
                    _bindDragTarget = -1;
                    _bindDragPointer = p;
                    _moving = null;
                    _drag = DragMode.BindController;
                    RenderCanvas();
                    UpdateStatus("拖到家具上松手即可绑定；松在空白处取消");
                    break;
                }

                // 多选时整组的旋转圆点挂在合并外框上方，先判它，别被下面的命中抢走
                if (HitGroupRotateKnob(p))
                {
                    BeginGroupRotate(m);
                    _moving = null;
                    _drag = DragMode.RotateGroup;
                    UpdateStatus("整组旋转：松手落位，按住 Shift 吸附 15°");
                    break;
                }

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

                // 再判角点手柄：选中家具后拖四角改宽深，拖上面那枚圆点旋转
                var handle = HitSelectionHandle(p);
                if (handle >= 0 && _selection is { Type: "furniture" } selHandle
                    && selHandle.Index < _doc.Furniture.Count)
                {
                    var f0 = _doc.Furniture[selHandle.Index];
                    if (handle == 4)
                    {
                        var cx = f0.X + f0.W / 2;
                        var cy = f0.Y + f0.D / 2;
                        var startPointer = Math.Atan2(m.Y - cy, m.X - cx) * 180 / Math.PI;
                        _rotating = (selHandle.Index, f0.Angle, startPointer);
                        _rotatePushed = false;
                        _drag = DragMode.RotateItem;
                        UpdateStatus("拖动旋转：松手落位，按住 Shift 吸附 15°");
                        break;
                    }
                    _resizing = (selHandle.Type, selHandle.Index, handle, [f0.X, f0.Y, f0.W, f0.D]);
                    _resizePushed = false;
                    _drag = DragMode.ResizeItem;
                    break;
                }

                // 先用没吸附过的鼠标点命中最上层的家具 / 设备：贴在墙上的窗帘、镜面、挂画
                // 和门窗洞口经常重叠，命中顺序反过来的话永远只能选中门窗，家具就点不动了
                var hit = HitTest(m);
                if (hit is not { Type: "furniture" or "device" })
                {
                    // 房间名文字压在最上层：点中就选中，可拖动挪位置
                    var labelHit = HitRoomLabel(m);
                    if (labelHit >= 0)
                    {
                        _selection = ("label", labelHit);
                        _selOpeningWall = null;
                        _selOpening = null;
                        _moving = ("label", labelHit, m, SnapshotItem(("label", labelHit)));
                        _movePushed = false;
                        _drag = DragMode.MoveItem;
                        BuildProps();
                        RenderCanvas();
                        break;
                    }

                    // 门窗优先：点中墙上的洞口就选中它；拖洞内挪位置，拖两端改宽度
                    if (HitOpening(m) is { } opHit)
                    {
                        _selection = ("opening", 0);
                        _selOpeningWall = opHit.Wall;
                        _selOpening = opHit.Op;
                        _moving = null;
                        BeginOpeningDrag(opHit.Wall, opHit.Op, m, p);
                        BuildProps();
                        RenderCanvas();
                        break;
                    }
                }

                // 按住 Alt 拖家具 / 设备 = 拖出一份复制品（真拖起来的那一刻才复制，见 OnCanvasMoved）
                var duplicating = hit is { Type: "furniture" or "device" }
                                  && e.KeyModifiers.HasFlag(KeyModifiers.Alt);
                var additive = HasPrimaryModifier(e.KeyModifiers)
                               || e.KeyModifiers.HasFlag(KeyModifiers.Shift);

                // Ctrl / Shift 单击家具或控制器 = 加选 / 减选，点完不进入拖动
                if (additive && !duplicating && hit is { Type: "furniture" or "device" } toggleHit)
                {
                    ToggleSelected(toggleHit);
                    _moving = null;
                    _drag = DragMode.None;
                    BuildProps();
                    RefreshObjectList();
                    RenderCanvas();
                    UpdateStatus(IsSelected(toggleHit)
                        ? $"已加选，共 {_selected.Count} 项"
                        : _selected.Count > 0 ? $"已减选，还剩 {_selected.Count} 项" : "已全部取消选中");
                    break;
                }

                // 按在已选中的某一项上 = 整组一起拖（单击不动就是保持整组选中）
                if (!duplicating && hit is { Type: "furniture" or "device" } grabHit
                    && _selected.Count > 1 && IsSelected(grabHit))
                {
                    BeginGroupMove(m);
                    _groupGrabItem = grabHit;
                    _moving = null;
                    _drag = DragMode.MoveItems;
                    RenderCanvas();
                    UpdateStatus($"拖动整组移动（{_selected.Count} 项）");
                    break;
                }

                // 点到已分组家具：直接选中整组，按住就能整组拖动，单击松手保持整组选中
                if (!duplicating && hit is { Type: "furniture", Index: var groupHitIndex }
                    && groupHitIndex >= 0 && groupHitIndex < _doc.Furniture.Count
                    && _doc.IsGrouped(_doc.Furniture[groupHitIndex]))
                {
                    SelectFurnitureGroup(groupHitIndex);
                    BeginGroupMove(m);
                    _groupGrabItem = hit;
                    _moving = null;
                    _drag = DragMode.MoveItems;
                    BuildProps();
                    RefreshObjectList();
                    RenderCanvas();
                    UpdateStatus($"已选中{FurnitureDisplayName(_doc.Furniture[groupHitIndex].Kind)}组（{_selected.Count} 件）：拖任意一件整组移动");
                    break;
                }

                // 空白处按住拖一块 = 框选家具 / 控制器；Shift 或 Ctrl 加选
                if (hit is null)
                {
                    if (!additive)
                    {
                        _selection = null;
                        _areaRevealName = null;
                    }
                    _selOpeningWall = null;
                    _selOpening = null;
                    _moving = null;
                    _bandFrom = m;
                    _bandTo = m;
                    _bandAdditive = additive;
                    _drag = DragMode.BandSelect;
                    BuildProps();
                    RenderCanvas();
                    break;
                }

                _areaRevealName = null;
                _selection = hit;
                BuildProps();

                // 双击设备点位 = 直接打开绑定窗；单击仍然是选中 / 拖动
                if (!duplicating && e.ClickCount == 2 && hit is { Type: "device" } doubleHit)
                {
                    e.Pointer.Capture(null);
                    _moving = null;
                    _drag = DragMode.None;
                    RenderCanvas();
                    OpenBindWindow(doubleHit.Index);
                    break;
                }

                if (hit is { Type: "furniture" or "device" } moveHit)
                {
                    // 家具 / 设备用按下时的精确位置做起算点：用 0.1m 网格点会在按下瞬间跳半格
                    _moving = (moveHit.Type, moveHit.Index, m, SnapshotItem(moveHit));
                    _movePushed = false;
                    _altDrag = duplicating;
                    _drag = DragMode.MoveItem;
                }
                else
                {
                    // 按住墙身 = 整面墙沿法线平移：两端挂着的垂直墙跟着伸缩，房间跟着变大变小。
                    // 只让垂直于墙面走，避免手一抖把墙沿自身方向滑开、端点再也接不回去。
                    if (hit is { Type: "wall", Index: var wallIndex }
                        && wallIndex >= 0 && wallIndex < _doc.Walls.Count)
                    {
                        BeginWallDrag(wallIndex, m);
                    }
                    else
                    {
                        _moving = null;
                        _drag = DragMode.None;
                    }
                }
                RenderCanvas();
                if (hit is { Type: "wall" })
                    UpdateStatus("已选中墙体：拖墙身整面平移，拖两端圆点改长度，拖端点对上去会自动合并");
                else if (duplicating)
                    UpdateStatus("按住 Alt 拖动会复制一份，原件留在原处");
                break;
            }
            case "room":
                _drag = DragMode.DrawRoom;
                _drawFrom = sm;
                _drawTo = sm;
                RenderCanvas();
                break;
            case "split":
                _drag = DragMode.SplitRoom;
                _drawFrom = sm;
                _drawTo = sm;
                RenderCanvas();
                break;
            case "wall":
            {
                // 单击落点连续画线：第一下精确从鼠标位置起笔，之后段段相连
                if (!_wallChain)
                {
                    var start = SnapChainPoint(m, out _);
                    _wallChain = true;
                    _wallLast = new Point(Math.Round(start.X, 2), Math.Round(start.Y, 2));
                    _wallChainStart = _wallLast;
                    _wallChainPath.Clear();
                    _wallChainPath.Add(_wallLast);
                    _pointerMeters = m;
                    RenderCanvas();
                    UpdateStatus("起点已落，继续单击下一处转角");
                }
                else
                {
                    var target = SnapChainPoint(m, out var snapped);
                    // 吸回起点 = 收口闭合：落最后一段墙并结束这一段
                    if (NearChainStart(target) && _wallChainPath.Count >= 2) CloseWallChain();
                    else CommitWallTo(target, snapped);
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
                    CalibHintText.Text = "已选起点，请点击第二个点";
                    UpdateStatus("起点已取，再点这一段长度的终点");
                }
                else
                {
                    CompleteCalibrationAsync(_calibA.Value, m);
                }
                RenderCanvas();
                break;
        }
    }

    /// <summary>选中框四角手柄命中：按设备像素判断，返回 0=左上 1=右上 2=左下 3=右下，4=旋转圆点，-1=没命中。</summary>
    private int HitSelectionHandle(Point logicalP)
    {
        if (_selection is not { } sel) return -1;
        var dx = logicalP.X * _renderScale;
        var dy = logicalP.Y * _renderScale;
        var tol = 10 * _renderScale;
        float Hx(double meters) => (float)((_pan.X + meters * _scale) * _renderScale);
        float Hy(double meters) => (float)((_pan.Y + meters * _scale) * _renderScale);

        if (sel.Type == "furniture" && sel.Index >= 0 && sel.Index < _doc.Furniture.Count)
        {
            var f = _doc.Furniture[sel.Index];
            // 旋转圆点先判：它挂在本地上方那条边外面，不和四角手柄抢位置
            var knob = FurnitureRotateKnob(f);
            if (Math.Abs(dx - Hx(knob.X)) <= tol && Math.Abs(dy - Hy(knob.Y)) <= tol) return 4;
            if (IsTurned(f))
            {
                var corners = FurnitureCorners(f);
                for (var i = 0; i < corners.Length; i++)
                    if (Math.Abs(dx - Hx(corners[i].X)) <= tol &&
                        Math.Abs(dy - Hy(corners[i].Y)) <= tol) return i;
                return -1;
            }
        }

        var (rx, ry, rw, rh) = SelectionRect(sel);
        if (rw <= 0 || rh <= 0) return -1;
        var handleCorners = new (float X, float Y)[] { (rx, ry), (rx + rw, ry), (rx, ry + rh), (rx + rw, ry + rh) };
        for (var i = 0; i < handleCorners.Length; i++)
            if (Math.Abs(dx - handleCorners[i].X) <= tol && Math.Abs(dy - handleCorners[i].Y) <= tol) return i;
        return -1;
    }

    private void OnCanvasMoved(object? sender, PointerEventArgs e)
    {
        var p = e.GetPosition(CanvasHost);

        // 中键平移走快速通路：只记录位移让画面跟手，不做命中 / 光标 / 全量重绘
        if (_drag == DragMode.Pan)
        {
            var panDelta = p - _lastPixel;
            _lastPixel = p;
            _pan = new Point(_pan.X + panDelta.X, _pan.Y + panDelta.Y);
            _userAdjustedView = true;
            PanVisualFollow(panDelta.X, panDelta.Y);
            return;
        }

        if (_tool is "wall" or "room" or "roomarea" or "split" or "furniture" or "device" or "door" or "calibrate" || _wallChain)
        {
            _pointerMeters = PixelToMeters(p);
            RequestRender();
        }

        // 悬在墙体端点 / 门窗 / 房间名上时换光标，提示这里可以按住拖动或点选
        if (_tool == "select" && _drag == DragMode.None)
        {
            var mm = PixelToMeters(p);
            CanvasHost.Cursor = HitGroupRotateKnob(p) || HitControllerBindDot(p) || HitRoomLabel(mm) >= 0
                ? CursorHand
                : HitWallVertex(mm) is not null
                    ? CursorSizeAll
                    : WallHoverCursor(mm) ?? SelectHoverCursor(mm);
        }
        switch (_drag)
        {
            case DragMode.DrawRoom:
            {
                var mp = PixelToMeters(p);
                _drawTo = new Point(Snap(mp.X), Snap(mp.Y));
                RequestRender();
                break;
            }
            case DragMode.DrawRoomArea:
            {
                var mp = PixelToMeters(p);
                _drawTo = new Point(Snap(mp.X), Snap(mp.Y));
                RequestRender();
                break;
            }
            case DragMode.MoveRoomArea when _areaDragIndex >= 0 && _areaDragIndex < _doc.RoomAreas.Count:
            {
                var orig = _areaOrigPoints;
                if (orig.Count < 3) break;
                var m = PixelToMeters(p);
                var dx = m.X - _areaDragStart.X;
                var dy = m.Y - _areaDragStart.Y;
                if (Math.Abs(dx) < 0.02 && Math.Abs(dy) < 0.02) break;
                var tol = Math.Clamp(12 / _scale, 0.06, 0.28);
                var x0 = orig.Min(q => q.X);
                var x1 = orig.Max(q => q.X);
                var y0 = orig.Min(q => q.Y);
                var y1 = orig.Max(q => q.Y);
                var x = x0 + dx;
                var y = y0 + dy;

                double? bestDx = null;
                var dLeft = SnapDeltaX(x, y, y1 - y0 + y, tol, _areaDragIndex);
                var dRight = SnapDeltaX(x + (x1 - x0), y, y1 - y0 + y, tol, _areaDragIndex);
                if (dLeft is not null) bestDx = dLeft;
                if (dRight is not null && (bestDx is null || Math.Abs(dRight.Value) < Math.Abs(bestDx.Value))) bestDx = dRight;
                var ox = dx + (bestDx ?? 0);

                double? bestDy = null;
                var dTop = SnapDeltaY(y, x, x1 - x0 + x, tol, _areaDragIndex);
                var dBottom = SnapDeltaY(y + (y1 - y0), x, x1 - x0 + x, tol, _areaDragIndex);
                if (dTop is not null) bestDy = dTop;
                if (dBottom is not null && (bestDy is null || Math.Abs(dBottom.Value) < Math.Abs(bestDy.Value))) bestDy = dBottom;
                var oy = dy + (bestDy ?? 0);

                var moved = orig.Select(q => new FloorPlanDocument.PointDto(
                    Math.Round(q.X + ox, 3), Math.Round(q.Y + oy, 3))).ToList();
                if (!IsPolygonInsideInterior(moved)) break;
                if (!_areaDragPushed)
                {
                    PushHistory();
                    _areaDragPushed = true;
                }
                var a = _doc.RoomAreas[_areaDragIndex];
                a.Points = moved;
                a.Normalize();
                RequestRender();
                break;
            }
            case DragMode.ResizeRoomArea when _areaDragIndex >= 0 && _areaDragIndex < _doc.RoomAreas.Count:
            {
                var m = PixelToMeters(p);
                var dx = m.X - _areaDragStart.X;
                var dy = m.Y - _areaDragStart.Y;
                if (Math.Abs(dx) < 0.02 && Math.Abs(dy) < 0.02) break;
                var tol = Math.Clamp(12 / _scale, 0.06, 0.28);
                var resized = ComputeResizedAreaPolygon(m, tol);
                if (resized is null) break;
                if (!IsPolygonInsideInterior(resized)) break;
                if (!_areaDragPushed)
                {
                    PushHistory();
                    _areaDragPushed = true;
                }
                var a = _doc.RoomAreas[_areaDragIndex];
                a.Points = resized;
                a.Normalize();
                RequestRender();
                break;
            }
            case DragMode.SplitRoom:
            {
                var mp = PixelToMeters(p);
                _drawTo = new Point(Snap(mp.X), Snap(mp.Y));
                RequestRender();
                break;
            }
            case DragMode.MoveItem when _moving is not null:
            {
                var m = PixelToMeters(p);
                var mv = _moving.Value;
                var dx = Math.Round(m.X - mv.Start.X, 3);
                var dy = Math.Round(m.Y - mv.Start.Y, 3);
                if (Math.Abs(dx) < 0.0005 && Math.Abs(dy) < 0.0005) break;
                if (_altDrag)
                {
                    // 到这一步才算真的拖动：复制一份，接着拖的是复制品，原件留在原处
                    var copy = DuplicateItemForDrag((mv.Type, mv.Index));
                    _altDrag = false;
                    _movePushed = true;          // 复制那一步已经记过历史，拖动不再记第二次
                    _moving = (copy.Type, copy.Index, mv.Start, SnapshotItem(copy));
                    _selection = copy;
                    mv = _moving.Value;
                    BuildProps();
                    UpdateStatus("已复制一份，拖到想放的位置松手");
                }
                else if (!_movePushed)
                {
                    PushHistory();
                    _movePushed = true;
                }
                if (mv.Type == "furniture" && mv.Index < _doc.Furniture.Count
                    && !IsTurned(_doc.Furniture[mv.Index]))
                {
                    // 家具拖动：先按鼠标算落点，再把边贴到附近的墙线 / 房间边 / 别的家具边上
                    var f = _doc.Furniture[mv.Index];
                    var (sx, sy, gx, gy) =
                        SnapFurnitureEdges(mv.Orig[0] + dx, mv.Orig[1] + dy, f.W, f.D, mv.Index);
                    dx = Math.Round(sx - mv.Orig[0], 3);
                    dy = Math.Round(sy - mv.Orig[1], 3);
                    SetSnapGuides(gx, gy);
                }
                else
                {
                    SetSnapGuides(null, null);
                }
                ApplyItemDelta(mv.Type, mv.Index, mv.Orig, dx, dy);
                RequestRender();
                break;
            }
            case DragMode.BandSelect:
            {
                _bandTo = PixelToMeters(p);
                RequestRender();
                break;
            }
            case DragMode.BindController:
            {
                _bindDragPointer = p;
                _bindDragTarget = HitFurnitureAt(PixelToMeters(p));
                RequestRender();
                break;
            }
            case DragMode.MoveItems when _groupMoving is { } gm:
            {
                var m = PixelToMeters(p);
                var dx = Math.Round(m.X - gm.Start.X, 3);
                var dy = Math.Round(m.Y - gm.Start.Y, 3);
                if (Math.Abs(dx) < 0.0005 && Math.Abs(dy) < 0.0005) break;
                if (!_groupMovePushed)
                {
                    PushHistory();
                    _groupMovePushed = true;
                }
                foreach (var (type, index, orig) in gm.Items) ApplyItemDelta(type, index, orig, dx, dy);
                RequestRender();
                break;
            }
            case DragMode.RotateGroup when _groupRotating is { } gr:
            {
                var m = PixelToMeters(p);
                var pointerAngle = Math.Atan2(m.Y - gr.CY, m.X - gr.CX) * 180 / Math.PI;
                // 指针跨过 ±180° 时归一到同一圈里，别让整组猛地转满一圈
                var delta = NormalizeAngle(pointerAngle - gr.StartPointer);
                if (delta > 180) delta -= 360;
                if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) delta = Math.Round(delta / 15) * 15;
                if (Math.Abs(delta) < 0.05) break;
                if (!_groupRotatePushed)
                {
                    PushHistory();
                    _groupRotatePushed = true;
                }
                ApplyGroupRotation(delta);
                RequestRender();
                break;
            }
            case DragMode.ResizeItem when _resizing is { } rs:
            {
                var m = PixelToMeters(p);
                if (!_resizePushed) { PushHistory(); _resizePushed = true; }
                // 按住 Shift = 等比缩放；转过角度的家具不做边吸附（参考线会算歪）
                var proportional = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
                if (proportional || rs.Index >= _doc.Furniture.Count || IsTurned(_doc.Furniture[rs.Index]))
                {
                    ResizeFurniture(rs.Index, rs.Corner, rs.Orig, Math.Round(m.X, 3), Math.Round(m.Y, 3), proportional);
                    SetSnapGuides(null, null);
                    RequestRender();
                    break;
                }
                // 拖的那条边同样贴边：靠近墙线 / 房间边 / 别的家具边就吸上去
                var (sx, sy, gx, gy) = SnapFurnitureCorner(rs.Index, m.X, m.Y);
                ResizeFurniture(rs.Index, rs.Corner, rs.Orig, Math.Round(sx, 3), Math.Round(sy, 3), false);
                // 参考线正好压在对面那条边上时会被吸成一条线：宁可放弃这次吸附
                if (rs.Index < _doc.Furniture.Count
                    && (_doc.Furniture[rs.Index].W < 0.1 || _doc.Furniture[rs.Index].D < 0.1))
                {
                    ResizeFurniture(rs.Index, rs.Corner, rs.Orig, Math.Round(m.X, 3), Math.Round(m.Y, 3), false);
                    gx = null;
                    gy = null;
                }
                SetSnapGuides(gx, gy);
                RequestRender();
                break;
            }
            case DragMode.RotateItem when _rotating is { } rt && rt.Index < _doc.Furniture.Count:
            {
                var m = PixelToMeters(p);
                if (!_rotatePushed) { PushHistory(); _rotatePushed = true; }
                var f = _doc.Furniture[rt.Index];
                var cx = f.X + f.W / 2;
                var cy = f.Y + f.D / 2;
                var pointerAngle = Math.Atan2(m.Y - cy, m.X - cx) * 180 / Math.PI;
                var next = rt.StartAngle + (pointerAngle - rt.StartPointerAngle);
                if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) next = Math.Round(next / 15) * 15;
                next = Math.Round(NormalizeAngle(next), 1);
                if (Math.Abs(f.Angle - next) < 0.05) break;
                f.Angle = next;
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
                var target = ConstrainVertexMove(_vertexDrag, m);
                if (Math.Abs(target.X - vd.Origin.X) < 1e-4 && Math.Abs(target.Y - vd.Origin.Y) < 1e-4) break;
                if (!_vertexPushed) { PushHistory(); _vertexPushed = true; }
                ApplyVertexMove(vd, target);
                RequestRender();
                break;
            }
            case DragMode.MoveWall when _wallDrag is { } wd:
            {
                var offset = ConstrainWallMove(wd, PixelToMeters(p));
                if (Math.Abs(offset) < 1e-4) break;
                if (!_wallPushed) { PushHistory(); _wallPushed = true; }
                ApplyWallMove(wd, offset);
                RequestRender();
                break;
            }
            case DragMode.DrawDoor:
                UpdateDoorDrag(PixelToMeters(p));
                break;
            case DragMode.MoveOpening:
                if (PastOpeningDragSlop(p) && DragOpeningAlongWall(PixelToMeters(p))) RequestRender();
                break;
            case DragMode.ResizeOpening:
                if (PastOpeningDragSlop(p) && ResizeOpeningEdge(PixelToMeters(p))) RequestRender();
                break;
        }
    }

    /// <summary>
    /// 拖四角改家具宽深：对角保持不动，最小 5cm。按住 Shift 等比缩放；
    /// 转过角度的家具在本地坐标系里算，缩放方向跟着家具自己走。
    /// </summary>
    private void ResizeFurniture(int index, int corner, double[] orig, double mx, double my, bool proportional)
    {
        if (index < 0 || index >= _doc.Furniture.Count) return;
        var f = _doc.Furniture[index];
        var ow = Math.Max(0.05, orig[2]);
        var od = Math.Max(0.05, orig[3]);

        // 起算时刻的一件「原件」：中心、朝向、角度都按按下鼠标那一刻算，拖多久都不会越缩越偏
        var start = new FloorPlanDocument.FurnitureDto
        {
            Kind = f.Kind,
            X = orig[0],
            Y = orig[1],
            W = ow,
            D = od,
            H = f.H,
            Z = f.Z,
            Flipped = f.Flipped,
            Angle = f.Angle
        };
        var orient = FurnitureOrientation.Of(start.Kind, ow, od, start.Flipped);
        var hw = orient.Width / 2;
        var hd = orient.Depth / 2;

        // 对角（不动的那个角）在本地坐标里的位置
        double au;
        double av;
        switch (corner)
        {
            case 0: au = hw; av = hd; break;      // 左上 → 对角在右下
            case 1: au = -hw; av = hd; break;     // 右上
            case 2: au = hw; av = -hd; break;     // 左下
            default: au = -hw; av = -hd; break;   // 右下
        }
        var su = au >= 0 ? 1 : -1;
        var sv = av >= 0 ? 1 : -1;

        var (pu, pv) = FurnitureWorldToLocal(start, mx, my);
        var w1 = Math.Max(0.05, Math.Abs(pu - au));
        var d1 = Math.Max(0.05, Math.Abs(pv - av));

        if (proportional)
        {
            // 等比：按变化更大的一边定倍率，另一边跟着走，形状不变
            var kx = w1 / Math.Max(0.01, orient.Width);
            var ky = d1 / Math.Max(0.01, orient.Depth);
            var k = Math.Max(0.05 / Math.Max(0.01, Math.Min(orient.Width, orient.Depth)),
                Math.Abs(kx - 1) >= Math.Abs(ky - 1) ? kx : ky);
            k = Math.Max(k, 0.05);
            w1 = orient.Width * k;
            d1 = orient.Depth * k;
        }

        // 新的本地矩形：对角钉住，拖着的那只角跟着指针
        var du = au - su * w1;
        var dv = av - sv * d1;
        var uMin = Math.Min(au, du);
        var vMin = Math.Min(av, dv);
        var localW = Math.Abs(au - du);
        var localD = Math.Abs(av - dv);

        // 本地宽深换回 W / D（W / D 是未旋转矩形的宽深，两者差一个长轴方向）
        f.W = Math.Round(orient.WidthAlongX ? localW : localD, 3);
        f.D = Math.Round(orient.WidthAlongX ? localD : localW, 3);
        f.W = Math.Max(0.05, f.W);
        f.D = Math.Max(0.05, f.D);

        // 本地矩形中心 → 世界中心，再换回左上角（X / Y 是未旋转矩形的左上角）
        var (cx, cy) = FurnitureLocalToWorld(start, uMin + localW / 2, vMin + localD / 2);
        f.X = Math.Round(cx - f.W / 2, 3);
        f.Y = Math.Round(cy - f.D / 2, 3);
    }

    /// <summary>把角度收进 0～360，避免存出 -370° 这种数。</summary>
    private static double NormalizeAngle(double deg)
    {
        var v = deg % 360;
        if (v < 0) v += 360;
        return Math.Abs(v - 360) < 1e-6 ? 0 : v;
    }

    private void OnCanvasReleased(object? sender, PointerReleasedEventArgs e)
    {
        // 中键平移松手：把最后一段视觉位移并回真实坐标，补一帧把边缘补齐
        if (_drag == DragMode.Pan)
        {
            _drag = DragMode.None;
            _pointerMeters = null;   // 平移期间没跟鼠标，别把旧位置的幽灵预览补到新帧上
            CommitPanVisual();
        }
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
            case DragMode.DrawRoomArea:
            {
                var (fx, fy) = (_drawFrom.X, _drawFrom.Y);
                var (tx, ty) = (_drawTo.X, _drawTo.Y);
                var x0 = Math.Min(fx, tx);
                var y0 = Math.Min(fy, ty);
                var x1 = Math.Max(fx, tx);
                var y1 = Math.Max(fy, ty);
                _drag = DragMode.None;
                if (x1 - x0 >= 0.3 && y1 - y0 >= 0.3)
                {
                    AddRoomArea(x0, y0, x1, y1);
                }
                else
                {
                    // 没拖出面积：当作点选已有区域，方便删除 / 查看
                    var areaHit = HitRoomArea(new Point(x0, y0));
                    if (areaHit >= 0)
                    {
                        _selection = ("area", areaHit);
                        BuildProps();
                    }
                    else
                    {
                        ClearSelection();
                    }
                    RenderCanvas();
                }
                break;
            }
            case DragMode.MoveRoomArea:
            case DragMode.ResizeRoomArea:
            {
                var idx = _areaDragIndex;
                var pushed = _areaDragPushed;
                _drag = DragMode.None;
                _areaDragIndex = -1;
                _areaHandleKind = 0;
                _areaHandleIndex = 0;
                _areaOrigPoints.Clear();
                _areaDragPushed = false;
                if (pushed && idx >= 0 && idx < _doc.RoomAreas.Count)
                {
                    var focus = MergeSameRoomAreas(idx, out var mergedAny);
                    _selection = ("area", focus);
                    BuildProps();
                    UpdateStatus(mergedAny ? "已调整区域，相邻的同房间区域已自动合并" : "已调整区域");
                }
                RenderCanvas();
                break;
            }
            case DragMode.SplitRoom:
                CommitRoomSplit(_drawFrom, _drawTo);
                _drag = DragMode.None;
                RenderCanvas();
                break;
            case DragMode.MoveItem:
            {
                // 家具拖完把嵌进墙里的部分推出来，3D 里才不会看着穿墙
                if (_moving is { Type: "furniture", Index: var movedIndex }
                    && movedIndex >= 0 && movedIndex < _doc.Furniture.Count)
                {
                    if (PushFurnitureOutOfWalls(_doc.Furniture[movedIndex])) _movePushed = true;
                    // 嵌入式电器拖到柜子上：自动对齐进柜内，柜门在那一截让位
                    if (SnapBuiltInIntoCounter(_doc.Furniture[movedIndex])) _movePushed = true;
                }
                _moving = null;
                _drag = DragMode.None;
                _altDrag = false;
                SetSnapGuides(null, null);
                RenderCanvas();
                if (_selection is { Type: "wall" } selWall && selWall.Index >= _doc.Walls.Count)
                    _selection = null;
                if (_movePushed)
                {
                    BuildProps();
                    UpdateStatus();
                }
                break;
            }
            case DragMode.BandSelect:
            {
                _drag = DragMode.None;
                var x0 = Math.Min(_bandFrom.X, _bandTo.X);
                var y0 = Math.Min(_bandFrom.Y, _bandTo.Y);
                var x1 = Math.Max(_bandFrom.X, _bandTo.X);
                var y1 = Math.Max(_bandFrom.Y, _bandTo.Y);
                SelectInBand(x0, y0, x1, y1, _bandAdditive);
                BuildProps();
                RefreshObjectList();
                RenderCanvas();
                if (_selected.Count > 1) UpdateStatus($"已框选 {_selected.Count} 项：拖任意一项整组移动");
                break;
            }
            case DragMode.BindController:
            {
                _drag = DragMode.None;
                var devIdx = _bindDragDevice;
                var targetIdx = _bindDragTarget;
                _bindDragDevice = -1;
                _bindDragTarget = -1;
                if (devIdx >= 0 && devIdx < _doc.Devices.Count
                    && targetIdx >= 0 && targetIdx < _doc.Furniture.Count)
                {
                    var dv = _doc.Devices[devIdx];
                    var f = _doc.Furniture[targetIdx];
                    if (string.Equals(dv.HostFurnitureId, f.Id, StringComparison.Ordinal)
                        && string.Equals(f.DeviceId, dv.Id, StringComparison.Ordinal))
                    {
                        UpdateStatus($"「{ControllerDisplayName(dv)}」已经绑定在「{FurnitureDisplayName(f.Kind)}」上");
                    }
                    else
                    {
                        PushHistory();
                        _doc.BindController(f, dv);
                        MarkPropsDirty();
                        BuildProps();
                        RefreshObjectList();
                        UpdateStatus($"已将「{ControllerDisplayName(dv)}」绑定到「{FurnitureDisplayName(f.Kind)}」");
                    }
                }
                else if (devIdx >= 0)
                {
                    UpdateStatus("松手位置没有家具，绑定已取消");
                }
                RenderCanvas();
                break;
            }
            case DragMode.MoveItems:
            {
                _groupMoving = null;
                _drag = DragMode.None;
                // 没真拖动 = 只想单选这一项：收起整组，露出单件手柄；分组家具保持整组选中
                if (!_groupMovePushed && _groupGrabItem is { } grabbed)
                {
                    if (grabbed.Type == "furniture" && grabbed.Index >= 0 && grabbed.Index < _doc.Furniture.Count
                        && _doc.IsGrouped(_doc.Furniture[grabbed.Index]))
                        SelectFurnitureGroup(grabbed.Index);
                    else
                        _selection = grabbed;
                    BuildProps();
                    RefreshObjectList();
                }
                _groupGrabItem = null;
                RenderCanvas();
                if (_groupMovePushed)
                {
                    BuildProps();
                    UpdateStatus($"整组已移动（{_selected.Count} 项）");
                }
                break;
            }
            case DragMode.RotateGroup:
            {
                _groupRotating = null;
                _drag = DragMode.None;
                RenderCanvas();
                if (_groupRotatePushed)
                {
                    BuildProps();
                    UpdateStatus($"整组已旋转（{_selected.Count} 项）");
                }
                break;
            }
            case DragMode.ResizeItem:
                if (_resizing is { Type: "furniture", Index: var sizeIndex }
                    && sizeIndex >= 0 && sizeIndex < _doc.Furniture.Count)
                {
                    if (PushFurnitureOutOfWalls(_doc.Furniture[sizeIndex])) _resizePushed = true;
                    if (SnapBuiltInIntoCounter(_doc.Furniture[sizeIndex])) _resizePushed = true;
                }
                _resizing = null;
                _drag = DragMode.None;
                SetSnapGuides(null, null);
                RenderCanvas();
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
                    UpdateStatus();
                }
                break;
            case DragMode.RotateItem:
                _rotating = null;
                _drag = DragMode.None;
                RenderCanvas();
                if (_rotatePushed)
                {
                    BuildProps();
                    var turned = _selection is { Type: "furniture", Index: var ri } && ri < _doc.Furniture.Count
                        ? _doc.Furniture[ri]
                        : null;
                    UpdateStatus(turned is null ? "家具角度已更新" : $"家具已转到 {turned.Angle:0.#}°");
                }
                break;
            case DragMode.MoveWallVertex:
                _drag = DragMode.None;
                _vertexDrag = null;
                if (_vertexPushed) FinishVertexDrag();
                break;
            case DragMode.MoveWall:
                _drag = DragMode.None;
                if (_wallPushed) FinishWallMove();
                _wallDrag = null;
                _wallPushed = false;
                break;
            case DragMode.DrawDoor:
                CommitDoorDrag();
                break;
            case DragMode.MoveOpening:
            {
                _drag = DragMode.None;
                _opDragWall = null;
                _opDragOp = null;
                if (_opDragPushed)
                {
                    BuildProps();
                    UpdateStatus("门窗位置已移动");
                }
                break;
            }
            case DragMode.ResizeOpening:
            {
                _drag = DragMode.None;
                _opDragWall = null;
                _opDragOp = null;
                if (_opDragPushed)
                {
                    BuildProps();
                    UpdateStatus(_selOpening is { } so
                        ? $"{CategoryLabel(so)}宽度已改为 {Math.Abs(so.To - so.From) * 1000:0} mm"
                        : "门窗宽度已更新");
                }
                break;
            }
            default:
                _drag = DragMode.None;
                break;
        }
        // 松手后把光标还原成当前工具该有的样子
        CanvasHost.Cursor = _tool is "furniture" or "device" or "door" or "calibrate" or "movebase" or "split" or "roomarea"
            ? CursorCross
            : Cursor.Default;
        // 拖动期间的改动攒到松手一次性落盘
        if (_dragTouched)
        {
            _dragTouched = false;
            ScheduleAutoSave();
        }
        UpdateStatus();
        e.Pointer.Capture(null);
    }

    private void OnCanvasWheel(object? sender, PointerWheelEventArgs e)
    {
        ResetPanVisual();   // 未提交的平移先作废：这次缩放会按新的 _pan 直接重画
        var p = e.GetPosition(CanvasHost);
        var before = PixelToMeters(p);
        _scale = Math.Clamp(_scale * (e.Delta.Y > 0 ? 1.15 : 1 / 1.15), 15, 400);
        var pixelX = p.X;
        var pixelY = p.Y;
        _pan = new Point(pixelX - before.X * _scale, pixelY - before.Y * _scale);
        _userAdjustedView = true;
        RefreshZoomLabel();
        RequestRender();
        e.Handled = true;
    }

    private void OnCanvasLeave(object? sender, PointerEventArgs e)
    {
        // 正在拖（平移 / 画房间）时不打断，离开画布继续跟着走
        if (_pointerMeters is not null)
        {
            _pointerMeters = null;
            RenderCanvas();
        }
        if (_drag == DragMode.DrawRoom || _drag == DragMode.SplitRoom)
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
            var along = w.AlongX ? m.X : m.Y;
            foreach (var op in w.Openings)
            {
                var f = Math.Min(op.From, op.To);
                var t = Math.Max(op.From, op.To);
                if (along < f - tol || along > t + tol) continue;
                var onWall = Math.Abs(normal - w.At) <= 0.12;
                if (!onWall)
                {
                    // 飘窗：挑出墙外的那块矩形（含三面玻璃及外围容差）同样算这扇窗，点哪儿都能选中
                    var isBay = string.Equals(op.Kind, "Window", StringComparison.OrdinalIgnoreCase)
                                && op.ResolveWindowStyle() == FloorPlanDocument.OpeningDto.WindowStyleBay;
                    if (!isBay) continue;
                    var outer = w.At + BayOutwardSign(w, (f + t) / 2) * FloorPlanDocument.OpeningDto.BayDepth;
                    var lo = Math.Min(w.At, outer) - 0.12;
                    var hi = Math.Max(w.At, outer) + 0.12;
                    if (normal < lo || normal > hi) continue;
                }
                return (w, op);
            }
        }
        return null;
    }

    /// <summary>选择模式的光标提示：门窗两端是改宽、洞内是挪位置，其余保持默认。</summary>
    private Cursor SelectHoverCursor(Point m)
    {
        if (HitOpening(m) is not { } oh) return Cursor.Default;
        var edge = OpeningEdgeAt(oh.Wall, oh.Op, m);
        if (edge == 0) return CursorSizeAll;
        return oh.Wall.AlongX ? CursorSizeWestEast : CursorSizeNorthSouth;
    }

    /// <summary>悬在墙身上：给一个垂直墙面的双向箭头，提示这里按住能整面墙平移。</summary>
    private Cursor? WallHoverCursor(Point m)
    {
        if (HitOpening(m) is not null) return null;   // 门窗洞口上按的还是门窗，交给它自己的光标
        if (HitTest(m) is not { Type: "wall", Index: var wi }) return null;
        if (wi < 0 || wi >= _doc.Walls.Count) return null;
        return _doc.Walls[wi].AlongX ? CursorSizeNorthSouth : CursorSizeWestEast;
    }

    private (string Type, int Index)? HitTest(Point m)
    {
        // 命中优先级：房间名文字 > 设备 > 家具 > 墙 > 房间；
        // 房间名画在最上层（常常压在家具上），所以先判它，不然永远点不中。
        // 关掉的层不参与命中，点在藏起来的东西上会落到下层的墙 / 地面。
        var labelIdx = _showLabelLayer ? HitRoomLabel(m) : -1;
        if (labelIdx >= 0) return ("label", labelIdx);

        if (ShowDevicesOnCanvas)
        for (var i = _doc.Devices.Count - 1; i >= 0; i--)
        {
            var d = _doc.Devices[i];
            if (Math.Abs(m.X - d.X) <= 0.3 && Math.Abs(m.Y - d.Y) <= 0.3)
                return ("device", i);
        }
        if (ShowFurnitureOnCanvas)
        {
            // 抓取余量：窗帘、镜面、挂画这类贴墙家具只有几厘米厚，按屏幕算不到 4px，
            // 一丝余量都不给就基本点不中（老方案里已经下架的类型也就跟着无法编辑 / 删除）
            var pad = 5 / Math.Max(1, _scale);
            for (var i = _doc.Furniture.Count - 1; i >= 0; i--)
            {
                var f = _doc.Furniture[i];
                // 转过角度的家具按本地坐标判：直接用轴对齐矩形会在四个角上误命中
                if (IsTurned(f))
                {
                    var orient = FurnitureOrientation.Of(f.Kind, f.W, f.D, f.Flipped);
                    var (u, v) = FurnitureWorldToLocal(f, m.X, m.Y);
                    if (Math.Abs(u) <= orient.Width / 2 + pad && Math.Abs(v) <= orient.Depth / 2 + pad)
                        return ("furniture", i);
                    continue;
                }
                if (m.X >= f.X - pad && m.X <= f.X + f.W + pad
                    && m.Y >= f.Y - pad && m.Y <= f.Y + f.D + pad)
                    return ("furniture", i);
            }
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

        // 点开某间房的范围时，区域本身也算一层命中：方便继续点别的块 / 空白处收起
        return null;
    }

    /// <summary>命中房间名胶囊：直接用这一帧画出来的位置，名称压在家具上也点得中。</summary>
    private string? HitRoomChip(Point m)
    {
        for (var i = _roomChipHits.Count - 1; i >= 0; i--)
        {
            var chip = _roomChipHits[i];
            if (Math.Abs(m.X - chip.CX) <= chip.W / 2 && Math.Abs(m.Y - chip.CY) <= chip.H / 2)
                return chip.Name;
        }
        return null;
    }

    /// <summary>左侧房间清单只高亮当前这间，其他取消；不改选中对象。</summary>
    private void HighlightRoomRow(string? name)
    {
        if (RoomListStack is null) return;
        foreach (var child in RoomListStack.Children.OfType<Border>())
        {
            if (child.Tag is not string rowName) continue;
            child.Classes.Set("on", string.Equals(rowName, (name ?? "").Trim(), StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// 点房间名胶囊：把这个房间的范围亮出来（虚线 + 浅色底），并选中主块，
    /// 在其他页面也能直接拖四边 / 四角改范围；点空白处收起。
    /// </summary>
    private void RevealRoomArea(string name)
    {
        _areaRevealName = name;
        _roomAreaName = name;
        var groups = RoomAreaGroups();
        var found = groups.FindIndex(g => string.Equals(g.Name, name, StringComparison.Ordinal));
        if (found >= 0)
        {
            _selection = ("area", groups[found].Main);
        }
        _selOpeningWall = null;
        _selOpening = null;
        _moving = null;
        HighlightRoomRow(name);

        BuildProps();
        RenderCanvas();
        UpdateStatus($"已显示「{name}」的范围 · 拖边 / 拖角可调整，点空白处收起");
    }

    /// <summary>命中房间名文字：按文字实际宽度算可点范围，比逐字点要宽松一点。</summary>
    private int HitRoomLabel(Point m)
    {
        var size = 13f * (float)_renderScale;
        var font = LabelFont(size);
        // 已经划成区域的房间名由胶囊响应，旧文字标签即使还在数据里也不再抢点击
        var assignedNames = new HashSet<string>(
            _doc.RoomAreas.Where(a => a.W > 0.01 && a.H > 0.01)
                .Select(a => (a.Name ?? "").Trim()).Where(n => n.Length > 0),
            StringComparer.Ordinal);
        // 画布坐标 → 设备像素，和绘制标签时用的是同一套换算
        var dx = (_pan.X + m.X * _scale) * _renderScale;
        var dy = (_pan.Y + m.Y * _scale) * _renderScale;
        for (var i = _doc.RoomLabels.Count - 1; i >= 0; i--)
        {
            var label = _doc.RoomLabels[i];
            if (string.IsNullOrWhiteSpace(label.Text)) continue;
            if (assignedNames.Contains(label.Text.Trim())) continue;
            var cx = (_pan.X + label.X * _scale) * _renderScale;
            var cy = (_pan.Y + label.Y * _scale) * _renderScale;
            var halfW = font.MeasureText(label.Text) / 2 + 6 * (float)_renderScale;
            var halfH = size * 1.1f;
            if (Math.Abs(dx - cx) <= halfW && Math.Abs(dy - cy) <= halfH) return i;
        }
        return -1;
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

    /// <summary>
    /// 按住 Alt 拖之前的复制：原件留在原处，接着拖的是这份复制品。
    /// 先把历史记在复制之前，撤销时连这份复制一起收回，不会留下一个孤儿。
    /// </summary>
    private (string Type, int Index) DuplicateItemForDrag((string Type, int Index) sel)
    {
        PushHistory();
        return DuplicateItemCore(sel);
    }

    private (string Type, int Index) DuplicateItemCore((string Type, int Index) sel,
        Dictionary<string, string>? groupMap = null)
    {
        switch (sel.Type)
        {
            case "furniture" when sel.Index < _doc.Furniture.Count:
            {
                var s = _doc.Furniture[sel.Index];
                var newId = _doc.NewFurnitureId();
                var sourceGroup = (s.GroupId ?? "").Trim();
                var copy = new FloorPlanDocument.FurnitureDto
                {
                    Id = newId,
                    GroupId = sourceGroup.Length > 0 && groupMap is not null
                              && groupMap.TryGetValue(sourceGroup, out var newGroupId)
                        ? newGroupId
                        : null,
                    Kind = s.Kind, X = s.X, Y = s.Y, W = s.W, D = s.D, H = s.H, Z = s.Z,
                    Color = s.Color, Rotation = s.Rotation, Flipped = s.Flipped,
                    Glow = s.Glow, WithSeats = s.WithSeats, Angle = s.Angle,
                    SinkAt = s.SinkAt, StoveAt = s.StoveAt,
                    DeviceId = null, EdgeLight = s.EdgeLight, DarkBoard = s.DarkBoard,
                    SquareLamp = s.SquareLamp,
                    Tone = s.Tone
                };
                _doc.Furniture.Add(copy);
                // 挂在这件家具上的控制器一起复制一份：复制品保持相对位置，各自独立控制
                foreach (var c in _doc.ControllersOf(s).ToList())
                {
                    var (_, clone) = CloneController(c, newId, s.X, s.Y, copy.X, copy.Y);
                    if (string.Equals(s.DeviceId, c.Id, StringComparison.Ordinal)) copy.DeviceId = clone.Id;
                }
                return ("furniture", _doc.Furniture.Count - 1);
            }
            case "device" when sel.Index < _doc.Devices.Count:
            {
                var s = _doc.Devices[sel.Index];
                var n = _doc.Devices.Count(d => d.Icon == s.Icon) + 1;
                _doc.Devices.Add(new FloorPlanDocument.DeviceDto
                {
                    Id = $"{s.Icon}{n}_{DateTime.Now:HHmmssfff}",
                    Name = s.Name,
                    Icon = s.Icon,
                    X = s.X, Y = s.Y, Z = s.Z,
                    RoomId = s.RoomId,
                    IsOn = s.IsOn,
                    SourceId = s.SourceId,
                    // 绑定的真机与帘层一起带走：复制出来的点位也能直接控制
                    BoundDids = new List<string>(s.BoundDids),
                    PanelItems = s.PanelItems?.Select(p => p.Clone()).ToList(),
                    CurtainLayers = s.CurtainLayers?.Select(c => new FloorPlanDocument.CurtainLayerDto
                    {
                        Role = c.Role,
                        Motors = c.Motors
                            .Select(m => new FloorPlanDocument.CurtainMotorDto { Did = m.Did, Siid = m.Siid })
                            .ToList()
                    }).ToList()
                });
                return ("device", _doc.Devices.Count - 1);
            }
            case "label" when sel.Index < _doc.RoomLabels.Count:
            {
                var s = _doc.RoomLabels[sel.Index];
                _doc.RoomLabels.Add(new FloorPlanDocument.RoomLabelDto
                {
                    Id = $"rlabel_{DateTime.Now:HHmmssfff}_{_doc.RoomLabels.Count + 1}",
                    Text = s.Text,
                    X = s.X,
                    Y = s.Y
                });
                return ("label", _doc.RoomLabels.Count - 1);
            }
            default:
                return sel;
        }
    }

    private double[] SnapshotItem((string Type, int Index) sel) => sel.Type switch
    {
        "furniture" => [_doc.Furniture[sel.Index].X, _doc.Furniture[sel.Index].Y],
        "device" => [_doc.Devices[sel.Index].X, _doc.Devices[sel.Index].Y],
        "label" => [_doc.RoomLabels[sel.Index].X, _doc.RoomLabels[sel.Index].Y],
        "room" => _doc.Rooms[sel.Index].Polygon.SelectMany(p => new[] { p.X, p.Y }).ToArray(),
        _ => []
    };

    private void ApplyItemDelta(string type, int index, double[] orig, double dx, double dy)
    {
        switch (type)
        {
            case "furniture" when index < _doc.Furniture.Count:
            {
                var f = _doc.Furniture[index];
                var nextX = orig[0] + dx;
                var nextY = orig[1] + dy;
                var stepX = nextX - f.X;
                var stepY = nextY - f.Y;
                f.X = nextX;
                f.Y = nextY;
                // 挂靠这件家具的控制器（设备控制按钮）跟着家具一起挪
                if (!string.IsNullOrWhiteSpace(f.Id))
                {
                    foreach (var c in _doc.Devices.Where(c => string.Equals(c.HostFurnitureId, f.Id, StringComparison.Ordinal)))
                    {
                        c.X += stepX;
                        c.Y += stepY;
                    }
                }
                break;
            }
            case "device" when index < _doc.Devices.Count:
                _doc.Devices[index].X = orig[0] + dx;
                _doc.Devices[index].Y = orig[1] + dy;
                break;
            case "label" when index < _doc.RoomLabels.Count:
                _doc.RoomLabels[index].X = orig[0] + dx;
                _doc.RoomLabels[index].Y = orig[1] + dy;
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
            case "room" when sel.Index < _doc.Rooms.Count:
            {
                var room = _doc.Rooms[sel.Index];
                // 自动分出来的房间删掉就记住这个位置，别在下一次画墙结束时又补回来
                if (room.Id.StartsWith("auto_", StringComparison.Ordinal) && room.Polygon.Count >= 3)
                {
                    var probe = RepresentativePoint(room.Polygon);
                    _autoRoomSuppressed.Add($"{Math.Round(probe.X, 1):0.0}|{Math.Round(probe.Y, 1):0.0}");
                }
                _doc.Rooms.RemoveAt(sel.Index);
                break;
            }
            case "wall" when sel.Index < _doc.Walls.Count: _doc.Walls.RemoveAt(sel.Index); break;
            case "furniture" when sel.Index < _doc.Furniture.Count:
            {
                var f = _doc.Furniture[sel.Index];
                // 家具删掉后，挂靠在上面的控制器保留为独立控制器（真机绑定不能悄悄一起删掉）
                if (!string.IsNullOrWhiteSpace(f.Id))
                {
                    foreach (var c in _doc.Devices.Where(c => string.Equals(c.HostFurnitureId, f.Id, StringComparison.Ordinal)))
                        c.HostFurnitureId = null;
                }
                _doc.Furniture.RemoveAt(sel.Index);
                _doc.NormalizeFurnitureGroups();
                break;
            }
            case "device" when sel.Index < _doc.Devices.Count:
            {
                var id = _doc.Devices[sel.Index].Id;
                foreach (var f in _doc.Furniture.Where(f => string.Equals(f.DeviceId, id, StringComparison.Ordinal)))
                    f.DeviceId = null;
                _doc.Devices.RemoveAt(sel.Index);
                break;
            }
            case "label" when sel.Index < _doc.RoomLabels.Count: _doc.RoomLabels.RemoveAt(sel.Index); break;
            case "area" when sel.Index < _doc.RoomAreas.Count:
                _doc.RoomAreas.RemoveAt(sel.Index);
                BuildRoomList();
                break;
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

    /// <summary>
    /// 在房间里拉一条线把房间拆成两个：线偏横就横着切、偏竖就竖着切，
    /// 切完两块各成房间，中间只用虚线分界——不是墙，同一空间照样连通。
    /// </summary>
    private void CommitRoomSplit(Point from, Point to)
    {
        var dx = Math.Abs(to.X - from.X);
        var dy = Math.Abs(to.Y - from.Y);
        if (dx < 0.25 && dy < 0.25)
        {
            UpdateStatus("拉得太短：在房间里拉一条穿过它的线，松手就分割");
            return;
        }

        var horizontal = dx >= dy;                       // 拉的方向偏横 → 横着切一刀
        var at = horizontal ? Snap((from.Y + to.Y) / 2) : Snap((from.X + to.X) / 2);
        var probe = horizontal
            ? new Point((from.X + to.X) / 2, at)
            : new Point(at, (from.Y + to.Y) / 2);

        var idx = -1;
        for (var i = _doc.Rooms.Count - 1; i >= 0; i--)
        {
            if (_doc.Rooms[i].Polygon.Count >= 3 && PointInPolygon(probe, _doc.Rooms[i].Polygon))
            {
                idx = i;
                break;
            }
        }

        if (idx < 0)
        {
            UpdateStatus("这条线不在任何房间里：把虚线画在房间内部再松手");
            return;
        }

        var parts = SplitPolygon(_doc.Rooms[idx].Polygon, horizontal, at);
        if (parts is null)
        {
            UpdateStatus("这条线没把房间切成两块，换个位置或方向试试");
            return;
        }

        var (first, second) = parts.Value;
        // 切在拐角上会出现重叠边：两块面积加起来对不上原房间就当作没切
        var whole = PolygonArea(_doc.Rooms[idx].Polygon);
        if (PolygonArea(first) < 0.3 || PolygonArea(second) < 0.3 ||
            Math.Abs(PolygonArea(first) + PolygonArea(second) - whole) > 0.02)
        {
            UpdateStatus("这条线正好压在房间边上，往里挪一点再分割");
            return;
        }

        PushHistory();
        var room = _doc.Rooms[idx];
        var n = _doc.Rooms.Count + 1;
        var newRoom = new FloorPlanDocument.RoomDto
        {
            Id = $"room{n}_{DateTime.Now:HHmmss}",
            Name = $"房间{n}",
            Pattern = room.Pattern,
            FloorColor = FloorColors[(n - 1) % FloorColors.Length],
            ShowLabel = room.ShowLabel
        };
        newRoom.Polygon.AddRange(second);
        room.Polygon = first;
        _doc.Rooms.Insert(idx + 1, newRoom);

        // 设备跟着落到自己那半边
        foreach (var dv in _doc.Devices)
        {
            if (PointInPolygon(new Point(dv.X, dv.Y), second)) dv.RoomId = newRoom.Id;
        }

        _selection = ("room", idx);
        BuildProps();
        RenderCanvas();
        UpdateStatus($"已分成「{room.Name}」和「{newRoom.Name}」，中间是虚线分界");
    }

    /// <summary>用一条横 / 竖直线把多边形切成两块；切不开（落在边上、切出多块）时返回 null。</summary>
    private static (List<FloorPlanDocument.PointDto> First, List<FloorPlanDocument.PointDto> Second)? SplitPolygon(
        IReadOnlyList<FloorPlanDocument.PointDto> poly, bool horizontal, double at)
    {
        var n = poly.Count;
        if (n < 3) return null;

        // 正好压在切线上（差值 ≈ 0）的顶点统一推到正侧，避免出现零长度边
        var sides = new double[n];
        for (var i = 0; i < n; i++)
        {
            var d = (horizontal ? poly[i].Y : poly[i].X) - at;
            sides[i] = Math.Abs(d) < 1e-6 ? 1e-6 : d;
        }

        var cuts = new List<(int Edge, FloorPlanDocument.PointDto Point)>();
        for (var i = 0; i < n; i++)
        {
            var j = (i + 1) % n;
            if ((sides[i] > 0) == (sides[j] > 0)) continue;
            var t = sides[i] / (sides[i] - sides[j]);
            var x = poly[i].X + (poly[j].X - poly[i].X) * t;
            var y = poly[i].Y + (poly[j].Y - poly[i].Y) * t;
            cuts.Add((i, new FloorPlanDocument.PointDto(Math.Round(x, 4), Math.Round(y, 4))));
        }

        if (cuts.Count != 2 || cuts[0].Edge == cuts[1].Edge) return null;
        var c0 = cuts[0];
        var c1 = cuts[1];

        var first = new List<FloorPlanDocument.PointDto> { c0.Point };
        for (var k = (c0.Edge + 1) % n; ; k = (k + 1) % n)
        {
            first.Add(poly[k]);
            if (k == c1.Edge) break;
        }
        first.Add(c1.Point);

        var second = new List<FloorPlanDocument.PointDto> { c1.Point };
        for (var k = (c1.Edge + 1) % n; ; k = (k + 1) % n)
        {
            second.Add(poly[k]);
            if (k == c0.Edge) break;
        }
        second.Add(c0.Point);

        return (CleanRing(first), CleanRing(second));
    }

    /// <summary>整理一圈轮廓：去掉重复点和同一直线上的中间点。</summary>
    private static List<FloorPlanDocument.PointDto> CleanRing(List<FloorPlanDocument.PointDto> pts)
    {
        var deduped = new List<FloorPlanDocument.PointDto>();
        foreach (var p in pts)
        {
            if (deduped.Count > 0 &&
                Math.Abs(deduped[^1].X - p.X) < 1e-6 && Math.Abs(deduped[^1].Y - p.Y) < 1e-6) continue;
            deduped.Add(p);
        }

        if (deduped.Count > 1 &&
            Math.Abs(deduped[0].X - deduped[^1].X) < 1e-6 && Math.Abs(deduped[0].Y - deduped[^1].Y) < 1e-6)
            deduped.RemoveAt(deduped.Count - 1);

        var simple = new List<FloorPlanDocument.PointDto>();
        for (var i = 0; i < deduped.Count; i++)
        {
            var prev = deduped[(i - 1 + deduped.Count) % deduped.Count];
            var cur = deduped[i];
            var next = deduped[(i + 1) % deduped.Count];
            var cross = (cur.X - prev.X) * (next.Y - prev.Y) - (cur.Y - prev.Y) * (next.X - prev.X);
            if (Math.Abs(cross) < 1e-6) continue;
            simple.Add(cur);
        }

        return simple.Count >= 3 ? simple : deduped;
    }

    private static double PolygonArea(IReadOnlyList<FloorPlanDocument.PointDto> poly)
    {
        double sum = 0;
        for (var i = 0; i < poly.Count; i++)
        {
            var a = poly[i];
            var b = poly[(i + 1) % poly.Count];
            sum += a.X * b.Y - b.X * a.Y;
        }

        return Math.Abs(sum) / 2;
    }

    /// <summary>两个房间共用的那条边：分割房间留下的虚线分界。</summary>
    private static IEnumerable<(FloorPlanDocument.PointDto A, FloorPlanDocument.PointDto B)> RoomSharedEdges(
        IReadOnlyList<FloorPlanDocument.RoomDto> rooms)
    {
        static bool Same(FloorPlanDocument.PointDto u, FloorPlanDocument.PointDto v) =>
            Math.Abs(u.X - v.X) < 1e-3 && Math.Abs(u.Y - v.Y) < 1e-3;

        for (var i = 0; i < rooms.Count; i++)
        {
            var p = rooms[i].Polygon;
            if (p.Count < 3) continue;
            for (var j = i + 1; j < rooms.Count; j++)
            {
                var q = rooms[j].Polygon;
                if (q.Count < 3) continue;
                for (var a = 0; a < p.Count; a++)
                {
                    var p0 = p[a];
                    var p1 = p[(a + 1) % p.Count];
                    for (var b = 0; b < q.Count; b++)
                    {
                        var q0 = q[b];
                        var q1 = q[(b + 1) % q.Count];
                        if (Same(p0, q1) && Same(p1, q0)) yield return (p0, p1);
                    }
                }
            }
        }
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

    /// <summary>
    /// 家具的吸附参考线：墙面（横墙给 Y、竖墙给 X）、房间外包边、其它家具的四条边。
    /// 墙给的是两条「面」而不是中线 —— 吸到中线等于让半个墙厚吃进家具，
    /// 3D 里柜子 / 床就穿进墙里，看着像模型错位。
    /// excludeFurniture 传正在拖的那一件，避免自己吸自己。
    /// </summary>
    private void CollectSnapLines(int excludeFurniture, List<double> xs, List<double> ys)
    {
        xs.Clear();
        ys.Clear();
        foreach (var wall in _doc.Walls)
        {
            var half = Math.Max(wall.Thickness, 0.02) / 2;
            if (wall.AlongX)
            {
                ys.Add(wall.At - half);
                ys.Add(wall.At + half);
            }
            else
            {
                xs.Add(wall.At - half);
                xs.Add(wall.At + half);
            }
        }
        foreach (var room in _doc.Rooms)
        {
            if (room.Polygon.Count == 0) continue;
            xs.Add(room.Polygon.Min(p => p.X));
            xs.Add(room.Polygon.Max(p => p.X));
            ys.Add(room.Polygon.Min(p => p.Y));
            ys.Add(room.Polygon.Max(p => p.Y));
        }
        for (var i = 0; i < _doc.Furniture.Count; i++)
        {
            if (i == excludeFurniture) continue;
            var f = _doc.Furniture[i];
            xs.Add(f.X);
            xs.Add(f.X + f.W);
            ys.Add(f.Y);
            ys.Add(f.Y + f.D);
        }
    }

    /// <summary>吸附容差：屏幕上大约 8px，换算成米；缩得太小时封顶，免得半张图都在吸。</summary>
    private double SnapTolerance => Math.Clamp(8 / Math.Max(_scale, 1e-3), 0.02, 0.25);

    /// <summary>
    /// 把家具从墙里推出来：只处理「半个墙厚」级别的浅重叠（贴墙贴着中线放好的那种），
    /// 位移超过多半块墙就不动，免得把真的拖过界的东西甩到房间另一头。
    /// 3D 里家具和墙是实打实的体块，埋进去半个墙厚就是肉眼可见的穿墙 / 错位。
    /// 规则本身放在文档里，3D 出图时用的是同一份。
    /// </summary>
    private bool PushFurnitureOutOfWalls(FloorPlanDocument.FurnitureDto f) =>
        _doc.PushFurnitureOutOfWalls(f);

    /// <summary>单轴贴边：a / b 是这件家具在该轴上的两条边，谁离参考线最近就把整块平移过去。</summary>
    private static (double Pos, double? Line) SnapAxisTo(double a, double b, List<double> lines, double tol)
    {
        double? line = null;
        var shift = 0.0;
        var best = tol;
        foreach (var c in lines)
        {
            var da = Math.Abs(c - a);
            if (da < best) { best = da; shift = c - a; line = c; }
            var db = Math.Abs(c - b);
            if (db < best) { best = db; shift = c - b; line = c; }
        }
        return (a + shift, line);
    }

    /// <summary>家具贴边吸附（放置 / 拖动共用）：返回新位置，以及真正吸上的参考线（没吸上为 null）。</summary>
    private (double X, double Y, double? LineX, double? LineY) SnapFurnitureEdges(
        double x, double y, double w, double d, int excludeFurniture = -1)
    {
        var xs = new List<double>();
        var ys = new List<double>();
        CollectSnapLines(excludeFurniture, xs, ys);
        var tol = SnapTolerance;
        var (nx, lineX) = SnapAxisTo(x, x + w, xs, tol);
        var (ny, lineY) = SnapAxisTo(y, y + d, ys, tol);
        return (nx, ny, lineX, lineY);
    }

    /// <summary>拖四角改尺寸时的单点吸附：拖动的那条边靠近参考线就贴上去。</summary>
    private (double X, double Y, double? LineX, double? LineY) SnapFurnitureCorner(
        int excludeFurniture, double x, double y)
    {
        var xs = new List<double>();
        var ys = new List<double>();
        CollectSnapLines(excludeFurniture, xs, ys);
        var tol = SnapTolerance;
        double? lineX = null;
        double? lineY = null;
        var bestX = tol;
        foreach (var c in xs)
        {
            var dd = Math.Abs(c - x);
            if (dd < bestX) { bestX = dd; x = c; lineX = c; }
        }
        var bestY = tol;
        foreach (var c in ys)
        {
            var dd = Math.Abs(c - y);
            if (dd < bestY) { bestY = dd; y = c; lineY = c; }
        }
        return (x, y, lineX, lineY);
    }

    /// <summary>记下这一帧吸上的参考线，交给渲染画出来；没有吸上就清空。</summary>
    private void SetSnapGuides(double? lineX, double? lineY)
    {
        _snapGuides.Clear();
        if (lineX is { } x) _snapGuides.Add((true, x));
        if (lineY is { } y) _snapGuides.Add((false, y));
    }

    /// <summary>
    /// 家具落位时的默认离地高度：
    /// 壁挂 / 吊装件贴着墙和顶走，台面件（电视 / 显示器 / 台灯）自动落到下面的家具台面上，
    /// 下面没有台面可落时给一个合理高度 —— 电视、显示器默认不该躺在地板上。
    /// </summary>
    private double DefaultFurnitureZ(FurnitureKind kind, double x, double y, double w, double d, double h)
    {
        double WallMount(double wanted) => Math.Round(Math.Clamp(wanted, 0.2, Math.Max(0.2, _wallHeight - h)), 2);

        switch (kind)
        {
            case FurnitureKind.PendantLamp:
                // 吊灯按 0.8m 长灯线从层高往下吊，层高再低也不会掉到地面上
                return FloorPlanDocument.PendantDefaultZ(h);
            case FurnitureKind.Curtain:
                return 0.10;
            case FurnitureKind.WallArt:
                return WallMount(_wallHeight * 0.55);
            case FurnitureKind.Mirror:
                return WallMount(_wallHeight * 0.42);
            case FurnitureKind.AirConditioner:
                return WallMount(_wallHeight - 0.42);
            case FurnitureKind.GasWaterHeater:
                // 燃气热水器一般装在吊柜下方、橱柜台面上方
                return WallMount(1.4);
            case FurnitureKind.ElectricWaterHeater:
                // 电热水器横桶挂在顶上，桶底别低于层高一半
                return WallMount(_wallHeight - Math.Max(0.45, h + 0.1));
            case FurnitureKind.RangeHood:
                // 烟机底边离灶台约 0.75m，灶台按 0.9m 估
                return WallMount(1.65);
            case FurnitureKind.WallCabinet:
                // 吊柜底面离台面约 0.6m：台面按 0.9m 算，装出来就是 1.5m
                return WallMount(1.5);
            case FurnitureKind.MirrorCabinet:
                // 镜柜压在浴室柜台面上方：台面 0.85m，镜柜底再抬 0.25m
                return WallMount(1.15);
            case FurnitureKind.CeilingAc:
                // 风管机半嵌在吊顶里，底面比层高低一档
                return Math.Round(Math.Max(1.9, _wallHeight - Math.Max(0.22, h + 0.02)), 2);
            case FurnitureKind.CeilingLamp:
                // 吸顶灯贴顶：底面比层高低一档，和灯带一样不贴死吊顶
                return Math.Round(Math.Max(0.2, _wallHeight - Math.Max(0.07, h + 0.02)), 2);
            case FurnitureKind.LightStrip:
                // 灯带默认贴顶；想贴在柜底直接拖高度或用 Z 输入框调。
                // 高度下限只用来兜矮墙，别把 Z 顶到墙顶外面去
                return Math.Round(Math.Min(
                    Math.Max(1.6, _wallHeight - Math.Max(0.06, h + 0.02)),
                    Math.Max(0.2, _wallHeight - h)), 2);
            case FurnitureKind.ShowerHead:
                return WallMount(1.05);
            case FurnitureKind.Pegboard:
                // 洞洞板默认挂在墙中偏上：板心落在 55% 墙高处，板高按真实尺寸
                return FloorPlanDocument.PegboardDefaultZ(h);
            case FurnitureKind.SquatToilet:
            case FurnitureKind.Dishwasher:
            case FurnitureKind.WasherDryerStack:
                return 0;
            case FurnitureKind.AirConditionerFloor:
                return 0;
            case FurnitureKind.Tv:
            case FurnitureKind.Monitor:
            case FurnitureKind.TableLamp:
            {
                // 压在下方的柜面 / 桌面上：电视柜、书桌、床头柜都走这条
                if (SupportTopUnder(x, y, w, d) is { } top)
                {
                    return Math.Round(top + 0.01, 2);
                }

                return kind switch
                {
                    FurnitureKind.Tv => WallMount(_wallHeight * 0.62),
                    FurnitureKind.Monitor => 0.74,
                    _ => 0.45
                };
            }
            case FurnitureKind.PcCase:
                // 电脑主机：有桌面就落到桌面上，没桌面就落地
                return SupportTopUnder(x, y, w, d) is { } pcTop ? Math.Round(pcTop + 0.01, 2) : 0;
            default:
                return 0;
        }
    }

    /// <summary>落点下方最高的家具台面：高度在 0.25~1.6m 之间，且盖住落点四分之一以上。</summary>
    private double? SupportTopUnder(double x, double y, double w, double d)
    {
        double? best = null;
        var area = Math.Max(0.0001, w * d);
        foreach (var other in _doc.Furniture)
        {
            var top = other.Z + other.H;
            if (top < 0.25 || top > 1.6)
            {
                continue;
            }

            var ix = Math.Min(x + w, other.X + other.W) - Math.Max(x, other.X);
            var iy = Math.Min(y + d, other.Y + other.D) - Math.Max(y, other.Y);
            if (ix <= 0.02 || iy <= 0.02 || ix * iy < area * 0.25)
            {
                continue;
            }

            if (best is null || top > best)
            {
                best = top;
            }
        }

        return best;
    }

    /// <summary>嵌入式电器的类型：落到柜子上时会被自动收进柜体里。</summary>
    private static readonly HashSet<string> BuiltInKinds = new(StringComparer.Ordinal)
    {
        nameof(FurnitureKind.Dishwasher)
    };

    /// <summary>
    /// 嵌入式电器对齐进柜体：落点盖住柜子一半以上就当作「装进这台柜子」——
    /// 进深收成柜体主段深、正面和柜门齐平，宽度按 0.6m 一格的模数对到柜内某个槽位，
    /// 3D 里柜门会在这一截让位给电器自己的面板。
    /// </summary>
    private bool SnapBuiltInIntoCounter(FloorPlanDocument.FurnitureDto f)
    {
        if (!BuiltInKinds.Contains(f.Kind)) return false;
        if (IsTurned(f)) return false;

        var area = Math.Max(0.0001, f.W * f.D);
        FloorPlanDocument.FurnitureDto? host = null;
        var bestOverlap = area * 0.5;
        foreach (var other in _doc.Furniture)
        {
            if (ReferenceEquals(other, f)) continue;
            if (other.Kind is not ("KitchenCounter" or "WallCabinet" or "KitchenIsland")) continue;
            if (IsTurned(other)) continue;
            var ix = Math.Min(f.X + f.W, other.X + other.W) - Math.Max(f.X, other.X);
            var iy = Math.Min(f.Y + f.D, other.Y + other.D) - Math.Max(f.Y, other.Y);
            if (ix <= 0.02 || iy <= 0.02) continue;
            var overlap = ix * iy;
            if (overlap <= bestOverlap) continue;
            bestOverlap = overlap;
            host = other;
        }
        if (host is null) return false;

        // 柜子的进深：电器就装在这一段里，正面和柜门齐平
        var mainDepth = Math.Min(host.D, host.Kind == "WallCabinet" ? 0.36 : 0.62);
        var depth = Math.Max(0.3, Math.Min(0.6, mainDepth - 0.02));
        var height = Math.Max(0.4, Math.Min(host.H, 0.82));

        // 宽度按 0.6m 模数吸附：从柜子左端起数第几格，落在格子里居中
        var slot = 0.6;
        var offset = f.X + f.W / 2 - host.X;
        var snappedCenter = host.X + Math.Clamp(Math.Round(offset / slot) * slot, slot / 2, host.W - slot / 2);
        var width = Math.Min(f.W, host.W - 0.04);

        var nextX = Math.Round(snappedCenter - width / 2, 3);
        var nextY = Math.Round(host.Y + mainDepth - depth, 3);
        var nextZ = host.Kind == "WallCabinet" ? Math.Round(host.Z, 3) : 0d;
        var nextW = Math.Round(width, 3);
        var nextD = Math.Round(depth, 3);
        var nextH = Math.Round(height, 3);

        if (Math.Abs(f.X - nextX) < 0.002 && Math.Abs(f.Y - nextY) < 0.002 &&
            Math.Abs(f.W - nextW) < 0.002 && Math.Abs(f.D - nextD) < 0.002 &&
            Math.Abs(f.H - nextH) < 0.002 && Math.Abs(f.Z - nextZ) < 0.002)
        {
            return false;
        }

        f.X = nextX;
        f.Y = nextY;
        f.W = nextW;
        f.D = nextD;
        f.H = nextH;
        f.Z = nextZ;
        return true;
    }

    private void PlaceFurniture(Point m)
    {
        if (!_furnitureChosen)
        {
            UpdateStatus("先在左侧家具家电面板里选一件，再点图上放置");
            return;
        }

        PlaceFurnitureAt(CurrentFurnitureKind, m);
    }

    /// <summary>按指定类型落一件家具（从家具库长按拖出来时直接用拖的那一件，不改当前选择）。</summary>
    private void PlaceFurnitureAt(FurnitureKind kind, Point m)
    {
        var idx = Array.FindIndex(FurnitureItems, i => i.Kind == kind);
        var (label, w, d, h) = idx >= 0 ? FurnitureDefaults[idx] : ("", 0.5, 0.5, 0.5);
        // 朝向只决定门 / 靠背在哪一面，W / D 保持默认占地，不交换。
        var flipped = _placeFlipped;
        // 到顶柜直接按当前层高落：衣柜 / 书架放下来就和墙齐平，不会先冒出一截再手改
        if (IsFullHeightCabinet(kind.ToString()))
        {
            h = Math.Round(_wallHeight, 2);
        }
        (w, d) = FitFurnitureSize(w, d, m);
        PushHistory();
        var (px0, py0, _, _) = SnapFurnitureEdges(m.X - w / 2, m.Y - d / 2, w, d);
        var dto = new FloorPlanDocument.FurnitureDto
        {
            Id = _doc.NewFurnitureId(),
            Kind = kind.ToString(),
            X = Math.Round(px0, 3),
            Y = Math.Round(py0, 3),
            W = w, D = d, H = h,
            Flipped = flipped,
            // 壁挂 / 台面家具别落到地上：电视挂墙或压柜面，显示器、台灯落在下面的家具台面上
            Z = DefaultFurnitureZ(kind, px0, py0, w, d, h)
        };
        _doc.Furniture.Add(dto);
        PushFurnitureOutOfWalls(dto);   // 贴着墙落的时候按墙面收一下，别让半个墙厚吃进柜子里
        // 嵌入式洗碗机直接落在柜子上：当场对齐进柜内，不用再手动挪
        var embedded = SnapBuiltInIntoCounter(dto);
        // 灯具默认自带一个灯光控制器（放在灯具旁边）：放好就能在右侧绑定真实设备，
        // 设备通过控制器开关，3D 里灯具的亮灭也跟着控制器走。
        var autoController = false;
        if (IsBindableLamp(kind.ToString()))
        {
            AddControllerBesideFurniture(dto, DeviceIconKind.Light, bindPrimary: true, on: true);
            autoController = true;
        }
        _selection = ("furniture", _doc.Furniture.Count - 1);
        // 一次只放一件：落位就收回选择模式，避免在图上连着点出一排
        EndOneShotPlacement();
        BuildProps();
        RenderCanvas();
        UpdateStatus(embedded
            ? $"已嵌入「{label}」· 放好可以接着改尺寸或再回家具家电面板拿一件"
            : autoController
                ? $"已放置「{label}」，并在旁边创建了灯光控制器 · 可在右侧绑定设备"
                : $"已放置「{label}」· 放好可以接着改尺寸或再回家具家电面板拿一件");
    }

    /// <summary>一次性的放置：落完这一件就把家具库 / 设备库的选中状态收掉，回到选择模式。</summary>
    private void EndOneShotPlacement()
    {
        _furnitureChosen = false;
        _deviceChosen = false;
        BuildTypeGrids();
        SelectTool("select");
    }

    private void PlaceDevice(Point m)
    {
        PlaceDeviceAt(CurrentDeviceKind, _deviceDoubleCurtain, m);
    }

    /// <summary>按指定类型落一个设备点位（从设备库长按拖出来时用拖的那一个）。</summary>
    private void PlaceDeviceAt(DeviceIconKind kind, bool doubleCurtainWanted, Point m)
    {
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
        // 落下来的永远是通用点位：真机在右侧「真实设备」卡片里显式绑定；
        // 没绑之前不编名字，等绑定后自动用那台真机的名称。
        var doubleCurtain = kind == DeviceIconKind.Curtain && doubleCurtainWanted;
        var label = DeviceItems.First(i => i.Kind == kind && i.DoubleCurtain == doubleCurtain).Label;
        var n = _doc.Devices.Count(d => d.Icon == kind.ToString()) + 1;
        id = $"{kind}{n}_{DateTime.Now:HHmmssfff}";
        var name = "";

        var dto = new FloorPlanDocument.DeviceDto
        {
            Id = id,
            Name = name,
            Icon = kind.ToString(),
            X = Math.Round(m.X, 3),
            Y = Math.Round(m.Y, 3),
            Z = z,
            RoomId = roomId,
            IsOn = false,
            SourceId = null,
            HostFurnitureId = null,
            BoundDids = new List<string>(),
            CurtainLayers = kind == DeviceIconKind.Curtain ? NewCurtainLayers(doubleCurtain) : null
        };
        // Id 撞车时补一个随机后缀，保证控制器身份唯一（后面的挂靠 / 绑定都按 Id 找）
        while (_doc.Devices.Any(d => string.Equals(d.Id, dto.Id, StringComparison.Ordinal)))
            dto.Id = $"{kind}{++n}_{DateTime.Now:HHmmssfff}{Guid.NewGuid():N}"[..24];
        _doc.Devices.Add(dto);
        _selection = ("device", _doc.Devices.Count - 1);
        // 一次只放一个控制器：落位就收回选择模式
        EndOneShotPlacement();
        BuildProps();
        RenderCanvas();
        UpdateStatus($"已放置「{label}」控制器 · 绑定设备后可用它在预览里开关");
    }

    /// <summary>新窗帘点位默认的帘层：单层只有布帘，双层再补一层纱帘。</summary>
    private static List<FloorPlanDocument.CurtainLayerDto> NewCurtainLayers(bool doubleCurtain)
    {
        var layers = new List<FloorPlanDocument.CurtainLayerDto>
        {
            new() { Role = nameof(CurtainLayerRole.Blackout) }
        };
        if (doubleCurtain)
            layers.Add(new FloorPlanDocument.CurtainLayerDto { Role = nameof(CurtainLayerRole.Sheer) });
        return layers;
    }

    /// <summary>选中项还指向真实存在的对象吗（下标越界就当作没选中，渲染和属性面板都别踩空）。</summary>
    private bool SelectionAlive((string Type, int Index) sel) => sel.Type switch
    {
        "room" => sel.Index >= 0 && sel.Index < _doc.Rooms.Count,
        "wall" => sel.Index >= 0 && sel.Index < _doc.Walls.Count,
        "furniture" => sel.Index >= 0 && sel.Index < _doc.Furniture.Count,
        "device" => sel.Index >= 0 && sel.Index < _doc.Devices.Count,
        "label" => sel.Index >= 0 && sel.Index < _doc.RoomLabels.Count,
        "area" => sel.Index >= 0 && sel.Index < _doc.RoomAreas.Count,
        "opening" => _selOpeningWall is not null && _selOpening is not null,
        _ => false
    };

    private (float X, float Y, float W, float H) SelectionRect((string Type, int Index) sel) => sel.Type switch
    {
        "room" when sel.Index >= 0 && sel.Index < _doc.Rooms.Count => RectOf(_doc.Rooms[sel.Index].Polygon),
        "wall" when sel.Index >= 0 && sel.Index < _doc.Walls.Count =>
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
        "furniture" when sel.Index >= 0 && sel.Index < _doc.Furniture.Count =>
            Rect((float)_doc.Furniture[sel.Index].X, (float)_doc.Furniture[sel.Index].Y,
                (float)_doc.Furniture[sel.Index].W, (float)_doc.Furniture[sel.Index].D),
        "device" when sel.Index >= 0 && sel.Index < _doc.Devices.Count =>
            Rect((float)(_doc.Devices[sel.Index].X - 0.3), (float)(_doc.Devices[sel.Index].Y - 0.3), 0.6f, 0.6f),
        "label" when sel.Index >= 0 && sel.Index < _doc.RoomLabels.Count =>
            Rect((float)(_doc.RoomLabels[sel.Index].X - 0.5), (float)(_doc.RoomLabels[sel.Index].Y - 0.2), 1f, 0.4f),
        "area" when sel.Index >= 0 && sel.Index < _doc.RoomAreas.Count =>
            RectOf(AreaPolygon(_doc.RoomAreas[sel.Index])),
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
        _areaRevealName = null;
        _nudgeSessionKey = null;
        BuildProps();
    }

    // ================= 多选：集合维护 =================

    private bool IsSelected((string Type, int Index) item) => _selected.Contains(item);

    /// <summary>选中某件家具所在的整个分组（未分组时只选它自己）。</summary>
    private void SelectFurnitureGroup(int index)
    {
        _selected.Clear();
        _selPrimary = null;
        if (index < 0 || index >= _doc.Furniture.Count) return;
        foreach (var member in _doc.FurnitureGroupOf(_doc.Furniture[index]))
        {
            var memberIndex = _doc.Furniture.IndexOf(member);
            if (memberIndex >= 0 && !_selected.Contains(("furniture", memberIndex)))
                _selected.Add(("furniture", memberIndex));
        }
        _selPrimary = _selected.Count == 1 ? _selected[0] : null;
    }

    /// <summary>框选 / 加选只碰到组里一件时，把同组其它件一起补进选中集合。</summary>
    private void ExpandSelectionToGroups()
    {
        var members = new List<(string Type, int Index)>();
        foreach (var item in _selected.Where(s => s.Type == "furniture" && s.Index >= 0 && s.Index < _doc.Furniture.Count))
        {
            var f = _doc.Furniture[item.Index];
            if (!_doc.IsGrouped(f)) continue;
            foreach (var member in _doc.FurnitureGroupOf(f))
            {
                var mi = _doc.Furniture.IndexOf(member);
                if (mi >= 0 && !members.Contains(("furniture", mi))) members.Add(("furniture", mi));
            }
        }
        foreach (var m in members)
            if (!_selected.Contains(m)) _selected.Add(m);
        _selPrimary = _selected.Count == 1 ? _selected[0] : null;
    }

    /// <summary>当前多选是否恰好是同一个家具分组：返回分组成员与种类，不是分组返回 null。</summary>
    private (string GroupId, string Kind, List<FloorPlanDocument.FurnitureDto> Members)? SelectedFurnitureGroup()
    {
        if (_selected.Count < 2) return null;
        if (_selected.Any(s => s.Type != "furniture" || s.Index < 0 || s.Index >= _doc.Furniture.Count)) return null;
        var picked = _selected.Select(s => _doc.Furniture[s.Index]).Distinct().ToList();
        var gid = (picked[0].GroupId ?? "").Trim();
        if (gid.Length == 0) return null;
        if (picked.Any(f => !string.Equals((f.GroupId ?? "").Trim(), gid, StringComparison.Ordinal))) return null;
        var all = _doc.FurnitureGroupOf(picked[0]);
        if (all.Count != picked.Count || all.Any(f => !picked.Contains(f))) return null;
        return (gid, picked[0].Kind, all);
    }

    /// <summary>多选里点一下：已经在里面就移出去，不在就加进来；碰到分组家具按整组加减。</summary>
    private void ToggleSelected((string Type, int Index) item)
    {
        if (item.Type == "furniture" && item.Index >= 0 && item.Index < _doc.Furniture.Count
            && _doc.IsGrouped(_doc.Furniture[item.Index]))
        {
            var groupItems = _doc.FurnitureGroupOf(_doc.Furniture[item.Index])
                .Select(f => (Type: "furniture", Index: _doc.Furniture.IndexOf(f)))
                .Where(x => x.Index >= 0)
                .ToList();
            if (groupItems.All(_selected.Contains))
                foreach (var gi in groupItems) _selected.Remove(gi);
            else
                foreach (var gi in groupItems)
                    if (!_selected.Contains(gi)) _selected.Add(gi);
            _selPrimary = _selected.Count == 1 ? _selected[0] : null;
            return;
        }
        if (!_selected.Remove(item)) _selected.Add(item);
        _selPrimary = _selected.Count == 1 ? _selected[0] : null;
    }

    /// <summary>把已经不存在的对象（删掉 / 撤销 / 分割后下标变了）从选中集合里清掉。</summary>
    private void PruneSelection()
    {
        for (var i = _selected.Count - 1; i >= 0; i--)
            if (!SelectionAlive(_selected[i])) _selected.RemoveAt(i);
        _selPrimary = _selected.Count == 1 ? _selected[0] : null;
    }

    /// <summary>某一项在米制里的外框：转过角度的家具按斜放后的四个角算。</summary>
    private (double X0, double Y0, double X1, double Y1)? ItemBoundsMeters((string Type, int Index) item)
    {
        switch (item.Type)
        {
            case "furniture" when item.Index >= 0 && item.Index < _doc.Furniture.Count:
            {
                var f = _doc.Furniture[item.Index];
                if (!IsTurned(f)) return (f.X, f.Y, f.X + f.W, f.Y + f.D);
                var corners = FurnitureCorners(f);
                return (corners.Min(c => c.X), corners.Min(c => c.Y),
                        corners.Max(c => c.X), corners.Max(c => c.Y));
            }
            case "device" when item.Index >= 0 && item.Index < _doc.Devices.Count:
            {
                var d = _doc.Devices[item.Index];
                return (d.X - 0.3, d.Y - 0.3, d.X + 0.3, d.Y + 0.3);
            }
            case "label" when item.Index >= 0 && item.Index < _doc.RoomLabels.Count:
            {
                var l = _doc.RoomLabels[item.Index];
                return (l.X - 0.5, l.Y - 0.2, l.X + 0.5, l.Y + 0.2);
            }
            default:
                return null;
        }
    }

    /// <summary>选中集合的合并外框（整组拖动的边界、整组旋转的圆心、框选都用它）。</summary>
    private (double X0, double Y0, double X1, double Y1)? SelectionBoundsMeters()
    {
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        var any = false;
        foreach (var item in _selected)
        {
            if (ItemBoundsMeters(item) is not { } b) continue;
            x0 = Math.Min(x0, b.X0);
            y0 = Math.Min(y0, b.Y0);
            x1 = Math.Max(x1, b.X1);
            y1 = Math.Max(y1, b.Y1);
            any = true;
        }
        return any ? (x0, y0, x1, y1) : null;
    }

    /// <summary>整组旋转圆点：挂在合并外框上边中点外面一截（像素坐标，和单选那枚同款）。</summary>
    private (float X, float Y)? GroupRotateKnobPixel()
    {
        if (_selected.Count < 2 || SelectionBoundsMeters() is not { } b) return null;
        var rs = (float)Math.Max(_renderScale, 0.0001);
        var x = (float)((_pan.X + (b.X0 + b.X1) / 2 * _scale) * _renderScale);
        var y = (float)((_pan.Y + b.Y0 * _scale) * _renderScale) - 26 * rs;
        return (x, y);
    }

    private bool HitGroupRotateKnob(Point logicalP)
    {
        if (GroupRotateKnobPixel() is not { } knob) return false;
        var tol = 12 * _renderScale;
        return Math.Abs(logicalP.X * _renderScale - knob.X) <= tol
               && Math.Abs(logicalP.Y * _renderScale - knob.Y) <= tol;
    }

    /// <summary>选中控制器时，它上方那枚可拖拽的绑定圆点（设备像素坐标）。</summary>
    private (float X, float Y)? ControllerBindDotPixel()
    {
        if (!_showDeviceLayer || _selected.Count != 1) return null;
        if (_selection is not { Type: "device", Index: var idx } || idx < 0 || idx >= _doc.Devices.Count) return null;
        var rs = (float)Math.Max(_renderScale, 0.0001);
        var d = _doc.Devices[idx];
        var x = (float)((_pan.X + d.X * _scale) * _renderScale);
        var y = (float)((_pan.Y + d.Y * _scale) * _renderScale) - 26 * rs;
        return (x, y);
    }

    private bool HitControllerBindDot(Point logicalP)
    {
        if (ControllerBindDotPixel() is not { } knob) return false;
        var tol = 12 * _renderScale;
        return Math.Abs(logicalP.X * _renderScale - knob.X) <= tol
               && Math.Abs(logicalP.Y * _renderScale - knob.Y) <= tol;
    }

    /// <summary>鼠标压在哪件家具上（取最上层的一件）：拖绑定圆点松手时用它找落点，没压到返回 -1。</summary>
    private int HitFurnitureAt(Point m)
    {
        if (!_showFurnitureLayer) return -1;
        var pad = 5 / Math.Max(1, _scale);
        for (var i = _doc.Furniture.Count - 1; i >= 0; i--)
        {
            var f = _doc.Furniture[i];
            if (IsTurned(f))
            {
                var orient = FurnitureOrientation.Of(f.Kind, f.W, f.D, f.Flipped);
                var (u, v) = FurnitureWorldToLocal(f, m.X, m.Y);
                if (Math.Abs(u) <= orient.Width / 2 + pad && Math.Abs(v) <= orient.Depth / 2 + pad) return i;
                continue;
            }
            if (m.X >= f.X - pad && m.X <= f.X + f.W + pad
                && m.Y >= f.Y - pad && m.Y <= f.Y + f.D + pad) return i;
        }
        return -1;
    }

    // ================= 多选：整组操作 =================

    private void BeginGroupMove(Point m)
    {
        var items = new List<(string Type, int Index, double[] Orig)>(_selected.Count);
        foreach (var item in _selected)
            if (SelectionAlive(item)) items.Add((item.Type, item.Index, SnapshotItem(item)));
        _groupMoving = (m, items);
        _groupMovePushed = false;
    }

    /// <summary>整组绕着合并外框的中心转：家具跟着自转，控制器绕圈走位。</summary>
    private void BeginGroupRotate(Point m)
    {
        if (SelectionBoundsMeters() is not { } b) return;
        var cx = (b.X0 + b.X1) / 2;
        var cy = (b.Y0 + b.Y1) / 2;
        var items = new List<(string Type, int Index, double X, double Y, double Angle)>(_selected.Count);
        foreach (var item in _selected)
        {
            if (!SelectionAlive(item)) continue;
            switch (item.Type)
            {
                case "furniture" when item.Index < _doc.Furniture.Count:
                {
                    var f = _doc.Furniture[item.Index];
                    items.Add((item.Type, item.Index, f.X, f.Y, f.Angle));
                    break;
                }
                case "device" when item.Index < _doc.Devices.Count:
                {
                    var d = _doc.Devices[item.Index];
                    items.Add((item.Type, item.Index, d.X, d.Y, 0));
                    break;
                }
            }
        }
        var startPointer = Math.Atan2(m.Y - cy, m.X - cx) * 180 / Math.PI;
        _groupRotating = (cx, cy, startPointer, items);
        _groupRotatePushed = false;
    }

    private void ApplyGroupRotation(double deltaDeg)
    {
        if (_groupRotating is not { } g) return;
        var rad = deltaDeg * Math.PI / 180;
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);
        foreach (var item in g.Items)
        {
            switch (item.Type)
            {
                case "furniture" when item.Index < _doc.Furniture.Count:
                {
                    var f = _doc.Furniture[item.Index];
                    var cx = item.X + f.W / 2;
                    var cy = item.Y + f.D / 2;
                    var (nx, ny) = RotateAround(cx, cy, g.CX, g.CY, cos, sin);
                    f.X = Math.Round(nx - f.W / 2, 3);
                    f.Y = Math.Round(ny - f.D / 2, 3);
                    f.Angle = Math.Round(NormalizeAngle(item.Angle + deltaDeg), 1);
                    break;
                }
                case "device" when item.Index < _doc.Devices.Count:
                {
                    var d = _doc.Devices[item.Index];
                    var (nx, ny) = RotateAround(item.X, item.Y, g.CX, g.CY, cos, sin);
                    d.X = Math.Round(nx, 3);
                    d.Y = Math.Round(ny, 3);
                    break;
                }
            }
        }
    }

    private static (double X, double Y) RotateAround(double x, double y, double cx, double cy, double cos, double sin)
    {
        var dx = x - cx;
        var dy = y - cy;
        return (cx + dx * cos - dy * sin, cy + dx * sin + dy * cos);
    }

    /// <summary>属性面板里的整组 90° 按钮：绕合并外框中心转，一步可撤销。</summary>
    private void RotateSelectionBy(double deltaDeg)
    {
        if (_selected.Count < 2 || SelectionBoundsMeters() is not { } b) return;
        BeginGroupRotate(new Point((b.X0 + b.X1) / 2, (b.Y0 + b.Y1) / 2));
        if (_groupRotating is null) return;
        PushHistory();   // 记的是转之前那份，撤销能整组退回去
        ApplyGroupRotation(deltaDeg);
        _groupRotating = null;
        BuildProps();
        RenderCanvas();
        UpdateStatus($"整组已旋转 {deltaDeg:+0;-0}°");
    }

    /// <summary>框选：外框和框有交叠的家具 / 控制器都算选中。</summary>
    private void SelectInBand(double x0, double y0, double x1, double y1, bool additive)
    {
        if (x1 - x0 < 0.02 && y1 - y0 < 0.02)
        {
            if (!additive) ClearSelection();
            return;
        }
        if (!additive) _selected.Clear();
        if (_showFurnitureLayer)
            for (var i = 0; i < _doc.Furniture.Count; i++)
                if (RectOverlaps(ItemBoundsMeters(("furniture", i)), x0, y0, x1, y1)
                    && !_selected.Contains(("furniture", i)))
                    _selected.Add(("furniture", i));
        if (_showDeviceLayer)
            for (var i = 0; i < _doc.Devices.Count; i++)
                if (RectOverlaps(ItemBoundsMeters(("device", i)), x0, y0, x1, y1)
                    && !_selected.Contains(("device", i)))
                    _selected.Add(("device", i));
        ExpandSelectionToGroups();
    }

    private static bool RectOverlaps((double X0, double Y0, double X1, double Y1)? b,
        double x0, double y0, double x1, double y1)
        => b is { } r && r.X0 <= x1 && r.X1 >= x0 && r.Y0 <= y1 && r.Y1 >= y0;

    /// <summary>删掉所有选中项：同一类按下标从大到小删，前面的下标才不会跟着挪。</summary>
    private int DeleteSelectedItems()
    {
        var count = 0;
        foreach (var type in new[] { "furniture", "device", "label", "area", "room", "wall" })
        {
            foreach (var index in _selected.Where(s => s.Type == type).Select(s => s.Index)
                         .Distinct().OrderByDescending(i => i))
            {
                DeleteItem((type, index));
                count++;
            }
        }
        // 门窗挂在墙上，靠 _selOpeningWall / _selOpening 定位，必须赶在清选中之前删
        if (_selected.Any(s => s.Type == "opening") && _selOpeningWall is not null && _selOpening is not null)
        {
            DeleteItem(("opening", 0));
            count++;
        }
        return count;
    }

    // ================= 对象列表（画布上选不中时的兜底） =================

    private bool _objectListCollapsed = true;
    private string _objectListSignature = "";

    private void OnToggleObjectList(object? s, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _objectListCollapsed = !_objectListCollapsed;
        ObjectListScroller.IsVisible = !_objectListCollapsed;
        ObjectListChevron.Data = Geo(_objectListCollapsed ? "FpChevronRight" : "FpChevronDown");
        SyncObjectListWidth();
    }

    /// <summary>折叠时和下面的缩放条同宽，展开后按内容自适应（最长一行有多宽就多宽，封顶 236）。</summary>
    private void SyncObjectListWidth()
    {
        if (ObjectListPanel is null) return;
        if (!_objectListCollapsed)
        {
            FitObjectListWidth();   // 按列表内容量宽度
            return;
        }
        // 缩放条还没量出来（首次上屏前）就先保持设计宽度，Loaded 里会再对齐一次
        var width = ZoomBar?.Bounds.Width ?? 0;
        ObjectListPanel.Width = width > 0 ? width : 159;
    }

    /// <summary>量一遍列表内容的自然宽度；折叠宽度是下限，避免展开时反而变窄。</summary>
    private void FitObjectListWidth()
    {
        if (ObjectListPanel is null || ObjectListStack is null || _objectListCollapsed) return;
        // 放到布局之后量，避免在 SizeChanged / Arrange 里再次触发测量
        Dispatcher.UIThread.Post(() =>
        {
            if (ObjectListPanel is null || ObjectListStack is null || _objectListCollapsed) return;
            ObjectListStack.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            // 20 = 左右内边距 9×2 + 边框 1×2；内容超过可视高度时给滚动条留 10
            var extra = ObjectListStack.DesiredSize.Height > ObjectListScroller.MaxHeight ? 10 : 0;
            var width = ObjectListStack.DesiredSize.Width + 20 + extra;
            ObjectListPanel.Width = Math.Clamp(width, 159, 236);
        }, DispatcherPriority.Background);
    }

    /// <summary>内容签名：家具 / 设备的数量、名字、选中项一变才重建列表，拖动过程中的重复帧直接跳过。</summary>
    private string ObjectListSignature()
    {
        var parts = new List<string>(_doc.Furniture.Count + _doc.Devices.Count + 3)
        {
            _doc.Name,
            _selected.Count.ToString(),
            string.Join(",", _selected.Select(s => $"{s.Type}{s.Index}"))
        };
        foreach (var f in _doc.Furniture) parts.Add($"{f.Kind}/{f.GroupId}");
        foreach (var d in _doc.Devices) parts.Add($"{d.Name}/{d.Icon}");
        return string.Join("|", parts);
    }

    private void RefreshObjectList(bool force = false)
    {
        if (ObjectListStack is null) return;
        var signature = ObjectListSignature();
        if (!force && signature == _objectListSignature) return;
        _objectListSignature = signature;

        // 重建后把滚动位置放回去：点了下面某一行，列表不会跳回顶部把选中项藏起来
        var scroll = ObjectListScroller.Offset;
        ObjectListStack.Children.Clear();
        ObjectListTitle.Text = $"对象列表 {_doc.Furniture.Count + _doc.Devices.Count}";

        if (_doc.Furniture.Count == 0 && _doc.Devices.Count == 0)
        {
            ObjectListStack.Children.Add(new TextBlock
            {
                Text = "还没有家具或控制器，从顶部「家具」「控制器」步骤放到画布上",
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Foreground = BrushOf("Text2Brush", "#99A1B3"),
                Margin = new Thickness(6, 4, 6, 4)
            });
            FitObjectListWidth();
            return;
        }

        if (_doc.Furniture.Count > 0)
        {
            ObjectListStack.Children.Add(ObjectGroupHeader($"家具 {_doc.Furniture.Count}"));
            for (var i = 0; i < _doc.Furniture.Count; i++)
            {
                var index = i;
                var f = _doc.Furniture[i];
                var selected = IsSelected(("furniture", index));
                ObjectListStack.Children.Add(ObjectRow(
                    FurnitureDisplayName(f.Kind) + (_doc.IsGrouped(f) ? " · 组" : ""),
                    RoomNameAt(f.X + f.W / 2, f.Y + f.D / 2),
                    selected,
                    BrushOf("BlueBrush", "#7FB2FF"),
                    modifiers => SelectFromObjectList(("furniture", index), modifiers)));
            }
        }

        if (_doc.Devices.Count > 0)
        {
            ObjectListStack.Children.Add(ObjectGroupHeader($"控制器 {_doc.Devices.Count}"));
            for (var i = 0; i < _doc.Devices.Count; i++)
            {
                var index = i;
                var dv = _doc.Devices[i];
                var selected = IsSelected(("device", index));
                var room = string.IsNullOrEmpty(dv.RoomId)
                    ? RoomNameAt(dv.X, dv.Y)
                    : _doc.Rooms.FirstOrDefault(r => r.Id == dv.RoomId)?.Name ?? "";
                ObjectListStack.Children.Add(ObjectRow(
                    DeviceDisplayName(dv),
                    room,
                    selected,
                    BrushOf("AmberBrush", "#FFC46B"),
                    modifiers => SelectFromObjectList(("device", index), modifiers)));
            }
        }

        FitObjectListWidth();
        Dispatcher.UIThread.Post(() => ObjectListScroller.Offset = scroll, DispatcherPriority.Background);
    }

    private TextBlock ObjectGroupHeader(string text) => new()
    {
        Text = text,
        FontSize = 10,
        Foreground = BrushOf("Text3Brush", "#99A1B3"),
        Margin = new Thickness(6, 5, 0, 1)
    };

    private Border ObjectRow(string name, string room, bool selected, IBrush dot, Action<KeyModifiers> click)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        grid.Children.Add(new Border
        {
            Width = 6,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            Background = dot,
            VerticalAlignment = VA.Center,
            Margin = new Thickness(0, 0, 7, 0)
        });

        var nameText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(name) ? "对象" : name,
            FontSize = 11.5,
            VerticalAlignment = VA.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = BrushOf("TextBrush", "#EEF1F6")
        };
        Grid.SetColumn(nameText, 1);
        grid.Children.Add(nameText);

        var roomText = new TextBlock
        {
            Text = room,
            FontSize = 10,
            VerticalAlignment = VA.Center,
            Margin = new Thickness(6, 0, 0, 0),
            Foreground = BrushOf("Text2Brush", "#99A1B3")
        };
        Grid.SetColumn(roomText, 2);
        grid.Children.Add(roomText);

        var row = new Border { Child = grid };
        row.Classes.Add("ObjRow");
        if (selected) row.Classes.Add("on");
        row.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            click(e.KeyModifiers);
        };
        return row;
    }

    private void SelectFromObjectList((string Type, int Index) sel, KeyModifiers modifiers)
    {
        if (TopLevel.GetTopLevel(this) is not null) Focus();
        if (!SelectionAlive(sel))
        {
            RefreshObjectList();
            return;
        }

        // Ctrl / Shift 点列表行 = 加选 / 减选，和画布上按住修饰键单击一致
        if (HasPrimaryModifier(modifiers) || modifiers.HasFlag(KeyModifiers.Shift))
        {
            ToggleSelected(sel);
            _selOpeningWall = null;
            _selOpening = null;
            _moving = null;
            _drag = DragMode.None;
            BuildProps();
            EnsureLayerVisible(sel.Type == "device" ? "device" : "furniture");
            if (IsSelected(sel)) EnsureSelectionVisible();
            RefreshObjectList();
            RenderCanvas();
            return;
        }

        if (sel.Type == "furniture" && sel.Index >= 0 && sel.Index < _doc.Furniture.Count
            && _doc.IsGrouped(_doc.Furniture[sel.Index]))
            SelectFurnitureGroup(sel.Index);
        else
            _selection = sel;
        _selOpeningWall = null;
        _selOpening = null;
        _moving = null;
        _drag = DragMode.None;
        SelectTool("select");
        EnsureLayerVisible(sel.Type == "device" ? "device" : "furniture");   // 从列表点一行也把对应层打开
        BuildProps();
        EnsureSelectionVisible();
        RenderCanvas();
        UpdateStatus(sel.Type == "device"
            ? "已从对象列表选中控制器"
            : _selected.Count > 1 ? $"已从对象列表选中一组家具（{_selected.Count} 件）" : "已从对象列表选中家具");
    }

    /// <summary>选中的东西在画布外面时把它挪回中间：从列表点一行就能马上看到，不用自己找。</summary>
    private void EnsureSelectionVisible()
    {
        if (_selected.Count == 0) return;
        var b = CanvasHost.Bounds;
        if (b.Width < 10 || b.Height < 10) return;
        (float X, float Y, float W, float H) rect;
        if (_selected.Count == 1)
        {
            rect = SelectionRect(_selected[0]);
        }
        else if (SelectionBoundsMeters() is { } gb)
        {
            rect = Rect((float)gb.X0, (float)gb.Y0, (float)(gb.X1 - gb.X0), (float)(gb.Y1 - gb.Y0));
        }
        else
        {
            return;
        }
        var (rx, ry, rw, rh) = rect;
        if (rw <= 0 || rh <= 0) return;

        var s = Math.Max(0.0001, _renderScale);
        var left = rx / s;
        var top = ry / s;
        var right = left + rw / s;
        var bottom = top + rh / s;
        const double margin = 36;
        if (left >= margin && top >= margin && right <= b.Width - margin && bottom <= b.Height - margin)
        {
            return;
        }

        var meters = PixelToMeters(new Point((left + right) / 2, (top + bottom) / 2));
        ResetPanVisual();
        _pan = new Point(b.Width / 2 - meters.X * _scale, b.Height / 2 - meters.Y * _scale);
        _userAdjustedView = true;   // 已经按选中项挪过机位，别再被当默认视图重置
    }

    /// <summary>房间名现在是自由文字，不再按坐标归属；对象列表不再挂房间副标题。</summary>
    private string RoomNameAt(double x, double y) => "";

    private static string FurnitureDisplayName(string kind)
    {
        // 优先用家具库清单里的中文名，新种类不会再退回英文枚举名；
        // 清单没收的通用体块才走下面的旧映射兜底。
        var hit = Array.Find(FurnitureItems, i => string.Equals(i.Kind.ToString(), kind, StringComparison.OrdinalIgnoreCase));
        if (hit.Label is { Length: > 0 } label) return label;
        return kind switch
        {
        "Bed" => "床", "Nightstand" => "床头柜", "Dresser" => "斗柜", "Wardrobe" => "衣柜",
        "Sideboard" => "餐边柜", "ShoeCabinet" => "鞋柜",
        "Sofa" => "沙发", "CoffeeTable" => "茶几", "TvCabinet" => "电视柜", "Tv" => "电视",
        "Rug" => "地毯", "DiningTable" => "餐桌", "RoundDiningTable" => "圆餐桌", "Stool" => "餐凳", "Chair" => "椅子",
        "KitchenCounter" => "橱柜", "Fridge" => "冰箱", "Toilet" => "马桶", "Vanity" => "洗手台",
        "Mirror" => "镜面", "Shower" => "淋浴盘", "WashingMachine" => "洗衣机", "Desk" => "书桌",
        "Monitor" => "显示器", "Bookshelf" => "书架", "Plant" => "绿植", "FloorLamp" => "落地灯", "TableLamp" => "台灯",
        "PendantLamp" => "吊灯", "CeilingLamp" => "吸顶灯", "AirConditioner" => "挂式空调", "AirConditionerFloor" => "立式空调",
        "Shelf" => "置物架",
        "WallArt" => "挂画", "Curtain" => "窗帘",
        "KitchenIsland" => "岛台", "BathroomVanity" => "浴室柜",
        "GasWaterHeater" => "燃气热水器", "ElectricWaterHeater" => "电热水器",
        "RangeHood" => "油烟机", "AirPurifier" => "空气净化器",
        "Box" => "矩形", "Cylinder" => "圆柱", "Sphere" => "圆球", "Disc" => "圆盘",
        _ => kind
        };
    }

    // ================= 属性面板 =================

    private void MarkPropsDirty()
    {
        if (!_propsDirty && _propsBaseline is not null)
        {
            _undoStack.Add(_propsBaseline);
            if (_undoStack.Count > 60) _undoStack.RemoveAt(0);
            _redoStack.Clear();
            UpdateHistoryButtons();
        }
        _propsDirty = true;
        ScheduleAutoSave();
    }

    private NumericUpDown Num(double value, double min, double max, double step, string format)
    {
        // 高度 / 字号 / 胶囊圆角统一交给视图里的 NumericUpDown 样式，
        // 这里不再压成 26 高的小框，避免和 XAML 里那颗宽度框高低不一
        var num = new NumericUpDown
        {
            Value = (decimal)value,
            Minimum = (decimal)min,
            Maximum = (decimal)max,
            Increment = (decimal)step,
            FormatString = format
        };
        return num;
    }

    private StackPanel Field(string label, Control control)
    {
        var sp = new StackPanel { Spacing = 2 };
        sp.Children.Add(new TextBlock
        {
            Text = label,
            // 字段名是这一屏的骨架文字，用次级正文色；三级灰在浅色白卡上太淡，读不出来
            Foreground = BrushOf("Text2Brush","#99A1B3"),
            FontSize = 10.5
        });
        sp.Children.Add(control);
        return sp;
    }

    /// <summary>家具正面 / 反面：只翻门、靠背、屏幕所在的一面，不改变 W / D。</summary>
    private Control BuildOrientationPicker(FloorPlanDocument.FurnitureDto f)
    {
        var current = f.Flipped;
        var wrap = new StackPanel { Spacing = 4 };
        var row = new Avalonia.Controls.Primitives.UniformGrid { Columns = 2 };
        foreach (var (label, flipped, name) in new[]
                 {
                     ("正面", false, "正面"),
                     ("反面", true, "反面")
                 })
        {
            var chip = new Border
            {
                Height = 26,
                CornerRadius = new CornerRadius(13),
                Margin = new Thickness(0, 0, 4, 0),
                Child = new TextBlock
                {
                    Text = label,
                    FontSize = 11,
                    HorizontalAlignment = HA.Center,
                    VerticalAlignment = VA.Center
                }
            };
            chip.Classes.Add("OptionChip");
            if (current == flipped) chip.Classes.Add("on");
            chip.PointerPressed += (_, _) =>
            {
                if (f.Flipped == flipped) return;
                MarkPropsDirty();
                f.Flipped = flipped;
                BuildProps();
                RenderCanvas();
                UpdateStatus($"家具已翻到{name}；宽深没有变化");
            };
            row.Children.Add(chip);
        }
        wrap.Children.Add(Field("朝向（正面 / 反面）", row));
        wrap.Children.Add(new TextBlock
        {
            Text = "只翻门、靠背、屏幕所在的一面，不改变宽高；柜门会按宽度自动增删，不硬拉单扇门。",
            Foreground = BrushOf("Text3Brush", "#778092"),
            FontSize = 10,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap
        });
        return wrap;
    }

    // ================= 设备属性面板 =================

    /// <summary>哪些家具自带凳子：岛台是吧凳，餐桌是餐椅。</summary>
    private static bool IsSeatKind(string? kind) =>
        kind is "KitchenIsland" or "DiningTable" or "RoundDiningTable";

    /// <summary>能在属性面板里绑控制器的灯具：3D 里按那个控制器的开关态亮灭。</summary>
    private static bool IsBindableLamp(string? kind) =>
        kind is "LightStrip" or "PendantLamp" or "FloorLamp" or "TableLamp" or "CeilingLamp";

    private string NextControllerId(DeviceIconKind kind)
    {
        var n = _doc.Devices.Count(d => d.Icon == kind.ToString()) + 1;
        string id;
        do id = $"{kind}{n++}_{DateTime.Now:HHmmssfff}{Guid.NewGuid():N}"[..24];
        while (_doc.Devices.Any(d => string.Equals(d.Id, id, StringComparison.Ordinal)));
        return id;
    }

    private FloorPlanDocument.DeviceDto CreateControllerAt(
        DeviceIconKind kind, double x, double y, string? hostFurnitureId, bool on)
    {
        var roomId = "";
        foreach (var room in _doc.Rooms)
        {
            if (PointInPolygon(new Point(x, y), room.Polygon))
            {
                roomId = room.Id;
                break;
            }
        }
        return new FloorPlanDocument.DeviceDto
        {
            Id = NextControllerId(kind),
            Name = "",
            Icon = kind.ToString(),
            X = Math.Round(x, 3),
            Y = Math.Round(y, 3),
            Z = DeviceZOf(kind),
            RoomId = roomId,
            IsOn = on,
            SourceId = null,
            HostFurnitureId = hostFurnitureId,
            BoundDids = new List<string>(),
            CurtainLayers = kind == DeviceIconKind.Curtain ? NewCurtainLayers(false) : null
        };
    }

    /// <summary>
    /// 在家具旁边落一个控制器（家具的「设备控制」按钮）：优先放右侧，超出户型就换左侧，
    /// 同一件家具有多个控制器时纵向错开；bindPrimary = 直接绑定给这件家具（一件家具只绑一个）。
    /// </summary>
    private (int Index, FloorPlanDocument.DeviceDto Dto) AddControllerBesideFurniture(
        FloorPlanDocument.FurnitureDto f, DeviceIconKind kind, bool bindPrimary = false, bool on = false)
    {
        if (string.IsNullOrWhiteSpace(f.Id)) f.Id = _doc.NewFurnitureId();
        var attachedCount = _doc.Devices.Count(d =>
            string.Equals(d.HostFurnitureId, f.Id, StringComparison.Ordinal));
        var x = f.X + f.W + 0.28;
        if (_doc.Width > 0 && x > _doc.MinX + _doc.Width - 0.1)
            x = Math.Max(_doc.MinX + 0.15, f.X - 0.28);
        var y = f.Y + f.D / 2 + attachedCount * 0.42;
        if (_doc.Depth > 0)
            y = Math.Clamp(y, _doc.MinY + 0.12, _doc.MinY + _doc.Depth - 0.12);
        var dto = CreateControllerAt(kind, x, y, null, on);
        _doc.Devices.Add(dto);
        if (bindPrimary) _doc.BindController(f, dto);
        return (_doc.Devices.Count - 1, dto);
    }

    /// <summary>复制一个控制器（跟着家具的复制品走），位置按相对家具的偏移换算。</summary>
    private (int Index, FloorPlanDocument.DeviceDto Dto) CloneController(
        FloorPlanDocument.DeviceDto src, string hostFurnitureId,
        double srcFx, double srcFy, double dstFx, double dstFy)
    {
        var kind = Enum.TryParse<DeviceIconKind>(src.Icon, true, out var parsed) ? parsed : DeviceIconKind.Switch;
        var clone = new FloorPlanDocument.DeviceDto
        {
            Id = NextControllerId(kind),
            Name = src.Name,
            Icon = src.Icon,
            X = Math.Round(dstFx + (src.X - srcFx), 3),
            Y = Math.Round(dstFy + (src.Y - srcFy), 3),
            Z = src.Z,
            RoomId = src.RoomId,
            IsOn = src.IsOn,
            SourceId = src.SourceId,
            HostFurnitureId = hostFurnitureId,
            BoundDids = new List<string>(src.BoundDids ?? new List<string>()),
            PanelItems = src.PanelItems?.Select(p => p.Clone()).ToList(),
            CurtainLayers = src.CurtainLayers?.Select(c => new FloorPlanDocument.CurtainLayerDto
            {
                Role = c.Role,
                Motors = c.Motors
                    .Select(m => new FloorPlanDocument.CurtainMotorDto { Did = m.Did, Siid = m.Siid })
                    .ToList()
            }).ToList()
        };
        _doc.Devices.Add(clone);
        return (_doc.Devices.Count - 1, clone);
    }

    /// <summary>控制器显示名统一带「控制器」后缀，选控制器时一眼就能认出来，不会和设备名混在一起。</summary>
    private static string WithControllerSuffix(string? name)
    {
        var n = name?.Trim() ?? "";
        if (n.Length == 0) return "控制器";
        return n.EndsWith("控制器", StringComparison.Ordinal) ? n : n + "控制器";
    }

    /// <summary>控制器在列表 / 选项里的显示名：有名字用名字，没名字用类型名，带控制器后缀并标注它挂靠的家具。</summary>
    private string ControllerOptionLabel(FloorPlanDocument.DeviceDto d, FloorPlanDocument.FurnitureDto? forFurniture = null)
    {
        var name = WithControllerSuffix(string.IsNullOrWhiteSpace(d.Name) ? DeviceKindLabel(d.Icon) : d.Name);
        var host = _doc.HostOf(d);
        if (host is not null && !ReferenceEquals(host, forFurniture))
            name += $"（{FurnitureDisplayName(host.Kind)}）";
        return name;
    }

    private string ControllerDisplayName(FloorPlanDocument.DeviceDto d) =>
        WithControllerSuffix(string.IsNullOrWhiteSpace(d.Name) ? DeviceKindLabel(d.Icon) : d.Name);

    /// <summary>按家具类型推断默认控制器种类：灯 → 灯光，空调 → 空调，家电 → 电器，其余 → 开关。</summary>
    private static DeviceIconKind InferControllerKindForFurniture(FloorPlanDocument.FurnitureDto f) => f.Kind switch
    {
        "FloorLamp" or "TableLamp" or "PendantLamp" or "CeilingLamp" or "LightStrip" or "Pegboard" or "PcCase" => DeviceIconKind.Light,
        "AirConditioner" or "AirConditionerFloor" or "CeilingAc" => DeviceIconKind.Ac,
        "Curtain" => DeviceIconKind.Curtain,
        "Tv" or "Monitor" or "Projector" or "Screen" => DeviceIconKind.Tv,
        "AirPurifier" => DeviceIconKind.AirPurifier,
        "RobotVacuum" => DeviceIconKind.Vacuum,
        "WashingMachine" or "WasherDryerStack" or "Dishwasher" or "CountertopDishwasher" => DeviceIconKind.Washer,
        "GasWaterHeater" or "ElectricWaterHeater" => DeviceIconKind.WaterHeater,
        "Fridge" or "RangeHood" => DeviceIconKind.Appliance,
        _ => DeviceIconKind.Switch
    };

    /// <summary>灯具 / 主机 / 洞洞板灯带绑定控制器：一件家具只绑一个控制器，控制器开着 3D 里这一件才亮。</summary>
    private Control BuildDeviceBindPicker(FloorPlanDocument.FurnitureDto f, string label = "绑定控制器")
    {
        var current = _doc.ControllerOf(f);
        var items = new List<string> { "不绑定" };
        foreach (var d in _doc.Devices)
            items.Add(ControllerOptionLabel(d, f));
        items.Add("＋ 新建灯光控制器并绑定");
        var newItemIndex = items.Count - 1;

        var selected = 0;
        if (current is not null)
        {
            var index = _doc.Devices.IndexOf(current);
            if (index >= 0) selected = index + 1;
        }

        var box = new ComboBox
        {
            ItemsSource = items,
            SelectedIndex = selected,
            HorizontalAlignment = HA.Stretch,
            // 控制器名字可能很长：下拉项与已选项都允许折行，别截成省略号
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<string>((text, _) => new TextBlock
            {
                Text = text,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap
            })
        };
        box.SelectionChanged += (_, _) =>
        {
            var pick = box.SelectedIndex;
            if (pick < 0) return;

            if (pick == newItemIndex)
            {
                PushHistory();
                var (_, ctrl) = AddControllerBesideFurniture(f, DeviceIconKind.Light, bindPrimary: true, on: true);
                MarkPropsDirty();
                BuildProps();
                RefreshObjectList();
                RenderCanvas();
                UpdateStatus($"已新建「灯光」控制器并绑定到这件{FurnitureDisplayName(f.Kind)}");
                return;
            }

            var picked = pick > 0 && pick <= _doc.Devices.Count ? _doc.Devices[pick - 1] : null;
            var cur = _doc.ControllerOf(f);
            if (ReferenceEquals(picked, cur)) return;
            if (picked is null && cur is null) return;

            PushHistory();
            if (picked is null) _doc.UnbindFurniture(f);
            else _doc.BindController(f, picked);
            MarkPropsDirty();
            BuildProps();
            RefreshObjectList();
            RenderCanvas();
            UpdateStatus(picked is null
                ? "已解除控制器绑定"
                : $"已绑定「{ControllerDisplayName(picked)}」");
        };
        return Field(label, box);
    }

    /// <summary>控制器挂靠的家具：一行可点的归属条，点一下回到那件家具的属性。</summary>
    private Control? BuildControllerHostRow(FloorPlanDocument.DeviceDto dv)
    {
        var host = _doc.HostOf(dv);
        if (host is null) return null;
        var index = _doc.Furniture.IndexOf(host);
        if (index < 0) return null;
        var row = new Border
        {
            MinHeight = 28,
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(9, 4, 9, 4),
            Background = BrushOf("FieldBgBrush", "#0A7C5CFC"),
            BorderBrush = BrushOf("FpSelLineBrush", "#2E7C5CFC"),
            BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = new TextBlock
            {
                Text = $"挂靠在「{FurnitureDisplayName(host.Kind)}」旁 · 点此选中家具",
                FontSize = 10.5,
                VerticalAlignment = VA.Center,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                Foreground = BrushOf("Accent2Brush", "#B9B0FF")
            }
        };
        row.PointerPressed += (_, ev) =>
        {
            ev.Handled = true;
            if (_doc.IsGrouped(host))
            {
                SelectFurnitureGroup(index);
                BuildProps();
                RenderCanvas();
                UpdateStatus($"已选中{FurnitureDisplayName(host.Kind)}组（{_selected.Count} 件）");
                return;
            }
            _selection = ("furniture", index);
            BuildProps();
            RenderCanvas();
            UpdateStatus($"已选中控制器挂靠的家具「{FurnitureDisplayName(host.Kind)}」");
        };
        return row;
    }

    /// <summary>
    /// 家具的控制器与设备卡片：列出挂靠的控制器和它们绑定的设备，
    /// 可以选按钮类型添加控制器（放在家具旁边），也可以直接把设备通过控制器绑到这件家具上。
    /// </summary>
    private Control BuildFurnitureControlCard(FloorPlanDocument.FurnitureDto f)
    {
        var controller = _doc.ControllerOf(f);
        var deviceDids = _doc.DeviceDidsOf(f);
        var stack = new StackPanel { Spacing = 8 };

        var titleRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        titleRow.Children.Add(new TextBlock
        {
            Text = "控制器与设备",
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = BrushOf("TextBrush", "#EEF1F6"),
            VerticalAlignment = VA.Center
        });
        var chip = new Border
        {
            Height = 18,
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(7, 0, 7, 0),
            VerticalAlignment = VA.Center,
            Background = controller is not null
                ? new SolidColorBrush(Color.Parse("#247C5CFC"))
                : BrushOf("FieldBgBrush", "#0C7C5CFC"),
            BorderBrush = controller is not null
                ? new SolidColorBrush(Color.Parse("#3D8C7CFC"))
                : BrushOf("LineBrush", "#147C5CFC"),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = controller is not null ? $"已绑 {deviceDids.Count} 台设备" : "未绑定",
                FontSize = 9.5,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VA.Center,
                Foreground = BrushOf(controller is not null ? "Accent2Brush" : "Text2Brush",
                    controller is not null ? "#B9B0FF" : "#99A1B3")
            }
        };
        Grid.SetColumn(chip, 1);
        titleRow.Children.Add(chip);
        stack.Children.Add(titleRow);

        stack.Children.Add(new TextBlock
        {
            Text = "一件家具只能绑一个控制器，控制器可绑多台设备。",
            FontSize = 9.5,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            LineHeight = 14,
            Foreground = BrushOf("Text2Brush", "#99A1B3")
        });

        if (controller is null)
        {
            stack.Children.Add(new TextBlock
            {
                Text = "还没有绑定控制器：选类型添加一个，或直接绑定设备（会自动建控制器）。",
                FontSize = 10,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                Foreground = BrushOf("Text2Brush", "#99A1B3"),
                Margin = new Thickness(0, 1, 0, 1)
            });
        }
        else
        {
            var dv = controller;
            var index = _doc.Devices.IndexOf(dv);
            var boundCount = dv.BoundDids?.Count ?? 0;
            var boundNames = (dv.BoundDids ?? new List<string>())
                .Select(RealDeviceName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Take(2)
                .ToList();
            var meta = boundCount == 0
                ? "未绑定设备"
                : boundNames.Count > 0
                    ? $"已绑 {boundCount} 台 · {string.Join("、", boundNames)}{(boundCount > boundNames.Count ? "…" : "")}"
                    : $"已绑 {boundCount} 台设备";
            var glyphBox = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(7),
                Background = new SolidColorBrush(Color.Parse("#1A7C5CFC")),
                VerticalAlignment = VA.Center,
                Child = new TextBlock
                {
                    Text = DeviceGlyph(dv.Icon),
                    FontSize = 10,
                    FontWeight = FontWeight.SemiBold,
                    HorizontalAlignment = HA.Center,
                    VerticalAlignment = VA.Center,
                    Foreground = BrushOf("Accent2Brush", "#B9B0FF")
                }
            };
            var textWrap = new StackPanel
            {
                Spacing = 1,
                VerticalAlignment = VA.Center,
                Margin = new Thickness(7, 0, 0, 0)
            };
            textWrap.Children.Add(new TextBlock
            {
                Text = ControllerDisplayName(dv),
                FontSize = 11,
                Foreground = BrushOf("TextBrush", "#EEF1F6"),
                TextWrapping = Avalonia.Media.TextWrapping.Wrap
            });
            textWrap.Children.Add(new TextBlock
            {
                Text = meta,
                FontSize = 9,
                Foreground = BrushOf("Text2Brush", "#99A1B3"),
                TextWrapping = Avalonia.Media.TextWrapping.Wrap
            });
            var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
            rowGrid.Children.Add(glyphBox);
            Grid.SetColumn(textWrap, 1);
            rowGrid.Children.Add(textWrap);
            var row = new Border
            {
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(7, 5, 7, 5),
                Background = BrushOf("FieldBgBrush", "#0A7C5CFC"),
                BorderBrush = BrushOf("LineBrush", "#147C5CFC"),
                BorderThickness = new Thickness(1),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = rowGrid
            };
            if (index >= 0)
            {
                row.PointerPressed += (_, ev) =>
                {
                    ev.Handled = true;
                    _selection = ("device", index);
                    BuildProps();
                    RenderCanvas();
                    UpdateStatus($"已选中「{ControllerDisplayName(dv)}」 · 拖上方圆点到家具可绑定，或在这里解除绑定");
                };
            }
            ToolTip.SetTip(row, "点一下选中这个控制器，可绑定设备或解除绑定");
            stack.Children.Add(row);

            var unbindBtn = SoftButton("解除绑定", true);
            unbindBtn.PointerPressed += (_, ev) =>
            {
                ev.Handled = true;
                PushHistory();
                _doc.UnbindFurniture(f);
                MarkPropsDirty();
                BuildProps();
                RefreshObjectList();
                RenderCanvas();
                UpdateStatus($"已解除「{FurnitureDisplayName(f.Kind)}」的控制器绑定");
            };
            stack.Children.Add(unbindBtn);
        }

        // ---- 添加控制器（按钮）：先把类型选好，再落到家具旁边并绑定 ----
        if (controller is null)
        {
            var typeItems = DeviceItems.Where(i => !i.DoubleCurtain).ToArray();
            var defaultType = Array.FindIndex(typeItems, i => i.Kind == InferControllerKindForFurniture(f));
            if (defaultType < 0) defaultType = Math.Max(0, Array.FindIndex(typeItems, i => i.Kind == DeviceIconKind.Switch));
            var typeBox = new ComboBox
            {
                ItemsSource = typeItems.Select(i => i.Label).ToArray(),
                SelectedIndex = defaultType,
                HorizontalAlignment = HA.Stretch
            };
            stack.Children.Add(Field("设备控制按钮类型", typeBox));

            var addBtn = new Border
            {
                Height = 28,
                CornerRadius = new CornerRadius(9),
                Background = new SolidColorBrush(Color.Parse("#247C5CFC")),
                BorderBrush = new SolidColorBrush(Color.Parse("#3D8C7CFC")),
                BorderThickness = new Thickness(1),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = new TextBlock
                {
                    Text = "＋ 在家具旁添加控制器",
                    FontSize = 11,
                    FontWeight = FontWeight.SemiBold,
                    HorizontalAlignment = HA.Center,
                    VerticalAlignment = VA.Center,
                    Foreground = BrushOf("Accent2Brush", "#B9B0FF")
                }
            };
            addBtn.PointerPressed += (_, ev) =>
            {
                ev.Handled = true;
                var pick = Math.Clamp(typeBox.SelectedIndex, 0, typeItems.Length - 1);
                var kind = typeItems[pick].Kind;
                PushHistory();
                var (_, dto) = AddControllerBesideFurniture(f, kind, bindPrimary: true, on: kind == DeviceIconKind.Light);
                MarkPropsDirty();
                BuildProps();
                RefreshObjectList();
                RenderCanvas();
                UpdateStatus($"已在家具旁添加「{DeviceKindLabel(dto.Icon)}」控制器并绑定 · 点它可绑定设备");
            };
            stack.Children.Add(addBtn);
        }

        var bindBtn = SoftButton(deviceDids.Count == 0 ? "＋ 给这件家具绑定设备" : "管理这件家具的设备", true);
        bindBtn.PointerPressed += (_, ev) =>
        {
            ev.Handled = true;
            OpenFurnitureDevicePicker();
        };
        stack.Children.Add(bindBtn);

        return new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = BrushOf("FieldBgBrush", "#087C5CFC"),
            BorderBrush = BrushOf("FpSelLineBrush", "#2E7C5CFC"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 8, 9, 9),
            Margin = new Thickness(0, 5, 0, 0),
            Child = stack
        };
    }

    /// <summary>
    /// 给选中的家具直接绑定真实设备：没有控制器就按家具类型建一个，
    /// 设备一律挂在控制器上（家具 → 控制器 → 设备）。
    /// </summary>
    private async void OpenFurnitureDevicePicker()
    {
        if (_selection is not { Type: "furniture" } sel ||
            sel.Index < 0 || sel.Index >= _doc.Furniture.Count) return;
        if (HostWindow is not { } host) return;

        try
        {
            var f = _doc.Furniture[sel.Index];
            var current = _doc.DeviceDidsOf(f);
            // 不按控制器类型筛选：账号里的设备全部可选，房间也按设备实际所在房间完整列出
            var candidates = BindableDevices();

            var picker = new TargetPickerWindow();
            picker.ConfigureMultipleDevices(
                candidates,
                current,
                $"勾选要绑到「{FurnitureDisplayName(f.Kind)}」的设备",
                "设备会通过控制器开关；不选直接确定 = 解绑这件家具的设备");
            picker.FitTo(host);

            await picker.ShowDialog(host);
            if (!picker.Confirmed) return;

            var next = picker.SelectedDids
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (next.SequenceEqual(current, StringComparer.Ordinal)) return;

            PushHistory();
            var primary = _doc.ControllerOf(f);
            if (next.Count == 0)
            {
                if (primary is not null) primary.BoundDids = new List<string>();
                MarkPropsDirty();
                BuildProps();
                RenderCanvas();
                UpdateStatus($"已解绑「{FurnitureDisplayName(f.Kind)}」名下的设备");
                return;
            }

            if (primary is null)
            {
                (_, primary) = AddControllerBesideFurniture(
                    f, InferControllerKindForFurniture(f), bindPrimary: true, on: IsBindableLamp(f.Kind));
            }
            primary.BoundDids = next;
            if (string.IsNullOrWhiteSpace(primary.Name))
            {
                var boundName = FirstRealDeviceName(next);
                if (!string.IsNullOrWhiteSpace(boundName)) primary.Name = boundName;
            }

            MarkPropsDirty();
            BuildProps();
            RefreshObjectList();
            RenderCanvas();
            UpdateStatus($"「{FurnitureDisplayName(f.Kind)}」已通过控制器绑定 {next.Count} 台设备");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[FloorPlanEditor] 打开家具设备选择窗失败：{ex.Message}");
            UpdateStatus("打开设备选择窗失败，请稍后再试");
        }
    }

    /// <summary>洞洞板的边框灯带：不放就只是一块板，放了就沿板边亮一圈。</summary>
    private Control BuildEdgeLightPicker(FloorPlanDocument.FurnitureDto f)
    {
        var wrap = new StackPanel { Spacing = 4 };
        var row = new Avalonia.Controls.Primitives.UniformGrid { Columns = 2 };
        foreach (var (label, on) in new[] { ("不放", false), ("一圈灯带", true) })
        {
            var chip = new Border
            {
                Height = 26,
                CornerRadius = new CornerRadius(13),
                Margin = new Thickness(0, 0, 4, 0),
                Child = new TextBlock
                {
                    Text = label,
                    FontSize = 11,
                    HorizontalAlignment = HA.Center,
                    VerticalAlignment = VA.Center
                }
            };
            chip.Classes.Add("OptionChip");
            if (f.EdgeLight == on) chip.Classes.Add("on");
            chip.PointerPressed += (_, _) =>
            {
                if (f.EdgeLight == on) return;
                MarkPropsDirty();
                f.EdgeLight = on;
                BuildProps();
                RenderCanvas();
                UpdateStatus(on ? "已加一圈边框灯带，下面可以再绑定一台设备" : "已去掉边框灯带");
            };
            row.Children.Add(chip);
        }
        wrap.Children.Add(Field("边框灯带", row));
        return wrap;
    }

    /// <summary>洞洞板板面颜色：白色 / 黑色，点一下立刻在 2D 和 3D 里换色。</summary>
    private Control BuildFurnitureTonePicker(FloorPlanDocument.FurnitureDto f)
    {
        var wrap = new StackPanel { Spacing = 4 };
        var row = new Avalonia.Controls.Primitives.UniformGrid { Columns = 4 };
        var current = FloorPlanDocument.NormalizeTone(f.Tone);
        foreach (var (label, tone, swatch) in new[]
                 {
                     ("棕", "Brown", "#8B5E3C"),
                     ("黑", "Black", "#1E1E1E"),
                     ("白", "White", "#E8EDF3"),
                     ("灰", "Gray", "#9AA0A8")
                 })
        {
            var inner = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 4,
                HorizontalAlignment = HA.Center,
                VerticalAlignment = VA.Center
            };
            inner.Children.Add(new Border
            {
                Width = 10,
                Height = 10,
                CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(Color.Parse(swatch)),
                BorderBrush = new SolidColorBrush(Color.Parse("#33000000")),
                BorderThickness = new Thickness(1)
            });
            inner.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 11,
                VerticalAlignment = VA.Center
            });
            var chip = new Border
            {
                Height = 26,
                CornerRadius = new CornerRadius(13),
                Margin = new Thickness(0, 0, 4, 0),
                Child = inner
            };
            chip.Classes.Add("OptionChip");
            if (current == tone) chip.Classes.Add("on");
            chip.PointerPressed += (_, _) =>
            {
                if (FloorPlanDocument.NormalizeTone(f.Tone) == tone) return;
                MarkPropsDirty();
                f.Tone = tone;
                BuildProps();
                RenderCanvas();
                UpdateStatus($"家具颜色已改为{label}（3D 生效）");
            };
            row.Children.Add(chip);
        }
        wrap.Children.Add(Field("颜色", row));
        return wrap;
    }

    private Control BuildBoardColorPicker(FloorPlanDocument.FurnitureDto f)
    {
        var wrap = new StackPanel { Spacing = 4 };
        var row = new Avalonia.Controls.Primitives.UniformGrid { Columns = 2 };
        foreach (var (label, dark) in new[] { ("白色", false), ("黑色", true) })
        {
            var chip = new Border
            {
                Height = 26,
                CornerRadius = new CornerRadius(13),
                Margin = new Thickness(0, 0, 4, 0),
                Child = new TextBlock
                {
                    Text = label,
                    FontSize = 11,
                    HorizontalAlignment = HA.Center,
                    VerticalAlignment = VA.Center
                }
            };
            chip.Classes.Add("OptionChip");
            if (f.DarkBoard == dark) chip.Classes.Add("on");
            chip.PointerPressed += (_, _) =>
            {
                if (f.DarkBoard == dark) return;
                MarkPropsDirty();
                f.DarkBoard = dark;
                BuildProps();
                RenderCanvas();
                UpdateStatus(dark ? "洞洞板已改为黑色（3D 生效）" : "洞洞板已改为白色（3D 生效）");
            };
            row.Children.Add(chip);
        }
        wrap.Children.Add(Field("板面颜色", row));
        return wrap;
    }

    /// <summary>电视常见英寸：按 16:9 屏幕可视区域换算宽高（毫米，取整到 5 mm）。</summary>
    private static readonly (int Inch, int Wmm, int Hmm)[] TvSizePresets =
    {
        (50, 1105, 625), (55, 1220, 685), (65, 1440, 810),
        (75, 1660, 935), (85, 1880, 1060), (100, 2215, 1245)
    };

    /// <summary>
    /// 电视尺寸：点常见英寸直接套屏幕宽高，和当前宽高一致的英寸高亮；改过数值就自动变成自定义。
    /// 电视的宽 / 深在数据里是占地两条边，贴侧墙摆时宽会记在 D 上：只改长边（屏幕宽）和高，短边（厚度）不动。
    /// </summary>
    private Control BuildTvSizePicker(FloorPlanDocument.FurnitureDto f)
    {
        var widthOnW = f.W >= f.D;
        var screenWidthMm = Math.Max(f.W, f.D) * 1000;
        var wrap = new StackPanel { Spacing = 4 };
        var row = new Avalonia.Controls.Primitives.UniformGrid { Columns = 3 };
        foreach (var (inch, wmm, hmm) in TvSizePresets)
        {
            var on = Math.Abs(screenWidthMm - wmm) <= 12 && Math.Abs(f.H * 1000 - hmm) <= 12;
            var chip = new Border
            {
                Height = 26,
                CornerRadius = new CornerRadius(13),
                Margin = new Thickness(0, 0, 4, 4),
                Child = new TextBlock
                {
                    Text = $"{inch}寸",
                    FontSize = 11,
                    HorizontalAlignment = HA.Center,
                    VerticalAlignment = VA.Center
                }
            };
            chip.Classes.Add("OptionChip");
            if (on) chip.Classes.Add("on");
            chip.PointerPressed += (_, _) =>
            {
                if (on) return;
                PushHistory();
                if (widthOnW) f.W = wmm / 1000.0;
                else f.D = wmm / 1000.0;
                f.H = hmm / 1000.0;
                BuildProps();
                RenderCanvas();
                UpdateStatus($"电视已设为 {inch} 寸（宽 {wmm} × 高 {hmm} mm）");
            };
            row.Children.Add(chip);
        }
        wrap.Children.Add(Field("尺寸", row));
        return wrap;
    }

    /// <summary>吸顶灯造型：圆形 / 方形，点一下立刻在 2D 和 3D 里换造型。</summary>
    private Control BuildLampShapePicker(FloorPlanDocument.FurnitureDto f)
    {
        var wrap = new StackPanel { Spacing = 4 };
        var row = new Avalonia.Controls.Primitives.UniformGrid { Columns = 2 };
        foreach (var (label, square) in new[] { ("圆形", false), ("方形", true) })
        {
            var chip = new Border
            {
                Height = 26,
                CornerRadius = new CornerRadius(13),
                Margin = new Thickness(0, 0, 4, 0),
                Child = new TextBlock
                {
                    Text = label,
                    FontSize = 11,
                    HorizontalAlignment = HA.Center,
                    VerticalAlignment = VA.Center
                }
            };
            chip.Classes.Add("OptionChip");
            if (f.SquareLamp == square) chip.Classes.Add("on");
            chip.PointerPressed += (_, _) =>
            {
                if (f.SquareLamp == square) return;
                MarkPropsDirty();
                f.SquareLamp = square;
                BuildProps();
                RenderCanvas();
                UpdateStatus(square ? "吸顶灯已改为方形（3D 生效）" : "吸顶灯已改为圆形（3D 生效）");
            };
            row.Children.Add(chip);
        }
        wrap.Children.Add(Field("造型", row));
        return wrap;
    }

    /// <summary>岛台 / 餐桌的凳子开关：只影响 3D 里要不要多出那几把凳子。</summary>
    private Control BuildSeatPicker(FloorPlanDocument.FurnitureDto f)
    {
        var isIsland = f.Kind == "KitchenIsland";
        var current = f.WithSeats;
        var wrap = new StackPanel { Spacing = 4 };
        var row = new Avalonia.Controls.Primitives.UniformGrid { Columns = 2 };
        foreach (var (label, withSeats) in new[] { ("不放", false), (isIsland ? "放吧凳" : "放餐椅", true) })
        {
            var chip = new Border
            {
                Height = 26,
                CornerRadius = new CornerRadius(13),
                Margin = new Thickness(0, 0, 4, 0),
                Child = new TextBlock
                {
                    Text = label,
                    FontSize = 11,
                    HorizontalAlignment = HA.Center,
                    VerticalAlignment = VA.Center
                }
            };
            chip.Classes.Add("OptionChip");
            if (current == withSeats) chip.Classes.Add("on");
            chip.PointerPressed += (_, _) =>
            {
                if (f.WithSeats == withSeats) return;
                MarkPropsDirty();
                f.WithSeats = withSeats;
                BuildProps();
                RenderCanvas();
                UpdateStatus(withSeats ? "已打开凳子：3D 里会一起出" : "已去掉凳子：3D 里只留台面");
            };
            row.Children.Add(chip);
        }
        wrap.Children.Add(Field(isIsland ? "凳子" : "餐椅", row));
        return wrap;
    }

    private static string DeviceKindLabel(string icon)
    {
        foreach (var (label, kind, _) in DeviceItems)
            if (string.Equals(kind.ToString(), icon, StringComparison.OrdinalIgnoreCase)) return label;
        return "控制器";
    }

    private string RoomNameOf(string roomId) =>
        _doc.Rooms.FirstOrDefault(r => string.Equals(r.Id, roomId, StringComparison.Ordinal))?.Name ?? "";

    /// <summary>设备属性头部：图标块 + 标题 + 「类型 · 房间」，比一行光秃秃的标题更好认。</summary>
    private Control BuildDeviceHeader(string glyph, string kindLabel, string roomName)
    {
        var tile = new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(Color.Parse("#247C5CFC")),
            BorderBrush = new SolidColorBrush(Color.Parse("#3D8C7CFC")),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VA.Top,
            Child = new TextBlock
            {
                Text = glyph,
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                Foreground = BrushOf("Accent2Brush", "#C9BEFF"),
                HorizontalAlignment = HA.Center,
                VerticalAlignment = VA.Center
            }
        };

        var title = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VA.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        title.Children.Add(new TextBlock
        {
            Text = "控制器",
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = BrushOf("TextBrush", "#EEF1F6")
        });
        title.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(roomName) ? kindLabel : $"{kindLabel} · {roomName}",
            FontSize = 9.5,
            Foreground = BrushOf("Text2Brush", "#99A1B3"),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap
        });

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        grid.Children.Add(tile);
        Grid.SetColumn(title, 1);
        grid.Children.Add(title);
        return grid;
    }

    /// <summary>
    /// 窗帘专属绑定卡：帘层切换（单层 / 双层）→ 布帘、纱帘两个槽位 → 自动配对 / 交换。
    /// 一个点位代表一扇窗的一套窗帘，两个槽位各自绑定电机，不再走「多台设备同开同关」的通用绑定。
    /// </summary>
    private Control BuildCurtainBindingCard(FloorPlanDocument.DeviceDto dv, int index)
    {
        var layers = EnsureCurtainLayers(dv);
        var blackout = layers.FirstOrDefault(l => l.Role == nameof(CurtainLayerRole.Blackout));
        var sheer = layers.FirstOrDefault(l => l.Role == nameof(CurtainLayerRole.Sheer));
        var isDouble = layers.Count > 1;
        // 单层也要能说明这层是布还是纱：只有一层时就以它自己的角色为准
        var singleRole = blackout is not null ? CurtainLayerRole.Blackout : CurtainLayerRole.Sheer;

        var stack = new StackPanel { Spacing = 6 };

        // ---- 标题行 ----
        var titleRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        titleRow.Children.Add(new Border
        {
            Width = 3, Height = 12, CornerRadius = new CornerRadius(2),
            Background = BrushOf("Accent2Brush", "#7E76E0"),
            VerticalAlignment = VA.Center,
            Margin = new Thickness(0, 0, 6, 0)
        });
        var title = new TextBlock
        {
            Text = "窗帘",
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = BrushOf("TextBrush", "#EEF1F6"),
            VerticalAlignment = VA.Center
        };
        Grid.SetColumn(title, 1);
        titleRow.Children.Add(title);
        var chip = new Border
        {
            Height = 16,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6, 0, 6, 0),
            VerticalAlignment = VA.Center,
            Background = isDouble ? new SolidColorBrush(Color.Parse("#247C5CFC")) : BrushOf("FieldBgBrush", "#0C7C5CFC"),
            BorderBrush = isDouble ? new SolidColorBrush(Color.Parse("#3D8C7CFC")) : BrushOf("LineBrush", "#147C5CFC"),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = isDouble ? "双层" : "单层",
                FontSize = 9,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VA.Center,
                Foreground = BrushOf(isDouble ? "Accent2Brush" : "Text2Brush", isDouble ? "#B9B0FF" : "#99A1B3")
            }
        };
        Grid.SetColumn(chip, 2);
        titleRow.Children.Add(chip);
        stack.Children.Add(titleRow);
        stack.Children.Add(new Border
        {
            Height = 1,
            Background = BrushOf("LineBrush", "#12141728"),
            Margin = new Thickness(0, 0, 0, 1)
        });

        // ---- 单层 / 双层 ----
        var modeGrid = new Grid
        {
            Height = 28,
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            Margin = new Thickness(0, 0, 0, 1)
        };
        var modeBg = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = BrushOf("FieldBgBrush", "#0A141728"),
            BorderBrush = BrushOf("LineBrush", "#12141728"),
            BorderThickness = new Thickness(1)
        };
        modeGrid.Children.Add(modeBg);
        modeGrid.Children.Add(BuildCurtainModeCell("单层", !isDouble, 0, () => SetCurtainLayerCount(index, false)));
        modeGrid.Children.Add(BuildCurtainModeCell("双层", isDouble, 1, () => SetCurtainLayerCount(index, true)));
        stack.Children.Add(modeGrid);

        // ---- 单层帘：这层是布还是纱 ----
        if (!isDouble)
        {
            var roleGrid = new Grid
            {
                Height = 28,
                ColumnDefinitions = new ColumnDefinitions("*,*"),
                Margin = new Thickness(0, 5, 0, 1)
            };
            roleGrid.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(8),
            Background = BrushOf("FieldBgBrush", "#0A141728"),
            BorderBrush = BrushOf("LineBrush", "#12141728"),
                BorderThickness = new Thickness(1)
            });
            roleGrid.Children.Add(BuildCurtainModeCell("布帘", singleRole == CurtainLayerRole.Blackout, 0,
                () => SetCurtainSingleRole(index, CurtainLayerRole.Blackout)));
            roleGrid.Children.Add(BuildCurtainModeCell("纱帘", singleRole == CurtainLayerRole.Sheer, 1,
                () => SetCurtainSingleRole(index, CurtainLayerRole.Sheer), true));
            stack.Children.Add(roleGrid);
        }

        // ---- 帘层槽位：单层一行，双层布 / 纱各一行 ----
        if (isDouble)
        {
            if (blackout is not null)
                stack.Children.Add(BuildCurtainSlotRow(dv, index, CurtainLayerRole.Blackout, "布帘", "遮光"));
            if (sheer is not null)
                stack.Children.Add(BuildCurtainSlotRow(dv, index, CurtainLayerRole.Sheer, "纱帘", "透光"));
        }
        else
        {
            stack.Children.Add(BuildCurtainSlotRow(dv, index, singleRole,
                singleRole == CurtainLayerRole.Sheer ? "纱帘" : "布帘",
                singleRole == CurtainLayerRole.Sheer ? "透光" : "遮光"));
        }

        if (isDouble)
        {
            var actions = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,*"),
                ColumnSpacing = 8
            };
            var pair = BuildCurtainActionButton("同房间自动配对", 0, () => AutoPairCurtain(index));
            var swap = BuildCurtainActionButton("交换布帘 / 纱帘", 1, () => SwapCurtainLayers(index));
            Grid.SetColumn(pair, 0);
            Grid.SetColumn(swap, 1);
            actions.Children.Add(pair);
            actions.Children.Add(swap);
            stack.Children.Add(actions);
        }

        stack.Children.Add(new TextBlock
        {
            Text = isDouble
                ? "布帘和纱帘各自绑定电机。3D 里两层分开画，开合度分别跟随各自电机。"
                : "单层只绑一台电机；要布帘 + 纱帘就切双层。",
            FontSize = 10,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            LineHeight = 15,
            Foreground = BrushOf("Text2Brush", "#99A1B3")
        });

        return new Border
        {
            CornerRadius = new CornerRadius(13),
            Background = BrushOf("FieldBgBrush", "#087C5CFC"),
            BorderBrush = BrushOf("FpSelLineBrush", "#2E7C5CFC"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(11, 10, 11, 11),
            Margin = new Thickness(0, 8, 0, 0),
            Child = stack
        };
    }

    private Control BuildCurtainModeCell(string text, bool active, int column, Action click, bool sheer = false)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal,
            HorizontalAlignment = HA.Center,
            VerticalAlignment = VA.Center,
            Foreground = active
                ? sheer ? BrushOf("BlueTextBrush", "#8FD6FF") : BrushOf("Accent2Brush", "#B9B0FF")
                : BrushOf("Text2Brush", "#99A1B3")
        };
        var cell = new Border
        {
            CornerRadius = new CornerRadius(8),
            Margin = new Thickness(3),
            Background = active
                ? new SolidColorBrush(Color.Parse(sheer ? "#246FC7FF" : "#247C5CFC"))
                : Brushes.Transparent,
            Child = label,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        Grid.SetColumn(cell, column);
        cell.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            click();
        };
        return cell;
    }

    private Control BuildCurtainActionButton(string text, int column, Action click)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            HorizontalAlignment = HA.Center,
            VerticalAlignment = VA.Center,
            Foreground = BrushOf("Text2Brush", "#C9CFDB")
        };
        var button = new Border
        {
            Height = 26,
            CornerRadius = new CornerRadius(8),
            Background = BrushOf("FieldBgBrush", "#0A141728"),
            BorderBrush = BrushOf("LineBrush", "#12141728"),
            BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = label
        };
        Grid.SetColumn(button, column);
        button.PointerEntered += (_, _) => button.Background = BrushOf("FieldBgHoverBrush", "#16141728");
        button.PointerExited += (_, _) => button.Background = BrushOf("FieldBgBrush", "#0A141728");
        button.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            click();
        };
        return button;
    }

    /// <summary>一层帘的绑定行：布/纱标识 + 设备名 + 选择/解绑。整行可点。</summary>
    private Control BuildCurtainSlotRow(
        FloorPlanDocument.DeviceDto dv,
        int index,
        CurtainLayerRole role,
        string label,
        string hint)
    {
        var layer = EnsureCurtainLayers(dv).FirstOrDefault(l => l.Role == role.ToString());
        if (layer is null) return new Border { Height = 0 };
        var motor = layer.Motors.FirstOrDefault();
        var device = motor is { } m ? FindBindableDevice(m.Did) : null;
        var name = device?.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name)) name = motor is null ? "未绑定电机" : "设备已不在列表";
        var meta = motor is null
            ? hint
            : device is null
                ? motor.Did
                : string.IsNullOrWhiteSpace(device.RoomName) ? "未分配房间" : device.RoomName;

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto") };

        grid.Children.Add(new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(7),
            Background = new SolidColorBrush(Color.Parse(role == CurtainLayerRole.Sheer ? "#1A6FC7FF" : "#1A7C5CFC")),
            Child = new TextBlock
            {
                Text = role == CurtainLayerRole.Sheer ? "纱" : "布",
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                HorizontalAlignment = HA.Center,
                VerticalAlignment = VA.Center,
                Foreground = BrushOf(role == CurtainLayerRole.Sheer ? "BlueTextBrush" : "Accent2Brush",
                    role == CurtainLayerRole.Sheer ? "#8FD6FF" : "#B9B0FF")
            }
        });

        var text = new StackPanel
        {
            Spacing = 1,
            VerticalAlignment = VA.Center,
            Margin = new Thickness(9, 0, 4, 0)
        };
        text.Children.Add(new TextBlock
        {
            Text = name,
            FontSize = 11,
            Foreground = BrushOf("TextBrush", "#EEF1F6"),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap
        });
        text.Children.Add(new TextBlock
        {
            Text = meta,
            FontSize = 9,
            Foreground = BrushOf("Text2Brush", "#99A1B3"),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap
        });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var pick = new Border
        {
            Height = 22,
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(7, 0, 7, 0),
            VerticalAlignment = VA.Center,
            Background = motor is null ? new SolidColorBrush(Color.Parse("#247C5CFC")) : BrushOf("FieldBgBrush", "#0C7C5CFC"),
            BorderBrush = motor is null ? new SolidColorBrush(Color.Parse("#3D8C7CFC")) : BrushOf("LineBrush", "#147C5CFC"),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = motor is null ? "选择" : "更换",
                FontSize = 9.5,
                VerticalAlignment = VA.Center,
                Foreground = BrushOf(motor is null ? "Accent2Brush" : "Text2Brush",
                    motor is null ? "#B9B0FF" : "#C9CFDB")
            }
        };
        Grid.SetColumn(pick, 2);
        grid.Children.Add(pick);

        if (motor is not null)
        {
            var clear = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(7),
                Margin = new Thickness(3, 0, 0, 0),
                VerticalAlignment = VA.Center,
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = new TextBlock
                {
                    Text = "×",
                    FontSize = 13,
                    HorizontalAlignment = HA.Center,
                    VerticalAlignment = VA.Center,
                    Foreground = BrushOf("Text2Brush", "#99A1B3")
                }
            };
            ToolTip.SetTip(clear, "解绑这层电机");
            clear.PointerPressed += (_, e) =>
            {
                e.Handled = true;
                PushHistory();
                layer.Motors.Clear();
                SyncCurtainBoundDids(dv);
                AutoNameCurtain(dv);
                MarkPropsDirty();
                BuildProps();
                RenderCanvas();
                UpdateStatus($"已解绑「{label}」");
            };
            Grid.SetColumn(clear, 3);
            grid.Children.Add(clear);
        }

        var row = new Border
        {
            CornerRadius = new CornerRadius(9),
            Background = BrushOf("FieldBgBrush", "#067C5CFC"),
            BorderBrush = BrushOf("FpSelLineBrush", "#267C5CFC"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 9, 10, 9),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = grid
        };
        row.PointerEntered += (_, _) => row.BorderBrush = new SolidColorBrush(Color.Parse("#2E8C7CFC"));
        row.PointerExited += (_, _) => row.BorderBrush = BrushOf("FpSelLineBrush", "#267C5CFC");
        row.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            PickCurtainMotor(index, role);
        };
        return row;
    }

    /// <summary>单层帘在布 / 纱之间切换：只改这一层的角色，已绑定的电机保留。</summary>
    private void SetCurtainSingleRole(int index, CurtainLayerRole role)
    {
        if (index < 0 || index >= _doc.Devices.Count) return;
        var dv = _doc.Devices[index];
        var layers = EnsureCurtainLayers(dv);
        if (layers.Count != 1) return;
        if (layers[0].Role == role.ToString()) return;

        PushHistory();
        layers[0].Role = role.ToString();
        AutoNameCurtain(dv);
        MarkPropsDirty();
        BuildProps();
        RenderCanvas();
        UpdateStatus(role == CurtainLayerRole.Sheer ? "这层帘改成纱帘" : "这层帘改成布帘");
    }

    /// <summary>保证窗帘点位至少有一层帘；一层布帘是默认，单层也可以是纱帘。</summary>
    private static List<FloorPlanDocument.CurtainLayerDto> EnsureCurtainLayers(FloorPlanDocument.DeviceDto dv)
    {
        dv.CurtainLayers ??= new List<FloorPlanDocument.CurtainLayerDto>();
        if (dv.CurtainLayers.Count == 0)
            dv.CurtainLayers.Add(new FloorPlanDocument.CurtainLayerDto { Role = nameof(CurtainLayerRole.Blackout) });

        // 同一角色只留一条，避免旧数据里重复
        var seen = new HashSet<string>(StringComparer.Ordinal);
        dv.CurtainLayers.RemoveAll(l => !seen.Add(l.Role));
        if (dv.CurtainLayers.Count == 0)
            dv.CurtainLayers.Add(new FloorPlanDocument.CurtainLayerDto { Role = nameof(CurtainLayerRole.Blackout) });

        dv.CurtainLayers.Sort((a, b) => RoleOrderOf(a.Role).CompareTo(RoleOrderOf(b.Role)));
        return dv.CurtainLayers;
    }

    private void SetCurtainLayerCount(int index, bool doubleLayer)
    {
        if (index < 0 || index >= _doc.Devices.Count) return;
        var dv = _doc.Devices[index];
        var layers = EnsureCurtainLayers(dv);
        if (doubleLayer == layers.Count > 1) return;

        PushHistory();
        if (doubleLayer)
        {
            // 单层是布就再补一层纱，单层是纱就再补一层布
            var other = layers.Any(l => l.Role == nameof(CurtainLayerRole.Blackout))
                ? nameof(CurtainLayerRole.Sheer)
                : nameof(CurtainLayerRole.Blackout);
            layers.Add(new FloorPlanDocument.CurtainLayerDto { Role = other });
            layers.Sort((a, b) => RoleOrderOf(a.Role).CompareTo(RoleOrderOf(b.Role)));
        }
        else
        {
            // 切回单层：留下已经绑了电机的那层，都没绑就留布帘
            var keep = layers.FirstOrDefault(l => l.Motors.Count > 0)
                       ?? layers.FirstOrDefault(l => l.Role == nameof(CurtainLayerRole.Blackout))
                       ?? layers[0];
            layers.Clear();
            layers.Add(keep);
            SyncCurtainBoundDids(dv);
            AutoNameCurtain(dv);
        }

        MarkPropsDirty();
        BuildProps();
        RenderCanvas();
        UpdateStatus(doubleLayer ? "已切到双层窗帘，接着绑定纱帘" : "已切回单层窗帘");
    }

    private static int RoleOrderOf(string role) =>
        role == nameof(CurtainLayerRole.Blackout) ? 0 :
        role == nameof(CurtainLayerRole.Sheer) ? 1 : 2;

    private void SwapCurtainLayers(int index)
    {
        if (index < 0 || index >= _doc.Devices.Count) return;
        var layers = EnsureCurtainLayers(_doc.Devices[index]);
        var blackout = layers.FirstOrDefault(l => l.Role == nameof(CurtainLayerRole.Blackout));
        var sheer = layers.FirstOrDefault(l => l.Role == nameof(CurtainLayerRole.Sheer));
        if (blackout is null || sheer is null) return;

        PushHistory();
        var a = blackout.Motors.ToList();
        blackout.Motors.Clear();
        blackout.Motors.AddRange(sheer.Motors);
        sheer.Motors.Clear();
        sheer.Motors.AddRange(a);

        SyncCurtainBoundDids(_doc.Devices[index]);
        MarkPropsDirty();
        BuildProps();
        RenderCanvas();
        UpdateStatus("已交换布帘 / 纱帘电机");
    }

    /// <summary>同房间、同前缀的「xx布帘 / xx纱帘」自动配到另一个空槽。</summary>
    private void AutoPairCurtain(int index)
    {
        if (index < 0 || index >= _doc.Devices.Count) return;
        var dv = _doc.Devices[index];
        var layers = EnsureCurtainLayers(dv);
        var blackout = layers.FirstOrDefault(l => l.Role == nameof(CurtainLayerRole.Blackout));
        var sheer = layers.FirstOrDefault(l => l.Role == nameof(CurtainLayerRole.Sheer));
        if (blackout is null || sheer is null) return;

        var catalog = BindableDevices().Where(d => d.IsCurtain).ToList();
        if (catalog.Count == 0)
        {
            UpdateStatus("账号里还没有窗帘设备");
            return;
        }

        var used = layers.SelectMany(l => l.Motors).Select(m => m.Did)
            .ToHashSet(StringComparer.Ordinal);
        var room = RoomNameOf(dv.RoomId);
        var refMotor = blackout.Motors.FirstOrDefault() ?? sheer.Motors.FirstOrDefault();
        var refDevice = refMotor is null || string.IsNullOrWhiteSpace(refMotor.Did)
            ? null
            : FindBindableDevice(refMotor.Did);
        var refBase = refDevice is null ? "" : StripCurtainWords(refDevice.Name);

        bool RoomOk(MijiaDevice d) =>
            string.IsNullOrWhiteSpace(room) || string.Equals(d.RoomName, room, StringComparison.Ordinal);

        bool NameOk(MijiaDevice d, bool forSheer)
        {
            var name = d.Name ?? "";
            if (forSheer && !name.Contains("纱", StringComparison.Ordinal)) return false;
            if (!forSheer &&
                !name.Contains("布", StringComparison.Ordinal) &&
                !name.Contains("遮光", StringComparison.Ordinal)) return false;
            return refBase.Length == 0 || StripCurtainWords(name) == refBase;
        }

        MijiaDevice? Find(bool forSheer) => catalog
            .Where(d => !used.Contains(d.Did) && RoomOk(d) && NameOk(d, forSheer))
            .OrderBy(d => d.Name.Length)
            .FirstOrDefault();

        var blackoutDevice = blackout.Motors.Count == 0 ? Find(false) : null;
        var sheerDevice = sheer.Motors.Count == 0 ? Find(true) : null;
        if (blackoutDevice is null && sheerDevice is null)
        {
            UpdateStatus("没找到同房间、同前缀的布帘 / 纱帘设备，可手动选择");
            return;
        }

        PushHistory();
        if (blackoutDevice is not null)
            blackout.Motors.Add(new FloorPlanDocument.CurtainMotorDto
            {
                Did = blackoutDevice.Did,
                Siid = blackoutDevice.PrimaryCurtainSiid
            });
        if (sheerDevice is not null)
            sheer.Motors.Add(new FloorPlanDocument.CurtainMotorDto
            {
                Did = sheerDevice.Did,
                Siid = sheerDevice.PrimaryCurtainSiid
            });

        SyncCurtainBoundDids(dv);
        AutoNameCurtain(dv);
        MarkPropsDirty();
        BuildProps();
        RenderCanvas();
        var paired = new[] { blackoutDevice?.Name, sheerDevice?.Name }
            .Where(n => !string.IsNullOrWhiteSpace(n));
        UpdateStatus($"已配对 {string.Join(" / ", paired)}");
    }

    private async void PickCurtainMotor(int index, CurtainLayerRole role)
    {
        if (index < 0 || index >= _doc.Devices.Count) return;
        if (HostWindow is not { } host) return;

        var dv = _doc.Devices[index];
        var layer = EnsureCurtainLayers(dv).FirstOrDefault(l => l.Role == role.ToString());
        if (layer is null) return;
        var current = layer.Motors.FirstOrDefault();
        var currentDid = current?.Did;

        var catalog = BindableDevices();
        var candidates = catalog.Where(d => d.IsCurtain ||
            (currentDid is not null && string.Equals(d.Did, currentDid, StringComparison.Ordinal))).ToList();
        if (candidates.Count == 0)
        {
            UpdateStatus("账号里还没有窗帘设备");
            return;
        }

        try
        {
            var picker = new TargetPickerWindow();
            picker.ConfigureSingleDevice(candidates, currentDid, "账号里没有窗帘设备", "选择一台窗帘电机");
            picker.FitTo(host);
            await picker.ShowDialog(host);
            if (!picker.Confirmed || picker.SelectedDevice is not { } device) return;

            // 同一台设备可能有两路电机：另一层已经用了 siid=2，这里自动挑剩下那一路
            var used = dv.CurtainLayers!
                .Where(l => !ReferenceEquals(l, layer))
                .SelectMany(l => l.Motors)
                .Where(m => string.Equals(m.Did, device.Did, StringComparison.Ordinal))
                .Select(m => m.Siid)
                .ToHashSet();
            var siid = device.CurtainSiids.FirstOrDefault(s => !used.Contains(s));
            if (siid == 0)
            {
                UpdateStatus("这台设备的电机已经绑在另一层了");
                return;
            }

            PushHistory();
            layer.Motors.Clear();
            layer.Motors.Add(new FloorPlanDocument.CurtainMotorDto { Did = device.Did, Siid = siid });
            SyncCurtainBoundDids(dv);
            AutoNameCurtain(dv);
            MarkPropsDirty();
            BuildProps();
            RenderCanvas();

            var motorIndex = device.CurtainSiids.ToList().IndexOf(siid);
            var roleLabel = role == CurtainLayerRole.Sheer ? "纱帘" : "布帘";
            UpdateStatus(device.CurtainSiids.Count > 1 && motorIndex >= 0
                ? $"「{roleLabel}」已绑定 {device.Name} · 电机 {motorIndex + 1}"
                : $"「{roleLabel}」已绑定 {device.Name}");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[FloorPlanEditor] 选择窗帘电机失败：{ex.Message}");
            UpdateStatus("打开窗帘电机选择窗失败");
        }
    }

    private static void SyncCurtainBoundDids(FloorPlanDocument.DeviceDto dv)
    {
        dv.BoundDids = (dv.CurtainLayers ?? new List<FloorPlanDocument.CurtainLayerDto>())
            .SelectMany(l => l.Motors)
            .Select(m => m.Did)
            .Where(did => !string.IsNullOrWhiteSpace(did))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>双层窗帘的点位名用「共同前缀 + 窗帘」，不要沿用第一台设备的「主卧布帘」。</summary>
    private void AutoNameCurtain(FloorPlanDocument.DeviceDto dv)
    {
        var names = (dv.CurtainLayers ?? new List<FloorPlanDocument.CurtainLayerDto>())
            .SelectMany(l => l.Motors)
            .Select(m => RealDeviceName(m.Did))
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .ToList();
        if (names.Count == 0) return;

        var prefix = CommonPrefix(names);
        prefix = StripCurtainWords(prefix);
        var autoName = prefix.Length == 0
            ? names[0]
            : prefix.EndsWith("窗帘", StringComparison.Ordinal) ? prefix : prefix + "窗帘";

        var nameIsAuto = string.IsNullOrWhiteSpace(dv.Name) ||
                         string.Equals(dv.Name, autoName, StringComparison.Ordinal) ||
                         names.Any(n => IsAutoDeviceName(dv.Name, n));
        if (!nameIsAuto) return;
        dv.Name = autoName;
    }

    private static string CommonPrefix(IReadOnlyList<string> names)
    {
        if (names.Count == 0) return "";
        var prefix = names[0];
        foreach (var name in names.Skip(1))
        {
            var i = 0;
            while (i < prefix.Length && i < name.Length && prefix[i] == name[i]) i++;
            prefix = prefix[..i];
            if (prefix.Length == 0) break;
        }
        return prefix.Trim();
    }

    private static string StripCurtainWords(string name)
    {
        var s = name.Replace("布帘", "", StringComparison.Ordinal)
            .Replace("纱帘", "", StringComparison.Ordinal)
            .Replace("窗帘", "", StringComparison.Ordinal)
            .Trim();
        var end = s.Length;
        while (end > 0 && (char.IsDigit(s[end - 1]) || char.IsWhiteSpace(s[end - 1]) ||
                           s[end - 1] is '-' or '_' or '·'))
            end--;
        return s[..end].Trim();
    }


    /// <summary>非窗帘点位的「真实设备」绑定卡：列出已绑设备，点按钮打开多选绑定窗。</summary>
    /// <summary>一排胶囊选项：点一下选中并回调下标，当前项高亮。</summary>
    private Control ChipRow(IReadOnlyList<string> options, int selected, Action<int> pick, int columns = 0)
    {
        Panel row = columns > 0
            ? new Avalonia.Controls.Primitives.UniformGrid { Columns = columns }
            : new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 4 };
        for (var i = 0; i < options.Count; i++)
        {
            var index = i;
            var chip = new Border
            {
                Height = 25,
                CornerRadius = new CornerRadius(12.5),
                Margin = new Thickness(0, 0, 4, 0),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = new TextBlock
                {
                    Text = options[i],
                    FontSize = 10.5,
                    HorizontalAlignment = HA.Center,
                    VerticalAlignment = VA.Center
                }
            };
            chip.Classes.Add("OptionChip");
            if (i == selected) chip.Classes.Add("on");
            chip.PointerPressed += (_, ev) =>
            {
                ev.Handled = true;
                pick(index);
            };
            ((Panel)row).Children.Add(chip);
        }
        return row;
    }

    /// <summary>橱柜台面：在「无 / 水槽 / 灶台」里选一样，再选它落在台面左 / 中 / 右。</summary>
    private void BuildCounterTopProps(FloorPlanDocument.FurnitureDto f)
    {
        var hasSink = f.SinkAt >= 0;
        var hasStove = f.StoveAt >= 0;
        var at = hasSink ? f.SinkAt : hasStove ? f.StoveAt : 1;

        PropsStack.Children.Add(Field("台面", ChipRow(["无", "水槽", "灶台"], hasSink ? 1 : hasStove ? 2 : 0, i =>
        {
            PushHistory();
            f.SinkAt = i == 1 ? (hasSink ? f.SinkAt : 1) : -1;
            f.StoveAt = i == 2 ? (hasStove ? f.StoveAt : 1) : -1;
            BuildProps();
            RenderCanvas();
        }, 3)));

        if (hasSink || hasStove)
        {
            PropsStack.Children.Add(Field("位置", ChipRow(["左", "中", "右"], at, i =>
            {
                PushHistory();
                if (hasSink) f.SinkAt = i;
                else f.StoveAt = i;
                BuildProps();
                RenderCanvas();
            }, 3)));
        }
    }

    private Control BuildDeviceBindingCard(FloorPlanDocument.DeviceDto dv, int index)
    {
        var bound = dv.BoundDids ??= new List<string>();
        var catalog = BindableDevices();
        var stack = new StackPanel { Spacing = 9 };

        // ---- 标题行 ----
        var titleRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        titleRow.Children.Add(new Border
        {
            Width = 3,
            Height = 13,
            CornerRadius = new CornerRadius(2),
            Background = BrushOf("Accent2Brush", "#7E76E0"),
            VerticalAlignment = VA.Center,
            Margin = new Thickness(0, 0, 7, 0)
        });
        var title = new TextBlock
        {
            Text = "绑定设备",
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = BrushOf("TextBrush", "#EEF1F6"),
            VerticalAlignment = VA.Center
        };
        Grid.SetColumn(title, 1);
        titleRow.Children.Add(title);

        var hasBound = bound.Count > 0;
        var countChip = new Border
        {
            Height = 18,
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(7, 0, 7, 0),
            VerticalAlignment = VA.Center,
            Background = hasBound ? new SolidColorBrush(Color.Parse("#247C5CFC")) : BrushOf("FieldBgBrush", "#0C7C5CFC"),
            BorderBrush = hasBound ? new SolidColorBrush(Color.Parse("#3D8C7CFC")) : BrushOf("LineBrush", "#147C5CFC"),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = hasBound ? $"{bound.Count} 台" : "未绑定",
                FontSize = 9.5,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VA.Center,
                Foreground = BrushOf(hasBound ? "Accent2Brush" : "Text2Brush", hasBound ? "#B9B0FF" : "#99A1B3")
            }
        };
        Grid.SetColumn(countChip, 2);
        titleRow.Children.Add(countChip);
        stack.Children.Add(titleRow);

        stack.Children.Add(new Border
        {
            Height = 1,
            Background = BrushOf("LineBrush", "#12141728"),
            Margin = new Thickness(0, 0, 0, 1)
        });

        // ---- 已绑定列表 / 空态 ----
        if (bound.Count == 0)
        {
            var emptyText = new StackPanel { Spacing = 2 };
            emptyText.Children.Add(new TextBlock
            {
                Text = "还没有绑定设备",
                FontSize = 10.5,
                HorizontalAlignment = HA.Center,
                Foreground = BrushOf("Text2Brush", "#99A1B3")
            });
            emptyText.Children.Add(new TextBlock
            {
                Text = "绑定后自动使用设备名称，预览里点这个控制器即可开关",
                FontSize = 9.5,
                HorizontalAlignment = HA.Center,
                TextAlignment = Avalonia.Media.TextAlignment.Center,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                Foreground = BrushOf("Text2Brush", "#99A1B3")
            });

            stack.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(9),
                Background = BrushOf("FieldBgBrush", "#0A7C5CFC"),
                BorderBrush = BrushOf("FpSelLineBrush", "#2E7C5CFC"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 10, 10, 11),
                Child = emptyText
            });
        }
        else
        {
            var rows = new StackPanel { Spacing = 4 };
            foreach (var did in bound.ToList())
                rows.Children.Add(BuildBoundDeviceRow(dv, did, catalog.FirstOrDefault(d =>
                    string.Equals(d.Did, did, StringComparison.Ordinal))));
            stack.Children.Add(rows);
        }

        // ---- 选择 / 管理按钮 ----
        var actionText = new TextBlock
        {
            Text = bound.Count == 0 ? "选择设备" : "管理绑定",
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VA.Center,
            Foreground = BrushOf("Accent2Brush", "#B9B0FF")
        };
        var actionContent = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HA.Center,
            VerticalAlignment = VA.Center
        };
        actionContent.Children.Add(Icon("FpPlus", 13, BrushOf("Accent2Brush", "#B9B0FF")));
        actionContent.Children.Add(actionText);

        var action = new Border
        {
            Height = 28,
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(Color.Parse("#247C5CFC")),
            BorderBrush = new SolidColorBrush(Color.Parse("#3D8C7CFC")),
            BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = actionContent
        };
        action.PointerEntered += (_, _) =>
        {
            action.Background = new SolidColorBrush(Color.Parse("#327C5CFC"));
            action.BorderBrush = new SolidColorBrush(Color.Parse("#669C8CFF"));
        };
        action.PointerExited += (_, _) =>
        {
            action.Background = new SolidColorBrush(Color.Parse("#247C5CFC"));
            action.BorderBrush = new SolidColorBrush(Color.Parse("#3D8C7CFC"));
        };
        action.PointerPressed += (_, ev) =>
        {
            ev.Handled = true;
            OpenBindWindow(index);
        };
        stack.Children.Add(action);

        stack.Children.Add(new TextBlock
        {
            Text = "设备必须通过控制器控制开关：预览里点这个圆点，会一起开 / 关已绑定的设备，一个控制器可以绑多台。",
            FontSize = 9.5,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            LineHeight = 14,
            Foreground = BrushOf("Text2Brush", "#99A1B3")
        });

        if (hasBound) stack.Children.Add(BuildPanelCustomizer(dv));

        return new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = BrushOf("FieldBgBrush", "#087C5CFC"),
            BorderBrush = BrushOf("FpSelLineBrush", "#2E7C5CFC"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 8, 9, 9),
            Margin = new Thickness(0, 5, 0, 0),
            Child = stack
        };
    }

    // ---------- 控制器快捷面板自定义 ----------

    /// <summary>
    /// 绑定卡里的「快捷面板」区：给 3D 里点控制器弹出的面板挑控件（按钮 / 滑块 / 选项），
    /// 还能直接添加设备规格里的可写属性控件，实际读写真机。
    /// </summary>
    private Control BuildPanelCustomizer(FloorPlanDocument.DeviceDto dv)
    {
        var root = new StackPanel { Spacing = 8 };
        root.Children.Add(new Border
        {
            Height = 1,
            Background = BrushOf("LineBrush", "#12141728"),
            Margin = new Thickness(0, 2, 0, 0)
        });

        var items = dv.PanelItems;
        var custom = items is { Count: > 0 };
        var open = string.Equals(_panelEditorDeviceId, dv.Id, StringComparison.Ordinal);

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var labelRow = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VA.Center
        };
        labelRow.Children.Add(new TextBlock
        {
            Text = "快捷面板",
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = BrushOf("TextBrush", "#EEF1F6"),
            VerticalAlignment = VA.Center
        });
        labelRow.Children.Add(new Border
        {
            Height = 18,
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(7, 0, 7, 0),
            VerticalAlignment = VA.Center,
            Background = custom ? new SolidColorBrush(Color.Parse("#247C5CFC")) : BrushOf("FieldBgBrush", "#0C7C5CFC"),
            BorderBrush = custom ? new SolidColorBrush(Color.Parse("#3D8C7CFC")) : BrushOf("LineBrush", "#147C5CFC"),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = custom ? $"{items!.Count} 项" : "默认",
                FontSize = 9.5,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VA.Center,
                Foreground = BrushOf(custom ? "Accent2Brush" : "Text2Brush", custom ? "#B9B0FF" : "#99A1B3")
            }
        });
        head.Children.Add(labelRow);

        var editBtn = SoftButton(open ? "完成" : "自定义", true);
        editBtn.Padding = new Thickness(10, 0, 10, 0);
        editBtn.VerticalAlignment = VA.Center;
        editBtn.PointerPressed += (_, ev) =>
        {
            ev.Handled = true;
            _panelEditorDeviceId = open ? null : dv.Id;
            ClosePanelPropDialog();
            BuildProps();
        };
        Grid.SetColumn(editBtn, 1);
        head.Children.Add(editBtn);
        root.Children.Add(head);

        if (!open)
        {
            root.Children.Add(new TextBlock
            {
                Text = "预览里点控制器弹出的面板：默认按设备能力自动铺控件，也可以自己挑按钮和滑块。",
                FontSize = 9.5,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                LineHeight = 14,
                Foreground = BrushOf("Text2Brush", "#99A1B3")
            });
            return root;
        }

        // 完整能力目录：拿一份不套自定义面板的探测描述
        var probe = new FloorPlanDocument.DeviceDto
        {
            Icon = dv.Icon,
            BoundDids = new List<string>(dv.BoundDids ?? new List<string>())
        };
        var panelControl = DeviceControlProvider?.Invoke(probe);
        var caps = PanelCapabilityCatalog(panelControl);

        var selected = new HashSet<string>(
            (dv.PanelItems ?? new List<FloorPlanDocument.DevicePanelItem>())
                .Where(i => !string.Equals(i.Source, "prop", StringComparison.Ordinal))
                .Select(i => i.Key ?? ""),
            StringComparer.Ordinal);
        var propItems = (dv.PanelItems ?? new List<FloorPlanDocument.DevicePanelItem>())
            .Where(i => string.Equals(i.Source, "prop", StringComparison.Ordinal))
            .ToList();

        // 面板里已经存在的属性：当前生效的设备控件对应的属性 + 已添加的属性控件
        var usedProps = new HashSet<(int Siid, int Piid)>();
        foreach (var cap in caps)
        {
            if (cap.Siid > 0 && cap.Piid > 0 && (!custom || selected.Contains(cap.Key)))
                usedProps.Add((cap.Siid, cap.Piid));
        }
        foreach (var pi in propItems) usedProps.Add((pi.Siid, pi.Piid));

        if (caps.Count > 0)
        {
            root.Children.Add(PanelCaption("设备控件（点一下加进 / 移出面板）"));
            var wrap = new WrapPanel { Orientation = Avalonia.Layout.Orientation.Horizontal };
            foreach (var cap in caps)
            {
                var on = !custom || selected.Contains(cap.Key);
                var chip = BuildPanelToggleChip($"{cap.Label} · {cap.KindLabel}", on);
                var key = cap.Key;
                chip.PointerPressed += (_, ev) =>
                {
                    ev.Handled = true;
                    TogglePanelCapability(dv, caps, key);
                };
                wrap.Children.Add(chip);
            }
            root.Children.Add(wrap);
        }
        else
        {
            root.Children.Add(PanelCaption("这台设备没有可选的常用控件，可以在下面直接添加属性控件。"));
        }

        // 已添加的属性控件
        if (propItems.Count > 0)
        {
            root.Children.Add(PanelCaption("已添加的属性控件"));
            foreach (var pi in propItems)
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                var rowText = new StackPanel { Spacing = 1, VerticalAlignment = VA.Center };
                rowText.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(pi.Label) ? $"属性 {pi.Siid}.{pi.Piid}" : pi.Label!,
                    FontSize = 10.5,
                    Foreground = BrushOf("TextBrush", "#EEF1F6"),
                    TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis
                });
                rowText.Children.Add(new TextBlock
                {
                    Text = $"siid {pi.Siid} · piid {pi.Piid}",
                    FontSize = 9,
                    Foreground = BrushOf("Text2Brush", "#99A1B3")
                });
                row.Children.Add(rowText);
                var remove = SoftButton("移除", true);
                remove.Padding = new Thickness(9, 0, 9, 0);
                remove.VerticalAlignment = VA.Center;
                remove.PointerPressed += (_, ev) =>
                {
                    ev.Handled = true;
                    if (dv.PanelItems is null) return;
                    PushHistory();
                    dv.PanelItems.Remove(pi);
                    if (dv.PanelItems.Count == 0) dv.PanelItems = null;
                    MarkPropsDirty();
                    BuildProps();
                    RenderCanvas();
                    UpdateStatus("已从快捷面板移除这项属性控件");
                };
                Grid.SetColumn(remove, 1);
                row.Children.Add(remove);
                root.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(9),
                    Background = BrushOf("FieldBgBrush", "#07141728"),
                    Padding = new Thickness(8, 5, 6, 5),
                    Child = row
                });
            }
        }

        // 添加属性控件：弹出搜索 + TAG 瀑布流挑一项绑定设备规格里的可写属性，面板里已经有的不再列出
        var writableProps = PanelWritableProps(dv);
        var propDefs = writableProps
            .Where(p => !usedProps.Contains((p.Siid, p.Piid)))
            .ToList();
        if (propDefs.Count > 0)
        {
            var addBtn = SoftButton("添加属性控件", true);
            addBtn.HorizontalAlignment = HA.Stretch;
            addBtn.PointerPressed += (_, ev) =>
            {
                ev.Handled = true;
                OpenPanelPropDialog(dv, caps, propDefs);
            };
            root.Children.Add(addBtn);
        }
        else if (writableProps.Count > 0)
        {
            root.Children.Add(PanelCaption("可写的设备属性都已在面板里"));
        }
        else
        {
            root.Children.Add(PanelCaption("绑定设备的规格还没就绪，暂时列不出可添加的属性控件。"));
        }

        if (custom)
        {
            var reset = SoftButton("恢复默认面板", true);
            reset.HorizontalAlignment = HA.Stretch;
            reset.PointerPressed += (_, ev) =>
            {
                ev.Handled = true;
                PushHistory();
                dv.PanelItems = null;
                MarkPropsDirty();
                BuildProps();
                RenderCanvas();
                UpdateStatus("快捷面板已恢复默认");
            };
            root.Children.Add(reset);
        }

        return root;
    }

    private TextBlock PanelCaption(string text) => new()
    {
        Text = text,
        FontSize = 9.5,
        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        LineHeight = 14,
        Foreground = BrushOf("Text2Brush", "#99A1B3")
    };

    private Border BuildPanelToggleChip(string text, bool on)
    {
        return new Border
        {
            Height = 24,
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(9, 0, 9, 0),
            Margin = new Thickness(0, 0, 5, 5),
            Cursor = new Cursor(StandardCursorType.Hand),
            Background = on ? new SolidColorBrush(Color.Parse("#2B7C5CFC")) : BrushOf("FieldBgBrush", "#0A141728"),
            BorderBrush = on ? new SolidColorBrush(Color.Parse("#5E8C7CFC")) : BrushOf("LineBrush", "#22141728"),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 9.5,
                FontWeight = on ? FontWeight.SemiBold : FontWeight.Normal,
                VerticalAlignment = VA.Center,
                Foreground = BrushOf(on ? "Accent2Brush" : "Text2Brush", on ? "#D5CEFF" : "#99A1B3")
            }
        };
    }

    /// <summary>把默认面板描述转成可选控件目录：能力键 + 显示名 + 控件形态 + 对应的属性坐标。</summary>
    private static List<(string Key, string Label, string KindLabel, int Siid, int Piid)> PanelCapabilityCatalog(FloorPlanDeviceControl? control)
    {
        var list = new List<(string Key, string Label, string KindLabel, int Siid, int Piid)>();
        if (control is null) return list;
        if (control.Power is bool)
            list.Add(("power", "电源开关", "开关", control.PowerSiid, control.PowerPiid));
        foreach (var f in control.Functions ?? new List<FloorPlanControlFunction>())
            list.Add(($"function:{f.Key}", f.Label, "按钮", f.Siid, f.Piid));
        foreach (var s in control.Sliders ?? new List<FloorPlanControlSlider>())
            list.Add(($"slider:{s.Key}", s.Label, "滑块", s.Siid, s.Piid));
        foreach (var s in control.Steppers ?? new List<FloorPlanControlSlider>())
            list.Add(($"stepper:{s.Key}", s.Label, "步进", s.Siid, s.Piid));
        foreach (var c in control.Chips ?? new List<FloorPlanControlChips>())
            list.Add(($"chips:{c.Key}", c.Label, "选项", c.Siid, c.Piid));
        foreach (var a in control.Actions ?? new List<FloorPlanControlAction>())
            list.Add(($"action:{a.Key}", a.Label, "按钮", 0, 0));
        return list;
    }

    /// <summary>切换某项能力控件是否出现在自定义面板里；默认面板下首次点选会先转成显式清单。</summary>
    private void TogglePanelCapability(
        FloorPlanDocument.DeviceDto dv,
        List<(string Key, string Label, string KindLabel, int Siid, int Piid)> caps,
        string key)
    {
        var items = dv.PanelItems;
        var existing = items?.FirstOrDefault(i =>
            !string.Equals(i.Source, "prop", StringComparison.Ordinal) && i.Key == key);
        if (existing is null && items is not null)
        {
            // 同一个属性已经用「属性控件」加过了，设备控件这边不再重复加
            var cap = caps.FirstOrDefault(c => c.Key == key);
            if (cap.Siid > 0 && items.Any(i =>
                    string.Equals(i.Source, "prop", StringComparison.Ordinal)
                    && i.Siid == cap.Siid && i.Piid == cap.Piid))
            {
                UpdateStatus("这项属性已经在快捷面板里了");
                return;
            }
        }

        PushHistory();
        if (items is not { Count: > 0 })
        {
            items = caps.Select(c => new FloorPlanDocument.DevicePanelItem
            {
                Source = "cap",
                Key = c.Key
            }).ToList();
            dv.PanelItems = items;
            existing = items.FirstOrDefault(i =>
                !string.Equals(i.Source, "prop", StringComparison.Ordinal) && i.Key == key);
        }

        string status;
        if (existing is not null)
        {
            items.Remove(existing);
            status = "已从快捷面板移出 1 项控件";
        }
        else
        {
            items.Add(new FloorPlanDocument.DevicePanelItem { Source = "cap", Key = key });
            status = "已把 1 项控件加进快捷面板";
        }

        if (items.Count == 0)
        {
            // 面板至少要留一项，全删等于恢复默认面板
            dv.PanelItems = null;
            status = "面板至少保留一项控件，已恢复默认面板";
        }

        MarkPropsDirty();
        BuildProps();
        RenderCanvas();
        UpdateStatus(status);
    }

    /// <summary>把一项设备规格里的可写属性加进自定义面板；已经在面板里时返回 false。</summary>
    private bool AddPanelPropItem(
        FloorPlanDocument.DeviceDto dv,
        List<(string Key, string Label, string KindLabel, int Siid, int Piid)> caps,
        SpecPropertyDef prop)
    {
        var items = dv.PanelItems;
        var isDefaultPanel = items is not { Count: > 0 };
        if ((items ?? new List<FloorPlanDocument.DevicePanelItem>()).Any(i =>
                string.Equals(i.Source, "prop", StringComparison.Ordinal)
                && i.Siid == prop.Siid && i.Piid == prop.Piid)
            || caps.Any(c => c.Siid == prop.Siid && c.Piid == prop.Piid
                && (isDefaultPanel || items!.Any(i =>
                    !string.Equals(i.Source, "prop", StringComparison.Ordinal) && i.Key == c.Key))))
        {
            UpdateStatus("这项属性已经在快捷面板里了");
            return false;
        }

        PushHistory();
        if (items is not { Count: > 0 })
        {
            items = caps.Select(c => new FloorPlanDocument.DevicePanelItem
            {
                Source = "cap",
                Key = c.Key
            }).ToList();
            dv.PanelItems = items;
        }
        items.Add(new FloorPlanDocument.DevicePanelItem
        {
            Source = "prop",
            Key = $"prop:{prop.Siid}:{prop.Piid}",
            Siid = prop.Siid,
            Piid = prop.Piid,
            Label = prop.Desc
        });

        MarkPropsDirty();
        BuildProps();
        RenderCanvas();
        UpdateStatus($"已把「{PanelPropTagName(prop)}」加进快捷面板");
        return true;
    }

    /// <summary>绑定设备规格里能画成控件（开关 / 选项 / 滑杆）的所有可写属性。</summary>
    private List<SpecPropertyDef> PanelWritableProps(FloorPlanDocument.DeviceDto dv)
    {
        var result = new List<SpecPropertyDef>();
        var bound = dv.BoundDids ?? new List<string>();
        if (bound.Count == 0) return result;
        var catalog = BindableDevices();
        foreach (var did in bound)
        {
            var real = catalog.FirstOrDefault(d => string.Equals(d.Did, did, StringComparison.Ordinal));
            if (real?.Spec is not { } spec) continue;
            foreach (var p in spec.Properties)
            {
                if (!p.Writable) continue;
                var renderable = p.IsBool || p.Kind == SpecControlKind.Choice
                    || (p.Kind == SpecControlKind.Slider && p.HasRange);
                if (!renderable) continue;
                if (result.Any(x => x.Siid == p.Siid && x.Piid == p.Piid)) continue;
                result.Add(p);
            }
        }
        return result;
    }

    /// <summary>属性 TAG 的显示名：属性名 + 服务名，不带类型与坐标括号。</summary>
    private static string PanelPropTagName(SpecPropertyDef p) =>
        string.IsNullOrWhiteSpace(p.ServiceDesc) || p.ServiceDesc == p.Desc
            ? p.Desc
            : $"{p.Desc} · {p.ServiceDesc}";

    /// <summary>打开「添加属性控件」弹窗：搜索框 + TAG 瀑布流，点 TAG 多选后点「添加」一起加进面板。</summary>
    private void OpenPanelPropDialog(
        FloorPlanDocument.DeviceDto dv,
        List<(string Key, string Label, string KindLabel, int Siid, int Piid)> caps,
        List<SpecPropertyDef> props)
    {
        _panelPropDialogDevice = dv;
        _panelPropDialogCaps = caps;
        _panelPropDialogProps = props;
        _panelPropDialogSelected.Clear();
        PanelPropSearchBox.Text = "";
        RefreshPanelPropTags();
        PanelPropDialog.IsOpen = true;
        Dispatcher.UIThread.Post(() => PanelPropSearchBox.Focus(), DispatcherPriority.Input);
    }

    private void ClosePanelPropDialog()
    {
        if (PanelPropDialog is not null) PanelPropDialog.IsOpen = false;
        _panelPropDialogDevice = null;
        _panelPropDialogCaps = new();
        _panelPropDialogProps = new();
        _panelPropDialogSelected.Clear();
    }

    private void OnPanelPropDialogKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        ClosePanelPropDialog();
        e.Handled = true;
    }

    private void OnPanelPropSearchChanged(object? sender, TextChangedEventArgs e) => RefreshPanelPropTags();

    private void OnPanelPropCancel(object? sender, RoutedEventArgs e) => ClosePanelPropDialog();

    private void OnPanelPropConfirm(object? sender, RoutedEventArgs e)
    {
        if (_panelPropDialogDevice is not { } dv) return;
        if (_panelPropDialogSelected.Count == 0)
        {
            UpdateStatus("先选一项属性再点添加");
            return;
        }
        foreach (var prop in _panelPropDialogProps)
        {
            if (!_panelPropDialogSelected.Contains((prop.Siid, prop.Piid))) continue;
            AddPanelPropItem(dv, _panelPropDialogCaps, prop);
        }
        ClosePanelPropDialog();
    }

    private void RefreshPanelPropTags()
    {
        if (PanelPropTags is null) return;
        PanelPropTags.Children.Clear();
        var query = (PanelPropSearchBox?.Text ?? "").Trim();
        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var shown = 0;
        foreach (var prop in _panelPropDialogProps)
        {
            var name = PanelPropTagName(prop);
            if (terms.Length > 0)
            {
                var kind = prop.IsBool ? "开关" : prop.Kind == SpecControlKind.Choice ? "选项" : "滑块";
                var hay = $"{name} {prop.Name} {prop.Desc} {prop.ServiceDesc} {kind} {prop.Siid}.{prop.Piid}";
                if (!terms.All(t => hay.Contains(t, StringComparison.OrdinalIgnoreCase))) continue;
            }
            PanelPropTags.Children.Add(BuildPanelPropTag(prop, name));
            shown++;
        }
        if (PanelPropEmpty is not null) PanelPropEmpty.IsVisible = shown == 0;
    }

    /// <summary>属性 TAG：默认普通色，点一下切到主题色（选中），支持多选。</summary>
    private Border BuildPanelPropTag(SpecPropertyDef prop, string name)
    {
        var text = new TextBlock
        {
            Text = name,
            FontSize = 10.5,
            VerticalAlignment = VA.Center
        };
        var tag = new Border
        {
            Height = 26,
            CornerRadius = new CornerRadius(13),
            Padding = new Thickness(10, 0, 10, 0),
            Margin = new Thickness(0, 0, 6, 6),
            Cursor = new Cursor(StandardCursorType.Hand),
            BorderThickness = new Thickness(1),
            Child = text
        };
        var key = (prop.Siid, prop.Piid);
        void Apply(bool on)
        {
            tag.Background = on
                ? new SolidColorBrush(Color.Parse("#2B7C5CFC"))
                : BrushOf("FieldBgBrush", "#0A141728");
            tag.BorderBrush = on
                ? new SolidColorBrush(Color.Parse("#5E8C7CFC"))
                : BrushOf("LineBrush", "#22141728");
            text.FontWeight = on ? FontWeight.SemiBold : FontWeight.Normal;
            text.Foreground = BrushOf(on ? "Accent2Brush" : "Text2Brush", on ? "#D5CEFF" : "#99A1B3");
        }
        Apply(_panelPropDialogSelected.Contains(key));
        tag.PointerPressed += (_, ev) =>
        {
            ev.Handled = true;
            if (!_panelPropDialogSelected.Add(key)) _panelPropDialogSelected.Remove(key);
            Apply(_panelPropDialogSelected.Contains(key));
        };
        return tag;
    }

    /// <summary>绑定卡里的一行：真实设备头像 + 名称 / 房间 + 解绑小钮。</summary>
    private Control BuildBoundDeviceRow(FloorPlanDocument.DeviceDto dv, string did, MijiaDevice? real)
    {
        var avatar = new Grid
        {
            Width = 24,
            Height = 24,
            VerticalAlignment = VA.Center
        };

        IImage? photo = real?.CustomIcon?.Image ?? (IImage?)real?.Icon;
        if (photo is not null)
        {
            var photoImage = new Image
            {
                Width = 22,
                Height = 22,
                Source = photo,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HA.Center,
                VerticalAlignment = VA.Center
            };
            // 位图缩到 22px 用高质量插值，避免最近邻缩小后边缘发锯齿
            RenderOptions.SetBitmapInterpolationMode(photoImage, BitmapInterpolationMode.MediumQuality);
            avatar.Children.Add(photoImage);
        }
        else
        {
            avatar.Children.Add(new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(7),
                Background = new SolidColorBrush(Color.Parse("#1A7C5CFC")),
                Child = new TextBlock
                {
                    Text = DeviceGlyph(dv.Icon),
                    FontSize = 10,
                    HorizontalAlignment = HA.Center,
                    VerticalAlignment = VA.Center,
                    Foreground = BrushOf("Accent2Brush", "#B9B0FF")
                }
            });
        }

        avatar.Children.Add(new Border
        {
            Width = 7,
            Height = 7,
            CornerRadius = new CornerRadius(3.5),
            HorizontalAlignment = HA.Right,
            VerticalAlignment = VA.Bottom,
            BorderThickness = new Thickness(1.5),
            BorderBrush = BrushOf("FpFieldBgBrush", "#0E1122"),
            Background = new SolidColorBrush(real is null
                ? Color.Parse("#E08989")
                : real.IsOnline ? Color.Parse("#7CD9A6") : Color.Parse("#77808F"))
        });
        ToolTip.SetTip(avatar, real is null ? "设备已不在列表" : real.IsOnline ? "在线" : "离线");

        var name = new TextBlock
        {
            Text = real is null ? "已失效设备" : real.Name,
            FontSize = 11,
            Foreground = BrushOf("TextBrush", "#EEF1F6"),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap
        };
        var meta = new TextBlock
        {
            Text = real is null ? did : string.IsNullOrWhiteSpace(real.RoomName) ? "未分配房间" : real.RoomName,
            FontSize = 9,
            Foreground = BrushOf("Text2Brush", "#99A1B3"),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap
        };
        var text = new StackPanel { Spacing = 1, VerticalAlignment = VA.Center, Margin = new Thickness(8, 0, 4, 0) };
        text.Children.Add(name);
        text.Children.Add(meta);

        // 24 网格路径交给 Viewbox 整体缩放，直接给 Path 设尺寸会缩不住、线条探出背景块
        var unbindIconPath = new Avalonia.Controls.Shapes.Path
        {
            Data = Geo("FpCloseX"),
            Width = 24,
            Height = 24,
            Stretch = Stretch.None,
            StrokeThickness = 1.8,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            Stroke = BrushOf("Text2Brush", "#99A1B3"),
            Fill = null
        };
        var unbindIcon = new Viewbox
        {
            Width = 12,
            Height = 12,
            HorizontalAlignment = HA.Center,
            VerticalAlignment = VA.Center,
            Child = unbindIconPath
        };
        var unbind = new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(5),
            VerticalAlignment = VA.Center,
            HorizontalAlignment = HA.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = unbindIcon
        };
        ToolTip.SetTip(unbind, "解绑这台设备");
        unbind.PointerEntered += (_, _) =>
        {
            unbind.Background = new SolidColorBrush(Color.Parse("#22E08989"));
            unbindIconPath.Stroke = BrushOf("DangerBrush", "#FF5A5A");
        };
        unbind.PointerExited += (_, _) =>
        {
            unbind.Background = Brushes.Transparent;
            unbindIconPath.Stroke = BrushOf("Text2Brush", "#99A1B3");
        };
        unbind.PointerPressed += (_, ev) =>
        {
            ev.Handled = true;
            PushHistory();
            var bound = dv.BoundDids ??= new List<string>();
            var removedName = real?.Name?.Trim() ?? RealDeviceName(did);
            bound.Remove(did);
            // 名字本来就是这台设备的自动名：解绑后换到剩下的第一台，没剩下就留空
            if (IsAutoDeviceName(dv.Name, removedName))
                dv.Name = bound.Count == 0 ? "" : FirstRealDeviceName(bound);
            MarkPropsDirty();
            BuildProps();
            RenderCanvas();
            UpdateStatus($"已解绑「{DeviceDisplayName(dv)}」的 1 台真机");
        };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        grid.Children.Add(avatar);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        Grid.SetColumn(unbind, 2);
        grid.Children.Add(unbind);

        var row = new Border
        {
            MinHeight = 32,
            CornerRadius = new CornerRadius(9),
            Background = BrushOf("FieldBgBrush", "#07141728"),
            Padding = new Thickness(5, 4, 4, 4),
            Child = grid
        };
        row.PointerEntered += (_, _) => row.Background = BrushOf("FieldBgHoverBrush", "#0F141728");
        row.PointerExited += (_, _) => row.Background = BrushOf("FieldBgBrush", "#07141728");
        ToolTip.SetTip(row, real is null ? did : $"{real.Name} · {real.RoomName}");
        return row;
    }

    private Border DelButton(string text)
    {
        var border = new Border
        {
            Height = 26,
            CornerRadius = new CornerRadius(13),
            Background = BrushOf("DangerSoftBrush", "#1ADC2626"),
            BorderBrush = new SolidColorBrush(Color.Parse("#33DC2626")),
            BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.Hand),
            Padding = new Thickness(10, 0, 10, 0),
            Margin = new Thickness(0, 6, 0, 0)
        };
        border.Child = new TextBlock
        {
            Text = text,
            FontSize = 11,
            VerticalAlignment = VA.Center,
            HorizontalAlignment = HA.Center,
            Foreground = BrushOf("DangerBrush","#FF5A5A")
        };
        border.PointerEntered += (_, _) =>
            border.Background = new SolidColorBrush(Color.Parse("#26DC2626"));
        border.PointerExited += (_, _) =>
            border.Background = BrushOf("DangerSoftBrush", "#1ADC2626");
        return border;
    }

    /// <summary>属性面板里的浅色按钮：可用时能点，不可用时压暗。</summary>
    private Border SoftButton(string text, bool enabled)
    {
        var border = new Border
        {
            Height = 26,
            CornerRadius = new CornerRadius(8),
            Background = BrushOf("FieldBgBrush", "#00000000"),
            BorderBrush = BrushOf("LineBrush", "#22141728"),
            BorderThickness = new Thickness(1),
            Cursor = enabled ? new Cursor(StandardCursorType.Hand) : Cursor.Default,
            Opacity = enabled ? 1 : 0.55
        };
        border.Child = new TextBlock
        {
            Text = text,
            FontSize = 11,
            HorizontalAlignment = HA.Center,
            VerticalAlignment = VA.Center,
            Foreground = BrushOf(enabled ? "TextBrush" : "Text3Brush", enabled ? "#EEF1F6" : "#99A1B3")
        };
        return border;
    }

    /// <summary>
    /// 操作面板里的「同类同步」：一个开关 + 一个一键按钮。
    /// 大门、室内门、窗户各算一类，互不串台。
    /// </summary>
    private void AddOpeningSyncSection(FloorPlanDocument.OpeningDto op)
    {
        var category = op.ResolveCategory();
        var label = CategoryLabel(op);
        var others = _doc.Walls
            .SelectMany(w => w.Openings)
            .Count(o => !ReferenceEquals(o, op) && o.ResolveCategory() == category);

        ActionStack.Children.Add(new TextBlock
        {
            Text = "同类同步",
            Foreground = BrushOf("TextBrush", "#EEF1F6"),
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(0, 0, 0, 0)
        });

        var link = new CheckBox
        {
            Content = "改宽时自动同步到同类",
            IsChecked = _doc.LinkOpeningWidth,
            FontSize = 11
        };
        link.IsCheckedChanged += (_, _) =>
        {
            var want = link.IsChecked == true;
            if (want == _doc.LinkOpeningWidth) return;
            MarkPropsDirty();
            _doc.LinkOpeningWidth = want;
        };
        ActionStack.Children.Add(link);

        var canSync = others > 0;
        var sync = SoftButton(canSync ? $"一键同步到其他 {others} 个{label}" : $"平面里还没有其他{label}", canSync);
        if (canSync)
        {
            sync.PointerPressed += (_, _) =>
            {
                var n = SyncOpeningWidthToSameKind(op);
                BuildProps();
                RenderCanvas();
                UpdateStatus(n > 0 ? $"已把宽度同步到 {n} 个{label}" : $"其他{label}的宽度已经一致");
            };
        }

        ActionStack.Children.Add(sync);
    }

    /// <summary>
	/// 多选里按家具种类分组：同一类选中两件以上就能并为一组（或把几组并成一组）。
	/// 并组不改任何一件的造型，只打上同一个分组标记，原先各自的控制器并成一台
	/// （真机绑定取并集），这样洞洞板、一圈灯带这类摆了好几件的东西，控制器下拉里只剩一条。
	/// </summary>
	private void AddMergeFurnitureSection()
	{
		var groups = _selected
			.Where(s => s.Type == "furniture" && s.Index >= 0 && s.Index < _doc.Furniture.Count)
			.Select(s => _doc.Furniture[s.Index])
			.GroupBy(f => f.Kind, StringComparer.Ordinal)
			// 已经是同一组的选中项不用再合并；至少要跨两件 / 两组才给按钮
			.Where(g => g.Select(f =>
			{
				var gid = (f.GroupId ?? "").Trim();
				return gid.Length > 0 ? "g:" + gid : "f:" + f.Id;
			}).Distinct(StringComparer.Ordinal).Count() >= 2)
			.ToList();
		if (groups.Count == 0) return;

		PropsStack.Children.Add(new TextBlock
		{
			Text = "合并为组",
			FontSize = 11.5,
			FontWeight = FontWeight.SemiBold,
			Foreground = BrushOf("TextBrush", "#EEF1F6"),
			Margin = new Thickness(0, 4, 0, 0)
		});
		PropsStack.Children.Add(new TextBlock
		{
			Text = "同类选中两件以上可并为一组：各自造型不变，整组移动旋转，控制器与设备并到一处，撤销可还原。",
			FontSize = 9.5,
			TextWrapping = Avalonia.Media.TextWrapping.Wrap,
			Foreground = BrushOf("Text2Brush", "#99A1B3"),
			Margin = new Thickness(0, 2, 0, 4)
		});

		foreach (var group in groups)
		{
			var members = group.ToList();
			var name = FurnitureDisplayName(group.Key);
			var label = $"把 {members.Count} 件{name}合并为一组";
			var button = SoftButton(label, true);
			button.PointerPressed += (_, _) =>
			{
				PushHistory();
				var merged = _doc.MergeFurniture(members);
				if (merged is null) return;
				SelectFurnitureGroup(_doc.Furniture.IndexOf(merged));
				_nudgeSessionKey = null;
				BuildProps();
				RefreshObjectList();
				RenderCanvas();
				UpdateStatus($"已把 {members.Count} 件{name}合并为一组，造型不变");
			};
			PropsStack.Children.Add(button);
		}
	}

	/// <summary>多选时的属性面板：只给整组操作，不做单件尺寸那些会互相打架的字段。</summary>
	private void BuildMultiProps()
	{
		var group = SelectedFurnitureGroup();
		if (group is not null)
		{
			var name = FurnitureDisplayName(group.Value.Kind);
			PropsStack.Children.Add(new TextBlock
			{
				Text = $"{name}组 · {group.Value.Members.Count} 件",
				Foreground = BrushOf("TextBrush", "#EEF1F6"),
				FontSize = 12.5,
				FontWeight = FontWeight.SemiBold
			});
			PropsStack.Children.Add(new TextBlock
			{
				Text = "同组家具保持各自造型：拖任意一件整组移动，拖上方圆点整组旋转。",
				FontSize = 9.5,
				TextWrapping = Avalonia.Media.TextWrapping.Wrap,
				Foreground = BrushOf("Text2Brush", "#99A1B3"),
				Margin = new Thickness(0, 2, 0, 6)
			});

			var ungroup = SoftButton("解散这一组", true);
			ungroup.PointerPressed += (_, _) =>
			{
				PushHistory();
				_doc.UngroupFurniture(group.Value.Members[0]);
				_nudgeSessionKey = null;
				BuildProps();
				RefreshObjectList();
				RenderCanvas();
				UpdateStatus("已解散分组，现在可以单独调整每一件");
			};
			PropsStack.Children.Add(ungroup);
		}
		else
		{
			PropsStack.Children.Add(new TextBlock
			{
				Text = $"已选中 {_selected.Count} 项",
				Foreground = BrushOf("TextBrush", "#EEF1F6"),
				FontSize = 12.5,
				FontWeight = FontWeight.SemiBold
			});

			PropsStack.Children.Add(new TextBlock
			{
				Text = $"拖任意一项整组移动，拖上方圆点整组旋转。{PrimaryModifierName} / Shift 单击加减选，Del 一次删掉。",
				FontSize = 9.5,
				TextWrapping = Avalonia.Media.TextWrapping.Wrap,
				Foreground = BrushOf("Text2Brush", "#99A1B3"),
				Margin = new Thickness(0, 2, 0, 4)
			});
		}

		AddMergeFurnitureSection();

        var turnLeft = SoftButton("逆时针 90°", true);
        turnLeft.PointerPressed += (_, _) => RotateSelectionBy(-90);
        turnLeft.Margin = new Thickness(0, 0, 5, 0);
        var turnRight = SoftButton("顺时针 90°", true);
        turnRight.PointerPressed += (_, _) => RotateSelectionBy(90);
        PropsStack.Children.Add(new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Children = { turnLeft, turnRight }
        });

        var del = DelButton($"删除这 {_selected.Count} 项");
        del.PointerPressed += (_, _) =>
        {
            PushHistory();
            var removed = DeleteSelectedItems();
            ClearSelection();
            RefreshObjectList();
            RenderCanvas();
            UpdateStatus($"已删除 {removed} 项");
        };
        PropsStack.Children.Add(del);
    }

    /// <summary>
    /// 右侧属性 / 操作两张卡的滚动区上限：
    /// 总量 = 状态栏上方的整列高度（PropsColumn），两张卡的内容自然高度之和放得下就都展开，
    /// 放不下时属性卡最多 420，并给操作卡留出至少 132（放不下按钮时再按比例对半分），
    /// 剩下的各自滚动，保证底部按钮始终露在状态栏上方、点得到；任一张收起后只算标题行高度。
    /// </summary>
    private void UpdatePropsPanelLimits()
    {
        if (PropsScroller is null || ActionScroller is null || PropsColumn is null) return;
        var total = PropsColumn.Bounds.Height;
        if (total <= 0) return;

        const double CardChrome = 22; // 卡片上下 Padding(10) + 边框(1)
        const double Gap = 10;        // 两张卡之间的 RowSpacing
        const double HeaderGap = 7;   // 标题行与滚动区之间的 RowSpacing
        const double PropsMaxCap = 420;
        const double ActionMin = 132;

        static double HeaderHeight(Control header) => header.Bounds.Height > 0 ? header.Bounds.Height : 18;

        var propsExpanded = !_propsCollapsed;
        var actionVisible = PropsActionPanel.IsVisible;
        var actionExpanded = actionVisible && !_actionCollapsed;

        var propsChrome = CardChrome + HeaderHeight(PropsHeader) + (propsExpanded ? HeaderGap : 0);
        var actionChrome = actionVisible
            ? Gap + CardChrome + HeaderHeight(ActionHeader) + (actionExpanded ? HeaderGap : 0)
            : 0;
        var available = Math.Max(0, total - propsChrome - actionChrome);

        double propsLimit, actionLimit;
        if (propsExpanded && actionExpanded)
        {
            var propsDesired = PropsStack.DesiredSize.Height;
            var actionDesired = ActionStack.DesiredSize.Height;
            propsLimit = Math.Min(propsDesired, PropsMaxCap);
            actionLimit = actionDesired;
            if (propsLimit + actionLimit > available)
            {
                var reserveAction = Math.Min(actionDesired, ActionMin);
                if (available - reserveAction >= 120)
                {
                    propsLimit = Math.Min(propsLimit, available - reserveAction);
                    actionLimit = Math.Min(actionDesired, available - propsLimit);
                }
                else
                {
                    // 窗口极矮，两张卡都放不下各自的最小高度：按比例对半分，各自滚动
                    propsLimit = available * 0.45;
                    actionLimit = available - propsLimit;
                }
            }
        }
        else if (propsExpanded)
        {
            propsLimit = Math.Min(PropsStack.DesiredSize.Height, Math.Min(PropsMaxCap, available));
            actionLimit = 0;
        }
        else if (actionExpanded)
        {
            propsLimit = 0;
            actionLimit = Math.Min(ActionStack.DesiredSize.Height, available);
        }
        else
        {
            propsLimit = 0;
            actionLimit = 0;
        }

        propsLimit = Math.Max(0, propsLimit);
        actionLimit = Math.Max(0, actionLimit);
        if (Math.Abs(PropsScroller.MaxHeight - propsLimit) > 0.5) PropsScroller.MaxHeight = propsLimit;
        if (Math.Abs(ActionScroller.MaxHeight - actionLimit) > 0.5) ActionScroller.MaxHeight = actionLimit;
    }

    // ================= 右侧面板收起 / 展开 =================

    private bool _propsCollapsed;
    private bool _actionCollapsed;

    private void OnTogglePropsCollapse(object? s, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _propsCollapsed = !_propsCollapsed;
        ApplyPanelCollapseState();
    }

    private void OnToggleActionCollapse(object? s, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _actionCollapsed = !_actionCollapsed;
        ApplyPanelCollapseState();
    }

    private Control? _propsHeaderContent;
    private Control? _actionHeaderContent;

    /// <summary>把两张卡的标题从内容栈第一行拎到固定标题行里，右侧箭头才能收起 / 展开整张卡。
    /// 第一行不是纯文字（比如设备图标头部）时整块搬进标题行左侧，避免标题栏左上角空一块。</summary>
    private static void AdoptPanelTitle(StackPanel stack, Grid header, TextBlock title, ref Control? adopted)
    {
        if (adopted is not null)
        {
            header.Children.Remove(adopted);
            adopted = null;
        }
        title.IsVisible = true;
        if (stack.Children.Count > 0 && stack.Children[0] is Control first)
        {
            if (first is TextBlock text)
            {
                title.Text = text.Text ?? "";
                stack.Children.RemoveAt(0);
                return;
            }
            stack.Children.RemoveAt(0);
            title.Text = "";
            title.IsVisible = false;
            Grid.SetColumn(first, 0);
            first.VerticalAlignment = VA.Center;
            header.Children.Insert(0, first);
            adopted = first;
            return;
        }
        title.Text = "";
    }

    private void ApplyPanelCollapseState()
    {
        PropsScroller.IsVisible = !_propsCollapsed;
        ActionScroller.IsVisible = !_actionCollapsed;
        PropsCollapseIcon.Data = Geo(_propsCollapsed ? "FpChevronDown" : "FpChevronUp");
        ActionCollapseIcon.Data = Geo(_actionCollapsed ? "FpChevronDown" : "FpChevronUp");
        ToolTip.SetTip(PropsHeader, _propsCollapsed ? "展开属性面板" : "收起属性面板");
        ToolTip.SetTip(ActionHeader, _actionCollapsed ? "展开操作面板" : "收起操作面板");
        UpdatePropsPanelLimits();
    }

    private void BuildProps()
    {
        BuildPropsCore();
        AdoptPanelTitle(PropsStack, PropsHeader, PropsTitle, ref _propsHeaderContent);
        AdoptPanelTitle(ActionStack, ActionHeader, ActionTitle, ref _actionHeaderContent);
        ApplyPanelCollapseState();
    }

    private void BuildPropsCore()
    {
        _propsBaseline = _doc.ToJson();
        _propsDirty = false;
        PropsStack.Children.Clear();
        ActionStack.Children.Clear();
        PropsActionPanel.IsVisible = false;
        // 选中项可能已经不在列表里了（删除 / 撤销 / 分割后列表变短）：
        // 这时直接清掉选中，否则面板会变成一条只有背景的空白条
        if (_selection is { } staleSel && !SelectionAlive(staleSel)) _selection = null;
        if (_selected.Count > 1) PruneSelection();
        PropsColumn.IsVisible = _selected.Count > 0;
        if (_selected.Count > 1)
        {
            BuildMultiProps();
            return;
        }
        if (_selection is not { } sel) return;

        switch (sel.Type)
        {
            case "label" when sel.Index < _doc.RoomLabels.Count:
            {
                var label = _doc.RoomLabels[sel.Index];
                PropsStack.Children.Add(new TextBlock
                {
                    Text = "房间名",
                    Foreground = BrushOf("TextBrush", "#EEF1F6"),
                    FontSize = 12.5,
                    FontWeight = FontWeight.SemiBold
                });

                var text = new TextBox { Text = label.Text, Watermark = "例如：客厅" };
                text.TextChanged += (_, _) =>
                {
                    MarkPropsDirty();
                    label.Text = text.Text ?? "";
                    RenderCanvas();
                };
                PropsStack.Children.Add(Field("文字", text));

                PropsStack.Children.Add(new TextBlock
                {
                    Text = "只是平面图上的一段文字，不绑定房间、不分区；可以直接拖动位置，Delete 删除。",
                    Foreground = BrushOf("Text2Brush", "#99A1B3"),
                    FontSize = 11,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap
                });

                var del = DelButton("删除这个房间名");
                del.PointerPressed += (_, _) =>
                {
                    PushHistory();
                    _doc.RoomLabels.Remove(label);
                    ClearSelection();
                    RenderCanvas();
                    UpdateStatus("已删除房间名");
                };
                PropsStack.Children.Add(del);
                break;
            }
            case "area" when sel.Index < _doc.RoomAreas.Count:
            {
                var area = _doc.RoomAreas[sel.Index];
                var style = string.IsNullOrWhiteSpace(area.Name) ? null : _doc.EnsureRoomStyle(area.Name);
                var originalName = (area.Name ?? "").Trim();
                PropsStack.Children.Add(new TextBlock
                {
                    Text = "房间区域",
                    Foreground = BrushOf("TextBrush", "#EEF1F6"),
                    FontSize = 12.5,
                    FontWeight = FontWeight.SemiBold
                });

                var areaName = new TextBox { Text = area.Name, Watermark = "例如：客厅" };
                areaName.TextChanged += (_, _) =>
                {
                    MarkPropsDirty();
                    area.Name = areaName.Text ?? "";
                    RenderCanvas();
                };
                areaName.LostFocus += (_, _) =>
                {
                    var newName = (area.Name ?? "").Trim();
                    if (!string.Equals(originalName, newName, StringComparison.Ordinal))
                    {
                        var stillUsed = _doc.RoomAreas.Any(a => !ReferenceEquals(a, area)
                            && string.Equals((a.Name ?? "").Trim(), originalName, StringComparison.Ordinal));
                        if (!stillUsed) _doc.MoveRoomStyle(originalName, newName);
                        else if (newName.Length > 0) _doc.EnsureRoomStyle(newName);
                        originalName = newName;
                        if (newName.Length > 0) _roomAreaName = newName;
                        BuildRoomList();
                    }

                    var renamedIdx = _doc.RoomAreas.IndexOf(area);
                    if (renamedIdx < 0) return;
                    var focus = MergeSameRoomAreas(renamedIdx, out var mergedAny);
                    if (!mergedAny)
                    {
                        BuildProps();
                        return;
                    }
                    _selection = ("area", focus);
                    BuildProps();
                    RenderCanvas();
                    UpdateStatus("已自动合并同房间相邻的区域");
                };
                PropsStack.Children.Add(Field("所属房间", areaName));

                var displayName = new TextBox
                {
                    Text = style is null || string.Equals((style.DisplayName ?? "").Trim(), (area.Name ?? "").Trim(), StringComparison.Ordinal)
                        ? ""
                        : style.DisplayName,
                    Watermark = $"默认：{area.Name}"
                };
                displayName.TextChanged += (_, _) =>
                {
                    MarkPropsDirty();
                    var text = (displayName.Text ?? "").Trim();
                    var target = _doc.FindRoomStyle(area.Name) ?? _doc.EnsureRoomStyle(area.Name);
                    target.DisplayName = text.Length == 0 ? (area.Name ?? "").Trim() : text;
                    RenderCanvas();
                };
                PropsStack.Children.Add(Field("3D 显示名称", displayName));

                PropsStack.Children.Add(new TextBlock
                {
                    Text = $"{AreaAbs(area):0.0} ㎡ · 拖边 / 角可调整范围，3D 显示名称只影响模型文字",
                    Foreground = BrushOf("Text2Brush", "#99A1B3"),
                    FontSize = 11,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap
                });

                var delArea = DelButton("删除区域");
                delArea.PointerPressed += (_, _) =>
                {
                    PushHistory();
                    DeleteItem(sel);
                    ClearSelection();
                    RenderCanvas();
                    UpdateStatus("已删除房间区域");
                };
                PropsStack.Children.Add(delArea);
                break;
            }
            case "room" when sel.Index < _doc.Rooms.Count:
            {
                var room = _doc.Rooms[sel.Index];
                PropsStack.Children.Add(new TextBlock
                {
                    Text = "房间属性",
                    Foreground = BrushOf("TextBrush","#EEF1F6"),
                    FontSize = 12.5,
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
                    FontSize = 12.5,
                    FontWeight = FontWeight.SemiBold
                });

                PropsStack.Children.Add(new TextBlock
                {
                    Text = $"高度 {_wallHeight * 1000:0} mm（层高，全屋统一）",
                    Foreground = BrushOf("Text2Brush", "#99A1B3"),
                    FontSize = 11.5,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    Margin = new Thickness(0, -2, 0, 6)
                });
                PropsStack.Children.Add(new TextBlock
                {
                    Text = "编辑器里墙按单线绘制，厚度只在 3D 渲染时生效，不在这里调。",
                    Foreground = BrushOf("Text2Brush", "#99A1B3"),
                    FontSize = 11.5,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    Margin = new Thickness(0, -2, 0, 6)
                });
                PropsStack.Children.Add(new TextBlock
                {
                    Text = "按住墙身可整面平移，只会垂直于墙面移动，两头的墙跟着伸缩；也可以拖两端圆点拉长 / 缩短，拖到别的墙身上会自动吸附成 T 形接口，松手后交叉处自动合并。",
                    Foreground = BrushOf("Text2Brush", "#99A1B3"),
                    FontSize = 11.5,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    Margin = new Thickness(0, -2, 0, 8)
                });

                var startNum = Num(Math.Min(wall.From, wall.To) * 1000, -30000, 40000, 50, "0");
                startNum.ValueChanged += (_, _) => { MarkPropsDirty(); wall.From = (double)(startNum.Value ?? (decimal)(wall.From * 1000)) / 1000.0; RenderCanvas(); };
                PropsStack.Children.Add(Field(wall.AlongX ? "起点 X（毫米）" : "起点 Y（毫米）", startNum));

                var endNum = Num(Math.Max(wall.From, wall.To) * 1000, -30000, 40000, 50, "0");
                endNum.ValueChanged += (_, _) => { MarkPropsDirty(); wall.To = (double)(endNum.Value ?? (decimal)(wall.To * 1000)) / 1000.0; RenderCanvas(); };
                PropsStack.Children.Add(Field(wall.AlongX ? "终点 X（毫米）" : "终点 Y（毫米）", endNum));

                var atNum = Num(wall.At * 1000, -30000, 40000, 50, "0");
                atNum.ValueChanged += (_, _) =>
                {
                    MarkPropsDirty();
                    var next = (double)(atNum.Value ?? (decimal)(wall.At * 1000)) / 1000.0;
                    var old = wall.At;
                    wall.At = next;
                    if (Math.Abs(next - old) > 1e-4) PullFloorToWallLine(wall, old, next);
                    RenderCanvas();
                };
                PropsStack.Children.Add(Field(wall.AlongX ? "所在 Y 线（毫米）" : "所在 X 线（毫米）", atNum));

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

                // ---- 独立操作面板：整理合并和删除按钮不和坐标数值挤在同一张卡里 ----
                ActionStack.Children.Add(new TextBlock
                {
                    Text = "墙体操作",
                    Foreground = BrushOf("TextBrush", "#EEF1F6"),
                    FontSize = 12.5,
                    FontWeight = FontWeight.SemiBold
                });

                var mergeBtn = new Border
                {
                    Height = 26,
                    CornerRadius = new CornerRadius(8),
                    Background = BrushOf("FieldBgBrush", "#00000000"),
                    BorderBrush = BrushOf("LineBrush", "#22141728"),
                    BorderThickness = new Thickness(1),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Child = new TextBlock
                    {
                        Text = "整理交叉并合并相邻墙体",
                        FontSize = 11,
                        HorizontalAlignment = HA.Center,
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                        Foreground = BrushOf("Text2Brush", "#99A1B3")
                    }
                };
                mergeBtn.PointerPressed += (_, _) =>
                {
                    PushHistory();
                    var n = NormalizeWallNetwork();
                    ClearSelection();
                    RenderCanvas();
                    UpdateStatus(n > 0 ? $"已在交叉处切分 / 合并 {n} 段墙体" : "没有可合并或需要切分的墙体");
                };
                ActionStack.Children.Add(mergeBtn);

                var del = DelButton("删除墙体");
                del.PointerPressed += (_, _) =>
                {
                    PushHistory();
                    DeleteItem(sel);
                    ClearSelection();
                    RenderCanvas();
                    UpdateStatus("已删除墙体");
                };
                ActionStack.Children.Add(del);
                PropsActionPanel.IsVisible = true;
                break;
            }
            case "opening" when _selOpeningWall is { } ow && _selOpening is { } op:
            {
                var isWindow = string.Equals(op.Kind, "Window", StringComparison.OrdinalIgnoreCase);
                PropsStack.Children.Add(new TextBlock
                {
                    Text = isWindow ? "窗户属性" : "门属性",
                    Foreground = BrushOf("TextBrush","#EEF1F6"),
                    FontSize = 12.5,
                    FontWeight = FontWeight.SemiBold
                });

                if (isWindow)
                {
                    PropsStack.Children.Add(Field("窗型", WindowStylePicker(op)));

                    // 这扇窗在 3D 里挂不挂帘：默认勾上，取消就只剩窗洞
                    var curtainCheck = new CheckBox
                    {
                        Content = "默认带窗帘",
                        IsChecked = op.WantsCurtain,
                        FontSize = 11
                    };
                    curtainCheck.IsCheckedChanged += (_, _) =>
                    {
                        var want = curtainCheck.IsChecked == true;
                        if (want == op.WantsCurtain) return;
                        MarkPropsDirty();
                        op.HasCurtain = want;
                        RenderCanvas();
                        UpdateStatus(want ? "这扇窗会挂窗帘" : "这扇窗不挂窗帘");
                    };
                    PropsStack.Children.Add(curtainCheck);

                    // 帘布铺满整面墙：不勾只盖洞口加两侧余量，勾上就拉到墙两头
                    var fullWallCheck = new CheckBox
                    {
                        Content = "窗帘铺满整面墙",
                        IsChecked = op.WantsCurtainFullWall,
                        IsEnabled = op.WantsCurtain,
                        FontSize = 11
                    };
                    fullWallCheck.IsCheckedChanged += (_, _) =>
                    {
                        var want = fullWallCheck.IsChecked == true;
                        if (want == op.WantsCurtainFullWall) return;
                        MarkPropsDirty();
                        op.CurtainFullWall = want;
                        RenderCanvas();
                        UpdateStatus(want ? "窗帘拉满整面墙" : "窗帘只盖洞口");
                    };
                    curtainCheck.IsCheckedChanged += (_, _) =>
                        fullWallCheck.IsEnabled = curtainCheck.IsChecked == true;
                    PropsStack.Children.Add(fullWallCheck);
                }

                var wallLo = Math.Min(ow.From, ow.To);
                var wallHi = Math.Max(ow.From, ow.To);
                var currentWidth = Math.Abs(op.To - op.From);
                // 上限跟类别走（大门 1.2 / 室内门 1.0；窗户不限宽，最多做到墙长）；已经更宽的老洞口不被压回去
                var maxWidth = Math.Max(currentWidth,
                    Math.Min(MaxWidthFor(op), Math.Max(0.3, wallHi - wallLo - 0.1)));
                var widthNum = Num(currentWidth * 1000, 200, maxWidth * 1000, 50, "0");
                widthNum.ValueChanged += (_, _) =>
                {
                    var w = (double)(widthNum.Value ?? (decimal)(Math.Abs(op.To - op.From) * 1000)) / 1000.0;
                    MarkPropsDirty();
                    if (SetOpeningWidth(ow, op, w))
                    {
                        AfterOpeningEdited(op, widthChanged: true);
                        RenderCanvas();
                    }
                };
                PropsStack.Children.Add(Field($"宽度（毫米）· {CategoryLabel(op)}", widthNum));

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
                            Height = 24,
                            Padding = new Thickness(8, 0, 8, 0),
                            CornerRadius = new CornerRadius(12)
                        };
                        chip.Classes.Add("OptionChip");
                        if (on) chip.Classes.Add("on");
                        chip.Child = new TextBlock
                        {
                            Text = label,
                            FontSize = 10.5,
                            VerticalAlignment = VA.Center,
                            HorizontalAlignment = HA.Center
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
                        Text = "拖放门窗时方向会跟着鼠标走；在画布上拖洞内挪位置、拖两端改宽度。",
                        Foreground = BrushOf("Text2Brush", "#99A1B3"),
                        FontSize = 11.5,
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                        Margin = new Thickness(0, -2, 0, 4)
                    });
                }

                if (!isWindow)
                {
                    PropsStack.Children.Add(BuildDoorTonePicker(op));
                }

                // ---- 独立操作面板：同类同步和删除按钮不和尺寸、样式挤在同一张卡里 ----
                ActionStack.Children.Add(new TextBlock
                {
                    Text = "门窗操作",
                    Foreground = BrushOf("TextBrush", "#EEF1F6"),
                    FontSize = 12.5,
                    FontWeight = FontWeight.SemiBold
                });
                AddOpeningSyncSection(op);

                var del = DelButton(isWindow ? "删除窗户" : "删除门");
                del.PointerPressed += (_, _) =>
                {
                    PushHistory();
                    DeleteItem(sel);
                    ClearSelection();
                    RenderCanvas();
                    UpdateStatus(isWindow ? "已删除窗户" : "已删除门");
                };
                ActionStack.Children.Add(del);
                PropsActionPanel.IsVisible = true;
                break;
            }
            case "furniture" when sel.Index < _doc.Furniture.Count:
            {
                var f = _doc.Furniture[sel.Index];
                PropsStack.Children.Add(new TextBlock
                {
                    Text = $"家具 · {FurnitureDisplayName(f.Kind)}",
                    Foreground = BrushOf("TextBrush","#EEF1F6"),
                    FontSize = 12.5,
                    FontWeight = FontWeight.SemiBold
                });

                // 电视：先点常见英寸套 16:9 宽高，下面的宽 / 深 / 高仍可继续微调
                if (f.Kind == nameof(FurnitureKind.Tv))
                    PropsStack.Children.Add(BuildTvSizePicker(f));

                var w = Num(f.W * 1000, 50, 10000, 50, "0");
                var d = Num(f.D * 1000, 50, 10000, 50, "0");
                // 两个输入框互锁：开了「等比」就改一个另一个跟着走，锁用 _propSync 防回环
                void ApplySize(bool fromWidth)
                {
                    if (_propSync) return;
                    _propSync = true;
                    try
                    {
                        if (fromWidth)
                        {
                            var next = (double)(w.Value ?? (decimal)(f.W * 1000)) / 1000.0;
                            var k = f.W > 0.001 ? next / f.W : 1;
                            f.W = Math.Max(0.05, next);
                            if (_furnitureRatioLock && k > 0)
                            {
                                f.D = Math.Max(0.05, Math.Round(f.D * k, 3));
                                d.Value = (decimal)(f.D * 1000);
                            }
                        }
                        else
                        {
                            var next = (double)(d.Value ?? (decimal)(f.D * 1000)) / 1000.0;
                            var k = f.D > 0.001 ? next / f.D : 1;
                            f.D = Math.Max(0.05, next);
                            if (_furnitureRatioLock && k > 0)
                            {
                                f.W = Math.Max(0.05, Math.Round(f.W * k, 3));
                                w.Value = (decimal)(f.W * 1000);
                            }
                        }
                    }
                    finally
                    {
                        _propSync = false;
                    }
                    MarkPropsDirty();
                    RenderCanvas();
                }
                w.ValueChanged += (_, _) => ApplySize(fromWidth: true);
                d.ValueChanged += (_, _) => ApplySize(fromWidth: false);
                PropsStack.Children.Add(Field("宽 W（毫米）", w));
                PropsStack.Children.Add(Field("深 D（毫米）", d));

                // 等比锁：面板里改宽 / 深时另一边按同样倍率走；画布上按住 Shift 拖四角也是同比
                var ratioChip = new Border
                {
                    Height = 24,
                    Padding = new Thickness(9, 0, 9, 0),
                    CornerRadius = new CornerRadius(12),
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left
                };
                ratioChip.Classes.Add("OptionChip");
                if (_furnitureRatioLock) ratioChip.Classes.Add("on");
                ratioChip.Child = new TextBlock
                {
                    Text = "等比缩放",
                    FontSize = 10.5,
                    VerticalAlignment = VA.Center,
                    HorizontalAlignment = HA.Center
                };
                ratioChip.PointerPressed += (_, _) =>
                {
                    _furnitureRatioLock = !_furnitureRatioLock;
                    if (_furnitureRatioLock) ratioChip.Classes.Add("on");
                    else ratioChip.Classes.Remove("on");
                    UpdateStatus(_furnitureRatioLock ? "等比缩放：改宽 / 深另一边跟着变" : "自由缩放：宽、深各改各的");
                };
                PropsStack.Children.Add(new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    Spacing = 6,
                    Children = { ratioChip }
                });
                PropsStack.Children.Add(new TextBlock
                {
                    Text = "拖四角手柄改尺寸，按住 Shift 等比缩放。",
                    FontSize = 9.5,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    Foreground = BrushOf("Text2Brush", "#99A1B3"),
                    Margin = new Thickness(0, -4, 0, 2)
                });

                var h = Num(f.H * 1000, 0, 4000, 50, "0");
                h.ValueChanged += (_, _) => { MarkPropsDirty(); f.H = (double)(h.Value ?? (decimal)(f.H * 1000)) / 1000.0; };
                PropsStack.Children.Add(Field("高 H（毫米）", h));

                // ---- 角度：四个常用角度一键摆正，也可以直接敲度数 ----
                var angleRow = new Avalonia.Controls.Primitives.UniformGrid { Columns = 4 };
                foreach (var preset in new[] { 0.0, 90.0, 180.0, 270.0 })
                {
                    var on = Math.Abs(NormalizeAngle(f.Angle) - preset) < 0.5
                             || (preset == 0 && Math.Abs(NormalizeAngle(f.Angle) - 360) < 0.5);
                    var chip = new Border { Height = 26, CornerRadius = new CornerRadius(13), Margin = new Thickness(0, 0, 4, 0) };
                    chip.Classes.Add("OptionChip");
                    if (on) chip.Classes.Add("on");
                    chip.Child = new TextBlock
                    {
                        Text = $"{preset:0}°",
                        FontSize = 11,
                        HorizontalAlignment = HA.Center,
                        VerticalAlignment = VA.Center
                    };
                    var target = preset;
                    chip.PointerPressed += (_, _) =>
                    {
                        PushHistory();
                        f.Angle = target;
                        BuildProps();
                        RenderCanvas();
                    };
                    angleRow.Children.Add(chip);
                }
                PropsStack.Children.Add(Field("角度", angleRow));

                var angleNum = Num(NormalizeAngle(f.Angle), 0, 359.9, 5, "0.#");
                angleNum.ValueChanged += (_, _) =>
                {
                    f.Angle = NormalizeAngle((double)(angleNum.Value ?? 0));
                    MarkPropsDirty();
                    RenderCanvas();
                };
                PropsStack.Children.Add(Field("角度（度）", angleNum));
                PropsStack.Children.Add(new TextBlock
                {
                    Text = "拖选中框上方的圆点可以任意旋转，按住 Shift 吸附 15°。",
                    FontSize = 9.5,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    Foreground = BrushOf("Text2Brush", "#99A1B3"),
                    Margin = new Thickness(0, -4, 0, 2)
                });

                // ---- 橱柜：台面上放不放水槽 / 灶台，放在哪一处（吊柜没有台面，不显示） ----
                if (f.Kind is "KitchenCounter")
                    BuildCounterTopProps(f);

                if (IsFullHeightCabinet(f.Kind))
                {
                    var aligned = Math.Abs(f.H - _wallHeight) < 0.01;
                    PropsStack.Children.Add(new TextBlock
                    {
                        Text = aligned
                            ? $"到顶柜：高度跟层高走（{_wallHeight * 1000:0} mm）"
                            : $"到顶柜：层高 {_wallHeight * 1000:0} mm，当前高度和层高不一致",
                        Foreground = BrushOf("Text2Brush", "#99A1B3"),
                        FontSize = 11.5,
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                        Margin = new Thickness(0, -2, 0, 4)
                    });

                    if (!aligned)
                    {
                        var flush = new Border
                        {
                            Height = 24,
                            Padding = new Thickness(9, 0, 9, 0),
                            CornerRadius = new CornerRadius(8),
                            Background = BrushOf("FieldBgBrush", "#00000000"),
                            BorderBrush = BrushOf("LineBrush", "#22141728"),
                            BorderThickness = new Thickness(1),
                            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                            Cursor = new Cursor(StandardCursorType.Hand),
                            Child = new TextBlock
                            {
                                Text = "对齐层高",
                                FontSize = 10.5,
                                VerticalAlignment = VA.Center,
                                Foreground = BrushOf("TextBrush", "#EEF1F6")
                            }
                        };
                        flush.PointerPressed += (_, _) =>
                        {
                            PushHistory();
                            f.H = Math.Round(_wallHeight, 2);
                            f.Z = 0;
                            BuildProps();
                            RenderCanvas();
                            UpdateStatus($"柜子高度已对齐层高 {_wallHeight * 1000:0} mm");
                        };
                        PropsStack.Children.Add(flush);
                    }
                }
                var z = Num(f.Z * 1000, 0, 3000, 50, "0");
                z.ValueChanged += (_, _) => { MarkPropsDirty(); f.Z = (double)(z.Value ?? (decimal)(f.Z * 1000)) / 1000.0; };
                PropsStack.Children.Add(Field("离地 Z（毫米）", z));

                // ---- 独立操作面板：真机绑定、边框灯带、删除按钮不和尺寸外观挤在同一张卡里，
                // 单独落在右侧下面那张面板，数值再多也不会把绑定和删除挤到滚不出来。
                ActionStack.Children.Add(new TextBlock
                {
                    Text = "控制器与设备",
                    Foreground = BrushOf("TextBrush", "#EEF1F6"),
                    FontSize = 12.5,
                    FontWeight = FontWeight.SemiBold
                });

                // 灯具绑一台控制器：控制器开着，3D 里这件才发光
                if (IsBindableLamp(f.Kind))
                    ActionStack.Children.Add(BuildDeviceBindPicker(f));

                // 电脑主机：机箱灯能绑一台控制器，控制器开着灯才亮；不绑就是常亮
                if (f.Kind == nameof(FurnitureKind.PcCase))
                {
                    ActionStack.Children.Add(BuildDeviceBindPicker(f, "绑定控制器（开机亮灯）"));
                    ActionStack.Children.Add(new TextBlock
                    {
                        Text = "不绑就是常亮；绑了控制器，它开着机箱里的灯才亮。",
                        FontSize = 9.5,
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                        Foreground = BrushOf("Text2Brush", "#99A1B3"),
                        Margin = new Thickness(0, -4, 0, 2)
                    });
                }

                // 每件家具都能添加控制器（设备控制按钮）和设备：控制器挂在旁边，设备绑在控制器上
                ActionStack.Children.Add(BuildFurnitureControlCard(f));

                // 颜色、朝向这类附加选项也收进操作面板，不和尺寸数值挤在一起
                ActionStack.Children.Add(BuildFurnitureTonePicker(f));
                ActionStack.Children.Add(BuildOrientationPicker(f));

                // 洞洞板：板面颜色、边框灯带和灯带绑定进操作面板
                if (f.Kind == nameof(FurnitureKind.Pegboard))
                {
                    ActionStack.Children.Add(BuildBoardColorPicker(f));
                    ActionStack.Children.Add(BuildEdgeLightPicker(f));
                    if (f.EdgeLight)
                    {
                        ActionStack.Children.Add(BuildDeviceBindPicker(f));
                        ActionStack.Children.Add(new TextBlock
                        {
                            Text = "不绑就是常亮；绑了控制器，它开着这圈灯带才亮。",
                            FontSize = 9.5,
                            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                            Foreground = BrushOf("Text2Brush", "#99A1B3"),
                            Margin = new Thickness(0, -4, 0, 2)
                        });
                    }
                }

                if (IsSeatKind(f.Kind))
                {
                    PropsStack.Children.Add(BuildSeatPicker(f));
                }

                if (f.Kind == nameof(FurnitureKind.CeilingLamp))
                {
                    PropsStack.Children.Add(BuildLampShapePicker(f));
                }

                var del = DelButton("删除家具");
                del.PointerPressed += (_, _) =>
                {
                    PushHistory();
                    DeleteItem(sel);
                    ClearSelection();
                    RenderCanvas();
                    UpdateStatus("已删除家具");
                };
                ActionStack.Children.Add(del);
                PropsActionPanel.IsVisible = true;
                break;
            }
            case "device" when sel.Index < _doc.Devices.Count:
            {
                var dv = _doc.Devices[sel.Index];
                PropsStack.Children.Add(BuildDeviceHeader(
                    DeviceGlyph(dv.Icon), DeviceKindLabel(dv.Icon), RoomNameOf(dv.RoomId)));

                var name = new TextBox { Text = dv.Name, Watermark = "绑定设备后自动使用设备名称" };
                name.TextChanged += (_, _) => { MarkPropsDirty(); dv.Name = name.Text ?? ""; };
                PropsStack.Children.Add(Field("名称", name));

                var iconItems = DeviceItems.Where(i => !i.DoubleCurtain).ToArray();
                var icon = new ComboBox
                {
                    ItemsSource = iconItems.Select(i => i.Label).ToArray(),
                    SelectedIndex = Array.FindIndex(iconItems, i => i.Kind.ToString() == dv.Icon),
                    HorizontalAlignment = HA.Stretch
                };
                icon.SelectionChanged += (_, _) =>
                {
                    if (icon.SelectedIndex < 0 || icon.SelectedIndex >= iconItems.Length) return;
                    var oldKind = Enum.TryParse<DeviceIconKind>(dv.Icon, true, out var oldParsed)
                        ? oldParsed
                        : DeviceIconKind.Light;
                    var oldDefaultZ = DeviceZOf(oldKind);
                    // 没手动改过高度时跟着新类型的默认高度走；自定义过就保留原值
                    var followsDefault = Math.Abs(dv.Z - oldDefaultZ) < 0.0005;
                    var newKind = iconItems[icon.SelectedIndex].Kind;
                    MarkPropsDirty();
                    dv.Icon = newKind.ToString();
                    if (followsDefault) dv.Z = DeviceZOf(newKind);
                    if (dv.Icon == nameof(DeviceIconKind.Curtain) &&
                        (dv.CurtainLayers is null || dv.CurtainLayers.Count == 0))
                        dv.CurtainLayers = NewCurtainLayers(false);
                    BuildProps();
                    RenderCanvas();
                };
                PropsStack.Children.Add(Field("类型", icon));

                // ---- 显示高度：默认按控制器类型给一个安装高度，也可以手动自定义 ----
                var heightKind = Enum.TryParse<DeviceIconKind>(dv.Icon, true, out var parsedHeightKind)
                    ? parsedHeightKind
                    : DeviceIconKind.Light;
                var defaultZ = DeviceZOf(heightKind);
                var defaultMm = defaultZ * 1000;
                var heightNum = Num(dv.Z * 1000, 0, 4000, 50, "0");
                var heightHint = new TextBlock
                {
                    Foreground = BrushOf("Text2Brush", "#99A1B3"),
                    FontSize = 9.5,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    VerticalAlignment = VA.Center
                };
                var resetHeight = SoftButton("恢复默认", true);
                resetHeight.Padding = new Thickness(8, 0, 8, 0);
                resetHeight.Margin = new Thickness(6, 0, 0, 0);
                void RefreshHeightHint()
                {
                    var isDefault = Math.Abs(dv.Z - defaultZ) < 0.0005;
                    heightHint.Text = isDefault
                        ? $"默认高度 {defaultMm:0} 毫米"
                        : $"默认 {defaultMm:0} 毫米 · 当前已自定义";
                    resetHeight.IsVisible = !isDefault;
                }
                heightNum.ValueChanged += (_, _) =>
                {
                    var mm = (double)(heightNum.Value ?? (decimal)(dv.Z * 1000));
                    var next = Math.Round(mm / 1000.0, 3);
                    if (Math.Abs(next - dv.Z) < 0.0005)
                    {
                        RefreshHeightHint();
                        return;
                    }
                    MarkPropsDirty();
                    dv.Z = next;
                    RefreshHeightHint();
                    ScheduleLivePreview();
                };
                resetHeight.PointerPressed += (_, ev) =>
                {
                    ev.Handled = true;
                    if (Math.Abs(dv.Z - defaultZ) < 0.0005) return;
                    MarkPropsDirty();
                    dv.Z = defaultZ;
                    heightNum.Value = (decimal)defaultMm;
                    RefreshHeightHint();
                    ScheduleLivePreview();
                    UpdateStatus($"已恢复默认显示高度 {defaultMm:0} 毫米");
                };
                RefreshHeightHint();
                var heightRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                Grid.SetColumn(heightNum, 0);
                Grid.SetColumn(resetHeight, 1);
                heightRow.Children.Add(heightNum);
                heightRow.Children.Add(resetHeight);
                PropsStack.Children.Add(Field("显示高度（毫米）", heightRow));
                PropsStack.Children.Add(heightHint);

                // ---- 独立操作面板：挂靠家具 / 设备绑定和删除单独落在下面那张面板 ----
                ActionStack.Children.Add(new TextBlock
                {
                    Text = "控制器与操作",
                    Foreground = BrushOf("TextBrush", "#EEF1F6"),
                    FontSize = 12.5,
                    FontWeight = FontWeight.SemiBold
                });
                ActionStack.Children.Add(new TextBlock
                {
                    Text = "拖控制器上方的圆点到家具上即可绑定。",
                    FontSize = 9.5,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    Foreground = BrushOf("Text2Brush", "#99A1B3")
                });
                var hostRow = BuildControllerHostRow(dv);
                if (hostRow is not null)
                {
                    ActionStack.Children.Add(hostRow);
                    var unbind = SoftButton("解除绑定", true);
                    unbind.PointerPressed += (_, ev) =>
                    {
                        ev.Handled = true;
                        PushHistory();
                        _doc.UnbindController(dv);
                        MarkPropsDirty();
                        BuildProps();
                        RefreshObjectList();
                        RenderCanvas();
                        UpdateStatus("已解除控制器与家具的绑定");
                    };
                    ActionStack.Children.Add(unbind);
                }
                if (dv.Icon == nameof(DeviceIconKind.Curtain))
                {
                    ActionStack.Children.Add(BuildCurtainBindingCard(dv, sel.Index));
                }
                else
                {
                    // ---------- 设备绑定：点这个控制器时一起开关下面这些设备 ----------
                    ActionStack.Children.Add(BuildDeviceBindingCard(dv, sel.Index));
                }

                var del = DelButton("删除控制器");
                del.PointerPressed += (_, _) =>
                {
                    PushHistory();
                    DeleteItem(sel);
                    ClearSelection();
                    RenderCanvas();
                    UpdateStatus("已删除控制器");
                };
                ActionStack.Children.Add(del);
                PropsActionPanel.IsVisible = true;
                break;
            }
        }
    }

    // ================= 状态与预览 =================

    /// <summary>绑定候选：优先主界面实时设备，没接上时退回本地缓存。</summary>
    private IReadOnlyList<MijiaDevice> BindableDevices()
    {
        if (DeviceListProvider?.Invoke() is { Count: > 0 } live) return live;
        return DeviceCacheStore.Load() ?? new List<MijiaDevice>();
    }

    private MijiaDevice? FindBindableDevice(string did) =>
        BindableDevices().FirstOrDefault(d => string.Equals(d.Did, did, StringComparison.Ordinal));

    /// <summary>真实设备的显示名；did 找不到或没名字时返回空串。</summary>
    private string RealDeviceName(string? did)
    {
        if (string.IsNullOrWhiteSpace(did)) return "";
        return FindBindableDevice(did)?.Name?.Trim() ?? "";
    }

    /// <summary>从一组 did 里取第一个有名字的设备名，作为点位的默认名称。</summary>
    private string FirstRealDeviceName(IEnumerable<string> dids)
    {
        foreach (var did in dids)
        {
            var name = RealDeviceName(did);
            if (!string.IsNullOrWhiteSpace(name)) return name;
        }
        return "";
    }

    /// <summary>旧版按设备名自动起的点位名：设备名本身，或「设备名 2」这种副本后缀。</summary>
    private static bool IsAutoDeviceName(string? name, string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(deviceName)) return false;
        if (string.Equals(name, deviceName, StringComparison.Ordinal)) return true;
        if (!name.StartsWith(deviceName + " ", StringComparison.Ordinal)) return false;
        return int.TryParse(name[(deviceName.Length + 1)..], out _);
    }

    /// <summary>
    /// 旧版从设备库摆出来的点位会顺手带上代表设备的名字。现在没绑真机就先留空；
    /// 绑了真机但名字空着，就补上第一台绑定设备的名称。用户自己改过的名字不动。
    /// </summary>
    private bool NormalizeDeviceNames()
    {
        var catalog = BindableDevices();
        if (catalog.Count == 0) return false;

        string NameOf(string did) =>
            catalog.FirstOrDefault(d => string.Equals(d.Did, did, StringComparison.Ordinal))?.Name?.Trim() ?? "";

        var changed = false;
        foreach (var dv in _doc.Devices)
        {
            var bound = dv.BoundDids ?? new List<string>();
            var boundNames = bound.Select(NameOf).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();

            // 双层窗帘用「共同前缀 + 窗帘」，不能沿用第一台设备的「主卧布帘」
            if (dv.Icon == nameof(DeviceIconKind.Curtain) && dv.CurtainLayers is { Count: > 1 })
            {
                var before = dv.Name;
                AutoNameCurtain(dv);
                if (!string.Equals(before, dv.Name, StringComparison.Ordinal)) changed = true;
                continue;
            }

            if (string.IsNullOrWhiteSpace(dv.Name))
            {
                if (boundNames.Count == 0) continue;
                dv.Name = boundNames[0];
                changed = true;
                continue;
            }

            if (bound.Count > 0) continue;

            // 新版把来源 did 记在 SourceId；更早的版本直接把 did 当点位 Id
            var sourceDid = !string.IsNullOrWhiteSpace(dv.SourceId) ? dv.SourceId : dv.Id;
            var real = catalog.FirstOrDefault(d => string.Equals(d.Did, sourceDid, StringComparison.Ordinal));
            if (real is null || !IsAutoDeviceName(dv.Name, real.Name)) continue;

            dv.Name = "";
            changed = true;
        }

        return changed;
    }

    /// <summary>控制器在列表 / 状态提示里的名字：没绑设备就不显示名称，退回类型名（灯 / 空调…），统一带控制器后缀。</summary>
    private static string DeviceDisplayName(FloorPlanDocument.DeviceDto dv) =>
        WithControllerSuffix(dv.BoundDids is { Count: > 0 } && !string.IsNullOrWhiteSpace(dv.Name)
            ? dv.Name
            : DeviceKindLabel(dv.Icon));

    /// <summary>
    /// 打开设备选择窗（复用图1的通用弹窗）：确定后把勾选的 did 写回点位，空列表表示解绑。
    /// 双击设备点位和属性面板的「选择 / 管理绑定」走同一个入口。
    /// </summary>
    private async void OpenBindWindow(int index)
    {
        if (index < 0 || index >= _doc.Devices.Count) return;
        if (HostWindow is not { } host) return;

        try
        {
            var dv = _doc.Devices[index];

            // 窗帘走专用帘层绑定：一个点位对应一扇窗，布帘 / 纱帘各自绑电机，
            // 不能再用「多台设备同一个开关」的通用多选窗。
            if (dv.Icon == nameof(DeviceIconKind.Curtain))
            {
                _selection = ("device", index);
                BuildProps();
                RenderCanvas();
                UpdateStatus("在右侧「窗帘」卡片里分别绑定布帘 / 纱帘");
                return;
            }

            var current = dv.BoundDids ?? new List<string>();

            // 不按控制器类型筛选设备：账号里的所有真机都可选，房间按设备实际所在房间完整列出
            var candidates = BindableDevices();

            // 复用全局的设备选择弹窗（房间胶囊 + 搜索 + 卡片网格），只切到「多选真机」这一种用法
            var picker = new TargetPickerWindow();
            picker.ConfigureMultipleDevices(
                candidates,
                current,
                "点卡片勾选要绑定的真机，可多选",
                "不选任何设备直接确定 = 解绑全部；确定后回到编辑继续");
            picker.FitTo(host);

            await picker.ShowDialog(host);
            if (!picker.Confirmed) return;

            var next = picker.SelectedDids
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (next.Count == current.Count && next.SequenceEqual(current, StringComparer.Ordinal)) return;

            PushHistory();
            dv.BoundDids = next;

            // 名称默认跟着真机走：没名字就自动用第一台绑定的设备名；
            // 解绑全部、或从旧设备换绑到新设备时，如果眼下这个名字本来就是自动名，跟着清空 / 换成新设备名。
            // 用户自己改过的名字（不是任何设备名 / 设备名副本）保持不动。
            var oldNames = current.Select(RealDeviceName).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
            var sourceName = RealDeviceName(dv.SourceId);
            var nameWasAuto = oldNames.Any(n => IsAutoDeviceName(dv.Name, n)) ||
                              IsAutoDeviceName(dv.Name, sourceName);
            if (next.Count == 0)
            {
                if (nameWasAuto) dv.Name = "";
            }
            else
            {
                var boundName = FirstRealDeviceName(next);
                if ((string.IsNullOrWhiteSpace(dv.Name) || nameWasAuto) && !string.IsNullOrWhiteSpace(boundName))
                    dv.Name = boundName;
            }

            MarkPropsDirty();
            BuildProps();
            RenderCanvas();
            UpdateStatus(next.Count == 0
                ? $"「{DeviceDisplayName(dv)}」已解绑所有真机"
                : $"「{DeviceDisplayName(dv)}」已绑定 {next.Count} 台真机，预览里点它即可开关");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[FloorPlanEditor] 打开设备选择窗失败：{ex.Message}");
            UpdateStatus("打开设备选择窗失败，请稍后再试");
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
