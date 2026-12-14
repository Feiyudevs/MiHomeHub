import * as THREE from 'three';
import { OrbitControls } from 'three/addons/controls/OrbitControls.js';
import { RoomEnvironment } from 'three/addons/environments/RoomEnvironment.js';
import type { Bounds, PlanDevice, PlanDocument } from './types';
import { Materials } from './materials';
import {
  buildBase,
  buildFloors,
  buildRoomLabels,
  buildWalls,
  computeBounds,
  type LabelEntry,
  type RoomVisual,
} from './world';
import { buildFurniture } from './furniture';
import { DeviceLayer } from './devices';
import { CurtainSystem, type CurtainCommand } from './curtains';
import { worldSizeForPixels } from './screen';
import { RoomLightMap } from './lightmap';

/** 房间名在屏幕上的目标高度（CSS 像素），不随视角远近缩放。 */
const ROOM_LABEL_PIXELS = 26;

export interface PlanLoadResult {
  rooms: RoomVisual[];
  deviceCount: number;
  maxWallHeight: number;
  cutHeight: number;
}

/** 悬停房间名时回传给页面的信息：名字 + 当前是否已聚焦。 */
export interface RoomLabelInfo {
  key: string;
  name: string;
  /** 这一间已经聚焦：再点一下会回到全屋。 */
  focused: boolean;
}

export interface ViewerCallbacks {
  onDeviceHover?: (device: PlanDevice | null, clientX: number, clientY: number) => void;
  onDeviceChange?: (device: PlanDevice) => void;
  /** 点窗帘点位：场景不直接翻转，交给页面弹开 / 停 / 关控制卡。 */
  onDeviceMenu?: (device: PlanDevice, clientX: number, clientY: number) => void;
  /** 悬停房间名：页面借这枚回调贴出「点击聚焦」的小提示；null 表示移开。 */
  onLabelHover?: (label: RoomLabelInfo | null, clientX: number, clientY: number) => void;
  /** 房间名是唯一的聚焦入口：点名字才聚焦，点地板 / 空白不改变视角。 */
  onRoomFocus?: (roomId: string | null, labelKey: string | null) => void;
}

interface CameraAnim {
  fromPos: THREE.Vector3;
  fromTarget: THREE.Vector3;
  toPos: THREE.Vector3;
  toTarget: THREE.Vector3;
  start: number;
  duration: number;
  /** 动画结束后的收尾（例如把聚焦时的俯角锁死）。 */
  done?: () => void;
}

export class FloorplanViewer {
  private renderer: THREE.WebGLRenderer;
  private scene = new THREE.Scene();
  private camera: THREE.PerspectiveCamera;
  private controls: OrbitControls;
  private materials = new Materials();

  private root: THREE.Group | null = null;
  private wallsGroup: THREE.Group | null = null;
  private labelsGroup: THREE.Group | null = null;
  private labelEntries: LabelEntry[] = [];
  private deviceLayer: DeviceLayer | null = null;
  /** 设备按钮大小倍率：预览设置里调，重建场景时继续沿用。 */
  private deviceScale = 1;
  private curtains: CurtainSystem | null = null;
  private curtainStateCache: Record<string, Record<string, number>> = {};
  private warmGroup: THREE.Group | null = null;
  private rooms: RoomVisual[] = [];
  private roomPickables: THREE.Object3D[] = [];
  /** 家具按所属房间分组：开灯时只把这一间的家具染暖。 */
  private furnitureByRoom = new Map<string, THREE.Object3D[]>();
  /** 房间光贴图：按墙体切分房间，只有开灯那间房的地面会亮。 */
  private lightMap: RoomLightMap | null = null;
  /** 每盏灯一个真实点光源：负责家具/墙面的明暗过渡，光贴图只做地面反弹。 */
  private roomLights = new Map<string, THREE.PointLight>();
  /** 开灯房间的围合玻璃：按面单独克隆材质染暖，关灯/换主题时还原。 */
  private wallTints = new Map<
    THREE.Mesh,
    {
      mat: THREE.MeshStandardMaterial;
      base: THREE.MeshStandardMaterial;
      color: THREE.Color;
      emissive: THREE.Color;
      emissiveIntensity: number;
    }
  >();

  private plan: PlanDocument | null = null;
  private bounds: Bounds | null = null;
  private baseGroup: THREE.Group | null = null;
  private cutHeight = 1.5;
  private maxWallHeight = 2.7;
  private ceilingHeight = 2.7;
  private doorsVisible = true;
  /** 锁定 2.5D：相机固定在俯视角度，只允许平移 / 缩放，不再响应旋转。 */
  private locked25D = false;
  private verticalScale = 1;
  /** 家具最多按真实尺寸建，不跟着剖切墙一起放大。 */
  private furnitureScale = 1;
  private night = false;
  private focusedRoomId: string | null = null;
  private hoveredRoomId: string | null = null;
  /** 当前聚焦 / 悬停的房间名，与左侧列表用同一套 key。 */
  private focusedLabelKey: string | null = null;
  private hoveredLabelKey: string | null = null;
  private hoveredDeviceId: string | null = null;

  private hemi: THREE.HemisphereLight;
  private sun: THREE.DirectionalLight;
  private fill: THREE.DirectionalLight;
  private ambient: THREE.AmbientLight;
  private rim: THREE.DirectionalLight;
  private envRT: THREE.WebGLRenderTarget;

  private raycaster = new THREE.Raycaster();
  private ndc = new THREE.Vector2();
  private animation: CameraAnim | null = null;
  /** 滚轮缩放的距离补间：只改半径，不动机位方向。 */
  private zoomAnim: { from: number; to: number; start: number; duration: number } | null = null;
  private raf = 0;
  private down: { x: number; y: number; button: number } | null = null;
  private pointer = { x: 0, y: 0 };
  private disposed = false;

  /**
   * 聚焦房间时的俯视角：比全景更竖一些，房间轮廓一眼能认出来。
   */
  private static readonly FOCUS_POLAR = 46;
  /** 2.5D 锁定时相机从水平面往下压 30°；Three.js 的极角 = 90° - 俯角。 */
  private static readonly VIEW_25D_ELEVATION = 30;
  private static readonly VIEW_25D_POLAR = 90 - FloorplanViewer.VIEW_25D_ELEVATION;
  private static readonly VIEW_25D_AZIMUTH = Math.PI / 4;
  private overviewDistance = 1;

  constructor(
    private canvas: HTMLCanvasElement,
    private callbacks: ViewerCallbacks = {},
  ) {
    this.renderer = new THREE.WebGLRenderer({
      canvas,
      antialias: true,
      alpha: true,
      // 设备按钮的毛玻璃底要从这块画布抓帧，必须保留绘制缓冲。
      preserveDrawingBuffer: true,
      powerPreference: 'high-performance',
    });
    this.renderer.setPixelRatio(Math.min(window.devicePixelRatio || 1, 2));
    this.renderer.outputColorSpace = THREE.SRGBColorSpace;
    this.renderer.toneMapping = THREE.ACESFilmicToneMapping;
    this.renderer.toneMappingExposure = 1;
    this.renderer.shadowMap.enabled = true;
    this.renderer.shadowMap.type = THREE.VSMShadowMap;

    this.scene.fog = new THREE.Fog(0x5b80b8, 60, 210);

    const pmrem = new THREE.PMREMGenerator(this.renderer);
    this.envRT = pmrem.fromScene(new RoomEnvironment(), 0.04);
    this.scene.environment = this.envRT.texture;
    this.scene.environmentIntensity = 0.9;
    pmrem.dispose();

    this.camera = new THREE.PerspectiveCamera(30, 1, 0.05, 400);
    this.camera.position.set(10, 11.5, 10);

    this.controls = new OrbitControls(this.camera, this.canvas);
    this.controls.enableDamping = true;
    // 阻尼系数越小，松手后滑得越久；0.04 的收尾比默认 0.075 长出不少，停得更缓
    this.controls.dampingFactor = 0.04;
    this.controls.screenSpacePanning = true;
    this.controls.minPolarAngle = 0.18;
    this.controls.maxPolarAngle = 1.46;
    this.controls.minDistance = 1.6;
    this.controls.maxDistance = 120;
    this.controls.rotateSpeed = 0.72;
    this.controls.zoomSpeed = 0.9;
    this.controls.panSpeed = 0.8;
    this.controls.target.set(0, 0.55, 0);
    this.controls.addEventListener('change', () => this.updateWallCutaway());

    this.hemi = new THREE.HemisphereLight(0xd8e9ff, 0x516d99, 0.95);
    this.scene.add(this.hemi);

    this.sun = new THREE.DirectionalLight(0xe8f2ff, 0.72);
    this.sun.castShadow = true;
    this.sun.shadow.mapSize.set(2048, 2048);
    this.sun.shadow.camera.near = 0.5;
    this.sun.shadow.camera.far = 90;
    this.sun.shadow.bias = -0.0002;
    this.sun.shadow.normalBias = 0.025;
    this.sun.shadow.radius = 8;
    this.sun.shadow.blurSamples = 12;
    this.scene.add(this.sun);
    this.scene.add(this.sun.target);

    this.fill = new THREE.DirectionalLight(0xd8e8ff, 0.28);
    this.fill.position.set(-10, 8, -12);
    this.scene.add(this.fill);

    this.rim = new THREE.DirectionalLight(0xffffff, 0.12);
    this.rim.position.set(0, 6, -16);
    this.scene.add(this.rim);

    this.ambient = new THREE.AmbientLight(0xdce8ff, 0.1);
    this.scene.add(this.ambient);

    this.bindEvents();
    this.resize();
    this.loop();
  }

