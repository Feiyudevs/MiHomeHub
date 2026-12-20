import type { PlanDevice, PlanDeviceControl } from './types';
import { glyphColor, paintGlyph } from './devices';
import { deviceKindLabel, deviceLabel } from './labels';

/** 面板副标题用的品类名（面板形态而非图标名，浴霸 / 净化器等更贴近控件）。 */
const KIND_LABELS: Record<string, string> = {
  light: '灯光',
  ac: '空调',
  curtain: '窗帘',
  fan: '风扇',
  airPurifier: '空气净化器',
  bathHeater: '浴霸',
  waterHeater: '热水器',
  airer: '晾衣架',
  power: '开关',
  status: '状态',
};

export interface QuickPanelSend {
  on?: boolean;
  value?: number;
  text?: string;
}

export interface QuickPanelHooks {
  /** 面板里改了一步：power 带 on，滑杆 / 步进 / 选项带 value，功能键 / 升降带 text。 */
  send: (device: PlanDevice, action: string, payload: QuickPanelSend) => void;
  /** 面板刚打开：让宿主回读一次真机状态再推最新描述。 */
  query: (device: PlanDevice) => void;
  toast: (text: string) => void;
}

/**
 * 没绑真机 / 样板间时的演示面板：按设备图标给一套合理量程，
 * 让每个品类点开都有对应的控件（灯有亮度色温、空调有温度模式、浴霸有功能键…）。
 */
function demoControl(device: PlanDevice): PlanDeviceControl {
  const statusOnly = device.Icon === 'Camera' || device.Icon === 'Sensor' || device.Icon === 'Lock';
  const base: PlanDeviceControl = {
    Kind: 'power',
    Bound: false,
    Online: false,
    Power: statusOnly ? null : device.IsOn,
  };
  switch (device.Icon) {
    case 'Light':
      return {
        ...base,
        Kind: 'light',
        Sliders: [
          { Key: 'brightness', Label: '亮度', Value: 100, Min: 1, Max: 100, Step: 1, Unit: '%' },
          { Key: 'colorTemp', Label: '色温', Value: 4000, Min: 2700, Max: 6500, Step: 100, Unit: 'K' },
        ],
      };
    case 'Ac':
      return {
        ...base,
        Kind: 'ac',
        Steppers: [{ Key: 'targetTemp', Label: '温度', Value: 26, Min: 16, Max: 30, Step: 1, Unit: '℃' }],
        Chips: [
          {
            Key: 'mode',
            Label: '模式',
            Value: 1,
            Options: [
              { Value: 0, Label: '自动' },
              { Value: 1, Label: '制冷' },
              { Value: 2, Label: '除湿' },
              { Value: 3, Label: '送风' },
              { Value: 4, Label: '制热' },
            ],
          },
          {
            Key: 'fan',
            Label: '风速',
            Value: 0,
            Options: [
              { Value: 0, Label: '自动' },
              { Value: 1, Label: '低' },
              { Value: 2, Label: '中' },
              { Value: 3, Label: '高' },
            ],
          },
        ],
      };
    case 'Fan':
    case 'AirPurifier':
      return {
        ...base,
        Kind: device.Icon === 'AirPurifier' ? 'airPurifier' : 'fan',
        Chips: [
          {
            Key: 'level',
            Label: '档位',
            Value: 1,
            Options: [
              { Value: 1, Label: '1档' },
              { Value: 2, Label: '2档' },
              { Value: 3, Label: '3档' },
            ],
          },
        ],
      };
    case 'BathHeater':
      return {
        ...base,
        Kind: 'bathHeater',
        Power: null,
        Functions: [
          { Key: 'Light:照明', Label: '照明', On: device.IsOn },
          { Key: 'Heat:取暖', Label: '取暖', On: false },
          { Key: 'Blow:吹风', Label: '吹风', On: false },
          { Key: 'Ventilate:换气', Label: '换气', On: false },
        ],
      };
    case 'WaterHeater':
      return {
        ...base,
        Kind: 'waterHeater',
        Steppers: [{ Key: 'targetTemp', Label: '水温', Value: 48, Min: 30, Max: 75, Step: 1, Unit: '℃' }],
        Chips: [
          {
            Key: 'mode',
            Label: '模式',
            Value: 0,
            Options: [
              { Value: 0, Label: '增容' },
              { Value: 1, Label: '节能' },
              { Value: 2, Label: '速热' },
            ],
          },
        ],
      };
    case 'Airer':
      return {
        ...base,
        Kind: 'airer',
        Power: null,
        Actions: [
          { Key: 'up', Label: '上升' },
          { Key: 'pause', Label: '暂停' },
          { Key: 'down', Label: '下降' },
        ],
      };
    case 'Camera':
    case 'Sensor':
    case 'Lock':
      return { ...base, Kind: 'status', Power: null };
    default:
      return base;
  }
}

