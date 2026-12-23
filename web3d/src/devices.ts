import * as THREE from 'three';
import type { PlanDevice } from './types';
import { UI } from './palette';
import { worldSizeForPixels } from './screen';

interface Entry {
  device: PlanDevice;
  sprite: THREE.Sprite;
  halo: THREE.Sprite;
  ring: THREE.Mesh;
  baseY: number;
  texture: THREE.CanvasTexture;
  hovered: boolean;
  /** 网页层毛玻璃按钮：底下一层真实模糊的场景快照，上面一层图标。 */
  dom: HTMLDivElement;
  bgCanvas: HTMLCanvasElement;
  iconCanvas: HTMLCanvasElement;
  /** 光晕相对按钮的世界尺寸比例，夜间会略微放大。 */
  haloRatio: number;
}

export interface DeviceCallbacks {
  onHover: (device: PlanDevice | null) => void;
  onChange: (device: PlanDevice) => void;
}

const ICON_ACCENT = '#5f88d8';
/** 设备按钮在屏幕上的目标高度（CSS 像素），缩放视图时保持不变。 */
const DEVICE_PIXELS = 44;
const DEVICE_HOVER_PIXELS = 50;
/** 设置弹框里能调的按钮大小倍率范围。 */
const DEVICE_SCALE_MIN = 0.65;
const DEVICE_SCALE_MAX = 1.6;
/** 光晕按这套基准折算成屏幕大小，按钮底托缩放后不再跟着一起胀大。 */
const HALO_REFERENCE = 0.44;
/** 图标按 24 格圆角线性规范绘制（参考 Kubai Icons 线性风格），线宽统一，底托与图标之间只留很小的呼吸位。 */
const ICON_GRID = 24;
const ICON_SCALE = 56 / ICON_GRID;
const ICON_STROKE = 1.8;
/** 毛玻璃底图：半分辨率抓屏再整体模糊一次，按钮只负责裁切。 */
const FROST_SCALE = 0.4;
const FROST_BLUR = 7;
const FROST_INTERVAL = 90;
// 采样范围比按钮本身大一圈，边缘的墙线、家具轮廓才会被糊进按钮里。
const FROST_PAD = 1.35;

export class DeviceLayer {
  readonly group = new THREE.Group();
  /** 灯和地面光斑单独挂一层：关掉设备图标时，房间的灯不该跟着灭。 */
  readonly lightsGroup = new THREE.Group();
  private entries = new Map<string, Entry>();
  private night = false;
  /** 已经挂靠到家具灯具上的控制器：亮灭由家具自身呈现，圆点不再冒一圈光晕。 */
  private boundLights = new Set<string>();
  private maxWall = 2.7;
  /** 按钮屏幕尺寸倍率：设置弹框里调，网页层按钮和拾取精灵共用同一份。 */
  private scale = 1;
  private overlay: HTMLDivElement;
  /** 整屏场景快照（缩到一半再糊一次），按钮底图都从这张上裁。 */
  private frostCanvas: HTMLCanvasElement | null = null;
  private frostAt = 0;

  constructor(
    planDevices: PlanDevice[],
    maxWallHeight: number,
    private callbacks: DeviceCallbacks,
    canvas: HTMLCanvasElement,
  ) {
    this.group.name = 'devices';
    this.lightsGroup.name = 'device-lights';
    // 地面暖光要盖在地板（半透明）之上，整组排在地板之后再画。
    this.lightsGroup.renderOrder = 8;
    this.maxWall = maxWallHeight;
    this.group.renderOrder = 10;
    this.overlay = document.createElement('div');
    this.overlay.className = 'device-overlay';
    this.overlay.setAttribute('aria-hidden', 'true');
    (canvas.parentElement ?? document.body).appendChild(this.overlay);
    for (const device of planDevices) this.create(device);
    this.relight();
  }

  get pickables(): THREE.Object3D[] {
    return [...this.entries.values()].map((e) => e.sprite);
  }

  get count(): number {
    return this.entries.size;
  }

  setVisible(visible: boolean): void {
    this.group.visible = visible;
    this.overlay.style.display = visible ? '' : 'none';
  }

  /** 设备按钮大小：0.65×～1.6×，网页层按 CSS 变量换尺寸，拾取精灵在 update 里按像素同步。 */
  setScale(scale: number): void {
    const next = Math.min(DEVICE_SCALE_MAX, Math.max(DEVICE_SCALE_MIN, scale));
    if (Math.abs(next - this.scale) < 0.001) return;
    this.scale = next;
    this.overlay.style.setProperty('--device-btn-size', `${(DEVICE_PIXELS * next).toFixed(1)}px`);
    this.overlay.style.setProperty('--device-btn-hover', `${(DEVICE_HOVER_PIXELS * next).toFixed(1)}px`);
  }

