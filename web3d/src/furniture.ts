import * as THREE from 'three';
import { RoundedBoxGeometry } from 'three/addons/geometries/RoundedBoxGeometry.js';
import type { PlanFurniture } from './types';
import { Materials } from './materials';
import { parseColor, seededRandom, soften } from './palette';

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

/**
 * 把一件家具变成真正的 3D 体块。原点在占地中心、地面高度，
 * 宽度沿 X，进深沿 Z，正面朝 +Z（床头顶 -Z、沙发靠背 +Z）。
 */
export function buildFurniture(f: PlanFurniture, mats: Materials, wallHeight: number): THREE.Group {
  const group = new THREE.Group();
  const W = f.W;
  const D = f.D;
  const H = f.H;
  const rotation = Math.round((f.Rotation || 0) / 90) * 90;
  group.position.set(f.X + W / 2, f.Z || 0, f.Y + D / 2);
  group.rotation.y = THREE.MathUtils.degToRad(-rotation);
  group.userData.kind = f.Kind;

  const raw = parseColor(f.Color, defaultColor(f.Kind));
  // 2.5D 的白模不是纯白：保留原色倾向，只做轻度去饱和，
  // 这样木桌还是暖木色、沙发还是灰绿，不会被抬成一片白。
  const soft = mats.fabric(soften(raw, 0.3, 0.03));
  const wood = mats.wood(soften(raw, 0.12, 0));
  const paleWood = mats.wood(soften(raw, 0.28, 0.02));
  // 2.5D 的床品是灰绿，不是木色：床架用木色，毯子单独一层低饱和织物色。
  const bedSoft = mats.fabric(
    soften(f.Color ? raw : new THREE.Color('#cbc1b2'), 0.18, 0.03),
  );
  const white = mats.white;
  const metal = mats.metal;
  const dark = mats.metalDark;
  const frame = mats.frameLight;

  switch (f.Kind) {
    case 'Bed': {
      const baseH = Math.min(0.34, H * 0.52);
      rbox(group, W, baseH, D, paleWood, 0, baseH / 2, 0, 0.045);
      rbox(group, W * 0.94, H * 0.2, D * 0.92, white, 0, baseH + H * 0.1, 0, 0.055);
      rbox(group, W * 0.97, H * 0.1, D * 0.6, bedSoft, 0, baseH + H * 0.22, D * 0.14, 0.05);
      rbox(group, W * 0.96, H * 0.035, D * 0.16, mats.white, 0, baseH + H * 0.28, D * 0.24, 0.02);
      for (const sx of [-0.24, 0.24]) {
        rbox(group, W * 0.3, H * 0.1, D * 0.19, white, W * sx, baseH + H * 0.24, -D * 0.31, 0.05);
      }
      rbox(group, W, H * 0.86, 0.07, wood, 0, H * 0.43, -D / 2 + 0.035, 0.02);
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
        box(group, W * 0.88, H * 0.18, 0.012, soft, 0, y, D / 2 + 0.006);
        cyl(group, 0.014, 0.014, 0.01, metal, 0, y, D / 2 + 0.016, 8).rotation.x = Math.PI / 2;
      }
      for (const sx of [-1, 1]) leg(group, dark, sx * (W / 2 - 0.05), D / 2 - 0.06, 0.08, 0.018);
      break;
    }

    case 'Wardrobe': {
      rbox(group, W, H, D, paleWood, 0, H / 2, 0, 0.02);
      box(group, W * 0.47, H * 0.94, 0.02, white, -W * 0.235, H * 0.5, D / 2 + 0.011);
      box(group, W * 0.47, H * 0.94, 0.02, white, W * 0.235, H * 0.5, D / 2 + 0.011);
      box(group, 0.012, H * 0.94, 0.012, mats.frame, 0, H * 0.5, D / 2 + 0.024);
      for (const sx of [-0.04, 0.04]) {
        cyl(group, 0.011, 0.011, H * 0.16, metal, sx, H * 0.52, D / 2 + 0.035, 8);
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
          soft,
          -W / 2 + 0.09 + seatW * (i + 0.5),
          baseH + H * 0.08,
          -D * 0.07,
          0.055,
        );
      }
      rbox(group, W, H * 0.62, D * 0.2, soft, 0, baseH + H * 0.31, D / 2 - D * 0.1, 0.07);
      for (const sx of [-1, 1]) {
        rbox(group, D * 0.18, H * 0.48, D, soft, sx * (W / 2 - D * 0.09), baseH * 0.9 + H * 0.16, 0, 0.05);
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
      for (let i = 0; i < 2; i += 1) {
        box(group, W * 0.44, H * 0.62, 0.012, soft, (i === 0 ? -1 : 1) * W * 0.235, H * 0.45, D / 2 + 0.007);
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
      rbox(group, W, 0.022, D, soft, 0, 0.011, 0, 0.01);
      rbox(group, W * 0.9, 0.008, D * 0.86, mats.fabric(soften(raw, 0.75, 0.34)), 0, 0.024, 0, 0.01);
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
      break;
    }

    case 'Stool': {
      cyl(group, W * 0.46, W * 0.42, H * 0.12, soft, 0, H * 0.94, 0, 20);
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
      rbox(group, W, 0.055, D, soft, 0, H * 0.55, 0, 0.02);
      rbox(group, W, H * 0.42, 0.045, soft, 0, H * 0.77, D / 2 - 0.02, 0.02);
      for (const sx of [-1, 1]) for (const sz of [-1, 1]) {
        leg(group, wood, sx * (W / 2 - 0.05), sz * (D / 2 - 0.05), H * 0.55, 0.018);
      }
      break;
    }

    case 'KitchenCounter': {
      const bodyH = H - 0.04;
      box(group, W, bodyH, D * 0.94, paleWood, 0, bodyH / 2, 0);
      box(group, W + 0.03, 0.04, D + 0.03, white, 0, H - 0.02, 0);
      const doors = Math.max(2, Math.round(W / 0.6));
      for (let i = 0; i < doors; i += 1) {
        const dw = (W - 0.08) / doors;
        box(group, dw - 0.025, bodyH * 0.82, 0.012, soft, -W / 2 + 0.04 + dw * (i + 0.5), bodyH * 0.48, D / 2 + 0.006);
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
      box(group, W * 0.86, H * 0.16, 0.02, soft, 0, H * 0.84, D / 2 + 0.008);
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
      const bookColors = ['#8d6a4f', '#5f6d73', '#a98a68', '#7c5e4a', '#c8c0b1', '#6d7b74'];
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
      cyl(group, potR, potR * 0.8, H * 0.22, mats.plastic('#d8d2c6'), 0, H * 0.11, 0, 20);
      cyl(group, potR * 0.88, potR * 0.88, 0.03, mats.wood('#6b5a45'), 0, H * 0.22, 0, 16);
      const rand = seededRandom(9871 + Math.round(W * 1000));
      for (let i = 0; i < 7; i += 1) {
        const a = (i / 7) * Math.PI * 2 + rand();
        const stemH = H * (0.32 + rand() * 0.28);
        const stem = cyl(group, 0.008, 0.012, stemH, mats.wood('#6d7a5a'), Math.cos(a) * potR * 0.3, H * 0.22 + stemH / 2, Math.sin(a) * potR * 0.3, 6);
        stem.rotation.z = Math.cos(a) * 0.14;
        stem.rotation.x = Math.sin(a) * 0.14;
        const leaf = put(
          group,
          new THREE.SphereGeometry(0.16 + rand() * 0.08, 12, 8),
          mats.fabric('#7f9374'),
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
      const cordH = Math.max(0.01, wallHeight - (f.Z || 0) - shadeH);
      cyl(group, 0.012, 0.012, cordH, dark, 0, shadeH + cordH / 2, 0, 8);
      cyl(group, 0.04, 0.09, 0.03, dark, 0, shadeH + cordH, 0, 16);
      cyl(group, Math.min(W, D) * 0.3, Math.min(W, D) * 0.52, shadeH, mats.lampShade, 0, shadeH / 2, 0, 24);
      put(group, new THREE.SphereGeometry(0.05, 12, 10), mats.bulb, 0, shadeH * 0.35, 0);
      break;
    }

    case 'AirConditioner': {
      rbox(group, W, H, D, white, 0, H / 2, 0, 0.035);
      box(group, W * 0.84, 0.035, 0.012, dark, 0, H * 0.22, D / 2 + 0.006);
      box(group, W * 0.2, 0.018, 0.008, mats.screen, W * 0.32, H * 0.62, D / 2 + 0.008);
      break;
    }

    case 'AirConditionerFloor': {
      rbox(group, W, H, D, white, 0, H / 2, 0, 0.045);
      for (let i = 0; i < 5; i += 1) {
        box(group, W * 0.72, 0.012, 0.01, dark, 0, H * (0.84 + i * 0.025), D / 2 + 0.006);
      }
      box(group, W * 0.34, 0.09, 0.01, mats.screen, 0, H * 0.68, D / 2 + 0.008);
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
      const mesh = put(group, geo, mats.fabric(soften(raw, 0.3, 0.34)), 0, H / 2, 0);
      // 2.5D 的窗帘是半透明的布帘，不是一块实心白板；透一点才能看到后面的玻璃墙。
      mesh.material = new THREE.MeshStandardMaterial({
        color: soften(raw, 0.25, 0.14),
        roughness: 0.94,
        transparent: true,
        opacity: 0.58,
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

function defaultColor(kind: string): string {
  switch (kind) {
    case 'Bed':
    case 'Nightstand':
    case 'Dresser':
    case 'Wardrobe':
    case 'DiningTable':
    case 'CoffeeTable':
    case 'Desk':
    case 'Bookshelf':
      return '#b29b7f';
    case 'TvCabinet':
      return '#2a3144';
    case 'Sofa':
    case 'Chair':
    case 'Stool':
      return '#b7a891';
    case 'Rug':
      return '#b3a793';
    case 'KitchenCounter':
      return '#c3bcae';
    case 'Fridge':
    case 'WashingMachine':
      return '#d9d8d2';
    case 'Toilet':
    case 'Vanity':
    case 'Shower':
      return '#e2e0d8';
    case 'AirConditioner':
    case 'AirConditionerFloor':
      return '#dcdad2';
    case 'Curtain':
      return '#b6a38a';
    default:
      return '#c3b8a7';
  }
}
