<script lang="ts">
import { useDemo } from '../state.svelte';
import Icon from '../ui/Icon.svelte';

const demo = useDemo();
</script>

<div class="toasts" aria-live="polite">
  {#each demo.toasts as tt (tt.id)}
    <div class="toast {tt.kind}" role="status">
      <span class="ic">
        <Icon name={tt.kind === 'success' ? 'checkmarkCircle' : tt.kind === 'warning' ? 'warning' : 'info'} size={18} />
      </span>
      <span class="msg">{tt.message}</span>
      {#if tt.link}
        <a class="lnk" href={tt.link.href} target={tt.link.href.startsWith('http') ? '_blank' : undefined} rel="noopener">{tt.link.label}</a>
      {/if}
      <button type="button" class="x" aria-label={demo.t('Demo_Close')} onclick={() => demo.dismissToast(tt.id)}>
        <Icon name="dismiss" size={14} />
      </button>
    </div>
  {/each}
</div>

<style>
  .toasts {
    position: absolute;
    left: 50%;
    bottom: 22px;
    z-index: 80;
    display: flex;
    flex-direction: column;
    align-items: center;
    gap: 8px;
    transform: translateX(-50%);
    pointer-events: none;
    width: max-content;
    max-width: calc(100% - 32px);
  }
  .toast {
    display: flex;
    align-items: center;
    gap: 10px;
    padding: 10px 8px 10px 14px;
    border-radius: 8px;
    background: var(--flyout);
    border: 1px solid var(--border);
    box-shadow: var(--shadow-lg);
    color: var(--text);
    font-size: 13px;
    pointer-events: auto;
    animation: toast-in 0.22s cubic-bezier(0.2, 0.8, 0.2, 1);
  }
  .ic {
    display: inline-flex;
    color: var(--accent);
  }
  .success .ic {
    color: var(--success);
  }
  .warning .ic {
    color: var(--warning);
  }
  .msg {
    line-height: 1.4;
  }
  .lnk {
    flex: none;
    padding: 4px 10px;
    border-radius: 4px;
    background: var(--primary);
    color: var(--on-primary);
    font-weight: 600;
    font-size: 12.5px;
    text-decoration: none;
  }
  .lnk:hover {
    background: var(--primary-hover);
  }
  .x {
    display: grid;
    place-items: center;
    width: 26px;
    height: 26px;
    border: 0;
    border-radius: 4px;
    background: transparent;
    color: var(--text-2);
    cursor: pointer;
  }
  .x:hover {
    background: var(--hover);
  }
  @keyframes toast-in {
    from {
      opacity: 0;
      transform: translateY(10px) scale(0.98);
    }
  }
</style>
