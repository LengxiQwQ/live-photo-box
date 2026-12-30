<script lang="ts">
import { tick, untrack } from 'svelte';
import { capture, fmtClock, mediaUrl } from '../../data';
import { useDemo } from '../../state.svelte';
import Icon from '../../ui/Icon.svelte';
import Menu from '../../ui/Menu.svelte';
import type { MenuItem } from '../../ui/types';

const demo = useDemo();
const edit = demo.edit;
const t = demo.t;

const PAD = 14;
const FILM_H = 50;
const WAVE_H = 26;
const TILE_W = Math.round((FILM_H * 4) / 3);
const TILES = 24;

let viewport: HTMLDivElement | undefined = $state();
let lane: HTMLDivElement | undefined = $state();
let framesBox: HTMLDivElement | undefined = $state();
let vpW = $state(800);

const s = $derived(edit.sample);
const fps = $derived(edit.fps);
const total = $derived(edit.total);
const ppf = $derived(total ? Math.max(0.4, ((vpW - PAD * 2) / total) * edit.zoom) : 1);
const laneW = $derived(total * ppf + PAD * 2);
const X = (tf: number) => PAD + tf * ppf;
const labels = $derived(demo.settings.timelineLabels);

const ticks = $derived.by(() => {
  if (!total) return { major: [] as Array<{ x: number; label: string }>, minor: [] as number[] };
  const pxPerSec = ppf * fps;
  const steps = [0.1, 0.2, 0.5, 1, 2, 5];
  const step = steps.find((v) => v * pxPerSec >= 66) ?? 5;
  const dur = total / fps;
  const major: Array<{ x: number; label: string }> = [];
  const minor: number[] = [];
  for (let k = 0; k * step <= dur + 1e-6; k++) {
    major.push({ x: PAD + k * step * pxPerSec, label: `${(k * step).toFixed(1)}s` });
    const mx = PAD + (k + 0.5) * step * pxPerSec;
    if ((k + 0.5) * step <= dur) minor.push(mx);
  }
  return { major, minor };
});

const layout = $derived.by(() => {
  let acc = 0;
  return edit.clips.map((c, i) => {
    const len = c.end - c.start;
    const item = { c, i, left: X(acc), width: Math.max(3, len * ppf - 2), startTf: acc };
    acc += len;
    return item;
  });
});

function tilesFor(start: number, width: number) {
  const frames = edit.frames || 1;
  const out: Array<{ x: number; idx: number }> = [];
  const n = Math.ceil(width / TILE_W);
  for (let k = 0; k < n; k++) {
    const src = start + (k * TILE_W + TILE_W / 2) / ppf;
    out.push({ x: k * TILE_W, idx: Math.min(TILES - 1, Math.max(0, Math.floor((src / frames) * TILES))) });
  }
  return out;
}

function wavePath(start: number, width: number): string {
  const peaks = s?.peaks ?? [];
  if (!peaks.length) return '';
  const frames = edit.frames || 1;
  let d = '';
  for (let px = 0; px < width - 1; px += 3) {
    const src = start + (px + 1) / ppf;
    const i = Math.min(peaks.length - 1, Math.max(0, Math.floor((src / frames) * peaks.length)));
    const h = Math.max(1.5, peaks[i] * (WAVE_H - 4));
    d += `M${px} ${WAVE_H}h2v${(-h).toFixed(1)}h-2z`;
  }
  return d;
}

// ---------- pointer interactions ----------
let drag: { mode: 'scrub' | 'cover'; x0: number; moved: boolean; clipId: number | null; onTrack: boolean } | null = null;
let coverDragTf = $state<number | null>(null);
let hoverTf = $state<number | null>(null);

// Convert from viewport CSS pixels to the lane's own coordinate system.
function localX(el: HTMLElement, clientX: number) {
  const r = el.getBoundingClientRect();
  return ((clientX - r.left) * el.offsetWidth) / Math.max(1, r.width);
}

function tfAt(e: PointerEvent): number {
  return Math.min(total - 1, Math.max(0, Math.floor((localX(lane!, e.clientX) - PAD) / ppf)));
}

