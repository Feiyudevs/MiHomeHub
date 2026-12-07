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
    this.renderer.toneMappingExposure = 0.84;
    this.renderer.shadowMap.enabled = true;
    this.renderer.shadowMap.type = THREE.VSMShadowMap;

    this.scene.fog = new THREE.Fog(0x060a12, 40, 150);

    const pmrem = new THREE.PMREMGenerator(this.renderer);
    this.envRT = pmrem.fromScene(new RoomEnvironment(), 0.04);
    this.scene.environment = this.envRT.texture;
    this.scene.environmentIntensity = 0.9;
    pmrem.dispose();

    this.camera = new THREE.PerspectiveCamera(34, 1, 0.05, 400);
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

    this.hemi = new THREE.HemisphereLight(0xdfe8ff, 0xc9b9a5, 0.45);
    this.scene.add(this.hemi);

    this.sun = new THREE.DirectionalLight(0xfff0da, 1.55);
    this.sun.castShadow = true;
    this.sun.shadow.mapSize.set(2048, 2048);
    this.sun.shadow.camera.near = 0.5;
    this.sun.shadow.camera.far = 90;
    this.sun.shadow.bias = -0.0002;
    this.sun.shadow.normalBias = 0.025;
    this.sun.shadow.radius = 5;
    this.sun.shadow.blurSamples = 8;
    this.scene.add(this.sun);
    this.scene.add(this.sun.target);

    this.fill = new THREE.DirectionalLight(0xbfd5ff, 0.3);
    this.fill.position.set(-10, 8, -12);
    this.scene.add(this.fill);

    this.rim = new THREE.DirectionalLight(0x8a74ff, 0.1);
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
    // 官方 3D Home 是接近真实层高的娃娃屋，不是 2.5D 的 1.5m 展示层高；
    // 这里把户型里的矮墙统一拉到 2.7m，门窗洞口按同比例放大。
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
    const base = buildBase(b);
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
    const dist = this.fitDistance(b.width, b.depth, 1.22, 6.5);
    const dir = new THREE.Vector3(1, 1.3, 1).normalize();
    const target = new THREE.Vector3(b.centerX, 1.05, b.centerZ);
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
   * 官方 3D Home 的实墙是剖切娃娃屋：朝向相机那半圈的墙会自动让开。
   * 夜景的玻璃盒状态则保留全部墙体。
   */
  private updateWallCutaway(): void {
    if (!this.wallsGroup || !this.bounds) return;
    const b = this.bounds;
    if (this.night) {
      for (const wall of this.wallsGroup.children) wall.visible = true;
      return;
    }

    const dx = this.camera.position.x - b.centerX;
    const dz = this.camera.position.z - b.centerZ;
    const horizontal = Math.hypot(dx, dz);
    const diagonal = horizontal > 0.4;
    const sx = diagonal ? Math.sign(dx) : 0;
    const sz = diagonal ? Math.sign(dz) : 0;
    const halfX = Math.max(1, b.width / 2);
    const halfZ = Math.max(1, b.depth / 2);

    for (const wall of this.wallsGroup.children) {
      const axis = wall.userData.axis as string | undefined;
      if (axis !== 'x' && axis !== 'z') continue;
      const at = Number(wall.userData.at);
      if (!Number.isFinite(at)) continue;
      const d =
        axis === 'x'
          ? (at - b.centerX) * sx
          : (at - b.centerZ) * sz;
      const limit = (axis === 'x' ? halfX : halfZ) * 0.08;
      wall.visible = !(diagonal && d > Math.max(0.3, limit));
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
    // 官方 3D Home 的背景是深蓝黑，不是天空蓝；雾只负责把远处收进暗部。
    fog.color.set(night ? 0x04060b : 0x060a12);
    fog.near = night ? 26 : 38;
    fog.far = night ? 110 : 145;

    this.hemi.color.set(night ? 0x5b6396 : 0xdfe8ff);
    this.hemi.groundColor.set(night ? 0x111530 : 0xc9b9a5);
    this.hemi.intensity = night ? 0.38 : 0.45;

    this.sun.color.set(night ? 0x9fb4ff : 0xfff0da);
    this.sun.intensity = night ? 0.32 : 1.55;

    this.fill.intensity = night ? 0.14 : 0.3;
    this.rim.intensity = night ? 0.9 : 0.1;
    this.ambient.intensity = night ? 0.1 : 0.06;

    this.renderer.toneMappingExposure = night ? 0.92 : 0.84;
    this.scene.environmentIntensity = night ? 0.22 : 0.22;

    this.materials.glass.color.set(night ? 0xc8dceb : 0xe6f2f6);
    this.materials.glass.opacity = night ? 0.15 : 0.13;
    this.materials.wallGlass.color.set(night ? 0x5a66a8 : 0x313e60);
    this.materials.wallGlass.opacity = night ? 0.54 : 0.68;
    this.materials.windowGlass.color.set(night ? 0x8290d2 : 0x3c4f84);
    this.materials.windowGlass.opacity = night ? 0.62 : 0.7;
    this.materials.rail.color.set(night ? 0xc3cfff : 0xcfd9ff);
    this.materials.rail.opacity = night ? 0.86 : 0.82;
    this.materials.wallSolid.color.set(night ? 0x6a6fa8 : 0xd9c8b0);
    this.materials.wallSolid.opacity = night ? 0.34 : 0.97;
    this.materials.wallTop.color.set(night ? 0x565b8e : 0xcbb89e);
    this.materials.frameBlue.color.set(night ? 0x9eadea : 0x7085c4);
    this.materials.frameBlue.emissiveIntensity = night ? 1.1 : 0.35;
    this.materials.base.color.set(night ? 0x0a0f1c : 0x0e1422);
    this.materials.contact.opacity = night ? 0.16 : 0.3;
    this.materials.lampShade.emissiveIntensity = night ? 0.62 : 0.12;
    this.materials.bulb.emissiveIntensity = night ? 3.4 : 1.5;
    this.materials.screen.emissiveIntensity = night ? 0.8 : 0.55;

    // 关灯态是官方那种「整屋蓝紫玻璃」：家具也一起幽灵化，而不是只剩墙透明。
    const ghosted = new Set<THREE.Material>();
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
        if (mat instanceof THREE.MeshStandardMaterial) ghosted.add(mat);
      }
    });
    for (const mat of ghosted) {
      if (mat.userData.baseOpacity === undefined) {
        mat.userData.baseOpacity = mat.opacity;
        mat.userData.baseTransparent = mat.transparent;
        mat.userData.baseDepthWrite = mat.depthWrite;
      }
      mat.transparent = night || Boolean(mat.userData.baseTransparent);
      mat.opacity = night ? Math.min(0.7, Number(mat.userData.baseOpacity) * 0.82) : Number(mat.userData.baseOpacity);
      mat.depthWrite = night ? false : Boolean(mat.userData.baseDepthWrite);
      mat.needsUpdate = true;
    }

    for (const room of this.rooms) {
      const mat = room.floor.material;
      if (mat instanceof THREE.MeshStandardMaterial) {
        mat.color.set(night ? 0x7b80b8 : 0xffffff);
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
