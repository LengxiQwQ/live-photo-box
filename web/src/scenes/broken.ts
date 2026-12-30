import { gsap } from 'gsap';
import { ScrollTrigger } from 'gsap/ScrollTrigger';
import { cardRect } from '~/lib/card';
import type { SceneDef } from '~/lib/director';
import { MiniFilm } from '~/lib/film';
import { heroStore, onSampleChange } from '~/lib/frames';

/** Mounts MiniFilm views on every canvas.mini in a root: [data-play] loops, [data-last]/[data-dev-a] start at the last frame. */
export function mountMinis(root: HTMLElement, speed = 1) {
  const store = heroStore('lo');
  if (!store) return [];
  const list = [...root.querySelectorAll<HTMLCanvasElement>('canvas.mini')].map((c) => {
    const m = new MiniFilm(c, store);
    const isLast = c.hasAttribute('data-last') || c.hasAttribute('data-dev-a');
    if (c.hasAttribute('data-play')) m.play(speed);
    else if (isLast) m.setFrame(store.count - 1);
    return { m, c, isLast };
  });
  onSampleChange(() => {
    const next = heroStore('lo');
    if (!next) return;
    for (const { m, isLast } of list) m.setStore(next, isLast);
  });
  return list.map((x) => x.m);
}

let devAFilm: MiniFilm | null = null;
let handoffActive = false;
let handoffDone = false;