function onLaneDown(e: PointerEvent) {
  if (e.button !== 0 || !total || !lane) return;
  edit.pause();
  edit.viewCover = false;
  capture(lane, e.pointerId);
  const target = e.target as Element;
  const clipEl = target.closest<HTMLElement>('[data-clip]');
  drag = {
    mode: 'scrub',
    x0: e.clientX,
    moved: false,
    clipId: clipEl ? Number(clipEl.dataset.clip) : null,
    onTrack: !!target.closest('.tracks'),
  };
  edit.seek(tfAt(e));
}

function onCoverDown(e: PointerEvent) {
  if (e.button !== 0 || !lane) return;
  e.stopPropagation();
  edit.pause();
  edit.viewCover = false;
  capture(lane, e.pointerId);
  drag = { mode: 'cover', x0: e.clientX, moved: false, clipId: null, onTrack: false };
  coverDragTf = edit.coverTf;
}

function onLaneMove(e: PointerEvent) {
  if (!total) return;
  const tf = tfAt(e);
  if (!drag) {
    hoverTf = tf;
    return;
  }
  if (Math.abs(e.clientX - drag.x0) > 3) drag.moved = true;
  if (!drag.moved) return;
  if (drag.mode === 'cover') coverDragTf = tf;
  edit.seek(tf);
}

function onLaneUp(e: PointerEvent) {
  if (!drag) return;
  const d = drag;
  drag = null;
  if (d.mode === 'cover') {
    if (d.moved) edit.setCover(edit.locate(tfAt(e)).src);
    else if (edit.coverTf !== null) edit.seek(edit.coverTf);
    coverDragTf = null;
    return;
  }
  if (!d.moved) {
    if (d.clipId !== null) edit.selected = d.clipId;
    else if (d.onTrack) edit.selected = null;
  }
}

// ---------- wheel: ctrl = zoom around pointer, plain = horizontal pan ----------
function onWheel(e: WheelEvent) {
  const vp = viewport;
  if (!vp || !total) return;
  if (e.ctrlKey) {
    e.preventDefault();
    const px = localX(vp, e.clientX);
    const frameUnder = (vp.scrollLeft + px - PAD) / ppf;
    setZoom(edit.zoom * (e.deltaY < 0 ? 1.15 : 1 / 1.15), () => {
      vp.scrollLeft = PAD + frameUnder * ppf - px;
    });
  } else if (edit.zoom > 1.001 && Math.abs(e.deltaY) > Math.abs(e.deltaX)) {
    const max = vp.scrollWidth - vp.clientWidth;
    if ((e.deltaY > 0 && vp.scrollLeft < max) || (e.deltaY < 0 && vp.scrollLeft > 0)) {
      e.preventDefault();
      vp.scrollLeft += e.deltaY;
    }
  }
}

function setZoom(z: number, after?: () => void) {
  edit.zoom = Math.min(6, Math.max(1, z));
  if (after) tick().then(after);
}

$effect(() => {
  const vp = viewport;
  if (!vp) return;
  vp.addEventListener('wheel', onWheel, { passive: false });
  return () => vp.removeEventListener('wheel', onWheel);
});

// keep the playhead visible while zoomed
$effect(() => {
  const tf = edit.tf;
  const vp = viewport;
  if (!vp || edit.zoom <= 1.001 || drag) return;
  const px = X(tf);
  untrack(() => {
    if (px < vp.scrollLeft + 24 || px > vp.scrollLeft + vp.clientWidth - 40) vp.scrollLeft = px - vp.clientWidth * 0.3;
  });
});

// ---------- frame grid ----------
const frameList = $derived.by(() => {
  const out: Array<{ tf: number; src: number; idx: number; clipStart: boolean; muted: boolean }> = [];
  const frames = edit.frames || 1;
  let tf = 0;
  edit.clips.forEach((c, i) => {
    for (let src = c.start; src < c.end; src++) {
      out.push({
        tf,
        src,
        idx: Math.min(TILES - 1, Math.floor((src / frames) * TILES)),
        clipStart: i > 0 && src === c.start,
        muted: c.muted,
      });
      tf++;
    }
  });
  return out;
});

