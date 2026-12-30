import type { SceneDef } from '~/lib/director';
import { nav } from '~/lib/progress';

type FsWin = Window & {
  __lpbDemoFs?: boolean;
  __lpbConsumeEscape?: () => boolean;
};

export const tryIt: SceneDef = {
  id: 'try',
  length: 0,
  bg: '#f5f5f7',
  init(root) {
    const dialog = root.querySelector<HTMLDialogElement>('dialog.fs-dialog')!;
    const outerBtn = root.querySelector<HTMLButtonElement>('.fs-open');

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

      window.dispatchEvent(new Event('lpb:remember'));
      emitState(true);
      dialog.removeAttribute('role');
      dialog.showModal();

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

      nav.start();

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
      if (history.state?.lpbDemoFs && !dialog.open) {
        openFullscreen();
        pushedHistory = true;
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
};
