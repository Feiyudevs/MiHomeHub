import * as THREE from 'three';
import { parseColor } from './palette';

/**
 * 材质库：墙体、玻璃、金属共享，家具按颜色缓存。
 * 所有贴图都在本地用 Canvas 生成，离线可用，不依赖外部资源。
 */
export class Materials {
  private cache = new Map<string, THREE.Material>();
  private textures = new Map<string, THREE.Texture>();
  /** 共享材质集合：重载户型时只释放家具/窗帘这类一次性材质。 */
  readonly shared = new WeakSet<THREE.Material>();

  readonly wallSolid: THREE.MeshStandardMaterial;
  readonly wallTop: THREE.MeshStandardMaterial;
  readonly wallGlass: THREE.MeshPhysicalMaterial;
  readonly wallGlassInner: THREE.MeshPhysicalMaterial;
  readonly windowGlass: THREE.MeshPhysicalMaterial;
  readonly glass: THREE.MeshPhysicalMaterial;
  readonly glassSoft: THREE.MeshPhysicalMaterial;
  readonly frame: THREE.MeshStandardMaterial;
  readonly frameLight: THREE.MeshStandardMaterial;
  readonly frameBlue: THREE.MeshStandardMaterial;
  /** 窗框专用：隐隐约约的一道细边，不与墙线、窗帘抢视觉。 */
  readonly frameWindow: THREE.MeshStandardMaterial;
  readonly rail: THREE.MeshBasicMaterial;
  readonly railTop: THREE.MeshBasicMaterial;
  readonly curtain: THREE.MeshStandardMaterial;
  /** 落地窗帘的布帘：厚实不透光，合拢时完全挡住窗洞。 */
  readonly curtainBlackout: THREE.MeshStandardMaterial;
  /** 落地窗帘的纱帘：更靠室内一层，半透明，和布帘一起挂在同一扇窗前。 */
  readonly curtainSheer: THREE.MeshStandardMaterial;
  readonly metal: THREE.MeshStandardMaterial;
  readonly metalDark: THREE.MeshStandardMaterial;
  readonly white: THREE.MeshStandardMaterial;
  readonly porcelain: THREE.MeshStandardMaterial;
  readonly mirror: THREE.MeshStandardMaterial;
  readonly screen: THREE.MeshStandardMaterial;
  readonly lampShade: THREE.MeshStandardMaterial;
  readonly bulb: THREE.MeshStandardMaterial;
  readonly base: THREE.MeshStandardMaterial;
  readonly contact: THREE.MeshBasicMaterial;

