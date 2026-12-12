import type { PlanWall } from './types';

export interface RoomRect {
  cx: number;
  cz: number;
  w: number;
  h: number;
}

/**
 * 以某点为原点，向四个方向找最近的墙，得到这间房的矩形范围。
 * 真机户型常常只有一个多边形把整套房包住（房间名都在 RoomLabels 里），
 * 没有可用的房间边界，就用这道墙围出来的矩形近似「这间房」。
 */
export function roomRectAround(walls: PlanWall[], x: number, z: number): RoomRect {
  let xMin = -Infinity;
  let xMax = Infinity;
  let zMin = -Infinity;
  let zMax = Infinity;
  for (const wall of walls) {
    if (wall.Height < 1) continue;
    const from = Math.min(wall.From, wall.To);
    const to = Math.max(wall.From, wall.To);
    const pad = wall.Thickness / 2 + 0.06;
    if (wall.AlongX) {
      if (x < from - 0.01 || x > to + 0.01) continue;
      if (wall.At > z + 0.02) zMax = Math.min(zMax, wall.At - pad);
      else if (wall.At < z - 0.02) zMin = Math.max(zMin, wall.At + pad);
    } else {
      if (z < from - 0.01 || z > to + 0.01) continue;
      if (wall.At > x + 0.02) xMax = Math.min(xMax, wall.At - pad);
      else if (wall.At < x - 0.02) xMin = Math.max(xMin, wall.At + pad);
    }
  }
  const clampSpan = (v: number) => Math.min(Math.max(v, 1.8), 3.6);
  const w = clampSpan((Number.isFinite(xMin) && Number.isFinite(xMax) ? xMax - xMin : 5) - 0.12);
  const h = clampSpan((Number.isFinite(zMin) && Number.isFinite(zMax) ? zMax - zMin : 5) - 0.12);
  const center = (lo: number, hi: number, at: number, span: number) => {
    if (!Number.isFinite(lo) || !Number.isFinite(hi)) return at;
    const mid = (lo + hi) / 2;
    if (hi - lo <= span) return mid;
    return Math.min(Math.max(at, lo + span / 2), hi - span / 2);
  };
  return { cx: center(xMin, xMax, x, w), cz: center(zMin, zMax, z, h), w, h };
}

/** 点是否落在这个房间矩形里（可外扩一点，用来判断墙面归属）。 */
export function rectContains(rect: RoomRect, x: number, z: number, pad = 0): boolean {
  return (
    Math.abs(x - rect.cx) <= rect.w / 2 + pad &&
    Math.abs(z - rect.cz) <= rect.h / 2 + pad
  );
}
