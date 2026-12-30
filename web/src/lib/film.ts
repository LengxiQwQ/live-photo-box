import { drawCover, type FrameStore } from './frames';
import { whileVisible } from './motion';

const VERT = `#version 300 es
in vec2 aPos;
void main() { gl_Position = vec4(aPos, 0.0, 1.0); }`;

const FRAG = `#version 300 es
precision highp float;
uniform sampler2D uA;
uniform sampler2D uB;
uniform float uMix;
uniform vec2 uRes;
uniform vec2 uImg;
uniform float uTime;
uniform float uGrain;
uniform float uVignette;
uniform vec3 uTint;
uniform float uGrade;
uniform float uGlitch;
uniform float uStretch;
uniform float uIris;
uniform float uZoom;
uniform float uRotate;
uniform float uExposure;
uniform float uSat;
uniform vec2 uFocus;
out vec4 outColor;

float hash(vec2 p) { return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453); }

vec3 sampleAt(vec2 uv) {
  if (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0) return vec3(0.0);
  return mix(texture(uA, uv).rgb, texture(uB, uv).rgb, uMix);
}

void main() {
  vec2 frag = vec2(gl_FragCoord.x, uRes.y - gl_FragCoord.y);
  vec2 c = frag - uRes * 0.5;
  float ca = cos(uRotate), sa = sin(uRotate);
  c = mat2(ca, -sa, sa, ca) * c;
  float s = max(uRes.x / uImg.x, uRes.y / uImg.y) * uZoom;
  vec2 uv = c / (uImg * s) + 0.5;
  // shift the crop window toward the focus point within the overflow
  vec2 ov = max(vec2(0.0), 1.0 - uRes / (uImg * s));
  uv += (uFocus - 0.5) * ov;
  uv.x = (uv.x - 0.5) / mix(1.0, 1.38, uStretch) + 0.5;

  // glitch: displaced horizontal bands
  float band = floor(uv.y * 38.0);
  float tick = floor(uTime * 18.0);
  float jump = step(0.72, hash(vec2(band, tick))) * (hash(vec2(tick, band)) - 0.5);
  uv.x += jump * uGlitch * 0.09;
  float split = uGlitch * 0.012;

  vec3 col;
  col.r = sampleAt(uv + vec2(split, 0.0)).r;
  col.g = sampleAt(uv).g;
  col.b = sampleAt(uv - vec2(split, 0.0)).b;

  col *= uExposure;
  float l = dot(col, vec3(0.2126, 0.7152, 0.0722));
  col = mix(vec3(l), col, uSat);
  col = mix(col, col * uTint * 1.15 + uTint * 0.04, uGrade);

  vec2 q = frag / uRes - 0.5;
  col *= mix(1.0, smoothstep(0.95, 0.25, length(q * vec2(1.0, 0.85))), uVignette);
  col += (hash(frag + fract(uTime) * 97.0) - 0.5) * uGrain;

  float r = length(c) / (0.5 * length(uRes));
  col *= smoothstep(uIris, uIris - 0.006, r);
  outColor = vec4(col, 1.0);
}`;

export interface FilmParams {
  grain: number;
  vignette: number;
  tint: [number, number, number];
  grade: number;
  glitch: number;
  stretch: number;
  iris: number;
  zoom: number;
  rotate: number;
  exposure: number;
  sat: number;
  focus: [number, number];
}

const DEFAULTS: FilmParams = {
  grain: 0.045,
  vignette: 0.55,
  tint: [1, 1, 1],
  grade: 0,
  glitch: 0,
  stretch: 0,
  iris: 1.2,
  zoom: 1,
  rotate: 0,
  exposure: 1,
  sat: 1,
  focus: [0.5, 0.66],
};

export const TINTS = {
  dawn: [1.08, 0.86, 0.68] as [number, number, number],
  dusk: [1.12, 0.72, 0.55] as [number, number, number],
  night: [0.55, 0.68, 1.05] as [number, number, number],
  neutral: [1, 1, 1] as [number, number, number],
};

