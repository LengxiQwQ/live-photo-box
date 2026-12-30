<script lang="ts">
import { asset, imageName, videoName } from '../data';
import { useDemo } from '../state.svelte';
import Icon from '../ui/Icon.svelte';

const demo = useDemo();
const edit = demo.edit;
const t = demo.t;

const fileLabel = $derived.by(() => {
  const s = edit.sample;
  if (!s) return '';
  return s.packaging === 'dual' ? `${imageName(s)} + ${videoName(s)}` : imageName(s);
});

function onMaxRestore() {
  if (!demo.standalone && demo.isFullscreen) {
    demo.exitFullscreen();
    return;
  }
  demo.toggleFullscreen();
}
</script>

<header class="tb">
  <img class="app-ic" src={asset('/app/icon.png')} alt="" width="16" height="16" />
  <span class="title">{t('MainWindow_Title')}</span>
  {#if fileLabel && demo.page === 'edit'}
    <span class="sep">—</span>
    {#if edit.pending > 0}<span class="dot pend"></span>{/if}
    <span class="file">{fileLabel}</span>
  {/if}
  <div class="grow"></div>

  {#if demo.standalone}
    <a class="tb-return" href={demo.resolvedBackHref}>
      <Icon name="chevronLeft" size={14} />
      <span>{t('Demo_BackToHome')}</span>
    </a>
  {:else if demo.isFullscreen}
    <button type="button" class="tb-return" onclick={() => demo.exitFullscreen()}>
      <Icon name="fullScreenMinimize" size={14} />
      <span class="ret-full">{t('Demo_ReturnToPage')}</span>
      <span class="ret-short">{t('Demo_RestoreWindow')}</span>
    </button>
  {/if}

  <div class="caps">
    <button
      type="button"
      class="cap"
      aria-label={t('Demo_Minimize')}
      title={demo.isFullscreen && !demo.standalone ? t('Demo_RestoreWindow') : t('Demo_Minimize')}
      onclick={() => demo.handleWindowMinimizeOrClose()}
    >
      <Icon name="subtract" size={14} />
    </button>
    <button
      type="button"
      class="cap"
      aria-label={!demo.standalone && demo.isFullscreen ? t('Demo_RestoreWindow') : t('Demo_Maximize')}
      title={!demo.standalone && demo.isFullscreen ? t('Demo_RestoreWindow') : t('Demo_Maximize')}
      onclick={onMaxRestore}
    >
      <Icon name={!demo.standalone && demo.isFullscreen ? 'fullScreenMinimize' : 'square'} size={!demo.standalone && demo.isFullscreen ? 14 : 12} />
    </button>
    <button
      type="button"
      class="cap close"
      aria-label={t('Demo_Close')}
      title={!demo.standalone && demo.isFullscreen ? t('Demo_RestoreWindow') : t('Demo_Close')}
      onclick={() => demo.handleWindowMinimizeOrClose()}
    >
      <Icon name="dismiss" size={14} />
    </button>
  </div>
</header>

<style>
  .tb {
    display: flex;
    align-items: center;
    height: 40px;
    flex: none;
    padding-left: 14px;
    gap: 8px;
    user-select: none;
    min-width: 0;
  }
  .app-ic {
    width: 16px;
    height: 16px;
    flex: none;
  }
  .title {
    font-size: 12px;
    font-weight: 600;
    white-space: nowrap;
  }
  .sep {
    color: var(--text-3);
    font-size: 12px;
  }
  .pend {
    width: 6px;
    height: 6px;
    color: var(--text);
  }
  .file {
    font-size: 12px;
    color: var(--text-2);
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
    min-width: 0;
  }
  .grow {
    flex: 1;
    min-width: 4px;
  }
  :global(.lpb) button.tb-return,
  :global(.lpb) a.tb-return,
  .tb-return {
    display: inline-flex;
    align-items: center;
    gap: 5px;
    height: 27px;
    padding: 0 11px;
    margin-right: 4px;
    border-radius: 999px;
    border: 1px solid color-mix(in srgb, #ec4e35 55%, var(--border-strong));
    background: #ec4e35;
    color: #ffffff;
    font-size: 12px;
    font-weight: 600;
    text-decoration: none;
    white-space: nowrap;
    flex: none;
    cursor: pointer;
    box-shadow: 0 2px 8px rgb(236 78 53 / 0.28);
    transition:
      background-color 0.15s,
      transform 0.12s;
  }
  :global(.lpb) button.tb-return:hover,
  :global(.lpb) a.tb-return:hover,
  .tb-return:hover {
    background: #d93f27;
    color: #ffffff;
  }
  .tb-return:active {
    transform: scale(0.97);
  }
  .ret-short {
    display: none;
  }
  .caps {
    display: flex;
    align-self: stretch;
    flex: none;
  }
  .cap {
    width: 46px;
    display: grid;
    place-items: center;
    border: 0;
    background: transparent;
    color: var(--text);
    cursor: pointer;
    flex: none;
  }
  .cap:hover {
    background: var(--hover);
  }
  .cap.close:hover {
    background: #c42b1c;
    color: #fff;
  }
  @container lpb (max-width: 680px) {
    .tb {
      padding-left: 10px;
      gap: 6px;
    }
    .sep,
    .pend,
    .file {
      display: none;
    }
    .cap {
      width: 34px;
    }
    :global(.lpb) button.tb-return,
    :global(.lpb) a.tb-return,
    .tb-return {
      padding: 0 9px;
      margin-right: 2px;
      font-size: 11.5px;
    }
  }
  @container lpb (max-width: 420px) {
    .ret-full {
      display: none;
    }
    .ret-short {
      display: inline;
    }
  }
</style>
