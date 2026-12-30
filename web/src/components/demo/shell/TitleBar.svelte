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

function fullscreen() {
  if (demo.onRequestFullscreen) {
    demo.onRequestFullscreen();
    return;
  }
  const el = demo.root;
  if (!el) return;
  if (document.fullscreenElement) document.exitFullscreen().catch(() => {});
  else el.requestFullscreen?.().catch(() => {});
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
  <div class="caps">
    <button type="button" class="cap" aria-label={t('Demo_Minimize')} title={t('Demo_Minimize')} onclick={() => demo.guard()}>
      <Icon name="subtract" size={14} />
    </button>
    <button type="button" class="cap" aria-label={t('Demo_Maximize')} title={t('Demo_Maximize')} onclick={fullscreen}>
      <Icon name="square" size={12} />
    </button>
    <button type="button" class="cap close" aria-label={t('Demo_Close')} title={t('Demo_Close')} onclick={() => demo.guard()}>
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
  }
  .caps {
    display: flex;
    align-self: stretch;
  }
  .cap {
    width: 46px;
    display: grid;
    place-items: center;
    border: 0;
    background: transparent;
    color: var(--text);
    cursor: pointer;
  }
  .cap:hover {
    background: var(--hover);
  }
  .cap.close:hover {
    background: #c42b1c;
    color: #fff;
  }
</style>
