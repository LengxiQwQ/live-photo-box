import { drawCover, type FrameStore } from './frames';
import { reducedMotion, whileVisible } from './motion';

/** Opening shot. Draw decoded bitmaps directly, without copying a second
 * set of full-resolution textures to a separate graphics context. */
export class Film {
  private frame = 0;
  private params = { iris: 1.25, zoom: 1, focus: [0.5, 0.66], grade: 0.55, vignette: 0.55 };
  private ctx: CanvasRenderingContext2D;
  private shade?: CanvasGradient;
  private dirty = true;
  private w = 0;
  private h = 0;
  private stop: () => void;
  private unsubStore: () => void;
  private ro: ResizeObserver;

  constructor(
    private canvas: HTMLCanvasElement,
    private store: FrameStore,
    private dprCap = 1.5,
  ) {
    this.ctx = canvas.getContext('2d')!;
    this.ro = new ResizeObserver(() => this.resize());
    this.ro.observe(canvas);
    this.resize();
    this.unsubStore = store.onLoad(() => {
      this.dirty = true;
    });
    this.stop = whileVisible(canvas, () => this.draw(), '10%');
  }

  setStore(store: FrameStore) {
    if (this.store === store) return;
    const prevCount = this.store.count;
    const ratio = prevCount > 1 ? this.frame / (prevCount - 1) : 0;
    this.unsubStore();
    this.store = store;
    this.frame = ratio * Math.max(0, store.count - 1);
    this.unsubStore = store.onLoad(() => {
      this.dirty = true;
    });
    this.dirty = true;
  }

  set(p: Partial<Film['params']>) {
    Object.assign(this.params, p);
    this.dirty = true;
  }

  setFrame(f: number) {
    if (f !== this.frame) {
      this.frame = f;
      this.dirty = true;
    }
  }

  destroy() {
    this.unsubStore();
    this.stop();
    this.ro.disconnect();
  }

  private resize() {
    const dpr = Math.min(window.devicePixelRatio || 1, this.dprCap);
    const r = this.canvas.getBoundingClientRect();
    this.w = Math.max(1, Math.round(r.width * dpr));
    this.h = Math.max(1, Math.round(r.height * dpr));
    this.canvas.width = this.w;
    this.canvas.height = this.h;
    this.shade = this.ctx.createRadialGradient(this.w / 2, this.h / 2, 0, this.w / 2, this.h / 2, Math.hypot(this.w, this.h) / 2);
    this.shade.addColorStop(0.45, 'rgba(15,22,33,0)');
    this.shade.addColorStop(1, 'rgba(15,22,33,.62)');
    this.dirty = true;
  }

  private draw() {
    if (!this.dirty || !this.w || !this.h) return;
    const { ctx, w, h, params: p } = this;
    const a = this.store.get(this.frame);
    if (!a) return;
    this.dirty = false;
    const iw = 'naturalWidth' in a ? a.naturalWidth : a.width;
    const ih = 'naturalHeight' in a ? a.naturalHeight : a.height;
    const scale = Math.max(w / iw, h / ih) * p.zoom;
    const dw = iw * scale,
      dh = ih * scale;
    const x = (w - dw) * p.focus[0],
      y = (h - dh) * p.focus[1];
    ctx.save();
    if (p.iris < 1 || p.zoom < 1) {
      ctx.fillStyle = '#10151b';
      ctx.fillRect(0, 0, w, h);
    }
    if (p.iris < 1) {
      ctx.beginPath();
      ctx.arc(w / 2, h / 2, p.iris * 0.5 * Math.hypot(w, h), 0, Math.PI * 2);
      ctx.clip();
    }
    ctx.drawImage(a, x, y, dw, dh);
    const i = Math.floor(this.frame);
    const b = this.store.frames[i + 1];
    if (b && this.frame > i && this.store.frames[i] === a) {
      ctx.globalAlpha = this.frame - i;
      ctx.drawImage(b, x, y, dw, dh);
    }
    if (p.grade > 0) {
      ctx.globalAlpha = p.grade * 0.14;
      ctx.fillStyle = '#f68338';
      ctx.fillRect(0, 0, w, h);
    }
    if (p.vignette > 0 && this.shade) {
      ctx.globalAlpha = p.vignette;
      ctx.fillStyle = this.shade;
      ctx.fillRect(0, 0, w, h);
    }
    ctx.restore();
  }
}

