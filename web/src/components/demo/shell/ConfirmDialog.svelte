<script lang="ts">
import { useDemo } from '../state.svelte';

const demo = useDemo();
let okBtn: HTMLButtonElement | undefined = $state();

$effect(() => {
  if (!demo.confirmReq) return;
  okBtn?.focus();
  const onCap = (e: KeyboardEvent) => {
    if (e.key !== 'Escape') return;
    e.preventDefault();
    e.stopImmediatePropagation();
    demo.markEscapeConsumed();
    demo.confirmReq?.resolve(false);
  };
  window.addEventListener('keydown', onCap, true);
  return () => window.removeEventListener('keydown', onCap, true);
});
</script>

{#if demo.confirmReq}
  {@const r = demo.confirmReq}
  <div class="scrim">
    <div class="dlg" role="alertdialog" aria-modal="true" aria-label={r.title}>
      <div class="body">
        <div class="ttl">{r.title}</div>
        <p class="msg">{r.message}</p>
      </div>
      <div class="foot">
        <button type="button" class="btn primary" bind:this={okBtn} onclick={() => r.resolve(true)}>{r.ok}</button>
        <button type="button" class="btn" onclick={() => r.resolve(false)}>{r.cancel}</button>
      </div>
    </div>
  </div>
{/if}

<style>
  .scrim {
    position: absolute;
    inset: 0;
    z-index: 75;
    display: grid;
    place-items: center;
    background: var(--scrim);
  }
  .dlg {
    width: min(460px, calc(100% - 40px));
    border-radius: 8px;
    background: var(--flyout);
    border: 1px solid var(--border);
    box-shadow: var(--shadow-lg);
    overflow: hidden;
    animation: rise 0.18s ease-out;
  }
  .body {
    padding: 22px 24px 18px;
  }
  .ttl {
    font-size: 18px;
    font-weight: 600;
  }
  .msg {
    margin: 10px 0 0;
    color: var(--text);
    line-height: 1.6;
  }
  .foot {
    display: grid;
    grid-template-columns: 1fr 1fr;
    gap: 8px;
    padding: 18px 24px;
    background: var(--surface-2);
    border-top: 1px solid var(--border);
  }
  @keyframes rise {
    from {
      opacity: 0;
      transform: scale(0.97);
    }
  }
</style>
