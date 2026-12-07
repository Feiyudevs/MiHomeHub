import * as THREE from 'three';
import type { Bounds, PlanDocument, PlanOpening, PlanRoom, PlanWall } from './types';
import { Materials } from './materials';

export interface RoomVisual {
  spec: PlanRoom;
  name: string;
  area: number;
  center: THREE.Vector3;
  bbox: THREE.Box3;
  floor: THREE.Mesh;
  overlay: THREE.Mesh;
  overlayMaterial: THREE.MeshBasicMaterial;
  line: THREE.Line;
}

export function computeBounds(plan: PlanDocument): Bounds {
  let minX = Infinity;
  let maxX = -Infinity;
  let minY = Infinity;
  let maxY = -Infinity;

  const visit = (x: number, y: number) => {
    if (x < minX) minX = x;
    if (x > maxX) maxX = x;
    if (y < minY) minY = y;
    if (y > maxY) maxY = y;
  };

  for (const room of plan.Rooms) for (const p of room.Polygon) visit(p.X, p.Y);
  for (const wall of plan.Walls) {
    const t = (wall.Thickness || 0.08) / 2;
    if (wall.AlongX) {
      visit(wall.From, wall.At - t);
      visit(wall.To, wall.At + t);
    } else {
      visit(wall.At - t, wall.From);
      visit(wall.At + t, wall.To);
    }
  }
  if (!Number.isFinite(minX)) {
    for (const f of plan.Furniture) {
      visit(f.X, f.Y);
      visit(f.X + f.W, f.Y + f.D);
    }
  }

  if (!Number.isFinite(minX)) {
    minX = 0;
    minY = 0;
    maxX = plan.Width || 8;
    maxY = plan.Depth || 8;
  }

  const pad = 0.2;
  minX -= pad;
  minY -= pad;
  maxX += pad;
  maxY += pad;

  return {
    minX,
    maxX,
    minY,
    maxY,
    centerX: (minX + maxX) / 2,
    centerZ: (minY + maxY) / 2,
    width: Math.max(1, maxX - minX),
    depth: Math.max(1, maxY - minY),
  };
}

export function roomArea(points: { X: number; Y: number }[]): number {
  let sum = 0;
  for (let i = 0; i < points.length; i += 1) {
    const a = points[i];
    const b = points[(i + 1) % points.length];
    sum += a.X * b.Y - b.X * a.Y;
  }
  return Math.abs(sum) / 2;
}

export function roomCentroid(points: { X: number; Y: number }[]): { x: number; y: number } {
  let cx = 0;
  let cy = 0;
  let area = 0;
  for (let i = 0; i < points.length; i += 1) {
    const a = points[i];
    const b = points[(i + 1) % points.length];
    const cross = a.X * b.Y - b.X * a.Y;
    area += cross;
    cx += (a.X + b.X) * cross;
    cy += (a.Y + b.Y) * cross;
  }
  if (Math.abs(area) < 1e-6) {
    const xs = points.map((p) => p.X);
    const ys = points.map((p) => p.Y);
    return {
      x: (Math.min(...xs) + Math.max(...xs)) / 2,
      y: (Math.min(...ys) + Math.max(...ys)) / 2,
    };
  }
  return { x: cx / (3 * area), y: cy / (3 * area) };
}

export function roomDisplayName(room: PlanRoom, index: number, total: number): string {
  const name = (room.Name || '').trim();
  if (name) return name;
  return total === 1 ? '全屋' : `房间 ${index + 1}`;
}

function shapeFromPolygon(points: { X: number; Y: number }[]): THREE.Shape {
  const shape = new THREE.Shape();
  shape.moveTo(points[0].X, points[0].Y);
  for (let i = 1; i < points.length; i += 1) shape.lineTo(points[i].X, points[i].Y);
  shape.closePath();
  return shape;
}

