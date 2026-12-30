import { gsap } from 'gsap';
import { cardRect } from '~/lib/card';
import type { SceneDef } from '~/lib/director';
import { Film, TINTS } from '~/lib/film';
import { getActiveHeroInfo, heroStore, onSampleChange } from '~/lib/frames';
import { clamp, range } from '~/lib/motion';
import { nav, setLetterbox, ui } from '~/lib/progress';

let film: Film | null = null;
const SEEN_KEY = 'lpb-intro-seen';
const noop = () => {};

const inOut2 = (t: number) => (t < 0.5 ? 2 * t * t : 1 - (-2 * t + 2) ** 2 / 2);

/** Zoom that makes the full frame fit the protagonist card exactly (matches the clip-path card). */
function cardZoom() {
  const aspect = getActiveHeroInfo()?.aspect ?? 4 / 3;
  const c = cardRect();
  const s0 = Math.max(c.vw / aspect, c.vh);
  return c.w / (aspect * s0);
}

function heroLetters(root: HTMLElement) {
  return root.querySelectorAll('.hero-copy .clip .ch');
}

function finishIntro(root: HTMLElement) {
  nav.finishIntro = noop;
  nav.start();
  gsap.set(root.querySelectorAll('.intro, .skip'), { display: 'none' });
  ui.update((u) => (u.introDone ? u : { ...u, introDone: true }));
  try {
    sessionStorage.setItem(SEEN_KEY, '1');
  } catch {}
}

function revealHeroReady(root: HTMLElement) {
  film?.set({ iris: 1.25 });
  gsap.set(heroLetters(root), { y: 0, yPercent: 0 });
  gsap.set(root.querySelectorAll('.hero-copy .lede, .hero-copy .actions, .hint'), { opacity: 1, y: 0 });
  finishIntro(root);
}

