import * as THREE from 'three';
import type { PlanDevice, PlanDocument, PlanPoint, PlanWall, WindowStyle } from './types';
import { BAY_DEPTH, resolveWindowStyle } from './types';
import { Materials } from './materials';

/**
 * 3D 落地窗帘：每个窗洞都挂一幅帘子。
 *
 * - 布帘 / 纱帘按最近的窗帘点位来：点位只有一层就单层布帘，两层就是布帘 + 纱帘；
 * - 附近没有窗帘点位的窗洞也挂一幅合拢的布帘，和平面预览的处理一致；
 * - 两片帘布从中线合拢的位置各自收到洞口两侧，开合按设备状态做缓动动画。
 */

type CurtainRole = 'Blackout' | 'Sheer';
export type CurtainCommand = 'open' | 'pause' | 'close';

/** 窗帘点位离窗洞多远以内才算这扇窗的帘子（和平面预览同口径）。 */
const MATCH_DISTANCE = 2.2;
const TRAVEL_DURATION = 6000;
/** 本地开 / 关指令后，先按本地动画走，别被宿主晚到的旧开合度拉回去。 */
const COMMAND_HOLD = 6800;
/** 暂停后多等一会儿：真机停稳、宿主读到实际位置再校正。 */
const PAUSE_HOLD = 12000;
/** 帘子下摆离地高度：落地窗帘不真的扫地。 */
const PANEL_BOTTOM = 0.02;
/** 帘杆离墙顶的距离。 */
const ROD_GAP = 0.07;
/** 帘子左右各压过洞口一点。 */
const SIDE_OVERHANG = 0.05;

interface WindowSpec {
  wall: PlanWall;
  a: number;
  b: number;
  /** 这面墙当前可见的顶高（已按层高归一化、已剖切）。 */
  wallTop: number;
  /** 洞口底 / 顶标高（已按墙高收过），飘窗帘子要挂在这段里。 */
  sill: number;
  top: number;
  style: WindowStyle;
  /** 窗帘是否铺满整面墙：是则帘布拉到墙两头，不再按洞口加余量。 */
  fullWall: boolean;
}

interface LayerState {
  role: CurtainRole;
  left: THREE.Mesh;
  right: THREE.Mesh;
  /** 完全合拢时单片的宽度。 */
  closedPanel: number;
  /** 完全拉开时收在两侧的一小叠褶。 */
  openPanel: number;
  percent: number;
  from: number;
  target: number;
  startedAt: number;
  duration: number;
  /** 本地指令后的保护截止时刻：这段时间内忽略宿主旧开合度。 */
  holdUntil: number;
}

interface CurtainEntry {
  deviceId: string | null;
  /** 点位显式带帘层：开合以 curtainStates 的百分比为准，不再用 bool 状态驱动。 */
  hasLayers: boolean;
  isOpen: boolean;
  layers: LayerState[];
}

export class CurtainSystem {
  readonly group = new THREE.Group();
  private entries: CurtainEntry[] = [];
  private positionsSeen = false;

  constructor(
    plan: PlanDocument,
    private materials: Materials,
    cutHeight: number,
    verticalScale: number,
    wallsGroup: THREE.Group | null = null,
  ) {
    this.group.name = 'curtains';
    const windows = collectWindows(plan, cutHeight, verticalScale);
    if (!windows.length) return;

    const devices = plan.Devices.filter((device) => device.Icon === 'Curtain');
    const used = new Set<string>();
    for (const window of windows) {
      const device = nearestCurtain(devices, window, used);
      if (device) used.add(device.Id);
      const entry = this.build(window, plan, layerRoles(device), device);
      if (entry) {
        this.entries.push(entry);
        // 有帘就把帘后的窗框/玻璃整组藏掉，画面只留窗帘。
        if (wallsGroup) hideWindowBehindCurtain(wallsGroup, window);
      }
    }
  }

