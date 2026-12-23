import * as THREE from 'three';
import type { Bounds } from './types';
import { BASE_PLATE_TOP_Y } from './world';

/** 3D Home 天气场景：演示切换项（晴 / 雨 / 雪），后续可接真实天气自动切换。 */
export type WeatherMode = 'clear' | 'rain' | 'snow';

export const WEATHER_MODES: WeatherMode[] = ['clear', 'rain', 'snow'];

export interface WeatherAtmosphere {
  dayFog: number;
  nightFog: number;
  dayNear: number;
  dayFar: number;
  nightNear: number;
  nightFar: number;
  sunMul: number;
  hemiMul: number;
  rimMul: number;
  exposureMul: number;
}

const ATMOSPHERES: Record<WeatherMode, WeatherAtmosphere> = {
  clear: {
    dayFog: 0x5b80b8,
    nightFog: 0x121c31,
    dayNear: 60,
    dayFar: 210,
    nightNear: 40,
    nightFar: 170,
    sunMul: 1,
    hemiMul: 1,
    rimMul: 1,
    exposureMul: 1,
  },
  rain: {
    dayFog: 0x4a617c,
    nightFog: 0x0d1626,
    dayNear: 30,
    dayFar: 170,
    nightNear: 22,
    nightFar: 135,
    sunMul: 0.62,
    hemiMul: 0.9,
    rimMul: 0.72,
    exposureMul: 0.96,
  },
  snow: {
    dayFog: 0xa3bbd9,
    nightFog: 0x273b5c,
    dayNear: 26,
    dayFar: 165,
    nightNear: 20,
    nightFar: 135,
    sunMul: 0.68,
    hemiMul: 1.05,
    rimMul: 0.6,
    exposureMul: 1,
  },
};

export function normalizeWeather(value: unknown): WeatherMode {
  return value === 'rain' || value === 'snow' ? value : 'clear';
}

export function weatherAtmosphere(mode: WeatherMode): WeatherAtmosphere {
  return ATMOSPHERES[mode];
}

const RAIN_COUNT = 900;
const SNOW_COUNT = 1100;
const RAIN_WIND_X = 0.045;
const RAIN_WIND_Z = 0.02;
const SNOW_DRIFT_X = 0.2;
const SNOW_DRIFT_Z = -0.07;

// 地面水平以房子底板（buildBase 的板顶面）为准，稍微抬 6mm 避免和底板 z-fighting。
const GROUND_Y = BASE_PLATE_TOP_Y + 0.006;
const RAIN_SPLASH_CHANCE = 0.11;
const RIPPLE_COUNT = 72;
const SPLASH_COUNT = 180;
const SNOW_DEPTH = 0.16;
const SNOW_SETTLE_DEPTH = 0.08;
const SNOW_BUILD_RATE = 0.00833; // 约 2 分钟铺满
const SNOW_MELT_RAIN = 0.03;
const SNOW_MELT_CLEAR = 0.015;

export class WeatherSystem {
  private readonly group = new THREE.Group();
  private readonly rainGeometry = new THREE.BufferGeometry();
  private readonly rainMaterial: THREE.LineBasicMaterial;
  private readonly rainPositions = new Float32Array(RAIN_COUNT * 6);
  private readonly rainX = new Float32Array(RAIN_COUNT);
  private readonly rainY = new Float32Array(RAIN_COUNT);
  private readonly rainZ = new Float32Array(RAIN_COUNT);
  private readonly rainSpeed = new Float32Array(RAIN_COUNT);
  private readonly rainLength = new Float32Array(RAIN_COUNT);

  private readonly snowGeometry = new THREE.BufferGeometry();
  private readonly snowMaterial: THREE.ShaderMaterial;
  private readonly snowPositions = new Float32Array(SNOW_COUNT * 3);
  private readonly snowSizes = new Float32Array(SNOW_COUNT);
  private readonly snowAlphas = new Float32Array(SNOW_COUNT);
  private readonly snowX = new Float32Array(SNOW_COUNT);
  private readonly snowY = new Float32Array(SNOW_COUNT);
  private readonly snowZ = new Float32Array(SNOW_COUNT);
  private readonly snowSpeed = new Float32Array(SNOW_COUNT);
  private readonly snowPhase = new Float32Array(SNOW_COUNT);
  private readonly snowSway = new Float32Array(SNOW_COUNT);
  private readonly snowSwaySpeed = new Float32Array(SNOW_COUNT);

  // 雨滴落地：水面扩散涟漪 + 溅起的小水珠，都落在地面高度（房子底板顶面）。
  private readonly rippleGeometry = new THREE.BufferGeometry();
  private readonly rippleMaterial: THREE.ShaderMaterial;
  private readonly rippleCorners = new Float32Array(RIPPLE_COUNT * 4 * 2);
  private readonly ripplePositions = new Float32Array(RIPPLE_COUNT * 4 * 3);
  private readonly rippleAlphas = new Float32Array(RIPPLE_COUNT * 4);
  private readonly rippleX = new Float32Array(RIPPLE_COUNT);
  private readonly rippleZ = new Float32Array(RIPPLE_COUNT);
  private readonly rippleAge = new Float32Array(RIPPLE_COUNT);
  private readonly rippleLife = new Float32Array(RIPPLE_COUNT);
  private readonly rippleRadius = new Float32Array(RIPPLE_COUNT);
  private readonly rippleAlive = new Uint8Array(RIPPLE_COUNT);
  private readonly rippleLayer: THREE.Mesh;
  private rippleCursor = 0;

  private readonly splashGeometry = new THREE.BufferGeometry();
  private readonly splashMaterial: THREE.ShaderMaterial;
  private readonly splashPositions = new Float32Array(SPLASH_COUNT * 3);
  private readonly splashSizes = new Float32Array(SPLASH_COUNT);
  private readonly splashAlphas = new Float32Array(SPLASH_COUNT);
  private readonly splashVX = new Float32Array(SPLASH_COUNT);
  private readonly splashVY = new Float32Array(SPLASH_COUNT);
  private readonly splashVZ = new Float32Array(SPLASH_COUNT);
  private readonly splashAge = new Float32Array(SPLASH_COUNT);
  private readonly splashLife = new Float32Array(SPLASH_COUNT);
  private readonly splashAlive = new Uint8Array(SPLASH_COUNT);
  private readonly splashLayer: THREE.Points;
  private splashCursor = 0;

