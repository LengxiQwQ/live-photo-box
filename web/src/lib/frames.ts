import { derived, get, writable } from 'svelte/store';
import media from '~/generated/media.json';

type Frame = ImageBitmap | HTMLImageElement;

export interface HeroInfo {
  id: string;
  frames: number;
  widths: number[];
  aspect: number;
  duration: number;
  path: string;
}

export interface ShowcaseExif {
  make?: string | null;
  model?: string | null;
  lens?: string | null;
  aperture?: number | null;
  exposure?: number | null;
  iso?: number | null;
  focal?: number | null;
  focal35?: number | null;
  taken?: string | null;
  offset?: string | null;
  icc?: string | null;
  gps?: boolean;
}

export interface ShowcaseSample {
  id: string;
  label?: { zh: string; en: string };
  brand: string;
  protocol: string;
  packaging: 'dual' | 'single';
  displayName: string;
  imageExt: string;
  videoExt: string;
  video: {
    width: number;
    height: number;
    fps: number;
    frames: number;
    duration: number;
    bytes: number;
    hdr?: boolean;
  };
  exif: ShowcaseExif;
  peaks: number[];
  seq?: HeroInfo;
}

const rawMedia = media as unknown as { hero: HeroInfo | null; samples?: ShowcaseSample[] };

export const hero: HeroInfo | null = rawMedia.hero;
export const showcaseSamples: ShowcaseSample[] = (rawMedia.samples ?? []).filter(Boolean);

const STORAGE_KEY = 'lpb-showcase-sample';

function resolveInitialId(): string {
  const fallback = showcaseSamples[0]?.id ?? 'seagull';
  if (typeof window === 'undefined') return fallback;
  try {
    const q = new URLSearchParams(window.location.search).get('sample');
    if (q && showcaseSamples.some((s) => s.id === q)) return q;
    const saved = window.localStorage.getItem(STORAGE_KEY);
    if (saved && showcaseSamples.some((s) => s.id === saved)) return saved;
  } catch {
    /* ignore storage errors */
  }
  return fallback;
}

export const activeSampleId = writable<string>(resolveInitialId());
export const activeSample = derived(activeSampleId, ($id) => showcaseSamples.find((s) => s.id === $id) ?? showcaseSamples[0] ?? null);

const sampleListeners = new Set<(s: ShowcaseSample) => void>();

export function onSampleChange(cb: (s: ShowcaseSample) => void): () => void {
  sampleListeners.add(cb);
  return () => sampleListeners.delete(cb);
}

export function getActiveHeroInfo(): HeroInfo | null {
  const s = get(activeSample);
  if (s?.seq) return s.seq;
  return hero;
}

/**
 * Updates static scene DOM images, filmstrips, waveforms, and EXIF tables when the
 * user switches the active showcase sample on the landing page.
 */