  load(plan: PlanDocument): PlanLoadResult {
    // 页面 ready 早于户型加载：先把宿主推来的帘层开合度接住，等帘子建好再落位。
    const cachedCurtains = this.plan === null ? this.curtainStateCache : null;
    // 同一套户型原地重建（拖动层高走的就是这条路）：设备层连同网页层按钮整个留下，
    // 否则每动一格都把按钮删掉重加一遍，图标会在重建的空档闪一下。
    const keptDevices = this.plan === plan ? this.takeDevices() : null;
    this.clearRoot();
    this.plan = plan;
    this.bounds = computeBounds(plan);
    const storedMax = Math.max(
      1.2,
      ...plan.Walls.map((w) => w.Height || 2.7),
      plan.WallHeight || 0,
    );
    // 官方 3D Home 接近真实层高：把最矮的一套统一拉到设定层高。
    this.verticalScale = this.ceilingHeight / storedMax;
    // 这里的 WallHeight 是剖切高度：墙可以按层高拉高，家具高度本身是真实尺寸，
    // 再乘一次 verticalScale 会让 1.5m 的柜子变成 3.4m。放大时封顶 1，压缩时仍跟随。
    this.furnitureScale = Math.min(1, this.verticalScale);
    this.maxWallHeight = storedMax * this.verticalScale;
    this.cutHeight = this.maxWallHeight;
    this.focusedRoomId = null;
    this.hoveredRoomId = null;
    this.focusedLabelKey = null;
    this.hoveredLabelKey = null;
    this.hoveredDeviceId = null;

    const root = new THREE.Group();
    root.name = 'plan';
    this.root = root;
    this.scene.add(root);

    const b = this.bounds;
    const base = buildBase(plan, b, this.materials);
    this.baseGroup = base;
    root.add(base);

    const lineMat = new THREE.LineBasicMaterial({
      color: 0x3a4150,
      transparent: true,
      opacity: 0.055,
    });
    const floors = buildFloors(plan, this.materials, lineMat);
    root.add(floors.group);
    this.rooms = floors.rooms;
    this.roomPickables = floors.rooms.flatMap((r) => [r.floor, r.overlay]);

    this.wallsGroup = buildWalls(
      plan,
      this.materials,
      this.cutHeight,
      !!plan.DarkMainDoor,
      this.verticalScale,
    );
    root.add(this.wallsGroup);
    this.setDoorsVisible(this.doorsVisible);

    // 落地窗帘跟着墙体一起建：所有窗洞都挂帘，帘层与开合状态来自绑定设备。
    this.curtains = new CurtainSystem(plan, this.materials, this.cutHeight, this.verticalScale, this.wallsGroup);
    if (cachedCurtains) this.curtains.setPositions(cachedCurtains);
    root.add(this.curtains.group);

    this.furnitureByRoom.clear();
    for (const f of plan.Furniture) {
      // 窗帘要跟墙一起拉到窗顶，不能按家具的真实高度缩成半截。
      const scale = f.Kind === 'Curtain' ? this.verticalScale : this.furnitureScale;
      const furn = buildFurniture(f, this.materials, this.maxWallHeight, scale);
      root.add(furn);
      const room = this.roomAt(f.X + f.W / 2, f.Y + f.D / 2);
      if (!room) continue;
      const list = this.furnitureByRoom.get(room.spec.Id);
      if (list) list.push(furn);
      else this.furnitureByRoom.set(room.spec.Id, [furn]);
    }

    this.warmGroup = buildWarmPools(plan);
    root.add(this.warmGroup);

    const labels = buildRoomLabels(plan, this.rooms, this.night, this.labelHeight());
    this.labelsGroup = labels.group;
    this.labelEntries = labels.entries;
    root.add(labels.group);

    const deviceLayer = keptDevices ?? new DeviceLayer(plan.Devices, this.maxWallHeight, {
      onHover: () => undefined,
      onChange: (device) => {
        // 点圆点先让帘子跟着动、暖光跟着开关，再把状态回给宿主；真机结果回来会再对齐一次。
        this.curtains?.setDeviceState(device.Id, device.IsOn);
        this.refreshWarmPools();
        this.refreshRoomLighting();
        this.callbacks.onDeviceChange?.(device);
      },
    }, this.canvas);
    // 留下的设备层要按新层高重排挂高；新建的那份在构造时已经算好了，这里再对一次也无副作用。
    deviceLayer.setWallHeight(this.maxWallHeight);
    deviceLayer.setScale(this.deviceScale);
    this.deviceLayer = deviceLayer;
    root.add(deviceLayer.group);
    root.add(deviceLayer.lightsGroup);

    this.lightMap?.dispose();
    this.lightMap = new RoomLightMap(plan.Walls, {
      minX: b.minX,
      maxX: b.maxX,
      minZ: b.centerZ - b.depth / 2,
      maxZ: b.centerZ + b.depth / 2,
    }, root, (plan.RoomLabels ?? []).map((l) => ({ x: l.X, z: l.Y })), plan.Rooms.map((r) => r.Polygon));

    // 每盏灯配一个常驻点光源（强度 0 也算在场景里）：开灯只改 intensity，
    // 不增删灯、不改阴影配置，就不会触发材质重编译卡顿。
    for (const old of this.roomLights.values()) {
      old.parent?.remove(old);
      old.dispose();
    }
    this.roomLights.clear();
    for (const device of plan.Devices ?? []) {
      if (device.Icon !== 'Light') continue;
      const bulb = new THREE.PointLight(0xffd3a1, 0, 7.2, 2);
      bulb.position.set(device.X, 2.32, device.Y);
      bulb.castShadow = false;
      bulb.userData.target = 0;
      this.roomLights.set(device.Id, bulb);
      root.add(bulb);
    }

    const size = Math.max(b.width, b.depth, 6);
    this.sun.position.set(
      b.centerX + size * 0.28,
      Math.max(12, size * 1.1),
      b.centerZ - size * 0.62,
    );
    this.sun.target.position.set(b.centerX, 0, b.centerZ);
    this.sun.shadow.camera.left = -size * 0.78;
    this.sun.shadow.camera.right = size * 0.78;
    this.sun.shadow.camera.top = size * 0.78;
    this.sun.shadow.camera.bottom = -size * 0.78;
    this.sun.shadow.camera.updateProjectionMatrix();

    this.fill.position.set(b.centerX + size, Math.max(8, size * 0.6), b.centerZ - size);
    this.rim.position.set(b.centerX, 8, b.centerZ - size * 1.4);

    this.controls.minDistance = Math.max(1.6, size * 0.12);
    this.controls.maxDistance = size * 4.2;

    this.applyTheme();
    this.resetView(false);
    this.updateWallCutaway();

    const result: PlanLoadResult = {
      rooms: this.rooms,
      deviceCount: plan.Devices.length,
      maxWallHeight: this.maxWallHeight,
      cutHeight: this.cutHeight,
    };
    return result;
  }

  getRooms(): RoomVisual[] {
    return this.rooms;
  }

  getPlan(): PlanDocument | null {
    return this.plan;
  }

  setTheme(night: boolean): void {
    this.night = night;
    this.applyTheme();
    this.rebuildLabels();
    this.deviceLayer?.setNight(night);
    this.updateWallCutaway();
  }

  setCutHeight(value: number): number {
    const next = THREE.MathUtils.clamp(value, 0.3, this.maxWallHeight);
    if (Math.abs(next - this.cutHeight) < 0.005) return this.cutHeight;
    this.cutHeight = next;
    this.rebuildWalls();
    return this.cutHeight;
  }

  /** 全景重置时的默认距离倍率：小于 1 更近，大于 1 更远。 */
  setOverviewDistance(scale: number): void {
    this.overviewDistance = Math.min(1.6, Math.max(0.7, scale));
  }

  /** 宿主回写真机开关态：只改状态和灯圈，不再回调宿主。 */
  setDeviceStates(states: Record<string, boolean>): void {
    this.deviceLayer?.setStates(states);
    // 只有没带帘层的老点位才用 bool 兜底；带帘层的等 curtainStates 的百分比。
    this.curtains?.setStates(states);
    // 房间暖光跟着灯的真机状态走：灯灭只留环境光。
    this.refreshWarmPools();
    this.refreshRoomLighting();
  }

  /** 宿主回读的逐层窗帘开合度。 */
  setCurtainPositions(states: Record<string, Record<string, number>>): void {
    this.curtainStateCache = states;
    this.curtains?.setPositions(states);
  }