  // 积雪：一层贴着地面的软边积雪场，随降雪时间从零星雪斑长成成片雪层并微微鼓起。
  private readonly snowCoverGeometry: THREE.PlaneGeometry;
  private readonly snowCoverMaterial: THREE.ShaderMaterial;
  private readonly snowCover: THREE.Mesh;
  private snowMaskTexture: THREE.Texture;
  private snowAccum = 0;

  // 天空只保留光：晴天白天是暖色阳光柱，夜里换成冷色月光柱，不画太阳 / 月亮圆盘。
  private readonly beamsGroup = new THREE.Group();
  private readonly beamGeometry: THREE.PlaneGeometry;
  private readonly beamMaterial: THREE.MeshBasicMaterial;
  private readonly beamTexture: THREE.CanvasTexture;
  private readonly beamMeshes: THREE.Mesh[] = [];
  private readonly beamDefs: Array<{ bottom: THREE.Vector3; length: number; width: number }> = [];
  private readonly beamView = new THREE.Vector3();
  private readonly beamAxis = new THREE.Vector3();
  private readonly beamRight = new THREE.Vector3();
  private readonly beamNormal = new THREE.Vector3();
  private readonly beamMid = new THREE.Vector3();
  private readonly beamBasis = new THREE.Matrix4();
  private readonly skyForward = new THREE.Vector3();
  private readonly skyRight = new THREE.Vector3();
  private readonly skyUp = new THREE.Vector3();

  private mode: WeatherMode = 'clear';
  private night = false;
  private centerX = 0;
  private centerZ = 0;
  private span = 10;
  private halfW = 14;
  private halfD = 14;
  private houseHalfW = 0;
  private houseHalfD = 0;
  private roofY = 2.7;
  private topY = 14;
  private readonly blend = { rain: 0, snow: 0, sky: 1 };
  private readonly target = { rain: 0, snow: 0, sky: 1 };
  private readonly rainLayer: THREE.LineSegments;
  private readonly snowLayer: THREE.Points;

