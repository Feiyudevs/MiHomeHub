import './styles.css';
import type { PlanDevice, PlanDocument } from './types';
import { normalizePlan } from './types';
import { DEMO_PLAN } from './demo';
// 只引类型：three.js 和场景代码等加载遮罩画出来以后再动态加载，
// 否则 600KB+ 的模块会抢在首帧前面，页面看着就是“卡一下才出转圈”。
import type { FloorplanViewer, PlanLoadResult } from './scene';
import type { RoomVisual } from './world';

const $ = <T extends HTMLElement>(id: string): T => document.getElementById(id) as T;

const query = new URLSearchParams(location.search);
const embedded = query.get('embed') === '1';
const DEFAULT_CEILING = 2.7;
/** 内嵌页默认 2.5D 机位；显式带 camera=3d 才是自由 3D。 */
let cameraMode: '3d' | '2.5d' =
  query.get('camera') === '2.5d' || (embedded && query.get('camera') !== '3d') ? '2.5d' : '3d';

interface HostBridge {
  postMessage(message: unknown): void;
  addEventListener(type: 'message', handler: (event: MessageEvent) => void): void;
}

const hostBridge = (window as unknown as { chrome?: { webview?: HostBridge } }).chrome?.webview;
const postToHost = (message: unknown): void => hostBridge?.postMessage(message);

const canvas = $<HTMLCanvasElement>('stage');
const loading = $<HTMLDivElement>('loading');
const loadingText = loading.querySelector('.loading-text') as HTMLDivElement;
const planName = $<HTMLSpanElement>('planName');
const roomList = $<HTMLDivElement>('roomList');
const roomCount = $<HTMLSpanElement>('roomCount');
const deviceCount = $<HTMLSpanElement>('deviceCount');
const cutRange = $<HTMLInputElement>('cutRange');
const cutValue = $<HTMLSpanElement>('cutValue');
const btnFullWall = $<HTMLButtonElement>('btnFullWall');
const themeSeg = $<HTMLDivElement>('themeSeg');
const btnOpen = $<HTMLButtonElement>('btnOpen');
const btnLabels = $<HTMLButtonElement>('btnLabels');
const btnDevices = $<HTMLButtonElement>('btnDevices');
const btnReset = $<HTMLButtonElement>('btnReset');
const settingsWrap = $<HTMLDivElement>('settingsWrap');
const settingsMenu = $<HTMLDivElement>('settingsMenu');
const btnSettings = $<HTMLButtonElement>('btnSettings');
const toggleRealControl = $<HTMLInputElement>('toggleRealControl');
const controlMode = $<HTMLSpanElement>('controlMode');
const overviewRange = $<HTMLInputElement>('overviewRange');
const overviewValue = $<HTMLSpanElement>('overviewValue');
const fileInput = $<HTMLInputElement>('fileInput');
const toast = $<HTMLDivElement>('toast');
const dropMask = $<HTMLDivElement>('dropMask');
const metaTheme = document.querySelector('meta[name="theme-color"]') as HTMLMetaElement | null;

const STORAGE_REAL_CONTROL = 'mihome.preview.realControl';
const STORAGE_OVERVIEW = 'mihome.preview.overview';

function readStored(key: string, fallback: string): string {
  try {
    return localStorage.getItem(key) ?? fallback;
  } catch {
    return fallback;
  }
}

function writeStored(key: string, value: string): void {
  try {
    localStorage.setItem(key, value);
  } catch {
    /* 隐身模式或存储被禁用时不影响预览 */
  }
}

function clampNumber(value: number, min: number, max: number): number {
  return Math.min(max, Math.max(min, value));
}

let viewer: FloorplanViewer | null = null;
let night = false;
// 独立预览时可带 labels=1 / devices=1 直接看叠加层；宿主会再按真实开关覆盖。
let labelsOn = query.get('labels') === '1';
let devicesOn = query.get('devices') === '1';
let realControl =
  query.get('real') !== null ? query.get('real') === '1' : readStored(STORAGE_REAL_CONTROL, '0') === '1';
