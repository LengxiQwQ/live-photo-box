<script lang="ts">
import { fmtElapsed, imageName, makeRepairQueue, type RepairGroup, type RepairTag, samples } from '../data';
import { useDemo } from '../state.svelte';
import Icon from '../ui/Icon.svelte';
import Menu from '../ui/Menu.svelte';
import type { MenuItem } from '../ui/types';
import BatchHeader from './batch/BatchHeader.svelte';
import { BatchRunner } from './batch/runner.svelte';
import StatusFooter from './batch/StatusFooter.svelte';
import Thumb from './batch/Thumb.svelte';

const demo = useDemo();
const t = demo.t;
const runner = new BatchRunner();

let groups = $state<RepairGroup[]>([]);
let expanded = $state<Record<number, boolean>>({});
let typeFilter = $state<'all' | 'pair' | 'image' | 'video'>('all');
let stFilter = $state<'all' | 'perfect' | 'repair'>('all');
let customOutput = $state(false);
let msg = $state<{ key: string; args: unknown[] }>({ key: 'RepairPage_Status_Ready', args: [] });
const inputDir = demo.lang === 'zh' ? 'D:\\图片\\iPhone 导入' : 'D:\\Pictures\\iPhone import';

const TAG: Record<RepairTag, () => string> = {
  normal: () => t('Tag_Status_Normal'),
  thumbnail: () => t('Tag_ExtraThumbnail'),
  stretch: () => t('Tag_HorizontalStretch'),
  rotation: () => t('Tag_RotationLabel', 90),
  heic: () => t('RepairPage_Reason_HeicConflict'),
  videoRotation: () => t('Tag_VideoRotation', 90),
  nonApple: () => t('Tag_NonApple'),
};
const ISSUE: Partial<Record<RepairTag, string>> = {
  thumbnail: 'Repair_Issue_EmbeddedThumbnail',
  stretch: 'Repair_Issue_EmbeddedThumbnail',
  rotation: 'Repair_Issue_OrientationMismatch',
  heic: 'Repair_Issue_HeifOrientationConflict',
  videoRotation: 'Repair_Issue_VideoRotation',
};
const ACTION: Partial<Record<RepairTag, () => string>> = {
  thumbnail: () => t('Repair_Action_Thumbnail'),
  stretch: () => t('Repair_Action_Thumbnail'),
  rotation: () => t('Repair_Action_ImageRotation', 6),
  heic: () => t('Repair_Action_Heif'),
  videoRotation: () => t('Repair_Action_Rotation', 90),
};

const visible = $derived(
  groups.filter((g) => {
    if (typeFilter !== 'all' && g.kind !== typeFilter) return false;
    if (stFilter === 'perfect' && g.status !== 'perfect') return false;
    if (stFilter === 'repair' && g.status === 'perfect') return false;
    return true;
  }),
);
const stats = $derived.by(() => {
  const pairs = groups.filter((g) => g.kind === 'pair').length;
  const imgs = groups.filter((g) => g.kind === 'image').length;
  const vids = groups.filter((g) => g.kind === 'video').length;
  const photos = groups.reduce((a, g) => a + g.rows.filter((r) => r.kind === 'image').length, 0);
  const perfect = groups.filter((g) => g.status === 'perfect').length;
  const waiting = groups.filter((g) => g.status === 'waiting').length;
  const done = groups.filter((g) => g.status === 'done').length;
  const abnormal = groups.filter((g) => g.status !== 'perfect').length;
  return { pairs, imgs, vids, photos, perfect, waiting, done, abnormal, total: groups.reduce((a, g) => a + g.rows.length, 0) };
});

async function scan(force = false) {
  if (runner.busy) return;
  if (groups.length && !force) {
    demo.toast(t('Msg_QueueNotEmpty'), { kind: 'warning' });
    return;
  }
  const refreshing = groups.length > 0;
  if (refreshing) runner.reset();
  const next = makeRepairQueue();
  await runner.scan(
    next.reduce((a, g) => a + g.rows.length, 0),
    refreshing ? 1000 : 1400,
  );
  groups = next;
  msg = { key: 'RepairPage_Status_ScanDone', args: [stats.perfect, stats.waiting] };
  if (refreshing) {
    demo.toast(t('Demo_QueueRefreshed', groups.length), { kind: 'success' });
  }
}