export const broken: SceneDef = {
  id: 'broken',
  length: 295,
  anchor: 0.25,
  bg: '#1b2029',
  init(root, ctx) {
    const minis = mountMinis(root);
    const canvases = [...root.querySelectorAll<HTMLCanvasElement>('canvas.mini')];
    const idx = canvases.findIndex((c) => c.hasAttribute('data-dev-a'));
    devAFilm = idx >= 0 ? (minis[idx] ?? null) : null;
    if (ctx.calm && devAFilm) devAFilm.play(1, true);
  },
  build(tl, root) {
    const q = (s: string) => root.querySelector<HTMLElement>(s)!;
    handoffActive = false;
    handoffDone = false;
    const stage = q('.stage');
    const track = q('.track');
    const card = q('.card');
    const devA = q('.dev-a');
    const devB = q('.dev-b');
    const devC = q('.dev-c');
    const devAScreen = q('.dev-a .screen');
    const devACanvas = q('.dev-a .screen .mini');
    const devABadge = q('.dev-a .live-badge');

    // Focus active device at 65% of viewport width on desktop so even the laptop's 114%-wide base
    // maintains >= 88px horizontal clearance from the bottom-left caption block across 1024px..2560px.
    const focal = () => (window.innerWidth >= 768 ? 0.65 : 0.5);
    const center =
      (sel: string, f = focal) =>
      () => {
        const d = q(sel);
        const stageW = stage.getBoundingClientRect().width || window.innerWidth;
        const w = Number.parseFloat(getComputedStyle(d).width) || d.offsetWidth;
        return stageW * f() - (d.offsetLeft + w / 2);
      };

    // Exact sub-pixel unscaled bounding geometry of .dev-a .screen in .stage coordinates across desktop & mobile.
    const phoneTarget = () => {
      const stageR = stage.getBoundingClientRect();
      const stageW = stageR.width || window.innerWidth;
      const stageH = stageR.height || window.innerHeight;
      const phoneEl = devA.querySelector<HTMLElement>('.phone');
      const phoneCS = phoneEl ? getComputedStyle(phoneEl) : null;
      const padX = phoneCS ? Number.parseFloat(phoneCS.paddingLeft) + Number.parseFloat(phoneCS.paddingRight) : 0;
      const padY = phoneCS ? Number.parseFloat(phoneCS.paddingTop) + Number.parseFloat(phoneCS.paddingBottom) : 0;
      const targetW = phoneCS ? Number.parseFloat(phoneCS.width) - padX : devAScreen.offsetWidth || 200;
      const targetH = phoneCS ? Number.parseFloat(phoneCS.height) - padY : devAScreen.offsetHeight || 430;
      const targetX = (focal() - 0.5) * stageW;
      const trackCS = getComputedStyle(track);
      const tTop = Number.parseFloat(trackCS.top) || 0;
      const tBot = Number.parseFloat(trackCS.bottom) || 0;
      const targetY = (tTop + (stageH - tBot)) / 2 - stageH * 0.5;
      const radius = getComputedStyle(devAScreen).borderRadius || '28px';
      return { targetW, targetH, targetX, targetY, radius };
    };

    // Handoff bridge from prologue: while #broken scrolls up into view (100vh), keep ONLY
    // #prologue .film-wrap counter-scrolled at viewport center (unclipped via overflow:visible).
    const pro = document.querySelector<HTMLElement>('#prologue .film-wrap');
    if (pro) {
      gsap.fromTo(
        pro,
        { y: 0 },
        {
          y: () => window.innerHeight,
          ease: 'none',
          immediateRender: false,
          scrollTrigger: { trigger: root, start: 'top bottom', end: 'top top', scrub: true, invalidateOnRefresh: true },
        },
      );
    }

    // Zero-lag synchronous 1-to-1 handoff at the exact pixel #broken pins at top:0.
    const syncHandoffVisibility = () => {
      if (pro) pro.style.visibility = handoffActive ? 'hidden' : 'visible';
      card.style.visibility = handoffActive && !handoffDone ? 'visible' : 'hidden';
    };
    const updateHandoff = (activeNow: boolean) => {
      if (activeNow === handoffActive) return;
      handoffActive = activeNow;
      if (!activeNow) {
        handoffDone = false;
        devAFilm?.pause();
        const store = heroStore('lo');
        if (store) devAFilm?.setFrame(store.count - 1);
      }
      syncHandoffVisibility();
    };
    ScrollTrigger.create({
      trigger: root,
      start: 'top top',
      end: 'bottom top',
      onEnter: () => updateHandoff(true),
      onLeave: () => updateHandoff(true),
      onEnterBack: () => updateHandoff(true),
      onLeaveBack: () => updateHandoff(false),
      onUpdate: (self) => updateHandoff(window.scrollY >= self.start - 0.5),
      onRefresh: (self) => {
        handoffActive = window.scrollY >= self.start - 0.5;
        syncHandoffVisibility();
      },
    });
    devACanvas.style.opacity = '1';
    syncHandoffVisibility();

    // Spotlight staging: only the active device is visible during each solo beat so outgoing devices
    // never slide across the bottom-left caption area; all three reunite for the final wide shot.
    tl.set([devB, devC], { opacity: 0 }, 0)
      .fromTo(
        card,
        {
          xPercent: -50,
          yPercent: -50,
          width: () => cardRect().w,
          height: () => cardRect().h,
          x: 0,
          y: 0,
          borderRadius: '28px',
        },
        {
          width: () => phoneTarget().targetW,
          height: () => phoneTarget().targetH,
          x: () => phoneTarget().targetX,
          y: () => phoneTarget().targetY,
          borderRadius: () => phoneTarget().radius,
          duration: 0.12,
          ease: 'power2.inOut',
        },
        0.01,
      )
      .fromTo(track, { x: center('.dev-a') }, { x: center('.dev-a'), duration: 0.001 }, 0)
      .set(track, { transformOrigin: () => `${devB.offsetLeft + devB.offsetWidth / 2}px 50%` }, 0)
      .fromTo(q('.head-a'), { opacity: 0, y: 20 }, { opacity: 1, y: 0, duration: 0.055, ease: 'power2.out' }, 0)
      // Act 1: iPhone bezel wraps seamlessly over the identical frozen frame
      .fromTo(devA, { opacity: 0 }, { opacity: 1, duration: 0.045, ease: 'power2.out' }, 0.13)
      .fromTo(devABadge, { opacity: 0, scale: 0.9 }, { opacity: 1, scale: 1, duration: 0.03, ease: 'power2.out' }, 0.175)
      .fromTo(q('.cap1'), { opacity: 0, y: 18 }, { opacity: 1, y: 0, duration: 0.045 }, 0.175)
      .to(q('.cap1'), { opacity: 0, y: -20, duration: 0.04 }, 0.31)
      // Transition 1 -> 2: fade out outgoing iPhone before it reaches the left caption zone; bring in Windows laptop
      .to(devA, { opacity: 0, duration: 0.06, ease: 'power2.inOut', immediateRender: false }, 0.33)
      .to(track, { x: center('.dev-b'), duration: 0.11, ease: 'power2.inOut' }, 0.33)
      .fromTo(devB, { opacity: 0 }, { opacity: 1, duration: 0.075, ease: 'power2.out', immediateRender: false }, 0.345)
      .fromTo(q('.streak'), { scaleX: 0, opacity: 1 }, { scaleX: 1, duration: 0.075, ease: 'power2.in' }, 0.34)
      .to(q('.streak'), { opacity: 0, duration: 0.035 }, 0.415)
      .fromTo(q('.cap2'), { opacity: 0, y: 20 }, { opacity: 1, y: 0, duration: 0.045 }, 0.44)
      .to(q('.stretch'), { scaleX: 1.38, duration: 0.075, ease: 'back.out(1.7)' }, 0.5)
      .to(q('.cap2'), { opacity: 0, y: -20, duration: 0.04 }, 0.6)
      // Transition 2 -> 3: fade out wide Windows laptop completely so .cap3 has 100% clean dark stage; bring in Android
      .to(devB, { opacity: 0, duration: 0.06, ease: 'power2.inOut', immediateRender: false }, 0.61)
      .to(track, { x: center('.dev-c'), duration: 0.1, ease: 'power2.inOut' }, 0.62)
      .fromTo(devC, { opacity: 0 }, { opacity: 1, duration: 0.07, ease: 'power2.out', immediateRender: false }, 0.635)
      .fromTo(q('.streak'), { scaleX: 0, opacity: 1 }, { scaleX: 1, duration: 0.065, ease: 'power2.in', immediateRender: false }, 0.625)
      .to(q('.streak'), { opacity: 0, duration: 0.03 }, 0.69)
      .fromTo(q('.cap3'), { opacity: 0, y: 20 }, { opacity: 1, y: 0, duration: 0.045 }, 0.72)
      .fromTo(q('.rot'), { rotation: 0 }, { rotation: 90, duration: 0.06, ease: 'power3.out' }, 0.73)
      // Transition 3 -> 4: all three endings side-by-side
      .to(q('.cap3'), { opacity: 0, y: -20, duration: 0.035 }, 0.835)
      .to(q('.head-a'), { opacity: 0, y: -26, duration: 0.035 }, 0.835)
      .to(
        track,
        {
          x: center('.dev-b', () => 0.5),
          scale: () => {
            if (window.innerWidth >= 768) return 0.56;
            const stageW = stage.getBoundingClientRect().width || window.innerWidth;
            const spanW = devC.offsetLeft + devC.offsetWidth - devA.offsetLeft + 44;
            return Math.min(0.5, (stageW - 28) / Math.max(1, spanW));
          },
          duration: 0.09,
          ease: 'power3.inOut',
        },
        0.85,
      )
      .to([devA, devB], { opacity: 1, duration: 0.055, ease: 'power2.out', immediateRender: false }, 0.86)
      .fromTo(q('.head-b'), { opacity: 0, y: 24 }, { opacity: 1, y: 0, duration: 0.05, ease: 'power2.out' }, 0.875)
      .fromTo(
        root.querySelectorAll('.mark'),
        { opacity: 0, scale: 0.7 },
        { opacity: 1, scale: 1.8, duration: 0.038, stagger: 0.012, ease: 'back.out(1.8)' },
        0.885,
      );
  },
  progress(p, root) {
    root.classList.toggle('glitching', p > 0.46 && p < 0.55);

    // Instantaneous, zero-crossfade, frame-synced handoff from static morph card to live iPhone screen at p = 0.175
    const insidePhone = p >= 0.175;
    if (insidePhone !== handoffDone) {
      handoffDone = insidePhone;
      const card = root.querySelector<HTMLElement>('.card');
      if (insidePhone) {
        if (card) card.style.visibility = 'hidden';
        devAFilm?.play(1, true);
      } else {
        devAFilm?.pause();
        const store = heroStore('lo');
        if (store) devAFilm?.setFrame(store.count - 1);
        if (card) card.style.visibility = handoffActive ? 'visible' : 'hidden';
      }
    }
  },
};
