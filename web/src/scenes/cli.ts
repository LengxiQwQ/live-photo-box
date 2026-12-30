import type { SceneDef } from '~/lib/director';
import { range } from '~/lib/motion';

interface Line {
  el: HTMLElement;
  tx: HTMLElement;
  text: string;
  kind: string;
}

let lines: Line[] = [];
let total = 0;

export const cli: SceneDef = {
  id: 'cli',
  length: 220,
  anchor: 0.78,
  bg: '#050506',
  init(root) {
    lines = [...root.querySelectorAll<HTMLElement>('.ln')].map((el) => ({
      el,
      tx: el.querySelector<HTMLElement>('.tx')!,
      text: el.dataset.text ?? '',
      kind: el.classList.contains('p') ? 'p' : 'o',
    }));
    // commands are typed; output lines appear at once but still cost a little scroll
    total = lines.reduce((n, l) => n + (l.kind === 'p' ? l.text.length : 6), 0);
  },
  build(tl, root) {
    const q = (s: string) => root.querySelector<HTMLElement>(s)!;
    tl.fromTo(q('.copy'), { opacity: 0.3, x: -24 }, { opacity: 1, x: 0, duration: 0.05, ease: 'power2.out' }, 0).fromTo(
      q('.term'),
      { opacity: 0.35, y: 24, rotationX: 10, transformPerspective: 1600 },
      { opacity: 1, y: 0, rotationX: 0, duration: 0.06, ease: 'power3.out' },
      0,
    );
  },
  progress(p) {
    let budget = (0.06 + 0.94 * range(p, 0.02, 0.74)) * total;
    for (const l of lines) {
      const cost = l.kind === 'p' ? l.text.length : 6;
      if (budget <= 0) {
        l.el.classList.remove('shown');
        l.tx.textContent = '';
        continue;
      }
      l.el.classList.add('shown');
      const txt = l.kind === 'p' ? l.text.slice(0, Math.ceil(Math.min(cost, budget))) : l.text;
      if (l.tx.textContent !== txt) l.tx.textContent = txt;
      budget -= cost;
    }
  },
};
