import { writable } from 'svelte/store';

export interface ClipLayout {
  id: string;
  label: string;
  start: number; // scroll px
  end: number;
}

/** Scene layout on the page scroll axis, published by the director after every refresh. */
export const layout = writable<ClipLayout[]>([]);
/** Current scroll position (px) and page max scroll. */
export const scroll = writable({ y: 0, max: 1 });
/** Id of the scene that currently owns the viewport. */
export const active = writable('');
/** Global UI flags. */
export const ui = writable({ timeline: false, immersive: false, introDone: false });

type Nav = {
  scrollTo: (target: string | number, immediate?: boolean) => void;
  stop: () => void;
  start: () => void;
  finishIntro: () => void;
};
const noop = () => {};
export const nav: Nav = { scrollTo: noop, stop: noop, start: noop, finishIntro: noop };

const lb = { prologue: 1, finale: 0, credits: 0 };
/** Single source of truth for cinema letterbox bars (--lb), preventing competing scene tweens from sticking. */
export function setLetterbox(owner: keyof typeof lb, value: number) {
  const v = Math.max(0, Math.min(1, value));
  if (lb[owner] === v) return;
  lb[owner] = v;
  if (typeof document !== 'undefined' && !document.documentElement.hasAttribute('data-calm')) {
    document.documentElement.style.setProperty('--lb', String(Math.max(lb.prologue, lb.finale, lb.credits)));
  }
}
