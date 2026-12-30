<script lang="ts">
import {
  fmtBytes,
  fmtElapsed,
  imageName,
  type LooseItem,
  type MergeTask,
  makeMergeQueue,
  makeSplitQueue,
  type SplitTask,
  samples,
  type TaskStatus,
} from '../../data';
import { useDemo } from '../../state.svelte';
import Icon from '../../ui/Icon.svelte';
import Menu from '../../ui/Menu.svelte';
import Select from '../../ui/Select.svelte';
import type { MenuItem } from '../../ui/types';
import BatchHeader from './BatchHeader.svelte';
import Naming from './Naming.svelte';
import { BatchRunner } from './runner.svelte';
import StatusFooter from './StatusFooter.svelte';
import Thumb from './Thumb.svelte';

let { kind }: { kind: 'merge' | 'split' } = $props();

type Row = (MergeTask | SplitTask) & { kind: 'merge' | 'split' };

const demo = useDemo();
const t = demo.t;
const P = $derived(kind === 'merge' ? 'MergePage' : 'SplitPage');
const isMerge = $derived(kind === 'merge');
const runner = new BatchRunner();

let tasks = $state<Row[]>([]);
let loose = $state<LooseItem[]>([]);
const baseDir = demo.lang === 'zh' ? 'D:\\图片\\相册\\2025' : 'D:\\Pictures\\Album\\2025';
let inputDir = $state(baseDir);
let outputDir = $state('');
$effect.pre(() => {
  if (!outputDir) outputDir = `${baseDir}\\${t(kind === 'merge' ? 'OutputDir_LivePhotos' : 'OutputDir_SplitPhotos')}`;
});
let match = $state(kind === 'merge' ? 'filename' : 'all');
let protocol = $state(kind === 'merge' ? 'v2' : 'none');
let format = $state(kind === 'merge' ? 'MergePage_OutputFormat_JPEG_MP4' : 'SplitPage_OutputFormat_Default');
let after = $state('none');
let search = $state('');
let sortKey = $state('name');
let asc = $state(true);
let statusFilter = $state<'all' | TaskStatus>('all');
let looseOpen = $state(false);
let msg = $state<{ key: string; args: unknown[] }>({ key: kind === 'merge' ? 'Status_Init' : 'SplitPage_Status_Ready', args: [] });