$effect(() => {
  const tf = edit.tf;
  const box = framesBox;
  if (!box || edit.view !== 'frames') return;
  const el = box.querySelector<HTMLElement>(`[data-tf="${tf}"]`);
  if (!el) return;
  const top = el.offsetTop - box.offsetTop;
  if (top < box.scrollTop) box.scrollTop = top - 6;
  else if (top + el.offsetHeight > box.scrollTop + box.clientHeight) box.scrollTop = top + el.offsetHeight - box.clientHeight + 6;
});

// ---------- toolbar ----------
const selLabel = $derived.by(() => {
  if (!s) return '';
  const i = edit.selectedIndex;
  if (i >= 0) {
    const c = edit.clips[i];
    const len = c.end - c.start;
    return `${t('EditTimeline_SelPrefixClip')} ${i + 1}/${edit.clips.length} · ${t('EditTimeline_SelMetricsFramesDurationFmt', len, len / fps)}${c.muted ? t('EditTimeline_SelMetricsMutedSuffix') : ''}`;
  }
  return `${t('EditTimeline_SelPrefixVideoClip')} · ${t('EditTimeline_SelMetricsFramesDurationFmt', total, total / fps)}`;
});

const isCoverHere = $derived(!!s && edit.currentSrc === edit.cover);
const targetClip = $derived(edit.selectedIndex >= 0 ? edit.clips[edit.selectedIndex] : edit.current ? edit.clips[edit.current.ci] : null);

const coverItems = $derived<MenuItem[]>([
  { label: t('EditPage_CoverActionSet'), icon: 'star', hint: 'K', disabled: isCoverHere, onclick: () => edit.setCover() },
  {
    label: t('EditPage_GoToKeyPhoto'),
    icon: 'target',
    disabled: edit.coverTf === null,
    onclick: () => edit.coverTf !== null && edit.seek(edit.coverTf),
  },
  {
    label: t('EditPage_GoToOriginalPhoto'),
    icon: 'image',
    disabled: edit.originalCoverTf === null,
    onclick: () => edit.originalCoverTf !== null && edit.seek(edit.originalCoverTf),
  },
  { separator: true },
  {
    label: t('EditPage_InspectorRestoreCover'),
    icon: 'arrowReset',
    disabled: !edit.coverReplaced,
    onclick: () => edit.setCover(edit.originalCover),
  },
]);
const insertItems = $derived<MenuItem[]>([
  { label: t('EditTimeline_InsertFreeze'), icon: 'image', onclick: () => edit.insertFreezeFrame() },
  { label: t('EditTimeline_InsertImage'), icon: 'imageAdd', onclick: () => (demo.pickerOpen = true) },
  { label: t('EditTimeline_InsertVideo'), icon: 'videoAdd', onclick: () => (demo.pickerOpen = true) },
]);
const volumeItems = $derived<MenuItem[]>([
  {
    label: targetClip?.muted ? t('EditTimeline_CtxUnmuteClipAudio') : t('EditTimeline_CtxMuteClipAudio'),
    icon: targetClip?.muted ? 'speaker' : 'speakerMute',
    onclick: () => edit.toggleClipMute(),
  },
  { label: t('EditTimeline_Mute'), checked: edit.previewMute, hint: 'M', onclick: () => (edit.previewMute = !edit.previewMute) },
  { separator: true },
  { label: t('EditTimeline_DefaultVolume'), disabled: true },
]);
const moreItems = $derived<MenuItem[]>([
  {
    label: t('EditTimeline_ResetAllClips'),
    icon: 'arrowReset',
    disabled: !edit.clipsEdited && !edit.mutedCount,
    onclick: () => resetClips(),
  },
  { label: t('EditTimeline_ResetAllEdits'), icon: 'arrowUndo', disabled: edit.pending === 0, onclick: () => edit.resetAll() },
  { separator: true },
  {
    label: t('EditPage_ExportFrame'),
    icon: 'arrowUpload',
    hint: 'Ctrl+E',
    onclick: () =>
      edit.runExport('EditPage_ExportCurrentFrameInProgress', `${s?.displayName ?? 'IMG'}_frame_${edit.currentSrc + 1}.jpg`, 850),
  },
]);

const resetClips = () => edit.resetClips();

