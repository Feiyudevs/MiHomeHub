using System;
using System.Collections.Generic;
using SkiaSharp;

namespace MiHomeHub.FloorPlan;

/// <summary>
/// 一套户型场景的轻量数据。单位统一为米，坐标原点在户型左上角（屏幕上方）。
/// 3D 画布、户型编辑器与方案文件都围绕这份模型读写。
/// </summary>
public sealed class FloorPlanScene
{
    public string Name { get; init; } = "一居室";
    public string Subtitle { get; init; } = "46㎡";
    public double MinX { get; init; }
    public double MinY { get; init; }
    public double Width { get; init; } = 6.4;
    public double Depth { get; init; } = 5.0;
    public double WallHeight { get; init; } = 2.7;

    /// <summary>大面积户型用一张缓存磨砂底图，避免每面玻璃都做一次全屏模糊。</summary>
    public bool FastGlass { get; init; }

    /// <summary>
    /// 墙体模糊：旧方案文件里可能还存着这个值，读入时保留，3D 画布不再使用。
    /// </summary>
    public bool WallBlur { get; set; } = true;

    /// <summary>老方案的大门门扇开关：false 为浅色（白），true 为深色（黑）。新方案每扇门的颜色记在 OpeningSpec.Tone，这里只给没写 Tone 的旧数据兜底。</summary>
    public bool DarkMainDoor { get; set; }

    public List<RoomSpec> Rooms { get; } = new();

    /// <summary>纯文字房间名：只用于显示，不参与分区 / 地面 / 归属计算。</summary>
    public List<RoomLabelSpec> Labels { get; } = new();
    /// <summary>户型编辑器划出的房间区域（矩形，米），同一房间可有多块。</summary>
    public List<RoomAreaSpec> RoomAreas { get; } = new();
    /// <summary>房间样式：显示名称（3D 房间文字）与配色，按真实房间名对应。</summary>
    public List<RoomStyleSpec> RoomStyles { get; } = new();
    public List<WallSpec> Walls { get; } = new();
    public List<FurnitureSpec> Furniture { get; } = new();
    public List<DeviceSpec> Devices { get; } = new();
}

public readonly record struct Point2(double X, double Y);

public enum FloorPattern
{
    Wood,
    Tile,
    Carpet
}

public sealed record RoomLabelSpec(string Id, string Text, double X, double Y);
/// <summary>编辑器划出的房间区域：Points 是整体轮廓多边形（有它时优先用）；X/Y/W/H 是包围盒，兼容旧数据。</summary>
public sealed record RoomAreaSpec(string Id, string Name, double X, double Y, double W, double H, Point2[]? Points = null);
/// <summary>房间的展示样式：DisplayName 是 3D 模型上显示的文字（空 = 用真实房间名），Color 是分配到的颜色。</summary>
public sealed record RoomStyleSpec(string Name, string DisplayName, string Color);

public sealed record RoomSpec(
    string Id,
    string Name,
    Point2[] Polygon,
    SKColor FloorColor,
    FloorPattern Pattern,
    bool ShowLabel = true,
    double? LabelX = null,
    double? LabelY = null);

public enum WallMaterial
{
    Glass,
    Solid
}

public enum OpeningKind
{
    Door,
    Window,
    Passage
}

public sealed record OpeningSpec(
    double From,
    double To,
    double Sill,
    double Top,
    OpeningKind Kind,
    bool IsMainDoor = false,
    string? WindowStyle = null,
    bool? HasCurtain = null,
    bool? CurtainFullWall = null,
    string? Tone = null);

public sealed record WallSpec(
    bool AlongX,
    double At,
    double From,
    double To,
    double Thickness,
    double Height,
    WallMaterial Material,
    OpeningSpec[]? Openings = null)
{
    public IReadOnlyList<OpeningSpec> OpeningList => Openings ?? Array.Empty<OpeningSpec>();
}

public enum FurnitureKind
{
    Bed,
    Nightstand,
    Dresser,
    Wardrobe,
    Sofa,
    CoffeeTable,
    TvCabinet,
    Tv,
    Rug,
    DiningTable,
    Stool,
    Chair,
    KitchenCounter,
    Fridge,
    Toilet,
    Vanity,
    Mirror,
    Shower,
    WashingMachine,
    Desk,
    Monitor,
    Bookshelf,
    Plant,
    FloorLamp,
    TableLamp,
    PendantLamp,
    AirConditioner,
    AirConditionerFloor,
    Shelf,
    WallArt,
    Curtain,

