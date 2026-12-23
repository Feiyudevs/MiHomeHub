/**
 * 与 MiHomeHub.FloorPlan.FloorPlanDocument 的 JSON 对齐。
 * 坐标单位米，平面坐标原点在户型左上角，Y 向下。
 */

export interface PlanPoint {
  X: number;
  Y: number;
}

export interface PlanRoom {
  Id: string;
  Name: string;
  Polygon: PlanPoint[];
  FloorColor?: string | null;
  Pattern?: string;
  ShowLabel?: boolean;
  LabelX?: number | null;
  LabelY?: number | null;
}

export interface PlanOpening {
  From: number;
  To: number;
  Sill: number;
  Top: number;
  Kind?: string;
  HingeAtEnd?: boolean;
  Side?: number;
  Category?: string | null;
  /** 窗型：Normal / Floor / Bay。老方案没有这一项，按窗台标高回推。 */
  WindowStyle?: string | null;
  /** 这扇窗默认带不带窗帘：缺省 / null 都按带帘处理。 */
  HasCurtain?: boolean | null;
  /** 窗帘是否铺满整面墙：缺省 / null 都按只盖洞口处理。 */
  CurtainFullWall?: boolean | null;
  /** 3D 门扇配色：Brown / Black / White / Gray；缺省 = 老方案，大门按 DarkMainDoor 回退、其余白色。 */
  Tone?: string | null;
}

export interface PlanWall {
  AlongX: boolean;
  At: number;
  From: number;
  To: number;
  Thickness: number;
  Height: number;
  Material?: string;
  Openings?: PlanOpening[];
}

export interface PlanFurniture {
  Id?: string;
  Kind: string;
  X: number;
  Y: number;
  W: number;
  D: number;
  H: number;
  Z?: number;
  Color?: string | null;
  Rotation?: number;
  /** true = 正面翻到另一侧；W / D 仍是世界包围盒，不交换。 */
  Flipped?: boolean;
  /** 岛台 / 餐桌带不带凳子：缺省按带处理，老户型不受影响。 */
  WithSeats?: boolean;
  Glow?: number;
  /** 绕自身中心额外旋转的角度（度，顺时针为正）：0 = 默认朝向。 */
  Angle?: number;
  /** 水槽落在台面的哪一处：-1 不放，0 / 1 / 2 = 左 / 中 / 右。与灶台互斥。 */
  SinkAt?: number;
  /** 灶台落在台面的哪一处：-1 不放，0 / 1 / 2 = 左 / 中 / 右。与水槽互斥。 */
  StoveAt?: number;
  /** 绑定的设备点位 Id：灯具开着时这一件才发光，空 = 不跟设备走（常亮）。 */
  DeviceId?: string;
  /** 洞洞板沿板边做一圈灯带：同样可以绑设备点位，设备开着才亮。 */
  EdgeLight?: boolean;
  /** 洞洞板板面颜色：false / 缺省 = 白色，true = 黑色。 */
  DarkBoard?: boolean;
  /** 吸顶灯造型：false / 缺省 = 圆形，true = 方形。只对吸顶灯有效。 */
  SquareLamp?: boolean;
  /** 家具配色：Brown / Black / White / Gray（缺省 = Gray）。 */
  Tone?: string;
}

/** 窗帘点位的帘层：单层只有布帘，双层是布帘 + 纱帘各绑一台电机。 */
export interface PlanCurtainLayer {
  Role?: string;
  Motors?: Array<{ Did?: string; Siid?: number }>;
}

export interface PlanDevice {
  Id: string;
  Name: string;
  Icon: string;
  X: number;
  Y: number;
  Z: number;
  RoomId?: string;
  IsOn: boolean;
  /** 挂靠的家具 Id（与家具上的 DeviceId 成对出现；老方案只有这一边时兜底）。 */
  HostFurnitureId?: string | null;
  BoundDids?: string[];
  CurtainLayers?: PlanCurtainLayer[] | null;
}

export interface PlanRoomLabel {
  Id: string;
  Text: string;
  X: number;
  Y: number;
}

/**
 * 控制器快捷面板描述：与 MiHomeHub.FloorPlan.FloorPlanDeviceControl 对齐。
 * 宿主按绑定的真机规格拼好这一份推给网页，网页只照着铺控件；
 * 没有这份描述（样板间 / 未绑真机）时按设备图标给默认演示面板。
 */
export interface PlanControlSlider {
  Key: string;
  Label: string;
  Value: number;
  Min: number;
  Max: number;
  Step: number;
  Unit?: string | null;
}

export interface PlanControlOption {
  Value: number;
  Label: string;
}

export interface PlanControlChips {
  Key: string;
  Label: string;
  Value: number;
  Options: PlanControlOption[];
}

