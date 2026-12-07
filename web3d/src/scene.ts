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

export interface PlanLoadResult {
  rooms: RoomVisual[];
  deviceCount: number;
  maxWallHeight: number;
  cutHeight: number;
}

export interface ViewerCallbacks {
  onDeviceHover?: (device: PlanDevice | null, clientX: number, clientY: number) => void;
  onDeviceChange?: (device: PlanDevice) => void;
  onRoomFocus?: (roomId: string | null) => void;
}

interface CameraAnim {
  fromPos: THREE.Vector3;
  fromTarget: THREE.Vector3;
  toPos: THREE.Vector3;
  toTarget: THREE.Vector3;
  start: number;
  duration: number;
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
  private warmGroup: THREE.Group | null = null;
  private rooms: RoomVisual[] = [];
  private roomPickables: THREE.Object3D[] = [];

  private plan: PlanDocument | null = null;
  private bounds: Bounds | null = null;
  private cutHeight = 1.5;
  private maxWallHeight = 2.7;
  private verticalScale = 1;
  private night = false;
  private focusedRoomId: string | null = null;
  private hoveredRoomId: string | null = null;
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
  private raf = 0;
  private down: { x: number; y: number; button: number } | null = null;
  private pointer = { x: 0, y: 0 };
  private disposed = false;

  /**
   * 2.5D 机位：固定俯仰角，只允许绕 Y 轴转到 45° / 135° / 225° / 315° 四个正面，
   * 用于软件内嵌时和原生 2.5D 总览保持同一种“移轴模型”观感。
   */
  private cameraMode: '3d' | '2.5d' = '3d';
  private static readonly CAMERA_25D_POLAR = 54;

  constructor(
    private canvas: HTMLCanvasElement,
    private callbacks: ViewerCallbacks = {},
  ) {
    this.renderer = new THREE.WebGLRenderer({
      canvas,
      antialias: true,
      alpha: true,
      powerPreference: 'high-performance',
    });
    this.renderer.setPixelRatio(Math.min(window.devicePixelRatio || 1, 2));
    this.renderer.outputColorSpace = THREE.SRGBColorSpace;
    this.renderer.toneMapping = THREE.ACESFilmicToneMapping;
    this.renderer.toneMappingExposure = 1;
    this.renderer.shadowMap.enabled = true;
    this.renderer.shadowMap.type = THREE.VSMShadowMap;

    this.scene.fog = new THREE.Fog(0x9bb4d0, 52, 180);

    const pmrem = new THREE.PMREMGenerator(this.renderer);
    this.envRT = pmrem.fromScene(new RoomEnvironment(), 0.04);
    this.scene.environment = this.envRT.texture;
    this.scene.environmentIntensity = 0.9;
    pmrem.dispose();

    this.camera = new THREE.PerspectiveCamera(30, 1, 0.05, 400);
    this.camera.position.set(10, 11.5, 10);

    this.controls = new OrbitControls(this.camera, this.canvas);
    this.controls.enableDamping = true;
    this.controls.dampingFactor = 0.075;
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
    // 2.5D 机位下松手后自动吸附到最近的正面，不把户型停在斜角
    this.controls.addEventListener('end', () => {
      if (this.cameraMode === '2.5d') this.snapAzimuth();
    });

    this.hemi = new THREE.HemisphereLight(0xeef6ff, 0x9fb0c4, 0.7);
    this.scene.add(this.hemi);

    this.sun = new THREE.DirectionalLight(0xf7fbff, 1.1);
    this.sun.castShadow = true;
    this.sun.shadow.mapSize.set(2048, 2048);
    this.sun.shadow.camera.near = 0.5;
    this.sun.shadow.camera.far = 90;
    this.sun.shadow.bias = -0.0002;
    this.sun.shadow.normalBias = 0.025;
    this.sun.shadow.radius = 6;
    this.sun.shadow.blurSamples = 10;
    this.scene.add(this.sun);
    this.scene.add(this.sun.target);

    this.fill = new THREE.DirectionalLight(0xdce9ff, 0.3);
    this.fill.position.set(-10, 8, -12);
    this.scene.add(this.fill);

    this.rim = new THREE.DirectionalLight(0xffffff, 0.14);
    this.rim.position.set(0, 6, -16);
    this.scene.add(this.rim);

    this.ambient = new THREE.AmbientLight(0xffffff, 0.06);
    this.scene.add(this.ambient);

    this.bindEvents();
    this.resize();
    this.loop();
  }

