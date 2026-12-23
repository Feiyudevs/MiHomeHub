import * as THREE from 'three';
import type { PlanWall } from './types';

/** 采样精度：9cm 一格，既够画出圆滑的光晕，也不会让重算变慢。 */
const CELL = 0.09;
/** 一盏灯能照多远（米）。 */
const REACH = 4.2;
/** 线性灯（灯带）贴着灯带本身向两侧铺开的照射半径（米）。 */
export const STRIP_REACH = 2.8;

export interface LightStripSegment {
  x1: number;
  z1: number;
  x2: number;
  z2: number;
}

export interface LightBounds {
  minX: number;
  maxX: number;
  minZ: number;
  maxZ: number;
}

export interface LightFootprint {
  X: number;
  Y: number;
}

function insideFootprint(footprints: LightFootprint[][], x: number, z: number): boolean {
  for (const poly of footprints) {
    let hit = false;
    for (let i = 0, j = poly.length - 1; i < poly.length; j = i++) {
      const a = poly[i];
      const b = poly[j];
      if ((a.Y > z) !== (b.Y > z) &&
        x < ((b.X - a.X) * (z - a.Y)) / (b.Y - a.Y) + a.X) {
        hit = !hit;
      }
    }
    if (hit) return true;
  }
  return false;
}

/**
 * 房间光贴图：把整套户型栅格化，墙体把格子切成互不相通的房间，
 * 开灯时只给「灯所在的那间房」叠光。所见即所得地铺满整间房、
 * 到墙就停，既不会只剩灯下一小团，也不会漏到隔壁。
 */
export class RoomLightMap {
  readonly plane: THREE.Mesh;
  private cols = 0;
  private rows = 0;
  private minX = 0;
  private minZ = 0;
  private ids = new Int16Array(0);
  private blocked = new Uint8Array(0);
  private values = new Float32Array(0);
  private rooms = new Map<number, number[]>();
  /** 每盏灯的实际照射半径，场景侧拿它限制点光源的 distance。 */
  readonly reaches: Array<{ x: number; z: number; reach: number }> = [];
  /** 每个连通区域的包围盒面积：大区域=开放式空间，照射半径按区域尺度放宽。 */
  private roomArea = new Map<number, number>();
  private canvas: HTMLCanvasElement;
  /** 模糊用的离屏画布：把墙边、分区线这些硬切边柔化掉。 */
  private blurCanvas: HTMLCanvasElement;
  private texture: THREE.CanvasTexture;

  constructor(
    walls: PlanWall[],
    bounds: LightBounds,
    parent: THREE.Object3D,
    footprints: LightFootprint[][] = [],
  ) {
    this.minX = bounds.minX - 0.6;
    this.minZ = bounds.minZ - 0.6;
    this.cols = Math.max(2, Math.ceil((bounds.maxX - bounds.minX + 1.2) / CELL));
    this.rows = Math.max(2, Math.ceil((bounds.maxZ - bounds.minZ + 1.2) / CELL));
    this.blocked = new Uint8Array(this.cols * this.rows);
    this.ids = new Int16Array(this.cols * this.rows);
    this.values = new Float32Array(this.cols * this.rows);
    this.markWalls(walls);
    this.markOutside(footprints);
    this.floodRooms();

    this.canvas = document.createElement('canvas');
    this.canvas.width = this.cols;
    this.canvas.height = this.rows;
    this.blurCanvas = document.createElement('canvas');
    this.blurCanvas.width = this.cols;
    this.blurCanvas.height = this.rows;
    this.texture = new THREE.CanvasTexture(this.canvas);
    this.texture.colorSpace = THREE.SRGBColorSpace;
    this.texture.magFilter = THREE.LinearFilter;
    this.texture.minFilter = THREE.LinearFilter;

    const material = new THREE.MeshBasicMaterial({
      map: this.texture,
      transparent: true,
      // 灯下圆形光池叠在暗色地面上，透明度够看清又不糊成一片奶油色。
      opacity: 0.8,
      depthWrite: false,
      toneMapped: false,
    });
    this.plane = new THREE.Mesh(
      new THREE.PlaneGeometry(this.cols * CELL, this.rows * CELL),
      material,
    );
    this.plane.rotation.x = -Math.PI / 2;
    this.plane.position.set(
      this.minX + (this.cols * CELL) / 2,
      0.02,
      this.minZ + (this.rows * CELL) / 2,
    );
    this.plane.renderOrder = 9;
    this.plane.visible = false;
    parent.add(this.plane);
  }

