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
  /** 网页层毛玻璃按钮：负责真实模糊背景和图标，3D 精灵只保留拾取。 */
  dom: HTMLDivElement;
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
/** 光晕按这套基准折算成屏幕大小，按钮底托缩放后不再跟着一起胀大。 */
const HALO_REFERENCE = 0.44;
/** 图标按 24 格圆角线性规范绘制（参考 Kubai Icons 线性风格），线宽统一，底托与图标之间只留很小的呼吸位。 */
const ICON_SCALE = 56 / 24;
const ICON_STROKE = 1.1;

export class DeviceLayer {
  readonly group = new THREE.Group();
  /** 灯和地面光斑单独挂一层：关掉设备图标时，房间的灯不该跟着灭。 */
  readonly lightsGroup = new THREE.Group();
  private entries = new Map<string, Entry>();
  private night = false;
  private maxWall = 2.7;
  private overlay: HTMLDivElement;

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

  setNight(night: boolean): void {
    this.night = night;
    for (const entry of this.entries.values()) this.refresh(entry, false);
    this.relight();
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

  /** 设备挂高：按层高归一化后，夹在离地 0.85m 到墙顶稍上方之间。 */
  private heightFor(device: PlanDevice): number {
    return Math.max(0.85, Math.min(device.Z || 2.4, this.maxWall + 0.32));
  }

  /** 每帧按屏幕尺寸校正按钮：远近缩放时圆点大小保持不变。 */
  update(camera: THREE.PerspectiveCamera, viewportHeight: number): void {
    const width = viewportHeight * camera.aspect;
    const projected = new THREE.Vector3();
    for (const entry of this.entries.values()) {
      const pixels = entry.hovered ? DEVICE_HOVER_PIXELS : DEVICE_PIXELS;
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

  setHover(id: string | null): void {
    for (const entry of this.entries.values()) {
      const active = entry.device.Id === id;
      entry.hovered = active;
      const ringMat = entry.ring.material as THREE.MeshBasicMaterial;
      ringMat.opacity = active ? 0.5 : 0;
      entry.halo.material.opacity = entry.device.IsOn
        ? (active ? 0.7 : 0.42) * (this.night ? 1.1 : 0.85)
        : 0;
      entry.dom.classList.toggle('hovered', active);
    }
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
    const iconCanvas = document.createElement('canvas');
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
      iconCanvas,
      haloRatio: (device.Icon === 'Light' ? 1.15 : 0.9) / HALO_REFERENCE,
    };
    this.entries.set(device.Id, entry);
    this.refresh(entry, false);
  }

  private refresh(entry: Entry, _fromToggle: boolean): void {
    const { device, halo } = entry;
    const on = device.IsOn;
    halo.material.opacity = on ? (this.night ? 0.55 : 0.22) : 0;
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
    paintGlyph(iconCanvas, device.Icon, on ? (light ? '#a96812' : '#355f9e') : '#4a607f');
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
  const iconColor = on ? (lightOn ? '#a96812' : '#355f9e') : '#4a607f';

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
  // 24 格坐标按 56/24 放大到纹理里，线宽保持 1.1 格。
  ctx.scale(ICON_SCALE, ICON_SCALE);
  ctx.translate(-12, -12);
  ctx.strokeStyle = iconColor;
  ctx.fillStyle = iconColor;
  ctx.lineWidth = ICON_STROKE;
  ctx.lineCap = 'round';
  ctx.lineJoin = 'round';

  drawGlyphShape(ctx, icon);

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
    default:
      drawDot(ctx);
  }
}

/** 设备图标单独画在透明画布上，给网页层的毛玻璃按钮使用。 */
function paintGlyph(canvas: HTMLCanvasElement, icon: string, color: string): void {
  const ctx = canvas.getContext('2d');
  if (!ctx) return;
  ctx.clearRect(0, 0, canvas.width, canvas.height);
  const c = canvas.width / 2;
  ctx.save();
  ctx.translate(c, c);
  ctx.scale(ICON_SCALE, ICON_SCALE);
  ctx.translate(-12, -12);
  ctx.strokeStyle = color;
  ctx.fillStyle = color;
  ctx.lineWidth = ICON_STROKE;
  ctx.lineCap = 'round';
  ctx.lineJoin = 'round';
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