// ---------- options ----------
const matchOptions = $derived(
  isMerge
    ? ['Filename', 'Apple', 'Vivo', 'Strict'].map((k) => ({ value: k.toLowerCase(), label: t(`MergePage_Pairing_${k}`) }))
    : [
        ['all', 'All'],
        ['Google Motion Photo (V2)', 'V2'],
        ['Google Micro Video (V1)', 'V1'],
        ['HUAWEI Moving Photo', 'Huawei'],
        ['Samsung Motion Photo', 'Samsung'],
        ['OPPO O-Live Photo', 'Oppo'],
        ['vivo Live Photo', 'Vivo'],
        ['fusion', 'Fusion'],
        ['apple', 'Apple'],
        ['filename', 'Filename'],
      ].map(([v, k]) => ({ value: v, label: t(`SplitPage_Match_${k}`) })),
);
const protocolOptions = $derived(
  isMerge
    ? [
        ['v2', 'V2'],
        ['v1', 'V1'],
        ['samsung', 'Samsung'],
        ['huawei', 'Huawei'],
        ['oppo', 'Oppo'],
        ['vivo', 'Vivo'],
        ['fusion', 'Fusion'],
      ].map(([v, k]) => ({ value: v, label: t(`MergePage_Protocol_${k}`) }))
    : [
        ['none', 'None'],
        ['apple', 'Apple'],
        ['vivo', 'Vivo'],
      ].map(([v, k]) => ({ value: v, label: t(`SplitPage_Protocol_${k}`) })),
);
const FORMAT_HINT: Record<string, string> = {
  MergePage_OutputFormat_JPEG_MP4: 'MergePage_FormatHint_BestCompat',
  MergePage_OutputFormat_HEIC_MP4: 'MergePage_FormatHint_GoodCompat',
  MergePage_OutputFormat_HEIC_MP4_H265: 'MergePage_FormatHint_Efficient',
  MergePage_OutputFormat_JPEG_MOV: 'MergePage_FormatHint_HEVC',
  MergePage_OutputFormat_HEIC_MOV: 'MergePage_FormatHint_HEVC',
  SplitPage_OutputFormat_Default: 'SplitPage_FormatHint_Default',
  SplitPage_OutputFormat_JpgMp4: 'SplitPage_FormatHint_JpgMp4',
  SplitPage_OutputFormat_JpgMov: 'SplitPage_FormatHint_JpgMov',
  SplitPage_OutputFormat_HeicMov: 'SplitPage_FormatHint_HeicMov',
};
const formatKeys = $derived(
  isMerge
    ? protocol === 'v1'
      ? ['MergePage_OutputFormat_JPEG_MP4']
      : [
          'MergePage_OutputFormat_JPEG_MP4',
          'MergePage_OutputFormat_HEIC_MP4',
          'MergePage_OutputFormat_HEIC_MP4_H265',
          'MergePage_OutputFormat_JPEG_MOV',
          'MergePage_OutputFormat_HEIC_MOV',
        ]
    : [
        'SplitPage_OutputFormat_Default',
        'SplitPage_OutputFormat_JpgMp4',
        'SplitPage_OutputFormat_JpgMov',
        'SplitPage_OutputFormat_HeicMov',
      ],
);
const formatOptions = $derived(formatKeys.map((k) => ({ value: k, label: t(k) })));
$effect(() => {
  if (!formatKeys.includes(format)) format = formatKeys[0];
});
const afterOptions = $derived(
  ['NoAction', 'RecycleBin', 'MoveToDir'].map((k) => ({ value: k === 'NoAction' ? 'none' : k, label: t(`${P}_AfterCompletion_${k}`) })),
);
const sortOptions = $derived(
  isMerge
    ? [
        ['name', 'Name'],
        ['img', 'ImageSize'],
        ['vid', 'VideoSize'],
        ['total', 'TotalSize'],
        ['date', 'Date'],
      ].map(([v, k]) => ({ value: v, label: t(`MergePage_Sort_${k}`) }))
    : [
        ['name', 'Name'],
        ['total', 'Size'],
        ['date', 'Date'],
      ].map(([v, k]) => ({ value: v, label: t(`SplitPage_Sort_${k}`) })),
);

// ---------- derived rows ----------
const nameOf = (r: Row) => ('base' in r ? `${r.base}.${r.imgExt}` : r.name);
const sizeOf = (r: Row, k: string) => {
  if ('base' in r) return k === 'img' ? r.imgBytes : k === 'vid' ? r.vidBytes : r.imgBytes + r.vidBytes;
  return r.bytes;
};
const rows = $derived.by(() => {
  const q = search.trim().toLowerCase();
  let list = tasks.filter((r) => {
    if (statusFilter !== 'all' && r.status !== statusFilter) return false;
    if (!isMerge && match !== 'all' && 'protocol' in r && matchOptions.some((o) => o.value === r.protocol) && r.protocol !== match)
      return false;
    if (q && !nameOf(r).toLowerCase().includes(q) && !('base' in r && `${r.base}.${r.vidExt}`.toLowerCase().includes(q))) return false;
    return true;
  });
  const dir = asc ? 1 : -1;
  list = [...list].sort((a, b) => {
    if (sortKey === 'name') return nameOf(a).localeCompare(nameOf(b), undefined, { numeric: true }) * dir;
    if (sortKey === 'date') return (a.mtime - b.mtime) * dir;
    return (sizeOf(a, sortKey) - sizeOf(b, sortKey)) * dir;
  });
  return list;
});
const counts = $derived.by(() => {
  let pending = 0;
  let ok = 0;
  let fail = 0;
  let processing = 0;
  for (const r of tasks) {
    if (r.status === 'pending') pending++;
    else if (r.status === 'success') ok++;
    else if (r.status === 'failed') fail++;
    else processing++;
  }
  return { pending, ok, fail, processing, total: tasks.length };
});

