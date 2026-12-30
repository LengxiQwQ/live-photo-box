import type { SceneDef } from '~/lib/director';
import { ease, lerp, range, whileVisible } from '~/lib/motion';

const BRANDS = ['Apple', 'Google', 'Samsung', 'HUAWEI', 'Honor', 'OPPO', 'vivo', 'Xiaomi'];
const LIVE = '205, 64, 37';

interface Pt {
  x: number;
  y: number;
}

function cubic(a: Pt, b: Pt, c: Pt, d: Pt, t: number): Pt {
  const u = 1 - t;
  return {
    x: u * u * u * a.x + 3 * u * u * t * b.x + 3 * u * t * t * c.x + t * t * t * d.x,
    y: u * u * u * a.y + 3 * u * u * t * b.y + 3 * u * t * t * c.y + t * t * t * d.y,
  };
}

export const neutral: SceneDef = {
  id: 'neutral',
  length: 215,
  anchor: 0.65,
  bg: '#f2efe8',
  init(root, ctx) {
    const canvas = root.querySelector<HTMLCanvasElement>('.net')!;
    const g = canvas.getContext('2d')!;
    const hubLabel = root.dataset.hub ?? '';
    const hubSub = root.dataset.hubsub ?? '';
    let W = 0;
    let H = 0;
    let dpr = 1;
    let L: Pt[] = [];
    let R: Pt[] = [];
    let hub: Pt = { x: 0, y: 0 };
    let hubR = 60;

    const layoutNodes = () => {
      dpr = Math.min(window.devicePixelRatio || 1, 2);
      const r = canvas.getBoundingClientRect();
      W = r.width;
      H = r.height;
      canvas.width = W * dpr;
      canvas.height = H * dpr;
      const mobile = W < 768;
      const lx = mobile ? Math.max(70, W * 0.19) : W * 0.2;
      const rx = W - lx;
      const top = Math.max(192, H * (mobile ? 0.36 : 0.33));
      const bot = H * 0.83;
      L = BRANDS.map((_, i) => ({ x: lx, y: lerp(top, bot, i / (BRANDS.length - 1)) }));
      R = BRANDS.map((_, i) => ({ x: rx, y: lerp(top, bot, i / (BRANDS.length - 1)) }));
      hub = { x: W / 2, y: (top + bot) / 2 };
      hubR = Math.min(W, H) * (mobile ? 0.086 : 0.085);
    };
    layoutNodes();
    new ResizeObserver(layoutNodes).observe(canvas);

    // particles: each runs L[i] -> hub -> R[j]
    const parts = Array.from({ length: 140 }, () => ({
      i: (Math.random() * 8) | 0,
      j: (Math.random() * 8) | 0,
      off: Math.random(),
      sp: 0.12 + Math.random() * 0.1,
    }));

    const state = { p: 0 };
    (root as HTMLElement & { _state?: typeof state })._state = state;

    const pathPoint = (i: number, j: number, m: number, t: number): Pt => {
      // direct curve L->R morphs into a route through the hub
      const a = L[i];
      const d = R[j];
      const direct = cubic(a, { x: lerp(a.x, d.x, 0.45), y: a.y }, { x: lerp(a.x, d.x, 0.55), y: d.y }, d, t);
      const via =
        t < 0.5
          ? cubic(a, { x: lerp(a.x, hub.x, 0.6), y: a.y }, { x: lerp(a.x, hub.x, 0.8), y: hub.y }, { x: hub.x - hubR, y: hub.y }, t * 2)
          : cubic(
              { x: hub.x + hubR, y: hub.y },
              { x: lerp(hub.x, d.x, 0.2), y: hub.y },
              { x: lerp(hub.x, d.x, 0.4), y: d.y },
              d,
              t * 2 - 1,
            );
      return { x: lerp(direct.x, via.x, m), y: lerp(direct.y, via.y, m) };
    };

    let lastDraw = -100;
    let cleared = false;
    const draw = (time: number) => {
      if (time - lastDraw < 32) return;
      lastDraw = time;
      const p = ctx.calm ? 1 : state.p;
      if (p >= 0.88) {
        if (!cleared) g.clearRect(0, 0, canvas.width, canvas.height);
        cleared = true;
        return;
      }
      cleared = false;
      const a = 0.18 + 0.82 * range(p, 0, 0.28);
      const m = ease.inOut(range(p, 0.38, 0.62));
      const c = range(p, 0.56, 0.82);
      const dim = 1 - 1 * range(p, 0.8, 0.88);
      g.setTransform(dpr, 0, 0, dpr, 0, 0);
      g.clearRect(0, 0, W, H);
      g.globalAlpha = dim;

      // lines
      const total = 64;
      const shown = a * total;
      g.lineWidth = 1;
      for (let k = 0; k < total; k++) {
        if (k >= shown) break;
        const i = k % 8;
        const j = (k * 3 + Math.floor(k / 8)) % 8;
        const fade = Math.min(1, shown - k);
        // after the morph, duplicates overlap; keep their sum readable
        const alpha = lerp(0.32, 0.09, m) * fade;
        g.strokeStyle = m > 0.5 ? `rgba(44,57,68,${alpha + 0.04})` : `rgba(${LIVE},${alpha + 0.08})`;
        g.beginPath();
        for (let s = 0; s <= 24; s++) {
          const pt = pathPoint(i, j, m, s / 24);
          if (s === 0 || (m > 0.85 && s === 12)) g.moveTo(pt.x, pt.y);
          else g.lineTo(pt.x, pt.y);
        }
        g.stroke();
      }

      // hub: the app icon ring with its sixteen dots
      if (m > 0) {
        const s = ease.out(m);
        g.save();
        g.translate(hub.x, hub.y);
        g.rotate(time * 0.00012);
        g.shadowColor = `rgba(${LIVE},0.7)`;
        g.shadowBlur = 24;
        g.strokeStyle = `rgba(${LIVE},${s})`;
        g.lineWidth = hubR * 0.16;
        g.beginPath();
        g.arc(0, 0, hubR * 0.72 * s, 0, Math.PI * 2);
        g.stroke();
        g.fillStyle = `rgba(${LIVE},${s})`;
        for (let d = 0; d < 16; d++) {
          const ang = (d / 16) * Math.PI * 2;
          g.beginPath();
          g.arc(Math.cos(ang) * hubR * 1.12 * s, Math.sin(ang) * hubR * 1.12 * s, hubR * 0.08, 0, Math.PI * 2);
          g.fill();
        }
        g.restore();
        g.globalAlpha = dim * s;
        g.fillStyle = '#27343f';
        g.textAlign = 'center';
        g.font = `600 ${Math.max(14, hubR * 0.24)}px Inter Variable, PingFang SC, Microsoft YaHei UI, Noto Sans SC, sans-serif`;
        g.fillText(hubLabel, hub.x, hub.y + hubR * 1.75);
        g.fillStyle = 'rgba(44,57,68,0.8)';
        g.font = `400 ${Math.max(12, hubR * 0.17)}px Inter Variable, PingFang SC, Microsoft YaHei UI, Noto Sans SC, sans-serif`;
        g.fillText(hubSub, hub.x, hub.y + hubR * 2.1);
        g.globalAlpha = dim;
      }

      // particles flowing through the hub
      if (c > 0) {
        const count = Math.floor(parts.length * c);
        for (let k = 0; k < count; k++) {
          const q = parts[k];
          const t = (q.off + (time / 1000) * q.sp) % 1;
          const pt = pathPoint(q.i, q.j, 1, t);
          const near = Math.max(0, 1 - Math.abs(t - 0.5) * 8);
          g.fillStyle = near > 0 ? `rgba(${LIVE},${0.6 + near * 0.4})` : 'rgba(44,57,68,0.85)';
          g.beginPath();
          g.arc(pt.x, pt.y, 1.6 + near * 2.2, 0, Math.PI * 2);
          g.fill();
        }
      }

      // nodes and labels
      const nodeA = Math.min(1, 0.45 + range(p, 0, 0.08) * 0.55 + (ctx.calm ? 1 : 0));
      g.globalAlpha = dim * nodeA;
      g.font = `500 ${W < 768 ? 11 : 14}px Inter Variable, sans-serif`;
      for (let i = 0; i < 8; i++) {
        for (const [pt, side] of [
          [L[i], -1],
          [R[i], 1],
        ] as const) {
          g.fillStyle = '#27343f';
          g.beginPath();
          g.arc(pt.x, pt.y, 4, 0, Math.PI * 2);
          g.fill();
          g.fillStyle = 'rgba(44,57,68,0.82)';
          g.textAlign = side < 0 ? 'right' : 'left';
          g.fillText(BRANDS[i], pt.x + side * 14, pt.y + 5);
        }
      }
      g.globalAlpha = 1;
    };

    whileVisible(canvas, draw);
  },
  build(tl, root) {
    const q = (s: string) => root.querySelector<HTMLElement>(s)!;
    tl.fromTo(q('.say1'), { opacity: 1, y: 18 }, { opacity: 1, y: 0, duration: 0.04, ease: 'power2.out' }, 0)
      .to(q('.say1'), { opacity: 0, y: -30, duration: 0.04 }, 0.34)
      .fromTo(q('.say2'), { opacity: 0, y: 30 }, { opacity: 1, y: 0, duration: 0.05 }, 0.41)
      .to(q('.say2'), { opacity: 0, y: -30, duration: 0.04 }, 0.76)
      .fromTo(
        q('.table-wrap'),
        { opacity: 0, y: 60, scale: 0.96 },
        { opacity: 1, y: 0, scale: 1, duration: 0.07, ease: 'power3.out' },
        0.81,
      )
      .fromTo(root.querySelectorAll('tbody tr'), { opacity: 0, x: -20 }, { opacity: 1, x: 0, duration: 0.035, stagger: 0.005 }, 0.83);
  },
  progress(p, root) {
    const s = (root as HTMLElement & { _state?: { p: number } })._state;
    if (s) s.p = p;
  },
};