  constructor() {
    // 参考图的玻璃墙是磨砂渐变：墙顶最浓、往下渐渐透明。
    // 用一张垂直渐变 alphaMap 统一控制，所有墙段共享。
    const wallFade = makeWallFadeTexture();
    this.textures.set('wall-fade', wallFade);

    // 实墙只兜底少数 Solid 隔墙：参考图里也是冷白，不再是奶油色。
    this.wallSolid = new THREE.MeshStandardMaterial({
      color: 0xe6ecf4,
      roughness: 0.92,
      metalness: 0,
      transparent: true,
      opacity: 0.94,
      side: THREE.DoubleSide,
    });
    this.wallTop = new THREE.MeshStandardMaterial({
      color: 0xf2f6fb,
      roughness: 0.8,
      metalness: 0.02,
    });
    // 磨砂白玻璃：上浓下淡，顶部接近奶白、底部快透空，靠白色顶线收边。
    this.wallGlass = new THREE.MeshPhysicalMaterial({
      color: 0xf3f8ff,
      metalness: 0,
      roughness: 0.34,
      transparent: true,
      opacity: 0.5,
      alphaMap: wallFade,
      side: THREE.DoubleSide,
      depthWrite: false,
      clearcoat: 0.18,
      clearcoatRoughness: 0.3,
      envMapIntensity: 0.55,
      emissive: 0x000000,
      emissiveIntensity: 0,
    });
    this.wallGlassInner = new THREE.MeshPhysicalMaterial({
      color: 0xf5faff,
      metalness: 0,
      roughness: 0.38,
      transparent: true,
      opacity: 0.34,
      alphaMap: wallFade,
      side: THREE.DoubleSide,
      depthWrite: false,
      clearcoat: 0.14,
      clearcoatRoughness: 0.32,
      envMapIntensity: 0.45,
    });
    this.windowGlass = new THREE.MeshPhysicalMaterial({
      color: 0xd6e8f7,
      metalness: 0,
      roughness: 0.1,
      transparent: true,
      opacity: 0.12,
      side: THREE.DoubleSide,
      depthWrite: false,
      clearcoat: 0.45,
      clearcoatRoughness: 0.14,
      envMapIntensity: 0.7,
    });
    this.glass = new THREE.MeshPhysicalMaterial({
      color: 0xe6f2fa,
      metalness: 0,
      roughness: 0.1,
      transparent: true,
      opacity: 0.1,
      side: THREE.DoubleSide,
      depthWrite: false,
      clearcoat: 0.45,
      clearcoatRoughness: 0.14,
      envMapIntensity: 0.8,
    });
    this.glassSoft = new THREE.MeshPhysicalMaterial({
      color: 0xe8f2f8,
      metalness: 0,
      roughness: 0.18,
      transparent: true,
      opacity: 0.18,
      side: THREE.DoubleSide,
      depthWrite: false,
      envMapIntensity: 0.7,
    });
    this.frame = new THREE.MeshStandardMaterial({
      color: 0x353b44,
      roughness: 0.34,
      metalness: 0.72,
    });
    this.frameLight = new THREE.MeshStandardMaterial({
      color: 0xe8eef8,
      roughness: 0.45,
      metalness: 0.06,
    });
    this.frameBlue = new THREE.MeshStandardMaterial({
      color: 0xd9e6f1,
      roughness: 0.55,
      metalness: 0.04,
      emissive: 0x000000,
      emissiveIntensity: 0,
      transparent: true,
      opacity: 0.9,
    });
    // 窗框压到最低存在感：只剩一点冷白细线，凑近才看清两列分格。
    this.frameWindow = new THREE.MeshStandardMaterial({
      color: 0xe9f1fa,
      roughness: 0.6,
      metalness: 0,
      transparent: true,
      opacity: 0.28,
      depthWrite: false,
    });
    // 浅色版窗框只保留一层很淡的冷蓝轮廓，不抢玻璃盒。
    this.rail = new THREE.MeshBasicMaterial({
      color: 0xf0f7ff,
      transparent: true,
      opacity: 0.14,
      depthWrite: false,
    });
    this.railTop = new THREE.MeshBasicMaterial({
      color: 0xf8fcff,
      transparent: true,
      opacity: 0.28,
      depthWrite: false,
    });
    this.curtain = new THREE.MeshStandardMaterial({
      color: 0xb3bfd4,
      roughness: 0.94,
      metalness: 0,
      transparent: true,
      opacity: 0.55,
      side: THREE.DoubleSide,
    });
    // 3D 落地窗帘：布帘不透明；纱帘半透明 + 交叉网纹，一眼看出是一层透光的纱。
    this.curtainBlackout = new THREE.MeshStandardMaterial({
      color: 0xb3bfd4,
      roughness: 0.95,
      metalness: 0,
      side: THREE.DoubleSide,
    });
    const sheerTex = makeSheerCurtainTexture();
    this.textures.set('curtain-sheer', sheerTex);
    this.curtainSheer = new THREE.MeshStandardMaterial({
      color: 0xffffff,
      map: sheerTex,
      roughness: 0.9,
      metalness: 0,
      transparent: true,
      opacity: 0.95,
      depthWrite: false,
      side: THREE.DoubleSide,
    });
    this.metal = new THREE.MeshStandardMaterial({
      color: 0x8b96ac,
      roughness: 0.3,
      metalness: 0.7,
    });
    this.metalDark = new THREE.MeshStandardMaterial({
      color: 0x4a5570,
      roughness: 0.38,
      metalness: 0.55,
    });
    // 家电、门板、台面的"白"其实是一档亮蓝灰（L≈84%），不是纯白。
    this.white = new THREE.MeshStandardMaterial({
      color: 0xcdd5e4,
      roughness: 0.74,
      metalness: 0,
    });
    this.porcelain = new THREE.MeshStandardMaterial({
      color: 0xdce2ec,
      roughness: 0.22,
      metalness: 0.02,
    });
    this.mirror = new THREE.MeshStandardMaterial({
      color: 0xd7e3ea,
      roughness: 0.04,
      metalness: 1,
      envMapIntensity: 1.6,
    });
    this.screen = new THREE.MeshStandardMaterial({
      color: 0x0d131c,
      roughness: 0.18,
      metalness: 0.2,
      emissive: 0x17324c,
      emissiveIntensity: 0.35,
    });
    this.lampShade = new THREE.MeshStandardMaterial({
      color: 0xf6ecd9,
      roughness: 0.86,
      metalness: 0,
      emissive: 0xffcf8a,
      emissiveIntensity: 0.12,
      side: THREE.DoubleSide,
    });
    this.bulb = new THREE.MeshStandardMaterial({
      color: 0xfff4df,
      emissive: 0xffd394,
      emissiveIntensity: 2.2,
      roughness: 0.4,
    });
    this.base = new THREE.MeshStandardMaterial({
      color: 0x6b84ae,
      roughness: 0.95,
      metalness: 0,
      emissive: 0x000000,
      emissiveIntensity: 0,
    });
    this.contact = new THREE.MeshBasicMaterial({
      map: makeContactTexture(),
      transparent: true,
      opacity: 0.2,
      depthWrite: false,
      side: THREE.DoubleSide,
    });

    for (const mat of [
      this.wallSolid,
      this.wallTop,
      this.wallGlass,
      this.wallGlassInner,
      this.windowGlass,
      this.glass,
      this.glassSoft,
      this.frame,
      this.frameLight,
      this.frameBlue,
      this.frameWindow,
      this.rail,
      this.railTop,
      this.curtain,
      this.curtainBlackout,
      this.curtainSheer,
      this.metal,
      this.metalDark,
      this.white,
      this.porcelain,
      this.mirror,
      this.screen,
      this.lampShade,
      this.bulb,
      this.base,
      this.contact,
    ]) {
      this.shared.add(mat);
    }
  }