  /** 只有没带帘层的旧点位才用开关态驱动；带帘层的设备以开合度为准。 */
  setDeviceState(deviceId: string, on: boolean, animate = true): void {
    for (const entry of this.entries) {
      if (entry.deviceId !== deviceId || entry.hasLayers) continue;
      if (entry.isOpen === on) continue;
      entry.isOpen = on;
      const target = on ? 100 : 0;
      const now = performance.now();
      for (const layer of entry.layers) {
        if (layer.target === target && layer.percent === target) continue;
        layer.from = layer.percent;
        layer.target = target;
        layer.startedAt = now;
        layer.duration = animate ? TRAVEL_DURATION : 0;
        if (!animate) {
          layer.percent = target;
          applyLayer(layer);
        }
      }
    }
  }

  /** 批量状态：没有帘层的老点位按 bool 对齐；有帘层的等 curtainStates。 */
  setStates(states: Record<string, boolean>): void {
    for (const [id, on] of Object.entries(states)) {
      if (typeof on === 'boolean') this.setDeviceState(id, on);
    }
  }

  /**
   * 宿主回读的逐层开合度：{ deviceId: { Blackout: 0-100, Sheer: 0-100 } }。
   * 第一次收到时直接落位，避免打开页面就看见帘子自己滑一遍。
   */
  setPositions(states: Record<string, Record<string, number>>, animate = true): void {
    if (Object.keys(states).length === 0) return;
    const now = performance.now();
    const snap = !this.positionsSeen;
    this.positionsSeen = true;
    for (const entry of this.entries) {
      if (!entry.deviceId) continue;
      const layers = states[entry.deviceId];
      if (!layers) continue;
      for (const layer of entry.layers) {
        const raw = layers[layer.role];
        if (typeof raw !== 'number' || !Number.isFinite(raw)) continue;
        const target = THREE.MathUtils.clamp(raw, 0, 100);
        // 本地刚下发指令时，宿主可能还在推旧开合度；只有已经到目标附近才认。
        if (now < layer.holdUntil && Math.abs(target - layer.target) > 2) continue;
        if (Math.abs(layer.target - target) < 0.5 && Math.abs(layer.percent - target) < 0.5) continue;
        layer.from = layer.percent;
        layer.target = target;
        layer.startedAt = now;
        layer.duration = snap || !animate ? 0 : durationFor(layer.percent, target);
        if (layer.duration <= 0) {
          layer.percent = target;
          applyLayer(layer);
        }
      }
      entry.isOpen = entry.layers.some((layer) => layer.percent > 0.5 || layer.target > 0.5);
    }
  }

  /** 3D 控制卡：开 / 停 / 关，role=null 表示这一台窗帘的所有帘层一起。 */
  command(deviceId: string, role: CurtainRole | null, action: CurtainCommand): void {
    const now = performance.now();
    for (const entry of this.entries) {
      if (entry.deviceId !== deviceId) continue;
      for (const layer of entry.layers) {
        if (role && layer.role !== role) continue;
        if (action === 'pause') {
          layer.from = layer.percent;
          layer.target = layer.percent;
          layer.startedAt = now;
          layer.duration = 0;
          layer.holdUntil = now + PAUSE_HOLD;
          applyLayer(layer);
          continue;
        }
        const target = action === 'open' ? 100 : 0;
        layer.from = layer.percent;
        layer.target = target;
        layer.startedAt = now;
        layer.duration = durationFor(layer.percent, target);
        layer.holdUntil = now + Math.max(COMMAND_HOLD, layer.duration + 1200);
        if (layer.duration <= 0) {
          layer.percent = target;
          applyLayer(layer);
        }
      }
      entry.isOpen = entry.layers.some((layer) => layer.percent > 0.5 || layer.target > 0.5);
    }
  }

  /** 控制卡读当前开合度：同一台设备挂多扇窗时取平均，和面板上的一个百分比对应。 */
  getPercents(deviceId: string): Record<string, number> {
    const totals = new Map<CurtainRole, { sum: number; count: number }>();
    for (const entry of this.entries) {
      if (entry.deviceId !== deviceId) continue;
      for (const layer of entry.layers) {
        const item = totals.get(layer.role) ?? { sum: 0, count: 0 };
        item.sum += layer.percent;
        item.count += 1;
        totals.set(layer.role, item);
      }
    }
    const out: Record<string, number> = {};
    for (const [role, item] of totals) out[role] = item.sum / item.count;
    return out;
  }

