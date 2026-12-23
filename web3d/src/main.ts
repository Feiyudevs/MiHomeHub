import './styles.css';
import type { PlanDevice, PlanDeviceControl, PlanDocument } from './types';
import { normalizePlan } from './types';
import { DEMO_PLAN } from './demo';
import { QuickPanel } from './quickPanel';
import { deviceKindLabel, deviceLabel } from './labels';
// 只引类型：three.js 和场景代码等加载遮罩画出来以后再动态加载，
// 否则 600KB+ 的模块会抢在首帧前面，页面看着就是“卡一下才出转圈”。
import type { FloorplanViewer, PlanLoadResult, RoomLabelInfo } from './scene';
import type { RoomVisual } from './world';

import { normalizeWeather, type WeatherMode } from './weather';

const $ = <T extends HTMLElement>(id: string): T => document.getElementById(id) as T;

const query = new URLSearchParams(location.search);
const embedded = query.get('embed') === '1';
// 家具体验馆：和户型共用同一套渲染，只换页面级样式与说明文案。
const galleryView = query.get('view') === 'gallery';
const DEFAULT_CEILING = 2.7;
const DEFAULT_OVERVIEW = 1.2;
const DEFAULT_DEVICE_SCALE = 1;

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
const roomDock = $<HTMLDivElement>('roomDock');
const roomDockBtn = $<HTMLButtonElement>('roomDockBtn');
const roomDockLabel = $<HTMLSpanElement>('roomDockLabel');
const roomDockCount = $<HTMLSpanElement>('roomDockCount');
const roomDockList = $<HTMLDivElement>('roomDockList');
const deviceCount = $<HTMLSpanElement>('deviceCount');
const cutRange = $<HTMLInputElement>('cutRange');
const cutValue = $<HTMLSpanElement>('cutValue');
const btnFullWall = $<HTMLButtonElement>('btnFullWall');
const themeSeg = $<HTMLDivElement>('themeSeg');
const weatherSeg = $<HTMLDivElement>('weatherSeg');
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
const deviceRange = $<HTMLInputElement>('deviceRange');
const deviceValue = $<HTMLSpanElement>('deviceValue');
const fileInput = $<HTMLInputElement>('fileInput');
const toast = $<HTMLDivElement>('toast');
const hint = $<HTMLDivElement>('hint');
const dropMask = $<HTMLDivElement>('dropMask');
const previewChip = $<HTMLDivElement>('previewChip');
const previewChipText = $<HTMLSpanElement>('previewChipText');
const previewChipExit = $<HTMLButtonElement>('previewChipExit');
const previewGate = $<HTMLDivElement>('previewGate');
const previewGateOk = $<HTMLButtonElement>('previewGateOk');
const settingsNote = $<HTMLDivElement>('settingsNote');
const autoThemeSection = $<HTMLDivElement>('autoThemeSection');
const themePicker = $<HTMLDivElement>('themePicker');
const autoThemeNote = $<HTMLDivElement>('autoThemeNote');
const autoWeatherSection = $<HTMLDivElement>('autoWeatherSection');
const weatherPicker = $<HTMLDivElement>('weatherPicker');
const autoWeatherNote = $<HTMLDivElement>('autoWeatherNote');
const metaTheme = document.querySelector('meta[name="theme-color"]') as HTMLMetaElement | null;

const STORAGE_REAL_CONTROL = 'mihome.preview.realControl';
const STORAGE_OVERVIEW = 'mihome.preview.overview';
const STORAGE_DEVICE_SCALE = 'mihome.preview.deviceScale';
/** 「点房间名可放大」的首次引导只出现一次。 */
const STORAGE_ROOM_GUIDE = 'mihome.preview.roomFocusGuide';
/** 样板间的预览说明只弹一次，之后不再反复打扰。 */
const STORAGE_PREVIEW_GATE = 'mihome.preview.gateSeen';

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

/** 标题副标题里去掉面积：「90㎡」整段去掉，其它自定义文字保留。 */
function stripArea(text: string): string {
  if (!text) return '';
  return text
    .replace(/\d+(?:\.\d+)?\s*㎡/g, '')
    .replace(/[·•]/g, ' ')
    .replace(/\s{2,}/g, ' ')
    .trim()
    .replace(/^[，,\/|\-]+/, '')
    .replace(/[，,\/|\-]+$/, '');
}

let viewer: FloorplanViewer | null = null;
let night = false;
let weather: WeatherMode = normalizeWeather(query.get('weather'));
type ThemeChoice = 'day' | 'night' | 'auto';
type WeatherChoice = WeatherMode | 'auto';
let themeMode: ThemeChoice = 'auto';
let weatherMode: WeatherChoice = 'auto';
// 独立预览时可带 labels=1 / devices=1 直接看叠加层；宿主会再按真实开关覆盖。
let labelsOn = query.get('labels') === '1';
let devicesOn = query.get('devices') === '1';
/** 默认样板间：只放演示动画，不向宿主发送任何真实控制指令。 */
let previewOnly = query.get('preview') === '1';
/** 户型编辑器的独立实时预览窗：只读展示，不弹样板间说明，改户型时原地更新且镜头不动。 */
const livePreview = query.get('live') === '1';
// 默认直接控制真机；只有样板间 / 默认户型（preview）和用户主动关掉时才不落地。
let realControl =
  query.get('real') !== null ? query.get('real') === '1' : readStored(STORAGE_REAL_CONTROL, '1') === '1';