let overviewDistance = clampNumber(
  Number.parseFloat(query.get('overview') ?? readStored(STORAGE_OVERVIEW, '1')) || 1,
  0.7,
  1.6,
);
let doorsOn = true;
let focusedRoom: string | null = null;
let focusedSpace: string | null = null;
let suppressFocusCallback = false;
let roomButtons: HTMLButtonElement[] = [];
let cutFrame = 0;
let toastTimer = 0;
let loadingToken = 0;
let planEpoch = 0;
const bootStartedAt = performance.now();

/** 让浏览器先把当前 DOM（也就是加载遮罩）真正画出来，再继续干重活。 */
function nextPaint(): Promise<void> {
  return new Promise((resolve) => {
    requestAnimationFrame(() => requestAnimationFrame(() => resolve()));
  });
}

/** 立刻显示加载遮罩：不做淡入，避免重活已经开跑、动画还在慢慢透出来。 */
function showLoading(text: string): void {
  loadingText.textContent = text;
  if (!loading.classList.contains('done')) return;
  loading.classList.add('instant');
  loading.classList.remove('done');
  // 先按“无过渡”刷一帧，再把淡出过渡还回去；下次隐藏仍然能柔和收尾。
  void loading.offsetWidth;
  loading.classList.remove('instant');
  postToHost({ type: 'loading' });
}

function hideLoading(): void {
  loading.classList.add('done');
  postToHost({ type: 'loaded' });
}

/** 重活前后都留一帧给浏览器：先出转圈，再搭场景，搭完再收遮罩。 */
async function runWithLoading(text: string, work: () => void): Promise<void> {
  const token = ++loadingToken;
  showLoading(text);
  await nextPaint();
  if (token !== loadingToken) return;
  try {
    work();
  } finally {
    await nextPaint();
    if (token === loadingToken) hideLoading();
  }
}

interface SpaceEntry {
  key: string;
  name: string;
  area?: number;
  kind: 'room' | 'label';
  roomId?: string;
  x?: number;
  z?: number;
}

let spaces: SpaceEntry[] = [];
/** 首屏还没建好 viewer 时先接住的方案，等 boot 完再搭。 */
let pendingPlan: PlanDocument | null = null;

const tip = document.createElement('div');
tip.className = 'device-tip';
const tipName = document.createElement('div');
tipName.className = 'tip-name';
const tipState = document.createElement('div');
tipState.className = 'tip-state';
const tipDot = document.createElement('span');
tipDot.className = 'tip-dot';
const tipText = document.createElement('span');
tipState.append(tipDot, tipText);
tip.append(tipName, tipState);
document.body.appendChild(tip);

const curtainPanel = document.createElement('div');
curtainPanel.className = 'curtain-panel';
document.body.appendChild(curtainPanel);
let curtainDevice: PlanDevice | null = null;
let curtainTimer = 0;
type CurtainRole = 'Blackout' | 'Sheer';
type CurtainAction = 'open' | 'pause' | 'close';

const ICON_LABELS: Record<string, string> = {
  Light: '灯光',
  Ac: '空调',
  Curtain: '窗帘',
  Camera: '摄像头',
  BathHeater: '浴霸',
  Fan: '风扇',
  Switch: '开关',
  Speaker: '音箱',
  Sensor: '传感器',
  Vacuum: '扫地机',
  Appliance: '电器',
};

function deviceLabel(device: PlanDevice): string {
  return device.Name?.trim() || ICON_LABELS[device.Icon] || '设备';
}

function curtainRoleLabel(role: CurtainRole): string {
  return role === 'Sheer' ? '纱帘' : '布帘';
}

function curtainPercentText(value: number): string {
  if (value >= 98) return '已打开';
  if (value <= 2) return '已合上';
  return `${Math.round(value)}%`;
}