  /** 把墙体画进栅格：墙厚两侧各留 3cm，保证光不会从墙里钻过去。 */
  private markWalls(walls: PlanWall[]): void {
    for (const wall of walls) {
      if ((wall.Height || 0) < 0.9) continue;
      const pad = Math.max(0.05, (wall.Thickness || 0.08) / 2 + 0.03);
      const from = Math.min(wall.From, wall.To) - pad;
      const to = Math.max(wall.From, wall.To) + pad;
      const a0 = wall.At - pad;
      const a1 = wall.At + pad;
      const x0 = wall.AlongX ? from : a0;
      const x1 = wall.AlongX ? to : a1;
      const z0 = wall.AlongX ? a0 : from;
      const z1 = wall.AlongX ? a1 : to;
      const c0 = Math.max(0, Math.floor((x0 - this.minX) / CELL));
      const c1 = Math.min(this.cols - 1, Math.ceil((x1 - this.minX) / CELL));
      const r0 = Math.max(0, Math.floor((z0 - this.minZ) / CELL));
      const r1 = Math.min(this.rows - 1, Math.ceil((z1 - this.minZ) / CELL));
      for (let r = r0; r <= r1; r++) {
        for (let c = c0; c <= c1; c++) this.blocked[r * this.cols + c] = 1;
      }
    }
  }

  /** 户型轮廓之外的格子直接封死：阳台栏板矮、入户门有洞口时，
   *  不封的话泛洪会把「房子外面」并进客厅，灯一亮就在底板外圈铺出一大块光。 */
  private markOutside(footprints: LightFootprint[][]): void {
    if (!footprints.length) return;
    for (let r = 0; r < this.rows; r++) {
      for (let c = 0; c < this.cols; c++) {
        const i = r * this.cols + c;
        if (this.blocked[i]) continue;
        const x = this.minX + (c + 0.5) * CELL;
        const z = this.minZ + (r + 0.5) * CELL;
        if (!insideFootprint(footprints, x, z)) this.blocked[i] = 1;
      }
    }
  }

  /** 四连通泛洪：被墙围住的连通区域就是「一间房」。 */
  private floodRooms(): void {
    const total = this.cols * this.rows;
    let next = 0;
    const stack: number[] = [];
    for (let i = 0; i < total; i++) {
      if (this.blocked[i] || this.ids[i]) continue;
      next += 1;
      const list: number[] = [];
      stack.length = 0;
      stack.push(i);
      this.ids[i] = next;
      while (stack.length) {
        const cell = stack.pop()!;
        list.push(cell);
        const r = Math.floor(cell / this.cols);
        const c = cell - r * this.cols;
        const push = (rr: number, cc: number) => {
          if (rr < 0 || rr >= this.rows || cc < 0 || cc >= this.cols) return;
          const k = rr * this.cols + cc;
          if (this.blocked[k] || this.ids[k]) return;
          this.ids[k] = next;
          stack.push(k);
        };
        push(r - 1, c);
        push(r + 1, c);
        push(r, c - 1);
        push(r, c + 1);
      }
      this.rooms.set(next, list);
      let x0 = Infinity;
      let x1 = -Infinity;
      let z0 = Infinity;
      let z1 = -Infinity;
      for (const cell of list) {
        const r = Math.floor(cell / this.cols);
        const c = cell - r * this.cols;
        const x = this.minX + (c + 0.5) * CELL;
        const z = this.minZ + (r + 0.5) * CELL;
        if (x < x0) x0 = x;
        if (x > x1) x1 = x;
        if (z < z0) z0 = z;
        if (z > z1) z1 = z;
      }
      this.roomArea.set(next, Math.max(0, x1 - x0) * Math.max(0, z1 - z0));
    }
  }

  private indexAt(x: number, z: number): number {
    const c = Math.floor((x - this.minX) / CELL);
    const r = Math.floor((z - this.minZ) / CELL);
    if (c < 0 || c >= this.cols || r < 0 || r >= this.rows) return -1;
    return r * this.cols + c;
  }

  /** 灯点可能压在墙上，向外找一个属于房间的格子。 */
  private roomOf(x: number, z: number): number {
    const start = this.indexAt(x, z);
    if (start >= 0 && this.ids[start]) return this.ids[start];
    for (let rad = 1; rad <= 8; rad++) {
      for (let dz = -rad; dz <= rad; dz++) {
        for (let dx = -rad; dx <= rad; dx++) {
          const i = this.indexAt(x + dx * CELL, z + dz * CELL);
          if (i >= 0 && this.ids[i]) return this.ids[i];
        }
      }
    }
    return 0;
  }