  /** 3D 控制卡下发后先在本机起动画，宿主再把真机状态推回来校准。 */
  curtainCommand(
    deviceId: string,
    role: 'Blackout' | 'Sheer' | null,
    action: CurtainCommand,
  ): void {
    this.curtains?.command(deviceId, role, action);
  }

  curtainPercents(deviceId: string): Record<string, number> {
    return {
      ...(this.curtainStateCache[deviceId] ?? {}),
      ...(this.curtains?.getPercents(deviceId) ?? {}),
    };
  }

  setLabelsVisible(visible: boolean): void {
    if (this.labelsGroup) this.labelsGroup.visible = visible;
  }

  setDevicesVisible(visible: boolean): void {
    this.deviceLayer?.setVisible(visible);
  }

  /** 设备按钮大小倍率：0.65×～1.6×，按钮和拾取区一起缩放，换户型后仍然生效。 */
  setDeviceScale(scale: number): void {
    this.deviceScale = Math.min(1.6, Math.max(0.65, scale));
    this.deviceLayer?.setScale(this.deviceScale);
  }

  /** 层高：墙体、窗帘、设备按这个高度归一化；家具最多保持真实尺寸，不再跟着放大。 */
  setCeilingHeight(value: number): number {
    const next = THREE.MathUtils.clamp(value, 1.0, 3.0);
    if (Math.abs(next - this.ceilingHeight) < 0.001) return this.ceilingHeight;
    // 重建前把机位记下来：层高变化要看得见，不能被 load() 里的自动取景抵消掉
    const camPos = this.camera.position.clone();
    const camTarget = this.controls.target.clone();
    this.ceilingHeight = next;
    if (this.plan) {
      this.load(this.plan);
      this.camera.position.copy(camPos);
      this.controls.target.copy(camTarget);
      this.camera.lookAt(camTarget);
      this.controls.update();
    }
    return this.ceilingHeight;
  }

  /** 关「显示门」：门扇、门套一起收，洞口补回一段墙，等于把门还原成墙。 */
  setDoorsVisible(visible: boolean): void {
    this.doorsVisible = visible;
    if (!this.wallsGroup) return;
    this.wallsGroup.traverse((object) => {
      const tag = object.userData;
      if (!tag) return;
      if (tag.doorLeaf || tag.doorFrame) object.visible = visible;
      else if (tag.doorFiller) object.visible = !visible;
    });
  }

  /**
   * 锁定 / 解锁 2.5D：只把俯仰角夹到 30°，左右方位角照常能转，
   * 缩放和平移也不受影响；关掉后恢复自由俯仰。
   */
  setLock25D(on: boolean, animated = true): void {
    if (this.locked25D === on) {
      this.applyLockBounds();
      return;
    }
    this.locked25D = on;
    if (!on) {
      this.applyLockBounds();
      this.controls.update();
      return;
    }
    if (!this.bounds) {
      this.applyLockBounds();
      return;
    }
    this.alignTo25D(animated);
    // 动画过程先不夹极角，等落地后再锁死，俯仰过渡才是顺的
    if (!animated) this.applyLockBounds();
  }

  /** 锁定状态下把俯仰角固定住；解锁时还原正常范围。 */
  private applyLockBounds(): void {
    if (this.locked25D) {
      const polar = THREE.MathUtils.degToRad(FloorplanViewer.VIEW_25D_POLAR);
      this.controls.minPolarAngle = polar;
      this.controls.maxPolarAngle = polar;
      return;
    }
    this.controls.minPolarAngle = 0.18;
    this.controls.maxPolarAngle = 1.46;
  }

  /** 只调整俯仰角到 2.5D（俯角 30°）：保持当前的左右朝向、距离和注视点。 */
  private alignTo25D(animated: boolean): void {
    if (!this.bounds) return;
    const target = this.controls.target.clone();
    const offset = this.camera.position.clone().sub(target);
    const distance = THREE.MathUtils.clamp(
      offset.length(),
      this.controls.minDistance,
      this.controls.maxDistance,
    );
    const polar = THREE.MathUtils.degToRad(FloorplanViewer.VIEW_25D_POLAR);
    const azimuth = this.currentAzimuth();
    const horizontal = distance * Math.sin(polar);
    const pos = new THREE.Vector3(
      target.x + Math.sin(azimuth) * horizontal,
      target.y + distance * Math.cos(polar),
      target.z + Math.cos(azimuth) * horizontal,
    );
    if (animated) {
      this.animateCamera(pos, target, 620, () => {
        if (this.locked25D) this.applyLockBounds();
      });
      return;
    }
    this.animation = null;
    this.camera.position.copy(pos);
    this.controls.target.copy(target);
    this.camera.lookAt(target);
    this.controls.update();
  }

  /** 重置到整屋 2.5D：保留当前的左右朝向，只把俯仰固定到 30° 俯角。 */
  private resetTo25DView(animated: boolean): void {
    if (!this.bounds) return;
    const b = this.bounds;
    const polar = THREE.MathUtils.degToRad(FloorplanViewer.VIEW_25D_POLAR);
    const azimuth = this.currentAzimuth();
    const dist = Math.min(
      this.controls.maxDistance,
      this.fitFocusDistance(b.width, b.depth, FloorplanViewer.VIEW_25D_POLAR, azimuth, 4.6, 1.1) *
        this.overviewDistance,
    );
    const target = new THREE.Vector3(b.centerX, 0.9, b.centerZ);
    const horizontal = dist * Math.sin(polar);
    const pos = new THREE.Vector3(
      target.x + Math.sin(azimuth) * horizontal,
      target.y + dist * Math.cos(polar),
      target.z + Math.cos(azimuth) * horizontal,
    );
    if (animated) {
      this.animateCamera(pos, target, 760);
      return;
    }
    this.animation = null;
    this.camera.position.copy(pos);
    this.controls.target.copy(target);
    this.camera.lookAt(target);
    this.controls.update();
  }

  /** 当前水平朝向；机位退化时退回 45°，保证能算出合法坐标。 */
  private currentAzimuth(): number {
    const offset = this.camera.position.clone().sub(this.controls.target);
    const azimuth = Math.atan2(offset.x, offset.z);
    return Number.isFinite(azimuth) ? azimuth : FloorplanViewer.VIEW_25D_AZIMUTH;
  }

  toggleDevice(id: string): void {
    this.deviceLayer?.toggleById(id);
  }

  focusRoom(roomId: string | null): void {
    const room = roomId ? this.rooms.find((r) => r.spec.Id === roomId) ?? null : null;
    this.focusedRoomId = room?.spec.Id ?? null;
    this.focusedLabelKey = room?.spec.Id ?? null;
    this.paintRooms();
    this.callbacks.onRoomFocus?.(this.focusedRoomId, this.focusedLabelKey);
    if (!room) {
      this.resetView(true);
      return;
    }

    const width = room.bbox.max.x - room.bbox.min.x;
    const depth = room.bbox.max.z - room.bbox.min.z;
    const target = room.center.clone();
    target.y = 1.0;
    this.focusCameraAt(target, width, depth, 2.8);
  }

  focusPoint(x: number, z: number, radius = 2.8): void {
    this.focusedRoomId = null;
    this.focusedLabelKey = this.labelKeyAt(x, z);
    this.paintRooms();
    this.callbacks.onRoomFocus?.(null, this.focusedLabelKey);

    this.focusCameraAt(new THREE.Vector3(x, 1.0, z), radius * 2, radius * 2, 2.6);
  }

  /** 点房间名：有独立房间就聚焦房间，开放空间只有文字标签就聚焦标签坐标。 */
  private focusLabel(entry: LabelEntry): void {
    if (entry.roomId) {
      this.focusRoom(entry.roomId);
      this.focusedLabelKey = entry.key;
      return;
    }
    this.focusPoint(entry.x, entry.z);
  }

  private toggleLabelFocus(entry: LabelEntry): void {
    if (this.focusedLabelKey === entry.key) {
      this.focusRoom(null);
      return;
    }
    this.focusLabel(entry);
  }

  private labelKeyAt(x: number, z: number): string | null {
    for (const entry of this.labelEntries) {
      if (Math.hypot(entry.x - x, entry.z - z) <= 0.05) return entry.key;
    }
    return null;
  }

  resetView(animated = true): void {
    if (!this.bounds) return;
    this.zoomAnim = null;
    this.focusedRoomId = null;
    this.focusedLabelKey = null;
    this.paintRooms();
    this.callbacks.onRoomFocus?.(null, null);

    // 锁定 2.5D 时，重置 / 切方案都回到整屋俯视机位，左右朝向保留
    if (this.locked25D) {
      this.resetTo25DView(animated);
      return;
    }

    const b = this.bounds;
    const dist = Math.min(
      this.controls.maxDistance,
      this.fitDistance(b.width, b.depth, 1.12, 4.6) * this.overviewDistance,
    );
    const dir = new THREE.Vector3(1, 1.05, 1).normalize();
    const target = new THREE.Vector3(b.centerX, 0.95, b.centerZ);
    const pos = target.clone().addScaledVector(dir, dist);
    if (animated) {
      this.animateCamera(pos, target, 820);
    } else {
      this.camera.position.copy(pos);
      this.controls.target.copy(target);
      this.camera.lookAt(target);
      this.controls.update();
    }
  }

