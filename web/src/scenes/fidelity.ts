import type { SceneDef } from '~/lib/director';
import { range } from '~/lib/motion';

export const fidelity: SceneDef = {
  id: 'fidelity',
  length: 260,
  bg: '#0c0806',
  build(tl, root) {
    const q = (s: string) => root.querySelector<HTMLElement>(s)!;
    tl.fromTo(q('.left'), { opacity: 0, x: -40 }, { opacity: 1, x: 0, duration: 0.07 }, 0.01)
      .fromTo(q('.table'), { opacity: 0, x: 40 }, { opacity: 1, x: 0, duration: 0.07 }, 0.03)
      .fromTo(q('.sweep'), { xPercent: -60 }, { xPercent: 60, duration: 0.5, ease: 'power1.inOut' }, 0.12);
  },
  progress(p, root) {
    const rows = root.querySelectorAll('.tr');
    const n = rows.length;
    const k = range(p, 0.1, 0.85) * n;
    rows.forEach((r, i) => {
      r.classList.toggle('on', i < k);
      r.classList.toggle('done', i < k - 0.4);
    });
  },
};
