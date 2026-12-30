<script lang="ts">
import { onMount } from 'svelte';
import { MediaQuery } from 'svelte/reactivity';
import { activeSampleId } from '~/lib/frames';
import { nav } from '~/lib/progress';
import { samples } from './data';
import About from './pages/About.svelte';
import EditPage from './pages/edit/EditPage.svelte';
import Home from './pages/Home.svelte';
import Merge from './pages/Merge.svelte';
import Repair from './pages/Repair.svelte';
import Settings from './pages/Settings.svelte';
import Split from './pages/Split.svelte';
import ConfirmDialog from './shell/ConfirmDialog.svelte';
import FilePicker from './shell/FilePicker.svelte';
import ProgressDialog from './shell/ProgressDialog.svelte';
import Sidebar from './shell/Sidebar.svelte';
import TitleBar from './shell/TitleBar.svelte';
import Toasts from './shell/Toasts.svelte';
import { DemoState, type Page, provideDemo } from './state.svelte';
import { DEMO, type Lang } from './strings';

type FsWin = Window & {
  __lpbDemoFs?: boolean;
  __lpbConsumeEscape?: () => boolean;
};

let {
  lang = 'zh',
  theme = 'light',
  standalone = false,
  isFullscreen = false,
  backHref = '/#try',
  downloadHref = '#finale',
  onToggleFullscreen,
  onExitFullscreen,
  onMinimizeInline,
}: {
  lang?: Lang;
  theme?: 'light' | 'dark';
  standalone?: boolean;
  isFullscreen?: boolean;
  backHref?: string;
  downloadHref?: string;
  onToggleFullscreen?: () => void;
  onExitFullscreen?: () => void;
  onMinimizeInline?: () => void;
} = $props();

const demo = new DemoState();
provideDemo(demo);
const edit = demo.edit;

// Props are the initial values; in-demo settings can change theme/lang afterwards.
$effect.pre(() => {
  demo.themePref = theme;
});
$effect.pre(() => {
  demo.standalone = standalone;
  demo.isFullscreen = isFullscreen;
  demo.backHref = backHref;
  demo.downloadHref = downloadHref;
  demo.onToggleFullscreen = onToggleFullscreen;
  demo.onExitFullscreen = onExitFullscreen;
  demo.onMinimizeInline = onMinimizeInline;
});
$effect(() => {
  demo.setLang(lang);
});

const prefersDark = new MediaQuery('(prefers-color-scheme: dark)');
$effect(() => {
  demo.systemDark = prefersDark.current;
});

let root: HTMLDivElement | undefined = $state();
onMount(() => {
  demo.root = root ?? null;

  // Sync built-in sample with landing page SampleSwitcher when no unsaved edits exist
  const beforeSwitch = (event: Event) => {
    const id = (event as CustomEvent<string>).detail;
    const next = samples.find((s) => s.id === id);
    if (!next || !edit.pending || edit.sample?.id === id) return;
    event.preventDefault();
    if (demo.confirmReq) return;
    if (!demo.isFullscreen && !demo.standalone) nav.scrollTo('#try', true);
    void edit.requestOpen(next);
  };
  window.addEventListener('lpb:sample-request', beforeSwitch);
  const unsubSample = activeSampleId.subscribe((id) => {
    const matched = samples.find((s) => s.id === id);
    if (matched && edit.sample?.id !== matched.id && edit.pending === 0) {
      edit.load(matched);
    }
  });

  // Auto-collapse sidebar & inspector when layout width < 1080px (e.g. mobile fullscreen)
  let wasNarrow = false;
  const ro = new ResizeObserver(([entry]) => {
    const w = entry?.contentRect.width ?? 1200;
    if (w > 0 && w < 1080 && !wasNarrow) {
      wasNarrow = true;
      demo.navCollapsed = true;
      edit.inspectorOpen = false;
    } else if (w >= 1120 && wasNarrow) {
      wasNarrow = false;
      demo.navCollapsed = false;
      edit.inspectorOpen = true;
    }
  });
  if (root) ro.observe(root);

  // Pause video playback automatically when #try scrolls out of the viewport (while not fullscreen)
  const io = new IntersectionObserver(
    ([entry]) => {
      if (!entry?.isIntersecting && !demo.isFullscreen && !demo.standalone) {
        edit.pause();
      }
    },
    { threshold: 0.02 },
  );
  if (root) io.observe(root);

  if (!standalone) {
    (window as FsWin).__lpbConsumeEscape = () => demo.consumeInnerEscape();
  }

  return () => {
    window.removeEventListener('lpb:sample-request', beforeSwitch);
    unsubSample();
    ro.disconnect();
    io.disconnect();
    if (!standalone && (window as FsWin).__lpbConsumeEscape) {
      delete (window as FsWin).__lpbConsumeEscape;
    }
  };
});