// 记住进入样板间前的选择，切到自己的方案后照旧恢复。
let realControlBeforePreview = realControl;
if (previewOnly) realControl = false;
let overviewDistance = clampNumber(
  Number.parseFloat(query.get('overview') ?? readStored(STORAGE_OVERVIEW, String(DEFAULT_OVERVIEW))) || DEFAULT_OVERVIEW,
  0.7,
  1.6,
);
/** 设备按钮大小倍率：只在预览设置里调，缩放视图时按钮仍保持恒定像素大小。 */
let deviceScale = clampNumber(
  Number.parseFloat(query.get('deviceScale') ?? readStored(STORAGE_DEVICE_SCALE, '1')) || 1,
  0.65,
  1.6,
);
let doorsOn = true;
/** 宿主顶栏「2.5D」：锁定时相机固定俯视，只允许平移 / 缩放。 */
let locked25D = false;
/** 跟随日出日落自动切换昼夜：状态与日出日落时刻都由宿主算好推来。 */
let autoTheme = true;
let autoThemeSunrise = '';
let autoThemeSunset = '';
/** 跟随当前天气：与顶栏 / 宿主顶栏的「自动」天气档绑定，状态与实况由宿主推来。 */
let autoWeather = true;
let autoWeatherDesc = '';
let focusedRoom: string | null = null;
let focusedSpace: string | null = null;
let suppressFocusCallback = false;
let roomButtons: HTMLButtonElement[] = [];
/** 左下角房间胶囊里的按钮：和侧栏共用 spaces / 选中态。 */
let dockButtons: HTMLButtonElement[] = [];
let cutFrame = 0;
let toastTimer = 0;
let loadingToken = 0;
let planEpoch = 0;
let previewGateShown = false;
/** 这台机器上已经看过样板间说明：之后不再弹。 */
let previewGateSeen = readStored(STORAGE_PREVIEW_GATE, '0') === '1';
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
  // 首屏收掉遮罩后再放「点房间名可放大」的引导，否则会被转圈盖住。
  maybeShowRoomGuide();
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
  kind: 'room' | 'label';
  roomId?: string;
  x?: number;
  z?: number;
}

let spaces: SpaceEntry[] = [];
/** 首屏还没建好 viewer 时先接住的方案，等 boot 完再搭。 */
let pendingPlan: PlanDocument | null = null;
/**
 * 嵌进软件时首屏户型由宿主在 ready 后直接经桥推来（见 loadInitialPlan）：
 * 页面托管在私有协议下（macOS 的 mhh://）时 fetch 读不了同目录文件，不能靠读盘。
 */
let hostPlanResolver: ((plan: PlanDocument | null) => void) | null = null;

function deliverHostPlan(plan: PlanDocument): boolean {
  const resolve = hostPlanResolver;
  if (!resolve) return false;
  hostPlanResolver = null;
  resolve(plan);
  return true;
}

function waitForHostPlan(timeoutMs: number): Promise<PlanDocument | null> {
  return new Promise((resolve) => {
    hostPlanResolver = resolve;
    window.setTimeout(() => {
      if (hostPlanResolver !== resolve) return;
      hostPlanResolver = null;
      resolve(null);
    }, timeoutMs);
  });
}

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

// 房间名悬停提示：名字 + 一句「点击聚焦 / 点击回到全屋」，跟着指针走。
const roomTip = document.createElement('div');
roomTip.className = 'room-tip';
const roomTipName = document.createElement('span');
roomTipName.className = 'room-tip-name';
const roomTipHint = document.createElement('span');
roomTipHint.className = 'room-tip-hint';
roomTip.append(roomTipName, roomTipHint);
document.body.appendChild(roomTip);

// 首次进入 3D 的一次性引导：嵌入软件时网页底部那行操作说明是隐藏的，
// 这枚小条是软件里唯一能告诉用户「房间名可以点」的地方。
const roomGuide = document.createElement('div');
roomGuide.className = 'room-guide';
roomGuide.setAttribute('role', 'status');
const roomGuideEm = document.createElement('em');
roomGuideEm.textContent = '房间名';
roomGuide.append(document.createTextNode('点'), roomGuideEm, document.createTextNode('，放大这一间'));
document.body.appendChild(roomGuide);
let roomGuideTimer = 0;
let roomGuideSeen = readStored(STORAGE_ROOM_GUIDE, '0') === '1';

const curtainPanel = document.createElement('div');
curtainPanel.className = 'curtain-panel';
document.body.appendChild(curtainPanel);
let curtainDevice: PlanDevice | null = null;
let curtainTimer = 0;
type CurtainRole = 'Blackout' | 'Sheer';
type CurtainAction = 'open' | 'pause' | 'close';