function previewGroup(g: RepairGroup) {
  const matched = samples.find((s) => s.id === g.thumb.sample) ?? samples[0];
  if (!matched) return;
  demo.edit.load(matched);
  demo.navigate('edit');
  demo.toast(t('Demo_PreviewLoadedFmt', imageName(matched)), { kind: 'info' });
}

async function start() {
  if (runner.phase === 'running') {
    runner.stop();
    return;
  }
  if (runner.phase === 'scanning') return;
  if (!groups.length) {
    demo.toast(t('RepairPage_Msg_NoInputDirectory'), { kind: 'warning' });
    return;
  }
  if (runner.phase === 'done' || runner.phase === 'stopped') {
    for (const g of groups) {
      if (g.status !== 'perfect') {
        g.status = 'waiting';
        g.progress = 0;
      }
    }
  }
  const r = await runner.run(
    groups,
    {
      isPending: (g) => g.status === 'waiting',
      onStart: (g) => {
        g.status = 'processing';
        g.progress = 0;
      },
      onProgress: (g, p) => {
        g.progress = p;
      },
      onDone: (g) => {
        g.status = 'done';
        g.progress = 1;
      },
      onReset: (g) => {
        g.status = 'waiting';
        g.progress = 0;
      },
    },
    { concurrency: 2, min: 700, max: 1500 },
  );
  const s = stats;
  if (r === 'done') {
    msg = { key: 'Status_RepairCompletedSummary', args: [s.total, runner.elapsed, s.done, s.perfect, 0] };
    demo.toast(t('Demo_BatchCompleted', s.done), { kind: 'success' });
  } else {
    msg = { key: 'Status_RepairStoppedSummary', args: [s.total, runner.elapsed, s.done, s.perfect, 0, s.waiting] };
  }
}

function clearList() {
  if (runner.busy) return;
  groups = [];
  expanded = {};
  runner.reset();
  msg = { key: 'RepairPage_Status_Cleared', args: [] };
}

const statusOf = (g: RepairGroup, tags: RepairTag[]) => {
  if (tags.includes('nonApple')) return { cls: 'ok', text: t('Status_Perfect') };
  if (g.status === 'processing') return { cls: 'proc', text: t('Repair_Status_Processing') };
  if (g.status === 'done')
    return tags.every((x) => x === 'normal') ? { cls: 'ok', text: t('Status_Perfect') } : { cls: 'ok', text: t('Repair_Status_Completed') };
  if (tags.every((x) => x === 'normal')) return { cls: 'ok', text: t('Status_Perfect') };
  return { cls: 'pend', text: t('Repair_Status_Waiting') };
};

const filterItems = $derived<MenuItem[]>([
  { header: true, label: t('RepairPage_FilterHeaderType') },
  { label: t('RepairPage_FilterAll'), checked: typeFilter === 'all', onclick: () => (typeFilter = 'all') },
  { label: t('RepairPage_FilterPairs'), checked: typeFilter === 'pair', onclick: () => (typeFilter = 'pair') },
  { label: t('RepairPage_FilterStandaloneImg'), checked: typeFilter === 'image', onclick: () => (typeFilter = 'image') },
  { label: t('RepairPage_FilterStandaloneVid'), checked: typeFilter === 'video', onclick: () => (typeFilter = 'video') },
  { separator: true },
  { header: true, label: t('RepairPage_FilterHeaderStatus') },
  { label: t('RepairPage_FilterStatusAll'), checked: stFilter === 'all', onclick: () => (stFilter = 'all') },
  { label: t('RepairPage_FilterStatusPerfect'), checked: stFilter === 'perfect', onclick: () => (stFilter = 'perfect') },
  { label: t('RepairPage_FilterStatusRepair'), checked: stFilter === 'repair', onclick: () => (stFilter = 'repair') },
]);
const dirItems = $derived<MenuItem[]>([
  { header: true, label: `${t('RepairPage_InputLabel')} ${inputDir}` },
  { label: t('RepairPage_BrowseBtn1'), icon: 'folderOpen', onclick: () => scan(true) },
  {
    label: t('RepairPage_OpenInputBtn'),
    icon: 'open',
    onclick: () => demo.toast(t('Demo_VirtualFolderFmt', inputDir), { kind: 'info' }),
  },
  { separator: true },
  { header: true, label: t('RepairPage_OutputModeLabel') },
  { label: t('RepairPage_OutputSwitch.OffContent'), checked: !customOutput, onclick: () => (customOutput = false) },
  {
    label: t('RepairPage_OutputSwitch.OnContent'),
    checked: customOutput,
    onclick: () => {
      customOutput = true;
      demo.toast(t('Demo_VirtualFolderFmt', `${inputDir}\\Repaired`), { kind: 'info' });
    },
  },
]);
const rowMenu = (g: RepairGroup): MenuItem[] => [
  { label: t('RepairPage_Menu_Preview'), icon: 'fullScreenMaximize', onclick: () => previewGroup(g) },
  {
    label: t('RepairPage_Menu_ShowInFolder'),
    icon: 'folderOpen',
    onclick: () => demo.toast(t('Demo_VirtualFolderFmt', `${inputDir}\\${g.rows[0]?.name ?? ''}`), { kind: 'info' }),
  },
  {
    label: t('RepairPage_Menu_OpenOutput'),
    icon: 'open',
    onclick: () => demo.toast(t('Demo_VirtualFolderFmt', customOutput ? `${inputDir}\\Repaired` : inputDir), { kind: 'info' }),
  },
];