/** Lightweight 2D sequence view for cards and device screens. */
export class MiniFilm {
  frame = 0;
  private ctx: CanvasRenderingContext2D;
  private dirty = true;
  private stop: () => void;
  private unsubStore: () => void;
  private ro: ResizeObserver;
  private w = 0;
  private h = 0;
  playing = false;
  speed = 1;
  private phaseStart: number | null = null;
  private startAtEnd = false;
  private nativeCover: boolean;
  private reduced = reducedMotion();

  constructor(
    private canvas: HTMLCanvasElement,
    private store: FrameStore,
    private fit: 'cover' | 'contain' = 'cover',
  ) {
    this.ctx = canvas.getContext('2d')!;
    this.nativeCover = canvas.hasAttribute('data-native-cover');
    this.ro = new ResizeObserver(() => this.resize());
    this.ro.observe(canvas);
    this.resize();
    this.unsubStore = store.onLoad(() => {
      this.dirty = true;
    });
    this.stop = whileVisible(canvas, (t) => this.tick(t));
  }

  setStore(store: FrameStore, keepEnd = false) {
    if (this.store === store) return;
    const prevCount = this.store.count;
    const ratio = prevCount > 1 ? this.frame / (prevCount - 1) : 0;
    this.unsubStore();
    this.store = store;
    this.frame = keepEnd ? Math.max(0, store.count - 1) : ratio * Math.max(0, store.count - 1);
    this.unsubStore = store.onLoad(() => {
      this.dirty = true;
    });
    this.dirty = true;
  }

  setFrame(f: number) {
    if (f !== this.frame) {
      this.frame = f;
      this.dirty = true;
    }
  }

  /** Loop playback on a shared wall clock, or seamlessly starting from the last frame when startAtEnd is true. */
  play(speed = 1, startAtEnd = false) {
    if (this.playing && this.speed === speed && this.startAtEnd === startAtEnd) return;
    this.playing = true;
    this.speed = speed;
    this.startAtEnd = startAtEnd;
    this.phaseStart = startAtEnd ? performance.now() : null;
  }

  pause() {
    this.playing = false;
    this.phaseStart = null;
  }

  destroy() {
    this.unsubStore();
    this.stop();
    this.ro.disconnect();
  }

  private resize() {
    if (this.nativeCover) {
      this.dirty = true;
      return;
    }
    const dpr = Math.min(window.devicePixelRatio || 1, 2);
    const r = this.canvas.getBoundingClientRect();
    this.w = Math.max(1, Math.round(r.width * dpr));
    this.h = Math.max(1, Math.round(r.height * dpr));
    this.canvas.width = this.w;
    this.canvas.height = this.h;
    this.dirty = true;
  }

  private tick(t: number) {
    if (!this.nativeCover && this.dirty) {
      const dpr = Math.min(window.devicePixelRatio || 1, 2);
      const r = this.canvas.getBoundingClientRect();
      const nw = Math.max(1, Math.round(r.width * dpr));
      const nh = Math.max(1, Math.round(r.height * dpr));
      if (nw !== this.w || nh !== this.h) {
        this.w = nw;
        this.h = nh;
        this.canvas.width = nw;
        this.canvas.height = nh;
        this.dirty = true;
      }
    }
    if (this.playing && !this.reduced) {
      // ping-pong playback; when startAtEnd is set, start seamlessly at frame n-1 and glide backward then forward
      const fps = 30 * this.speed;
      const n = this.store.count;
      const span = Math.max(1, n * 2 - 2);
      if (this.startAtEnd) {
        const dt = Math.max(0, (t - (this.phaseStart ?? t)) / 1000);
        const k = Math.floor(dt * fps) % span;
        const idx = (n - 1 + k) % span;
        this.setFrame(idx < n ? idx : span - idx);
      } else {
        const k = Math.floor((t / 1000) * fps) % span;
        this.setFrame(k < n ? k : span - k);
      }
    }
    if (!this.dirty) return;
    const img = this.store.get(this.frame);
    if (!img) return;
    this.dirty = false;
    if (this.nativeCover) {
      const iw = 'naturalWidth' in img ? img.naturalWidth : img.width;
      const ih = 'naturalHeight' in img ? img.naturalHeight : img.height;
      if (iw > 0 && ih > 0 && (this.w !== iw || this.h !== ih)) {
        this.w = iw;
        this.h = ih;
        this.canvas.width = iw;
        this.canvas.height = ih;
      }
      this.ctx.drawImage(img, 0, 0, this.w, this.h);
      return;
    }
    this.ctx.fillStyle = '#000';
    this.ctx.fillRect(0, 0, this.w, this.h);
    drawCover(this.ctx, img, this.w, this.h, this.fit);
  }
}