function formatValue(value: number, unit?: string | null): string {
  const text = Math.abs(value - Math.round(value)) < 0.05 ? String(Math.round(value)) : value.toFixed(1);
  return `${text}${unit ?? ''}`;
}

function make<K extends keyof HTMLElementTagNameMap>(tag: K, className = ''): HTMLElementTagNameMap[K] {
  const node = document.createElement(tag);
  if (className) node.className = className;
  return node;
}

/**
 * 点 3D 里的设备控件时弹出的快捷面板。
 * 面板形态跟着点位品类的「控制描述」走：灯光给亮度色温滑杆，空调给温度步进 + 模式风速 Chip，
 * 浴霸给功能键，晾衣架给升降三键，开关类只给一颗总开关，只读设备只显示状态。
 */
export class QuickPanel {
  readonly el: HTMLDivElement;
  private device: PlanDevice | null = null;
  private control: PlanDeviceControl | null = null;
  /** 宿主推来的整份面板描述：点位 Id → 该点位能显示的控件。 */
  private controls = new Map<string, PlanDeviceControl>();
  /** 正在拖滑杆：这期间宿主推来的重建先让路，别把拇指底下的滑杆换掉。 */
  private dragging = false;

  constructor(private hooks: QuickPanelHooks) {
    this.el = make('div', 'quick-panel');
    document.body.appendChild(this.el);
    this.el.addEventListener('click', (event) => this.onClick(event));
    this.el.addEventListener('input', (event) => this.onInput(event));
    this.el.addEventListener('change', (event) => this.onChange(event));
    this.el.addEventListener('pointerdown', (event) => {
      const target = event.target as HTMLElement | null;
      if (target?.closest('input[data-slider]')) this.dragging = true;
    });
    window.addEventListener('pointerup', () => {
      if (!this.dragging) return;
      // 松手后让 change 先跑完；没改值没触发 change 的情况也把闸门放开
      window.setTimeout(() => {
        this.dragging = false;
      }, 0);
    });
  }

  get isOpen(): boolean {
    return this.el.classList.contains('show');
  }

  open(device: PlanDevice, x: number, y: number): void {
    if (this.device?.Id !== device.Id) this.control = null;
    this.device = device;
    this.dragging = false;
    this.control = this.resolve(device);
    this.render();
    this.el.classList.add('show');
    this.place(x, y);
    this.hooks.query(device);
  }

  close(): void {
    if (!this.el.classList.contains('show')) return;
    this.el.classList.remove('show');
    this.device = null;
    this.control = null;
    this.dragging = false;
  }

  /** 切方案时连宿主描述一起清掉，避免拿着上一份户型的能力表。 */
  reset(): void {
    this.close();
    this.controls.clear();
  }

  /** 宿主推来的整份面板描述（按点位 Id）。 */
  setControls(map: Record<string, PlanDeviceControl> | undefined): void {
    if (!map) return;
    this.controls = new Map(Object.entries(map));
    const device = this.device;
    const current = this.control;
    if (!device || !current || !this.isOpen || this.dragging) return;

    const next = this.resolve(device);
    if (next.Bound) {
      // 绑定了真机：以宿主描述为准重建（下发失败时宿主会把读数回拨再推一份）
      this.control = next;
      this.render();
      return;
    }
    // 本地演示：只对齐绑定 / 在线标记，不丢手里已经调好的演示值
    current.Kind = next.Kind;
    current.Bound = next.Bound;
    current.Online = next.Online;
    if (next.StatusText !== undefined) current.StatusText = next.StatusText;
    this.refreshHead();
  }

  /**
   * 这个点位有没有可以直接点一下的总开关：宿主描述有 Power 就是有；
   * 窗帘（分层控制卡）、浴霸、晾衣架、只读设备这类没有总开关的走菜单。
   */
  hasDirectSwitch(device: PlanDevice): boolean {
    if (device.Icon === 'Curtain') return false;
    return typeof this.resolve(device).Power === 'boolean';
  }

  /** 宿主描述优先；未绑定或没有描述时按品类合成演示面板。 */
  private resolve(device: PlanDevice): PlanDeviceControl {
    const host = this.controls.get(device.Id);
    const demo = demoControl(device);
    if (!host) return demo;
    if (host.Bound) return host;
    return {
      ...demo,
      Kind: host.Kind || demo.Kind,
      Bound: false,
      Online: host.Online,
      StatusText: host.StatusText ?? demo.StatusText,
    };
  }