const pages: Array<{ id: Page; comp: typeof Home }> = [
  { id: 'home', comp: Home },
  { id: 'edit', comp: EditPage },
  { id: 'merge', comp: Merge },
  { id: 'split', comp: Split },
  { id: 'repair', comp: Repair },
  { id: 'settings', comp: Settings },
  { id: 'about', comp: About },
];

$effect(() => {
  if (demo.page !== 'edit') {
    edit.pause();
    edit.comparing = false;
  }
});

const isTyping = (t: EventTarget | null) =>
  t instanceof HTMLElement && (t.tagName === 'INPUT' || t.tagName === 'TEXTAREA' || t.tagName === 'SELECT' || t.isContentEditable);

function onKeyDown(e: KeyboardEvent) {
  if (e.key === 'Escape' && performance.now() - demo.lastEscapeConsumedAt < 160) return;
  if (demo.confirmReq || demo.progress) return;
  if (demo.pickerOpen) return; // the picker handles its own keys
  if (isTyping(e.target) || (e.key === ' ' && e.target instanceof HTMLButtonElement)) return;
  const key = e.key;
  const ctrl = e.ctrlKey || e.metaKey;

  if (key === 'Escape') {
    if (edit.maximized) {
      e.preventDefault();
      e.stopPropagation();
      demo.markEscapeConsumed();
      edit.maximized = false;
    } else if (demo.page === 'edit' && edit.selected !== null) {
      e.preventDefault();
      e.stopPropagation();
      demo.markEscapeConsumed();
      edit.selected = null;
    } else if (demo.isFullscreen && !demo.standalone) {
      e.preventDefault();
      demo.exitFullscreen();
    }
    return;
  }
  if (demo.page !== 'edit') return;

  if (ctrl && key.toLowerCase() === 'o') {
    e.preventDefault();
    demo.pickerOpen = true;
    return;
  }
  if (!edit.sample) return;
  const onButton = e.target instanceof HTMLButtonElement;

  if (ctrl) {
    const k = key.toLowerCase();
    if (k === 'z' && !e.shiftKey) edit.undo();
    else if (k === 'y' || (k === 'z' && e.shiftKey)) edit.redo();
    else if (k === 's') edit.save(e.shiftKey);
    else if (k === 'i') edit.inspectorOpen = !edit.inspectorOpen;
    else if (k === 'b') edit.split();
    else return;
    e.preventDefault();
    return;
  }
  switch (key) {
    case ' ':
      if (onButton) return;
      edit.togglePlay();
      break;
    case 'ArrowLeft':
      edit.step(e.shiftKey ? -10 : -1);
      break;
    case 'ArrowRight':
      edit.step(e.shiftKey ? 10 : 1);
      break;
    case 'Home':
      edit.step(-edit.total);
      break;
    case 'End':
      edit.step(edit.total);
      break;
    case 'c':
    case 'C':
      if (!e.repeat) {
        edit.pause();
        edit.comparing = true;
      }
      break;
    case 'k':
    case 'K':
      edit.setCover();
      break;
    case 's':
    case 'S':
      edit.split();
      break;
    case 'Delete':
    case 'Backspace':
      edit.deleteClip();
      break;
    case 'm':
    case 'M':
      if (e.shiftKey) edit.toggleClipMute();
      else edit.previewMute = !edit.previewMute;
      break;
    case '[':
      edit.trimStart();
      break;
    case ']':
      edit.trimEnd();
      break;
    case 'F11':
      edit.maximized = !edit.maximized;
      break;
    default:
      return;
  }
  e.preventDefault();
}

function onKeyUp(e: KeyboardEvent) {
  if (e.key === 'c' || e.key === 'C') edit.comparing = false;
}
</script>

