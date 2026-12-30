import type { SceneDef } from '~/lib/director';
import { range } from '~/lib/motion';

export const fidelity: SceneDef = {
  id: 'fidelity',
  length: 0,
  anchor: 0.72,
  bg: '#faf9f5',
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
