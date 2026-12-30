<script lang="ts">
import type { Snippet } from 'svelte';
import Icon from './Icon.svelte';
import type { MenuItem } from './types';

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
let wrap: HTMLDivElement | undefined = $state();

const toggle = () => {
  open = !open;
};

function onWindowDown(e: PointerEvent) {
  if (open && wrap && !wrap.contains(e.target as Node)) open = false;
}

function onKey(e: KeyboardEvent) {
  if (open && e.key === 'Escape') {
    open = false;
    e.stopPropagation();
  }
}

function pick(it: MenuItem) {
  if (it.disabled) return;
  open = false;
  it.onclick?.();
}
</script>

<svelte:window onpointerdown={onWindowDown} />

<!-- svelte-ignore a11y_no_static_element_interactions -->
<div class="menu-wrap" bind:this={wrap} onkeydown={onKey}>
  {@render trigger({ toggle, open })}
  {#if open}
    <div class="menu" class:right={align === 'right'} class:up role="menu">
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
    max-width: 340px;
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
