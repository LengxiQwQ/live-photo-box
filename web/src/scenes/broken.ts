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
  length: 380,
  bg: '#050506',
  init(root, ctx) {
    const minis = mountMinis(root);
    const canvases = [...root.querySelectorAll<HTMLCanvasElement>('canvas.mini')];
    const idx = canvases.findIndex((c) => c.hasAttribute('data-dev-a'));
    devAFilm = idx >= 0 ? (minis[idx] ?? null) : null;
    if (ctx.calm && devAFilm) devAFilm.play(1, true);
  },
  build(tl, root) {
    const q = (s: string) => root.querySelector<HTMLElement>(s)!;
    const stage = q('.stage');
    const track = q('.track');
    const card = q('.card');
    const devA = q('.dev-a');
    const devAScreen = q('.dev-a .screen');
    const devACanvas = q('.dev-a .screen .mini');
    const devABadge = q('.dev-a .live-badge');

    const focal = () => (window.innerWidth >= 768 ? 0.6 : 0.5);
    const center =
      (sel: string, f = focal) =>
      () => {
        const d = q(sel);
        const stageW = stage.getBoundingClientRect().width || window.innerWidth;
        const w = Number.parseFloat(getComputedStyle(d).width) || d.offsetWidth;
        return stageW * f() - (d.offsetLeft + w / 2);
      };

    // Exact sub-pixel unscaled bounding geometry of .dev-a .screen in .stage coordinates.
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
      // .track uses `top: 12vh; bottom: 0; margin: auto 0;`, so its vertical center is exactly 56% of .stage height
      // and .dev-a / .screen are vertically centered inside .track and .phone.
      const targetY = stageH * 0.06;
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
    // Prevents any scrub-lag drift or dual-image ghosting between #prologue and #broken.
    const syncHandoffVisibility = () => {
      if (pro) pro.style.visibility = handoffActive ? 'hidden' : 'visible';
      card.style.visibility = handoffActive && !handoffDone ? 'visible' : 'hidden';
    };
    ScrollTrigger.create({
      trigger: root,
      start: 'top top',
      end: 'bottom top',
      onEnter: () => {
        handoffActive = true;
        syncHandoffVisibility();
      },
      onLeave: () => {
        handoffActive = true;
        syncHandoffVisibility();
      },
      onEnterBack: () => {
        handoffActive = true;
        syncHandoffVisibility();
      },
      onLeaveBack: () => {
        handoffActive = false;
        handoffDone = false;
        devAFilm?.pause();
        const store = heroStore('lo');
        if (store) devAFilm?.setFrame(store.count - 1);
        syncHandoffVisibility();
      },
      onRefresh: (self) => {
        handoffActive = self.progress > 0;
        syncHandoffVisibility();
      },
    });
    devACanvas.style.opacity = '1';
    syncHandoffVisibility();

    // Morph card sits at exact cardRect() when #broken starts, then smoothly adapts width, height,
    // position & corner radius into the exact iPhone screen before the phone bezel wraps around it.
    tl.fromTo(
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
      .set(track, { transformOrigin: () => `${q('.dev-b').offsetLeft + q('.dev-b').offsetWidth / 2}px 50%` }, 0)
      .fromTo(q('.head-a'), { opacity: 0, y: 26 }, { opacity: 1, y: 0, duration: 0.075, ease: 'power2.out' }, 0.01)
      // Once the card ALREADY matches the phone screen's exact width, height & sub-pixel center,
      // fade the titanium bezel + Dynamic Island cleanly in at scale:1 over the identical frozen frame
      // (zero dimming, zero bezel bleed, zero double-exposure ghosting).
      .fromTo(devA, { opacity: 0 }, { opacity: 1, duration: 0.045, ease: 'power2.out' }, 0.13)
      // Live badge and adjacent devices arrive after the live phone canvas takes over at p=0.175
      .fromTo(devABadge, { opacity: 0, scale: 0.9 }, { opacity: 1, scale: 1, duration: 0.03, ease: 'power2.out' }, 0.18)
      .fromTo(q('.dev-b'), { opacity: 0 }, { opacity: 1, duration: 0.08 }, 0.18)
      .fromTo(q('.dev-c'), { opacity: 0 }, { opacity: 1, duration: 0.08 }, 0.18)
      .fromTo(q('.cap1'), { opacity: 0, y: 20 }, { opacity: 1, y: 0, duration: 0.055 }, 0.18)
      .to(q('.cap1'), { opacity: 0, y: -20, duration: 0.045 }, 0.32)
      // to Windows
      .to(track, { x: center('.dev-b'), duration: 0.12, ease: 'power2.inOut' }, 0.34)
      .fromTo(q('.streak'), { scaleX: 0, opacity: 1 }, { scaleX: 1, duration: 0.08, ease: 'power2.in' }, 0.34)
      .to(q('.streak'), { opacity: 0, duration: 0.04 }, 0.42)
      .fromTo(q('.cap2'), { opacity: 0, y: 20 }, { opacity: 1, y: 0, duration: 0.05 }, 0.45)
      .to(q('.stretch'), { scaleX: 1.38, duration: 0.075, ease: 'back.out(2)' }, 0.51)
      .to(q('.cap2'), { opacity: 0, y: -20, duration: 0.04 }, 0.61)
      // to Android
      .to(track, { x: center('.dev-c'), duration: 0.1, ease: 'power2.inOut' }, 0.63)
      .fromTo(q('.streak'), { scaleX: 0, opacity: 1 }, { scaleX: 1, duration: 0.07, ease: 'power2.in', immediateRender: false }, 0.63)
      .to(q('.streak'), { opacity: 0, duration: 0.03 }, 0.7)
      .fromTo(q('.rot'), { rotation: 0 }, { rotation: 90, duration: 0.065, ease: 'back.out(2.2)' }, 0.74)
      .fromTo(q('.cap3'), { opacity: 0, y: 20 }, { opacity: 1, y: 0, duration: 0.05 }, 0.74)
      .to(q('.cap3'), { opacity: 0, y: -20, duration: 0.04 }, 0.85)
      // all three endings at once
      .to(q('.head-a'), { opacity: 0, y: -26, duration: 0.04 }, 0.85)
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
      .fromTo(q('.head-b'), { opacity: 0, y: 26 }, { opacity: 1, y: 0, duration: 0.06 }, 0.9)
      .fromTo(root.querySelectorAll('.mark'), { opacity: 0, scale: 0.6 }, { opacity: 1, scale: 1.8, duration: 0.05, stagger: 0.02 }, 0.93);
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
        // Begin smooth ping-pong starting seamlessly FROM the exact last frame shown by the card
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
