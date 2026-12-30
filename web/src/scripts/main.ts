import { direct } from '~/lib/director';
import { nav } from '~/lib/progress';
import { anatomy } from '~/scenes/anatomy';
import { batch } from '~/scenes/batch';
import { broken } from '~/scenes/broken';
import { cli } from '~/scenes/cli';
import { fidelity } from '~/scenes/fidelity';
import { credits, finale } from '~/scenes/finale';
import { frame } from '~/scenes/frame';
import { neutral } from '~/scenes/neutral';
import { prologue } from '~/scenes/prologue';
import { repair } from '~/scenes/repair';
import { tryIt } from '~/scenes/try';

const scenes = [prologue, broken, anatomy, neutral, tryIt, frame, batch, repair, fidelity, cli, finale, credits];

function boot() {
  // The film always starts at the opening shot unless a chapter is linked directly.
  if (!location.hash) window.scrollTo(0, 0);
  direct(scenes);
  // In-page links glide through the film instead of jumping.
  document.addEventListener('click', (e) => {
    const a = (e.target as HTMLElement).closest<HTMLAnchorElement>('a[data-scroll]');
    if (!a) return;
    const id = a.getAttribute('href');
    if (!id?.startsWith('#')) return;
    e.preventDefault();
    nav.scrollTo(id);
  });
}

if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', boot, { once: true });
else boot();