  constructor(scene: THREE.Scene, pixelRatio = 1) {
    this.group.name = 'weather';
    scene.add(this.group);

    // 雨：细密的小雨丝，收在一层 LineSegments 里一次绘制。
    this.rainGeometry.setAttribute('position', new THREE.BufferAttribute(this.rainPositions, 3));
    this.rainMaterial = new THREE.LineBasicMaterial({
      color: 0xcfe0f5,
      transparent: true,
      opacity: 0,
      depthWrite: false,
      fog: true,
    });
    const rain = new THREE.LineSegments(this.rainGeometry, this.rainMaterial);
    rain.name = 'weather-rain';
    rain.frustumCulled = false;
    rain.visible = false;
    rain.renderOrder = 6;
    this.group.add(rain);
    this.rainLayer = rain;

    // 雪：柔边圆点雪花，逐点尺寸 / 亮度不同，带一圈淡淡的柔光。
    this.snowGeometry.setAttribute('position', new THREE.BufferAttribute(this.snowPositions, 3));
    this.snowGeometry.setAttribute('aSize', new THREE.BufferAttribute(this.snowSizes, 1));
    this.snowGeometry.setAttribute('aAlpha', new THREE.BufferAttribute(this.snowAlphas, 1));
    this.snowMaterial = new THREE.ShaderMaterial({
      uniforms: {
        uColor: { value: new THREE.Color(0xffffff) },
        uOpacity: { value: 0 },
        uScale: { value: 520 * pixelRatio },
      },
      vertexShader: `
        attribute float aSize;
        attribute float aAlpha;
        uniform float uScale;
        varying float vFade;
        varying float vAlpha;
        void main() {
          vec4 mv = modelViewMatrix * vec4(position, 1.0);
          gl_Position = projectionMatrix * mv;
          gl_PointSize = clamp(aSize * uScale / max(1.0, -mv.z), 1.5, 30.0);
          vFade = clamp(1.35 - (-mv.z) / 85.0, 0.4, 1.0);
          vAlpha = aAlpha;
        }
      `,
      fragmentShader: `
        uniform vec3 uColor;
        uniform float uOpacity;
        varying float vFade;
        varying float vAlpha;
        void main() {
          float d = length(gl_PointCoord - 0.5);
          float core = smoothstep(0.26, 0.02, d);
          float halo = smoothstep(0.5, 0.12, d) * 0.42;
          float a = clamp(core + halo, 0.0, 1.0);
          if (a < 0.015) discard;
          gl_FragColor = vec4(uColor, a * uOpacity * vFade * vAlpha);
        }
      `,
      transparent: true,
      depthWrite: false,
    });
    const snow = new THREE.Points(this.snowGeometry, this.snowMaterial);
    snow.name = 'weather-snow';
    snow.frustumCulled = false;
    snow.visible = false;
    snow.renderOrder = 6;
    this.group.add(snow);
    this.snowLayer = snow;

    // 雨滴落地的涟漪：每滴一个贴地小方片，在片元里画一圈向外扩散的细水环。
    for (let i = 0; i < RIPPLE_COUNT; i++) {
      const base = i * 8;
      this.rippleCorners[base] = -1;
      this.rippleCorners[base + 1] = -1;
      this.rippleCorners[base + 2] = 1;
      this.rippleCorners[base + 3] = -1;
      this.rippleCorners[base + 4] = 1;
      this.rippleCorners[base + 5] = 1;
      this.rippleCorners[base + 6] = -1;
      this.rippleCorners[base + 7] = 1;
    }
    const rippleIndices = new Uint16Array(RIPPLE_COUNT * 6);
    for (let i = 0; i < RIPPLE_COUNT; i++) {
      const o = i * 6;
      const b = i * 4;
      rippleIndices[o] = b;
      rippleIndices[o + 1] = b + 2;
      rippleIndices[o + 2] = b + 1;
      rippleIndices[o + 3] = b;
      rippleIndices[o + 4] = b + 3;
      rippleIndices[o + 5] = b + 2;
    }
    this.rippleGeometry.setIndex(new THREE.BufferAttribute(rippleIndices, 1));
    this.rippleGeometry.setAttribute('position', new THREE.BufferAttribute(this.ripplePositions, 3));
    this.rippleGeometry.setAttribute('aCorner', new THREE.BufferAttribute(this.rippleCorners, 2));
    this.rippleGeometry.setAttribute('aAlpha', new THREE.BufferAttribute(this.rippleAlphas, 1));
    this.rippleMaterial = createRippleMaterial();
    const ripples = new THREE.Mesh(this.rippleGeometry, this.rippleMaterial);
    ripples.name = 'weather-rain-ripples';
    ripples.frustumCulled = false;
    ripples.visible = false;
    ripples.renderOrder = 5;
    this.group.add(ripples);
    this.rippleLayer = ripples;
    for (let i = 0; i < RIPPLE_COUNT; i++) this.rippleAge[i] = 1;

    // 雨滴溅起的小水珠：受重力落回地面，短促一蹦，让落雨有真实的“啧”一下。
    this.splashGeometry.setAttribute('position', new THREE.BufferAttribute(this.splashPositions, 3));
    this.splashGeometry.setAttribute('aSize', new THREE.BufferAttribute(this.splashSizes, 1));
    this.splashGeometry.setAttribute('aAlpha', new THREE.BufferAttribute(this.splashAlphas, 1));
    this.splashMaterial = createSplashMaterial();
    this.splashMaterial.uniforms.uScale.value = 520 * pixelRatio;
    const splashes = new THREE.Points(this.splashGeometry, this.splashMaterial);
    splashes.name = 'weather-rain-splash';
    splashes.frustumCulled = false;
    splashes.visible = false;
    splashes.renderOrder = 6;
    this.group.add(splashes);
    this.splashLayer = splashes;

    // 积雪层：铺在底板顶面高度，时间越久覆盖越满、表面越厚。
    this.snowCoverGeometry = new THREE.PlaneGeometry(1, 1, 48, 48);
    this.snowCoverGeometry.rotateX(-Math.PI / 2);
    this.snowCoverMaterial = createSnowCoverMaterial();
    this.snowMaskTexture = createBlankSnowMask();
    this.snowCoverMaterial.uniforms.uMask.value = this.snowMaskTexture;
    this.snowCover = new THREE.Mesh(this.snowCoverGeometry, this.snowCoverMaterial);
    this.snowCover.name = 'weather-snow-cover';
    this.snowCover.position.y = GROUND_Y;
    this.snowCover.frustumCulled = false;
    this.snowCover.visible = false;
    this.snowCover.renderOrder = 1;
    this.group.add(this.snowCover);

    // 阳光 / 月光柱：贴着镜头的柔边光片，边缘和两端都渐隐，不出现硬邦邦的几何边。
    this.beamTexture = createBeamTexture();
    this.beamGeometry = new THREE.PlaneGeometry(1, 1);
    this.beamMaterial = new THREE.MeshBasicMaterial({
      map: this.beamTexture,
      color: 0xffe2ad,
      transparent: true,
      opacity: 0,
      depthWrite: false,
      blending: THREE.AdditiveBlending,
      side: THREE.DoubleSide,
      fog: false,
    });
    this.beamsGroup.name = 'weather-beams';
    this.group.add(this.beamsGroup);
    for (let i = 0; i < 4; i++) {
      const mesh = new THREE.Mesh(this.beamGeometry, this.beamMaterial);
      mesh.renderOrder = 4;
      mesh.visible = false;
      mesh.frustumCulled = false;
      this.beamsGroup.add(mesh);
      this.beamMeshes.push(mesh);
    }

    this.initParticles();
    this.layoutBeams();
    this.syncVisuals();
  }

  /** 场景边界 / 层高变化后重新对齐粒子与光柱范围；房体上方留出“屋檐”，雨雪不落进室内。 */
  setBounds(
    bounds: Bounds,
    roofY: number,
    footprint?: ReadonlyArray<ReadonlyArray<{ X: number; Y: number }>>,
  ): void {
    this.centerX = bounds.centerX;
    this.centerZ = bounds.centerZ;
    this.houseHalfW = Math.max(0, bounds.width / 2) + 0.2;
    this.houseHalfD = Math.max(0, bounds.depth / 2) + 0.2;
    this.span = Math.max(bounds.width, bounds.depth, 6);
    this.halfW = this.span * 0.72 + 8;
    this.halfD = this.span * 0.72 + 8;
    this.roofY = Math.max(0, roofY);
    this.topY = Math.max(11, this.roofY + 8);
    this.group.position.set(this.centerX, 0, this.centerZ);
    const snowW = Math.max(16, bounds.width * 1.9 + 6);
    const snowD = Math.max(16, bounds.depth * 1.9 + 6);
    this.snowCover.scale.set(snowW, 1, snowD);
    this.snowCover.position.set(0, GROUND_Y, 0);
    this.rebuildSnowMask(bounds, footprint, snowW, snowD);
    this.initParticles();
    this.layoutBeams();
  }