  zoomIn(): void {
    this.zoomByFactor(0.84);
  }

  zoomOut(): void {
    this.zoomByFactor(1.18);
  }

  /**
   * 滚轮缩放：距离用缓出补间推到目标值，连续滚动会累计目标，
   * 不会一格一格硬跳，也不会因为最后一格来得晚被截断。
   */
  private zoomByFactor(factor: number, duration = 560): void {
    const now = performance.now();
    const current = this.currentDistance();
    const base = this.zoomAnim ? this.zoomAnim.to : current;
    const next = THREE.MathUtils.clamp(
      base * factor,
      this.controls.minDistance,
      this.controls.maxDistance,
    );
    if (Math.abs(next - base) < 0.0005) return;
    // 滚轮接管镜头：取消正在飞的聚焦 / 重置动画，避免两套补间抢机位
    this.animation = null;
    // 若刚打开 2.5D、俯仰过渡还没落地就被滚轮打断，这里把极角锁补上
    if (this.locked25D) this.applyLockBounds();

    if (!this.zoomAnim) {
      this.zoomAnim = { from: current, to: next, start: now, duration };
      return;
    }

    // 补间接近尾声时从当前位置续一段，保证新目标仍走完整的缓出
    if (now - this.zoomAnim.start > this.zoomAnim.duration * 0.72) {
      this.zoomAnim = { from: current, to: next, start: now, duration };
      return;
    }
    this.zoomAnim.to = next;
  }

  /** 相机到注视点的当前距离。 */
  private currentDistance(): number {
    return this.camera.position.distanceTo(this.controls.target);
  }

  dispose(): void {
    this.disposed = true;
    cancelAnimationFrame(this.raf);
    window.removeEventListener('resize', this.onResize);
    window.removeEventListener('wheel', this.onWheel, { capture: true } as EventListenerOptions);
    this.canvas.removeEventListener('pointerdown', this.onPointerDown);
    this.canvas.removeEventListener('pointermove', this.onPointerMove);
    this.canvas.removeEventListener('pointerup', this.onPointerUp);
    this.canvas.removeEventListener('pointerleave', this.onPointerLeave);
    this.controls.dispose();
    this.clearRoot();
    this.deviceLayer?.dispose();
    this.materials.dispose();
    this.envRT.dispose();
    this.renderer.dispose();
  }

  private rebuildWalls(): void {
    if (!this.plan || !this.root) return;
    this.resetWallTints();
    if (this.wallsGroup) {
      this.root.remove(this.wallsGroup);
      disposeGroup(this.wallsGroup, this.materials);
      this.wallsGroup = null;
    }
    this.wallsGroup = buildWalls(
      this.plan,
      this.materials,
      this.cutHeight,
      !!this.plan.DarkMainDoor,
      this.verticalScale,
    );
    this.root.add(this.wallsGroup);
    this.updateWallCutaway();
    this.rebuildCurtains();
  }

  /** 剖切高度改变时帘子跟着墙顶重挂：帘杆始终略低于当前墙顶。 */
  private rebuildCurtains(): void {
    if (!this.plan || !this.root) return;
    if (this.curtains) {
      this.root.remove(this.curtains.group);
      this.curtains.dispose();
      this.curtains = null;
    }
    this.curtains = new CurtainSystem(this.plan, this.materials, this.cutHeight, this.verticalScale, this.wallsGroup);
    this.curtains.setPositions(this.curtainStateCache);
    this.root.add(this.curtains.group);
  }

  /**
   * 瀹樻柟 3D Home 鐨勫疄澧欐槸鍓栧垏濞冨▋灞嬶細鏈濆悜鐩告満閭ｅ崐鍦堢殑澧欎細鑷姩璁╁紑銆?   * 澶滄櫙鐨勭幓鐠冪洅鐘舵€佸垯淇濈暀鍏ㄩ儴澧欎綋銆?   */
  private updateWallCutaway(): void {
    if (!this.wallsGroup) return;
    // 浅色玻璃盒不做剖切，保留完整轮廓。
    for (const wall of this.wallsGroup.children) wall.visible = true;
  }

  /** 房间名离地高度：抬到床、柜子这些家具上方，随层高轻微变化。 */
  private labelHeight(): number {
    return THREE.MathUtils.clamp(this.maxWallHeight * 0.46, 0.7, 1.5);
  }

  /** 房间名固定屏幕大小、始终面向相机：只随视角平移，不随旋转 / 缩放变形。 */
  private updateLabelScale(): void {
    if (!this.labelEntries.length) return;
    const viewport = this.renderer.domElement.clientHeight || 1;
    for (const entry of this.labelEntries) {
      // 名字是唯一的点击入口：悬停 / 聚焦时轻微放大，给出「这里可以点」的反馈。
      const active = entry.key === this.focusedLabelKey || entry.key === this.hoveredLabelKey;
      entry.hover += ((active ? 1 : 0) - entry.hover) * 0.2;
      const world = worldSizeForPixels(
        entry.mesh.position,
        this.camera,
        viewport,
        ROOM_LABEL_PIXELS * entry.scale * (1 + entry.hover * 0.1),
      );
      const image = entry.texture.image as HTMLCanvasElement | undefined;
      const ratio = image && image.height > 0 ? image.width / image.height : 1;
      entry.mesh.scale.set(world * ratio, world, 1);
    }
  }

  private rebuildLabels(): void {
    if (!this.plan || !this.root) return;
    if (this.labelsGroup) {
      this.root.remove(this.labelsGroup);
      disposeGroup(this.labelsGroup, this.materials);
      this.labelsGroup = null;
      this.labelEntries = [];
    }
    const labels = buildRoomLabels(this.plan, this.rooms, this.night, this.labelHeight());
    this.labelsGroup = labels.group;
    this.labelEntries = labels.entries;
    this.root.add(labels.group);
  }

  private paintRooms(): void {
    const hoverEnabled = this.rooms.length > 1;
    for (const room of this.rooms) {
      const focused = room.spec.Id === this.focusedRoomId;
      const hovered = hoverEnabled && room.spec.Id === this.hoveredRoomId;
      room.overlayMaterial.opacity = focused ? 0.16 : hovered ? 0.1 : 0;
      room.overlayMaterial.color.setHex(focused ? 0x4a74c9 : 0x5f88d8);
    }
  }

  /** 找包含某个平面坐标的房间：多个包围盒重叠时取面积最小的那间。 */
  private roomAt(x: number, z: number): RoomVisual | null {
    let best: RoomVisual | null = null;
    let bestArea = Infinity;
    for (const room of this.rooms) {
      const { min, max } = room.bbox;
      if (x < min.x - 0.05 || x > max.x + 0.05 || z < min.z - 0.05 || z > max.z + 0.05) continue;
      const area = (max.x - min.x) * (max.z - min.z);
      if (area < bestArea) {
        best = room;
        bestArea = area;
      }
    }
    return best;
  }

  /**
   * 开灯联动：房间亮起来交给真实的点光源 + 阴影（墙会把光挡住），
   * 这里只负责把多房间户型的整屋地面点亮、并把家具还原成夜间基色。
   */
  private refreshRoomLighting(): void {
    const lit = new Set<string>();
    const lamps: Array<{ x: number; z: number }> = [];
    for (const device of this.plan?.Devices ?? []) {
      if (device.Icon !== 'Light' || !device.IsOn) continue;
      lamps.push({ x: device.X, z: device.Y });
      const roomId = device.RoomId || this.roomAt(device.X, device.Y)?.spec.Id;
      if (roomId) lit.add(roomId);
    }
    this.lightMap?.update(this.night ? lamps : []);
    // 真实点光源的明暗交给 three 算：墙面、柜面、床品都会按法线出现层次，
    // 不再是把家具整体提亮成一片死白。distance 用光贴图算出的房间半径，
    // 光到墙根就衰减到 0，不投阴影也不会照亮隔壁房间。
    const reaches = this.lightMap?.reaches ?? [];
    for (const device of this.plan?.Devices ?? []) {
      if (device.Icon !== 'Light') continue;
      const bulb = this.roomLights.get(device.Id);
      if (!bulb) continue;
      bulb.userData.target = this.night && device.IsOn ? 26 : 0;
      const near = reaches.find((r) => Math.hypot(r.x - device.X, r.z - device.Y) < 0.6);
      bulb.distance = near ? near.reach * 1.05 : 7.2;
    }
    // 家具跟着光贴图染色：同一个房间内按离灯远近平滑变暖，隔壁房间一格都拿不到。
    const box = new THREE.Box3();
    const center = new THREE.Vector3();
    for (const list of this.furnitureByRoom.values()) {
      for (const furn of list) {
        box.setFromObject(furn).getCenter(center);
        const amount = this.night ? Math.min(1, (this.lightMap?.sample(center.x, center.z) ?? 0) * 0.6) : 0;
        this.tintFurniture(furn, amount);
      }
    }
  }

