import * as THREE from 'three';

export const UI = {
  accent: 0x7c5cfc,
  accentLight: 0x6d5be3,
  warm: 0xffc46b,
  night: 0x0a0e16,
};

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