  dispose(): void {
    for (const mat of this.cache.values()) mat.dispose();
    for (const tex of this.textures.values()) tex.dispose();
    this.cache.clear();
    this.textures.clear();
    this.wallSolid.dispose();
    this.wallTop.dispose();
    this.wallGlass.dispose();
    this.wallGlassInner.dispose();
    this.windowGlass.dispose();
    this.glass.dispose();
    this.glassSoft.dispose();
    this.frame.dispose();
    this.frameLight.dispose();
    this.frameBlue.dispose();
    this.frameWindow.dispose();
    this.rail.dispose();
    this.railTop.dispose();
    this.curtain.dispose();
    this.curtainBlackout.dispose();
    this.curtainSheer.dispose();
    this.metal.dispose();
    this.metalDark.dispose();
    this.white.dispose();
    this.porcelain.dispose();
    this.mirror.dispose();
    this.screen.dispose();
    this.lampShade.dispose();
    this.bulb.dispose();
    this.base.dispose();
    this.contact.map?.dispose();
    this.contact.dispose();
  }

  /** 墙体剖切面材质：比墙身略深，剖切后能看出厚度。 */
  solid(color?: string | THREE.Color): THREE.MeshStandardMaterial {
    return this.cachedStandard('solid', parseColor(color as string, '#dbe3ec'), 0.86);
  }

