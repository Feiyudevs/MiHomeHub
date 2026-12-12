import * as THREE from 'three';

export const UI = {
  accent: 0x5f88d8,
  accentLight: 0x4a74c9,
  warm: 0xffc46b,
  night: 0x0a0e16,
};

/**
 * 家具统一色板：3D 里不再跟随户型数据里存的家具原色，所有方案都按这一套出图。
 * 照浅色参考图取色：整套家具、家电是同一色相（H≈223°）的蓝灰阶梯，
 * 饱和度 18%–20%，明度只在 44%–68% 之间，间距均匀；近白只留给门板、窗框和台面。
 */
export const FURNITURE = {
  /** 床架、柜体、桌面这类大面积木作（L≈62%）。 */
  woodLight: '#8b96b1',
  /** 床头板、椅背、柜内隔板这类深一档的木作（L≈56%）。 */
  wood: '#7885a5',
  /** 更深的木色，只用来压边和点缀（L≈48%）。 */
  woodDeep: '#627093',
  /** 抽屉面、柜门面板，比柜体再亮一档（L≈68%）。 */
  panel: '#9da6be',
  /** 沙发、椅面的织物主色（L≈52%）。 */
  fabric: '#6c7a9d',
  /** 坐垫、靠包这类更浅的织物（L≈60%）。 */
  fabricLight: '#8590ad',
  /** 床品：比织物再亮一档，靠白色床单提亮（L≈64%）。 */
  bedding: '#919bb6',
  /** 地毯主色与内圈。 */
  rug: '#7986a4',
  rugInner: '#9da6be',
  /** 窗帘布面：比墙略深，半透明。 */
  curtain: '#b3bfd4',
  /** 花盆、花盆压边。 */
  pot: '#8b96b1',
  potRim: '#6c7a9d',
  /** 绿植：只保留一丝冷绿，仍压在灰调里。 */
  leaf: '#7f9296',
  stem: '#6f8286',
  /** 摆件书籍：同一色阶上的深浅穿插，不跳出蓝灰。 */
  books: ['#6b7794', '#5e6a85', '#8a94b2', '#79857e', '#98a2b8', '#6e7a95'],
} as const;

/** 把户型里已有的家具色拉回白模调：降饱和、提亮，保留一点原色倾向。 */
export function soften(color: THREE.Color, desaturate = 0.62, lift = 0.16): THREE.Color {
  const hsl = { h: 0, s: 0, l: 0 };
  color.getHSL(hsl);
  hsl.s *= 1 - desaturate;
  hsl.l += (1 - hsl.l) * lift;
  return new THREE.Color().setHSL(hsl.h, hsl.s, Math.min(0.98, hsl.l));
}

export function parseColor(value: string | null | undefined, fallback = '#d9d3c8'): THREE.Color {
  if (!value) return new THREE.Color(fallback);
  try {
    return new THREE.Color(value);
  } catch {
    return new THREE.Color(fallback);
  }
}

export function withAlpha(color: THREE.Color, alpha: number): string {
  const r = Math.round(color.r * 255);
  const g = Math.round(color.g * 255);
  const b = Math.round(color.b * 255);
  return `rgba(${r}, ${g}, ${b}, ${alpha})`;
}

/** 简易可复现随机，保证同样户型每次生成的纹理、书本颜色一致。 */
export function seededRandom(seed: number): () => number {
  let s = seed >>> 0;
  return () => {
    s = (s * 1664525 + 1013904223) >>> 0;
    return s / 4294967296;
  };
}

export function hashString(text: string): number {
  let h = 2166136261;
  for (let i = 0; i < text.length; i += 1) {
    h ^= text.charCodeAt(i);
    h = Math.imul(h, 16777619);
  }
  return h >>> 0;
}