  /** 把克隆重出来的墙面材质还原回共享材质（换主题、重载户型时调用）。 */
  private resetWallTints(): void {
    for (const [mesh, tint] of this.wallTints) {
      mesh.material = tint.base;
      tint.mat.dispose();
    }
    this.wallTints.clear();
  }

  /** 家具暖化 / 还原：amount 0–1 按灯的距离衰减，只动纯色标准材质。 */
  private tintFurniture(group: THREE.Object3D, amount: number): void {
    const night = this.night;
    const k = THREE.MathUtils.clamp(amount, 0, 1);
    // 暗色参考图的亮灯家具是暖桃色（#F1CAAE），浅色参考图里只是轻微泛暖的灰米色。
    const warmTint = new THREE.Color(night ? 0xf0cbab : 0xd9cfc6);
    group.traverse((obj) => {
      if (!(obj instanceof THREE.Mesh)) return;
      const list = Array.isArray(obj.material) ? obj.material : [obj.material];
      const next: THREE.Material[] = [];
      let changed = false;
      for (let mat of list) {
        // 贴图的家具（木桌面、布艺）也参与暖化：只乘底色，不动贴图本身。
        if (!(mat instanceof THREE.MeshStandardMaterial)) {
          next.push(mat);
          continue;
        }
        // 自发光材质（屏幕、灯罩）不参与染色；但我们自己加的夜间垫光不算，否则一开灯就再也暖不回来。
        if (mat.emissive.getHex() !== 0 && !mat.userData.warmClone && !mat.userData.nightBaseEmissive) {
          next.push(mat);
          continue;
        }
        // 材质是跨房间共享缓存的，先克隆一份再染色，别把邻居房间一起染暖。
        if (!mat.userData.warmClone) {
          const clone = mat.clone();
          clone.userData = { ...mat.userData, warmClone: true, sharedMap: true };
          mat = clone;
          changed = true;
        }
        this.applyFurnitureBase(mat);
        // 只在颜色上做暖化，且按距离衰减；不给家具加自发光，
        // 否则柜子会像自带灯一样发亮，完全不像被照亮的。
        if (k > 0.002) mat.color.lerp(warmTint, (night ? 0.55 : 0.35) * k);
        // 夜里的环境光是冷蓝的，暖色底色在蓝光下会被压回灰紫；补一点很淡的暖自发光当"灯光反弹"，
        // 强度按 k 衰减，房间外的家具一点都拿不到。
        if (night) {
          mat.emissive.setHex(0x16233c).lerp(new THREE.Color(0x8a5a30), 0.28 * k);
          mat.emissiveIntensity = 0.2 + 0.3 * k;
        } else {
          mat.emissive.setHex(0x000000);
          mat.emissiveIntensity = 0;
        }
        mat.userData.nightBaseEmissive = night;
        mat.userData.nightBaseEmissive = night;
        next.push(mat);
      }
      if (changed) obj.material = Array.isArray(obj.material) ? next : next[0];
    });
  }

  /** 家具主题基色：白天用原色，夜里收成同一套深灰，只保留明度关系。 */
  private applyFurnitureBase(mat: THREE.MeshStandardMaterial): void {
    if (!mat.userData.dayColor) mat.userData.dayColor = mat.color.clone();
    const day = mat.userData.dayColor as THREE.Color;
    if (!this.night) {
      mat.color.copy(day).multiplyScalar(0.97);
      return;
    }
    if (!mat.userData.nightColor) {
      const hsl = { h: 0, s: 0, l: 0 };
      // 用 sRGB 的 HSL 算，数值才和肉眼看到的深浅对得上。
      day.getHSL(hsl, THREE.SRGBColorSpace);
      // 夜景是深蓝灰的玻璃盒，但家具本身是灰色极简：不再整体染成海军蓝，
      // 只留一丝冷调，明度铺到 12%–38%，体块靠深浅关系分开。
      mat.userData.nightColor = new THREE.Color().setHSL(
        THREE.MathUtils.lerp(hsl.h, 0.62, 0.4),
        THREE.MathUtils.clamp(hsl.s * 0.5 + 0.02, 0.02, 0.08),
        THREE.MathUtils.clamp(0.04 + hsl.l * 0.46, 0.12, 0.38),
        THREE.SRGBColorSpace,
      );
    }
    mat.color.copy(mat.userData.nightColor as THREE.Color);
  }

  private applyTheme(): void {
    const night = this.night;
    // 主题切换会重设共享玻璃材质，先把按房间染暖的墙面还原回共享材质。
    this.resetWallTints();
    const fog = this.scene.fog as THREE.Fog;
    // 参考图：白天是一整片钴蓝展台，夜里是深海军蓝，模型靠磨砂白墙和暖光浮出来。
    fog.color.set(night ? 0x1a2640 : 0x5b80b8);
    fog.near = night ? 40 : 60;
    fog.far = night ? 170 : 210;

    // 夜景结构光：参考图是"发光的半透明模型"而不是黑盒子——
    // 未开灯房间也要有 #2A3A5C 左右的可读亮度，靠冷蓝底光 + 白边把体块撑起来。
    this.hemi.color.set(night ? 0xa8c0ea : 0xffffff);
    this.hemi.groundColor.set(night ? 0x27365a : 0xcfd8e6);
    // 夜里天光的投影也压淡，室内以灯光层次为主，不要出现大片硬暗区。
    this.sun.shadow.intensity = night ? 0.55 : 0.9;
    this.hemi.intensity = night ? 0.8 : 0.9;

    this.sun.color.set(night ? 0xc0d4f4 : 0xf2f7ff);
    this.sun.intensity = night ? 0.42 : 0.85;

    this.fill.intensity = night ? 0.16 : 0.25;
    this.rim.color.set(night ? 0x9dc0ff : 0xffffff);
    this.rim.intensity = night ? 0.5 : 0.12;
    this.ambient.color.set(night ? 0x5c74a8 : 0xffffff);
    this.ambient.intensity = night ? 0.26 : 0.1;

    this.renderer.toneMappingExposure = night ? 0.95 : 0.95;
    this.scene.environmentIntensity = night ? 0.3 : 0.45;

    this.materials.glass.color.set(night ? 0x9fb4d8 : 0xe6f2fa);
    this.materials.glass.opacity = night ? 0.14 : 0.1;
    // 磨砂玻璃墙：夜里是半透明的蓝灰玻璃，靠渐变 alphaMap 出"上浓下淡"的体积感。
    this.materials.wallGlass.color.set(night ? 0x33486d : 0xf3f8ff);
    this.materials.wallGlass.opacity = night ? 0.7 : 0.5;
    this.materials.wallGlass.emissive.set(night ? 0x18253e : 0x000000);
    this.materials.wallGlass.emissiveIntensity = night ? 0.34 : 0;
    this.materials.wallGlassInner.color.set(night ? 0x3a4f74 : 0xf5faff);
    this.materials.wallGlassInner.opacity = night ? 0.6 : 0.34;
    this.materials.wallGlassInner.emissive.set(night ? 0x1c2b46 : 0x000000);
    this.materials.wallGlassInner.emissiveIntensity = night ? 0.34 : 0;
    this.materials.windowGlass.color.set(night ? 0x243a5e : 0xe8f2fb);
    this.materials.windowGlass.opacity = night ? 0.3 : 0.12;
    this.materials.windowGlass.emissive.set(night ? 0x0e1c34 : 0x000000);
    this.materials.windowGlass.emissiveIntensity = night ? 0.3 : 0;
    // 墙端的竖向接缝线：夜里墙面本身是深蓝，这条柱只要一丝「这里有段墙」的暗示，
    // 0.12 仍然跳得出来，压到 0.05 差不多贴着墙面自身的明度。
    this.materials.rail.color.set(night ? 0xb9cbe6 : 0xffffff);
    this.materials.rail.opacity = night ? 0.05 : 0.12;
    this.materials.railTop.color.set(night ? 0xe4edfa : 0xfafdff);
    // 墙顶高光：浅色下 0.28 几乎看不出墙顶轮廓，抬到 0.4 才有亚克力顶面那圈亮；
    // 夜里维持 0.34，不让白线抢室内灯光。
    this.materials.railTop.opacity = night ? 0.34 : 0.4;
    this.materials.wallSolid.color.set(night ? 0x2a3b58 : 0xe6ecf4);
    this.materials.wallSolid.opacity = 0.94;
    // 墙顶切面是参考图里最抓眼的一圈亮白边：模型像一块亚克力，顶面被灯光打亮。
    this.materials.wallTop.color.set(night ? 0xe8f0ff : 0xf2f6fb);
    this.materials.wallTop.emissive.set(night ? 0x93a9cc : 0x000000);
    this.materials.wallTop.emissiveIntensity = night ? 0.45 : 0;
    this.materials.frameBlue.color.set(night ? 0x7e98c0 : 0xe4edf6);
    this.materials.frameBlue.emissive.set(night ? 0x1a2942 : 0x000000);
    this.materials.frameBlue.emissiveIntensity = night ? 0.22 : 0;
    this.materials.frameBlue.opacity = 0.9;
    // 窗框只留隐约一点：白天几乎融进玻璃墙，夜里一道淡淡的冷蓝细线。
    this.materials.frameWindow.color.set(night ? 0x8fa6c8 : 0xe9f1fa);
    this.materials.frameWindow.opacity = night ? 0.32 : 0.26;
    // 窗帘：参考图里是冷白偏蓝的半透明纱帘，是暗画面里的一点亮，但绝不能糊成白板。
    this.materials.curtain.color.set(night ? 0x8296b4 : 0xdfe8f2);
    this.materials.curtain.opacity = night ? 0.38 : 0.6;
    this.materials.curtainBlackout.color.set(night ? 0x7486a4 : 0xdde5ee);
    this.materials.curtainSheer.color.set(night ? 0xa9b8d0 : 0xf2f7fd);
    this.materials.curtainSheer.opacity = night ? 0.2 : 0.35;
    // 楼板：夜里是比背景略深的藏青厚板，参考图 #2B3355。
    this.materials.base.color.set(night ? 0x2b3b5e : 0x6b84ae);
    this.materials.base.emissive.set(night ? 0x16233c : 0x000000);
    this.materials.base.emissiveIntensity = night ? 0.4 : 0;
    this.materials.contact.opacity = night ? 0.38 : 0.18;
    this.materials.lampShade.emissiveIntensity = night ? 0.9 : 0.15;
    this.materials.bulb.emissiveIntensity = night ? 2.8 : 1.2;
    this.materials.screen.emissiveIntensity = night ? 0.5 : 0.3;

    // 底座冷光：参考图里几乎没有外溢光晕，只保留极淡一层，避免画面中间糊一团蓝。
    const baseGlow = this.baseGroup?.userData.glow as THREE.Mesh | undefined;
    if (baseGlow) {
      const glowMat = baseGlow.material as THREE.MeshBasicMaterial;
      glowMat.opacity = night ? 0.07 : 0.3;
      glowMat.color.set(night ? 0x7d9bd8 : 0xffffff);
      baseGlow.scale.setScalar(night ? 1.02 : 1);
    }
    const baseShadow = this.baseGroup?.userData.shadow as THREE.Mesh | undefined;
    if (baseShadow) {
      baseShadow.visible = false;
    }

    // 夜间地板不能压成黑块：参考图未开灯地面是 #212E4E，靠环境光自己落到这个亮度。
    for (const room of this.rooms) {
      const mat = room.floor.material;
      if (mat instanceof THREE.MeshStandardMaterial) {
        mat.color.set(night ? 0x6f83ab : 0xffffff);
      }
    }
    const furnitureMats = new Set<THREE.MeshStandardMaterial>();
    this.root?.traverse((obj) => {
      if (!(obj instanceof THREE.Mesh)) return;
      let parent: THREE.Object3D | null = obj;
      let furniture = false;
      while (parent && parent !== this.root) {
        if (parent.userData.kind) {
          furniture = true;
          break;
        }
        parent = parent.parent;
      }
      if (!furniture) return;
      const list = Array.isArray(obj.material) ? obj.material : [obj.material];
      for (const mat of list) {
        if (mat instanceof THREE.MeshStandardMaterial) furnitureMats.add(mat);
      }
    });
    for (const mat of furnitureMats) {
      // 带贴图 / 自发光的（电视屏、画、灯罩）保持原色；暖化克隆体照常参与主题重排。
      if (mat.map || (mat.emissive.getHex() !== 0 && !mat.userData.warmClone)) continue;
      this.applyFurnitureBase(mat);
    }

    // 没有灯点位的老户型补一层暖光；有灯的户型由灯具自己的点光源负责。
    this.refreshWarmPools();
    this.refreshRoomLighting();
  }