  setNight(night: boolean): void {
    this.night = night;
    for (const entry of this.entries.values()) this.refresh(entry, false);
    this.relight();
  }

  /** 控制器挂到家具灯具上后，光跟着家具走，圆点自带的光晕关掉。 */
  setBoundLights(ids: Iterable<string>): void {
    this.boundLights = new Set(ids);
    for (const entry of this.entries.values()) {
      this.applyHalo(entry, entry.hovered);
    }
  }

  /** 宿主真机状态回写：按 Id 批量对齐，不触发 onChange。 */
  setStates(states: Record<string, boolean>): void {
    for (const entry of this.entries.values()) {
      const next = states[entry.device.Id];
      if (typeof next !== 'boolean' || next === entry.device.IsOn) continue;
      entry.device.IsOn = next;
      this.refresh(entry, true);
    }
    this.relight();
  }

  /** 房间的亮度不在这里算：交给 scene 的房间光贴图（按墙分间、按距离衰减）。 */
  private relight(): void {}

  /**
   * 层高变化：只把按钮挂高按新墙高重算。
   * 网页层按钮和贴图原地保留，拖动层高时图标不会因为重建而闪一下。
   */
  setWallHeight(maxWallHeight: number): void {
    this.maxWall = maxWallHeight;
    for (const entry of this.entries.values()) {
      const y = this.heightFor(entry.device);
      if (Math.abs(y - entry.baseY) < 1e-4) continue;
      entry.baseY = y;
      entry.sprite.position.y = y;
      entry.halo.position.y = y;
    }
  }

  /** 设备挂高：用控制器自己的显示高度（类型默认或手动自定义），夹在地面到墙顶稍上方之间。 */
  private heightFor(device: PlanDevice): number {
    const z = Number.isFinite(device.Z) ? device.Z : 2.4;
    return Math.max(0.02, Math.min(z, this.maxWall + 0.32));
  }

  /** 每帧按屏幕尺寸校正按钮：远近缩放时圆点大小保持不变。 */
  update(camera: THREE.PerspectiveCamera, viewportHeight: number): void {
    const width = viewportHeight * camera.aspect;
    const projected = new THREE.Vector3();
    for (const entry of this.entries.values()) {
      const pixels = (entry.hovered ? DEVICE_HOVER_PIXELS : DEVICE_PIXELS) * this.scale;
      const world = worldSizeForPixels(entry.sprite.position, camera, viewportHeight, pixels);
      entry.sprite.scale.setScalar(world);
      entry.halo.scale.setScalar(world * entry.haloRatio);

      projected.copy(entry.sprite.position).project(camera);
      const x = (projected.x * 0.5 + 0.5) * width;
      const y = (-projected.y * 0.5 + 0.5) * viewportHeight;
      entry.dom.style.transform = `translate3d(${x}px, ${y}px, 0) translate(-50%, -50%)`;
      entry.dom.style.display = projected.z > 1 || projected.z < -1 ? 'none' : '';
    }
  }