export function buildFloors(
  plan: PlanDocument,
  materials: Materials,
  lineMaterial: THREE.LineBasicMaterial,
): { group: THREE.Group; rooms: RoomVisual[] } {
  const group = new THREE.Group();
  group.name = 'floors';
  const rooms: RoomVisual[] = [];

  plan.Rooms.forEach((room, index) => {
    const name = roomDisplayName(room, index, plan.Rooms.length);
    const shape = shapeFromPolygon(room.Polygon);
    const geometry = new THREE.ExtrudeGeometry(shape, {
      depth: 0.14,
      bevelEnabled: false,
      curveSegments: 4,
    });
    geometry.rotateX(Math.PI / 2);

    const floorMat = materials.floor(
      room.FloorColor || '#c9ae8a',
      room.Pattern || 'Wood',
    );
    const mesh = new THREE.Mesh(geometry, floorMat);
    mesh.receiveShadow = true;
    mesh.userData.roomId = room.Id;
    group.add(mesh);

    const overlayGeo = new THREE.ShapeGeometry(shape, 6);
    overlayGeo.rotateX(Math.PI / 2);
    const overlayMaterial = new THREE.MeshBasicMaterial({
      color: 0x7c5cfc,
      transparent: true,
      opacity: 0,
      depthWrite: false,
      side: THREE.DoubleSide,
    });
    const overlay = new THREE.Mesh(overlayGeo, overlayMaterial);
    overlay.position.y = 0.008;
    overlay.renderOrder = 1;
    overlay.userData.roomId = room.Id;
    group.add(overlay);

    const points = room.Polygon.map((p) => new THREE.Vector3(p.X, 0.01, p.Y));
    points.push(points[0].clone());
    const lineGeo = new THREE.BufferGeometry().setFromPoints(points);
    const line = new THREE.Line(lineGeo, lineMaterial);
    group.add(line);

    const c = roomCentroid(room.Polygon);
    const xs = room.Polygon.map((p) => p.X);
    const ys = room.Polygon.map((p) => p.Y);
    const bbox = new THREE.Box3(
      new THREE.Vector3(Math.min(...xs), 0, Math.min(...ys)),
      new THREE.Vector3(Math.max(...xs), 2.7, Math.max(...ys)),
    );

    rooms.push({
      spec: room,
      name,
      area: roomArea(room.Polygon),
      center: new THREE.Vector3(c.x, 0.25, c.y),
      bbox,
      floor: mesh,
      overlay,
      overlayMaterial,
      line,
    });
  });

  return { group, rooms };
}