  /** 兜底暖光池：已停用——没开灯的房间就该是暗的，亮度只跟真实灯态走。 */
  private refreshWarmPools(): void {
    const pools = this.warmGroup?.userData.pools as WarmPool[] | undefined;
    if (!pools?.length) return;
    for (const pool of pools) {
      pool.light.visible = false;
      pool.glow.visible = false;
      pool.light.castShadow = false;
      pool.light.intensity = 0;
      (pool.glow.material as THREE.MeshBasicMaterial).opacity = 0;
    }
  }

  private fitDistance(width: number, depth: number, padding = 1.4, min = 4): number {
    const vFov = THREE.MathUtils.degToRad(this.camera.fov);
    const hFov = 2 * Math.atan(Math.tan(vFov / 2) * Math.max(0.3, this.camera.aspect));
    const dv = Math.max(depth, 1.2) / 2 / Math.tan(vFov / 2);
    const dh = Math.max(width, 1.2) / 2 / Math.tan(hFov / 2);
    return Math.max(min, Math.max(dv, dh) * padding + 1.2);
  }

  /**
   * 聚焦一间房 / 一个房间名的机位：保留当前水平朝向，俯角固定得更竖一些，
   * 并按俯视后的实际投影尺寸算距离，不会像全景公式那样把房间推得很远。
   */
  private focusCameraAt(
    target: THREE.Vector3,
    width: number,
    depth: number,
    minDist: number,
  ): void {
    const polarDeg = this.locked25D ? FloorplanViewer.VIEW_25D_POLAR : FloorplanViewer.FOCUS_POLAR;
    const polar = THREE.MathUtils.degToRad(polarDeg);

    const offset = this.camera.position.clone().sub(this.controls.target);
    let azimuth = Math.atan2(offset.x, offset.z);
    if (!Number.isFinite(azimuth)) azimuth = Math.PI / 4;

    const dist = this.fitFocusDistance(width, depth, polarDeg, azimuth, minDist);
    const horizontal = dist * Math.sin(polar);
    const pos = new THREE.Vector3(
      target.x + Math.sin(azimuth) * horizontal,
      target.y + dist * Math.cos(polar),
      target.z + Math.cos(azimuth) * horizontal,
    );
    this.animateCamera(pos, target, 740);
  }

  /** 房间是躺在地面上的矩形：按当前朝向和俯角换算它在屏幕上真正占的宽 / 高。 */
  private fitFocusDistance(
    width: number,
    depth: number,
    polarDeg: number,
    azimuth: number,
    min = 2.6,
    padding = 1.14,
  ): number {
    const vFov = THREE.MathUtils.degToRad(this.camera.fov);
    const hFov = 2 * Math.atan(Math.tan(vFov / 2) * Math.max(0.3, this.camera.aspect));
    const cosA = Math.abs(Math.cos(azimuth));
    const sinA = Math.abs(Math.sin(azimuth));
    // 竖直方向要乘 sin(俯角)，越接近俯视，进深越完整地铺在屏幕高度上。
    const tilt = Math.max(0.35, Math.cos(THREE.MathUtils.degToRad(polarDeg)));
    const spanW = Math.max(0.9, width * cosA + depth * sinA);
    const spanD = Math.max(0.9, (width * sinA + depth * cosA) * tilt);
    const dv = spanD / 2 / Math.tan(vFov / 2);
    const dh = spanW / 2 / Math.tan(hFov / 2);
    return Math.max(min, Math.max(dv, dh) * padding + 0.9);
  }

  private animateCamera(
    toPos: THREE.Vector3,
    toTarget: THREE.Vector3,
    duration: number,
    done?: () => void,
  ): void {
    this.zoomAnim = null;
    this.animation = {
      fromPos: this.camera.position.clone(),
      fromTarget: this.controls.target.clone(),
      toPos,
      toTarget,
      start: performance.now(),
      duration,
      done,
    };
  }

  /** 缓出（三次）：起步就走，越到后面越慢，最后一段慢慢贴住目标。 */
  private static easeOutCubic(t: number): number {
    return 1 - Math.pow(1 - t, 3);
  }

  /**
   * 把设备层从当前的 root 上摘下来，交给下一次 load 复用。
   * 先摘再 null，clearRoot 就不会把它连同贴图、网页层按钮一起销毁。
   */
  private takeDevices(): DeviceLayer | null {
    const layer = this.deviceLayer;
    if (!layer) return null;
    layer.group.parent?.remove(layer.group);
    layer.lightsGroup.parent?.remove(layer.lightsGroup);
    this.deviceLayer = null;
    return layer;
  }

  private clearRoot(): void {
    if (this.root) {
      this.scene.remove(this.root);
      disposeGroup(this.root, this.materials);
      this.root = null;
    }
    this.deviceLayer?.dispose();
    this.deviceLayer = null;
    this.curtains?.dispose();
    this.curtains = null;
    this.curtainStateCache = {};
    this.rooms = [];
    this.roomPickables = [];
    this.furnitureByRoom.clear();
    this.baseGroup = null;
    this.wallsGroup = null;
    this.warmGroup = null;
    this.labelsGroup = null;
    this.labelEntries = [];
    this.focusedRoomId = null;
    this.hoveredRoomId = null;
    this.focusedLabelKey = null;
    this.hoveredLabelKey = null;
    this.hoveredDeviceId = null;
  }