  /** 按房间真实多边形生成积雪遮罩：屋里不长雪，房子外沿的凹口、拐角照样能积雪。 */
  private rebuildSnowMask(
    bounds: Bounds,
    footprint: ReadonlyArray<ReadonlyArray<{ X: number; Y: number }>> | undefined,
    snowW: number,
    snowD: number,
  ): void {
    const size = 1024;
    const canvas = document.createElement('canvas');
    canvas.width = size;
    canvas.height = size;
    const ctx = canvas.getContext('2d');
    if (ctx) {
      ctx.fillStyle = '#000';
      ctx.fillRect(0, 0, size, size);
      const px = (x: number) => ((x - this.centerX) / snowW + 0.5) * size;
      const py = (z: number) => ((z - this.centerZ) / snowD + 0.5) * size;
      ctx.save();
      // 墙线保持清晰的几何边界，不做模糊过渡：墙根的雪不该糊成一圈光晕。
      ctx.fillStyle = '#fff';
      ctx.beginPath();
      const polys = footprint && footprint.length
        ? footprint
        : [[
          { X: bounds.minX, Y: bounds.minY },
          { X: bounds.maxX, Y: bounds.minY },
          { X: bounds.maxX, Y: bounds.maxY },
          { X: bounds.minX, Y: bounds.maxY },
        ]];
      for (const poly of polys) {
        if (!poly.length) continue;
        ctx.moveTo(px(poly[0].X), py(poly[0].Y));
        for (let i = 1; i < poly.length; i++) ctx.lineTo(px(poly[i].X), py(poly[i].Y));
        ctx.closePath();
      }
      ctx.fill();
      ctx.restore();
    }
    const texture = new THREE.CanvasTexture(canvas);
    texture.flipY = false;
    texture.colorSpace = THREE.NoColorSpace;
    texture.minFilter = THREE.LinearFilter;
    texture.magFilter = THREE.LinearFilter;
    texture.wrapS = THREE.ClampToEdgeWrapping;
    texture.wrapT = THREE.ClampToEdgeWrapping;
    texture.needsUpdate = true;
    this.snowMaskTexture.dispose();
    this.snowMaskTexture = texture;
    this.snowCoverMaterial.uniforms.uMask.value = texture;
  }

  setRoofHeight(roofY: number): void {
    this.roofY = Math.max(0, roofY);
    this.topY = Math.max(11, this.roofY + 8);
  }

  setMode(mode: WeatherMode): void {
    this.mode = normalizeWeather(mode);
    this.target.rain = this.mode === 'rain' ? 1 : 0;
    this.target.snow = this.mode === 'snow' ? 1 : 0;
    this.target.sky = this.mode === 'clear' ? 1 : 0;
  }

  setNight(night: boolean): void {
    if (this.night === night) return;
    this.night = night;
    this.rainMaterial.color.set(night ? 0xa8c4f0 : 0xcfe0f5);
    (this.snowMaterial.uniforms.uColor.value as THREE.Color).set(night ? 0xe4efff : 0xffffff);
    this.beamMaterial.color.set(night ? 0xaecbff : 0xffdca6);
    (this.rippleMaterial.uniforms.uColor.value as THREE.Color).setHex(night ? 0xb9d4ff : 0xe4f1ff);
    this.rippleMaterial.uniforms.uOpacity.value = night ? 0.72 : 0.86;
    (this.splashMaterial.uniforms.uColor.value as THREE.Color).setHex(night ? 0xc4dcff : 0xf0f8ff);
    this.splashMaterial.uniforms.uOpacity.value = night ? 0.7 : 0.9;
    (this.snowCoverMaterial.uniforms.uColor.value as THREE.Color).setHex(night ? 0xd4e2f8 : 0xf1f6ff);
    (this.snowCoverMaterial.uniforms.uShade.value as THREE.Color).setHex(night ? 0x8ea6ca : 0xc4d4e8);
  }

  /** 每帧推进：雨雪飘落、光柱与日月就位，并平滑淡入淡出当前天气层。 */
  update(dt: number, elapsed: number, camera?: THREE.PerspectiveCamera, focus?: THREE.Vector3): void {
    const step = Math.min(0.05, Math.max(0, dt));
    const k = 1 - Math.exp(-step * 5.5);
    for (const key of ['rain', 'snow', 'sky'] as const) {
      this.blend[key] += (this.target[key] - this.blend[key]) * k;
      if (Math.abs(this.blend[key] - this.target[key]) < 0.004) this.blend[key] = this.target[key];
    }

    if (this.mode === 'snow') {
      // 持续降雪时慢慢铺满并鼓起；切到雨或晴后逐渐融化 / 被雨水冲掉。
      this.snowAccum = Math.min(1, this.snowAccum + step * SNOW_BUILD_RATE * Math.max(0.4, this.blend.snow));
    } else if (this.mode === 'rain') {
      this.snowAccum = Math.max(0, this.snowAccum - step * (SNOW_MELT_RAIN + this.snowAccum * 0.06));
    } else {
      this.snowAccum = Math.max(0, this.snowAccum - step * (SNOW_MELT_CLEAR + this.snowAccum * 0.035));
    }

    if (this.blend.rain > 0.004) this.updateRain(step);
    if (this.blend.snow > 0.004) this.updateSnow(step, elapsed);
    this.updateRipples(step);
    this.updateSplashes(step);
    this.updateSky(camera, focus);
    this.syncVisuals();
  }

  dispose(): void {
    this.rainGeometry.dispose();
    this.rainMaterial.dispose();
    this.snowGeometry.dispose();
    this.snowMaterial.dispose();
    this.rippleGeometry.dispose();
    this.rippleMaterial.dispose();
    this.splashGeometry.dispose();
    this.splashMaterial.dispose();
    this.snowCoverGeometry.dispose();
    this.snowCoverMaterial.dispose();
    this.snowMaskTexture.dispose();
    this.beamTexture.dispose();
    this.beamGeometry.dispose();
    this.beamMaterial.dispose();
    this.group.parent?.remove(this.group);
  }

