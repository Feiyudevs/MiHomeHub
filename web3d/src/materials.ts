import * as THREE from 'three';
import { hashString, parseColor, seededRandom } from './palette';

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
    // 3D 落地窗帘：布帘不透明，纱帘用低透明度叠在室内侧，两层一眼能分清。
    this.curtainBlackout = new THREE.MeshStandardMaterial({
      color: 0xb3bfd4,
      roughness: 0.95,
      metalness: 0,
      side: THREE.DoubleSide,
    });
    this.curtainSheer = new THREE.MeshStandardMaterial({
      color: 0xdae2ef,
      roughness: 0.9,
      metalness: 0,
      transparent: true,
      opacity: 0.32,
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
    return this.cachedStandard('solid', parseColor(color as string, '#d9d3c8'), 0.86);
  }

  fabric(color: string | THREE.Color): THREE.MeshStandardMaterial {
    const c = typeof color === 'string' ? parseColor(color) : color;
    return this.cachedStandard('fabric', c, 0.96);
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

  floor(colorHex: string, pattern: string): THREE.MeshStandardMaterial {
    const key = `floor:${colorHex}:${pattern}`;
    const hit = this.cache.get(key);
    if (hit) return hit as THREE.MeshStandardMaterial;

    // 地面统一是蓝灰：户型里的地板色只保留一点点倾向。
    // 明度压在 58%–70%，和参考图的地板（#7484AA / #99A4C4）同一档。
    const tint = parseColor(colorHex, '#aab8c7');
    const hsl = { h: 0, s: 0, l: 0 };
    tint.getHSL(hsl);
    hsl.s = Math.min(hsl.s, 0.22);
    hsl.l = Math.min(0.70, Math.max(0.58, hsl.l));
    tint.setHSL(hsl.h, hsl.s, hsl.l);
    const base = new THREE.Color(0x6a7fa8).lerp(tint, 0.12);
    const textureKey = `${pattern}:${base.getHexString()}`;
    let map = this.textures.get(textureKey);
    if (!map) {
      map = makeFloorTexture(base, pattern);
      // 2.5D 的地板纹理很大块：木地板约 0.5m 一条，瓷砖约 0.6m 一格。
      // ExtrudeGeometry 的 UV 按米走，这里直接把重复次数压下来。
      map.repeat.set(
        pattern === 'Tile' ? 0.6 : 1,
        pattern === 'Wood' ? 0.34 : pattern === 'Tile' ? 0.6 : 1,
      );
      this.textures.set(textureKey, map);
    }

    const mat = new THREE.MeshStandardMaterial({
      map,
      color: 0xffffff,
      roughness: pattern === 'Tile' ? 0.42 : 0.75,
      metalness: 0,
    });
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

function makeFloorTexture(base: THREE.Color, pattern: string): THREE.Texture {
  const size = 512;
  const canvas = document.createElement('canvas');
  canvas.width = size;
  canvas.height = size;
  const ctx = canvas.getContext('2d')!;
  const rand = seededRandom(hashString(`${pattern}:${base.getHexString()}`));
  const baseCss = `#${base.getHexString()}`;
  ctx.fillStyle = baseCss;
  ctx.fillRect(0, 0, size, size);

  if (pattern === 'Tile') {
    const cells = 3;
    const cell = size / cells;
    for (let y = 0; y < cells; y += 1) {
      for (let x = 0; x < cells; x += 1) {
        const shade = 0.94 + rand() * 0.1;
        const c = base.clone().multiplyScalar(shade);
        ctx.fillStyle = `#${c.getHexString()}`;
        ctx.fillRect(x * cell + 1.5, y * cell + 1.5, cell - 3, cell - 3);
      }
    }
    ctx.strokeStyle = 'rgba(255,255,255,0.14)';
    ctx.lineWidth = 1.4;
    for (let i = 0; i <= cells; i += 1) {
      const p = i * cell;
      ctx.beginPath();
      ctx.moveTo(p, 0);
      ctx.lineTo(p, size);
      ctx.stroke();
      ctx.beginPath();
      ctx.moveTo(0, p);
      ctx.lineTo(size, p);
      ctx.stroke();
    }
  } else if (pattern === 'Carpet') {
    for (let i = 0; i < 9000; i += 1) {
      const c = base.clone().multiplyScalar(0.9 + rand() * 0.18);
      ctx.fillStyle = `#${c.getHexString()}`;
      const x = rand() * size;
      const y = rand() * size;
      ctx.fillRect(x, y, 1.6, 1.6);
    }
  } else {
    // 木地板：6 条横向板，接缝错开，细木纹走向板长方向
    const planks = 6;
    const ph = size / planks;
    for (let row = 0; row < planks; row += 1) {
      const c = base.clone().multiplyScalar(0.95 + rand() * 0.08);
      ctx.fillStyle = `#${c.getHexString()}`;
      ctx.fillRect(0, row * ph, size, ph - 1);
      ctx.strokeStyle = 'rgba(42,56,74,0.1)';
      ctx.lineWidth = 1.2;
      ctx.beginPath();
      ctx.moveTo(0, row * ph + 0.5);
      ctx.lineTo(size, row * ph + 0.5);
      ctx.stroke();

      const seam = Math.floor(rand() * size);
      ctx.strokeStyle = 'rgba(42,56,74,0.09)';
      ctx.beginPath();
      ctx.moveTo(seam, row * ph);
      ctx.lineTo(seam, row * ph + ph);
      ctx.stroke();

      for (let g = 0; g < 7; g += 1) {
        const y = row * ph + 6 + rand() * (ph - 12);
        ctx.strokeStyle = `rgba(54,68,88,${0.02 + rand() * 0.035})`;
        ctx.beginPath();
        ctx.moveTo(0, y);
        for (let x = 0; x <= size; x += 32) {
          ctx.lineTo(x, y + Math.sin((x + row * 41) * 0.02) * 1.6);
        }
        ctx.stroke();
      }
    }
  }

  const tex = new THREE.CanvasTexture(canvas);
  tex.colorSpace = THREE.SRGBColorSpace;
  tex.wrapS = THREE.RepeatWrapping;
  tex.wrapT = THREE.RepeatWrapping;
  tex.anisotropy = 4;
  return tex;
}
