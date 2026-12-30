import type { SceneDef } from '~/lib/director';
import { lerp, range, whileVisible } from '~/lib/motion';

const TOTAL = 2472;

export const batch: SceneDef = {
  id: 'batch',
  length: 175,
  anchor: 0.35,
  bg: '#1a222b',
  init(root, ctx) {
    const canvas = root.querySelector<HTMLCanvasElement>('.mosaic')!;
    const g = canvas.getContext('2d')!;
    const state = { p: ctx.calm ? 1 : 0 };
    (root as HTMLElement & { _state?: typeof state })._state = state;

    let lastFrame = -1;
    const srcs = (root.dataset.mosaics ?? '').split(',').filter(Boolean);
    const sprites: { color: HTMLCanvasElement; gray: HTMLCanvasElement }[] = [];
    for (const src of srcs) {
      const img = new Image();
      img.onload = () => {
        const color = document.createElement('canvas');
        color.width = img.width;
        color.height = img.height;
        color.getContext('2d')!.drawImage(img, 0, 0);
        const gray = document.createElement('canvas');
        gray.width = img.width;
        gray.height = img.height;
        const gg = gray.getContext('2d')!;
        gg.filter = 'grayscale(1) brightness(0.55)';
        gg.drawImage(img, 0, 0);
        sprites.push({ color, gray });
        lastFrame = -1;
      };
      img.src = src;
    }

    let W = 0;
    let H = 0;
    let dpr = 1;
    let cols = 0;
    let rows = 0;
    let cell = 40;
    let tiles: { s: number; f: number; key: number }[] = [];
    const resize = () => {
      dpr = Math.min(window.devicePixelRatio || 1, 2);
      const r = canvas.getBoundingClientRect();
      W = r.width;
      H = r.height;
      canvas.width = W * dpr;
      canvas.height = H * dpr;
      cell = W < 768 ? 30 : 40;
      cols = Math.ceil((W * 1.2) / cell);
      rows = Math.ceil((H * 1.2) / cell);
      lastFrame = -1;
      tiles = [];
      for (let y = 0; y < rows; y++)
        for (let x = 0; x < cols; x++)
          tiles.push({
            s: (Math.random() * 4) | 0,
            f: (Math.random() * 16) | 0,
            key: (x / cols) * 0.72 + (y / rows) * 0.28 + Math.random() * 0.12,
          });
    };
    resize();
    new ResizeObserver(resize).observe(canvas);

    const doneEl = root.querySelector<HTMLElement>('.done');
    whileVisible(canvas, () => {
      const p = state.p;
      if (lastFrame === p) return;
      lastFrame = p;
      const front = (0.04 + 0.96 * range(p, 0, 0.6)) * 1.14;
      const zoom = lerp(1.16, 1, range(p, 0, 0.7));
      g.setTransform(dpr * zoom, 0, 0, dpr * zoom, (W * dpr * (1 - zoom)) / 2, (H * dpr * (1 - zoom)) / 2);
      g.clearRect(-W, -H, W * 3, H * 3);
      const gap = 4;
      const sz = cell - gap;
      const ox = -(cols * cell - W) / 2;
      const oy = -(rows * cell - H) / 2;
      for (let i = 0; i < tiles.length; i++) {
        const t = tiles[i];
        const x = ox + (i % cols) * cell;
        const y = oy + Math.floor(i / cols) * cell;
        const sp = sprites[t.s % Math.max(1, sprites.length)];
        const done = t.key < front;
        const working = !done && t.key < front + 0.05;
        if (sp) {
          const src = done ? sp.color : sp.gray;
          const tw = src.height;
          g.globalAlpha = done ? 1 : working ? 0.75 : 0.35;
          g.drawImage(src, t.f * tw, 0, tw, tw, x, y, sz, sz);
        } else {
          g.globalAlpha = 0.2;
          g.fillStyle = '#333';
          g.fillRect(x, y, sz, sz);
        }
        g.globalAlpha = 1;
        if (working) {
          g.strokeStyle = 'rgba(255,255,255,0.9)';
          g.lineWidth = 1.5;
          g.strokeRect(x + 0.75, y + 0.75, sz - 1.5, sz - 1.5);
        } else if (done && front - t.key < 0.018) {
          g.fillStyle = 'rgba(53,196,106,0.55)';
          g.fillRect(x, y, sz, sz);
          g.strokeStyle = '#fff';
          g.lineWidth = 2;
          g.beginPath();
          g.moveTo(x + sz * 0.28, y + sz * 0.52);
          g.lineTo(x + sz * 0.44, y + sz * 0.68);
          g.lineTo(x + sz * 0.74, y + sz * 0.36);
          g.stroke();
        }
      }
      if (doneEl) {
        const n = Math.round(TOTAL * Math.min(1, front / 1.14)).toLocaleString('en-US');
        if (doneEl.textContent !== n) doneEl.textContent = n;
      }
    });
  },
  build(tl, root) {
    const q = (s: string) => root.querySelector<HTMLElement>(s)!;
    tl.fromTo(q('.hud'), { opacity: 1, y: 24 }, { opacity: 1, y: 0, duration: 0.045, ease: 'power2.out' }, 0)
      .to(q('.hud'), { opacity: 0, y: -40, duration: 0.05 }, 0.64)
      .to(q('.mosaic'), { opacity: 0.22, duration: 0.06 }, 0.64)
      .fromTo(q('.naming'), { opacity: 0, y: 50, scale: 0.96 }, { opacity: 1, y: 0, scale: 1, duration: 0.06, ease: 'power3.out' }, 0.68)
      .fromTo(
        root.querySelectorAll('.chip'),
        {
          opacity: 0,
          x: () => (Math.random() - 0.5) * 500,
          y: () => (Math.random() - 0.5) * 300,
          rotation: () => (Math.random() - 0.5) * 40,
        },
        { opacity: 1, x: 0, y: 0, rotation: 0, duration: 0.1, stagger: 0.015, ease: 'power3.out' },
        0.72,
      );
  },
  progress(p, root) {
    const s = (root as HTMLElement & { _state?: { p: number } })._state;
    if (s) s.p = p;
    const out = root.querySelector<HTMLElement>('.out');
    if (out) {
      const name = out.dataset.name ?? '';
      const n = Math.round(range(p, 0.82, 0.96) * name.length);
      const txt = name.slice(0, n);
      if (out.textContent !== txt) out.textContent = txt;
    }
  },
};