  private initParticles(): void {
    for (let i = 0; i < RAIN_COUNT; i++) {
      const [x, z] = this.pickOutsideXZ();
      this.rainX[i] = x;
      this.rainY[i] = GROUND_Y + Math.random() * (this.topY - GROUND_Y);
      this.rainZ[i] = z;
      this.rainSpeed[i] = 8.5 + Math.random() * 4.5;
      this.rainLength[i] = 0.22 + Math.random() * 0.26;
    }
    this.writeRainPositions();

    for (let i = 0; i < SNOW_COUNT; i++) {
      const [x, z] = this.pickOutsideXZ();
      this.snowX[i] = x;
      this.snowY[i] = GROUND_Y + Math.random() * (this.topY - GROUND_Y);
      this.snowZ[i] = z;
      this.snowSpeed[i] = 0.6 + Math.random() * 0.8;
      this.snowPhase[i] = Math.random() * Math.PI * 2;
      this.snowSway[i] = 0.22 + Math.random() * 0.42;
      this.snowSwaySpeed[i] = 0.45 + Math.random() * 0.85;
      this.snowSizes[i] = 0.18 + Math.pow(Math.random(), 1.5) * 0.5;
      this.snowAlphas[i] = 0.55 + Math.random() * 0.45;
    }
    this.snowGeometry.attributes.aAlpha.needsUpdate = true;
    this.writeSnowPositions();
  }

  private layoutBeams(): void {
    const height = Math.max(this.topY + 16, 28);
    const scale = Math.max(0.95, this.span / 11);
    // 光柱落点围在房子四周，方向每帧按太阳 / 月亮所在的右上角对齐。
    const placements: Array<[number, number, number, number]> = [
      [-2.0, -1.6, 1.02, 6.2],
      [2.6, -0.8, 0.94, 5.2],
      [0.6, 2.2, 0.98, 4.6],
      [-2.8, 2.0, 0.86, 4.0],
    ];
    this.beamDefs.length = 0;
    for (const [bx, bz, stretch, width] of placements) {
      this.beamDefs.push({
        bottom: new THREE.Vector3(bx * scale, 0.35, bz * scale),
        length: height * stretch,
        width: width * scale,
      });
    }
  }

  private pickOutsideXZ(): [number, number] {
    let x = (Math.random() * 2 - 1) * this.halfW;
    let z = (Math.random() * 2 - 1) * this.halfD;
    for (let tryIndex = 0; tryIndex < 8 && this.insideHouse(x, z); tryIndex++) {
      x = (Math.random() * 2 - 1) * this.halfW;
      z = (Math.random() * 2 - 1) * this.halfD;
    }
    if (this.insideHouse(x, z)) {
      x = (x >= 0 ? 1 : -1) * Math.min(this.halfW, this.houseHalfW + 0.6 + Math.random() * 3);
    }
    return [x, z];
  }

  private insideHouse(x: number, z: number): boolean {
    return this.houseHalfW > 0 && this.houseHalfD > 0
      && Math.abs(x) <= this.houseHalfW && Math.abs(z) <= this.houseHalfD;
  }

  private updateRain(dt: number): void {
    const top = this.topY;
    for (let i = 0; i < RAIN_COUNT; i++) {
      let x = this.rainX[i] + RAIN_WIND_X * this.rainSpeed[i] * dt;
      let z = this.rainZ[i] + RAIN_WIND_Z * this.rainSpeed[i] * dt;
      let y = this.rainY[i] - this.rainSpeed[i] * dt;

      if (x > this.halfW) x -= this.halfW * 2;
      else if (x < -this.halfW) x += this.halfW * 2;
      if (z > this.halfD) z -= this.halfD * 2;
      else if (z < -this.halfD) z += this.halfD * 2;

      const hitRoof = y < this.roofY && this.insideHouse(x, z);
      if (y < GROUND_Y || hitRoof) {
        if (y < GROUND_Y && !hitRoof) {
          if (Math.random() < RAIN_SPLASH_CHANCE) this.spawnRainImpact(x, z);
          y += top - GROUND_Y;
        } else {
          const [nx, nz] = this.pickOutsideXZ();
          x = nx;
          z = nz;
          y = top * (0.86 + Math.random() * 0.14);
        }
      }
      this.rainX[i] = x;
      this.rainY[i] = y;
      this.rainZ[i] = z;
    }
    this.writeRainPositions();
  }

  private writeRainPositions(): void {
    const pos = this.rainPositions;
    for (let i = 0; i < RAIN_COUNT; i++) {
      const len = this.rainLength[i];
      const x = this.rainX[i];
      const y = this.rainY[i];
      const z = this.rainZ[i];
      const base = i * 6;
      pos[base] = x;
      pos[base + 1] = y;
      pos[base + 2] = z;
      pos[base + 3] = x + RAIN_WIND_X * len;
      pos[base + 4] = y - len;
      pos[base + 5] = z + RAIN_WIND_Z * len;
    }
    this.rainGeometry.attributes.position.needsUpdate = true;
  }

  private updateSnow(dt: number, elapsed: number): void {
    const top = this.topY;
    for (let i = 0; i < SNOW_COUNT; i++) {
      const phase = this.snowPhase[i];
      const swaySpeed = this.snowSwaySpeed[i];
      const sway = Math.sin(elapsed * swaySpeed + phase) * this.snowSway[i];
      let x = this.snowX[i] + (SNOW_DRIFT_X + sway) * dt;
      let z = this.snowZ[i] + (SNOW_DRIFT_Z + Math.cos(elapsed * swaySpeed * 0.8 + phase) * this.snowSway[i] * 0.55) * dt;
      let y = this.snowY[i] - this.snowSpeed[i] * dt;

      if (x > this.halfW) x -= this.halfW * 2;
      else if (x < -this.halfW) x += this.halfW * 2;
      if (z > this.halfD) z -= this.halfD * 2;
      else if (z < -this.halfD) z += this.halfD * 2;

      const hitRoof = y < this.roofY && this.insideHouse(x, z);
      // 雪越积越厚，雪花落到当前雪面高度就消失，露出下面已经叠起来的雪层。
      const settleY = GROUND_Y + this.snowAccum * SNOW_SETTLE_DEPTH;
      if (y < settleY || hitRoof) {
        if (y < settleY && !hitRoof) {
          y += top - GROUND_Y;
        } else {
          const [nx, nz] = this.pickOutsideXZ();
          x = nx;
          z = nz;
          y = top * (0.9 + Math.random() * 0.1);
        }
      }
      this.snowX[i] = x;
      this.snowY[i] = y;
      this.snowZ[i] = z;
    }
    this.writeSnowPositions();
  }

