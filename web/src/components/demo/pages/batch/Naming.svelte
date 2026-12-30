<script lang="ts">
import { useDemo } from '../../state.svelte';
import Icon from '../../ui/Icon.svelte';
import Menu from '../../ui/Menu.svelte';
import Select from '../../ui/Select.svelte';
import type { MenuItem } from '../../ui/types';

type SegType = 'name' | 'protocol' | 'date' | 'time' | 'captureDate' | 'captureTime' | 'counter' | 'literal';
interface Seg {
  id: number;
  type: SegType;
}

let { kind, ext = 'jpg' }: { kind: 'merge' | 'split'; ext?: string } = $props();
const demo = useDemo();
const t = demo.t;
const P = $derived(kind === 'merge' ? 'MergePage' : 'SplitPage');

let seq = 10;
let segs = $state<Seg[]>([{ id: 1, type: 'name' }]);
let sep = $state('_');

const LABEL: Record<SegType, string> = {
  name: 'NamingSegment_OriginalName',
  protocol: 'NamingSegment_Protocol',
  date: 'NamingSegment_SystemDate',
  time: 'NamingSegment_SystemTime',
  captureDate: 'NamingSegment_CaptureDate',
  captureTime: 'NamingSegment_CaptureTime',
  counter: 'NamingSegment_Counter',
  literal: 'NamingSegment_Literal',
};
const SAMPLE: Record<SegType, string> = {
  name: 'IMG_2407',
  protocol: 'motionphoto',
  date: '20251229',
  time: '125700',
  captureDate: '20250102',
  captureTime: '081756',
  counter: '001',
  literal: 'LivePhoto',
};

const preview = $derived(segs.length ? `${segs.map((s) => SAMPLE[s.type]).join(sep)}.${ext}` : t('NamingPreview_InvalidTemplate'));

const add = (type: SegType) => {
  segs = [...segs, { id: seq++, type }];
};
const move = (i: number, d: number) => {
  const j = i + d;
  if (j < 0 || j >= segs.length) return;
  const next = [...segs];
  [next[i], next[j]] = [next[j], next[i]];
  segs = next;
};
const remove = (i: number) => {
  segs = segs.filter((_, k) => k !== i);
};
const preset = (types: SegType[]) => {
  segs = types.map((type) => ({ id: seq++, type }));
};

const addItems = $derived<MenuItem[]>([
  { label: t(`${P}_NamingTemplate_AddName`), onclick: () => add('name') },
  ...(kind === 'merge' ? [{ label: t('MergePage_NamingTemplate_AddProtocol'), onclick: () => add('protocol') }] : []),
  { label: t(`${P}_NamingTemplate_AddDate`), onclick: () => add('date') },
  { label: t(`${P}_NamingTemplate_AddTime`), onclick: () => add('time') },
  { label: t(`${P}_NamingTemplate_AddExifDate`), onclick: () => add('captureDate') },
  { label: t(`${P}_NamingTemplate_AddExifTime`), onclick: () => add('captureTime') },
  { label: t(`${P}_NamingTemplate_AddCounter`), onclick: () => add('counter') },
  { label: t(`${P}_NamingTemplate_AddLiteral`), onclick: () => add('literal') },
]);
const presetItems = $derived<MenuItem[]>([
  { header: true, label: t('MergePage_NamingTemplate_Presets_Header') },
  { label: t(`${P}_NamingTemplate_Preset_Default`), onclick: () => preset(kind === 'merge' ? ['name', 'protocol'] : ['name']) },
  { label: t(`${P}_NamingTemplate_Preset_LivePhoto`), onclick: () => preset(['literal', 'captureDate', 'counter']) },
  { label: t(`${P}_NamingTemplate_Preset_Timestamp`), onclick: () => preset(['captureDate', 'captureTime', 'counter']) },
  {
    label: t(`${P}_NamingTemplate_Preset_Full`),
    onclick: () => preset(kind === 'merge' ? ['name', 'captureDate', 'captureTime', 'protocol'] : ['name', 'captureDate', 'captureTime']),
  },
]);
const sepOptions = $derived([
  { value: '_', label: t(`${P}_NamingTemplate_Separator_Underscore`) },
  { value: '-', label: t(`${P}_NamingTemplate_Separator_Dash`) },
  { value: '+', label: t(`${P}_NamingTemplate_Separator_Plus`) },
  { value: ' ', label: t(`${P}_NamingTemplate_Separator_Space`) },
  { value: '', label: t(`${P}_NamingTemplate_Separator_None`) },
]);
</script>

