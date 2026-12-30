<script lang="ts">
import { untrack } from 'svelte';
import { capture, fmtClock, mediaUrl } from '../../data';
import { useDemo } from '../../state.svelte';
import Icon from '../../ui/Icon.svelte';

const demo = useDemo();
const edit = demo.edit;
const t = demo.t;

let videoEl: HTMLVideoElement | undefined = $state();
let readyId = $state('');
let failedId = $state('');

const s = $derived(edit.sample!);
const ratio = $derived(s ? s.video.width / s.video.height : 4 / 3);
const rotated = $derived(edit.rotation % 180 !== 0);
const stillRes = $derived(s ? `${s.image.width} × ${s.image.height}` : '');

// (re)attach the video element whenever the sample changes
$effect(() => {
  const id = s?.id;
  if (!id) return;
  failedId = '';
  readyId = '';
});

$effect(() => {
  const v = videoEl;
  if (v && s) untrack(() => edit.attach(v));
});

$effect(() => {
  edit.loading = readyId !== s?.id;
});

$effect(() => {
  if (videoEl) videoEl.muted = edit.previewMute || !edit.playing;
});

function onLoaded() {
  readyId = s?.id ?? '';
  edit.seek(edit.tf);
}

const badge = $derived.by(() => {
  if (!s) return '';
  const fps = edit.fps;
  if (edit.comparing) return t('EditPage_CanvasBadgeComparingOriginal', stillRes);
  if (edit.playing) return t('EditPage_CanvasBadgePlaying', fmtClock(edit.tf / fps), fmtClock(edit.total / fps));
  if (edit.viewCover) {
    return edit.coverReplaced
      ? t('EditPage_CanvasBadgeReplacedCover', t('EditPage_PlaybackFrameFmt', edit.cover + 1))
      : t('EditPage_CanvasBadgeOriginalStill', stillRes);
  }
  if (edit.currentSrc === edit.cover) {
    return edit.coverReplaced
      ? t('EditPage_CanvasBadgeReplacedCover', t('EditPage_PlaybackFrameFmt', edit.cover + 1))
      : t('EditPage_CanvasBadgeOriginalStill', stillRes);
  }
  return t('EditPage_CanvasBadgeVideoFrame', edit.currentSrc + 1, fmtClock(edit.currentSrc / fps));
});

// ---- zoom & pan ----
const zoomStep = (d: number) => {
  const z = Math.min(4, Math.max(0.25, +(edit.canvasZoom * (d > 0 ? 1.25 : 0.8)).toFixed(3)));
  edit.canvasZoom = z;
  if (z <= 1) {
    edit.panX = 0;
    edit.panY = 0;
  }
};
const fit = () => {
  edit.canvasZoom = 1;
  edit.panX = 0;
  edit.panY = 0;
};
let panStart: { x: number; y: number; px: number; py: number } | null = null;
function onStageDown(e: PointerEvent) {
  if (edit.canvasZoom <= 1 || e.button !== 0) return;
  panStart = { x: e.clientX, y: e.clientY, px: edit.panX, py: edit.panY };
  capture(e.currentTarget as HTMLElement, e.pointerId);
}
function onStageMove(e: PointerEvent) {
  if (!panStart) return;
  edit.panX = panStart.px + (e.clientX - panStart.x);
  edit.panY = panStart.py + (e.clientY - panStart.y);
}
const onStageUp = () => {
  panStart = null;
};
function onWheel(e: WheelEvent) {
  if (!e.ctrlKey) return;
  e.preventDefault();
  zoomStep(-e.deltaY);
}
let stage: HTMLDivElement | undefined = $state();
$effect(() => {
  const el = stage;
  if (!el) return;
  el.addEventListener('wheel', onWheel, { passive: false });
  return () => el.removeEventListener('wheel', onWheel);
});

const compareOn = () => {
  edit.pause();
  edit.comparing = true;
};
const compareOff = () => {
  edit.comparing = false;
};
const transform = $derived(
  `translate(${edit.panX}px, ${edit.panY}px) scale(${edit.canvasZoom}) rotate(${edit.rotation}deg) scaleX(${edit.flip ? -1 : 1})`,
);
</script>