// 点设备控件弹出的快捷面板：按宿主推来的品类描述铺控件，未绑定时按设备图标走本地演示。
const quickPanel = new QuickPanel({
  send: (device, action, payload) => {
    // 总开关先对齐 3D 里的圆点和房间暖光，真机结果回读回来再校正
    if (action === 'power') viewer?.setDeviceStates({ [device.Id]: payload.on === true });
    if (realControl && !previewOnly) postToHost({ type: 'control', id: device.Id, action, ...payload });
  },
  query: (device) => {
    if (realControl && !previewOnly) postToHost({ type: 'controlQuery', id: device.Id });
  },
  toast: (text) => showToast(text),
});

/** 左键点控制器：有直接开关就当场开关，没有直接开关的弹出菜单（右键一律弹菜单）。 */
function handleDevicePrimaryClick(device: PlanDevice, x: number, y: number): void {
  if (!quickPanel.hasDirectSwitch(device)) {
    openDevicePanel(device, x, y);
    return;
  }
  closeCurtainPanel();
  quickPanel.close();
  viewer?.toggleDevice(device.Id);
}

/** 点设备控件：带帘层的窗帘用分层控制卡，其余品类按各自的快捷面板 */
function openDevicePanel(device: PlanDevice, x: number, y: number): void {
  if (device.Icon === 'Curtain' && (device.CurtainLayers?.length ?? 0) > 0) {
    quickPanel.close();
    openCurtainPanel(device, x, y);
    return;
  }
  closeCurtainPanel();
  quickPanel.open(device, x, y);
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
  if (realControl && !previewOnly) postToHost({ type: 'curtain', id: curtainDevice.Id, role, action });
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
    const target = event.target as Node | null;
    const inside = (node: HTMLElement | null): boolean => !!node && !!target && node.contains(target);
    if (curtainPanel.classList.contains('show') && !inside(curtainPanel)) closeCurtainPanel();
    if (quickPanel.isOpen && !inside(quickPanel.el)) quickPanel.close();
  },
  true,
);

async function boot(): Promise<void> {
  if (embedded) document.body.classList.add('embed');
  document.body.dataset.weather = weather;
  if (galleryView) {
    // 家具体验馆：同一套渲染，只把户型专属的设置项收起来，换个只做陈列的说明。
    document.body.classList.add('gallery');
    previewChipText.textContent = '家具体验馆 · 只做陈列，不控制设备';
    if (embedded) {
      previewChipExit.hidden = false;
      previewChipExit.addEventListener('click', (ev) => {
        ev.stopPropagation();
        postToHost({ type: 'exitGallery' });
      });
    }
    // 展馆里列的是展区，不是房间
    const dockTitle = document.querySelector('#roomDock .room-dock-head span');
    if (dockTitle) dockTitle.textContent = '展区';
  }
  // 遮罩已经在 HTML 里、样式也内联好了，这里再确认一次文案，然后等首帧真正画出来。
  showLoading(galleryView ? '正在搭建家具体验馆' : '正在搭建 3D 户型');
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
      onLabelHover: (label, x, y) => {
        if (!label) {
          hideRoomTip();
          return;
        }
        showRoomTip(label, x, y);
      },
      onDeviceChange: (device) => {
        showToast(`${deviceLabel(device)} ${device.IsOn ? '已开启' : '已关闭'}`);
        if (realControl && !previewOnly) postToHost({ type: 'device', id: device.Id, on: device.IsOn });
      },
      onDeviceClick: (device, x, y) => handleDevicePrimaryClick(device, x, y),
      onDeviceMenu: (device, x, y) => openDevicePanel(device, x, y),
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
  viewer.setDeviceScale(deviceScale);
  setWeather(weather);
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
  if (!open) closePickers();
  settingsMenu.classList.toggle('show', open);
  btnSettings.setAttribute('aria-expanded', String(open));
}

/** 把当前是否允许控制真机告诉宿主：顶栏的「全开灯 / 全关灯」也要跟着走同一道闸。 */
function postRealControl(): void {
  postToHost({ type: 'realControl', on: realControl && !previewOnly });
}

function syncSettingsUi(): void {
  toggleRealControl.checked = realControl && !previewOnly;
  toggleRealControl.disabled = previewOnly;
  controlMode.textContent = previewOnly ? '演示' : realControl ? '真实控制' : '仅界面';
  controlMode.classList.toggle('live', realControl && !previewOnly);
  settingsNote.textContent = previewOnly ? '样板间只做演示，不会控制真机' : '关闭时只更新界面';
  overviewRange.value = overviewDistance.toFixed(2);
  overviewValue.textContent = `${overviewDistance.toFixed(2)}×`;
  deviceRange.value = deviceScale.toFixed(2);
  deviceValue.textContent = `${Math.round(deviceScale * 100)}%`;
  syncAutoThemeUi();
  syncAutoWeatherUi();
}

function closePicker(root: HTMLElement): void {
  root.classList.remove('open');
  root.querySelector('.settings-picker-btn')?.setAttribute('aria-expanded', 'false');
  const pop = root.querySelector<HTMLDivElement>('.settings-picker-pop');
  if (pop) pop.hidden = true;
  if (themePicker.querySelector('.settings-picker-pop:not([hidden])') === null
    && weatherPicker.querySelector('.settings-picker-pop:not([hidden])') === null) {
    settingsMenu.classList.remove('picker-open');
  }
}

function closePickers(except?: HTMLElement): void {
  for (const root of [themePicker, weatherPicker]) {
    if (root !== except) closePicker(root);
  }
}