const statusText = $derived.by(() => {
  if (runner.phase === 'scanning') return t('StatusBar_Scanning_Repair', runner.scanCount, runner.scanTotal);
  if (runner.phase === 'running') return t('RepairPage_Status_Running');
  return t(msg.key, ...msg.args);
});
const progress = $derived.by(() => {
  if (runner.phase === 'scanning') return runner.scanTotal ? runner.scanCount / runner.scanTotal : 0;
  if (runner.phase === 'idle') return 0;
  if (runner.phase === 'ready') return 1;
  const todo = groups.filter((g) => g.status !== 'perfect');
  return todo.length
    ? todo.reduce((a, g) => a + (g.status === 'done' ? 1 : g.status === 'processing' ? g.progress : 0), 0) / todo.length
    : 1;
});
const timeLabel = $derived(
  runner.phase === 'idle'
    ? t('MergePage_StatusElapsedIdle')
    : runner.phase === 'scanning' || runner.phase === 'ready'
      ? t('MergePage_StatusScanElapsed', fmtElapsed(runner.scanElapsed))
      : t('MergePage_StatusElapsed', fmtElapsed(runner.elapsed)),
);
const footStats = $derived([
  { label: t('RepairPage_FooterTotal').trim(), value: stats.total },
  { label: t('RepairPage_FooterUnprocessed').trim(), value: stats.waiting, tone: 'pending' as const },
  ...(stats.done ? [{ label: t('RepairPage_FooterSuccess').trim(), value: stats.done, tone: 'ok' as const }] : []),
]);
const startLabel = $derived(
  runner.phase === 'running'
    ? t('Btn_Stop')
    : runner.phase === 'done'
      ? t('Btn_RepairDone')
      : runner.phase === 'stopped'
        ? t('Btn_RepairStopped')
        : t('Btn_StartRepair'),
);
let seqBase = $derived.by(() => {
  const m: Record<number, number> = {};
  let n = 1;
  for (const g of visible) {
    m[g.id] = n;
    n += g.rows.length;
  }
  return m;
});
</script>