/** Fullscreen cinematic sequence player (WebGL2, Canvas2D fallback). */
export class Film {
  frame = 0;
  params: FilmParams = { ...DEFAULTS, tint: [...DEFAULTS.tint], focus: [...DEFAULTS.focus] };
  private gl: WebGL2RenderingContext | null = null;
  private ctx2d: CanvasRenderingContext2D | null = null;
  private prog: WebGLProgram | null = null;
  private loc: Record<string, WebGLUniformLocation | null> = {};
  private tex = new Map<number, WebGLTexture>();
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
    this.gl = canvas.getContext('webgl2', { antialias: false, premultipliedAlpha: false, powerPreference: 'high-performance' });
    if (this.gl) this.initGL();
    else this.ctx2d = canvas.getContext('2d');
    this.ro = new ResizeObserver(() => this.resize());
    this.ro.observe(canvas);
    this.resize();
    this.unsubStore = store.onLoad(() => {
      this.dirty = true;
    });
    this.stop = whileVisible(canvas, (t) => this.tick(t), '10%');
  }

  setStore(store: FrameStore) {
    if (this.store === store) return;
    const prevCount = this.store.count;
    const ratio = prevCount > 1 ? this.frame / (prevCount - 1) : 0;
    this.unsubStore();
    if (this.gl) {
      for (const t of this.tex.values()) this.gl.deleteTexture(t);
      this.tex.clear();
    }
    this.store = store;
    this.frame = ratio * Math.max(0, store.count - 1);
    this.unsubStore = store.onLoad(() => {
      this.dirty = true;
    });
    this.dirty = true;
  }

  set(p: Partial<FilmParams>) {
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
    this.dirty = true;
  }

  private initGL() {
    const gl = this.gl!;
    const sh = (type: number, src: string) => {
      const s = gl.createShader(type)!;
      gl.shaderSource(s, src);
      gl.compileShader(s);
      if (!gl.getShaderParameter(s, gl.COMPILE_STATUS)) throw new Error(gl.getShaderInfoLog(s) || 'shader');
      return s;
    };
    try {
      const p = gl.createProgram()!;
      gl.attachShader(p, sh(gl.VERTEX_SHADER, VERT));
      gl.attachShader(p, sh(gl.FRAGMENT_SHADER, FRAG));
      gl.linkProgram(p);
      gl.useProgram(p);
      this.prog = p;
    } catch (e) {
      console.warn('[film] WebGL unavailable, falling back to 2D', e);
      this.gl = null;
      this.ctx2d = this.canvas.getContext('2d');
      return;
    }
    const buf = gl.createBuffer();
    gl.bindBuffer(gl.ARRAY_BUFFER, buf);
    gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 1, -1, -1, 1, 1, 1]), gl.STATIC_DRAW);
    const a = gl.getAttribLocation(this.prog!, 'aPos');
    gl.enableVertexAttribArray(a);
    gl.vertexAttribPointer(a, 2, gl.FLOAT, false, 0, 0);
    for (const n of [
      'uA',
      'uB',
      'uMix',
      'uRes',
      'uImg',
      'uTime',
      'uGrain',
      'uVignette',
      'uTint',
      'uGrade',
      'uGlitch',
      'uStretch',
      'uIris',
      'uZoom',
      'uRotate',
      'uExposure',
      'uSat',
      'uFocus',
    ])
      this.loc[n] = gl.getUniformLocation(this.prog!, n);
    gl.uniform1i(this.loc.uA, 0);
    gl.uniform1i(this.loc.uB, 1);
  }

  private texture(i: number) {
    const gl = this.gl!;
    const k = this.store.nearest(i);
    if (k < 0) return null;
    let t = this.tex.get(k);
    if (!t) {
      t = gl.createTexture()!;
      gl.bindTexture(gl.TEXTURE_2D, t);
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
      gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, this.store.frames[k]!);
      this.tex.set(k, t);
      if (this.tex.size > 6) {
        const first = this.tex.keys().next().value as number;
        gl.deleteTexture(this.tex.get(first)!);
        this.tex.delete(first);
      }
    }
    return { t, k };
  }

  private tick(time: number) {
    const animated = this.params.grain > 0 || this.params.glitch > 0;
    if (!this.dirty && !animated) return;
    this.dirty = false;
    if (this.gl && this.prog) this.drawGL(time / 1000);
    else this.draw2D();
  }

  private drawGL(time: number) {
    const gl = this.gl!;
    const i0 = Math.floor(this.frame);
    const a = this.texture(i0);
    if (!a) return;
    const b = this.texture(Math.min(this.store.count - 1, i0 + 1)) || a;
    const img = this.store.frames[a.k]!;
    gl.viewport(0, 0, this.w, this.h);
    gl.activeTexture(gl.TEXTURE0);
    gl.bindTexture(gl.TEXTURE_2D, a.t);
    gl.activeTexture(gl.TEXTURE1);
    gl.bindTexture(gl.TEXTURE_2D, b.t);
    const p = this.params;
    const L = this.loc;
    gl.uniform1f(L.uMix, b.k === a.k ? 0 : this.frame - i0);
    gl.uniform2f(L.uRes, this.w, this.h);
    gl.uniform2f(L.uImg, img.width, img.height);
    gl.uniform1f(L.uTime, time);
    gl.uniform1f(L.uGrain, p.grain);
    gl.uniform1f(L.uVignette, p.vignette);
    gl.uniform3f(L.uTint, ...p.tint);
    gl.uniform1f(L.uGrade, p.grade);
    gl.uniform1f(L.uGlitch, p.glitch);
    gl.uniform1f(L.uStretch, p.stretch);
    gl.uniform1f(L.uIris, p.iris);
    gl.uniform1f(L.uZoom, p.zoom);
    gl.uniform1f(L.uRotate, p.rotate);
    gl.uniform1f(L.uExposure, p.exposure);
    gl.uniform1f(L.uSat, p.sat);
    gl.uniform2f(L.uFocus, ...p.focus);
    gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
  }

  private draw2D() {
    const ctx = this.ctx2d;
    const img = this.store.get(this.frame);
    if (!ctx || !img) return;
    const { w, h } = this;
    ctx.save();
    ctx.fillStyle = '#000';
    ctx.fillRect(0, 0, w, h);
    ctx.beginPath();
    ctx.arc(w / 2, h / 2, this.params.iris * 0.5 * Math.hypot(w, h), 0, Math.PI * 2);
    ctx.clip();
    ctx.translate(w / 2, h / 2);
    ctx.rotate(-this.params.rotate);
    ctx.scale(this.params.zoom * (1 + this.params.stretch * 0.38), this.params.zoom);
    ctx.translate(-w / 2, -h / 2);
    drawCover(ctx, img, w, h);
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
    if (!this.nativeCover) {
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
    if (this.playing) {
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
