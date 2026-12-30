import { setActiveSample } from '~/lib/frames';
import type { Sample } from '../../data';
import type { DemoState } from '../../state.svelte';

export interface Clip {
  id: number;
  /** source frame range [start, end) */
  start: number;
  end: number;
  muted: boolean;
}

interface Snap {
  clips: Clip[];
  cover: number;
  rotation: number;
  flip: boolean;
  protocol: string;
  format: string;
  privacy: boolean;
}

export interface ProtocolDef {
  id: string;
  key: string;
  dual?: boolean;
  formats: string[];
}

export const PROTOCOLS: ProtocolDef[] = [
  { id: 'keep', key: 'EditPage_TargetProtocolKeep', formats: [] },
  { id: 'apple', key: 'EditPage_Protocol_Apple', dual: true, formats: ['SplitPage_OutputFormat_JpgMov', 'SplitPage_OutputFormat_HeicMov'] },
  {
    id: 'v2',
    key: 'EditPage_Protocol_GoogleV2',
    formats: ['MergePage_OutputFormat_JPEG_MP4', 'MergePage_OutputFormat_HEIC_MP4', 'MergePage_OutputFormat_HEIC_MP4_H265'],
  },
  { id: 'v1', key: 'EditPage_Protocol_GoogleV1', formats: ['MergePage_OutputFormat_JPEG_MP4'] },
  { id: 'samsung', key: 'EditPage_Protocol_Samsung', formats: ['MergePage_OutputFormat_JPEG_MP4', 'MergePage_OutputFormat_HEIC_MP4'] },
  { id: 'huawei', key: 'EditPage_Protocol_Huawei', formats: ['MergePage_OutputFormat_JPEG_MP4', 'MergePage_OutputFormat_HEIC_MOV'] },
  { id: 'oppo', key: 'EditPage_Protocol_OPPO', formats: ['MergePage_OutputFormat_JPEG_MP4', 'MergePage_OutputFormat_HEIC_MP4_H265'] },
  { id: 'vivo', key: 'EditPage_Protocol_Vivo', formats: ['MergePage_OutputFormat_JPEG_MP4', 'MergePage_OutputFormat_HEIC_MP4_H265'] },
];

let clipSeq = 1;
const clamp = (v: number, lo: number, hi: number) => Math.min(hi, Math.max(lo, v));

export class EditStore {
  demo: DemoState;
  sample = $state.raw<Sample | null>(null);
  loading = $state(false);
  clips = $state.raw<Clip[]>([]);
  cover = $state(0);
  originalCover = $state(0);
  rotation = $state(0);
  flip = $state(false);
  protocol = $state('keep');
  format = $state('keep');
  privacy = $state(false);
  tf = $state(0);
  playing = $state(false);
  loop = $state(true);
  previewMute = $state(false);
  comparing = $state(false);
  viewCover = $state(false);
  selected = $state<number | null>(null);
  zoom = $state(1);
  view = $state<'time' | 'frames'>('time');
  tab = $state<'edit' | 'info' | 'output'>('edit');
  inspectorOpen = $state(true);
  canvasZoom = $state(1);
  panX = $state(0);
  panY = $state(0);
  maximized = $state(false);
  playbackRate = $state(1);
  syncing = $state(false);
  diagDismissed = $state(false);
  history = $state.raw<Snap[]>([]);
  hIndex = $state(0);
  video: HTMLVideoElement | null = null;
  private raf = 0;
  private playCi = 0;
  private syncTimer: ReturnType<typeof setTimeout> | undefined;