  /**
   * 真实毛玻璃底：渲染完抓一张整屏快照，缩到一半糊一次，再按每个按钮的位置裁一块，
   * 叠上当前状态的玻璃底色。WebView2 的 backdrop-filter 吃不到 WebGL 画布，只能自己糊。
   */
  captureFrost(source: HTMLCanvasElement): void {
    if (this.entries.size === 0 || this.overlay.style.display === 'none') return;
    const now = performance.now();
    if (now - this.frostAt < FROST_INTERVAL) return;
    const cssWidth = source.clientWidth;
    const cssHeight = source.clientHeight;
    if (cssWidth < 4 || cssHeight < 4) return;
    this.frostAt = now;

    const frost = this.frostCanvas ?? (this.frostCanvas = document.createElement('canvas'));
    const fw = Math.max(4, Math.round(cssWidth * FROST_SCALE));
    const fh = Math.max(4, Math.round(cssHeight * FROST_SCALE));
    if (frost.width !== fw || frost.height !== fh) {
      frost.width = fw;
      frost.height = fh;
    }
    const fctx = frost.getContext('2d');
    if (!fctx) return;
    fctx.clearRect(0, 0, fw, fh);
    // WebGL 画布只有房子和地面有像素，户型外是透明的；不先铺一层主题底色，
    // 这些位置抓出来就是全透明，按钮只剩一层纯色渐变，看起来就像没糊。
    fctx.fillStyle = this.night ? '#0b1424' : '#40639d';
    fctx.fillRect(0, 0, fw, fh);
    fctx.save();
    fctx.filter = `blur(${FROST_BLUR}px) saturate(1.25)`;
    fctx.drawImage(source, 0, 0, source.width, source.height, 0, 0, fw, fh);
    fctx.restore();

    for (const entry of this.entries.values()) {
      if (entry.dom.style.display === 'none') continue;
      const rect = entry.dom.getBoundingClientRect();
      if (rect.width < 2 || rect.height < 2) continue;
      const ctx = entry.bgCanvas.getContext('2d');
      if (!ctx) continue;
      const bw = entry.bgCanvas.width;
      const bh = entry.bgCanvas.height;
      // 以按钮中心为基准多裁一圈，让按钮边缘的墙角和家具线条也参与模糊。
      const cw = rect.width * FROST_PAD;
      const ch = rect.height * FROST_PAD;
      const cx = rect.left - (cw - rect.width) / 2;
      const cy = rect.top - (ch - rect.height) / 2;
      const sx = Math.max(0, cx * FROST_SCALE);
      const sy = Math.max(0, cy * FROST_SCALE);
      const sw = Math.min(fw - sx, cw * FROST_SCALE);
      const sh = Math.min(fh - sy, ch * FROST_SCALE);
      if (sw < 2 || sh < 2) continue;
      ctx.clearRect(0, 0, bw, bh);
      ctx.drawImage(frost, sx, sy, sw, sh, 0, 0, bw, bh);
      const { device } = entry;
      const lightOn = device.Icon === 'Light' && device.IsOn;
      const grad = ctx.createLinearGradient(0, 0, bw, bh);
      if (this.night) {
        if (lightOn) {
          grad.addColorStop(0, 'rgba(96, 70, 38, 0.64)');
          grad.addColorStop(1, 'rgba(38, 27, 16, 0.5)');
        } else if (device.IsOn) {
          grad.addColorStop(0, 'rgba(48, 76, 116, 0.64)');
          grad.addColorStop(1, 'rgba(16, 28, 48, 0.52)');
        } else {
          grad.addColorStop(0, 'rgba(34, 50, 74, 0.6)');
          grad.addColorStop(1, 'rgba(10, 18, 30, 0.48)');
        }
      } else if (lightOn) {
        grad.addColorStop(0, 'rgba(255, 252, 245, 0.52)');
        grad.addColorStop(1, 'rgba(255, 226, 178, 0.24)');
      } else if (device.IsOn) {
        grad.addColorStop(0, 'rgba(255, 255, 255, 0.5)');
        grad.addColorStop(1, 'rgba(200, 226, 255, 0.24)');
      } else {
        grad.addColorStop(0, 'rgba(255, 255, 255, 0.44)');
        grad.addColorStop(1, 'rgba(214, 232, 255, 0.2)');
      }
      ctx.fillStyle = grad;
      ctx.fillRect(0, 0, bw, bh);
    }
  }

  setHover(id: string | null): void {
    for (const entry of this.entries.values()) {
      const active = entry.device.Id === id;
      entry.hovered = active;
      const ringMat = entry.ring.material as THREE.MeshBasicMaterial;
      ringMat.opacity = active ? 0.5 : 0;
      this.applyHalo(entry, active);
      entry.dom.classList.toggle('hovered', active);
    }
  }

  /** 圆点背后的暖色光晕：家具灯具已接管发光的控制器不再显示。 */
  private applyHalo(entry: Entry, hovered: boolean): void {
    const { device, halo } = entry;
    const on = device.IsOn && !this.boundLights.has(device.Id);
    if (!on) {
      halo.material.opacity = 0;
      return;
    }
    halo.material.opacity = hovered
      ? (0.7) * (this.night ? 1.1 : 0.85)
      : (this.night ? 0.55 : 0.22);
  }

  toggle(device: PlanDevice): void {
    const entry = this.entries.get(device.Id);
    if (!entry) return;
    device.IsOn = !device.IsOn;
    this.refresh(entry, true);
    this.relight();
    this.callbacks.onChange(device);
  }

  toggleById(id: string): PlanDevice | null {
    const entry = this.entries.get(id);
    if (!entry) return null;
    this.toggle(entry.device);
    return entry.device;
  }

