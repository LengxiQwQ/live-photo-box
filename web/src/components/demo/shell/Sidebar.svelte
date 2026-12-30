<script lang="ts">
import type { IconName } from '../icons';
import { type Page, useDemo } from '../state.svelte';
import Icon from '../ui/Icon.svelte';

const demo = useDemo();
const t = demo.t;

const top: Array<{ id: Page; icon: IconName; key: string }> = [
  { id: 'home', icon: 'home', key: 'Nav_Home' },
  { id: 'edit', icon: 'edit', key: 'Nav_KeyPhoto' },
  { id: 'merge', icon: 'arrowShuffle', key: 'Nav_Merge' },
  { id: 'split', icon: 'cut', key: 'Nav_Split' },
  { id: 'repair', icon: 'wrench', key: 'Nav_Repair' },
];
const bottom: Array<{ id: Page; icon: IconName; key: string }> = [
  { id: 'about', icon: 'info', key: 'Nav_About' },
  { id: 'settings', icon: 'settings', key: 'Nav_Settings' },
];
</script>

{#snippet item(it: { id: Page; icon: IconName; key: string })}
  <button
    type="button"
    class="nav"
    class:on={demo.page === it.id}
    aria-label={t(it.key)}
    aria-current={demo.page === it.id ? 'page' : undefined}
    title={demo.navCollapsed ? t(it.key) : undefined}
    onclick={() => demo.navigate(it.id)}
  >
    <span class="ind"></span>
    <Icon name={it.icon} size={18} />
    <span class="lbl">{t(it.key)}</span>
  </button>
{/snippet}

<nav class="lpb-sidebar sb" class:collapsed={demo.navCollapsed} aria-label={t('MainWindow_Title')}>
  <button
    type="button"
    class="nav ham"
    aria-label={t('Demo_ToggleNav')}
    aria-expanded={!demo.navCollapsed}
    onclick={() => (demo.navCollapsed = !demo.navCollapsed)}
  >
    <Icon name="navigation" size={18} />
  </button>
  <div class="list">
    {#each top as it (it.id)}{@render item(it)}{/each}
  </div>
  <div class="grow"></div>
  <div class="list">
    {#each bottom as it (it.id)}{@render item(it)}{/each}
  </div>
</nav>

<style>
  .sb {
    display: flex;
    flex-direction: column;
    width: 212px;
    flex: none;
    padding: 0 4px 6px;
    transition: width 0.18s ease;
    overflow: hidden;
  }
  .sb.collapsed {
    width: 56px;
  }
  .list {
    display: flex;
    flex-direction: column;
    gap: 2px;
  }
  .grow {
    flex: 1;
  }
  .nav {
    position: relative;
    display: flex;
    align-items: center;
    gap: 16px;
    height: 38px;
    padding: 0 14px;
    border: 0;
    border-radius: 5px;
    background: transparent;
    color: var(--text);
    font-size: 14px;
    text-align: left;
    white-space: nowrap;
    cursor: pointer;
  }
  .nav:hover {
    background: var(--hover);
  }
  .nav.on {
    background: var(--nav-selected);
  }
  .ham {
    width: 44px;
    margin-bottom: 4px;
  }
  .ind {
    position: absolute;
    left: 0;
    top: 50%;
    width: 3px;
    height: 16px;
    margin-top: -8px;
    border-radius: 2px;
    background: var(--text);
    transform: scaleY(0);
    transition: transform 0.15s ease;
  }
  .nav.on .ind {
    transform: scaleY(1);
  }
  .lbl {
    overflow: hidden;
    text-overflow: ellipsis;
    transition: opacity 0.15s;
  }
  .collapsed .lbl {
    opacity: 0;
  }
</style>
