import { getContext, setContext } from 'svelte';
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
  downloadHref = '#download';
  onRequestFullscreen: (() => void) | undefined = undefined;
  root: HTMLElement | null = null;

  constructor() {
    this.edit = new EditStore(this);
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
    setTimeout(() => this.dismissToast(id), opts.link ? 6500 : 4200);
  }

  dismissToast(id: number) {
    this.toasts = this.toasts.filter((x) => x.id !== id);
  }

  /** Short believable progress simulation (resolves when finished). */
  runProgress(title: string, ms = 1400, detail?: string): Promise<void> {
    return new Promise((resolve) => {
      const start = performance.now();
      this.progress = { title, detail, value: 0 };
      const step = () => {
        const p = Math.min(1, (performance.now() - start) / ms);
        // ease-out so it feels like real work finishing
        const v = 1 - (1 - p) ** 2;
        if (this.progress) this.progress.value = Math.round(v * 100);
        if (p < 1) {
          setTimeout(step, 40);
        } else {
          setTimeout(() => {
            this.progress = null;
            resolve();
          }, 160);
        }
      };
      step();
    });
  }

  /** Every file-writing / OS action ends here: optional simulation, then the honest demo notice. */
  async guard(opts: { title?: string; ms?: number; detail?: string } = {}) {
    if (this.progress) return;
    if (opts.title) await this.runProgress(opts.title, opts.ms ?? 1400, opts.detail);
    this.toast(this.t('Demo_Guard'), { kind: 'info', link: { href: this.downloadHref, label: this.t('Demo_GetApp') } });
  }
}

const KEY = Symbol('lpb-demo');

export function provideDemo(state: DemoState) {
  setContext(KEY, state);
}

export function useDemo(): DemoState {
  return getContext<DemoState>(KEY);
}
