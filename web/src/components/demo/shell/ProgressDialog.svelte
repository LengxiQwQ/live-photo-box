<script lang="ts">
import { useDemo } from '../state.svelte';

const demo = useDemo();
</script>

{#if demo.progress}
  <div class="scrim">
    <div class="dlg" role="dialog" aria-modal="true" aria-label={demo.progress.title}>
      <div class="ttl">{demo.progress.title}</div>
      {#if demo.progress.detail}<div class="det">{demo.progress.detail}</div>{/if}
      <div class="bar"><div class="fill" style:transform="scaleX({demo.progress.value / 100})"></div></div>
      <div class="pct">{demo.progress.value}%</div>
    </div>
  </div>
{/if}

<style>
  .scrim {
    position: absolute;
    inset: 0;
    z-index: 70;
    display: grid;
    place-items: center;
    background: var(--scrim);
    animation: fade 0.15s ease-out;
  }
  .dlg {
    width: min(420px, calc(100% - 40px));
    padding: 22px 24px 18px;
    border-radius: 8px;
    background: var(--flyout);
    border: 1px solid var(--border);
    box-shadow: var(--shadow-lg);
    animation: rise 0.2s ease-out;
  }
  .ttl {
    font-size: 16px;
    font-weight: 600;
  }
  .det {
    margin-top: 4px;
    color: var(--text-2);
    font-size: 12.5px;
    font-family: ui-monospace, 'Cascadia Mono', Consolas, monospace;
  }
  .bar {
    margin-top: 18px;
    height: 4px;
    border-radius: 2px;
    background: var(--surface-3);
    overflow: hidden;
  }
  .fill {
    height: 100%;
    background: var(--primary);
    transform-origin: left;
    transition: transform 0.1s linear;
  }
  .pct {
    margin-top: 8px;
    text-align: right;
    color: var(--text-3);
    font-size: 12px;
    font-variant-numeric: tabular-nums;
  }
  @keyframes fade {
    from {
      opacity: 0;
    }
  }
  @keyframes rise {
    from {
      opacity: 0;
      transform: translateY(8px) scale(0.98);
    }
  }
</style>