<div class="nm">
  <div class="hd">
    <span class="h">{t(`${P}_NamingTemplate_Header`)}</span>
    <span class="grow"></span>
    <button type="button" class="btn subtle sm" onclick={() => (segs = [])}><Icon name="del" size={14} />{t(`${P}_NamingTemplate_ClearBtn_Text`)}</button>
    <button type="button" class="btn subtle sm" onclick={() => preset(['name'])}><Icon name="arrowReset" size={14} />{t(`${P}_NamingTemplate_ResetBtn_Text`)}</button>
  </div>
  {#if segs.length === 0}
    <div class="emp">{t(`${P}_NamingTemplate_EmptyHint`)}</div>
  {/if}
  {#each segs as sg, i (sg.id)}
    <div class="seg-row">
      <span class="drag" title={t('Batch_Naming_DragHint.ToolTip')}><Icon name="reorderDots" size={14} /></span>
      <span class="lbl">{t(LABEL[sg.type])}{sg.type === 'literal' ? `: ${SAMPLE.literal}` : ''}</span>
      <button type="button" class="ib" disabled={i === 0} aria-label={t('Batch_Naming_MoveUp.ToolTip')} onclick={() => move(i, -1)}><Icon name="chevronUp" size={14} /></button>
      <button type="button" class="ib" disabled={i === segs.length - 1} aria-label={t('Batch_Naming_MoveDown.ToolTip')} onclick={() => move(i, 1)}>
        <Icon name="chevronDown" size={14} />
      </button>
      <button type="button" class="ib" aria-label={t('Batch_Naming_Delete.ToolTip')} onclick={() => remove(i)}><Icon name="dismiss" size={14} /></button>
    </div>
  {/each}
  <div class="two">
    <Menu items={addItems} up>
      {#snippet trigger({ toggle })}
        <button type="button" class="btn sm" onclick={toggle}><Icon name="add" size={15} />{t(`${P}_NamingTemplate_AddBtnText`)}</button>
      {/snippet}
    </Menu>
    <Menu items={presetItems} up align="right">
      {#snippet trigger({ toggle })}
        <button type="button" class="btn sm" onclick={toggle}><Icon name="textBulletList" size={15} />{t(`${P}_NamingTemplate_PresetsBtn_Text`)}</button>
      {/snippet}
    </Menu>
  </div>
  <div class="frow">
    <span class="fl">{t(`${P}_NamingTemplate_SeparatorLabel`)}</span>
    <Select value={sep} options={sepOptions} label={t(`${P}_NamingTemplate_SeparatorLabel`)} width="100%" onchange={(v) => (sep = v)} />
  </div>
  <div class="prev">
    <span class="fl">{t(`${P}_NamingTemplate_PreviewLabel`)}</span>
    <code>{preview}</code>
  </div>
</div>

<style>
  .nm {
    display: flex;
    flex-direction: column;
    gap: 6px;
  }
  .hd {
    display: flex;
    align-items: center;
    gap: 2px;
  }
  .h {
    font-weight: 600;
    font-size: 13.5px;
  }
  .grow {
    flex: 1;
  }
  .emp {
    font-size: 12px;
    color: var(--text-3);
    line-height: 1.5;
  }
  .seg-row {
    display: flex;
    align-items: center;
    gap: 4px;
    height: 32px;
    padding: 0 4px 0 6px;
    border-radius: 4px;
    background: var(--surface-2);
    border: 1px solid var(--border);
    animation: in 0.16s ease-out;
  }
  .drag {
    display: inline-flex;
    color: var(--text-3);
    cursor: grab;
  }
  .lbl {
    flex: 1;
    font-size: 12.5px;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }
  .ib {
    display: grid;
    place-items: center;
    width: 24px;
    height: 24px;
    border: 0;
    border-radius: 4px;
    background: transparent;
    color: var(--text-2);
    cursor: pointer;
  }
  .ib:hover:not(:disabled) {
    background: var(--hover);
    color: var(--text);
  }
  .ib:disabled {
    opacity: 0.35;
    cursor: default;
  }
  .two {
    display: grid;
    grid-template-columns: 1fr 1fr;
    gap: 6px;
  }
  .two :global(.menu-wrap),
  .two :global(.btn) {
    width: 100%;
  }
  .frow,
  .prev {
    display: flex;
    align-items: center;
    gap: 8px;
  }
  .fl {
    flex: none;
    font-size: 12.5px;
    color: var(--text-2);
  }
  code {
    font-family: ui-monospace, 'Cascadia Mono', Consolas, monospace;
    font-size: 12px;
    color: var(--text);
    overflow-wrap: anywhere;
  }
  @keyframes in {
    from {
      opacity: 0;
      transform: translateY(-3px);
    }
  }
</style>
