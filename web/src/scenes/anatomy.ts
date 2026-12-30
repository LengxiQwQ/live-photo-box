import type { SceneDef } from '~/lib/director';
import { range } from '~/lib/motion';
import { nav } from '~/lib/progress';
import { mountMinis } from './broken';

const BRAND_START = 0.53;
const BRAND_END = 0.98;

export const anatomy: SceneDef = {
  id: 'anatomy',
  length: 310,
  anchor: 0.36,
  bg: '#262e3a',
  init(root, ctx) {
    mountMinis(root);
    const buttons = root.querySelectorAll<HTMLButtonElement>('.brand-btn');
    const count = Math.max(1, buttons.length);
    const span = (BRAND_END - BRAND_START) / count;
    buttons.forEach((btn, i) => {
      btn.addEventListener('click', () => {
        if (ctx.calm) {
          const diagram = root.querySelector<HTMLElement>(`.dg[data-i="${i}"]`);
          diagram?.scrollIntoView({ block: 'center', behavior: 'instant' });
          return;
        }
        const targetP = (BRAND_START + (i + 0.5) * span).toFixed(3);
        nav.scrollTo(`#anatomy@${targetP}`);
      });
    });
  },
  build(tl, root, ctx) {
    const q = (s: string) => root.querySelector<HTMLElement>(s)!;
    const layers = [q('.l0'), q('.l1'), q('.l2'), q('.l3')];

    tl.fromTo(q('.copy'), { opacity: 1, x: -24 }, { opacity: 1, x: 0, duration: 0.045, ease: 'power2.out' }, 0).fromTo(
      q('.stack'),
      { rotationX: 0, rotation: 0, scale: 1.05, y: 0 },
      { rotationX: 58, rotation: -36, scale: 0.72, y: '6vh', duration: 0.13, ease: 'power2.inOut' },
      0.015,
    );
    layers.forEach((l, i) => {
      tl.fromTo(
        l,
        { z: 0 },
        { z: () => (ctx.mobile ? [130, 45, -45, -130] : [210, 70, -70, -210])[i], duration: 0.15, ease: 'power3.out' },
        0.1 + i * 0.015,
      );
    });
    // a slow orbit while the legend is read
    tl.to(q('.stack'), { rotation: -24, rotationX: 52, duration: 0.26 }, 0.16);

    // collapse: layers fall back into one file, then part B takes over
    layers.forEach((l, i) => {
      tl.to(l, { z: 0, duration: 0.07, ease: 'power2.in' }, 0.43 + (3 - i) * 0.008);
    });
    tl.to(q('.stack'), { rotationX: 70, rotation: 0, scaleX: 1.8, scaleY: 0.2, opacity: 0, duration: 0.08, ease: 'power2.in' }, 0.46)
      .to(q('.copy'), { opacity: 0, x: -40, duration: 0.05 }, 0.45)
      .fromTo(q('.part-b'), { opacity: 0 }, { opacity: 1, duration: 0.04 }, 0.5)
      .fromTo(q('.h2'), { y: 40 }, { y: 0, duration: 0.05 }, 0.5);

    const dgs = root.querySelectorAll<HTMLElement>('.dg');
    const span = (BRAND_END - BRAND_START) / dgs.length;
    dgs.forEach((d, i) => {
      const at = BRAND_START + i * span;
      tl.fromTo(d, { opacity: 0, y: 30 }, { opacity: 1, y: 0, duration: 0.025 }, at);
      tl.fromTo(
        d.querySelectorAll('.seg, .link, .ann span'),
        { scaleX: 0 },
        { scaleX: 1, duration: 0.014, stagger: 0.004, ease: 'power3.out' },
        at + 0.004,
      );
      if (i < dgs.length - 1) tl.to(d, { opacity: 0, y: -30, duration: 0.02 }, at + span - 0.02);
    });
  },
  progress(p, root) {
    const legend = root.querySelectorAll('.legend li');
    const layers = [root.querySelector('.l0'), root.querySelector('.l1'), root.querySelector('.l2'), root.querySelector('.l3')];
    const k = p < 0.14 ? -1 : Math.min(3, Math.floor(range(p, 0.14, 0.35) * 4));
    legend.forEach((li, i) => {
      li.classList.toggle('on', p < 0.44 && i <= k);
    });
    layers.forEach((l, i) => {
      l?.classList.toggle('on', p < 0.44 && i === k);
    });
    const b = Math.min(4, Math.floor(range(p, BRAND_START, BRAND_END) * 5));
    root.querySelectorAll('.blist li').forEach((li, i) => {
      li.classList.toggle('on', p >= BRAND_START - 0.01 && i === b);
    });
  },
};