    // ---------- 以下是后补的家具 / 家电 / 通用体块，全部追加在末尾，老方案里的枚举名照旧 ----------
    /// <summary>中岛台：厨房里独立摆的一块台面，可带吧凳。</summary>
    KitchenIsland,
    /// <summary>浴室柜：带台盆和抽屉的落地柜，和洗手台（只有台面 + 盆）分开。</summary>
    BathroomVanity,
    /// <summary>燃气热水器：壁挂箱体，底下两根水管。</summary>
    GasWaterHeater,
    /// <summary>电热水器：壁挂横桶。</summary>
    ElectricWaterHeater,
    /// <summary>吸油烟机：壁挂烟机 + 上方风管。</summary>
    RangeHood,
    /// <summary>空气净化器：落地小方桶，正面进风、顶面出风。</summary>
    AirPurifier,
    /// <summary>通用体块：矩形 / 圆柱 / 圆球 / 圆盘，缺模型时先摆个体量看比例。</summary>
    Box,
    Cylinder,
    Sphere,
    Disc,
    /// <summary>圆餐桌：圆形台面 + 中柱，带餐椅时绕桌沿摆四把。</summary>
    RoundDiningTable,
    /// <summary>吊柜：挂在高处的薄柜，和地柜台面分开摆。</summary>
    WallCabinet,
    /// <summary>镜柜：浴室柜台面上方的挂墙镜柜。</summary>
    MirrorCabinet,
    /// <summary>风管机 / 中央空调：嵌在吊顶里的长条机箱，底面出风。</summary>
    CeilingAc,
    /// <summary>灯带：线性灯，贴顶、贴柜底都行。</summary>
    LightStrip,
    /// <summary>洗烘套装：洗衣机和烘干机竖向叠放，一台占两格高度。</summary>
    WasherDryerStack,
    /// <summary>嵌入式洗碗机：塞进橱柜里，面板和柜门齐平。</summary>
    Dishwasher,
    /// <summary>桌面洗碗机：摆在台面上的小机器。</summary>
    CountertopDishwasher,
    /// <summary>蹲便器：贴地的蹲坑。</summary>
    SquatToilet,
    /// <summary>花洒：挂墙的淋浴花洒。</summary>
    ShowerHead,
    /// <summary>餐边柜：上柜 + 中间开放龛 + 下柜（带一摞抽屉），餐厅靠墙收纳。</summary>
    Sideboard,
    /// <summary>鞋柜：玄关靠墙的薄柜，柜体底下悬空一段放常穿鞋。</summary>
    ShoeCabinet,
    /// <summary>吸顶灯：贴顶安装的简约吸顶灯，圆形 / 方形两种造型，面板里切换。</summary>
    CeilingLamp,
    /// <summary>洞洞板：挂墙的穿孔薄板，孔里插挂钩；可选边框一圈灯带。</summary>
    Pegboard,
    /// <summary>扫地机基站：靠墙的底座 + 立柱，扫地机停在上面。</summary>
    RobotVacuum,
    /// <summary>电脑桌：可升降的办公桌，两副立柱腿、不带抽屉。</summary>
    ComputerDesk,
    /// <summary>懒人沙发：摊在地上的软豆袋，没有硬框架。</summary>
    BeanBag,
    /// <summary>电脑主机：双面玻璃的海景房机箱，里面一圈风扇灯，可绑设备点位开机亮灯。</summary>
    PcCase
}