  private subtitle(device: PlanDevice, c: PlanDeviceControl): string {
    const kind = KIND_LABELS[c.Kind] ?? deviceKindLabel(device.Icon);
    if (!c.Bound) return `${kind} · 未绑定`;
    if (!c.Online) return `${kind} · 离线`;
    if (c.Power === true) return `${kind} · 已开启`;
    if (c.Power === false) return `${kind} · 已关闭`;
    return `${kind} · 在线`;
  }

  private noteText(c: PlanDeviceControl): string | null {
    if (c.StatusText) return c.StatusText;
    if (!c.Bound) return '未绑定真实设备 · 仅本地演示';
    if (!c.Online) return '设备离线，暂不可控';
    return null;
  }

  private place(x: number, y: number): void {
    const width = this.el.offsetWidth;
    const height = this.el.offsetHeight;
    let left = x + 18;
    let top = y + 16;
    if (left + width > window.innerWidth - 12) left = x - width - 18;
    if (top + height > window.innerHeight - 12) top = y - height - 16;
    this.el.style.left = `${Math.max(12, left)}px`;
    this.el.style.top = `${Math.max(12, top)}px`;
  }

  private render(): void {
    const device = this.device;
    const c = this.control;
    if (!device || !c) return;

    this.el.replaceChildren();

    const head = make('div', 'quick-head');
    const badge = make('span', 'quick-badge');
    const canvas = make('canvas');
    canvas.width = 56;
    canvas.height = 56;
    const night = document.body.dataset.theme === 'night';
    const lit = c.Power ?? c.Functions?.some((fn) => fn.On) ?? false;
    paintGlyph(canvas, device.Icon, glyphColor(device.Icon, !!lit, night));
    badge.appendChild(canvas);

    const titles = make('div', 'quick-titles');
    const title = make('span', 'quick-title');
    title.textContent = deviceLabel(device);
    const sub = make('span', 'quick-sub');
    sub.textContent = this.subtitle(device, c);
    titles.append(title, sub);

    const close = make('button', 'quick-close');
    close.type = 'button';
    close.setAttribute('aria-label', '关闭');
    close.textContent = '×';
    head.append(badge, titles, close);
    this.el.appendChild(head);

    this.el.appendChild(make('div', 'quick-line'));

    const body = make('div', 'quick-body');
    const off = c.Power === false;

    // 总开关
    if (typeof c.Power === 'boolean') {
      const row = make('div', 'quick-row quick-power');
      const label = make('span', 'quick-label');
      label.textContent = '电源';
      const sw = make('button', `quick-switch${c.Power ? ' on' : ''}`);
      sw.type = 'button';
      sw.dataset.action = 'power';
      sw.setAttribute('role', 'switch');
      sw.setAttribute('aria-checked', String(c.Power));
      sw.title = c.Power ? '点击关闭' : '点击开启';
      sw.appendChild(make('span', 'quick-switch-knob'));
      row.append(label, sw);
      body.appendChild(row);
    }

    // 多选功能键（浴霸）
    if (c.Functions && c.Functions.length > 0) {
      const wrap = make('div', 'quick-chips quick-funcs inline');
      const label = make('span', 'quick-label');
      label.textContent = '功能';
      const row = make('div', 'quick-chip-row');
      for (const fn of c.Functions) {
        const btn = make('button', `quick-chip${fn.On ? ' on' : ''}`);
        btn.type = 'button';
        btn.dataset.action = 'function';
        btn.dataset.key = fn.Key;
        btn.textContent = fn.Label;
        btn.setAttribute('aria-pressed', String(fn.On));
        row.appendChild(btn);
      }
      wrap.append(label, row);
      body.appendChild(wrap);
    }

    // 滑杆：亮度 / 色温 / 无级风速
    for (const s of c.Sliders ?? []) {
      const wrap = make('div', `quick-slider${off ? ' dim' : ''}`);
      const line = make('div', 'quick-row-head');
      const label = make('span', 'quick-label');
      label.textContent = s.Label;
      const value = make('span', 'quick-value');
      value.textContent = formatValue(s.Value, s.Unit);
      line.append(label, value);
      const input = make('input', 'quick-range');
      input.type = 'range';
      input.dataset.slider = s.Key;
      input.min = String(s.Min);
      input.max = String(s.Max);
      input.step = String(s.Step > 0 ? s.Step : 1);
      input.value = String(s.Value);
      input.setAttribute('aria-label', s.Label);
      wrap.append(line, input);
      body.appendChild(wrap);
    }

    // 步进器：空调温度 / 水温
    for (const s of c.Steppers ?? []) {
      const row = make('div', 'quick-row');
      const label = make('span', 'quick-label');
      label.textContent = s.Label;
      const stepper = make('div', 'quick-stepper');
      stepper.dataset.key = s.Key;
      const minus = make('button', 'quick-step');
      minus.type = 'button';
      minus.dataset.action = 'step';
      minus.dataset.key = s.Key;
      minus.dataset.dir = '-1';
      minus.textContent = '−';
      minus.title = '调低';
      minus.disabled = s.Value <= s.Min + 0.001;
      const value = make('span', 'quick-step-value');
      value.textContent = formatValue(s.Value, s.Unit);
      const plus = make('button', 'quick-step');
      plus.type = 'button';
      plus.dataset.action = 'step';
      plus.dataset.key = s.Key;
      plus.dataset.dir = '1';
      plus.textContent = '+';
      plus.title = '调高';
      plus.disabled = s.Value >= s.Max - 0.001;
      stepper.append(minus, value, plus);
      row.append(label, stepper);
      body.appendChild(row);
    }

    // 选项 Chip：模式 / 风速档位
    for (const chips of c.Chips ?? []) {
      const wrap = make('div', `quick-chips inline${off ? ' dim' : ''}`);
      const label = make('span', 'quick-label');
      label.textContent = chips.Label;
      const row = make('div', 'quick-chip-row');
      for (const option of chips.Options) {
        const active = option.Value === chips.Value;
        const btn = make('button', `quick-chip${active ? ' on' : ''}`);
        btn.type = 'button';
        btn.dataset.action = 'chip';
        btn.dataset.key = chips.Key;
        btn.dataset.value = String(option.Value);
        btn.textContent = option.Label;
        btn.setAttribute('aria-pressed', String(active));
        row.appendChild(btn);
      }
      wrap.append(label, row);
      body.appendChild(wrap);
    }

    // 一次性动作键（晾衣架上升 / 暂停 / 下降）
    if (c.Actions && c.Actions.length > 0) {
      const row = make('div', 'quick-actions');
      for (const act of c.Actions) {
        const btn = make('button', 'quick-action');
        btn.type = 'button';
        btn.dataset.action = 'action';
        btn.dataset.send = c.Kind === 'airer' ? 'airer' : act.Key;
        btn.dataset.key = act.Key;
        btn.textContent = act.Label;
        row.appendChild(btn);
      }
      body.appendChild(row);
    }

    if (body.childElementCount > 0) this.el.appendChild(body);

    // 选项组先按「标题左、选项右」同一行排；量一下发现选项换了行就退回上下排（标题占满一行宽度）
    body.querySelectorAll<HTMLElement>('.quick-chips.inline').forEach((wrap) => {
      const row = wrap.querySelector<HTMLElement>('.quick-chip-row');
      if (!row || row.children.length < 2) return;
      const top = row.children[0].getBoundingClientRect().top;
      for (let i = 1; i < row.children.length; i++) {
        if (Math.abs(row.children[i].getBoundingClientRect().top - top) > 1) {
          wrap.classList.remove('inline');
          break;
        }
      }
    });

    const note = this.noteText(c);
    if (note) {
      const noteEl = make('div', 'quick-note');
      noteEl.textContent = note;
      this.el.appendChild(noteEl);
    }
  }

