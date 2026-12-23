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

/** 每层椭圆截面的放样参数：s 为高度比例，zf / zb 为前后沿（按 D 的倍数），hw 为半宽（按 W 的倍数）。 */
type LoftKey = { s: number; zf: number; zb: number; hw: number };

/** 按一组椭圆截面放样成一只平滑壳体：用来做前后连体、带斜坡靠背的一体式马桶。 */
function loft(
  parent: THREE.Object3D,
  keys: LoftKey[],
  H: number,
  W: number,
  D: number,
  mat: Mat,
  segments = 44,
  power = 2,
): THREE.Mesh {
  const positions: number[] = [];
  const indices: number[] = [];
  const ringCount = keys.length;
  const exp = 2 / power;
  for (let i = 0; i < ringCount; i += 1) {
    const k = keys[i];
    const cy = k.s * H;
    const rz = Math.max(0.002, (k.zf - k.zb) * 0.5 * D);
    const cz = (k.zf + k.zb) * 0.5 * D;
    const rx = Math.max(0.002, k.hw * W);
    for (let j = 0; j < segments; j += 1) {
      const a = (j / segments) * Math.PI * 2;
      const ca = Math.cos(a);
      const sa = Math.sin(a);
      // power=2 是椭圆，>2 收成圆角矩形（方中带圆的现代机身）
      const sx = power === 2 ? ca : Math.sign(ca) * Math.pow(Math.abs(ca), exp);
      const sz = power === 2 ? sa : Math.sign(sa) * Math.pow(Math.abs(sa), exp);
      positions.push(sx * rx, cy, cz + sz * rz);
    }
  }
  for (let i = 0; i < ringCount - 1; i += 1) {
    for (let j = 0; j < segments; j += 1) {
      const a = i * segments + j;
      const b = i * segments + ((j + 1) % segments);
      const c = (i + 1) * segments + j;
      const d = (i + 1) * segments + ((j + 1) % segments);
      indices.push(a, c, b, b, c, d);
    }
  }
  // 顶底封口：各取中心一点与首末环相连
  const last = keys[ringCount - 1];
  const first = keys[0];
  const capTop = positions.length / 3;
  positions.push(0, last.s * H, (last.zf + last.zb) * 0.5 * D);
  const capBottom = capTop + 1;
  positions.push(0, first.s * H, (first.zf + first.zb) * 0.5 * D);
  const topStart = (ringCount - 1) * segments;
  for (let j = 0; j < segments; j += 1) {
    const jn = (j + 1) % segments;
    indices.push(capTop, topStart + jn, topStart + j);
    indices.push(capBottom, j, jn);
  }
  const geo = new THREE.BufferGeometry();
  geo.setAttribute('position', new THREE.Float32BufferAttribute(positions, 3));
  geo.setIndex(indices);
  geo.computeVertexNormals();
  return put(parent, geo, mat);
}

/** 圆角矩形薄板（俯视是方中带圆的超椭圆，上下沿略收圆，边角不会像方盒子那样生硬）。 */
function roundedSlab(
  parent: THREE.Object3D,
  w: number,
  h: number,
  d: number,
  mat: Mat,
  x: number,
  y: number,
  z: number,
  power = 3.6,
  taper = 0.82,
): THREE.Group {
  const g = new THREE.Group();
  g.position.set(x, y - h / 2, z);
  parent.add(g);
  loft(g, [
    { s: 0, zf: 0.5 * taper, zb: -0.5 * taper, hw: 0.5 * taper },
    { s: 0.3, zf: 0.5, zb: -0.5, hw: 0.5 },
    { s: 0.7, zf: 0.5, zb: -0.5, hw: 0.5 },
    { s: 1, zf: 0.5 * taper, zb: -0.5 * taper, hw: 0.5 * taper },
  ], h, w, d, mat, 56, power);
  return g;
}

function leg(parent: THREE.Object3D, mat: Mat, x: number, z: number, h: number, r = 0.024): void {
  cyl(parent, r, r * 0.82, h, mat, x, h / 2, z, 10);
}

/** 一把小吧凳：双层软包圆坐面 + 四根外撇细腿 + 一圈金属脚踏，岛台和餐桌共用。 */
function stoolAt(
  parent: THREE.Object3D,
  cx: number,
  cz: number,
  seatH: number,
  seatMat: Mat,
  legMat: Mat,
  radius = 0,
): void {
  const r = radius > 0 ? radius : Math.min(0.18, Math.max(0.13, seatH * 0.28));
  // 坐垫：上软下硬（金属托底），边缘收圆
  cyl(parent, r, r * 0.98, 0.055, seatMat, cx, seatH, cz, 24);
  cyl(parent, r * 0.94, r * 0.82, 0.026, legMat, cx, seatH - 0.04, cz, 24);
  // 四条细腿，微微外撇
  for (let i = 0; i < 4; i += 1) {
    const a = (i / 4) * Math.PI * 2 + Math.PI / 4;
    const sx = Math.cos(a);
    const sz = Math.sin(a);
    const l = cyl(parent, 0.011, 0.016, seatH * 0.92, legMat,
      cx + sx * r * 0.64, seatH * 0.46 - 0.02, cz + sz * r * 0.64, 8);
    l.rotation.z = sx * 0.07;
    l.rotation.x = -sz * 0.07;
  }
  // 脚踏圈：半高位置一圈细金属环
  const ring = new THREE.Mesh(new THREE.TorusGeometry(r * 0.74, 0.008, 8, 24), legMat);
  ring.rotation.x = Math.PI / 2;
  ring.position.set(cx, seatH * 0.34, cz);
  ring.castShadow = true;
  ring.receiveShadow = true;
  parent.add(ring);
}

/**
 * 软包餐椅：软垫坐面 + 微微后仰的弧形靠背 + 四条外撇细腿，正面朝 +Z。
 * 餐桌、圆餐桌自带的四把椅子都走这套，不再是平板凳拼出来的方块椅。
 */
function diningChair(
  parent: THREE.Object3D,
  x: number,
  z: number,
  yaw: number,
  seatH: number,
  seatMat: Mat,
  frameMat: Mat,
  woodMat: Mat,
): void {
  const g = new THREE.Group();
  g.position.set(x, 0, z);
  g.rotation.y = yaw;
  parent.add(g);
  const cw = 0.44;
  const cd = 0.42;
  // 坐垫：软包 + 底下一圈硬托
  rbox(g, cw, 0.07, cd, seatMat, 0, seatH - 0.035, 0, 0.03);
  rbox(g, cw * 0.96, 0.026, cd * 0.96, woodMat, 0, seatH - 0.078, 0, 0.018);
  // 靠背：上沿收圆的软包弧背，微微后仰，两根细背柱落在坐垫后沿
  const back = new THREE.Group();
  back.position.set(0, seatH, -cd / 2 + 0.035);
  back.rotation.x = -0.12;
  g.add(back);
  rbox(back, cw * 0.96, 0.3, 0.055, seatMat, 0, 0.19, 0, 0.032);
  rbox(back, cw * 0.82, 0.07, 0.075, seatMat, 0, 0.325, 0.006, 0.032);
  for (const sx of [-1, 1]) box(back, 0.024, 0.26, 0.024, frameMat, sx * cw * 0.36, 0.11, -0.032);
  // 四条微外撇细腿
  for (const sx of [-1, 1]) for (const sz of [-1, 1]) {
    const l = cyl(g, 0.013, 0.021, seatH - 0.05, frameMat,
      sx * (cw / 2 - 0.055), (seatH - 0.05) / 2, sz * (cd / 2 - 0.05), 8);
    l.rotation.z = sx * 0.07;
    l.rotation.x = -sz * 0.07;
  }
}

/**
 * 家具朝向只分「正面 / 反面」：不交换 W / D，只决定门、靠背、屏幕落在哪一侧。
 * 柜子、沙发、电视的正面在长边；床、马桶、蹲便器、洗烘套装、扫地机基站的正面在短边
 * （床尾 / 马桶前沿 / 蹲坑前端 / 舱门面 / 基站正面）。
 */
