<script lang="ts">
import { onMount } from 'svelte';
import { activeSampleId, setActiveSample, showcaseSamples, syncSceneDom } from '~/lib/frames';
import { active, ui } from '~/lib/progress';

interface Props {
  lang?: 'zh' | 'en';
}
let { lang = 'zh' }: Props = $props();

let listEl = $state<HTMLDivElement | null>(null);

const labelOf = (s: (typeof showcaseSamples)[number]) => s.label?.[lang] ?? s.displayName;

function onGroupKeyDown(e: KeyboardEvent) {
  if (e.key !== 'ArrowRight' && e.key !== 'ArrowLeft' && e.key !== 'ArrowDown' && e.key !== 'ArrowUp') return;
  e.preventDefault();
  const len = showcaseSamples.length;
  if (len < 2) return;
  const curIdx = Math.max(
    0,
    showcaseSamples.findIndex((s) => s.id === $activeSampleId),
  );
  const step = e.key === 'ArrowRight' || e.key === 'ArrowDown' ? 1 : -1;
  const nextIdx = (curIdx + step + len) % len;
  const next = showcaseSamples[nextIdx];
  if (!next) return;
  setActiveSample(next.id);
  const btns = listEl?.querySelectorAll<HTMLButtonElement>('button[role="radio"]');
  btns?.[nextIdx]?.focus();
}

onMount(() => {
  // Sync static scene DOM if a non-default sample was restored from URL or localStorage.
  const cur = showcaseSamples.find((s) => s.id === $activeSampleId);
  if (cur && cur.id !== showcaseSamples[0]?.id) {
    syncSceneDom(cur);
  }
});
</script>

