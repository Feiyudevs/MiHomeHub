import * as THREE from 'three';
import { RoundedBoxGeometry } from 'three/addons/geometries/RoundedBoxGeometry.js';
import type { PlanFurniture } from './types';
import { Materials } from './materials';
import { FURNITURE, seededRandom } from './palette';

type Mat = THREE.Material;

function put(
  parent: THREE.Object3D,
  geo: THREE.BufferGeometry,
  mat: Mat,
  x = 0,
  y = 0,
  z = 0,
): THREE.Mesh {
  const mesh = new THREE.Mesh(geo, mat);
  mesh.position.set(x, y, z);
  mesh.castShadow = true;
  mesh.receiveShadow = true;
  parent.add(mesh);
  return mesh;
}

function box(
  parent: THREE.Object3D,
  w: number,
  h: number,
  d: number,
  mat: Mat,
  x = 0,
  y = 0,
  z = 0,
): THREE.Mesh {
  return put(parent, new THREE.BoxGeometry(Math.max(0.005, w), Math.max(0.005, h), Math.max(0.005, d)), mat, x, y, z);
}

function rbox(
  parent: THREE.Object3D,
  w: number,
  h: number,
  d: number,
  mat: Mat,
  x = 0,
  y = 0,
  z = 0,
  radius = 0.035,
): THREE.Mesh {
  const r = Math.min(radius, Math.min(w, h, d) * 0.32);
  return put(
    parent,
    new RoundedBoxGeometry(Math.max(0.01, w), Math.max(0.01, h), Math.max(0.01, d), 2, Math.max(0.004, r)),
    mat,
    x,
    y,
    z,
  );
}

function cyl(
  parent: THREE.Object3D,
  rTop: number,
  rBottom: number,
  h: number,
  mat: Mat,
  x = 0,
  y = 0,
  z = 0,
  segments = 20,
): THREE.Mesh {
  return put(parent, new THREE.CylinderGeometry(rTop, rBottom, Math.max(0.005, h), segments), mat, x, y, z);
}

function leg(parent: THREE.Object3D, mat: Mat, x: number, z: number, h: number, r = 0.024): void {
  cyl(parent, r, r * 0.82, h, mat, x, h / 2, z, 10);
}

/** 一把小吧凳：圆坐面 + 三根外撇的细腿，岛台和餐桌共用。 */
function stoolAt(
  parent: THREE.Object3D,
  cx: number,
  cz: number,
  seatH: number,
  seatMat: Mat,
  legMat: Mat,
): void {
  const r = 0.17;
  cyl(parent, r, r * 0.94, 0.05, seatMat, cx, seatH, cz, 20);
  for (let i = 0; i < 3; i += 1) {
    const a = (i / 3) * Math.PI * 2 + Math.PI / 6;
    const x = cx + Math.cos(a) * r * 0.62;
    const z = cz + Math.sin(a) * r * 0.62;
    const l = cyl(parent, 0.014, 0.018, seatH * 0.94, legMat, x, seatH * 0.47, z, 8);
    l.rotation.z = Math.cos(a) * 0.05;
    l.rotation.x = -Math.sin(a) * 0.05;
  }
}

/**
 * 家具朝向只分「正面 / 反面」：不交换 W / D，只决定门、靠背、屏幕落在哪一侧。
 * 柜子、沙发、电视的正面在长边；床和马桶的正面在短边（床尾 / 马桶前沿）。
 */
function furnitureOrientation(kind: string, w: number, d: number, flipped: boolean) {
  const frontOnShortSide = kind === 'Bed' || kind === 'Toilet';
  const longAxisIsX = w >= d;
  const widthAxisIsX = frontOnShortSide ? !longAxisIsX : longAxisIsX;
  const width = widthAxisIsX ? w : d;
  const depth = widthAxisIsX ? d : w;
  // 基准正面：宽沿 X 朝下（+Z），宽沿 Y 朝右（+X）。
  const baseAngle = widthAxisIsX ? 0 : 270;
  const angle = flipped ? (baseAngle + 180) % 360 : baseAngle;
  return { width, depth, angle };
}

/**
 * 把一件家具变成真正的 3D 体块。原点在占地中心、地面高度，
 * 宽度沿 X，进深沿 Z，正面朝 +Z（床头顶 -Z、沙发靠背 -Z）。
 */
/**
 * 挂墙件：安装高度跟着层高走（层高一降，壁挂电视、挂机空调一起往下挪）。
 * 落地家具的 Z 恒为 0，参不参与缩放结果都一样。
 */
function isWallMounted(f: PlanFurniture): boolean {
  switch (f.Kind) {
    case 'AirConditioner':
    case 'WallArt':
    case 'Shelf':
    case 'PendantLamp':
    case 'Curtain':
    case 'Mirror':
    case 'GasWaterHeater':
    case 'ElectricWaterHeater':
    case 'RangeHood':
      return true;
    case 'Tv':
      // 带底座的电视是落地摆件，只有 Z 抬起来的才是壁挂
      return (f.Z || 0) >= 0.65;
    default:
      return false;
  }
}

