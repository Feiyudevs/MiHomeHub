import './styles.css';
import type { PlanDevice, PlanDocument } from './types';
import { normalizePlan } from './types';
import { DEMO_PLAN } from './demo';
import { FloorplanViewer, type PlanLoadResult } from './scene';
import type { RoomVisual } from './world';

const $ = <T extends HTMLElement>(id: string): T => document.getElementById(id) as T;

const query = new URLSearchParams(location.search);
const embedded = query.get('embed') === '1';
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
const fileInput = $<HTMLInputElement>('fileInput');
const toast = $<HTMLDivElement>('toast');
const dropMask = $<HTMLDivElement>('dropMask');
const metaTheme = document.querySelector('meta[name="theme-color"]') as HTMLMetaElement | null;

let viewer: FloorplanViewer | null = null;
let night = false;
let labelsOn = false;
let devicesOn = false;
let focusedRoom: string | null = null;
let focusedSpace: string | null = null;
let suppressFocusCallback = false;
let roomButtons: HTMLButtonElement[] = [];
let cutFrame = 0;
let toastTimer = 0;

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

function boot(): void {
  if (embedded) document.body.classList.add('embed');
  try {
    viewer = new FloorplanViewer(canvas, {
      onDeviceHover: (device, x, y) => {
        if (!device) {
          tip.classList.remove('show');
          return;
        }
        showDeviceTip(device, x, y);
      },
      onDeviceChange: (device) => {
        showToast(`${deviceLabel(device)} ${device.IsOn ? '已开启' : '已关闭'}`);
        postToHost({ type: 'device', id: device.Id, on: device.IsOn });
      },
      onRoomFocus: (roomId) => {
        focusedRoom = roomId;
        if (!suppressFocusCallback) syncSpaceSelection(roomId);
        postToHost({ type: 'room', id: roomId });
      },
    });
  } catch (error) {
    console.error(error);
    loadingText.textContent = '当前浏览器没有可用的 WebGL';
    return;
  }

  bindUi();
  bindHostBridge();
  if (import.meta.env.DEV) {
    (window as unknown as { __floorplanViewer?: FloorplanViewer }).__floorplanViewer = viewer;
  }
  void loadInitialPlan();
}

function bindUi(): void {
  themeSeg.querySelectorAll<HTMLButtonElement>('button').forEach((button) => {
    button.addEventListener('click', () => setNight(button.dataset.mode === 'night'));
  });

  btnLabels.addEventListener('click', () => {
    labelsOn = !labelsOn;
    viewer?.setLabelsVisible(labelsOn);
    btnLabels.classList.toggle('on', labelsOn);
  });

  btnDevices.addEventListener('click', () => {
    devicesOn = !devicesOn;
    viewer?.setDevicesVisible(devicesOn);
    btnDevices.classList.toggle('on', devicesOn);
    tip.classList.remove('show');
  });

  btnReset.addEventListener('click', () => {
    viewer?.focusRoom(null);
    viewer?.resetView(true);
  });

  cutRange.addEventListener('input', () => {
    const value = Number(cutRange.value);
    cutValue.textContent = `${value.toFixed(2)}m`;
    if (cutFrame) return;
    cutFrame = requestAnimationFrame(() => {
      cutFrame = 0;
      const next = Number(cutRange.value);
      viewer?.setCutHeight(next);
      syncCutUi(next);
    });
  });

  btnFullWall.addEventListener('click', () => {
    const max = Number(cutRange.max);
    const current = Number(cutRange.value);
    const next = current >= max - 0.01 ? Math.max(0.9, max * 0.6) : max;
    cutRange.value = String(next);
    const applied = viewer?.setCutHeight(next) ?? next;
    cutValue.textContent = `${applied.toFixed(2)}m`;
    syncCutUi(applied);
  });

  btnOpen.addEventListener('click', () => fileInput.click());
  fileInput.addEventListener('change', () => {
    const file = fileInput.files?.[0];
    if (file) void openFile(file);
    fileInput.value = '';
  });

  window.addEventListener('keydown', (event) => {
    const target = event.target as HTMLElement | null;
    if (target && /INPUT|TEXTAREA|SELECT/.test(target.tagName)) return;
    if (event.key === 'Escape') {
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
      states?: Record<string, boolean>;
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
        break;
      case 'labels':
        labelsOn = !!message.on;
        viewer?.setLabelsVisible(labelsOn);
        btnLabels.classList.toggle('on', labelsOn);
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
        viewer?.setDeviceStates(message.states ?? {});
        break;
      case 'plan':
        if (message.json) {
          try {
            applyPlan(normalizePlan(message.json));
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
  const params = new URLSearchParams(location.search);
  const requested = params.get('plan');
  const candidates = [requested, 'plan.local.json', 'plan.json'].filter(
    (value): value is string => !!value,
  );

  let plan: PlanDocument | null = null;
  for (const url of candidates) {
    plan = await tryFetchPlan(url);
    if (plan) break;
  }
  if (!plan) plan = normalizePlan(DEMO_PLAN);

  applyPlan(plan);

  await new Promise((resolve) => setTimeout(resolve, 260));
  loading.classList.add('done');
  window.setTimeout(() => loading.remove(), 700);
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
  syncCutUi(result.cutHeight, result.maxWallHeight);
  cutRange.min = '0.3';
  cutRange.max = result.maxWallHeight.toFixed(2);
  cutRange.step = '0.05';
  cutRange.value = result.cutHeight.toFixed(2);
  cutValue.textContent = `${result.cutHeight.toFixed(2)}m`;

  viewer.setTheme(night);
  viewer.setLabelsVisible(labelsOn);
  viewer.setDevicesVisible(devicesOn);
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

function syncCutUi(cut: number, max = Number(cutRange.max)): void {
  cutValue.textContent = `${cut.toFixed(2)}m`;
  btnFullWall.textContent = cut >= max - 0.01 ? '半高' : '全高';
  btnFullWall.title = cut >= max - 0.01 ? '把墙体剖到半高' : '恢复全高墙体';
}

function setNight(next: boolean): void {
  night = next;
  document.body.dataset.theme = night ? 'night' : 'day';
  if (metaTheme) metaTheme.content = night ? '#070b14' : '#6f8db8';
  themeSeg.querySelectorAll<HTMLButtonElement>('button').forEach((button) => {
    button.classList.toggle('on', (button.dataset.mode === 'night') === night);
  });
  viewer?.setTheme(night);
}

function showDeviceTip(device: PlanDevice, x: number, y: number): void {
  tipName.textContent = deviceLabel(device);
  tipText.textContent = device.IsOn ? '已开启 · 点击关闭' : '已关闭 · 点击开启';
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
    applyPlan(plan);
    showToast(`已打开 ${plan.Name}`);
  } catch (error) {
    console.error(error);
    showToast('不是有效的户型 JSON');
  }
}

const themeParam = new URLSearchParams(location.search).get('theme');
if (themeParam === 'night') setNight(true);

boot();