{#if showcaseSamples.length > 1}
  <aside
    class={['sw-dock', { dim: $ui.immersive, 'hide-mobile': $active === 'try' }]}
    data-lang={lang}
    aria-label={lang === 'en' ? 'Switch showcase sample' : '一键切换展示素材'}
  >
    <span class="sw-tag">{lang === 'en' ? 'Sample' : '切换素材'}</span>
    <div
      class="sw-list"
      role="radiogroup"
      tabindex="-1"
      aria-label={lang === 'en' ? 'Showcase samples' : '展示素材'}
      bind:this={listEl}
      onkeydown={onGroupKeyDown}
    >
      {#each showcaseSamples as s (s.id)}
        {@const isChecked = $activeSampleId === s.id}
        {@const label = labelOf(s)}
        <button
          type="button"
          class={['sw-item', { active: isChecked }]}
          role="radio"
          tabindex={isChecked ? 0 : -1}
          aria-checked={isChecked}
          aria-label={label}
          title={label}
          onclick={() => setActiveSample(s.id)}
        >
          <span class="sw-th"><img src={`/media/still/${s.id}.webp`} alt="" loading="lazy" draggable="false" /></span>
          <span class="sw-nm">{label}</span>
        </button>
      {/each}
    </div>
  </aside>
{/if}

<style>
  .sw-dock {
    position: fixed;
    top: 13px;
    left: 50%;
    z-index: 86;
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 4px 6px 4px 10px;
    border-radius: 999px;
    background: rgb(18 18 22 / 0.76);
    backdrop-filter: blur(18px) saturate(1.4);
    box-shadow:
      inset 0 0 0 1px rgb(255 255 255 / 0.12),
      0 12px 36px -14px rgb(0 0 0 / 0.7);
    color: var(--fg-hi);
    opacity: 0;
    visibility:hidden;
    transform: translate(-50%, -12px);
    pointer-events: none;
    transition:
      opacity 0.5s var(--ease-out),
      transform 0.5s var(--ease-out),
      background-color 0.3s,
      box-shadow 0.3s,
      color 0.3s;
  }
  :global(html.nav-on) .sw-dock,
  :global(html[data-calm]) .sw-dock {
    opacity: 1;
    visibility:visible;
    transform: translate(-50%, 0);
    pointer-events: auto;
  }
  :global(html.nav-on) .sw-dock.dim {
    visibility:hidden;
    opacity: 0;
  }
  :global(html.nav-on) .sw-dock.dim:hover {
    opacity: 1;
  }
  :global(html.light-scene) .sw-dock {
    background: rgb(255 255 255 / 0.84);
    color: var(--fg-ink);
    box-shadow:
      inset 0 0 0 1px rgb(0 0 0 / 0.08),
      0 10px 28px -12px rgb(0 0 0 / 0.18);
  }
  :global(html.light-scene) .sw-tag {
    color: var(--fg-ink-mid);
  }
  :global(html.light-scene) .sw-item {
    background: rgb(0 0 0 / 0.045);
    color: var(--fg-ink);
  }
  :global(html.light-scene) .sw-item:hover {
    background: rgb(0 0 0 / 0.09);
    color: #000;
  }
  :global(html.light-scene) .sw-item.active {
    background: rgb(236 78 53 / 0.15);
    color: #111;
  }
  .sw-tag {
    font-size: 11px;
    font-weight: 500;
    color: var(--fg-mid);
    white-space: nowrap;
    letter-spacing: 0.02em;
  }
  .sw-list {
    display: flex;
    align-items: center;
    gap: 4px;
  }
  .sw-item {
    display: inline-flex;
    align-items: center;
    gap: 5px;
    height: 28px;
    padding: 2px 9px 2px 3px;
    border: 0;
    border-radius: 999px;
    background: rgb(255 255 255 / 0.06);
    color: rgb(255 255 255 / 0.84);
    font: 500 12px/1 var(--font-sans);
    cursor: pointer;
    transition:
      background-color 0.2s,
      color 0.2s,
      box-shadow 0.2s,
      transform 0.15s;
  }
  .sw-item:hover {
    background: rgb(255 255 255 / 0.14);
    color: #fff;
  }
  .sw-item:active {
    transform: scale(0.97);
  }
  .sw-item.active {
    background: rgb(236 78 53 / 0.24);
    color: #fff;
    box-shadow:
      inset 0 0 0 1.5px var(--live),
      0 0 14px -4px var(--live-glow);
  }
  .sw-item:focus-visible {
    outline: 2px solid var(--live);
    outline-offset: 2px;
  }
  .sw-th {
    width: 28px;
    height: 20px;
    border-radius: 999px;
    overflow: hidden;
    flex: none;
    background: #111;
  }
  .sw-th img {
    width: 100%;
    height: 100%;
    object-fit: cover;
    display: block;
  }
  .sw-nm {
    white-space: nowrap;
  }
  @media (max-width: 1340px) {
    .sw-dock[data-lang='en'] {
      padding: 4px 5px;
      gap: 4px;
    }
    .sw-dock[data-lang='en'] .sw-tag,
    .sw-dock[data-lang='en'] .sw-nm {
      display: none;
    }
    .sw-dock[data-lang='en'] .sw-item {
      padding: 2px;
      height: 26px;
    }
    .sw-dock[data-lang='en'] .sw-th {
      width: 30px;
      height: 22px;
    }
  }
  @media (max-width: 1220px) {
    .sw-dock {
      padding: 4px 5px;
      gap: 4px;
    }
    .sw-tag,
    .sw-nm {
      display: none;
    }
    .sw-item {
      padding: 2px;
      height: 26px;
    }
    .sw-th {
      width: 30px;
      height: 22px;
    }
  }
  @media (max-width: 900px) {
    .sw-dock {
      top: 52px;
      padding: 3px 5px;
    }
    :global(html.nav-on) .sw-dock.hide-mobile,
    :global(html[data-calm]) .sw-dock.hide-mobile {
      opacity: 0;
      pointer-events: none;
      transform: translate(-50%, -8px);
    }
    .sw-item {
      height: 24px;
    }
    .sw-th {
      width: 28px;
      height: 20px;
    }
  }
  @media(min-width:901px){
    .sw-dock,.sw-dock[data-lang='en']{top:12px;padding:4px 6px;gap:5px}
    .sw-dock .sw-tag,.sw-dock .sw-nm{display:none}
    .sw-dock .sw-item,.sw-dock[data-lang='en'] .sw-item {height:32px;padding:3px}
    .sw-dock .sw-th,.sw-dock[data-lang='en'] .sw-th {width:39px;height:26px;border-radius:6px}
    .sw-dock{border-radius:11px}
    .sw-dock .sw-item {border-radius:8px}
  }
  :global(html[data-scene='try']) .sw-dock,:global(html[data-scene='fidelity']) .sw-dock {display:none}
  @media(max-width:960px),(pointer:coarse){
    :global(html:not([data-opening])) .sw-dock {display:none}
  }
</style>