function openCurtainPanel(device: PlanDevice, x: number, y: number): void {
  curtainDevice = device;
  tip.classList.remove('show');
  buildCurtainPanel(device);
  curtainPanel.classList.add('show');
  const width = curtainPanel.offsetWidth;
  const height = curtainPanel.offsetHeight;
  let left = x + 18;
  let top = y + 16;
  if (left + width > window.innerWidth - 12) left = x - width - 18;
  if (top + height > window.innerHeight - 12) top = y - height - 16;
  curtainPanel.style.left = `${Math.max(12, left)}px`;
  curtainPanel.style.top = `${Math.max(12, top)}px`;
  window.clearInterval(curtainTimer);
  curtainTimer = window.setInterval(updateCurtainPanel, 150);
  updateCurtainPanel();
}

function closeCurtainPanel(): void {
  curtainDevice = null;
  curtainPanel.classList.remove('show');
  window.clearInterval(curtainTimer);
  curtainTimer = 0;
}

function buildCurtainPanel(device: PlanDevice): void {
  curtainPanel.replaceChildren();
  const layers = (device.CurtainLayers ?? []).map((layer) => ({
    role: (layer.Role === 'Sheer' ? 'Sheer' : 'Blackout') as CurtainRole,
    motors: layer.Motors?.length ?? 0,
  }));

  const head = document.createElement('div');
  head.className = 'curtain-head';
  const title = document.createElement('span');
  title.className = 'curtain-title';
  title.textContent = deviceLabel(device);
  head.appendChild(title);
  if (layers.length > 1) {
    const chip = document.createElement('span');
    chip.className = 'curtain-chip';
    chip.textContent = '双层';
    head.appendChild(chip);
  }
  const close = document.createElement('button');
  close.type = 'button';
  close.className = 'curtain-close';
  close.setAttribute('aria-label', '关闭');
  close.textContent = '×';
  head.appendChild(close);
  curtainPanel.appendChild(head);

  const line = document.createElement('div');
  line.className = 'curtain-line';
  curtainPanel.appendChild(line);

  for (const layer of layers) {
    const row = document.createElement('div');
    row.className = layer.motors > 0 ? 'curtain-row' : 'curtain-row unbound';
    row.dataset.role = layer.role;

    const badge = document.createElement('span');
    badge.className = `curtain-badge ${layer.role === 'Sheer' ? 'sheer' : 'blackout'}`;
    badge.textContent = layer.role === 'Sheer' ? '纱' : '布';
    row.appendChild(badge);

    const meta = document.createElement('div');
    meta.className = 'curtain-meta';
    const role = document.createElement('span');
    role.className = 'curtain-role';
    role.textContent = curtainRoleLabel(layer.role);
    const state = document.createElement('span');
    state.className = 'curtain-state';
    state.textContent = layer.motors > 0 ? '--' : '未绑定';
    meta.append(role, state);
    row.appendChild(meta);

    const actions = document.createElement('div');
    actions.className = 'curtain-actions';
    for (const [action, label] of [
      ['open', '开'],
      ['pause', '停'],
      ['close', '关'],
    ] as const) {
      const button = document.createElement('button');
      button.type = 'button';
      button.dataset.action = action;
      button.dataset.role = layer.role;
      button.textContent = label;
      button.title = action === 'open' ? '打开' : action === 'pause' ? '暂停' : '关闭';
      button.disabled = layer.motors === 0;
      actions.appendChild(button);
    }
    row.appendChild(actions);
    curtainPanel.appendChild(row);
  }

  if (layers.length > 1) {
    const foot = document.createElement('div');
    foot.className = 'curtain-foot';
    for (const [action, label] of [
      ['open', '全部打开'],
      ['close', '全部关闭'],
    ] as const) {
      const button = document.createElement('button');
      button.type = 'button';
      button.dataset.action = action;
      button.dataset.role = '';
      button.textContent = label;
      button.disabled = layers.every((layer) => layer.motors === 0);
      foot.appendChild(button);
    }
    curtainPanel.appendChild(foot);
  }
}