  /** 每帧推进开合度。 */
  update(now: number): void {
    for (const entry of this.entries) {
      for (const layer of entry.layers) {
        if (layer.percent === layer.target) continue;
        const raw = layer.duration <= 0 ? 1 : (now - layer.startedAt) / layer.duration;
        const t = THREE.MathUtils.clamp(raw, 0, 1);
        const eased = t * t * (3 - 2 * t);
        layer.percent = layer.from + (layer.target - layer.from) * eased;
        if (t >= 1) layer.percent = layer.target;
        applyLayer(layer);
      }
    }
  }

  dispose(): void {
    this.group.traverse((object) => {
      const mesh = object as THREE.Mesh;
      if (mesh.geometry) mesh.geometry.dispose();
    });
    this.entries = [];
  }

  private build(
    window: WindowSpec,
    plan: PlanDocument,
    roles: CurtainRole[],
    device: PlanDevice | null,
  ): CurtainEntry | null {
    const wall = window.wall;
    // 飘窗：帘子挂到最外侧那面玻璃里侧，宽度就按洞口收，不再往两侧压过洞口。
    const bay = window.style === 'Bay';
    // 铺满整面墙：帘布拉到墙两头，不再按洞口加两侧余量；飘窗仍只收在洞口内。
    const fullWall = window.fullWall && !bay;
    const overhang = bay ? 0 : SIDE_OVERHANG;
    const wallMin = Math.min(wall.From, wall.To) + 0.02;
    const wallMax = Math.max(wall.From, wall.To) - 0.02;
    let a = fullWall ? wallMin : Math.max(wallMin, window.a - overhang);
    let b = fullWall ? wallMax : Math.min(wallMax, window.b + overhang);
    if (b - a < 0.12) {
      a = window.a;
      b = window.b;
    }
    // 飘窗两侧有玻璃：帘布只收到贴住侧玻璃，中间不能留缝。
    if (bay && b - a > 0.2) {
      a += 0.004;
      b -= 0.004;
    }
    const width = b - a;
    if (width < 0.12) return null;

    const mid = (a + b) / 2;
    const along = wall.AlongX;
    const inward = inwardSign(plan, wall, mid);
    const thickness = Math.max(0.03, wall.Thickness || 0.08);

    // 飘窗：帘布从上到下铺满整个洞口（顶板下沿到台板上沿），不能露出玻璃。
    const rodY = bay ? Math.min(window.top, window.wallTop) : window.wallTop - ROD_GAP;
    const bottom = bay ? Math.max(0, window.sill) : PANEL_BOTTOM;
    const height = rodY - bottom;
    if (height < 0.3) return null;

    const holder = new THREE.Group();
    holder.position.set(along ? mid : wall.At, 0, along ? wall.At : mid);
    // 局部 +X 统一顺着墙走：横墙沿世界 X，竖墙沿世界 Z。
    holder.rotation.y = along ? 0 : -Math.PI / 2;
    this.group.add(holder);

    const x0 = -(width / 2);
    const x1 = width / 2;
    // 两层贴墙叠放：布帘靠窗，纱帘再往室内让一截，侧面看是两层。
    // 飘窗反过来——布帘贴最外侧的玻璃，纱帘再往室内让一截。
    const offset = (role: CurtainRole) =>
      bay
        ? -inward * (BAY_DEPTH - (role === 'Sheer' ? 0.12 : 0.075))
        : inward * (thickness / 2 + (role === 'Sheer' ? 0.085 : 0.038));

    const open = device?.IsOn ?? false;
    const percent = open ? 100 : 0;
    const layers: LayerState[] = [];

    for (const role of roles) {
      const z = offset(role);
      // 飘窗的杆就在玻璃箱里，两头不用再伸出洞口，也不画连回墙面的挂臂。
      const pad = bay ? 0 : 0.07;
      this.addRod(holder, x0 - pad, x1 + pad, rodY, z, role, thickness, !bay);

      const geometry = panelGeometry(height, width, role);
      const material =
        role === 'Sheer' ? this.materials.curtainSheer : this.materials.curtainBlackout;
      const closedPanel = width / 2;
      const openPanel = Math.min(width * 0.34, Math.max(0.12, width * 0.14));

      const makePanel = (x: number, direction: 1 | -1): THREE.Mesh => {
        const mesh = new THREE.Mesh(geometry, material);
        mesh.position.set(x, bottom, z);
        mesh.scale.x = direction * closedPanel;
        mesh.castShadow = false;
        mesh.receiveShadow = false;
        mesh.renderOrder = role === 'Sheer' ? 3 : 2;
        holder.add(mesh);
        return mesh;
      };

      const layer: LayerState = {
        role,
        left: makePanel(x0, 1),
        right: makePanel(x1, -1),
        closedPanel,
        openPanel,
        percent,
        from: percent,
        target: percent,
        startedAt: 0,
        duration: 0,
        holdUntil: 0,
      };
      applyLayer(layer);
      layers.push(layer);
    }

    return {
      deviceId: device?.Id ?? null,
      hasLayers: (device?.CurtainLayers?.length ?? 0) > 0,
      isOpen: open,
      layers,
    };
  }