public sealed record FurnitureSpec(
    FurnitureKind Kind,
    double X,
    double Y,
    double W,
    double D,
    double H,
    double Z = 0,
    SKColor? Color = null,
    double Rotation = 0,
    double Glow = 1,
    bool Flipped = false,
    /// <summary>岛台 / 餐桌要不要带凳子：false 时 3D 只出一张台面。</summary>
    bool WithSeats = true)
{
    /// <summary>家具在户型文档里的稳定 Id：控制器通过它挂靠到家具上。</summary>
    public string Id { get; init; } = "";

    /// <summary>绕自身中心额外旋转的角度（度，顺时针为正）：0 就是默认朝向。</summary>
    public double Angle { get; init; }

    /// <summary>水槽落在台面的哪一处：-1 没有，0 / 1 / 2 = 左 / 中 / 右。与灶台互斥。</summary>
    public int SinkAt { get; init; } = 1;

    /// <summary>灶台落在台面的哪一处：-1 没有，0 / 1 / 2 = 左 / 中 / 右。与水槽互斥。</summary>
    public int StoveAt { get; init; } = -1;

    /// <summary>绑定的主控制器 Id：灯具开着时 3D 里这一件才发光，空 = 不跟控制器走。</summary>
    public string DeviceId { get; init; } = "";

    /// <summary>洞洞板要不要沿板边做一圈灯带：只在洞洞板上有效，灯带同样可绑设备点位。</summary>
    public bool EdgeLight { get; init; }

    /// <summary>洞洞板板面颜色：false = 白色，true = 黑色。</summary>
    public bool DarkBoard { get; init; }

    /// <summary>吸顶灯造型：false = 圆形，true = 方形。只对吸顶灯有效。</summary>
    public bool SquareLamp { get; init; }

    /// <summary>家具配色：Brown / Black / White / Gray（缺省 = Gray）。</summary>
    public string Tone { get; init; } = "Gray";
}

public enum DeviceIconKind
{
    Light,
    Ac,
    Curtain,
    Camera,
    BathHeater,
    Fan,
    Switch,
    Speaker,
    Sensor,
    Vacuum,
    Appliance,

    // ---------- 后补的常用设备，一律追加在末尾，老方案里的枚举名照旧 ----------
    /// <summary>投影仪：吊装 / 摆在柜上的机器。</summary>
    Projector,
    /// <summary>投影幕布：挂在墙上的一块幕。</summary>
    Screen,
    /// <summary>电脑：台式机 / 迷你主机。</summary>
    Computer,
    /// <summary>电视：客厅、卧室的屏。</summary>
    Tv,
    /// <summary>空气净化器：落地机身 + 顶部出风。</summary>
    AirPurifier,
    /// <summary>插座：给普通家电供电的智能插座。</summary>
    Socket,
    /// <summary>热水器：挂墙横桶，快捷面板调水温 / 模式。</summary>
    WaterHeater,
    /// <summary>晾衣架：阳台顶上带升降电机的晾衣杆。</summary>
    Airer,
    /// <summary>洗衣机：落地滚筒机身。</summary>
    Washer,
    /// <summary>门锁：入户门上的智能锁，只读状态。</summary>
    Lock
}

/// <summary>窗帘的两种帘层：布帘（遮光）和纱帘（透光）。</summary>
public enum CurtainLayerRole
{
    Blackout,
    Sheer
}

/// <summary>窗帘电机指令，数值和米家 motor-control 一致。</summary>
public enum CurtainMotorAction
{
    Pause = 0,
    Open = 1,
    Close = 2
}

/// <summary>
/// 一台窗帘电机。did 是设备身份，siid 是同一台设备里的电机通道：
/// 0 表示按设备规格自动解析，普通单电机窗帘就是 siid=2。
/// </summary>
public readonly record struct CurtainMotorRef(string Did, int Siid)
{
    public string Key => Siid > 0 ? $"{Did}#{Siid}" : Did;
}

/// <summary>一个帘层的运行时状态：绑了哪些电机、当前开合度。</summary>
public sealed class CurtainLayerSpec
{
    public CurtainLayerRole Role { get; init; }
    public List<CurtainMotorRef> Motors { get; } = new();

    /// <summary>开合度 0–100：0 全合、100 全开。渲染读这个值，动画期间逐帧变化。</summary>
    public int OpenPercent { get; set; }
    public bool IsOpen { get; set; }

    private int _targetPercent = -1;
    /// <summary>目标开合度：真机回读或用户指令先落在这里，OpenPercent 再追过去。</summary>
    public int TargetPercent
    {
        get => _targetPercent < 0 ? OpenPercent : _targetPercent;
        set
        {
            var next = Math.Clamp(value, 0, 100);
            if (_targetPercent == next) return;
            _targetPercent = next;
            // 目标变了，下一次动画从当前画面重新起算
            AnimationStartMs = 0;
        }
    }

    /// <summary>本地动画起点 / 起始时刻，用于按真实时间做 6 秒开合。</summary>
    public double AnimationFromPercent { get; set; }
    public long AnimationStartMs { get; set; }