// ---------- actions ----------
async function scan(force = false) {
  if (runner.phase === 'running' || runner.phase === 'scanning') return;
  if (tasks.length && !force) {
    demo.toast(t('Msg_QueueNotEmpty'), { kind: 'warning' });
    return;
  }
  const refreshing = tasks.length > 0;
  if (refreshing) runner.reset();
  const gen = isMerge ? makeMergeQueue() : makeSplitQueue();
  const totalFiles = isMerge ? gen.tasks.length * 2 + gen.loose.length : gen.tasks.length + gen.loose.length;
  await runner.scan(totalFiles, refreshing ? 1000 : 1500);
  tasks = gen.tasks.map((x) => ({ ...x, kind }) as Row);
  loose = gen.loose;
  msg = isMerge ? { key: 'Status_ScanDone', args: [tasks.length] } : { key: 'SplitPage_Status_ScanDone', args: [tasks.length] };
  if (refreshing) {
    demo.toast(t('Demo_QueueRefreshed', tasks.length), { kind: 'success' });
  }
}

function previewRow(r: Row) {
  const matched = samples.find((s) => s.id === r.thumb.sample) ?? samples[0];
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
  if (!tasks.length) {
    demo.toast(t('Msg_EmptyQueue'), { kind: 'warning' });
    return;
  }
  if (runner.phase === 'done' || runner.phase === 'stopped') {
    for (const item of tasks) {
      item.status = 'pending';
      item.progress = 0;
    }
  }
  const result = await runner.run(tasks, {
    isPending: (r) => r.status === 'pending',
    onStart: (r) => {
      r.status = 'processing';
      r.progress = 0;
    },
    onProgress: (r, p) => {
      r.progress = p;
    },
    onDone: (r) => {
      r.status = 'success';
      r.progress = 1;
    },
    onReset: (r) => {
      r.status = 'pending';
      r.progress = 0;
    },
  });
  const c = counts;
  const secs = runner.elapsed;
  if (result === 'done') {
    msg = { key: isMerge ? 'Status_MergeCompletedSummary' : 'Status_SplitCompletedSummary', args: [c.total, secs, c.ok, c.fail] };
    demo.toast(t('Demo_BatchCompleted', c.ok), { kind: 'success' });
  } else {
    msg = { key: isMerge ? 'Status_MergeStoppedSummary' : 'Status_SplitStoppedSummary', args: [c.total, secs, c.ok, c.fail, c.pending] };
  }
}

function clearList() {
  if (runner.busy) return;
  tasks = [];
  loose = [];
  runner.reset();
  msg = { key: isMerge ? 'Status_Cleared' : 'SplitPage_Status_Cleared', args: [] };
}

const removeRow = (id: number) => {
  tasks = tasks.filter((r) => r.id !== id);
};

const statusText = $derived.by(() => {
  if (runner.phase === 'scanning')
    return t(isMerge ? 'StatusBar_Scanning_Merge' : 'StatusBar_Scanning_Split', runner.scanCount, runner.scanTotal);
  if (runner.phase === 'running') {
    const pct = counts.total ? Math.round(((counts.ok + counts.fail) / counts.total) * 100) : 0;
    const procFiles = t(isMerge ? 'MergePage_StatusProcessing' : 'SplitPage_StatusProcessing', counts.processing).replace(
      /^(处理中|Processing)\s*[:：]\s*/i,
      '',
    );
    return `${t('StatusBar_ProcessProgressLabel', pct)} · ${procFiles}`;
  }
  return t(msg.key, ...msg.args);
});
const progress = $derived.by(() => {
  if (runner.phase === 'scanning') return runner.scanTotal ? runner.scanCount / runner.scanTotal : 0;
  if (runner.phase === 'idle') return 0;
  if (runner.phase === 'ready') return 1;
  return counts.total
    ? (counts.ok + counts.fail + tasks.reduce((a, r) => a + (r.status === 'processing' ? r.progress : 0), 0)) / counts.total
    : 0;
});
const timeLabel = $derived.by(() => {
  if (runner.phase === 'idle') return t(`${P}_StatusElapsedIdle`);
  if (runner.phase === 'scanning' || runner.phase === 'ready') return t(`${P}_StatusScanElapsed`, fmtElapsed(runner.scanElapsed));
  return t(`${P}_StatusElapsed`, fmtElapsed(runner.elapsed));
});
const footStats = $derived.by(() => {
  const out: Array<{ label: string; value: number; tone?: 'neutral' | 'pending' | 'ok' | 'fail' }> = [
    { label: t(`${P}_FooterTotal`).trim(), value: counts.total },
    { label: t(`${P}_FooterUnprocessed`).trim(), value: counts.pending, tone: 'pending' },
  ];
  if (counts.ok) out.push({ label: t(`${P}_FooterSuccess`).trim(), value: counts.ok, tone: 'ok' });
  if (counts.fail) out.push({ label: t(`${P}_FooterFailed`).trim(), value: counts.fail, tone: 'fail' });
  return out;
});