  private addRod(
    holder: THREE.Group,
    x0: number,
    x1: number,
    y: number,
    z: number,
    role: CurtainRole,
    wallThickness: number,
    arms: boolean,
  ): void {
    const length = x1 - x0;
    const radius = role === 'Sheer' ? 0.009 : 0.011;
    const rod = new THREE.Mesh(
      new THREE.CylinderGeometry(radius, radius, length, 10),
      this.materials.metalDark,
    );
    rod.rotation.z = Math.PI / 2;
    rod.position.set((x0 + x1) / 2, y, z);
    rod.castShadow = false;
    holder.add(rod);

    const capGeometry = new THREE.SphereGeometry(radius * 1.6, 10, 8);
    for (const end of [x0 - 0.004, x1 + 0.004]) {
      const cap = new THREE.Mesh(capGeometry, this.materials.metalDark);
      cap.position.set(end, y, z);
      cap.castShadow = false;
      holder.add(cap);
    }

    // 两端各一小段挂臂，把帘杆连回墙面，不然杆子像浮在半空。
    const armLength = Math.abs(z) - wallThickness / 2;
    if (arms && armLength > 0.02) {
      for (const end of [x0 + 0.03, x1 - 0.03]) {
        const arm = new THREE.Mesh(
          new THREE.BoxGeometry(0.014, 0.014, armLength),
          this.materials.metalDark,
        );
        arm.position.set(end, y, z / 2);
        arm.castShadow = false;
        holder.add(arm);
      }
    }
  }
}

function applyLayer(layer: LayerState): void {
  const t = THREE.MathUtils.clamp(layer.percent / 100, 0, 1);
  const panel = layer.closedPanel + (layer.openPanel - layer.closedPanel) * t;
  layer.left.scale.x = panel;
  layer.right.scale.x = -panel;
}

/** 按剩余行程折算时长：全开全关 6 秒，半程约 3 秒，短距离也有个起步时间。 */
function durationFor(from: number, to: number): number {
  const distance = Math.abs(to - from);
  if (distance < 0.5) return 0;
  return Math.max(240, (distance / 100) * TRAVEL_DURATION);
}

/**
 * 单片帘布：平面先做成竖向波浪褶，再整体缩放 X 来模拟收拢。
 * 收得越窄褶越密，正好是布帘被拉到一边的样子。
 */
