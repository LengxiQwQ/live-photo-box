import { getContext, setContext } from 'svelte';
import { samples } from './data';
import { EditStore } from './pages/edit/store.svelte';
import { type Dict, format, type Lang, loadAppStrings, lookup } from './strings';

export type Page = 'home' | 'edit' | 'merge' | 'split' | 'repair' | 'settings' | 'about';
export type Theme = 'light' | 'dark';
export type ThemePref = Theme | 'system';

export interface Toast {
  id: number;
  kind: 'info' | 'success' | 'warning';
  message: string;
  link?: { href: string; label: string };
}

export interface Progress {
  title: string;
  detail?: string;
  value: number;
}

export interface ConfirmRequest {
  title: string;
  message: string;
  ok: string;
  cancel: string;
  resolve: (ok: boolean) => void;
}

let toastSeq = 1;

export class DemoState {
  page = $state<Page>('edit');
  visited = $state<Record<string, boolean>>({ edit: true });
  themePref = $state<ThemePref>('light');
  systemDark = $state(false);
  theme = $derived<Theme>(this.themePref === 'system' ? (this.systemDark ? 'dark' : 'light') : this.themePref);
  lang = $state<Lang>('zh');
  dict = $state.raw<Dict>({});
  ready = $state(false);
  navCollapsed = $state(false);
  standalone = $state(false);
  isFullscreen = $state(false);
  backHref = $state('/#try');
  downloadHref = $state('#finale');
  lastEscapeConsumedAt = 0;

  resolvedBackHref = $derived(this.standalone ? (this.lang === 'en' ? '/en/#try' : '/#try') : this.backHref);
  resolvedDownloadHref = $derived(this.standalone ? (this.lang === 'en' ? '/en/#finale' : '/#finale') : this.downloadHref);
  toasts = $state<Toast[]>([]);
  progress = $state<Progress | null>(null);
  pickerOpen = $state(false);
  confirmReq = $state<ConfirmRequest | null>(null);
  edit: EditStore;
  settings = $state({
    timelineLabels: false,
    rememberLayout: true,
    recursive: true,
    preserveSub: false,
    backdrop: 'mica',
    notify: true,
  });
  onToggleFullscreen: (() => void) | undefined = undefined;
  onExitFullscreen: (() => void) | undefined = undefined;
  onMinimizeInline: (() => void) | undefined = undefined;
  root: HTMLElement | null = null;

  constructor() {
    this.edit = new EditStore(this);
    // Load the first built-in sample out of the box so the editor is alive immediately.
    if (samples[0]) {
      this.edit.load(samples[0]);
    }
  }

  toggleFullscreen() {
    if (!this.standalone && this.onToggleFullscreen) {
      this.onToggleFullscreen();
      return;
    }
    const el = this.root;
    if (!el) return;
    if (document.fullscreenElement) document.exitFullscreen().catch(() => {});
    else el.requestFullscreen?.().catch(() => {});
  }

  exitFullscreen() {
    if (this.onExitFullscreen) {
      this.onExitFullscreen();
    } else if (document.fullscreenElement) {
      document.exitFullscreen().catch(() => {});
    }
  }

  handleWindowMinimizeOrClose() {
    if (this.standalone) {
      window.location.href = this.resolvedBackHref;
      return;
    }
    if (this.isFullscreen) {
      this.exitFullscreen();
      return;
    }
    if (this.page === 'edit' && this.edit.sample) {
      void this.edit.requestClose();
    } else {
      this.onMinimizeInline?.();
    }
  }

  markEscapeConsumed() {
    this.lastEscapeConsumedAt = performance.now();
  }

  /** Consumes an Escape press if an inner overlay/maximized preview is active. Returns true if consumed. */
  consumeInnerEscape(): boolean {
    if (performance.now() - this.lastEscapeConsumedAt < 160) return true;
    if (this.progress) {
      this.markEscapeConsumed();
      return true;
    }
    if (this.confirmReq) {
      this.markEscapeConsumed();
      this.confirmReq.resolve(false);
      return true;
    }
    if (this.pickerOpen) {
      this.markEscapeConsumed();
      this.pickerOpen = false;
      return true;
    }
    if (this.page === 'edit' && this.edit.maximized) {
      this.markEscapeConsumed();
      this.edit.maximized = false;
      return true;
    }
    if (this.page === 'edit' && this.edit.selected !== null) {
      this.markEscapeConsumed();
      this.edit.selected = null;
      return true;
    }
    return false;
  }

  ask(title: string, message: string, ok: string, cancel: string): Promise<boolean> {
    return new Promise((resolve) => {
      this.confirmReq = {
        title,
        message,
        ok,
        cancel,
        resolve: (v) => {
          this.confirmReq = null;
          resolve(v);
        },
      };
    });
  }

  t = (key: string, ...args: unknown[]): string => {
    const v = lookup(this.dict, this.lang, key);
    return format(v ?? key, args);
  };

  private wantLang: Lang | null = null;

  async setLang(lang: Lang) {
    this.wantLang = lang;
    const dict = await loadAppStrings(lang);
    if (this.wantLang !== lang) return;
    this.dict = dict;
    this.lang = lang;
    this.ready = true;
  }

  navigate(p: Page) {
    this.page = p;
    this.visited[p] = true;
  }

  toast(message: string, opts: Partial<Omit<Toast, 'id' | 'message'>> = {}) {
    const id = toastSeq++;
    this.toasts = [...this.toasts.slice(-2), { id, kind: opts.kind ?? 'info', message, link: opts.link }];
    setTimeout(() => this.dismissToast(id), opts.link ? 6500 : 3800);
  }

  dismissToast(id: number) {
    this.toasts = this.toasts.filter((x) => x.id !== id);
  }

  /** Short believable progress simulation (resolves when finished). */
  runProgress(title: string, ms = 1100, detail?: string): Promise<void> {
    return new Promise((resolve) => {
      const start = performance.now();
      this.progress = { title, detail, value: 0 };
      const step = () => {
        const p = Math.min(1, (performance.now() - start) / ms);
        const v = 1 - (1 - p) ** 2;
        if (this.progress) this.progress.value = Math.round(v * 100);
        if (p < 1) {
          setTimeout(step, 36);
        } else {
          setTimeout(() => {
            this.progress = null;
            resolve();
          }, 140);
        }
      };
      step();
    });
  }
}

const KEY = Symbol('lpb-demo');

export function provideDemo(state: DemoState) {
  setContext(KEY, state);
}

export function useDemo(): DemoState {
  return getContext<DemoState>(KEY);
}
