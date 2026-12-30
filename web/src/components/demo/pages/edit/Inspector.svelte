<script lang="ts">
import { fmtBytes, imageName, mediaUrl } from '../../data';
import { useDemo } from '../../state.svelte';
import Icon from '../../ui/Icon.svelte';
import Select from '../../ui/Select.svelte';
import { PROTOCOLS } from './store.svelte';

const demo = useDemo();
const edit = demo.edit;
const t = demo.t;

const s = $derived(edit.sample);
const fps = $derived(edit.fps);
const tileIdx = (src: number) => Math.min(23, Math.max(0, Math.floor((src / (edit.frames || 1)) * 24)));
const tileStyle = (src: number) =>
  `background-image:url(${s ? mediaUrl.filmstrip(s.id) : ''});background-position-x:${(tileIdx(src) / 23) * 100}%`;
const sec = (v: number, d = 2) => Number(v.toFixed(d));

const protoOptions = $derived(PROTOCOLS.map((p) => ({ value: p.id, label: t(p.key) })));
const formatOptions = $derived.by(() => {
  const def = PROTOCOLS.find((p) => p.id === edit.protocol);
  return [{ value: 'keep', label: t('EditPage_TargetFormatKeep') }, ...(def?.formats ?? []).map((k) => ({ value: k, label: t(k) }))];
});

const outDual = $derived.by(() => {
  if (!s) return false;
  if (edit.protocol === 'keep') return s.packaging === 'dual';
  return !!PROTOCOLS.find((p) => p.id === edit.protocol)?.dual;
});
const outExts = $derived.by(() => {
  if (!s) return ['', ''];
  if (edit.format === 'keep') return [s.imageExt, outDual ? s.videoExt : 'MP4'];
  const f = edit.format;
  const img = /HEIC|Heic/.test(f) ? 'HEIC' : 'JPG';
  const vid = /MOV|Mov/.test(f) ? 'MOV' : 'MP4';
  return [img, vid];
});
const reencodeReasons = $derived.by(() => {
  const r: string[] = [];
  if (edit.clipsEdited) r.push(t('EditPage_ReencodeReasonTrim'));
  if (edit.rotation || edit.flip) r.push(t('EditPage_ReencodeReasonTransform'));
  if (edit.mutedCount) r.push(t('EditPage_ReencodeReasonAudio'));
  if (edit.format !== 'keep') r.push(t('EditPage_ReencodeReasonFormat'));
  return r;
});

const exif = $derived(s?.exif);
const device = $derived.by(() => {
  if (!exif) return '';
  const make = exif.make ?? '';
  const model = exif.model ?? '';
  if (!make) return model || t('EditPage_UnknownDevice');
  return model.toLowerCase().startsWith(make.toLowerCase()) ? model : `${make} ${model}`;
});
const shutter = $derived.by(() => {
  const e = exif?.exposure;
  if (!e) return '—';
  return e >= 1 ? `${sec(e, 1)} s` : `1/${Math.round(1 / e)} s`;
});
const ratioLabel = (w: number, h: number) => {
  const g = (a: number, b: number): number => (b ? g(b, a % b) : a);
  const d = g(w, h);
  const rw = w / d;
  const rh = h / d;
  return rw <= 21 && rh <= 21 ? `${rw}:${rh}` : (w / h).toFixed(2);
};
</script>