function panelGeometry(height: number, width: number, role: CurtainRole): THREE.BufferGeometry {
  const panelWidth = Math.max(0.12, width / 2);
  const spacing = role === 'Sheer' ? 0.15 : 0.11;
  const pleats = Math.max(4, Math.round(panelWidth / spacing));
  const segments = Math.max(16, pleats * 5);
  const geometry = new THREE.PlaneGeometry(1, height, segments, 4);
  const position = geometry.attributes.position as THREE.BufferAttribute;
  const amplitude = role === 'Sheer' ? 0.011 : 0.019;

  for (let i = 0; i < position.count; i += 1) {
    const u = position.getX(i) + 0.5;
    const v = position.getY(i) / height + 0.5;
    // 褶子用「0 起 0 收、两端斜率都是 0」的余弦包络：
    // 两片帘在中线对接时波峰和坡度都接得上，中间不会出现一道折痕。
    const wave = 0.5 - 0.5 * Math.cos(u * Math.PI * 2 * pleats);
    // 下摆比帘头略微散开一点，站远看有垂感。
    const flare = 0.72 + 0.28 * (1 - v);
    position.setZ(i, wave * amplitude * flare);
  }

  geometry.translate(0.5, height / 2, 0);
  if (role === 'Sheer') {
    // 纱帘铺交叉网纹：UV 按真实尺寸摊开，网眼大小不随窗帘宽窄变形，纵向也不拉长。
    const uv = geometry.attributes.uv as THREE.BufferAttribute;
    const tile = 0.13;
    for (let i = 0; i < uv.count; i += 1) {
      uv.setXY(i, uv.getX(i) * (panelWidth / tile), uv.getY(i) * (height / tile));
    }
    uv.needsUpdate = true;
  }
  geometry.computeVertexNormals();
  return geometry;
}

/**
 * 帘子挂好后，把窗框玻璃整组隐藏，再用和墙同料的磨砂面把洞口补平。
 *
 * 只藏不补的话，外立面上洞口是通到底的「真洞」，洞里帘子直接暴露、
 * 洞口上下却隔着一层磨砂墙，一幅帘子就被切成「上暗 / 中段亮 / 下暗」三段。
 */
function hideWindowBehindCurtain(wallsGroup: THREE.Group, window: WindowSpec): void {
  const axis = window.wall.AlongX ? 'z' : 'x';
  for (const wallGroup of wallsGroup.children) {
    if (wallGroup.userData.axis !== axis) continue;
    if (Math.abs((wallGroup.userData.at as number) - window.wall.At) > 1e-4) continue;
    for (const child of wallGroup.children) {
      const mark = child.userData.windowOpening as
        | { a: number; b: number; sill: number; top: number; body?: THREE.Material }
        | undefined;
      if (!mark) continue;
      if (mark.a < window.b - 1e-4 && mark.b > window.a + 1e-4) child.visible = false;
      if (child.userData.curtainFill || !mark.body) continue;
      const height = mark.top - mark.sill;
      if (height < 0.02) continue;

      const geometry = new THREE.PlaneGeometry(mark.b - mark.a, height);
      // 墙料的垂直渐变是「上浓下淡」，洞口上下两段墙各自从自己的底边重新起浓，
      // 补齐的这块要把渐变翻过来，接口处才接得上，不会在窗沿再压出一道横线。
      const uv = geometry.attributes.uv as THREE.BufferAttribute;
      for (let i = 0; i < uv.count; i += 1) uv.setY(i, 1 - uv.getY(i));

      const fill = new THREE.Mesh(geometry, mark.body);
      const mid = (mark.a + mark.b) / 2;
      const cy = mark.sill + height / 2;
      if (window.wall.AlongX) fill.position.set(mid, cy, window.wall.At);
      else {
        fill.position.set(window.wall.At, cy, mid);
        fill.rotation.y = Math.PI / 2;
      }
      fill.castShadow = false;
      fill.receiveShadow = false;
      fill.userData.curtainFill = true;
      wallGroup.add(fill);
      child.userData.curtainFill = fill;
    }
  }
}