  private bindEvents(): void {
    window.addEventListener('resize', this.onResize);
    // 捕获阶段先接滚轮：画布上的缩放不再交给 OrbitControls 直接推距离
    window.addEventListener('wheel', this.onWheel, { passive: false, capture: true });
    this.canvas.addEventListener('pointerdown', this.onPointerDown);
    this.canvas.addEventListener('pointermove', this.onPointerMove);
    this.canvas.addEventListener('pointerup', this.onPointerUp);
    this.canvas.addEventListener('pointerleave', this.onPointerLeave);
  }

  private onResize = (): void => this.resize();

  /** 只接管落在 3D 画布上的滚轮；房间列表、设置菜单等浮层照常滚动。 */
  private onWheel = (event: WheelEvent): void => {
    if (event.target !== this.canvas || !this.bounds) return;
    event.preventDefault();
    event.stopPropagation();

    let delta = event.deltaY;
    if (event.deltaMode === 1) delta *= 16;
    else if (event.deltaMode === 2) delta *= window.innerHeight;
    // 触控板惯性可能一帧给几百：夹住单次输入，剩下的交给连续事件累计
    delta = THREE.MathUtils.clamp(delta, -240, 240);
    if (Math.abs(delta) < 0.01) return;
    this.zoomByFactor(Math.pow(0.9, -delta / 100));
  };

  private resize(): void {
    const width = window.innerWidth;
    const height = window.innerHeight;
    this.camera.aspect = width / Math.max(1, height);
    this.camera.updateProjectionMatrix();
    this.renderer.setSize(width, height, false);
  }

  private onPointerDown = (event: PointerEvent): void => {
    this.animation = null;
    if (this.locked25D) this.applyLockBounds();
    this.controls.enabled = true;
    this.down = { x: event.clientX, y: event.clientY, button: event.button };
    if (event.button === 0) this.canvas.classList.add('dragging');
  };

  private onPointerMove = (event: PointerEvent): void => {
    this.pointer.x = event.clientX;
    this.pointer.y = event.clientY;
    if (event.buttons !== 0) {
      this.callbacks.onDeviceHover?.(null, event.clientX, event.clientY);
      // 拖动视角时房间名提示跟着收起，别挡着拖拽。
      this.callbacks.onLabelHover?.(null, event.clientX, event.clientY);
      return;
    }
    this.updateHover(event.clientX, event.clientY);
  };

  private onPointerUp = (event: PointerEvent): void => {
    this.canvas.classList.remove('dragging');
    if (!this.down || this.down.button !== 0 || event.button !== 0) {
      this.down = null;
      return;
    }
    const dx = event.clientX - this.down.x;
    const dy = event.clientY - this.down.y;
    this.down = null;
    if (Math.hypot(dx, dy) > 5) return;
    this.handleClick(event.clientX, event.clientY);
  };

  private onPointerLeave = (): void => {
    this.canvas.classList.remove('dragging', 'pointing');
    this.hoveredDeviceId = null;
    this.hoveredRoomId = null;
    this.hoveredLabelKey = null;
    this.deviceLayer?.setHover(null);
    this.paintRooms();
    this.callbacks.onDeviceHover?.(null, 0, 0);
    this.callbacks.onLabelHover?.(null, 0, 0);
  };

  private handleClick(x: number, y: number): void {
    const hit = this.pick(x, y);
    if (hit.device) {
      // 窗帘不再一点就整台开 / 关：弹出控制卡，布帘 / 纱帘各自开、停、关。
      if (hit.device.Icon === 'Curtain' && (hit.device.CurtainLayers?.length ?? 0) > 0) {
        this.callbacks.onDeviceMenu?.(hit.device, x, y);
        this.updateHover(x, y);
        return;
      }
      this.deviceLayer?.toggle(hit.device);
      this.updateHover(x, y);
      return;
    }
    // 只有点房间名才聚焦；点地板、墙、空白都不动视角。
    if (hit.label) {
      this.toggleLabelFocus(hit.label);
      this.updateHover(x, y);
      return;
    }
    // 房子外围的空白：单击回到默认全景，作为随时退出的入口。
    if (!this.hitHouse(x, y)) this.focusRoom(null);
  }

  private updateHover(x: number, y: number): void {
    const hit = this.pick(x, y);
    const device = hit.device;
    const label = hit.label;
    const labelKey = label?.key ?? null;

    if ((device?.Id ?? null) !== this.hoveredDeviceId) {
      this.hoveredDeviceId = device?.Id ?? null;
      this.deviceLayer?.setHover(this.hoveredDeviceId);
    }
    if (labelKey !== this.hoveredLabelKey) this.hoveredLabelKey = labelKey;
    const roomId = device?.RoomId || label?.roomId || null;
    if (roomId !== this.hoveredRoomId) {
      this.hoveredRoomId = roomId;
      this.paintRooms();
    }

    this.canvas.classList.toggle('pointing', !!device || !!label);
    this.callbacks.onDeviceHover?.(device, x, y);
    // 悬停房间名时给出「可以点」的说明；聚焦后再悬停提示改成退回全屋。
    this.callbacks.onLabelHover?.(
      label
        ? { key: label.key, name: label.name, focused: label.key === this.focusedLabelKey }
        : null,
      x,
      y,
    );
  }

  private pick(x: number, y: number): { device: PlanDevice | null; label: LabelEntry | null } {
    const rect = this.canvas.getBoundingClientRect();
    this.ndc.x = ((x - rect.left) / rect.width) * 2 - 1;
    this.ndc.y = -((y - rect.top) / rect.height) * 2 + 1;
    this.raycaster.setFromCamera(this.ndc, this.camera);

    // 房间名始终画在最上层：先判名字，再判设备圆点。
    if (this.labelsGroup?.visible && this.labelEntries.length) {
      const hits = this.raycaster.intersectObjects(
        this.labelEntries.map((entry) => entry.mesh),
        false,
      );
      const first = hits[0]?.object;
      const entry = first ? this.labelEntries.find((item) => item.mesh === first) ?? null : null;
      if (entry) return { device: null, label: entry };
    }

    const device = this.deviceLayer?.raycast(this.raycaster) ?? null;
    return { device, label: null };
  }

  /** 这一下是不是点在房子上：碰到贴地楼板就算落在户型范围内，地面光晕不算。 */
  private hitHouse(x: number, y: number): boolean {
    if (!this.baseGroup) return false;
    const rect = this.canvas.getBoundingClientRect();
    this.ndc.x = ((x - rect.left) / rect.width) * 2 - 1;
    this.ndc.y = -((y - rect.top) / rect.height) * 2 + 1;
    this.raycaster.setFromCamera(this.ndc, this.camera);
    const glow = this.baseGroup.userData.glow as THREE.Object3D | undefined;
    return this.raycaster
      .intersectObject(this.baseGroup, true)
      .some((hit) => !glow || hit.object !== glow);
  }

  private loop = (): void => {
    if (this.disposed) return;
    this.raf = requestAnimationFrame(this.loop);
    const now = performance.now();

    if (this.animation) {
      const a = this.animation;
      const t = Math.min(1, (now - a.start) / a.duration);
      const e = 1 - Math.pow(1 - t, 3);
      this.camera.position.lerpVectors(a.fromPos, a.toPos, e);
      this.controls.target.lerpVectors(a.fromTarget, a.toTarget, e);
      this.camera.lookAt(this.controls.target);
      if (t >= 1) {
        this.animation = null;
        a.done?.();
      }
    }

    // 滚轮缩放：只沿当前视线方向改距离，俯仰和左右朝向都不动
    if (this.zoomAnim) {
      const z = this.zoomAnim;
      const t = Math.min(1, (now - z.start) / z.duration);
      const e = FloorplanViewer.easeOutCubic(t);
      const dist = z.from + (z.to - z.from) * e;
      const dir = this.camera.position.clone().sub(this.controls.target);
      const len = dir.length();
      if (len > 0.0001) {
        dir.multiplyScalar(dist / len);
        this.camera.position.copy(this.controls.target).add(dir);
      }
      if (t >= 1) this.zoomAnim = null;
    }

    this.controls.update();
    // 开灯房间的暖地面平滑渐亮 / 渐灭，不做硬切。
    for (const room of this.rooms) {
      const mat = room.warmMaterial;
      const target = (mat.userData.target as number) ?? 0;
      if (Math.abs(mat.opacity - target) > 0.004) {
        mat.opacity += (target - mat.opacity) * 0.14;
      } else if (mat.opacity !== target) {
        mat.opacity = target;
      }
    }
    // 设备圆点与房间名按屏幕像素保持大小，缩放视角时不会再变大变小。
    for (const bulb of this.roomLights.values()) {
      const target = (bulb.userData.target as number) ?? 0;
      if (Math.abs(bulb.intensity - target) > 0.05) bulb.intensity += (target - bulb.intensity) * 0.16;
      else bulb.intensity = target;
    }
    const viewport = this.renderer.domElement.clientHeight;
    this.deviceLayer?.update(this.camera, viewport);
    this.updateLabelScale();
    this.curtains?.update(performance.now());
    this.renderer.render(this.scene, this.camera);
    // 画完立刻抓帧给按钮做真实毛玻璃；放在 render 后同一帧，缓冲还没被合成清掉。
    // 抓帧失败（例如画布被跨域纹理污染）就维持 CSS 兜底底色，不影响主渲染循环。
    try {
      this.deviceLayer?.captureFrost(this.canvas);
    } catch {
      /* 毛玻璃只是装饰，失败不打断渲染 */
    }
  };
}

