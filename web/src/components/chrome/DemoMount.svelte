<script lang="ts">
import type { Component } from 'svelte';
import { onMount } from 'svelte';
import { nav } from '~/lib/progress';

interface Props {
  lang: 'zh' | 'en';
  downloadHref?: string;
  loading?: string;
}

type FsWin = Window & { __lpbDemoFs?: boolean };

let { lang, downloadHref = '#finale', loading = '' }: Props = $props();
let App = $state<Component<Record<string, unknown>> | null>(null);
let failed = $state(false);
let loadingNow = $state(false);
let isFullscreen = $state(typeof window !== 'undefined' ? Boolean((window as FsWin).__lpbDemoFs) : false);
let host: HTMLDivElement;

function requestToggleFs() {
  window.dispatchEvent(new CustomEvent('lpb:demo-fs-request', { detail: { action: 'toggle', source: 'inner' } }));
}

function requestExitFs() {
  window.dispatchEvent(new CustomEvent('lpb:demo-fs-request', { detail: { action: 'close' } }));
}

function minimizeInline() {
  nav.scrollTo('#frame');
}

async function loadBundle() {
  if (App || loadingNow) return;
  loadingNow = true;
  failed = false;
  try {
    App = (await import('~/components/demo/DemoApp.svelte')).default as unknown as Component<Record<string, unknown>>;
  } catch (err) {
    console.warn('[demo] failed to load', err);
    failed = true;
  } finally {
    loadingNow = false;
  }
}

onMount(() => {
  isFullscreen = Boolean((window as FsWin).__lpbDemoFs);
  if (isFullscreen) void loadBundle();

  const onFs = (ev: Event) => {
    isFullscreen = Boolean((ev as CustomEvent<{ open?: boolean }>).detail?.open);
    if (isFullscreen) void loadBundle();
  };
  window.addEventListener('lpb:demo-fs-state', onFs);

  // Load the demo bundle when approaching #try
  const io = new IntersectionObserver(
    ([e]) => {
      if (!e.isIntersecting) return;
      io.disconnect();
      void loadBundle();
    },
    { rootMargin: '85% 0px' },
  );
  io.observe(host);

  return () => {
    io.disconnect();
    window.removeEventListener('lpb:demo-fs-state', onFs);
  };
});
</script>

<div class="mount" bind:this={host}>
  {#if App}
    <App
      {lang}
      {downloadHref}
      standalone={false}
      {isFullscreen}
      onToggleFullscreen={requestToggleFs}
      onExitFullscreen={requestExitFs}
      onMinimizeInline={minimizeInline}
    />
  {:else}
    <div class="ph" role="status" aria-busy={!failed}>
      {#if isFullscreen}
        <button type="button" class="ph-exit" onclick={requestExitFs}>
          {lang === 'en' ? 'Exit Fullscreen (Esc)' : '返回网页 (Esc)'}
        </button>
      {/if}
      {#if failed}
        <span class="txt">{lang === 'en' ? 'Failed to load demo.' : '演示组件载入失败'}</span>
        <button type="button" class="retry" onclick={loadBundle}>{lang === 'en' ? 'Retry' : '重试'}</button>
      {:else}
        <span class="bar"></span>
        <span class="txt">{loading}</span>
      {/if}
    </div>
  {/if}
</div>

<style>
  .mount {
    width: 100%;
    height: 100%;
  }
  .ph {
    color-scheme:light;
    position: relative;
    width: 100%;
    height: 100%;
    display: grid;
    place-items: center;
    align-content: center;
    gap: 14px;
    background: #f3f3f3;
    color: #6e6e73;
    font-size: 14px;
  }
  .ph-exit {
    position: absolute;
    top: 12px;
    right: 16px;
    height: 32px;
    padding: 0 14px;
    border: 0;
    border-radius: 999px;
    background: #ec4e35;
    color: #fff;
    font: 600 12.5px/1 var(--font-sans);
    cursor: pointer;
  }
  .retry {
    height: 34px;
    padding: 0 16px;
    border: 0;
    border-radius: 999px;
    background: #1d1d1f;
    color: #fff;
    font: 600 13px/1 var(--font-sans);
    cursor: pointer;
  }
  .bar {
    width: 160px;
    height: 3px;
    border-radius: 3px;
    background: linear-gradient(90deg, #d0d0d4 0%, #1d1d1f 50%, #d0d0d4 100%);
    background-size: 200% 100%;
    animation: load 1.2s linear infinite;
  }
  @keyframes load {
    to {
      background-position: -200% 0;
    }
  }
</style>
