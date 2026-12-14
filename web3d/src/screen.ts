import * as THREE from 'three';

const forward = new THREE.Vector3();
const offset = new THREE.Vector3();

/**
 * 在透视相机里保持指定屏幕像素大小所需的世界尺寸。
 * Sprite / 标签每帧按这个值缩放，就只随视角移动、不随远近缩放。
 */
export function worldSizeForPixels(
  position: THREE.Vector3,
  camera: THREE.PerspectiveCamera,
  viewportHeight: number,
  pixels: number,
): number {
  camera.getWorldDirection(forward);
  offset.subVectors(position, camera.position);
  const depth = Math.max(0.2, offset.dot(forward));
  const tan = Math.tan(THREE.MathUtils.degToRad(camera.fov) * 0.5);
  return ((pixels / Math.max(1, viewportHeight)) * 2 * depth * tan);
}