  fabric(color: string | THREE.Color): THREE.MeshStandardMaterial {
    const c = typeof color === 'string' ? parseColor(color) : color;
    return this.cachedStandard('fabric', c, 0.96);
  }

  /**
   * 地毯专用：比普通布料多一层深度偏移。地毯顶面离地面光贴图只有 2~9mm，
   * 旋转视角时大三角形的深度插值会在这段距离里来回翻，地毯表面就会成片闪。
   */
  rug(color: string | THREE.Color): THREE.MeshStandardMaterial {
    const c = typeof color === 'string' ? parseColor(color) : color;
    const key = `rug:${c.getHexString()}`;
    const hit = this.cache.get(key);
    if (hit) return hit as THREE.MeshStandardMaterial;
    const mat = new THREE.MeshStandardMaterial({ color: c, roughness: 0.96, metalness: 0 });
    mat.polygonOffset = true;
    mat.polygonOffsetFactor = 0;
    mat.polygonOffsetUnits = -8;
    this.cache.set(key, mat);
    this.shared.add(mat);
    return mat;
  }

  wood(color: string | THREE.Color): THREE.MeshStandardMaterial {
    const c = typeof color === 'string' ? parseColor(color) : color;
    return this.cachedStandard('wood', c, 0.62);
  }

  plastic(color: string | THREE.Color): THREE.MeshStandardMaterial {
    const c = typeof color === 'string' ? parseColor(color) : color;
    return this.cachedStandard('plastic', c, 0.42);
  }

  door(color: string | THREE.Color): THREE.MeshStandardMaterial {
    const c = typeof color === 'string' ? parseColor(color) : color;
    return this.cachedStandard('door', c, 0.5);
  }

  floor(colorHex: string, pattern: string): THREE.MeshBasicMaterial {
    const key = `floor:${colorHex}:${pattern}`;
    const hit = this.cache.get(key);
    if (hit) return hit as THREE.MeshBasicMaterial;

    // 地面统一是中性冷灰：户型里的地板色只保留一点点倾向。
    // 明度压在 58%–70%，不铺砖缝 / 板缝 / 木纹，纯色一块。
    const tint = parseColor(colorHex, '#aab8c7');
    const hsl = { h: 0, s: 0, l: 0 };
    tint.getHSL(hsl);
    hsl.s = Math.min(hsl.s, 0.16);
    hsl.l = Math.min(0.70, Math.max(0.58, hsl.l));
    tint.setHSL(hsl.h, hsl.s, hsl.l);
    const base = new THREE.Color(0x93a0ae).lerp(tint, 0.12);
    // 地板是整屋一整片，必须是一体色：房间级点光源、开灯暖光贴图都会把它染成
    // 「这间亮那间暗」，只隔一道玻璃墙就看着像被切开。这里直接用不受光、不受影的纯色。
    const mat = new THREE.MeshBasicMaterial({
      color: base,
      // 地板是 ShapeGeometry 绕 X 轴转了 90° 铺平的，法线朝下：
      // 只画正面的话整片地板都会被背面剔除，看到的其实是下面那层深蓝楼板。
      side: THREE.DoubleSide,
    });
    mat.userData.dayColor = base.clone();
    this.cache.set(key, mat);
    this.shared.add(mat);
    return mat;
  }

