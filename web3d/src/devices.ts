import * as THREE from 'three';
import type { PlanDevice } from './types';
import { UI } from './palette';

interface Entry {
  device: PlanDevice;
  sprite: THREE.Sprite;
  halo: THREE.Sprite;
  ring: THREE.Mesh;
  light?: THREE.PointLight;
  floorGlow?: THREE.Mesh;
  baseY: number;
  texture: THREE.CanvasTexture;
}

export interface DeviceCallbacks {
  onHover: (device: PlanDevice | null) => void;
  onChange: (device: PlanDevice) => void;
}

const ICON_ACCENT = '#7c5cfc';

export class DeviceLayer {
  readonly group = new THREE.Group();
  private entries = new Map<string, Entry>();
  private night = false;
  private maxWall = 2.7;

  constructor(
    planDevices: PlanDevice[],
    maxWallHeight: number,
    private callbacks: DeviceCallbacks,
  ) {
    this.group.name = 'devices';
    this.maxWall = maxWallHeight;
    this.group.renderOrder = 10;
    for (const device of planDevices) this.create(device);
  }

  get pickables(): THREE.Object3D[] {
    return [...this.entries.values()].map((e) => e.sprite);
  }

  get count(): number {
    return this.entries.size;
  }

  setVisible(visible: boolean): void {
    this.group.visible = visible;
  }

  setNight(night: boolean): void {
    this.night = night;
    for (const entry of this.entries.values()) this.refresh(entry, false);
  }

  /** 宿主真机状态回写：按 Id 批量对齐，不触发 onChange。 */
  setStates(states: Record<string, boolean>): void {
    for (const entry of this.entries.values()) {
      const next = states[entry.device.Id];
      if (typeof next !== 'boolean' || next === entry.device.IsOn) continue;
      entry.device.IsOn = next;
      this.refresh(entry, true);
    }
  }

  setHover(id: string | null): void {
    for (const entry of this.entries.values()) {
      const active = entry.device.Id === id;
      const target = active ? 0.58 : 0.46;
      entry.sprite.scale.setScalar(target);
      const ringMat = entry.ring.material as THREE.MeshBasicMaterial;
      ringMat.opacity = active ? 0.55 : 0;
      entry.halo.material.opacity = entry.device.IsOn
        ? (active ? 0.85 : 0.5) * (this.night ? 1.15 : 0.9)
        : 0;
    }
  }

  toggle(device: PlanDevice): void {
    const entry = this.entries.get(device.Id);
    if (!entry) return;
    device.IsOn = !device.IsOn;
    this.refresh(entry, true);
    this.callbacks.onChange(device);
  }

  toggleById(id: string): PlanDevice | null {
    const entry = this.entries.get(id);
    if (!entry) return null;
    this.toggle(entry.device);
    return entry.device;
  }

