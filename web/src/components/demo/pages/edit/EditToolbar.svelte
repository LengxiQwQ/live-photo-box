<script lang="ts">
import { imageName, mediaUrl, samples, sampleTitle } from '../../data';
import { useDemo } from '../../state.svelte';
import Icon from '../../ui/Icon.svelte';
import Menu from '../../ui/Menu.svelte';
import type { MenuItem } from '../../ui/types';

const demo = useDemo();
const edit = demo.edit;
const t = demo.t;

let diagOpen = $state(false);
let diagWrap: HTMLDivElement | undefined = $state();

const openItems = $derived<MenuItem[]>([
  { header: true, label: t('EditPage_QuickSamples_Header') },
  ...samples.map((s) => ({
    label: `${s.displayName}.${s.imageExt} · ${s.brand}`,
    icon: 'image' as const,
    checked: edit.sample?.id === s.id,
    onclick: () => edit.requestOpen(s),
  })),
  { separator: true },
  { label: t('EditPage_CreateFromImagesLabel'), icon: 'imageMultiple', onclick: () => (demo.pickerOpen = true) },
]);

const exportItems = $derived<MenuItem[]>([
  {
    label: t('EditPage_ExportFrame'),
    icon: 'image',
    hint: 'Ctrl+E',
    onclick: () =>
      edit.runExport('EditPage_ExportCurrentFrameInProgress', `${edit.sample?.displayName ?? 'IMG'}_frame_${edit.currentSrc + 1}.jpg`, 850),
  },
  {
    label: t('EditPage_ExportAllFrames'),
    icon: 'filmstrip',
    hint: 'Ctrl+Shift+E',
    onclick: () =>
      edit.runExport('EditPage_ExportAllFramesInProgress', `${edit.sample?.displayName ?? 'IMG'}_frames (${edit.total})`, 1400),
  },
  { separator: true },
  {
    label: t('EditPage_ExportVideo'),
    icon: 'video',
    onclick: () => edit.runExport('EditPage_ExportVideoInProgress', `${edit.sample?.displayName ?? 'IMG'}_motion.mp4`, 1250),
  },
  {
    label: t('EditPage_ExportGif'),
    icon: 'imageMultiple',
    onclick: () => edit.runExport('EditPage_ExportGifInProgress', `${edit.sample?.displayName ?? 'IMG'}.gif`, 1300),
  },
  { separator: true },
  {
    label: t('EditPage_ExportAssetsLabel'),
    icon: 'folder',
    onclick: () => edit.runExport('EditPage_ExportAssetsInProgress', `${edit.sample?.displayName ?? 'IMG'}_assets`, 1100),
  },
  {
    label: t('EditPage_ExtractOriginalLabel'),
    icon: 'videoClip',
    onclick: () => edit.runExport('EditPage_ExtractOriginalInProgress', `${edit.sample?.displayName ?? 'IMG'}_original`, 1000),
  },
]);

const protocolBadge = $derived.by(() => {
  const s = edit.sample;
  if (!s) return '';
  return `${s.protocol} · ${t(s.packaging === 'dual' ? 'EditPage_BadgeDualFile' : 'EditPage_BadgeSingleFile')}`;
});
const showDiag = $derived(!!edit.sample && edit.sample.id === 'mate80' && !edit.diagDismissed);

function onWin(e: PointerEvent) {
  if (diagOpen && diagWrap && !diagWrap.contains(e.target as Node)) diagOpen = false;
}

$effect(() => {
  if (!diagOpen) return;
  const onCap = (e: KeyboardEvent) => {
    if (e.key !== 'Escape') return;
    e.preventDefault();
    e.stopImmediatePropagation();
    demo.markEscapeConsumed();
    diagOpen = false;
  };
  window.addEventListener('keydown', onCap, true);
  return () => window.removeEventListener('keydown', onCap, true);
});
</script>

<svelte:window onpointerdown={onWin} />