function setPickerValue(root: HTMLElement, value: string, label: string): void {
  const valueEl = root.querySelector<HTMLSpanElement>('.settings-picker-value');
  if (valueEl) valueEl.textContent = label;
  root.querySelectorAll<HTMLButtonElement>('.settings-picker-opt').forEach((option) => {
    const on = option.dataset.value === value;
    option.classList.toggle('on', on);
    option.setAttribute('aria-selected', on ? 'true' : 'false');
  });
}

function bindPicker(root: HTMLElement, onPick: (value: string) => void): void {
  const btn = root.querySelector<HTMLButtonElement>('.settings-picker-btn');
  const pop = root.querySelector<HTMLDivElement>('.settings-picker-pop');
  if (!btn || !pop) return;
  btn.addEventListener('click', (event) => {
    event.stopPropagation();
    const willOpen = pop.hidden;
    closePickers(root);
    if (willOpen) {
      pop.hidden = false;
      root.classList.add('open');
      settingsMenu.classList.add('picker-open');
      btn.setAttribute('aria-expanded', 'true');
    } else {
      closePicker(root);
    }
  });
  pop.querySelectorAll<HTMLButtonElement>('.settings-picker-opt').forEach((option) => {
    option.addEventListener('click', (event) => {
      event.stopPropagation();
      closePicker(root);
      onPick(option.dataset.value ?? '');
    });
  });
}

/** 昼夜下拉与说明：跟随日出日落时显示所在城市的日出 / 日落时刻。 */
function syncAutoThemeUi(): void {
  const labels: Record<ThemeChoice, string> = { day: '白天', night: '夜晚', auto: '日出日落' };
  setPickerValue(themePicker, themeMode, labels[themeMode]);
  autoTheme = themeMode === 'auto';
  autoThemeNote.textContent =
    themeMode === 'auto'
      ? autoThemeSunrise && autoThemeSunset
        ? `日出 ${autoThemeSunrise} · 日落 ${autoThemeSunset}`
        : '按所在城市日出日落自动切换昼夜'
      : '可选择白天 / 夜晚，或跟随所在城市日出日落';
}

/** 天气下拉与实况说明：选跟随天气时实时显示当前天气和场景。 */
function syncAutoWeatherUi(): void {
  const labels: Record<WeatherChoice, string> = { clear: '晴天', rain: '下雨', snow: '下雪', auto: '当前天气' };
  setPickerValue(weatherPicker, weatherMode, labels[weatherMode]);
  autoWeather = weatherMode === 'auto';
  const scene = weather === 'rain' ? '雨天' : weather === 'snow' ? '雪天' : '晴天';
  autoWeatherNote.textContent = autoWeather
    ? autoWeatherDesc
      ? `当前${autoWeatherDesc} · 场景：${scene}`
      : `按当前城市天气切换 · 场景：${scene}`
    : '可选择晴天 / 下雨 / 下雪，或跟随当前城市天气';
}

function syncPreviewUi(): void {
  previewChip.classList.toggle('show', previewOnly && !livePreview);
}

function showPreviewGate(): void {
  if (!previewOnly || previewGateSeen || galleryView || livePreview) return;
  previewGateSeen = true;
  writeStored(STORAGE_PREVIEW_GATE, '1');
  previewGate.classList.add('show');
  previewGateShown = true;
}

function hidePreviewGate(): void {
  previewGate.classList.remove('show');
}

function setPreviewOnly(on: boolean): void {
  if (previewOnly === on) {
    syncPreviewUi();
    return;
  }

  previewOnly = on;
  if (on) {
    realControlBeforePreview = realControl;
    realControl = false;
    viewer?.setRoomLights([]);
    previewGateShown = false;
    showPreviewGate();
  } else {
    realControl = realControlBeforePreview;
    hidePreviewGate();
  }
  syncSettingsUi();
  syncPreviewUi();
  postRealControl();
}