function updateCurtainPanel(): void {
  if (!curtainDevice) return;
  const layers = curtainDevice.CurtainLayers ?? [];
  const percents = viewer?.curtainPercents(curtainDevice.Id) ?? {};
  for (const row of curtainPanel.querySelectorAll<HTMLElement>('.curtain-row')) {
    const role = row.dataset.role as CurtainRole | undefined;
    if (!role) continue;
    const layer = layers.find((item) => (item.Role === 'Sheer' ? 'Sheer' : 'Blackout') === role);
    const state = row.querySelector<HTMLElement>('.curtain-state');
    if (!state) continue;
    if (!layer || (layer.Motors?.length ?? 0) === 0) {
      state.textContent = '未绑定';
      continue;
    }
    const value = percents[role] ?? (curtainDevice.IsOn ? 100 : 0);
    state.textContent = curtainPercentText(value);
    state.classList.toggle('open', value > 2);
  }
}

curtainPanel.addEventListener('click', (event) => {
  const target = event.target as HTMLElement;
  if (target.closest('.curtain-close')) {
    closeCurtainPanel();
    return;
  }
  const button = target.closest<HTMLButtonElement>('button[data-action]');
  if (!button || button.disabled || !curtainDevice) return;
  const action = button.dataset.action as CurtainAction;
  const role = (button.dataset.role || null) as CurtainRole | null;
  viewer?.curtainCommand(curtainDevice.Id, role, action);
  if (realControl) postToHost({ type: 'curtain', id: curtainDevice.Id, role, action });
  showToast(
    `${deviceLabel(curtainDevice)} · ${
      action === 'open' ? '正在打开' : action === 'close' ? '正在关闭' : '已暂停'
    }`,
  );
  updateCurtainPanel();
});

document.addEventListener(
  'pointerdown',
  (event) => {
    if (!curtainPanel.classList.contains('show')) return;
    const target = event.target as Node | null;
    if (target && curtainPanel.contains(target)) return;
    closeCurtainPanel();
  },
  true,
);

async function boot(): Promise<void> {
  if (embedded) document.body.classList.add('embed');
  // 遮罩已经在 HTML 里、样式也内联好了，这里再确认一次文案，然后等首帧真正画出来。
  showLoading('正在搭建 3D 户型');
  await nextPaint();

  let sceneModule: typeof import('./scene');
  try {
    // three.js 和场景代码按需加载：先把转圈送到屏幕上，再开始下载、解析。
    sceneModule = await import('./scene');
  } catch (error) {
    console.error(error);
    loadingText.textContent = '3D 场景加载失败';
    return;
  }

  try {
    viewer = new sceneModule.FloorplanViewer(canvas, {
      onDeviceHover: (device, x, y) => {
        if (!device) {
          tip.classList.remove('show');
          return;
        }
        showDeviceTip(device, x, y);
      },
      onDeviceChange: (device) => {
        showToast(`${deviceLabel(device)} ${device.IsOn ? '已开启' : '已关闭'}`);
        if (realControl) postToHost({ type: 'device', id: device.Id, on: device.IsOn });
      },
      onDeviceMenu: (device, x, y) => openCurtainPanel(device, x, y),
      onRoomFocus: (roomId, labelKey) => {
        focusedRoom = roomId;
        if (!suppressFocusCallback) syncSpaceSelection(labelKey ?? roomId);
        postToHost({ type: 'room', id: roomId });
      },
    });
  } catch (error) {
    console.error(error);
    loadingText.textContent = '当前浏览器没有可用的 WebGL';
    return;
  }

  // 调试钩子：只在带 ?debug=1 时挂出来，外部 CDP 才能直接改机位、翻场景树。
  if (new URLSearchParams(window.location.search).has('debug')) {
    (window as unknown as { __viewer?: unknown }).__viewer = viewer;
  }

  viewer.setOverviewDistance(overviewDistance);
  bindUi();
  bindHostBridge();
  const ceilingParam = Number.parseFloat(new URLSearchParams(location.search).get('ceiling') || '');
  if (Number.isFinite(ceilingParam)) viewer?.setCeilingHeight(ceilingParam);
  const doorsParam = new URLSearchParams(location.search).get('doors');
  if (doorsParam !== null) doorsOn = doorsParam !== '0' && doorsParam !== 'false';
  if (import.meta.env.DEV) {
    (window as unknown as { __floorplanViewer?: FloorplanViewer }).__floorplanViewer = viewer;
  }
  void loadInitialPlan();
}