<section class="cv card" aria-label={t('EditPage_PageTitle')}>
  <!-- svelte-ignore a11y_no_static_element_interactions -->
  <div
    class="stage"
    class:grab={edit.canvasZoom > 1}
    bind:this={stage}
    onpointerdown={onStageDown}
    onpointermove={onStageMove}
    onpointerup={onStageUp}
    onpointercancel={onStageUp}
    ondblclick={() => (edit.canvasZoom === 1 ? zoomStep(1) : fit())}
  >
    {#key s.id}
      <div class="media" class:rot={rotated} style:--r={ratio} style:transform>
        <video
          bind:this={videoEl}
          src={mediaUrl.video(s.id)}
          muted
          playsinline
          preload="auto"
          disablepictureinpicture
          onloadeddata={onLoaded}
          onerror={() => {edit.pause(); failedId = s.id;}}
        ></video>
        <img class="still" class:show={edit.showStill} src={mediaUrl.still(s.id)} alt={s.displayName} draggable="false" />
      </div>
    {/key}

    <div class="badge">{badge}</div>

    {#if edit.comparing}
      <div class="compare-banner">{t('EditPage_ComparingOriginalBanner')}</div>
    {/if}

    <div class="ov">
      <button
        type="button"
        class="ov-btn txt"
        class:on={edit.comparing}
        data-coach="compare"
        aria-label={t('EditPage_CompareOriginalShortcutLabel')}
        title={t('EditPage_Tip_CompareOriginal')}
        onkeydown={(e)=>{if(e.key==='Enter'||e.key===' '){e.preventDefault();edit.comparing=true}}}
        onkeyup={(e)=>{if(e.key==='Enter'||e.key===' ')edit.comparing=false}}
        onpointerdown={compareOn}
        onpointerup={compareOff}
        onpointerleave={compareOff}
        onpointercancel={compareOff}
      >
        <Icon name="eye" size={16} /><span class="cmp-lbl">{t('EditPage_CompareOriginalShortcutLabel')}</span>
      </button>
      <span class="ov-sep"></span>
      <button type="button" class="ov-btn" aria-label={t('EditTimeline_ZoomOut')} title={t('EditPage_ZoomOutBtn')} onclick={() => zoomStep(-1)}>
        <Icon name="subtract" size={14} />
      </button>
      <span class="pct">{Math.round(edit.canvasZoom * 100)}%</span>
      <button type="button" class="ov-btn" aria-label={t('EditTimeline_ZoomIn')} title={t('EditPage_ZoomInBtn')} onclick={() => zoomStep(1)}>
        <Icon name="add" size={14} />
      </button>
      <span class="ov-sep"></span>
      <button type="button" class="ov-btn" aria-label={t('EditPage_FitWindowBtn')} title={t('EditPage_ZoomResetBtn')} onclick={fit}>
        <Icon name="scaleFit" size={16} />
      </button>
      <button
        type="button"
        class="ov-btn"
        aria-label={edit.maximized ? t('Demo_ExitMax') : t('EditPage_MaximizePreviewTooltip')}
        title={edit.maximized ? t('Demo_ExitMax') : t('EditPage_Tip_MaximizeCanvas')}
        onclick={() => (edit.maximized = !edit.maximized)}
      >
        <Icon name={edit.maximized ? 'fullScreenMinimize' : 'fullScreenMaximize'} size={16} />
      </button>
    </div>

    {#if edit.syncing && !edit.loading}
      <div class="sync"><span class="spin small"></span>{t('EditTimeline_SyncingProxy')}</div>
    {/if}

    {#if failedId === s.id}
      <div class="loading retry-media" role="alert">
        {demo.lang === 'en' ? 'Video failed to load.' : '样片视频加载失败'}
        <button type="button" class="btn" onclick={()=>{failedId='';videoEl?.load()}}>{demo.lang === 'en' ? 'Retry' : '重试'}</button>
      </div>
    {:else if edit.loading}
      <div class="loading" role="status"><span class="spin"></span>{t('EditTimeline_Loading')}</div>
    {/if}
  </div>

  <div class="transport">
    <div class="time">
      <span class="cur">{fmtClock(edit.tf / edit.fps)}</span>
      <span class="dim">/ {fmtClock(edit.total / edit.fps)}</span>
    </div>
    <div class="center">
      <button type="button" class="btn subtle icon sm" title={t('EditTimeline_PrevFrame')} aria-label={t('EditPage_PrevFrame')} onclick={() => edit.step(-1)}>
        <Icon name="previous" size={17} />
      </button>
      <button type="button" class="btn play" disabled={edit.loading} aria-pressed={edit.playing} title={t('EditTimeline_PlayPause')} aria-label={t('EditPage_TimelinePlay')} onclick={() => edit.togglePlay()}>
        <Icon name={edit.playing ? 'pause' : 'play'} size={17} />
      </button>
      <button type="button" class="btn subtle icon sm" title={t('EditTimeline_NextFrame')} aria-label={t('EditPage_NextFrame')} onclick={() => edit.step(1)}>
        <Icon name="next" size={17} />
      </button>
      <button
        type="button"
        class="btn subtle icon sm"
        class:on={edit.loop}
        aria-pressed={edit.loop}
        title={t('EditTimeline_Loop')}
        aria-label={t('EditTimeline_Loop')}
        onclick={() => (edit.loop = !edit.loop)}
      >
        <Icon name="arrowRepeatAll" size={17} />
      </button>
      <button
        type="button"
        class="btn subtle icon sm"
        aria-pressed={edit.previewMute}
        title={t('EditPage_Tip_PreviewMute')}
        aria-label={t('EditTimeline_Mute')}
        onclick={() => (edit.previewMute = !edit.previewMute)}
      >
        <Icon name={edit.previewMute ? 'speakerMute' : 'speaker'} size={17} />
      </button>
    </div>
    <div class="right">
      <div class="seg">
        <button type="button" class:on={edit.viewCover} aria-pressed={edit.viewCover} title={t('EditPage_ViewCoverHint')} onclick={() => edit.setViewCover(true)}>
          <Icon name="image" size={14} />{t('EditTimeline_CoverBadge')}
        </button>
        <button type="button" class:on={!edit.viewCover} aria-pressed={!edit.viewCover} title={t('EditPage_ViewFrameHint')} onclick={() => edit.setViewCover(false)}>
          <Icon name="filmstrip" size={14} />{t('EditPage_PlaybackFrameFmt', edit.currentSrc + 1)}
        </button>
      </div>
    </div>
  </div>
</section>

<style>
  .stage .retry-media { pointer-events:auto; z-index:8; color:var(--text);background:var(--surface);padding:10px;flex-wrap:wrap;justify-content:center; }

  .cv {
    flex: 1;
    min-width: 0;
    display: flex;
    flex-direction: column;
    overflow: hidden;
  }
  .stage {
    position: relative;
    flex: 1;
    min-height: 0;
    display: grid;
    place-items: center;
    overflow: hidden;
    background: var(--canvas);
    container-type: size;
    border-radius: 8px 8px 0 0;
  }
  .stage.grab {
    cursor: grab;
  }
  .stage.grab:active {
    cursor: grabbing;
  }
  .media {
    position: relative;
    width: min(100cqw, calc(100cqh * var(--r)));
    aspect-ratio: var(--r);
    transition: transform 0.22s cubic-bezier(0.2, 0.8, 0.2, 1);
    will-change: transform;
  }
  .media.rot {
    width: min(100cqh, calc(100cqw * var(--r)));
  }
  .stage.grab .media {
    transition: none;
  }
  video,
  .still {
    position: absolute;
    inset: 0;
    width: 100%;
    height: 100%;
    object-fit: contain;
    user-select: none;
  }
  video {
    background: #000;
  }
  .still {
    opacity: 0;
    transition: opacity 0.12s linear;
  }
  .still.show {
    opacity: 1;
  }
  .badge {
    position: absolute;
    left: 12px;
    top: 12px;
    max-width: calc(100% - 420px);
    padding: 4px 10px;
    border-radius: 4px;
    background: rgba(20, 20, 22, 0.62);
    color: #fff;
    font-size: 12px;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
    backdrop-filter: blur(8px);
    pointer-events: none;
  }
  .compare-banner {
    position: absolute;
    left: 50%;
    bottom: 14px;
    transform: translateX(-50%);
    padding: 6px 14px;
    border-radius: 16px;
    background: rgba(20, 20, 22, 0.72);
    color: #fff;
    font-size: 12.5px;
    white-space: nowrap;
    pointer-events: none;
    animation: fade 0.15s ease-out;
  }
  .ov {
    position: absolute;
    right: 12px;
    top: 10px;
    display: flex;
    align-items: center;
    gap: 2px;
    height: 34px;
    padding: 0 4px;
    border-radius: 6px;
    background: color-mix(in srgb, var(--surface) 94%, transparent);
    border: 1px solid var(--border);
    box-shadow: var(--shadow-lg);
    backdrop-filter: blur(12px);
  }
  .ov-btn {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    gap: 6px;
    min-width: 28px;
    height: 26px;
    padding: 0 6px;
    border: 0;
    border-radius: 4px;
    background: transparent;
    color: var(--text);
    font-size: 12.5px;
    cursor: pointer;
    white-space: nowrap;
    user-select: none;
  }
  .ov-btn:hover {
    background: var(--hover);
  }
  .ov-btn.on {
    background: var(--pressed);
  }
  .ov-btn.txt {
    padding: 0 8px;
  }
  .ov-sep {
    width: 1px;
    height: 16px;
    margin: 0 4px;
    background: var(--border-strong);
  }
  .pct {
    min-width: 42px;
    text-align: center;
    font-size: 12.5px;
    font-variant-numeric: tabular-nums;
  }
  .sync,
  .loading {
    position: absolute;
    display: inline-flex;
    align-items: center;
    gap: 8px;
    padding: 6px 12px;
    border-radius: 16px;
    background: rgba(28, 28, 30, 0.78);
    color: #fff;
    font-size: 12px;
  }
  .sync {
    right: 12px;
    bottom: 12px;
    animation: fade 0.15s ease-out;
  }
  .loading {
    left: 50%;
    top: 50%;
    transform: translate(-50%, -50%);
  }
  .spin {
    width: 14px;
    height: 14px;
    border-radius: 50%;
    border: 2px solid rgba(255, 255, 255, 0.35);
    border-top-color: #fff;
    animation: spin 0.8s linear infinite;
  }
  .spin.small {
    width: 12px;
    height: 12px;
  }
  .transport {
    display: grid;
    grid-template-columns: 1fr auto 1fr;
    align-items: center;
    gap: 8px;
    height: 44px;
    padding: 0 10px 0 14px;
    border-top: 1px solid var(--divider);
    flex: none;
    overflow-x: auto;
    overflow-y: hidden;
    scrollbar-width: none;
  }
  .transport::-webkit-scrollbar {
    display: none;
  }
  @container lpb (max-width: 640px) {
    .cmp-lbl,
    .time .dim {
      display: none;
    }
    .ov-btn.txt {
      padding: 0 6px;
    }
    .badge {
      top: 50px;
      max-width: calc(100% - 24px);
    }
    .transport {
      display: flex;
      flex-wrap: wrap;
      justify-content: space-between;
      height: auto;
      min-height: 44px;
      padding: 6px 10px;
      gap: 6px;
      row-gap: 6px;
      overflow: visible;
    }
    .transport > * {
      flex: none;
    }
    .transport > .right {
      margin-left: auto;
    }
  }
  .time {
    font-size: 13px;
    font-variant-numeric: tabular-nums;
    white-space: nowrap;
  }
  .time .cur {
    color: var(--text);
  }
  .center {
    display: flex;
    align-items: center;
    gap: 6px;
  }
  .center :global(.play) {
    width: 40px;
    height: 30px;
    padding: 0;
  }
  .right {
    display: flex;
    justify-content: flex-end;
  }
  @keyframes spin {
    to {
      transform: rotate(360deg);
    }
  }
  @keyframes fade {
    from {
      opacity: 0;
    }
  }
</style>
