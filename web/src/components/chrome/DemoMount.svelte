<script lang="ts">
import type { Component } from 'svelte';
import { onMount } from 'svelte';

interface Props {
  lang: 'zh' | 'en';
  downloadHref?: string;
  loading?: string;
}
let { lang, downloadHref = '#finale', loading = '' }: Props = $props();
let App = $state<Component<Record<string, unknown>> | null>(null);
let failed = $state(false);
let host: HTMLDivElement;

onMount(() => {
  // Load the demo bundle only when the window is about to be seen.
  const io = new IntersectionObserver(
    async ([e]) => {
      if (!e.isIntersecting) return;
      io.disconnect();
      try {
        App = (await import('~/components/demo/DemoApp.svelte')).default as unknown as Component<Record<string, unknown>>;
      } catch (err) {
        console.warn('[demo] failed to load', err);
        failed = true;
      }
    },
    { rootMargin: '150% 0px' },
  );
  io.observe(host);
  return () => io.disconnect();
});
</script>

<div class="mount" bind:this={host}>
  {#if App}
    <App {lang} {downloadHref} />
  {:else}
    <div class="ph" aria-busy={!failed}>
      <span class="bar"></span>
      <span class="txt">{failed ? '—' : loading}</span>
    </div>
  {/if}
</div>

<style>
  .mount {
    width: 100%;
    height: 100%;
  }
  .ph {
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
