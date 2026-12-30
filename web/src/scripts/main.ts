import { get } from 'svelte/store';
import { direct } from '~/lib/director';
import { activeSampleId } from '~/lib/frames';
import { active, nav } from '~/lib/progress';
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

function syncLangLinks() {
  const links = document.querySelectorAll<HTMLAnchorElement>('a[data-lang-switch]');
  if (!links.length) return;
  const qs = window.location.search;
  const mode = document.querySelector<HTMLAnchorElement>('[data-reading-switch]');
  if (mode && !matchMedia('(prefers-reduced-motion: reduce)').matches) {
    const url = new URL(location.href);
    const reading = url.searchParams.get('motion') === 'reduce';
    if (reading) url.searchParams.delete('motion');
    else url.searchParams.set('motion', 'reduce');
    url.hash = '';
    mode.href = url.href;
    mode.hidden = false;
    const en = document.documentElement.lang === 'en';
    mode.textContent = reading ? (en ? 'Play story' : '电影模式') : en ? 'Read' : '阅读模式';
  }
  const cur = get(active);
  const hash = cur && cur !== 'prologue' ? `#${cur}` : '';
  links.forEach((a) => {
    if (!a.dataset.baseHref) {
      a.dataset.baseHref = (a.getAttribute('href') ?? '/').split(/[?#]/)[0] || '/';
    }
    a.href = `${a.dataset.baseHref}${qs}${hash}`;
  });
}

function boot() {
  if ('scrollRestoration' in history) {
    history.scrollRestoration = 'manual';
  }
  // The film always starts at the opening shot unless a chapter is linked directly.
  if (!location.hash && !document.documentElement.dataset.destination) window.scrollTo(0, 0);
  direct(scenes);

  active.subscribe(syncLangLinks);
  activeSampleId.subscribe(() => {
    // Run after setActiveSample's history.replaceState updates location.search
    queueMicrotask(syncLangLinks);
  });
  syncLangLinks();

  // Keep sample and chapter when switching languages.
  document.addEventListener('click', (e) => {
    const langLink = (e.target as HTMLElement).closest<HTMLAnchorElement>('a[data-lang-switch]');
    if (langLink) {
      syncLangLinks();
      return;
    }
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