  load(plan: PlanDocument): PlanLoadResult {
    this.clearRoot();
    this.plan = plan;
    this.bounds = computeBounds(plan);
    const storedMax = Math.max(
      1.2,
      ...plan.Walls.map((w) => w.Height || 2.7),
      plan.WallHeight || 0,
    );
    // 官方 3D Home 接近真实层高，把矮墙统一拉到 2.7m。
    this.verticalScale = 2.7 / storedMax;
    this.maxWallHeight = storedMax * this.verticalScale;
    this.cutHeight = this.maxWallHeight;
    this.focusedRoomId = null;
    this.hoveredRoomId = null;
    this.hoveredDeviceId = null;

    const root = new THREE.Group();
    root.name = 'plan';
    this.root = root;
    this.scene.add(root);

    const b = this.bounds;
    const base = buildBase(plan, b, this.materials);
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

    for (const f of plan.Furniture) {
      root.add(buildFurniture(f, this.materials, this.maxWallHeight));
    }

    this.warmGroup = buildWarmPools(plan);
    root.add(this.warmGroup);

    const labels = buildRoomLabels(plan, this.rooms, this.night);
    this.labelsGroup = labels.group;
    this.labelEntries = labels.entries;
    root.add(labels.group);

    this.deviceLayer = new DeviceLayer(plan.Devices, this.maxWallHeight, {
      onHover: () => undefined,
      onChange: (device) => this.callbacks.onDeviceChange?.(device),
    });
    root.add(this.deviceLayer.group);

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

  /**
   * 切换相机模式：
   * - 3d：自由绕看，保留原来的俯仰范围；
   * - 2.5d：俯仰锁在 54°，只允许绕 Y 轴按 45° 步进，右键平移关掉。
   * 软件内嵌页默认进 2.5d，切回 3d 时恢复自由视角。
   */
  setCameraMode(mode: '3d' | '2.5d'): void {
    this.cameraMode = mode;
    if (mode === '2.5d') {
      this.controls.enablePan = false;
      this.controls.minPolarAngle = THREE.MathUtils.degToRad(FloorplanViewer.CAMERA_25D_POLAR);
      this.controls.maxPolarAngle = this.controls.minPolarAngle;

      const offset = this.camera.position.clone().sub(this.controls.target);
      const radius = Math.hypot(offset.x, offset.z);
      if (radius < 0.001) return;
      const angle = this.snapAngle(Math.atan2(offset.x, offset.z));
      const y = radius / Math.tan(THREE.MathUtils.degToRad(FloorplanViewer.CAMERA_25D_POLAR));
      const pos = new THREE.Vector3(
        this.controls.target.x + Math.sin(angle) * radius,
        this.controls.target.y + y,
        this.controls.target.z + Math.cos(angle) * radius,
      );
      this.animateCamera(pos, this.controls.target.clone(), 620);
      return;
    }

    this.controls.enablePan = true;
    this.controls.minPolarAngle = 0.18;
    this.controls.maxPolarAngle = 1.46;
  }

  /** 宿主回写真机开关态：只改状态和灯圈，不再回调宿主。 */
  setDeviceStates(states: Record<string, boolean>): void {
    this.deviceLayer?.setStates(states);
  }

  private snapAngle(angle: number): number {
    const step = Math.PI / 2;
    const base = Math.PI / 4;
    return base + Math.round((angle - base) / step) * step;
  }

  private snapAzimuth(): void {
    const offset = this.camera.position.clone().sub(this.controls.target);
    const radius = Math.hypot(offset.x, offset.z);
    if (radius < 0.001) return;
    const angle = Math.atan2(offset.x, offset.z);
    const snapped = this.snapAngle(angle);
    const diff = Math.abs(Math.atan2(Math.sin(angle - snapped), Math.cos(angle - snapped)));
    if (diff < 0.01) return;

    const pos = new THREE.Vector3(
      this.controls.target.x + Math.sin(snapped) * radius,
      this.camera.position.y,
      this.controls.target.z + Math.cos(snapped) * radius,
    );
    this.animateCamera(pos, this.controls.target.clone(), 320);
  }

  setLabelsVisible(visible: boolean): void {
    if (this.labelsGroup) this.labelsGroup.visible = visible;
  }

  setDevicesVisible(visible: boolean): void {
    this.deviceLayer?.setVisible(visible);
  }

  toggleDevice(id: string): void {
    this.deviceLayer?.toggleById(id);
  }

  focusRoom(roomId: string | null): void {
    const room = roomId ? this.rooms.find((r) => r.spec.Id === roomId) ?? null : null;
    this.focusedRoomId = room?.spec.Id ?? null;
    this.paintRooms();
    this.callbacks.onRoomFocus?.(this.focusedRoomId);
    if (!room) {
      this.resetView(true);
      return;
    }

    const width = room.bbox.max.x - room.bbox.min.x;
    const depth = room.bbox.max.z - room.bbox.min.z;
    const dist = this.fitDistance(width, depth, 1.5, 4.2);
    const dir = this.camera.position.clone().sub(this.controls.target);
    if (dir.lengthSq() < 1e-5) dir.set(1, 1, 1);
    dir.normalize();
    if (dir.y < 0.5) dir.y = 0.5;
    dir.normalize();

    const target = room.center.clone();
    target.y = 1.0;
    const pos = target.clone().addScaledVector(dir, dist);
    pos.y = Math.max(pos.y, 3.6);
    this.animateCamera(pos, target, 760);
  }

  focusPoint(x: number, z: number, radius = 4.6): void {
    this.focusedRoomId = null;
    this.paintRooms();
    this.callbacks.onRoomFocus?.(null);

    const dist = this.fitDistance(radius * 2, radius * 2, 1.3, 4.6);
    const dir = this.camera.position.clone().sub(this.controls.target);
    if (dir.lengthSq() < 1e-5) dir.set(1, 1, 1);
    dir.normalize();
    if (dir.y < 0.5) dir.y = 0.62;
    dir.normalize();

    const target = new THREE.Vector3(x, 1.0, z);
    const pos = target.clone().addScaledVector(dir, dist);
    pos.y = Math.max(pos.y, 4.0);
    this.animateCamera(pos, target, 700);
  }

  resetView(animated = true): void {
    if (!this.bounds) return;
    this.focusedRoomId = null;
    this.paintRooms();
    this.callbacks.onRoomFocus?.(null);

    const b = this.bounds;
    const dist = this.fitDistance(b.width, b.depth, 1.46, 6.5);
    const dir = new THREE.Vector3(1, 1.05, 1).normalize();
    const target = new THREE.Vector3(b.centerX, 0.95, b.centerZ);
    const pos = target.clone().addScaledVector(dir, dist);
    if (animated) this.animateCamera(pos, target, 820);
    else {
      this.camera.position.copy(pos);
      this.controls.target.copy(target);
      this.camera.lookAt(target);
      this.controls.update();
    }
  }

  zoomIn(): void {
    const dir = this.camera.position.clone().sub(this.controls.target);
    const len = Math.max(this.controls.minDistance, dir.length() * 0.84);
    this.camera.position.copy(this.controls.target).addScaledVector(dir.normalize(), len);
    this.controls.update();
  }

  zoomOut(): void {
    const dir = this.camera.position.clone().sub(this.controls.target);
    const len = Math.min(this.controls.maxDistance, dir.length() * 1.18);
    this.camera.position.copy(this.controls.target).addScaledVector(dir.normalize(), len);
    this.controls.update();
  }

  dispose(): void {
    this.disposed = true;
    cancelAnimationFrame(this.raf);
    window.removeEventListener('resize', this.onResize);
    this.canvas.removeEventListener('pointerdown', this.onPointerDown);
    this.canvas.removeEventListener('pointermove', this.onPointerMove);
    this.canvas.removeEventListener('pointerup', this.onPointerUp);
    this.canvas.removeEventListener('pointerleave', this.onPointerLeave);
    this.canvas.removeEventListener('dblclick', this.onDoubleClick);
    this.controls.dispose();
    this.clearRoot();
    this.deviceLayer?.dispose();
    this.materials.dispose();
    this.envRT.dispose();
    this.renderer.dispose();
  }

  private rebuildWalls(): void {
    if (!this.plan || !this.root) return;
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
  }

  /**
   * 瀹樻柟 3D Home 鐨勫疄澧欐槸鍓栧垏濞冨▋灞嬶細鏈濆悜鐩告満閭ｅ崐鍦堢殑澧欎細鑷姩璁╁紑銆?   * 澶滄櫙鐨勭幓鐠冪洅鐘舵€佸垯淇濈暀鍏ㄩ儴澧欎綋銆?   */
  private updateWallCutaway(): void {
    if (!this.wallsGroup) return;
    // 浅色玻璃盒不做剖切，保留完整轮廓。
    for (const wall of this.wallsGroup.children) wall.visible = true;
  }

  private rebuildLabels(): void {
    if (!this.plan || !this.root) return;
    if (this.labelsGroup) {
      this.root.remove(this.labelsGroup);
      disposeGroup(this.labelsGroup, this.materials);
      this.labelsGroup = null;
      this.labelEntries = [];
    }
    const labels = buildRoomLabels(this.plan, this.rooms, this.night);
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
      room.overlayMaterial.color.setHex(focused ? 0x6d5be3 : 0x7c5cfc);
    }
  }

