import { gsap } from 'gsap';
import { ScrollTrigger } from 'gsap/ScrollTrigger';
import Lenis from 'lenis';
import { isMobile, reducedMotion } from './motion';
import { active, type ClipLayout, layout, nav, scroll, ui } from './progress';

gsap.registerPlugin(ScrollTrigger);

export interface SceneCtx {
  mobile: boolean;
  calm: boolean;
  lang: 'zh' | 'en';
}

export interface SceneDef {
  id: string;
  /** Pinned scroll length in % of viewport height. 0 = scene scrolls naturally. */
  length: number;
  /** Backdrop colour the page grades to while entering this scene. */
  bg?: string;
  /** Runs once in every mode (static and animated). Good for canvases and loops. */
  init?(root: HTMLElement, ctx: SceneCtx): void;
  /** Builds scrubbed tweens on a 0..1 timeline. */
  build?(tl: gsap.core.Timeline, root: HTMLElement, ctx: SceneCtx): void;
  /** Smoothed 0..1 progress, for canvas-driven scenes. */
  progress?(p: number, root: HTMLElement, ctx: SceneCtx): void;
}

export function direct(scenes: SceneDef[]) {
  const calm = reducedMotion();
  const ctx: SceneCtx = { mobile: isMobile(), calm, lang: (document.documentElement.lang.startsWith('en') ? 'en' : 'zh') as 'zh' | 'en' };
  const backdrop = document.querySelector<HTMLElement>('.backdrop');

  let lenis: Lenis | null = null;
  if (calm) {
    // static film: navigation always visible, no cinema bars over the content
    document.documentElement.dataset.calm = '';
    document.documentElement.style.setProperty('--lb', '0');
  }
  if (!calm) {
    // Cinematic smooth inertia with balanced ScrollTrigger scrub so wheel detents glide cleanly.
    lenis = new Lenis({ lerp: 0.085, wheelMultiplier: 0.95, smoothWheel: true, syncTouch: false });
    lenis.on('scroll', ScrollTrigger.update);
    gsap.ticker.add((t) => lenis!.raf(t * 1000));
    gsap.ticker.lagSmoothing(0);
  }

  nav.scrollTo = (target, immediate = false) => {
    const y = typeof target === 'number' ? target : target;
    if (lenis) lenis.scrollTo(y as never, { duration: immediate ? 0 : 1.8, immediate, easing: (t: number) => 1 - (1 - t) ** 4 });
    else if (typeof y === 'number') window.scrollTo({ top: y });
    else document.querySelector(y as string)?.scrollIntoView();
  };
  nav.stop = () => lenis?.stop();
  nav.start = () => lenis?.start();

  const triggers: { id: string; label: string; st: ScrollTrigger }[] = [];
  let prevBg = scenes[0]?.bg ?? '#000';
  if (backdrop) backdrop.style.backgroundColor = prevBg;

  for (const s of scenes) {
    const root = document.getElementById(s.id);
    if (!root) continue;
    const label = root.dataset.label ?? s.id;
    s.init?.(root, ctx);

    if (calm) {
      root.dataset.calm = '';
      s.progress?.(1, root, ctx);
      const st = ScrollTrigger.create({ trigger: root, start: 'top top', end: 'bottom top' });
      triggers.push({ id: s.id, label, st });
      continue;
    }

    if (backdrop && s.bg && s.bg !== prevBg) {
      gsap.fromTo(
        backdrop,
        { backgroundColor: prevBg },
        {
          backgroundColor: s.bg,
          ease: 'none',
          immediateRender: false,
          scrollTrigger: { trigger: root, start: 'top 85%', end: 'top 5%', scrub: true },
        },
      );
      prevBg = s.bg;
    }

    if (s.length > 0) {
      const tl = gsap.timeline({
        defaults: { ease: 'none' },
        scrollTrigger: {
          trigger: root,
          start: 'top top',
          end: `+=${s.length}%`,
          pin: true,
          scrub: 0.65,
          anticipatePin: 1,
          invalidateOnRefresh: true,
        },
      });
      tl.to({}, { duration: 1 }, 0);
      if (s.progress) {
        const proxy = { p: 0 };
        tl.to(proxy, { p: 1, duration: 1, onUpdate: () => s.progress!(proxy.p, root, ctx) }, 0);
      }
      s.build?.(tl, root, ctx);
      triggers.push({ id: s.id, label, st: tl.scrollTrigger! });
    } else {
      const tl = gsap.timeline({
        defaults: { ease: 'none' },
        scrollTrigger: { trigger: root, start: 'top top', end: 'bottom bottom', scrub: 0.65, invalidateOnRefresh: true },
      });
      tl.to({}, { duration: 1 }, 0);
      if (s.progress) {
        const proxy = { p: 0 };
        tl.to(proxy, { p: 1, duration: 1, onUpdate: () => s.progress!(proxy.p, root, ctx) }, 0);
      }
      s.build?.(tl, root, ctx);
      triggers.push({ id: s.id, label, st: tl.scrollTrigger! });
    }
  }

  const publish = () => {
    const max = Math.max(1, document.documentElement.scrollHeight - window.innerHeight);
    const list: ClipLayout[] = triggers.map(({ id, label, st }, i) => {
      const next = triggers[i + 1]?.st;
      return { id, label, start: Math.max(0, st.start), end: next ? Math.max(st.start + 1, next.start) : max };
    });
    layout.set(list);
  };
  ScrollTrigger.addEventListener('refresh', publish);

  const onScroll = () => {
    const y = window.scrollY;
    const max = Math.max(1, document.documentElement.scrollHeight - window.innerHeight);
    scroll.set({ y, max });
    let cur = triggers[0]?.id ?? '';
    for (const t of triggers) if (y >= t.st.start - 2) cur = t.id;
    active.set(cur);
    if (!calm && cur !== 'try') {
      document.documentElement.classList.remove('light-scene');
      ui.update((u) => (u.immersive ? { ...u, immersive: false } : u));
    }
  };
  if (lenis) lenis.on('scroll', onScroll);
  else window.addEventListener('scroll', onScroll, { passive: true });

  window.addEventListener('load', () => ScrollTrigger.refresh());
  document.fonts?.ready.then(() => ScrollTrigger.refresh());
  ScrollTrigger.refresh();
  publish();
  onScroll();
  if (import.meta.env.DEV) {
    Object.assign(window, {
      __ST: ScrollTrigger,
      __lenis: lenis,
      __gsap: gsap,
      // dev helper: jump to a fraction of a scene and let the scrub settle
      __go: async (id: string, f: number) => {
        const t = triggers.find((x) => x.id === id);
        if (!t) return -1;
        const y = t.st.start + (t.st.end - t.st.start) * f;
        if (lenis) lenis.scrollTo(y, { immediate: true });
        else window.scrollTo(0, y);
        await new Promise((r) => setTimeout(r, 1500));
        return Math.round(y);
      },
    });
  }
  return { lenis, ctx };
}