  private writeSnowPositions(): void {
    const pos = this.snowPositions;
    for (let i = 0; i < SNOW_COUNT; i++) {
      const base = i * 3;
      pos[base] = this.snowX[i];
      pos[base + 1] = this.snowY[i];
      pos[base + 2] = this.snowZ[i];
    }
    this.snowGeometry.attributes.position.needsUpdate = true;
  }

  /** 雨滴落到地面（房子底板顶面）：落点铺一圈向外扩散的水纹，同时蹦起几颗小水珠。 */
  private spawnRainImpact(x: number, z: number): void {
    const index = this.rippleCursor;
    this.rippleCursor = (index + 1) % RIPPLE_COUNT;
    this.rippleX[index] = x;
    this.rippleZ[index] = z;
    this.rippleAge[index] = 0;
    this.rippleLife[index] = 0.46 + Math.random() * 0.34;
    this.rippleRadius[index] = 0.15 + Math.random() * 0.2;
    this.rippleAlive[index] = 1;

    const drops = 2 + ((Math.random() * 2) | 0);
    for (let d = 0; d < drops; d++) {
      const slot = this.splashCursor;
      this.splashCursor = (slot + 1) % SPLASH_COUNT;
      const angle = Math.random() * Math.PI * 2;
      const spread = 0.26 + Math.random() * 0.5;
      const p = slot * 3;
      this.splashPositions[p] = x + (Math.random() - 0.5) * 0.04;
      this.splashPositions[p + 1] = GROUND_Y + 0.015;
      this.splashPositions[p + 2] = z + (Math.random() - 0.5) * 0.04;
      this.splashVX[slot] = Math.cos(angle) * spread;
      this.splashVY[slot] = 1.0 + Math.random() * 1.05;
      this.splashVZ[slot] = Math.sin(angle) * spread;
      this.splashAge[slot] = 0;
      this.splashLife[slot] = 0.26 + Math.random() * 0.16;
      this.splashSizes[slot] = 0.045 + Math.random() * 0.045;
      this.splashAlphas[slot] = 0.9;
      this.splashAlive[slot] = 1;
    }
    this.splashGeometry.attributes.position.needsUpdate = true;
    this.splashGeometry.attributes.aSize.needsUpdate = true;
    this.splashGeometry.attributes.aAlpha.needsUpdate = true;
  }

  private updateRipples(dt: number): void {
    let alive = 0;
    let dirty = false;
    // 贴着当前地面：下了雪之后水面落在雪层表面附近，不会被雪层完全盖住。
    const y = GROUND_Y + 0.012 + this.snowAccum * 0.06;
    for (let i = 0; i < RIPPLE_COUNT; i++) {
      if (!this.rippleAlive[i]) continue;
      this.rippleAge[i] += dt;
      if (this.rippleAge[i] >= this.rippleLife[i]) {
        this.rippleAlive[i] = 0;
        const a = i * 4;
        this.rippleAlphas[a] = 0;
        this.rippleAlphas[a + 1] = 0;
        this.rippleAlphas[a + 2] = 0;
        this.rippleAlphas[a + 3] = 0;
        dirty = true;
        continue;
      }
      alive++;
      dirty = true;
      const t = this.rippleAge[i] / this.rippleLife[i];
      const ease = 1 - (1 - t) * (1 - t);
      const radius = this.rippleRadius[i] * ease;
      const alpha = Math.pow(1 - t, 1.5) * 0.95;
      const cx = this.rippleX[i];
      const cz = this.rippleZ[i];
      const p = i * 12;
      const c = i * 8;
      for (let k = 0; k < 4; k++) {
        const ox = this.rippleCorners[c + k * 2] * radius;
        const oz = this.rippleCorners[c + k * 2 + 1] * radius;
        const base = p + k * 3;
        this.ripplePositions[base] = cx + ox;
        this.ripplePositions[base + 1] = y;
        this.ripplePositions[base + 2] = cz + oz;
        this.rippleAlphas[i * 4 + k] = alpha;
      }
    }
    if (dirty) {
      this.rippleGeometry.attributes.position.needsUpdate = true;
      this.rippleGeometry.attributes.aAlpha.needsUpdate = true;
    }
    this.rippleLayer.visible = alive > 0;
  }

  private updateSplashes(dt: number): void {
    let alive = 0;
    let dirty = false;
    for (let i = 0; i < SPLASH_COUNT; i++) {
      if (!this.splashAlive[i]) continue;
      this.splashAge[i] += dt;
      if (this.splashAge[i] >= this.splashLife[i]) {
        this.splashAlive[i] = 0;
        this.splashAlphas[i] = 0;
        dirty = true;
        continue;
      }
      const t = this.splashAge[i] / this.splashLife[i];
      this.splashVY[i] -= 7.2 * dt;
      const p = i * 3;
      this.splashPositions[p] += this.splashVX[i] * dt;
      this.splashPositions[p + 1] += this.splashVY[i] * dt;
      this.splashPositions[p + 2] += this.splashVZ[i] * dt;
      if (this.splashPositions[p + 1] <= GROUND_Y) {
        this.splashAlive[i] = 0;
        this.splashAlphas[i] = 0;
        dirty = true;
        continue;
      }
      alive++;
      this.splashAlphas[i] = Math.pow(1 - t, 1.3) * 0.9;
      dirty = true;
    }
    if (dirty) {
      this.splashGeometry.attributes.position.needsUpdate = true;
      this.splashGeometry.attributes.aAlpha.needsUpdate = true;
    }
    this.splashLayer.visible = alive > 0;
  }

  private updateSky(camera?: THREE.PerspectiveCamera, focus?: THREE.Vector3): void {
    if (!camera || !focus) return;
    this.skyForward.copy(focus).sub(camera.position).normalize();
    this.skyRight.crossVectors(this.skyForward, camera.up).normalize();
    this.skyUp.crossVectors(this.skyRight, this.skyForward).normalize();
    this.updateBeams(camera);
  }

