import * as THREE from 'three';
import { RoundedBoxGeometry } from 'three/addons/geometries/RoundedBoxGeometry.js';
import type { Bounds, PlanDocument, PlanOpening, PlanPoint, PlanRoom, PlanWall } from './types';
import { BAY_DEPTH, resolveWindowStyle } from './types';
import { Materials } from './materials';

let warmPool: THREE.CanvasTexture | null = null;

/** 灯下暖光池：中心接近纯白、边缘全透明，叠在房间地面上做柔和的光晕。 */
function warmPoolTexture(): THREE.CanvasTexture {
  if (warmPool) return warmPool;
  const size = 256;
  const canvas = document.createElement('canvas');
  canvas.width = size;
  canvas.height = size;
  const ctx = canvas.getContext('2d')!;
  const g = ctx.createRadialGradient(size / 2, size / 2, 6, size / 2, size / 2, size * 0.52);
  g.addColorStop(0, 'rgba(255, 255, 255, 1)');
  g.addColorStop(0.42, 'rgba(255, 255, 255, 0.86)');
  g.addColorStop(0.75, 'rgba(255, 255, 255, 0.4)');
  g.addColorStop(1, 'rgba(255, 255, 255, 0)');
  ctx.fillStyle = g;
  ctx.fillRect(0, 0, size, size);
  warmPool = new THREE.CanvasTexture(canvas);
  warmPool.colorSpace = THREE.SRGBColorSpace;
  return warmPool;
}

