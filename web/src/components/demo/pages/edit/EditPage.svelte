<script lang="ts">
import { mediaUrl, samples, sampleTitle } from '../../data';
import { useDemo } from '../../state.svelte';
import Icon from '../../ui/Icon.svelte';
import Canvas from './Canvas.svelte';
import CoachMarks from './CoachMarks.svelte';
import EditToolbar from './EditToolbar.svelte';
import Inspector from './Inspector.svelte';
import Timeline from './Timeline.svelte';

const demo = useDemo();
const edit = demo.edit;
const t = demo.t;
let host: HTMLDivElement | undefined = $state();
</script>

<div class="ep" class:max={edit.maximized} bind:this={host}>
  {#if !edit.maximized}<EditToolbar />{/if}
  <div class="mid">
    {#if edit.sample}
      <Canvas />
    {:else}
      <div class="canvas-empty card">
        <div class="empty">
          <div class="em-ic"><Icon name="imageAdd" size={26} /></div>
          <div class="em-t">{t('EditPage_PreviewEmptyHint_Title')}</div>
          <div class="em-s">{t('EditPage_PreviewEmptyHint_Subtitle')}</div>
          <div class="em-f">{t('EditPage_PreviewEmptyHint_Formats')}</div>
          <div class="em-acts">
            <button type="button" class="btn primary" onclick={() => (demo.pickerOpen = true)}>
              <Icon name="folderOpen" size={16} />{t('EditPage_OpenFilesLabel')}
            </button>
            <button type="button" class="btn" onclick={() => (demo.pickerOpen = true)}>
              <Icon name="imageMultiple" size={16} />{t('EditPage_CreateFromImagesLabel')}
            </button>
          </div>
          <div class="em-samples" role="group" aria-label={t('EditPage_QuickSamples')}>
            {#each samples as s (s.id)}
              <button type="button" class="em-card" onclick={() => edit.requestOpen(s)}>
                <span class="em-th"><img src={mediaUrl.still(s.id)} alt="" draggable="false" /><span class="em-live">LIVE</span></span>
                <span class="em-name">{sampleTitle(s, demo.lang)}</span>
                <span class="em-brand">{s.brand}</span>
              </button>
            {/each}
          </div>
        </div>
      </div>
    {/if}
    {#if edit.inspectorOpen && !edit.maximized}
      <Inspector />
    {/if}
  </div>
  {#if !edit.maximized}<Timeline />{/if}
  {#if (demo.standalone || demo.isFullscreen) && edit.sample && !edit.loading && !edit.maximized && demo.page === 'edit'}
    <CoachMarks {host} />
  {/if}
</div>

<style>
  .ep {
    position: relative;
    flex: 1;
    display: flex;
    flex-direction: column;
    gap: 8px;
    min-width: 0;
    min-height: 0;
    padding: 2px 8px 8px 0;
    container-type: inline-size;
  }
  .ep.max {
    padding: 0 8px 8px 8px;
  }
  .mid {
    position: relative;
    flex: 1;
    display: flex;
    gap: 8px;
    min-height: 0;
  }
  .mid .canvas-empty {
    flex: 1;
    min-width: 0;
    display: grid;
    place-items: center;
    background: var(--canvas);
    padding: 20px;
  }
  .empty {
    display: flex;
    flex-direction: column;
    align-items: center;
    gap: 8px;
    max-width: 560px;
    text-align: center;
  }
  .em-ic {
    display: grid;
    place-items: center;
    width: 56px;
    height: 56px;
    margin-bottom: 10px;
    border-radius: 50%;
    background: var(--surface-3);
    border: 1px solid var(--border-strong);
    color: var(--text);
  }
  .em-t {
    font-size: 16px;
    font-weight: 700;
  }
  .em-s {
    color: var(--text-2);
    line-height: 1.55;
  }
  .em-f {
    color: var(--text-2);
    font-size: 12px;
  }
  .em-acts {
    display: flex;
    gap: 8px;
    margin-top: 12px;
    flex-wrap: wrap;
    justify-content: center;
  }
  .em-samples {
    display: grid;
    grid-template-columns: repeat(4, minmax(0, 1fr));
    gap: 10px;
    width: 100%;
    margin-top: 14px;
  }
  .em-card {
    display: flex;
    flex-direction: column;
    gap: 5px;
    padding: 6px;
    border-radius: 8px;
    border: 1px solid var(--border);
    background: var(--surface);
    color: var(--text);
    text-align: left;
    cursor: pointer;
    transition:
      border-color 0.16s,
      transform 0.16s,
      box-shadow 0.16s;
  }
  .em-card:hover {
    border-color: var(--accent);
    transform: translateY(-2px);
    box-shadow: var(--shadow);
  }
  .em-th {
    position: relative;
    aspect-ratio: 4 / 3;
    border-radius: 5px;
    overflow: hidden;
    background: #111;
    display: block;
  }
  .em-th img {
    width: 100%;
    height: 100%;
    object-fit: cover;
    display: block;
  }
  .em-live {
    position: absolute;
    left: 5px;
    top: 5px;
    padding: 2px 5px;
    border-radius: 4px;
    background: rgb(0 0 0 / 0.58);
    color: #fff;
    font-size: 9px;
    font-weight: 700;
    letter-spacing: 0.04em;
  }
  .em-name {
    font-size: 12px;
    font-weight: 600;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }
  .em-brand {
    font-size: 10.5px;
    color: var(--text-3);
  }
</style>