  private create(device: PlanDevice): void {
    const baseY = this.heightFor(device);
    const texture = makeIconTexture(device.Icon, device.IsOn, this.night);
    const material = new THREE.SpriteMaterial({
      map: texture,
      transparent: true,
      opacity: 0,
      depthTest: false,
      depthWrite: false,
    });
    const sprite = new THREE.Sprite(material);
    sprite.position.set(device.X, baseY, device.Y);
    sprite.scale.setScalar(0.38);
    sprite.renderOrder = 30;
    sprite.userData.deviceId = device.Id;
    this.group.add(sprite);

    const haloMat = new THREE.SpriteMaterial({
      map: makeHaloTexture(device.Icon === 'Light' ? '#ffc46b' : ICON_ACCENT),
      transparent: true,
      opacity: 0,
      blending: THREE.AdditiveBlending,
      depthTest: false,
      depthWrite: false,
    });
    const halo = new THREE.Sprite(haloMat);
    halo.position.copy(sprite.position);
    halo.scale.setScalar(device.Icon === 'Light' ? 1.15 : 0.9);
    halo.renderOrder = 29;
    this.group.add(halo);

    const ring = new THREE.Mesh(
      new THREE.RingGeometry(0.16, 0.22, 40),
      new THREE.MeshBasicMaterial({
        color: UI.accent,
        transparent: true,
        opacity: 0,
        depthWrite: false,
        side: THREE.DoubleSide,
      }),
    );
    ring.rotation.x = -Math.PI / 2;
    ring.position.set(device.X, 0.015, device.Y);
    ring.renderOrder = 4;
    this.group.add(ring);

    const dom = document.createElement('div');
    dom.className = 'device-btn';
    const bgCanvas = document.createElement('canvas');
    bgCanvas.className = 'device-btn-bg';
    bgCanvas.width = 96;
    bgCanvas.height = 96;
    dom.appendChild(bgCanvas);
    const iconCanvas = document.createElement('canvas');
    iconCanvas.className = 'device-btn-icon';
    iconCanvas.width = 128;
    iconCanvas.height = 128;
    dom.appendChild(iconCanvas);
    this.overlay.appendChild(dom);

    const entry: Entry = {
      device,
      sprite,
      halo,
      ring,
      baseY,
      texture,
      hovered: false,
      dom,
      bgCanvas,
      iconCanvas,
      haloRatio: (device.Icon === 'Light' ? 1.15 : 0.9) / HALO_REFERENCE,
    };
    this.entries.set(device.Id, entry);
    this.refresh(entry, false);
  }

  private refresh(entry: Entry, _fromToggle: boolean): void {
    const { device } = entry;
    const on = device.IsOn;
    this.applyHalo(entry, entry.hovered);
    // 光晕比例跟着按钮的屏幕尺寸走，只保留自身的大小档位；实际缩放由 update 每帧算。
    const haloBase = (device.Icon === 'Light' ? 1.15 : 0.95) * (this.night && on ? 1.08 : 1);
    entry.haloRatio = haloBase / HALO_REFERENCE;

    const old = entry.sprite.material.map;
    const next = makeIconTexture(device.Icon, on, this.night);
    entry.sprite.material.map = next;
    entry.sprite.material.needsUpdate = true;
    entry.texture.dispose();
    entry.texture = next;
    old?.dispose();

    this.paintDom(entry);
  }

  private paintDom(entry: Entry): void {
    const { device, dom, iconCanvas } = entry;
    const on = device.IsOn;
    const light = device.Icon === 'Light';
    dom.classList.toggle('on', on);
    dom.classList.toggle('light', light);
    paintGlyph(iconCanvas, device.Icon, glyphColor(device.Icon, on, this.night));
  }

  dispose(): void {
    for (const target of [this.group, this.lightsGroup]) {
      target.traverse((obj) => {
        const mesh = obj as THREE.Mesh;
        if (mesh.geometry) mesh.geometry.dispose();
        const mat = (obj as THREE.Mesh).material as THREE.Material | THREE.Material[] | undefined;
        if (Array.isArray(mat)) mat.forEach((m) => m.dispose());
        else mat?.dispose();
      });
    }
    this.overlay.remove();
    this.entries.clear();
  }

  raycast(raycaster: THREE.Raycaster): PlanDevice | null {
    const hits = raycaster.intersectObjects(this.pickables, false);
    for (const hit of hits) {
      const id = hit.object.userData.deviceId as string | undefined;
      if (!id) continue;
      const entry = this.entries.get(id);
      if (entry) return entry.device;
    }
    return null;
  }
}

function makeHaloTexture(color: string): THREE.CanvasTexture {
  const size = 256;
  const canvas = document.createElement('canvas');
  canvas.width = size;
  canvas.height = size;
  const ctx = canvas.getContext('2d')!;
  const g = ctx.createRadialGradient(size / 2, size / 2, 2, size / 2, size / 2, size / 2);
  g.addColorStop(0, color);
  g.addColorStop(0.25, color);
  g.addColorStop(1, 'rgba(0,0,0,0)');
  ctx.fillStyle = g;
  ctx.fillRect(0, 0, size, size);
  const tex = new THREE.CanvasTexture(canvas);
  tex.colorSpace = THREE.SRGBColorSpace;
  return tex;
}

