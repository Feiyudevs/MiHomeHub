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
  readonly rail: THREE.MeshBasicMaterial;
  readonly railTop: THREE.MeshBasicMaterial;
  readonly curtain: THREE.MeshStandardMaterial;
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
    // 官方的开灯状态是暖奶油实墙；关灯状态再切成蓝紫半透明玻璃盒。
    this.wallSolid = new THREE.MeshStandardMaterial({
      color: 0xdde6ef,
      roughness: 0.9,
      metalness: 0,
      transparent: true,
      opacity: 0.22,
      side: THREE.DoubleSide,
    });
    this.wallTop = new THREE.MeshStandardMaterial({
      color: 0xf7fbff,
      roughness: 0.72,
      metalness: 0.02,
    });
    // 浅色版：整屋是一层偏白的蓝玻璃，不是暗色茶玻璃。
    this.wallGlass = new THREE.MeshPhysicalMaterial({
      color: 0x7b9bb8,
      metalness: 0.03,
      roughness: 0.2,
      transparent: true,
      opacity: 0.42,
      side: THREE.DoubleSide,
      depthWrite: false,
      clearcoat: 0.4,
      clearcoatRoughness: 0.16,
      envMapIntensity: 0.8,
      emissive: 0x8fb0ca,
      emissiveIntensity: 0.02,
    });
    this.wallGlassInner = new THREE.MeshPhysicalMaterial({
      color: 0xa1b9cc,
      metalness: 0.02,
      roughness: 0.26,
      transparent: true,
      opacity: 0.24,
      side: THREE.DoubleSide,
      depthWrite: false,
      clearcoat: 0.3,
      clearcoatRoughness: 0.18,
      envMapIntensity: 0.6,
    });
    this.windowGlass = new THREE.MeshPhysicalMaterial({
      color: 0x9bbad2,
      metalness: 0.03,
      roughness: 0.12,
      transparent: true,
      opacity: 0.3,
      side: THREE.DoubleSide,
      depthWrite: false,
      clearcoat: 0.5,
      clearcoatRoughness: 0.1,
      envMapIntensity: 0.8,
    });
    this.glass = new THREE.MeshPhysicalMaterial({
      color: 0xe6f2f6,
      metalness: 0,
      roughness: 0.12,
      transparent: true,
      opacity: 0.13,
      side: THREE.DoubleSide,
      depthWrite: false,
      clearcoat: 0.5,
      clearcoatRoughness: 0.12,
      envMapIntensity: 0.85,
    });
    this.glassSoft = new THREE.MeshPhysicalMaterial({
      color: 0xe8f1f4,
      metalness: 0,
      roughness: 0.2,
      transparent: true,
      opacity: 0.24,
      side: THREE.DoubleSide,
      depthWrite: false,
      envMapIntensity: 0.8,
    });
    this.frame = new THREE.MeshStandardMaterial({
      color: 0x353b44,
      roughness: 0.34,
      metalness: 0.72,
    });
    this.frameLight = new THREE.MeshStandardMaterial({
      color: 0xf7fafc,
      roughness: 0.45,
      metalness: 0.06,
    });
    this.frameBlue = new THREE.MeshStandardMaterial({
      color: 0xc2d5e4,
      roughness: 0.6,
      metalness: 0.04,
      emissive: 0x000000,
      emissiveIntensity: 0,
      transparent: true,
      opacity: 0.82,
    });
    // 浅色版窗框只保留一层很淡的冷蓝轮廓，不抢玻璃盒。
    this.rail = new THREE.MeshBasicMaterial({
      color: 0xdfeaf4,
      transparent: true,
      opacity: 0.38,
      depthWrite: false,
    });
    this.railTop = new THREE.MeshBasicMaterial({
      color: 0xf7fbff,
      transparent: true,
      opacity: 0.72,
      depthWrite: false,
    });
    this.curtain = new THREE.MeshStandardMaterial({
      color: 0xeef4fa,
      roughness: 0.94,
      metalness: 0,
      transparent: true,
      opacity: 0.58,
      side: THREE.DoubleSide,
    });
    this.metal = new THREE.MeshStandardMaterial({
      color: 0x9aa1a9,
      roughness: 0.26,
      metalness: 0.86,
    });
    this.metalDark = new THREE.MeshStandardMaterial({
      color: 0x30353d,
      roughness: 0.32,
      metalness: 0.7,
    });
    this.white = new THREE.MeshStandardMaterial({
      color: 0xe9ecef,
      roughness: 0.72,
      metalness: 0,
    });
    this.porcelain = new THREE.MeshStandardMaterial({
      color: 0xf2f4f5,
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
      color: 0x0c1016,
      roughness: 0.16,
      metalness: 0.2,
      emissive: 0x1d3348,
      emissiveIntensity: 0.55,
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
      color: 0x607890,
      roughness: 0.92,
      metalness: 0,
      emissive: 0x000000,
      emissiveIntensity: 0,
    });
    this.contact = new THREE.MeshBasicMaterial({
      map: makeContactTexture(),
      transparent: true,
      opacity: 0.24,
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
      this.rail,
      this.railTop,
      this.curtain,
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
    this.rail.dispose();
    this.railTop.dispose();
    this.curtain.dispose();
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

    // 2.5D 的地面统一是冷调浅灰，户型里的地板色只保留一点点倾向，
    // 避免每换一份方案地面就跳出一种饱和色。
    const base = new THREE.Color(0x66809a).lerp(
      parseColor(colorHex, '#66809a'),
      0.06,
    );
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
      roughness: pattern === 'Tile' ? 0.38 : 0.72,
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
      ctx.strokeStyle = 'rgba(65,48,34,0.1)';
      ctx.lineWidth = 1.2;
      ctx.beginPath();
      ctx.moveTo(0, row * ph + 0.5);
      ctx.lineTo(size, row * ph + 0.5);
      ctx.stroke();

      const seam = Math.floor(rand() * size);
      ctx.strokeStyle = 'rgba(65,48,34,0.09)';
      ctx.beginPath();
      ctx.moveTo(seam, row * ph);
      ctx.lineTo(seam, row * ph + ph);
      ctx.stroke();

      for (let g = 0; g < 7; g += 1) {
        const y = row * ph + 6 + rand() * (ph - 12);
        ctx.strokeStyle = `rgba(80,58,38,${0.02 + rand() * 0.035})`;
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
