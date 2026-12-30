import type { SceneDef } from '~/lib/director';
import { nav, ui } from '~/lib/progress';

const DESIGN_W = 1200;
const DESIGN_H = 750;

type FsWin = Window & {
  __lpbDemoFs?: boolean;
  __lpbConsumeEscape?: () => boolean;
};

export const tryIt: SceneDef = {
  id: 'try',
  length: 240,
  bg: '#f5f5f7',
  init(root) {
    const area = root.querySelector<HTMLElement>('.win-area')!;
    const slot = root.querySelector<HTMLElement>('.frame-slot')!;
    const dialog = root.querySelector<HTMLDialogElement>('dialog.fs-dialog')!;
    const outerBtn = root.querySelector<HTMLButtonElement>('.fs-open');

    const fit = () => {
      const r = area.getBoundingClientRect();
      const availW = r.width < 768 ? Math.max(120, r.width - 24) : r.width;
      const s = Math.max(0.2, Math.min(availW / DESIGN_W, r.height / DESIGN_H));
      slot.style.setProperty('--s', String(s));
      slot.style.top = `${Math.max(0, (r.height - DESIGN_H * s) / 2)}px`;
    };
    new ResizeObserver(fit).observe(area);
    fit();

    let savedScrollY = 0;
    let pushedHistory = false;
    let closedViaPopstate = false;
    let ignoreNextPopstate = false;
    let triggerSource: 'outer' | 'inner' = 'outer';
    let pendingScrollTo: string | null = null;
    let afterHistoryBack: (() => void) | null = null;

    const emitState = (open: boolean) => {
      (window as FsWin).__lpbDemoFs = open;
      window.dispatchEvent(new CustomEvent('lpb:demo-fs-state', { detail: { open } }));
    };

    const runScrollTo = (target: string) => {
      requestAnimationFrame(() => {
        nav.scrollTo(target);
        const el = document.querySelector(target);
        if (el && nav.scrollTo.name === 'noop') {
          el.scrollIntoView({ behavior: 'smooth' });
        }
      });
    };

    const openFullscreen = (source: 'outer' | 'inner' = 'outer') => {
      if (dialog.open) return;
      pendingScrollTo = null;
      triggerSource = source;
      savedScrollY = window.scrollY;
      emitState(true);
      dialog.removeAttribute('role');
      dialog.showModal();
      if (Math.abs(window.scrollY - savedScrollY) > 1) {
        window.scrollTo(0, savedScrollY);
      }
      nav.stop();
      try {
        if (!history.state?.lpbDemoFs) {
          history.pushState({ ...(history.state ?? {}), lpbDemoFs: true }, '');
          pushedHistory = true;
        }
      } catch {
        pushedHistory = false;
      }
      queueMicrotask(() => {
        dialog.querySelector<HTMLElement>('.tb-return, .ph-exit')?.focus({ preventScroll: true });
      });
    };

    const closeFullscreen = (fromPopstate = false) => {
      if (!dialog.open) return;
      closedViaPopstate = fromPopstate;
      dialog.close();
    };

    outerBtn?.addEventListener('click', () => openFullscreen('outer'));

    dialog.addEventListener('cancel', (e) => {
      if ((window as FsWin).__lpbConsumeEscape?.()) {
        e.preventDefault();
      }
    });

    dialog.addEventListener('click', (e) => {
      if (e.target === dialog) closeFullscreen(false);
    });

    dialog.addEventListener('close', () => {
      const wasPushed = pushedHistory;
      const viaPopstate = closedViaPopstate;
      const scrollTarget = pendingScrollTo;
      pushedHistory = false;
      closedViaPopstate = false;
      pendingScrollTo = null;

      dialog.setAttribute('role', 'region');
      emitState(false);

      // Restore scroll position FIRST before restarting Lenis
      window.scrollTo(0, savedScrollY);
      nav.start();
      fit();

      const needsHistoryBack = wasPushed && !viaPopstate;
      if (needsHistoryBack) {
        ignoreNextPopstate = true;
        if (scrollTarget) {
          let fired = false;
          let fallbackTimer: ReturnType<typeof setTimeout> | undefined;
          const fireOnce = () => {
            if (fired) return;
            fired = true;
            afterHistoryBack = null;
            clearTimeout(fallbackTimer);
            if (Math.abs(window.scrollY - savedScrollY) > 4) {
              window.scrollTo(0, savedScrollY);
            }
            runScrollTo(scrollTarget);
          };
          afterHistoryBack = fireOnce;
          fallbackTimer = setTimeout(() => {
            ignoreNextPopstate = false;
            fireOnce();
          }, 180);
        }
        try {
          history.back();
        } catch {
          ignoreNextPopstate = false;
          const cb = afterHistoryBack;
          afterHistoryBack = null;
          cb?.();
        }
      } else if (scrollTarget) {
        runScrollTo(scrollTarget);
      }

      if (!scrollTarget) {
        queueMicrotask(() => {
          const target = triggerSource === 'inner' ? (dialog.querySelector<HTMLElement>('.caps .cap:nth-child(2)') ?? outerBtn) : outerBtn;
          target?.focus({ preventScroll: true });
        });
      }
    });

    window.addEventListener('popstate', () => {
      if (ignoreNextPopstate) {
        ignoreNextPopstate = false;
        const cb = afterHistoryBack;
        afterHistoryBack = null;
        cb?.();
        return;
      }
      if (dialog.open) {
        pushedHistory = false;
        closeFullscreen(true);
      }
    });

    window.addEventListener('lpb:demo-fs-request', (ev) => {
      const detail = (
        ev as CustomEvent<{
          action?: 'open' | 'close' | 'toggle';
          source?: 'outer' | 'inner';
          scrollTo?: string;
        }>
      ).detail;
      const action = detail?.action;
      const src = detail?.source ?? 'inner';
      if (action === 'open') {
        openFullscreen(src);
      } else if (action === 'close') {
        if (detail?.scrollTo) pendingScrollTo = detail.scrollTo;
        if (dialog.open) {
          closeFullscreen(false);
        } else if (pendingScrollTo) {
          const target = pendingScrollTo;
          pendingScrollTo = null;
          runScrollTo(target);
        }
      } else if (action === 'toggle') {
        if (dialog.open) closeFullscreen(false);
        else openFullscreen(src);
      }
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