function playIntro(root: HTMLElement) {
  const q = <T extends Element = HTMLElement>(s: string) => root.querySelector<T>(s)!;
  const logo = q<SVGSVGElement>('.logo');
  const seed = q<SVGCircleElement>('.seed');
  const dots = [...root.querySelectorAll<SVGCircleElement>('.dot')];
  const gDots = q('.l-dots');
  const gRing = q('.l-ring');
  const gCam = q('.l-cam');
  const ring = q<SVGCircleElement>('.ring-line');
  const blades = root.querySelectorAll('.blade');
  const wmChars = root.querySelectorAll('.wm-title .ch');
  const wmSub = q('.wm-sub');
  const flash = q('.flash');
  const skip = q<HTMLButtonElement>('.skip');
  const letters = heroLetters(root);
  const rest = root.querySelectorAll('.hero-copy .lede, .hero-copy .actions');
  const hint = q('.hint');

  // The lens opening (r = 12.1 in logo units, dead-centered at 0,0) becomes the iris of the film.
  const lensPx = (12.1 / 200) * (logo.getBoundingClientRect().width || 320);
  const halfDiag = Math.hypot(window.innerWidth, window.innerHeight) / 2;
  const iris0 = Math.max(0.01, lensPx / halfDiag);
  const push = 1.22 / iris0;

  film?.set({ iris: 0, grade: 0.55, tint: TINTS.dawn });
  gsap.set(letters, { y: 0, yPercent: 115 });
  gsap.set(rest, { opacity: 0, y: 24 });
  gsap.set(hint, { opacity: 0 });
  gsap.set([gDots, gRing, gCam], { svgOrigin: '0 0', scale: 1, rotation: 0, filter: 'none' });
  gsap.set(gCam, { opacity: 0, scale: 0.82 });
  gsap.set(ring, { strokeDashoffset: 1, opacity: 0 });
  gsap.set(wmChars, { opacity: 0, y: 14, filter: 'blur(8px)' });

  let cleaned = false;
  let tl: gsap.core.Timeline;

  const cleanup = () => {
    if (cleaned) return;
    cleaned = true;
    skip.removeEventListener('click', onSkip);
    window.removeEventListener('wheel', onWheel, true);
    window.removeEventListener('touchmove', onTouchMove, true);
    window.removeEventListener('keydown', onKeyDown, true);
  };

  const completeNow = () => {
    cleanup();
    if (tl && tl.progress() < 1) {
      tl.progress(1);
    }
    revealHeroReady(root);
  };

  const onSkip = (e: Event) => {
    e.preventDefault();
    completeNow();
  };
  const onWheel = () => {
    completeNow();
  };
  const onTouchMove = () => {
    completeNow();
  };
  const onKeyDown = (e: KeyboardEvent) => {
    if (e.key === 'Escape') {
      e.preventDefault();
      completeNow();
    } else if (e.key === ' ' || e.key === 'Spacebar' || e.key === 'ArrowDown' || e.key === 'PageDown') {
      completeNow();
    }
  };

  nav.stop();
  nav.finishIntro = completeNow;

  tl = gsap.timeline({
    onComplete: () => {
      cleanup();
      finishIntro(root);
    },
  });
  const lens = { iris: 0 };
  if (import.meta.env.DEV) Object.assign(window, { __intro: tl });

  // 1. a red recording light breathes in the dark
  tl.fromTo(seed, { opacity: 0, scale: 0, svgOrigin: '0 0' }, { opacity: 1, scale: 1, duration: 0.55, ease: 'back.out(2.4)' }, 0.15).to(
    seed,
    { scale: 1.28, duration: 0.32, ease: 'sine.inOut', yoyo: true, repeat: 1 },
    0.7,
  );

  // 2. it splits into sixteen and spirals out to the icon's ring (r = 76 matches AppIcon-full.png)
  tl.to(seed, { opacity: 0, duration: 0.12 }, 1.35);
  dots.forEach((d, i) => {
    const a = Number(d.dataset.a);
    const p = { r: 0, a: a - 1.9 };
    tl.to(
      p,
      {
        r: 76,
        a,
        duration: 1.15,
        ease: 'expo.out',
        onUpdate: () => {
          d.setAttribute('cx', (Math.cos(p.a) * p.r).toFixed(2));
          d.setAttribute('cy', (Math.sin(p.a) * p.r).toFixed(2));
        },
      },
      1.35 + i * 0.022,
    ).fromTo(d, { opacity: 0 }, { opacity: 1, duration: 0.2 }, 1.35 + i * 0.022);
  });
  tl.fromTo(gDots, { rotation: -34, svgOrigin: '0 0' }, { rotation: 0, duration: 2.2, ease: 'power3.out' }, 1.35)
    // 3. the ring draws itself, the camera surfaces, the name arrives
    .set(ring, { opacity: 1 }, 1.75)
    .to(ring, { strokeDashoffset: 0, duration: 1.05, ease: 'power2.inOut' }, 1.75)
    .to(gCam, { opacity: 1, scale: 1, duration: 0.9, ease: 'expo.out' }, 2.15)
    .to(wmChars, { opacity: 1, y: 0, filter: 'blur(0px)', duration: 0.75, ease: 'power3.out', stagger: 0.035 }, 2.35)
    .to(wmSub, { opacity: 1, duration: 0.6 }, 2.8)
    .add(() => skip.classList.add('on'), 0.6)
    // 4. the shutter fires: blades close, flash, open on the photograph
    .to(blades, { attr: { transform: 'rotate(24) translate(0 15)' }, duration: 0.16, ease: 'power2.in' }, 3.45)
    .to(q('.cam-flash'), { fill: '#ffe8d8', scale: 1.35, svgOrigin: '24.2 -11.6', duration: 0.05 }, 3.5)
    .to(flash, { opacity: 0.5, duration: 0.06, ease: 'none' }, 3.6)
    .to(lens, { iris: iris0, duration: 0.01, onUpdate: () => film?.set({ iris: lens.iris }) }, 3.62)
    .to(flash, { opacity: 0, duration: 0.45, ease: 'power2.out' }, 3.66)
    .to(q('.cam-flash'), { fill: '#ffffff', scale: 1, duration: 0.4 }, 3.7)
    .to(blades, { attr: { transform: 'rotate(24) translate(0 0)' }, duration: 0.42, ease: 'power3.out' }, 3.66)
    // 5. through the lens: layers fly past at different depths
    .to([wmChars, wmSub], { opacity: 0, y: 18, filter: 'blur(6px)', duration: 0.45, stagger: 0.01, ease: 'power2.in' }, 4.15);
  const depth = { s: 1 };
  tl.to(
    depth,
    {
      s: push,
      duration: 1.55,
      ease: 'expo.inOut',
      onUpdate: () => {
        const s = depth.s;
        const k = Math.log(s) / Math.log(push); // 0..1 progress through the lens
        const blur = Math.min(10, (s - 1) * 0.35);
        gsap.set(gCam, { scale: s, rotation: k * 10, opacity: 1 - range(s, 6, 18) });
        gsap.set(gRing, {
          scale: s * (1 + (s - 1) * 0.05),
          rotation: k * -18,
          opacity: 1 - range(s, 3.5, 10),
          filter: `blur(${blur * 0.5}px)`,
        });
        gsap.set(gDots, { scale: s * (1 + (s - 1) * 0.14), rotation: k * 28, opacity: 1 - range(s, 2.6, 8), filter: `blur(${blur}px)` });
        film?.set({ iris: iris0 * s });
      },
    },
    4.25,
  )
    // 6. the title rises
    .to(letters, { yPercent: 0, duration: 1, ease: 'expo.out', stagger: 0.032 }, 5.25)
    .to(rest, { opacity: 1, y: 0, duration: 0.9, ease: 'expo.out', stagger: 0.1 }, 5.6)
    .to(hint, { opacity: 1, duration: 0.8 }, 6);

  let seen = false;
  try {
    seen = sessionStorage.getItem(SEEN_KEY) === '1';
  } catch {}
  if (seen) tl.timeScale(2.2);

  skip.addEventListener('click', onSkip);
  window.addEventListener('wheel', onWheel, { capture: true, passive: true });
  window.addEventListener('touchmove', onTouchMove, { capture: true, passive: true });
  window.addEventListener('keydown', onKeyDown, { capture: true });
}