function furnitureOrientation(kind: string, w: number, d: number, flipped: boolean) {
  const frontOnShortSide =
    kind === 'Bed' ||
    kind === 'Toilet' ||
    kind === 'SquatToilet' ||
    kind === 'WasherDryerStack' ||
    kind === 'RobotVacuum';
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
 * 嵌入式电器占掉柜门的位置：返回这台柜体横向被电器占住的区间（柜体本地 X，米）。
 * 编辑器里把洗碗机之类拖到柜子上就自动对齐进柜内，柜门在 3D 里让出这一段，
 * 否则门板会从电器正面「穿」出来，看着像柜门长在机器上。
 */
function builtInSpans(host: PlanFurniture, all: PlanFurniture[]): Array<[number, number]> {
  if (!all.length) return [];
  const spans: Array<[number, number]> = [];
  const hostCx = host.X + host.W / 2;
  if (Math.abs(host.Angle || 0) > 1) return [];
  for (const g of all) {
    if (g === host) continue;
    if (g.Kind !== 'Dishwasher') continue;
    if (Math.abs(g.Angle || 0) > 1) continue;
    // 高度差得太多说明不是同一层柜子
    if (Math.abs((g.Z || 0) - (host.Z || 0)) > 0.45) continue;
    const gCx = g.X + g.W / 2;
    const gCy = g.Y + g.D / 2;
    if (gCx < host.X - 0.06 || gCx > host.X + host.W + 0.06) continue;
    if (gCy < host.Y - 0.06 || gCy > host.Y + host.D + 0.06) continue;
    spans.push([gCx - g.W / 2 - hostCx, gCx + g.W / 2 - hostCx]);
  }
  return spans;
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
    case 'WallCabinet':
    case 'MirrorCabinet':
    case 'ShowerHead':
    // 洞洞板是挂墙件：离地高度跟层高走
    case 'Pegboard':
    // 风管机、灯带是贴顶的：层高一改就跟着上下走，不会被留在半空
    case 'CeilingAc':
    case 'LightStrip':
    // 吸顶灯贴顶安装，跟着层高走
    case 'CeilingLamp':
      return true;
    case 'Tv':
      // 带底座的电视是落地摆件，只有 Z 抬起来的才是壁挂
      return (f.Z || 0) >= 0.65;
    default:
      return false;
  }
}

/** 能在编辑器里绑设备点位的灯具：3D 里按绑定设备的开关态亮灭。 */
const LAMP_KINDS = new Set(['LightStrip', 'PendantLamp', 'FloorLamp', 'TableLamp', 'CeilingLamp']);

/**
 * 到顶柜：存档高度按「贴存档层高」记（剖切样张里就是 1.05m），3D 把墙拉到设定层高时
 * 它们要跟着一起长、顶到墙顶，不能按普通家具的真实尺寸封顶缩放。
 */
export const FULL_HEIGHT_KINDS = new Set(['Wardrobe', 'Bookshelf', 'Sideboard', 'ShoeCabinet']);

/** 贴着墙顶装的件：存的高度到过户型墙顶就当它本来就是要贴顶的。 */
function isFlushCeiling(kind: string): boolean {
  return kind === 'LightStrip' || kind === 'CeilingAc' || kind === 'CeilingLamp';
}

