<script lang="ts">
import { activeSample } from '~/lib/frames';
import { active, layout, nav, scroll, ui } from '~/lib/progress';

interface Props {
  /** Base URL of the hero frame sequence (960w) and its frame count, for clip thumbnails. */
  seq?: string;
  frames?: number;
}
let { seq = '', frames = 0 }: Props = $props();

const curSeq = $derived.by(() => {
  const s = $activeSample?.seq;
  if (s) {
    const lo = Math.min(...s.widths);
    return { base: `${s.path}/${lo}`, count: s.frames };
  }
  return { base: seq, count: frames };
});

const max = $derived(Math.max(1, $scroll.max));
const head = $derived(Math.min(100, Math.max(0, ($scroll.y / max) * 100)));
const clips = $derived(
  $layout.map((c, i, all) => ({
    ...c,
    left: (c.start / max) * 100,
    width: (Math.max(1, c.end - c.start) / max) * 100,
    thumb:
      curSeq.base && curSeq.count
        ? `${curSeq.base}/f${String(Math.round((i / Math.max(1, all.length - 1)) * (curSeq.count - 1)) + 1).padStart(4, '0')}.webp`
        : '',
  })),
);
const current = $derived(clips.find((c) => c.id === $active));
const time = $derived(() => {
  const cs = Math.round((head / 100) * 12000); // the whole film reads as a two-minute reel (00:00.00 .. 02:00.00)
  const m = Math.floor(cs / 6000);
  const sec = ((cs % 6000) / 100).toFixed(2).padStart(5, '0');
  return `${String(m).padStart(2, '0')}:${sec}`;
});

function go(start: number) {
  nav.scrollTo(start + 4);
}
</script>

<div class={['tl', { on: $ui.timeline, thin: $ui.immersive }]} aria-label="Film timeline">
  <div class="meta">
    <span class="tc mono">{time()}</span>
    <span class="name">{current?.label ?? ''}</span>
  </div>
  <div class="track">
    {#each clips as c (c.id)}
      <button
        class={['clip', { active: c.id === $active }]}
        style:left="{c.left}%"
        style:width="calc({c.width}% - 3px)"
        style:background-image={c.thumb ? `url(${c.thumb})` : undefined}
        aria-label={c.label}
        onclick={() => go(c.start)}
      >
        <span>{c.label}</span>
      </button>
    {/each}
    <div class="head" style:left="{head}%">
      <svg class="star" viewBox="0 0 20 20" aria-hidden="true"
        ><path d="M10 1.8l2.5 5.2 5.7.8-4.1 4 1 5.6L10 14.7l-5.1 2.7 1-5.6-4.1-4 5.7-.8z" /></svg
      >
    </div>
  </div>
</div>

<style>
  .tl {
    position: fixed;
    left: 50%;
    bottom: 18px;
    z-index: 84;
    width: min(980px, calc(100% - 32px));
    display: grid;
    grid-template-columns: 112px minmax(0, 1fr);
    align-items: center;
    gap: 14px;
    padding: 8px 12px 8px 16px;
    border-radius: 14px;
    background: rgb(18 18 22 / 0.66);
    backdrop-filter: blur(18px) saturate(1.4);
    box-shadow:
      inset 0 0 0 1px rgb(255 255 255 / 0.08),
      0 20px 60px -20px rgb(0 0 0 / 0.6);
    color: var(--fg-hi);
    opacity: 0;
    transform: translate(-50%, 24px);
    pointer-events: none;
    transition:
      opacity 0.6s var(--ease-out),
      transform 0.6s var(--ease-out);
  }
  .tl.on {
    opacity: 1;
    transform: translate(-50%, 0);
    pointer-events: auto;
  }
  .tl.thin {
    opacity: 0.35;
    transform: translate(-50%, 30px) scale(0.9);
  }
  .tl.thin:hover {
    opacity: 1;
    transform: translate(-50%, 0);
  }
  .meta {
    display: flex;
    flex-direction: column;
    gap: 2px;
    min-width: 0;
  }
  .tc {
    font-size: 13px;
    font-variant-numeric: tabular-nums;
    color: var(--fg-hi);
  }
  .name {
    font-size: 12px;
    color: var(--fg-mid);
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }
  .track {
    position: relative;
    height: 30px;
  }
  .clip {
    position: absolute;
    top: 0;
    height: 30px;
    border: 0;
    padding: 0;
    border-radius: 6px;
    background-color: #2a2a30;
    background-size: auto 100%;
    background-repeat: repeat-x;
    cursor: pointer;
    overflow: hidden;
    opacity: 0.55;
    filter: saturate(0.6);
    transition:
      opacity 0.3s,
      filter 0.3s,
      box-shadow 0.3s;
  }
  .clip span {
    position: absolute;
    inset: auto 0 0 0;
    padding: 0 6px;
    font-size: 11px;
    line-height: 16px;
    text-align: left;
    color: #fff;
    background: linear-gradient(to top, rgb(0 0 0 / 0.7), transparent);
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
    opacity: 0;
    transition: opacity 0.2s;
  }
  .clip:hover,
  .clip.active {
    opacity: 1;
    filter: none;
  }
  .clip:hover span,
  .clip.active span {
    opacity: 1;
  }
  .clip.active {
    box-shadow:
      inset 0 0 0 2px #fff,
      0 0 0 1px rgb(0 0 0 / 0.4);
  }
  .clip:focus-visible {
    outline: 2px solid var(--live);
    outline-offset: 2px;
  }
  .head {
    position: absolute;
    top: -8px;
    bottom: -6px;
    width: 2px;
    margin-left: -1px;
    background: #fff;
    border-radius: 2px;
    pointer-events: none;
    box-shadow: 0 0 12px rgb(255 255 255 / 0.5);
  }
  .star {
    position: absolute;
    top: -11px;
    left: 50%;
    width: 14px;
    height: 14px;
    transform: translateX(-50%);
    fill: var(--live);
    filter: drop-shadow(0 0 6px var(--live-glow));
  }
  @media (max-width: 767px) {
    .tl {
      grid-template-columns: minmax(0, 1fr);
      bottom: 10px;
      padding: 6px 10px;
    }
    .meta {
      display: none;
    }
    .track {
      height: 18px;
    }
    .clip {
      height: 18px;
    }
  }
</style>
