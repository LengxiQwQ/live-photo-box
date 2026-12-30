import type { SceneDef } from '~/lib/director';
import { MiniFilm } from '~/lib/film';
import { heroStore, onSampleChange } from '~/lib/frames';
import { range } from '~/lib/motion';

let film: MiniFilm | null = null;
const fmt = (s: number) => `00:${s.toFixed(2).padStart(5, '0')}`;

export const frame: SceneDef = {
  id: 'frame',
  length: 340,
  bg: '#060608',
  init(root, ctx) {
    const size = ctx.mobile ? 'lo' : 'hi';
    const store = heroStore(size);
    if (store) film = new MiniFilm(root.querySelector<HTMLCanvasElement>('.big')!, store);
    onSampleChange(() => {
      const next = heroStore(size);
      if (film && next) film.setStore(next);
    });
    const cut = Number(root.dataset.cut ?? 0.62);
    root.querySelector<HTMLElement>('.stage')?.style.setProperty('--cutflex', String(cut * 100));
  },
  build(tl, root) {
    const q = (s: string) => root.querySelector<HTMLElement>(s)!;
    const cut = Number(root.dataset.cut ?? 0.62);
    const stripW = () => q('.mover').offsetWidth;
    tl.fromTo(q('.copy'), { opacity: 0, x: -40 }, { opacity: 1, x: 0, duration: 0.06 }, 0.01)
      .fromTo(q('.preview'), { opacity: 0, scale: 0.94 }, { opacity: 1, scale: 1, duration: 0.07 }, 0.01)
      .fromTo(q('.tline'), { opacity: 0, y: 40 }, { opacity: 1, y: 0, duration: 0.06 }, 0.03)
      .fromTo(q('.mover'), { x: 0 }, { x: () => -stripW() * cut, duration: 0.51, ease: 'power1.inOut' }, 0.04)
      // set the cover
      .fromTo(q('.star'), { opacity: 0, y: -40, scale: 0.4 }, { opacity: 1, y: 0, scale: 1, duration: 0.04, ease: 'back.out(3)' }, 0.56)
      .fromTo(q('.flashw'), { opacity: 0 }, { opacity: 0.55, duration: 0.012 }, 0.575)
      .to(q('.flashw'), { opacity: 0, duration: 0.03 }, 0.587)
      // split at playhead
      .to(q('.cut'), { scaleX: 1, duration: 0.03, ease: 'power3.out' }, 0.65)
      // export menu
      .fromTo(q('.menu'), { opacity: 0, y: 20, scale: 0.94 }, { opacity: 1, y: 0, scale: 1, duration: 0.04, ease: 'power3.out' }, 0.87)
      .fromTo(root.querySelectorAll('.menu span'), { opacity: 0, x: 10 }, { opacity: 1, x: 0, duration: 0.03, stagger: 0.01 }, 0.88);
  },
  progress(p, root) {
    const cut = Number(root.dataset.cut ?? 0.62);
    const ps = range(p, 0.04, 0.55) * cut;
    const store = heroStore();
    if (film && store) film.setFrame(ps * (store.count - 1));
    const srcFrames = Number(root.dataset.srcFrames ?? 61);
    const dur = Number(root.dataset.duration ?? 1.9);
    const badge = root.querySelector<HTMLElement>('.fbadge');
    if (badge) {
      const covered = p > 0.575;
      const tpl = covered ? (root.dataset.badgeCover ?? '') : (root.dataset.badgeFrame ?? '');
      const txt = covered
        ? tpl.replace('{0}', fmt(ps * dur))
        : tpl.replace('{0}', String(Math.round(ps * (srcFrames - 1)) + 1)).replace('{1}', fmt(ps * dur));
      if (badge.textContent !== txt) badge.textContent = txt;
      badge.classList.toggle('cover', covered);
    }
    root.querySelector('.tline')?.classList.toggle('muted', p > 0.76);
    const tool = p > 0.85 ? 'export' : p > 0.74 ? 'mute' : p > 0.63 ? 'split' : '';
    root.querySelectorAll<HTMLElement>('.tools li').forEach((li) => {
      li.classList.toggle('on', li.dataset.k === tool);
    });
  },
};