function makeIconTexture(icon: string, on: boolean, night: boolean): THREE.CanvasTexture {
  const size = 128;
  const canvas = document.createElement('canvas');
  canvas.width = size;
  canvas.height = size;
  const ctx = canvas.getContext('2d')!;
  const c = size / 2;

  // 按钮始终留在浅色系：干净的奶白圆片、细边和轻投影，不再用深色底或玻璃高光。
  const lightOn = icon === 'Light';
  const fillTop = on ? (lightOn ? '#fff5e4' : '#eef5ff') : '#f3f8fd';
  const fillBottom = on ? (lightOn ? '#ffe7c4' : '#dce9ff') : '#e2edf8';
  const border = on
    ? lightOn
      ? 'rgba(207, 148, 55, 0.42)'
      : 'rgba(76, 118, 188, 0.4)'
    : 'rgba(82, 112, 155, 0.28)';
  const iconColor = glyphColor(icon, on, night);

  ctx.save();
  ctx.shadowColor = night ? 'rgba(0, 0, 0, 0.26)' : 'rgba(20, 40, 70, 0.12)';
  ctx.shadowBlur = 4;
  ctx.shadowOffsetY = 1.5;

  const bg = ctx.createLinearGradient(0, 20, 0, 110);
  bg.addColorStop(0, fillTop);
  bg.addColorStop(1, fillBottom);
  ctx.beginPath();
  ctx.arc(c, c, 49, 0, Math.PI * 2);
  ctx.fillStyle = bg;
  ctx.fill();
  ctx.restore();

  ctx.lineWidth = 2.2;
  ctx.strokeStyle = border;
  ctx.beginPath();
  ctx.arc(c, c, 49, 0, Math.PI * 2);
  ctx.stroke();

  ctx.save();
  ctx.translate(c, c);
  // 24 格坐标按 56/24 放大到纹理里，线宽保持 1.8 格。
  ctx.scale(ICON_SCALE, ICON_SCALE);
  ctx.translate(-ICON_GRID / 2, -ICON_GRID / 2);

  drawGlyphCentered(ctx, icon, iconColor);

  ctx.restore();

  const tex = new THREE.CanvasTexture(canvas);
  tex.colorSpace = THREE.SRGBColorSpace;
  tex.anisotropy = 4;
  return tex;
}

function drawGlyphShape(ctx: CanvasRenderingContext2D, icon: string): void {
  switch (icon) {
    case 'Light':
      drawLight(ctx);
      break;
    case 'Ac':
      drawAc(ctx);
      break;
    case 'Curtain':
      drawCurtain(ctx);
      break;
    case 'Camera':
      drawCamera(ctx);
      break;
    case 'BathHeater':
      drawBathHeater(ctx);
      break;
    case 'Fan':
      drawFan(ctx);
      break;
    case 'Switch':
      drawSwitch(ctx);
      break;
    case 'Speaker':
      drawSpeaker(ctx);
      break;
    case 'Sensor':
      drawSensor(ctx);
      break;
    case 'Vacuum':
      drawVacuum(ctx);
      break;
    case 'Appliance':
      drawAppliance(ctx);
      break;
    case 'Projector':
      drawProjector(ctx);
      break;
    case 'Screen':
      drawScreen(ctx);
      break;
    case 'Computer':
      drawComputer(ctx);
      break;
    case 'Tv':
      drawTv(ctx);
      break;
    case 'AirPurifier':
      drawAirPurifier(ctx);
      break;
    case 'Socket':
      drawSocket(ctx);
      break;
    case 'WaterHeater':
      drawWaterHeater(ctx);
      break;
    case 'Airer':
      drawAirer(ctx);
      break;
    case 'Washer':
      drawWasher(ctx);
      break;
    case 'Lock':
      drawLock(ctx);
      break;
    default:
      drawDot(ctx);
  }
}

/** 图标颜色跟着昼夜走：夜里换成亮色线条，压在深色玻璃上才看得清。 */
export function glyphColor(icon: string, on: boolean, night: boolean): string {
  const light = icon === 'Light';
  if (night) return on ? (light ? '#ffd79a' : '#a9d0ff') : '#e8f2ff';
  return on ? (light ? '#a96812' : '#355f9e') : '#4a607f';
}

/** 设备图标单独画在透明画布上，给网页层的毛玻璃按钮和快捷面板徽标共用。 */
export function paintGlyph(canvas: HTMLCanvasElement, icon: string, color: string): void {
  const ctx = canvas.getContext('2d');
  if (!ctx) return;
  ctx.clearRect(0, 0, canvas.width, canvas.height);
  const c = canvas.width / 2;
  ctx.save();
  ctx.translate(c, c);
  ctx.scale(ICON_SCALE, ICON_SCALE);
  ctx.translate(-ICON_GRID / 2, -ICON_GRID / 2);
  drawGlyphCentered(ctx, icon, color);
  ctx.restore();
}

