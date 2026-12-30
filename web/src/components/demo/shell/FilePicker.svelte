<script lang="ts">
import { fmtBytes, imageName, mediaUrl, type Sample, samples, videoName } from '../data';
import { useDemo } from '../state.svelte';
import Icon from '../ui/Icon.svelte';

const demo = useDemo();
const t = demo.t;
const initialIdx = Math.max(
  0,
  samples.findIndex((s) => s.id === demo.edit.sample?.id),
);
let sel = $state(initialIdx);
let activeNav = $state('Demo_PickerPictures');
let winEl: HTMLDivElement | undefined = $state();

$effect(() => {
  winEl?.focus({ preventScroll: true });
  const onCap = (e: KeyboardEvent) => {
    if (demo.confirmReq) return;
    if (e.key === 'Escape') {
      e.preventDefault();
      e.stopImmediatePropagation();
      demo.markEscapeConsumed();
      close();
    }
  };
  window.addEventListener('keydown', onCap, true);
  return () => window.removeEventListener('keydown', onCap, true);
});

const close = () => {
  demo.pickerOpen = false;
};

function open(s: Sample | undefined) {
  if (!s) return;
  demo.pickerOpen = false;
  demo.edit.requestOpen(s);
}

function onKey(e: KeyboardEvent) {
  if (e.key === 'Enter') open(samples[sel]);
  else if (e.key === 'ArrowRight' || e.key === 'ArrowDown') sel = Math.min(samples.length - 1, sel + 1);
  else if (e.key === 'ArrowLeft' || e.key === 'ArrowUp') sel = Math.max(0, sel - 1);
  else return;
  e.preventDefault();
  e.stopPropagation();
}

const nav = [
  { icon: 'star' as const, key: 'Demo_PickerQuick' },
  { icon: 'desktop' as const, key: 'Demo_PickerDesktop' },
  { icon: 'arrowDownload' as const, key: 'Demo_PickerDownloads' },
  { icon: 'image' as const, key: 'Demo_PickerPictures' },
  { icon: 'desktop' as const, key: 'Demo_PickerThisPc' },
];
const selected = $derived(samples[sel]);
</script>