function setSettingsOpen(open: boolean): void {
  settingsMenu.classList.toggle('show', open);
  btnSettings.setAttribute('aria-expanded', String(open));
}

function syncSettingsUi(): void {
  toggleRealControl.checked = realControl;
  controlMode.textContent = realControl ? '真实控制' : '仅界面';
  controlMode.classList.toggle('live', realControl);
  overviewRange.value = overviewDistance.toFixed(2);
  overviewValue.textContent = `${overviewDistance.toFixed(2)}×`;
}

function bindUi(): void {
  syncSettingsUi();

  btnSettings.addEventListener('click', () => {
    setSettingsOpen(!settingsMenu.classList.contains('show'));
  });

  toggleRealControl.addEventListener('change', () => {
    realControl = toggleRealControl.checked;
    writeStored(STORAGE_REAL_CONTROL, realControl ? '1' : '0');
    syncSettingsUi();
    showToast(realControl ? '已开启真实设备控制' : '已切换为仅界面调试');
  });

  overviewRange.addEventListener('input', () => {
    overviewDistance = clampNumber(Number(overviewRange.value), 0.7, 1.6);
    overviewValue.textContent = `${overviewDistance.toFixed(2)}×`;
  });

  overviewRange.addEventListener('change', () => {
    writeStored(STORAGE_OVERVIEW, overviewDistance.toFixed(2));
    viewer?.setOverviewDistance(overviewDistance);
    viewer?.resetView(true);
  });

  themeSeg.querySelectorAll<HTMLButtonElement>('button').forEach((button) => {
    button.addEventListener('click', () => setNight(button.dataset.mode === 'night'));
  });

  btnLabels.addEventListener('click', () => {
    labelsOn = !labelsOn;
    viewer?.setLabelsVisible(labelsOn);
    btnLabels.classList.toggle('on', labelsOn);
    setSettingsOpen(false);
  });

  btnDevices.addEventListener('click', () => {
    devicesOn = !devicesOn;
    viewer?.setDevicesVisible(devicesOn);
    btnDevices.classList.toggle('on', devicesOn);
    tip.classList.remove('show');
    if (!devicesOn) closeCurtainPanel();
    setSettingsOpen(false);
  });

  btnReset.addEventListener('click', () => {
    viewer?.focusRoom(null);
    viewer?.resetView(true);
    setSettingsOpen(false);
  });

  cutRange.addEventListener('input', () => {
    const value = Number(cutRange.value);
    cutValue.textContent = `${value.toFixed(2)}m`;
    if (cutFrame) return;
    cutFrame = requestAnimationFrame(() => {
      cutFrame = 0;
      const next = Number(cutRange.value);
      const applied = viewer?.setCeilingHeight(next) ?? next;
      syncHeightUi(applied);
    });
  });

  btnFullWall.addEventListener('click', () => {
    const next = DEFAULT_CEILING;
    cutRange.value = String(next);
    const applied = viewer?.setCeilingHeight(next) ?? next;
    syncHeightUi(applied);
  });

  btnOpen.addEventListener('click', () => {
    setSettingsOpen(false);
    fileInput.click();
  });
  fileInput.addEventListener('change', () => {
    const file = fileInput.files?.[0];
    if (file) void openFile(file);
    fileInput.value = '';
  });

  document.addEventListener(
    'pointerdown',
    (event) => {
      const target = event.target as Node | null;
      if (target && !settingsWrap.contains(target)) setSettingsOpen(false);
    },
    true,
  );

  window.addEventListener('keydown', (event) => {
    const target = event.target as HTMLElement | null;
    if (target && /INPUT|TEXTAREA|SELECT/.test(target.tagName)) return;
    if (event.key === 'Escape') {
      if (settingsMenu.classList.contains('show')) {
        setSettingsOpen(false);
        return;
      }
      if (curtainPanel.classList.contains('show')) {
        closeCurtainPanel();
        return;
      }
      viewer?.focusRoom(null);
      viewer?.resetView(true);
    }
  });

  bindDrop();
}