export function buildWalls(
  plan: PlanDocument,
  materials: Materials,
  cutHeight: number,
  darkMainDoor: boolean,
  verticalScale = 1,
): THREE.Group {
  const group = new THREE.Group();
  group.name = 'walls';

  // 判断外墙：贴在户型最外圈的那几段。官方 3D Home 的外墙是玻璃盒，
  // 室内隔墙则是奶油实墙，不能像 2.5D 那样整屋全透明。
  const xs = plan.Walls.flatMap((w) => (w.AlongX ? [w.From, w.To] : [w.At]));
  const zs = plan.Walls.flatMap((w) => (w.AlongX ? [w.At] : [w.From, w.To]));
  const minX = Math.min(...xs);
  const maxX = Math.max(...xs);
  const minZ = Math.min(...zs);
  const maxZ = Math.max(...zs);
  const edge = 0.28;
  const boundary: Array<{ x1: number; z1: number; x2: number; z2: number }> = [];
  for (const room of plan.Rooms) {
    const pts = room.Polygon || [];
    for (let i = 0; i < pts.length; i += 1) {
      const p1 = pts[i];
      const p2 = pts[(i + 1) % pts.length];
      boundary.push({ x1: p1.X, z1: p1.Y, x2: p2.X, z2: p2.Y });
    }
  }
  const onBoundary = (wall: PlanWall): boolean => {
    const from = Math.min(wall.From, wall.To);
    const to = Math.max(wall.From, wall.To);
    return boundary.some((seg) => {
      const horizontal = Math.abs(seg.z1 - seg.z2) < 0.05;
      const vertical = Math.abs(seg.x1 - seg.x2) < 0.05;
      if (wall.AlongX && horizontal && Math.abs(seg.z1 - wall.At) < edge) {
        return Math.min(to, Math.max(seg.x1, seg.x2)) - Math.max(from, Math.min(seg.x1, seg.x2)) > 0.4;
      }
      if (!wall.AlongX && vertical && Math.abs(seg.x1 - wall.At) < edge) {
        return Math.min(to, Math.max(seg.z1, seg.z2)) - Math.max(from, Math.min(seg.z1, seg.z2)) > 0.4;
      }
      return false;
    });
  };

  for (const wall of plan.Walls) {
    const a = Math.min(wall.From, wall.To);
    const b = Math.max(wall.From, wall.To);
    if (b - a < 0.02) continue;

    const height = Math.min((wall.Height || 2.7) * verticalScale, Math.max(0, cutHeight));
    if (height < 0.03) continue;

    const outer = onBoundary(wall) || (wall.AlongX
      ? Math.abs(wall.At - minZ) < edge || Math.abs(wall.At - maxZ) < edge
      : Math.abs(wall.At - minX) < edge || Math.abs(wall.At - maxX) < edge);
    const glassShell = (wall.Material || 'Glass') !== 'Solid';
    const isGlass = glassShell && outer;
    const bodyMat = isGlass ? materials.wallGlass : materials.wallSolid;
    const thickness = Math.max(0.03, wall.Thickness || 0.08);
    // 每面墙单独成组，方便相机转到近侧时做官方式的剖切。
    const wallGroup = new THREE.Group();
    wallGroup.userData.axis = wall.AlongX ? 'z' : 'x';
    wallGroup.userData.at = wall.At;
    group.add(wallGroup);
    const openings = [...(wall.Openings || [])]
      .map((o) => ({
        ...o,
        Sill: o.Sill * verticalScale,
        Top: o.Top * verticalScale,
        a: Math.max(a, Math.min(o.From, o.To)),
        b: Math.min(b, Math.max(o.From, o.To)),
      }))
      .filter((o) => o.b - o.a > 0.02)
      .sort((x, y) => x.a - y.a);

    const addSegment = (from: number, to: number, y0: number, y1: number) => {
      const h = Math.min(y1, height) - y0;
      if (h < 0.012 || to - from < 0.012) return;
      // 2.5D 的玻璃墙是一层没有厚度的面。用薄盒会在每个墙端露出白色侧面，
      // 整屋看起来像一排玻璃柜；真正用平面，端头才不会冒竖线。
      const geometry = isGlass
        ? new THREE.PlaneGeometry(to - from, h)
        : new THREE.BoxGeometry(to - from, h, thickness);
      const mesh = new THREE.Mesh(geometry, bodyMat);
      if (wall.AlongX) {
        mesh.position.set((from + to) / 2, y0 + h / 2, wall.At);
      } else {
        mesh.position.set(wall.At, y0 + h / 2, (from + to) / 2);
        mesh.rotation.y = Math.PI / 2;
      }
      mesh.castShadow = !isGlass;
      mesh.receiveShadow = !isGlass;
      wallGroup.add(mesh);
    };

    let cursor = a;
    for (const o of openings) {
      if (o.a > cursor) addSegment(cursor, o.a, 0, height);
      const sill = Math.max(0, Math.min(o.Sill, height));
      const top = Math.max(sill, Math.min(o.Top, height));
      if (sill > 0.015) addSegment(o.a, o.b, 0, sill);
      if (top < height - 0.015) addSegment(o.a, o.b, top, height);
      addOpeningDetails(wallGroup, wall, o, height, materials, darkMainDoor, isGlass);
      cursor = Math.max(cursor, o.b);
    }
    if (cursor < b) addSegment(cursor, b, 0, height);

    // 玻璃外墙只留一道冷蓝顶线；实墙用奶油色压顶，边缘才像官方的实体墙。
    if (isGlass) {
      const railMat = materials.rail;
      const topRail = new THREE.Mesh(
        new THREE.BoxGeometry(b - a, 0.03, 0.026),
        railMat,
      );
      if (wall.AlongX) topRail.position.set((a + b) / 2, height - 0.015, wall.At);
      else {
        topRail.position.set(wall.At, height - 0.015, (a + b) / 2);
        topRail.rotation.y = Math.PI / 2;
      }
      topRail.castShadow = false;
      wallGroup.add(topRail);
    } else {
      const cap = new THREE.Mesh(
        new THREE.BoxGeometry(b - a, 0.022, thickness + 0.012),
        materials.wallTop,
      );
      if (wall.AlongX) cap.position.set((a + b) / 2, height - 0.011, wall.At);
      else {
        cap.position.set(wall.At, height - 0.011, (a + b) / 2);
        cap.rotation.y = Math.PI / 2;
      }
      wallGroup.add(cap);
    }
  }

  return group;
}

