import type { SceneDef } from '~/lib/director';
import { clamp } from '~/lib/motion';

let syncBadges: (() => void) | null = null;
let currentSegment = 0;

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
  length: 0,
  anchor: 0.17,
  bg: '#f3ede3',
  init(root) {
    const cmp = root.querySelector<HTMLElement>('.cmp')!;
    const divider = root.querySelector<HTMLElement>('.divider')!;
    const tlTag = root.querySelector<HTMLElement>('.tag.tl');
    const trTag = root.querySelector<HTMLElement>('.tag.tr');
    const diags = root.querySelectorAll<HTMLElement>('.diag');
    const initial = Number(divider.getAttribute('aria-valuenow') ?? 50);
    let lastV = initial;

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

    syncBadges = () => updateBadgeVisibility(lastV);
    new ResizeObserver(() => updateBadgeVisibility(lastV)).observe(cmp);
    set(initial);

    let drag = false;
    const fromEvent = (e: PointerEvent) => {
      const r = cmp.getBoundingClientRect();
      if (r.width <= 0) return;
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
      const cur = lastV;
      const positions: Record<string, number> = {
        Home: 0,
        End: 100,
        ArrowLeft: cur - 5,
        ArrowDown: cur - 5,
        ArrowRight: cur + 5,
        ArrowUp: cur + 5,
      };
      if (!Object.hasOwn(positions, e.key)) return;
      e.preventDefault();
      set(positions[e.key]);
    });

    root.querySelectorAll<HTMLButtonElement>('.card').forEach((card, i) => {
      card.addEventListener('click', () => {
        applyCase(root, i);
        set(initial);
      });
    });
  },
};