export function syncSceneDom(s: ShowcaseSample) {
  if (typeof document === 'undefined') return;
  const lang: 'zh' | 'en' = document.documentElement.lang?.toLowerCase().startsWith('en') ? 'en' : 'zh';
  const seq = s.seq ?? hero;
  const hiW = seq ? Math.max(...seq.widths) : 1920;
  const loW = seq ? Math.min(...seq.widths) : 960;
  const hiFirst = seq ? `${seq.path}/${hiW}/f0001.webp` : `/media/still/${s.id}.webp`;
  const loFirst = seq ? `${seq.path}/${loW}/f0001.webp` : `/media/still/${s.id}.webp`;
  const still = `/media/still/${s.id}.webp`;
  const strip = `/media/filmstrip/${s.id}.webp`;
  const imgFile = `${s.displayName}.${s.imageExt}`;
  const vidFile = `${s.displayName}.${s.videoExt}`;
  // #broken and #anatomy's first diagram specifically illustrate Apple's dual-file pairing;
  // keep representative Apple filenames when previewing single-file Huawei/Redmi samples.
  const appleImgFile = s.brand === 'Apple' ? imgFile : 'IMG_2407.HEIC';
  const appleVidFile = s.brand === 'Apple' ? vidFile : 'IMG_2407.MOV';

  document.getElementById('finale')?.style.setProperty('--photo', `url("${still}")`);
  // S00 Prologue poster
  const poster = document.querySelector<HTMLImageElement>('#prologue .poster');
  if (poster) poster.src = hiFirst;

  // S01 Broken laptop viewer & filename
  document.querySelectorAll<HTMLImageElement>('#broken .vimg img').forEach((img) => {
    img.src = loFirst;
  });
  const vbar = document.querySelector<HTMLElement>('#broken .vbar');
  if (vbar) {
    const dot = vbar.querySelector('.vdot');
    vbar.textContent = '';
    if (dot) vbar.appendChild(dot);
    vbar.appendChild(document.createTextNode(appleImgFile));
  }

  // S02 Anatomy still, filmstrip, filenames, and EXIF mini-card
  const anStill = document.querySelector<HTMLImageElement>('#anatomy .l0 img');
  if (anStill) anStill.src = still;
  document.querySelectorAll<HTMLElement>('#anatomy .seg.img').forEach((el) => {
    el.style.setProperty('--src', `url(${still})`);
  });
  document.querySelectorAll<HTMLElement>('#anatomy .seg.vid').forEach((el) => {
    el.style.setProperty('--src', `url(${strip})`);
  });
  const anFnames = document.querySelectorAll<HTMLElement>('#anatomy .dg[data-i="0"] .fname');
  if (anFnames[0]) anFnames[0].textContent = appleImgFile;
  if (anFnames[1]) anFnames[1].textContent = appleVidFile;
  const ex = s.exif ?? {};
  const anDd = document.querySelectorAll<HTMLElement>('#anatomy .l3 .kv dd');
  if (anDd.length >= 6) {
    anDd[0].textContent = ex.model ?? s.brand;
    anDd[1].textContent = ex.aperture ? `f/${ex.aperture}` : 'f/1.8';
    anDd[2].textContent = String(ex.iso ?? 50);
    anDd[3].textContent = ex.focal35 ? `${ex.focal35} mm` : '24 mm';
    anDd[4].textContent = ex.taken ?? '';
    anDd[5].textContent = ex.icc ?? 'Display P3';
  }

  // S05 Frame filmstrip, duration/frames metadata, and waveform peaks
  const frameEl = document.querySelector<HTMLElement>('#frame');
  if (frameEl) {
    frameEl.dataset.duration = String(s.video.duration ?? 2.5);
    frameEl.dataset.srcFrames = String(s.video.frames ?? seq?.frames ?? 75);
    const stripEl = frameEl.querySelector<HTMLElement>('.strip');
    if (stripEl) stripEl.style.backgroundImage = `url('${strip}')`;
    const peaks = s.peaks?.length ? s.peaks : [];
    if (peaks.length) {
      const cut = Number(frameEl.dataset.cut ?? 0.62);
      const cutIdx = Math.floor(peaks.length * cut);
      const renderBars = (el: HTMLElement | null, slice: number[]) => {
        if (!el) return;
        el.innerHTML = slice.map((v) => `<i style="--h:${Math.max(0.12, Math.sqrt(v)).toFixed(3)}"></i>`).join('');
      };
      renderBars(frameEl.querySelector('.wl'), peaks.slice(0, cutIdx));
      renderBars(frameEl.querySelector('.wr'), peaks.slice(cutIdx));
    }
  }

  // S06 Batch live naming preview
  const batchOut = document.querySelector<HTMLElement>('#batch .out');
  if (batchOut) {
    const rawDate = (ex.taken ?? '2025-05-18').slice(0, 10).replaceAll('-', '');
    const batchName = `${s.displayName}_${rawDate}_0001.${s.imageExt}`;
    batchOut.dataset.name = batchName;
    batchOut.dataset.parts = [s.displayName, '_', rawDate, '_', '0001'].join('|');
    const batchRoot = document.getElementById('batch') as (HTMLElement & { _state?: { p: number } }) | null;
    const bp = document.documentElement.hasAttribute('data-calm') ? 1 : (batchRoot?._state?.p ?? 0);
    const bn = Math.round(Math.min(1, Math.max(0, (bp - 0.82) / (0.96 - 0.82))) * batchName.length);
    batchOut.textContent = batchName.slice(0, bn);
  }

  // S07 Repair before/after images
  document.querySelectorAll<HTMLImageElement>('#repair .cmp img').forEach((img) => {
    img.src = still;
  });

  // S08 Fidelity photo, protocol headers & EXIF/HDR comparison table
  const fidImg = document.querySelector<HTMLImageElement>('#fidelity .photo img');
  if (fidImg) fidImg.src = still;
  const fromSubEl = document.querySelector<HTMLElement>('#fidelity .thead .from-sub');
  const toSubEl = document.querySelector<HTMLElement>('#fidelity .thead .to-sub');
  if (fromSubEl) fromSubEl.textContent = s.protocol;
  if (toSubEl) {
    const isGoogleSrc = /google\s+(motion photo|micro video)/i.test(s.protocol);
    toSubEl.textContent = isGoogleSrc ? 'Apple Live Photo' : 'Google Motion Photo';
  }
  const fidRows = document.querySelectorAll<HTMLElement>('#fidelity .tr');
  const shutter = ex.exposure ? (ex.exposure >= 1 ? `${ex.exposure} s` : `1/${Math.round(1 / ex.exposure)} s`) : '—';
  const focal = ex.focal
    ? `${ex.focal} mm${ex.focal35 ? (lang === 'en' ? ` (${ex.focal35} mm equiv.)` : `（等效 ${ex.focal35} mm）`) : ''}`
    : '—';
  const deviceVal = [ex.make, ex.model].filter(Boolean).join(' ') || '—';
  const lensVal = ex.lens ?? '—';
  const apertureVal = ex.aperture ? `f/${ex.aperture}` : '—';
  const isoVal = ex.iso ? String(ex.iso) : '—';
  const takenVal = ex.taken ? `${ex.taken}${ex.offset ? ` ${ex.offset}` : ''}` : '—';
  const iccName = ex.icc || 'sRGB';
  const hasHdr = Boolean(s.video?.hdr);

  const rowData: { from: string; to: string; note?: string }[] = [
    { from: deviceVal, to: deviceVal },
    { from: lensVal, to: lensVal },
    { from: apertureVal, to: apertureVal },
    { from: shutter, to: shutter },
    { from: isoVal, to: isoVal },
    { from: focal, to: focal },
    { from: takenVal, to: takenVal },
    {
      from: iccName,
      to: lang === 'en' ? `${iccName} · ICC preserved` : `${iccName} · ICC 已保留`,
    },
    hasHdr
      ? {
          from: lang === 'en' ? 'HDR / Gain Map' : 'HDR / 增益图',
          to: lang === 'en' ? 'Gain map preserved' : '增益图随文件保留',
        }
      : {
          from: lang === 'en' ? 'SDR (BT.709)' : 'SDR（BT.709）',
          to: lang === 'en' ? 'SDR faithful' : 'SDR 无损保持',
          note: lang === 'en' ? 'HDR gain map kept when present' : '含 HDR 增益图时原样保留',
        },
    ex.gps
      ? {
          from: lang === 'en' ? 'GPS recorded' : '已记录定位',
          to: lang === 'en' ? 'Preserved' : '已保留',
          note: lang === 'en' ? 'coordinates not shown here' : '坐标不在此展示',
        }
      : {
          from: lang === 'en' ? 'No GPS tag' : '未记录定位',
          to: lang === 'en' ? 'None (unchanged)' : '无定位（原样保持）',
        },
  ];

  if (fidRows.length >= rowData.length) {
    fidRows.forEach((row, i) => {
      const item = rowData[i];
      if (!item) return;
      const fromEl = row.querySelector<HTMLElement>('.from');
      const toEl = row.querySelector<HTMLElement>('.to');
      if (fromEl) fromEl.textContent = item.from;
      if (toEl) {
        const svg = toEl.querySelector('svg');
        toEl.textContent = '';
        if (svg) toEl.appendChild(svg);
        const valSpan = document.createElement('span');
        valSpan.className = 'to-val';
        const txtSpan = document.createElement('span');
        txtSpan.className = 'to-txt';
        txtSpan.textContent = item.to;
        valSpan.appendChild(txtSpan);
        if (item.note) {
          const noteEl = document.createElement('em');
          noteEl.className = 'note';
          noteEl.textContent = item.note;
          valSpan.appendChild(noteEl);
        }
        toEl.appendChild(valSpan);
      }
    });
  }
}