const pct = $derived(Math.round(edit.zoom * 100));
</script>

<section class="tl card" aria-label={t('EditPage_TimelineTitle')}>
  <div class="tbar" class:labels>
    <div class="grp">
      <button
        type="button"
        class="btn subtle sm star"
        class:icon={!labels}
        class:on={isCoverHere}
        class:wide={labels}
        data-coach="cover"
        aria-pressed={isCoverHere}
        disabled={!s}
        title={isCoverHere ? t('EditPage_CoverActionAlreadySet') : t('EditPage_Tip_SetCover')}
        aria-label={t('EditPage_TimelineSetAsCover')}
        onclick={() => edit.setCover()}
      >
        <Icon name={isCoverHere ? 'starFilled' : 'star'} size={17} />
        {#if labels}<span>{t('EditPage_CoverActionSet')}</span>{/if}
      </button>
      <Menu items={coverItems}>
        {#snippet trigger({ toggle })}
          <button type="button" class="btn subtle icon sm mini" disabled={!s} aria-label={t('EditPage_CoverSectionTitle')} onclick={toggle}>
            <Icon name="chevronDown" size={12} />
          </button>
        {/snippet}
      </Menu>
      <span class="vsep"></span>
      <button type="button" class="btn subtle sm" class:icon={!labels} class:wide={labels} disabled={!s} title={t('EditPage_Tip_Split')} aria-label={t('EditTimeline_Split')} onclick={() => edit.split()}>
        <Icon name="cut" size={17} />{#if labels}<span>{t('EditTimeline_Split')}</span>{/if}
      </button>
      <button type="button" class="btn subtle sm" class:icon={!labels} class:wide={labels} disabled={!s} title={t('EditPage_Tip_TrimStart')} aria-label={t('EditTimeline_TrimStart')} onclick={() => edit.trimStart()}>
        <Icon name="arrowStepInLeft" size={17} />{#if labels}<span>{t('EditTimeline_TrimStart')}</span>{/if}
      </button>
      <button type="button" class="btn subtle sm" class:icon={!labels} class:wide={labels} disabled={!s} title={t('EditPage_Tip_TrimEnd')} aria-label={t('EditTimeline_TrimEnd')} onclick={() => edit.trimEnd()}>
        <Icon name="arrowStepInRight" size={17} />{#if labels}<span>{t('EditTimeline_TrimEnd')}</span>{/if}
      </button>
      <Menu items={insertItems} up>
        {#snippet trigger({ toggle })}
          <button type="button" class="btn subtle sm drop" disabled={!s} title={t('EditTimeline_Insert.ToolTip')} onclick={toggle}>
            <Icon name="add" size={17} />{#if labels}<span>{t('EditTimeline_Insert')}</span>{/if}<Icon name="chevronDown" size={11} />
          </button>
        {/snippet}
      </Menu>
      <Menu items={volumeItems} up>
        {#snippet trigger({ toggle })}
          <button type="button" class="btn sm drop vol" disabled={!s} title={t('EditTimeline_MuteClip')} onclick={toggle}>
            <Icon name={targetClip?.muted ? 'speakerMute' : 'speaker'} size={17} /><Icon name="chevronDown" size={11} />
          </button>
        {/snippet}
      </Menu>
      <span class="vsep"></span>
      <button type="button" class="btn subtle sm icon" disabled title={t('EditTimeline_UnlinkAudio')} aria-label={t('EditTimeline_UnlinkAudio')}>
        <Icon name="link" size={17} />
      </button>
      <button
        type="button"
        class="btn subtle sm"
        class:icon={!labels}
        class:wide={labels}
        disabled={!s || edit.clips.length < 2}
        title={edit.clips.length < 2 ? t('EditTimeline_DeleteClipNeedSplit') : t('EditTimeline_DeleteClipTooltip')}
        aria-label={t('EditTimeline_Delete')}
        onclick={() => edit.deleteClip()}
      >
        <Icon name="del" size={17} />{#if labels}<span>{t('EditTimeline_Delete')}</span>{/if}
      </button>
      <Menu items={moreItems} up>
        {#snippet trigger({ toggle })}
          <button type="button" class="btn subtle sm icon" disabled={!s} aria-label={t('EditTimeline_MoreButton')} title={t('EditTimeline_MoreActions')} onclick={toggle}>
            <Icon name="moreHorizontal" size={17} />
          </button>
        {/snippet}
      </Menu>
      {#if s}<span class="sel">{selLabel}</span>{/if}
    </div>
    <div class="grp right">
      {#if s && edit.view === 'time' && edit.zoom > 1.001}
        <button type="button" class="btn sm" title={t('EditTimeline_ZoomReset')} onclick={() => setZoom(1)}>
          <Icon name="arrowAutofitWidth" size={16} />{t('EditTimeline_FitWidth')}
        </button>
      {/if}
      <button type="button" class="btn subtle sm icon" disabled={!s || edit.view !== 'time'} aria-label={t('EditTimeline_ZoomOut')} onclick={() => setZoom(edit.zoom / 1.25)}>
        <Icon name="subtract" size={15} />
      </button>
      <input
        class="zoom"
        name="timelineZoom"
        type="range"
        min="1"
        max="6"
        step="0.01"
        value={edit.zoom}
        disabled={!s || edit.view !== 'time'}
        aria-label={t('EditTimeline_Zoom')}
        title={t('EditTimeline_ZoomSliderTipFmt', `${pct}%`)}
        style:--p="{((edit.zoom - 1) / 5) * 100}%"
        oninput={(e) => setZoom(Number((e.currentTarget as HTMLInputElement).value))}
        ondblclick={() => setZoom(1)}
      />
      <button type="button" class="btn subtle sm icon" disabled={!s || edit.view !== 'time'} aria-label={t('EditTimeline_ZoomIn')} onclick={() => setZoom(edit.zoom * 1.25)}>
        <Icon name="add" size={15} />
      </button>
      <span class="pct">{pct}%</span>
      <div class="seg">
        <button type="button" class:on={edit.view === 'time'} title={t('EditTimeline_ModeTime.ToolTip')} onclick={() => (edit.view = 'time')}>
          <Icon name="timeline" size={15} />{t('EditTimeline_ModeTime')}
        </button>
        <button type="button" class:on={edit.view === 'frames'} title={t('EditTimeline_ModeFrames.ToolTip')} onclick={() => (edit.view = 'frames')}>
          <Icon name="filmstrip" size={15} />{t('EditTimeline_ModeFrames')}
        </button>
      </div>
    </div>
  </div>

  {#if !s}
    <div class="empty"><Icon name="filmstrip" size={16} />{t('EditPage_TimelineEmptyHint')}</div>
  {:else if edit.view === 'time'}
    <div class="viewport" bind:this={viewport} bind:clientWidth={vpW}>
      <input class="seek" type="range" aria-label={t('EditPage_TimelineTitle')} min="0" max={Math.max(0,total-1)}
        value={edit.tf} aria-valuetext={t('EditPage_PlaybackFrameFmt',edit.tf+1)}
        oninput={(e)=>{edit.pause();edit.viewCover=false;edit.seek(+e.currentTarget.value)}} />
      <!-- svelte-ignore a11y_no_static_element_interactions -->
      <div
        class="lane"
        bind:this={lane}
        style:width="{laneW}px"
        onpointerdown={onLaneDown}
        onpointermove={onLaneMove}
        onpointerup={onLaneUp}
        onpointercancel={() => {
          if (drag?.mode === 'cover' && edit.coverTf !== null) edit.seek(edit.coverTf);
          coverDragTf = null;
          drag = null;
        }}
        onpointerleave={() => (hoverTf = null)}
      >
        <div class="ruler">
          {#each ticks.minor as mx, i (i)}<span class="tk minor" style:transform="translateX({mx}px)"></span>{/each}
          {#each ticks.major as tk, i (i)}
            <span class="tk major" style:transform="translateX({tk.x}px)"></span>
            <span class="tl-lbl" style:transform="translateX({tk.x + 4}px)">{tk.label}</span>
          {/each}
        </div>
        <div class="tracks">
          {#each layout as l (l.c.id)}
            <div
              class="clip"
              class:sel={edit.selected === l.c.id}
              class:muted={l.c.muted}
              data-clip={l.c.id}
              style:transform="translateX({l.left}px)"
              style:width="{l.width}px"
            >
              <div class="film" style:--fs="url({mediaUrl.filmstrip(s.id)})">
                {#each tilesFor(l.c.start, l.width) as tile (tile.x)}
                  <span class="tile" style:left="{tile.x}px" style:background-position="{-tile.idx * TILE_W}px 0" style:background-size="{TILE_W * TILES}px {FILM_H}px"
                  ></span>
                {/each}
              </div>
              <div class="wave">
                <svg width={l.width} height={WAVE_H} viewBox="0 0 {l.width} {WAVE_H}" aria-hidden="true"><path d={wavePath(l.c.start, l.width)} /></svg>
                <span class="wv-ic"><Icon name={l.c.muted ? 'speakerMute' : 'link'} size={11} /></span>
              </div>
              {#if edit.selected === l.c.id}
                <span class="handle hl"></span><span class="handle hr"></span>
              {/if}
            </div>
          {/each}
        </div>

        {#if hoverTf !== null}
          <span class="hover-line" style:transform="translateX({X(hoverTf) + ppf / 2}px)"></span>
        {/if}

        {#if edit.coverReplaced && edit.originalCoverTf !== null}
          <span class="orig" style:transform="translateX({X(edit.originalCoverTf) + ppf / 2}px)" title={t('EditTimeline_HoverPinOriginalCover')}></span>
        {/if}
        {#if (coverDragTf ?? edit.coverTf) !== null}
          <button
            type="button"
            class="cover-pin"
            style:transform="translateX({X((coverDragTf ?? edit.coverTf) as number) + ppf / 2}px)"
            title={t('EditTimeline_HoverPinCurrentCover') + t('EditTimeline_HoverPinHintSuffix')}
            aria-label={t('EditPage_TimelineCurrentCoverMarker')}
            onpointerdown={onCoverDown}
            onclick={(e) => { if (e.detail === 0 && edit.coverTf !== null) edit.seek(edit.coverTf); }}
          >
            <Icon name="starFilled" size={10} />
          </button>
        {/if}

        <div class="playhead" data-coach="playhead" style:transform="translateX({X(edit.tf) + ppf / 2}px)">
          <span class="ph-cap"></span>
          <span class="ph-line"></span>
        </div>
      </div>
    </div>
  {:else}
    <div class="frames" bind:this={framesBox}>
      {#each frameList as f (f.tf)}
        <button
          type="button"
          class="fc"
          class:cur={f.tf === edit.tf}
          class:gap={f.clipStart}
          data-tf={f.tf}
          title={t('EditTimeline_HoverFrameGridReadoutFmt', f.src + 1, fmtClock(f.src / fps))}
          onclick={() => {
            edit.pause();
            edit.viewCover = false;
            edit.seek(f.tf);
          }}
          ondblclick={() => edit.setCover(f.src)}
        >
          <span class="fth" style:background-image="url({mediaUrl.filmstrip(s.id)})" style:background-position-x="{(f.idx / (TILES - 1)) * 100}%"></span>
          <span class="fno">#{f.src + 1}</span>
          {#if f.src === edit.cover}<span class="fstar"><Icon name="starFilled" size={10} /></span>{/if}
          {#if f.muted}<span class="fmute"><Icon name="speakerMute" size={10} /></span>{/if}
        </button>
      {/each}
    </div>
  {/if}
</section>

<style>
  .seek { position:absolute; width:1px; height:1px; opacity:0; }
  .seek:focus-visible + .lane {outline: 2px solid var(--cover);outline-offset:-3px}
  .cover-pin::before {content:"";position:absolute;inset:-7px;}

  .tl {
    flex: none;
    display: flex;
    flex-direction: column;
    height: clamp(178px, 25%, 196px);
  }
  .tbar {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 8px;
    min-height: 42px;
    padding: 4px 8px;
    border-bottom: 1px solid var(--divider);
    flex: none;
    min-width: 0;
  }
  .grp {
    display: flex;
    align-items: center;
    gap: 2px;
    min-width: 0;
  }
  .grp.right {
    flex: none;
    gap: 4px;
  }
  .tbar :global(.btn.icon.sm.wide),
  .tbar :global(.btn.sm.wide),
  .tbar :global(.btn.wide) {
    width: auto;
    padding: 0 8px;
  }
  .tbar :global(.btn.star) {
    border: 1px solid var(--control-border);
    background: var(--control);
  }
  .tbar :global(.btn.star.on) {
    color: var(--cover);
  }
  .tbar :global(.btn.icon.sm.mini),
  .tbar :global(.btn.mini) {
    width: 20px;
  }
  .tbar :global(.btn.drop) {
    gap: 2px;
    padding: 0 6px;
  }
  .tbar :global(.btn.vol) {
    margin-left: 2px;
  }
  .sel {
    margin-left: 8px;
    font-size: 12.5px;
    color: var(--text-2);
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
    min-width: 0;
  }
  .pct {
    min-width: 40px;
    font-size: 12.5px;
    font-variant-numeric: tabular-nums;
    text-align: right;
    margin-right: 4px;
  }
  .zoom {
    appearance: none;
    width: 72px;
    height: 16px;
    background: transparent;
    cursor: pointer;
  }
  .zoom::-webkit-slider-runnable-track {
    height: 4px;
    border-radius: 2px;
    background: linear-gradient(to right, var(--text) var(--p), var(--border-strong) var(--p));
  }
  .zoom::-webkit-slider-thumb {
    appearance: none;
    width: 12px;
    height: 12px;
    margin-top: -4px;
    border-radius: 50%;
    background: var(--text);
    border: 2px solid var(--surface);
    box-shadow: 0 0 0 1px var(--border-strong);
  }
  .zoom::-moz-range-track {
    height: 4px;
    border-radius: 2px;
    background: var(--border-strong);
  }
  .zoom::-moz-range-thumb {
    width: 10px;
    height: 10px;
    border-radius: 50%;
    background: var(--text);
    border: 2px solid var(--surface);
  }
  .zoom:disabled {
    opacity: 0.4;
  }
  .empty {
    flex: 1;
    display: flex;
    align-items: center;
    justify-content: center;
    gap: 8px;
    color: var(--text-2);
  }
  .viewport {
    flex: 1;
    min-height: 0;
    overflow-x: auto;
    overflow-y: hidden;
  }
  .lane {
    position: relative;
    height: 100%;
    min-width: 100%;
    touch-action: none;
    user-select: none;
    cursor: text;
  }
  .ruler {
    position: relative;
    height: 24px;
    border-bottom: 1px solid var(--divider);
  }
  .tk {
    position: absolute;
    left: 0;
    bottom: 0;
    width: 1px;
    background: var(--border-strong);
  }
  .tk.major {
    height: 9px;
    background: var(--text-3);
  }
  .tk.minor {
    height: 5px;
  }
  .tl-lbl {
    position: absolute;
    left: 0;
    top: 3px;
    font-size: 11px;
    color: var(--text-2);
    font-variant-numeric: tabular-nums;
    white-space: nowrap;
  }
  .tracks {
    position: relative;
    height: calc(100% - 24px);
    padding-top: 10px;
  }
  .clip {
    position: absolute;
    left: 0;
    top: 10px;
    height: 76px;
    border-radius: 4px;
    overflow: hidden;
    background: var(--wave-bg);
    box-shadow: inset 0 0 0 1px color-mix(in srgb, var(--text) 12%, transparent);
    cursor: pointer;
  }
  .clip.sel {
    box-shadow:
      0 0 0 2px var(--text),
      inset 0 0 0 1px var(--surface);
  }
  .film {
    position: relative;
    height: 50px;
    overflow: hidden;
    background: #222;
  }
  .tile {
    position: absolute;
    top: 0;
    width: 67px;
    height: 50px;
    background-image: var(--fs);
    background-repeat: no-repeat;
    border-right: 1px solid rgba(0, 0, 0, 0.35);
  }
  .wave {
    position: relative;
    height: 26px;
  }
  .wave svg {
    display: block;
    fill: var(--wave);
    transform-origin: bottom;
    transition:
      transform 0.25s ease,
      fill 0.2s;
  }
  .clip.muted .wave svg {
    transform: scaleY(0.08);
    fill: var(--wave-muted);
  }
  .clip.muted .film {
    filter: saturate(0.6);
  }
  .wv-ic {
    position: absolute;
    left: 3px;
    top: 3px;
    display: grid;
    place-items: center;
    width: 16px;
    height: 13px;
    border-radius: 3px;
    background: rgba(30, 30, 32, 0.75);
    color: #fff;
  }
  .handle {
    position: absolute;
    top: 16px;
    width: 4px;
    height: 20px;
    border-radius: 2px;
    background: #fff;
    box-shadow: 0 0 0 1px rgba(0, 0, 0, 0.5);
  }
  .hl {
    left: 3px;
  }
  .hr {
    right: 3px;
  }
  .hover-line {
    position: absolute;
    left: 0;
    top: 0;
    bottom: 0;
    width: 1px;
    background: color-mix(in srgb, var(--text) 25%, transparent);
    pointer-events: none;
  }
  .playhead {
    position: absolute;
    left: -6px;
    top: 0;
    bottom: 0;
    width: 13px;
    pointer-events: none;
  }
  .ph-cap {
    position: absolute;
    left: 0;
    top: 2px;
    width: 13px;
    height: 12px;
    background: var(--text);
    clip-path: polygon(0 0, 100% 0, 100% 60%, 50% 100%, 0 60%);
  }
  .ph-line {
    position: absolute;
    left: 6px;
    top: 12px;
    bottom: 6px;
    width: 1.5px;
    background: var(--text);
  }
  .cover-pin {
    position: absolute;
    left: -9px;
    top: 26px;
    z-index: 2;
    display: grid;
    place-items: center;
    width: 18px;
    height: 18px;
    padding: 0;
    border-radius: 50%;
    border: 2px solid #fff;
    background: var(--cover);
    color: #fff;
    box-shadow: 0 1px 4px rgba(0, 0, 0, 0.35);
    cursor: ew-resize;
    touch-action: none;
  }
  .cover-pin:hover {
    filter: brightness(1.08);
  }
  .orig {
    position: absolute;
    left: -5px;
    top: 30px;
    width: 10px;
    height: 10px;
    border-radius: 50%;
    border: 2px solid var(--text-3);
    background: var(--surface);
  }
  .frames {
    flex: 1;
    min-height: 0;
    overflow-y: auto;
    display: grid;
    grid-template-columns: repeat(auto-fill, minmax(76px, 1fr));
    align-content: start;
    gap: 6px;
    padding: 8px 10px;
  }
  .fc {
    position: relative;
    display: block;
    padding: 0;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: var(--surface-2);
    overflow: hidden;
    cursor: pointer;
  }
  .fc.gap {
    box-shadow: -4px 0 0 -1px var(--accent);
  }
  .fc.cur {
    outline: 2px solid var(--text);
    outline-offset: 1px;
  }
  .fth {
    display: block;
    width: 100%;
    aspect-ratio: 4 / 3;
    background-size: 2400% 100%;
    background-repeat: no-repeat;
  }
  .fno {
    position: absolute;
    left: 3px;
    bottom: 3px;
    padding: 0 4px;
    border-radius: 3px;
    background: rgba(20, 20, 22, 0.66);
    color: #fff;
    font-size: 10.5px;
    font-variant-numeric: tabular-nums;
  }
  .fstar,
  .fmute {
    position: absolute;
    top: 3px;
    display: grid;
    place-items: center;
    width: 16px;
    height: 16px;
    border-radius: 50%;
    color: #fff;
  }
  .fstar {
    right: 3px;
    background: var(--cover);
  }
  .fmute {
    left: 3px;
    background: rgba(20, 20, 22, 0.7);
  }
  @container lpb (max-width: 760px) {
    .tl {
      height: auto;
      min-height: 178px;
    }
    .tbar {
      height: auto;
      min-height: 42px;
      padding: 6px 8px;
      flex-wrap: wrap;
      row-gap: 4px;
    }
    .tbar .grp {
      flex-wrap: wrap;
      row-gap: 4px;
    }
    .sel,
    .zoom {
      display: none;
    }
    .viewport,
    .frames {
      height: 132px;
      flex: none;
    }
  }
</style>
