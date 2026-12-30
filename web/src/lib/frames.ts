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

export const hero: HeroInfo | null = (media as { hero: HeroInfo | null }).hero;

/**
 * Loads an image sequence progressively: first frame, then coarse-to-fine strides,
 * so any scroll position has a nearby frame early. Decodes off the main thread.
 */
export class FrameStore {
  readonly count: number;
  readonly frames: (Frame | null)[];
  private listeners = new Set<(i: number) => void>();
  private started = false;

  constructor(
    private base: string,
    count: number,
  ) {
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
      const res = await fetch(this.url(i));
      const blob = await res.blob();
      const bmp: Frame =
        'createImageBitmap' in window
          ? await createImageBitmap(blob)
          : await new Promise<HTMLImageElement>((ok, fail) => {
              const img = new Image();
              img.onload = () => ok(img);
              img.onerror = fail;
              img.src = URL.createObjectURL(blob);
            });
      this.frames[i] = bmp;
      for (const l of this.listeners) l(i);
    } catch {
      /* a missing frame falls back to its nearest neighbour */
    }
  }

  start() {
    if (this.started || this.count === 0) return this;
    this.started = true;
    const order: number[] = [];
    const seen = new Set<number>();
    const push = (i: number) => {
      if (i >= 0 && i < this.count && !seen.has(i)) {
        seen.add(i);
        order.push(i);
      }
    };
    push(0);
    for (let stride = 32; stride >= 1; stride >>= 1) for (let i = 0; i < this.count; i += stride) push(i);
    push(this.count - 1);
    let cursor = 0;
    const worker = async () => {
      while (cursor < order.length) await this.fetchOne(order[cursor++]);
    };
    (async () => {
      await this.fetchOne(0);
      await Promise.all(Array.from({ length: 6 }, worker));
    })();
    return this;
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
    const k = this.nearest(i);
    return k < 0 ? null : this.frames[k];
  }
}

const stores = new Map<string, FrameStore>();

/** Shared hero sequence store. 'hi' = 1920w (desktop fullscreen), 'lo' = 960w (cards, mobile). */
export function heroStore(size: 'hi' | 'lo' = 'lo') {
  if (!hero) return null;
  const w = size === 'hi' ? Math.max(...hero.widths) : Math.min(...hero.widths);
  const key = `${hero.id}-${w}`;
  let s = stores.get(key);
  if (!s) {
    s = new FrameStore(`${hero.path}/${w}`, hero.frames);
    stores.set(key, s);
  }
  return s.start();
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