  /** 按当前开着的灯重算光贴图；没有灯就整块隐藏。zones 是明确划给亮灯房间的区域（矩形或带 points 的多边形）。
   *  strips 是灯带这类线性灯：光沿整条灯带铺开一条长光池，不在灯带中点聚成圆点。 */
  update(
    lamps: Array<{ x: number; z: number }>,
    zones: Array<{ x: number; z: number; w: number; h: number; points?: Array<{ x: number; z: number }> }> = [],
    strips: LightStripSegment[] = [],
  ): void {
    this.values.fill(0);
    this.reaches.length = 0;
    const ctx = this.canvas.getContext('2d')!;
    if (!lamps.length && !zones.length && !strips.length) {
      this.plane.visible = false;
      ctx.clearRect(0, 0, this.cols, this.rows);
      this.texture.needsUpdate = true;
      return;
    }
    const touched = new Set<number>();
    let zoneLit = false;
    const inPolygon = (points: Array<{ x: number; z: number }>, px: number, pz: number) => {
      let inside = false;
      for (let i = 0, j = points.length - 1; i < points.length; j = i++) {
        const a = points[i];
        const b = points[j];
        if ((a.z > pz) !== (b.z > pz) && px < ((b.x - a.x) * (pz - a.z)) / (b.z - a.z) + a.x) {
          inside = !inside;
        }
      }
      return inside;
    };
    for (const zone of zones) {
      if (zone.w <= 0.01 || zone.h <= 0.01) continue;
      const poly = zone.points && zone.points.length >= 3 ? zone.points : null;
      const c0 = Math.max(0, Math.floor((zone.x - this.minX) / CELL));
      const c1 = Math.min(this.cols - 1, Math.ceil((zone.x + zone.w - this.minX) / CELL));
      const r0 = Math.max(0, Math.floor((zone.z - this.minZ) / CELL));
      const r1 = Math.min(this.rows - 1, Math.ceil((zone.z + zone.h - this.minZ) / CELL));
      for (let r = r0; r <= r1; r++) {
        const cz = this.minZ + (r + 0.5) * CELL;
        if (cz < zone.z || cz > zone.z + zone.h) continue;
        for (let c = c0; c <= c1; c++) {
          const cx = this.minX + (c + 0.5) * CELL;
          if (cx < zone.x || cx > zone.x + zone.w) continue;
          if (poly && !inPolygon(poly, cx, cz)) continue;
          const i = r * this.cols + c;
          // 只铺在户型里面：墙体和轮廓外不点亮
          if (!this.ids[i]) continue;
          this.values[i] = Math.max(this.values[i], 0.88);
          zoneLit = true;
        }
      }
    }
    for (const lamp of lamps) {
      const room = this.roomOf(lamp.x, lamp.z);
      const all = this.rooms.get(room);
      if (!all) continue;
      // 开放式区域也按同一间连通空间取格子，光池范围由下面的圆形 reach 收住。
      const zoneCells = all;
      if (!zoneCells.length) continue;
      // 墙根处往外扩几圈并逐圈衰减，边上看不出硬边。
      const inZone = new Set(zoneCells);
      const weights = new Map<number, number>();
      for (const i of zoneCells) weights.set(i, 1);
      let frontier = zoneCells;
      for (let ring = 1; ring <= 9; ring++) {
        const next: number[] = [];
        for (const cell of frontier) {
          const r = Math.floor(cell / this.cols);
          const c = cell - r * this.cols;
          const push = (rr: number, cc: number) => {
            if (rr < 0 || rr >= this.rows || cc < 0 || cc >= this.cols) return;
            const k = rr * this.cols + cc;
            if (!this.ids[k] || this.ids[k] !== room || inZone.has(k)) return;
            inZone.add(k);
            weights.set(k, 1 - ring / 10);
            next.push(k);
          };
          push(r - 1, c);
          push(r + 1, c);
          push(r, c - 1);
          push(r, c + 1);
        }
        if (!next.length) break;
        frontier = next;
      }
      const cells = [...inZone];
      touched.add(room);
      // 照射半径按这间房自己的尺度定：小房间刚好铺满，大区域封顶 4.2m。
      let radius = 0;
      for (const cell of cells) {
        const r = Math.floor(cell / this.cols);
        const c = cell - r * this.cols;
        const cx = this.minX + (c + 0.5) * CELL;
        const cz = this.minZ + (r + 0.5) * CELL;
        radius = Math.max(radius, Math.hypot(cx - lamp.x, cz - lamp.z));
      }
      // 只给灯下一个圆形光池（封顶 4.2m），不再拉大到铺满整间房：
      // 开放式客餐厅/厨房也能看到光从灯附近晕开、到范围外自然收干。
      const reach = Math.min(REACH, Math.max(2.2, radius));
      // 每盏灯的照射半径回传给场景：点光源 distance 用它，光刚好落在自己房间里。
      this.reaches.push({ x: lamp.x, z: lamp.z, reach });
      for (const cell of cells) {
        const r = Math.floor(cell / this.cols);
        const c = cell - r * this.cols;
        const cx = this.minX + (c + 0.5) * CELL;
        const cz = this.minZ + (r + 0.5) * CELL;
        const d = Math.hypot(cx - lamp.x, cz - lamp.z);
        // 指数 < 1：中距离还留得住亮度，到边界平滑收干，不会出现一圈硬边。
        const v = Math.pow(Math.max(0, 1 - d / reach), 0.75) * (weights.get(cell) ?? 1);
        if (v > this.values[cell]) this.values[cell] = v;
      }
    }
    for (const strip of strips) {
      const mx = (strip.x1 + strip.x2) / 2;
      const mz = (strip.z1 + strip.z2) / 2;
      const room = this.roomOf(mx, mz);
      const all = this.rooms.get(room);
      if (!all?.length) continue;
      touched.add(room);
      const vx = strip.x2 - strip.x1;
      const vz = strip.z2 - strip.z1;
      const len2 = vx * vx + vz * vz;
      for (const cell of all) {
        const r = Math.floor(cell / this.cols);
        const c = cell - r * this.cols;
        const cx = this.minX + (c + 0.5) * CELL;
        const cz = this.minZ + (r + 0.5) * CELL;
        // 到灯带线段的最近距离：光池沿整条灯带拉长，两端按灯带实际长度收住。
        const t = len2 > 1e-9 ? Math.max(0, Math.min(1, ((cx - strip.x1) * vx + (cz - strip.z1) * vz) / len2)) : 0;
        const d = Math.hypot(cx - (strip.x1 + vx * t), cz - (strip.z1 + vz * t));
        if (d >= STRIP_REACH) continue;
        const v = Math.pow(1 - d / STRIP_REACH, 0.75);
        if (v > this.values[cell]) this.values[cell] = v;
      }
    }
    const img = ctx.createImageData(this.cols, this.rows);
    for (let i = 0; i < this.values.length; i++) {
      const v = this.values[i];
      const o = i * 4;
      if (v <= 0.002) {
        img.data[o + 3] = 0;
        continue;
      }
      // 光池本身微暖：亮度交给光源，颜色只带一点暖，别把浅灰地板染成橘色。
      img.data[o] = 255;
      img.data[o + 1] = 224;
      img.data[o + 2] = 186;
      img.data[o + 3] = Math.round(255 * Math.min(1, v));
    }
    ctx.putImageData(img, 0, 0);
    // 墙根、房间边界的 9cm 格子直接按 0/1 切会留下直角硬边，
    // 过一遍 2.5px 的高斯模糊（约 22cm），亮度过渡就顺了。
    const blur = this.blurCanvas.getContext('2d')!;
    blur.clearRect(0, 0, this.cols, this.rows);
    blur.filter = 'blur(2.5px)';
    blur.drawImage(this.canvas, 0, 0);
    blur.filter = 'none';
    ctx.clearRect(0, 0, this.cols, this.rows);
    ctx.drawImage(this.blurCanvas, 0, 0);
    this.texture.needsUpdate = true;
    // 光贴图直接铺回地面：每个开着的灯只画自己那圈圆形光池，
    // 格子在墙体处被封死，光不会翻墙漏到隔壁房间。
    this.plane.visible = touched.size > 0 || zoneLit;
  }

  /** 某个点被照亮到什么程度（0–1），家具染色用它。 */
  sample(x: number, z: number): number {
    const i = this.indexAt(x, z);
    if (i < 0) return 0;
    if (this.values[i] > 0) return this.values[i];
    // 压在墙上的家具（贴墙柜）取邻居的最大值。
    let best = 0;
    for (let dz = -1; dz <= 1; dz++) {
      for (let dx = -1; dx <= 1; dx++) {
        const k = this.indexAt(x + dx * CELL, z + dz * CELL);
        if (k >= 0) best = Math.max(best, this.values[k]);
      }
    }
    return best;
  }

  dispose(): void {
    this.texture.dispose();
    this.plane.geometry.dispose();
    (this.plane.material as THREE.Material).dispose();
    this.plane.removeFromParent();
  }
}