<div class="rp">
  <BatchHeader icon="wrench" title={t('HomePage_RepairTitle')} subtitle={t('AboutPage_FeatureRepairDesc')}>
    <Menu items={dirItems} align="right">
      {#snippet trigger({ toggle })}
        <button type="button" class="btn" onclick={toggle}><Icon name="folder" size={16} />{t('Demo_Expand')}<Icon name="chevronDown" size={12} /></button>
      {/snippet}
    </Menu>
    <button type="button" class="btn subtle icon" aria-label={t('RepairPage_HelpBtnText')} title={t('RepairPage_HelpBtn')} onclick={() => demo.toast(t('HomePage_RepairUsage'))}>
      <Icon name="questionCircle" size={18} />
    </button>
    <button type="button" class="btn subtle icon" aria-label={t('Nav_Settings')} title={t('RepairPage_SettingsBtn')} onclick={() => demo.navigate('settings')}>
      <Icon name="settings" size={18} />
    </button>
    <span class="vsep"></span>
    <button type="button" class="btn" disabled={runner.busy} onclick={() => scan()}>
      {runner.phase === 'scanning' ? t('RepairPage_DynamicCancelText') : t('RepairPage_DynamicScanText')}
    </button>
    <button type="button" class="btn" disabled={runner.busy} onclick={clearList}><Icon name="del" size={16} />{t('Btn_ClearList')}</button>
    <button type="button" class="btn primary go" disabled={runner.phase === 'scanning'} onclick={start}>
      <Icon name={runner.phase === 'running' ? 'square' : 'wrench'} size={16} />{startLabel}
    </button>
  </BatchHeader>

  <section class="tbl card">
    <div class="stats">
      <span>{t('RepairPage_StatTotalPhotos')}<b>{stats.photos}</b></span>
      <span>{t('RepairPage_StatPaired')}<b>{stats.pairs}</b></span>
      <span>{t('RepairPage_StatThumbCorrect')}<b>{stats.perfect}</b></span>
      <span>{t('RepairPage_StatThumbError')}<b>{stats.abnormal}</b></span>
      <span>{t('RepairPage_StatStandaloneImg')}<b>{stats.imgs}</b></span>
      <span>{t('RepairPage_StatStandaloneVid')}<b>{stats.vids}</b></span>
      <span class="grow"></span>
      <Menu items={filterItems} align="right">
        {#snippet trigger({ toggle })}
          <button type="button" class="btn sm" title={t('RepairPage_FilterButton')} onclick={toggle}>
            <Icon name="filter" size={14} />
            {typeFilter === 'all' ? t('RepairPage_FilterAll') : typeFilter === 'pair' ? t('RepairPage_FilterPairs') : typeFilter === 'image' ? t('RepairPage_FilterStandaloneImg') : t('RepairPage_FilterStandaloneVid')}
            <span class="bar-sep"></span>
            {stFilter === 'all' ? t('RepairPage_FilterStatusAll') : stFilter === 'perfect' ? t('RepairPage_FilterStatusPerfect') : t('RepairPage_FilterStatusRepair')}
            <Icon name="chevronDown" size={12} />
          </button>
        {/snippet}
      </Menu>
      <button
        type="button"
        class="btn subtle icon sm"
        aria-label={t('RepairPage_ResetFilterBtn')}
        title={t('RepairPage_ResetFilterBtn')}
        onclick={() => {
          typeFilter = 'all';
          stFilter = 'all';
        }}
      >
        <Icon name="arrowClockwise" size={15} />
      </button>
    </div>
    <div class="head">
      <span class="c-seq">{t('RepairPage_ColSeq')}</span>
      <span>{t('RepairPage_ColFile')}</span>
      <span>{t('RepairPage_ColIssue')}</span>
      <span>{t('RepairPage_ColStatus')}</span>
      <span class="c-act">{t('RepairPage_ColActions')}</span>
    </div>
    <div class="list">
      {#if !groups.length}
        <div class="empty">
          <span class="e-ic"><Icon name="wrench" size={26} /></span>
          <div class="e-t">{t('RepairPage_DropHint')}</div>
          <div class="e-d">{t('RepairPage_EmptyQueueDesc')}</div>
          <button type="button" class="btn primary" disabled={runner.busy} onclick={() => scan()}>
            {#if runner.phase === 'scanning'}<span class="spin"></span>{runner.scanCount} / {runner.scanTotal}{:else}<Icon name="search" size={15} />{t('RepairPage_ScanBtn')}{/if}
          </button>
        </div>
      {:else}
        {#each visible as g (g.id)}
          <div class="grp" class:open={expanded[g.id]}>
            <div class="thumbcol" style:grid-row="1 / span {g.rows.length}"><Thumb thumb={g.thumb} live={g.live} size={46} /></div>
              {#each g.rows as r, ri (r.name)}
                {@const st = statusOf(g, r.tags)}
                <div class="r" class:next={ri > 0} style:--row={ri + 1}>
                  <span class="c-seq">{seqBase[g.id] + ri}</span>
                  <span class="fname"><span class="ti {r.kind}"><Icon name={r.kind === 'image' ? 'image' : 'video'} size={14} /></span>{r.name}</span>
                  <button type="button" class="diag" aria-expanded={!!expanded[g.id]} onclick={() => (expanded[g.id] = !expanded[g.id])}>
                    {#each r.tags as tg (tg)}<span class="tag" class:bad={tg !== 'normal' && tg !== 'nonApple'}>[{TAG[tg]()}]</span>{/each}
                  </button>
                  <span class="st {st.cls}">
                    <span class="line"><span class="dot"></span>{st.text}</span>
                    {#if g.status === 'processing'}<span class="pbar"><span class="pfill" style:transform="scaleX({g.progress})"></span></span>{/if}
                  </span>
                  <span class="c-act">
                    <button
                      type="button"
                      class="btn subtle icon sm"
                      aria-label={t('RepairPage_Action_ShowInFolder')}
                      title={t('RepairPage_TipFolder')}
                      onclick={() => demo.toast(t('Demo_VirtualFolderFmt', `${inputDir}\\${r.name}`), { kind: 'info' })}
                    >
                      <Icon name="folder" size={15} />
                    </button>
                    <Menu items={rowMenu(g)} align="right">
                      {#snippet trigger({ toggle })}
                        <button type="button" class="btn subtle icon sm" aria-label={t('RepairPage_Action_More')} onclick={toggle}><Icon name="moreHorizontal" size={15} /></button>
                      {/snippet}
                    </Menu>
                  </span>
                </div>
              {/each}
              {#if expanded[g.id]}
                {@const tags = g.rows.flatMap((r) => r.tags).filter((x) => ISSUE[x])}
                <div class="detail" style:grid-row={g.rows.length + 1}>
                  <div class="d-h">{t('Demo_DiagDetails')}</div>
                  {#if tags.length}
                    <ul>
                      {#each [...new Set(tags)] as tg (tg)}<li>{t(ISSUE[tg] as string)}</li>{/each}
                    </ul>
                    <div class="d-h">{t('Demo_PlannedActions')}</div>
                    <ul>
                      {#each [...new Set(tags)] as tg (tg)}<li>{ACTION[tg]?.()}</li>{/each}
                    </ul>
                    <div class="d-o">
                      {g.status === 'done' ? t('Repair_Outcome_success') : t('Repair_ActionState_planned')}
                    </div>
                  {:else}
                    <div class="d-o">
                      {g.rows.some((r) => r.tags.includes('nonApple')) ? t('RepairPage_Reason_OtherDevice') : t('Repair_Outcome_healthy')}
                    </div>
                  {/if}
                </div>
              {/if}
          </div>
        {/each}
      {/if}
    </div>
  </section>

  <StatusFooter {progress} text={statusText} stats={footStats} time={timeLabel} />
</div>

<style>
  .rp {
    flex: 1;
    display: flex;
    flex-direction: column;
    gap: 8px;
    min-height: 0;
    padding: 2px 8px 8px 0;
  }
  .rp :global(.btn.go) {
    min-width: 116px;
  }
  .tbl {
    flex: 1;
    min-height: 0;
    display: flex;
    flex-direction: column;
    overflow: hidden;
  }
  .stats {
    display: flex;
    align-items: center;
    gap: 16px;
    min-height: 46px;
    padding: 6px 12px 6px 14px;
    font-size: 12px;
    color: var(--text-2);
    border-bottom: 1px solid var(--divider);
    white-space: nowrap;
  }
  .stats b {
    margin-left: 8px;
    font-weight: 500;
    color: var(--text);
  }
  .grow {
    flex: 1;
  }
  .bar-sep {
    width: 1px;
    height: 12px;
    margin: 0 2px;
    background: var(--border-strong);
  }
  .head,
  .grp {
    display: grid;
    grid-template-columns: 36px 58px minmax(0, 1.25fr) minmax(0, 1fr) 150px 72px;
    align-items: center;
    column-gap: 10px;
  }
  .head {
    height: 30px;
    padding: 0 14px;
    font-size: 12px;
    font-weight: 600;
    color: var(--text-2);
    border-bottom: 1px solid var(--divider);
  }
  .head > :nth-child(2) {
    grid-column: 3;
  }
  .c-seq {
    text-align: center;
    font-size: 12px;
    color: var(--text-2);
    font-variant-numeric: tabular-nums;
  }
  .c-act {
    display: flex;
    justify-content: flex-end;
    gap: 2px;
  }
  .list {
    flex: 1;
    min-height: 0;
    overflow-y: auto;
    padding: 0 14px;
  }
  .grp {
    grid-auto-rows: minmax(40px, auto);
    padding: 8px 0;
    border-bottom: 1px solid var(--divider);
    animation: in 0.22s ease-out both;
  }
  .thumbcol {
    grid-column: 2;
    align-self: center;
  }
  .r {
    display: contents;
  }
  .r > * {
    grid-row: var(--row);
  }
  .r > .c-seq {
    grid-column: 1;
  }
  .r > .fname {
    grid-column: 3;
  }
  .r > .diag {
    grid-column: 4;
    justify-self: start;
  }
  .r > .st {
    grid-column: 5;
  }
  .r > .c-act {
    grid-column: 6;
  }
  .r.next > * {
    border-top: 1px dashed var(--divider);
    align-self: stretch;
    display: flex;
    align-items: center;
  }
  .r.next > .st {
    flex-direction: column;
    align-items: flex-start;
    justify-content: center;
  }
  .r.next > .c-seq {
    justify-content: center;
  }
  .fname {
    display: flex;
    align-items: center;
    gap: 6px;
    font-size: 13px;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }
  .ti {
    display: inline-flex;
  }
  .ti.image {
    color: #e0603a;
  }
  .ti.video {
    color: #8a56d8;
  }
  .diag {
    display: flex;
    flex-wrap: wrap;
    gap: 4px;
    padding: 4px 6px;
    margin-left: -6px;
    border: 0;
    border-radius: 4px;
    background: transparent;
    text-align: left;
    font-size: 12.5px;
    cursor: pointer;
  }
  .diag:hover {
    background: var(--hover);
  }
  .tag.bad {
    color: var(--warning);
  }
  .st {
    display: flex;
    flex-direction: column;
    gap: 4px;
    font-size: 12.5px;
  }
  .line {
    display: inline-flex;
    align-items: center;
    gap: 6px;
  }
  .line .dot {
    width: 6px;
    height: 6px;
  }
  .st.ok {
    color: var(--success);
  }
  .st.pend .dot {
    color: var(--pending-dot);
  }
  .st.proc .dot {
    color: var(--accent);
  }
  .pbar {
    display: block;
    width: 100px;
    height: 3px;
    border-radius: 2px;
    background: var(--surface-3);
    overflow: hidden;
  }
  .pfill {
    display: block;
    height: 100%;
    background: var(--accent);
    transform-origin: left;
  }
  .detail {
    grid-column: 3 / -1;
    margin: 6px 0 4px;
    padding: 10px 12px;
    border-radius: 6px;
    background: var(--surface-2);
    font-size: 12.5px;
    animation: in 0.18s ease-out;
  }
  .d-h {
    font-weight: 600;
    margin-bottom: 4px;
  }
  .detail ul {
    margin: 0 0 8px;
    padding-left: 18px;
    color: var(--text-2);
    line-height: 1.6;
  }
  .d-o {
    color: var(--text-2);
  }
  .empty {
    display: flex;
    flex-direction: column;
    align-items: center;
    justify-content: center;
    gap: 6px;
    min-height: 100%;
    padding: 24px;
    text-align: center;
  }
  .e-ic {
    display: grid;
    place-items: center;
    width: 56px;
    height: 56px;
    margin-bottom: 8px;
    border-radius: 50%;
    background: var(--surface-3);
  }
  .e-t {
    font-weight: 600;
    font-size: 14px;
  }
  .e-d {
    max-width: 520px;
    font-size: 12.5px;
    color: var(--text-2);
    line-height: 1.55;
  }
  .empty :global(.btn) {
    margin-top: 10px;
    min-width: 140px;
  }
  .spin {
    width: 13px;
    height: 13px;
    border-radius: 50%;
    border: 2px solid color-mix(in srgb, var(--on-primary) 35%, transparent);
    border-top-color: var(--on-primary);
    animation: spin 0.8s linear infinite;
  }
  @keyframes spin {
    to {
      transform: rotate(360deg);
    }
  }
  @keyframes in {
    from {
      opacity: 0;
      transform: translateY(4px);
    }
  }
</style>