<aside class="ins card" aria-label={t('EditPage_InspectorTitle')}>
  <div class="tabs">
    <div class="seg full" role="tablist">
      <button type="button" role="tab" aria-selected={edit.tab === 'edit'} class:on={edit.tab === 'edit'} onclick={() => (edit.tab = 'edit')}>
        <Icon name="edit" size={15} />{t('EditPage_InspectorTab_Edit')}
      </button>
      <button type="button" role="tab" aria-selected={edit.tab === 'info'} class:on={edit.tab === 'info'} onclick={() => (edit.tab = 'info')}>
        <Icon name="info" size={15} />{t('EditPage_InspectorTab_Info')}
      </button>
      <button type="button" role="tab" aria-selected={edit.tab === 'output'} class:on={edit.tab === 'output'} onclick={() => (edit.tab = 'output')}>
        <Icon name="arrowUpload" size={15} />{t('EditPage_InspectorTab_Output')}
      </button>
    </div>
  </div>

  <div class="scroll">
    {#if !s}
      {#if edit.tab === 'edit'}
        <button type="button" class="slot" onclick={() => (demo.pickerOpen = true)}>
          <Icon name="imageEdit" size={18} />
          <span class="slot-t"><b>{t('EditPage_SlotEmptyCoverTitle')}</b><small>{t('EditPage_SlotEmptyCoverHint')}</small></span>
          <Icon name="add" size={16} />
        </button>
        <button type="button" class="slot" onclick={() => (demo.pickerOpen = true)}>
          <Icon name="videoClip" size={18} />
          <span class="slot-t"><b>{t('EditPage_SlotEmptyVideoTitle')}</b><small>{t('EditPage_SlotEmptyVideoHint')}</small></span>
          <Icon name="add" size={16} />
        </button>
        <button type="button" class="btn sm wide" onclick={() => (demo.pickerOpen = true)}>
          <Icon name="imageMultiple" size={15} />{t('EditPage_AddImageSequenceAsMotion')}
        </button>
      {:else}
        <div class="none">{t('EditPage_InspectorNoDraftHint')}</div>
      {/if}
    {:else if edit.tab === 'edit'}
      <!-- cover photo -->
      <section class="sec">
        <div class="mrow">
          {#if edit.coverReplaced}
            <span class="th" style={tileStyle(edit.cover)}></span>
          {:else}
            <img class="th" src={mediaUrl.still(s.id)} alt="" />
          {/if}
          <div class="mtxt">
            <div class="h">{t('EditPage_CoverSectionTitle')}</div>
            <div class="sub">
              {#if edit.coverReplaced}
                {t('EditPage_CoverSourceVideoFrame')} · {s.video.width} × {s.video.height}
              {:else}
                {t('EditPage_CoverSourceOriginalPhoto')} · {s.image.width} × {s.image.height}
              {/if}
            </div>
          </div>
        </div>
        <div class="two">
          <button type="button" class="btn sm" onclick={() => (demo.pickerOpen = true)}>
            <Icon name="imageEdit" size={15} />{t('EditPage_CoverReplacePhoto')}
          </button>
          <button
            type="button"
            class="btn sm"
            onclick={() => edit.runExport('EditPage_ExportCurrentFrameInProgress', `${s.displayName}_cover.${s.imageExt.toLowerCase()}`, 850)}
          >
            <Icon name="arrowUpload" size={15} />{t('EditPage_SlotExportCover')}
          </button>
        </div>
        <div class="anchor">
          <div class="arow">
            <div>
              <div class="lbl">{t('EditPage_CoverCurrentAnchorLabel')}</div>
              <div class="val">{t('EditPage_InfoFrameAndTime', edit.cover + 1, edit.cover / fps)}</div>
            </div>
            <button
              type="button"
              class="btn subtle icon sm"
              title={t('EditTimeline_JumpToCoverTooltip')}
              aria-label={t('EditPage_CoverJumpToMatchedFrame')}
              disabled={edit.coverTf === null}
              onclick={() => edit.coverTf !== null && edit.seek(edit.coverTf)}
            >
              <Icon name="target" size={16} />
            </button>
          </div>
          <div class="hr"></div>
          <div class="lbl">{t('EditPage_CoverPlayheadTargetFmt', edit.currentSrc + 1)}</div>
          <div class="two">
            <button type="button" class="btn sm primary" disabled={edit.currentSrc === edit.cover} title={t('EditPage_CoverTipUseFrameAction')} onclick={() => edit.setCover()}>
              <Icon name="star" size={15} />{t('EditPage_CoverExtractFromFrame')}
            </button>
            <button type="button" class="btn sm" disabled={edit.currentSrc === edit.cover} title={t('EditPage_CoverPositionHint')} onclick={() => edit.setCover()}>
              <Icon name="target" size={15} />{t('EditPage_CoverMatchFrameOnly')}
            </button>
          </div>
        </div>
      </section>

      <!-- motion video -->
      <section class="sec">
        <div class="mrow">
          <span class="th" style={tileStyle(edit.clips[0]?.start ?? 0)}></span>
          <div class="mtxt">
            <div class="h">{t('EditPage_InspectorVideoSectionTitle')}</div>
            <div class="sub">{s.video.width} × {s.video.height} · {fmtBytes(s.video.bytes)}</div>
            <div class="sub">{t('EditPage_FramesCountFmt', edit.total)} · {t('EditPage_InfoDurationSeconds', edit.total / fps)}</div>
          </div>
        </div>
        <button type="button" class="rowbtn" onclick={() => edit.cyclePlaybackRate()}>
          <Icon name="topSpeed" size={15} /><span>{t('EditPage_PlaybackRate')}</span>
          <span class="grow"></span><span>{edit.playbackRate.toFixed(1)}× · {t('Demo_FpsAvg', sec(fps, 1))}</span><Icon name="chevronDown" size={12} />
        </button>
        <div class="two">
          <button type="button" class="btn sm" onclick={() => (demo.pickerOpen = true)}>
            <Icon name="videoClip" size={15} />{t('EditPage_ChangeMotion')}<Icon name="chevronDown" size={11} />
          </button>
          <button
            type="button"
            class="btn sm"
            onclick={() => edit.runExport('EditPage_ExportVideoInProgress', `${s.displayName}_motion.mp4`, 1200)}
          >
            <Icon name="arrowUpload" size={15} />{t('EditPage_SlotExportVideo')}
          </button>
        </div>
      </section>

      <!-- orientation -->
      <section class="sec">
        <div class="h2">{t('EditPage_InspectorTransformTitle')}</div>
        <div class="three">
          <button type="button" class="btn" title={t('EditPage_RotateLeft.ToolTip')} aria-label={t('EditPage_RotateLeft')} onclick={() => edit.rotate(-1)}>
            <Icon name="arrowRotateCcw" size={17} />
          </button>
          <button type="button" class="btn" title={t('EditPage_RotateRight.ToolTip')} aria-label={t('EditPage_RotateRight')} onclick={() => edit.rotate(1)}>
            <Icon name="arrowRotateCw" size={17} />
          </button>
          <button
            type="button"
            class="btn"
            class:active={edit.flip}
            aria-pressed={edit.flip}
            title={t('EditPage_FlipHorizontal.ToolTip')}
            aria-label={t('EditPage_Mirror')}
            onclick={() => edit.toggleFlip()}
          >
            <Icon name="flipHorizontal" size={17} />
          </button>
        </div>
        <div class="kv1">
          {edit.rotation || edit.flip
            ? [edit.rotation ? t('EditPage_DraftPillRotation', edit.rotation) : '', edit.flip ? t('EditPage_TransformFlipLabel') : ''].filter(Boolean).join(' · ')
            : t('EditPage_TransformNone')}
        </div>
      </section>

      <!-- clips -->
      <section class="sec last">
        <div class="h2row">
          <div class="h2">{t('EditPage_TrimLabel')}</div>
          <button type="button" class="btn subtle sm" disabled={!edit.clipsEdited && !edit.mutedCount} onclick={() => edit.resetClips()}>
            <Icon name="arrowReset" size={14} />{t('EditPage_TrimResetBtn')}
          </button>
        </div>
        <div class="clipline">
          <span>{t('EditPage_TimelineInfo', `${(edit.total / fps).toFixed(2)}s`, edit.total)}</span>
          <span class="acc">{edit.clips.length} × {t('EditTimeline_SelPrefixClip')}</span>
        </div>
        <div class="minibar">
          {#each edit.clips as c (c.id)}
            <span class="mb" class:sel={edit.selected === c.id} class:muted={c.muted} style:flex={c.end - c.start}></span>
          {/each}
        </div>
      </section>
    {:else if edit.tab === 'info'}
      <section class="sec">
        <div class="ihead">
          <span class="iico"><Icon name="live" size={18} /></span>
          <div>
            <div class="h">{s.protocol}</div>
            <div class="sub">
              {t(s.packaging === 'dual' ? 'EditPage_BadgeDualFile' : 'EditPage_BadgeSingleFile')} · {fmtBytes(s.image.bytes + (s.packaging === 'dual' ? s.video.bytes : 0))}
            </div>
          </div>
        </div>
        <button
          type="button"
          class="btn sm wide"
          onclick={() =>
            demo.toast(
              t('Demo_VirtualFolderFmt', `${demo.lang === 'zh' ? 'D:\\图片\\实况样本' : 'D:\\Pictures\\LiveSamples'}\\${imageName(s)}`),
              { kind: 'info' },
            )}
        >
          <Icon name="folderOpen" size={15} />{t('EditPage_InspectorLocateInExplorerLabel')}
        </button>
        <dl class="kv">
          <dt>{t('EditPage_InfoPairing')}</dt>
          <dd>{t(s.packaging === 'dual' ? 'EditPage_PairingDualFile' : 'EditPage_PairingSingleEmbedded')}</dd>
          <dt>{t('EditPage_InfoMotion')}</dt>
          <dd>{t('EditPage_InfoDurationSeconds', s.video.duration)}</dd>
          <dt>{t('EditPage_InfoMotionAudio')}</dt>
          <dd>{s.video.audio ? t('EditPage_InfoOneAudioTrack') : t('EditPage_BadgeNoAudio')}</dd>
          <dt>{t('EditPage_InfoCurrentCover')}</dt>
          <dd>{t('EditPage_InfoFrameAndTime', edit.cover + 1, edit.cover / fps)}</dd>
        </dl>
      </section>
      <section class="sec">
        <div class="h2row">
          <div class="h2">{t('EditPage_InfoMediaSpecs')}</div>
          <button type="button" class="btn subtle sm" class:on={edit.privacy} aria-pressed={edit.privacy} onclick={() => edit.togglePrivacy()}>
            <Icon name="shield" size={14} />{edit.privacy ? t('EditPage_PrivacyStrippedBadge') : t('EditPage_PrivacyStripBtn')}
          </button>
        </div>
        <div class="h3">{t('EditPage_InspectorPhotoSectionTitle')}</div>
        <dl class="kv">
          <dt>{t('EditPage_InspectorPhotoResLabel')}</dt>
          <dd>{s.image.width} × {s.image.height} · {ratioLabel(s.image.width, s.image.height)}</dd>
          <dt>{t('EditPage_InfoPhotoPixelLabel')}</dt>
          <dd>{t('EditPage_InfoPhotoPixels', null, (s.image.width * s.image.height) / 10000)}</dd>
          <dt>{t('EditPage_InspectorPhotoFmtLabel')}</dt>
          <dd>{s.imageExt} · {fmtBytes(s.image.bytes)}</dd>
          <dt>{t('EditPage_InfoColor')}</dt>
          <dd>{t('EditPage_InfoBitDepth', 8)}{exif?.icc ? ` · ${t('EditPage_InfoIccProfile')}` : ' · sRGB'}</dd>
          <dt>{t('EditPage_InspectorExifTimeLabel')}</dt>
          <dd>{exif?.taken ?? t('EditPage_DateTimeNotRecorded')}{exif?.offset ? ` (UTC${exif.offset})` : ''}</dd>
        </dl>
        <div class="h3">{t('EditPage_InspectorVideoSectionTitle')}</div>
        <dl class="kv">
          <dt>{t('EditPage_InspectorVideoSpecLabel')}</dt>
          <dd>{s.video.width} × {s.video.height} · {s.video.codec.toUpperCase()}</dd>
          <dt>{t('EditPage_InfoVideoFrameRate')}</dt>
          <dd>{t('EditPage_TimelineFps', sec(s.video.fps, 2))} · {t('EditPage_FramesCountFmt', s.video.frames)}</dd>
          <dt>{t('EditPage_InspectorVideoSizeLabel')}</dt>
          <dd>{fmtBytes(s.video.bytes)}</dd>
          <dt>{t('EditPage_InspectorPhotoRangeLabel')}</dt>
          <dd>{s.video.hdr ? 'HDR (HLG)' : t('EditPage_BadgeSdr')}</dd>
        </dl>
      </section>
      <section class="sec last">
        <div class="h2">{t('EditPage_InfoShooting')}</div>
        <dl class="kv">
          <dt>{t('EditPage_InspectorExifCameraLabel')}</dt>
          <dd>{edit.privacy ? t('EditPage_PrivacyStrippedBadge') : device}</dd>
          <dt>{t('EditPage_InspectorExifLensLabel')}</dt>
          <dd>{edit.privacy ? t('EditPage_PrivacyStrippedBadge') : (exif?.lens ?? '—')}</dd>
          <dt>{t('EditPage_ApertureLabel').replace(/[：:]\s*$/, '')}</dt>
          <dd>{exif?.aperture ? `f/${sec(exif.aperture, 2)}` : '—'}</dd>
          <dt>{t('EditPage_ShutterSpeedLabel').replace(/[：:]\s*$/, '')}</dt>
          <dd>{shutter}</dd>
          <dt>ISO</dt>
          <dd>{exif?.iso ?? '—'}</dd>
          <dt>{t('EditPage_FocalLengthLabel').replace(/[：:]\s*$/, '')}</dt>
          <dd>{exif?.focal ? `${sec(exif.focal, 2)} mm${exif.focal35 ? ` (${exif.focal35} mm)` : ''}` : '—'}</dd>
          <dt>{t('EditPage_InfoPlace')}</dt>
          <dd>{edit.privacy ? t('EditPage_PrivacyStrippedBadge') : exif?.gps ? t('Demo_GpsYes') : t('EditPage_NoLocation')}</dd>
        </dl>
      </section>
    {:else}
      <section class="sec">
        <div class="h2row">
          <div class="h2">{t('EditPage_InspectorTargetFormatSectionTitle')}</div>
          <button type="button" class="btn sm" onclick={() => edit.save(true)}><Icon name="save" size={14} />{t('EditPage_SaveTo')}</button>
        </div>
        <div class="flabel">{t('EditPage_InspectorTargetProtocolLabel')}</div>
        <Select value={edit.protocol} options={protoOptions} label={t('EditPage_InspectorTargetProtocolLabel')} width="100%" onchange={(v) => edit.setProtocol(v)} />
        <div class="flabel">{t('EditPage_InspectorTargetFormatLabel')}</div>
        <Select value={edit.format} options={formatOptions} label={t('EditPage_InspectorTargetFormatLabel')} width="100%" onchange={(v) => edit.setFormat(v)} />
      </section>
      <section class="sec">
        <div class="h2">{t('EditPage_InspectorOutputPlanTitle')}</div>
        <dl class="kv">
          <dt>{t('EditPage_InspectorOutputFormLabel')}</dt>
          <dd>{t(outDual ? 'EditPage_BadgeDualFile' : 'EditPage_BadgeSingleFile')} (.{outExts[0]} + .{outExts[1]})</dd>
          <dt>{t('EditPage_InspectorOutputVideoProcessLabel')}</dt>
          <dd class="proc">
            {#if reencodeReasons.length}
              <span class="dot warn"></span>{t('EditPage_EncodingReencodeWithReasonsFmt', t('EditPage_EncodingReencodeShort'), reencodeReasons.join(t('EditPage_ReencodeReasonSep')))}
            {:else}
              <span class="dot ok"></span>{t('EditPage_EncodingRemuxCopyShort')}
            {/if}
          </dd>
        </dl>
        <div class="lbl top">{t('EditPage_InspectorOutputFileNameLabel')}</div>
        <div class="mono">{edit.copyName || imageName(s)}</div>
      </section>
      <section class="sec last">
        <div class="h2row">
          <div class="h2">{t('EditPage_InspectorDraftSummaryTitle')}</div>
          {#if edit.pending}
            <button type="button" class="btn subtle sm" onclick={() => edit.resetAll()}><Icon name="arrowReset" size={14} />{t('EditPage_InspectorResetDraft')}</button>
          {/if}
        </div>
        {#if edit.pending}
          <div class="pills">
            {#each edit.pills as p (p)}<span class="pill">{p}</span>{/each}
          </div>
        {:else}
          <div class="none">{t('EditPage_InspectorNoDraftHint')}</div>
        {/if}
      </section>
    {/if}
  </div>
</aside>

<style>
  .ins {
    width: clamp(270px, 24%, 330px);
    flex: none;
    display: flex;
    flex-direction: column;
    overflow: hidden;
  }
  .tabs {
    padding: 10px 12px 8px;
    border-bottom: 1px solid var(--divider);
  }
  .seg.full {
    display: flex;
    width: 100%;
  }
  .seg.full > button {
    flex: 1;
    justify-content: center;
    height: 28px;
  }
  .scroll {
    flex: 1;
    min-height: 0;
    overflow-y: auto;
    padding: 4px 12px 12px;
  }
  .sec {
    display: flex;
    flex-direction: column;
    gap: 8px;
    padding: 12px 0;
    border-bottom: 1px solid var(--divider);
  }
  .sec.last {
    border-bottom: 0;
  }
  .mrow {
    display: flex;
    gap: 10px;
    align-items: center;
  }
  .th {
    display: block;
    width: 54px;
    height: 54px;
    flex: none;
    border-radius: 4px;
    object-fit: cover;
    background-size: 2400% 100%;
    background-repeat: no-repeat;
    background-color: var(--surface-3);
    box-shadow: 0 0 0 1px var(--border);
  }
  .mtxt {
    min-width: 0;
  }
  .h {
    font-weight: 600;
    font-size: 13.5px;
  }
  .h2 {
    font-weight: 600;
    font-size: 13.5px;
  }
  .h3 {
    margin-top: 4px;
    font-weight: 600;
    font-size: 12.5px;
  }
  .h2row {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 8px;
  }
  .sub {
    color: var(--text-2);
    font-size: 12.5px;
    margin-top: 2px;
  }
  .two {
    display: grid;
    grid-template-columns: 1fr 1fr;
    gap: 6px;
  }
  .two :global(.btn),
  .three :global(.btn) {
    padding: 0 6px;
    min-width: 0;
  }
  .three {
    display: grid;
    grid-template-columns: repeat(3, 1fr);
    gap: 6px;
  }
  .three :global(.btn.active) {
    background: var(--surface-3);
    border-color: var(--border-strong);
  }
  .anchor {
    display: flex;
    flex-direction: column;
    gap: 6px;
    padding: 10px;
    border-radius: 6px;
    background: var(--surface-2);
  }
  .arow {
    display: flex;
    align-items: center;
    justify-content: space-between;
  }
  .lbl {
    font-size: 12px;
    color: var(--text-2);
  }
  .lbl.top {
    margin-top: 2px;
  }
  .val {
    font-size: 13px;
    font-weight: 500;
    margin-top: 2px;
  }
  .hr {
    height: 1px;
    background: var(--divider);
    margin: 2px 0;
  }
  .rowbtn {
    display: flex;
    align-items: center;
    gap: 8px;
    height: 32px;
    padding: 0 10px;
    border-radius: 4px;
    border: 1px solid var(--control-border);
    background: var(--control);
    font-size: 12.5px;
    cursor: pointer;
  }
  .rowbtn:hover {
    background: var(--control-hover);
  }
  .grow {
    flex: 1;
  }
  .kv1 {
    font-size: 12px;
    color: var(--text-2);
  }
  .clipline {
    display: flex;
    justify-content: space-between;
    font-size: 12.5px;
  }
  .acc {
    color: var(--accent);
    font-variant-numeric: tabular-nums;
  }
  .minibar {
    display: flex;
    gap: 2px;
    height: 8px;
  }
  .mb {
    border-radius: 2px;
    background: var(--wave);
    opacity: 0.75;
  }
  .mb.sel {
    opacity: 1;
    box-shadow: 0 0 0 1.5px var(--text);
  }
  .mb.muted {
    background: var(--wave-muted);
  }
  .ihead {
    display: flex;
    align-items: center;
    gap: 10px;
  }
  .iico {
    display: grid;
    place-items: center;
    width: 36px;
    height: 36px;
    border-radius: 6px;
    background: var(--surface-3);
  }
  .kv {
    display: grid;
    grid-template-columns: max-content 1fr;
    gap: 7px 14px;
    margin: 4px 0 0;
    font-size: 12.5px;
  }
  .kv dt {
    color: var(--text-2);
  }
  .kv dd {
    margin: 0;
    min-width: 0;
    overflow-wrap: anywhere;
  }
  .proc {
    display: flex;
    align-items: center;
    gap: 6px;
  }
  .dot.ok {
    color: var(--success);
  }
  .dot.warn {
    color: var(--warning);
  }
  .flabel {
    font-size: 12.5px;
    color: var(--text-2);
    margin-top: 4px;
  }
  .mono {
    font-family: ui-monospace, 'Cascadia Mono', Consolas, monospace;
    font-size: 12.5px;
    overflow-wrap: anywhere;
  }
  .pills {
    display: flex;
    flex-wrap: wrap;
    gap: 6px;
  }
  .pill {
    padding: 3px 9px;
    border-radius: 12px;
    background: var(--surface-3);
    font-size: 12px;
  }
  .none {
    color: var(--text-3);
    font-size: 12.5px;
    padding: 8px 0;
  }
  .slot {
    display: flex;
    align-items: center;
    gap: 10px;
    width: 100%;
    margin-top: 10px;
    padding: 12px;
    border-radius: 6px;
    border: 1px solid var(--border);
    background: var(--surface);
    text-align: left;
    cursor: pointer;
  }
  .slot:hover {
    background: var(--control-hover);
  }
  .slot-t {
    flex: 1;
    display: flex;
    flex-direction: column;
  }
  .slot-t small {
    color: var(--text-2);
    font-size: 12px;
  }
  .slot > :global(.ic:last-child) {
    color: var(--accent);
  }
  .scroll :global(.btn.wide) {
    width: 100%;
    margin-top: 8px;
  }
  @container lpb (max-width: 720px) {
    .ins {
      position: absolute;
      right: 0;
      top: 0;
      bottom: 0;
      z-index: 25;
      width: min(296px, calc(100% - 8px));
      box-shadow: var(--shadow-lg);
    }
  }
</style>