/** 图标墨迹在 24 格里的外接框；每个图标量一次缓存，纹理和网页按钮共用同一份。 */
const glyphBoxes = new Map<string, { x: number; y: number; w: number; h: number }>();

/**
 * 手写的图标着墨中心并不都落在 12,12：吊灯偏上，空调和窗帘偏下。
 * 先按 4 倍比例试画一遍量出非透明像素的外接框，画的时候整体挪到位，
 * 所有设备按钮的图标才会稳稳落在圆心，而不是各自歪上一两个像素。
 */
function glyphBox(icon: string): { x: number; y: number; w: number; h: number } {
  const cached = glyphBoxes.get(icon);
  if (cached) return cached;

  const scale = 4;
  const pad = 6;
  const size = Math.ceil((ICON_GRID + pad * 2) * scale);
  const probe = document.createElement('canvas');
  probe.width = size;
  probe.height = size;
  const ctx = probe.getContext('2d')!;
  ctx.save();
  ctx.translate(pad * scale, pad * scale);
  ctx.scale(scale, scale);
  ctx.strokeStyle = '#fff';
  ctx.fillStyle = '#fff';
  ctx.lineWidth = ICON_STROKE;
  ctx.lineCap = 'round';
  ctx.lineJoin = 'round';
  drawGlyphShape(ctx, icon);
  ctx.restore();

  const pixels = ctx.getImageData(0, 0, size, size).data;
  let minX = size;
  let minY = size;
  let maxX = -1;
  let maxY = -1;
  for (let y = 0; y < size; y += 1) {
    for (let x = 0; x < size; x += 1) {
      if (pixels[(y * size + x) * 4 + 3] <= 8) continue;
      if (x < minX) minX = x;
      if (y < minY) minY = y;
      if (x > maxX) maxX = x;
      if (y > maxY) maxY = y;
    }
  }

  const box =
    maxX < 0
      ? { x: 0, y: 0, w: ICON_GRID, h: ICON_GRID }
      : {
          x: minX / scale - pad,
          y: minY / scale - pad,
          w: (maxX - minX + 1) / scale,
          h: (maxY - minY + 1) / scale,
        };
  glyphBoxes.set(icon, box);
  return box;
}

/** 在「24 格中心 = 0,0」的画布上画图标，并按实测墨迹把中心扶正。 */
function drawGlyphCentered(ctx: CanvasRenderingContext2D, icon: string, color: string): void {
  const box = glyphBox(icon);
  ctx.save();
  ctx.strokeStyle = color;
  ctx.fillStyle = color;
  ctx.lineWidth = ICON_STROKE;
  ctx.lineCap = 'round';
  ctx.lineJoin = 'round';
  ctx.translate(ICON_GRID / 2 - (box.x + box.w / 2), ICON_GRID / 2 - (box.y + box.h / 2));
  drawGlyphShape(ctx, icon);
  ctx.restore();
}

function drawLight(ctx: CanvasRenderingContext2D): void {
  // 吊灯：细吊线、半圆灯罩、灯罩下露出的小灯泡和三道短光。
  strokePath(ctx, 'M12 3V4.3');
  strokePath(ctx, 'M9.6 13A2.4 2.4 0 0 0 14.4 13');
  strokePath(ctx, 'M3.25 13A8.75 8.75 0 0 1 20.75 13Z');
  strokeLine(ctx, 12, 17.5, 12, 20.5);
  strokeLine(ctx, 7.8, 16.8, 6.3, 19.3);
  strokeLine(ctx, 16.2, 16.8, 17.7, 19.3);
}

function drawAc(ctx: CanvasRenderingContext2D): void {
  // 壁挂空调：横向机身、出风口和向下吹的三道风。
  strokeBox(ctx, 2, 4, 20, 10, 3);
  strokeLine(ctx, 7, 9, 17, 9);
  strokeLine(ctx, 8, 16, 6.8, 21);
  strokeLine(ctx, 12, 16, 12, 22);
  strokeLine(ctx, 16, 16, 17.2, 21);
}

function drawCurtain(ctx: CanvasRenderingContext2D): void {
  // 两片拉开后束腰的窗帘，顶上是一根通长帘杆。
  strokeLine(ctx, 2, 4, 22, 4);
  strokePath(ctx, 'M3 4H10L6.6 15L10.4 22H3Z');
  strokePath(ctx, 'M21 4H14L17.4 15L13.6 22H21Z');
}