  /** 抽象画：每个画框用同一张暖色渐变，不抢戏。 */
  art(): THREE.MeshStandardMaterial {
    const key = 'art';
    const hit = this.cache.get(key);
    if (hit) return hit as THREE.MeshStandardMaterial;
    const canvas = document.createElement('canvas');
    canvas.width = 256;
    canvas.height = 320;
    const ctx = canvas.getContext('2d')!;
    const grad = ctx.createLinearGradient(0, 0, 256, 320);
    grad.addColorStop(0, '#d9cdbb');
    grad.addColorStop(0.48, '#b7a58f');
    grad.addColorStop(1, '#7e8a92');
    ctx.fillStyle = grad;
    ctx.fillRect(0, 0, 256, 320);
    ctx.globalAlpha = 0.22;
    ctx.fillStyle = '#f4efe4';
    ctx.beginPath();
    ctx.arc(170, 110, 62, 0, Math.PI * 2);
    ctx.fill();
    ctx.fillStyle = '#6f6355';
    ctx.fillRect(28, 214, 200, 26);
    const tex = new THREE.CanvasTexture(canvas);
    tex.colorSpace = THREE.SRGBColorSpace;
    const mat = new THREE.MeshStandardMaterial({ map: tex, roughness: 0.9 });
    this.cache.set(key, mat);
    this.shared.add(mat);
    return mat;
  }

  /**
   * 家具配色专用克隆：基于共享底材质按棕 / 黑 / 白改色，原材质不动，
   * 同一档配色全屋共用一份，随材质库一起释放。
   */
  toned(base: THREE.MeshStandardMaterial, tone: string): THREE.MeshStandardMaterial {
    // 户型数据里 Tone 是 Brown / Black / White 这类首字母大写写法，统一转小写再比对和缓存
    const value = tone.toLowerCase();
    const key = `tone:${value}:${base.uuid}`;
    const hit = this.cache.get(key);
    if (hit) return hit as THREE.MeshStandardMaterial;
    const clone = base.clone();
    // 原材质上可能带着上一轮场景的昼夜缓存色，必须清掉，否则主题重排会把它拉回灰色
    clone.userData = { ...base.userData, tone: value };
    delete clone.userData.dayColor;
    delete clone.userData.nightColor;
    delete clone.userData.warmClone;
    delete clone.userData.nightBaseEmissive;
    applyToneColor(clone.color, value);
    this.cache.set(key, clone);
    this.shared.add(clone);
    return clone;
  }

  private cachedStandard(
    prefix: string,
    color: THREE.Color,
    roughness: number,
  ): THREE.MeshStandardMaterial {
    const key = `${prefix}:${color.getHexString()}`;
    const hit = this.cache.get(key);
    if (hit) return hit as THREE.MeshStandardMaterial;
    const mat = new THREE.MeshStandardMaterial({
      color,
      roughness,
      metalness: prefix === 'plastic' ? 0.06 : 0,
    });
    this.cache.set(key, mat);
    this.shared.add(mat);
    return mat;
  }
}

/**
 * 3D 里门扇的白（world.ts 的门面就差这一个色）：家具选「白」时按它取色，
 * 白柜、白桌子、白坐面和门看上去是同一种白，不再比门发灰、发蓝。
 */
const DOOR_WHITE = new THREE.Color(0xe8edf3);
const DOOR_WHITE_HSL = (() => {
  const hsl = { h: 0, s: 0, l: 0 };
  DOOR_WHITE.getHSL(hsl, THREE.SRGBColorSpace);
  return hsl;
})();

/**
 * 家具四档配色（棕 / 黑 / 白 / 灰）按明度关系重排：保留深浅层次，只换色相、饱和度和明暗区间。
 * 灰 = 默认色板，不经过这里（保持原样）。
 */
function applyToneColor(color: THREE.Color, tone: string): void {
  const hsl = { h: 0, s: 0, l: 0 };
  color.getHSL(hsl, THREE.SRGBColorSpace);
  const l = hsl.l;
  if (tone === 'white') {
    // 色相、饱和度直接取门色，明度贴着门白只按原材质深浅浮动一点点：
    // 柜面 / 柜门 / 坐面之间仍分得出层次，整体是一眼的白。
    hsl.h = DOOR_WHITE_HSL.h;
    hsl.s = DOOR_WHITE_HSL.s;
    hsl.l = DOOR_WHITE_HSL.l - (0.72 - Math.min(0.72, l)) * 0.06;
  } else if (tone === 'black') {
    hsl.h = 220 / 360;
    hsl.s = 0.045;
    hsl.l = Math.min(0.30, Math.max(0.035, l * 0.36));
  } else if (tone === 'brown') {
    hsl.h = 26 / 360;
    hsl.s = 0.36 + (1 - l) * 0.12;
    hsl.l = Math.min(0.72, Math.max(0.12, 0.08 + l * 0.62));
  }
  color.setHSL(hsl.h, hsl.s, hsl.l, THREE.SRGBColorSpace);
}