function bindUi(): void {
  syncSettingsUi();
  syncPreviewUi();
  // 自动昼夜 / 自动天气靠宿主算日出日落与实况、落盘偏好，独立打开网页时没有宿主就不摆这两个开关
  autoThemeSection.hidden = !hostBridge;
  autoWeatherSection.hidden = !hostBridge;
  // 菜单里的「房间名」开关也顺带说明：名字不只是标注，还能点开看。
  btnLabels.title = '显示房间名，点名字可放大这一间';

  // 点画面任何一处都先收掉首次引导和展开中的房间列表，不挡后续操作。
  canvas.addEventListener('pointerdown', () => {
    hideRoomGuide();
    setDockOpen(false);
  });

  roomDockBtn.addEventListener('click', () => {
    setDockOpen(!roomDock.classList.contains('open'));
  });

  // 点面板外面收起：按钮自己算在 roomDock 里，不会被这条提前关掉。
  document.addEventListener(
    'pointerdown',
    (event) => {
      const target = event.target as Node | null;
      if (target && roomDock.contains(target)) return;
      setDockOpen(false);
    },
    true,
  );

  previewGateOk.addEventListener('click', hidePreviewGate);

  btnSettings.addEventListener('click', () => {
    setSettingsOpen(!settingsMenu.classList.contains('show'));
  });

  toggleRealControl.addEventListener('change', () => {
    if (previewOnly) {
      toggleRealControl.checked = false;
      showToast('样板间只做演示，不会控制真实设备');
      return;
    }
    realControl = toggleRealControl.checked;
    writeStored(STORAGE_REAL_CONTROL, realControl ? '1' : '0');
    syncSettingsUi();
    postRealControl();
    showToast(realControl ? '已开启真实设备控制' : '已切换为仅界面调试');
  });

  document.addEventListener(
    'pointerdown',
    (event) => {
      const target = event.target as Node | null;
      if (target && (themePicker.contains(target) || weatherPicker.contains(target))) return;
      closePickers();
    },
    true,
  );

  bindPicker(themePicker, (raw) => {
    const mode = normalizeThemeChoice(raw);
    if (hostBridge) {
      postToHost({ type: 'themeMode', mode });
      return;
    }
    themeMode = mode;
    autoTheme = mode === 'auto';
    if (mode === 'auto') setNight(localAutoNight());
    else setNight(mode === 'night');
    syncThemeSeg();
    syncAutoThemeUi();
    showToast(mode === 'auto' ? '已切换为跟随日出日落' : mode === 'night' ? '已切换为夜晚' : '已切换为白天');
  });

  bindPicker(weatherPicker, (raw) => {
    const mode = normalizeWeatherChoice(raw);
    if (hostBridge) {
      postToHost({ type: 'weatherMode', mode });
      return;
    }
    weatherMode = mode;
    autoWeather = mode === 'auto';
    setWeather(mode === 'auto' ? weather : mode, mode);
    syncAutoWeatherUi();
    showToast(mode === 'auto' ? '已切换为跟随当前天气' : `已切换为${mode === 'rain' ? '下雨' : mode === 'snow' ? '下雪' : '晴天'}`);
  });

  overviewRange.addEventListener('input', () => {
    const next = clampNumber(Number(overviewRange.value), 0.7, 1.6);
    const factor = next / overviewDistance;
    overviewDistance = next;
    overviewValue.textContent = `${overviewDistance.toFixed(2)}×`;
    // 拖动过程中就推拉镜头：只看当前视角远近，松手时不再整屏跳一下。
    if (Math.abs(factor - 1) > 0.0001) viewer?.scaleDistance(factor);
  });

  overviewRange.addEventListener('change', () => {
    writeStored(STORAGE_OVERVIEW, overviewDistance.toFixed(2));
    viewer?.setOverviewDistance(overviewDistance);
  });

  deviceRange.addEventListener('input', () => {
    deviceScale = clampNumber(Number(deviceRange.value), 0.65, 1.6);
    deviceValue.textContent = `${Math.round(deviceScale * 100)}%`;
    viewer?.setDeviceScale(deviceScale);
  });

  deviceRange.addEventListener('change', () => {
    writeStored(STORAGE_DEVICE_SCALE, deviceScale.toFixed(2));
  });

  themeSeg.querySelectorAll<HTMLButtonElement>('button').forEach((button) => {
    button.addEventListener('click', () => {
      const mode = normalizeThemeChoice(button.dataset.mode);
      if (hostBridge) {
        postToHost({ type: 'themeMode', mode });
        return;
      }
      themeMode = mode;
      if (mode === 'auto') setNight(localAutoNight());
      else setNight(mode === 'night');
      syncThemeSeg();
    });
  });

  weatherSeg.querySelectorAll<HTMLButtonElement>('button').forEach((button) => {
    button.addEventListener('click', () => {
      const mode = normalizeWeatherChoice(button.dataset.weather);
      if (hostBridge) {
        postToHost({ type: 'weatherMode', mode });
        return;
      }
      weatherMode = mode;
      setWeather(mode === 'auto' ? 'clear' : mode, mode);
    });
  });

  btnLabels.addEventListener('click', () => {
    labelsOn = !labelsOn;
    viewer?.setLabelsVisible(labelsOn);
    btnLabels.classList.toggle('on', labelsOn);
    // 网页里改了显示开关，原生顶栏那排胶囊要立刻跟着亮灭。
    postToHost({ type: 'viewToggle', key: 'labels', on: labelsOn });
    if (labelsOn) maybeShowRoomGuide();
    else {
      hideRoomGuide();
      hideRoomTip();
    }
    setSettingsOpen(false);
  });

  btnDevices.addEventListener('click', () => {
    devicesOn = !devicesOn;
    viewer?.setDevicesVisible(devicesOn);
    btnDevices.classList.toggle('on', devicesOn);
    postToHost({ type: 'viewToggle', key: 'devices', on: devicesOn });
    tip.classList.remove('show');
    if (!devicesOn) {
      closeCurtainPanel();
      quickPanel.close();
    }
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
    // 一键把全景距离、设备大小和层高都恢复默认。
    const prevOverview = overviewDistance;
    overviewDistance = DEFAULT_OVERVIEW;
    overviewRange.value = overviewDistance.toFixed(2);
    overviewValue.textContent = `${overviewDistance.toFixed(2)}×`;
    writeStored(STORAGE_OVERVIEW, overviewDistance.toFixed(2));
    viewer?.setOverviewDistance(overviewDistance);
    if (Math.abs(prevOverview - overviewDistance) > 0.0001) {
      viewer?.scaleDistance(overviewDistance / prevOverview);
    }

    deviceScale = DEFAULT_DEVICE_SCALE;
    deviceRange.value = deviceScale.toFixed(2);
    deviceValue.textContent = `${Math.round(deviceScale * 100)}%`;
    viewer?.setDeviceScale(deviceScale);
    writeStored(STORAGE_DEVICE_SCALE, deviceScale.toFixed(2));

    const next = DEFAULT_CEILING;
    cutRange.value = String(next);
    const applied = viewer?.setCeilingHeight(next) ?? next;
    syncHeightUi(applied);
    postToHost({ type: 'wallHeight', value: applied });
  });

  // 松手后把层高回给宿主落盘；拖动过程中只更新画面，不反复发消息。
  cutRange.addEventListener('change', () => {
    const next = Number(cutRange.value);
    if (Number.isFinite(next)) postToHost({ type: 'wallHeight', value: next });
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
      if (previewGate.classList.contains('show')) {
        hidePreviewGate();
        return;
      }
      if (settingsMenu.classList.contains('show')) {
        setSettingsOpen(false);
        return;
      }
      if (roomDock.classList.contains('open')) {
        setDockOpen(false);
        return;
      }
      if (quickPanel.isOpen) {
        quickPanel.close();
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
      weather?: string;
      on?: boolean;
      ok?: boolean;
      mode?: string;
      value?: number;
      states?: Record<string, boolean>;
      rooms?: string[];
      curtains?: Record<string, Record<string, number>>;
      controls?: Record<string, PlanDeviceControl>;
      json?: unknown;
      text?: string;
      sunrise?: string;
      sunset?: string;
      desc?: string;
    };

    switch (message.type) {
      case 'previewOnly':
        setPreviewOnly(!!message.on);
        break;
      case 'theme':
        setNight(!!message.night);
        break;
      case 'themeMode':
        themeMode = normalizeThemeChoice(message.mode);
        if (typeof message.night === 'boolean') setNight(message.night);
        syncThemeSeg();
        break;
      case 'weather':
        if (typeof message.mode === 'string') {
          weatherMode = normalizeWeatherChoice(message.mode);
          autoWeather = weatherMode === 'auto';
        }
        setWeather(message.weather ?? 'clear', message.mode);
        syncAutoWeatherUi();
        break;
      case 'autoWeather':
        autoWeather = !!message.on;
        autoWeatherDesc = typeof message.desc === 'string' ? message.desc : '';
        if (typeof message.weather === 'string') setWeather(message.weather, autoWeather ? 'auto' : undefined);
        syncAutoWeatherUi();
        break;
      case 'autoTheme':
        autoTheme = !!message.on;
        autoThemeSunrise = typeof message.sunrise === 'string' ? message.sunrise : '';
        autoThemeSunset = typeof message.sunset === 'string' ? message.sunset : '';
        if (autoTheme) themeMode = 'auto';
        else if (themeMode === 'auto') themeMode = night ? 'night' : 'day';
        syncThemeSeg();
        syncAutoThemeUi();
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
        if (labelsOn) maybeShowRoomGuide();
        else hideRoomGuide();
        break;
      case 'doors':
        doorsOn = message.on !== false;
        viewer?.setDoorsVisible(doorsOn);
        break;
      case 'lock25d':
        locked25D = !!message.on;
        viewer?.setLock25D(locked25D);
        break;
      case 'hint':
        // 底部操作提示由宿主给文案：锁定 2.5D 时换成只能平移的那一句。
        if (typeof message.text === 'string' && message.text) hint.textContent = message.text;
        break;
      case 'wallHeight':
        if (typeof message.value === 'number') {
          const applied = viewer?.setCeilingHeight(message.value) ?? message.value;
          syncHeightUi(applied);
        }
        break;
      case 'reset':
        viewer?.focusRoom(null);
        viewer?.resetView(true);
        break;
      case 'deviceStates':
        // 真实控制下接受真机回读：本地点击后的状态由宿主轮询回来的实际值校正。
        if (realControl && !previewOnly) viewer?.setDeviceStates(message.states ?? {});
        break;
      case 'roomLights':
        // 真机房间有没有亮灯：没绑点位 / 只绑了部分灯的房间也按房间名亮起来。
        if (realControl && !previewOnly) {
          viewer?.setRoomLights(Array.isArray(message.rooms) ? message.rooms : []);
        }
        break;
      case 'deviceControls':
        // 宿主按真机规格拼好的快捷面板描述：点开面板时照着它铺控件与量程
        quickPanel.setControls(message.controls);
        break;
      case 'demoStates':
        // 样板间的一键灯控：宿主已经把演示灯态翻好，直接对齐圆点和房间暖光。
        viewer?.setDeviceStates(message.states ?? {});
        break;
      case 'allLights':
        // 一键全开 / 全关灯的结果提示；有个别灯没响应时如实说明。
        showToast(
          message.ok === false
            ? message.on
              ? '有些灯没能打开，已按真机状态对齐'
              : '有些灯没能关上，已按真机状态对齐'
            : message.on
              ? '所有灯已打开'
              : '所有灯已关闭',
        );
        break;
      case 'curtainStates':
        if (realControl && !previewOnly) viewer?.setCurtainPositions(message.curtains ?? {});
        break;
      case 'reloadStart':
        // 宿主准备整页重载（进 / 出展馆）：先把遮罩立刻顶出来，别让旧画面停在那一动不动。
        showLoading(typeof message.text === 'string' && message.text ? message.text : '正在加载 3D 场景');
        break;
      case 'plan':
        if (message.json) {
          try {
            const next = normalizePlan(message.json);
            // 首屏那份交给 loadInitialPlan 统一收尾（它负责收起加载遮罩）
            if (deliverHostPlan(next)) break;
            void applyPlanWithLoading(next, '正在切换户型');
          } catch (error) {
            console.error(error);
          }
        }
        break;
      case 'livePlan':
        // 实时预览窗专用：不亮遮罩、不重置镜头，静默把最新户型落进场景
        if (message.json) {
          try {
            const next = normalizePlan(message.json);
            if (deliverHostPlan(next)) break;
            applyLivePlan(next);
          } catch (error) {
            console.error(error);
          }
        }
        break;
    }
  });
  postToHost({ type: 'ready' });
  postRealControl();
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

  let plan: PlanDocument | null = null;
  if (embedded && hostBridge) {
    // 内嵌软件：宿主手里就是当前这套户型，ready 后直接经桥推过来，不再读盘。
    // macOS 的 WKWebView 用 mhh:// 私有协议托管页面，fetch 读不到同目录文件，
    // 以前一失败就退回下面的内置一居室样张，3D 里看着挤成一团。
    plan = await waitForHostPlan(6000);
  } else {
    const candidates = [requested, 'plan.local.json', 'plan.json'].filter(
      (value): value is string => !!value,
    );
    for (const url of candidates) {
      plan = await tryFetchPlan(url);
      if (plan || pendingPlan) break;
    }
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

/** 实时预览推送：编辑器里每改一下就调用一次，沿用现有镜头原地重建，不闪遮罩。 */
function applyLivePlan(plan: PlanDocument): void {
  planEpoch += 1;
  if (!viewer) {
    pendingPlan = plan;
    return;
  }
  applyPlan(plan, true);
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

function applyPlan(plan: PlanDocument, keepView = false): void {
  if (!viewer) return;
  closeCurtainPanel();
  quickPanel.reset();
  let result: PlanLoadResult;
  try {
    result = viewer.load(plan, keepView);
  } catch (error) {
    console.error(error);
    showToast('户型数据读不出来');
    return;
  }

  // 标题下面不再挂面积：90㎡ 这类整段去掉，留自定义副标题，没有就只写方案名。
  const subtitle = stripArea((plan.Subtitle || '').trim());
  planName.textContent = subtitle ? `${plan.Name} · ${subtitle}` : plan.Name;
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
  // 实时预览沿用当前镜头：不落 2.5D 固定机位，也不重新取景
  if (!keepView) {
    viewer.setLock25D(locked25D, false);
    // 先按这套户型的包围盒取一次景，再套机位：否则换到更大的户型会贴脸
    viewer.resetView(false);
  }
  btnLabels.classList.toggle('on', labelsOn);
  btnDevices.classList.toggle('on', devicesOn);
  syncSpaceSelection(null);
  tip.classList.remove('show');
  hideRoomTip();
  hideRoomGuide();
  setDockOpen(false);
  syncPreviewUi();
  if (previewOnly && !previewGateShown) showPreviewGate();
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
      kind: room.spec.Id ? 'room' : 'label',
      roomId: room.spec.Id || undefined,
      x: room.center.x,
      z: room.center.z,
    }));
  }

  roomList.textContent = '';
  roomButtons = spaces.map((space) => {
    const button = createSpaceButton(space);
    button.addEventListener('click', () => focusSpace(space));
    roomList.appendChild(button);
    return button;
  });

  // 内嵌软件时左下角那枚房间胶囊用同一份 spaces：两边高亮永远一致。
  // 点开后面板常驻，点房间只切聚焦，不替用户把列表收起来。
  roomDockList.textContent = '';
  dockButtons = spaces.map((space) => {
    const button = createSpaceButton(space);
    button.addEventListener('click', () => focusSpace(space));
    roomDockList.appendChild(button);
    return button;
  });
  roomDockCount.textContent = String(spaces.length);
  roomDock.classList.toggle('empty', spaces.length === 0);
}