function drawCamera(ctx: CanvasRenderingContext2D): void {
  // 摄像头：圆形机头、镜头环、立杆和底座。
  strokeCircle(ctx, 12, 9.5, 8);
  strokeCircle(ctx, 12, 9.5, 3.2);
  strokeLine(ctx, 12, 17.5, 12, 21);
  strokeLine(ctx, 7, 21, 17, 21);
}

function drawBathHeater(ctx: CanvasRenderingContext2D): void {
  // 浴霸：方形吊顶面板、中央取暖灯和三道向下的热流。
  strokeBox(ctx, 3, 3, 18, 11, 3);
  strokeCircle(ctx, 12, 8.2, 2.4);
  strokePath(ctx, 'M7.2 15.5C8.5 17.2 7.4 18.8 8.7 20.7');
  strokePath(ctx, 'M12 15.5C13.3 17.2 12.2 18.8 13.5 20.7');
  strokePath(ctx, 'M16.8 15.5C18.1 17.2 17 18.8 18.3 20.7');
}

function drawFan(ctx: CanvasRenderingContext2D): void {
  // 三叶风扇：从中心轮毂向外展开的三片圆润扇叶。
  for (const angle of [0, 120, 240]) {
    ctx.save();
    ctx.translate(12, 12);
    ctx.rotate((angle * Math.PI) / 180);
    strokePath(ctx, 'M0 -3.2 C2.6 -5.4 2.8 -8.8 0 -10.2 C-2.8 -8.8 -2.6 -5.4 0 -3.2 Z');
    ctx.restore();
  }
  strokeCircle(ctx, 12, 12, 2.6);
}

function drawSwitch(ctx: CanvasRenderingContext2D): void {
  // 开关：胶囊形轨道加右侧滑钮，缩小后仍然一眼能读出“开”。
  strokeBox(ctx, 2, 5, 20, 14, 7);
  strokeCircle(ctx, 15, 12, 3.4);
}

function drawSpeaker(ctx: CanvasRenderingContext2D): void {
  // 智能音箱：竖长机身、顶部高音点和下方低音喇叭环。
  strokeBox(ctx, 4, 2, 16, 20, 4);
  fillCircle(ctx, 12, 6.3, 0.9);
  strokeCircle(ctx, 12, 14.5, 3.5);
}

function drawSensor(ctx: CanvasRenderingContext2D): void {
  // 传感器：雷达外圈、内圈和一条扫描线，中心留一个小点。
  strokeCircle(ctx, 12, 12, 9.5);
  strokeCircle(ctx, 12, 12, 5.5);
  strokeLine(ctx, 12, 12, 18.7, 5.3);
  fillCircle(ctx, 12, 12, 0.8);
}

function drawVacuum(ctx: CanvasRenderingContext2D): void {
  // 扫地机：圆形机身、上方激光雷达和下方一枚按键。
  strokeCircle(ctx, 12, 12, 10);
  strokeCircle(ctx, 12, 8, 3);
  fillCircle(ctx, 12, 15, 0.9);
}

function drawAppliance(ctx: CanvasRenderingContext2D): void {
  // 电器：洗衣机式的圆角机身，控制面板和圆形舱门。
  strokeBox(ctx, 3, 2, 18, 20, 4);
  strokeLine(ctx, 3.75, 7, 20.25, 7);
  strokeCircle(ctx, 12, 14, 4.5);
}

function drawDot(ctx: CanvasRenderingContext2D): void {
  fillCircle(ctx, 12, 12, 2.5);
}

function drawProjector(ctx: CanvasRenderingContext2D): void {
  // 投影仪：机身 + 右侧镜头 + 三道光
  strokeBox(ctx, 2, 8, 12, 8, 2.5);
  strokeCircle(ctx, 15.5, 12, 2.4);
  fillCircle(ctx, 15.5, 12, 1);
  strokeLine(ctx, 18.5, 9, 21, 6.5);
  strokeLine(ctx, 18.5, 12, 21.5, 12);
  strokeLine(ctx, 18.5, 15, 21, 17.5);
}

function drawScreen(ctx: CanvasRenderingContext2D): void {
  // 幕布：上沿卷轴 + 幕面 + 一根支杆
  strokeLine(ctx, 3, 4, 21, 4);
  strokeBox(ctx, 4, 5, 16, 12, 1.5);
  strokeLine(ctx, 12, 17, 12, 21);
}

function drawComputer(ctx: CanvasRenderingContext2D): void {
  // 电脑：屏幕 + 支架
  strokeBox(ctx, 3, 3, 18, 12, 2);
  strokeLine(ctx, 9, 20, 15, 20);
  strokeLine(ctx, 12, 15, 12, 20);
}

function drawTv(ctx: CanvasRenderingContext2D): void {
  // 电视：宽屏 + 底座
  strokeBox(ctx, 2, 5, 20, 12, 2);
  strokeLine(ctx, 7, 20, 17, 20);
  strokeLine(ctx, 12, 17, 12, 20);
}

