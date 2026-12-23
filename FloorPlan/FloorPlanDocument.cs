// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiHomeHub.Services;
using SkiaSharp;

namespace MiHomeHub.FloorPlan;

/// <summary>
/// 户型文档：FloorPlanScene 的可持久化形态，支持保存为 JSON、
/// 从内置样张生成以及描图底图信息记录。编辑器直接读写本模型。
/// </summary>
public sealed class FloorPlanDocument
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;

    public string Name { get; set; } = "我的户型";
    public string Subtitle { get; set; } = "";

    /// <summary>户型边界（米）。决定 3D 视野与底座范围。</summary>
    public double MinX { get; set; }
    public double MinY { get; set; }
    public double Width { get; set; } = 8;
    public double Depth { get; set; } = 8;
    public double WallHeight { get; set; } = 2.7;
    public bool FastGlass { get; set; } = true;

    /// <summary>旧方案文件里的磨砂开关：读入时保留，3D 画布不再使用。</summary>
    public bool WallBlur { get; set; } = true;

    /// <summary>老方案的大门门扇开关：false 浅色（白），true 深色（黑）。新方案每扇门自己的颜色记在 OpeningDto.Tone，这里只给没写 Tone 的旧数据兜底。</summary>
    public bool DarkMainDoor { get; set; }

    /// <summary>改一扇门窗的宽度时，自动把同样的宽度同步到其他同类（大门 / 室内门 / 窗户各算一类）。</summary>
    public bool LinkOpeningWidth { get; set; }

    /// <summary>描图底图：相对路径或绝对路径，绘制在户型之下。</summary>
    public string? BaseImage { get; set; }
    /// <summary>没设自己的底图时，沿用最近一次选过的那张图：记住上次选择，不用每次手动挑。</summary>
    public bool UseRecentBaseImage { get; set; } = true;
    public double BaseImageOpacity { get; set; } = 0.45;
    /// <summary>底图是否显示：关掉只是隐藏，图和校准都还留着，随时能再打开。</summary>
    public bool BaseImageVisible { get; set; } = true;
    public double BaseImageScale { get; set; } = 1;
    /// <summary>底图旋转角度（度，顺时针为正），绕图片中心转，不影响已经描好的墙和家具。</summary>
    public double BaseImageRotation { get; set; }
    public double BaseImageOffsetX { get; set; }
    public double BaseImageOffsetY { get; set; }

    public List<RoomDto> Rooms { get; set; } = new();
    public List<WallDto> Walls { get; set; } = new();
    public List<FurnitureDto> Furniture { get; set; } = new();
    public List<DeviceDto> Devices { get; set; } = new();

    /// <summary>纯文字房间名（自由摆放，不参与任何分房间 / 区域归属）。</summary>
    public List<RoomLabelDto> RoomLabels { get; set; } = new();

    /// <summary>
    /// 房间区域：用矩形划出哪块地面属于哪个账号房间（可多块拼不规则形状）。
    /// 开放式客餐厅 / 厨房没有墙分隔时，3D 靠它判断哪里是哪个房间。
    /// </summary>
    public List<RoomAreaDto> RoomAreas { get; set; } = new();

    /// <summary>每个房间一条：3D 模型上显示的名称与平面图配色，按真实房间名对应。</summary>
    public List<RoomStyleDto> RoomStyles { get; set; } = new();

    public sealed class PointDto
    {
        public double X { get; set; }
        public double Y { get; set; }

        public PointDto() { }
        public PointDto(double x, double y) { X = x; Y = y; }
    }

    public sealed class RoomDto
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public List<PointDto> Polygon { get; set; } = new();
        public string? FloorColor { get; set; }
        public string Pattern { get; set; } = "Wood";
        public bool ShowLabel { get; set; } = true;

        /// <summary>房间名在平面上的落点（米）。空 = 自动落在区域重心；从左侧拖进来时按落点记。</summary>
        public double? LabelX { get; set; }
        public double? LabelY { get; set; }
    }

    public sealed class OpeningDto
    {
        /// <summary>大类：大门。</summary>
        public const string CategoryMainDoor = "MainDoor";
        /// <summary>大类：室内门（和大门各算一类，互不同步）。</summary>
        public const string CategoryInnerDoor = "InnerDoor";
        /// <summary>大类：窗户。</summary>
        public const string CategoryWindow = "Window";

        public double From { get; set; }
        public double To { get; set; }
        public double Sill { get; set; }
        public double Top { get; set; }
        public string Kind { get; set; } = "Door";
        /// <summary>门扇合页是否在洞口靠 To 的一端；false 表示合页在 From 端。</summary>
        public bool HingeAtEnd { get; set; }
        /// <summary>门扇朝墙的哪一侧开：+1 为墙法线正方向，-1 为反向。</summary>
        public int Side { get; set; } = 1;

        /// <summary>窗型：普通窗（窗台抬高一截）。</summary>
        public const string WindowStyleNormal = "Normal";
        /// <summary>窗型：落地窗（窗台到地）。</summary>
        public const string WindowStyleFloor = "Floor";
        /// <summary>窗型：飘窗（窗台往墙外挑出一段）。</summary>
        public const string WindowStyleBay = "Bay";

        /// <summary>飘窗往墙外挑出的深度（米）：2D 平面与 3D 墙体共用这一个值。</summary>
        public const double BayDepth = 0.55;

        /// <summary>窗型：Normal / Floor / Bay。门忽略这一项，老文件没有它时按窗台标高回推。</summary>
        public string? WindowStyle { get; set; }

        /// <summary>门窗大类：大门 / 室内门 / 窗户。老文件没有这一项，读档时按 Kind 与顶标高补上。</summary>
        public string? Category { get; set; }

        /// <summary>
        /// 这扇窗默认带不带窗帘：null = 老方案没写过，按带帘处理。
        /// 关掉后 3D 里这扇窗就不挂帘布，也不再找窗边的窗帘点位。
        /// </summary>
        public bool? HasCurtain { get; set; }

        /// <summary>窗帘是否铺满整面墙：null = 老方案没写过，按只盖洞口处理。</summary>
        public bool? CurtainFullWall { get; set; }

        /// <summary>3D 门扇配色：Brown / Black / White / Gray；空 = 老方案没选过，按大门开关与默认白色回退。窗户忽略。</summary>
        public string? Tone { get; set; }

        /// <summary>取这扇门的 3D 门扇配色：新字段优先；老方案的大门沿用 DarkMainDoor，其余默认白色。</summary>
        public string ResolveDoorTone(bool darkMainDoor = false)
        {
            var t = (Tone ?? "").Trim().ToLowerInvariant();
            var tone = t switch
            {
                "brown" => "Brown",
                "black" => "Black",
                "white" => "White",
                "gray" => "Gray",
                _ => null
            };
            if (tone is not null) return tone;
            return darkMainDoor && ResolveCategory() == CategoryMainDoor ? "Black" : "White";
        }

        /// <summary>这扇窗要不要挂帘：没选过的一律算要。</summary>
        [JsonIgnore]
        public bool WantsCurtain => HasCurtain ?? true;

        /// <summary>窗帘是否铺满整面墙：没选过一律按不铺整面墙。</summary>
        [JsonIgnore]
        public bool WantsCurtainFullWall => CurtainFullWall ?? false;

        /// <summary>取门窗大类；落盘时没写 Category 的老方案在这里回推，大门与室内门不会混为一类。</summary>
        public string ResolveCategory()
        {
            var c = Category;
            if (!string.IsNullOrWhiteSpace(c))
            {
                if (c.Equals(CategoryMainDoor, StringComparison.OrdinalIgnoreCase)) return CategoryMainDoor;
                if (c.Equals(CategoryInnerDoor, StringComparison.OrdinalIgnoreCase)) return CategoryInnerDoor;
                if (c.Equals(CategoryWindow, StringComparison.OrdinalIgnoreCase)) return CategoryWindow;
            }

            if (string.Equals(Kind, "Window", StringComparison.OrdinalIgnoreCase)) return CategoryWindow;
            // 早期只有 Kind=Door：大门顶标高 2.10，室内门 2.05，按这条线区分
            return Top >= 2.08 ? CategoryMainDoor : CategoryInnerDoor;
        }

        /// <summary>取窗型；老方案没写过这一项时按窗台标高回推——压到地的就是落地窗。</summary>
        public string ResolveWindowStyle()
        {
            var style = WindowStyle?.Trim().ToLowerInvariant();
            if (style == "bay") return WindowStyleBay;
            if (style == "floor") return WindowStyleFloor;
            if (style == "normal") return WindowStyleNormal;
            return Sill <= 0.02 ? WindowStyleFloor : WindowStyleNormal;
        }
    }

    public sealed class WallDto
    {
        public bool AlongX { get; set; }
        public double At { get; set; }
        public double From { get; set; }
        public double To { get; set; }
        public double Thickness { get; set; } = 0.08;
        public double Height { get; set; } = 2.7;
        public string Material { get; set; } = "Glass";
        public List<OpeningDto> Openings { get; set; } = new();
    }

    public sealed class FurnitureDto
    {
        /// <summary>家具的稳定 Id：控制器通过它挂靠到具体家具上，复制 / 移动时保持不变。</summary>
        public string Id { get; set; } = "";

        /// <summary>
        /// 家具分组 Id：同一组的几件家具保持各自造型，移动 / 旋转 / 选中时当作一整组。
        /// 空 = 未分组。只在合并同类家具时赋值，组内至少两件。
        /// </summary>
        public string? GroupId { get; set; }

        public string Kind { get; set; } = "Bed";
        public double X { get; set; }
        public double Y { get; set; }
        public double W { get; set; }
        public double D { get; set; }
        public double H { get; set; }
        public double Z { get; set; }
        public string? Color { get; set; }
        public double Rotation { get; set; }
        /// <summary>正面是否翻到另一侧。只翻转门 / 靠背 / 屏幕的朝向，不改变 W / D。</summary>
        public bool Flipped { get; set; }

        /// <summary>灯具光晕的扩散倍数：1 = 默认，0.4 收紧、3 = 铺得很开。</summary>
        public double Glow { get; set; } = 1;

        /// <summary>岛台 / 餐桌带不带凳子：老方案没这个字段时按「带」处理。</summary>
        public bool WithSeats { get; set; } = true;

        /// <summary>绕自身中心额外旋转的角度（度，顺时针为正）；0 = 按正面 / 反面的默认朝向。</summary>
        public double Angle { get; set; }

        /// <summary>水槽落在台面的哪一处：-1 没有，0 / 1 / 2 = 左 / 中 / 右。与灶台互斥。</summary>
        public int SinkAt { get; set; } = 1;

        /// <summary>灶台落在台面的哪一处：-1 没有，0 / 1 / 2 = 左 / 中 / 右。与水槽互斥。</summary>
        public int StoveAt { get; set; } = -1;

        /// <summary>
        /// 主控制器 Id：灯具开着时 3D 里这一件才发光。空 = 不跟控制器走（常亮）。
        /// 控制器本身再绑定真实设备，所以设备永远经由控制器控制。
        /// </summary>
        public string? DeviceId { get; set; }

        /// <summary>洞洞板沿板边做一圈灯带：3D 里沿板四周亮一圈，同样可以绑设备点位。</summary>
        public bool EdgeLight { get; set; }

        /// <summary>洞洞板板面颜色：false = 白色，true = 黑色。其他家具不看这一项。</summary>
        public bool DarkBoard { get; set; }

        /// <summary>吸顶灯造型：false = 圆形，true = 方形。只对吸顶灯有效。</summary>
        public bool SquareLamp { get; set; }

        /// <summary>家具配色：Brown / Black / White / Gray（缺省 = Gray）。</summary>
        public string Tone { get; set; } = "Gray";
    }

    /// <summary>平面图上的房间名文字：和地面区域无关，想放哪放哪，同一块地面可以放多个。</summary>
    public sealed class RoomLabelDto
    {
        public string Id { get; set; } = "";
        public string Text { get; set; } = "";
        public double X { get; set; }
        public double Y { get; set; }
    }

    /// <summary>
    /// 一块房间区域：Points 是整体轮廓多边形（米），同一房间可有多块、相邻块会自动并成一个多边形。
    /// X / Y / W / H 是包围盒（兼容旧版 3D 与旧数据，读写时自动与 Points 同步）。
    /// </summary>
    public sealed class RoomAreaDto
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public double X { get; set; }
        public double Y { get; set; }
        public double W { get; set; }
        public double H { get; set; }
        public List<PointDto> Points { get; set; } = new();

        [JsonIgnore]
        public bool HasPolygon => Points is { Count: >= 3 };

        /// <summary>取区域轮廓：老数据只有矩形时按 X / Y / W / H 还原成四点。</summary>
        public List<PointDto> Outline()
        {
            if (Points is { Count: >= 3 }) return Points;
            if (W <= 0.001 || H <= 0.001) return new List<PointDto>();
            return new List<PointDto>
            {
                new(X, Y), new(X + W, Y), new(X + W, Y + H), new(X, Y + H)
            };
        }

        /// <summary>把旧矩形补齐成多边形，并按轮廓刷新包围盒。</summary>
        public void Normalize()
        {
            Points ??= new List<PointDto>();
            if (Points.Count < 3 && W > 0.001 && H > 0.001)
            {
                Points = new List<PointDto>
                {
                    new(X, Y), new(X + W, Y), new(X + W, Y + H), new(X, Y + H)
                };
            }
            if (Points.Count >= 3)
            {
                var x0 = Points.Min(p => p.X);
                var y0 = Points.Min(p => p.Y);
                var x1 = Points.Max(p => p.X);
                var y1 = Points.Max(p => p.Y);
                // 旧版本识别 / 拖拽可能留下带斜边的多边形：统一收回四四方方的包围矩形，保证 90° 直角
                var oblique = false;
                for (var i = 0; i < Points.Count; i++)
                {
                    var a = Points[i];
                    var b = Points[(i + 1) % Points.Count];
                    if (Math.Abs(a.X - b.X) > 0.012 && Math.Abs(a.Y - b.Y) > 0.012)
                    {
                        oblique = true;
                        break;
                    }
                }
                if (oblique)
                {
                    Points = new List<PointDto>
                    {
                        new(x0, y0), new(x1, y0), new(x1, y1), new(x0, y1)
                    };
                }
                X = Math.Round(x0, 3);
                Y = Math.Round(y0, 3);
                W = Math.Round(x1 - x0, 3);
                H = Math.Round(y1 - y0, 3);
            }
        }
    }

    /// <summary>
    /// 房间样式。Name 是账号里的真实房间名，DisplayName 只是 3D 模型上显示的文字
    /// （留空 = 用真实房间名），Color 是平面图 / 列表里的那一种颜色。
    /// </summary>
    public sealed class RoomStyleDto
    {
        public string Name { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string Color { get; set; } = "";
    }

    /// <summary>平面图房间配色：一组冷暖和明度都拉开的颜色，深色浅色主题都看得清。</summary>
    public static readonly string[] RoomColorPalette =
    {
        "#6E8BFF", "#E88BB1", "#5FC6A6", "#F0B44C", "#B48CF2", "#5BB6D6",
        "#E98A6C", "#93C35C", "#DB9BE0", "#7FA6C8", "#C9A227", "#8C9EFF"
    };

    /// <summary>按房间名找样式；没有就返回 null（渲染时不要顺手创建，避免只读路径改文档）。</summary>
    public RoomStyleDto? FindRoomStyle(string? name)
    {
        var key = (name ?? "").Trim();
        if (key.Length == 0) return null;
        return RoomStyles.FirstOrDefault(s => string.Equals((s.Name ?? "").Trim(), key, StringComparison.Ordinal));
    }

    /// <summary>
    /// 给房间补一条样式：显示名称默认用真实房间名，颜色从调色板里挑一个还没被别的房间用过的。
    /// 已有样式只补齐空字段，不改用户设过的内容。
    /// </summary>
    public RoomStyleDto EnsureRoomStyle(string? name)
    {
        var key = (name ?? "").Trim();
        var existing = FindRoomStyle(key);
        if (existing is not null)
        {
            if (string.IsNullOrWhiteSpace(existing.Name)) existing.Name = key;
            if (string.IsNullOrWhiteSpace(existing.DisplayName)) existing.DisplayName = key;
            if (string.IsNullOrWhiteSpace(existing.Color)) existing.Color = NextRoomColor();
            return existing;
        }

        var style = new RoomStyleDto { Name = key, DisplayName = key, Color = NextRoomColor() };
        RoomStyles.Add(style);
        return style;
    }

    /// <summary>老方案补房间样式：所有划了区域的房间都拿到稳定的颜色 / 默认显示名。</summary>
    public void EnsureRoomStyles()
    {
        RoomStyles ??= new();
        RoomAreas ??= new();
        foreach (var area in RoomAreas)
        {
            area.Normalize();
            var key = (area.Name ?? "").Trim();
            if (key.Length > 0) EnsureRoomStyle(key);
        }
    }

    /// <summary>把一条房间样式挪到新房间名：重命名房间时颜色和显示名称不丢。</summary>
    public void MoveRoomStyle(string? fromName, string? toName)
    {
        var from = (fromName ?? "").Trim();
        var to = (toName ?? "").Trim();
        if (from.Length == 0 || to.Length == 0 || string.Equals(from, to, StringComparison.Ordinal)) return;
        var style = FindRoomStyle(from);
        if (style is null)
        {
            EnsureRoomStyle(to);
            return;
        }

        // 显示名称原来就是默认的房间名：改名后跟着改；用户自己写过的则保留
        var wasDefault = string.IsNullOrWhiteSpace(style.DisplayName)
                         || string.Equals((style.DisplayName ?? "").Trim(), from, StringComparison.Ordinal);
        var target = FindRoomStyle(to);
        if (target is null)
        {
            style.Name = to;
            if (wasDefault) style.DisplayName = to;
            return;
        }

        // 新名字已经有一条：保留颜色 / 显示名，挪过去后删掉旧条目
        target.Color = string.IsNullOrWhiteSpace(style.Color) ? target.Color : style.Color;
        if (wasDefault)
        {
            // 旧显示名只是默认值：跟着新名字走；新条目自己写过显示名就不动它
            if (string.IsNullOrWhiteSpace(target.DisplayName)
                || string.Equals((target.DisplayName ?? "").Trim(), to, StringComparison.Ordinal))
                target.DisplayName = to;
        }
        else
        {
            target.DisplayName = style.DisplayName;
        }
        RoomStyles.Remove(style);
    }

    /// <summary>挑一个还没用过的颜色；调色板用完后按黄金角继续生，保证每个房间颜色都不同。</summary>
    private string NextRoomColor()
    {
        var used = new HashSet<string>(
            (RoomStyles ?? new List<RoomStyleDto>())
                .Select(s => (s.Color ?? "").Trim())
                .Where(c => c.Length > 0),
            StringComparer.OrdinalIgnoreCase);
        foreach (var color in RoomColorPalette)
        {
            if (!used.Contains(color)) return color;
        }

        for (var i = 0; i < 360; i++)
        {
            var hue = (RoomStyles.Count * 137.508 + i * 7.3) % 360;
            var hex = HslToHex(hue, 0.58, 0.62);
            if (!used.Contains(hex)) return hex;
        }
        return RoomColorPalette[Math.Abs(RoomStyles.Count) % RoomColorPalette.Length];
    }

    private static string HslToHex(double hue, double saturation, double lightness)
    {
        var h = ((hue % 360) + 360) % 360 / 360.0;
        var q = lightness < 0.5 ? lightness * (1 + saturation) : lightness + saturation - lightness * saturation;
        var p = 2 * lightness - q;
        double Channel(double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            if (t < 1.0 / 6) return p + (q - p) * 6 * t;
            if (t < 0.5) return q;
            if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
            return p;
        }
        var r = (int)Math.Round(Channel(h + 1.0 / 3) * 255);
        var g = (int)Math.Round(Channel(h) * 255);
        var b = (int)Math.Round(Channel(h - 1.0 / 3) * 255);
        return $"#{r:X2}{g:X2}{b:X2}";
    }

    public sealed class DeviceDto
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Icon { get; set; } = "Light";
        public double X { get; set; }
        public double Y { get; set; }
        public double Z { get; set; } = 2.4;
        public string RoomId { get; set; } = "";
        public bool IsOn { get; set; }

        /// <summary>
        /// 这个点位当初从哪台真实设备放出来的 did：只用于命名与旧文件兼容，
        /// <b>不代表已绑定</b>；是否绑定真机一律看 <see cref="BoundDids"/>。
        /// </summary>
        public string? SourceId { get; set; }

        /// <summary>
        /// 这个控制器绑定的真实设备 did 列表（可多台），是「已绑定」的唯一依据。
        /// 没在「真实设备」卡片里绑过就是空列表，总览里点它也不会下发指令。
        /// </summary>
        public List<string> BoundDids { get; set; } = new();

        /// <summary>
        /// 控制器挂靠的家具 Id：相当于家具旁边那枚「设备控制」按钮。空 = 独立控制器。
        /// 挂靠后家具和设备都通过它关联：家具引用主控制器 DeviceId，控制器绑定真实设备。
        /// </summary>
        public string? HostFurnitureId { get; set; }

        /// <summary>
        /// 窗帘帘层：单层只有布帘，双层按布帘 + 纱帘各绑一台电机。
        /// 非窗帘点位为空；老点位没这个字段时，<see cref="ToScene"/> 会补一层布帘。
        /// </summary>
        public List<CurtainLayerDto>? CurtainLayers { get; set; }

        /// <summary>
        /// 快捷面板自定义控件：null / 空 = 按绑定的真机品类自动铺默认面板。
        /// 配置了以后 3D 里弹出这张控制器的面板只显示这里列的控件，顺序也按这里来。
        /// </summary>
        public List<DevicePanelItem>? PanelItems { get; set; }
    }

    /// <summary>快捷面板上的一项自定义控件：复用设备能力，或者直接读写设备的一项属性。</summary>
    public sealed class DevicePanelItem
    {
        /// <summary>cap = 复用设备能力（Key 为能力键）；prop = 直接读写属性（Siid / Piid）。</summary>
        public string Source { get; set; } = "cap";

        /// <summary>cap 能力键：power / slider:xxx / stepper:xxx / chips:xxx / function:xxx / action:xxx；prop 时为 prop:siid:piid。</summary>
        public string Key { get; set; } = "";

        /// <summary>prop 控件的属性编号（siid / piid）。</summary>
        public int Siid { get; set; }
        public int Piid { get; set; }

        /// <summary>自定义显示名；空 = 用设备能力或规格属性的默认名字。</summary>
        public string? Label { get; set; }

        public DevicePanelItem Clone() => new()
        {
            Source = Source, Key = Key, Siid = Siid, Piid = Piid, Label = Label
        };
    }

    /// <summary>一个帘层的绑定：布帘 / 纱帘，各自一台或多台电机。</summary>
    public sealed class CurtainLayerDto
    {
        public string Role { get; set; } = "Blackout";
        public List<CurtainMotorDto> Motors { get; set; } = new();
    }

    /// <summary>一台窗帘电机：did + 电机通道 siid（0 表示按设备规格自动解析）。</summary>
    public sealed class CurtainMotorDto
    {
        public string Did { get; set; } = "";
        public int Siid { get; set; }
    }

    // ---------- 场景往返转换 ----------

    public static FloorPlanDocument FromScene(FloorPlanScene scene)
    {
        var doc = new FloorPlanDocument
        {
            Name = scene.Name,
            Subtitle = scene.Subtitle,
            MinX = scene.MinX,
            MinY = scene.MinY,
            Width = scene.Width,
            Depth = scene.Depth,
            WallHeight = scene.WallHeight,
            FastGlass = scene.FastGlass,
            WallBlur = scene.WallBlur,
            DarkMainDoor = scene.DarkMainDoor
        };

        foreach (var room in scene.Rooms)
        {
            var dto = new RoomDto
            {
                Id = room.Id,
                Name = room.Name,
                Pattern = room.Pattern.ToString(),
                ShowLabel = room.ShowLabel,
                FloorColor = ColorToHex(room.FloorColor),
                LabelX = room.LabelX,
                LabelY = room.LabelY
            };
            foreach (var p in room.Polygon) dto.Polygon.Add(new PointDto(p.X, p.Y));
            doc.Rooms.Add(dto);
        }

        foreach (var wall in scene.Walls)
        {
            var dto = new WallDto
            {
                AlongX = wall.AlongX,
                At = wall.At,
                From = wall.From,
                To = wall.To,
                Thickness = wall.Thickness,
                Height = wall.Height,
                Material = wall.Material.ToString()
            };
            foreach (var o in wall.OpeningList)
            {
                var opening = new OpeningDto
                {
                    From = o.From, To = o.To, Sill = o.Sill, Top = o.Top,
                    Kind = o.Kind.ToString(),
                    WindowStyle = o.WindowStyle,
                    HasCurtain = o.HasCurtain,
                    CurtainFullWall = o.CurtainFullWall,
                    Tone = string.IsNullOrWhiteSpace(o.Tone) ? null : o.Tone
                };
                opening.Category = o.IsMainDoor ? OpeningDto.CategoryMainDoor : opening.ResolveCategory();
                dto.Openings.Add(opening);
            }

            doc.Walls.Add(dto);
        }

        foreach (var f in scene.Furniture)
            doc.Furniture.Add(new FurnitureDto
            {
                Id = f.Id ?? "",
                Kind = f.Kind.ToString(),
                X = f.X, Y = f.Y, W = f.W, D = f.D, H = f.H, Z = f.Z,
                Color = f.Color is null ? null : ColorToHex(f.Color.Value),
                Rotation = f.Rotation,
                Flipped = f.Flipped,
                WithSeats = f.WithSeats,
                Angle = f.Angle,
                SinkAt = f.SinkAt,
                StoveAt = f.StoveAt,
                DeviceId = f.DeviceId,
                EdgeLight = f.EdgeLight,
                DarkBoard = f.DarkBoard,
                SquareLamp = f.SquareLamp,
                Glow = Math.Clamp(f.Glow, 0.3, 3.0),
                Tone = NormalizeTone(f.Tone)
            });

        foreach (var d in scene.Devices)
        {
            var bound = d.BoundDids ?? new List<string>();
            doc.Devices.Add(new DeviceDto
            {
                Id = d.Id, Name = d.Name, Icon = d.Icon.ToString(),
                X = d.X, Y = d.Y, Z = d.Z, RoomId = d.RoomId, IsOn = d.IsOn,
                HostFurnitureId = string.IsNullOrWhiteSpace(d.HostFurnitureId) ? null : d.HostFurnitureId,
                BoundDids = bound.ToList(),
                CurtainLayers = d.CurtainLayers.Select(l => new CurtainLayerDto
                {
                    Role = l.Role.ToString(),
                    Motors = l.Motors.Select(m => new CurtainMotorDto { Did = m.Did, Siid = m.Siid }).ToList()
                }).ToList(),
                PanelItems = d.PanelItems is { Count: > 0 }
                    ? d.PanelItems.Select(x => x.Clone()).ToList()
                    : null
            });
        }

        foreach (var label in scene.Labels)
            doc.RoomLabels.Add(new RoomLabelDto
            {
                Id = label.Id, Text = label.Text, X = label.X, Y = label.Y
            });

        foreach (var area in scene.RoomAreas)
            doc.RoomAreas.Add(new RoomAreaDto
            {
                Id = area.Id, Name = area.Name, X = area.X, Y = area.Y, W = area.W, H = area.H,
                Points = area.Points is { Length: >= 3 }
                    ? area.Points.Select(p => new PointDto(p.X, p.Y)).ToList()
                    : new List<PointDto>()
            });

        foreach (var style in scene.RoomStyles)
            doc.RoomStyles.Add(new RoomStyleDto
            {
                Name = style.Name, DisplayName = style.DisplayName, Color = style.Color
            });

        SeedLabelsFromRoomNames(doc);
        doc.MigrateLegacyFurnitureOrientation();
        doc.EnsureRoomStyles();
        doc.EnsureRelations();
        return doc;
    }

    /// <summary>
    /// 用墙线围出的封闭区域（还没画房间时当作地板）。做法：把每段墙当成一条「不可穿越的边」，
    /// 在墙坐标切出的网格上从外面做一次漫水，进不去的格子就是屋里。
    /// 返回的是贴着墙线内侧的轮廓，所以地板不会跑到墙外面去。
    /// </summary>
    public static List<PointDto[]> WallEnclosedRegions(
        IReadOnlyList<WallDto>? walls,
        double minArea = 1.0)
    {
        var regions = new List<PointDto[]>();
        if (walls is null || walls.Count < 4) return regions;

        // 飘窗：窗台往墙外挑出一段，挑出去的那块同样算地面。
        // 先把窗洞两端和挑出深度那两条线也加进网格，等漫水知道哪一侧是屋外后，
        // 再把墙洞打通、给飘窗围上三面，挑出去的地面就和屋里连成同一块。
        var bays = new List<(WallDto Wall, double From, double To)>();
        foreach (var w in walls)
        {
            if (w.Openings is not { Count: > 0 }) continue;
            var lo = Math.Min(w.From, w.To);
            var hi = Math.Max(w.From, w.To);
            foreach (var op in w.Openings)
            {
                if (!string.Equals(op.Kind, "Window", StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.Equals(op.ResolveWindowStyle(), OpeningDto.WindowStyleBay, StringComparison.Ordinal)) continue;
                var a = Math.Clamp(Math.Min(op.From, op.To), lo, hi);
                var b = Math.Clamp(Math.Max(op.From, op.To), lo, hi);
                if (b - a < 0.05) continue;
                bays.Add((w, a, b));
            }
        }

        // 网格线：把所有墙的坐标取成竖线 / 横线（同一条线合并），再各自向外留一格当“外面”
        var xRaw = new List<double>();
        var yRaw = new List<double>();
        foreach (var w in walls)
        {
            if (w.AlongX)
            {
                xRaw.Add(Math.Min(w.From, w.To));
                xRaw.Add(Math.Max(w.From, w.To));
                yRaw.Add(w.At);
            }
            else
            {
                yRaw.Add(Math.Min(w.From, w.To));
                yRaw.Add(Math.Max(w.From, w.To));
                xRaw.Add(w.At);
            }
        }

        foreach (var (wall, from, to) in bays)
        {
            if (wall.AlongX)
            {
                xRaw.Add(from);
                xRaw.Add(to);
                yRaw.Add(wall.At - OpeningDto.BayDepth);
                yRaw.Add(wall.At + OpeningDto.BayDepth);
            }
            else
            {
                yRaw.Add(from);
                yRaw.Add(to);
                xRaw.Add(wall.At - OpeningDto.BayDepth);
                xRaw.Add(wall.At + OpeningDto.BayDepth);
            }
        }

        // 墙段手拖 / 吸附后端点常差几毫米对不齐（比如 0.48 和 0.485），按 2cm 容差并线并补齐端点，
        // 否则漫水会顺着这道毫米缝漏到屋外，整块地板都铺不出来。
        const double snap = 0.02;
        var xLines = WallAxisLines(xRaw, snap);
        var yLines = WallAxisLines(yRaw, snap);
        // 一个规规矩矩的矩形房间每轴只有 2 条线，这里只挡住「连一条完整轴都没有」的情况
        if (xLines.Count < 2 || yLines.Count < 2) return regions;

        const double margin = 1.5;
        xLines.Insert(0, xLines[0] - margin);
        xLines.Add(xLines[^1] + margin);
        yLines.Insert(0, yLines[0] - margin);
        yLines.Add(yLines[^1] + margin);

        var nx = xLines.Count - 1;
        var ny = yLines.Count - 1;

        // 格与格之间的通道：blockV 跨横线（上下相邻），blockH 跨竖线（左右相邻）
        var blockV = new bool[nx, ny + 1];
        var blockH = new bool[nx + 1, ny];

        // 墙段端点已经并到最近的网格线上：只挡住端点之间那几格。
        // 不能按 ±容差往外多吃一格，否则墙头会在隔壁格多锁一道边：
        // 阳台两侧会凭空围出两块「屋外地板」，转角处也会被切成孤立小条。
        void BlockRange(bool onVerticalLine, int line, int from, int to)
        {
            if (line < 0 || from < 0 || to < 0) return;
            if (to < from) (from, to) = (to, from);
            if (onVerticalLine)
            {
                for (var j = Math.Max(0, from); j < Math.Min(ny, to); j++) blockH[line, j] = true;
            }
            else
            {
                for (var i = Math.Max(0, from); i < Math.Min(nx, to); i++) blockV[i, line] = true;
            }
        }

        foreach (var w in walls)
        {
            var a = Math.Min(w.From, w.To);
            var b = Math.Max(w.From, w.To);
            if (w.AlongX)
            {
                var j = NearestLine(yLines, w.At, snap);
                BlockRange(false, j, NearestLine(xLines, a, snap), NearestLine(xLines, b, snap));
            }
            else
            {
                var i = NearestLine(xLines, w.At, snap);
                BlockRange(true, i, NearestLine(yLines, a, snap), NearestLine(yLines, b, snap));
            }
        }

        // 从边界往里漫水：漫到的都是屋外（墙有缺口时会漏进去，那时就不铺地板）；
        // 屋里的格子再按连通性分堆：内墙隔开的两间屋各算一个区域，不会被并成一间
        (int[,] Comp, int Count) Label()
        {
            var outside = new bool[nx, ny];
            var queue = new Queue<(int I, int J)>();
            void Push(int i, int j)
            {
                if (i < 0 || j < 0 || i >= nx || j >= ny || outside[i, j]) return;
                outside[i, j] = true;
                queue.Enqueue((i, j));
            }

            for (var i = 0; i < nx; i++)
            {
                Push(i, 0);
                Push(i, ny - 1);
            }

            for (var j = 0; j < ny; j++)
            {
                Push(0, j);
                Push(nx - 1, j);
            }

            while (queue.Count > 0)
            {
                var (i, j) = queue.Dequeue();
                if (!blockH[i + 1, j]) Push(i + 1, j);
                if (!blockH[i, j]) Push(i - 1, j);
                if (!blockV[i, j + 1]) Push(i, j + 1);
                if (!blockV[i, j]) Push(i, j - 1);
            }

            var map = new int[nx, ny];
            for (var i = 0; i < nx; i++)
            for (var j = 0; j < ny; j++)
                map[i, j] = outside[i, j] ? -1 : -2;

            var count = 0;
            for (var i = 0; i < nx; i++)
            for (var j = 0; j < ny; j++)
            {
                if (map[i, j] != -2) continue;
                var id = count++;
                var stack = new Stack<(int I, int J)>();
                map[i, j] = id;
                stack.Push((i, j));
                while (stack.Count > 0)
                {
                    var (ci, cj) = stack.Pop();
                    void Step(int ni, int nj)
                    {
                        if (ni < 0 || nj < 0 || ni >= nx || nj >= ny) return;
                        if (map[ni, nj] != -2) return;
                        map[ni, nj] = id;
                        stack.Push((ni, nj));
                    }

                    if (!blockH[ci + 1, cj]) Step(ci + 1, cj);
                    if (!blockH[ci, cj]) Step(ci - 1, cj);
                    if (!blockV[ci, cj + 1]) Step(ci, cj + 1);
                    if (!blockV[ci, cj]) Step(ci, cj - 1);
                }
            }

            return (map, count);
        }

        var (comp, comps) = Label();

        // 飘窗：挑出墙外的那块也算地面。看墙洞两侧哪边是屋外，把墙洞打通、给飘窗围上三面，
        // 再重新分一次堆，飘窗地面就并进所在房间；两侧都是屋里的内墙不硬打通，免得把两间房并成一间。
        foreach (var (wall, from, to) in bays)
        {
            var mid = (from + to) / 2;
            int line;
            int cell;
            bool positiveOutside;
            bool negativeOutside;
            if (wall.AlongX)
            {
                line = NearestLine(yLines, wall.At, snap);
                cell = SegmentIndex(xLines, mid);
                if (line < 0 || cell < 0) continue;
                positiveOutside = line < ny && comp[cell, line] == -1;
                negativeOutside = line - 1 >= 0 && comp[cell, line - 1] == -1;
            }
            else
            {
                line = NearestLine(xLines, wall.At, snap);
                cell = SegmentIndex(yLines, mid);
                if (line < 0 || cell < 0) continue;
                positiveOutside = line < nx && comp[line, cell] == -1;
                negativeOutside = line - 1 >= 0 && comp[line - 1, cell] == -1;
            }

            if (positiveOutside == negativeOutside) continue;
            var sign = positiveOutside ? 1 : -1;
            if (wall.AlongX)
            {
                var outer = NearestLine(yLines, wall.At + sign * OpeningDto.BayDepth, snap);
                var i0 = NearestLine(xLines, from, snap);
                var i1 = NearestLine(xLines, to, snap);
                if (outer < 0 || i0 < 0 || i1 < 0) continue;
                if (i1 < i0) (i0, i1) = (i1, i0);
                for (var i = Math.Max(0, i0); i < Math.Min(nx, i1); i++)
                {
                    blockV[i, line] = false;    // 打通墙洞
                    blockV[i, outer] = true;    // 飘窗外沿
                }
                for (var j = Math.Max(0, Math.Min(line, outer)); j < Math.Min(ny, Math.Max(line, outer)); j++)
                {
                    if (i0 <= nx) blockH[i0, j] = true;
                    if (i1 <= nx) blockH[i1, j] = true;
                }
            }
            else
            {
                var outer = NearestLine(xLines, wall.At + sign * OpeningDto.BayDepth, snap);
                var j0 = NearestLine(yLines, from, snap);
                var j1 = NearestLine(yLines, to, snap);
                if (outer < 0 || j0 < 0 || j1 < 0) continue;
                if (j1 < j0) (j0, j1) = (j1, j0);
                for (var j = Math.Max(0, j0); j < Math.Min(ny, j1); j++)
                {
                    blockH[line, j] = false;    // 打通墙洞
                    blockH[outer, j] = true;    // 飘窗外沿
                }
                for (var i = Math.Max(0, Math.Min(line, outer)); i < Math.Min(nx, Math.Max(line, outer)); i++)
                {
                    if (j0 <= ny) blockV[i, j0] = true;
                    if (j1 <= ny) blockV[i, j1] = true;
                }
            }
        }

        if (bays.Count > 0) (comp, comps) = Label();
        if (comps == 0) return regions;

        // 沿着每一堆屋格的边界走一圈：每个屋格贡献「外侧那几条边」，首尾相接就是轮廓
        for (var id = 0; id < comps; id++)
        {
            var starts = new Dictionary<(int, int), List<(int X, int Y)>>();
            void Edge((int X, int Y) from, (int X, int Y) to)
            {
                if (!starts.TryGetValue(from, out var list))
                {
                    list = new List<(int, int)>();
                    starts[from] = list;
                }

                list.Add(to);
            }

            bool Mine(int i, int j) =>
                i >= 0 && j >= 0 && i < nx && j < ny && comp[i, j] == id;

            for (var i = 0; i < nx; i++)
            for (var j = 0; j < ny; j++)
            {
                if (comp[i, j] != id) continue;
                if (!Mine(i, j - 1)) Edge((i + 1, j), (i, j));
                if (!Mine(i + 1, j)) Edge((i + 1, j + 1), (i + 1, j));
                if (!Mine(i, j + 1)) Edge((i, j + 1), (i + 1, j + 1));
                if (!Mine(i - 1, j)) Edge((i, j), (i, j + 1));
            }

            var used = new HashSet<((int X, int Y) From, (int X, int Y) To)>();
            foreach (var (start, ends) in starts)
            {
                foreach (var firstTo in ends)
                {
                    if (used.Contains((start, firstTo))) continue;

                    var loop = new List<(int X, int Y)> { start };
                    var from = start;
                    var to = firstTo;
                    while (true)
                    {
                        if (!used.Add((from, to))) break;
                        loop.Add(to);
                        if (to == start) break;
                        if (!starts.TryGetValue(to, out var nexts)) break;

                        (int X, int Y)? chosen = null;
                        foreach (var n in nexts)
                        {
                            if (used.Contains((to, n))) continue;
                            chosen = n;
                            break;
                        }

                        if (chosen is null) break;
                        from = to;
                        to = chosen.Value;
                    }

                    if (loop.Count < 5) continue; // 一个矩形格子至少 5 个点（首尾重复一次）
                    var pts = SimplifyLoop(loop, xLines, yLines);
                    if (pts.Count < 4) continue;
                    if (Math.Abs(Area(pts)) / 2 < minArea) continue; // Area 返回的是两倍面积
                    regions.Add(pts.ToArray());
                }
            }
        }

        return regions;
    }

    private static List<double> WallAxisLines(List<double> raw, double snap)
    {
        raw.Sort();
        var lines = new List<double>();
        foreach (var v in raw)
        {
            if (lines.Count == 0 || v - lines[^1] > snap) lines.Add(v);
        }

        return lines;
    }

    private static int NearestLine(List<double> lines, double value, double snap)
    {
        var best = -1;
        var bestDist = double.MaxValue;
        for (var i = 0; i < lines.Count; i++)
        {
            var d = Math.Abs(lines[i] - value);
            if (d >= bestDist) continue;
            bestDist = d;
            best = i;
        }

        return bestDist <= snap ? best : -1;
    }

    /// <summary>某个坐标落在哪两格网格线之间（返回左边 / 上边那条线的下标）。</summary>
    private static int SegmentIndex(List<double> lines, double value)
    {
        for (var i = 0; i < lines.Count - 1; i++)
        {
            if (value >= lines[i] && value < lines[i + 1]) return i;
        }

        return -1;
    }

    /// <summary>轮廓转成米制坐标，并把同一条直线上的中间点去掉。</summary>
    private static List<PointDto> SimplifyLoop(
        List<(int X, int Y)> loop,
        List<double> xLines,
        List<double> yLines)
    {
        var pts = new List<PointDto>(loop.Count);
        foreach (var (x, y) in loop)
        {
            var px = new PointDto(
                Math.Round(xLines[Math.Clamp(x, 0, xLines.Count - 1)], 4),
                Math.Round(yLines[Math.Clamp(y, 0, yLines.Count - 1)], 4));
            if (pts.Count > 0 && Math.Abs(pts[^1].X - px.X) < 1e-6 && Math.Abs(pts[^1].Y - px.Y) < 1e-6) continue;
            pts.Add(px);
        }

        if (pts.Count > 1
            && Math.Abs(pts[0].X - pts[^1].X) < 1e-6
            && Math.Abs(pts[0].Y - pts[^1].Y) < 1e-6)
        {
            pts.RemoveAt(pts.Count - 1);
        }

        var simple = new List<PointDto>();
        for (var i = 0; i < pts.Count; i++)
        {
            var prev = pts[(i - 1 + pts.Count) % pts.Count];
            var next = pts[(i + 1) % pts.Count];
            var collinearX = Math.Abs(prev.Y - pts[i].Y) < 1e-6 && Math.Abs(next.Y - pts[i].Y) < 1e-6;
            var collinearY = Math.Abs(prev.X - pts[i].X) < 1e-6 && Math.Abs(next.X - pts[i].X) < 1e-6;
            if (collinearX || collinearY) continue;
            simple.Add(pts[i]);
        }

        return simple;
    }

    /// <summary>鞋带公式的两倍面积（正负代表绕向）。</summary>
    private static double Area(List<PointDto> pts)
    {
        double sum = 0;
        for (var i = 0; i < pts.Count; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % pts.Count];
            sum += a.X * b.Y - b.X * a.Y;
        }

        return sum;
    }

    public FloorPlanScene ToScene()
    {
        var scene = new FloorPlanScene
        {
            Name = Name,
            Subtitle = string.IsNullOrWhiteSpace(Subtitle) ? $"{Width * Depth:0}㎡" : Subtitle,
            MinX = MinX,
            MinY = MinY,
            Width = Width,
            Depth = Depth,
            WallHeight = WallHeight,
            FastGlass = FastGlass,
            WallBlur = WallBlur,
            DarkMainDoor = DarkMainDoor
        };

        foreach (var room in Rooms)
        {
            var poly = new Point2[room.Polygon.Count];
            for (var i = 0; i < room.Polygon.Count; i++)
                poly[i] = new Point2(room.Polygon[i].X, room.Polygon[i].Y);
            scene.Rooms.Add(new RoomSpec(
                room.Id,
                room.Name,
                poly,
                HexToColor(room.FloorColor) ?? new SKColor(0xBC, 0xC4, 0xCF),
                ParseEnum(room.Pattern, FloorPattern.Wood),
                room.ShowLabel,
                room.LabelX,
                room.LabelY));
        }

        foreach (var wall in Walls)
        {
            var openings = new OpeningSpec[wall.Openings.Count];
            for (var i = 0; i < wall.Openings.Count; i++)
            {
                var o = wall.Openings[i];
                openings[i] = new OpeningSpec(
                    o.From, o.To, o.Sill, o.Top, ParseEnum(o.Kind, OpeningKind.Door),
                    o.ResolveCategory() == OpeningDto.CategoryMainDoor,
                    o.ResolveWindowStyle(),
                    o.HasCurtain,
                    o.CurtainFullWall,
                    o.ResolveDoorTone(DarkMainDoor));
            }
            scene.Walls.Add(new WallSpec(
                wall.AlongX, wall.At, wall.From, wall.To,
                wall.Thickness, wall.Height,
                ParseEnum(wall.Material, WallMaterial.Glass),
                openings.Length == 0 ? null : openings));
        }

        foreach (var f in Furniture)
        {
            // 3D 里家具统一按层高归一化，别让柜子、窗帘顶出墙一截变成白柱子。
            // 灯具这种挂在顶上的还留在原位（它只在 Z 上高高挂起，H 本身很小，压不到）。
            var h = Math.Min(f.H, WallHeight);

            // 贴着墙中线的老数据在这里往墙面上让半个墙厚：2D 里看不出来，3D 里是明显的穿墙
            var placed = new FurnitureDto
            {
                Id = f.Id,
                Kind = f.Kind,
                X = f.X,
                Y = f.Y,
                W = f.W,
                D = f.D,
                H = h,
                Z = f.Z,
                Color = f.Color,
                Rotation = f.Rotation,
                Flipped = f.Flipped,
                WithSeats = f.WithSeats,
                Angle = f.Angle,
                SinkAt = f.SinkAt,
                StoveAt = f.StoveAt,
                DeviceId = f.DeviceId,
                EdgeLight = f.EdgeLight,
                DarkBoard = f.DarkBoard,
                SquareLamp = f.SquareLamp,
                Tone = NormalizeTone(f.Tone)
            };
            PushFurnitureOutOfWalls(placed);

            // 家具颜色统一按色板走，不读方案里存的原色：
            // 所有方案在 3D 里都是同一套木作 / 织物 / 家电配色，不会一套发黄一套发灰。
            var kind = ParseEnum(f.Kind, FurnitureKind.Bed);
            scene.Furniture.Add(new FurnitureSpec(
                kind,
                placed.X, placed.Y, placed.W, placed.D, placed.H, placed.Z,
                FloorPlanFurnitureTone.For(kind),
                placed.Rotation,
                Math.Clamp(f.Glow, 0.3, 3.0),
                placed.Flipped,
                placed.WithSeats)
            {
                Id = placed.Id ?? "",
                Angle = f.Angle,
                SinkAt = f.SinkAt,
                StoveAt = f.StoveAt,
                DeviceId = placed.DeviceId ?? "",
                EdgeLight = placed.EdgeLight,
                DarkBoard = placed.DarkBoard,
                SquareLamp = placed.SquareLamp,
                Tone = NormalizeTone(placed.Tone)
            });
        }

        foreach (var d in Devices)
        {
            var legacyBound = (d.BoundDids ?? new List<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            // 窗帘：优先读帘层。老点位没有帘层时补一层布帘，
            // 旧的多 did 绑定按布帘电机迁进来，保证画面和绑定都不丢。
            var layers = new List<CurtainLayerSpec>();
            if (d.Icon == nameof(DeviceIconKind.Curtain))
            {
                if (d.CurtainLayers is { Count: > 0 })
                {
                    foreach (var layer in d.CurtainLayers)
                    {
                        var spec = new CurtainLayerSpec
                        {
                            Role = ParseEnum(layer.Role, CurtainLayerRole.Blackout),
                            IsOpen = d.IsOn,
                            OpenPercent = d.IsOn ? 100 : 0
                        };
                        foreach (var motor in layer.Motors)
                        {
                            if (string.IsNullOrWhiteSpace(motor.Did)) continue;
                            spec.Motors.Add(new CurtainMotorRef(motor.Did, motor.Siid));
                        }
                        layers.Add(spec);
                    }
                }

                if (layers.Count == 0)
                {
                    var blackout = new CurtainLayerSpec
                    {
                        Role = CurtainLayerRole.Blackout,
                        IsOpen = d.IsOn,
                        OpenPercent = d.IsOn ? 100 : 0
                    };
                    foreach (var did in legacyBound)
                        blackout.Motors.Add(new CurtainMotorRef(did, 0));
                    layers.Add(blackout);
                }

                // 老数据只写了 BoundDids、没有帘层电机：按布帘补绑
                if (layers.All(l => l.Motors.Count == 0) && legacyBound.Count > 0)
                {
                    var blackout = layers.FirstOrDefault(l => l.Role == CurtainLayerRole.Blackout) ?? layers[0];
                    foreach (var did in legacyBound)
                        blackout.Motors.Add(new CurtainMotorRef(did, 0));
                }
            }

            var bound = layers.SelectMany(l => l.Motors).Select(m => m.Did)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (bound.Count == 0) bound = legacyBound;

            scene.Devices.Add(new DeviceSpec
            {
                Id = d.Id,
                // 没绑真机就不显示名称：等绑定后再用真实设备的名称（编辑器里绑定时自动填）
                Name = bound.Count > 0 ? d.Name : "",
                Icon = ParseEnum(d.Icon, DeviceIconKind.Light),
                X = d.X, Y = d.Y, Z = d.Z, RoomId = d.RoomId, IsOn = d.IsOn,
                HostFurnitureId = d.HostFurnitureId ?? "",
                BoundDids = bound,
                CurtainLayers = layers,
                PanelItems = d.PanelItems ?? new List<DevicePanelItem>()
            });
        }

        foreach (var label in RoomLabels ?? new List<RoomLabelDto>())
        {
            if (string.IsNullOrWhiteSpace(label.Text)) continue;
            scene.Labels.Add(new RoomLabelSpec(label.Id, label.Text, label.X, label.Y));
        }

        foreach (var area in RoomAreas ?? new List<RoomAreaDto>())
        {
            area.Normalize();
            var outline = area.Outline();
            if (string.IsNullOrWhiteSpace(area.Name) || outline.Count < 3) continue;
            scene.RoomAreas.Add(new RoomAreaSpec(
                area.Id, area.Name, area.X, area.Y, area.W, area.H,
                outline.Select(p => new Point2(p.X, p.Y)).ToArray()));
        }

        foreach (var style in RoomStyles ?? new List<RoomStyleDto>())
        {
            if (string.IsNullOrWhiteSpace(style.Name)) continue;
            scene.RoomStyles.Add(new RoomStyleSpec(
                style.Name.Trim(),
                string.IsNullOrWhiteSpace(style.DisplayName) ? style.Name.Trim() : style.DisplayName.Trim(),
                style.Color ?? ""));
        }

        // 只画了围墙、还没建房间：把墙围出来的封闭区域铺成地板（贴着墙线内侧，不会跑到墙外）
        if (scene.Rooms.Count == 0)
        {
            var index = 0;
            foreach (var region in WallEnclosedRegions(Walls))
            {
                var poly = new Point2[region.Length];
                for (var i = 0; i < region.Length; i++)
                {
                    poly[i] = new Point2(region[i].X, region[i].Y);
                }

                index++;
                scene.Rooms.Add(new RoomSpec(
                    $"wall_floor_{index}",
                    "",
                    poly,
                    new SKColor(0xB8, 0xC0, 0xCB),   // 冷灰板：和样板间地板同一档，整片铺开不偏暖
                    FloorPattern.Wood,
                    false));
            }
        }

        return scene;
    }

    /// <summary>
    /// 到顶柜：衣柜、书架、餐边柜、鞋柜这类贴着层高做的柜子。它们的高度不写死，
    /// 落场时按当前层高给，改层高时跟着一起变。
    /// </summary>
    public static bool IsFullHeightCabinet(string? kind) =>
        !string.IsNullOrWhiteSpace(kind)
        && (kind.Equals(nameof(FurnitureKind.Wardrobe), StringComparison.OrdinalIgnoreCase)
            || kind.Equals(nameof(FurnitureKind.Bookshelf), StringComparison.OrdinalIgnoreCase)
            || kind.Equals(nameof(FurnitureKind.Sideboard), StringComparison.OrdinalIgnoreCase)
            || kind.Equals(nameof(FurnitureKind.ShoeCabinet), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 把家具从墙里推出来：只处理「半个墙厚」级别的浅重叠（贴在墙中线上放好的那种），
    /// 位移超过多半块墙就不动，免得把真的拖过界的东西甩到房间另一头。
    /// 3D 里家具和墙是实打实的体块，埋进去半个墙厚就是肉眼可见的穿墙 / 错位。
    /// </summary>
    public bool PushFurnitureOutOfWalls(FurnitureDto f)
    {
        var moved = false;
        for (var pass = 0; pass < 3; pass++)
        {
            var touched = false;
            foreach (var wall in Walls)
            {
                var half = Math.Max(wall.Thickness, 0.02) / 2;
                var lo = Math.Min(wall.From, wall.To);
                var hi = Math.Max(wall.From, wall.To);

                // 沿墙方向没交集就不用管
                var alongLo = wall.AlongX ? f.X : f.Y;
                var alongHi = wall.AlongX ? f.X + f.W : f.Y + f.D;
                if (alongHi <= lo + 0.01 || alongLo >= hi - 0.01)
                {
                    continue;
                }

                var wallLo = wall.At - half;
                var wallHi = wall.At + half;
                var itemLo = wall.AlongX ? f.Y : f.X;
                var itemHi = wall.AlongX ? f.Y + f.D : f.X + f.W;
                if (itemHi <= wallLo + 0.002 || itemLo >= wallHi - 0.002)
                {
                    continue;
                }

                // 往哪边推都行时挑近的那边
                var toLower = wallLo - itemHi;      // 负数 = 需要把家具往小坐标挪
                var toUpper = wallHi - itemLo;
                var shift = Math.Abs(toLower) <= Math.Abs(toUpper) ? toLower : toUpper;
                if (Math.Abs(shift) > half + 0.03)
                {
                    continue;
                }

                if (wall.AlongX)
                {
                    f.Y = Math.Round(f.Y + shift, 3);
                }
                else
                {
                    f.X = Math.Round(f.X + shift, 3);
                }

                touched = true;
                moved = true;
            }

            if (!touched)
            {
                break;
            }
        }

        return moved;
    }

    // ---------- 序列化 ----------

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOpts);

    public static FloorPlanDocument FromJson(string json)
    {
        var doc = JsonSerializer.Deserialize<FloorPlanDocument>(json, JsonOpts)
                  ?? throw new InvalidDataException("户型文件内容无效");
        // 旧文件没有这个字段，显式写成 null 的也兜一下
        doc.RoomLabels ??= new();
        doc.RoomAreas ??= new();
        doc.RoomStyles ??= new();
        SeedLabelsFromRoomNames(doc);
        doc.MigrateLegacyFurnitureOrientation();
        doc.MigrateCounterTop();
        doc.MigratePegboardDefaultHeight();
        doc.MigratePendantDefaultHeight();
        doc.EnsureRoomStyles();
        doc.EnsureRelations();
        return doc;
    }

    // ---------- 家具 / 控制器 / 设备 关联 ----------

    /// <summary>为家具生成一个全文档唯一的稳定 Id。</summary>
    public string NewFurnitureId()
    {
        var used = new HashSet<string>(Furniture.Select(f => f.Id ?? ""), StringComparer.Ordinal);
        string id;
        do id = "f_" + Guid.NewGuid().ToString("N")[..8];
        while (used.Contains(id));
        return id;
    }

    /// <summary>控制器挂靠的家具；HostFurnitureId 为空或已失效时返回 null。</summary>
    public FurnitureDto? HostOf(DeviceDto controller) =>
        string.IsNullOrWhiteSpace(controller.HostFurnitureId)
            ? null
            : Furniture.FirstOrDefault(f => string.Equals(f.Id, controller.HostFurnitureId, StringComparison.Ordinal));

    /// <summary>
    /// 这件家具绑定的控制器（唯一）：以 <see cref="FurnitureDto.DeviceId"/> 为准；
    /// 老数据里只写了 HostFurnitureId 没写 DeviceId 的也能找回来。
    /// </summary>
    public DeviceDto? ControllerOf(FurnitureDto furniture)
    {
        if (!string.IsNullOrWhiteSpace(furniture.DeviceId))
        {
            var primary = Devices.FirstOrDefault(d =>
                string.Equals(d.Id, furniture.DeviceId, StringComparison.Ordinal));
            if (primary is not null) return primary;
        }
        return Devices.FirstOrDefault(d =>
            string.Equals(d.HostFurnitureId, furniture.Id, StringComparison.Ordinal));
    }

    /// <summary>挂靠在这件家具上的控制器（一件家具只绑一个，列表最多一项）。</summary>
    public List<DeviceDto> ControllersOf(FurnitureDto furniture)
    {
        var list = new List<DeviceDto>();
        if (ControllerOf(furniture) is { } ctrl) list.Add(ctrl);
        return list;
    }

    /// <summary>
    /// 把控制器绑定到家具：一件家具只能绑一个控制器、一个控制器只能属于一件家具。
    /// 家具原来的控制器、控制器原来的家具都会被自动解开（仍保留在画布上，设备绑定不动）。
    /// </summary>
    public void BindController(FurnitureDto furniture, DeviceDto controller)
    {
        if (string.IsNullOrWhiteSpace(furniture.Id)) furniture.Id = NewFurnitureId();

        var oldController = ControllerOf(furniture);
        if (oldController is not null && !ReferenceEquals(oldController, controller)
            && string.Equals(oldController.HostFurnitureId, furniture.Id, StringComparison.Ordinal))
            oldController.HostFurnitureId = null;

        if (!string.IsNullOrWhiteSpace(controller.HostFurnitureId)
            && !string.Equals(controller.HostFurnitureId, furniture.Id, StringComparison.Ordinal))
        {
            var oldHost = Furniture.FirstOrDefault(f =>
                string.Equals(f.Id, controller.HostFurnitureId, StringComparison.Ordinal));
            if (oldHost is not null && string.Equals(oldHost.DeviceId, controller.Id, StringComparison.Ordinal))
                oldHost.DeviceId = null;
        }

        controller.HostFurnitureId = furniture.Id;
        furniture.DeviceId = controller.Id;
    }

    /// <summary>解除这个控制器与家具的绑定关系，控制器留在当前位置成为独立控制器。</summary>
    public void UnbindController(DeviceDto controller)
    {
        var host = HostOf(controller);
        if (host is not null && string.Equals(host.DeviceId, controller.Id, StringComparison.Ordinal))
            host.DeviceId = null;
        foreach (var f in Furniture.Where(f => string.Equals(f.DeviceId, controller.Id, StringComparison.Ordinal)))
            f.DeviceId = null;
        controller.HostFurnitureId = null;
    }

    /// <summary>解除家具与它控制器的绑定关系（控制器变成独立控制器）。</summary>
    public void UnbindFurniture(FurnitureDto furniture)
    {
        foreach (var d in Devices.Where(d =>
                     string.Equals(d.HostFurnitureId, furniture.Id, StringComparison.Ordinal)
                     || string.Equals(d.Id, furniture.DeviceId, StringComparison.Ordinal)))
        {
            if (string.Equals(d.HostFurnitureId, furniture.Id, StringComparison.Ordinal))
                d.HostFurnitureId = null;
        }
        furniture.DeviceId = null;
    }

    /// <summary>家具名下控制器绑定的真实设备 did（去重）。</summary>
    public List<string> DeviceDidsOf(FurnitureDto furniture) =>
        ControllersOf(furniture)
            .SelectMany(c => c.BoundDids ?? new List<string>())
            .Where(did => !string.IsNullOrWhiteSpace(did))
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>生成一个全文档唯一的家具分组 Id。</summary>
    public string NewFurnitureGroupId()
    {
        var used = new HashSet<string>(
            Furniture.Select(f => (f.GroupId ?? "").Trim()).Where(g => g.Length > 0),
            StringComparer.Ordinal);
        string id;
        do id = "g_" + Guid.NewGuid().ToString("N")[..8];
        while (used.Contains(id));
        return id;
    }

    /// <summary>这件家具所在分组的所有成员（未分组时只有它自己）。</summary>
    public List<FurnitureDto> FurnitureGroupOf(FurnitureDto furniture)
    {
        var gid = (furniture.GroupId ?? "").Trim();
        if (gid.Length == 0) return new List<FurnitureDto> { furniture };
        var list = Furniture.Where(f => string.Equals((f.GroupId ?? "").Trim(), gid, StringComparison.Ordinal)).ToList();
        return list.Count > 0 ? list : new List<FurnitureDto> { furniture };
    }

    /// <summary>这件家具是否真的和别的家具在同一组（至少两件）。</summary>
    public bool IsGrouped(FurnitureDto furniture) =>
        !string.IsNullOrWhiteSpace(furniture.GroupId) && FurnitureGroupOf(furniture).Count >= 2;

    /// <summary>
    /// 把多件同类家具合并为一组：每件家具的造型、位置、尺寸、角度都不变，
    /// 只是打上同一个分组 Id，之后选中 / 拖动 / 旋转都按整组处理；
    /// 这些家具各自的控制器合并成一台，真机绑定取并集，其余控制器从方案里移除。
    /// 返回作为主件的那件家具，不足两件或种类不一致时返回 null。
    /// </summary>
    public FurnitureDto? MergeFurniture(IReadOnlyList<FurnitureDto> sources)
    {
        // 已分组的家具顺手把同组其它成员一起带上，避免只并走半组
        var items = new List<FurnitureDto>();
        foreach (var f in sources.Where(f => f is not null && Furniture.Contains(f)))
        {
            if (!items.Contains(f)) items.Add(f);
            foreach (var sibling in FurnitureGroupOf(f))
                if (!items.Contains(sibling)) items.Add(sibling);
        }
        if (items.Count < 2) return null;
        var kind = items[0].Kind;
        if (items.Any(f => !string.Equals(f.Kind, kind, StringComparison.Ordinal))) return null;

        var primary = items[0];

        // 控制器：保留主件那台（主件没绑就用第一台），其余的绑定并进来后删掉
        var attached = Devices.Where(d =>
                items.Any(f => string.Equals(d.HostFurnitureId, f.Id, StringComparison.Ordinal))
                || items.Any(f => !string.IsNullOrWhiteSpace(f.DeviceId)
                                  && string.Equals(d.Id, f.DeviceId, StringComparison.Ordinal)))
            .Distinct()
            .ToList();
        var survivor = !string.IsNullOrWhiteSpace(primary.DeviceId)
            ? attached.FirstOrDefault(d => string.Equals(d.Id, primary.DeviceId, StringComparison.Ordinal))
            : null;
        survivor ??= attached.FirstOrDefault();

        var removedControllers = attached.Where(c => !ReferenceEquals(c, survivor)).ToList();
        if (survivor is not null)
        {
            var dids = new List<string>();
            var layers = new List<CurtainLayerDto>();
            foreach (var c in attached)
            {
                foreach (var did in c.BoundDids ?? new List<string>())
                    if (!string.IsNullOrWhiteSpace(did) && !dids.Contains(did, StringComparer.Ordinal))
                        dids.Add(did);
                foreach (var layer in c.CurtainLayers ?? new List<CurtainLayerDto>())
                {
                    var target = layers.FirstOrDefault(l => string.Equals(l.Role, layer.Role, StringComparison.Ordinal));
                    if (target is null) { target = new CurtainLayerDto { Role = layer.Role }; layers.Add(target); }
                    foreach (var m in layer.Motors)
                        if (!target.Motors.Any(x => string.Equals(x.Did, m.Did, StringComparison.Ordinal) && x.Siid == m.Siid))
                            target.Motors.Add(new CurtainMotorDto { Did = m.Did, Siid = m.Siid });
                }
            }
            survivor.BoundDids = dids;
            if (layers.Count > 0) survivor.CurtainLayers = layers;
        }

        foreach (var c in removedControllers)
            Devices.Remove(c);

        // 只打分组标记，不动任何一件的几何：
        // 柜子拼 L 形、灯带围一圈，合并后仍然保持原来的造型。
        var groupId = NewFurnitureGroupId();
        foreach (var f in items)
        {
            f.GroupId = groupId;
            f.DeviceId = null;
        }
        primary.DeviceId = survivor?.Id;
        foreach (var f in Furniture)
            if (!items.Contains(f) && removedControllers.Any(c => string.Equals(f.DeviceId, c.Id, StringComparison.Ordinal)))
                f.DeviceId = null;

        if (survivor is not null)
            survivor.HostFurnitureId = primary.Id;

        return primary;
    }

    /// <summary>解散这件家具所在的分组：各件恢复独立，控制器只留在原先挂靠的那一件上。</summary>
    public void UngroupFurniture(FurnitureDto furniture)
    {
        var gid = (furniture.GroupId ?? "").Trim();
        if (gid.Length == 0) return;
        var members = Furniture
            .Where(f => string.Equals((f.GroupId ?? "").Trim(), gid, StringComparison.Ordinal))
            .ToList();
        foreach (var f in members) f.GroupId = null;

        // 同组共用过一台控制器时，只让原来挂靠的那件继续带着它
        var controllerIds = members
            .Select(f => f.DeviceId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        foreach (var cid in controllerIds)
        {
            var ctrl = Devices.FirstOrDefault(d => string.Equals(d.Id, cid, StringComparison.Ordinal));
            var keeper = ctrl is null
                ? null
                : members.FirstOrDefault(f => string.Equals(f.Id, ctrl.HostFurnitureId, StringComparison.Ordinal))
                  ?? members.FirstOrDefault(f => string.Equals(f.DeviceId, cid, StringComparison.Ordinal));
            foreach (var f in members)
                if (string.Equals(f.DeviceId, cid, StringComparison.Ordinal) && !ReferenceEquals(f, keeper))
                    f.DeviceId = null;
        }
    }

    /// <summary>
    /// 分组关系自愈：清掉空 / 只剩一件的孤儿分组；同一台控制器被多件家具引用时
    /// 只保留挂靠件（或第一件）的那条引用。
    /// </summary>
    public void NormalizeFurnitureGroups()
    {
        foreach (var f in Furniture)
        {
            var gid = (f.GroupId ?? "").Trim();
            f.GroupId = gid.Length == 0 ? null : gid;
        }

        foreach (var group in Furniture
                     .Where(f => !string.IsNullOrWhiteSpace(f.GroupId))
                     .GroupBy(f => f.GroupId!, StringComparer.Ordinal)
                     .ToList())
        {
            if (group.Count() >= 2) continue;
            foreach (var f in group) f.GroupId = null;
        }

        foreach (var ctrl in Devices)
        {
            var refs = Furniture
                .Where(f => string.Equals(f.DeviceId, ctrl.Id, StringComparison.Ordinal))
                .ToList();
            if (refs.Count <= 1) continue;
            var keeper = refs.FirstOrDefault(f => string.Equals(f.Id, ctrl.HostFurnitureId, StringComparison.Ordinal))
                         ?? refs[0];
            foreach (var f in refs)
                if (!ReferenceEquals(f, keeper)) f.DeviceId = null;
        }
    }

    /// <summary>
    /// 读档 / 场景转换后的关系自愈：补齐家具 Id、清掉指向不存在对象的挂靠、
    /// 把灯具的主控制器反向挂到灯具上（老方案里两边的关联只写了一半）。
    /// </summary>
    public void EnsureRelations()
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in Furniture)
        {
            var id = f.Id?.Trim() ?? "";
            if (id.Length == 0 || !used.Add(id))
            {
                // 空的 / 重复的 Id 重新发放；先出现的保留原 Id
                do id = "f_" + Guid.NewGuid().ToString("N")[..8];
                while (used.Contains(id));
                used.Add(id);
            }
            f.Id = id;
        }

        // 分组关系先自愈：清掉空 / 单件的孤儿分组，同一台控制器只留一条挂靠引用
        NormalizeFurnitureGroups();

        // 去掉重复 / 空洞的控制器 Id，保证后续查找安全
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in Devices)
        {
            if (string.IsNullOrWhiteSpace(d.Id) || !seen.Add(d.Id))
            {
                var n = Devices.Count(x => x.Icon == d.Icon) + 1;
                string fresh;
                do fresh = $"{d.Icon}{n}_{Guid.NewGuid():N}"[..16];
                while (!seen.Add(fresh));
                d.Id = fresh;
            }
        }

        var controllerById = new Dictionary<string, DeviceDto>(StringComparer.Ordinal);
        foreach (var d in Devices) controllerById[d.Id] = d;
        foreach (var d in Devices)
        {
            if (!string.IsNullOrWhiteSpace(d.HostFurnitureId) && !used.Contains(d.HostFurnitureId))
                d.HostFurnitureId = null;
        }

        // 一件家具只绑一个控制器、一个控制器只属于一件家具：
        // 先认家具的主控制器（DeviceId），再认只写了 HostFurnitureId 的老挂靠，多出来的控制器解成独立控制器。
        var owner = new Dictionary<DeviceDto, FurnitureDto>();
        foreach (var f in Furniture)
        {
            if (string.IsNullOrWhiteSpace(f.DeviceId)) continue;
            if (!controllerById.TryGetValue(f.DeviceId, out var ctrl) || owner.ContainsKey(ctrl))
            {
                f.DeviceId = null;
                continue;
            }
            owner[ctrl] = f;
            ctrl.HostFurnitureId = f.Id;
        }
        foreach (var f in Furniture)
        {
            if (!string.IsNullOrWhiteSpace(f.DeviceId)) continue;
            var hosted = Devices.FirstOrDefault(d =>
                string.Equals(d.HostFurnitureId, f.Id, StringComparison.Ordinal) && !owner.ContainsKey(d));
            if (hosted is null) continue;
            owner[hosted] = f;
            f.DeviceId = hosted.Id;
        }
        foreach (var d in Devices)
        {
            if (!owner.TryGetValue(d, out var f))
            {
                d.HostFurnitureId = null;
                continue;
            }
            d.HostFurnitureId = f.Id;
        }
    }

    /// <summary>吊灯默认挂高：按 0.8m 长灯线从层高往下吊，灯罩底不低于 0.9m。</summary>
    public static double PendantDefaultZ(double h) =>
        Math.Round(Math.Max(0.9, AppSettingsStore.FloorPlanCeiling - h - 0.8), 2);

    /// <summary>老默认把吊灯贴着吊顶挂（灯线只剩十几厘米）：灯线短于 0.55m 的换成长灯线，已经拉长的保持。</summary>
    private void MigratePendantDefaultHeight()
    {
        var ceiling = AppSettingsStore.FloorPlanCeiling;
        foreach (var f in Furniture)
        {
            if (!string.Equals(f.Kind, nameof(FurnitureKind.PendantLamp), StringComparison.Ordinal)) continue;
            if (ceiling - f.Z - f.H > 0.55) continue;
            f.Z = PendantDefaultZ(f.H);
        }
    }

    /// <summary>
    /// 洞洞板默认挂高：挂在整面墙的中线偏上一点（板心在 55% 墙高处），按真实米记。
    /// 户型里的墙高是剖切高度（常见 1.05 / 1.5m），跟家具的真实高度不是一套尺，不能拿来减板高。
    /// </summary>
    public static double PegboardDefaultZ(double h) =>
        Math.Round(Math.Max(0.2, AppSettingsStore.FloorPlanCeiling * 0.55 - h / 2), 2);

    /// <summary>
    /// 老默认值换成新默认：上一版先按「剖切墙高减真实板高」落到墙脚三分之一，后来改成贴墙顶，
    /// 这两种算出来的位置都当作默认值抬到墙中偏上；用户自己拖过的高度不动。
    /// </summary>
    private void MigratePegboardDefaultHeight()
    {
        var wall = Walls.Count > 0 ? Walls[0].Height : WallHeight;
        if (wall < 0.4 || wall > 8) wall = 1.05;
        var ceiling = AppSettingsStore.FloorPlanCeiling;
        foreach (var f in Furniture)
        {
            if (!string.Equals(f.Kind, nameof(FurnitureKind.Pegboard), StringComparison.Ordinal)) continue;
            var lowerDefault = Math.Round(
                Math.Clamp(wall - Math.Max(0.15, f.H + 0.1), 0.2, Math.Max(0.2, wall - f.H)), 2);
            var topDefault = Math.Round(Math.Max(0.2, ceiling - f.H - 0.06), 2);
            if (Math.Abs(f.Z - lowerDefault) > 0.011 && Math.Abs(f.Z - topDefault) > 0.011) continue;
            f.Z = PegboardDefaultZ(f.H);
        }
    }

    /// <summary>老方案里一台橱柜可以同时带水槽和灶台；现在一台只放一样，这里按水槽优先收成单选。</summary>
    private void MigrateCounterTop()
    {
        foreach (var f in Furniture)
        {
            if (f.SinkAt >= 0 && f.StoveAt >= 0) f.StoveAt = -1;
        }
    }

    /// <summary>
    /// 老户型把朝向存在 Rotation 里，而且 90 / 270 会交换 W / D。
    /// 新版只认「正面 / 反面」：W / D 不动，用 Flipped 表示门 / 靠背在哪一侧。
    /// 这里把旧角度折算成一次翻转，写完再把 Rotation 清零。
    /// </summary>
    private void MigrateLegacyFurnitureOrientation()
    {
        foreach (var f in Furniture)
        {
            if (Math.Abs(f.Rotation) < 0.1) continue;
            var oldAngle = ((int)Math.Round(f.Rotation / 90d) * 90) % 360;
            if (oldAngle < 0) oldAngle += 360;
            var oldFront = FurnitureOrientation.FrontOfAngle(oldAngle);
            var baseAngle = FurnitureOrientation.Of(f.Kind, f.W, f.D, false).Angle;
            var baseFront = FurnitureOrientation.FrontOfAngle(baseAngle);
            // 旧正面与新基准正面相反才翻；垂直（老数据把柜门开在窄端）时取基准正面。
            f.Flipped = oldFront.X * baseFront.X + oldFront.Y * baseFront.Y < -0.5;
            f.Rotation = 0;
        }
    }

    /// <summary>
    /// 老户型把房间名挂在区域上；现在房间名只是自由文字，读旧文件时把有意义的名字转成文字标签，
    /// 免得打开后名字全没了。自动生成的「房间1/2…」不当名字迁移。
    /// </summary>
    private static void SeedLabelsFromRoomNames(FloorPlanDocument doc)
    {
        if (doc.RoomLabels.Count > 0 || doc.Rooms.Count == 0) return;
        foreach (var room in doc.Rooms)
        {
            if (room.Polygon.Count < 3 || string.IsNullOrWhiteSpace(room.Name)) continue;
            if (room.Name.StartsWith("房间", StringComparison.Ordinal)
                && room.Name.Length > 2
                && room.Name[2..].All(char.IsDigit)) continue;

            doc.RoomLabels.Add(new RoomLabelDto
            {
                Id = $"mig_{room.Id}",
                Text = room.Name.Trim(),
                X = Math.Round(room.LabelX ?? room.Polygon.Average(p => p.X), 3),
                Y = Math.Round(room.LabelY ?? room.Polygon.Average(p => p.Y), 3)
            });
        }
    }

    /// <summary>户型方案按账号存放：登录态在 accounts\&lt;uid&gt;\，未登录只在 guest 目录；退出登录不清账号目录，重新登录原账号还在。</summary>
    private static string StorageDir
    {
        get
        {
            AccountScopedData.ClaimLegacyFloorPlan();
            return AccountScopedData.Dir;
        }
    }

    public static string DefaultPath => Path.Combine(StorageDir, "floorplan.json");

    /// <summary>多方案目录：每个方案一个 json，便于来回切换。</summary>
    public static string PlansDir => Path.Combine(StorageDir, "floorplans");

    public static string PlanPath(string name) =>
        Path.Combine(PlansDir, SanitizeFileName(name) + ".json");

    /// <summary>
    /// 删除方案不直接擦文件：先挪进 backup\floorplans-retired\&lt;时间&gt;\ 留底，方案列表里立刻消失，
    /// 用户误删还能从备份找回。挪不动时先复制一份再删原文件，复制也失败就抛给调用方（原方案还在）。
    /// </summary>
    public static string? RetirePlan(string path)
    {
        if (!File.Exists(path)) return null;
        var dir = Path.Combine(AppPaths.Dir, "backup", "floorplans-retired", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(dir);
        var dest = Path.Combine(dir, Path.GetFileName(path));
        for (var i = 2; File.Exists(dest); i++)
            dest = Path.Combine(dir, Path.GetFileNameWithoutExtension(path) + $" ({i})" + Path.GetExtension(path));
        try
        {
            File.Move(path, dest);
        }
        catch
        {
            File.Copy(path, dest);
            try { File.Delete(path); }
            catch { /* 原文件被占用就留着，备份里已有一份 */ }
        }
        return dest;
    }

    /// <summary>家具配色只认棕 / 黑 / 白 / 灰四档，其他值（含老文件空值）一律落回灰。</summary>
    public static string NormalizeTone(string? tone) => tone switch
    {
        "Brown" or "Black" or "White" or "Gray" => tone,
        _ => "Gray"
    };

    public static string SanitizeFileName(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var sb = new System.Text.StringBuilder();
        foreach (var ch in (name ?? "").Trim())
        {
            if (Array.IndexOf(bad, ch) >= 0) continue;
            sb.Append(ch);
        }
        var s = sb.ToString();
        return string.IsNullOrWhiteSpace(s) ? "户型" : s;
    }

    /// <summary>列出已保存方案（按文件名排序）。</summary>
    public static IReadOnlyList<(string Name, string Path)> ListPlans()
    {
        var list = new List<(string, string)>();
        try
        {
            if (!Directory.Exists(PlansDir)) return list;
            foreach (var file in Directory.GetFiles(PlansDir, "*.json"))
            {
                list.Add((Path.GetFileNameWithoutExtension(file), file));
            }
        }
        catch { }
        list.Sort((a, b) => string.CompareOrdinal(a.Item1, b.Item1));
        return list;
    }

    /// <summary>复制方案时的副本名：原名 副本、原名 副本 2 … 避开已有文件。</summary>
    public static string UniqueCopyPlanName(string name)
    {
        var baseName = string.IsNullOrWhiteSpace(name) ? "户型" : name.Trim();
        var candidate = $"{baseName} 副本";
        for (var i = 2; File.Exists(PlanPath(candidate)); i++)
            candidate = $"{baseName} 副本 {i}";
        return candidate;
    }

    /// <summary>把文档写入方案目录，返回落盘路径。</summary>
    public string SaveAsPlan(string name)
    {
        var path = PlanPath(name);
        Name = string.IsNullOrWhiteSpace(name) ? Name : name;
        Save(path);
        return path;
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, ToJson());
    }

    public static FloorPlanDocument Load(string path) => FromJson(File.ReadAllText(path));

    /// <summary>
    /// 把默认户型恢复成最初出厂的「云汀样板间」：直接用内置样板间覆盖默认户型文件。
    /// 只动默认户型，方案目录里另存的方案不受影响。
    /// </summary>
    public static FloorPlanDocument ResetDefault()
    {
        var doc = FromScene(FloorPlanSamples.CreateShowroom());
        try { doc.Save(DefaultPath); } catch { /* 写不进去就先用内存里这份 */ }
        return doc;
    }

    /// <summary>
    /// 读取默认户型文件；不存在时从内置「云汀样板间」生成一份。
    /// 如果文件还是最早那套内置样张（数量与独有区域 id 都对得上），升级后直接换成样板间；
    /// 换之前先留一份 floorplan.legacy.json，用户自己改过、另存过的方案不动。
    /// 已经是样板间、但还停在「没门 + 茶几横放」那一版的，就地补门洞、转茶几，其余内容原样保留；
    /// 仍然是未改动过的旧版样板间（厨房橱柜还在墙外那一版）时，整套换成重新摆位后的新样板间。
    /// </summary>
    public static FloorPlanDocument LoadDefault()
    {
        var path = DefaultPath;
        if (File.Exists(path))
        {
            try
            {
                var existing = Load(path);
                if (!IsLegacyBuiltInSample(existing))
                {
                    // 未改动过的旧版样板间（或上一版重排后的样板间）：整套换成当前最新布置
                    if (IsUntouchedShowroomV1(existing) || IsUntouchedShowroomV2(existing) || IsUntouchedShowroomV3(existing))
                    {
                        var backup = Path.Combine(StorageDir, "floorplan.prev-showroom.json");
                        try { if (!File.Exists(backup)) File.Copy(path, backup); } catch { /* 备份失败不拦升级 */ }
                        var relaid = FromScene(FloorPlanSamples.CreateShowroom());
                        try { relaid.Save(path); } catch { /* 写不进去就先用内存里这份 */ }
                        return relaid;
                    }

                    // 用户自己改过的方案只做就地小修：补门洞、转茶几、把跑出墙外的橱柜挪回墙内
                    var upgraded = false;
                    try { upgraded = UpgradeBuiltInShowroom(existing); } catch { /* 对不上就保持原样 */ }
                    if (upgraded)
                    {
                        // 升级前留一份原件，已经有了就不覆盖，免得把更早的备份冲掉
                        var backup = Path.Combine(StorageDir, "floorplan.prev-showroom.json");
                        try { if (!File.Exists(backup)) File.Copy(path, backup); } catch { /* 备份失败不拦升级 */ }
                        try { existing.Save(path); } catch { /* 写不进去就先用内存里这份 */ }
                    }
                    return existing;
                }

                try { File.Copy(path, Path.Combine(StorageDir, "floorplan.legacy.json"), overwrite: true); } catch { }
                var replaced = FromScene(FloorPlanSamples.CreateShowroom());
                try { replaced.Save(path); } catch { /* 写不进去就先用内存里这份 */ }
                return replaced;
            }
            catch { /* 文件损坏则重新生成 */ }
        }
        var doc = FromScene(FloorPlanSamples.CreateShowroom());
        try { doc.Save(path); } catch { /* 首次生成失败不阻塞 */ }
        return doc;
    }

    /// <summary>
    /// 样板间的迭代修订：补回室内门洞、把横放的茶几转正；阳台窗帘从客厅和阳台之间挪到阳台外窗两侧，
    /// 客厅电视抬到壁挂高度并贴回墙面。只认原始那套尺寸，用户自己编辑过的地方不动；改完返回 true。
    /// </summary>
    private static bool UpgradeBuiltInShowroom(FloorPlanDocument doc)
    {
        if (!string.Equals(doc.Name, "云汀样板间", StringComparison.Ordinal)) return false;
        var changed = false;

        changed |= MergeDoor(doc, true, 3.8, (0, 1.2), (2.1, 3.8), 1.2, 2.1);      // 主卧
        changed |= MergeDoor(doc, true, 3.8, (3.8, 4.6), (5.5, 7.2), 4.6, 5.5);    // 次卧
        changed |= MergeDoor(doc, true, 2.8, (7.2, 7.5), (8.4, 9.4), 7.5, 8.4);    // 厨房
        changed |= MergeDoor(doc, true, 5.0, (0, 1.4), (2.2, 3.4), 1.4, 2.2);      // 卫生间
        changed |= MergeDoor(doc, false, 3.4, (7.2, 8.2), (9.1, 10.2), 8.2, 9.1); // 儿童房

        // 客厅茶几：原来长边和沙发垂直，转成和沙发平行；中心点不动，还在吊灯正下方
        foreach (var f in doc.Furniture)
        {
            if (!string.Equals(f.Kind, "CoffeeTable", StringComparison.Ordinal)) continue;
            if (Math.Abs(f.X - 4.75) > 0.01 || Math.Abs(f.Y - 6.95) > 0.01) continue;
            if (Math.Abs(f.W - 0.85) > 0.01 || Math.Abs(f.D - 0.55) > 0.01) continue;
            f.X = 4.90;
            f.Y = 6.80;
            f.W = 0.55;
            f.D = 0.85;
            changed = true;
        }

        // 阳台窗帘：原来挂在客厅与阳台的交界处（y≈10.1），像一道帘子把阳台隔成两半；
        // 挪到阳台外窗两侧，按左右重新排开。只认原来那一对位置，自己挪过的帘子不动。
        var balconyCurtains = doc.Furniture
            .Where(f => string.Equals(f.Kind, "Curtain", StringComparison.Ordinal)
                        && f.Y > 9.9 && f.Y < 10.35
                        && f.X > 3.9 && f.X < 6.2)
            .OrderBy(f => f.X)
            .ToList();
        for (var i = 0; i < balconyCurtains.Count && i < 2; i++)
        {
            balconyCurtains[i].X = i == 0 ? 3.60 : 6.50;
            balconyCurtains[i].Y = 11.28;
            changed = true;
        }

        // 客厅电视：底边原来只有 0.40m，还带着一根悬空的底座；抬到壁挂高度，背面也贴回墙面。
        foreach (var f in doc.Furniture)
        {
            if (!string.Equals(f.Kind, "Tv", StringComparison.Ordinal)) continue;
            if (Math.Abs(f.X - 3.55) > 0.02 || Math.Abs(f.Y - 6.52) > 0.02) continue;
            if (Math.Abs(f.W - 0.05) > 0.02 || Math.Abs(f.D - 1.35) > 0.02) continue;
            f.X = 3.47;
            f.Y = 6.60;
            f.Z = 0.75;
            changed = true;
        }

        // 用户自己改过的旧样板间不做整屋重排，但东墙那组水槽橱柜原先写到了墙外（X=9.55），
        // 这里只把它挪回东墙内侧，其余布置保持原样。
        foreach (var f in doc.Furniture)
        {
            if (!string.Equals(f.Kind, "KitchenCounter", StringComparison.Ordinal)) continue;
            if (Math.Abs(f.X - 9.55) > 0.01 || Math.Abs(f.Y - 0.80) > 0.01) continue;
            if (Math.Abs(f.W - 0.55) > 0.01 || Math.Abs(f.D - 1.45) > 0.01) continue;
            f.X = 8.80;
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// 未改动过的旧版「云汀样板间」布置指纹：房间 / 墙体 / 家具 / 设备数量，
    /// 加上各字段合计与那组写到墙外的橱柜坐标，全部对上才认定可以整份换成新布置。
    /// </summary>
    private static bool IsUntouchedShowroomV1(FloorPlanDocument doc)
    {
        if (!string.Equals(doc.Name, "云汀样板间", StringComparison.Ordinal)) return false;
        if (doc.Rooms.Count != 10 || doc.Walls.Count != 20 ||
            doc.Furniture.Count != 55 || doc.Devices.Count != 14) return false;

        var strayCounter = doc.Furniture.Any(f =>
            string.Equals(f.Kind, "KitchenCounter", StringComparison.Ordinal) &&
            (Math.Abs(f.X - 9.55) < 0.005 || Math.Abs(f.X - 8.80) < 0.005) &&
            Math.Abs(f.Y - 0.80) < 0.005 &&
            Math.Abs(f.W - 0.55) < 0.005 &&
            Math.Abs(f.D - 1.45) < 0.005);
        if (!strayCounter) return false;
        if (doc.Furniture.Count(f => f.Flipped) != 11) return false;
        if (doc.Furniture.Sum(f => f.SinkAt) != 53 || doc.Furniture.Sum(f => f.StoveAt) != -53) return false;

        static bool Near(double actual, double expected) => Math.Abs(actual - expected) < 0.005;

        var sumX = doc.Furniture.Sum(f => f.X);
        return (Near(sumX, 257.54) || Near(sumX, 256.79))
            && Near(doc.Furniture.Sum(f => f.Y), 284.25)
            && Near(doc.Furniture.Sum(f => f.W), 38.06)
            && Near(doc.Furniture.Sum(f => f.D), 47.25)
            && Near(doc.Devices.Sum(d => d.X), 69.85)
            && Near(doc.Devices.Sum(d => d.Y), 58.00)
            && Near(doc.Devices.Sum(d => d.Z), 23.15)
            && Near(doc.Walls.Sum(w => w.At), 113.80)
            && Near(doc.Walls.Sum(w => w.From), 70.40)
            && Near(doc.Walls.Sum(w => w.To), 143.60)
            && doc.Walls.Sum(w => w.Openings.Count) == 6;
    }

    /// <summary>
    /// 上一版整体重排后的「云汀样板间」（玄关还有绿植、衣柜较短、沙发电视柜较短那一版）的未改动指纹。
    /// 同样按数量、关键家具坐标与尺寸合计校验，用户动过任何一件就保持原样。
    /// </summary>
    private static bool IsUntouchedShowroomV2(FloorPlanDocument doc)
    {
        if (!string.Equals(doc.Name, "云汀样板间", StringComparison.Ordinal)) return false;
        if (doc.Rooms.Count != 10 || doc.Walls.Count != 20 ||
            doc.Furniture.Count != 55 || doc.Devices.Count != 14) return false;

        bool Has(string kind, double x, double y, double w, double d) => doc.Furniture.Any(f =>
            string.Equals(f.Kind, kind, StringComparison.Ordinal) &&
            Math.Abs(f.X - x) < 0.005 && Math.Abs(f.Y - y) < 0.005 &&
            Math.Abs(f.W - w) < 0.005 && Math.Abs(f.D - d) < 0.005);

        if (!Has("KitchenCounter", 8.00, 0.10, 1.35, 0.58)) return false;
        if (!Has("KitchenCounter", 8.80, 0.68, 0.55, 1.48)) return false;
        if (!Has("Plant", 7.26, 3.10, 0.30, 0.30)) return false;
        if (doc.Furniture.Count(f => f.Flipped) != 11) return false;
        if (doc.Furniture.Sum(f => f.SinkAt) != 53 || doc.Furniture.Sum(f => f.StoveAt) != -53) return false;

        static bool Near(double actual, double expected) => Math.Abs(actual - expected) < 0.005;

        return Near(doc.Furniture.Sum(f => f.X), 255.16)
            && Near(doc.Furniture.Sum(f => f.Y), 282.53)
            && Near(doc.Furniture.Sum(f => f.W), 38.42)
            && Near(doc.Furniture.Sum(f => f.D), 46.89)
            && Near(doc.Devices.Sum(d => d.X), 69.93)
            && Near(doc.Devices.Sum(d => d.Y), 56.97)
            && Near(doc.Devices.Sum(d => d.Z), 23.15)
            && Near(doc.Walls.Sum(w => w.At), 113.80)
            && Near(doc.Walls.Sum(w => w.From), 70.40)
            && Near(doc.Walls.Sum(w => w.To), 143.60)
            && doc.Walls.Sum(w => w.Openings.Count) == 6;
    }

    /// <summary>
    /// 刚做完加长调整、但柜体离墙只有几毫米的「云汀样板间」指纹；整份换成柜体收回墙内的版本。
    /// </summary>
    private static bool IsUntouchedShowroomV3(FloorPlanDocument doc)
    {
        if (!string.Equals(doc.Name, "云汀样板间", StringComparison.Ordinal)) return false;
        if (doc.Rooms.Count != 10 || doc.Walls.Count != 20 ||
            doc.Furniture.Count != 54 || doc.Devices.Count != 14) return false;

        bool Has(string kind, double x, double y, double w, double d) => doc.Furniture.Any(f =>
            string.Equals(f.Kind, kind, StringComparison.Ordinal) &&
            Math.Abs(f.X - x) < 0.005 && Math.Abs(f.Y - y) < 0.005 &&
            Math.Abs(f.W - w) < 0.005 && Math.Abs(f.D - d) < 0.005);

        if (!Has("KitchenCounter", 8.00, 0.10, 1.35, 0.58)) return false;
        if (!Has("KitchenCounter", 8.80, 0.68, 0.55, 1.48)) return false;
        if (!Has("Wardrobe", 0.06, 1.15, 0.55, 2.40)) return false;
        if (!Has("Wardrobe", 6.60, 1.15, 0.55, 2.40)) return false;
        if (!Has("Bookshelf", 3.86, 2.30, 0.28, 0.80)) return false;
        if (!Has("Bookshelf", 3.06, 7.30, 0.28, 0.75)) return false;
        if (!Has("Dresser", 9.05, 4.35, 0.30, 0.60)) return false;
        if (!Has("Dresser", 9.05, 7.15, 0.30, 1.55)) return false;
        if (!Has("TvCabinet", 3.46, 5.85, 0.32, 2.20)) return false;
        if (!Has("Sofa", 6.15, 5.75, 0.95, 2.40)) return false;
        if (!Has("Vanity", 0.06, 6.15, 0.55, 0.90)) return false;
        if (doc.Furniture.Count(f => f.Flipped) != 11) return false;

        static bool Near(double actual, double expected) => Math.Abs(actual - expected) < 0.02;

        return Near(doc.Furniture.Sum(f => f.X), 247.90)
            && Near(doc.Furniture.Sum(f => f.Y), 276.38)
            && Near(doc.Furniture.Sum(f => f.W), 38.12)
            && Near(doc.Furniture.Sum(f => f.D), 49.99)
            && Near(doc.Devices.Sum(d => d.X), 69.93)
            && Near(doc.Devices.Sum(d => d.Y), 56.77)
            && Near(doc.Devices.Sum(d => d.Z), 23.15)
            && Near(doc.Walls.Sum(w => w.At), 113.80)
            && Near(doc.Walls.Sum(w => w.From), 70.40)
            && Near(doc.Walls.Sum(w => w.To), 143.60)
            && doc.Walls.Sum(w => w.Openings.Count) == 6;
    }

    private static bool MergeDoor(
        FloorPlanDocument doc,
        bool alongX,
        double at,
        (double From, double To) left,
        (double From, double To) right,
        double doorFrom,
        double doorTo)
    {
        var a = doc.Walls.FirstOrDefault(w => IsSameWall(w, alongX, at, left.From, left.To));
        var b = doc.Walls.FirstOrDefault(w => IsSameWall(w, alongX, at, right.From, right.To));
        if (a is null || b is null || ReferenceEquals(a, b)) return false;

        a.From = Math.Min(left.From, right.From);
        a.To = Math.Max(left.To, right.To);
        a.Openings ??= new();
        a.Openings.RemoveAll(o => string.Equals(o.Kind, "Door", StringComparison.OrdinalIgnoreCase));
        a.Openings.Add(new OpeningDto
        {
            From = doorFrom,
            To = doorTo,
            Sill = 0,
            Top = 2.05,
            Kind = "Door",
            Category = OpeningDto.CategoryInnerDoor
        });
        doc.Walls.Remove(b);
        return true;
    }

    private static bool IsSameWall(
        WallDto wall,
        bool alongX,
        double at,
        double from,
        double to) =>
        wall.AlongX == alongX &&
        Math.Abs(wall.At - at) < 0.01 &&
        Math.Abs(Math.Min(wall.From, wall.To) - Math.Min(from, to)) < 0.01 &&
        Math.Abs(Math.Max(wall.From, wall.To) - Math.Max(from, to)) < 0.01;

    /// <summary>最早那套内置样张的结构签名：房间 / 墙 / 家具 / 设备数量与两个独有区域 id 全对上才认定。</summary>
    private static bool IsLegacyBuiltInSample(FloorPlanDocument doc) =>
        doc.Rooms.Count == 21 &&
        doc.Walls.Count == 64 &&
        doc.Furniture.Count == 73 &&
        doc.Devices.Count == 14 &&
        doc.Rooms.Any(r => string.Equals(r.Id, "ac_platform", StringComparison.Ordinal)) &&
        doc.Rooms.Any(r => string.Equals(r.Id, "side_bay", StringComparison.Ordinal));

    /// <summary>空户型：给定尺寸，无房间。</summary>
    public static FloorPlanDocument CreateBlank(double width = 10, double depth = 9) => new()
    {
        Name = "新户型",
        Subtitle = $"{width * depth:0}㎡",
        Width = width,
        Depth = depth
    };

    // ---------- 颜色与枚举工具 ----------

    public static string ColorToHex(SKColor color) =>
        $"#{color.Red:X2}{color.Green:X2}{color.Blue:X2}";

    public static SKColor? HexToColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        var s = hex.Trim();
        if (s.StartsWith('#')) s = s[1..];
        if (s.Length != 6) return null;
        try
        {
            return new SKColor(
                Convert.ToByte(s[..2], 16),
                Convert.ToByte(s[2..4], 16),
                Convert.ToByte(s[4..6], 16));
        }
        catch { return null; }
    }

    private static T ParseEnum<T>(string? value, T fallback) where T : struct, Enum
    {
        if (value is not null && Enum.TryParse<T>(value, ignoreCase: true, out var parsed))
            return parsed;
        return fallback;
    }
}
