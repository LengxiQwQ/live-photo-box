import { gsap } from 'gsap';
import { ScrollTrigger } from 'gsap/ScrollTrigger';
import Lenis from 'lenis';
import { isMobile, reducedMotion } from './motion';
import { active, layout, nav, scroll, ui } from './progress';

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

// Only settle inside a transition. The long, readable intervals are free to scroll.
const transitions: Record<string, number[][]> = {
  prologue: [
    [0, 0.26],
    [0.39, 0.56],
    [0.69, 0.77],
    [0.81, 0.97],
  ],
  broken: [
    [0, 0.22],
    [0.31, 0.575],
    [0.6, 0.79],
    [0.83, 0.95],
  ],
  anatomy: [
    [0, 0.12],
    [0.43, 0.58],
    [0.59, 0.66],
    [0.68, 0.75],
    [0.77, 0.84],
    [0.86, 0.93],
  ],
  neutral: [
    [0, 0.06],
    [0.33, 0.47],
    [0.75, 0.91],
  ],
  batch: [
    [0, 0.05],
    [0.63, 0.96],
  ],
  frame: [
    [0, 0.06],
    [0.54, 0.61],
    [0.84, 0.91],
  ],
  credits: [[0.64, 0.99]],
};

export function direct(scenes: SceneDef[]) {
  const html = document.documentElement;
  const initial = html.dataset.destination || location.hash;
  const reduced = reducedMotion();
  html.toggleAttribute('data-reading', reduced);
  if (history.state?.lpbDemoFs) history.replaceState({ ...history.state, lpbDemoFs: false }, '');
  const compact = matchMedia('(max-width: 900px), (max-height: 539px)');
  const ctx: SceneCtx = { mobile: isMobile(), calm: reduced || compact.matches, lang: html.lang.startsWith('en') ? 'en' : 'zh' };
  const lenis = reduced
    ? null
    : new Lenis({ lerp: 0.29, smoothWheel: true, syncTouch: false, autoResize: false, virtualScroll: handleFling });
  if (lenis) {
    gsap.ticker.add((t) => lenis.raf(t * 1000));
    lenis.on('scroll', ScrollTrigger.update);
  }
  nav.stop = () => lenis?.stop();
  nav.start = () => lenis?.start();
  const items = scenes.map((scene) => ({
    scene,
    root: document.getElementById(scene.id)!,
    start: 0,
    end: 0,
    span: 0,
    pinned: false,
    st: null as ScrollTrigger | null,
  }));
  let limit = 0;

  let rebuilding = true;
  let current = items[0];
  let viewport = [innerWidth, innerHeight];
  let position = { id: 'prologue', fraction: 0 };
  let animations: gsap.Context | undefined;
  let snapTimer = 0;
  let moving = false;
  let cut: Animation | undefined;
  let resizeTimer = 0;
  let navigationLocked = false;
  let saveTimer = 0;
  let lastY = 0;
  let direction = 1;
  const hint = items[0].root.querySelector<HTMLElement>('.hint')!;
  const copy = items[0].root.querySelector<HTMLElement>('.hero-copy')!;
  const brands = document.querySelector<HTMLElement>('#anatomy .part-b')!;
  // Reinstating a fragment before load lets Chrome apply scroll-padding
  // a second time after we have already placed the requested chapter.
  let loadingFragment = !!initial && document.readyState !== 'complete';
  function remember() {
    if (history.state?.lpbDemoFs || rebuilding || resizeTimer) return;
    const hash = loadingFragment || position.id === 'prologue' ? '' : `#${position.id}`;
    history.replaceState({ ...history.state, film: position }, '', location.pathname + location.search + hash);
  }
  const clamp = (v: number) => Math.min(1, Math.max(0, v));
  const pick = (y: number) => items.reduce((a, b) => (y >= b.start - 1 ? b : a), items[0]);
  const progress = (item: typeof current, y: number) => clamp((y - item.start) / Math.max(1, item.span));

  function publish() {
    lenis?.resize();
    for (const item of items) {
      item.start = Math.max(0, Math.round(item.st?.start ?? item.root.getBoundingClientRect().top + scrollY));
    }
    limit = Math.max(0, html.scrollHeight - innerHeight);
    const bottom = limit;
    layout.set(
      items.map((item, i) => {
        item.end = items[i + 1]?.start ?? bottom;
        item.span = item.st ? item.st.end - item.st.start : Math.max(0, item.end - item.start);
        return { id: item.scene.id, label: item.root.dataset.label ?? item.scene.id, start: item.start, end: item.end };
      }),
    );
  }

  function update() {
    if (rebuilding || resizeTimer || viewport[0] !== innerWidth || viewport[1] !== innerHeight) return;
    const y = scrollY;
    if (y !== lastY) direction = y > lastY ? 1 : -1;
    lastY = y;
    clearTimeout(saveTimer);
    saveTimer = window.setTimeout(remember, 380);
    const item = pick(y);
    // Switch the chapter when the incoming natural page is predominantly visible.
    const next = items[items.indexOf(item) + 1];
    current = next && y > item.end - innerHeight * 0.38 ? next : item;
    const id = current.scene.id;
    position = { id, fraction: progress(current, y) };
    scroll.set({ y, max: limit });
    active.set(id);
    const opening = id === 'prologue' && y < (ctx.calm ? 70 : current.span * 0.1);
    html.classList.add('nav-on');
    html.toggleAttribute('data-opening', opening);
    hint.inert = ctx.calm || id !== 'prologue' || position.fraction > 0.035;
    html.classList.toggle('light-scene', ['neutral', 'try', 'repair', 'fidelity'].includes(id));
    if (html.dataset.scene !== id) html.dataset.scene = id;
    const p = position.fraction;
    const bars = ctx.calm ? 0 : id === 'prologue' ? clamp(1 - p * 4) : id === 'credits' ? clamp(p * 6) : 0;
    const barScale = bars.toFixed(3);
    if (html.style.getPropertyValue('--lb') !== barScale) html.style.setProperty('--lb', barScale);
    ui.update((u) =>
      u.calm === ctx.calm && u.timeline === !opening && u.immersive === (id === 'try')
        ? u
        : { ...u, calm: ctx.calm, timeline: !opening, immersive: id === 'try' },
    );
    copy.inert = !ctx.calm && (id !== 'prologue' || p > 0.11);
    brands.inert = !ctx.calm && (id !== 'anatomy' || p < 0.5);
    if (!moving && !ctx.calm && !navigationLocked) {
      clearTimeout(snapTimer);
      snapTimer = window.setTimeout(settle, 135);
    }
  }
  function readableStop(y: number, sign: number) {
    const item = pick(y);
    if (!item.st) return y;
    const p = progress(item, y);
    const range = transitions[item.scene.id]?.find(([a, b]) => p > a + 0.002 && p < b - 0.002);
    if (!range) return y;
    return Math.round(item.start + item.span * range[sign > 0 ? 1 : 0]);
  }

  // Page-sized wheel impulses skip intervening shots just like chapter jumps.
  // Leave ordinary wheel ticks, native touch, zoom and nested scrollers alone.
  function handleFling({ event, deltaY }: { event: Event; deltaY: number }): boolean {
    if (
      !(event instanceof WheelEvent) ||
      Math.abs(deltaY) < innerHeight * 1.5 ||
      event.ctrlKey ||
      !event.cancelable ||
      event.defaultPrevented ||
      ctx.calm ||
      rebuilding ||
      resizeTimer ||
      navigationLocked ||
      lenis?.isStopped ||
      (event.target instanceof Element && event.target.closest('[data-lenis-prevent], [data-lenis-prevent-wheel], dialog, .tl'))
    )
      return true;
    event.preventDefault();
    const y = Math.min(limit, Math.max(0, scrollY + deltaY));
    nav.scrollTo(readableStop(y, deltaY));
    return false;
  }

  function settle() {
    if (rebuilding || navigationLocked || moving || resizeTimer || ctx.calm || !lenis || lenis.isStopped || lenis.isScrolling) return;
    const target = readableStop(scrollY, direction);
    if (Math.abs(target - scrollY) < 2) return;
    moving = true;
    lenis.scrollTo(target, {
      duration: 0.19,
      easing: (t) => 1 - (1 - t) ** 3,
      onComplete: () => {
        moving = false;
      },
    });
  }

  function resolve(target: string | number) {
    if (typeof target === 'number') return Math.min(limit, Math.max(0, target));
    const [id, fraction] = target.replace(/^#/, '').split('@');
    const item = items.find((i) => i.scene.id === id);
    if (!item) return null;
    const f = fraction !== undefined && Number.isFinite(+fraction) ? clamp(+fraction) : item.st ? (item.scene.anchor ?? 0.35) : 0;
    return Math.min(limit, Math.round(item.start + item.span * f));
  }
  function place(y: number) {
    if (lenis) lenis.scrollTo(y, { immediate: true, force: true });
    else window.scrollTo({ top: y, behavior: 'instant' });
    ScrollTrigger.update();
    update();
  }
  function cancel() {
    clearTimeout(snapTimer);
    if (moving && lenis) lenis.scrollTo(scrollY, { immediate: true, force: true });
    cut?.cancel();
    moving = false;
  }
  nav.scrollTo = (target, immediate = false) => {
    nav.finishIntro();
    cancel();
    const y = resolve(target);
    if (y === null) return;
    const chapter = typeof target === 'string' ? target.split('@')[0].replace(/^#/, '') : '';
    if (chapter && !immediate && chapter !== current.scene.id) {
      history.replaceState({ ...history.state, film: position }, '');
      history.pushState({ film: { id: chapter } }, '', `#${chapter}`);
    }
    if (!immediate && !reduced && Math.abs(y - scrollY) > innerHeight * 0.85) {
      // A cut never plays the scenes that were skipped.
      cut = document.querySelector('body > main')?.animate([{ opacity: 0.4 }, { opacity: 1 }], { duration: 270, easing: 'ease-out' });
    }
    if (!immediate && lenis && Math.abs(y - scrollY) < innerHeight * 0.85 && y !== scrollY) {
      moving = true;
      lenis.scrollTo(y, {
        duration: 0.24,
        easing: (t) => 1 - (1 - t) ** 3,
        onComplete: () => {
          moving = false;
          update();
        },
      });
    } else place(y);
  };
  function build() {
    rebuilding = true;
    animations?.revert();
    ctx.mobile = isMobile();
    ctx.calm = reduced || compact.matches;
    html.toggleAttribute('data-calm', ctx.calm);
    for (const item of items) {
      const { scene, root } = item;
      item.pinned = !ctx.calm && scene.length > 0;
      item.st = null;
      root.toggleAttribute('data-calm', !item.pinned && (scene.id !== 'credits' || ctx.calm));
      root.style.setProperty('--scene-bg', scene.bg ?? '#151820');
    }
    animations = gsap.context(() => {
      for (const item of items) {
        const { scene, root, pinned } = item;
        if (!pinned && (scene.id !== 'credits' || ctx.calm)) {
          scene.progress?.(1, root, { ...ctx, calm: true });
          continue;
        }
        const tl = gsap.timeline({
          defaults: { ease: 'none' },
          scrollTrigger: {
            trigger: root,
            start: 'top top',
            end: pinned ? `+=${scene.length}%` : 'bottom bottom',
            pin: pinned,
            scrub: true,
            invalidateOnRefresh: true,
          },
        });
        tl.to({}, { duration: 1 }, 0);
        if (scene.progress) {
          const proxy = { p: 0 };
          tl.to(proxy, { p: 1, duration: 1, onUpdate: () => scene.progress!(proxy.p, root, ctx) }, 0);
        }
        scene.build?.(tl, root, ctx);
        item.st = tl.scrollTrigger!;
      }
    });
    ScrollTrigger.refresh();
    publish();
    rebuilding = false;
  }
  ScrollTrigger.config({ autoRefreshEvents: 'none' });
  html.toggleAttribute('data-calm', ctx.calm);
  for (const { scene, root } of items) scene.init?.(root, scene.length === 0 && scene.id !== 'credits' ? { ...ctx, calm: true } : ctx);
  build();
  const format = (pos: { id: string; fraction?: number }) => pos.id + (pos.fraction === undefined ? '' : `@${pos.fraction}`);
  const restore = (fragment = location.hash) => {
    clearTimeout(saveTimer);
    const saved = history.state?.film;
    const target = saved?.id ? format(saved) : fragment || 'prologue';
    nav.scrollTo(target, true);
  };
  if (initial || history.state?.film) restore(initial);
  else update();
  delete html.dataset.destination;
  if (loadingFragment) {
    window.addEventListener(
      'load',
      () =>
        requestAnimationFrame(() => {
          loadingFragment = false;
          remember();
        }),
      { once: true },
    );
  } else if (initial) remember();
  window.addEventListener('lpb:remember', remember);
  window.addEventListener('scroll', update, { passive: true });
  for (const key of ['wheel', 'touchstart', 'pointerdown', 'keydown'])
    window.addEventListener(key, cancel, { passive: true, capture: true });
  window.addEventListener('popstate', (event) => {
    if (event.defaultPrevented || document.querySelector('dialog[open]') || history.state?.lpbDemoFs) return;
    restore();
  });
  window.addEventListener('hashchange', () => {
    if (location.hash && !history.state?.film) nav.scrollTo(location.hash, true);
  });
  function refresh() {
    if (rebuilding) return;
    const saved = position;
    // On mobile, showing or hiding the browser bars changes only the height.
    const keepOffset = ctx.calm && viewport[0] === innerWidth && viewport[1] !== innerHeight;
    const offset = scrollY;
    const changed = ctx.calm !== (reduced || compact.matches);
    clearTimeout(resizeTimer);
    resizeTimer = 0;
    viewport = [innerWidth, innerHeight];
    cancel();
    if (changed) {
      nav.finishIntro();
      build();
    } else {
      rebuilding = true;
      ScrollTrigger.refresh();
      publish();
      rebuilding = false;
    }
    const target = changed && items.find((i) => i.scene.id === saved.id)?.st ? saved.id : format(saved);
    place(keepOffset && !changed ? offset : (resolve(target) ?? 0));
  }
  window.addEventListener('resize', () => {
    clearTimeout(resizeTimer);
    resizeTimer = window.setTimeout(refresh, 110);
  });
  // Font swaps can move a section. Skip re-pinning the entire story if its
  // boundaries did not change, and let the observer handle later resizes.
  document.fonts?.ready.then(() => {
    if (!resizeTimer && items.some((item) => !item.st && Math.abs(item.root.getBoundingClientRect().top + scrollY - item.start) > 2))
      refresh();
  });
  const ro = new ResizeObserver(() => {
    if (
      !rebuilding &&
      !resizeTimer &&
      items.some((i) => !i.st && Math.abs(i.root.offsetHeight - (i.end - i.start)) > 2 && i !== items.at(-1))
    )
      refresh();
  });
  for (const item of items) ro.observe(item.root);
  window.addEventListener('lpb:scrub', (e) => {
    navigationLocked = (e as CustomEvent<boolean>).detail;
    if (!navigationLocked) update();
  });
  if (import.meta.env.DEV)
    Object.assign(window, {
      __ST: ScrollTrigger,
      __lenis: lenis,
      __gsap: gsap,
      __go: async (id: string, f?: number) => {
        const y = resolve(format({ id, fraction: f }));
        if (y === null) return -1;
        nav.scrollTo(y, true);
        await new Promise((r) => setTimeout(r, 120));
        return y;
      },
    });
  return { lenis, ctx };
}
