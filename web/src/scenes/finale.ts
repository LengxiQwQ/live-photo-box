import type { SceneDef } from '~/lib/director';
import { range } from '~/lib/motion';
import { mountMinis } from './broken';

export const finale: SceneDef = {
  id: 'finale',
  length: 0,
  anchor: 0.65,
  bg: '#263242',
  init(root) {
    mountMinis(root);
    root.querySelector<HTMLButtonElement>('.copy-btn')?.addEventListener('click', async (e) => {
      const btn = e.currentTarget as HTMLButtonElement;
      const text = btn.dataset.text ?? '';
      let copied = false;
      if (navigator.clipboard?.writeText) {
        try {
          await navigator.clipboard.writeText(text);
          copied = true;
        } catch {
          copied = false;
        }
      }
      if (copied) {
        btn.textContent = root.dataset.copied ?? 'Copied';
        btn.classList.add('ok');
        setTimeout(() => {
          btn.textContent = root.dataset.copy ?? 'Copy';
          btn.classList.remove('ok');
        }, 1800);
      } else {
        const codeEl = root.querySelector<HTMLElement>('.winget code');
        if (codeEl && window.getSelection) {
          const sel = window.getSelection();
          const r = document.createRange();
          r.selectNodeContents(codeEl);
          sel?.removeAllRanges();
          sel?.addRange(r);
          btn.textContent = document.documentElement.lang.startsWith('en') ? 'Copy selection' : '请手动复制';
          setTimeout(() => {
            btn.textContent = root.dataset.copy ?? 'Copy';
          }, 3500);
        }
      }
    });
  },
};

export const credits: SceneDef = {
  id: 'credits',
  length: 0,
  anchor: 0.35,
  bg: '#000000',
  build(tl, root) {
    const roll = root.querySelector<HTMLElement>('.roll')!;
    tl.to({}, { duration: 1 }, 0)
      .fromTo(roll, { y: 0 }, { y: () => -(roll.offsetHeight + window.innerHeight * 0.82), duration: 0.68 }, 0)
      .fromTo(root.querySelector('.fin'), { opacity: 0 }, { opacity: 1, duration: 0.06 }, 0.64)
      .fromTo(root.querySelectorAll('.fin-title, .end'), { opacity: 0, y: 16 }, { opacity: 1, y: 0, duration: 0.1, stagger: 0.03 }, 0.85);
  },
  progress(p, root) {
    // Bloom cleanly outward from a single centered recording dot into the complete Live Photo Box icon.
    const easeOut = (x: number) => 1 - (1 - x) ** 3;
    const bloom = easeOut(range(p, 0.69, 0.86));
    const ringP = easeOut(range(p, 0.75, 0.9));
    const camP = easeOut(range(p, 0.8, 0.93));

    const seed = root.querySelector<SVGCircleElement>('.fin-seed');
    if (seed) {
      const sOp = p < 0.7 ? range(p, 0.64, 0.69) : Math.max(0, 1 - range(p, 0.7, 0.76));
      seed.style.opacity = String(sOp);
      seed.setAttribute('r', (8.45 * (0.55 + 0.45 * range(p, 0.64, 0.7))).toFixed(2));
    }

    const dots = root.querySelectorAll<SVGCircleElement>('.fin-dots .dot');
    dots.forEach((d) => {
      const a = Number(d.dataset.a ?? 0);
      const r = bloom * 76;
      const twist = (1 - bloom) * -1.1;
      d.setAttribute('cx', (Math.cos(a + twist) * r).toFixed(2));
      d.setAttribute('cy', (Math.sin(a + twist) * r).toFixed(2));
      d.style.opacity = String(Math.min(1, bloom * 1.8));
    });

    const ring = root.querySelector<SVGCircleElement>('.fin-ring');
    if (ring) {
      ring.style.strokeDashoffset = String((1 - ringP).toFixed(4));
      ring.style.opacity = String(Math.min(1, ringP * 2.5));
    }

    const cam = root.querySelector<SVGGElement>('.fin-cam');
    if (cam) {
      const sc = 0.76 + 0.24 * camP;
      cam.style.opacity = String(camP);
      cam.setAttribute('transform', `scale(${sc.toFixed(4)})`);
    }
  },
};