/** 把墙上的窗洞收出来：只认窗户，门和过道不挂帘。 */
function collectWindows(
  plan: PlanDocument,
  cutHeight: number,
  verticalScale: number,
): WindowSpec[] {
  const windows: WindowSpec[] = [];
  for (const wall of plan.Walls) {
    const from = Math.min(wall.From, wall.To);
    const to = Math.max(wall.From, wall.To);
    if (to - from < 0.02) continue;
    const wallTop = Math.min((wall.Height || 2.7) * verticalScale, Math.max(0, cutHeight));
    if (wallTop < 0.32) continue;

    for (const opening of wall.Openings || []) {
      const kind = (opening.Kind || 'Door').toLowerCase();
      const isWindow =
        kind === 'window' || (opening.Category || '').toLowerCase() === 'window';
      if (!isWindow) continue;
      // 关掉「默认带窗帘」的窗不挂帘：连窗边的窗帘点位也不再被它认领
      if (opening.HasCurtain === false) continue;

      const a = Math.max(from, Math.min(opening.From, opening.To));
      const b = Math.min(to, Math.max(opening.From, opening.To));
      if (b - a < 0.12) continue;
      // 洞口标高和墙高一样按层高归一化：3D 里的飘窗箱体就是这么长高的，
      // 帘布要贴着台板 / 顶板，两边的数必须同一条尺子。
      const sill = Math.max(0, Math.min(opening.Sill * verticalScale, wallTop));
      const top = Math.max(sill, Math.min(opening.Top * verticalScale, wallTop));
      windows.push({
        wall,
        a,
        b,
        wallTop,
        sill,
        top,
        style: resolveWindowStyle(opening),
        fullWall: opening.CurtainFullWall === true,
      });
    }
  }
  return windows;
}

/** 找离这扇窗最近的窗帘点位；一个点位只挂一扇窗，避免同一幅帘重复出现。 */
function nearestCurtain(
  devices: PlanDevice[],
  window: WindowSpec,
  used: Set<string>,
): PlanDevice | null {
  const wall = window.wall;
  const x0 = wall.AlongX ? window.a : wall.At;
  const y0 = wall.AlongX ? wall.At : window.a;
  const x1 = wall.AlongX ? window.b : wall.At;
  const y1 = wall.AlongX ? wall.At : window.b;
  const vx = x1 - x0;
  const vy = y1 - y0;
  const len2 = vx * vx + vy * vy;

  let best: PlanDevice | null = null;
  let bestDistance = MATCH_DISTANCE;
  for (const device of devices) {
    if (used.has(device.Id)) continue;
    const t =
      len2 <= 1e-9 ? 0 : THREE.MathUtils.clamp(((device.X - x0) * vx + (device.Y - y0) * vy) / len2, 0, 1);
    const dx = device.X - (x0 + vx * t);
    const dy = device.Y - (y0 + vy * t);
    const distance = Math.hypot(dx, dy);
    if (distance < bestDistance) {
      bestDistance = distance;
      best = device;
    }
  }
  return best;
}

/**
 * 帘层：布帘在前、纱帘在后。老点位没有帘层字段时按单层布帘处理，
 * 与平面预览的兜底逻辑一致。
 */
function layerRoles(device: PlanDevice | null): CurtainRole[] {
  const roles = new Set<CurtainRole>();
  for (const layer of device?.CurtainLayers ?? []) {
    roles.add(layer?.Role === 'Sheer' ? 'Sheer' : 'Blackout');
  }
  if (!roles.size) return ['Blackout'];
  return (['Blackout', 'Sheer'] as CurtainRole[]).filter((role) => roles.has(role));
}

/** 帘子往哪一侧是室内：局部 +Z 在横墙上朝 +Z，在竖墙上朝 -X。 */
function inwardSign(plan: PlanDocument, wall: PlanWall, mid: number): 1 | -1 {
  const probe = 0.24;
  const x = wall.AlongX ? mid : wall.At - probe;
  const z = wall.AlongX ? wall.At + probe : mid;
  return pointInRooms(plan, x, z) ? 1 : -1;
}

function pointInRooms(plan: PlanDocument, x: number, z: number): boolean {
  for (const room of plan.Rooms) {
    if (room.Polygon.length >= 3 && pointInPolygon(room.Polygon, x, z)) return true;
  }
  return false;
}

function pointInPolygon(points: PlanPoint[], x: number, y: number): boolean {
  let inside = false;
  for (let i = 0, j = points.length - 1; i < points.length; j = i, i += 1) {
    const pi = points[i];
    const pj = points[j];
    if (
      (pi.Y > y) !== (pj.Y > y) &&
      x < ((pj.X - pi.X) * (y - pi.Y)) / (pj.Y - pi.Y) + pi.X
    ) {
      inside = !inside;
    }
  }
  return inside;
}