  private refreshHead(): void {
    const device = this.device;
    const c = this.control;
    if (!device || !c) return;
    const sub = this.el.querySelector<HTMLElement>('.quick-sub');
    if (sub) sub.textContent = this.subtitle(device, c);
    const text = this.noteText(c);
    let note = this.el.querySelector<HTMLElement>('.quick-note');
    if (!text) {
      note?.remove();
      return;
    }
    if (!note) {
      note = make('div', 'quick-note');
      this.el.appendChild(note);
    }
    note.textContent = text;
  }

  private onClick(event: MouseEvent): void {
    const target = event.target as HTMLElement | null;
    if (!target) return;
    if (target.closest('.quick-close')) {
      this.close();
      return;
    }
    const btn = target.closest<HTMLButtonElement>('button[data-action]');
    const device = this.device;
    const c = this.control;
    if (!btn || btn.disabled || !device || !c) return;

    switch (btn.dataset.action) {
      case 'power': {
        if (typeof c.Power !== 'boolean') break;
        const next = !c.Power;
        c.Power = next;
        this.patchSwitch(next);
        this.refreshHead();
        this.hooks.toast(`${deviceLabel(device)} ${next ? '已开启' : '已关闭'}`);
        this.hooks.send(device, 'power', { on: next });
        break;
      }
      case 'chip': {
        const key = btn.dataset.key ?? '';
        const value = Number(btn.dataset.value);
        const chips = c.Chips?.find((item) => item.Key === key);
        if (!chips || chips.Value === value) break;
        chips.Value = value;
        const row = btn.parentElement;
        row?.querySelectorAll<HTMLButtonElement>('button[data-action="chip"]').forEach((item) => {
          const active = Number(item.dataset.value) === value;
          item.classList.toggle('on', active);
          item.setAttribute('aria-pressed', String(active));
        });
        this.hooks.send(device, key, { value });
        break;
      }
      case 'step': {
        const key = btn.dataset.key ?? '';
        const step = c.Steppers?.find((item) => item.Key === key);
        if (!step) break;
        const dir = Number(btn.dataset.dir) || 1;
        const size = step.Step > 0 ? step.Step : 1;
        const next = Math.min(
          step.Max,
          Math.max(step.Min, Math.round((step.Value + dir * size) / size) * size),
        );
        if (next === step.Value) break;
        step.Value = next;
        this.patchStepper(step);
        this.hooks.send(device, key, { value: next });
        break;
      }
      case 'function': {
        const key = btn.dataset.key ?? '';
        const fn = c.Functions?.find((item) => item.Key === key);
        if (!fn) break;
        fn.On = !fn.On;
        btn.classList.toggle('on', fn.On);
        btn.setAttribute('aria-pressed', String(fn.On));
        if (key.startsWith('Light:')) {
          // 浴霸的「照明」就是这台机器的总开关，面板副标题跟着变
          if (typeof c.Power === 'boolean') c.Power = fn.On;
          this.refreshHead();
        }
        this.hooks.toast(`${deviceLabel(device)} · ${fn.Label}${fn.On ? '开' : '关'}`);
        this.hooks.send(device, 'function', { text: key });
        break;
      }
      case 'action': {
        const send = btn.dataset.send || 'airer';
        const key = btn.dataset.key ?? '';
        this.hooks.toast(`${deviceLabel(device)} · ${btn.textContent ?? ''}`);
        this.hooks.send(device, send, { text: key });
        break;
      }
      default:
        break;
    }
  }