    /// <summary>刚下发开 / 关时的本机状态：用它识别云端还没跟上的旧位置。</summary>
    public int CommandStartPercent { get; set; }
    public int CommandTarget { get; set; } = -1;
    public long CommandStartedMs { get; set; }
    public long CommandUntilMs { get; set; }

    /// <summary>暂停后的短期保护：旧的开 / 关回包晚到时，不要把暂停画面重新拉走。</summary>
    public long PauseHoldUntilMs { get; set; }

    public bool HasMotors => Motors.Count > 0;
}

public sealed class DeviceSpec
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public DeviceIconKind Icon { get; init; }
    public double X { get; init; }
    public double Y { get; init; }
    public double Z { get; init; }
    public string RoomId { get; init; } = "";
    public bool IsOn { get; set; }

    /// <summary>
    /// 窗帘点位的帘层。非窗帘点位为空；单层窗帘只有一层，可以是布帘也可以是纱帘，
    /// 双层窗帘按 Blackout + Sheer 两层各自绑定电机、各自开合。
    /// </summary>
    public List<CurtainLayerSpec> CurtainLayers { get; init; } = new();

    public CurtainLayerSpec? FindCurtainLayer(CurtainLayerRole role) =>
        CurtainLayers.FirstOrDefault(l => l.Role == role);

    public bool IsLayeredCurtain => Icon == DeviceIconKind.Curtain && CurtainLayers.Count > 1;

    public IEnumerable<CurtainMotorRef> AllCurtainMotors =>
        CurtainLayers.SelectMany(l => l.Motors);

    /// <summary>
    /// 这个控制器绑定的真实设备 did，可多台：预览里点一下圆点，绑定的设备一起开 / 关。
    /// 只是在平面上摆个通用图标、还没绑真机时为空。
    /// </summary>
    public List<string> BoundDids { get; init; } = new();

    /// <summary>控制器挂靠的家具 Id（家具旁边的设备控制按钮）；空 = 独立控制器。</summary>
    public string HostFurnitureId { get; init; } = "";

    /// <summary>快捷面板自定义控件；空 = 按绑定设备的品类自动铺默认面板。</summary>
    public List<FloorPlanDocument.DevicePanelItem> PanelItems { get; init; } = new();
}