  /** 光片绕自身轴线朝向镜头，方向统一从右上角斜落到房体，任意角度都不露硬边。 */
  private updateBeams(camera: THREE.PerspectiveCamera): void {
    this.beamView.set(
      camera.position.x - this.centerX,
      camera.position.y,
      camera.position.z - this.centerZ,
    );
    // 从落点指向太阳 / 月亮（画面右上方）的轴向量。
    this.beamAxis
      .copy(this.skyUp)
      .addScaledVector(this.skyRight, 0.44)
      .addScaledVector(this.skyForward, 0.12)
      .normalize();
    for (let i = 0; i < this.beamMeshes.length; i++) {
      const mesh = this.beamMeshes[i];
      const def = this.beamDefs[i];
      if (!def) continue;
      this.beamMid.copy(def.bottom).addScaledVector(this.beamAxis, def.length * 0.5);
      this.beamNormal.subVectors(this.beamView, this.beamMid);
      this.beamRight.crossVectors(this.beamAxis, this.beamNormal);
      if (this.beamRight.lengthSq() < 1e-6) this.beamRight.set(1, 0, 0);
      else this.beamRight.normalize();
      this.beamNormal.crossVectors(this.beamRight, this.beamAxis).normalize();
      this.beamBasis.makeBasis(this.beamRight, this.beamAxis, this.beamNormal);
      mesh.position.copy(this.beamMid);
      mesh.quaternion.setFromRotationMatrix(this.beamBasis);
      mesh.scale.set(def.width, def.length, 1);
    }
  }

  private syncVisuals(): void {
    const rainOn = this.blend.rain > 0.006;
    this.rainLayer.visible = rainOn;
    this.rainMaterial.opacity = (this.night ? 0.26 : 0.3) * this.blend.rain;

    const snowOn = this.blend.snow > 0.006;
    this.snowLayer.visible = snowOn;
    this.snowMaterial.uniforms.uOpacity.value = 0.95 * this.blend.snow;

    const coverOn = this.snowAccum > 0.002;
    this.snowCover.visible = coverOn;
    if (coverOn) this.snowCoverMaterial.uniforms.uAmount.value = this.snowAccum;

    const skyOn = this.blend.sky > 0.006;
    this.beamsGroup.visible = skyOn;
    const skyAmount = this.blend.sky;
    if (skyOn) {
      this.beamMaterial.opacity = (this.night ? 0.18 : 0.26) * skyAmount;
      for (const beam of this.beamMeshes) beam.visible = true;
    } else {
      for (const beam of this.beamMeshes) beam.visible = false;
    }
  }
}

function createBeamTexture(): THREE.CanvasTexture {
  const width = 128;
  const height = 512;
  const canvas = document.createElement('canvas');
  canvas.width = width;
  canvas.height = height;
  const ctx = canvas.getContext('2d');
  if (ctx) {
    // 横向：中间亮、两缘柔和渐隐；纵向：顶部柔起，向下慢慢散掉。
    const across = ctx.createLinearGradient(0, 0, width, 0);
    across.addColorStop(0, 'rgba(255, 255, 255, 0)');
    across.addColorStop(0.25, 'rgba(255, 255, 255, 0.1)');
    across.addColorStop(0.5, 'rgba(255, 255, 255, 0.72)');
    across.addColorStop(0.75, 'rgba(255, 255, 255, 0.1)');
    across.addColorStop(1, 'rgba(255, 255, 255, 0)');
    ctx.fillStyle = across;
    ctx.fillRect(0, 0, width, height);

    ctx.globalCompositeOperation = 'destination-in';
    const along = ctx.createLinearGradient(0, 0, 0, height);
    along.addColorStop(0, 'rgba(0, 0, 0, 0)');
    along.addColorStop(0.14, 'rgba(0, 0, 0, 0.85)');
    along.addColorStop(0.42, 'rgba(0, 0, 0, 0.42)');
    along.addColorStop(0.78, 'rgba(0, 0, 0, 0.12)');
    along.addColorStop(1, 'rgba(0, 0, 0, 0)');
    ctx.fillStyle = along;
    ctx.fillRect(0, 0, width, height);
  }
  const texture = new THREE.CanvasTexture(canvas);
  texture.colorSpace = THREE.SRGBColorSpace;
  return texture;
}

function createRippleMaterial(): THREE.ShaderMaterial {
  return new THREE.ShaderMaterial({
    uniforms: {
      uColor: { value: new THREE.Color(0xe4f1ff) },
      uOpacity: { value: 0.86 },
    },
    vertexShader: `
      attribute vec2 aCorner;
      attribute float aAlpha;
      varying vec2 vCorner;
      varying float vAlpha;
      void main() {
        vCorner = aCorner;
        vAlpha = aAlpha;
        gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0);
      }
    `,
    fragmentShader: `
      uniform vec3 uColor;
      uniform float uOpacity;
      varying vec2 vCorner;
      varying float vAlpha;
      void main() {
        float r = length(vCorner);
        float outer = (1.0 - smoothstep(0.84, 1.0, r)) * smoothstep(0.66, 0.85, r);
        float inner = (1.0 - smoothstep(0.5, 0.6, r)) * smoothstep(0.28, 0.46, r) * 0.4;
        float a = (outer + inner) * vAlpha * uOpacity;
        if (a < 0.012) discard;
        gl_FragColor = vec4(uColor, a);
      }
    `,
    transparent: true,
    depthWrite: false,
    side: THREE.DoubleSide,
    fog: false,
  });
}

