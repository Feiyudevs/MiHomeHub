import * as THREE from 'three';

export const UI = {
  accent: 0x5f88d8,
  accentLight: 0x4a74c9,
  warm: 0xffc46b,
  night: 0x0a0e16,
};

/**
 * 家具统一色板：3D 里不再跟随户型数据里存的家具原色，所有方案都按这一套出图。
 * 灰色极简：整套家具、家电收在同一色相（H≈223°）的近中性灰阶梯里，
 * 饱和度压到 4% 左右只留一丝冷调，明度按 48%–68% 均匀铺开，近白只留给门板、窗框和台面。
 */
export const FURNITURE = {
  /** 床架、柜体、桌面这类大面积木作（L≈62%）。 */
  woodLight: '#979da8',
  /** 床头板、椅背、柜内隔板这类深一档的木作（L≈56%）。 */
  wood: '#868c96',
  /** 更深的木色，只用来压边和点缀（L≈48%）。 */
  woodDeep: '#727883',
  /** 抽屉面、柜门面板，比柜体再亮一档（L≈68%）。 */
  panel: '#a8aeb8',
  /** 沙发、椅面的织物主色（L≈52%）。 */
  fabric: '#7c838e',
  /** 坐垫、靠包这类更浅的织物（L≈60%）。 */
  fabricLight: '#9298a2',
  /** 床品：比织物再亮一档，靠白色床单提亮（L≈64%）。 */
  bedding: '#9da3ad',
  /** 地毯主色与内圈。 */
  rug: '#878d96',
  rugInner: '#a8aeb8',
  /** 窗帘布面：比墙略深，半透明。 */
  curtain: '#bec3cb',
  /** 花盆、花盆压边。 */
  pot: '#979da8',
  potRim: '#7c838e',
  /** 绿植：只保留一丝冷绿，仍压在灰调里。 */
  leaf: '#83898d',
  stem: '#747a7d',
  /** 摆件书籍：同一色阶上的深浅穿插，不跳出灰阶。 */
  books: ['#787e88', '#6a7079', '#969ca6', '#7a8085', '#a1a7b1', '#7a8089'],
} as const;

/** 把户型里已有的家具色拉回白模调：降饱和、提亮，保留一点原色倾向。 */
export function soften(color: THREE.Color, desaturate = 0.62, lift = 0.16): THREE.Color {
  const hsl = { h: 0, s: 0, l: 0 };
  color.getHSL(hsl);
  hsl.s *= 1 - desaturate;
  hsl.l += (1 - hsl.l) * lift;
  return new THREE.Color().setHSL(hsl.h, hsl.s, Math.min(0.98, hsl.l));
}

export function parseColor(value: string | null | undefined, fallback = '#dbe3ec'): THREE.Color {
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