function drawAirPurifier(ctx: CanvasRenderingContext2D): void {
  // 空气净化器：立式机身 + 三道出风格栅 + 底部指示灯
  strokeBox(ctx, 5, 2, 14, 20, 3);
  strokeLine(ctx, 7.5, 7, 16.5, 7);
  strokeLine(ctx, 7.5, 11, 16.5, 11);
  strokeLine(ctx, 7.5, 15, 16.5, 15);
  fillCircle(ctx, 12, 19, 0.9);
}

function drawSocket(ctx: CanvasRenderingContext2D): void {
  // 插座：面板 + 两个插孔 + 地线孔
  strokeBox(ctx, 4, 4, 16, 16, 3);
  strokeLine(ctx, 9.5, 8.5, 9.5, 11);
  strokeLine(ctx, 14.5, 8.5, 14.5, 11);
  strokeLine(ctx, 12, 14.5, 12, 17);
}

function drawWaterHeater(ctx: CanvasRenderingContext2D): void {
  // 热水器：挂墙横桶 + 中央水滴 + 两根进出水管
  strokeBox(ctx, 2.5, 4, 19, 11, 4);
  strokePath(ctx, 'M12 7.2C10.4 9 9.4 10.3 9.4 11.6A2.6 2.6 0 0 0 14.6 11.6C14.6 10.3 13.6 9 12 7.2Z');
  strokeLine(ctx, 7, 15, 7, 21);
  strokeLine(ctx, 17, 15, 17, 21);
}

function drawAirer(ctx: CanvasRenderingContext2D): void {
  // 晾衣架：顶部吊杆 + 两根吊索 + 横晾衣杆 + 三枚挂钩
  strokeLine(ctx, 2, 3.5, 22, 3.5);
  strokeLine(ctx, 7, 3.5, 7, 8);
  strokeLine(ctx, 17, 3.5, 17, 8);
  strokeBox(ctx, 3, 8, 18, 3.6, 1.4);
  strokeLine(ctx, 7, 11.6, 7, 17);
  strokeLine(ctx, 12, 11.6, 12, 19);
  strokeLine(ctx, 17, 11.6, 17, 17);
}

function drawWasher(ctx: CanvasRenderingContext2D): void {
  // 洗衣机：滚筒机身 + 控制条 + 圆形舱门
  strokeBox(ctx, 3, 2, 18, 20, 3);
  strokeLine(ctx, 3.75, 7, 20.25, 7);
  strokeCircle(ctx, 12, 14, 4.8);
  strokeCircle(ctx, 12, 14, 2.2);
}

function drawLock(ctx: CanvasRenderingContext2D): void {
  // 门锁：方形锁体 + 弧形锁梁 + 锁孔
  strokeBox(ctx, 5, 10.5, 14, 10.5, 2.5);
  strokePath(ctx, 'M8.2 10.5V8A3.8 3.8 0 0 1 15.8 8V10.5');
  fillCircle(ctx, 12, 15.2, 1);
  strokeLine(ctx, 12, 15.8, 12, 17.8);
}

function strokePath(ctx: CanvasRenderingContext2D, d: string): void {
  ctx.stroke(new Path2D(d));
}

function strokeLine(ctx: CanvasRenderingContext2D, x1: number, y1: number, x2: number, y2: number): void {
  ctx.beginPath();
  ctx.moveTo(x1, y1);
  ctx.lineTo(x2, y2);
  ctx.stroke();
}

function strokeCircle(ctx: CanvasRenderingContext2D, x: number, y: number, r: number): void {
  ctx.beginPath();
  ctx.arc(x, y, r, 0, Math.PI * 2);
  ctx.stroke();
}

function fillCircle(ctx: CanvasRenderingContext2D, x: number, y: number, r: number): void {
  ctx.beginPath();
  ctx.arc(x, y, r, 0, Math.PI * 2);
  ctx.fill();
}

function strokeBox(
  ctx: CanvasRenderingContext2D,
  x: number,
  y: number,
  w: number,
  h: number,
  r: number,
): void {
  roundRect(ctx, x, y, w, h, r);
  ctx.stroke();
}

function roundRect(
  ctx: CanvasRenderingContext2D,
  x: number,
  y: number,
  w: number,
  h: number,
  r: number,
): void {
  ctx.beginPath();
  ctx.moveTo(x + r, y);
  ctx.arcTo(x + w, y, x + w, y + h, r);
  ctx.arcTo(x + w, y + h, x, y + h, r);
  ctx.arcTo(x, y + h, x, y, r);
  ctx.arcTo(x, y, x + w, y, r);
  ctx.closePath();
}