function createSplashMaterial(): THREE.ShaderMaterial {
  return new THREE.ShaderMaterial({
    uniforms: {
      uColor: { value: new THREE.Color(0xf0f8ff) },
      uOpacity: { value: 0.9 },
      uScale: { value: 520 },
    },
    vertexShader: `
      attribute float aSize;
      attribute float aAlpha;
      uniform float uScale;
      varying float vAlpha;
      void main() {
        vec4 mv = modelViewMatrix * vec4(position, 1.0);
        gl_Position = projectionMatrix * mv;
        gl_PointSize = clamp(aSize * uScale / max(1.0, -mv.z), 1.0, 9.0);
        vAlpha = aAlpha;
      }
    `,
    fragmentShader: `
      uniform vec3 uColor;
      uniform float uOpacity;
      varying float vAlpha;
      void main() {
        float d = length(gl_PointCoord - 0.5);
        float core = 1.0 - smoothstep(0.02, 0.24, d);
        float halo = (1.0 - smoothstep(0.12, 0.5, d)) * 0.32;
        float a = clamp(core + halo, 0.0, 1.0);
        if (a < 0.02) discard;
        gl_FragColor = vec4(uColor, a * uOpacity * vAlpha);
      }
    `,
    transparent: true,
    depthWrite: false,
    fog: false,
  });
}

function createSnowCoverMaterial(): THREE.ShaderMaterial {
  const noise = `
    float hash21(vec2 p) {
      p = fract(p * vec2(123.34, 456.21));
      p += dot(p, p + 45.32);
      return fract(p.x * p.y);
    }
    float vnoise(vec2 p) {
      vec2 i = floor(p);
      vec2 f = fract(p);
      f = f * f * (3.0 - 2.0 * f);
      float a = hash21(i);
      float b = hash21(i + vec2(1.0, 0.0));
      float c = hash21(i + vec2(0.0, 1.0));
      float d = hash21(i + vec2(1.0, 1.0));
      return mix(mix(a, b, f.x), mix(c, d, f.x), f.y);
    }
    float fbm(vec2 p) {
      return vnoise(p) * 0.58 + vnoise(p * 2.13 + 7.3) * 0.28 + vnoise(p * 4.31 + 3.1) * 0.14;
    }
    float snowEdge(vec2 uv, float n2) {
      float r = length((uv - 0.5) * 2.0);
      return 1.0 - smoothstep(0.68, 0.96, r + (n2 - 0.5) * 0.16);
    }
    float snowCover(vec2 uv, float n, float n2, float amount) {
      return smoothstep(0.32, 0.72, n * 0.78 + n2 * 0.22 + (amount - 0.5) * 0.95);
    }
  `;
  return new THREE.ShaderMaterial({
    uniforms: {
      uAmount: { value: 0 },
      uDepth: { value: SNOW_DEPTH },
      uColor: { value: new THREE.Color(0xf1f6ff) },
      uShade: { value: new THREE.Color(0xc4d4e8) },
      uMask: { value: null },
    },
    vertexShader: `
      uniform float uAmount;
      uniform float uDepth;
      varying vec2 vUv;
      varying vec2 vMaskUv;
      ${noise}
      void main() {
        vUv = uv;
        vMaskUv = position.xz + vec2(0.5);
        float n = fbm(uv * 8.0 + 1.7);
        float n2 = fbm(uv * 17.0 + 9.1);
        float edge = snowEdge(uv, n2);
        float cover = snowCover(uv, n, n2, uAmount);
        // 雪面像松软粉雪一样有点起伏，厚处鼓起，边沿摊薄。
        float pile = uAmount * uDepth * cover * edge * (0.32 + 0.68 * (0.55 * n + 0.45 * n2));
        vec3 pos = position;
        pos.y += pile;
        gl_Position = projectionMatrix * modelViewMatrix * vec4(pos, 1.0);
      }
    `,
    fragmentShader: `
      uniform sampler2D uMask;
      uniform float uAmount;
      uniform vec3 uColor;
      uniform vec3 uShade;
      varying vec2 vUv;
      varying vec2 vMaskUv;
      ${noise}
      void main() {
        vec2 p = vUv * 8.0 + 1.7;
        float n = fbm(p);
        float n2 = fbm(vUv * 17.0 + 9.1);
        float edge = snowEdge(vUv, n2);
        float cover = snowCover(vUv, n, n2, uAmount);
        // 真实房间轮廓做遮罩：室内不长雪，房子外的凹口、拐角照样铺雪。
        float blocked = texture2D(uMask, vMaskUv).r;
        // 紧贴墙根的雪以清晰的墙线收边，只留一个像素级的薄过渡。
        float wallFade = 1.0 - smoothstep(0.5, 0.82, blocked);
        // 细碎雪粒 + 雪堆起伏的明暗，做成哑光粉雪的绒面感，不要光滑冰面的感觉。
        float grain = fbm(vUv * vec2(42.0, 34.0) + 4.0);
        float clump = fbm(vUv * 14.0 + 8.0);
        float slope = fbm(p + vec2(0.06, 0.045)) - n;
        float lace = fbm(vUv * 31.0 + 3.0);
        float alpha = cover * edge * wallFade * smoothstep(0.0, 0.05, uAmount) * 0.95;
        if (alpha < 0.015) discard;
        // 刚下的薄雪略暗，积厚后慢慢变亮，避免一上来就白得晃眼。
        float deep = 0.84 + 0.16 * uAmount;
        float light = clamp(0.78 + slope * 2.2 + (clump - 0.5) * 0.16 + (grain - 0.5) * 0.1, 0.5, 1.02) * deep;
        vec3 col = mix(uShade, uColor, light);
        col += smoothstep(0.86, 0.98, grain) * 0.02;
        col *= 0.985 + 0.03 * lace;
        // 墙根只压一道很窄的接触暗线，墙脚和雪地的分界要利落，不要宽软阴影。
        float contact = 1.0 - smoothstep(0.04, 0.22, blocked) * 0.34;
        col *= contact;
        gl_FragColor = vec4(col, alpha);
      }
    `,
    transparent: true,
    depthWrite: false,
    side: THREE.DoubleSide,
    fog: false,
  });
}

function createBlankSnowMask(): THREE.Texture {
  const texture = new THREE.DataTexture(new Uint8Array([0, 0, 0, 255]), 1, 1, THREE.RGBAFormat);
  texture.needsUpdate = true;
  return texture;
}