export function setActiveSample(id: string) {
  const s = showcaseSamples.find((item) => item.id === id);
  if (!s) return;
  if (s.id === get(activeSampleId)) return;
  if (!window.dispatchEvent(new CustomEvent('lpb:sample-request', { cancelable: true, detail: id }))) return;
  activeSampleId.set(s.id);
  try {
    window.localStorage.setItem(STORAGE_KEY, s.id);
    const url = new URL(window.location.href);
    if (s.id === showcaseSamples[0]?.id) url.searchParams.delete('sample');
    else url.searchParams.set('sample', s.id);
    window.history.replaceState(window.history.state, '', url.toString());
  } catch {
    /* ignore history/storage errors */
  }
  syncSceneDom(s);
  for (const cb of sampleListeners) cb(s);
}

/**
 * Decodes a small window of the current sample on demand.
 */
export class FrameStore {
  readonly count: number;
  readonly frames: (Frame | null)[];
  private listeners = new Set<(i: number) => void>();
  private pending = new Set<number>();
  private failed = new Set<number>();
  private queue: number[] = [];
  private recent = new Set<number>();
  private retired = false;
  private limit: number;
  // Keep compressed loop frames so long pauses never fetch every lap again.
  private encoded = new Map<number, Blob>();
  private encodedBytes = 0;

  retire() {
    this.retired = true;
    this.queue = [];
    for (const f of this.frames) if (f && 'close' in f) f.close();
    this.frames.fill(null);
    this.encoded.clear();
    this.encodedBytes = 0;
  }

  constructor(
    private base: string,
    count: number,
  ) {
    this.limit = base.endsWith('/1920') ? 14 : 34;
    this.count = count;
    this.frames = new Array(count).fill(null);
  }