  private patchSwitch(on: boolean): void {
    const sw = this.el.querySelector<HTMLButtonElement>('.quick-switch');
    if (!sw) return;
    sw.classList.toggle('on', on);
    sw.setAttribute('aria-checked', String(on));
    sw.title = on ? '点击关闭' : '点击开启';
    this.el
      .querySelectorAll<HTMLElement>('.quick-slider, .quick-chips:not(.quick-funcs)')
      .forEach((item) => item.classList.toggle('dim', !on));
  }

  private patchStepper(step: { Key: string; Value: number; Min: number; Max: number; Unit?: string | null }): void {
    for (const stepper of this.el.querySelectorAll<HTMLElement>('.quick-stepper')) {
      if (stepper.dataset.key !== step.Key) continue;
      const value = stepper.querySelector<HTMLElement>('.quick-step-value');
      if (value) value.textContent = formatValue(step.Value, step.Unit);
      const buttons = stepper.querySelectorAll<HTMLButtonElement>('.quick-step');
      const minus = buttons[0];
      const plus = buttons[1];
      if (minus) minus.disabled = step.Value <= step.Min + 0.001;
      if (plus) plus.disabled = step.Value >= step.Max - 0.001;
    }
  }

  private onInput(event: Event): void {
    const input = event.target as HTMLInputElement | null;
    if (!input || !input.matches('input[data-slider]')) return;
    const key = input.dataset.slider ?? '';
    const slider = this.control?.Sliders?.find((item) => item.Key === key);
    if (!slider) return;
    slider.Value = Number(input.value);
    const wrap = input.closest('.quick-slider');
    const value = wrap?.querySelector<HTMLElement>('.quick-value');
    if (value) value.textContent = formatValue(slider.Value, slider.Unit);
  }

  private onChange(event: Event): void {
    const input = event.target as HTMLInputElement | null;
    if (!input || !input.matches('input[data-slider]')) return;
    this.dragging = false;
    const device = this.device;
    const key = input.dataset.slider ?? '';
    const slider = this.control?.Sliders?.find((item) => item.Key === key);
    if (!device || !slider) return;
    slider.Value = Number(input.value);
    this.hooks.send(device, key, { value: slider.Value });
  }
}