  /** effective rate = frames / duration so the timeline maps exactly onto the preview video */
  fps = $derived(
    this.sample ? this.sample.video.frames / (this.sample.video.duration || this.sample.video.frames / (this.sample.video.fps || 30)) : 30,
  );
  frames = $derived(this.sample?.video.frames ?? 0);
  total = $derived(this.clips.reduce((a, c) => a + c.end - c.start, 0));
  coverReplaced = $derived(this.cover !== this.originalCover);
  canUndo = $derived(this.hIndex > 0);
  canRedo = $derived(this.hIndex < this.history.length - 1);
  current = $derived(this.clips.length ? this.locate(this.tf) : null);
  currentSrc = $derived(this.current?.src ?? 0);
  selectedIndex = $derived(this.selected === null ? -1 : this.clips.findIndex((c) => c.id === this.selected));
  coverTf = $derived(this.srcToTf(this.cover));
  originalCoverTf = $derived(this.srcToTf(this.originalCover));
  showStill = $derived(
    !!this.sample &&
      (this.comparing ||
        (this.viewCover && !this.coverReplaced) ||
        (!this.playing && !this.viewCover && !this.coverReplaced && this.currentSrc === this.originalCover)),
  );
  clipsEdited = $derived(
    this.clips.length !== 1 || (this.clips.length === 1 && (this.clips[0].start !== 0 || this.clips[0].end !== this.frames)),
  );
  mutedCount = $derived(this.clips.filter((c) => c.muted).length);

  pills = $derived.by(() => {
    const t = this.demo.t;
    const out: string[] = [];
    if (!this.sample) return out;
    if (this.coverReplaced) out.push(t('EditPage_DraftPillCoverFrame', this.cover + 1));
    if (this.clipsEdited)
      out.push(this.clips.length > 1 ? t('EditPage_DraftPillTimelineClipsFmt', this.clips.length) : t('EditPage_DraftPillTrim'));
    if (this.mutedCount) out.push(t('EditPage_DraftPillMutedSpansFmt', this.mutedCount));
    if (this.rotation) out.push(t('EditPage_DraftPillRotation', this.rotation));
    if (this.flip) out.push(t('EditPage_DraftPillFlipH'));
    if (this.protocol !== 'keep') out.push(t('EditPage_DraftPillProtocol'));
    if (this.format !== 'keep') out.push(t('EditPage_DraftPillFormat'));
    if (this.privacy) out.push(t('EditPage_DraftPillPrivacyStripAll'));
    return out;
  });
  pending = $derived(this.pills.length);

  constructor(demo: DemoState) {
    this.demo = demo;
  }

  locate(tf: number): { ci: number; src: number; offset: number } {
    let acc = 0;
    for (let i = 0; i < this.clips.length; i++) {
      const c = this.clips[i];
      const len = c.end - c.start;
      if (tf < acc + len) return { ci: i, src: c.start + Math.max(0, Math.floor(tf - acc)), offset: acc };
      acc += len;
    }
    const last = this.clips[this.clips.length - 1];
    if (!last) return { ci: 0, src: 0, offset: 0 };
    return { ci: this.clips.length - 1, src: last.end - 1, offset: acc - (last.end - last.start) };
  }

  srcToTf(src: number): number | null {
    let acc = 0;
    for (const c of this.clips) {
      if (src >= c.start && src < c.end) return acc + (src - c.start);
      acc += c.end - c.start;
    }
    return null;
  }

  clipStartTf(i: number): number {
    let acc = 0;
    for (let k = 0; k < i && k < this.clips.length; k++) acc += this.clips[k].end - this.clips[k].start;
    return acc;
  }

  load(sample: Sample) {
    this.pause();
    this.sample = sample;
    this.loading = true;
    const frames = sample.video.frames;
    this.clips = [{ id: clipSeq++, start: 0, end: frames, muted: false }];
    this.originalCover = Math.floor(frames / 2);
    this.cover = this.originalCover;
    this.rotation = 0;
    this.flip = false;
    this.protocol = 'keep';
    this.format = 'keep';
    this.privacy = false;
    this.selected = null;
    this.zoom = 1;
    this.canvasZoom = 1;
    this.panX = 0;
    this.panY = 0;
    this.viewCover = false;
    this.comparing = false;
    this.playbackRate = 1;
    this.diagDismissed = false;
    this.view = 'time';
    this.tf = this.originalCover;
    this.history = [this.snap()];
    this.hIndex = 0;
  }