/** 没有灯点位的老户型：床和厨房给一团常亮的暖光，避免夜景一片死黑。 */
interface WarmPool {
  light: THREE.PointLight;
  glow: THREE.Mesh;
  role: 'bed' | 'kitchen' | 'lamp';
  /** 家具染暖用的真实中心（光斑可能为了不出户外被内收过）。 */
  warmAt?: { x: number; z: number };
}

function buildWarmPools(plan: PlanDocument): THREE.Group {
  const group = new THREE.Group();
  group.name = 'warm-rooms';
  const pools: WarmPool[] = [];
  const texture = warmGlowTexture();

  // 有灯点位的户型：开灯时由灯自己那盏点光源负责整间亮起来；
  // 但真灯全关的夜里如果一点都不补光，画面会是一片死黑，没有参考图那种暖光焦点。
  // 所以再按户型自带的落地灯 / 吊灯 / 台灯补两处氛围暖光，只在没有真灯亮着时显示。
  const hasLightDevices = plan.Devices.some((d) => d.Icon === 'Light');

  const add = (x: number, z: number, role: WarmPool['role'], size: number) => {
    const light = new THREE.PointLight(0xffd2a0, 1, 6.5, 1.85);
    light.position.set(x, role === 'lamp' ? 1.35 : 1.8, z);
    light.castShadow = false;
    light.userData.role = role;
    group.add(light);

    const glow = new THREE.Mesh(
      new THREE.PlaneGeometry(size, size),
      new THREE.MeshBasicMaterial({
        // 亮灯房间铺的是"整片奶油地板"，其它暖源才是灯下光斑。
        map: role === 'bed' ? warmFloorTexture() : texture,
        transparent: true,
        opacity: 0.3,
        depthWrite: false,
        side: THREE.DoubleSide,
        blending: THREE.NormalBlending,
      }),
    );
    glow.rotation.x = -Math.PI / 2;
    glow.position.set(x, role === 'bed' ? 0.05 : 0.045, z);
    // 房间地板是半透明的、renderOrder=1，暖光斑必须排在它后面，否则会被整片盖掉。
    glow.renderOrder = 4;
    glow.userData.role = role;
    group.add(glow);

    pools.push({ light, glow, role });
  };

  // 只挑最大的一张床当主卧焦点：参考图里整屋只有一间房是亮的，两间同时暖会散掉。
  const beds = plan.Furniture.filter((f) => f.Kind === 'Bed')
    .sort((a, b) => b.W * b.D - a.W * a.D)
    .slice(0, 1);  const lampKinds = new Set(['PendantLamp', 'FloorLamp', 'TableLamp']);
  const lamps = plan.Furniture.filter((f) => lampKinds.has(f.Kind))
    .map((f) => {
      const x = f.X + f.W / 2;
      const z = f.Y + f.D / 2;
      // 优先卧室里的那盏：参考图的暖光就是从床边铺开的。
      const toBed = beds.length
        ? Math.min(...beds.map((b) => Math.hypot(x - (b.X + b.W / 2), z - (b.Y + b.D / 2))))
        : 0;
      return { x, z, toBed };
    })
    .sort((a, b) => a.toBed - b.toBed)
    .slice(0, 2);
  for (const lamp of lamps) add(lamp.x, lamp.z, 'lamp', 3.4);

  // 床和厨房台面永远建一组暖光池：真机户型经常只有一盏吸顶灯（甚至全关），
  // 没有它们夜景就完全没有参考图那种"一间卧室亮着"的焦点。有真灯亮起时自动让位。
  const bounds = computeBounds(plan);
  // 真机户型常把整层做成一个大房间，没有可用的房间多边形；
  // 但 RoomLabels 里有「主卧」这种房间名坐标，用它当暖光圆心最贴近参考图（光从房间中间散开）。
  const labels = plan.RoomLabels ?? [];
  const bedLabel = labels.find((l) => /主卧|卧室|次卧/.test(l.Text) && !/卫/.test(l.Text));
  for (const bed of beds) {
    // 光斑半径压在房间尺度内：跨过墙就会被一眼看出是假的。
    const r = 2.2;
    const bx = bed.X + bed.W / 2;
    const bz = bed.Y + bed.D / 2;
    const baseX = bedLabel ? bedLabel.X : bx;
    const baseZ = bedLabel ? bedLabel.Y : bz;
    // 贴着外墙的房间要把光斑整体往户型里收一点，别糊到户外的透明背景上。
    const cx = THREE.MathUtils.clamp(baseX, bounds.minX + r + 0.4, bounds.maxX - r - 0.4);
    const cz = THREE.MathUtils.clamp(baseZ, bounds.minY + r + 0.4, bounds.maxY - r - 0.4);
    add(cx, cz, 'bed', r * 2);
    pools[pools.length - 1].warmAt = { x: bx, z: bz };
  }
  const counters = plan.Furniture.filter((f) => f.Kind === 'KitchenCounter');
  if (counters.length) {
    const kitchenLabel = labels.find((l) => /厨房|餐厨/.test(l.Text));
    const x = kitchenLabel
      ? kitchenLabel.X
      : counters.reduce((sum, f) => sum + f.X + f.W / 2, 0) / counters.length;
    const z = kitchenLabel
      ? kitchenLabel.Y
      : counters.reduce((sum, f) => sum + f.Y + f.D / 2, 0) / counters.length;
    add(x, z, 'kitchen', 3);
  }
  group.userData.pools = pools;
  return group;
}

let cachedWarmGlow: THREE.CanvasTexture | null = null;

function warmGlowTexture(): THREE.CanvasTexture {
  if (cachedWarmGlow) return cachedWarmGlow;
  const size = 128;
  const canvas = document.createElement('canvas');
  canvas.width = size;
  canvas.height = size;
  const ctx = canvas.getContext('2d')!;
  const gradient = ctx.createRadialGradient(size / 2, size / 2, 4, size / 2, size / 2, size / 2);
  gradient.addColorStop(0, 'rgba(255, 214, 160, 0.85)');
  gradient.addColorStop(0.45, 'rgba(255, 194, 130, 0.4)');
  gradient.addColorStop(1, 'rgba(255, 180, 110, 0)');
  ctx.fillStyle = gradient;
  ctx.fillRect(0, 0, size, size);
  cachedWarmGlow = new THREE.CanvasTexture(canvas);
  cachedWarmGlow.colorSpace = THREE.SRGBColorSpace;
  return cachedWarmGlow;
}

let cachedWarmFloor: THREE.CanvasTexture | null = null;

/**
 * 亮灯房间的地面：中间一大片近乎不透的奶油色，边缘慢慢化开，
 * 对应参考图里 #FDE1BD 的整片暖地板，而不是一盏灯下的小光斑。
 */
function warmFloorTexture(): THREE.CanvasTexture {
  if (cachedWarmFloor) return cachedWarmFloor;
  const size = 256;
  const canvas = document.createElement('canvas');
  canvas.width = size;
  canvas.height = size;
  const ctx = canvas.getContext('2d')!;
  const gradient = ctx.createRadialGradient(size / 2, size / 2, size * 0.06, size / 2, size / 2, size / 2);
  gradient.addColorStop(0, 'rgba(255, 251, 242, 0.98)');
  gradient.addColorStop(0.42, 'rgba(255, 243, 224, 0.95)');
  gradient.addColorStop(0.62, 'rgba(255, 232, 203, 0.72)');
  gradient.addColorStop(0.82, 'rgba(255, 219, 174, 0.28)');
  gradient.addColorStop(1, 'rgba(255, 210, 160, 0)');
  ctx.fillStyle = gradient;
  ctx.fillRect(0, 0, size, size);
  cachedWarmFloor = new THREE.CanvasTexture(canvas);
  cachedWarmFloor.colorSpace = THREE.SRGBColorSpace;
  return cachedWarmFloor;
}

function disposeGroup(group: THREE.Object3D, materials: Materials): void {
  group.traverse((obj) => {
    const mesh = obj as THREE.Mesh;
    if (mesh.geometry) mesh.geometry.dispose();
    const mat = mesh.material as THREE.Material | THREE.Material[] | undefined;
    if (!mat) return;
    const list = Array.isArray(mat) ? mat : [mat];
    for (const m of list) {
      if (materials.shared.has(m)) continue;
      const anyMat = m as THREE.MeshStandardMaterial;
      // 暖化克隆体引用的贴图仍归共享材质库管，这里不能顺手释放。
      if (anyMat.map && !anyMat.userData.sharedMap) anyMat.map.dispose();
      m.dispose();
    }
  });
}