interface ClampedOpening extends PlanOpening {
  a: number;
  b: number;
}

function addOpeningDetails(
  group: THREE.Group,
  wall: PlanWall,
  o: ClampedOpening,
  wallHeight: number,
  materials: Materials,
  darkMainDoor: boolean,
  glassShell: boolean,
): void {
  const kind = (o.Kind || 'Door').toLowerCase();
  const isWindow = kind === 'window' || (o.Category || '').toLowerCase() === 'window';
  const isPassage = kind === 'passage';
  const thickness = Math.max(0.03, wall.Thickness || 0.08);
  const top = Math.min(o.Top, wallHeight);
  const sill = Math.min(o.Sill, top);
  if (top - sill < 0.05) return;

  if (isWindow) {
    const paneH = Math.max(0.02, top - sill - 0.04);
    const paneW = Math.max(0.02, o.b - o.a - 0.04);
    const frame = materials.frameBlue;
    const yy = sill + (top - sill) / 2;
    const depth = thickness + 0.03;

    // 官方窗是蓝紫细框 + 分格玻璃：先做外框，再做竖梃和一道横档。
    const bar = (
      w: number,
      h: number,
      x: number,
      y: number,
      deep = depth,
    ) => {
      const mesh = new THREE.Mesh(new THREE.BoxGeometry(w, h, deep), frame);
      if (wall.AlongX) mesh.position.set(x, y, wall.At);
      else {
        mesh.position.set(wall.At, y, x);
        mesh.rotation.y = Math.PI / 2;
      }
      mesh.castShadow = false;
      mesh.receiveShadow = false;
      group.add(mesh);
    };

    bar(0.036, top - sill, o.a + 0.018, yy);
    bar(0.036, top - sill, o.b - 0.018, yy);
    bar(o.b - o.a, 0.036, (o.a + o.b) / 2, sill + 0.018);
    bar(o.b - o.a, 0.036, (o.a + o.b) / 2, top - 0.018);

    const panes = Math.max(2, Math.round((o.b - o.a) / 0.72));
    for (let i = 1; i < panes; i += 1) {
      const x = o.a + ((o.b - o.a) * i) / panes;
      bar(0.02, paneH, x, yy, depth + 0.006);
    }
    bar(o.b - o.a - 0.06, 0.018, (o.a + o.b) / 2, sill + (top - sill) * 0.56, depth + 0.006);

    const pane = new THREE.Mesh(
      new THREE.PlaneGeometry(paneW, paneH),
      glassShell ? materials.windowGlass : materials.glassSoft,
    );
    if (wall.AlongX) pane.position.set((o.a + o.b) / 2, yy, wall.At);
    else {
      pane.position.set(wall.At, yy, (o.a + o.b) / 2);
      pane.rotation.y = Math.PI / 2;
    }
    group.add(pane);

    // 窗台是一块冷蓝薄板，和窗框连成一体。
    bar(o.b - o.a + 0.05, 0.02, (o.a + o.b) / 2, sill + 0.01, thickness + 0.06);
    return;
  }

  if (isPassage) return;

  // 门洞：奶油门套 + 门扇，主门保持深色。
  const leafW = o.b - o.a - 0.07;
  const leafH = top - sill - 0.05;
  if (leafW < 0.12 || leafH < 0.2) return;

  const category = (o.Category || '').toLowerCase();
  const isMain = category === 'maindoor' || (!category && o.Top >= 2.08);
  const doorColor = isMain && darkMainDoor ? '#252a3a' : '#ded3c4';
  const doorMat = materials.door(doorColor);
  const trim = isMain ? materials.frameBlue : materials.frameLight;

  for (const pos of [o.a + 0.015, o.b - 0.015]) {
    const post = new THREE.Mesh(
      new THREE.BoxGeometry(0.03, top - sill, thickness + 0.02),
      trim,
    );
    if (wall.AlongX) post.position.set(pos, sill + (top - sill) / 2, wall.At);
    else {
      post.position.set(wall.At, sill + (top - sill) / 2, pos);
      post.rotation.y = Math.PI / 2;
    }
    group.add(post);
  }
  const header = new THREE.Mesh(
    new THREE.BoxGeometry(o.b - o.a, 0.03, thickness + 0.02),
    trim,
  );
  if (wall.AlongX) header.position.set((o.a + o.b) / 2, top - 0.015, wall.At);
  else {
    header.position.set(wall.At, top - 0.015, (o.a + o.b) / 2);
    header.rotation.y = Math.PI / 2;
  }
  group.add(header);

  const hingeAtFrom = !o.HingeAtEnd;
  const hingePos = hingeAtFrom ? o.a : o.b;
  const dirSign = hingeAtFrom ? 1 : -1;
  const side = o.Side === -1 ? -1 : 1;

  const along = wall.AlongX
    ? new THREE.Vector3(dirSign, 0, 0)
    : new THREE.Vector3(0, 0, dirSign);
  const normal = wall.AlongX
    ? new THREE.Vector3(0, 0, side)
    : new THREE.Vector3(side, 0, 0);
  // 2.5D 的门基本是合上的：只开一道小缝，既能看出门洞，又不会在斜视角里
  // 伸出一块斜门扇挡住家具。
  const angle = THREE.MathUtils.degToRad(16);
  const target = along
    .clone()
    .multiplyScalar(Math.cos(angle))
    .add(normal.clone().multiplyScalar(Math.sin(angle)))
    .normalize();

  const pivot = new THREE.Group();
  pivot.position.set(
    wall.AlongX ? hingePos : wall.At,
    Math.max(0, o.Sill),
    wall.AlongX ? wall.At : hingePos,
  );
  pivot.rotation.y = Math.atan2(-target.z, target.x);

  const leaf = new THREE.Mesh(
    new THREE.BoxGeometry(leafW, leafH, 0.045),
    doorMat,
  );
  leaf.position.set(leafW / 2, leafH / 2, 0);
  leaf.castShadow = true;
  leaf.receiveShadow = true;
  pivot.add(leaf);

  const handle = new THREE.Mesh(
    new THREE.CylinderGeometry(0.016, 0.016, 0.14, 10),
    materials.metal,
  );
  handle.rotation.z = Math.PI / 2;
  handle.position.set(leafW - 0.11, leafH * 0.48, 0.045);
  handle.castShadow = false;
  pivot.add(handle);

  group.add(pivot);
}

