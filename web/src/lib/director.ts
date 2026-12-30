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
  /** Optimal readable highlight stop (0..1) when jumping to this chapter via Nav or Timeline. */
  anchor?: number;
  /** Backdrop colour the page grades to while entering this scene. */
  bg?: string;
  /** Runs once in every mode (static and animated). Good for canvases and loops. */
  init?(root: HTMLElement, ctx: SceneCtx): void;
  /** Builds scrubbed tweens on a 0..1 timeline. */
  build?(tl: gsap.core.Timeline, root: HTMLElement, ctx: SceneCtx): void;
  /** Smoothed 0..1 progress, for canvas-driven scenes. */
  progress?(p: number, root: HTMLElement, ctx: SceneCtx): void;
}

type Rgb = [number, number, number];

function parseHexRgb(hex?: string): Rgb {
  const h = (hex ?? '#000000').trim().replace(/^#/, '');
  if (h.length === 3) {
    return [Number.parseInt(h[0] + h[0], 16) || 0, Number.parseInt(h[1] + h[1], 16) || 0, Number.parseInt(h[2] + h[2], 16) || 0];
  }
  if (h.length >= 6) {
    return [Number.parseInt(h.slice(0, 2), 16) || 0, Number.parseInt(h.slice(2, 4), 16) || 0, Number.parseInt(h.slice(4, 6), 16) || 0];
  }
  return [0, 0, 0];
}

export function direct(scenes: SceneDef[]) {
  if ('scrollRestoration' in history) {
    history.scrollRestoration = 'manual';
  }

  const calm = reducedMotion();
  const ctx: SceneCtx = {
    mobile: isMobile(),
    calm,
    lang: (document.documentElement.lang.startsWith('en') ? 'en' : 'zh') as 'zh' | 'en',
  };
  const backdrop = document.querySelector<HTMLElement>('.backdrop');

  let lenis: Lenis | null = null;
  if (calm) {
    // static film: navigation always visible, no cinema bars over the content
    document.documentElement.dataset.calm = '';
    document.documentElement.style.setProperty('--lb', '0');
  }
  if (!calm) {
    // Crisp, responsive wheel damping paired with 1:1 ScrollTrigger scrub (zero double-smoothing lag).
    lenis = new Lenis({ lerp: 0.13, wheelMultiplier: 1.0, smoothWheel: true, syncTouch: false });
    lenis.on('scroll', ScrollTrigger.update);
    gsap.ticker.add((t) => lenis!.raf(t * 1000));
    gsap.ticker.lagSmoothing(0);
  }

  // Must be wired BEFORE scene.init() so prologue.init() -> playIntro() -> nav.stop() locks Lenis properly.
  nav.stop = () => lenis?.stop();
  nav.start = () => lenis?.start();

  const triggers: { id: string; label: string; anchor: number; rgb: Rgb; st: ScrollTrigger }[] = [];
  let prevRgb: Rgb = parseHexRgb(scenes[0]?.bg ?? '#000000');
  let lastBgCss = '';
  if (backdrop) {
    lastBgCss = `rgb(${prevRgb[0]}, ${prevRgb[1]}, ${prevRgb[2]})`;
    backdrop.style.backgroundColor = lastBgCss;
  }

  for (const s of scenes) {
    const root = document.getElementById(s.id);
    if (!root) continue;
    const label = root.dataset.label ?? s.id;
    const anchor = s.anchor ?? (s.id === 'try' ? 0.5 : s.length > 0 ? 0.35 : 0);
    const rgb: Rgb = s.bg ? parseHexRgb(s.bg) : prevRgb;
    prevRgb = rgb;

    s.init?.(root, ctx);

    if (calm) {
      root.dataset.calm = '';
      s.progress?.(1, root, ctx);
      const st = ScrollTrigger.create({ trigger: root, start: 'top top', end: 'bottom top' });
      triggers.push({ id: s.id, label, anchor: 0, rgb, st });
      continue;
    }

    if (s.length > 0) {
      const tl = gsap.timeline({
        defaults: { ease: 'none' },
        scrollTrigger: {
          trigger: root,
          start: 'top top',
          end: `+=${s.length}%`,
          pin: true,
          scrub: true,
          invalidateOnRefresh: true,
        },
      });
      tl.to({}, { duration: 1 }, 0);
      if (s.progress) {
        const proxy = { p: 0 };
        tl.to(proxy, { p: 1, duration: 1, onUpdate: () => s.progress!(proxy.p, root, ctx) }, 0);
      }
      s.build?.(tl, root, ctx);
      triggers.push({ id: s.id, label, anchor, rgb, st: tl.scrollTrigger! });
    } else {
      const tl = gsap.timeline({
        defaults: { ease: 'none' },
        scrollTrigger: { trigger: root, start: 'top top', end: 'bottom bottom', scrub: true, invalidateOnRefresh: true },
      });
      tl.to({}, { duration: 1 }, 0);
      if (s.progress) {
        const proxy = { p: 0 };
        tl.to(proxy, { p: 1, duration: 1, onUpdate: () => s.progress!(proxy.p, root, ctx) }, 0);
      }
      s.build?.(tl, root, ctx);
      triggers.push({ id: s.id, label, anchor, rgb, st: tl.scrollTrigger! });
    }
  }

  const gradeBackdrop = (y: number) => {
    if (triggers.length === 0) return;
    const vh = Math.max(1, window.innerHeight);
    let r = triggers[0].rgb[0];
    let g = triggers[0].rgb[1];
    let b = triggers[0].rgb[2];
    for (let i = 1; i < triggers.length; i++) {
      const stStart = triggers[i].st.start;
      const y0 = stStart - vh * 0.85;
      const y1 = stStart - vh * 0.05;
      if (y <= y0) break;
      const next = triggers[i].rgb;
      if (y >= y1) {
        r = next[0];
        g = next[1];
        b = next[2];
      } else {
        const k = (y - y0) / Math.max(1, y1 - y0);
        r += (next[0] - r) * k;
        g += (next[1] - g) * k;
        b += (next[2] - b) * k;
      }
    }
    const ri = Math.round(r);
    const gi = Math.round(g);
    const bi = Math.round(b);
    if (backdrop) {
      const css = `rgb(${ri}, ${gi}, ${bi})`;
      if (css !== lastBgCss) {
        lastBgCss = css;
        backdrop.style.backgroundColor = css;
      }
    }
    if (!calm) {
      const lum = 0.2126 * ri + 0.7152 * gi + 0.0722 * bi;
      document.documentElement.classList.toggle('light-scene', lum > 140);
    }
  };

  const publish = () => {
    const max = Math.max(1, document.documentElement.scrollHeight - window.innerHeight);
    const list: ClipLayout[] = triggers.map(({ id, label, st }, i) => {
      const next = triggers[i + 1]?.st;
      return { id, label, start: Math.max(0, st.start), end: next ? Math.max(st.start + 1, next.start) : max };
    });
    layout.set(list);
  };
  ScrollTrigger.addEventListener('refresh', () => {
    publish();
    gradeBackdrop(window.scrollY);
  });

  const onScroll = () => {
    const y = window.scrollY;
    const max = Math.max(1, document.documentElement.scrollHeight - window.innerHeight);
    scroll.set({ y, max });
    let cur = triggers[0]?.id ?? '';
    for (const t of triggers) if (y >= t.st.start - 2) cur = t.id;
    active.set(cur);
    gradeBackdrop(y);
    if (!calm) {
      if (cur !== 'prologue') {
        document.documentElement.classList.add('nav-on');
        ui.update((u) => (u.timeline ? u : { ...u, timeline: true }));
      }
      if (cur !== 'try') {
        ui.update((u) => (u.immersive ? { ...u, immersive: false } : u));
      }
    } else {
      ui.update((u) => (u.timeline ? u : { ...u, timeline: true }));
    }
  };

  const resolveTargetY = (target: string | number): number | null => {
    const max = Math.max(0, document.documentElement.scrollHeight - window.innerHeight);
    if (typeof target === 'number') {
      return Math.min(max, Math.max(0, target));
    }
    const trimmed = target.trim();
    if (!trimmed) return null;
    const raw = trimmed.startsWith('#') ? trimmed.slice(1) : trimmed;
    const [sceneId, atStr] = raw.split('@');
    const explicitFrac = atStr !== undefined ? Number.parseFloat(atStr) : Number.NaN;
    if (sceneId === 'prologue' && Number.isNaN(explicitFrac)) {
      return 0;
    }
    const found = triggers.find((t) => t.id === sceneId);
    if (found) {
      const frac = calm ? 0 : !Number.isNaN(explicitFrac) ? Math.min(1, Math.max(0, explicitFrac)) : found.anchor;
      const span = Math.max(0, found.st.end - found.st.start);
      return Math.min(max, Math.max(0, found.st.start + span * frac));
    }
    const el = document.getElementById(sceneId) ?? document.querySelector<HTMLElement>(trimmed);
    if (el) {
      return Math.min(max, Math.max(0, el.getBoundingClientRect().top + window.scrollY));
    }
    return null;
  };

  nav.scrollTo = (target, immediate = false) => {
    nav.finishIntro();
    const y = resolveTargetY(target);
    if (y === null) return;
    if (lenis) {
      lenis.scrollTo(y, {
        duration: immediate ? 0 : 1.05,
        immediate,
        force: true,
        easing: (t: number) => 1 - (1 - t) ** 4,
      });
      if (immediate) {
        ScrollTrigger.update();
        onScroll();
      }
    } else {
      window.scrollTo({ top: y, behavior: immediate ? 'auto' : 'smooth' });
      if (immediate) {
        ScrollTrigger.update();
        onScroll();
      }
    }
  };

  if (lenis) lenis.on('scroll', onScroll);
  else window.addEventListener('scroll', onScroll, { passive: true });

  if (typeof window.matchMedia !== 'undefined') {
    const mqMobile = window.matchMedia('(max-width: 767px)');
    mqMobile.addEventListener('change', (e) => {
      ctx.mobile = e.matches;
      ScrollTrigger.refresh();
      onScroll();
    });
  }

  // Keep cold-boot #hash navigation locked onto the target chapter's anchor across native browser
  // fragment jumps, font metric settlement, and window load refreshes until the user interacts.
  const initialHash = window.location.hash;
  let userInteracted = false;
  if (initialHash.length > 1) {
    const markInteracted = () => {
      userInteracted = true;
      window.removeEventListener('wheel', markInteracted);
      window.removeEventListener('touchstart', markInteracted);
      window.removeEventListener('pointerdown', markInteracted);
      window.removeEventListener('keydown', markInteracted);
    };
    window.addEventListener('wheel', markInteracted, { passive: true });
    window.addEventListener('touchstart', markInteracted, { passive: true });
    window.addEventListener('pointerdown', markInteracted, { passive: true });
    window.addEventListener('keydown', markInteracted, { passive: true });
  }

  const alignInitialHash = () => {
    if (initialHash.length > 1 && !userInteracted) {
      nav.scrollTo(initialHash, true);
    }
  };

  ScrollTrigger.refresh();
  publish();

  if (initialHash.length > 1) {
    alignInitialHash();
    requestAnimationFrame(() => {
      requestAnimationFrame(alignInitialHash);
    });
    setTimeout(alignInitialHash, 120);
  } else {
    onScroll();
  }

  document.fonts?.ready.then(() => {
    ScrollTrigger.refresh();
    alignInitialHash();
  });

  const onWindowLoad = () => {
    ScrollTrigger.refresh();
    alignInitialHash();
    if (initialHash.length > 1 && !userInteracted) {
      setTimeout(alignInitialHash, 120);
    }
  };
  if (document.readyState === 'complete') {
    setTimeout(alignInitialHash, 120);
  } else {
    window.addEventListener('load', onWindowLoad, { once: true });
  }

  window.addEventListener('hashchange', () => {
    userInteracted = true;
    if (window.location.hash && window.location.hash.length > 1) {
      nav.scrollTo(window.location.hash);
    }
  });

  if (import.meta.env.DEV) {
    Object.assign(window, {
      __ST: ScrollTrigger,
      __lenis: lenis,
      __gsap: gsap,
      // dev helper: jump to a fraction (or default anchor) of a scene
      __go: async (id: string, f?: number) => {
        const t = triggers.find((x) => x.id === id);
        if (!t) return -1;
        const frac = f ?? t.anchor;
        const y = t.st.start + (t.st.end - t.st.start) * frac;
        nav.scrollTo(y, true);
        await new Promise((r) => setTimeout(r, 120));
        return Math.round(y);
      },
    });
  }
  return { lenis, ctx };
}