export interface PlanControlFunction {
  Key: string;
  Label: string;
  On: boolean;
}

export interface PlanControlAction {
  Key: string;
  Label: string;
}

export interface PlanDeviceControl {
  Kind: string;
  Bound: boolean;
  Online: boolean;
  Power?: boolean | null;
  Sliders?: PlanControlSlider[] | null;
  Steppers?: PlanControlSlider[] | null;
  Chips?: PlanControlChips[] | null;
  Functions?: PlanControlFunction[] | null;
  Actions?: PlanControlAction[] | null;
  StatusText?: string | null;
}

export interface PlanDocument {
  Version?: number;
  Name: string;
  Subtitle?: string;
  MinX?: number;
  MinY?: number;
  Width?: number;
  Depth?: number;
  WallHeight?: number;
  DarkMainDoor?: boolean;
  Rooms: PlanRoom[];
  Walls: PlanWall[];
  Furniture: PlanFurniture[];
  Devices: PlanDevice[];
  RoomLabels?: PlanRoomLabel[];
  /** 户型编辑器划出的房间区域（多边形，米）：同一房间可有多块。 */
  RoomAreas?: PlanRoomArea[];
  /** 每个房间的展示样式：3D 房间文字（DisplayName）与配色，按真实房间名对应。 */
  RoomStyles?: PlanRoomStyle[];
}

/** 一块房间区域：Points 是整体轮廓多边形（有它时优先用）；X / Y 是包围盒左上角，W / H 是宽高（米）。 */
export interface PlanRoomArea {
  Id: string;
  Name: string;
  X: number;
  Y: number;
  W: number;
  H: number;
  Points?: Array<{ X: number; Y: number }>;
}

/** 房间样式：DisplayName 空 = 用真实房间名。 */
export interface PlanRoomStyle {
  Name: string;
  DisplayName?: string;
  Color?: string;
}

/** 窗型：普通窗（窗台抬高一截）/ 落地窗（窗台到地）/ 飘窗（窗台往墙外挑出一段）。 */
export type WindowStyle = 'Normal' | 'Floor' | 'Bay';

/** 飘窗往墙外挑出的深度（米）：与 C# 的 FloorPlanDocument.OpeningDto.BayDepth 保持一致。 */
export const BAY_DEPTH = 0.55;

/** 取窗型：老方案没写过这一项时按窗台标高回推——压到地的就是落地窗。 */
export function resolveWindowStyle(o: PlanOpening): WindowStyle {
  const style = (o.WindowStyle || '').toLowerCase();
  if (style === 'bay') return 'Bay';
  if (style === 'floor') return 'Floor';
  if (style === 'normal') return 'Normal';
  return o.Sill <= 0.02 ? 'Floor' : 'Normal';
}

export interface Bounds {
  minX: number;
  maxX: number;
  minY: number;
  maxY: number;
  centerX: number;
  centerZ: number;
  width: number;
  depth: number;
}