  private create(device: PlanDevice): void {
    const baseY = Math.max(0.85, Math.min(device.Z || 2.4, this.maxWall + 0.32));
    const texture = makeIconTexture(device.Icon, device.IsOn);
    const material = new THREE.SpriteMaterial({
      map: texture,
      transparent: true,
      depthTest: false,
      depthWrite: false,
    });
    const sprite = new THREE.Sprite(material);
    sprite.position.set(device.X, baseY, device.Y);
    sprite.scale.setScalar(0.46);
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
    halo.scale.setScalar(device.Icon === 'Light' ? 1.55 : 1.1);
    halo.renderOrder = 29;
    this.group.add(halo);

    const ring = new THREE.Mesh(
      new THREE.RingGeometry(0.2, 0.27, 40),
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

    let light: THREE.PointLight | undefined;
    let floorGlow: THREE.Mesh | undefined;
    if (device.Icon === 'Light') {
      light = new THREE.PointLight(0xffd2a0, 0, 6.5, 2);
      light.position.set(device.X, Math.min(baseY - 0.15, 2.3), device.Y);
      this.group.add(light);

      const glow = new THREE.Mesh(
        new THREE.PlaneGeometry(3.4, 3.4),
        new THREE.MeshBasicMaterial({
          map: makeHaloTexture('#ffbe6a'),
          transparent: true,
          opacity: 0,
          depthWrite: false,
          blending: THREE.AdditiveBlending,
          side: THREE.DoubleSide,
        }),
      );
      glow.rotation.x = -Math.PI / 2;
      glow.position.set(device.X, 0.012, device.Y);
      glow.renderOrder = 2;
      this.group.add(glow);
      floorGlow = glow;
    }

    const entry: Entry = { device, sprite, halo, ring, light, floorGlow, baseY, texture };
    this.entries.set(device.Id, entry);
    this.refresh(entry, false);
  }

  private refresh(entry: Entry, _fromToggle: boolean): void {
    const { device, light, halo, floorGlow } = entry;
    const on = device.IsOn;
    if (light) {
      light.intensity = on ? (this.night ? 7.5 : 0.45) : 0;
      light.distance = this.night ? 8.5 : 6.5;
      light.decay = this.night ? 1.7 : 2;
    }
    halo.material.opacity = on ? (this.night ? 0.85 : 0.35) : 0;
    halo.scale.setScalar((device.Icon === 'Light' ? 1.55 : 1.15) * (this.night && on ? 1.12 : 1));
    if (floorGlow) {
      const mat = floorGlow.material as THREE.MeshBasicMaterial;
      mat.opacity = on ? (this.night ? 0.5 : 0.08) : 0;
      const scale = this.night ? 1.1 : 0.8;
      floorGlow.scale.setScalar(scale);
    }

    const old = entry.sprite.material.map;
    const next = makeIconTexture(device.Icon, on);
    entry.sprite.material.map = next;
    entry.sprite.material.needsUpdate = true;
    entry.texture.dispose();
    entry.texture = next;
    old?.dispose();
  }

  dispose(): void {
    this.group.traverse((obj) => {
      const mesh = obj as THREE.Mesh;
      if (mesh.geometry) mesh.geometry.dispose();
      const mat = (obj as THREE.Mesh).material as THREE.Material | THREE.Material[] | undefined;
      if (Array.isArray(mat)) mat.forEach((m) => m.dispose());
      else mat?.dispose();
    });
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

function makeIconTexture(icon: string, on: boolean): THREE.CanvasTexture {
  const size = 128;
  const canvas = document.createElement('canvas');
  canvas.width = size;
  canvas.height = size;
  const ctx = canvas.getContext('2d')!;
  const c = size / 2;

  ctx.save();
  ctx.shadowColor = 'rgba(8, 12, 20, 0.18)';
  ctx.shadowBlur = 10;
  ctx.shadowOffsetY = 3;

  const bg = ctx.createLinearGradient(0, 18, 0, 110);
  if (on) {
    bg.addColorStop(0, '#8f76ff');
    bg.addColorStop(1, '#6a4fe0');
  } else {
    // 2.5D 的设备点是半透明深色圆片，不是实心黑钮。
    bg.addColorStop(0, 'rgba(30, 37, 50, 0.58)');
    bg.addColorStop(1, 'rgba(14, 19, 28, 0.58)');
  }
  ctx.beginPath();
  ctx.arc(c, c, 45, 0, Math.PI * 2);
  ctx.fillStyle = bg;
  ctx.fill();
  ctx.restore();

  ctx.lineWidth = 2;
  ctx.strokeStyle = on ? 'rgba(255,255,255,0.72)' : 'rgba(255,255,255,0.34)';
  ctx.beginPath();
  ctx.arc(c, c, 45, 0, Math.PI * 2);
  ctx.stroke();

  if (on) {
    ctx.lineWidth = 2;
    ctx.strokeStyle = 'rgba(255,255,255,0.2)';
    ctx.beginPath();
    ctx.arc(c, c, 50, 0, Math.PI * 2);
    ctx.stroke();
  }

  ctx.save();
  ctx.translate(c, c);
  ctx.strokeStyle = '#ffffff';
  ctx.fillStyle = '#ffffff';
  ctx.lineWidth = 4.2;
  ctx.lineCap = 'round';
  ctx.lineJoin = 'round';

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

  ctx.restore();

  const tex = new THREE.CanvasTexture(canvas);
  tex.colorSpace = THREE.SRGBColorSpace;
  tex.anisotropy = 4;
  return tex;
}

function drawLight(ctx: CanvasRenderingContext2D): void {
  ctx.beginPath();
  ctx.arc(0, -8, 13, 0, Math.PI * 2);
  ctx.stroke();
  ctx.beginPath();
  ctx.moveTo(-7, 8);
  ctx.lineTo(-7, 15);
  ctx.moveTo(0, 8);
  ctx.lineTo(0, 16);
  ctx.moveTo(7, 8);
  ctx.lineTo(7, 15);
  ctx.stroke();
  ctx.beginPath();
  ctx.moveTo(-9, 22);
  ctx.lineTo(9, 22);
  ctx.stroke();
  for (const a of [-2.4, -1.2, -0.6, 0.6, 1.2, 2.4]) {
    ctx.beginPath();
    ctx.moveTo(Math.cos(a) * 20, Math.sin(a) * 20 - 8);
    ctx.lineTo(Math.cos(a) * 26, Math.sin(a) * 26 - 8);
    ctx.stroke();
  }
}

function drawAc(ctx: CanvasRenderingContext2D): void {
  roundRect(ctx, -24, -16, 48, 22, 6);
  ctx.stroke();
  ctx.beginPath();
  ctx.moveTo(-16, 14);
  ctx.quadraticCurveTo(-8, 20, 0, 14);
  ctx.quadraticCurveTo(8, 8, 16, 14);
  ctx.stroke();
  ctx.beginPath();
  ctx.moveTo(-10, 24);
  ctx.quadraticCurveTo(-2, 29, 6, 24);
  ctx.stroke();
}

function drawCurtain(ctx: CanvasRenderingContext2D): void {
  ctx.beginPath();
  ctx.moveTo(-22, -20);
  ctx.lineTo(22, -20);
  ctx.stroke();
  ctx.beginPath();
  ctx.moveTo(-14, -16);
  ctx.bezierCurveTo(-20, -2, -8, 8, -14, 22);
  ctx.stroke();
  ctx.beginPath();
  ctx.moveTo(-4, -16);
  ctx.bezierCurveTo(-10, -2, 2, 8, -4, 22);
  ctx.stroke();
  ctx.beginPath();
  ctx.moveTo(14, -16);
  ctx.bezierCurveTo(20, -2, 8, 8, 14, 22);
  ctx.stroke();
}

function drawCamera(ctx: CanvasRenderingContext2D): void {
  roundRect(ctx, -20, -8, 40, 24, 5);
  ctx.stroke();
  ctx.beginPath();
  ctx.arc(0, 4, 7, 0, Math.PI * 2);
  ctx.stroke();
  ctx.beginPath();
  ctx.moveTo(-9, -8);
  ctx.lineTo(-5, -16);
  ctx.lineTo(5, -16);
  ctx.lineTo(9, -8);
  ctx.stroke();
  ctx.beginPath();
  ctx.arc(14, -12, 2, 0, Math.PI * 2);
  ctx.fill();
}

function drawBathHeater(ctx: CanvasRenderingContext2D): void {
  roundRect(ctx, -20, -20, 40, 32, 5);
  ctx.stroke();
  for (let i = 0; i < 3; i += 1) {
    const x = -12 + i * 12;
    ctx.beginPath();
    ctx.moveTo(x, 18);
    ctx.quadraticCurveTo(x + 5, 23, x, 27);
    ctx.stroke();
  }
  ctx.beginPath();
  ctx.arc(0, -4, 6, 0, Math.PI * 2);
  ctx.stroke();
}

function drawFan(ctx: CanvasRenderingContext2D): void {
  ctx.beginPath();
  ctx.arc(0, 0, 22, 0, Math.PI * 2);
  ctx.stroke();
  for (let i = 0; i < 3; i += 1) {
    const a = (i / 3) * Math.PI * 2;
    ctx.beginPath();
    ctx.arc(Math.cos(a) * 8, Math.sin(a) * 8, 9, a - 0.9, a + 0.9);
    ctx.stroke();
  }
  ctx.beginPath();
  ctx.arc(0, 0, 3.5, 0, Math.PI * 2);
  ctx.fill();
}

function drawSwitch(ctx: CanvasRenderingContext2D): void {
  roundRect(ctx, -19, -19, 38, 38, 8);
  ctx.stroke();
  ctx.beginPath();
  ctx.moveTo(-8, 4);
  ctx.lineTo(-3, 10);
  ctx.lineTo(9, -6);
  ctx.stroke();
}

function drawSpeaker(ctx: CanvasRenderingContext2D): void {
  roundRect(ctx, -16, -21, 32, 42, 7);
  ctx.stroke();
  ctx.beginPath();
  ctx.arc(0, 9, 7, 0, Math.PI * 2);
  ctx.stroke();
  ctx.beginPath();
  ctx.arc(0, -9, 3, 0, Math.PI * 2);
  ctx.fill();
}

function drawSensor(ctx: CanvasRenderingContext2D): void {
  ctx.beginPath();
  ctx.arc(0, 6, 6, 0, Math.PI * 2);
  ctx.fill();
  for (const r of [13, 20]) {
    ctx.beginPath();
    ctx.arc(0, 6, r, -2.5, -0.65);
    ctx.stroke();
    ctx.beginPath();
    ctx.arc(0, 6, r, Math.PI + 0.65, Math.PI + 2.5);
    ctx.stroke();
  }
}

function drawVacuum(ctx: CanvasRenderingContext2D): void {
  ctx.beginPath();
  ctx.arc(0, 0, 21, 0, Math.PI * 2);
  ctx.stroke();
  ctx.beginPath();
  ctx.arc(0, 0, 12, 0, Math.PI * 2);
  ctx.stroke();
  ctx.beginPath();
  ctx.moveTo(-15, -14);
  ctx.lineTo(15, -14);
  ctx.stroke();
}

function drawAppliance(ctx: CanvasRenderingContext2D): void {
  roundRect(ctx, -20, -15, 40, 30, 5);
  ctx.stroke();
  ctx.beginPath();
  ctx.arc(-10, -4, 3, 0, Math.PI * 2);
  ctx.stroke();
  ctx.beginPath();
  ctx.moveTo(2, -4);
  ctx.lineTo(13, -4);
  ctx.stroke();
  ctx.beginPath();
  ctx.moveTo(0, 15);
  ctx.quadraticCurveTo(6, 23, 0, 27);
  ctx.stroke();
}

function drawDot(ctx: CanvasRenderingContext2D): void {
  ctx.beginPath();
  ctx.arc(0, 0, 10, 0, Math.PI * 2);
  ctx.fill();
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