const startLabel = $derived(
  runner.phase === 'running'
    ? t('Btn_Stop')
    : runner.phase === 'done'
      ? t(isMerge ? 'Btn_MergeDone' : 'Btn_SplitDone')
      : runner.phase === 'stopped'
        ? t(isMerge ? 'Btn_MergeStopped' : 'Btn_SplitStopped')
        : t(isMerge ? 'Btn_StartMerge' : 'Btn_StartSplit'),
);

const statusLabel = (s: TaskStatus) => {
  if (isMerge)
    return {
      pending: t('Task_Pending'),
      processing: t('MergePage_Task_Processing'),
      success: t('Task_Success'),
      failed: t('MergePage_Task_Failed'),
    }[s];
  return {
    pending: t('SplitPage_Task_Pending'),
    processing: t('SplitPage_Task_Processing'),
    success: t('SplitPage_Task_Success'),
    failed: t('SplitPage_Task_Failed'),
  }[s];
};
const looseReason = (r: LooseItem['reason']) =>
  t(r === 'unpaired' ? 'ScanStatus_Unpaired' : r === 'unsupported' ? 'ScanStatus_Unsupported' : 'ScanStatus_NotSelected');

const filterItems = $derived<MenuItem[]>(
  (['all', 'pending', 'success', 'failed'] as const).map((f) => ({
    label: t(`${P}_Filter_${f === 'all' ? 'All' : f === 'pending' ? 'Pending' : f === 'success' ? 'Success' : 'Failed'}`),
    checked: statusFilter === f,
    onclick: () => (statusFilter = f),
  })),
);
const rowMenu = (r: Row): MenuItem[] => [
  { label: t(`${P}_Menu_Preview`), icon: 'fullScreenMaximize', onclick: () => previewRow(r) },
  {
    label: t(`${P}_Menu_ShowInFolder`),
    icon: 'folderOpen',
    onclick: () => demo.toast(t('Demo_VirtualFolderFmt', `${inputDir}\\${nameOf(r)}`), { kind: 'info' }),
  },
  {
    label: t(`${P}_Menu_OpenOutput`),
    icon: 'open',
    disabled: r.status !== 'success',
    onclick: () => demo.toast(t('Demo_VirtualFolderFmt', outputDir), { kind: 'info' }),
  },
  { separator: true },
  { label: t(`${P}_Menu_Delete`), icon: 'del', disabled: runner.busy, onclick: () => removeRow(r.id) },
];
const hint = $derived(t(FORMAT_HINT[format] ?? 'MergePage_FormatHint_BestCompat'));
</script>