/// <summary>
/// 最小一居室样张：约 6.4m x 5.0m，卧室 / 卫生间 / 书房 / 客厅 / 餐厨。
/// 墙体全部做成磨砂玻璃，近侧用 0.45m 矮玻璃栏板，保证能看进去。
/// </summary>
public static partial class FloorPlanSamples
{
    public static FloorPlanScene CreateOneBedroom()
    {
        var scene = new FloorPlanScene
        {
            Name = "一居室",
            Width = 6.4,
            Depth = 5.0,
            WallHeight = 2.7
        };

        // ---------- 房间 ----------
        scene.Rooms.Add(new RoomSpec(
            "bedroom", "卧室",
            Rect(0.15, 0.15, 3.20, 2.60),
            C(0xBCC4CF), FloorPattern.Wood));

        scene.Rooms.Add(new RoomSpec(
            "bath", "卫生间",
            Rect(3.36, 0.15, 5.00, 2.60),
            C(0xAAB7BD), FloorPattern.Tile));

        scene.Rooms.Add(new RoomSpec(
            "study", "书房",
            Rect(5.16, 0.15, 6.25, 2.60),
            C(0xB9C1CC), FloorPattern.Wood));

        scene.Rooms.Add(new RoomSpec(
            "living", "客厅",
            Rect(0.15, 2.76, 3.50, 4.85),
            C(0xC2C9D2), FloorPattern.Wood));

        scene.Rooms.Add(new RoomSpec(
            "kitchen", "餐厨",
            Rect(3.66, 2.76, 6.25, 4.85),
            C(0xB2C0C0), FloorPattern.Tile));

        // ---------- 墙体 ----------
        // 远端两面全高玻璃墙
        scene.Walls.Add(new WallSpec(true, 0.15, 0.15, 6.25, 0.12, 2.70, WallMaterial.Glass));
        scene.Walls.Add(new WallSpec(false, 0.15, 0.15, 4.85, 0.12, 2.70, WallMaterial.Glass));

        // 右后侧全高玻璃，右前侧做矮栏板，把餐厨打开
        scene.Walls.Add(new WallSpec(false, 6.25, 0.15, 2.60, 0.12, 2.70, WallMaterial.Glass));
        scene.Walls.Add(new WallSpec(false, 6.25, 2.76, 4.85, 0.12, 0.45, WallMaterial.Glass));

        // 近侧整条 0.45m 矮玻璃栏板
        scene.Walls.Add(new WallSpec(true, 4.85, 0.15, 6.25, 0.12, 0.45, WallMaterial.Glass));

        // 卧室/卫生间/书房 与 客厅/餐厨 之间的主角磨砂玻璃隔断
        scene.Walls.Add(new WallSpec(true, 2.68, 0.15, 6.25, 0.08, 2.70, WallMaterial.Glass, new[]
        {
            new OpeningSpec(2.45, 3.15, 0, 2.10, OpeningKind.Door),
            new OpeningSpec(3.55, 4.25, 0, 2.10, OpeningKind.Door),
            new OpeningSpec(5.35, 6.10, 0, 2.10, OpeningKind.Door)
        }));

        // 卧室/卫生间、卫生间/书房之间的玻璃隔断
        scene.Walls.Add(new WallSpec(false, 3.28, 0.15, 2.60, 0.08, 2.70, WallMaterial.Glass));
        scene.Walls.Add(new WallSpec(false, 5.08, 0.15, 2.60, 0.08, 2.70, WallMaterial.Glass));

        // 客厅/餐厨之间的矮玻璃隔断，中间留过道
        scene.Walls.Add(new WallSpec(false, 3.58, 2.76, 3.20, 0.08, 0.90, WallMaterial.Glass));
        scene.Walls.Add(new WallSpec(false, 3.58, 4.35, 4.85, 0.08, 0.90, WallMaterial.Glass));

        // ---------- 家具 ----------
        // 卧室
        F(scene, FurnitureKind.Rug, 0.45, 0.90, 2.45, 1.55, 0.01, color: C(0x8B7A66));
        F(scene, FurnitureKind.Bed, 0.95, 0.30, 1.45, 1.95, 0.55, color: C(0x8B6B4F));
        F(scene, FurnitureKind.Nightstand, 0.50, 0.35, 0.38, 0.38, 0.50, color: C(0x8E6E50));
        F(scene, FurnitureKind.Nightstand, 2.45, 0.35, 0.38, 0.38, 0.50, color: C(0x8E6E50));
        F(scene, FurnitureKind.TableLamp, 0.62, 0.48, 0.16, 0.16, 0.30, 0.54, C(0xC9A46A));
        F(scene, FurnitureKind.Dresser, 0.25, 1.35, 0.50, 1.00, 0.80, color: C(0x9A7A5A));
        F(scene, FurnitureKind.PendantLamp, 1.67, 1.28, 0.36, 0.36, 0.18, 2.35, C(0x2B2E33));

        // 卫生间
        F(scene, FurnitureKind.Toilet, 3.50, 0.30, 0.42, 0.62, 0.72, color: C(0xE4E6E4));
        F(scene, FurnitureKind.Vanity, 4.35, 0.30, 0.60, 0.50, 0.82, color: C(0xE4E6E4));
        F(scene, FurnitureKind.WashingMachine, 4.45, 1.30, 0.50, 0.55, 0.85, color: C(0xD7D9D6));
        F(scene, FurnitureKind.PendantLamp, 4.10, 1.20, 0.32, 0.32, 0.16, 2.35, C(0x2B2E33));

        // 书房
        F(scene, FurnitureKind.Desk, 5.30, 0.30, 0.85, 0.55, 0.74, color: C(0x8A6748));
        F(scene, FurnitureKind.Monitor, 5.42, 0.42, 0.50, 0.05, 0.38, 0.74, C(0x1D2126));
        F(scene, FurnitureKind.Chair, 5.55, 1.00, 0.42, 0.42, 0.48, color: C(0x5E5F5A));
        F(scene, FurnitureKind.Bookshelf, 5.18, 1.35, 0.32, 1.10, 2.10, color: C(0x7A5C44));
        F(scene, FurnitureKind.TableLamp, 5.95, 0.55, 0.14, 0.14, 0.30, 0.74, C(0xC9A46A));
        F(scene, FurnitureKind.PendantLamp, 5.65, 1.20, 0.30, 0.30, 0.15, 2.35, C(0x2B2E33));

        // 客厅
        F(scene, FurnitureKind.Rug, 1.00, 2.95, 2.30, 1.75, 0.01, color: C(0x8D7C68));
        F(scene, FurnitureKind.Sofa, 1.30, 4.00, 1.80, 0.82, 0.78, color: C(0x8C8F86));
        F(scene, FurnitureKind.CoffeeTable, 1.85, 3.25, 0.95, 0.55, 0.38, color: C(0x7A5C44));
        F(scene, FurnitureKind.TvCabinet, 0.45, 2.80, 1.45, 0.35, 0.38, color: C(0x6E523C));
        F(scene, FurnitureKind.Tv, 0.60, 2.73, 1.10, 0.05, 0.62, 1.15, C(0x1A1D22));
        F(scene, FurnitureKind.FloorLamp, 0.45, 4.45, 0.30, 0.30, 1.55, color: C(0x2B2E33));
        F(scene, FurnitureKind.AirConditioner, 2.55, 2.72, 0.80, 0.18, 0.28, 2.25, C(0xE5E7E5));
        F(scene, FurnitureKind.PendantLamp, 2.15, 3.55, 0.36, 0.36, 0.18, 2.35, C(0x2B2E33));

        // 餐厨
        F(scene, FurnitureKind.KitchenCounter, 3.85, 2.80, 1.75, 0.55, 0.90, color: C(0xB9B3A6));
        F(scene, FurnitureKind.Fridge, 5.70, 2.80, 0.50, 0.60, 1.75, color: C(0xD7D9D6));
        F(scene, FurnitureKind.DiningTable, 4.30, 3.55, 1.00, 0.70, 0.74, color: C(0x8A6748));
        F(scene, FurnitureKind.Stool, 3.95, 3.70, 0.38, 0.38, 0.45, color: C(0x6F523A));
        F(scene, FurnitureKind.Stool, 5.35, 3.70, 0.38, 0.38, 0.45, color: C(0x6F523A));
        F(scene, FurnitureKind.PendantLamp, 4.80, 3.90, 0.34, 0.34, 0.17, 2.35, C(0x2B2E33));

        // ---------- 设备标记 ----------
        scene.Devices.Add(new DeviceSpec
        {
            Id = "living_light", Name = "客厅灯", Icon = DeviceIconKind.Light,
            X = 2.15, Y = 3.55, Z = 2.42, RoomId = "living", IsOn = true
        });
        scene.Devices.Add(new DeviceSpec
        {
            Id = "bed_light", Name = "卧室灯", Icon = DeviceIconKind.Light,
            X = 1.67, Y = 1.28, Z = 2.42, RoomId = "bedroom", IsOn = true
        });
        scene.Devices.Add(new DeviceSpec
        {
            Id = "kitchen_light", Name = "餐厨灯", Icon = DeviceIconKind.Light,
            X = 4.80, Y = 3.90, Z = 2.42, RoomId = "kitchen", IsOn = true
        });
        scene.Devices.Add(new DeviceSpec
        {
            Id = "living_ac", Name = "客厅空调", Icon = DeviceIconKind.Ac,
            X = 2.55, Y = 2.82, Z = 2.35, RoomId = "living", IsOn = false
        });
        scene.Devices.Add(new DeviceSpec
        {
            Id = "bed_curtain", Name = "卧室窗帘", Icon = DeviceIconKind.Curtain,
            X = 1.00, Y = 0.30, Z = 1.90, RoomId = "bedroom", IsOn = true
        });
        scene.Devices.Add(new DeviceSpec
        {
            Id = "living_camera", Name = "客厅摄像头", Icon = DeviceIconKind.Camera,
            X = 3.30, Y = 4.60, Z = 2.25, RoomId = "living", IsOn = true
        });

        return scene;
    }

    private static void F(
        FloorPlanScene scene,
        FurnitureKind kind,
        double x,
        double y,
        double w,
        double d,
        double h,
        double z = 0,
        SKColor? color = null,
        bool flipped = false,
        int sinkAt = 1,
        int stoveAt = -1)
    {
        scene.Furniture.Add(new FurnitureSpec(kind, x, y, w, d, h, z, color, Flipped: flipped)
        {
            SinkAt = sinkAt,
            StoveAt = stoveAt
        });
    }

    private static Point2[] Rect(double x0, double y0, double x1, double y1) =>
        new[]
        {
            new Point2(x0, y0),
            new Point2(x1, y0),
            new Point2(x1, y1),
            new Point2(x0, y1)
        };

    private static SKColor C(uint rgb) =>
        new((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
}