export function buildBase(bounds: Bounds): THREE.Group {
  const group = new THREE.Group();
  group.name = 'base';
  const width = bounds.width + 0.2;
  const depth = bounds.depth + 0.2;

  // 官方模型没有可见底座：户型直接悬在深色背景的蓝紫柔光上。
  // 只保留一层很淡的接触阴影，避免模型和背景之间出现生硬黑边。
  const glow = new THREE.Mesh(
    new THREE.PlaneGeometry(width * 1.7, depth * 1.7),
    new THREE.MeshBasicMaterial({
      map: glowTexture(),
      transparent: true,
      opacity: 0.62,
      depthWrite: false,
      blending: THREE.AdditiveBlending,
    }),
  );
  glow.rotation.x = -Math.PI / 2;
  glow.position.set(bounds.centerX, -0.36, bounds.centerZ);
  group.add(glow);

  const shadow = new THREE.Mesh(
    new THREE.PlaneGeometry(width + 2, depth + 2),
    new THREE.ShadowMaterial({ opacity: 0.22 }),
  );
  shadow.rotation.x = -Math.PI / 2;
  shadow.position.set(bounds.centerX, -0.39, bounds.centerZ);
  shadow.receiveShadow = true;
  group.add(shadow);

  return group;
}

let cachedGlow: THREE.CanvasTexture | null = null;