<div class="qp">
  <BatchHeader icon={isMerge ? 'arrowShuffle' : 'cut'} title={t(`${P}_PageTitle`)} subtitle={t(`${P}_PageSubtitle`)}>
    <button type="button" class="btn subtle icon" title={t(`${P}_HelpBtn`)} aria-label={t(`${P}_HelpBtnText`)} onclick={() => demo.toast(t(isMerge ? 'HomePage_MergeUsage' : 'HomePage_SplitUsage'))}>
      <Icon name="questionCircle" size={18} />
    </button>
    {#if isMerge}
      <button type="button" class="btn subtle icon" title={t('MergePage_SettingsBtn')} aria-label={t('Nav_Settings')} onclick={() => demo.navigate('settings')}>
        <Icon name="settings" size={18} />
      </button>
    {/if}
    <span class="vsep"></span>
    <button type="button" class="btn" disabled={runner.busy} title={t(`${P}_AddFilesBtn`)} onclick={() => scan(true)}>
      <Icon name="documentAdd" size={16} />{t(`${P}_AddFilesBtn_Text`)}
    </button>
    <button type="button" class="btn" disabled={runner.busy} onclick={clearList}><Icon name="del" size={16} />{t('Btn_ClearList')}</button>
    <button type="button" class="btn primary go" disabled={runner.phase === 'scanning'} onclick={start}>
      <Icon name={runner.phase === 'running' ? 'square' : runner.phase === 'done' ? 'checkmark' : 'play'} size={16} />{startLabel}
    </button>
  </BatchHeader>

  <div class="cols">
    <aside class="cfg card">
      <div class="sec">
        <div class="hd">
          <span class="h"><Icon name="folder" size={16} />{t(`${P}_InputOutputHeader`)}</span>
          <button type="button" class="btn sm primary" disabled={runner.busy} onclick={() => scan()}>
            {runner.phase === 'scanning' ? t(`${P}_DynamicCancelText`) : t(`${P}_DynamicScanText`)}
          </button>
        </div>
        <div class="lrow">
          <span>{t(`${P}_InputLabel`)}</span>
          <span class="grow"></span>
          <button
            type="button"
            class="btn subtle icon sm"
            aria-label={t(`${P}_OpenInputBtn`)}
            title={t(`${P}_OpenInputBtn.ToolTipService.ToolTip`)}
            onclick={() => demo.toast(t('Demo_VirtualFolderFmt', inputDir), { kind: 'info' })}
          >
            <Icon name="open" size={15} />
          </button>
          <button type="button" class="btn sm" disabled={runner.busy} onclick={() => scan(true)}>{t(`${P}_BrowseBtn1`)}</button>
        </div>
        <input
          class="field"
          name="batchInputDir"
          aria-label={t(`${P}_InputLabel`)}
          bind:value={inputDir}
          placeholder={t(`${P}_InputBox.PlaceholderText`)}
          spellcheck="false"
        />
        <div class="lrow">
          <span>{t(`${P}_OutputLabel`)}</span>
          <span class="grow"></span>
          <button
            type="button"
            class="btn subtle icon sm"
            aria-label={t(`${P}_OpenOutputBtn`)}
            title={t(`${P}_OpenOutputBtn.ToolTipService.ToolTip`)}
            onclick={() => demo.toast(t('Demo_VirtualFolderFmt', outputDir), { kind: 'info' })}
          >
            <Icon name="open" size={15} />
          </button>
          <button
            type="button"
            class="btn sm"
            onclick={() => demo.toast(t('Demo_VirtualFolderFmt', outputDir), { kind: 'info' })}
          >
            {t(`${P}_BrowseBtn2`)}
          </button>
        </div>
        <input
          class="field"
          name="batchOutputDir"
          aria-label={t(`${P}_OutputLabel`)}
          bind:value={outputDir}
          placeholder={t(`${P}_OutputBox.PlaceholderText`)}
          spellcheck="false"
        />
        <div class="frow">
          <span class="fl">{t(isMerge ? 'MergePage_PairingMethodLabel' : 'SplitPage_MatchMethodLabel')}</span>
          <Select value={match} options={matchOptions} label={t(isMerge ? 'MergePage_PairingMethodLabel' : 'SplitPage_MatchMethodLabel')} width="100%" onchange={(v) => (match = v)} />
        </div>
      </div>
      <div class="sec">
        <span class="h"><Icon name="settings" size={16} />{t(`${P}_ConfigHeader`)}</span>
        <span class="fl">{t(`${P}_ProtocolLabel`)}</span>
        <Select value={protocol} options={protocolOptions} label={t(`${P}_ProtocolLabel`)} width="100%" onchange={(v) => (protocol = v)} />
        <span class="fl">{t(`${P}_OutputFormatLabel`)}</span>
        <Select value={format} options={formatOptions} label={t(`${P}_OutputFormatLabel`)} width="100%" onchange={(v) => (format = v)} />
        <div class="hint"><Icon name="info" size={14} />{hint}</div>
      </div>
      <div class="sec">
        <Naming {kind} />
      </div>
      <div class="sec last">
        <span class="fl">{t(`${P}_AfterCompletionLabel`)}</span>
        <Select value={after} options={afterOptions} label={t(`${P}_AfterCompletionLabel`)} width="100%" onchange={(v) => (after = v)} />
      </div>
    </aside>

    <section class="queue card">
      <div class="qhead">
        <span class="qt">{t(`${P}_QueueHeader`)}</span>
        <span class="qs">{t('QueueStats_Tasks', tasks.length)}<span class="bar-sep"></span>{t('QueueStats_Unselected', loose.length)}</span>
        <span class="grow"></span>
        <input
          class="field search"
          name="batchSearch"
          type="search"
          bind:value={search}
          placeholder={t(`${P}_SearchBox.PlaceholderText`)}
          aria-label={t(`${P}_SearchBox.PlaceholderText`)}
        />
        <Select value={sortKey} options={sortOptions} label={t('Batch_SortDirection.ToolTip')} width="136px" onchange={(v) => (sortKey = v)} />
        <button type="button" class="btn icon" title={t('Batch_SortDirection.ToolTip')} aria-label={t('Batch_SortDirection.ToolTip')} onclick={() => (asc = !asc)}>
          <Icon name={asc ? 'arrowUp' : 'arrowDown'} size={16} />
        </button>
        <Menu items={filterItems} align="right">
          {#snippet trigger({ toggle })}
            <button type="button" class="btn icon" class:active={statusFilter !== 'all'} title={t('Batch_StatusFilter.ToolTip')} aria-label={t('Batch_StatusFilter.ToolTip')} onclick={toggle}>
              <Icon name="filter" size={16} />
            </button>
          {/snippet}
        </Menu>
      </div>
      <div class="cols-h">
        <span class="c-seq">{t(`${P}_ColSeq`)}</span>
        <span class="c-file">{t(`${P}_ColFile`)}</span>
        <span class="c-size">{t(`${P}_ColSize`)}</span>
        <span class="c-st">{t(`${P}_ColStatus`)}</span>
        <span class="c-act">{t(`${P}_ColActions`)}</span>
      </div>
      <div class="list">
        {#if !tasks.length}
          <div class="empty">
            <span class="e-ic"><Icon name={isMerge ? 'imageMultiple' : 'live'} size={26} /></span>
            <div class="e-t">{t(`${P}_EmptyQueueTitle`)}</div>
            <div class="e-d">{t(`${P}_EmptyQueueDesc`)}</div>
            <div class="e-d dim">{t(`${P}_EmptyQueueDragHint`)}</div>
            <button type="button" class="btn primary" disabled={runner.busy} onclick={() => scan()}>
              {#if runner.phase === 'scanning'}<span class="spin"></span>{runner.scanCount} / {runner.scanTotal}{:else}<Icon name="search" size={15} />{t(`${P}_DynamicScanText`)}{/if}
            </button>
          </div>
        {:else}
          {#each rows as r, i (r.id)}
            <div class="row" class:proc={r.status === 'processing'}>
              <span class="c-seq">{i + 1}</span>
              <span class="c-file">
                <Thumb thumb={r.thumb} />
                <span class="names">
                  {#if 'base' in r}
                    <span class="fn"><span class="ti img"><Icon name="image" size={14} /></span>{r.base}.{r.imgExt}</span>
                    <span class="fn"><span class="ti vid"><Icon name="video" size={14} /></span>{r.base}.{r.vidExt}</span>
                  {:else}
                    <span class="fn"><span class="ti img"><Icon name="image" size={14} /></span>{r.name}</span>
                    <span class="proto">{r.protocol}</span>
                  {/if}
                </span>
              </span>
              <span class="c-size">
                {#if 'base' in r}<span>{fmtBytes(r.imgBytes)}</span><span>{fmtBytes(r.vidBytes)}</span>{:else}<span>{fmtBytes(r.bytes)}</span>{/if}
              </span>
              <span class="c-st st-{r.status}">
                <span class="st-line"><span class="dot"></span>{statusLabel(r.status)}</span>
                {#if r.status === 'processing'}
                  <span class="pbar"><span class="pfill" style:transform="scaleX({r.progress})"></span></span>
                {/if}
              </span>
              <span class="c-act">
                <button type="button" class="btn subtle icon sm" disabled={runner.busy} aria-label={t(`${P}_TaskDeleteButton`)} title={t(`${P}_TaskDeleteButton`)} onclick={() => removeRow(r.id)}>
                  <Icon name="dismiss" size={15} />
                </button>
                <Menu items={rowMenu(r)} align="right">
                  {#snippet trigger({ toggle })}
                    <button type="button" class="btn subtle icon sm" aria-label={t('Batch_MoreActions.ToolTip')} onclick={toggle}><Icon name="moreHorizontal" size={15} /></button>
                  {/snippet}
                </Menu>
              </span>
            </div>
          {:else}
            <div class="none">{t('EditPage_FilterEmptyHint')}</div>
          {/each}
        {/if}
      </div>
      <div class="loose" class:open={looseOpen}>
        <div class="lhead">
          <Icon name="info" size={15} />
          <span class="lt">{t('Demo_Unselected')}</span>
          <span class="cnt">{loose.length}</span>
          <span class="grow"></span>
          <button type="button" class="btn sm" disabled={!loose.length} aria-expanded={looseOpen} onclick={() => (looseOpen = !looseOpen)}>
            {looseOpen ? t('Demo_Collapse') : t('Demo_Expand')}<Icon name={looseOpen ? 'chevronUp' : 'chevronDown'} size={12} />
          </button>
        </div>
        {#if looseOpen && loose.length}
          <div class="llist">
            {#each loose as l, i (l.id)}
              <div class="lrow2">
                <span class="c-seq">{i + 1}</span>
                <Thumb thumb={l.thumb} live={false} size={36} />
                <span class="lname">{l.name}</span>
                <span class="lsize">{fmtBytes(l.bytes)}</span>
                <span class="lst"><span class="dot"></span>{looseReason(l.reason)}</span>
              </div>
            {/each}
          </div>
        {/if}
      </div>
    </section>
  </div>

  <StatusFooter {progress} text={statusText} stats={footStats} time={timeLabel} />
</div>

<style>
  .qp {
    flex: 1;
    display: flex;
    flex-direction: column;
    gap: 8px;
    min-height: 0;
    padding: 2px 8px 8px 0;
  }
  .qp :global(.btn.go) {
    min-width: 116px;
  }
  .cols {
    flex: 1;
    display: flex;
    gap: 8px;
    min-height: 0;
  }
  .cfg {
    width: clamp(270px, 25%, 320px);
    flex: none;
    overflow-y: auto;
    padding: 0 12px;
  }
  .sec {
    display: flex;
    flex-direction: column;
    gap: 7px;
    padding: 12px 0;
    border-bottom: 1px solid var(--divider);
  }
  .sec.last {
    border-bottom: 0;
  }
  .hd {
    display: flex;
    align-items: center;
    justify-content: space-between;
  }
  .h {
    display: inline-flex;
    align-items: center;
    gap: 6px;
    font-weight: 600;
    font-size: 13.5px;
  }
  .lrow {
    display: flex;
    align-items: center;
    gap: 4px;
    font-size: 12.5px;
    color: var(--text-2);
    margin-top: 2px;
  }
  .grow {
    flex: 1;
  }
  .frow {
    display: flex;
    align-items: center;
    gap: 8px;
    margin-top: 2px;
  }
  .fl {
    flex: none;
    font-size: 12.5px;
    color: var(--text-2);
  }
  .hint {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 7px 10px;
    border-radius: 4px;
    background: var(--info-bg);
    font-size: 12px;
  }
  .queue {
    flex: 1;
    min-width: 0;
    display: flex;
    flex-direction: column;
    overflow: hidden;
  }
  .qhead {
    display: flex;
    align-items: center;
    gap: 6px;
    min-height: 52px;
    padding: 8px 12px;
    border-bottom: 1px solid var(--divider);
  }
  .qt {
    font-weight: 700;
    font-size: 14px;
    white-space: nowrap;
  }
  .qs {
    display: inline-flex;
    align-items: center;
    margin-left: 8px;
    font-size: 12px;
    color: var(--text-2);
    white-space: nowrap;
  }
  .bar-sep {
    width: 1px;
    height: 12px;
    margin: 0 8px;
    background: var(--border-strong);
  }
  .search {
    width: 150px;
    min-width: 90px;
    flex-shrink: 1;
  }
  .qhead :global(.btn.active) {
    background: var(--accent-soft);
    border-color: var(--accent);
  }
  .cols-h,
  .row {
    display: grid;
    grid-template-columns: 44px minmax(0, 1fr) 90px 120px 76px;
    align-items: center;
    column-gap: 8px;
  }
  .cols-h {
    height: 30px;
    padding: 0 12px;
    font-size: 12px;
    font-weight: 600;
    color: var(--text-2);
    border-bottom: 1px solid var(--divider);
  }
  .c-seq {
    text-align: center;
    color: var(--text-2);
    font-size: 12px;
    font-variant-numeric: tabular-nums;
  }
  .c-size {
    display: flex;
    flex-direction: column;
    align-items: flex-end;
    gap: 6px;
    font-size: 12px;
    color: var(--text-2);
    font-variant-numeric: tabular-nums;
  }
  .cols-h .c-size {
    align-items: flex-end;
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
    padding: 0 12px;
  }
  .row {
    min-height: 70px;
    padding: 9px 0;
    border-bottom: 1px solid var(--divider);
    animation: row-in 0.25s ease-out both;
  }
  .row.proc {
    background: linear-gradient(to right, transparent, var(--hover), transparent);
  }
  .c-file {
    display: flex;
    align-items: center;
    gap: 12px;
    min-width: 0;
  }
  .names {
    display: flex;
    flex-direction: column;
    gap: 6px;
    min-width: 0;
  }
  .fn {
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
    flex: none;
  }
  .ti.img {
    color: #e0603a;
  }
  .ti.vid {
    color: #8a56d8;
  }
  .proto {
    font-size: 11.5px;
    color: var(--text-3);
    padding-left: 20px;
  }
  .c-st {
    display: flex;
    flex-direction: column;
    gap: 5px;
    font-size: 12.5px;
  }
  .st-line {
    display: inline-flex;
    align-items: center;
    gap: 6px;
    white-space: nowrap;
  }
  .st-line .dot {
    width: 6px;
    height: 6px;
  }
  .st-pending .dot {
    color: var(--pending-dot);
  }
  .st-processing .dot {
    color: var(--accent);
  }
  .st-success {
    color: var(--success);
  }
  .st-failed {
    color: var(--danger);
  }
  .pbar {
    display: block;
    width: 90px;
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
    transition: transform 0.08s linear;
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
    font-size: 12.5px;
    color: var(--text-2);
  }
  .empty :global(.btn) {
    margin-top: 10px;
    min-width: 140px;
  }
  .none {
    padding: 30px 0;
    text-align: center;
    color: var(--text-3);
  }
  .loose {
    flex: none;
    border-top: 1px solid var(--divider);
  }
  .lhead {
    display: flex;
    align-items: center;
    gap: 8px;
    height: 44px;
    padding: 0 12px;
  }
  .lt {
    font-weight: 600;
  }
  .cnt {
    padding: 0 7px;
    border-radius: 4px;
    background: var(--surface-3);
    font-size: 12px;
    line-height: 20px;
  }
  .llist {
    max-height: 168px;
    overflow-y: auto;
    padding: 0 12px 8px;
    animation: fade 0.18s ease-out;
  }
  .lrow2 {
    display: grid;
    grid-template-columns: 44px 36px minmax(0, 1fr) 90px 100px;
    align-items: center;
    column-gap: 10px;
    padding: 6px 0;
    margin-bottom: 4px;
    border-radius: 6px;
    background: var(--surface-2);
    font-size: 12.5px;
  }
  .lname {
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }
  .lsize {
    text-align: right;
    color: var(--text-2);
    font-variant-numeric: tabular-nums;
  }
  .lst {
    display: inline-flex;
    align-items: center;
    gap: 6px;
  }
  .lst .dot {
    width: 6px;
    height: 6px;
    color: var(--pending-dot);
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
  @keyframes row-in {
    from {
      opacity: 0;
      transform: translateY(4px);
    }
  }
  @keyframes fade {
    from {
      opacity: 0;
    }
  }
  @container lpb (max-width: 720px) {
    .cols {
      flex-direction: column;
      overflow-y: auto;
    }
    .cfg {
      width: 100%;
      max-height: 196px;
    }
    .queue {
      min-height: 290px;
    }
  }
</style>
