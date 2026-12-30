import type { SceneDef } from '~/lib/director';
import { clamp, ease, lerp, range } from '~/lib/motion';
import { nav } from '~/lib/progress';

const CASE_ANCHORS = ['#repair@0.17', '#repair@0.50', '#repair@0.81'] as const;

let setDivider: ((x: number) => void) | null = null;
let syncBadges: (() => void) | null = null;
let currentSegment = 0;
let manualSegment: number | null = null;

function applyCase(root: HTMLElement, k: number) {
  const changed = currentSegment !== k;
  currentSegment = k;
  const panes = root.querySelectorAll<HTMLElement>('.pane');
  panes.forEach((pane, i) => {
    pane.classList.toggle('on', i === k);
  });
  const cards = root.querySelectorAll<HTMLButtonElement>('.card');
  cards.forEach((c, i) => {
    const active = i === k;
    c.classList.toggle('on', active);
    c.setAttribute('aria-pressed', String(active));
  });
  if (changed) syncBadges?.();
}

export const repair: SceneDef = {
  id: 'repair',
  length: 300,
  anchor: 0.17,
  bg: '#120b09',
  init(root, ctx) {
    const cmp = root.querySelector<HTMLElement>('.cmp')!;
    const divider = root.querySelector<HTMLElement>('.divider')!;
    const tlTag = root.querySelector<HTMLElement>('.tag.tl');
    const trTag = root.querySelector<HTMLElement>('.tag.tr');
    const diags = root.querySelectorAll<HTMLElement>('.diag');
    let lastV = 68;

    const updateBadgeVisibility = (v: number) => {
      const cmpW = cmp.clientWidth || 500;
      const splitPx = (v / 100) * cmpW;
      const mobile = window.innerWidth < 768;
      const pad = mobile ? 10 : 14;
      const margin = mobile ? 14 : 16;
      const activeDiag = root.querySelector<HTMLElement>('.pane.on .diag') ?? diags[0];
      const diagW = activeDiag?.offsetWidth || 195;
      const tlW = tlTag?.offsetWidth || 68;
      const trW = trTag?.offsetWidth || 68;

      const hideDiag = splitPx < pad + diagW + margin;
      const hideTl = splitPx < pad + tlW + margin;
      const hideTr = cmpW - splitPx < pad + trW + margin;

      diags.forEach((d) => {
        d.classList.toggle('hide', hideDiag);
      });
      tlTag?.classList.toggle('hide', hideTl);
      trTag?.classList.toggle('hide', hideTr);
    };

    const set = (x: number) => {
      const v = clamp(x, 0, 100);
      lastV = v;
      cmp.style.setProperty('--x', `${v.toFixed(2)}%`);
      divider.setAttribute('aria-valuenow', String(Math.round(v)));
      updateBadgeVisibility(v);
    };
    setDivider = set;
    syncBadges = () => updateBadgeVisibility(lastV);
    new ResizeObserver(() => updateBadgeVisibility(lastV)).observe(cmp);
    set(68);

    let drag = false;
    const fromEvent = (e: PointerEvent) => {
      const r = cmp.getBoundingClientRect();
      if (r.width <= 0) return;
      manualSegment = currentSegment;
      set(((e.clientX - r.left) / r.width) * 100);
    };
    cmp.addEventListener('pointerdown', (e) => {
      drag = true;
      cmp.setPointerCapture(e.pointerId);
      fromEvent(e);
    });
    cmp.addEventListener('pointermove', (e) => drag && fromEvent(e));
    cmp.addEventListener('pointerup', () => {
      drag = false;
    });
    cmp.addEventListener('pointercancel', () => {
      drag = false;
    });
    divider.addEventListener('keydown', (e) => {
      const cur = Number.parseFloat(cmp.style.getPropertyValue('--x')) || 68;
      if (e.key === 'ArrowLeft' || e.key === 'ArrowRight') {
        e.preventDefault();
        manualSegment = currentSegment;
        set(cur + (e.key === 'ArrowLeft' ? -5 : 5));
      }
    });

    root.querySelectorAll<HTMLButtonElement>('.card').forEach((card, i) => {
      card.addEventListener('click', () => {
        manualSegment = null;
        if (ctx.calm) {
          applyCase(root, i);
          set(68);
        } else {
          const target = CASE_ANCHORS[i];
          if (target) nav.scrollTo(target);
        }
      });
    });
  },
  build(tl, root) {
    const q = (s: string) => root.querySelector<HTMLElement>(s)!;
    tl.fromTo(q('.head'), { opacity: 0.3, y: 20 }, { opacity: 1, y: 0, duration: 0.045, ease: 'power2.out' }, 0)
      .fromTo(q('.cmp'), { opacity: 0.3, scale: 0.96 }, { opacity: 1, scale: 1, duration: 0.05, ease: 'power2.out' }, 0)
      .fromTo(q('.cards'), { opacity: 0.3, y: 20 }, { opacity: 1, y: 0, duration: 0.045, ease: 'power2.out' }, 0.01);
  },
  progress(p, root, ctx) {
    if (ctx.calm) {
      applyCase(root, 0);
      setDivider?.(68);
      return;
    }
    const k = p < 0.38 ? 0 : p < 0.7 ? 1 : 2;
    // Release manual drag protection only when crossing into another diagnosis card or leaving #repair
    if (p <= 0.01 || p >= 0.99 || (manualSegment !== null && manualSegment !== k)) {
      manualSegment = null;
    }
    applyCase(root, k);

    if (manualSegment === null && setDivider) {
      const sweep =
        k === 0 ? ease.inOut(range(p, 0.06, 0.33)) : k === 1 ? ease.inOut(range(p, 0.4, 0.65)) : ease.inOut(range(p, 0.71, 0.96));
      setDivider(lerp(88, 14, sweep));
    }
  },
};