function bindHostBridge(): void {
  if (!hostBridge) return;
  hostBridge.addEventListener('message', (event) => {
    const message = (event.data ?? {}) as {
      type?: string;
      night?: boolean;
      on?: boolean;
      mode?: string;
      value?: number;
      states?: Record<string, boolean>;
      curtains?: Record<string, Record<string, number>>;
      json?: unknown;
    };

    switch (message.type) {
      case 'theme':
        setNight(!!message.night);
        break;
      case 'devices':
        devicesOn = !!message.on;
        viewer?.setDevicesVisible(devicesOn);
        btnDevices.classList.toggle('on', devicesOn);
        if (!devicesOn) closeCurtainPanel();
        break;
      case 'labels':
        labelsOn = !!message.on;
        viewer?.setLabelsVisible(labelsOn);
        btnLabels.classList.toggle('on', labelsOn);
        break;
      case 'doors':
        doorsOn = message.on !== false;
        viewer?.setDoorsVisible(doorsOn);
        break;
      case 'wallHeight':
        if (typeof message.value === 'number') viewer?.setCeilingHeight(message.value);
        break;
      case 'camera':
        cameraMode = message.mode === '3d' ? '3d' : '2.5d';
        viewer?.setCameraMode(cameraMode);
        break;
      case 'reset':
        viewer?.focusRoom(null);
        viewer?.resetView(true);
        break;
      case 'deviceStates':
        // 测试阶段默认只看界面：本地点亮 / 关闭后，别被宿主轮询回来的真机状态立刻抹掉。
        if (realControl) viewer?.setDeviceStates(message.states ?? {});
        break;
      case 'curtainStates':
        if (realControl) viewer?.setCurtainPositions(message.curtains ?? {});
        break;
      case 'plan':
        if (message.json) {
          try {
            void applyPlanWithLoading(normalizePlan(message.json), '正在切换户型');
          } catch (error) {
            console.error(error);
          }
        }
        break;
    }
  });
  postToHost({ type: 'ready' });
}

function bindDrop(): void {
  let depth = 0;
  window.addEventListener('dragenter', (event) => {
    event.preventDefault();
    depth += 1;
    dropMask.classList.add('show');
  });
  window.addEventListener('dragover', (event) => event.preventDefault());
  window.addEventListener('dragleave', () => {
    depth = Math.max(0, depth - 1);
    if (depth === 0) dropMask.classList.remove('show');
  });
  window.addEventListener('drop', (event) => {
    event.preventDefault();
    depth = 0;
    dropMask.classList.remove('show');
    const file = event.dataTransfer?.files?.[0];
    if (file) void openFile(file);
  });
}

