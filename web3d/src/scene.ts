import * as THREE from 'three';
import { OrbitControls } from 'three/addons/controls/OrbitControls.js';
import { RoomEnvironment } from 'three/addons/environments/RoomEnvironment.js';
import type { Bounds, PlanDevice, PlanDocument, PlanFurniture, PlanPoint } from './types';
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
import { buildFurniture, FULL_HEIGHT_KINDS } from './furniture';
import { DeviceLayer } from './devices';
import { CurtainSystem, type CurtainCommand } from './curtains';
import { worldSizeForPixels } from './screen';
import { RoomLightMap, STRIP_REACH, type LightStripSegment } from './lightmap';
import { rectContains, roomRectAround } from './roomBounds';
import { normalizeWeather, WeatherSystem, weatherAtmosphere, type WeatherMode } from './weather';

interface LightSpace {
  name: string;
  x: number;
  z: number;
  contains: (x: number, z: number) => boolean;
}

/** 灯带家具在平面上的世界线段（两端点）：长轴方向与 buildFurniture 的朝向一致，带上额外旋转角。 */
function stripSegmentOf(f: PlanFurniture): LightStripSegment {
  const longIsX = f.W >= f.D;
  const width = longIsX ? f.W : f.D;
  const baseAngle = longIsX ? 0 : 270;
  const theta = THREE.MathUtils.degToRad(-(baseAngle + (f.Angle || 0)));
  const cx = f.X + f.W / 2;
  const cz = f.Y + f.D / 2;
  const half = Math.max(0.05, width / 2);
  const hx = Math.cos(theta) * half;
  const hz = -Math.sin(theta) * half;
  return { x1: cx - hx, z1: cz - hz, x2: cx + hx, z2: cz + hz };
}

/** 挂靠灯具光源挂高：吊灯 / 吸顶灯靠近天花，落地灯在灯杆中段，台灯在灯罩高度。 */
function hostLampY(kind: string): number {
  if (kind === 'TableLamp') return 0.9;
  if (kind === 'FloorLamp') return 1.4;
  if (kind === 'PendantLamp' || kind === 'CeilingLamp') return 2.3;
  return 2.32;
}

function pointInPolygon(points: PlanPoint[], x: number, z: number): boolean {
  let inside = false;
  for (let i = 0, j = points.length - 1; i < points.length; j = i++) {
    const xi = points[i].X;
    const zi = points[i].Y;
    const xj = points[j].X;
    const zj = points[j].Y;
    if (zi > z !== zj > z && x < ((xj - xi) * (z - zi)) / (zj - zi) + xi) inside = !inside;
  }
  return inside;
}