/** 玻璃墙垂直渐变：墙顶浓、墙脚淡，参考图那种磨砂玻璃盒的关键。 */
function makeWallFadeTexture(): THREE.CanvasTexture {
  const canvas = document.createElement('canvas');
  canvas.width = 4;
  canvas.height = 256;
  const ctx = canvas.getContext('2d')!;
  const grad = ctx.createLinearGradient(0, 0, 0, 256);
  // canvas 顶部对应墙面顶端（flipY 默认开启，v=1 在顶部）
  // 顶部不再拉满：墙顶保留渐变层次，但不再是近实色的奶白亮带。
  grad.addColorStop(0, '#c9c9c9');
  grad.addColorStop(0.45, '#bdbdbd');
  grad.addColorStop(0.8, '#969696');
  grad.addColorStop(1, '#6e6e6e');
  ctx.fillStyle = grad;
  ctx.fillRect(0, 0, 4, 256);
  return new THREE.CanvasTexture(canvas);
}

/**
 * 纱帘贴图：薄纱底 + 交错成 X 型的菱形网眼，平铺后一眼能认出这是透光的纱，不会和布帘混在一起。
 * 贴图自带透明通道，网格线比底纱亮得多，在深色玻璃盒和夜色里也看得清。
 */
function makeSheerCurtainTexture(): THREE.CanvasTexture {
  const size = 128;
  const canvas = document.createElement('canvas');
  canvas.width = size;
  canvas.height = size;
  const ctx = canvas.getContext('2d')!;
  // 底纱：淡淡的冷白，透出后面的窗与墙
  ctx.fillStyle = 'rgba(222, 233, 248, 0.34)';
  ctx.fillRect(0, 0, size, size);
  // 交叉网纹：两组 45° 斜线铺满整块，重复平铺后每格都是一个 X 型网眼
  const step = 64;
  ctx.strokeStyle = 'rgba(250, 253, 255, 0.95)';
  ctx.lineWidth = 4;
  ctx.lineCap = 'square';
  for (let k = -size; k <= size * 2; k += step) {
    ctx.beginPath();
    ctx.moveTo(k, 0);
    ctx.lineTo(k + size, size);
    ctx.stroke();
    ctx.beginPath();
    ctx.moveTo(k, 0);
    ctx.lineTo(k - size, size);
    ctx.stroke();
  }
  const tex = new THREE.CanvasTexture(canvas);
  tex.wrapS = THREE.RepeatWrapping;
  tex.wrapT = THREE.RepeatWrapping;
  tex.colorSpace = THREE.SRGBColorSpace;
  tex.anisotropy = 4;
  return tex;
}

function makeContactTexture(): THREE.CanvasTexture {
  const size = 256;
  const canvas = document.createElement('canvas');
  canvas.width = size;
  canvas.height = size;
  const ctx = canvas.getContext('2d')!;
  const g = ctx.createRadialGradient(size / 2, size / 2, 4, size / 2, size / 2, size / 2);
  g.addColorStop(0, 'rgba(12, 16, 24, 0.5)');
  g.addColorStop(0.55, 'rgba(12, 16, 24, 0.24)');
  g.addColorStop(1, 'rgba(12, 16, 24, 0)');
  ctx.fillStyle = g;
  ctx.fillRect(0, 0, size, size);
  const tex = new THREE.CanvasTexture(canvas);
  tex.colorSpace = THREE.SRGBColorSpace;
  return tex;
}
