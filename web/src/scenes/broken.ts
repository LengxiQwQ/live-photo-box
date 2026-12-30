import { gsap } from 'gsap';
import type { SceneDef } from '~/lib/director';
import { MiniFilm } from '~/lib/film';
import { heroStore } from '~/lib/frames';

/** Mounts MiniFilm views on every canvas.mini in a root: [data-play] loops, [data-last] shows the last frame. */
export function mountMinis(root: HTMLElement, speed = 1) {
  const store = heroStore('lo');
  if (!store) return [];
  return [...root.querySelectorAll<HTMLCanvasElement>('canvas.mini')].map((c) => {
    const m = new MiniFilm(c, store);
    if (c.hasAttribute('data-play')) m.play(speed);
    else if (c.hasAttribute('data-last')) m.setFrame(store.count - 1);
    return m;
  });
}

export const broken: SceneDef = {
  id: 'broken',
  length: 380,
  bg: '#050506',
  init(root) {
    mountMinis(root);
  },
  build(tl, root) {
    const q = (s: string) => root.querySelector<HTMLElement>(s)!;
    const track = q('.track');
    const focal = () => (window.innerWidth >= 768 ? 0.6 : 0.5);
    const center =
      (sel: string, f = focal) =>
      () => {
        const d = q(sel);
        return window.innerWidth * f() - (d.offsetLeft + d.offsetWidth / 2);
      };
    const screenW = () => (q('.dev-a .screen')?.offsetWidth ?? 200) / q('.card').offsetWidth;

    // Hand-off from the prologue: while this section scrolls in, both protagonist cards are held at the
    // viewport centre, so the prologue's card and ours overlap exactly and the shot never cuts.
    const handoff = { trigger: root, start: 'top bottom', end: 'top top', scrub: true };
    const pro = document.querySelectorAll('#prologue .film-wrap');
    gsap.fromTo(pro, { y: 0 }, { y: () => window.innerHeight, ease: 'none', immediateRender: false, scrollTrigger: handoff });
    gsap.fromTo(q('.card'), { y: () => -window.innerHeight }, { y: 0, ease: 'none', scrollTrigger: { ...handoff } });

    tl.fromTo(q('.head-a'), { opacity: 0, y: 30 }, { opacity: 1, y: 0, duration: 0.07 }, 0.01)
      .fromTo(track, { x: center('.dev-a') }, { x: center('.dev-a'), duration: 0.001 }, 0)
      .set(track, { transformOrigin: () => `${q('.dev-b').offsetLeft + q('.dev-b').offsetWidth / 2}px 50%` }, 0)
      .fromTo(q('.dev-a'), { scale: 1.35, opacity: 0 }, { scale: 1, opacity: 1, duration: 0.12, ease: 'power2.out' }, 0.02)
      .fromTo(q('.dev-b'), { opacity: 0 }, { opacity: 1, duration: 0.1 }, 0.1)
      .fromTo(q('.dev-c'), { opacity: 0 }, { opacity: 1, duration: 0.1 }, 0.1)
      .to(
        q('.card'),
        { scale: screenW, x: () => (focal() - 0.5) * window.innerWidth, opacity: 0, duration: 0.12, ease: 'power2.inOut' },
        0.02,
      )
      .fromTo(q('.cap1'), { opacity: 0, y: 24 }, { opacity: 1, y: 0, duration: 0.05 }, 0.13)
      .to(q('.cap1'), { opacity: 0, y: -24, duration: 0.04 }, 0.29)
      // to Windows
      .to(track, { x: center('.dev-b'), duration: 0.12, ease: 'power2.inOut' }, 0.3)
      .fromTo(q('.streak'), { scaleX: 0, opacity: 1 }, { scaleX: 1, duration: 0.08, ease: 'power2.in' }, 0.3)
      .to(q('.streak'), { opacity: 0, duration: 0.04 }, 0.38)
      .fromTo(q('.cap2'), { opacity: 0, y: 24 }, { opacity: 1, y: 0, duration: 0.05 }, 0.43)
      .to(q('.stretch'), { scaleX: 1.38, duration: 0.07, ease: 'back.out(2)' }, 0.5)
      .to(q('.cap2'), { opacity: 0, y: -24, duration: 0.04 }, 0.6)
      // to Android
      .to(track, { x: center('.dev-c'), duration: 0.1, ease: 'power2.inOut' }, 0.62)
      .fromTo(q('.streak'), { scaleX: 0, opacity: 1 }, { scaleX: 1, duration: 0.07, ease: 'power2.in', immediateRender: false }, 0.62)
      .to(q('.streak'), { opacity: 0, duration: 0.03 }, 0.69)
      .fromTo(q('.rot'), { rotation: 0 }, { rotation: 90, duration: 0.06, ease: 'back.out(2.2)' }, 0.74)
      .fromTo(q('.cap3'), { opacity: 0, y: 24 }, { opacity: 1, y: 0, duration: 0.05 }, 0.73)
      .to(q('.cap3'), { opacity: 0, y: -24, duration: 0.04 }, 0.86)
      // all three endings at once
      .to(q('.head-a'), { opacity: 0, y: -30, duration: 0.04 }, 0.85)
      .to(
        track,
        {
          x: center('.dev-b', () => 0.5),
          scale: 0.56,
          duration: 0.11,
          ease: 'power3.inOut',
        },
        0.86,
      )
      .fromTo(q('.head-b'), { opacity: 0, y: 30 }, { opacity: 1, y: 0, duration: 0.06 }, 0.9)
      .fromTo(root.querySelectorAll('.mark'), { opacity: 0, scale: 0.6 }, { opacity: 1, scale: 1.8, duration: 0.05, stagger: 0.02 }, 0.93);
  },
  progress(p, root) {
    root.classList.toggle('glitching', p > 0.44 && p < 0.53);
  },
};
