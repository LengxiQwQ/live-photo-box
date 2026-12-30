import type { SceneDef } from '~/lib/director';
import { range } from '~/lib/motion';
import { mountMinis } from './broken';

export const finale: SceneDef = {
  id: 'finale',
  length: 240,
  bg: '#04060d',
  init(root) {
    mountMinis(root);
    root.querySelector<HTMLButtonElement>('.copy-btn')?.addEventListener('click', async (e) => {
      const btn = e.currentTarget as HTMLButtonElement;
      try {
        await navigator.clipboard.writeText(btn.dataset.text ?? '');
        btn.textContent = root.dataset.copied ?? 'Copied';
        btn.classList.add('ok');
        setTimeout(() => {
          btn.textContent = root.dataset.copy ?? 'Copy';
          btn.classList.remove('ok');
        }, 1800);
      } catch {
        /* clipboard denied: the command stays visible to select by hand */
      }
    });
  },
  build(tl, root) {
    const q = (s: string) => root.querySelector<HTMLElement>(s)!;
    tl.fromTo(
      root.querySelectorAll('.d'),
      { opacity: 0, y: 80 },
      { opacity: 1, y: 0, duration: 0.18, stagger: 0.04, ease: 'power3.out' },
      0,
    )
      .fromTo(q('.h'), { opacity: 0, y: 40 }, { opacity: 1, y: 0, duration: 0.1 }, 0.16)
      .fromTo(q('.copy .lede'), { opacity: 0 }, { opacity: 1, duration: 0.08 }, 0.22)
      .fromTo(root.querySelectorAll('.dl, .winget, .ver'), { opacity: 0, y: 24 }, { opacity: 1, y: 0, duration: 0.08, stagger: 0.03 }, 0.26)
      .fromTo(q('.devices'), { scale: 1 }, { scale: 1.06, duration: 0.6 }, 0.4)
      .fromTo(document.documentElement, { '--lb': 0 }, { '--lb': 0.55, duration: 0.3, immediateRender: false }, 0.7);
  },
};

export const credits: SceneDef = {
  id: 'credits',
  length: 0,
  bg: '#000000',
  build(tl, root) {
    const roll = root.querySelector<HTMLElement>('.roll')!;
    tl.to({}, { duration: 1 }, 0)
      .fromTo(roll, { y: 0 }, { y: () => -(roll.offsetHeight + window.innerHeight), duration: 0.8 }, 0)
      .fromTo(document.documentElement, { '--lb': 0.55 }, { '--lb': 1, duration: 0.2, immediateRender: false }, 0)
      .fromTo(root.querySelector('.fin'), { opacity: 0, scale: 0.9 }, { opacity: 1, scale: 1, duration: 0.08 }, 0.8);
  },
  progress(p, root) {
    // the sixteen dots go out one by one, leaving the last red light
    const dots = root.querySelectorAll<SVGCircleElement>('.dot');
    const k = range(p, 0.86, 0.99) * (dots.length - 1);
    dots.forEach((d, i) => {
      d.style.opacity = i < k ? '0.08' : '1';
    });
  },
};
