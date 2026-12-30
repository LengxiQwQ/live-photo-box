import type { SceneDef } from '~/lib/director';
import { MiniFilm } from '~/lib/film';
import { heroStore, onSampleChange } from '~/lib/frames';
import { range } from '~/lib/motion';
import { nav } from '~/lib/progress';

let film: MiniFilm | null = null;
const fmt = (s: number) => `00:${s.toFixed(2).padStart(5, '0')}`;

export const frame: SceneDef = {
  id: 'frame',
  length: 190,
  anchor: 0.35,
  bg: '#1c2630',
  init(root, ctx) {
    const size = 'lo';
    const store = heroStore(size);
    if (store) film = new MiniFilm(root.querySelector<HTMLCanvasElement>('.big')!, store);
    onSampleChange(() => {
      const next = heroStore(size);
      if (film && next) film.setStore(next);
    });
    const cut = Number(root.dataset.cut ?? 0.62);
    root.querySelector<HTMLElement>('.stage')?.style.setProperty('--cutflex', String(cut * 100));

    root.querySelectorAll<HTMLButtonElement>('.tool-btn[data-target]').forEach((btn) => {
      btn.addEventListener('click', () => {
        const target = btn.dataset.target;
        if (!target) return;
        if (ctx.calm) {
          const p = Number(target.split('@')[1]);
          frame.progress?.(p, root, ctx);
          return;
        }
        nav.scrollTo(target);
      });
    });
  },
  build(tl, root) {
    const q = (s: string) => root.querySelector<HTMLElement>(s)!;
    const cut = Number(root.dataset.cut ?? 0.62);
    const stripW = () => q('.mover').offsetWidth;
    tl.fromTo(q('.copy'), { opacity: 1, x: -24 }, { opacity: 1, x: 0, duration: 0.04, ease: 'power2.out' }, 0)
      .fromTo(q('.preview'), { opacity: 1, scale: 0.96 }, { opacity: 1, scale: 1, duration: 0.045, ease: 'power2.out' }, 0)
      .fromTo(q('.tline'), { opacity: 1, y: 24 }, { opacity: 1, y: 0, duration: 0.045, ease: 'power2.out' }, 0.01)
      .fromTo(q('.mover'), { x: 0 }, { x: () => -stripW() * cut, duration: 0.51, ease: 'power1.inOut' }, 0.04)
      // set the cover
      .fromTo(q('.star'), { opacity: 0, y: -40, scale: 0.4 }, { opacity: 1, y: 0, scale: 1, duration: 0.04, ease: 'back.out(3)' }, 0.55)
      .fromTo(q('.flashw'), { opacity: 0 }, { opacity: 0.55, duration: 0.012 }, 0.565)
      .to(q('.flashw'), { opacity: 0, duration: 0.03 }, 0.577)
      // split at playhead (settled before #frame@0.66)
      .to(q('.cut'), { scaleX: 1, duration: 0.03, ease: 'power3.out' }, 0.62)
      // export menu (settled before #frame@0.91)
      .fromTo(q('.menu'), { opacity: 0, y: 20, scale: 0.94 }, { opacity: 1, y: 0, scale: 1, duration: 0.035, ease: 'power3.out' }, 0.84)
      .fromTo(root.querySelectorAll('.menu span'), { opacity: 0, x: 10 }, { opacity: 1, x: 0, duration: 0.025, stagger: 0.008 }, 0.85);
  },
  progress(p, root, ctx) {
    if (ctx.calm && p === 1) p = 0.35;
    const cut = Number(root.dataset.cut ?? 0.62);
    const ps = range(p, 0.04, 0.55) * cut;
    const store = heroStore();
    if (film && store) film.setFrame(ps * (store.count - 1));
    const srcFrames = Number(root.dataset.srcFrames ?? 61);
    const dur = Number(root.dataset.duration ?? 1.9);
    const badge = root.querySelector<HTMLElement>('.fbadge');
    if (badge) {
      const covered = p > 0.565;
      const tpl = covered ? (root.dataset.badgeCover ?? '') : (root.dataset.badgeFrame ?? '');
      const txt = covered
        ? tpl.replace('{0}', fmt(ps * dur))
        : tpl.replace('{0}', String(Math.round(ps * (srcFrames - 1)) + 1)).replace('{1}', fmt(ps * dur));
      if (badge.textContent !== txt) badge.textContent = txt;
      badge.classList.toggle('cover', covered);
    }
    root.querySelector('.tline')?.classList.toggle('muted', p > 0.74);
    const tool = p > 0.84 ? 'export' : p > 0.74 ? 'mute' : p > 0.62 ? 'split' : '';
    if (ctx.calm) {
      root.dataset.tool = tool;
      const mover = root.querySelector<HTMLElement>('.mover')!;
      mover.style.transform = `translateX(${-ps * 100}%)`;
    }
    root.querySelectorAll<HTMLElement>('.tools li').forEach((li) => {
      li.classList.toggle('on', li.dataset.k === tool);
      li.querySelector('button')?.setAttribute('aria-pressed', String(li.dataset.k === tool));
    });
  },
};