  private async confirmDiscard(): Promise<boolean> {
    if (!this.sample || this.pending === 0) return true;
    const t = this.demo.t;
    return this.demo.ask(
      t('EditPage_DiscardDraftDialog_Title'),
      t('EditPage_DiscardDraftDialog_MessageCountFmt', this.pending),
      t('EditPage_UnsavedDraftDiscardBtn'),
      t('Msg_Cancel'),
    );
  }

  async requestOpen(sample: Sample) {
    if (this.sample?.id === sample.id && this.pending === 0) return;
    if (!(await this.confirmDiscard())) return;
    this.load(sample);
    if (!this.demo.standalone) setActiveSample(sample.id);
  }

  async requestClose() {
    if (!(await this.confirmDiscard())) return;
    this.close();
  }

  copyName = $derived.by(() => {
    const s = this.sample;
    if (!s) return '';
    return `${s.displayName}_edited.${s.imageExt.toLowerCase()}`;
  });

  async save(as = false) {
    if (!this.sample || this.demo.progress) return;
    this.pause();
    const t = this.demo.t;
    const targetName = this.copyName;
    await this.demo.runProgress(t(as ? 'EditPage_SaveAsInProgress' : 'EditPage_SaveCopyInProgress'), 1200, targetName);
    this.demo.toast(t('Demo_SavedCopy', targetName), { kind: 'success' });
  }

  async runExport(progressKey: string, label: string, ms = 1100) {
    if (!this.sample || this.demo.progress) return;
    this.pause();
    await this.demo.runProgress(this.demo.t(progressKey), ms, label);
    this.demo.toast(this.demo.t('Demo_ExportedItem', label), { kind: 'success' });
  }

  cyclePlaybackRate() {
    const rates = [1, 1.5, 2, 0.5];
    const idx = rates.indexOf(this.playbackRate);
    this.playbackRate = rates[(idx + 1) % rates.length];
    if (this.video) this.video.playbackRate = this.playbackRate;
    this.demo.toast(this.demo.t('Demo_SpeedChangedFmt', this.playbackRate.toFixed(1)), { kind: 'info' });
  }

  insertFreezeFrame() {
    if (!this.sample || !this.current) return;
    this.pause();
    const { ci, src } = this.current;
    const c = this.clips[ci];
    const freezeLen = Math.min(12, Math.max(4, Math.round(this.fps * 0.4)));
    const fStart = clamp(src, 0, Math.max(0, this.frames - 2));
    const fEnd = clamp(fStart + freezeLen, fStart + 1, this.frames);
    const freezeClip: Clip = { id: clipSeq++, start: fStart, end: fEnd, muted: true };
    let nextClips: Clip[];
    if (src > c.start && src < c.end) {
      const left: Clip = { id: clipSeq++, start: c.start, end: src, muted: c.muted };
      const right: Clip = { id: clipSeq++, start: src, end: c.end, muted: c.muted };
      nextClips = [...this.clips.slice(0, ci), left, freezeClip, right, ...this.clips.slice(ci + 1)];
    } else if (src <= c.start) {
      nextClips = [...this.clips.slice(0, ci), freezeClip, ...this.clips.slice(ci)];
    } else {
      nextClips = [...this.clips.slice(0, ci + 1), freezeClip, ...this.clips.slice(ci + 1)];
    }
    this.clips = nextClips;
    this.selected = freezeClip.id;
    this.commit();
    this.flashSync();
    this.demo.toast(this.demo.t('Demo_FreezeInserted', src + 1), { kind: 'success' });
  }

  close() {
    this.pause();
    this.sample = null;
    this.clips = [];
    this.history = [];
    this.hIndex = 0;
    this.maximized = false;
    this.video = null;
  }

  // ---------- history ----------
  private snap(): Snap {
    return {
      clips: this.clips,
      cover: this.cover,
      rotation: this.rotation,
      flip: this.flip,
      protocol: this.protocol,
      format: this.format,
      privacy: this.privacy,
    };
  }