function createSpaceButton(space: SpaceEntry): HTMLButtonElement {
  const button = document.createElement('button');
  button.type = 'button';
  button.className = 'room-item';
  button.dataset.space = space.key;
  button.title = '点击聚焦这间';

  const dot = document.createElement('span');
  dot.className = 'room-dot';
  const name = document.createElement('span');
  name.className = 'room-name';
  name.textContent = space.name;

  button.append(dot, name);
  return button;
}

/** 点一间房：已聚焦就回到全屋，有独立房间就拉近，只有文字标签就按坐标聚焦。 */
function focusSpace(space: SpaceEntry): void {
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
}

function setDockOpen(open: boolean): void {
  roomDock.classList.toggle('open', open);
  roomDockBtn.setAttribute('aria-expanded', String(open));
}

function syncSpaceSelection(key: string | null): void {
  focusedSpace = key;
  for (const button of roomButtons) {
    const active = button.dataset.space === key;
    button.classList.toggle('active', active);
    button.title = active ? '点击回到全屋' : '点击聚焦这间';
  }
  for (const button of dockButtons) {
    const active = button.dataset.space === key;
    button.classList.toggle('active', active);
    button.title = active ? '点击回到全屋' : '点击聚焦这间';
  }
  // 胶囊上直接写当前房间名：不用展开也知道正聚焦在哪一间。
  const current = spaces.find((space) => space.key === key);
  roomDockLabel.textContent = current ? current.name : '房间';
}