  private applyTheme(): void {
    const night = this.night;
    const fog = this.scene.fog as THREE.Fog;
    // 夜间背景是深海军蓝，不是纯黑。
    fog.color.set(night ? 0x0b1428 : 0x9bb4d0);
    fog.near = night ? 28 : 55;
    fog.far = night ? 115 : 190;

    this.hemi.color.set(night ? 0x3f4b76 : 0xeef6ff);
    this.hemi.groundColor.set(night ? 0x0c1120 : 0x9fb0c4);
    this.hemi.intensity = night ? 0.85 : 0.65;

    this.sun.color.set(night ? 0xa9bbff : 0xf7fbff);
    this.sun.intensity = night ? 0.32 : 1.1;

    this.fill.intensity = night ? 0.18 : 0.24;
    this.rim.intensity = night ? 0.55 : 0.14;
    this.ambient.intensity = night ? 0.16 : 0.06;

    this.renderer.toneMappingExposure = night ? 0.9 : 0.82;
    this.scene.environmentIntensity = night ? 0.3 : 0.25;

    this.materials.glass.color.set(night ? 0xaab8d8 : 0xeaf3f8);
    this.materials.glass.opacity = night ? 0.14 : 0.12;
    this.materials.wallGlass.color.set(night ? 0x5665a8 : 0x7b9bb8);
    this.materials.wallGlass.opacity = night ? 0.42 : 0.42;
    this.materials.wallGlass.emissive.set(night ? 0x2a3768 : 0x8fb0ca);
    this.materials.wallGlass.emissiveIntensity = night ? 0.32 : 0.02;
    this.materials.wallGlassInner.color.set(night ? 0x6b77b4 : 0xa1b9cc);
    this.materials.wallGlassInner.opacity = night ? 0.3 : 0.24;
    this.materials.wallGlassInner.emissive.set(night ? 0x1d2950 : 0x000000);
    this.materials.wallGlassInner.emissiveIntensity = night ? 0.18 : 0;
    this.materials.windowGlass.color.set(night ? 0x7f8ccc : 0x9bbad2);
    this.materials.windowGlass.opacity = night ? 0.4 : 0.3;
    this.materials.windowGlass.emissive.set(night ? 0x1f2a55 : 0x000000);
    this.materials.windowGlass.emissiveIntensity = night ? 0.3 : 0;
    this.materials.rail.color.set(night ? 0xb6c6e2 : 0xeaf2fa);
    this.materials.rail.opacity = night ? 0.15 : 0.2;
    this.materials.railTop.color.set(night ? 0xe2ebff : 0xf7fbff);
    this.materials.railTop.opacity = night ? 0.6 : 0.72;
    this.materials.wallSolid.color.set(night ? 0x8187b6 : 0xdde6ef);
    this.materials.wallSolid.opacity = night ? 0.2 : 0.22;
    this.materials.wallTop.color.set(night ? 0xa6aed0 : 0xf7fbff);
    this.materials.frameBlue.color.set(night ? 0x8496bb : 0xc2d5e4);
    this.materials.frameBlue.emissiveIntensity = night ? 0.04 : 0;
    this.materials.frameBlue.opacity = night ? 0.72 : 0.82;
    this.materials.curtain.color.set(night ? 0x9aa6c8 : 0xeef4fa);
    this.materials.curtain.opacity = night ? 0.42 : 0.58;
    this.materials.base.color.set(night ? 0x2a3c59 : 0x607890);
    this.materials.base.emissive.set(night ? 0x14233d : 0x000000);
    this.materials.base.emissiveIntensity = night ? 0.5 : 0;
    this.materials.contact.opacity = night ? 0.18 : 0.24;
    this.materials.lampShade.emissiveIntensity = night ? 0.62 : 0.12;
    this.materials.bulb.emissiveIntensity = night ? 3.4 : 1.4;
    this.materials.screen.emissiveIntensity = night ? 0.8 : 0.45;

    // 夜间压暗未开灯房间的地面和家具，白天恢复冷灰。
    for (const room of this.rooms) {
      const mat = room.floor.material;
      if (mat instanceof THREE.MeshStandardMaterial) {
        mat.color.set(night ? 0x7b86a3 : 0xffffff);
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
      if (!mat.userData.dayColor) mat.userData.dayColor = mat.color.clone();
      mat.color.copy(mat.userData.dayColor as THREE.Color);
      mat.color.multiplyScalar(night ? 0.88 : 0.9);
    }

    // 家具不再整体幽灵化：只压暗建筑玻璃，床和厨房保留暖光。
    const warm = this.warmGroup;
    if (warm) {
      const lights = (warm.userData.lights as THREE.PointLight[] | undefined) ?? [];
      const glows = (warm.userData.glows as THREE.Mesh[] | undefined) ?? [];
      for (const light of lights) {
        const bed = light.userData.role === 'bed';
        light.color.set(night ? 0xffb96e : 0xffd7a3);
        light.intensity = night ? (bed ? 90 : 14) : (bed ? 10 : 5.5);
      }
      for (const glow of glows) {
        const bed = glow.userData.role === 'bed';
        const mat = glow.material as THREE.MeshBasicMaterial;
        mat.opacity = night ? (bed ? 0.65 : 0.3) : (bed ? 0.5 : 0.35);
      }
    }
  }

  private fitDistance(width: number, depth: number, padding = 1.4, min = 4): number {
    const vFov = THREE.MathUtils.degToRad(this.camera.fov);
    const hFov = 2 * Math.atan(Math.tan(vFov / 2) * Math.max(0.3, this.camera.aspect));
    const dv = Math.max(depth, 1.2) / 2 / Math.tan(vFov / 2);
    const dh = Math.max(width, 1.2) / 2 / Math.tan(hFov / 2);
    return Math.max(min, Math.max(dv, dh) * padding + 1.2);
  }

  private animateCamera(toPos: THREE.Vector3, toTarget: THREE.Vector3, duration: number): void {
    this.animation = {
      fromPos: this.camera.position.clone(),
      fromTarget: this.controls.target.clone(),
      toPos,
      toTarget,
      start: performance.now(),
      duration,
    };
  }

  private clearRoot(): void {
    if (this.root) {
      this.scene.remove(this.root);
      disposeGroup(this.root, this.materials);
      this.root = null;
    }
    this.deviceLayer?.dispose();
    this.deviceLayer = null;
    this.rooms = [];
    this.roomPickables = [];
    this.wallsGroup = null;
    this.warmGroup = null;
    this.labelsGroup = null;
    this.labelEntries = [];
    this.focusedRoomId = null;
    this.hoveredRoomId = null;
    this.hoveredDeviceId = null;
  }

  private bindEvents(): void {
    window.addEventListener('resize', this.onResize);
    this.canvas.addEventListener('pointerdown', this.onPointerDown);
    this.canvas.addEventListener('pointermove', this.onPointerMove);
    this.canvas.addEventListener('pointerup', this.onPointerUp);
    this.canvas.addEventListener('pointerleave', this.onPointerLeave);
    this.canvas.addEventListener('dblclick', this.onDoubleClick);
  }

  private onResize = (): void => this.resize();

  private resize(): void {
    const width = window.innerWidth;
    const height = window.innerHeight;
    this.camera.aspect = width / Math.max(1, height);
    this.camera.updateProjectionMatrix();
    this.renderer.setSize(width, height, false);
  }

  private onPointerDown = (event: PointerEvent): void => {
    this.animation = null;
    this.controls.enabled = true;
    this.down = { x: event.clientX, y: event.clientY, button: event.button };
    if (event.button === 0) this.canvas.classList.add('dragging');
  };

  private onPointerMove = (event: PointerEvent): void => {
    this.pointer.x = event.clientX;
    this.pointer.y = event.clientY;
    if (event.buttons !== 0) {
      this.callbacks.onDeviceHover?.(null, event.clientX, event.clientY);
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
    this.deviceLayer?.setHover(null);
    this.paintRooms();
    this.callbacks.onDeviceHover?.(null, 0, 0);
  };

  private onDoubleClick = (): void => {
    this.focusRoom(null);
  };

  private handleClick(x: number, y: number): void {
    const hit = this.pick(x, y);
    if (hit.device) {
      this.deviceLayer?.toggle(hit.device);
      this.updateHover(x, y);
      return;
    }
    if (hit.room) {
      const next = this.focusedRoomId === hit.room.spec.Id ? null : hit.room.spec.Id;
      this.focusRoom(next);
      this.updateHover(x, y);
      return;
    }
    this.focusRoom(null);
  }

  private updateHover(x: number, y: number): void {
    const hit = this.pick(x, y);
    const device = hit.device;
    const roomId = device?.RoomId || (this.rooms.length > 1 ? hit.room?.spec.Id : null) || null;

    if ((device?.Id ?? null) !== this.hoveredDeviceId) {
      this.hoveredDeviceId = device?.Id ?? null;
      this.deviceLayer?.setHover(this.hoveredDeviceId);
    }
    if (roomId !== this.hoveredRoomId) {
      this.hoveredRoomId = roomId;
      this.paintRooms();
    }

    this.canvas.classList.toggle(
      'pointing',
      !!device || (!!hit.room && this.rooms.length > 1),
    );
    this.callbacks.onDeviceHover?.(device, x, y);
  }

  private pick(x: number, y: number): { device: PlanDevice | null; room: RoomVisual | null } {
    const rect = this.canvas.getBoundingClientRect();
    this.ndc.x = ((x - rect.left) / rect.width) * 2 - 1;
    this.ndc.y = -((y - rect.top) / rect.height) * 2 + 1;
    this.raycaster.setFromCamera(this.ndc, this.camera);

    const device = this.deviceLayer?.raycast(this.raycaster) ?? null;
    if (device) return { device, room: null };

    const hits = this.raycaster.intersectObjects(this.roomPickables, false);
    for (const hit of hits) {
      const id = hit.object.userData.roomId as string | undefined;
      if (!id) continue;
      const room = this.rooms.find((r) => r.spec.Id === id) ?? null;
      if (room) return { device: null, room };
    }
    return { device: null, room: null };
  }

  private loop = (): void => {
    if (this.disposed) return;
    this.raf = requestAnimationFrame(this.loop);

    if (this.animation) {
      const a = this.animation;
      const t = Math.min(1, (performance.now() - a.start) / a.duration);
      const e = 1 - Math.pow(1 - t, 3);
      this.camera.position.lerpVectors(a.fromPos, a.toPos, e);
      this.controls.target.lerpVectors(a.fromTarget, a.toTarget, e);
      this.camera.lookAt(this.controls.target);
      if (t >= 1) this.animation = null;
    }

    this.controls.update();
    this.renderer.render(this.scene, this.camera);
  };
}

function buildWarmPools(plan: PlanDocument): THREE.Group {
  const group = new THREE.Group();
  group.name = 'warm-rooms';
  const lights: THREE.PointLight[] = [];
  const glows: THREE.Mesh[] = [];
  const texture = warmGlowTexture();

  const add = (x: number, z: number, role: 'bed' | 'kitchen', size: number) => {
    const light = new THREE.PointLight(0xffd2a0, 1, 5.5, 1.8);
    light.position.set(x, 1.75, z);
    light.castShadow = false;
    light.userData.role = role;
    group.add(light);
    lights.push(light);

    const glow = new THREE.Mesh(
      new THREE.PlaneGeometry(size, size),
      new THREE.MeshBasicMaterial({
        map: texture,
        transparent: true,
        opacity: 0.3,
        depthWrite: false,
        side: THREE.DoubleSide,
        blending: THREE.NormalBlending,
      }),
    );
    glow.rotation.x = -Math.PI / 2;
    glow.position.set(x, 0.045, z);
    glow.userData.role = role;
    group.add(glow);
    glows.push(glow);
  };

  for (const bed of plan.Furniture.filter((f) => f.Kind === 'Bed')) {
    add(bed.X + bed.W / 2, bed.Y + bed.D / 2, 'bed', 5.2);
  }
  const counters = plan.Furniture.filter((f) => f.Kind === 'KitchenCounter');
  if (counters.length) {
    const x = counters.reduce((sum, f) => sum + f.X + f.W / 2, 0) / counters.length;
    const z = counters.reduce((sum, f) => sum + f.Y + f.D / 2, 0) / counters.length;
    add(x, z, 'kitchen', 4.2);
  }

  group.userData.lights = lights;
  group.userData.glows = glows;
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
      if (anyMat.map) anyMat.map.dispose();
      m.dispose();
    }
  });
}

