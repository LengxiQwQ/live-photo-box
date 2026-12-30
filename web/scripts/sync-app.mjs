#!/usr/bin/env node
// Copies tracked app assets the website reuses (strings subset, icon, banners).
// All inputs are tracked in git, so this also runs in CI. Outputs are gitignored.
import { copyFileSync, existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const webRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const repoRoot = resolve(webRoot, '..');
const appAssets = join(repoRoot, 'LivePhotoBox', 'Assets');
const gen = join(webRoot, 'src', 'generated');
const pub = join(webRoot, 'public', 'app');
mkdirSync(gen, { recursive: true });
mkdirSync(pub, { recursive: true });

const PREFIXES = [
  'MainWindow',
  'Nav',
  'HomePage',
  'HomeStats',
  'EditPage',
  'EditTimeline',
  'PhotoField',
  'MergePage',
  'SplitPage',
  'RepairPage',
  'Repair',
  'RepairOptions',
  'RepairTip',
  'NamingSegment',
  'NamingPreview',
  'Status',
  'StatusBar',
  'Queue',
  'QueueStats',
  'Btn',
  'Tag',
  'ScanStatus',
  'ScanStage',
  'SettingsPage',
  'AboutPage',
  'Batch',
  'Task',
  'Time',
  'Toggle',
  'OutputDir',
  'Msg',
];

function subset(file) {
  const all = JSON.parse(readFileSync(join(appAssets, 'Strings', file), 'utf8'));
  const out = {};
  for (const [k, v] of Object.entries(all)) {
    const p = k.split(/[_.]/)[0];
    if (PREFIXES.includes(p)) out[k] = v;
  }
  return out;
}

const zh = subset('zh-Hans.json');
const en = subset('en-US.json');
writeFileSync(join(gen, 'app-strings.zh.json'), JSON.stringify(zh));
writeFileSync(join(gen, 'app-strings.en.json'), JSON.stringify(en));

const copies = [
  ['Icons/AppIcon-2D-Translucence.png', 'icon.png'],
  ['Banners/banner_01.jpg', 'banner_01.jpg'],
  ['Banners/banner_02.jpg', 'banner_02.jpg'],
  ['Banners/banner_03.jpg', 'banner_03.jpg'],
];
for (const [from, to] of copies) {
  const src = join(appAssets, from);
  if (existsSync(src)) copyFileSync(src, join(pub, to));
}

const mediaJson = join(gen, 'media.json');
if (!existsSync(mediaJson)) {
  writeFileSync(mediaJson, JSON.stringify({ generated: null, hero: null, samples: [] }, null, 2));
}

if (process.argv.includes('--check-media') && !existsSync(join(webRoot, 'public', 'media', 'manifest.json'))) {
  console.warn('\n[sync] public/media is missing. Run `pnpm media` once to generate sample media (requires ffmpeg).\n');
}

console.log(`[sync] strings zh=${Object.keys(zh).length} en=${Object.keys(en).length}, assets copied`);
