<script lang="ts">
import { type Snippet, tick } from 'svelte';
import { useDemo } from '../state.svelte';
import Icon from './Icon.svelte';
import type { MenuItem } from './types';

const demo = useDemo();

let {
  items,
  align = 'left',
  up = false,
  trigger,
}: {
  items: MenuItem[];
  align?: 'left' | 'right';
  up?: boolean;
  trigger: Snippet<[{ toggle: () => void; open: boolean }]>;
} = $props();

let open = $state(false);
let shiftX = $state(0);
let wrap: HTMLDivElement | undefined = $state();
let menuEl: HTMLDivElement | undefined = $state();

const toggle = () => {
  if (!open) shiftX = 0;
  open = !open;
};

$effect(() => {
  if (!open) {
    shiftX = 0;
    return;
  }
  void tick().then(() => {
    if (!open || !menuEl) return;
    const host = menuEl.closest<HTMLElement>('.lpb');
    const b = host ? host.getBoundingClientRect() : { left: 0, right: window.innerWidth, width: window.innerWidth };
    const scale = host && host.offsetWidth > 0 ? b.width / host.offsetWidth : 1;
    const r = menuEl.getBoundingClientRect();
    let dx = 0;
    if (r.left < b.left + 6 * scale) {
      dx = (b.left + 6 * scale - r.left) / scale;
    } else if (r.right > b.right - 6 * scale) {
      dx = (b.right - 6 * scale - r.right) / scale;
    }
    if (dx !== 0) shiftX = Math.round(dx);
  });
});

function onWindowDown(e: PointerEvent) {
  if (open && wrap && !wrap.contains(e.target as Node)) open = false;
}

$effect(() => {
  if (!open) return;
  const onCap = (e: KeyboardEvent) => {
    if (e.key !== 'Escape') return;
    e.preventDefault();
    e.stopImmediatePropagation();
    demo?.markEscapeConsumed();
    open = false;
  };
  window.addEventListener('keydown', onCap, true);
  return () => window.removeEventListener('keydown', onCap, true);
});

function pick(it: MenuItem) {
  if (it.disabled) return;
  open = false;
  it.onclick?.();
}
</script>

<svelte:window onpointerdown={onWindowDown} />

<div class="menu-wrap" bind:this={wrap}>
  {@render trigger({ toggle, open })}
  {#if open}
    <div
      bind:this={menuEl}
      class="menu"
      class:right={align === 'right'}
      class:up
      style:translate={shiftX ? `${shiftX}px 0` : undefined}
      role="menu"
    >
      {#each items as it, i (i)}
        {#if it.separator}
          <div class="sep" role="separator"></div>
        {:else if it.header}
          <div class="hdr">{it.label}</div>
        {:else}
          <button type="button" role="menuitem" class="mi" disabled={it.disabled} onclick={() => pick(it)}>
            <span class="mi-ic">
              {#if it.checked}<Icon name="checkmark" size={14} />{:else if it.icon}<Icon name={it.icon} size={16} />{/if}
            </span>
            <span class="mi-label">{it.label}</span>
            {#if it.hint}<span class="mi-hint">{it.hint}</span>{/if}
          </button>
        {/if}
      {/each}
    </div>
  {/if}
</div>

<style>
  .menu-wrap {
    position: relative;
    display: inline-flex;
  }
  .menu {
    position: absolute;
    top: calc(100% + 4px);
    left: 0;
    z-index: 40;
    min-width: 220px;
    max-width: min(340px, calc(100cqw - 12px));
    padding: 4px;
    border-radius: 8px;
    background: var(--flyout);
    border: 1px solid var(--border);
    box-shadow: var(--shadow-lg);
    animation: pop 0.14s ease-out;
  }
  .menu.right {
    left: auto;
    right: 0;
  }
  .menu.up {
    top: auto;
    bottom: calc(100% + 4px);
  }
  .hdr {
    padding: 6px 10px 4px;
    font-size: 12px;
    color: var(--text-3);
  }
  .sep {
    height: 1px;
    margin: 4px 2px;
    background: var(--border);
  }
  .mi {
    display: flex;
    align-items: center;
    gap: 8px;
    width: 100%;
    min-height: 32px;
    padding: 0 10px 0 8px;
    border: 0;
    border-radius: 4px;
    background: transparent;
    color: var(--text);
    font: inherit;
    font-size: 13px;
    text-align: left;
    cursor: pointer;
  }
  .mi:hover:not(:disabled) {
    background: var(--hover);
  }
  .mi:disabled {
    color: var(--text-disabled);
    cursor: default;
  }
  .mi-ic {
    display: inline-flex;
    width: 16px;
    justify-content: center;
    color: var(--text-2);
  }
  .mi-label {
    flex: 1;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }
  .mi-hint {
    font-size: 12px;
    color: var(--text-3);
  }
  @keyframes pop {
    from {
      opacity: 0;
      transform: translateY(-4px);
    }
  }
  .menu.up {
    animation-name: popup;
  }
  @keyframes popup {
    from {
      opacity: 0;
      transform: translateY(4px);
    }
  }
</style>