async function loadInitialPlan(): Promise<void> {
  const epoch = planEpoch;
  const params = new URLSearchParams(location.search);
  const requested = params.get('plan');
  const candidates = [requested, 'plan.local.json', 'plan.json'].filter(
    (value): value is string => !!value,
  );

  let plan: PlanDocument | null = null;
  for (const url of candidates) {
    plan = await tryFetchPlan(url);
    if (plan || pendingPlan) break;
  }

  // 页面刚起来就收到宿主的切换指令时，以宿主推来的这套为准。
  if (pendingPlan) {
    plan = pendingPlan;
    pendingPlan = null;
  } else if (epoch !== planEpoch) {
    return; // 已经被一次显式的方案切换接管，别再拿旧的初始户型盖回去
  }
  if (!plan) plan = normalizePlan(DEMO_PLAN);

  // 以真正落地的这一版为基准：pendingPlan 接管时 planEpoch 已经前进，
  // 但收尾仍然该由本次初始加载负责，不能把遮罩留在屏幕上。
  const appliedEpoch = planEpoch;
  applyPlan(plan);

  await nextPaint();
  // 首屏至少让转圈露个脸，别一帧就消失；页面本身加载得久时这段等待自然是 0。
  const minVisible = 420;
  const wait = Math.max(0, minVisible - (performance.now() - bootStartedAt));
  if (wait > 0) await new Promise((resolve) => setTimeout(resolve, wait));
  if (appliedEpoch === planEpoch) hideLoading();
}

/**
 * 切换 / 打开户型：先把遮罩立刻顶到画面上，再等一帧，然后才做销毁旧场景、
 * 重建整套几何这种会卡主线程的活；搭完再淡出。切换期间再来一条指令会顶掉上一条。
 */
async function applyPlanWithLoading(plan: PlanDocument, text: string): Promise<void> {
  planEpoch += 1;
  if (!viewer) {
    pendingPlan = plan;
    return;
  }
  await runWithLoading(text, () => applyPlan(plan));
}

async function tryFetchPlan(url: string): Promise<PlanDocument | null> {
  try {
    const response = await fetch(url, { cache: 'no-store' });
    if (!response.ok) return null;
    const text = await response.text();
    if (!text.trim().startsWith('{')) return null;
    return normalizePlan(JSON.parse(text));
  } catch {
    return null;
  }
}

function applyPlan(plan: PlanDocument): void {
  if (!viewer) return;
  closeCurtainPanel();
  let result: PlanLoadResult;
  try {
    result = viewer.load(plan);
  } catch (error) {
    console.error(error);
    showToast('户型数据读不出来');
    return;
  }

  const area = result.rooms.reduce((sum, room) => sum + room.area, 0);
  const subtitle = (plan.Subtitle || '').trim() || `${Math.round(area)}㎡`;
  planName.textContent = `${plan.Name} · ${subtitle}`;
  planName.title = planName.textContent;

  deviceCount.textContent = String(result.deviceCount);

  renderSpaces(plan, result.rooms);
  roomCount.textContent = String(spaces.length);
  syncHeightUi(result.maxWallHeight);
  cutRange.min = '1';
  cutRange.max = '3';
  cutRange.step = '0.05';
  cutRange.value = result.maxWallHeight.toFixed(2);
  cutValue.textContent = `${result.maxWallHeight.toFixed(2)}m`;

  viewer.setTheme(night);
  viewer.setLabelsVisible(labelsOn);
  viewer.setDevicesVisible(devicesOn);
  viewer.setDoorsVisible(doorsOn);
  // 先按这套户型的包围盒取一次景，再套机位：否则换到更大的户型会贴脸
  viewer.resetView(false);
  viewer.setCameraMode(cameraMode);
  btnLabels.classList.toggle('on', labelsOn);
  btnDevices.classList.toggle('on', devicesOn);
  syncSpaceSelection(null);
  tip.classList.remove('show');
}