export function buildFurniture(
  f: PlanFurniture,
  mats: Materials,
  wallHeight: number,
  verticalScale = 1,
): THREE.Group {
  const group = new THREE.Group();
  // 朝向只分正面 / 反面：W / D 是世界包围盒，翻转不交换；只换门、靠背、屏幕所在的一侧。
  const orient = furnitureOrientation(f.Kind, f.W, f.D, Boolean(f.Flipped));
  const W = orient.width;
  const D = orient.depth;
  const H = f.H * verticalScale;
  // 挂墙件的安装高度也跟着层高走，但别顶穿墙顶（层高压到 1m 时空调得跟着往下缩）
  const mountZ = isWallMounted(f)
    ? Math.max(0, Math.min((f.Z || 0) * verticalScale, wallHeight - H))
    : f.Z || 0;
  group.position.set(f.X + f.W / 2, mountZ, f.Y + f.D / 2);
  group.rotation.y = THREE.MathUtils.degToRad(-orient.angle);
  group.userData.kind = f.Kind;

  // 家具颜色不读户型里存的原色：所有方案、所有家具都按同一套色板出图，
  // 木作收在浅灰米色里，织物统一成冷蓝灰，不会再出现一套偏黄、一套偏灰。
  const soft = mats.fabric(FURNITURE.fabric);
  const cloth = mats.fabric(FURNITURE.fabricLight);
  const wood = mats.wood(FURNITURE.wood);
  const paleWood = mats.wood(FURNITURE.woodLight);
  const panel = mats.wood(FURNITURE.panel);
  const bedSoft = mats.fabric(FURNITURE.bedding);
  const rugMat = mats.fabric(FURNITURE.rug);
  const rugInner = mats.fabric(FURNITURE.rugInner);
  const white = mats.white;
  const metal = mats.metal;
  const dark = mats.metalDark;
  const frame = mats.frameLight;

  switch (f.Kind) {
    case 'Bed': {
      const baseH = Math.min(0.34, H * 0.52);
      // 床头靠背：一块干净的软包就好——矮木板会整块埋进床垫里，
      // 这里做成高出床面的单层软包，木框和包边都去掉。
      const headT = Math.min(0.14, Math.max(0.08, D * 0.06));
      const headH = Math.max(H * 1.2, baseH + H * 0.7);
      rbox(group, W * 0.96, headH, headT, bedSoft, 0, headH / 2, -D / 2 + headT / 2, 0.05);
      rbox(group, W, baseH, D, paleWood, 0, baseH / 2, 0, 0.045);
      rbox(group, W * 0.94, H * 0.2, D * 0.92, white, 0, baseH + H * 0.1, 0, 0.055);
      rbox(group, W * 0.97, H * 0.1, D * 0.6, bedSoft, 0, baseH + H * 0.22, D * 0.14, 0.05);
      rbox(group, W * 0.96, H * 0.035, D * 0.16, mats.white, 0, baseH + H * 0.28, D * 0.24, 0.02);
      for (const sx of [-0.24, 0.24]) {
        rbox(group, W * 0.3, H * 0.1, D * 0.19, white, W * sx, baseH + H * 0.24, -D * 0.31, 0.05);
      }
      if (H > 0.3) {
        for (const sx of [-1, 1]) for (const sz of [-1, 1]) leg(group, dark, sx * (W / 2 - 0.07), sz * (D / 2 - 0.07), 0.09, 0.02);
      }
      break;
    }

    case 'Nightstand': {
      rbox(group, W, H * 0.92, D, paleWood, 0, H * 0.46, 0, 0.03);
      box(group, W * 0.94, 0.02, D * 0.94, white, 0, H * 0.93, 0);
      box(group, W * 0.78, 0.012, 0.01, dark, 0, H * 0.62, D / 2 + 0.005);
      cyl(group, 0.018, 0.018, 0.01, metal, 0, H * 0.75, D / 2 + 0.012, 10).rotation.x = Math.PI / 2;
      break;
    }

    case 'Dresser': {
      rbox(group, W, H * 0.92, D, paleWood, 0, H * 0.46, 0, 0.025);
      box(group, W * 0.97, 0.025, D * 0.97, white, 0, H * 0.93, 0);
      for (let i = 0; i < 3; i += 1) {
        const y = H * (0.2 + i * 0.24);
        box(group, W * 0.88, H * 0.18, 0.012, panel, 0, y, D / 2 + 0.006);
        cyl(group, 0.014, 0.014, 0.01, metal, 0, y, D / 2 + 0.016, 8).rotation.x = Math.PI / 2;
      }
      for (const sx of [-1, 1]) leg(group, dark, sx * (W / 2 - 0.05), D / 2 - 0.06, 0.08, 0.018);
      break;
    }

    case 'Wardrobe': {
      rbox(group, W, H, D, paleWood, 0, H / 2, 0, 0.02);
      // 门叶按宽度分：每 0.55 m 一扇，柜子变宽就加门，不把两扇门撑大
      const leaves = Math.max(1, Math.min(6, Math.round(W / 0.55)));
      const margin = 0.02;
      const gap = 0.006;
      const span = Math.max(0.1, W - margin * 2);
      const leafW = Math.max(0.08, (span - gap * (leaves - 1)) / leaves);
      const ph = H * 0.94;
      for (let i = 0; i < leaves; i += 1) {
        const cx = -W / 2 + margin + i * (leafW + gap) + leafW / 2;
        box(group, leafW, ph, 0.02, white, cx, H * 0.5, D / 2 + 0.011);
        // 无把手平开门：只留中缝和门缝，靠缝线区分门叶
        if (i < leaves - 1) {
          box(group, 0.004, ph, 0.012, mats.frame, cx + leafW / 2 + gap / 2, H * 0.5, D / 2 + 0.012);
        }
      }
      break;
    }

    case 'Sofa': {
      const baseH = H * 0.32;
      rbox(group, W, baseH, D, soft, 0, baseH / 2, 0, 0.06);
      const seats = W > 1.7 ? 3 : 2;
      const seatW = (W - 0.18) / seats;
      for (let i = 0; i < seats; i += 1) {
        rbox(
          group,
          seatW - 0.04,
          H * 0.17,
          D * 0.64,
          cloth,
          -W / 2 + 0.09 + seatW * (i + 0.5),
          baseH + H * 0.08,
          D * 0.07,
          0.055,
        );
      }
      // 靠背在 -Z、坐面朝 +Z：和平面图标的正面一致，翻到反面时靠背换到另一侧。
      rbox(group, W, H * 0.54, D * 0.2, soft, 0, baseH + H * 0.27, -(D / 2 - D * 0.1), 0.07);
      for (const sx of [-1, 1]) {
        rbox(group, D * 0.16, H * 0.42, D, soft, sx * (W / 2 - D * 0.08), baseH * 0.9 + H * 0.14, 0, 0.05);
      }
      for (const sx of [-1, 1]) for (const sz of [-1, 1]) {
        leg(group, dark, sx * (W / 2 - 0.1), sz * (D / 2 - 0.1), 0.1, 0.022);
      }
      break;
    }

    case 'CoffeeTable': {
      rbox(group, W, 0.055, D, paleWood, 0, H, 0, 0.02);
      box(group, W * 0.86, 0.025, D * 0.82, paleWood, 0, H * 0.36, 0);
      for (const sx of [-1, 1]) for (const sz of [-1, 1]) {
        leg(group, dark, sx * (W / 2 - 0.06), sz * (D / 2 - 0.06), H, 0.02);
      }
      break;
    }

    case 'TvCabinet': {
      rbox(group, W, H * 0.86, D, paleWood, 0, H * 0.46, 0, 0.025);
      box(group, W, 0.028, D, white, 0, H * 0.9, 0);
      // 柜门按宽度分叶：电视柜变宽时加门，不把两扇门拉长
      const tvDoors = Math.max(1, Math.min(4, Math.round(W / 0.7)));
      const tvMargin = 0.015;
      const tvGap = 0.005;
      const tvSpan = Math.max(0.08, W - tvMargin * 2);
      const tvDoorW = Math.max(0.08, (tvSpan - tvGap * (tvDoors - 1)) / tvDoors);
      for (let i = 0; i < tvDoors; i += 1) {
        const cx = -W / 2 + tvMargin + i * (tvDoorW + tvGap) + tvDoorW / 2;
        box(group, tvDoorW, H * 0.62, 0.012, panel, cx, H * 0.45, D / 2 + 0.007);
      }
      for (const sx of [-1, 1]) for (const sz of [-1, 1]) leg(group, dark, sx * (W / 2 - 0.07), sz * (D / 2 - 0.07), 0.1, 0.018);
      break;
    }

    case 'Tv': {
      box(group, W, H, 0.055, dark, 0, H / 2, 0);
      box(group, W * 0.95, H * 0.9, 0.012, mats.screen, 0, H / 2, 0.035);
      if ((f.Z || 0) < 0.65) {
        box(group, W * 0.3, 0.025, D * 0.6, dark, 0, 0.012, 0);
        box(group, 0.06, H * 0.2, 0.04, dark, 0, H * 0.1, 0);
      }
      break;
    }

    case 'Rug': {
      rbox(group, W, 0.022, D, rugMat, 0, 0.011, 0, 0.01);
      rbox(group, W * 0.9, 0.008, D * 0.86, rugInner, 0, 0.024, 0, 0.01);
      group.traverse((o) => {
        if ((o as THREE.Mesh).isMesh) o.castShadow = false;
      });
      break;
    }

    case 'DiningTable': {
      rbox(group, W, 0.06, D, paleWood, 0, H, 0, 0.02);
      for (const sx of [-1, 1]) for (const sz of [-1, 1]) {
        leg(group, wood, sx * (W / 2 - 0.08), sz * (D / 2 - 0.08), H, 0.028);
      }
      // 官方餐厅视图里餐椅是标配；户型数据没有单列椅子，这里按餐桌尺寸补四把。
      // 属性里选了「不放凳子」时只留一张桌子。
      if (f.WithSeats !== false) {
        const chairW = 0.42;
        const chairD = 0.42;
        for (const sx of [-1, 1]) for (const sz of [-1, 1]) {
          const cx = sx * W * 0.3;
          const cz = sz * (D / 2 + chairD / 2 + 0.2);
          rbox(group, chairW, 0.05, chairD, paleWood, cx, 0.44, cz, 0.025);
          rbox(group, chairW, 0.42, 0.045, wood, cx, 0.65, cz + sz * chairD * 0.4, 0.02);
          for (const lx of [-1, 1]) for (const lz of [-1, 1]) {
            leg(group, dark, cx + lx * (chairW / 2 - 0.04), cz + lz * (chairD / 2 - 0.04), 0.42, 0.016);
          }
        }
      }
      break;
    }

    case 'RoundDiningTable': {
      // 圆餐桌：圆台面 + 中柱底盘，比长条桌省地方；带餐椅时沿桌沿摆四把，椅背朝外。
      const topR = Math.min(W, D) * 0.5;
      const topT = 0.042;
      cyl(group, topR, topR, topT, paleWood, 0, H - topT / 2, 0, 44);
      cyl(group, topR * 0.97, topR * 0.9, 0.026, wood, 0, H - topT - 0.013, 0, 40);
      const colR = Math.max(0.045, topR * 0.12);
      const colH = Math.max(0.06, H - topT - 0.026);
      cyl(group, colR, colR * 1.16, colH, wood, 0, colH / 2, 0, 18);
      cyl(group, colR * 3.1, colR * 3.4, 0.03, wood, 0, 0.015, 0, 28);
      if (f.WithSeats !== false) {
        const chairW = 0.42;
        const chairD = 0.42;
        const seatH = 0.44;
        // 椅面前沿塞进桌沿下面一点，俯视看着是一圈围坐，不是四张凳子杵在远处
        const ring = topR + chairD * 0.12;
        for (let i = 0; i < 4; i += 1) {
          const a = (i / 4) * Math.PI * 2 + Math.PI / 4;
          const chair = new THREE.Group();
          chair.position.set(Math.cos(a) * ring, 0, Math.sin(a) * ring);
          chair.rotation.y = Math.PI / 2 - a;
          group.add(chair);
          rbox(chair, chairW, 0.05, chairD, paleWood, 0, seatH, 0, 0.025);
          rbox(chair, chairW, 0.42, 0.045, wood, 0, seatH + 0.21, chairD / 2 - 0.03, 0.02);
          for (const lx of [-1, 1]) for (const lz of [-1, 1]) {
            leg(chair, dark, lx * (chairW / 2 - 0.04), lz * (chairD / 2 - 0.04), seatH - 0.02, 0.016);
          }
        }
      }
      break;
    }

    case 'KitchenIsland': {
      // 中岛台：柜体 + 外挑台面，正面按宽度分门；带凳子时在长边外摆几张吧凳。
      const bodyH = Math.max(0.1, H - 0.04);
      rbox(group, W, bodyH, D, paleWood, 0, bodyH / 2, 0, 0.03);
      box(group, W + 0.06, 0.04, D + 0.06, white, 0, H - 0.02, 0);
      // 带吧凳时坐人的是 +Z 这一面，柜门让到背面，坐那边留一整块净台面
      const seated = f.WithSeats !== false && H > 0.45;
      const face = seated ? -1 : 1;
      const doors = Math.max(1, Math.min(6, Math.round(W / 0.6)));
      const dw = (W - 0.08) / doors;
      for (let i = 0; i < doors; i += 1) {
        box(group, dw - 0.02, bodyH * 0.72, 0.012, panel, -W / 2 + 0.04 + dw * (i + 0.5), bodyH * 0.45, face * (D / 2 + 0.006));
      }
      if (seated) {
        const seats = W > 1.7 ? 3 : 2;
        const seatH = Math.min(0.68, H - 0.16);
        for (let i = 0; i < seats; i += 1) {
          stoolAt(group, -W / 2 + (W * (i + 0.5)) / seats, D / 2 + 0.3, seatH, cloth, wood);
        }
      }
      break;
    }

    case 'Stool': {
      cyl(group, W * 0.46, W * 0.42, H * 0.12, cloth, 0, H * 0.94, 0, 20);
      for (let i = 0; i < 3; i += 1) {
        const a = (i / 3) * Math.PI * 2 + Math.PI / 6;
        const x = Math.cos(a) * W * 0.3;
        const z = Math.sin(a) * D * 0.3;
        const l = cyl(group, 0.016, 0.02, H * 0.9, wood, x, H * 0.45, z, 8);
        l.rotation.z = Math.cos(a) * 0.06;
        l.rotation.x = -Math.sin(a) * 0.06;
      }
      break;
    }

    case 'Chair': {
      rbox(group, W, 0.055, D, cloth, 0, H * 0.55, 0, 0.02);
      rbox(group, W, H * 0.42, 0.045, cloth, 0, H * 0.77, D / 2 - 0.02, 0.02);
      for (const sx of [-1, 1]) for (const sz of [-1, 1]) {
        leg(group, wood, sx * (W / 2 - 0.05), sz * (D / 2 - 0.05), H * 0.55, 0.018);
      }
      break;
    }

    case 'KitchenCounter': {
      const bodyH = H - 0.04;
      box(group, W, bodyH, D * 0.94, paleWood, 0, bodyH / 2, 0);
      box(group, W + 0.03, 0.04, D + 0.03, white, 0, H - 0.02, 0);
      const doors = Math.max(1, Math.min(6, Math.round(W / 0.6)));
      for (let i = 0; i < doors; i += 1) {
        const dw = (W - 0.08) / doors;
        box(group, dw - 0.025, bodyH * 0.82, 0.012, panel, -W / 2 + 0.04 + dw * (i + 0.5), bodyH * 0.48, D / 2 + 0.006);
        box(group, 0.14, 0.012, 0.012, metal, -W / 2 + 0.04 + dw * (i + 0.5), bodyH * 0.82, D / 2 + 0.02);
      }
      const sinkX = -W * 0.22;
      box(group, Math.min(0.55, W * 0.32), 0.02, D * 0.56, metal, sinkX, H + 0.002, 0);
      box(group, Math.min(0.45, W * 0.26), 0.012, D * 0.42, dark, sinkX, H + 0.012, 0);
      cyl(group, 0.018, 0.022, 0.24, metal, sinkX + Math.min(0.32, W * 0.2), H + 0.14, -D * 0.12, 10);
      const spout = cyl(group, 0.014, 0.014, 0.2, metal, sinkX + Math.min(0.32, W * 0.2), H + 0.26, -D * 0.02, 8);
      spout.rotation.x = Math.PI / 2;
      break;
    }

    case 'Fridge': {
      rbox(group, W, H, D, white, 0, H / 2, 0, 0.035);
      box(group, W + 0.006, 0.012, D + 0.006, dark, 0, H * 0.62, 0);
      for (const sx of [-0.36, 0.36]) {
        box(group, 0.018, H * 0.16, 0.02, metal, W * sx, H * 0.78, D / 2 + 0.012);
        box(group, 0.018, H * 0.16, 0.02, metal, W * sx, H * 0.42, D / 2 + 0.012);
      }
      break;
    }

    case 'Toilet': {
      rbox(group, W * 0.9, H * 0.3, D * 0.7, white, 0, H * 0.15, D * 0.06, 0.06);
      const bowl = cyl(group, W * 0.4, W * 0.33, H * 0.28, white, 0, H * 0.36, D * 0.1, 24);
      bowl.scale.z = D / W * 1.35;
      cyl(group, W * 0.41, W * 0.41, 0.035, white, 0, H * 0.52, D * 0.1, 24).scale.z = D / W * 1.35;
      rbox(group, W * 0.86, H * 0.52, D * 0.28, white, 0, H * 0.42, -D / 2 + D * 0.14, 0.05);
      box(group, W * 0.5, 0.02, 0.02, metal, 0, H * 0.7, -D / 2 + D * 0.14);
      break;
    }

    case 'Vanity': {
      rbox(group, W, H * 0.86, D, paleWood, 0, H * 0.43, 0, 0.025);
      box(group, W + 0.02, 0.04, D + 0.02, white, 0, H * 0.88, 0);
      cyl(group, W * 0.24, W * 0.2, 0.055, white, 0, H * 0.93, 0, 24);
      cyl(group, 0.016, 0.02, 0.2, metal, 0, H * 1.0, -D * 0.25, 10);
      const spout = cyl(group, 0.012, 0.012, 0.16, metal, 0, H * 1.1, -D * 0.17, 8);
      spout.rotation.x = Math.PI / 2;
      box(group, 0.012, H * 0.6, 0.012, dark, 0, H * 0.44, D / 2 + 0.012);
      break;
    }

    case 'Mirror': {
      box(group, W, H, 0.035, frame, 0, H / 2, 0);
      box(group, W - 0.06, H - 0.06, 0.012, mats.mirror, 0, H / 2, 0.022);
      break;
    }

    case 'Shower': {
      const showerH = Math.max(H, Math.min(1.95, wallHeight - 0.05));
      box(group, W, 0.06, D, white, 0, 0.03, 0);
      box(group, 0.02, showerH, D, mats.glassSoft, W / 2 - 0.01, showerH / 2, 0);
      box(group, W, showerH, 0.02, mats.glassSoft, 0, showerH / 2, D / 2 - 0.01);
      for (const x of [-W / 2 + 0.015, W / 2 - 0.015]) {
        box(group, 0.035, showerH, 0.035, metal, x, showerH / 2, D / 2 - 0.015);
      }
      box(group, 0.035, showerH, 0.035, metal, W / 2 - 0.015, showerH / 2, D / 2 - 0.015);
      cyl(group, 0.018, 0.018, 0.34, metal, 0, showerH * 0.86, -D / 2 + 0.12, 8);
      const head = cyl(group, 0.09, 0.09, 0.02, metal, 0, showerH * 0.86, -D / 2 + 0.28, 20);
      head.rotation.x = Math.PI / 8;
      break;
    }

    case 'WashingMachine': {
      rbox(group, W, H, D, white, 0, H / 2, 0, 0.035);
      const door = cyl(group, W * 0.32, W * 0.32, 0.02, mats.glassSoft, 0, H * 0.46, D / 2 + 0.012, 28);
      door.rotation.x = Math.PI / 2;
      const rim = new THREE.Mesh(new THREE.TorusGeometry(W * 0.33, 0.02, 10, 28), metal);
      rim.position.set(0, H * 0.46, D / 2 + 0.024);
      group.add(rim);
      box(group, W * 0.86, H * 0.16, 0.02, mats.plastic('#b3bbd1'), 0, H * 0.84, D / 2 + 0.008);
      cyl(group, W * 0.06, W * 0.06, 0.025, metal, W * 0.28, H * 0.84, D / 2 + 0.025, 16).rotation.x = Math.PI / 2;
      break;
    }

    case 'Desk': {
      rbox(group, W, 0.05, D, paleWood, 0, H, 0, 0.02);
      for (const sx of [-1, 1]) {
        box(group, 0.045, H, D * 0.9, wood, sx * (W / 2 - 0.04), H / 2, 0);
      }
      box(group, W * 0.86, H * 0.18, D * 0.9, paleWood, 0, H * 0.82, 0);
      break;
    }

    case 'Monitor': {
      rbox(group, W * 0.46, 0.02, D * 0.9, dark, 0, 0.012, 0, 0.01);
      box(group, 0.05, H * 0.34, 0.05, dark, 0, H * 0.18, 0);
      box(group, W, H * 0.64, 0.035, dark, 0, H * 0.6, 0);
      box(group, W * 0.94, H * 0.58, 0.012, mats.screen, 0, H * 0.6, 0.022);
      break;
    }

    case 'Bookshelf': {
      for (const sx of [-1, 1]) box(group, 0.045, H, D, paleWood, sx * (W / 2 - 0.022), H / 2, 0);
      box(group, W, 0.04, D, paleWood, 0, 0.02, 0);
      box(group, W, 0.04, D, paleWood, 0, H - 0.02, 0);
      box(group, W, H, 0.025, paleWood, 0, H / 2, -D / 2 + 0.012);
      const shelves = Math.max(2, Math.round(H / 0.42));
      const rand = seededRandom(48151623 + Math.round(W * 100));
      const bookColors = FURNITURE.books;
      for (let s = 0; s < shelves; s += 1) {
        const y = 0.04 + ((H - 0.12) / shelves) * (s + 1);
        box(group, W - 0.06, 0.028, D * 0.92, paleWood, 0, y, 0);
        if (s >= shelves - 1) continue;
        let x = -W / 2 + 0.06;
        while (x < W / 2 - 0.08) {
          const bw = 0.025 + rand() * 0.035;
          const bh = 0.16 + rand() * 0.12;
          const mat = mats.fabric(bookColors[Math.floor(rand() * bookColors.length)]);
          box(group, bw, bh, D * 0.64, mat, x + bw / 2, y + 0.015 + bh / 2, -D * 0.06);
          x += bw + 0.006 + rand() * 0.01;
        }
      }
      break;
    }

    case 'Plant': {
      const potR = Math.min(W, D) * 0.36;
      cyl(group, potR, potR * 0.8, H * 0.22, mats.plastic(FURNITURE.pot), 0, H * 0.11, 0, 20);
      cyl(group, potR * 0.88, potR * 0.88, 0.03, mats.wood(FURNITURE.potRim), 0, H * 0.22, 0, 16);
      const rand = seededRandom(9871 + Math.round(W * 1000));
      for (let i = 0; i < 7; i += 1) {
        const a = (i / 7) * Math.PI * 2 + rand();
        const stemH = H * (0.32 + rand() * 0.28);
        const stem = cyl(group, 0.008, 0.012, stemH, mats.wood(FURNITURE.stem), Math.cos(a) * potR * 0.3, H * 0.22 + stemH / 2, Math.sin(a) * potR * 0.3, 6);
        stem.rotation.z = Math.cos(a) * 0.14;
        stem.rotation.x = Math.sin(a) * 0.14;
        const leaf = put(
          group,
          new THREE.SphereGeometry(0.16 + rand() * 0.08, 12, 8),
          mats.fabric(FURNITURE.leaf),
          Math.cos(a) * (potR * 0.45 + 0.12),
          H * 0.22 + stemH,
          Math.sin(a) * (potR * 0.45 + 0.12),
        );
        leaf.scale.set(1.3, 0.26, 0.8);
        leaf.rotation.y = -a;
        leaf.rotation.z = 0.35;
      }
      break;
    }

    case 'FloorLamp': {
      cyl(group, W * 0.42, W * 0.46, 0.03, dark, 0, 0.015, 0, 24);
      cyl(group, 0.014, 0.016, H * 0.78, metal, 0, H * 0.39, 0, 10);
      cyl(group, H * 0.11, H * 0.16, H * 0.2, mats.lampShade, 0, H * 0.84, 0, 24);
      put(group, new THREE.SphereGeometry(0.045, 12, 10), mats.bulb, 0, H * 0.8, 0);
      break;
    }

    case 'TableLamp': {
      cyl(group, W * 0.32, W * 0.36, 0.025, dark, 0, 0.012, 0, 20);
      cyl(group, 0.012, 0.014, H * 0.52, metal, 0, H * 0.28, 0, 8);
      cyl(group, H * 0.18, H * 0.25, H * 0.36, mats.lampShade, 0, H * 0.7, 0, 20);
      put(group, new THREE.SphereGeometry(0.035, 12, 8), mats.bulb, 0, H * 0.64, 0);
      break;
    }

    case 'PendantLamp': {
      const shadeH = Math.max(0.12, H);
      const cordH = Math.max(0.01, wallHeight - group.position.y - shadeH);
      cyl(group, 0.012, 0.012, cordH, dark, 0, shadeH + cordH / 2, 0, 8);
      cyl(group, 0.04, 0.09, 0.03, dark, 0, shadeH + cordH, 0, 16);
      cyl(group, Math.min(W, D) * 0.3, Math.min(W, D) * 0.52, shadeH, mats.lampShade, 0, shadeH / 2, 0, 24);
      put(group, new THREE.SphereGeometry(0.05, 12, 10), mats.bulb, 0, shadeH * 0.35, 0);
      break;
    }

    case 'AirConditioner': {
      // 挂机减法：一整块干净圆角机身 + 底边一道浅凹槽交代出风口，
      // 右侧只留一枚圆形黑屏，别的一概不要。
      rbox(group, W, H, D, white, 0, H / 2, 0, 0.028);
      box(group, W * 0.92, 0.007, 0.008, mats.plastic('#bec7d7'), 0, H * 0.15, D / 2 + 0.003);
      const displayR = Math.min(H * 0.16, W * 0.05);
      const display = cyl(group, displayR, displayR, 0.012, mats.screen, W * 0.32, H * 0.58, D / 2 + 0.002, 24);
      display.rotation.x = Math.PI / 2;
      break;
    }

    case 'AirConditionerFloor': {
      // 立式柜机是圆柱机身：圆形底座、略微收口的桶身和顶部盖板，
      // 正面一条弧形出风带加一枚圆形显示屏，不再是一根方柱。
      const radius = Math.min(W, D) * 0.5;
      const stretchX = Math.max(1, W / Math.max(0.01, radius * 2));
      const capH = Math.min(0.055, H * 0.04);
      const bodyTop = H - capH;

      const foot = cyl(group, radius * 1.02, radius * 1.04, 0.03, mats.plastic('#b3bbd1'), 0, 0.015, 0, 36);
      foot.scale.x = stretchX;

      const body = cyl(group, radius * 0.965, radius, bodyTop, white, 0, bodyTop / 2, 0, 40);
      body.scale.x = stretchX;

      const cap = cyl(group, radius * 0.985, radius * 0.985, capH, mats.frameLight, 0, bodyTop + capH / 2, 0, 40);
      cap.scale.x = stretchX;

      // 出风带取圆柱面朝 +Z 的一段弧，不贴成一块平板
      const grille = new THREE.Mesh(
        new THREE.CylinderGeometry(radius * 1.012, radius * 1.028, H * 0.42, 40, 1, true, -0.46, 0.92),
        mats.plastic('#a6b0c9'),
      );
      grille.position.set(0, H * 0.56, 0);
      grille.scale.x = stretchX;
      grille.castShadow = false;
      group.add(grille);

      for (let i = 0; i < 4; i += 1) {
        const slat = new THREE.Mesh(
          new THREE.CylinderGeometry(radius * 1.032, radius * 1.032, 0.009, 40, 1, true, -0.4, 0.8),
          mats.plastic('#99a5c2'),
        );
        slat.position.set(0, H * (0.4 + i * 0.075), 0);
        slat.scale.x = stretchX;
        slat.castShadow = false;
        group.add(slat);
      }

      const display = cyl(group, 0.034, 0.034, 0.006, mats.screen, 0, H * 0.82, radius * 0.985, 24);
      display.rotation.x = Math.PI / 2;
      break;
    }

    case 'Shelf': {
      if (H < 0.15) {
        box(group, W, Math.max(0.02, H), D, paleWood, 0, Math.max(0.02, H) / 2, 0);
        for (const sx of [-1, 1]) {
          box(group, 0.03, 0.12, 0.03, metal, sx * (W / 2 - 0.08), -0.06, -D / 2 + 0.03);
        }
        break;
      }
      for (let i = 0; i < 3; i += 1) {
        box(group, W, 0.028, D, paleWood, 0, H * (0.22 + i * 0.32), 0);
      }
      for (const sx of [-1, 1]) {
        box(group, 0.025, H, 0.025, metal, sx * (W / 2 - 0.03), H / 2, -D / 2 + 0.02);
      }
      break;
    }

    case 'BathroomVanity': {
      // 浴室柜：落地柜体 + 台面外沿 + 台盆 + 龙头，正面两道抽屉缝。
      const bodyH = Math.max(0.1, H - 0.05);
      rbox(group, W, bodyH, D, paleWood, 0, bodyH / 2, 0, 0.025);
      box(group, W + 0.02, 0.05, D + 0.02, white, 0, H - 0.025, 0);
      const basinR = Math.min(W * 0.3, D * 0.32);
      cyl(group, basinR, basinR * 0.92, 0.06, white, 0, H + 0.012, 0, 24);
      cyl(group, basinR * 0.82, basinR * 0.82, 0.012, mats.plastic('#c3cad8'), 0, H + 0.04, 0, 24);
      cyl(group, 0.014, 0.018, 0.2, metal, 0, H + 0.12, -D * 0.3, 10);
      const spout = cyl(group, 0.011, 0.011, 0.14, metal, 0, H + 0.22, -D * 0.22, 8);
      spout.rotation.x = Math.PI / 2;
      for (let i = 1; i <= 2; i += 1) {
        box(group, W * 0.86, 0.008, 0.008, dark, 0, bodyH * (i / 3), D / 2 + 0.004);
      }
      break;
    }

    case 'GasWaterHeater': {
      // 燃气热水器：壁挂薄箱，正面一块面板，底下两根进出水管。
      rbox(group, W, H, D, white, 0, H / 2, 0, 0.022);
      box(group, W * 0.86, H * 0.46, 0.012, mats.plastic('#c6cede'), 0, H * 0.62, D / 2 + 0.006);
      cyl(group, 0.02, 0.02, 0.006, mats.screen, W * 0.28, H * 0.72, D / 2 + 0.014, 16).rotation.x = Math.PI / 2;
      for (const sx of [-0.24, 0.24]) {
        cyl(group, 0.013, 0.013, 0.14, metal, W * sx, -0.05, 0, 8);
      }
      break;
    }

    case 'ElectricWaterHeater': {
      // 电热水器：壁挂横桶，两端圆盖，右侧一枚小圆屏。
      const r = Math.max(0.06, Math.min(H, D) * 0.5);
      const tank = cyl(group, r, r, W * 0.94, white, 0, H / 2, 0, 32);
      tank.rotation.z = Math.PI / 2;
      tank.scale.z = D / Math.max(0.01, r * 2);
      for (const sx of [-1, 1]) {
        const cap = cyl(group, r * 0.96, r * 0.96, 0.02, mats.frameLight, sx * W * 0.47, H / 2, 0, 32);
        cap.rotation.z = Math.PI / 2;
        cap.scale.z = D / Math.max(0.01, r * 2);
      }
      cyl(group, 0.011, 0.011, 0.012, mats.screen, W * 0.3, H * 0.5, D * 0.5 + 0.014, 14).rotation.x = Math.PI / 2;
      for (const sx of [-0.2, 0.2]) {
        cyl(group, 0.011, 0.011, 0.1, metal, W * sx, -0.04, 0, 8);
      }
      break;
    }

    case 'RangeHood': {
      // 吸油烟机：下方集烟罩 + 上方风管，底部一条滤网缝。
      const bodyH = Math.min(H * 0.34, 0.16);
      const bodyY = H - bodyH / 2;
      rbox(group, W, bodyH, D, white, 0, bodyY, 0, 0.02);
      box(group, W * 0.9, 0.012, D * 0.82, mats.plastic('#aeb8cc'), 0, bodyY - bodyH / 2 + 0.004, 0);
      const ductH = Math.max(0.01, H - bodyH);
      box(group, W * 0.52, ductH, D * 0.62, mats.plastic('#c6cede'), 0, ductH / 2, -D * 0.1);
      break;
    }

    case 'AirPurifier': {
      // 空气净化器：落地小方桶，正面进风栅，顶面一圈出风。
      rbox(group, W, H, D, white, 0, H / 2, 0, 0.05);
      const grille = box(group, W * 0.78, H * 0.62, 0.008, mats.plastic('#bcc5d6'), 0, H * 0.42, D / 2 + 0.004);
      grille.castShadow = false;
      rbox(group, W * 0.9, 0.02, D * 0.9, mats.frameLight, 0, H - 0.005, 0, 0.01);
      cyl(group, Math.min(W, D) * 0.1, Math.min(W, D) * 0.1, 0.006, mats.screen, 0, H * 0.78, D / 2 + 0.006, 18)
        .rotation.x = Math.PI / 2;
      break;
    }

    // ---------- 通用体块：没有专门模型时先摆个体量看比例 ----------
    case 'Box': {
      rbox(group, W, H, D, white, 0, H / 2, 0, 0.035);
      break;
    }

    case 'Cylinder': {
      const r = Math.max(0.02, D * 0.5);
      const body = cyl(group, r, r, H, white, 0, H / 2, 0, 32);
      body.scale.x = W / Math.max(0.01, D);
      break;
    }

    case 'Sphere': {
      const unit = put(group, new THREE.SphereGeometry(0.5, 28, 20), white, 0, H / 2, 0);
      unit.scale.set(W, H, D);
      break;
    }

    case 'Disc': {
      const r = Math.max(0.02, D * 0.5);
      const body = cyl(group, r, r, Math.max(0.01, H), white, 0, Math.max(0.01, H) / 2, 0, 40);
      body.scale.x = W / Math.max(0.01, D);
      break;
    }

    case 'WallArt': {
      box(group, W, H, 0.035, frame, 0, H / 2, 0);
      box(group, W - 0.07, H - 0.07, 0.012, mats.art(), 0, H / 2, 0.024);
      break;
    }

    case 'Curtain': {
      const pleats = Math.max(4, Math.round(W / 0.16));
      const geo = new THREE.PlaneGeometry(W, H, Math.max(16, pleats * 4), 1);
      const pos = geo.attributes.position as THREE.BufferAttribute;
      for (let i = 0; i < pos.count; i += 1) {
        const x = pos.getX(i);
        const wave = Math.sin(((x + W / 2) / W) * Math.PI * 2 * pleats);
        pos.setZ(i, wave * 0.028);
      }
      geo.computeVertexNormals();
      const mesh = put(group, geo, mats.fabric(FURNITURE.curtain), 0, H / 2, 0);
      // 窗帘是半透明的布帘，不是一块实心白板；透一点才能看到后面的玻璃墙。
      mesh.material = new THREE.MeshStandardMaterial({
        color: FURNITURE.curtain,
        roughness: 0.94,
        transparent: true,
        opacity: 0.55,
        depthWrite: false,
        side: THREE.DoubleSide,
      });
      mesh.renderOrder = 2;
      cyl(group, 0.016, 0.016, W + 0.06, metal, 0, H + 0.015, 0, 10).rotation.z = Math.PI / 2;
      break;
    }

    default: {
      rbox(group, W, H, D, soft, 0, H / 2, 0, 0.04);
      box(group, W * 0.92, 0.02, D * 0.92, white, 0, H, 0);
      break;
    }
  }

  // 落地家具加一层柔和接触阴影，让白模也有“坐在地上”的重量感
  if ((f.Z || 0) < 0.02 && f.Kind !== 'Rug') {
    const shadow = new THREE.Mesh(
      new THREE.PlaneGeometry(W * 1.14, D * 1.14),
      mats.contact,
    );
    shadow.rotation.x = -Math.PI / 2;
    shadow.position.y = 0.004;
    shadow.renderOrder = 1;
    group.add(shadow);
  }

  return group;
}