  private restore(s: Snap) {
    this.clips = s.clips;
    this.cover = s.cover;
    this.rotation = s.rotation;
    this.flip = s.flip;
    this.protocol = s.protocol;
    this.format = s.format;
    this.privacy = s.privacy;
    if (this.selected !== null && !this.clips.some((c) => c.id === this.selected)) this.selected = null;
    this.seek(Math.min(this.tf, Math.max(0, this.total - 1)));
    this.flashSync();
  }

  commit() {
    const s = this.snap();
    this.history = [...this.history.slice(0, this.hIndex + 1), s];
    this.hIndex = this.history.length - 1;
  }

  undo() {
    if (!this.canUndo) return;
    this.hIndex--;
    this.restore(this.history[this.hIndex]);
  }

  redo() {
    if (!this.canRedo) return;
    this.hIndex++;
    this.restore(this.history[this.hIndex]);
  }

  resetAll() {
    if (!this.history.length) return;
    this.restore(this.history[0]);
    this.commit();
  }

  flashSync() {
    this.syncing = true;
    clearTimeout(this.syncTimer);
    this.syncTimer = setTimeout(() => {
      this.syncing = false;
    }, 700);
  }

  // ---------- playback ----------
  attach(v: HTMLVideoElement | null) {
    this.video = v;
    if (v) {
      v.playbackRate = this.playbackRate;
      this.seek(this.tf);
    }
  }

  togglePlay() {
    if (this.playing) this.pause();
    else this.play();
  }

  play() {
    const v = this.video;
    if (!v || !this.total || this.loading) return;
    this.viewCover = false;
    if (this.tf >= this.total - 1) this.tf = 0;
    const loc = this.locate(this.tf);
    this.playCi = loc.ci;
    v.playbackRate = this.playbackRate;
    v.currentTime = loc.src / this.fps + 0.001;
    v.muted = this.previewMute || this.clips[loc.ci].muted;
    this.playing = true;
    v.play().catch(() => {
      // autoplay policy: retry muted so the preview still works without a user gesture
      v.muted = true;
      this.previewMute = true;
      v.play().catch(() => {
        this.playing = false;
      });
    });
    cancelAnimationFrame(this.raf);
    this.schedule();
  }

  /** rAF when visible; timer fallback so background tabs still advance the playhead. */
  private schedule() {
    if (typeof document !== 'undefined' && document.hidden) {
      this.raf = window.setTimeout(this.tick, 50) as unknown as number;
    } else {
      this.raf = requestAnimationFrame(this.tick);
    }
  }

  pause() {
    if (!this.playing) return;
    this.playing = false;
    cancelAnimationFrame(this.raf);
    clearTimeout(this.raf);
    this.video?.pause();
    this.seek(this.tf);
  }

  private tick = () => {
    const v = this.video;
    if (!this.playing || !v) return;
    const fps = this.fps;
    const src = v.currentTime * fps;
    let c = this.clips[this.playCi];
    if (!c) {
      this.pause();
      return;
    }
    if (src >= c.end - 0.02 || v.ended) {
      if (this.playCi + 1 < this.clips.length) {
        this.playCi++;
      } else if (this.loop) {
        this.playCi = 0;
      } else {
        this.tf = this.total - 1;
        this.pause();
        return;
      }
      c = this.clips[this.playCi];
      v.currentTime = c.start / fps + 0.001;
      if (v.paused) v.play().catch(() => {});
      this.tf = this.clipStartTf(this.playCi);
    } else {
      const len = c.end - c.start;
      this.tf = this.clipStartTf(this.playCi) + clamp(Math.floor(src - c.start), 0, len - 1);
    }
    v.muted = this.previewMute || c.muted;
    this.schedule();
  };

  seek(tf: number) {
    if (!this.total) return;
    this.tf = clamp(Math.round(tf), 0, this.total - 1);
    const v = this.video;
    if (!v) return;
    const loc = this.locate(this.tf);
    if (this.playing) {
      this.playCi = loc.ci;
      v.currentTime = loc.src / this.fps + 0.001;
    } else {
      this.showVideoFrame(loc.src);
    }
  }

