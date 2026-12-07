import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

const root = path.resolve(import.meta.dirname, '..');
const target = path.join(root, 'public', 'plan.local.json');
const appData =
  process.env.APPDATA || path.join(os.homedir(), 'AppData', 'Roaming');
const fallback = path.join(appData, 'Feiyu', 'MiHomeHub', 'floorplan.json');
const source = process.argv[2] ? path.resolve(process.argv[2]) : fallback;

if (!fs.existsSync(source)) {
  console.error(`找不到户型文件：${source}`);
  console.error('用法：npm run sync-plan -- "D:\\路径\\户型.json"');
  process.exit(1);
}

fs.mkdirSync(path.dirname(target), { recursive: true });
fs.copyFileSync(source, target);

const json = JSON.parse(fs.readFileSync(target, 'utf8'));
console.log(
  `已同步 ${json.Name || '未命名户型'}：${source} -> ${target}（${json.Rooms?.length || 0} 个区域 / ${json.Devices?.length || 0} 个设备点位）`,
);