export interface RoomVisual {  spec: PlanRoom;
  name: string;
  area: number;
  center: THREE.Vector3;
  bbox: THREE.Box3;
  floor: THREE.Mesh;
  overlay: THREE.Mesh;
  overlayMaterial: THREE.MeshBasicMaterial;
  /** 开灯时铺满整间房的暖沙色地面层，透明度由场景按灯态渐变。 */
  warmMaterial: THREE.MeshBasicMaterial;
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
): { group: THREE.Group; rooms: RoomVisual[] } {
  const group = new THREE.Group();
  group.name = 'floors';
  const rooms: RoomVisual[] = [];

  // 地板逐间铺，不再走「网格追外轮廓 → 整片三角化」。
  // 那套追边在房间拼成的大矩形（样板间、家具体验馆这种一整片）上会追出首尾交叉的环，
  // 三角化后是一块互相盖住的「蝴蝶结」，中间一大片地板直接缺掉。
  // 逐间铺：每间按自己的多边形独立三角化，相邻房间共享同一条边、同一材质同一高度，
  // 拼起来就是完整一块，不可能自交出洞。
  const sheetMat = materials.floor('#aab8c7', 'Wood');

  plan.Rooms.forEach((room, index) => {
    const name = roomDisplayName(room, index, plan.Rooms.length);
    const shape = shapeFromPolygon(room.Polygon);
    const geometry = new THREE.ShapeGeometry(shape, 6);
    geometry.rotateX(Math.PI / 2);
    const mesh = new THREE.Mesh(geometry, sheetMat);
    mesh.receiveShadow = true;
    mesh.name = 'floor-sheet';
    mesh.userData.roomId = room.Id;
    group.add(mesh);

    const overlayGeo = new THREE.ShapeGeometry(shape, 6);
    overlayGeo.rotateX(Math.PI / 2);
    // 暖光地面用一张中心亮、边缘散的贴图，开灯时才有灯下渐隐的光池，而不是整间糊成一块米粉。
    overlayGeo.computeBoundingBox();
    {
      const bb = overlayGeo.boundingBox!;
      const pos = overlayGeo.attributes.position;
      const spanX = Math.max(bb.max.x - bb.min.x, 0.001);
      const spanZ = Math.max(bb.max.z - bb.min.z, 0.001);
      const uv = new Float32Array(pos.count * 2);
      for (let i = 0; i < pos.count; i++) {
        uv[i * 2] = (pos.getX(i) - bb.min.x) / spanX;
        uv[i * 2 + 1] = (pos.getZ(i) - bb.min.z) / spanZ;
      }
      overlayGeo.setAttribute('uv', new THREE.BufferAttribute(uv, 2));
    }

    // 开灯暖地面：参考图里亮灯房间整间地板变成暖沙色，而不是灯下一小块光斑。
    const warmMaterial = new THREE.MeshBasicMaterial({
      color: 0xecc79a,
      map: warmPoolTexture(),
      transparent: true,
      opacity: 0,
      depthWrite: false,
      side: THREE.DoubleSide,
    });
    warmMaterial.userData.target = 0;
    const warm = new THREE.Mesh(overlayGeo.clone(), warmMaterial);
    warm.position.y = 0.006;
    warm.renderOrder = 1;
    group.add(warm);

    const overlayMaterial = new THREE.MeshBasicMaterial({
      color: 0x5f88d8,
      transparent: true,
      opacity: 0,
      depthWrite: false,
      side: THREE.DoubleSide,
    });
    const overlay = new THREE.Mesh(overlayGeo, overlayMaterial);
    overlay.position.y = 0.01;
    overlay.renderOrder = 2;
    overlay.userData.roomId = room.Id;
    group.add(overlay);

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
      warmMaterial,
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
  // 室内隔墙则是奶油实墙，不能像平面预览那样整屋全透明。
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
    // 浅色版和暗色版都是玻璃盒：内外墙统一用半透明白玻璃，
    // 靠白色顶线、墙端细柱和窗格来交代边界。
    const isGlass = glassShell;
    const bodyMat = isGlass
      ? (outer ? materials.wallGlass : materials.wallGlassInner)
      : materials.wallSolid;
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

    // 实墙顶上还要压一层和墙同宽的顶板：墙体先收掉这 2.2cm，
    // 顶板才顶在最高处、侧面和墙面共面，不会在墙外多出一圈薄檐。
    const CAP_H = 0.022;
    const bodyTop = isGlass ? height : Math.max(0, height - CAP_H);

    const addSegment = (from: number, to: number, y0: number, y1: number) => {
      const h = Math.min(y1, bodyTop) - y0;
      if (h < 0.012 || to - from < 0.012) return;
      // 平面预览的玻璃墙是一层没有厚度的面。用薄盒会在每个墙端露出白色侧面，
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
      // 环境光/天光用阴影；房间灯的亮度另外用「房间光贴图」算，这里不必让玻璃挡光。
      mesh.castShadow = !isGlass;
      mesh.receiveShadow = !isGlass;
      wallGroup.add(mesh);
    };

    let cursor = a;
    for (const o of openings) {
      if (o.a > cursor) addSegment(cursor, o.a, 0, height);
      const sill = Math.max(0, Math.min(o.Sill, height));
      const top = Math.max(sill, Math.min(o.Top, height));
      // 剖切墙比门洞还矮时，门扇会被压到墙顶、顶满整面墙，看着像一截矮墙。
      // 这种时候给门留一段「门头」，门扇缩到墙顶以下；墙够高时门洞按原样走。
      const isDoor = (o.Kind || 'Door').toLowerCase() === 'door';
      const doorHead = isDoor && top >= height - 0.002
        ? Math.min(0.18, Math.max(0.06, height * 0.18))
        : 0;
      const doorTop = Math.max(sill + 0.2, top - doorHead);
      if (sill > 0.015) addSegment(o.a, o.b, 0, sill);
      if (doorTop < height - 0.015) addSegment(o.a, o.b, doorTop, height);
      addOpeningDetails(wallGroup, plan, wall, o, height, materials, darkMainDoor, isGlass, bodyMat, doorTop);
      cursor = Math.max(cursor, o.b);
    }
    if (cursor < b) addSegment(cursor, b, 0, height);

    // 所有墙顶压同一条高光收边：内外墙、玻璃墙与实墙亮度完全一致。
    // 2cm 见方的细条就够，再宽就从「线」变成一条白带了。
    // 抬高 1.5mm 压在实墙顶板之上，两个顶面不同面，才不会闪。
    const railY = height - 0.01 + 0.0015;
    const topRail = new THREE.Mesh(
      new THREE.BoxGeometry(b - a, 0.02, 0.02),
      materials.railTop,
    );
    if (wall.AlongX) topRail.position.set((a + b) / 2, railY, wall.At);
    else {
      topRail.position.set(wall.At, railY, (a + b) / 2);
      topRail.rotation.y = Math.PI / 2;
    }
    topRail.castShadow = false;
    wallGroup.add(topRail);

    if (isGlass) {
      // 交汇处只留一丝极淡的竖向提示，不再描成白线。
      if (outer) {
        for (const pos of [a + 0.003, b - 0.003]) {
          const post = new THREE.Mesh(
            new THREE.BoxGeometry(0.006, height, 0.01),
            materials.rail,
          );
          if (wall.AlongX) post.position.set(pos, height / 2, wall.At);
          else {
            post.position.set(wall.At, height / 2, pos);
            post.rotation.y = Math.PI / 2;
          }
          post.castShadow = false;
          wallGroup.add(post);
        }
      }
    } else {
      // 压顶和墙同宽（不再 +0.012 外挑），顶面就是墙顶，侧面顺着墙面往下走。
      const cap = new THREE.Mesh(
        new THREE.BoxGeometry(b - a, CAP_H, thickness),
        materials.wallTop,
      );
      if (wall.AlongX) cap.position.set((a + b) / 2, height - CAP_H / 2, wall.At);
      else {
        cap.position.set(wall.At, height - CAP_H / 2, (a + b) / 2);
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
  plan: PlanDocument,
  wall: PlanWall,
  o: ClampedOpening,
  wallHeight: number,
  materials: Materials,
  darkMainDoor: boolean,
  glassShell: boolean,
  bodyMat: THREE.Material,
  doorTop: number,
): void {
  const kind = (o.Kind || 'Door').toLowerCase();
  const isWindow = kind === 'window' || (o.Category || '').toLowerCase() === 'window';
  const isPassage = kind === 'passage';
  const thickness = Math.max(0.03, wall.Thickness || 0.08);
  const top = Math.min(o.Top, wallHeight);
  const sill = Math.min(o.Sill, top);
  if (top - sill < 0.05) return;

  if (isWindow) {
    const style = resolveWindowStyle(o);
    if (style === 'Bay') {
      addBayWindow(group, plan, wall, o, sill, top, thickness, materials);
      return;
    }

    // 极简窄边框：外框和中梃都收细，只留一道中竖梃把窗分成两列。
    // 材质换成极淡的窗框专用料，整扇窗只隐约可见。
    const frameW = 0.012;
    const mullionW = 0.008;
    const paneH = Math.max(0.02, top - sill - frameW * 2);
    const paneW = Math.max(0.02, o.b - o.a - frameW * 2);
    const frame = materials.frameWindow;
    const yy = sill + (top - sill) / 2;
    // 玻璃墙本身没有厚度，窗框不能按墙厚做深，否则两面向外各鼓出一截。
    const depth = glassShell ? 0.02 : thickness + 0.012;

    // 整扇窗单独成组：挂上窗帘后按组隐藏，没帘的窗才保留淡轮廓。
    // 隐藏时要把洞口的尺寸和墙料一并记下来，帘子那侧才知道用什么把洞补平。
    const win = new THREE.Group();
    win.userData.windowOpening = { a: o.a, b: o.b, sill, top, body: bodyMat };
    group.add(win);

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
      win.add(mesh);
    };

    bar(frameW, top - sill, o.a + frameW / 2, yy);
    bar(frameW, top - sill, o.b - frameW / 2, yy);
    bar(o.b - o.a, frameW, (o.a + o.b) / 2, sill + frameW / 2);
    bar(o.b - o.a, frameW, (o.a + o.b) / 2, top - frameW / 2);

    // 两列：中间一根细竖梃，不再加横档和百叶。
    bar(mullionW, paneH, (o.a + o.b) / 2, yy, depth + 0.004);

    const pane = new THREE.Mesh(
      new THREE.PlaneGeometry(paneW, paneH),
      materials.windowGlass,
    );
    if (wall.AlongX) pane.position.set((o.a + o.b) / 2, yy, wall.At);
    else {
      pane.position.set(wall.At, yy, (o.a + o.b) / 2);
      pane.rotation.y = Math.PI / 2;
    }
    win.add(pane);

    // 窗台压到最薄，和窄框连成一条干净的边。
    bar(o.b - o.a, 0.012, (o.a + o.b) / 2, sill + 0.006, depth + 0.02);
    return;
  }

  if (isPassage) return;

  // 门洞：不要门套，只留一扇门扇，四周留一条细缝。
  const leafGap = 0.002;
  const leafBottomGap = 0.004;
  const leafTopGap = 0.003;
  const leafW = o.b - o.a - leafGap * 2;
  const leafH = doorTop - sill - leafBottomGap - leafTopGap;
  // 门扇比墙薄得多（4 cm 左右），嵌在墙厚中间，不再和墙一样厚重。
  const leafThickness = Math.min(thickness, 0.04);
  if (leafW < 0.12 || leafH < 0.2) return;

  const category = (o.Category || '').toLowerCase();
  const isMain = category === 'maindoor' || (!category && o.Top >= 2.08);
  // 门扇颜色跟着每扇门自己的 Tone 走（白 / 黑 / 棕 / 灰）；老方案没写 Tone 时，
  // 黑色大门沿用 DarkMainDoor，其余和门白同色
  const tone = (o.Tone || '').toLowerCase();
  const doorColor = tone === 'black' ? '#1b1f25'
    : tone === 'brown' ? '#c8a388'
      : tone === 'gray' ? '#9aa0a8'
        : tone === 'white' ? '#e8edf3'
          : isMain && darkMainDoor ? '#1b1f25' : '#e8edf3';
  const doorMat = materials.door(doorColor);

  // 门洞补墙：关掉「显示门」时把洞口填成一段墙，视觉上就是一道完整的墙
  const fillerH = doorTop - sill;
  const filler = new THREE.Mesh(
    glassShell
      ? new THREE.PlaneGeometry(o.b - o.a, fillerH)
      : new THREE.BoxGeometry(o.b - o.a, fillerH, thickness),
    bodyMat,
  );
  if (wall.AlongX) filler.position.set((o.a + o.b) / 2, sill + fillerH / 2, wall.At);
  else {
    filler.position.set(wall.At, sill + fillerH / 2, (o.a + o.b) / 2);
    filler.rotation.y = Math.PI / 2;
  }
  filler.castShadow = !glassShell;
  filler.receiveShadow = !glassShell;
  filler.visible = false;
  filler.userData.doorFiller = true;
  group.add(filler);

  const hingeAtFrom = !o.HingeAtEnd;
  const hingeInset = leafGap;
  const hingePos = hingeAtFrom ? o.a + hingeInset : o.b - hingeInset;
  const dirSign = hingeAtFrom ? 1 : -1;
  const side = o.Side === -1 ? -1 : 1;

  const along = wall.AlongX
    ? new THREE.Vector3(dirSign, 0, 0)
    : new THREE.Vector3(0, 0, dirSign);
  const normal = wall.AlongX
    ? new THREE.Vector3(0, 0, side)
    : new THREE.Vector3(side, 0, 0);
  // 门扇默认合上，和门套齐平：斜视角下不会再有一块斜门扇伸出来挡家具、挡视线。
  const angle = 0;
  const target = along
    .clone()
    .multiplyScalar(Math.cos(angle))
    .add(normal.clone().multiplyScalar(Math.sin(angle)))
    .normalize();

  const pivot = new THREE.Group();
  pivot.userData.doorLeaf = true;   // 供「显示门」开关整组隐藏
  pivot.position.set(
    wall.AlongX ? hingePos : wall.At,
    Math.max(0, o.Sill) + leafBottomGap,
    wall.AlongX ? wall.At : hingePos,
  );
  pivot.rotation.y = Math.atan2(-target.z, target.x);

  const leaf = new THREE.Mesh(
    new THREE.BoxGeometry(leafW, leafH, leafThickness),
    doorMat,
  );
  leaf.position.set(leafW / 2, leafH / 2, 0);
  leaf.castShadow = true;
  leaf.receiveShadow = true;
  pivot.add(leaf);

  // 门扇两面各贴一只把手。
  for (const side of [1, -1]) {
    const handle = new THREE.Mesh(
      new THREE.CylinderGeometry(0.014, 0.014, 0.12, 10),
      materials.metal,
    );
    handle.rotation.z = Math.PI / 2;
    handle.position.set(leafW - 0.07, leafH * 0.47, side * (leafThickness / 2 + 0.008));
    handle.castShadow = false;
    pivot.add(handle);
  }

  group.add(pivot);
}

/**
 * 飘窗：窗台往墙外挑出一段，三面玻璃；台板和顶板从墙中线一直挑到最外侧。
 * 窗框留得和普通窗一样细，整扇窗只隐隐约约一道边。
 */
function addBayWindow(
  group: THREE.Group,
  plan: PlanDocument,
  wall: PlanWall,
  o: ClampedOpening,
  sill: number,
  top: number,
  thickness: number,
  materials: Materials,
): void {
  const height = top - sill;
  if (height < 0.08) return;

  const sign = bayOutwardSign(plan, wall, (o.a + o.b) / 2);
  const depth = BAY_DEPTH;
  const frameW = 0.012;
  const mullionW = 0.008;
  const along = (o.a + o.b) / 2;
  const yy = sill + height / 2;

  const place = (mesh: THREE.Mesh, a: number, y: number, out: number, crosswise = false) => {
    // crosswise：构件长度沿墙法线（飘窗两侧的玻璃和台板端），要绕开墙向转一次
    if (wall.AlongX) {
      mesh.position.set(a, y, wall.At + sign * out);
      if (crosswise) mesh.rotation.y = Math.PI / 2;
    } else {
      mesh.position.set(wall.At + sign * out, y, a);
      if (!crosswise) mesh.rotation.y = Math.PI / 2;
    }
    mesh.castShadow = false;
    mesh.receiveShadow = false;
    group.add(mesh);
  };

  // 台板 / 顶板：从墙中线挑到最外侧，窗台和窗顶各压一块
  const slabLen = depth + thickness / 2;
  const slabOut = depth / 2 - thickness / 4;
  for (const y of [sill - 0.025, top + 0.025]) {
    const slab = new THREE.Mesh(
      new THREE.BoxGeometry(o.b - o.a + 0.04, 0.05, slabLen),
      materials.wallTop,
    );
    place(slab, along, y, slabOut);
  }

  // 正面玻璃 + 细框：和普通窗一样只留一道中竖梃
  const paneW = Math.max(0.02, o.b - o.a - frameW * 2);
  const paneH = Math.max(0.02, height - frameW * 2);
  const front = new THREE.Mesh(new THREE.PlaneGeometry(paneW, paneH), materials.windowGlass);
  place(front, along, yy, depth);

  const bar = (w: number, h: number, a: number, y: number, out: number, deep: number) => {
    const mesh = new THREE.Mesh(new THREE.BoxGeometry(w, h, deep), materials.frameWindow);
    place(mesh, a, y, out);
  };
  bar(frameW, height, o.a + frameW / 2, yy, depth, 0.02);
  bar(frameW, height, o.b - frameW / 2, yy, depth, 0.02);
  bar(o.b - o.a, frameW, along, sill + frameW / 2, depth, 0.02);
  bar(o.b - o.a, frameW, along, top - frameW / 2, depth, 0.02);
  bar(mullionW, paneH, along, yy, depth, 0.024);

  // 两侧玻璃：从墙外面一直接到正面，角落由正面的竖框收口
  const sideLen = Math.max(0.04, depth - thickness / 2);
  const sideMid = (depth + thickness / 2) / 2;
  for (const a of [o.a + 0.004, o.b - 0.004]) {
    const pane = new THREE.Mesh(new THREE.PlaneGeometry(sideLen, paneH), materials.windowGlass);
    place(pane, a, yy, sideMid, true);
  }
}

/** 飘窗往哪一侧挑：墙两侧哪边是屋里，就往另一边挑；都算不清时朝远离户型中心的一侧。 */
function bayOutwardSign(plan: PlanDocument, wall: PlanWall, mid: number): 1 | -1 {
  const probe = 0.25;
  const alongX = wall.AlongX;
  const posInside = insideRooms(plan, alongX ? mid : wall.At + probe, alongX ? wall.At + probe : mid);
  const negInside = insideRooms(plan, alongX ? mid : wall.At - probe, alongX ? wall.At - probe : mid);
  if (posInside !== negInside) return posInside ? -1 : 1;

  const bounds = computeBounds(plan);
  return alongX
    ? (wall.At >= bounds.centerZ ? 1 : -1)
    : (wall.At >= bounds.centerX ? 1 : -1);
}

function insideRooms(plan: PlanDocument, x: number, z: number): boolean {
  return plan.Rooms.some(
    (room) => room.Polygon.length >= 3 && pointInPolygon(room.Polygon, x, z),
  );
}

const FOOTPRINT_CELL = 0.02;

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

/** 方形膨胀：横向、纵向各扫一遍，等价于把并集轮廓往外推 radius 格。 */
function dilateMask(mask: Uint8Array, nx: number, ny: number, radius: number): Uint8Array {
  if (radius <= 0) return mask;
  const pass = new Uint8Array(nx * ny);
  const prefix = new Int32Array(Math.max(nx, ny) + 1);

  for (let j = 0; j < ny; j += 1) {
    const row = j * nx;
    prefix[0] = 0;
    for (let i = 0; i < nx; i += 1) prefix[i + 1] = prefix[i] + (mask[row + i] ? 1 : 0);
    for (let i = 0; i < nx; i += 1) {
      const lo = Math.max(0, i - radius);
      const hi = Math.min(nx, i + radius + 1);
      if (prefix[hi] - prefix[lo] > 0) pass[row + i] = 1;
    }
  }

  const out = new Uint8Array(nx * ny);
  for (let i = 0; i < nx; i += 1) {
    prefix[0] = 0;
    for (let j = 0; j < ny; j += 1) prefix[j + 1] = prefix[j] + (pass[j * nx + i] ? 1 : 0);
    for (let j = 0; j < ny; j += 1) {
      const lo = Math.max(0, j - radius);
      const hi = Math.min(ny, j + radius + 1);
      if (prefix[hi] - prefix[lo] > 0) out[j * nx + i] = 1;
    }
  }
  return out;
}

/** 方形收缩：窗口内全都在楼板里才保留，用来把膨胀出来的临时边收回去。 */
function erodeMask(mask: Uint8Array, nx: number, ny: number, radius: number): Uint8Array {
  if (radius <= 0) return mask;
  const pass = new Uint8Array(nx * ny);
  const prefix = new Int32Array(Math.max(nx, ny) + 1);

  for (let j = 0; j < ny; j += 1) {
    const row = j * nx;
    prefix[0] = 0;
    for (let i = 0; i < nx; i += 1) prefix[i + 1] = prefix[i] + (mask[row + i] ? 1 : 0);
    for (let i = 0; i < nx; i += 1) {
      const lo = Math.max(0, i - radius);
      const hi = Math.min(nx, i + radius + 1);
      if (prefix[hi] - prefix[lo] === hi - lo) pass[row + i] = 1;
    }
  }

  const out = new Uint8Array(nx * ny);
  for (let i = 0; i < nx; i += 1) {
    prefix[0] = 0;
    for (let j = 0; j < ny; j += 1) prefix[j + 1] = prefix[j] + (pass[j * nx + i] ? 1 : 0);
    for (let j = 0; j < ny; j += 1) {
      const lo = Math.max(0, j - radius);
      const hi = Math.min(ny, j + radius + 1);
      if (prefix[hi] - prefix[lo] === hi - lo) out[j * nx + i] = 1;
    }
  }
  return out;
}

/**
 * 玻璃墙在 3D 里只是一张没有厚度的面。楼板只在真有房间贴着的那一侧铺半个墙厚，
 * 把房间地面之间的小缝接上；只要有一截外侧是屋外/空洞（哪怕只有墙端一小段），
 * 这一侧就收在墙线上——不然墙根外面会冒出几厘米的小舌头。
 */
function glassPlateSides(plan: PlanDocument, wall: PlanWall, half: number): number[] {
  const from = Math.min(wall.From, wall.To);
  const to = Math.max(wall.From, wall.To);
  const sides: number[] = [];
  for (const side of [-1, 1]) {
    let inside = true;
    for (const f of [0.03, 0.25, 0.5, 0.75, 0.97]) {
      const along = from + (to - from) * f;
      const at = wall.At + side * (half + 0.06);
      const x = wall.AlongX ? along : at;
      const y = wall.AlongX ? at : along;
      const hit = plan.Rooms.some(
        (room) => room.Polygon.length >= 3 && pointInPolygon(room.Polygon, x, y),
      );
      if (!hit) {
        inside = false;
        break;
      }
    }
    if (inside) sides.push(side);
  }
  return sides;
}

/** 把各房间多边形并成一块整片楼板轮廓：房间之间被内墙隔开的小缝也一起填上，
 *  免得底板在墙根断成一条条拼板。
 *
 *  【已停用】这块输出在一整片大矩形（样板间、家具体验馆）上会追出首尾交叉的环，
 *  三角化后地板中间缺一大块。地板与楼板现在都改成逐间铺，不要再接回调用处。 */
function footprintLoops(plan: PlanDocument): PlanPoint[][] {
  const polys = plan.Rooms.map((room) => room.Polygon).filter((poly) => poly.length >= 3);
  if (!polys.length) return [];
  // 没有墙就定不出外轮廓：网格追边在无墙场景会追出首尾交叉的环，
  // 三角化后就是一块互相盖住的「蝴蝶结」地板。这种情况直接交给调用方逐间铺，
  // 每间按自己的多边形三角化，相邻房间严丝合缝也不会自交。
  if (!plan.Walls.length) return [];

  const cell = FOOTPRINT_CELL;
  let minX = Infinity;
  let minY = Infinity;
  let maxX = -Infinity;
  let maxY = -Infinity;
  for (const poly of polys) {
    for (const p of poly) {
      if (p.X < minX) minX = p.X;
      if (p.X > maxX) maxX = p.X;
      if (p.Y < minY) minY = p.Y;
      if (p.Y > maxY) maxY = p.Y;
    }
  }
  const wallRects: Array<{ x0: number; x1: number; y0: number; y1: number }> = [];
  for (const wall of plan.Walls) {
    const half = Math.max(0.03, wall.Thickness || 0.08) / 2;
    const from = Math.min(wall.From, wall.To);
    const to = Math.max(wall.From, wall.To);
    const glass = (wall.Material || 'Glass') !== 'Solid';
    for (const side of glass ? glassPlateSides(plan, wall, half) : [-1, 1]) {
      const a = Math.min(wall.At, wall.At + side * half);
      const b = Math.max(wall.At, wall.At + side * half);
      if (b - a < 1e-6) continue;
      wallRects.push(
        wall.AlongX ? { x0: from, x1: to, y0: a, y1: b } : { x0: a, x1: b, y0: from, y1: to },
      );
    }
    // 楼板外沿只认真实墙面：玻璃墙没有厚度，实墙到墙面为止。
    const reach = glass ? 0 : half;
    if (wall.AlongX) {
      minX = Math.min(minX, from);
      maxX = Math.max(maxX, to);
      minY = Math.min(minY, wall.At - reach);
      maxY = Math.max(maxY, wall.At + reach);
    } else {
      minX = Math.min(minX, wall.At - reach);
      maxX = Math.max(maxX, wall.At + reach);
      minY = Math.min(minY, from);
      maxY = Math.max(maxY, to);
    }
  }
  minX -= cell * 3;
  minY -= cell * 3;
  maxX += cell * 3;
  maxY += cell * 3;

  const nx = Math.max(1, Math.ceil((maxX - minX) / cell));
  const ny = Math.max(1, Math.ceil((maxY - minY) / cell));
  const raw = new Uint8Array(nx * ny);
  for (let j = 0; j < ny; j += 1) {
    const y = minY + (j + 0.5) * cell;
    for (let i = 0; i < nx; i += 1) {
      const x = minX + (i + 0.5) * cell;
      let hit = false;
      for (const poly of polys) {
        if (pointInPolygon(poly, x, y)) {
          hit = true;
          break;
        }
      }
      if (!hit) {
        for (const r of wallRects) {
          if (x >= r.x0 && x <= r.x1 && y >= r.y0 && y <= r.y1) {
            hit = true;
            break;
          }
        }
      }
      if (hit) raw[j * nx + i] = 1;
    }
  }

  // 闭运算：先把房间之间几厘米的缝胀上，再按原尺寸缩回来。
  // 楼板连成一整片、墙根不再漏缝，外沿仍然停在墙体外侧，不会往房子外面多出一圈。
  const close = 2;
  const mask = erodeMask(dilateMask(raw, nx, ny, close), nx, ny, close);

  // 把内外交界的格子边收集成一段段线，再首尾相接成闭合轮廓
  const xAt = (i: number) => minX + i * cell;
  const yAt = (j: number) => minY + j * cell;
  const edges: Array<[number, number, number, number]> = [];
  const byPoint = new Map<string, number[]>();
  const key = (x: number, y: number) => `${Math.round(x * 1000)}:${Math.round(y * 1000)}`;
  const addEdge = (ax: number, ay: number, bx: number, by: number) => {
    const id = edges.length;
    edges.push([ax, ay, bx, by]);
    const ka = key(ax, ay);
    const kb = key(bx, by);
    const la = byPoint.get(ka);
    if (la) la.push(id);
    else byPoint.set(ka, [id]);
    const lb = byPoint.get(kb);
    if (lb) lb.push(id);
    else byPoint.set(kb, [id]);
  };

  for (let j = 0; j < ny; j += 1) {
    for (let i = 0; i < nx; i += 1) {
      if (!mask[j * nx + i]) continue;
      if (i === 0 || !mask[j * nx + i - 1]) addEdge(xAt(i), yAt(j), xAt(i), yAt(j + 1));
      if (i === nx - 1 || !mask[j * nx + i + 1]) addEdge(xAt(i + 1), yAt(j), xAt(i + 1), yAt(j + 1));
      if (j === 0 || !mask[(j - 1) * nx + i]) addEdge(xAt(i), yAt(j), xAt(i + 1), yAt(j));
      if (j === ny - 1 || !mask[(j + 1) * nx + i]) addEdge(xAt(i), yAt(j + 1), xAt(i + 1), yAt(j + 1));
    }
  }

  const used = new Uint8Array(edges.length);
  const loops: PlanPoint[][] = [];
  for (let s = 0; s < edges.length; s += 1) {
    if (used[s]) continue;
    used[s] = 1;
    const [ax, ay, bx, by] = edges[s];
    const loop: PlanPoint[] = [
      { X: ax, Y: ay },
      { X: bx, Y: by },
    ];
    let tx = bx;
    let ty = by;
    let closed = false;
    for (let guard = 0; guard < edges.length + 4; guard += 1) {
      const ids = byPoint.get(key(tx, ty)) || [];
      let nextId = -1;
      for (const id of ids) {
        if (!used[id]) {
          nextId = id;
          break;
        }
      }
      if (nextId < 0) break;
      used[nextId] = 1;
      const [cx, cy, dx, dy] = edges[nextId];
      const fromStart = Math.abs(cx - tx) < 1e-6 && Math.abs(cy - ty) < 1e-6;
      tx = fromStart ? dx : cx;
      ty = fromStart ? dy : cy;
      if (Math.abs(tx - loop[0].X) < 1e-6 && Math.abs(ty - loop[0].Y) < 1e-6) {
        closed = true;
        break;
      }
      loop.push({ X: tx, Y: ty });
    }
    if (closed && loop.length >= 4) loops.push(loop);
  }
  return loops;
}

function douglasPeucker(points: PlanPoint[], tolerance: number): PlanPoint[] {
  if (points.length <= 2) return points;
  const keep = new Uint8Array(points.length);
  keep[0] = 1;
  keep[points.length - 1] = 1;
  const stack: Array<[number, number]> = [[0, points.length - 1]];
  while (stack.length) {
    const [start, end] = stack.pop()!;
    const a = points[start];
    const b = points[end];
    const dx = b.X - a.X;
    const dy = b.Y - a.Y;
    const len = Math.hypot(dx, dy) || 1;
    let maxDist = 0;
    let index = -1;
    for (let i = start + 1; i < end; i += 1) {
      const p = points[i];
      const dist = Math.abs(dy * p.X - dx * p.Y + b.X * a.Y - b.Y * a.X) / len;
      if (dist > maxDist) {
        maxDist = dist;
        index = i;
      }
    }
    if (index >= 0 && maxDist > tolerance) {
      keep[index] = 1;
      stack.push([start, index], [index, end]);
    }
  }
  return points.filter((_, i) => keep[i] === 1);
}

/** 网格追出来的轮廓带 2cm 台阶，先删共线点、再用极小的容差磨掉锯齿。 */
function simplifyLoop(points: PlanPoint[]): PlanPoint[] {
  const compact: PlanPoint[] = [];
  for (const p of points) {
    const last = compact[compact.length - 1];
    if (last && Math.abs(last.X - p.X) < 1e-6 && Math.abs(last.Y - p.Y) < 1e-6) continue;
    compact.push(p);
  }
  const n = compact.length;
  if (n < 4) return compact;
  const cleaned: PlanPoint[] = [];
  for (let i = 0; i < n; i += 1) {
    const prev = compact[(i - 1 + n) % n];
    const cur = compact[i];
    const next = compact[(i + 1) % n];
    const cross =
      (cur.X - prev.X) * (next.Y - cur.Y) - (cur.Y - prev.Y) * (next.X - cur.X);
    if (Math.abs(cross) > 1e-9) cleaned.push(cur);
  }
  return douglasPeucker(cleaned.length >= 3 ? cleaned : compact, 0.035);
}

/**
 * 网格追出来的外沿带着 2cm 的格子步进，楼板会随机地多出半格到一格。
 * 这里把每个拐点吸附回真实的房间边线 / 墙面线，轮廓才能和墙根严丝合缝。
 */
function snapLoopToPlan(loop: PlanPoint[], plan: PlanDocument): PlanPoint[] {
  const xs: number[] = [];
  const ys: number[] = [];
  for (const room of plan.Rooms) {
    const n = room.Polygon.length;
    for (let i = 0; i < n; i += 1) {
      const a = room.Polygon[i];
      const b = room.Polygon[(i + 1) % n];
      if (Math.abs(a.X - b.X) < 1e-6) xs.push(a.X);
      if (Math.abs(a.Y - b.Y) < 1e-6) ys.push(a.Y);
    }
  }
  for (const wall of plan.Walls) {
    const glass = (wall.Material || 'Glass') !== 'Solid';
    const half = Math.max(0.03, wall.Thickness || 0.08) / 2;
    const faces = glass ? [wall.At] : [wall.At - half, wall.At + half];
    for (const f of faces) {
      if (wall.AlongX) ys.push(f);
      else xs.push(f);
    }
  }

  const snap = (v: number, list: number[]) => {
    let best = v;
    let gap = 0.026;
    for (const c of list) {
      const d = Math.abs(v - c);
      if (d < gap) {
        gap = d;
        best = c;
      }
    }
    return best;
  };

  return loop.map((p) => ({ X: snap(p.X, xs), Y: snap(p.Y, ys) }));
}

function tightBounds(plan: PlanDocument): Bounds | null {
  let minX = Infinity;
  let minY = Infinity;
  let maxX = -Infinity;
  let maxY = -Infinity;
  const visit = (x: number, y: number) => {
    if (x < minX) minX = x;
    if (x > maxX) maxX = x;
    if (y < minY) minY = y;
    if (y > maxY) maxY = y;
  };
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
  for (const room of plan.Rooms) for (const p of room.Polygon) visit(p.X, p.Y);
  if (!Number.isFinite(minX)) {
    for (const f of plan.Furniture) {
      visit(f.X, f.Y);
      visit(f.X + f.W, f.Y + f.D);
    }
  }
  if (!Number.isFinite(minX)) return null;
  return {
    minX,
    maxX,
    minY,
    maxY,
    centerX: (minX + maxX) / 2,
    centerZ: (minY + maxY) / 2,
    width: Math.max(0.5, maxX - minX),
    depth: Math.max(0.5, maxY - minY),
  };
}

/** 房子底板顶面高度：3D Home 的“地面”以这块板为准，雨雪落点与积雪都对齐这里。 */
export const BASE_PLATE_TOP_Y = -0.02;

export function buildBase(
  plan: PlanDocument,
  bounds: Bounds,
  materials: Materials,
): THREE.Group {
  const group = new THREE.Group();
  group.name = 'base';

  const plateTop = BASE_PLATE_TOP_Y;
  const plateDepth = 0.16;

  if (plan.Rooms.length) {
    // 楼板跟着房间走：每间按自己的多边形挤一块厚板，和地板用同一套边界。
    // 不再用「网格追外轮廓」——那套在一整片矩形上会追出交叉的环，板子缺一大块。
    // 相邻房间同材质同高度，拼起来就是完整一块；墙压在房间边上，不会露出台阶。
    for (const room of plan.Rooms) {
      const geometry = new THREE.ExtrudeGeometry(shapeFromPolygon(room.Polygon), {
        depth: plateDepth,
        bevelEnabled: false,
        curveSegments: 5,
      });
      geometry.rotateX(Math.PI / 2);
      const plate = new THREE.Mesh(geometry, materials.base);
      plate.position.y = plateTop;
      plate.receiveShadow = true;
      plate.castShadow = true;
      group.add(plate);
    }
  } else {
    // 还没画房间时退回一块矩形楼板，只铺到墙 / 家具的实际外沿
    const tight = tightBounds(plan) ?? { ...bounds };
    const plate = new THREE.Mesh(
      new RoundedBoxGeometry(tight.width, plateDepth, tight.depth, 4, 0.12),
      materials.base,
    );
    plate.position.set(tight.centerX, plateTop - plateDepth / 2, tight.centerZ);
    plate.receiveShadow = true;
    plate.castShadow = true;
    group.add(plate);
  }

  const glow = new THREE.Mesh(
    new THREE.PlaneGeometry(bounds.width * 1.7, bounds.depth * 1.7),
    new THREE.MeshBasicMaterial({
      map: glowTexture(),
      transparent: true,
      opacity: 0.38,
      depthWrite: false,
      blending: THREE.AdditiveBlending,
    }),
  );
  glow.rotation.x = -Math.PI / 2;
  glow.position.set(bounds.centerX, -0.31, bounds.centerZ);
  group.add(glow);
  group.userData.glow = glow;

  // 房子外面不投阴影：模型是悬浮的玻璃盒子，地面上出现一片影子反而假。
  // 室内的阴影仍然落在地板/家具上（它们各自 receiveShadow）。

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
  /** 与左侧房间列表一致的标识：有房间 Id 用 Id，纯文字标签用 label:序号。 */
  key: string;
  /** 标签上的房间名：悬停提示直接复用这份文字。 */
  name: string;
  /** 标签落点：没有房间包围盒的开放空间靠这个坐标聚焦。 */
  x: number;
  z: number;
  mesh: THREE.Sprite;
  texture: THREE.CanvasTexture;
  /** 面积档位：大房间的字略大一点，和平面图一致。 */
  scale: number;
  /** 悬停 / 选中时的放大过渡值，0–1。 */
  hover: number;
}

export function buildRoomLabels(
  plan: PlanDocument,
  rooms: RoomVisual[],
  night: boolean,
  /** 房间名离地高度：抬高到家具上方，避免被床、柜子挡住。 */
  height = 0.045,
): { group: THREE.Group; entries: LabelEntry[] } {
  const group = new THREE.Group();
  group.name = 'labels';
  const entries: LabelEntry[] = [];

  const add = (text: string, x: number, z: number, roomId: string, key: string, scale = 1) => {
    if (!text.trim()) return;
    const made = makeLabelMesh(text, night, scale);
    made.mesh.position.set(x, height, z);
    group.add(made.mesh);
    entries.push({ roomId, key, name: text, x, z, mesh: made.mesh, texture: made.texture, scale, hover: 0 });
  };

  // 房间样式：真实房间名 → 3D 上显示的文字（默认就是房间名本身）。
  const styleText = new Map<string, string>();
  for (const style of plan.RoomStyles ?? []) {
    const key = (style.Name || '').trim();
    if (!key) continue;
    styleText.set(key, (style.DisplayName || '').trim() || key);
  }
  const labelTextOf = (name: string) => styleText.get(name.trim()) ?? name;

  const roomNames = new Set(rooms.map((room) => (room.name || '').trim()).filter(Boolean));

  // 划了区域的房间：按「最大的一块」定标签落点；有同名的自由房间名就用那个位置。
  const areaGroups = new Map<string, { bestArea: number; x: number; z: number }>();
  for (const area of plan.RoomAreas ?? []) {
    const key = (area.Name || '').trim();
    if (!key) continue;
    let size = Math.max(0, area.W) * Math.max(0, area.H);
    let cx = area.X + area.W / 2;
    let cz = area.Y + area.H / 2;
    const pts = area.Points ?? [];
    if (pts.length >= 3) {
      let twice = 0;
      let sx = 0;
      let sy = 0;
      for (let i = 0; i < pts.length; i += 1) {
        const a = pts[i];
        const b = pts[(i + 1) % pts.length];
        const cross = a.X * b.Y - b.X * a.Y;
        twice += cross;
        sx += (a.X + b.X) * cross;
        sy += (a.Y + b.Y) * cross;
      }
      if (Math.abs(twice) > 1e-6) {
        size = Math.abs(twice) / 2;
        cx = sx / (3 * twice);
        cz = sy / (3 * twice);
      }
    }
    const prev = areaGroups.get(key);
    if (!prev || size > prev.bestArea) {
      areaGroups.set(key, { bestArea: size, x: cx, z: cz });
    }
  }

  const consumedLabels = new Set<number>();
  for (const [name, box] of areaGroups) {
    if (roomNames.has(name)) continue; // 已命名房间会自己出一枚标签，别重复
    const labelIndex = (plan.RoomLabels ?? []).findIndex(
      (label, index) => !consumedLabels.has(index) && (label.Text || '').trim() === name,
    );
    const spot = labelIndex >= 0 ? (plan.RoomLabels ?? [])[labelIndex] : null;
    if (labelIndex >= 0) consumedLabels.add(labelIndex);
    add(
      labelTextOf(name),
      spot ? spot.X : box.x,
      spot ? spot.Y : box.z,
      '',
      `area:${name}`,
      box.bestArea > 14 ? 1.08 : 0.98,
    );
  }

  rooms.forEach((room) => {
    if (room.spec.ShowLabel === false) return;
    const hasOwn =
      typeof room.spec.LabelX === 'number' && typeof room.spec.LabelY === 'number';
    const x = hasOwn ? (room.spec.LabelX as number) : room.center.x;
    const z = hasOwn ? (room.spec.LabelY as number) : room.center.z;
    add(
      labelTextOf(room.name),
      x,
      z,
      room.spec.Id,
      room.spec.Id,
      room.area > 24 ? 1.15 : 1,
    );
  });

  const freeLabels = plan.RoomLabels || [];
  for (let index = 0; index < freeLabels.length; index += 1) {
    const label = freeLabels[index];
    if (!label.Text.trim()) continue;
    if (consumedLabels.has(index)) continue;
    if (areaGroups.has(label.Text.trim())) continue; // 区域已有同名标签，不再叠一枚
    add(label.Text, label.X, label.Y, '', `label:${index}`, 0.95);
  }

  return { group, entries };
}

function makeLabelMesh(
  text: string,
  night: boolean,
  scale: number,
): { mesh: THREE.Sprite; texture: THREE.CanvasTexture } {
  // 画布尺寸和字体都收紧一点：房间名是辅助信息，字比设备按钮还抢眼就把房间压住了。
  const fontSize = 40;
  const spacing = 3;
  const padX = 30;
  const canvas = document.createElement('canvas');
  const measure = canvas.getContext('2d')!;
  const font = `500 ${fontSize}px "Segoe UI", "PingFang SC", "Microsoft YaHei UI", sans-serif`;
  measure.font = font;
  const chars = Array.from(text);
  const textWidth =
    Math.ceil(measure.measureText(text).width) + spacing * Math.max(0, chars.length - 1);
  canvas.width = Math.max(104, textWidth + padX * 2);
  canvas.height = 88;
  const ctx = canvas.getContext('2d')!;
  ctx.font = font;
  ctx.textAlign = 'center';
  ctx.textBaseline = 'middle';
  ctx.letterSpacing = `${spacing}px`;

  // 纯色薄底胶囊：不渐变、不高光、不描边，只留一块半透明底色把字托住。
  // inset 留够阴影空间（blur 5 + 偏移 1），阴影不会被画布边缘裁成一条黑边。
  const inset = 12;
  const w = canvas.width - inset * 2;
  const h = canvas.height - inset * 2;
  const radius = h / 2;

  ctx.save();
  ctx.shadowColor = night ? 'rgba(0, 0, 0, 0.26)' : 'rgba(40, 60, 90, 0.14)';
  ctx.shadowBlur = 5;
  ctx.shadowOffsetY = 1;
  ctx.beginPath();
  ctx.roundRect(inset, inset, w, h, radius);
  // 白天要盖得住浅色地板和米白家具：底色更实一档，字才立得住。
  ctx.fillStyle = night ? 'rgba(13, 21, 35, 0.56)' : 'rgba(255, 255, 255, 0.92)';
  ctx.fill();
  ctx.restore();

  ctx.fillStyle = night ? 'rgba(238, 245, 255, 0.96)' : 'rgba(24, 34, 52, 0.96)';
  // letterSpacing 会在末字后多算一份间距，中心右移半格抵消。
  ctx.fillText(text, canvas.width / 2 + spacing / 2, canvas.height / 2 + 0.5);

  const texture = new THREE.CanvasTexture(canvas);
  texture.colorSpace = THREE.SRGBColorSpace;
  texture.anisotropy = 4;

  const worldHeight = 0.2 * scale;
  const worldWidth = (worldHeight * canvas.width) / canvas.height;
  // 房间名是屏幕方向的正字，不是躺在地板上的斜字。
  // 用 Sprite 始终面向相机，转到任何角度都保持可读。
  const mesh = new THREE.Sprite(
    new THREE.SpriteMaterial({
      map: texture,
      transparent: true,
      depthWrite: false,
      // 房间名始终浮在最上层、正面朝相机：不随户型旋转，也不被墙体和家具裁掉。
      depthTest: false,
      // 透明度已画进底板和文字里，这里不再整体压暗，避免字发灰。
      opacity: 1,
      // 场景开了 ACES 色调映射（设备按钮走网页层不受影响，标签是 Sprite 会中招）：
      // 不关掉的话白天深色字被压成灰、白底被压成灰白，叠在浅色地板上几乎读不出。
      toneMapped: false,
      // 房间名是界面级信息，不该跟着远处的雾一起被冲淡。
      fog: false,
    }),
  );
  mesh.scale.set(worldWidth, worldHeight, 1);
  mesh.renderOrder = 5;
  return { mesh, texture };
}