<div class="bar">
  <div class="split">
    <button type="button" class="btn sm main" title={t('EditPage_Tip_Open')} onclick={() => (demo.pickerOpen = true)}>
      <Icon name="folderOpen" size={16} />{t('EditPage_OpenFilesLabel')}
    </button>
    <Menu items={openItems}>
      {#snippet trigger({ toggle, open })}
        <button type="button" class="btn sm chev" class:on={open} aria-label={t('EditPage_QuickSamples')} aria-haspopup="menu" onclick={toggle}>
          <Icon name="chevronDown" size={14} />
        </button>
      {/snippet}
    </Menu>
  </div>

  <div class="qsamples" role="group" aria-label={t('EditPage_QuickSamples')}>
    {#each samples as s (s.id)}
      {@const active = edit.sample?.id === s.id}
      <button type="button" class="qchip" aria-label={sampleTitle(s,demo.lang)} title={sampleTitle(s,demo.lang)} class:on={active} aria-pressed={active} onclick={() => edit.requestOpen(s)}>
        <img src={mediaUrl.still(s.id)} alt="" draggable="false" />
        <span>{sampleTitle(s, demo.lang)}</span>
      </button>
    {/each}
  </div>

  {#if edit.sample}
    {#if edit.pending > 0}
      <span class="badge pend" title={edit.pills.join(' · ')}><span class="dot"></span>{t('EditPage_DraftPendingCount', edit.pending)}</span>
    {/if}
    <span class="badge plain">{protocolBadge}</span>
    {#if showDiag}
      <div class="diag-wrap" bind:this={diagWrap}>
        <button type="button" class="badge warn" aria-expanded={diagOpen} onclick={() => (diagOpen = !diagOpen)}>
          <Icon name="warning" size={14} />{t('EditPage_DiagnosticBadgeNotice')}<Icon name="chevronDown" size={12} />
        </button>
        {#if diagOpen}
          <div class="flyout" role="dialog" aria-label={t('EditPage_DiagnosticTitle')}>
            <div class="fl-t"><Icon name="warning" size={16} />{t('EditPage_DiagnosticTitle')}</div>
            <div class="fl-s">{t('EditPage_DiagnosticFlyoutSubtitle')}</div>
            <p class="fl-m">{t('EditPage_DiagnosticDefaultMessage')}</p>
            <p class="fl-n">{t('EditPage_DiagnosticQuickRepairCopyNote')}</p>
            <div class="fl-a">
              <button
                type="button"
                class="btn sm primary"
                onclick={async () => {
                  diagOpen = false;
                  if (demo.progress) return;
                  await demo.runProgress(t('EditPage_DiagnosticRepairBtn'), 1000, edit.sample ? imageName(edit.sample) : undefined);
                  edit.diagDismissed = true;
                  demo.toast(t('Demo_QuickRepaired'), { kind: 'success' });
                }}>{t('EditPage_DiagnosticRepairBtn')}</button
              >
              <button
                type="button"
                class="btn sm"
                onclick={() => {
                  diagOpen = false;
                  edit.diagDismissed = true;
                }}>{t('EditPage_DiagnosticDismissBtn')}</button
              >
            </div>
          </div>
        {/if}
      </div>
    {/if}
  {/if}

  <div class="grow"></div>

  <button type="button" class="btn subtle icon sm" disabled={!edit.canUndo} title={t('EditPage_Tip_Undo')} aria-label={t('EditPage_Undo')} onclick={() => edit.undo()}>
    <Icon name="arrowUndo" size={17} />
  </button>
  <button type="button" class="btn subtle icon sm" disabled={!edit.canRedo} title={t('EditPage_Tip_Redo')} aria-label={t('EditPage_Redo')} onclick={() => edit.redo()}>
    <Icon name="arrowRedo" size={17} />
  </button>
  <span class="vsep"></span>
  <Menu items={exportItems} align="right">
    {#snippet trigger({ toggle, open })}
      <button type="button" class="btn sm" class:on={open} disabled={!edit.sample} title={t('EditPage_Tip_ExportMenu')} aria-haspopup="menu" onclick={toggle}>
        <Icon name="arrowUpload" size={16} />{t('EditPage_ExportMenu')}<Icon name="chevronDown" size={12} />
      </button>
    {/snippet}
  </Menu>
  <button
    type="button"
    class="btn sm"
    class:primary={edit.pending > 0}
    disabled={!edit.sample}
    title={t('EditPage_Tip_SaveCopy')}
    onclick={() => edit.save()}
  >
    <Icon name="save" size={16} />{edit.sample ? t('EditPage_SaveLiveCopy') : t('EditPage_CreateLivePhotoBtn')}
  </button>
  <button type="button" class="btn subtle sm" disabled={!edit.sample} onclick={() => edit.requestClose()}>
    <Icon name="documentDismiss" size={16} />{t('EditPage_CloseMedia')}
  </button>
  <span class="vsep"></span>
  <button
    type="button"
    class="btn subtle icon sm"
    class:on={edit.inspectorOpen}
    title={t('EditPage_Tip_ToggleInspector')}
    aria-label={t('EditPage_ToggleInspector')}
    aria-pressed={edit.inspectorOpen}
    onclick={() => (edit.inspectorOpen = !edit.inspectorOpen)}
  >
    <Icon name="panelRight" size={17} />
  </button>
</div>

<style>
  .bar {
    display: flex;
    align-items: center;
    gap: 4px;
    min-height: 32px;
    flex: none;
    min-width: 0;
  }
  .grow {
    flex: 1;
    min-width: 8px;
  }
  .split {
    display: inline-flex;
    margin-right: 6px;
  }
  .split .main {
    border-top-right-radius: 0;
    border-bottom-right-radius: 0;
  }
  .split :global(.chev) {
    width: 32px;
    padding: 0;
    border-left: 0;
    border-top-left-radius: 0;
    border-bottom-left-radius: 0;
  }
  .badge {
    display: inline-flex;
    align-items: center;
    gap: 6px;
    height: 28px;
    padding: 0 9px;
    border-radius: 4px;
    font-size: 12.5px;
    white-space: nowrap;
    border: 1px solid transparent;
    background: transparent;
    color: var(--text-2);
  }
  .badge.pend {
    color: var(--text);
  }
  .badge.pend .dot {
    width: 6px;
    height: 6px;
  }
  .badge.plain {
    overflow: hidden;
    text-overflow: ellipsis;
    min-width: 0;
    flex-shrink: 1;
  }
  .badge.warn {
    background: var(--warning-bg);
    border-color: var(--warning-border);
    color: var(--warning);
    cursor: pointer;
  }
  .diag-wrap {
    position: relative;
  }
  .flyout {
    position: absolute;
    top: calc(100% + 6px);
    left: 0;
    z-index: 40;
    width: 340px;
    padding: 14px 16px;
    border-radius: 8px;
    background: var(--flyout);
    border: 1px solid var(--border);
    box-shadow: var(--shadow-lg);
    animation: pop 0.14s ease-out;
  }
  .fl-t {
    display: flex;
    align-items: center;
    gap: 8px;
    font-weight: 600;
    color: var(--text);
  }
  .fl-t :global(.ic) {
    color: var(--warning);
  }
  .fl-s {
    margin-top: 2px;
    font-size: 12px;
    color: var(--text-3);
  }
  .fl-m,
  .fl-n {
    margin: 10px 0 0;
    line-height: 1.55;
  }
  .fl-n {
    font-size: 12px;
    color: var(--text-2);
  }
  .fl-a {
    display: flex;
    gap: 8px;
    margin-top: 12px;
  }
  @keyframes pop {
    from {
      opacity: 0;
      transform: translateY(-4px);
    }
  }
  .qsamples {
    display: flex;
    align-items: center;
    flex: none;
    gap: 4px;
    padding: 2px;
    border-radius: 6px;
    background: var(--surface-2);
    border: 1px solid var(--border);
  }
  .qchip {
    display: inline-flex;
    align-items: center;
    flex: none;
    gap: 5px;
    height: 24px;
    padding: 2px 8px 2px 2px;
    border: 0;
    border-radius: 4px;
    background: transparent;
    color: var(--text-2);
    font: 500 11.5px/1 inherit;
    white-space: nowrap;
    cursor: pointer;
    transition:
      background-color 0.15s,
      color 0.15s,
      box-shadow 0.15s;
  }
  .qchip img {
    width: 26px;
    height: 20px;
    flex: none;
    border-radius: 3px;
    object-fit: cover;
    display: block;
  }
  .qchip:hover {
    background: var(--hover);
    color: var(--text);
  }
  .qchip.on {
    background: var(--surface);
    color: var(--text);
    box-shadow: inset 0 0 0 1.5px var(--accent);
  }
  @container lpb (max-width: 1050px) {
    .badge.plain {
      display: none;
    }
  }
  @container lpb (max-width: 820px) {
    .qchip span {
      display: none;
    }
    .qchip {
      padding: 2px;
    }
  }
  @container lpb (max-width: 760px) {
    .bar {
      flex-wrap: wrap;
      row-gap: 4px;
    }
  }
</style>
