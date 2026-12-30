import media from '../../generated/media.json';

export interface Sample {
  id: string;
  label?: { zh: string; en: string };
  brand: string;
  protocol: string;
  packaging: 'dual' | 'single';
  displayName: string;
  imageExt: string;
  videoExt: string;
  image: { width: number; height: number; bytes: number; codec?: string };
  video: {
    width: number;
    height: number;
    fps: number;
    frames: number;
    duration: number;
    bytes: number;
    codec: string;
    audio: string | null;
    hdr: boolean;
  };
  exif: {
    make: string | null;
    model: string | null;
    lens: string | null;
    aperture: number | null;
    exposure: number | null;
    iso: number | null;
    focal: number | null;
    focal35: number | null;
    taken: string | null;
    offset?: string | null;
    software?: string | null;
    icc: string | null;
    gps: boolean;
  };
  peaks: number[];
  filmstripTiles: number;
}

export const samples: Sample[] = ((media as unknown as { samples?: Sample[] }).samples ?? []).filter(Boolean);
export const sampleTitle = (s: Sample, lang: 'zh' | 'en') => s.label?.[lang] ?? s.displayName;

const base = (import.meta.env.BASE_URL ?? '/').replace(/\/$/, '');
export const asset = (p: string) => `${base}${p}`;

export const mediaUrl = {
  video: (id: string) => asset(`/media/video/${id}.mp4`),
  still: (id: string) => asset(`/media/still/${id}.webp`),
  filmstrip: (id: string) => asset(`/media/filmstrip/${id}.webp`),
  mosaic: (id: string) => asset(`/media/mosaic/${id}.webp`),
};

export const MOSAIC_TILES = 16;

export function fmtBytes(bytes: number): string {
  if (bytes >= 1024 * 1024 * 1024) return `${(bytes / 1024 / 1024 / 1024).toFixed(2)} GB`;
  if (bytes >= 1024 * 1024) return `${(bytes / 1024 / 1024).toFixed(2)} MB`;
  if (bytes >= 1024) return `${Math.round(bytes / 1024)} KB`;
  return `${bytes} B`;
}

export const imageName = (s: Sample) => `${s.displayName}.${s.imageExt}`;
export const videoName = (s: Sample) => `${s.displayName}.${s.videoExt}`;
export const totalBytes = (s: Sample) => (s.packaging === 'dual' ? s.image.bytes + s.video.bytes : s.image.bytes + s.video.bytes);

/** mm:ss.cc like the desktop transport readout */
export function fmtClock(sec: number): string {
  const s = Math.max(0, sec);
  const m = Math.floor(s / 60);
  const rest = s - m * 60;
  return `${String(m).padStart(2, '0')}:${rest.toFixed(2).padStart(5, '0')}`;
}

export function fmtElapsed(sec: number): string {
  const s = Math.max(0, Math.floor(sec));
  return `${String(Math.floor(s / 60)).padStart(2, '0')}:${String(s % 60).padStart(2, '0')}`;
}

