<script lang="ts">
import { active, layout, nav, scroll, ui } from '~/lib/progress';

interface Props {
  lang?: 'zh' | 'en';
  seq?: string;
  frames?: number;
}
let { lang = 'zh', seq: _seq = '', frames: _frames = 0 }: Props = $props();

let trackEl = $state<HTMLDivElement | null>(null);
let dragging = $state(false);
let scrubHoverId = $state('');

let pointerState: {
  id: number;
  startX: number;
  targetId: string | null;
  scrubbed: boolean;
} | null = null;
let lastPointerHandledAt = 0;

const max = $derived(Math.max(1, $scroll.max));
const head = $derived(Math.min(100, Math.max(0, ($scroll.y / max) * 100)));
const clips = $derived(
  $layout.map((c) => {
    const span = Math.max(1, c.end - c.start);
    const fill = $scroll.y <= c.start ? 0 : $scroll.y >= c.end ? 100 : (($scroll.y - c.start) / span) * 100;
    const widthPct = (span / max) * 100;
    return {
      ...c,
      left: (c.start / max) * 100,
      width: widthPct,
      compact: widthPct < 6.4,
      fill,
    };
  }),
);
const current = $derived(clips.find((c) => c.id === $active));
const time = $derived(() => {
  const cs = Math.round((head / 100) * 12000); // whole film reads as a two-minute reel (00:00.00 .. 02:00.00)
  const m = Math.floor(cs / 6000);
  const sec = ((cs % 6000) / 100).toFixed(2).padStart(5, '0');
  return `${String(m).padStart(2, '0')}:${sec}`;
});

function ratioAt(clientX: number) {
  if (!trackEl) return 0;
  const r = trackEl.getBoundingClientRect();
  if (r.width <= 0) return 0;
  return Math.min(1, Math.max(0, (clientX - r.left) / r.width));
}

function clipIdAtRatio(ratio: number): string | null {
  const y = ratio * max;
  let picked = clips[0]?.id ?? null;
  for (const c of clips) {
    if (y >= c.start - 1) picked = c.id;
  }
  return picked;
}

function onTrackPointerDown(e: PointerEvent) {
  if (e.pointerType === 'mouse' && e.button !== 0) return;
  const btn = (e.target as HTMLElement).closest<HTMLElement>('[data-clip-id]');
  const ratio = ratioAt(e.clientX);
  const targetId = btn?.dataset.clipId ?? clipIdAtRatio(ratio);
  pointerState = { id: e.pointerId, startX: e.clientX, targetId, scrubbed: false };
  trackEl?.setPointerCapture(e.pointerId);
}

function onTrackPointerMove(e: PointerEvent) {
  if (!pointerState || e.pointerId !== pointerState.id) return;
  if (e.pointerType === 'mouse' && e.buttons === 0) {
    endPointer(e, false);
    return;
  }
  if (!pointerState.scrubbed && Math.abs(e.clientX - pointerState.startX) > 4) {
    pointerState.scrubbed = true;
    dragging = true;
  }
  if (pointerState.scrubbed) {
    e.preventDefault();
    const ratio = ratioAt(e.clientX);
    scrubHoverId = clipIdAtRatio(ratio) ?? '';
    nav.scrollTo(ratio * max, true);
  }
}

function endPointer(e: PointerEvent, commitClick: boolean) {
  if (!pointerState || e.pointerId !== pointerState.id) return;
  const { scrubbed, targetId } = pointerState;
  if (trackEl?.hasPointerCapture(e.pointerId)) {
    trackEl.releasePointerCapture(e.pointerId);
  }
  pointerState = null;
  dragging = false;
  scrubHoverId = '';
  lastPointerHandledAt = performance.now();
  if (commitClick && !scrubbed) {
    if (targetId) nav.scrollTo(`#${targetId}`);
    else nav.scrollTo(ratioAt(e.clientX) * max);
  }
}