function syncHeightUi(height: number): void {
  const clamped = Math.min(3, Math.max(1, height));
  cutRange.value = clamped.toFixed(2);
  cutValue.textContent = `${clamped.toFixed(2)}m`;
  btnFullWall.textContent = '默认';
  btnFullWall.title = '恢复默认全景距离、设备大小与层高';
}

function syncThemeSeg(): void {
  const active = themeMode === 'auto' ? 'auto' : night ? 'night' : 'day';
  themeSeg.querySelectorAll<HTMLButtonElement>('button').forEach((button) => {
    button.classList.toggle('on', button.dataset.mode === active);
  });
  syncAutoThemeUi();
}

function setNight(next: boolean): void {
  night = next;
  document.body.dataset.theme = night ? 'night' : 'day';
  if (metaTheme) metaTheme.content = night ? '#05070d' : '#3d639f';
  syncThemeSeg();
  viewer?.setTheme(night);
}

function setWeather(next: WeatherMode | string, mode?: string): void {
  weather = normalizeWeather(next);
  weatherMode = mode === undefined ? (weatherMode === 'auto' ? 'auto' : weather) : normalizeWeatherChoice(mode);
  document.body.dataset.weather = weather;
  const active = weatherMode === 'auto' ? 'auto' : weather;
  weatherSeg.querySelectorAll<HTMLButtonElement>('button').forEach((button) => {
    button.classList.toggle('on', button.dataset.weather === active);
  });
  syncAutoWeatherUi();
  viewer?.setWeather(weather);
}