function renderSpaces(plan: PlanDocument, rooms: RoomVisual[]): void {
  const labels = (plan.RoomLabels || []).filter((label) => label.Text.trim());
  const namedRooms = rooms.filter((room) => (room.spec.Name || '').trim());

  if (labels.length >= 2 && namedRooms.length < 2) {
    spaces = labels.map((label, index) => ({
      key: `label:${index}`,
      name: label.Text,
      kind: 'label',
      x: label.X,
      z: label.Y,
    }));
  } else {
    spaces = rooms.map((room, index) => ({
      key: room.spec.Id || `room:${index}`,
      name: room.name,
      area: room.area,
      kind: room.spec.Id ? 'room' : 'label',
      roomId: room.spec.Id || undefined,
      x: room.center.x,
      z: room.center.z,
    }));
  }

  roomList.textContent = '';
  roomButtons = spaces.map((space) => {
    const button = document.createElement('button');
    button.type = 'button';
    button.className = 'room-item';
    button.dataset.space = space.key;

    const dot = document.createElement('span');
    dot.className = 'room-dot';
    const name = document.createElement('span');
    name.className = 'room-name';
    name.textContent = space.name;
    const area = document.createElement('span');
    area.className = 'room-area';
    area.textContent = space.area ? `${space.area.toFixed(0)}㎡` : '';

    button.append(dot, name, area);
    button.addEventListener('click', () => {
      if (focusedSpace === space.key) {
        viewer?.focusRoom(null);
        return;
      }
      if (space.kind === 'room' && space.roomId) {
        viewer?.focusRoom(space.roomId);
        return;
      }
      if (typeof space.x === 'number' && typeof space.z === 'number') {
        suppressFocusCallback = true;
        viewer?.focusPoint(space.x, space.z);
        suppressFocusCallback = false;
        focusedRoom = null;
        syncSpaceSelection(space.key);
      }
    });
    roomList.appendChild(button);
    return button;
  });
}

function syncSpaceSelection(key: string | null): void {
  focusedSpace = key;
  for (const button of roomButtons) {
    button.classList.toggle('active', button.dataset.space === key);
  }
}

function syncHeightUi(height: number): void {
  const clamped = Math.min(3, Math.max(1, height));
  cutRange.value = clamped.toFixed(2);
  cutValue.textContent = `${clamped.toFixed(2)}m`;
  btnFullWall.textContent = '默认';
  btnFullWall.title = '恢复默认层高 2.7m';
}

function setNight(next: boolean): void {
  night = next;
  document.body.dataset.theme = night ? 'night' : 'day';
  if (metaTheme) metaTheme.content = night ? '#05070d' : '#3d639f';
  themeSeg.querySelectorAll<HTMLButtonElement>('button').forEach((button) => {
    button.classList.toggle('on', (button.dataset.mode === 'night') === night);
  });
  viewer?.setTheme(night);
}

function showDeviceTip(device: PlanDevice, x: number, y: number): void {
  if (curtainDevice) return;
  tipName.textContent = deviceLabel(device);
  const layers = device.CurtainLayers?.length ?? 0;
  if (device.Icon === 'Curtain' && layers > 0) {
    tipText.textContent = layers > 1 ? '双层窗帘 · 点击控制' : '窗帘 · 点击控制';
  } else {
    tipText.textContent = device.IsOn ? '已开启 · 点击关闭' : '已关闭 · 点击开启';
  }
  tipDot.classList.toggle('on', device.IsOn);
  const left = Math.min(x, window.innerWidth - 200);
  const top = Math.min(y, window.innerHeight - 96);
  tip.style.left = `${Math.max(8, left)}px`;
  tip.style.top = `${Math.max(8, top)}px`;
  tip.classList.add('show');
}

function showToast(text: string): void {
  toast.textContent = text;
  toast.classList.add('show');
  window.clearTimeout(toastTimer);
  toastTimer = window.setTimeout(() => toast.classList.remove('show'), 1800);
}

async function openFile(file: File): Promise<void> {
  try {
    const text = await file.text();
    const plan = normalizePlan(JSON.parse(text));
    await applyPlanWithLoading(plan, '正在打开户型');
    showToast(`已打开 ${plan.Name}`);
  } catch (error) {
    console.error(error);
    showToast('不是有效的户型 JSON');
  }
}

const themeParam = new URLSearchParams(location.search).get('theme');
if (themeParam === 'night') setNight(true);

// 双重 rAF：先让内联样式的加载遮罩真正上屏，再开始加载 three.js / 初始化 WebGL。
requestAnimationFrame(() => {
  requestAnimationFrame(() => {
    void boot();
  });
});