export function normalizePlan(raw: unknown): PlanDocument {
  const src = (raw ?? {}) as Partial<PlanDocument> & Record<string, unknown>;
  const num = (v: unknown, fallback = 0): number =>
    typeof v === 'number' && Number.isFinite(v) ? v : fallback;

  const rooms = Array.isArray(src.Rooms) ? src.Rooms : [];
  const walls = Array.isArray(src.Walls) ? src.Walls : [];
  const furniture = Array.isArray(src.Furniture) ? src.Furniture : [];
  const devices = Array.isArray(src.Devices) ? src.Devices : [];

  return {
    Version: num(src.Version, 1),
    Name: typeof src.Name === 'string' && src.Name.trim() ? src.Name : '我的户型',
    Subtitle: typeof src.Subtitle === 'string' ? src.Subtitle : '',
    MinX: num(src.MinX),
    MinY: num(src.MinY),
    Width: num(src.Width, 8),
    Depth: num(src.Depth, 8),
    WallHeight: num(src.WallHeight, 2.7),
    DarkMainDoor: Boolean(src.DarkMainDoor),
    Rooms: rooms
      .map((r) => ({
        ...r,
        Id: String(r.Id ?? ''),
        Name: String(r.Name ?? ''),
        Polygon: Array.isArray(r.Polygon)
          ? r.Polygon.filter(
              (p): p is PlanPoint => !!p && Number.isFinite(p.X) && Number.isFinite(p.Y),
            ).map((p) => ({ X: p.X, Y: p.Y }))
          : [],
        Pattern: r.Pattern ?? 'Wood',
        ShowLabel: r.ShowLabel !== false,
      }))
      .filter((r) => r.Polygon.length >= 3),
    Walls: walls
      .map((w) => ({
        ...w,
        AlongX: Boolean(w.AlongX),
        At: num(w.At),
        From: num(w.From),
        To: num(w.To),
        Thickness: num(w.Thickness, 0.08),
        Height: num(w.Height, 2.7),
        Material: w.Material === 'Solid' ? 'Solid' : 'Glass',
        Openings: Array.isArray(w.Openings)
          ? w.Openings.map((o) => ({
              ...o,
              From: num(o.From),
              To: num(o.To),
              Sill: Math.max(0, num(o.Sill)),
              Top: Math.max(0, num(o.Top)),
              Kind: o.Kind ?? 'Door',
              HingeAtEnd: Boolean(o.HingeAtEnd),
              Side: o.Side === -1 ? -1 : 1,
              HasCurtain: o.HasCurtain !== false,
              CurtainFullWall: Boolean(o.CurtainFullWall),
            }))
          : [],
      }))
      .filter((w) => Math.abs(w.To - w.From) > 0.01),
    Furniture: furniture
      .map((f) => ({
        ...f,
        Kind: String(f.Kind ?? 'Box'),
        X: num(f.X),
        Y: num(f.Y),
        W: Math.max(0.02, num(f.W, 0.5)),
        D: Math.max(0.02, num(f.D, 0.5)),
        H: Math.max(0.01, num(f.H, 0.5)),
        Z: num(f.Z),
        Rotation: num(f.Rotation),
        Flipped: Boolean(f.Flipped),
        WithSeats: f.WithSeats !== false,
        Glow: num(f.Glow, 1),
        Angle: num(f.Angle),
        SinkAt: num(f.SinkAt, 1),
        StoveAt: num(f.StoveAt, -1),
        EdgeLight: Boolean(f.EdgeLight),
        DarkBoard: Boolean(f.DarkBoard),
        SquareLamp: Boolean(f.SquareLamp),
        Tone: f.Tone === 'Brown' || f.Tone === 'Black' || f.Tone === 'White' || f.Tone === 'Gray'
          ? f.Tone
          : 'Gray',
      }))
      .filter((f) => f.W > 0 && f.D > 0 && f.H > 0),
    Devices: devices
      .map((d) => ({
        ...d,
        Id: String(d.Id ?? cryptoId()),
        Name: String(d.Name ?? '设备'),
        Icon: String(d.Icon ?? 'Light'),
        X: num(d.X),
        Y: num(d.Y),
        Z: num(d.Z, 2.4),
        RoomId: String(d.RoomId ?? ''),
        IsOn: Boolean(d.IsOn),
        // 帘层只认布帘 / 纱帘两种；老点位没有这个字段时给空数组，3D 里按单层布帘处理。
        CurtainLayers: Array.isArray(d.CurtainLayers)
          ? d.CurtainLayers
              .map((layer) => ({
                Role: layer?.Role === 'Sheer' ? 'Sheer' : 'Blackout',
                Motors: Array.isArray(layer?.Motors)
                  ? layer.Motors
                      .map((motor) => ({ Did: String(motor?.Did ?? ''), Siid: Number(motor?.Siid) || 0 }))
                      .filter((motor) => motor.Did)
                  : [],
              }))
          : [],
      }))
      .filter((d) => Number.isFinite(d.X) && Number.isFinite(d.Y)),
    RoomLabels: Array.isArray(src.RoomLabels)
      ? src.RoomLabels.map((l) => ({
          Id: String(l.Id ?? ''),
          Text: String(l.Text ?? ''),
          X: num(l.X),
          Y: num(l.Y),
        }))
      : [],
    RoomAreas: Array.isArray(src.RoomAreas)
      ? src.RoomAreas.map((a) => ({
          Id: String(a.Id ?? ''),
          Name: String(a.Name ?? ''),
          X: num(a.X),
          Y: num(a.Y),
          W: Math.max(0, num(a.W)),
          H: Math.max(0, num(a.H)),
          Points: Array.isArray(a.Points)
            ? a.Points.map((p: { X?: unknown; Y?: unknown }) => ({ X: num(p.X), Y: num(p.Y) }))
            : [],
        })).filter((a) => {
          if (a.Name.trim() === '') return false;
          if (a.Points.length >= 3) return true;
          return a.W > 0.01 && a.H > 0.01;
        })
      : [],
    RoomStyles: Array.isArray(src.RoomStyles)
      ? src.RoomStyles.map((s) => ({
          Name: String(s.Name ?? '').trim(),
          DisplayName: String(s.DisplayName ?? '').trim(),
          Color: String(s.Color ?? '').trim(),
        })).filter((s) => s.Name !== '')
      : [],
  };
}

let idSeq = 0;
function cryptoId(): string {
  idSeq += 1;
  return `dev_${idSeq}`;
}
