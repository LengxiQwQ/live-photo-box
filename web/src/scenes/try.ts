import type { SceneDef } from '~/lib/director';
import { nav, ui } from '~/lib/progress';

const DESIGN_W = 1200;
const DESIGN_H = 750;

export const tryIt: SceneDef = {
  id: 'try',
  length: 240,
  bg: '#f5f5f7',
  init(root) {
    const area = root.querySelector<HTMLElement>('.win-area')!;
    const slot = root.querySelector<HTMLElement>('.frame-slot')!;
    const frame = root.querySelector<HTMLElement>('.frame')!;
    const dialog = root.querySelector<HTMLDialogElement>('.fs-dialog')!;

    const fit = () => {
      const r = area.getBoundingClientRect();
      const s = Math.max(0.2, Math.min(r.width / DESIGN_W, r.height / DESIGN_H));
      slot.style.setProperty('--s', String(s));
      slot.style.top = `${Math.max(0, (r.height - DESIGN_H * s) / 2)}px`;
    };
    new ResizeObserver(fit).observe(area);
    fit();

    root.querySelector('.fs-open')?.addEventListener('click', () => {
      dialog.prepend(frame);
      dialog.showModal();
      nav.stop();
    });
    root.querySelector('.fs-exit')?.addEventListener('click', () => dialog.close());
    dialog.addEventListener('close', () => {
      slot.append(frame);
      nav.start();
    });
  },
  build(tl, root) {
    const q = (s: string) => root.querySelector<HTMLElement>(s)!;
    tl.fromTo(q('.top'), { opacity: 0, y: 40 }, { opacity: 1, y: 0, duration: 0.1 }, 0.02).fromTo(
      q('.win-wrap'),
      { rotationX: 32, yPercent: 38, scale: 0.8, opacity: 0.4 },
      { rotationX: 0, yPercent: 0, scale: 1, opacity: 1, duration: 0.34, ease: 'power2.out' },
      0,
    );
  },
  progress(p) {
    const inScene = p > 0.01 && p < 0.99;
    document.documentElement.classList.toggle('light-scene', inScene);
    const immersive = p > 0.3 && p < 0.97;
    ui.update((u) => (u.immersive === immersive ? u : { ...u, immersive }));
  },
};