  url(i: number) {
    return `${this.base}/f${String(i + 1).padStart(4, '0')}.webp`;
  }

  onLoad(cb: (i: number) => void) {
    this.listeners.add(cb);
    return () => this.listeners.delete(cb);
  }

  private async fetchOne(i: number) {
    if (this.frames[i]) return;
    try {
      let blob = this.encoded.get(i);
      if (!blob) {
        const res = await fetch(this.url(i));
        if (!res.ok || this.retired) {
          this.failed.add(i);
          return;
        }
        blob = await res.blob();
        if (this.retired) return;
        if (this.encodedBytes + blob.size <= 16 * 1024 * 1024) {
          this.encoded.set(i, blob);
          this.encodedBytes += blob.size;
        }
      }
      const source = blob;
      const bmp: Frame =
        'createImageBitmap' in window
          ? await createImageBitmap(source)
          : await new Promise<HTMLImageElement>((ok, fail) => {
              const img = new Image();
              const url = URL.createObjectURL(source);
              img.onload = () => {
                URL.revokeObjectURL(url);
                ok(img);
              };
              img.onerror = () => {
                URL.revokeObjectURL(url);
                fail();
              };
              img.src = url;
            });
      if (this.retired) {
        if ('close' in bmp) bmp.close();
        return;
      }
      if (this.recent.size >= this.limit) {
        const oldest = this.recent.values().next().value!;
        const frame = this.frames[oldest];
        if (frame && 'close' in frame) frame.close();
        this.frames[oldest] = null;
        this.recent.delete(oldest);
      }
      this.recent.add(i);
      this.frames[i] = bmp;
      for (const l of this.listeners) l(i);
    } catch {
      this.failed.add(i);
    }
  }

  // Only visible canvases ask for frames. Keep the latest viewport request first
  // when a wheel gesture skips over a large part of the sequence.
  request(f: number) {
    if (this.retired || !this.count) return;
    const i = Math.max(0, Math.min(this.count - 1, Math.floor(f)));
    if (this.recent.delete(i)) this.recent.add(i);
    if (this.frames[i] && this.frames[Math.min(this.count - 1, i + 1)]) return;
    const order = [i, i + 1, i - 1, i + 2, i + 3, i - 2];
    this.queue = [...new Set([...order, ...this.queue])]
      .filter((k) => k >= 0 && k < this.count && !this.frames[k] && !this.failed.has(k) && !this.pending.has(k))
      .slice(0, 12);
    this.pump();
  }

  private pump() {
    while (this.pending.size < 3 && this.queue.length) {
      const i = this.queue.shift()!;
      this.pending.add(i);
      void this.fetchOne(i).finally(() => {
        this.pending.delete(i);
        this.pump();
      });
    }
  }

  /** Nearest loaded frame index to i, or -1. */
  nearest(i: number) {
    const n = Math.round(Math.min(this.count - 1, Math.max(0, i)));
    if (this.frames[n]) return n;
    for (let d = 1; d < this.count; d++) {
      if (this.frames[n - d]) return n - d;
      if (this.frames[n + d]) return n + d;
    }
    return -1;
  }

  get(i: number) {
    this.request(i);
    const k = this.nearest(i);
    return k < 0 ? null : this.frames[k];
  }
}

const stores = new Map<string, FrameStore>();

/** Shared sequence store for the active sample. 'hi' = max width (desktop fullscreen), 'lo' = 960w (cards, mobile). */
export function heroStore(size: 'hi' | 'lo' = 'lo') {
  const info = getActiveHeroInfo();
  if (!info) return null;
  const w = size === 'hi' ? Math.max(...info.widths) : Math.min(...info.widths);
  const key = `${info.id}-${w}`;
  for (const [old, store] of stores) {
    if (!old.startsWith(`${info.id}-`)) {
      store.retire();
      stores.delete(old);
    }
  }
  let s = stores.get(key);
  if (!s) {
    s = new FrameStore(`${info.path}/${w}`, info.frames);
    stores.set(key, s);
  }
  return s;
}

/** Draws a frame into a 2D canvas with object-fit: cover (or contain). */
export function drawCover(ctx: CanvasRenderingContext2D, img: Frame, w: number, h: number, fit: 'cover' | 'contain' = 'cover') {
  const iw = 'naturalWidth' in img ? img.naturalWidth : img.width;
  const ih = 'naturalHeight' in img ? img.naturalHeight : img.height;
  const s = fit === 'cover' ? Math.max(w / iw, h / ih) : Math.min(w / iw, h / ih);
  const dw = iw * s;
  const dh = ih * s;
  ctx.drawImage(img, (w - dw) / 2, (h - dh) / 2, dw, dh);
}
