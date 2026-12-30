<script lang="ts">
import { onMount } from 'svelte';
import { useDemo } from '../../state.svelte';

let { host }: { host: HTMLElement | undefined } = $props();

const demo = useDemo();
const t = demo.t;
const KEY = 'lpb-demo-coach-v1';

const steps = [
  { anchor: 'playhead', key: 'Demo_Coach1', place: 'above' as const },
  { anchor: 'compare', key: 'Demo_Coach2', place: 'below' as const },
  { anchor: 'cover', key: 'Demo_Coach3', place: 'above' as const },
];

let step = $state(0);
let visible = $state(false);
let pos = $state<{ x: number; y: number } | null>(null);
let timerId: ReturnType<typeof setInterval> | undefined;

onMount(() => {
  try {
    visible = sessionStorage.getItem(KEY) !== '1';
  } catch {
    visible = true;
  }
  if (!visible) return;
  timerId = setInterval(measure, 250);
  const delay = setTimeout(measure, 60);
  return () => {
    clearInterval(timerId);
    clearTimeout(delay);
  };
});

function measure() {
  if (!visible || !host) return;
  const el = host.querySelector<HTMLElement>(`[data-coach="${steps[step].anchor}"]`);
  if (!el) {
    pos = null;
    return;
  }
  const hr = host.getBoundingClientRect();
  const r = el.getBoundingClientRect();
  const x = r.left + r.width / 2 - hr.left;
  const y = steps[step].place === 'above' ? r.top - hr.top : r.bottom - hr.top;
  pos = { x: Math.min(hr.width - 150, Math.max(150, x)), y };
  arrowX = x - pos.x;
}
let arrowX = $state(0);

function finish() {
  visible = false;
  clearInterval(timerId);
  try {
    sessionStorage.setItem(KEY, '1');
  } catch {
    /* private mode */
  }
}

function next() {
  if (step < steps.length - 1) {
    step++;
    measure();
  } else finish();
}
</script>

{#if visible && pos}
  {@const st = steps[step]}
  <div class="coach {st.place}" style:transform="translate({pos.x}px, {pos.y}px)" role="dialog" aria-live="polite" aria-label={t(st.key)}>
    <div class="bubble">
      <span class="arrow" style:left="calc(50% + {arrowX}px)"></span>
      <div class="msg">{t(st.key)}</div>
      <div class="row">
        <span class="cnt">{step + 1} / {steps.length}</span>
        <button type="button" class="lnk" onclick={finish}>{t('Demo_Skip')}</button>
        <button type="button" class="btn sm primary" onclick={next}>{step < steps.length - 1 ? t('Demo_Next') : t('Demo_Done')}</button>
      </div>
    </div>
  </div>
{/if}

<style>
  .coach {
    position: absolute;
    left: 0;
    top: 0;
    z-index: 30;
    width: 0;
    height: 0;
    transition: transform 0.25s cubic-bezier(0.2, 0.8, 0.2, 1);
  }
  .bubble {
    position: absolute;
    left: -140px;
    width: 280px;
    padding: 12px 14px 10px;
    border-radius: 8px;
    background: var(--primary);
    color: var(--on-primary);
    box-shadow: var(--shadow-lg);
    animation: coach-in 0.25s ease-out;
  }
  .above .bubble {
    bottom: 12px;
  }
  .below .bubble {
    top: 12px;
  }
  .arrow {
    position: absolute;
    width: 12px;
    height: 12px;
    margin-left: -6px;
    background: var(--primary);
    transform: rotate(45deg);
  }
  .above .arrow {
    bottom: -5px;
  }
  .below .arrow {
    top: -5px;
  }
  .msg {
    position: relative;
    font-size: 13px;
    line-height: 1.5;
  }
  .row {
    position: relative;
    display: flex;
    align-items: center;
    gap: 10px;
    margin-top: 10px;
  }
  .cnt {
    flex: 1;
    font-size: 12px;
    opacity: 0.7;
  }
  .lnk {
    border: 0;
    background: none;
    color: inherit;
    opacity: 0.75;
    font-size: 12.5px;
    cursor: pointer;
  }
  .lnk:hover {
    opacity: 1;
  }
  .row :global(.btn.primary) {
    background: var(--on-primary);
    border-color: var(--on-primary);
    color: var(--primary);
  }
  @keyframes coach-in {
    from {
      opacity: 0;
      transform: translateY(6px);
    }
  }
</style>