function onClipClick(id: string) {
  // Keyboard Enter/Space or synthetic DOM .click() (where pointerup did not just handle it)
  if (performance.now() - lastPointerHandledAt > 80) {
    nav.scrollTo(`#${id}`);
  }
}
</script>

<div
  class={['tl', { on: $ui.timeline, thin: $ui.immersive, dragging }]}
  aria-label={lang === 'en' ? 'Chapter timeline' : '章节时间轴'}
>
  <div class="meta">
    <span class="tc mono">{time()}</span>
    <span class="name">{current?.label ?? ''}</span>
  </div>
  <!-- svelte-ignore a11y_no_static_element_interactions -->
  <div
    class="track"
    bind:this={trackEl}
    onpointerdown={onTrackPointerDown}
    onpointermove={onTrackPointerMove}
    onpointerup={(e) => endPointer(e, true)}
    onpointercancel={(e) => endPointer(e, false)}
    onlostpointercapture={(e) => endPointer(e, false)}
  >
    {#each clips as c (c.id)}
      {@const isCurrent = c.id === $active}
      {@const isDone = !isCurrent && c.fill >= 99.5}
      <button
        type="button"
        class={['clip', { active: isCurrent, done: isDone, compact: c.compact, scrubbing: scrubHoverId === c.id }]}
        data-clip-id={c.id}
        style:left="{c.left}%"
        style:width="calc({c.width}% - 3px)"
        aria-label={c.label}
        aria-current={isCurrent ? 'step' : undefined}
        onclick={() => onClipClick(c.id)}
      >
        <span class="clip-box">
          <span class="clip-fill" style:width="{c.fill}%"></span>
          <span class="clip-label">{c.label}</span>
        </span>
        <span class="clip-tip" aria-hidden="true">{c.label}</span>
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
    bottom: 16px;
    z-index: 84;
    width: min(1020px, calc(100% - 32px));
    display: grid;
    grid-template-columns: 104px minmax(0, 1fr);
    align-items: center;
    gap: 14px;
    padding: 8px 12px 8px 15px;
    border-radius: 14px;
    background: rgb(14 14 18 / 0.78);
    backdrop-filter: blur(20px) saturate(1.4);
    box-shadow:
      inset 0 0 0 1px rgb(255 255 255 / 0.1),
      0 20px 60px -20px rgb(0 0 0 / 0.72);
    color: var(--fg-hi);
    opacity: 0;
    transform: translate(-50%, 24px);
    pointer-events: none;
    transition:
      opacity 0.55s var(--ease-out),
      transform 0.55s var(--ease-out);
  }
  .tl.on {
    opacity: 1;
    transform: translate(-50%, 0);
    pointer-events: auto;
  }
  .tl.thin {
    opacity: 0.38;
    transform: translate(-50%, 26px) scale(0.94);
  }
  .tl.thin:hover,
  .tl.dragging {
    opacity: 1;
    transform: translate(-50%, 0) scale(1);
  }
  :global(html.light-scene) .tl {
    background: rgb(18 18 23 / 0.9);
  }
  .meta {
    display: flex;
    flex-direction: column;
    gap: 2px;
    min-width: 0;
  }
  .tc {
    font-size: 12.5px;
    font-variant-numeric: tabular-nums;
    color: var(--fg-hi);
  }
  .name {
    font-size: 12px;
    font-weight: 500;
    color: #ff8f7d;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }
  .track {
    position: relative;
    height: 30px;
    touch-action: none;
    user-select: none;
    cursor: pointer;
  }
  .tl.dragging .track,
  .tl.dragging .clip {
    cursor: ew-resize;
  }
  .clip {
    position: absolute;
    top: 0;
    height: 30px;
    border: 0;
    padding: 0;
    border-radius: 7px;
    background: transparent;
    color: inherit;
    font: inherit;
    cursor: pointer;
    overflow: visible;
  }
  .clip-box {
    position: relative;
    display: flex;
    align-items: center;
    justify-content: center;
    width: 100%;
    height: 100%;
    padding: 0 5px;
    box-sizing: border-box;
    border-radius: 7px;
    overflow: hidden;
    background: rgb(255 255 255 / 0.055);
    box-shadow: inset 0 0 0 1px rgb(255 255 255 / 0.09);
    transition:
      background-color 0.22s,
      box-shadow 0.22s;
  }
  .clip.done .clip-box {
    background: rgb(255 255 255 / 0.085);
    box-shadow: inset 0 0 0 1px rgb(255 255 255 / 0.13);
  }
  .clip:hover .clip-box {
    background: rgb(255 255 255 / 0.12);
    box-shadow: inset 0 0 0 1px rgb(255 255 255 / 0.24);
  }
  .clip.active .clip-box {
    background: rgb(255 255 255 / 0.1);
    box-shadow:
      inset 0 0 0 1.5px var(--live),
      0 0 14px -4px var(--live-glow);
  }
  .clip-fill {
    position: absolute;
    left: 0;
    top: 0;
    bottom: 0;
    background: rgb(255 255 255 / 0.07);
    pointer-events: none;
  }
  .clip.active .clip-fill {
    background: linear-gradient(90deg, rgb(236 78 53 / 0.36), rgb(236 78 53 / 0.2));
  }
  .clip-label {
    position: relative;
    z-index: 1;
    max-width: 100%;
    font-size: 11px;
    font-weight: 500;
    line-height: 1;
    letter-spacing: -0.01em;
    color: rgb(255 255 255 / 0.68);
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
    pointer-events: none;
    transition: color 0.2s;
  }
  .clip.done .clip-label {
    color: rgb(255 255 255 / 0.8);
  }
  .clip:hover .clip-label,
  .clip.active .clip-label {
    color: #fff;
  }
  .clip.active .clip-label {
    font-weight: 600;
  }
  .clip-tip {
    position: absolute;
    left: 50%;
    bottom: calc(100% + 9px);
    transform: translate(-50%, 4px);
    padding: 4px 9px;
    border-radius: 6px;
    background: rgb(20 20 25 / 0.95);
    box-shadow:
      inset 0 0 0 1px rgb(255 255 255 / 0.16),
      0 8px 20px -6px rgb(0 0 0 / 0.7);
    font-size: 11px;
    font-weight: 600;
    line-height: 1.2;
    color: #fff;
    white-space: nowrap;
    opacity: 0;
    pointer-events: none;
    transition:
      opacity 0.16s,
      transform 0.16s;
  }
  .clip.compact:hover .clip-tip,
  .clip:focus-visible .clip-tip,
  .clip.scrubbing .clip-tip {
    opacity: 1;
    transform: translate(-50%, 0);
  }
  .clip:focus-visible {
    outline: 2px solid var(--live);
    outline-offset: 2px;
  }
  .head {
    position: absolute;
    top: -7px;
    bottom: -5px;
    width: 2px;
    margin-left: -1px;
    background: #fff;
    border-radius: 2px;
    pointer-events: none;
    box-shadow: 0 0 12px rgb(255 255 255 / 0.6);
    z-index: 3;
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
  @media (max-width: 960px) {
    .clip.compact .clip-label {
      display: none;
    }
    .clip:hover .clip-tip {
      opacity: 1;
      transform: translate(-50%, 0);
    }
  }
  @media (max-width: 767px) {
    .tl {
      grid-template-columns: minmax(0, 1fr);
      bottom: 10px;
      width: calc(100% - 20px);
      padding: 7px 10px;
    }
    .meta {
      display: none;
    }
    .track,
    .clip {
      height: 20px;
    }
    .clip-label {
      display: none;
    }
    .clip.active .clip-tip,
    .clip.scrubbing .clip-tip {
      opacity: 1;
      transform: translate(-50%, 0);
    }
  }
</style>
