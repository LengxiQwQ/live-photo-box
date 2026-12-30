<script lang="ts">
import { samples } from '../../data';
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
            <button type="button" class="btn" onclick={() => demo.guard()}>
              <Icon name="imageMultiple" size={16} />{t('EditPage_CreateFromImagesLabel')}
            </button>
          </div>
          <button type="button" class="btn" onclick={() => samples[0] && edit.requestOpen(samples[0])}>
            <Icon name="image" size={16} />{t('EditPage_LoadFirstSample')}
          </button>
        </div>
      </div>
    {/if}
    {#if edit.inspectorOpen && !edit.maximized}
      <Inspector />
    {/if}
  </div>
  {#if !edit.maximized}<Timeline />{/if}
  {#if edit.sample && !edit.loading && !edit.maximized && demo.page === 'edit'}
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
    min-height: 0;
    padding: 2px 8px 8px 0;
  }
  .ep.max {
    padding: 0 8px 8px 8px;
  }
  .mid {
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
    max-width: 440px;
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
</style>