function normalizeThemeChoice(value: unknown): ThemeChoice {
  return value === 'day' || value === 'night' || value === 'auto' ? value : 'night';
}

function normalizeWeatherChoice(value: unknown): WeatherChoice {
  return value === 'rain' || value === 'snow' || value === 'auto' ? value : 'clear';
}

/** 独立打开网页（无宿主）时的自动昼夜兜底：按本机时间的粗略作息估算。 */
function localAutoNight(): boolean {
  const hour = new Date().getHours();
  return hour < 6 || hour >= 18;
}

function showRoomTip(label: RoomLabelInfo, x: number, y: number): void {
  if (curtainDevice || quickPanel.isOpen) return;
  if (roomTipName.textContent !== label.name) roomTipName.textContent = label.name;
  const hint = label.focused ? '点击回到全屋' : '点击聚焦';
  if (roomTipHint.textContent !== hint) roomTipHint.textContent = hint;
  roomTip.classList.toggle('focused', label.focused);
  const left = Math.min(x, window.innerWidth - 190);
  const top = Math.min(y, window.innerHeight - 72);
  roomTip.style.left = `${Math.max(8, left)}px`;
  roomTip.style.top = `${Math.max(8, top)}px`;
  roomTip.classList.add('show');
}

function hideRoomTip(): void {
  roomTip.classList.remove('show');
}

/** 一次性引导：只在第一次看到房间名时露一下，点任意处或几秒后收起。 */
function showRoomGuide(): void {
  if (roomGuideSeen) return;
  roomGuideSeen = true;
  writeStored(STORAGE_ROOM_GUIDE, '1');
  window.clearTimeout(roomGuideTimer);
  roomGuide.classList.add('show');
  roomGuideTimer = window.setTimeout(() => roomGuide.classList.remove('show'), 4200);
}

function hideRoomGuide(): void {
  if (!roomGuide.classList.contains('show')) return;
  window.clearTimeout(roomGuideTimer);
  roomGuide.classList.remove('show');
}

/** 房间名真正显示出来、且首屏遮罩已经收掉时，才轮得到这枚引导。 */
function maybeShowRoomGuide(): void {
  if (!viewer || !labelsOn || roomGuideSeen) return;
  if (!loading.classList.contains('done')) return;
  showRoomGuide();
}

function showDeviceTip(device: PlanDevice, x: number, y: number): void {
  if (curtainDevice || quickPanel.isOpen) return;
  hideRoomTip();
  tipName.textContent = deviceLabel(device);
  const layers = device.CurtainLayers?.length ?? 0;
  if (device.Icon === 'Curtain' && layers > 0) {
    tipText.textContent = layers > 1 ? '双层窗帘 · 点击控制' : '窗帘 · 点击控制';
  } else if (quickPanel.hasDirectSwitch(device)) {
    tipText.textContent = `${deviceKindLabel(device.Icon)} · 点击开关 · 右键菜单`;
  } else {
    tipText.textContent = `${deviceKindLabel(device.Icon)} · 点击控制`;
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
  if (previewOnly) {
    showToast('样板间只做演示，请用顶部「方案」切换户型');
    return;
  }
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