/** Small deterministic PRNG so fake queues look the same on every run. */
export function rng(seed: number) {
  let a = seed >>> 0;
  return () => {
    a = (a + 0x6d2b79f5) >>> 0;
    let t = a;
    t = Math.imul(t ^ (t >>> 15), t | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

export interface Thumb {
  sample: string;
  tile: number;
}

export type TaskStatus = 'pending' | 'processing' | 'success' | 'failed';

export interface MergeTask {
  id: number;
  base: string;
  imgExt: string;
  vidExt: string;
  imgBytes: number;
  vidBytes: number;
  mtime: number;
  thumb: Thumb;
  status: TaskStatus;
  progress: number;
}

export interface LooseItem {
  id: number;
  name: string;
  bytes: number;
  thumb: Thumb;
  reason: 'unpaired' | 'unsupported' | 'notLive';
}

export interface SplitTask {
  id: number;
  name: string;
  protocol: string;
  bytes: number;
  mtime: number;
  thumb: Thumb;
  status: TaskStatus;
  progress: number;
}

export type RepairTag = 'normal' | 'thumbnail' | 'rotation' | 'heic' | 'stretch' | 'nonApple' | 'videoRotation';

export interface RepairRow {
  name: string;
  kind: 'image' | 'video';
  bytes: number;
  tags: RepairTag[];
}

export interface RepairGroup {
  id: number;
  kind: 'pair' | 'image' | 'video';
  thumb: Thumb;
  live: boolean;
  rows: RepairRow[];
  status: 'perfect' | 'waiting' | 'processing' | 'done';
  progress: number;
}

const thumbOf = (r: () => number): Thumb => {
  const ids = samples.length ? samples.map((s) => s.id) : ['seagull'];
  return { sample: ids[Math.floor(r() * ids.length)], tile: Math.floor(r() * MOSAIC_TILES) };
};

export function makeMergeQueue(): { tasks: MergeTask[]; loose: LooseItem[] } {
  const r = rng(2025);
  const tasks: MergeTask[] = [];
  let id = 1;
  for (let i = 0; i < 40; i++) {
    const kind = r();
    let baseName: string;
    let imgExt: string;
    let vidExt: string;
    if (kind < 0.55) {
      baseName = `IMG_${2401 + i * 3 + Math.floor(r() * 3)}`;
      imgExt = r() < 0.7 ? 'HEIC' : 'JPG';
      vidExt = 'MOV';
    } else if (kind < 0.8) {
      const d = 20250301 + Math.floor(r() * 27);
      baseName = `IMG_${d}_${String(100000 + Math.floor(r() * 130000)).padStart(6, '0')}`;
      imgExt = 'jpg';
      vidExt = 'mp4';
    } else {
      baseName = `VID_${20250410 + Math.floor(r() * 18)}_${String(80000 + Math.floor(r() * 90000)).padStart(6, '0')}`;
      imgExt = 'jpg';
      vidExt = 'mp4';
    }
    tasks.push({
      id: id++,
      base: baseName,
      imgExt,
      vidExt,
      imgBytes: Math.round((1.6 + r() * 3.4) * 1024 * 1024),
      vidBytes: Math.round((1.8 + r() * 3.2) * 1024 * 1024),
      mtime: 1735700000000 + Math.floor(r() * 9e9),
      thumb: thumbOf(r),
      status: 'pending',
      progress: 0,
    });
  }
  const loose: LooseItem[] = [
    { id: id++, name: 'IMG_2450.HEIC', bytes: 2_412_000, thumb: thumbOf(r), reason: 'unpaired' },
    { id: id++, name: 'IMG_2451.HEIC', bytes: 2_874_000, thumb: thumbOf(r), reason: 'unpaired' },
    { id: id++, name: 'IMG_2466.MOV', bytes: 3_120_000, thumb: thumbOf(r), reason: 'unpaired' },
    { id: id++, name: 'Screenshot_20250402.png', bytes: 864_000, thumb: thumbOf(r), reason: 'unsupported' },
    { id: id++, name: 'IMG_20250318_090211.jpg', bytes: 4_120_000, thumb: thumbOf(r), reason: 'unpaired' },
  ];
  return { tasks, loose };
}

const SPLIT_PROTOCOLS: Array<[string, (r: () => number) => string]> = [
  ['Google Motion Photo (V2)', (r) => `PXL_2025${String(301 + Math.floor(r() * 300)).padStart(4, '0')}_0${Math.floor(r() * 99999)}.MP.jpg`],
  [
    'Google Micro Video (V1)',
    (r) => `MVIMG_2024${String(601 + Math.floor(r() * 300)).padStart(4, '0')}_${200000 + Math.floor(r() * 99999)}.jpg`,
  ],
  ['HUAWEI Moving Photo', (r) => `IMG_2025${String(701 + Math.floor(r() * 200)).padStart(4, '0')}_${100000 + Math.floor(r() * 99999)}.jpg`],
  ['Samsung Motion Photo', (r) => `2025${String(501 + Math.floor(r() * 200)).padStart(4, '0')}_${120000 + Math.floor(r() * 99999)}.jpg`],
  ['OPPO O-Live Photo', (r) => `IMG2025${String(801 + Math.floor(r() * 100)).padStart(4, '0')}${100000 + Math.floor(r() * 99999)}.jpg`],
  ['vivo Live Photo', (r) => `IMG_2025${String(901 + Math.floor(r() * 90)).padStart(4, '0')}_${100000 + Math.floor(r() * 99999)}.jpg`],
];

export function makeSplitQueue(): { tasks: SplitTask[]; loose: LooseItem[] } {
  const r = rng(77);
  const tasks: SplitTask[] = [];
  let id = 1;
  for (let i = 0; i < 32; i++) {
    const [protocol, name] = SPLIT_PROTOCOLS[Math.floor(r() * SPLIT_PROTOCOLS.length)];
    tasks.push({
      id: id++,
      name: name(r),
      protocol,
      bytes: Math.round((3.2 + r() * 12) * 1024 * 1024),
      mtime: 1735700000000 + Math.floor(r() * 9e9),
      thumb: thumbOf(r),
      status: 'pending',
      progress: 0,
    });
  }
  const loose: LooseItem[] = [
    { id: id++, name: 'IMG_20250612_101233.jpg', bytes: 3_982_000, thumb: thumbOf(r), reason: 'notLive' },
    { id: id++, name: 'Screenshot_2025-06-20.png', bytes: 612_000, thumb: thumbOf(r), reason: 'notLive' },
    { id: id++, name: 'IMG_20250701_221109.heic', bytes: 2_210_000, thumb: thumbOf(r), reason: 'unsupported' },
  ];
  return { tasks, loose };
}

export function makeRepairQueue(): RepairGroup[] {
  const r = rng(9);
  const groups: RepairGroup[] = [];
  let id = 1;
  const pair = (n: number, ext: string, tagsImg: RepairTag[], tagsVid: RepairTag[]): RepairGroup => ({
    id: id++,
    kind: 'pair',
    thumb: thumbOf(r),
    live: true,
    rows: [
      { name: `IMG_${n}.${ext}`, kind: 'image', bytes: Math.round((2 + r() * 2) * 1048576), tags: tagsImg },
      { name: `IMG_${n}.MOV`, kind: 'video', bytes: Math.round((2.4 + r() * 2) * 1048576), tags: tagsVid },
    ],
    status: [...tagsImg, ...tagsVid].every((t) => t === 'normal') ? 'perfect' : 'waiting',
    progress: 0,
  });
  groups.push(pair(3101, 'JPG', ['normal'], ['normal']));
  groups.push(pair(3104, 'HEIC', ['thumbnail', 'stretch'], ['normal']));
  groups.push(pair(3112, 'HEIC', ['normal'], ['videoRotation']));
  groups.push(pair(3120, 'HEIC', ['heic'], ['normal']));
  groups.push(pair(3127, 'JPG', ['normal'], ['normal']));
  groups.push(pair(3133, 'HEIC', ['rotation'], ['videoRotation']));
  const single = (name: string, tags: RepairTag[], live = false): RepairGroup => ({
    id: id++,
    kind: 'image',
    thumb: thumbOf(r),
    live,
    rows: [{ name, kind: 'image', bytes: Math.round((2.5 + r() * 8) * 1048576), tags }],
    status: tags.every((t) => t === 'normal' || t === 'nonApple') ? 'perfect' : 'waiting',
    progress: 0,
  });
  groups.push(single('20250514_183301.jpg', ['thumbnail'], true));
  groups.push(single('oppo_IMG20250322.jpg', ['nonApple']));
  groups.push(single('vivo_IMG_20250405.jpg', ['nonApple']));
  groups.push(single('IMG_3140.HEIC', ['normal']));
  groups.push(single('20250601_120044.jpg', ['rotation'], true));
  groups.push({
    id: id++,
    kind: 'video',
    thumb: thumbOf(r),
    live: false,
    rows: [{ name: 'IMG_3150.MOV', kind: 'video', bytes: 4_830_000, tags: ['videoRotation'] }],
    status: 'waiting',
    progress: 0,
  });
  return groups;
}

/** setPointerCapture that never throws (synthetic / already-released pointers). */
export function capture(el: Element | null | undefined, id: number) {
  try {
    el?.setPointerCapture(id);
  } catch {
    /* ignore */
  }
}