export function buildFurniture(
  f: PlanFurniture,
  mats: Materials,
  wallHeight: number,
  verticalScale = 1,
  all: PlanFurniture[] = [],
  planTop = wallHeight,
): THREE.Group {
  const group = new THREE.Group();
  // 朝向只分正面 / 反面：W / D 是世界包围盒，翻转不交换；只换门、靠背、屏幕所在的一侧。
  const orient = furnitureOrientation(f.Kind, f.W, f.D, Boolean(f.Flipped));
  const W = orient.width;
  const D = orient.depth;
  const scaledH = f.H * verticalScale;
  // 到顶柜跟墙一起拉到设定层高；老方案里存过真实尺寸（如 2m 衣柜）的压回墙内，别穿出天花
  const H = FULL_HEIGHT_KINDS.has(f.Kind) ? Math.min(scaledH, wallHeight) : scaledH;
  // 贴顶件（灯带、风管机）存的 Z 就是「户型墙顶下沿」：老方案层高按剖切值记（1.05 m），
  // 默认高度又被 1.6 m 下限顶到墙外，而 3D 是按设定层高（2.7 m）拉墙的，直接用 Z 会悬在半空。
  // 只要存的高度到过户型墙顶，就直接贴到 3D 墙顶下沿。
  const flushTop = isFlushCeiling(f.Kind) && planTop > 0.5 && (f.Z || 0) >= planTop - 0.12;
  // 挂墙件的安装高度也跟着层高走，但别顶穿墙顶（层高压到 1m 时空调得跟着往下缩）。
  // 洞洞板、吊灯例外：它们存的是真实米数（编辑器按 3D 层高算的），再乘一次剖切比例就会被压回半空。
  const storedMount = f.Kind === 'Pegboard' || f.Kind === 'PendantLamp'
    ? (f.Z || 0)
    : flushTop
      ? wallHeight - H
      : (f.Z || 0) * verticalScale;
  const mountZ = isWallMounted(f)
    ? Math.max(0, Math.min(storedMount, wallHeight - H))
    : f.Z || 0;
  group.position.set(f.X + f.W / 2, mountZ, f.Y + f.D / 2);
  // 默认朝向 + 编辑器里转的角度一起算：和 2D 平面上的姿态保持一致
  group.rotation.y = THREE.MathUtils.degToRad(-(orient.angle + (f.Angle || 0)));
  group.userData.kind = f.Kind;

  // 绑了设备点位的灯具自带一份灯泡和灯罩材质：开关只动这一件，
  // 不会把全屋的灯一起点亮或熄灭，夜里关掉的灯罩也不会自己发亮。
  // 洞洞板的边框灯带也算一件灯：开了边框灯带才跟设备走。
  const lampLike = LAMP_KINDS.has(f.Kind)
    || (f.Kind === 'Pegboard' && Boolean(f.EdgeLight))
    || f.Kind === 'PcCase';
  const boundLamp = lampLike && Boolean(f.DeviceId);
  const bulbMat = boundLamp ? mats.bulb.clone() : mats.bulb;
  const shadeMat = boundLamp ? mats.lampShade.clone() : mats.lampShade;
  if (boundLamp) {
    bulbMat.userData = { ...bulbMat.userData, deviceBulb: true };
    group.userData.deviceId = f.DeviceId;
    group.userData.bulbMat = bulbMat;
    group.userData.shadeMat = shadeMat;
  }

  // 家具颜色不读户型里存的原色：所有方案、所有家具都按同一套色板出图，
  // 木作收在浅灰米色里，织物统一成冷蓝灰，不会再出现一套偏黄、一套偏灰。
  const soft = mats.fabric(FURNITURE.fabric);
  const cloth = mats.fabric(FURNITURE.fabricLight);
  const wood = mats.wood(FURNITURE.wood);
  const paleWood = mats.wood(FURNITURE.woodLight);
  const panel = mats.wood(FURNITURE.panel);
  const bedSoft = mats.fabric(FURNITURE.bedding);
  const rugMat = mats.rug(FURNITURE.rug);
  const rugInner = mats.rug(FURNITURE.rugInner);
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
      // 无把手：只留一道抽屉缝
      box(group, W * 0.78, 0.012, 0.01, dark, 0, H * 0.62, D / 2 + 0.005);
      break;
    }

    case 'Dresser': {
      rbox(group, W, H * 0.92, D, paleWood, 0, H * 0.46, 0, 0.025);
      box(group, W * 0.97, 0.025, D * 0.97, white, 0, H * 0.93, 0);
      for (let i = 0; i < 3; i += 1) {
        const y = H * (0.2 + i * 0.24);
        box(group, W * 0.88, H * 0.18, 0.012, panel, 0, y, D / 2 + 0.006);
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

    case 'Sideboard': {
      // 餐边柜：下柜（两侧平开门 + 中间一摞抽屉）、中间开放龛（深色背板、台面出檐）、上柜门。
      // 摆在餐厅靠墙时，龛和台面把上下两段柜门分开，不会看成一件大柜子。
      const lowerH = Math.min(Math.max(0.62, H * 0.4), Math.max(0.55, H - 0.8));
      const nicheH = Math.min(0.42, Math.max(0.22, H - lowerH - 0.4));
      const upperH = Math.max(0.24, H - lowerH - nicheH);

      // 门面按 0.5 m 一扇分叶：柜子变宽就加门，不是把一扇门拉长
      const doorRun = (cx: number, runW: number, doorH: number, y: number) => {
        const leaves = Math.max(1, Math.min(4, Math.round(runW / 0.5)));
        const gap = 0.006;
        const leafW = Math.max(0.06, (runW - 0.03 - gap * (leaves - 1)) / leaves);
        for (let i = 0; i < leaves; i += 1) {
          const dx = cx - runW / 2 + 0.015 + i * (leafW + gap) + leafW / 2;
          box(group, leafW, doorH, 0.02, white, dx, y, D / 2 + 0.011);
        }
      };

      // 下柜柜体 + 龛底那块伸出来的台面
      rbox(group, W, lowerH, D, paleWood, 0, lowerH / 2, 0, 0.02);
      box(group, W + 0.02, 0.035, D + 0.02, white, 0, lowerH + 0.0175, 0);

      // 中间一摞抽屉：柜子够宽才出，窄柜还是通排柜门
      const bankW = W >= 1.1 ? Math.min(0.62, W * 0.42) : 0;
      if (bankW > 0) {
        const sideW = (W - bankW) / 2;
        doorRun(-W / 2 + sideW / 2, sideW, lowerH * 0.9, lowerH * 0.5);
        doorRun(W / 2 - sideW / 2, sideW, lowerH * 0.9, lowerH * 0.5);
        const drawerH = (lowerH * 0.84) / 3;
        for (let i = 0; i < 3; i += 1) {
          const dy = lowerH * 0.08 + drawerH * (i + 0.5);
          box(group, bankW - 0.02, drawerH - 0.012, 0.02, panel, 0, dy, D / 2 + 0.011);
        }
      } else {
        doorRun(0, W, lowerH * 0.9, lowerH * 0.5);
      }

      // 开放龛：深色背板 + 两侧立板，龛里的东西直接落在台面上
      box(group, W, nicheH, 0.02, mats.plastic('#464c58'), 0, lowerH + nicheH / 2, -D / 2 + 0.014);
      for (const sx of [-1, 1]) {
        box(group, 0.022, nicheH, D, paleWood, sx * (W / 2 - 0.011), lowerH + nicheH / 2, 0);
      }

      // 上柜：一整件柜体 + 柜门，贴到层高
      rbox(group, W, upperH, D, paleWood, 0, H - upperH / 2, 0, 0.02);
      doorRun(0, W, upperH * 0.9, H - upperH / 2);
      break;
    }

    case 'ShoeCabinet': {
      // 到顶鞋柜：柜体从离地悬空一段一直做到层高，柜门上下分两段——
      // 下段放常穿鞋，上段储物，不再是一扇两米多高的整门
      const gapH = Math.min(0.18, Math.max(0.08, H * 0.1));
      const bodyH = Math.max(0.4, H - gapH);
      rbox(group, W, bodyH, D, paleWood, 0, gapH + bodyH / 2, 0, 0.02);
      // 悬空段只留背板和一块薄底板，前面空着
      box(group, W, gapH, 0.02, mats.plastic('#464c58'), 0, gapH / 2, -D / 2 + 0.014);
      box(group, W, 0.02, D, paleWood, 0, 0.01, 0);

      const leaves = Math.max(1, Math.min(4, Math.round(W / 0.45)));
      const gap = 0.006;
      const leafW = Math.max(0.06, (W - 0.03 - gap * (leaves - 1)) / leaves);
      // 下段按放鞋的高度取（最多 1 m），上段一直接到顶
      const lowerH = Math.min(1.0, Math.max(0.5, bodyH * 0.45));
      const rows: Array<[number, number]> = [
        [gapH, lowerH],
        [gapH + lowerH, bodyH - lowerH],
      ];
      for (const [y0, h] of rows) {
        if (h < 0.2) continue;
        const doorH = h * 0.94;
        // 无把手：上下两段之间留一道缝区分门叶
        for (let i = 0; i < leaves; i += 1) {
          const dx = -W / 2 + 0.015 + i * (leafW + gap) + leafW / 2;
          box(group, leafW, doorH, 0.02, white, dx, y0 + h / 2, D / 2 + 0.011);
        }
      }
      // 顶面收口板压到天花板
      box(group, W + 0.012, 0.03, D + 0.012, white, 0, H - 0.015, 0);
      break;
    }

    case 'BeanBag': {
      // 懒人沙发：摊在地上的软豆袋，没有硬框架——一大团坐垫 + 后侧鼓起来的靠背，
      // 前面再搭一块坐垫压出陷下去的坐窝。
      const r = Math.min(W, D) * 0.5;
      const bodyH = H * 0.94;
      // 主豆袋：压扁的球体，底面贴地
      const bag = put(group, new THREE.SphereGeometry(r, 26, 18), soft, 0, bodyH * 0.46, 0);
      bag.scale.set(1, bodyH / (2 * r), 1);
      // 后侧鼓起来的靠背
      const back = put(group, new THREE.SphereGeometry(r * 0.72, 22, 16), soft, 0, bodyH * 0.62, -D * 0.2);
      back.scale.set(1.02, 1.05, 0.9);
      // 坐窝：前面一块浅色软垫，压低一点，看出是坐进去的
      const seat = put(group, new THREE.SphereGeometry(r * 0.66, 22, 16), cloth, 0, bodyH * 0.5, D * 0.12);
      seat.scale.set(1, 0.42, 1);
      // 两侧鼓边
      for (const sx of [-1, 1]) {
        const side = put(group, new THREE.SphereGeometry(r * 0.4, 18, 12), cloth, sx * r * 0.66, bodyH * 0.42, D * 0.02);
        side.scale.set(0.7, 0.95, 1.1);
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
      // 意式椭圆茶几：大椭圆白岩板台面，下沿压一圈黄铜收边；底下是竖纹椭圆鼓座，
      // 台面和鼓座之间只靠一根内缩细颈托住，留出一道悬浮阴影缝。
      // 台面留白，什么都不放。
      const topT = 0.05;
      const rx = W / 2;
      const rz = D / 2;
      const brass = mats.plastic('#c7a873');
      // 台面：椭圆白岩板
      const slab = cyl(group, 1, 1, topT, white, 0, H - topT / 2, 0, 48);
      slab.scale.set(rx, 1, rz);
      // 台面下沿一圈黄铜收边（比台面略大一圈的薄椭圆盘）
      const trim = cyl(group, 1, 1, 0.016, brass, 0, H - topT - 0.006, 0, 48);
      trim.scale.set(rx * 1.012, 1, rz * 1.012);
      // 悬浮缝里的内缩连接颈
      const neckH = Math.max(0.05, H * 0.14);
      const neck = cyl(group, 1, 1, neckH, mats.plastic('#3f444d'), 0, H - topT - neckH / 2, 0, 36);
      neck.scale.set(rx * 0.46, 1, rz * 0.46);
      // 竖纹椭圆鼓座：深色芯 + 一圈浅木竖条，上下各压一圈黄铜沿
      const drumH = Math.max(0.08, H - topT - neckH + 0.02);
      const drumRx = rx * 0.6;
      const drumRz = rz * 0.6;
      const drum = cyl(group, 1, 1, drumH, mats.plastic('#454a53'), 0, drumH / 2, 0, 40);
      drum.scale.set(drumRx, 1, drumRz);
      const ribs = 44;
      for (let i = 0; i < ribs; i += 1) {
        const a = (i / ribs) * Math.PI * 2;
        cyl(group, 0.013, 0.013, drumH * 0.96, paleWood,
          Math.cos(a) * drumRx * 1.012, drumH / 2, Math.sin(a) * drumRz * 1.012, 8);
      }
      const rimTop = cyl(group, 1, 1, 0.016, brass, 0, drumH - 0.008, 0, 44);
      rimTop.scale.set(drumRx * 1.04, 1, drumRz * 1.04);
      const rimBot = cyl(group, 1, 1, 0.02, brass, 0, 0.01, 0, 44);
      rimBot.scale.set(drumRx * 1.05, 1, drumRz * 1.05);

      // 台面摆件：桌面留白，什么都不放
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
      // 极窄边框：正面只留一圈 4–6 mm 的细边，屏幕几乎铺满整块面板；
      // 机身由前面板和背后一块稍窄的电控盒叠成，总厚度仍按家具的深度走。
      const totalD = Math.max(0.02, D || 0.05);
      const bumpD = Math.max(0.01, totalD * 0.32);
      const bodyD = Math.max(0.012, totalD - bumpD);
      const zBody = totalD / 2 - bodyD / 2;
      const bezel = Math.max(0.0045, Math.min(0.006, Math.min(W, H) * 0.005));
      rbox(group, W, H, bodyD, dark, 0, H / 2, zBody, 0.004);
      // 屏幕：四边只让出极窄边框，玻璃比边框再凸出一点，看起来是一整块贴边的屏
      box(
        group,
        Math.max(0.05, W - bezel * 2),
        Math.max(0.05, H - bezel * 2),
        0.004,
        mats.screen,
        0,
        H / 2,
        totalD / 2 + 0.0015,
      );
      rbox(group, W * 0.56, H * 0.52, bumpD, dark, 0, H * 0.5, -totalD / 2 + bumpD / 2, 0.006);
      if ((f.Z || 0) < 0.65) {
        // 摆在柜面 / 桌上的带底座款：一根细颈托着屏，底下是一块扁长底座
        const neckH = Math.max(0.05, H * 0.15);
        rbox(group, Math.max(0.18, W * 0.3), 0.012, Math.max(0.18, totalD * 4), dark, 0, 0.008, 0.02, 0.006);
        box(group, 0.06, neckH, 0.022, dark, 0, 0.014 + neckH / 2, -0.002);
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
        const chairD = 0.44;
        const seatH = 0.45;
        for (const sx of [-1, 1]) for (const sz of [-1, 1]) {
          const cx = sx * W * 0.3;
          const cz = sz * (D / 2 + chairD / 2 + 0.16);
          diningChair(group, cx, cz, sz > 0 ? Math.PI : 0, seatH, cloth, dark, wood);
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
        const chairD = 0.44;
        const seatH = 0.45;
        // 椅面前沿塞进桌沿下面一点，俯视看着是一圈围坐，不是四张凳子杵在远处
        const ring = topR + chairD * 0.12;
        for (let i = 0; i < 4; i += 1) {
          const a = (i / 4) * Math.PI * 2 + Math.PI / 4;
          diningChair(group, Math.cos(a) * ring, Math.sin(a) * ring, Math.PI * 1.5 - a, seatH, cloth, dark, wood);
        }
      }
      break;
    }

    case 'KitchenIsland': {
      // 中岛台：白色岩板台面 + 两端落地瀑布边；两条长边都做镂空——台面两侧外挑、
      // 底下各让出一段腿位，柜体收在中间，柜体两面都贴竖条木饰面；台面不放别的东西，一侧外摆吧凳。
      const topT = 0.045;
      const bodyH = Math.max(0.1, H - topT);
      const seated = f.WithSeats !== false && H > 0.45;
      const knee = 0.24;
      const bodyD = Math.max(0.24, D - knee * 2);
      const bodyZ = 0;

      // 柜体（两条长边都往里收，前后各让出一段腿位）+ 台面外挑 + 两端瀑布边
      rbox(group, W - 0.02, bodyH, bodyD, paleWood, 0, bodyH / 2, bodyZ, 0.02);
      box(group, W + 0.06, topT, D + 0.06, white, 0, H - topT / 2, 0);
      for (const sx of [-1, 1]) {
        box(group, 0.045, H, D + 0.06, white, sx * (W / 2 + 0.0075), H / 2, 0);
      }
      // 两侧外挑台面的下沿各一道细白收边
      box(group, W, 0.03, 0.03, white, 0, H - topT - 0.015, D / 2 + 0.012);
      box(group, W, 0.03, 0.03, white, 0, H - topT - 0.015, -D / 2 - 0.012);

      // 柜体两面都做竖条木饰面：一排半圆木条，远看是细密竖纹
      const slatR = 0.016;
      const pitch = 0.05;
      const count = Math.max(3, Math.floor((W - 0.12) / pitch));
      const slatH = bodyH * 0.94;
      for (let i = 0; i < count; i += 1) {
        const sx = -W / 2 + 0.06 + pitch * (i + 0.5);
        cyl(group, slatR, slatR, slatH, wood, sx, slatH / 2 + 0.01, bodyD / 2 + 0.004, 10);
        cyl(group, slatR, slatR, slatH, wood, sx, slatH / 2 + 0.01, -bodyD / 2 - 0.004, 10);
      }

      // 台面留白：水槽、龙头一概不要，整块岩板干干净净。
      if (seated) {
        const seats = W > 1.7 ? 3 : 2;
        const seatH = Math.min(0.68, H - 0.16);
        for (let i = 0; i < seats; i += 1) {
          // 吧凳推进外挑的腿位里一点，俯视是一圈靠着岛台的坐席
          stoolAt(group, -W / 2 + (W * (i + 0.5)) / seats, D / 2 + 0.2, seatH, cloth, dark);
        }
      }
      break;
    }

    case 'Stool': {
      // 餐凳 / 吧凳：双层圆软包坐面 + 四根细腿 + 一圈脚踏
      stoolAt(group, 0, 0, H * 0.95, cloth, dark, Math.min(W, D) * 0.46);
      break;
    }

    case 'Chair': {
      // 电竞椅：五星脚带轮子 + 气压杆 + 加厚坐垫和两侧护翼 + 高靠背（带护翼、头枕、腰靠）。
      // 老户型里椅子 H 记的是椅背高度（0.45 左右），按真实电竞椅比例托个下限，别压成小板凳。
      const chH = Math.max(H, 0.95);
      const seatH = chH * 0.47;
      const backH = chH - seatH;
      const w = Math.max(0.42, W);
      const d = Math.max(0.42, D);
      const frameDark = mats.plastic('#33373f');
      const accent = mats.plastic('#4c5563');
      // 五星脚 + 轮子
      const footR = Math.min(0.32, Math.max(0.24, w * 0.52));
      for (let i = 0; i < 5; i += 1) {
        const a = (i / 5) * Math.PI * 2;
        const spoke = box(group, 0.045, 0.03, footR, frameDark,
          Math.cos(a) * footR * 0.5, 0.075, Math.sin(a) * footR * 0.5);
        spoke.rotation.y = Math.PI / 2 - a;
        put(group, new THREE.SphereGeometry(0.028, 10, 8), frameDark,
          Math.cos(a) * footR, 0.03, Math.sin(a) * footR);
      }
      // 气压杆 + 底座套筒
      cyl(group, 0.032, 0.042, Math.max(0.05, seatH - 0.09), metal, 0, 0.09 + Math.max(0.05, seatH - 0.09) / 2, 0, 16);
      cyl(group, 0.04, 0.05, 0.06, frameDark, 0, Math.max(0.07, seatH - 0.13), 0, 16);
      // 坐垫 + 两侧护翼
      rbox(group, w * 0.84, 0.1, d * 0.8, cloth, 0, seatH - 0.05, d * 0.04, 0.045);
      for (const sx of [-1, 1]) {
        rbox(group, w * 0.14, 0.075, d * 0.74, soft, sx * w * 0.4, seatH + 0.012, d * 0.04, 0.035);
      }
      // 扶手
      for (const sx of [-1, 1]) {
        box(group, 0.028, 0.2, 0.1, frameDark, sx * w * 0.45, seatH + 0.04, -d * 0.04);
        rbox(group, w * 0.1, 0.032, d * 0.5, frameDark, sx * w * 0.46, seatH + 0.15, d * 0.02, 0.016);
      }
      // 靠背：微微后仰的高靠背 + 两侧护翼 + 头枕 + 腰靠
      const back = new THREE.Group();
      back.position.set(0, seatH - 0.02, -d * 0.32);
      back.rotation.x = -0.1;
      group.add(back);
      rbox(back, w * 0.7, backH, 0.09, soft, 0, backH / 2, 0, 0.055);
      for (const sx of [-1, 1]) {
        rbox(back, w * 0.14, backH * 0.58, 0.13, cloth, sx * w * 0.37, backH * 0.42, 0.045, 0.045);
      }
      rbox(back, w * 0.84, 0.1, 0.11, cloth, 0, backH - 0.04, 0, 0.045);
      // 头枕
      rbox(back, w * 0.38, 0.12, 0.08, cloth, 0, backH - 0.16, 0.09, 0.04);
      // 腰靠
      rbox(back, w * 0.5, 0.1, 0.06, cloth, 0, backH * 0.3, 0.08, 0.03);
      // 靠背中间一条深色赛博饰条
      box(back, w * 0.1, backH * 0.34, 0.012, accent, 0, backH * 0.62, 0.05);
      break;
    }

    case 'KitchenCounter': {
      // 一字型橱柜：背面贴墙（-Z），进深固定 0.62m。
      const bodyH = H - 0.04;
      const backZ = -D / 2;
      const mainD = Math.min(D, 0.62);
      const mainFrontZ = backZ + mainD;
      const mainCz = backZ + mainD / 2;

      // 一段柜体：柜身 + 台面 + 门板（门朝 frontZ 那一侧）
      // 嵌进来的电器会占掉柜门的位置，被占住的那几扇门直接不出，电器自己的面板正好补上这块。
      const spans = builtInSpans(f, all);
      const taken = (x: number) => spans.some(([a, b]) => x > a - 0.02 && x < b + 0.02);
      const runBox = (cx: number, cz: number, w: number, d: number, frontZ: number, leaves: number) => {
        box(group, w, bodyH, d * 0.94, paleWood, cx, bodyH / 2, cz);
        box(group, w + 0.02, 0.04, d + 0.02, white, cx, H - 0.02, cz);
        const n = Math.max(1, Math.min(6, leaves));
        const dw = (w - 0.08) / n;
        for (let i = 0; i < n; i += 1) {
          const dx = cx - w / 2 + 0.04 + dw * (i + 0.5);
          if (taken(dx)) continue;
          box(group, dw - 0.025, bodyH * 0.82, 0.012, panel, dx, bodyH * 0.48, frontZ + 0.006);
        }
      };

      runBox(0, mainCz, W, mainD, mainFrontZ, Math.round(W / 0.6));

      // 水槽 / 灶眼：台面按宽度分三段，0 左 1 中 2 右，-1 不放
      const slotX = (at: number) => -W / 2 + W * (at === 0 ? 0.22 : at === 1 ? 0.5 : 0.78);

      if ((f.SinkAt ?? 1) >= 0) {
        const sx = slotX(f.SinkAt ?? 1);
        box(group, Math.min(0.55, W * 0.3), 0.02, mainD * 0.7, metal, sx, H + 0.002, mainCz);
        box(group, Math.min(0.45, W * 0.24), 0.012, mainD * 0.52, dark, sx, H + 0.012, mainCz);
        cyl(group, 0.018, 0.022, 0.24, metal, sx, H + 0.14, mainCz - mainD * 0.3, 10);
        const spout = cyl(group, 0.014, 0.014, 0.2, metal, sx, H + 0.26, mainCz - mainD * 0.18, 8);
        spout.rotation.x = Math.PI / 2;
      }

      if ((f.StoveAt ?? -1) >= 0) {
        const gx = slotX(f.StoveAt ?? -1);
        // 灶面：一块黑色玻璃面板 + 两个灶眼
        box(group, Math.min(0.62, W * 0.34), 0.018, mainD * 0.66, dark, gx, H + 0.008, mainCz);
        for (const ox of [-0.16, 0.16]) {
          cyl(group, 0.09, 0.09, 0.008, metal, gx + ox, H + 0.02, mainCz, 20);
          cyl(group, 0.05, 0.05, 0.012, dark, gx + ox, H + 0.024, mainCz, 16);
        }
      }
      break;
    }

    case 'WallCabinet': {
      // 吊柜：薄薄的柜体挂在高处，开一扇门对面就是台面
      const backZ = -D / 2;
      const mainD = Math.min(D, 0.36);
      const mainCz = backZ + mainD / 2;

      const spans = builtInSpans(f, all);
      const taken = (x: number) => spans.some(([a, b]) => x > a - 0.02 && x < b + 0.02);

      const leaf = (cx: number, cz: number, w: number, d: number, frontZ: number, leaves: number) => {
        rbox(group, w, H, d, paleWood, cx, H / 2, cz, 0.012);
        const n = Math.max(1, Math.min(6, leaves));
        const dw = (w - 0.06) / n;
        for (let i = 0; i < n; i += 1) {
          const dx = cx - w / 2 + 0.03 + dw * (i + 0.5);
          if (taken(dx)) continue;
          box(group, dw - 0.02, H * 0.86, 0.012, panel, dx, H * 0.47, frontZ + 0.006);
        }
      };

      leaf(0, mainCz, W, mainD, mainCz + mainD / 2, Math.round(W / 0.6));
      break;
    }

    case 'MirrorCabinet': {
      // 镜柜：一块薄柜体 + 一整面镜门 + 下方一条灯带，压在浴室柜台面上方
      const t = Math.max(0.1, D);
      rbox(group, W, H, t, paleWood, 0, H / 2, 0, 0.015);
      box(group, W * 0.95, H * 0.9, 0.006, mats.mirror, 0, H * 0.5, t / 2 + 0.004);
      box(group, W * 0.9, 0.012, 0.02, mats.bulb, 0, 0.012, t / 2 + 0.012);
      break;
    }

    case 'CeilingAc': {
      // 风管机：贴吊顶的一条薄长机箱，正面下缘一条通长出风口 + 导风叶片，
      // 底面再压一条深色风口面，从正面和仰角都能看见风口。
      const bodyH = Math.max(0.14, H);
      rbox(group, W, bodyH, D, white, 0, bodyH / 2, 0, 0.015);
      const outletW = W * 0.94;
      const outletH = Math.max(0.045, bodyH * 0.34);
      const outletY = outletH * 0.62;
      // 正面出风口：深色风口面压出机箱正面下缘
      box(group, outletW, outletH, 0.014, dark, 0, outletY, D / 2 + 0.004);
      // 导风叶片：风口里两道通长浅色叶片
      box(group, outletW * 0.96, 0.008, 0.02, metal, 0, outletY + outletH * 0.22, D / 2 + 0.009);
      box(group, outletW * 0.96, 0.008, 0.02, metal, 0, outletY - outletH * 0.24, D / 2 + 0.009);
      // 底面回风：机箱下方一条深色风口面（露出机箱底面）
      box(group, outletW, 0.008, D * 0.5, dark, 0, -0.004, -D * 0.06);
      break;
    }

    case 'LightStrip': {
      // 灯带：一条细长灯体，整条都是发光面——从 2.5D 俯视或侧面看都是一整条亮线，不是只露一点光。
      const h = Math.max(0.02, H);
      const d = Math.max(0.02, D);
      box(group, W, h, d, bulbMat, 0, h / 2, 0);
      // 下沿再压一条略薄的发光边，侧仰视时灯带下缘也亮着。
      box(group, W * 0.99, Math.max(0.008, h * 0.5), d * 1.12, bulbMat, 0, -h * 0.25, 0);
      // 绑了灯光控制器的灯带：沿整条铺一层柔光，开灯时整条一起亮；颜色由开关态控制。
      if (boundLamp) {
        const glowW = Math.max(0.2, W * 1.16);
        const glowD = Math.max(0.36, d * 6);
        const glowMat = new THREE.MeshBasicMaterial({
          map: stripGlowTexture(),
          transparent: true,
          opacity: 0,
          blending: THREE.AdditiveBlending,
          depthWrite: false,
          side: THREE.DoubleSide,
          toneMapped: false,
        });
        // 贴图是缓存共用的，别在销毁家具时顺手释放掉。
        glowMat.userData = { sharedMap: true };
        const glow = new THREE.Mesh(new THREE.PlaneGeometry(glowW, glowD), glowMat);
        glow.rotation.x = -Math.PI / 2;
        glow.position.y = -0.012;
        glow.renderOrder = 6;
        glow.castShadow = false;
        glow.receiveShadow = false;
        group.add(glow);
        group.userData.glowMat = glowMat;
      }
      break;
    }

    case 'Pegboard': {
      // 洞洞板：挂墙的一块薄板 + 细边框，板面密排小孔；开了边框灯带就沿板边亮一圈。
      // 板面分白、黑两种：黑板的边框压深一档，孔用浅一点的灰才看得出孔位。
      const t = Math.max(0.015, Math.min(D, 0.06));
      const boardZ = t / 2;
      const boardMat = f.DarkBoard ? mats.plastic('#23262c') : white;
      const trimMat = f.DarkBoard ? mats.plastic('#3a3f48') : paleWood;
      const holeColor = f.DarkBoard ? '#5b6270' : '#4a5060';
      rbox(group, W, H, t, boardMat, 0, H / 2, 0, 0.006);

      const frameW = Math.min(0.035, Math.max(0.018, Math.min(W, H) * 0.04));
      const frontZ = boardZ + 0.002;
      box(group, W, frameW, 0.008, trimMat, 0, frameW / 2, frontZ);
      box(group, W, frameW, 0.008, trimMat, 0, H - frameW / 2, frontZ);
      box(group, frameW, Math.max(0.01, H - frameW * 2), 0.008, trimMat, -W / 2 + frameW / 2, H / 2, frontZ);
      box(group, frameW, Math.max(0.01, H - frameW * 2), 0.008, trimMat, W / 2 - frameW / 2, H / 2, frontZ);

      // 孔按 6 cm 间距密排：一块板几百个孔，实例化一次画完，逐帧不卡。
      const pitch = 0.06;
      const innerW = W - frameW * 2 - 0.04;
      const innerH = H - frameW * 2 - 0.04;
      const cols = Math.min(30, Math.floor(innerW / pitch));
      const rows = Math.min(30, Math.floor(innerH / pitch));
      if (cols > 0 && rows > 0) {
        const radius = Math.min(0.012, Math.max(0.005, pitch * 0.16));
        const holes = new THREE.InstancedMesh(
          new THREE.CylinderGeometry(radius, radius, 0.008, 10),
          mats.plastic(holeColor),
          cols * rows,
        );
        const m = new THREE.Matrix4();
        const q = new THREE.Quaternion().setFromEuler(new THREE.Euler(Math.PI / 2, 0, 0));
        const one = new THREE.Vector3(1, 1, 1);
        const pos = new THREE.Vector3();
        const startX = -(cols * pitch) / 2 + pitch / 2;
        const startY = H / 2 - (rows * pitch) / 2 + pitch / 2;
        let n = 0;
        for (let i = 0; i < cols; i += 1) {
          for (let j = 0; j < rows; j += 1) {
            pos.set(startX + i * pitch, startY + j * pitch, frontZ + 0.004);
            m.compose(pos, q, one);
            holes.setMatrixAt(n, m);
            n += 1;
          }
        }
        holes.instanceMatrix.needsUpdate = true;
        holes.castShadow = false;
        holes.receiveShadow = false;
        // 实例化几何的包围球不会自动跟着矩阵走，关掉视锥剔除，转到侧面也不会整片孔消失
        holes.frustumCulled = false;
        group.add(holes);
      }

      // 边框灯带：沿板面四周一圈细灯管，压在边框前方，亮起来像一圈描边
      if (f.EdgeLight) {
        const lt = 0.014;
        const lz = boardZ + lt;
        box(group, W + lt, lt, lt, bulbMat, 0, H - lt / 2, lz);
        box(group, W + lt, lt, lt, bulbMat, 0, lt / 2, lz);
        box(group, lt, Math.max(lt, H - lt), lt, bulbMat, -W / 2 + lt / 2, H / 2, lz);
        box(group, lt, Math.max(lt, H - lt), lt, bulbMat, W / 2 - lt / 2, H / 2, lz);
      }
      break;
    }

    case 'WasherDryerStack': {
      // 洗烘套装：上下两台同尺寸机器，各自一个圆舱门和一条控制带
      const eachH = H / 2;
      for (let i = 0; i < 2; i += 1) {
        const cy = eachH * i + eachH / 2;
        const unit = eachH * 0.97;
        rbox(group, W, unit, D, white, 0, cy, 0, 0.028);
        // 舱门：深色玻璃圆门 + 一圈金属边
        const rim = cyl(group, Math.min(W * 0.3, unit * 0.34), Math.min(W * 0.3, unit * 0.34), 0.014, metal, 0, cy, D / 2 + 0.008, 24);
        rim.rotation.x = Math.PI / 2;
        const glass = cyl(group, Math.min(W * 0.24, unit * 0.27), Math.min(W * 0.24, unit * 0.27), 0.016, dark, 0, cy, D / 2 + 0.016, 24);
        glass.rotation.x = Math.PI / 2;
        // 顶部控制带 + 一枚指示灯
        box(group, W * 0.7, 0.012, 0.01, panel, 0, cy + unit * 0.42, D / 2 + 0.006);
        box(group, 0.02, 0.008, 0.006, mats.bulb, W * 0.28, cy + unit * 0.42, D / 2 + 0.012);
      }
      break;
    }

    case 'Dishwasher': {
      // 嵌入式洗碗机：机身塞进柜内，只有一块齐平的不锈钢面板露在柜门外
      const bodyH = H;
      box(group, W * 0.98, bodyH * 0.96, D * 0.92, dark, 0, bodyH / 2, -0.01);
      box(group, W * 0.96, bodyH * 0.9, 0.012, metal, 0, bodyH * 0.47, D / 2 - 0.004);
      // 顶部一条通长控制带，无拉手；一枚状态指示灯
      box(group, W * 0.9, 0.014, 0.012, dark, 0, bodyH * 0.88, D / 2 + 0.004);
      box(group, 0.03, 0.006, 0.006, mats.bulb, W * 0.4, bodyH * 0.92, D / 2 + 0.012);
      break;
    }

    case 'CountertopDishwasher': {
      // 桌面洗碗机：一台小方机，正面一块深色圆润的舱门
      const h = H;
      rbox(group, W, h, D, white, 0, h / 2, 0, Math.min(0.06, h * 0.18));
      const face = rbox(group, W * 0.74, h * 0.56, 0.012, dark, 0, h * 0.44, D / 2 + 0.004, 0.05);
      face.rotation.x = 0;
      box(group, W * 0.6, 0.01, 0.01, panel, 0, h * 0.86, D / 2 + 0.006);
      break;
    }

    case 'SquatToilet': {
      // 蹲便器：一块方形陶瓷踏板，中央向下收成长椭圆蹲坑，
      // 左右踏面各一排防滑横纹，坑后端留一个深的排水口（照参考图）。
      const t = 0.05;
      const porcelain = mats.porcelain;
      rbox(group, W, t, D, porcelain, 0, t / 2, 0, 0.012);

      // 左右踏面防滑横纹
      for (const sx of [-1, 1]) {
        for (let i = 0; i < 8; i += 1) {
          box(group, W * 0.22, 0.006, 0.014, mats.plastic('#c2cbd5'),
            sx * W * 0.32, t + 0.001, -D * 0.33 + (D * 0.66 * i) / 7);
        }
      }

      // 坑沿 → 内壁 → 坑底：一层层薄椭圆叠在板面上，从上面看就是向下收的坡
      const bowlZ = D * 0.04;
      const outer = cyl(group, W * 0.3, W * 0.3, 0.004, mats.plastic('#e8edf2'), 0, t + 0.002, bowlZ, 32);
      outer.scale.z = 1.65;
      const wall = cyl(group, W * 0.25, W * 0.25, 0.004, mats.plastic('#c9d2db'), 0, t + 0.0045, bowlZ, 32);
      wall.scale.z = 1.55;
      const pit = cyl(group, W * 0.2, W * 0.2, 0.004, mats.plastic('#9aa5b1'), 0, t + 0.007, bowlZ, 28);
      pit.scale.z = 1.5;
      // 后端深色排水口
      cyl(group, W * 0.07, W * 0.07, 0.005, dark, 0, t + 0.0095, bowlZ - D * 0.26, 20);
      break;
    }

    case 'ShowerHead': {
      // 花洒：贴墙一根横臂 + 一块圆形大花洒面 + 一条升降杆
      const armZ = -D / 2 + 0.09;
      box(group, 0.026, 0.026, 0.022, metal, 0, H * 0.5, -D / 2 + 0.012);
      box(group, 0.026, 0.026, Math.max(0.1, D * 0.7), metal, 0, H * 0.5, armZ);
      const head = cyl(group, Math.max(0.08, W * 0.34), Math.max(0.08, W * 0.34), 0.018, metal, 0, H * 0.5 - 0.012, D * 0.22, 26);
      head.rotation.x = 0;
      // 花洒面上的出水点：一圈细孔用一圈亮色环表示
      cyl(group, Math.max(0.06, W * 0.28), Math.max(0.06, W * 0.28), 0.004, mats.bulb, 0, H * 0.5 - 0.024, D * 0.22, 26);
      // 竖向升降杆
      cyl(group, 0.012, 0.012, Math.max(0.25, H * 0.9), metal, -W * 0.36, H * 0.45, -D / 2 + 0.02, 10);
      break;
    }

    case 'Fridge': {
      // 十字门冰箱：上面对开两扇冷藏门，下面对开两扇冷冻门，正面一道竖缝 + 一道横缝。
      rbox(group, W, H, D, white, 0, H / 2, 0, 0.04);
      const gap = 0.01;
      const splitY = H * 0.58;
      const doorT = 0.018;
      const halfW = (W - gap) / 2;
      const upH = splitY - gap / 2 - 0.012;
      const loH = H - splitY - gap / 2 - 0.012;
      const dz = D / 2 + doorT / 2 - 0.004;
      for (const sx of [-1, 1]) {
        rbox(group, halfW, upH, doorT, white, sx * (gap / 2 + halfW / 2), H - upH / 2 - 0.012, dz, 0.02);
        rbox(group, halfW, loH, doorT, white, sx * (gap / 2 + halfW / 2), loH / 2 + 0.012, dz, 0.02);
      }
      // 十字门缝压深（无把手：两扇门纯平，只留十字缝）
      box(group, gap * 1.3, H - 0.03, 0.008, dark, 0, H / 2, D / 2 + 0.003);
      box(group, W - 0.04, gap * 1.2, 0.008, dark, 0, splitY, D / 2 + 0.003);
      break;
    }

    case 'ComputerDesk': {
      // 升降电脑桌：薄桌面 + 两侧两副升降立柱与落地脚，中间一道横梁，桌下留空、不带抽屉。
      const topT = 0.03;
      const legX = Math.max(0.18, W / 2 - 0.11);
      const colW = 0.07;
      const footH = 0.05;
      const underH = Math.max(0.3, H - topT);
      rbox(group, W, topT, D, paleWood, 0, H - topT / 2, 0, 0.012);
      // 桌面下沿一道压深收边，看出是薄板
      box(group, W * 0.985, 0.012, D * 0.985, mats.plastic('#cfd6dd'), 0, H - topT - 0.004, 0);
      for (const sx of [-1, 1]) {
        const x = sx * legX;
        // 落地脚：前后伸出的扁铁
        rbox(group, colW * 1.3, footH, D * 0.7, metal, x, footH / 2, 0, 0.012);
        // 外套筒
        rbox(group, colW, underH * 0.55, colW * 0.85, metal, x, footH * 0.8 + underH * 0.275, 0, 0.01);
        // 内升降柱
        rbox(group, colW * 0.6, underH * 0.52, colW * 0.58, mats.metalDark, x, H - topT * 1.4 - underH * 0.26, 0, 0.008);
        // 立柱顶端的电机盒
        rbox(group, colW * 1.5, 0.09, colW * 1.5, mats.plastic('#3c424b'), x, H - topT - 0.05, 0, 0.014);
      }
      // 底部横梁：两副立柱腿之间的连接管
      box(group, Math.max(0.1, legX * 2 - colW), 0.05, 0.05, metal, 0, footH + 0.05, 0);
      // 桌面下沿的升降控制板
      rbox(group, 0.2, 0.036, 0.06, dark, W * 0.26, H - topT - 0.032, D / 2 - 0.1, 0.012);
      break;
    }

    case 'PcCase': {
      // 海景房电脑主机：白色铝框 + 正面和侧面两块透光玻璃，里面一圈风扇灯。
      // 风扇环用 bulbMat 自发光：绑了设备点位时 bulbMat 是克隆件，设备开着才亮；不绑就常亮。
      const w = Math.max(0.3, W);
      const d = Math.max(0.24, D);
      const h = Math.max(0.3, H);
      const shellWhite = mats.plastic('#eef1f6');
      const innerDark = mats.plastic('#3a3f48');
      const footH = 0.035;
      const y0 = footH;
      const boxH = h - footH;
      // 四个橡胶脚垫
      for (const sx of [-1, 1]) for (const sz of [-1, 1]) {
        cyl(group, 0.02, 0.024, footH, mats.plastic('#2c3038'),
          sx * (w / 2 - 0.05), footH / 2, sz * (d / 2 - 0.05), 12);
      }
      // 顶板、底板、后背板、左侧板（白色）
      rbox(group, w, 0.024, d, shellWhite, 0, y0 + 0.012, 0, 0.012);
      rbox(group, w, 0.024, d, shellWhite, 0, h - 0.012, 0, 0.012);
      box(group, w, boxH - 0.05, 0.014, shellWhite, 0, y0 + boxH / 2, -d / 2 + 0.007);
      box(group, 0.014, boxH - 0.05, d, shellWhite, -w / 2 + 0.007, y0 + boxH / 2, 0);
      // 正面（+Z）和右侧（+X）两块全景玻璃
      box(group, w - 0.04, boxH - 0.07, 0.008, mats.glassSoft, 0, y0 + boxH / 2, d / 2 - 0.008);
      box(group, 0.008, boxH - 0.07, d - 0.04, mats.glassSoft, w / 2 - 0.008, y0 + boxH / 2, 0);
      // 四角立框（白色铝框）
      for (const sx of [-1, 1]) for (const sz of [-1, 1]) {
        box(group, 0.026, boxH, 0.026, shellWhite, sx * (w / 2 - 0.013), y0 + boxH / 2, sz * (d / 2 - 0.013));
      }
      // 底部电源仓盖板
      rbox(group, w * 0.92, 0.07, d * 0.9, shellWhite, 0, y0 + 0.06, 0, 0.012);
      // 主板（贴左侧板立着）+ CPU 冷头
      box(group, 0.014, boxH * 0.64, d * 0.68, innerDark, -w / 2 + 0.04, y0 + boxH * 0.56, -d * 0.06);
      box(group, 0.03, boxH * 0.18, 0.09, mats.metal, -w / 2 + 0.06, y0 + boxH * 0.62, -d * 0.02);
      // 显卡：从主板探出来的横插长卡，朝玻璃那面贴一块浅色饰板
      const gpuW = w * 0.62;
      const gpuX = -w / 2 + 0.05 + gpuW / 2;
      rbox(group, gpuW, 0.055, d * 0.72, mats.plastic('#dfe4ec'), gpuX, y0 + boxH * 0.34, 0, 0.012);
      box(group, 0.012, 0.036, d * 0.5, innerDark, gpuX + gpuW / 2, y0 + boxH * 0.34, 0);
      // 顶部冷排
      box(group, w * 0.7, 0.04, d * 0.36, mats.plastic('#e4e8ee'), -w * 0.06, h - 0.05, -d * 0.14);

      // 风扇：白色扇框 + 发光环 + 扇叶
      const fanR = Math.min(0.058, Math.min(d, boxH) * 0.18);
      const bladeMat = mats.plastic('#e9edf3');
      const fan = (axis: 'x' | 'z', x: number, y: number, z: number) => {
        const t = 0.026;
        const frameCyl = cyl(group, fanR, fanR, t, mats.plastic('#f2f5fa'), x, y, z, 22);
        const hub = cyl(group, fanR * 0.34, fanR * 0.34, t * 1.12, innerDark, x, y, z, 16);
        const ring = new THREE.Mesh(new THREE.TorusGeometry(fanR * 0.8, fanR * 0.14, 8, 26), bulbMat);
        ring.position.set(x, y, z);
        ring.castShadow = false;
        if (axis === 'z') {
          frameCyl.rotation.x = Math.PI / 2;
          hub.rotation.x = Math.PI / 2;
        } else {
          frameCyl.rotation.z = Math.PI / 2;
          hub.rotation.z = Math.PI / 2;
          ring.rotation.y = Math.PI / 2;
        }
        group.add(ring);
        for (let i = 0; i < 5; i += 1) {
          const a = (i / 5) * Math.PI * 2;
          if (axis === 'z') {
            const b = box(group, fanR * 0.52, fanR * 0.16, 0.006, bladeMat,
              x + Math.cos(a) * fanR * 0.45, y + Math.sin(a) * fanR * 0.45, z);
            b.rotation.z = a;
          } else {
            const b = box(group, 0.006, fanR * 0.16, fanR * 0.52, bladeMat,
              x, y + Math.sin(a) * fanR * 0.45, z + Math.cos(a) * fanR * 0.45);
            b.rotation.x = -a;
          }
        }
      };
      // 正面三把进风扇竖着排
      for (let i = 0; i < 3; i += 1) {
        fan('z', -w * 0.2, y0 + boxH * (0.26 + i * 0.25), d / 2 - 0.08);
      }
      // 侧面两把排风扇竖着排（透过侧玻璃看）
      for (let i = 0; i < 2; i += 1) {
        fan('x', w / 2 - 0.08, y0 + boxH * (0.36 + i * 0.32), -d * 0.06);
      }
      // 机顶一枚电源指示灯
      box(group, w * 0.1, 0.006, 0.008, bulbMat, w * 0.3, h + 0.004, d / 2 - 0.03);
      break;
    }

    case 'Toilet': {
      // 一体式智能马桶（照 ARROW 参考图）：真实马桶比例——总高约半米、机身比宽长得多。
      // 老方案里存的 H 有 0.72 的（按柜子记的），直接照用会立成垃圾桶，这里按真实高度封顶；
      // 深度不足时按宽度补长。座盖低、前脸大圆弧微微前倾；后部模块独立抬高、顶面斜盖深灰玻璃数显，
      // 左后肩一枚金属大圆旋钮。没有外露水箱。
      const porcelain = mats.porcelain;
      const seam = mats.plastic('#454b55');
      const rimMat = mats.plastic('#c9ced7');
      const glassMat = mats.plastic('#4c525d');
      const ledMat = mats.plastic('#eef4ff');
      const th = Math.min(Math.max(H, 0.42), 0.55);
      const tw = W;
      const td = Math.max(D, W * 1.55);
      const lidY = th * 0.74;

      // 机身：D 形截面（前脸圆弧、后沿略方），底部内收、往上渐鼓，到座盖高度收口
      loft(group, [
        { s: 0.000, zf: 0.395, zb: -0.415, hw: 0.395 },
        { s: 0.060, zf: 0.450, zb: -0.455, hw: 0.448 },
        { s: 0.260, zf: 0.482, zb: -0.478, hw: 0.476 },
        { s: 0.700, zf: 0.500, zb: -0.492, hw: 0.492 },
        { s: 1.000, zf: 0.494, zb: -0.490, hw: 0.487 },
      ], lidY, tw, td, porcelain, 56, 2.35);

      // 座盖：薄盖板微微前倾（前沿略低），下压一圈深色细缝
      const lidD = td * 0.60;
      const lidZ = td * 0.185;
      const seamG = roundedSlab(group, tw * 0.94, 0.012, lidD * 1.02, seam, 0, lidY + 0.006, lidZ, 2.35, 0.96);
      seamG.rotation.x = 0.05;
      const lidG = roundedSlab(group, tw * 0.92, 0.034, lidD, porcelain, 0, lidY + 0.028, lidZ, 2.35, 0.88);
      lidG.rotation.x = 0.05;

      // 后部模块：比机身略窄、独立抬到总高，前沿一道竖缝跟座盖分开
      const modD = td * 0.34;
      const modZ = -td * 0.325;
      const modH = th - lidY + 0.055;
      roundedSlab(group, tw * 0.965, modH, modD, porcelain, 0, th, modZ, 2.6, 0.9);
      box(group, tw * 0.9, 0.01, 0.008, seam, 0, lidY + 0.012, modZ + modD / 2 + 0.004);

      // 玻璃数显面板：盖在后模块顶面、向前倾斜，一圈细金属边框
      const glassG = new THREE.Group();
      glassG.position.set(0, th + 0.004, modZ + td * 0.01);
      glassG.rotation.x = 0.16;
      group.add(glassG);
      roundedSlab(glassG, tw * 0.92, 0.018, modD * 0.98, rimMat, 0, 0.009, 0, 2.8, 0.9);
      roundedSlab(glassG, tw * 0.885, 0.02, modD * 0.92, glassMat, 0, 0.012, 0, 2.8, 0.9);
      // 简化白色数显：三小段数码管 + 一枚状态点
      for (const dx of [-0.030, 0, 0.030]) {
        box(glassG, 0.016, 0.003, 0.005, ledMat, dx, 0.024, -0.010);
        box(glassG, 0.016, 0.003, 0.005, ledMat, dx, 0.024, 0.010);
      }
      cyl(glassG, 0.004, 0.004, 0.003, ledMat, 0.058, 0.024, 0, 10);

      // 左后肩的微凸安装面 + 金属大圆旋钮
      const knobY = th - modH * 0.45;
      const knobZ = modZ;
      rbox(group, 0.014, 0.09, 0.12, mats.plastic('#eef1f6'), -tw * 0.478, knobY, knobZ, 0.02);
      const knobOuter = cyl(group, 0.030, 0.030, 0.018, metal, -tw * 0.492, knobY, knobZ, 24);
      knobOuter.rotation.z = Math.PI / 2;
      const knobInner = cyl(group, 0.020, 0.020, 0.024, mats.plastic('#e7ecf3'), -tw * 0.497, knobY, knobZ, 20);
      knobInner.rotation.z = Math.PI / 2;
      const knobDot = cyl(group, 0.007, 0.007, 0.026, metal, -tw * 0.499, knobY, knobZ, 16);
      knobDot.rotation.z = Math.PI / 2;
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
      cyl(group, H * 0.11, H * 0.16, H * 0.2, shadeMat, 0, H * 0.84, 0, 24);
      put(group, new THREE.SphereGeometry(0.045, 12, 10), bulbMat, 0, H * 0.8, 0);
      break;
    }

    case 'TableLamp': {
      cyl(group, W * 0.32, W * 0.36, 0.025, dark, 0, 0.012, 0, 20);
      cyl(group, 0.012, 0.014, H * 0.52, metal, 0, H * 0.28, 0, 8);
      cyl(group, H * 0.18, H * 0.25, H * 0.36, shadeMat, 0, H * 0.7, 0, 20);
      put(group, new THREE.SphereGeometry(0.035, 12, 8), bulbMat, 0, H * 0.64, 0);
      break;
    }

    case 'PendantLamp': {
      const shadeH = Math.max(0.12, H);
      const cordH = Math.max(0.01, wallHeight - group.position.y - shadeH);
      cyl(group, 0.012, 0.012, cordH, dark, 0, shadeH + cordH / 2, 0, 8);
      cyl(group, 0.04, 0.09, 0.03, dark, 0, shadeH + cordH, 0, 16);
      cyl(group, Math.min(W, D) * 0.3, Math.min(W, D) * 0.52, shadeH, shadeMat, 0, shadeH / 2, 0, 24);
      put(group, new THREE.SphereGeometry(0.05, 12, 10), bulbMat, 0, shadeH * 0.35, 0);
      break;
    }

    case 'CeilingLamp': {
      // 吸顶灯：贴顶薄盘，简约不挂吊线；圆形出圆盘、方形出圆角方盘，下沿一整圈发光面
      const bodyH = Math.max(0.05, H);
      const square = Boolean(f.SquareLamp);
      if (square) {
        rbox(group, W, bodyH, D, white, 0, bodyH / 2, 0, 0.02);
        // 下沿发光面：比壳体略小一圈，压在壳体底面
        rbox(group, W * 0.88, 0.012, D * 0.88, bulbMat, 0, -0.004, 0, 0.015);
      } else {
        const r = Math.min(W, D) * 0.5;
        cyl(group, r, r, bodyH, white, 0, bodyH / 2, 0, 32);
        cyl(group, r * 0.82, r * 0.82, 0.012, bulbMat, 0, -0.004, 0, 32);
      }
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
      // 吸油烟机：下方集烟罩 + 上方风管，罩面一条通长操控面板（黑屏 + 一枚指示灯），
      // 罩底一块滤网面；面板和滤网之外不加把手、装饰线。
      const bodyH = Math.min(H * 0.34, 0.16);
      rbox(group, W, bodyH, D, white, 0, bodyH / 2, 0, 0.02);
      // 正面操控面板：贴在集烟罩朝室内一侧的整面深色带
      box(group, W * 0.9, bodyH * 0.42, 0.012, mats.screen, 0, bodyH * 0.55, D / 2 + 0.006);
      // 一枚状态指示灯
      box(group, 0.022, 0.01, 0.006, mats.bulb, W * 0.36, bodyH * 0.55, D / 2 + 0.014);
      // 罩底滤网：一块略深的平板
      box(group, W * 0.9, 0.012, D * 0.82, mats.plastic('#aeb8cc'), 0, 0.004, 0);
      const ductH = Math.max(0.01, H - bodyH);
      box(group, W * 0.52, ductH, D * 0.62, mats.plastic('#c6cede'), 0, bodyH + ductH / 2, -D * 0.1);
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

    case 'RobotVacuum': {
      // 扫地机基站：深色塔式基站，正面一块拉丝金属面板和一条细指示灯，
      // 底部向外伸出一块托板，扫地机收在塔身下面。
      const shell = mats.plastic('#23262c');
      const inner = mats.plastic('#2b2f36');
      const towerD = Math.max(0.18, D * 0.7);
      const towerBottom = 0.13;
      const baseH = 0.03;
      const towerH = Math.max(0.08, H - towerBottom);

      // 底盘 + 进站坡板
      rbox(group, W, baseH, D, shell, 0, baseH / 2, 0, 0.02);
      box(group, W * 0.92, 0.012, D * 0.24, shell, 0, baseH + 0.008, D / 2 - D * 0.12);
      // 塔体：贴后墙，底面留出让扫地机钻进去的空档
      rbox(group, W * 0.98, towerH, towerD, shell, 0, towerBottom + towerH / 2, -D / 2 + towerD / 2, 0.05);
      // 机顶浅色饰条
      box(group, W * 0.9, 0.008, towerD * 0.82, mats.metal, 0, H - 0.004, -D / 2 + towerD / 2);
      // 背面封板：塔身底下留的空档背面用整板封到地台，背面看过去不是悬空的
      const sealH = Math.max(0.02, towerBottom - baseH + 0.01);
      rbox(group, W * 0.98, sealH, towerD * 0.98, shell, 0, baseH + sealH / 2, -D / 2 + towerD / 2, 0.02);
      // 正面金属面板
      box(group, W * 0.8, towerH * 0.58, 0.008, inner, 0, towerBottom + towerH * 0.5, -D / 2 + towerD + 0.004);
      // 面板上方的一条细指示灯
      box(group, W * 0.14, 0.006, 0.004, mats.bulb, 0, towerBottom + towerH * 0.72, -D / 2 + towerD + 0.01);

      // 扫地机：深色圆盘，前脸一块传感器窗，顶面一截激光雷达
      const r = Math.max(0.09, Math.min(W * 0.45, D * 0.4));
      const robotH = Math.min(0.08, H * 0.15);
      const robotZ = D / 2 - r - 0.02;
      cyl(group, r, r, robotH, shell, 0, baseH + robotH / 2, robotZ, 36);
      box(group, r * 0.62, robotH * 0.36, 0.008, mats.screen, 0, baseH + robotH * 0.56, robotZ + r * 0.52);
      cyl(group, r * 0.24, r * 0.24, 0.018, inner, 0, baseH + robotH + 0.009, robotZ, 20);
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
      const mesh = put(group, geo, mats.curtainBlackout, 0, H / 2, 0);
      // 单独的窗帘家具按实心布帘画：不透明，和窗洞上的布帘同料，摆出来一眼就能看见，不会融进玻璃墙里。
      mesh.castShadow = false;
      mesh.receiveShadow = false;
      cyl(group, 0.016, 0.016, W + 0.06, metal, 0, H + 0.015, 0, 10).rotation.z = Math.PI / 2;
      break;
    }

    default: {
      rbox(group, W, H, D, soft, 0, H / 2, 0, 0.04);
      box(group, W * 0.92, 0.02, D * 0.92, white, 0, H, 0);
      break;
    }
  }

  // 棕 / 黑 / 白三档：给这一件家具的实色材质整体换成对应色系（玻璃、屏幕、灯罩、镜子、画保持原样）
  const tone = (f.Tone || 'Gray').toLowerCase();
  if (tone !== 'gray') applyFurnitureTone(group, mats, tone);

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

let cachedStripGlow: THREE.CanvasTexture | null = null;

/** 灯带整条柔光：中心暖白、往四周和两端柔和收干，配合细长平面拉成一整条光晕。 */
function stripGlowTexture(): THREE.CanvasTexture {
  if (cachedStripGlow) return cachedStripGlow;
  const size = 128;
  const canvas = document.createElement('canvas');
  canvas.width = size;
  canvas.height = size;
  const ctx = canvas.getContext('2d')!;
  const g = ctx.createRadialGradient(size / 2, size / 2, 2, size / 2, size / 2, size / 2);
  g.addColorStop(0, 'rgba(255, 231, 187, 0.9)');
  g.addColorStop(0.35, 'rgba(255, 211, 152, 0.45)');
  g.addColorStop(0.7, 'rgba(255, 194, 128, 0.14)');
  g.addColorStop(1, 'rgba(255, 186, 116, 0)');
  ctx.fillStyle = g;
  ctx.fillRect(0, 0, size, size);
  cachedStripGlow = new THREE.CanvasTexture(canvas);
  cachedStripGlow.colorSpace = THREE.SRGBColorSpace;
  return cachedStripGlow;
}

/**
 * 单件家具换色：只动实色标准材质（布艺、木作、台面、柜门、机身、五金），
 * 透明件、带贴图的画、会发光的屏幕 / 灯罩 / 灯泡、镜子都不参与。
 */
function applyFurnitureTone(group: THREE.Group, mats: Materials, tone: string): void {
  group.traverse((obj) => {
    if (!(obj instanceof THREE.Mesh)) return;
    const list = Array.isArray(obj.material) ? obj.material : [obj.material];
    let changed = false;
    const next = list.map((mat) => {
      if (!(mat instanceof THREE.MeshStandardMaterial)) return mat;
      if (mat === mats.mirror || mat.transparent || mat.map) return mat;
      if (mat.emissive.getHex() !== 0) return mat;
      changed = true;
      return mats.toned(mat, tone);
    });
    if (!changed) return;
    obj.material = Array.isArray(obj.material) ? next : next[0];
  });
}
