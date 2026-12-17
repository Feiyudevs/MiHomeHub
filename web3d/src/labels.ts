import type { PlanDevice } from './types';

/** 设备品类（PlanDevice.Icon）→ 面板 / 提示里用的中文名。 */
export const ICON_LABELS: Record<string, string> = {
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
  Projector: '投影仪',
  Screen: '幕布',
  Computer: '电脑',
  Tv: '电视',
  AirPurifier: '空气净化器',
  Socket: '插座',
  WaterHeater: '热水器',
  Airer: '晾衣架',
  Washer: '洗衣机',
  Lock: '门锁',
};

export function deviceKindLabel(icon: string): string {
  return ICON_LABELS[icon] ?? '设备';
}

export function deviceLabel(device: PlanDevice): string {
  return device.Name?.trim() || deviceKindLabel(device.Icon);
}