export const prologue: SceneDef = {
  id: 'prologue',
  length: 320,
  anchor: 0,
  bg: '#000000',
  init(root, ctx) {
    if (ctx.calm) return;
    const size = ctx.mobile ? 'lo' : 'hi';
    const store = heroStore(size);
    const canvas = root.querySelector<HTMLCanvasElement>('.film')!;
    if (!store) return;
    film = new Film(canvas, store);
    onSampleChange(() => {
      const next = heroStore(size);
      if (film && next) film.setStore(next);
    });
    const hasTargetHash = Boolean(window.location.hash && window.location.hash.length > 1 && window.location.hash !== '#prologue');
    if (window.scrollY < 40 && !hasTargetHash) playIntro(root);
    else revealHeroReady(root);
  },
  build(tl, root, ctx) {
    const wrap = root.querySelector<HTMLElement>('.film-wrap')!;
    const badge = root.querySelector('.badge-pos');
    const copy = root.querySelector('.hero-copy');
    tl.to(copy, { y: -90, opacity: 0, duration: 0.12 }, 0.005)
      .fromTo(root.querySelector('.hint'), { opacity: 1 }, { opacity: 0, duration: 0.04, immediateRender: false }, 0)
      .fromTo(badge, { opacity: 0, scale: 0.85 }, { opacity: 1, scale: 1, duration: 0.05 }, 0.12)
      .fromTo(root.querySelector('.sub1'), { opacity: 0, y: 40 }, { opacity: 1, y: 0, duration: 0.08 }, 0.18)
      .to(root.querySelector('.sub1'), { opacity: 0, y: -40, duration: 0.06 }, 0.4)
      .fromTo(root.querySelector('.sub2'), { opacity: 0, y: 40 }, { opacity: 1, y: 0, duration: 0.08 }, 0.48)
      .to(root.querySelector('.sub2'), { opacity: 0, y: -40, duration: 0.06 }, 0.7)
      .fromTo(
        wrap,
        { clipPath: 'inset(0px 0px 0px 0px round 0px)' },
        {
          clipPath: () => {
            const c = cardRect();
            return `inset(${c.y}px ${c.x}px ${c.y}px ${c.x}px round 28px)`;
          },
          duration: 0.15,
          ease: 'power2.inOut',
        },
        0.81,
      )
      .to(
        badge,
        {
          x: () => cardRect().x + 16,
          y: () => cardRect().y + 16,
          duration: 0.15,
          ease: 'power2.inOut',
        },
        0.81,
      )
      .to(badge, { opacity: 0, duration: 0.03 }, 0.94);
    if (ctx.mobile) tl.set({}, {}, 1);
  },
  progress(p) {
    if (!film) return;
    const n = (heroStore()?.count ?? 1) - 1;
    film.setFrame(range(p, 0.05, 0.79) * n);
    // while the frame shrinks into the card, zoom out cleanly and neutralise grade/grain/vignette
    // so the card matches #broken's 2D canvas pixel-for-pixel at the handoff seam.
    const k = inOut2(range(p, 0.81, 0.96));
    const z = 1 + (cardZoom() - 1) * k;
    film.set({
      grade: 0.55 * (1 - range(p, 0, 0.6)),
      vignette: 0.55 * (1 - k),
      grain: 0.045 * (1 - k),
      zoom: z,
      focus: [0.5, 0.66 - 0.16 * clamp(k)],
    });
    setLetterbox('prologue', 1 - range(p, 0, 0.25));
    document.documentElement.classList.toggle('nav-on', p > 0.08);
    ui.update((u) => (u.timeline === p > 0.14 ? u : { ...u, timeline: p > 0.14 }));
  },
};