function glowTexture(): THREE.CanvasTexture {
  if (cachedGlow) return cachedGlow;
  const size = 256;
  const canvas = document.createElement('canvas');
  canvas.width = size;
  canvas.height = size;
  const ctx = canvas.getContext('2d')!;
  const gradient = ctx.createRadialGradient(size / 2, size / 2, size * 0.05, size / 2, size / 2, size / 2);
  gradient.addColorStop(0, 'rgba(92, 132, 220, 0.55)');
  gradient.addColorStop(0.4, 'rgba(60, 88, 170, 0.28)');
  gradient.addColorStop(0.72, 'rgba(32, 48, 110, 0.1)');
  gradient.addColorStop(1, 'rgba(0, 0, 0, 0)');
  ctx.fillStyle = gradient;
  ctx.fillRect(0, 0, size, size);
  cachedGlow = new THREE.CanvasTexture(canvas);
  cachedGlow.colorSpace = THREE.SRGBColorSpace;
  return cachedGlow;
}

export interface LabelEntry {
  roomId: string;
  mesh: THREE.Sprite;
  texture: THREE.CanvasTexture;
}

export function buildRoomLabels(
  plan: PlanDocument,
  rooms: RoomVisual[],
  night: boolean,
): { group: THREE.Group; entries: LabelEntry[] } {
  const group = new THREE.Group();
  group.name = 'labels';
  const entries: LabelEntry[] = [];

  const add = (text: string, x: number, z: number, roomId: string, scale = 1) => {
    if (!text.trim()) return;
    const made = makeLabelMesh(text, night, scale);
    made.mesh.position.set(x, 0.045, z);
    group.add(made.mesh);
    entries.push({ roomId, mesh: made.mesh, texture: made.texture });
  };

  rooms.forEach((room) => {
    if (room.spec.ShowLabel === false) return;
    const hasOwn =
      typeof room.spec.LabelX === 'number' && typeof room.spec.LabelY === 'number';
    const x = hasOwn ? (room.spec.LabelX as number) : room.center.x;
    const z = hasOwn ? (room.spec.LabelY as number) : room.center.z;
    add(room.name, x, z, room.spec.Id, room.area > 24 ? 1.15 : 1);
  });

  for (const label of plan.RoomLabels || []) {
    if (!label.Text.trim()) continue;
    add(label.Text, label.X, label.Y, '', 0.95);
  }

  return { group, entries };
}

function makeLabelMesh(
  text: string,
  night: boolean,
  scale: number,
): { mesh: THREE.Sprite; texture: THREE.CanvasTexture } {
  const fontSize = 64;
  const pad = 28;
  const canvas = document.createElement('canvas');
  const measure = canvas.getContext('2d')!;
  const font = `600 ${fontSize}px "Segoe UI", "PingFang SC", "Microsoft YaHei UI", sans-serif`;
  measure.font = font;
  const textWidth = Math.ceil(measure.measureText(text).width);
  canvas.width = Math.max(96, textWidth + pad * 2);
  canvas.height = 112;
  const ctx = canvas.getContext('2d')!;
  ctx.font = font;
  ctx.textAlign = 'center';
  ctx.textBaseline = 'middle';
  ctx.fillStyle = night ? 'rgba(240,244,252,0.7)' : 'rgba(30,38,54,0.48)';
  ctx.fillText(text, canvas.width / 2, canvas.height / 2 + 2);

  const texture = new THREE.CanvasTexture(canvas);
  texture.colorSpace = THREE.SRGBColorSpace;
  texture.anisotropy = 4;

  const worldHeight = 0.34 * scale;
  const worldWidth = (worldHeight * canvas.width) / canvas.height;
  // 2.5D 的房间名是屏幕方向的正字，不是躺在地板上的斜字。
  // 用 Sprite 始终面向相机，转到任何角度都保持可读。
  const mesh = new THREE.Sprite(
    new THREE.SpriteMaterial({
      map: texture,
      transparent: true,
      depthWrite: false,
      depthTest: true,
      opacity: night ? 0.82 : 0.62,
    }),
  );
  mesh.scale.set(worldWidth, worldHeight, 1);
  mesh.renderOrder = 3;
  return { mesh, texture };
}