<!-- svelte-ignore a11y_no_static_element_interactions -->
<div class="scrim" onkeydown={onKey} onpointerdown={(e) => e.target === e.currentTarget && close()}>
  <div class="win" bind:this={winEl} tabindex="-1" role="dialog" aria-modal="true" aria-label={t('Demo_PickerTitle')}>
    <div class="ttlbar">
      <Icon name="folderOpen" size={16} />
      <span>{t('Demo_PickerTitle')}</span>
      <div class="grow"></div>
      <button type="button" class="cap close" aria-label={t('Demo_Close')} onclick={close}><Icon name="dismiss" size={14} /></button>
    </div>
    <div class="cmd">
      <button type="button" class="btn subtle icon sm" disabled aria-label="Back"><Icon name="chevronLeft" size={14} /></button>
      <button type="button" class="btn subtle icon sm" disabled aria-label="Forward"><Icon name="chevronRight" size={14} /></button>
      <button type="button" class="btn subtle icon sm" aria-label="Up" onclick={() => (activeNav = 'Demo_PickerPictures')}>
        <Icon name="arrowUp" size={14} />
      </button>
      <div class="addr">
        <Icon name="image" size={14} />
        <span class="crumb">{t('Demo_PickerCrumbPc')}</span><Icon name="chevronRight" size={12} />
        <span class="crumb">{t(activeNav)}</span><Icon name="chevronRight" size={12} />
        <span class="crumb cur">{t('Demo_PickerCrumbFolder')}</span>
      </div>
      <div class="search"><Icon name="search" size={14} /><span>{t('Demo_PickerSearch')}</span></div>
    </div>
    <div class="main">
      <aside class="side">
        {#each nav as n (n.key)}
          <button
            type="button"
            class="side-it"
            class:on={activeNav === n.key}
            onclick={() => (activeNav = n.key)}
          >
            <Icon name={n.icon} size={16} />{t(n.key)}
          </button>
        {/each}
      </aside>
      <div class="grid" role="listbox" aria-label={t('Demo_PickerCrumbFolder')}>
        {#each samples as s, i (s.id)}
          <div
            class="tile"
            class:on={sel === i}
            role="option"
            tabindex="-1"
            aria-selected={sel === i}
            onclick={() => (sel = i)}
            ondblclick={() => open(s)}
            onkeydown={() => {}}
          >
            <div class="th"><img src={mediaUrl.still(s.id)} alt="" loading="lazy" draggable="false" /><span class="live">LIVE</span></div>
            <div class="nm">{imageName(s)}</div>
            {#if s.packaging === 'dual'}<div class="nm2">{videoName(s)}</div>{/if}
            <div class="meta">{fmtBytes(s.image.bytes + (s.packaging === 'dual' ? s.video.bytes : 0))}</div>
          </div>
        {/each}
      </div>
    </div>
    <div class="status">
      <span>{t('Demo_PickerItems', samples.length)}</span>
      <span>{t('Demo_PickerSelected')}</span>
      {#if selected}<span class="dim">{t(selected.packaging === 'dual' ? 'Demo_PickerTypeDual' : 'Demo_PickerTypeSingle')} · {selected.protocol}</span>{/if}
    </div>
    <div class="foot">
      <label class="fn">
        <span>{t('Demo_PickerFileName')}</span>
        <input
          class="field"
          name="pickerFileName"
          aria-label={t('Demo_PickerFileName')}
          readonly
          value={selected ? imageName(selected) : ''}
        />
      </label>
      <div class="filter">{t('EditPage_PickerFilterLiveMedia')}<Icon name="chevronDown" size={12} /></div>
      <div class="acts">
        <button type="button" class="btn primary" onclick={() => open(selected)}>{t('Demo_PickerOpen')}</button>
        <button type="button" class="btn" onclick={close}>{t('Demo_PickerCancel')}</button>
      </div>
    </div>
  </div>
</div>

<style>
  .scrim {
    position: absolute;
    inset: 0;
    z-index: 60;
    display: grid;
    place-items: center;
    background: var(--scrim);
    animation: fade 0.15s ease-out;
  }
  .win {
    display: flex;
    flex-direction: column;
    width: min(860px, calc(100% - 48px));
    height: min(560px, calc(100% - 48px));
    border-radius: 8px;
    background: var(--surface);
    border: 1px solid var(--border-strong);
    box-shadow: var(--shadow-lg);
    overflow: hidden;
    animation: rise 0.2s ease-out;
  }
  .win:focus {
    outline: none;
  }
  .ttlbar {
    display: flex;
    align-items: center;
    gap: 8px;
    height: 36px;
    padding-left: 12px;
    font-size: 12px;
    background: var(--bg);
  }
  .grow {
    flex: 1;
  }
  .cap {
    align-self: stretch;
    width: 46px;
    display: grid;
    place-items: center;
    border: 0;
    background: transparent;
    cursor: pointer;
  }
  .cap.close:hover {
    background: #c42b1c;
    color: #fff;
  }
  .cmd {
    display: flex;
    align-items: center;
    gap: 4px;
    padding: 6px 10px;
    background: var(--bg);
    border-bottom: 1px solid var(--border);
  }
  .addr {
    flex: 1;
    display: flex;
    align-items: center;
    gap: 6px;
    height: 30px;
    padding: 0 10px;
    margin-left: 6px;
    border-radius: 4px;
    background: var(--control);
    border: 1px solid var(--control-border);
    color: var(--text-2);
    font-size: 12.5px;
    min-width: 0;
    overflow: hidden;
    white-space: nowrap;
  }
  .crumb.cur {
    color: var(--text);
  }
  .search {
    display: flex;
    align-items: center;
    gap: 6px;
    width: 220px;
    height: 30px;
    padding: 0 10px;
    border-radius: 4px;
    background: var(--control);
    border: 1px solid var(--control-border);
    color: var(--text-3);
    font-size: 12.5px;
    white-space: nowrap;
    overflow: hidden;
  }
  .main {
    flex: 1;
    display: flex;
    min-height: 0;
  }
  .side {
    width: 170px;
    flex: none;
    padding: 8px 6px;
    border-right: 1px solid var(--border);
    display: flex;
    flex-direction: column;
    gap: 2px;
  }
  .side-it {
    display: flex;
    align-items: center;
    gap: 10px;
    width: 100%;
    height: 32px;
    padding: 0 10px;
    border: 0;
    border-radius: 4px;
    background: transparent;
    font-size: 12.5px;
    color: var(--text);
    text-align: left;
    cursor: pointer;
  }
  .side-it:hover {
    background: var(--hover);
  }
  .side-it.on {
    background: var(--nav-selected);
    font-weight: 500;
  }
  .grid {
    flex: 1;
    display: grid;
    grid-template-columns: repeat(auto-fill, minmax(150px, 1fr));
    align-content: start;
    align-items: start;
    gap: 6px;
    padding: 12px;
    overflow: auto;
  }
  .tile {
    display: flex;
    flex-direction: column;
    align-items: center;
    gap: 3px;
    padding: 8px 6px 10px;
    border-radius: 4px;
    border: 1px solid transparent;
    cursor: pointer;
    user-select: none;
  }
  .tile:hover {
    background: var(--hover);
  }
  .tile.on {
    background: var(--accent-soft);
    border-color: color-mix(in srgb, var(--accent) 45%, transparent);
  }
  .th {
    position: relative;
    width: 100%;
    aspect-ratio: 4 / 3;
    display: grid;
    place-items: center;
    margin-bottom: 4px;
  }
  .th img {
    max-width: 100%;
    max-height: 100%;
    object-fit: contain;
    border-radius: 2px;
    box-shadow: 0 1px 3px rgba(0, 0, 0, 0.25);
  }
  .live {
    position: absolute;
    left: 6px;
    top: 4px;
    padding: 0 4px;
    border-radius: 3px;
    background: var(--live-badge);
    color: #fff;
    font-size: 9px;
    font-weight: 700;
    letter-spacing: 0.04em;
  }
  .nm,
  .nm2 {
    max-width: 100%;
    font-size: 12.5px;
    text-align: center;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .nm2 {
    color: var(--text-2);
    font-size: 12px;
  }
  .meta {
    font-size: 11.5px;
    color: var(--text-3);
  }
  .status {
    display: flex;
    gap: 18px;
    padding: 4px 12px;
    font-size: 12px;
    color: var(--text-2);
    border-top: 1px solid var(--border);
  }
  .foot {
    display: grid;
    grid-template-columns: 1fr auto;
    gap: 10px 12px;
    padding: 12px 16px 14px;
    background: var(--bg);
    border-top: 1px solid var(--border);
  }
  .fn {
    display: flex;
    align-items: center;
    gap: 10px;
    font-size: 12.5px;
    white-space: nowrap;
  }
  .filter {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 16px;
    min-width: 220px;
    height: 32px;
    padding: 0 10px;
    border-radius: 4px;
    background: var(--control);
    border: 1px solid var(--control-border);
    font-size: 12.5px;
  }
  .acts {
    grid-column: 1 / -1;
    display: flex;
    gap: 8px;
    justify-content: flex-end;
  }
  .acts .btn {
    min-width: 100px;
  }
  @container lpb (max-width: 640px) {
    .side,
    .search {
      display: none;
    }
    .foot {
      grid-template-columns: 1fr;
    }
    .filter {
      min-width: 0;
    }
  }
  @keyframes fade {
    from {
      opacity: 0;
    }
  }
  @keyframes rise {
    from {
      opacity: 0;
      transform: translateY(10px) scale(0.985);
    }
  }
</style>
