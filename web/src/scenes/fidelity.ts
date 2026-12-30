import type { SceneDef } from '~/lib/director';
import { range } from '~/lib/motion';

export const fidelity: SceneDef = {
  id: 'fidelity',
  length: 260,
  anchor: 0.72,
  bg: '#0c0806',
  build(tl, root) {
    const q = (s: string) => root.querySelector<HTMLElement>(s)!;
    tl.fromTo(q('.left'), { opacity: 0.3, x: -24 }, { opacity: 1, x: 0, duration: 0.05, ease: 'power2.out' }, 0)
      .fromTo(q('.table'), { opacity: 0.3, x: 24 }, { opacity: 1, x: 0, duration: 0.05, ease: 'power2.out' }, 0.01)
      .fromTo(q('.sweep'), { xPercent: -60 }, { xPercent: 60, duration: 0.5, ease: 'power1.inOut' }, 0.08);
  },
  progress(p, root) {
    const rows = root.querySelectorAll('.tr');
    const n = rows.length;
    const k = 1.2 + (n - 0.7) * range(p, 0.02, 0.66);
    rows.forEach((r, i) => {
      r.classList.toggle('on', i < k);
      r.classList.toggle('done', i < k - 0.4);
    });
  },
};