  showVideoFrame(src: number) {
    const v = this.video;
    if (!v) return;
    const dur = Number.isFinite(v.duration) && v.duration > 0 ? v.duration : this.sample?.video.duration || 1;
    v.currentTime = Math.min(dur - 0.005, (src + 0.5) / this.fps);
  }

  step(d: number) {
    if (this.playing) this.pause();
    this.viewCover = false;
    this.seek(this.tf + d);
  }

  setViewCover(on: boolean) {
    this.pause();
    this.viewCover = on;
    if (on && this.coverReplaced) this.showVideoFrame(this.cover);
    else this.seek(this.tf);
  }

  // ---------- edits ----------
  setCover(src = this.currentSrc) {
    if (!this.sample || src === this.cover) return;
    this.cover = src;
    this.commit();
  }

  split(): boolean {
    if (!this.current) return false;
    const { ci, src } = this.current;
    const c = this.clips[ci];
    if (src <= c.start || src >= c.end) {
      this.demo.toast(this.demo.t('Demo_SplitBoundary'), { kind: 'warning' });
      return false;
    }
    const left: Clip = { id: clipSeq++, start: c.start, end: src, muted: c.muted };
    const right: Clip = { id: clipSeq++, start: src, end: c.end, muted: c.muted };
    this.clips = [...this.clips.slice(0, ci), left, right, ...this.clips.slice(ci + 1)];
    this.selected = right.id;
    this.commit();
    this.flashSync();
    return true;
  }

  private targetIndex(): number {
    if (this.selectedIndex >= 0) return this.selectedIndex;
    return this.current?.ci ?? -1;
  }

  deleteClip() {
    const i = this.targetIndex();
    if (i < 0) return;
    if (this.clips.length <= 1) {
      this.demo.toast(this.demo.t('EditTimeline_DeleteClipNeedSplit'), { kind: 'warning' });
      return;
    }
    this.pause();
    this.clips = this.clips.filter((_, k) => k !== i);
    this.selected = null;
    this.commit();
    this.seek(this.clipStartTf(Math.min(i, this.clips.length - 1)));
    this.flashSync();
  }

  toggleClipMute() {
    const i = this.targetIndex();
    if (i < 0) return;
    this.clips = this.clips.map((c, k) => (k === i ? { ...c, muted: !c.muted } : c));
    this.commit();
  }

  trimStart() {
    if (!this.current) return;
    const { ci, src } = this.current;
    const c = this.clips[ci];
    if (src <= c.start) return;
    this.clips = this.clips.map((x, k) => (k === ci ? { ...x, id: clipSeq++, start: src } : x));
    this.commit();
    this.seek(this.clipStartTf(ci));
    this.flashSync();
  }

  trimEnd() {
    if (!this.current) return;
    const { ci, src } = this.current;
    const c = this.clips[ci];
    if (src + 1 >= c.end) return;
    this.clips = this.clips.map((x, k) => (k === ci ? { ...x, id: clipSeq++, end: src + 1 } : x));
    this.commit();
    this.seek(this.tf);
    this.flashSync();
  }

  rotate(dir: 1 | -1) {
    this.rotation = (this.rotation + (dir > 0 ? 90 : 270)) % 360;
    this.commit();
  }

  toggleFlip() {
    this.flip = !this.flip;
    this.commit();
  }

  setProtocol(p: string) {
    if (p === this.protocol) return;
    this.protocol = p;
    this.format = 'keep';
    this.commit();
  }

  togglePrivacy() {
    this.privacy = !this.privacy;
    this.commit();
  }

  resetClips() {
    if (!this.clipsEdited && !this.mutedCount) return;
    this.clips = [{ id: clipSeq++, start: 0, end: this.frames, muted: false }];
    this.selected = null;
    this.commit();
    this.seek(Math.min(this.tf, this.total - 1));
    this.flashSync();
  }

  setFormat(f: string) {
    if (f === this.format) return;
    this.format = f;
    this.commit();
  }
}