/** 房间名在屏幕上的目标高度（CSS 像素），不随视角远近缩放；压小一号，别抢设备的视觉重心。 */
const ROOM_LABEL_PIXELS = 24;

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
  /** 左键点设备控件：交给页面判断有没有直接开关（有就开关，没有就弹菜单）。 */
  onDeviceClick?: (device: PlanDevice, clientX: number, clientY: number) => void;
  /** 右键点设备控件：一律弹出快捷面板。 */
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
  /**
   * 宿主推来的真机开关态只是增量消息，场景重建（首进 / 切户型 / 换主题重载）后就没了。
   * 缓存一份，每次 load 完重新落一遍——否则进 3D 时画面会停在户型文件里存的旧灯态。
   */
  private deviceStateCache: Record<string, boolean> = {};
  /** 真机当前亮着灯的房间名：没绑点位 / 只绑了一部分灯的房间也靠它点亮。 */
  private roomLightNames: string[] = [];
  private warmGroup: THREE.Group | null = null;
  private rooms: RoomVisual[] = [];
  private roomPickables: THREE.Object3D[] = [];
  /** 家具按所属房间分组：开灯时只把这一间的家具染暖。 */
  private furnitureByRoom = new Map<string, THREE.Object3D[]>();
  /** 绑了设备点位的灯具：各自的灯泡 / 灯罩材质按那台设备的开关态亮灭。 */
  private deviceBulbs: Array<{
    deviceId: string;
    bulb: THREE.MeshStandardMaterial;
    shade?: THREE.MeshStandardMaterial;
    /** 灯带的整条柔光面：跟着开关态显示 / 收起。 */
    glow?: THREE.MeshBasicMaterial;
    /** 灯带整条发光，夜间比普通灯泡更亮一档。 */
    strip?: boolean;
  }> = [];
  /** 房间光贴图：按墙体切分房间，只有开灯那间房的地面会亮。 */
  private lightMap: RoomLightMap | null = null;
  /** 每盏灯的真实点光源（灯带沿整条摆多盏）：负责家具/墙面的明暗过渡，光贴图只做地面反弹。 */
  private roomLights = new Map<string, THREE.PointLight[]>();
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
  /** 家具单独收在一层里：拖层高时整层换掉，不用动楼板和地板。 */
  private furnitureGroup: THREE.Group | null = null;
  private cutHeight = 1.5;
  private maxWallHeight = 2.7;
  private ceilingHeight = 2.7;
  /** 户型里原始的最高层高，层高滑杆按它换算缩放比例。 */
  private storedMaxHeight = 2.7;
  /** 户型自己的墙顶高度（不套 1.2m 下限）：贴顶件按它判断存的是不是「贴顶高度」。 */
  private planTop = 2.7;
  private doorsVisible = true;
  /** 锁定 2.5D：相机固定在俯视角度，只允许平移 / 缩放，不再响应旋转。 */
  private locked25D = false;
  private verticalScale = 1;
  /** 家具最多按真实尺寸建，不跟着剖切墙一起放大。 */
  private furnitureScale = 1;
  private night = false;
  /** 天气场景：演示切换项，后续可接真实天气自动切换。 */
  private weatherMode: WeatherMode = 'clear';
  private weather: WeatherSystem;
  private lastFrameTime = performance.now();
  private focusedRoomId: string | null = null;
  private hoveredRoomId: string | null = null;
  /** 当前聚焦 / 悬停的房间名，与左侧列表用同一套 key。 */
  private focusedLabelKey: string | null = null;
  private hoveredLabelKey: string | null = null;
  /** 房间名是否显示：重建房间名时要按这个状态恢复。 */
  private labelsVisible = true;
  private hoveredDeviceId: string | null = null;

  /** 相机视角落盘键：拖拽 / 缩放 / 平移后记住当前机位，下次打开沿用同一角度。 */
  private static readonly CameraStorageKey = 'mihome.preview.camera';
  private cameraPersistTimer = 0;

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
  private overviewDistance = 1.2;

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
    // 中键拖动也走平移（和右键一样），不再用来拉近拉远；滚轮负责缩放
    this.controls.mouseButtons = { LEFT: THREE.MOUSE.ROTATE, MIDDLE: THREE.MOUSE.PAN, RIGHT: THREE.MOUSE.PAN };
    this.controls.target.set(0, 0.55, 0);
    this.controls.addEventListener('change', () => {
      this.updateWallCutaway();
      this.scheduleCameraPersist();
    });
    window.addEventListener('beforeunload', () => this.persistCamera());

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

    this.weather = new WeatherSystem(this.scene, this.renderer.getPixelRatio());
    this.bindEvents();
    this.resize();
    this.loop();
  }

  load(plan: PlanDocument, keepView = false): PlanLoadResult {
    // 实时预览：场景原地重建，但镜头保持原样（位置 / 注视点不动），改完一处还能接着看同一角度。
    const keptCamPos = keepView ? this.camera.position.clone() : null;
    const keptCamTarget = keepView ? this.controls.target.clone() : null;
    // 场景重建期间设备层会被销毁，宿主推来的帘层开合度先留一份，建好帘子再落位。
    const cachedCurtains = this.curtainStateCache;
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
    this.storedMaxHeight = storedMax;
    // 贴顶件判断用的墙顶高度：不套 1.2m 下限，剖切样张（1.05m 墙）也要认得出自己是贴顶存的。
    this.planTop = Math.max(0, ...plan.Walls.map((w) => w.Height || 0), plan.WallHeight || 0);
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

    const floors = buildFloors(plan, this.materials);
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
    if (Object.keys(cachedCurtains).length > 0) this.curtains.setPositions(cachedCurtains);
    root.add(this.curtains.group);

    this.furnitureByRoom.clear();
    this.deviceBulbs = [];
    const furnitureGroup = new THREE.Group();
    furnitureGroup.name = 'furniture';
    for (const f of plan.Furniture) {
      // 窗帘、到顶柜要跟墙一起拉到墙顶，不能按家具的真实高度缩成半截。
      const scale =
        f.Kind === 'Curtain' || FULL_HEIGHT_KINDS.has(f.Kind) ? this.verticalScale : this.furnitureScale;
      const furn = buildFurniture(f, this.materials, this.maxWallHeight, scale, plan.Furniture, this.planTop);
      this.collectDeviceBulb(f, furn);
      furnitureGroup.add(furn);
      const room = this.roomAt(f.X + f.W / 2, f.Y + f.D / 2);
      if (!room) continue;
      const list = this.furnitureByRoom.get(room.spec.Id);
      if (list) list.push(furn);
      else this.furnitureByRoom.set(room.spec.Id, [furn]);
    }
    this.furnitureGroup = furnitureGroup;
    root.add(furnitureGroup);

    this.warmGroup = buildWarmPools(plan);
    root.add(this.warmGroup);

    const labels = buildRoomLabels(plan, this.rooms, this.night, this.labelHeight());
    this.labelsGroup = labels.group;
    this.labelEntries = labels.entries;
    this.labelsGroup.visible = this.labelsVisible;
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
    const boundIds = new Set<string>();
    for (const f of plan.Furniture) {
      if (f.DeviceId) boundIds.add(f.DeviceId);
    }
    deviceLayer.setBoundLights(boundIds);
    this.deviceLayer = deviceLayer;
    root.add(deviceLayer.group);
    root.add(deviceLayer.lightsGroup);

    this.lightMap?.dispose();
    this.lightMap = new RoomLightMap(plan.Walls, {
      minX: b.minX,
      maxX: b.maxX,
      minZ: b.centerZ - b.depth / 2,
      maxZ: b.centerZ + b.depth / 2,
    }, root, plan.Rooms.map((r) => r.Polygon));

    // 每盏灯配一个常驻点光源（强度 0 也算在场景里）：开灯只改 intensity，
    // 不增删灯、不改阴影配置，就不会触发材质重编译卡顿。
    for (const old of this.roomLights.values()) {
      for (const bulb of old) {
        bulb.parent?.remove(bulb);
        bulb.dispose();
      }
    }
    this.roomLights.clear();
    for (const device of plan.Devices ?? []) {
      if (device.Icon !== 'Light') continue;
      // 光跟着控制器挂靠的家具走：灯带沿整条摆多盏点光源，普通灯具落在灯具中心，没挂的才落在点位本身。
      // 全部常驻（强度 0 也算在场景里）：开灯只改 intensity，不增删灯、不改阴影配置，就不会触发材质重编译卡顿。
      const lights: THREE.PointLight[] = [];
      for (const spot of this.lightSpotsFor(device, plan)) {
        // 灯光偏奶白而不是橘黄：暖一点就够，太黄会把家具、柜面整片烤成黄调。
        const bulb = new THREE.PointLight(0xffeedd, 0, 7.2, 2);
        bulb.position.set(spot.x, spot.y, spot.z);
        bulb.castShadow = false;
        bulb.userData.target = 0;
        bulb.userData.weight = spot.weight;
        lights.push(bulb);
        root.add(bulb);
      }
      this.roomLights.set(device.Id, lights);
    }

    // 宿主推来的真机开关态是增量消息：进页面时往往先于户型加载到达，打在空场景上就丢了。
    // 这里在设备层与点光源都建好之后重新落一遍，灯态、圆点、房间暖光一次就对齐真机。
    if (Object.keys(this.deviceStateCache).length > 0) {
      this.deviceLayer?.setStates(this.deviceStateCache);
      this.curtains?.setStates(this.deviceStateCache);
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

    this.weather.setBounds(b, this.maxWallHeight, plan.Rooms.map((room) => room.Polygon));
    this.applyTheme();
    if (keptCamPos && keptCamTarget) {
      // 实时预览：不重置机位，也不套上次存的相机记忆
      this.animation = null;
      this.zoomAnim = null;
      this.camera.position.copy(keptCamPos);
      this.controls.target.copy(keptCamTarget);
      this.camera.lookAt(keptCamTarget);
      this.controls.update();
      if (this.locked25D) this.applyLockBounds();
    } else {
      this.resetView(false);
      // 机位有记忆就沿用上次的角度；没有再留在默认全景。
      this.restoreCamera();
    }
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

  /** 切换天气场景（晴天 / 下雨 / 下雪），所有效果都在本地实时渲染。 */
  setWeather(weather: WeatherMode | string): void {
    const next = normalizeWeather(weather);
    if (next === this.weatherMode) return;
    this.weatherMode = next;
    this.weather.setMode(next);
    this.applyTheme();
  }

  getWeather(): WeatherMode {
    return this.weatherMode;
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
    // 与窗帘同一套处理：先记住，再往当前场景上落。
    // 页面 ready 早于户型加载时，这批状态会打在空场景上，等 load() 建好设备层重新套一遍。
    if (Object.keys(states).length > 0) {
      this.deviceStateCache = { ...this.deviceStateCache, ...states };
    }
    this.deviceLayer?.setStates(states);
    // 只有没带帘层的老点位才用 bool 兜底；带帘层的等 curtainStates 的百分比。
    this.curtains?.setStates(states);
    // 房间暖光跟着灯的真机状态走：灯灭只留环境光。
    this.refreshWarmPools();
    this.refreshRoomLighting();
  }

  /** 宿主推来的真机亮灯房间名：3D 里没绑点位 / 只绑了部分灯的整间房也点亮。 */
  setRoomLights(names: string[]): void {
    this.roomLightNames = Array.isArray(names) ? names.filter((n) => typeof n === 'string') : [];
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
    this.labelsVisible = visible;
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
    this.ceilingHeight = next;
    if (this.plan && this.root) this.rebuildForCeiling();
    return this.ceilingHeight;
  }

  /**
   * 只重算跟层高有关的部分：墙、帘、家具、房间名和设备挂高。
   * 楼板、地板、光贴图、点光源都跟层高无关，拖动滑杆时原地留着——
   * 尤其楼板那圈轮廓靠 ExtrudeGeometry 三角化，一次就要几十毫秒，
   * 每动一格都重来的话滑杆会拖不动。
   */
  private rebuildForCeiling(): void {
    const plan = this.plan;
    const root = this.root;
    if (!plan || !root) return;

    // 墙面按房间染过暖，重建前先还原回共享材质，避免旧克隆体被重复释放。
    this.resetWallTints();
    if (this.wallsGroup) {
      root.remove(this.wallsGroup);
      disposeGroup(this.wallsGroup, this.materials);
      this.wallsGroup = null;
    }
    if (this.curtains) {
      root.remove(this.curtains.group);
      this.curtains.dispose();
      this.curtains = null;
    }
    if (this.labelsGroup) {
      root.remove(this.labelsGroup);
      disposeGroup(this.labelsGroup, this.materials);
      this.labelsGroup = null;
      this.labelEntries = [];
    }
    if (this.furnitureGroup) {
      root.remove(this.furnitureGroup);
      disposeGroup(this.furnitureGroup, this.materials);
      this.furnitureGroup = null;
    }
    this.furnitureByRoom.clear();
    this.deviceBulbs = [];

    this.verticalScale = this.ceilingHeight / this.storedMaxHeight;
    this.furnitureScale = Math.min(1, this.verticalScale);
    this.maxWallHeight = this.storedMaxHeight * this.verticalScale;
    this.cutHeight = this.maxWallHeight;

    this.wallsGroup = buildWalls(
      plan,
      this.materials,
      this.cutHeight,
      !!plan.DarkMainDoor,
      this.verticalScale,
    );
    root.add(this.wallsGroup);
    this.setDoorsVisible(this.doorsVisible);

    this.curtains = new CurtainSystem(
      plan,
      this.materials,
      this.cutHeight,
      this.verticalScale,
      this.wallsGroup,
    );
    this.curtains.setPositions(this.curtainStateCache);
    root.add(this.curtains.group);

    const furnitureGroup = new THREE.Group();
    furnitureGroup.name = 'furniture';
    for (const f of plan.Furniture) {
      const scale =
        f.Kind === 'Curtain' || FULL_HEIGHT_KINDS.has(f.Kind) ? this.verticalScale : this.furnitureScale;
      const furn = buildFurniture(f, this.materials, this.maxWallHeight, scale, plan.Furniture, this.planTop);
      this.collectDeviceBulb(f, furn);
      furnitureGroup.add(furn);
      const room = this.roomAt(f.X + f.W / 2, f.Y + f.D / 2);
      if (!room) continue;
      const list = this.furnitureByRoom.get(room.spec.Id);
      if (list) list.push(furn);
      else this.furnitureByRoom.set(room.spec.Id, [furn]);
    }
    this.furnitureGroup = furnitureGroup;
    root.add(furnitureGroup);

    const labels = buildRoomLabels(plan, this.rooms, this.night, this.labelHeight());
    this.labelsGroup = labels.group;
    this.labelEntries = labels.entries;
    this.labelsGroup.visible = this.labelsVisible;
    root.add(labels.group);

    this.deviceLayer?.setWallHeight(this.maxWallHeight);
    this.weather.setRoofHeight(this.maxWallHeight);
    // 新家具沿用已经上过主题的共享材质，这里只需按房间灯光重新暖化；
    // 不再整轮 applyTheme（那会把光贴图也重画一遍，拖滑杆时没必要）。
    this.refreshRoomLighting();
    this.updateWallCutaway();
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

  /** 拖拽 / 缩放 / 平移结束后防抖落盘，避免动画过程中的中间机位被记下来。 */
  private scheduleCameraPersist(): void {
    window.clearTimeout(this.cameraPersistTimer);
    this.cameraPersistTimer = window.setTimeout(() => this.persistCamera(), 350);
  }

  private persistCamera(): void {
    const offset = this.camera.position.clone().sub(this.controls.target);
    const len = offset.length();
    if (len < 1e-3) return;
    const az = Math.atan2(offset.x, offset.z);
    const polar = Math.acos(THREE.MathUtils.clamp(offset.y / len, -1, 1));
    const data = {
      az,
      polar,
      dist: len,
      tx: this.controls.target.x,
      ty: this.controls.target.y,
      tz: this.controls.target.z,
    };
    try {
      window.localStorage.setItem(FloorplanViewer.CameraStorageKey, JSON.stringify(data));
    } catch {
      /* 隐私模式 / 存储不可用时静默跳过，不影响画面 */
    }
  }

  /** 上次记住的机位；没有存过或数据坏了就留在默认全景。 */
  private restoreCamera(): boolean {
    let raw: string | null = null;
    try {
      raw = window.localStorage.getItem(FloorplanViewer.CameraStorageKey);
    } catch {
      return false;
    }
    if (!raw) return false;
    try {
      const d = JSON.parse(raw) as {
        az?: number;
        polar?: number;
        dist?: number;
        tx?: number;
        ty?: number;
        tz?: number;
      };
      const numbers = [d.az, d.polar, d.dist];
      if (numbers.some((n) => !Number.isFinite(n))) return false;
      // 注视点的水平位置锚到当前户型中心，避免换方案后镜头对着上一套户型的空地；
      // 只保留记住的俯仰高度。
      const centerX = this.bounds?.centerX ?? d.tx ?? 0;
      const centerZ = this.bounds?.centerZ ?? d.tz ?? 0;
      const target = new THREE.Vector3(centerX, d.ty ?? 0.55, centerZ);
      const polar = THREE.MathUtils.clamp(
        d.polar ?? 0.9,
        this.controls.minPolarAngle,
        this.controls.maxPolarAngle,
      );
      const dist = THREE.MathUtils.clamp(
        d.dist ?? this.controls.minDistance,
        this.controls.minDistance,
        this.controls.maxDistance,
      );
      const horizontal = dist * Math.sin(polar);
      const az = d.az ?? Math.PI / 4;
      const pos = new THREE.Vector3(
        target.x + Math.sin(az) * horizontal,
        target.y + dist * Math.cos(polar),
        target.z + Math.cos(az) * horizontal,
      );
      this.controls.target.copy(target);
      this.camera.position.copy(pos);
      this.camera.lookAt(target);
      this.controls.update();
      return true;
    } catch {
      return false;
    }
  }

  zoomIn(): void {
    this.zoomByFactor(0.84);
  }

  zoomOut(): void {
    this.zoomByFactor(1.18);
  }

  /**
   * 全景距离滑杆：按比例推拉当前机位，朝向和注视点都不动。
   * 来回拖滑杆时每一步都立刻生效，不再等到松手才跳一下。
   */
  scaleDistance(factor: number): void {
    if (!Number.isFinite(factor) || factor <= 0) return;
    const offset = this.camera.position.clone().sub(this.controls.target);
    const len = offset.length();
    if (len < 1e-3) return;
    const next = THREE.MathUtils.clamp(
      len * factor,
      this.controls.minDistance,
      this.controls.maxDistance,
    );
    if (Math.abs(next - len) < 1e-4) return;
    this.animation = null;
    this.zoomAnim = null;
    this.camera.position
      .copy(this.controls.target)
      .addScaledVector(offset.multiplyScalar(1 / len), next);
    this.controls.update();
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
    // 真正退出页面才丢掉宿主推来的状态缓存，重建场景时还要靠它们对齐真机。
    this.deviceStateCache = {};
    this.curtainStateCache = {};
    this.materials.dispose();
    this.weather.dispose();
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
    this.labelsGroup.visible = this.labelsVisible;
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
   * 和页面左下角房间列表同一套分间规则：有独立命名的房间就按房间多边形，
   * 只有房间名标签（整套房一个多边形）就按标签位置 + 最近墙体围出的矩形。
   */
  private collectLightSpaces(): LightSpace[] {
    const plan = this.plan;
    if (!plan) return [];
    const labels = (plan.RoomLabels ?? []).filter((label) => (label.Text || '').trim());
    const namedRooms = this.rooms.filter((room) => (room.spec.Name || '').trim());
    if (labels.length >= 2 && namedRooms.length < 2) {
      return labels.map((label) => {
        const rect = roomRectAround(plan.Walls ?? [], label.X, label.Y);
        return {
          name: label.Text.trim(),
          x: label.X,
          z: label.Y,
          contains: (x: number, z: number) => rectContains(rect, x, z, 0.35),
        };
      });
    }
    return namedRooms.map((room) => {
      const polygon = room.spec.Polygon ?? [];
      return {
        name: room.spec.Name.trim(),
        x: room.center.x,
        z: room.center.z,
        contains: (x: number, z: number) =>
          polygon.length >= 3
            ? pointInPolygon(polygon, x, z)
            : x >= room.bbox.min.x - 0.35 &&
              x <= room.bbox.max.x + 0.35 &&
              z >= room.bbox.min.z - 0.35 &&
              z <= room.bbox.max.z + 0.35,
      };
    });
  }

  /** 控制器挂靠的家具：优先认家具上的 DeviceId，老方案只写了控制器的 HostFurnitureId 也能找到。 */
  private hostFurnitureOf(device: PlanDevice, plan: PlanDocument | null = this.plan): PlanFurniture | null {
    if (!plan) return null;
    const bound = plan.Furniture.find((f) => f.DeviceId && f.DeviceId === device.Id);
    if (bound) return bound;
    if (!device.HostFurnitureId) return null;
    return plan.Furniture.find((f) => f.Id === device.HostFurnitureId) ?? null;
  }

  /** 灯控制器的光源落点：挂到灯带的沿整条均布，挂到其它灯具的落在灯具中心，没挂的才留在点位本身。 */
  private lightSpotsFor(
    device: PlanDevice,
    plan: PlanDocument,
  ): Array<{ x: number; y: number; z: number; weight: number }> {
    const host = this.hostFurnitureOf(device, plan);
    if (host?.Kind === 'LightStrip') {
      const seg = stripSegmentOf(host);
      const len = Math.hypot(seg.x2 - seg.x1, seg.z2 - seg.z1);
      const n = Math.max(1, Math.min(4, Math.ceil(len / 1.1)));
      const y = Math.max(0.5, Math.min(2.32, this.maxWallHeight - 0.15));
      const spots: Array<{ x: number; y: number; z: number; weight: number }> = [];
      for (let i = 0; i < n; i += 1) {
        const t = (i + 0.5) / n;
        spots.push({
          x: seg.x1 + (seg.x2 - seg.x1) * t,
          y,
          z: seg.z1 + (seg.z2 - seg.z1) * t,
          weight: 1 / n,
        });
      }
      return spots;
    }
    if (host) {
      return [{
        x: host.X + host.W / 2,
        y: hostLampY(host.Kind),
        z: host.Y + host.D / 2,
        weight: 1,
      }];
    }
    return [{ x: device.X, y: 2.32, z: device.Y, weight: 1 }];
  }

  /**
   * 开灯联动：房间亮起来交给真实的点光源 + 阴影（墙会把光挡住），
   * 这里只负责把多房间户型的整屋地面点亮、并把家具还原成夜间基色。
   */
  private refreshRoomLighting(): void {
    const litPoints: Array<{ x: number; z: number }> = [];
    const lamps: Array<{ x: number; z: number }> = [];
    const strips: LightStripSegment[] = [];
    for (const device of this.plan?.Devices ?? []) {
      if (device.Icon !== 'Light' || !device.IsOn) continue;
      const host = this.hostFurnitureOf(device);
      if (host?.Kind === 'LightStrip') {
        // 灯带是线性灯：光沿整条灯带铺开，不在控制器圆点那里聚成一团。
        const seg = stripSegmentOf(host);
        strips.push(seg);
        litPoints.push(
          { x: seg.x1, z: seg.z1 },
          { x: (seg.x1 + seg.x2) / 2, z: (seg.z1 + seg.z2) / 2 },
          { x: seg.x2, z: seg.z2 },
        );
        continue;
      }
      const point = host
        ? { x: host.X + host.W / 2, z: host.Y + host.D / 2 }
        : { x: device.X, z: device.Y };
      lamps.push(point);
      litPoints.push(point);
    }
    const areaZones: Array<{
      x: number;
      z: number;
      w: number;
      h: number;
      points?: Array<{ x: number; z: number }>;
    }> = [];
    // 真机房间的灯亮着，但这点位没绑灯 / 绑的灯没开：按房间名让它亮起来。
    // 编辑器里划过区域的房间直接按区域铺亮（能区分开放式客餐厅 / 厨房）；
    // 没划过区域的仍按房间名找空间、在中心补一盏虚拟灯，已经有点位亮着的房间不重复加。
    if (this.roomLightNames.length > 0) {
      const litRooms = new Set(this.roomLightNames.map((n) => n.trim()).filter(Boolean));
      if (litRooms.size > 0) {
        const areasByName = new Map<
          string,
          Array<{ x: number; y: number; w: number; h: number; points?: Array<{ x: number; z: number }> }>
        >();
        for (const area of this.plan?.RoomAreas ?? []) {
          const key = area.Name.trim();
          if (!key) continue;
          const list = areasByName.get(key) ?? [];
          const pts = area.Points ?? [];
          list.push({
            x: area.X,
            y: area.Y,
            w: area.W,
            h: area.H,
            points: pts.length >= 3 ? pts.map((p) => ({ x: p.X, z: p.Y })) : undefined,
          });
          areasByName.set(key, list);
        }
        const handledByArea = new Set<string>();
        for (const name of litRooms) {
          const list = areasByName.get(name);
          if (!list || !list.length) continue;
          handledByArea.add(name);
          for (const a of list) areaZones.push({ x: a.x, z: a.y, w: a.w, h: a.h, points: a.points });
        }
        for (const space of this.collectLightSpaces()) {
          if (!litRooms.has(space.name) || handledByArea.has(space.name)) continue;
          if (litPoints.some((p) => space.contains(p.x, p.z))) continue;
          lamps.push({ x: space.x, z: space.z });
        }
      }
    }
    // 地面暖光由光贴图按每盏灯的圆形范围和墙体阻挡来画，灯带则沿整条铺一条长光池。
    this.lightMap?.update(this.night ? lamps : [], this.night ? areaZones : [], this.night ? strips : []);
    for (const room of this.rooms) {
      room.warmMaterial.userData.target = 0;
    }
    // 真实点光源的明暗交给 three 算：墙面、柜面、床品都会按法线出现层次，
    // 不再是把家具整体提亮成一片死白。distance 用光贴图算出的房间半径，
    // 光到墙根就衰减到 0，不投阴影也不会照亮隔壁房间。
    const reaches = this.lightMap?.reaches ?? [];
    for (const device of this.plan?.Devices ?? []) {
      if (device.Icon !== 'Light') continue;
      const bulbs = this.roomLights.get(device.Id);
      if (!bulbs?.length) continue;
      const strip = this.hostFurnitureOf(device)?.Kind === 'LightStrip';
      for (const bulb of bulbs) {
        const weight = (bulb.userData.weight as number) ?? 1;
        // 20 时整间屋子偏暗，34 亮度够看清；颜色已经收成奶白，多亮一点也不会烤成橘黄。
        bulb.userData.target = this.night && device.IsOn ? 34 * weight : 0;
        if (strip) {
          bulb.distance = STRIP_REACH * 1.05;
        } else {
          const near = reaches.find(
            (r) => Math.hypot(r.x - bulb.position.x, r.z - bulb.position.z) < 0.6,
          );
          bulb.distance = near ? near.reach * 1.05 : 7.2;
        }
      }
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
    this.refreshDeviceBulbs();
  }

  /** 记下这件家具自带的灯泡 / 灯罩材质，供设备开关态驱动；没绑设备的不记，走共享材质常亮。 */
  private collectDeviceBulb(f: PlanFurniture, furn: THREE.Object3D): void {
    const bulb = furn.userData.bulbMat as THREE.MeshStandardMaterial | undefined;
    if (!f.DeviceId || !bulb) return;
    this.deviceBulbs.push({
      deviceId: f.DeviceId,
      bulb,
      shade: furn.userData.shadeMat as THREE.MeshStandardMaterial | undefined,
      glow: furn.userData.glowMat as THREE.MeshBasicMaterial | undefined,
      strip: f.Kind === 'LightStrip',
    });
  }

  /**
   * 绑定设备开着的灯具发光，关着的熄灭；设备点位被删掉就当没绑、保持常亮。
   * 材质按件克隆，所以这里逐件改强度，不会把全屋的灯一起点亮或熄灭。
   */
  private refreshDeviceBulbs(): void {
    const on = this.night ? 2.8 : 1.2;
    const stripOn = this.night ? 4.4 : 1.8;
    const shadeOn = this.night ? 0.9 : 0.15;
    for (const entry of this.deviceBulbs) {
      const device = this.plan?.Devices.find((d) => d.Id === entry.deviceId);
      const lit = device ? device.IsOn : true;
      entry.bulb.emissiveIntensity = lit ? (entry.strip ? stripOn : on) : 0;
      if (entry.shade) entry.shade.emissiveIntensity = lit ? shadeOn : 0;
      if (entry.glow) entry.glow.opacity = lit ? (this.night ? 0.6 : 0.26) : 0;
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
    // 亮灯只是把家具「照亮一点、泛一点暖」：目标色用很淡的暖白，不拿桃色去染。
    // 之前按 #f0cbab 混到 55%，深灰沙发会整件烤成米黄，看着像换了一件家具。
    const warmTint = new THREE.Color(night ? 0xfdf3e9 : 0xe4dcd3);
    const mix = (night ? 0.20 : 0.10) * k;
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
        if (mix > 0.002) mat.color.lerp(warmTint, mix);
        // 夜里的环境光是冷蓝的，暖色底色在蓝光下会被压回灰紫；补一点很淡的暖自发光当"灯光反弹"，
        // 强度按 k 衰减，房间外的家具一点都拿不到。这一层也给得很轻，免得家具自己发黄。
        if (night) {
          mat.emissive.setHex(0x16233c).lerp(new THREE.Color(0x93836f), 0.14 * k);
          mat.emissiveIntensity = 0.14 + 0.20 * k;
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
      const tone = (mat.userData.tone as string | undefined)?.toLowerCase();
      if (tone === 'white' || tone === 'black' || tone === 'brown') {
        // 选过配色的家具夜里也要认得出颜色：保留色相，只压暗，不染成灰蓝
        const l = tone === 'white'
          ? Math.min(0.84, Math.max(0.5, hsl.l * 0.9))
          : tone === 'black'
            ? Math.min(0.26, Math.max(0.06, hsl.l * 0.82))
            : Math.min(0.6, Math.max(0.16, hsl.l * 0.84));
        const s = tone === 'brown' ? Math.min(0.48, Math.max(0.3, hsl.s)) : Math.min(hsl.s, 0.05);
        mat.userData.nightColor = new THREE.Color().setHSL(
          hsl.h,
          s,
          l,
          THREE.SRGBColorSpace,
        );
      } else {
        // 夜景是深蓝灰的玻璃盒，但家具本身是灰色极简：不再整体染成海军蓝，
        // 只留一丝冷调，明度铺到 15%–42%，体块靠深浅关系分开。
        mat.userData.nightColor = new THREE.Color().setHSL(
          THREE.MathUtils.lerp(hsl.h, 0.62, 0.4),
          THREE.MathUtils.clamp(hsl.s * 0.5 + 0.02, 0.02, 0.08),
          THREE.MathUtils.clamp(0.05 + hsl.l * 0.5, 0.15, 0.42),
          THREE.SRGBColorSpace,
        );
      }
    }
    mat.color.copy(mat.userData.nightColor as THREE.Color);
  }

  private applyTheme(): void {
    const night = this.night;
    const atmo = weatherAtmosphere(this.weatherMode);
    this.weather.setNight(night);
    // 主题切换会重设共享玻璃材质，先把按房间染暖的墙面还原回共享材质。
    this.resetWallTints();
    const fog = this.scene.fog as THREE.Fog;
    // 参考图：白天是一整片钴蓝展台，夜里是深海军蓝，模型靠磨砂白墙和暖光浮出来。
    // 下雨 / 下雪时在同一套底色上压暗或泛白，并收紧雾距。
    fog.color.set(night ? atmo.nightFog : atmo.dayFog);
    fog.near = night ? atmo.nightNear : atmo.dayNear;
    fog.far = night ? atmo.nightFar : atmo.dayFar;

    // 环境亮度整体抬过一档后画面偏平：这里把散射光稍微收回来、主光提上去，
    // 整体仍然比原来亮，但墙面之间、墙和地面之间重新拉出明暗差别。
    this.hemi.color.set(night ? 0xb4cbf0 : 0xffffff);
    this.hemi.groundColor.set(night ? 0x2c3c5e : 0xcfd8e6);
    // 夜里天光的投影也压淡，室内以灯光层次为主，不要出现大片硬暗区。
    this.sun.shadow.intensity = night ? 0.68 : 0.9;
    this.hemi.intensity = (night ? 0.92 : 0.9) * atmo.hemiMul;

    this.sun.color.set(night ? 0xc8daf6 : 0xf2f7ff);
    this.sun.intensity = (night ? 0.58 : 0.85) * atmo.sunMul;

    this.fill.intensity = (night ? 0.2 : 0.25) * (0.7 + 0.3 * atmo.hemiMul);
    this.rim.color.set(night ? 0x9dc0ff : 0xffffff);
    this.rim.intensity = (night ? 0.52 : 0.12) * atmo.rimMul;
    this.ambient.color.set(night ? 0x7189b8 : 0xffffff);
    this.ambient.intensity = night ? 0.3 : 0.1;

    // 晴天：白天暖阳光洒下来，夜里换成月亮那束冷光。
    if (this.weatherMode === 'clear') {
      if (night) {
        this.sun.color.set(0xb6d2ff);
        this.sun.intensity = 0.78;
        this.rim.color.set(0xb1ceff);
        this.rim.intensity = 0.68;
      } else {
        this.sun.color.set(0xffedc8);
        this.sun.intensity = 1.05;
        this.hemi.color.set(0xfff8ee);
      }
    }

    this.renderer.toneMappingExposure = (night ? 1.04 : 0.95) * atmo.exposureMul;
    this.scene.environmentIntensity = night ? 0.4 : 0.45;

    this.materials.glass.color.set(night ? 0x9fb4d8 : 0xe6f2fa);
    this.materials.glass.opacity = night ? 0.14 : 0.1;
    // 磨砂玻璃墙：夜里是半透明的蓝灰玻璃，靠渐变 alphaMap 出"上浓下淡"的体积感。
    // 暗色下把玻璃再拨淡一档：墙更透，里面的家具、房间轮廓能透出来，房子才显得通透。
    this.materials.wallGlass.color.set(night ? 0x415a86 : 0xf3f8ff);
    this.materials.wallGlass.opacity = night ? 0.58 : 0.5;
    this.materials.wallGlass.emissive.set(night ? 0x22334f : 0x000000);
    this.materials.wallGlass.emissiveIntensity = night ? 0.4 : 0;
    this.materials.wallGlassInner.color.set(night ? 0x4a618d : 0xf5faff);
    this.materials.wallGlassInner.opacity = night ? 0.48 : 0.34;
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
    this.materials.wallSolid.color.set(night ? 0x35486b : 0xe6ecf4);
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
    this.materials.frameWindow.color.set(night ? 0x9db2d2 : 0xe9f1fa);
    this.materials.frameWindow.opacity = night ? 0.36 : 0.26;
    // 窗帘：参考图里是冷白偏蓝的半透明纱帘，是暗画面里的一点亮，但绝不能糊成白板。
    this.materials.curtain.color.set(night ? 0x93a7c6 : 0xdfe8f2);
    this.materials.curtain.opacity = night ? 0.36 : 0.6;
    this.materials.curtainBlackout.color.set(night ? 0x8395b2 : 0xdde5ee);
    // 纱帘靠贴图自带的透明通道分层次（底纱淡、X 网纹亮），整体透明度别再压太低，否则网纹会糊没
    this.materials.curtainSheer.color.set(night ? 0xc7d4e8 : 0xffffff);
    this.materials.curtainSheer.opacity = night ? 0.8 : 0.92;
    // 楼板：夜里是比背景略深的藏青厚板，参考图 #2B3355。
    this.materials.base.color.set(night ? 0x354869 : 0x6b84ae);
    this.materials.base.emissive.set(night ? 0x1d2c48 : 0x000000);
    this.materials.base.emissiveIntensity = night ? 0.44 : 0;
    this.materials.contact.opacity = night ? 0.38 : 0.18;
    this.materials.lampShade.emissiveIntensity = night ? 0.9 : 0.15;
    this.materials.bulb.emissiveIntensity = night ? 2.8 : 1.2;
    this.materials.screen.emissiveIntensity = night ? 0.5 : 0.3;
    // 按件克隆的灯泡 / 灯罩不跟共享材质走，昼夜切换后按绑定设备的开关态重算一遍。
    this.refreshDeviceBulbs();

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

    // 夜间地面：往夜色那一头靠，别落成一块中性灰。
    // 取背景深海军蓝与墙面深蓝之间的一档深蓝灰，地面的色相跟房间连成一片，只靠明度轻轻分界。
    for (const room of this.rooms) {
      const mat = room.floor.material;
      if (!(mat instanceof THREE.MeshStandardMaterial) && !(mat instanceof THREE.MeshBasicMaterial)) continue;
      if (night) {
        mat.color.set(0x3a4660);
      } else if (mat.userData.dayColor instanceof THREE.Color) {
        mat.color.copy(mat.userData.dayColor);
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
    this.rooms = [];
    this.roomPickables = [];
    this.furnitureByRoom.clear();
    this.baseGroup = null;
    this.furnitureGroup = null;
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
    // 右键用来弹设备菜单 / 平移视角，不弹浏览器默认右键菜单
    this.canvas.addEventListener('contextmenu', (event) => event.preventDefault());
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
    const down = this.down;
    this.down = null;
    if (!down || down.button !== event.button) return;
    const dx = event.clientX - down.x;
    const dy = event.clientY - down.y;
    if (Math.hypot(dx, dy) > 5) return;
    if (event.button === 0) this.handleClick(event.clientX, event.clientY);
    else if (event.button === 2) this.handleContextMenu(event.clientX, event.clientY);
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
      // 左键点控制器：有直接开关的当场开关，没有的直接开关的由页面弹快捷面板。
      this.callbacks.onDeviceClick?.(hit.device, x, y);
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

  private handleContextMenu(x: number, y: number): void {
    const hit = this.pick(x, y);
    if (!hit.device) return;
    // 右键控制器一律弹快捷面板（灯调亮度、空调调温度等），不管它有没有直接开关。
    this.callbacks.onDeviceMenu?.(hit.device, x, y);
    this.updateHover(x, y);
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
    const dt = Math.min(0.05, (now - this.lastFrameTime) / 1000);
    this.lastFrameTime = now;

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
    for (const bulbs of this.roomLights.values()) {
      for (const bulb of bulbs) {
        const target = (bulb.userData.target as number) ?? 0;
        if (Math.abs(bulb.intensity - target) > 0.05) bulb.intensity += (target - bulb.intensity) * 0.16;
        else bulb.intensity = target;
      }
    }
    const viewport = this.renderer.domElement.clientHeight;
    this.deviceLayer?.update(this.camera, viewport);
    this.updateLabelScale();
    this.curtains?.update(performance.now());
    this.weather.update(dt, now / 1000, this.camera, this.controls.target);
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

  const add = (x: number, z: number, role: WarmPool['role'], size: number,
               opts?: { tight?: boolean; y?: number; sx?: number; sz?: number }) => {
    // 台灯 / 落地灯是近距离照明：照射距离压到 2.8m、衰减更陡，
    // 光只落在灯下那一小块，不再整间房都泛一层暖光。
    const tight = Boolean(opts?.tight);
    const light = new THREE.PointLight(0xffd2a0, 1, tight ? 2.8 : 6.5, tight ? 2.35 : 1.85);
    light.position.set(x, opts?.y ?? (role === 'lamp' ? 1.35 : 1.8), z);
    light.castShadow = false;
    light.userData.role = role;
    group.add(light);

    const glow = new THREE.Mesh(
      new THREE.PlaneGeometry(opts?.sx ?? size, opts?.sz ?? size),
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
    .slice(0, 1);  const lampKinds = new Set(['PendantLamp', 'FloorLamp', 'TableLamp', 'CeilingLamp']);
  const lamps = plan.Furniture.filter((f) => lampKinds.has(f.Kind))
    .map((f) => {
      const x = f.X + f.W / 2;
      const z = f.Y + f.D / 2;
      // 优先卧室里的那盏：参考图的暖光就是从床边铺开的。
      const toBed = beds.length
        ? Math.min(...beds.map((b) => Math.hypot(x - (b.X + b.W / 2), z - (b.Y + b.D / 2))))
        : 0;
      return { x, z, toBed, kind: f.Kind };
    })
    .sort((a, b) => a.toBed - b.toBed)
    .slice(0, 2);
  for (const lamp of lamps) {
    // 吊灯 / 吸顶灯是整间的主光，落地灯 / 台灯只照自己脚下一圈
    const main = lamp.kind === 'PendantLamp' || lamp.kind === 'CeilingLamp';
    const tight = !main;
    add(lamp.x, lamp.z, 'lamp', tight ? 1.9 : 3.4, {
      tight,
      y: lamp.kind === 'TableLamp' ? 0.9 : main ? 2.3 : 1.4,
    });
  }

  // 灯带是线性的：光沿整条铺出去，光斑压成细长一条，不是灯下一点。
  for (const strip of plan.Furniture.filter((f) => f.Kind === 'LightStrip').slice(0, 4)) {
    const sw = Math.max(1.2, strip.W);
    const sd = Math.max(1.2, strip.D);
    add(strip.X + strip.W / 2, strip.Y + strip.D / 2, 'lamp', Math.max(sw, sd), {
      tight: true,
      y: 2.3,
      sx: sw * 0.95,
      sz: Math.max(0.9, sd * 2.4),
    });
  }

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


