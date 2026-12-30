import type { SceneDef } from '~/lib/director';
import { clamp, ease, lerp, range } from '~/lib/motion';

let manualUntil = 0;

export const repair: SceneDef = {
  id: 'repair',
  length: 300,
  bg: '#120b09',
  init(root) {
    const cmp = root.querySelector<HTMLElement>('.cmp')!;
    const divider = root.querySelector<HTMLElement>('.divider')!;
    const set = (x: number) => {
      const v = clamp(x, 0, 100);
      cmp.style.setProperty('--x', `${v}%`);
      divider.setAttribute('aria-valuenow', String(Math.round(v)));
    };
    let drag = false;
    const fromEvent = (e: PointerEvent) => {
      const r = cmp.getBoundingClientRect();
      set(((e.clientX - r.left) / r.width) * 100);
      manualUntil = performance.now() + 2500;
    };
    cmp.addEventListener('pointerdown', (e) => {
      drag = true;
      cmp.setPointerCapture(e.pointerId);
      fromEvent(e);
    });
    cmp.addEventListener('pointermove', (e) => drag && fromEvent(e));
    cmp.addEventListener('pointerup', () => {
      drag = false;
    });
    divider.addEventListener('keydown', (e) => {
      const cur = Number.parseFloat(cmp.style.getPropertyValue('--x')) || 50;
      if (e.key === 'ArrowLeft' || e.key === 'ArrowRight') {
        e.preventDefault();
        set(cur + (e.key === 'ArrowLeft' ? -5 : 5));
        manualUntil = performance.now() + 4000;
      }
    });
  },
  build(tl, root) {
    const q = (s: string) => root.querySelector<HTMLElement>(s)!;
    tl.fromTo(q('.head'), { opacity: 0, y: 30 }, { opacity: 1, y: 0, duration: 0.06 }, 0.01)
      .fromTo(q('.cmp'), { opacity: 0, scale: 0.94 }, { opacity: 1, scale: 1, duration: 0.07 }, 0.02)
      .fromTo(q('.cards'), { opacity: 0, y: 30 }, { opacity: 1, y: 0, duration: 0.05 }, 0.05)
      .to(q('.p2'), { opacity: 1, duration: 0.05 }, 0.5);
  },
  progress(p, root) {
    const cmp = root.querySelector<HTMLElement>('.cmp');
    if (!cmp) return;
    if (performance.now() > manualUntil) {
      // sweep before → after, twice: stretched, then rotated
      const a = ease.inOut(range(p, 0.1, 0.42));
      const b = ease.inOut(range(p, 0.56, 0.86));
      const x = p < 0.5 ? lerp(100, 8, a) : lerp(100, 8, b);
      cmp.style.setProperty('--x', `${x}%`);
    }
    const k = p < 0.5 ? 0 : p < 0.9 ? 1 : 2;
    root.querySelectorAll('.card').forEach((c, i) => {
      c.classList.toggle('on', i === k);
    });
  },
};