<div
  bind:this={root}
  class="lpb"
  class:inline-edit={!demo.standalone && !demo.isFullscreen && demo.page === "edit" && !!edit.sample}
  class:dark={demo.theme === 'dark'}
  class:maxed={edit.maximized && demo.page === 'edit'}
  data-theme={demo.theme}
  data-lenis-prevent
  lang={demo.lang === 'zh' ? 'zh-CN' : 'en'}
  tabindex="-1"
  role="application"
  aria-label={demo.ready ? demo.t('MainWindow_Title') : DEMO[lang].Demo_Loading}
  onkeydown={onKeyDown}
  onkeyup={onKeyUp}
  onfocusout={(e) => {
    if (!root?.contains(e.relatedTarget as Node)) edit.comparing = false;
  }}
>
  {#if !demo.ready}
    <div class="boot">
      <div class="boot-bar"></div>
      <div class="boot-body">
        <div class="boot-nav"></div>
        <div class="boot-main"><span class="boot-txt">{DEMO[lang].Demo_Loading}</span></div>
      </div>
    </div>
  {:else}
    <TitleBar />
    <div class="body">
      <Sidebar />
      <main class="content">
        {#each pages as p (p.id)}
          {#if demo.visited[p.id]}
            <div class="page" class:active={demo.page === p.id} hidden={demo.page !== p.id}>
              <p.comp />
            </div>
          {/if}
        {/each}
      </main>
    </div>
    <Toasts />
    {#if demo.pickerOpen}<FilePicker />{/if}
    <ProgressDialog />
    <ConfirmDialog />
  {/if}
</div>

<style>
  .lpb {
    /* ---------- light tokens ---------- */
    --bg: #f1f2f6;
    --surface: #fcfcfd;
    --surface-2: #f4f5f7;
    --surface-3: #eceef2;
    --canvas: #e6e9ef;
    --flyout: #fbfbfc;
    --border: #e2e3e8;
    --border-strong: #d1d3d9;
    --divider: #e8e9ed;
    --control: #fdfdfd;
    --control-hover: #f5f6f8;
    --control-border: #dcdde2;
    --control-border-bottom: #c9cbd1;
    --hover: rgba(0, 0, 0, 0.045);
    --pressed: rgba(0, 0, 0, 0.075);
    --nav-selected: #e6e7eb;
    --text: #1b1b1f;
    --text-2: #5d6068;
    --text-3: #8b8e95;
    --text-disabled: #b3b5ba;
    --primary: #2a2a2d;
    --primary-hover: #3a3a3e;
    --on-primary: #ffffff;
    --accent: #1660c9;
    --accent-soft: #e6effc;
    --success: #107c41;
    --warning: #8a5a00;
    --warning-bg: #fff4dc;
    --warning-border: #f1cf86;
    --danger: #c42b1c;
    --info-bg: #eaf2fd;
    --wave: #1b9e8f;
    --wave-bg: #dcefec;
    --wave-muted: #a9b0b5;
    --cover: #f08a12;
    --pending-dot: #8a5a00;
    --focus: #1b1b1f;
    --scrim: rgba(0, 0, 0, 0.32);
    --shadow: 0 1px 2px rgba(0, 0, 0, 0.06);
    --shadow-lg: 0 8px 28px rgba(0, 0, 0, 0.14), 0 2px 6px rgba(0, 0, 0, 0.08);
    --live-badge: rgba(0, 0, 0, 0.55);

    position: relative;
    display: flex;
    flex-direction: column;
    width: 100%;
    height: 100%;
    min-width: 0;
    min-height: 0;
    overflow: hidden;
    isolation: isolate;
    background:
      radial-gradient(1200px 700px at 12% -10%, rgba(214, 222, 240, 0.55), transparent 60%),
      radial-gradient(900px 600px at 100% 110%, rgba(232, 226, 240, 0.5), transparent 60%), var(--bg);
    color: var(--text);
    font-family: 'Inter Variable', 'Inter', 'Segoe UI Variable', 'Segoe UI', 'PingFang SC', 'Microsoft YaHei UI', 'Noto Sans CJK SC', 'Noto Sans SC', system-ui, sans-serif;
    font-size: 13px;
    line-height: 1.4;
    color-scheme: light;
    -webkit-font-smoothing: antialiased;
    text-align: left;
    letter-spacing: normal;
    contain: paint;
    container-type: inline-size;
    container-name: lpb;
  }
  .lpb.dark {
    --bg: #1d1d1f;
    --surface: #2a2a2c;
    --surface-2: #323234;
    --surface-3: #39393c;
    --canvas: #1a1a1b;
    --flyout: #2c2c2e;
    --border: #39393c;
    --border-strong: #48484b;
    --divider: #353538;
    --control: #333336;
    --control-hover: #3a3a3d;
    --control-border: #414144;
    --control-border-bottom: #4c4c50;
    --hover: rgba(255, 255, 255, 0.06);
    --pressed: rgba(255, 255, 255, 0.1);
    --nav-selected: #2f2f31;
    --text: #f3f3f3;
    --text-2: #b9b9bd;
    --text-3: #8c8c91;
    --text-disabled: #5f5f63;
    --primary: #ececec;
    --primary-hover: #ffffff;
    --on-primary: #1b1b1d;
    --accent: #79b4ff;
    --accent-soft: #24344a;
    --success: #54c08a;
    --warning: #f3c969;
    --warning-bg: #3b3220;
    --warning-border: #6b5520;
    --danger: #ff6b5e;
    --info-bg: #1f3048;
    --wave: #25b8a5;
    --wave-bg: #1c3532;
    --wave-muted: #5d6266;
    --cover: #f5a03a;
    --pending-dot: #f3c969;
    --focus: #f3f3f3;
    --scrim: rgba(0, 0, 0, 0.5);
    --shadow: 0 1px 2px rgba(0, 0, 0, 0.3);
    --shadow-lg: 0 10px 30px rgba(0, 0, 0, 0.45), 0 2px 8px rgba(0, 0, 0, 0.3);
    background:
      radial-gradient(1200px 700px at 12% -10%, rgba(60, 64, 76, 0.35), transparent 60%),
      radial-gradient(900px 600px at 100% 110%, rgba(58, 50, 66, 0.3), transparent 60%), var(--bg);
    color-scheme: dark;
  }
  .lpb:focus {
    outline: none;
  }
  .lpb :global(*),
  .lpb :global(*::before),
  .lpb :global(*::after) {
    box-sizing: border-box;
  }
  .lpb :global(:focus-visible) {
    outline: 2px solid var(--focus);
    outline-offset: 1px;
  }
  .lpb :global(::-webkit-scrollbar) {
    width: 10px;
    height: 10px;
  }
  .lpb :global(::-webkit-scrollbar-thumb) {
    background: color-mix(in srgb, var(--text-3) 55%, transparent);
    border-radius: 10px;
    border: 3px solid transparent;
    background-clip: content-box;
  }
  .lpb :global(::-webkit-scrollbar-track) {
    background: transparent;
  }
  .lpb :global(button) {
    font: inherit;
    color: inherit;
  }
  .lpb :global(img) {
    display: block;
  }

  /* ---------- shared controls ---------- */
  .lpb :global(.btn) {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    gap: 6px;
    height: 32px;
    padding: 0 12px;
    border-radius: 4px;
    border: 1px solid var(--control-border);
    border-bottom-color: var(--control-border-bottom);
    background: var(--control);
    color: var(--text);
    font-size: 13px;
    font-weight: 500;
    white-space: nowrap;
    cursor: pointer;
    user-select: none;
    transition: background-color 0.1s;
  }
  .lpb :global(.btn:hover:not(:disabled)) {
    background: var(--control-hover);
  }
  .lpb :global(.btn:active:not(:disabled)) {
    background: var(--surface-3);
  }
  .lpb :global(.btn:disabled) {
    color: var(--text-disabled);
    cursor: default;
  }
  .lpb :global(.btn.primary) {
    background: var(--primary);
    border-color: var(--primary);
    color: var(--on-primary);
  }
  .lpb :global(.btn.primary:hover:not(:disabled)) {
    background: var(--primary-hover);
  }
  .lpb :global(.btn.primary:disabled) {
    background: #dfe1e7;
    border-color: #cfd2da;
    color: #5c5f68;
  }
  .lpb.dark :global(.btn.primary:disabled) {
    background: #353539;
    border-color: #45454a;
    color: #9a9aa0;
  }
  .lpb :global(.btn.subtle) {
    background: transparent;
    border-color: transparent;
  }
  .lpb :global(.btn.subtle:hover:not(:disabled)) {
    background: var(--hover);
  }
  .lpb :global(.btn.subtle.on) {
    background: var(--surface-3);
  }
  .lpb :global(.btn.sm) {
    height: 28px;
    padding: 0 10px;
    font-size: 12.5px;
  }
  .lpb :global(.btn.icon) {
    width: 32px;
    padding: 0;
  }
  .lpb :global(.btn.icon.sm) {
    width: 28px;
  }
  .lpb :global(.card) {
    background: var(--surface);
    border: 1px solid var(--border);
    border-radius: 8px;
    box-shadow: var(--shadow);
  }
  .lpb :global(.field) {
    height: 32px;
    width: 100%;
    padding: 0 10px;
    border-radius: 4px;
    border: 1px solid var(--control-border);
    border-bottom-color: var(--control-border-bottom);
    background: var(--control);
    color: var(--text);
    font: inherit;
    font-size: 13px;
  }
  .lpb :global(.field::placeholder) {
    color: var(--text-3);
  }
  .lpb :global(.field:focus) {
    outline: none;
    border-bottom: 2px solid var(--primary);
  }
  .lpb :global(.seg) {
    display: inline-flex;
    padding: 2px;
    gap: 2px;
    border-radius: 6px;
    background: var(--surface-2);
    border: 1px solid var(--border);
  }
  .lpb :global(.seg > button) {
    display: inline-flex;
    align-items: center;
    gap: 5px;
    height: 26px;
    padding: 0 9px;
    border: 1px solid transparent;
    border-radius: 4px;
    background: transparent;
    color: var(--text-2);
    font-size: 12.5px;
    font-weight: 500;
    cursor: pointer;
    white-space: nowrap;
  }
  .lpb :global(.seg > button:hover) {
    color: var(--text);
  }
  .lpb :global(.seg > button.on) {
    background: var(--surface);
    border-color: var(--border);
    color: var(--text);
    font-weight: 600;
    box-shadow: var(--shadow);
  }
  .lpb :global(.vsep) {
    width: 1px;
    height: 18px;
    margin: 0 4px;
    background: var(--border-strong);
    flex: none;
  }
  .lpb :global(.muted) {
    color: var(--text-2);
  }
  .lpb :global(.dim) {
    color: var(--text-3);
  }
  .lpb :global(.dot) {
    display: inline-block;
    width: 7px;
    height: 7px;
    border-radius: 50%;
    background: currentColor;
    flex: none;
  }
  .lpb :global(.sr-only) {
    position: absolute;
    width: 1px;
    height: 1px;
    overflow: hidden;
    clip: rect(0 0 0 0);
    white-space: nowrap;
  }
  .lpb :global(.thumb-mosaic) {
    background-size: 1600% 100%;
    background-repeat: no-repeat;
    background-color: var(--surface-3);
  }

  /* ---------- layout ---------- */
  .body {
    flex: 1;
    display: flex;
    min-height: 0;
  }
  .content {
    flex: 1;
    min-width: 0;
    min-height: 0;
    position: relative;
    container-type: inline-size;
  }
  .page {
    position: absolute;
    inset: 0;
    display: flex;
    flex-direction: column;
    min-height: 0;
  }
  .page[hidden] {
    display: none;
  }
  .page.active {
    animation: page-in 0.22s ease-out;
  }
  @keyframes page-in {
    from {
      opacity: 0;
      transform: translateY(6px);
    }
  }
  .lpb.maxed :global(.lpb-sidebar) {
    display: none;
  }

  .boot {
    display: flex;
    flex-direction: column;
    height: 100%;
  }
  .boot-bar {
    height: 40px;
  }
  .boot-body {
    flex: 1;
    display: flex;
    gap: 12px;
    padding: 0 12px 12px 0;
  }
  .boot-nav {
    width: 200px;
  }
  .boot-main {
    flex: 1;
    display: grid;
    place-items: center;
    border-radius: 8px;
    background: var(--surface);
    border: 1px solid var(--border);
  }
  .boot-txt {
    color: var(--text-3);
    font-size: 13px;
  }

  @media (prefers-reduced-motion: reduce) {
    .lpb :global(*) {
      animation-duration: 0.01ms !important;
      transition-duration: 0.01ms !important;
    }
  }
</style>
